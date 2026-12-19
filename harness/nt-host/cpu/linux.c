#define _GNU_SOURCE
#include <asm/prctl.h>
#include <assert.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include "../binding.h"
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

#define TICKS_PER_SECOND UINT64_C(10000000)
#define STACK_SIZE (256 * 1024)

#define WINABI __attribute__((ms_abi))
typedef void (WINABI *WinEntry)(void *);
typedef struct {
    ucontext_t context;
    struct recovery *recovery;
    WinEntry entry;
    void *argument;
} Fiber;

extern void __attribute__((ms_abi, noreturn)) HostRun(void *bootstrap_fiber, void *client);

void HostAbort(const char *message, unsigned code)
{
    fprintf(stderr, "cpu experiment: %s (0x%x)\n", message, code);
    exit(EXIT_FAILURE);
}

void HostFinish(const char *message)
{
    puts(message);
    exit(EXIT_SUCCESS);
}

void HostInstallPcr(void *pcr)
{
    if (syscall(SYS_arch_prctl, ARCH_SET_GS, pcr) < 0)
        HostAbort("ARCH_SET_GS", errno);
}

static void stack(void **base, void **top, int flags)
{
    size_t page = (size_t)sysconf(_SC_PAGESIZE);
    char *mapping = mmap(NULL, STACK_SIZE + 2 * page, PROT_NONE,
                         MAP_PRIVATE | MAP_ANONYMOUS | flags, -1, 0);
    if (mapping == MAP_FAILED || mprotect(mapping + page, STACK_SIZE, PROT_READ | PROT_WRITE))
        HostAbort("guarded mmap stack", errno);
    *base = mapping + page;
    *top = mapping + page + STACK_SIZE;
}

void HostStack(void **base, void **top)
{
    stack(base, top, MAP_32BIT);
}

/* glibc x86-64 makecontext accepts a pointer-sized variadic argument. */
static void enter_fiber(uintptr_t handle)
{
    Fiber *fiber = (Fiber *)handle;
    fiber->entry(fiber->argument);
    HostAbort("fiber returned without parking", 0);
}

void *HostCreateFiber(WinEntry entry, void *argument, void **base, void **top)
{
    Fiber *fiber = calloc(1, sizeof(*fiber));
    if (!fiber || getcontext(&fiber->context))
        HostAbort("allocate fiber context", errno);
    stack(base, top, 0);
    fiber->entry = entry;
    fiber->argument = argument;
    fiber->context.uc_stack.ss_sp = *base;
    fiber->context.uc_stack.ss_size = STACK_SIZE;
    makecontext(&fiber->context, (void (*)(void))enter_fiber, 1, (uintptr_t)fiber);
    return fiber;
}

void HostSwitchFiber(void *from, void *to)
{
    Fiber *previous = from, *next = to;
    previous->recovery = switch_recovery(next->recovery);
    if (swapcontext(&previous->context, &next->context))
        HostAbort("swapcontext", errno);
}

uint64_t HostClock(int realtime)
{
    struct timespec now;
    if (clock_gettime(realtime ? CLOCK_REALTIME : CLOCK_MONOTONIC, &now))
        HostAbort("clock_gettime", errno);
    return (uint64_t)now.tv_sec * TICKS_PER_SECOND + now.tv_nsec / 100;
}

void HostSleepUntil(uint64_t deadline)
{
    struct timespec until = {(time_t)(deadline / TICKS_PER_SECOND),
                             (long)(deadline % TICKS_PER_SECOND) * 100};
    int error;
    do {
        error = clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, &until, NULL);
    } while (error == EINTR);
    if (error)
        HostAbort("clock_nanosleep", error);
}

WINABI void *HostWin_memcpy(void *dst, const void *src, size_t len) { return memcpy(dst, src, len); }
WINABI void *HostWin_memmove(void *dst, const void *src, size_t len) { return memmove(dst, src, len); }
WINABI void *HostWin_memset(void *dst, int c, size_t len) { return memset(dst, c, len); }
WINABI int HostWin_memcmp(const void *a, const void *b, size_t len) { return memcmp(a, b, len); }

struct callout {
    uint32_t api, payload, result;
    int64_t interval;
};

struct client {
    struct callout *page;
    int channel;
    pid_t pid;
};

static void user_callback(struct callout *page, int fd)
{
    struct endpoint endpoint = local_endpoint();
    endpoint.fd = fd;
    struct binding delay;
    bind_service(&delay, &endpoint, NtDelayExecution_id);
    typedef uint32_t (WINABI *Delay)(uint8_t, const int64_t *);
    Delay wait = (Delay)delay.code;
    assert(page->api == 8);
    if (fd >= 0) {
        /* Neither the other native entries nor the GUI table were delegated. */
        const uint64_t ids[] = {NtYieldExecution_id, NtGdiBitBlt_id};
        for (size_t i = 0; i < sizeof(ids) / sizeof(*ids); ++i) {
            uint64_t status;
            assert(send(fd, &ids[i], sizeof(ids[i]), 0) == sizeof(ids[i]));
            assert(recv(fd, &status, sizeof(status), MSG_TRUNC) == sizeof(status));
            assert(status == 0xc000001c);
        }
    }
    assert(wait(0, (int64_t *)((char *)page + 4096)) == 0xc0000005);
    page->interval = -200000;
    assert(wait(0, &page->interval) == 0);
    page->result = page->payload ^ 0x54aee2dc;
    unbind_service(&delay);
}

/* One connection per inner callout. The client can re-enter only the
 * delegated service; closing the connection completes its synchronous turn. */
uint32_t HostNestedCall(void *context, uint32_t api, uint32_t payload)
{
    struct client *c = context;
    c->page->api = api;
    c->page->payload = payload;
    if (!c->pid) {
        user_callback(c->page, -1);
    } else {
        struct endpoint e = local_endpoint();
        struct service allowed[nt_end] = {0};
        allowed[NtDelayExecution_id] = e.nt[NtDelayExecution_id];
        e.nt = allowed;
        e.gui = NULL;
        assert(send(c->channel, "+", 1, MSG_NOSIGNAL) == 1);
        serve(c->channel, &e);
        close(c->channel);
        int status;
        assert(waitpid(c->pid, &status, 0) == c->pid && WIFEXITED(status) && !WEXITSTATUS(status));
    }
    return c->page->result;
}

int main(int argc, char **argv)
{
    struct client c = {0};
    Fiber bootstrap = {0};
    c.page = mmap(NULL, 8192, PROT_READ | PROT_WRITE,
                  MAP_SHARED | MAP_ANONYMOUS | MAP_32BIT, -1, 0);
    assert(c.page != MAP_FAILED);
    void *guard = (char *)c.page + 4096;
    assert(mprotect(guard, 4096, PROT_NONE) == 0);
    if (argc == 2 && !strcmp(argv[1], "protected")) {
        int pair[2];
        assert(socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, pair) == 0);
        c.pid = fork();
        assert(c.pid >= 0);
        if (!c.pid) {
            close(pair[0]);
            char start;
            assert(recv(pair[1], &start, 1, 0) == 1 && start == '+');
            user_callback(c.page, pair[1]);
            close(pair[1]);
            _exit(0);
        }
        close(pair[1]);
        c.channel = pair[0];
    } else {
        assert(argc == 2 && !strcmp(argv[1], "local"));
    }
    install_fault_boundary(guard);
    printf("cpu %s nested NtDelayExecution: ", argv[1]);
    HostRun(&bootstrap, &c);
}
