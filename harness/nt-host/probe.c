#define _GNU_SOURCE
#include "binding.h"
#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

#define WIN __attribute__((ms_abi))
typedef uint32_t (WIN *query_time)(uint64_t *);
typedef uint32_t (WIN *query_cpu)(void);
typedef uint32_t (WIN *query_timer)(uint32_t *, uint32_t *, uint32_t *);
extern void executive_init(void);
extern uint64_t executive_time(void);
extern uint64_t call_native(entry, const uint64_t *, unsigned);

#define VIEW ((uint64_t *)0x40000000UL)
#define GUARD ((uint64_t *)0x40001000UL)

static uint64_t ns(void)
{
    struct timespec t;
    assert(clock_gettime(CLOCK_MONOTONIC, &t) == 0);
    return t.tv_sec * 1000000000ULL + t.tv_nsec;
}

/* Independent ABI check: all registers and the entire longest stack tail. */
static uint64_t WIN fold(uint64_t a, uint64_t b, uint64_t c, uint64_t d,
                         uint64_t e, uint64_t f, uint64_t g, uint64_t h,
                         uint64_t i, uint64_t j, uint64_t k, uint64_t l,
                         uint64_t m, uint64_t n, uint64_t o, uint64_t p, uint64_t q)
{
    uint64_t v[] = {a,b,c,d,e,f,g,h,i,j,k,l,m,n,o,p,q};
    uint64_t sum = 0;
    for (unsigned x = 0; x < 17; ++x) sum = 33 * sum + v[x];
    return sum;
}

static void malformed(int fd)
{
    uint64_t words[capacity + 2] = {NtQuerySystemTime_id, (uintptr_t)VIEW};
    const size_t lengths[] = {1, 8, 24, sizeof(words), 16};
    for (unsigned i = 0; i < sizeof(lengths)/sizeof(*lengths); ++i) {
        if (i == 4) words[0] = UINT64_MAX;
        uint64_t rc;
        assert(send(fd, words, lengths[i], 0) == (ssize_t)lengths[i]);
        assert(recv(fd, &rc, sizeof(rc), MSG_TRUNC) == sizeof(rc));
        assert(rc == 0xc000001c);
    }
}

static void measure(const char *label, query_time query, unsigned n, uint64_t expected)
{
    *VIEW = 0;
    uint64_t start = ns();
    for (unsigned i = 0; i < n; ++i) assert(query(VIEW) == 0);
    uint64_t elapsed = ns() - start;
    assert(*VIEW == expected);
    printf("NT %s: %u calls, %.1f ns/call\n", label, n, (double)elapsed / n);
}

static void client(const struct endpoint *endpoint, uint64_t expected)
{
    struct binding t, cpu, timer;
    bind_service(&t, endpoint, NtQuerySystemTime_id);
    bind_service(&cpu, endpoint, NtGetCurrentProcessorNumber_id);
    bind_service(&timer, endpoint, NtQueryTimerResolution_id);
    query_timer resolution = (query_timer)timer.code;
    query_time query = (query_time)t.code;
    query_cpu number = (query_cpu)cpu.code;
    *VIEW = 0;
    if (endpoint->fd >= 0) {
        malformed(endpoint->fd);
        assert(!*VIEW);
    }
    assert(number() == 7);
    uint32_t *r = (uint32_t *)(VIEW + 1);
    r[0] = r[1] = r[2] = 0;
    assert(resolution(r, r + 1, (uint32_t *)GUARD) == 0xc0000005);
    assert(!r[0] && !r[1]);
    assert(resolution(r, r + 1, r + 2) == 0);
    /* Native KeSetTimeIncrement clamps the shortest period to 1 ms. */
    assert(r[0] == 156250 && r[1] == 10000 && r[2] == 156250);
    assert(query(VIEW) == 0 && *VIEW == expected);
    assert(query(GUARD) == 0xc0000005);
    uint64_t private_word = 123;
    assert(query(&private_word) == 0xc0000005 && private_word == 123);
    *VIEW = 0;
    assert(query(VIEW) == 0 && *VIEW == expected);
    if (endpoint->fd < 0) {
        measure("raw", (query_time)endpoint->nt[NtQuerySystemTime_id].target, 100000, expected);
        measure("local", query, 100000, expected);
    } else {
        measure("Linux seqpacket", query, 3000, expected);
    }
    puts("NT time, CPU, timer resolution, faults and recovery PASS");
    unbind_service(&timer);
    unbind_service(&cpu);
    unbind_service(&t);
}

int main(void)
{
    struct endpoint e = local_endpoint();
    assert(e.nt[NtAccessCheckByTypeResultListAndAuditAlarmByHandle_id].count == 17);
    assert(NtGdiBitBlt_id == 0x1008 && e.gui[8].count == 11);
    uint64_t v[17], check = 0;
    for (unsigned i = 0; i < 17; ++i) {
        v[i] = (1ULL << (i + 32)) | i;
        check = check * 33 + v[i];
    }
    assert(call_native((entry)fold, v, 17) == check);
    assert(mmap(VIEW, 8192, PROT_READ | PROT_WRITE,
                MAP_SHARED | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) == VIEW);
    assert(mprotect(GUARD, 4096, PROT_NONE) == 0);
    int sv[2];
    assert(socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, sv) == 0);
    pid_t child = fork();
    assert(child >= 0);
    if (!child) {
        close(sv[0]);
        e.fd = sv[1];
        uint64_t expected;
        assert(recv(e.fd, &expected, sizeof(expected), 0) == sizeof(expected));
        client(&e, expected);
        close(e.fd);
        return 0;
    }
    close(sv[1]);
    executive_init();
    install_fault_boundary(GUARD);
    uint64_t expected = executive_time();
    assert(expected && send(sv[0], &expected, sizeof(expected), 0) == sizeof(expected));
    serve(sv[0], &e);
    close(sv[0]);
    int status;
    assert(waitpid(child, &status, 0) == child && WIFEXITED(status) && !WEXITSTATUS(status));
    client(&e, expected);
    assert(munmap(VIEW, 8192) == 0);
    printf("NT manifests: %d native, %d GUI; 17-word ABI and malformed frames PASS\n",
           nt_end, gui_end - 0x1000);
}
