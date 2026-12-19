#define _GNU_SOURCE
#include "grants.h"

#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <setjmp.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <unistd.h>

enum { Page = 4096, Slots = 300, ArenaSize = Page * Slots };
enum { Read = 1, Write = 2, Execute = 4, DataFrames = 3, CodeFrame = 4 };

struct Root {
    unsigned char *base;
    int data_fd;
    int code_fd;
    unsigned flushes;
    unsigned char live[Slots];
};

extern void __attribute__((ms_abi)) arm_run(struct Root *root);

void grant_fail(const char *reason)
{
    fprintf(stderr, "paging: %s\n", reason);
    exit(EXIT_FAILURE);
}

static void require(int condition, const char *reason)
{
    if (!condition)
        grant_fail(reason);
}

void *grant_base(struct Root *root)
{
    return root->base;
}

int grant_map(struct Root *root, unsigned slot, unsigned long long pfn, unsigned rights)
{
    if (slot >= Slots || pfn == 0 || pfn > CodeFrame)
        return -1;

    int code = pfn == CodeFrame;
    unsigned allowed = Read | (code ? Execute : Write);
    /* Do not promise write-only or execute-only mappings on x86-64. */
    if (!(rights & Read) || (rights & ~allowed))
        return -1;

    int prot = PROT_READ;
    if (rights & Write)
        prot |= PROT_WRITE;
    if (rights & Execute)
        prot |= PROT_EXEC;
    void *mapped = mmap(root->base + slot * Page, Page, prot, MAP_SHARED | MAP_FIXED,
                        code ? root->code_fd : root->data_fd, code ? 0 : (off_t)(pfn - 1) * Page);
    require(mapped != MAP_FAILED, "installing an authorized mapping failed");
    root->live[slot] = 1;
    return 0;
}

int grant_drop(struct Root *root, unsigned slot, unsigned count)
{
    if (slot >= Slots || !count || count > Slots - slot)
        return -1;
    void *mapped = mmap(root->base + slot * Page, count * Page, PROT_NONE,
                        MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0);
    require(mapped != MAP_FAILED, "restoring the arena reservation failed");
    memset(root->live + slot, 0, count);
    return 0;
}

void grant_flush(struct Root *root)
{
    /* MAP_FIXED replaces the mapping and invalidates stale translations synchronously. */
    atomic_thread_fence(memory_order_seq_cst);
    ++root->flushes;
}

struct Probe {
    void *address;
    sigjmp_buf recovery;
};

static _Thread_local _Atomic(struct Probe *) active_probe;

static void access_fault(int signo, siginfo_t *info, void *context)
{
    (void)context;
    struct Probe *probe = atomic_load_explicit(&active_probe, memory_order_relaxed);
    if (probe && info->si_code > 0 && info->si_addr == probe->address)
        siglongjmp(probe->recovery, 1);
    _exit(128 + signo);
}

void expect_access(void *ptr, int write, int accessible)
{
    struct Probe probe = { .address = ptr };
    struct sigaction handler = { .sa_sigaction = access_fault, .sa_flags = SA_SIGINFO };
    struct sigaction old_segv, old_bus;
    sigemptyset(&handler.sa_mask);
    require(sigaction(SIGSEGV, &handler, &old_segv) == 0 &&
            sigaction(SIGBUS, &handler, &old_bus) == 0, "installing access probe handlers failed");

    int faulted;
    if (sigsetjmp(probe.recovery, 1) == 0) {
        atomic_store_explicit(&active_probe, &probe, memory_order_relaxed);
        atomic_signal_fence(memory_order_seq_cst);
        volatile unsigned char *byte = ptr;
        if (write) {
            /* A write-class instruction even on PROT_NONE; leaves the byte unchanged. */
            __asm__ volatile("orb $0, %0" : "+m"(*byte) : : "cc", "memory");
        } else {
            (void)*byte;
        }
        atomic_signal_fence(memory_order_seq_cst);
        faulted = 0;
    } else {
        faulted = 1;
    }
    atomic_store_explicit(&active_probe, NULL, memory_order_relaxed);
    require(sigaction(SIGBUS, &old_bus, NULL) == 0 &&
            sigaction(SIGSEGV, &old_segv, NULL) == 0, "restoring access probe handlers failed");
    require(faulted != !!accessible, write ? "unexpected write access result" : "unexpected read access result");
}

static void require_empty(const struct Root *root)
{
    for (unsigned slot = 0; slot < Slots; ++slot)
        require(!root->live[slot], "root retained a live mapping");
}

static void check_provider(struct Root *root)
{
    unsigned char *first = root->base;
    unsigned char *last = first + (Slots - 1) * Page;
    require(!grant_map(root, 0, 1, Read | Write) && !grant_map(root, Slots - 1, 1, Read),
            "data alias grants failed");
    *first = 0xa7;
    expect_access(first, 1, 1);
    expect_access(last, 0, 1);
    expect_access(last, 1, 0);

    require(grant_map(root, 0, 0, Read) && grant_map(root, 0, CodeFrame + 1, Read) &&
            grant_map(root, 0, ULLONG_MAX, Read), "invalid PFN accepted");
    require(grant_map(root, 0, 1, 0) && grant_map(root, 0, 1, Write) &&
            grant_map(root, 0, CodeFrame, Execute) && grant_map(root, 0, 1, Read | Execute) &&
            grant_map(root, 0, 1, Read | Write | Execute) && grant_map(root, 0, 1, Read | 8),
            "invalid mapping rights accepted");
    require(grant_map(root, Slots, 1, Read) && grant_map(root, UINT_MAX, 1, Read) &&
            grant_drop(root, Slots, 1) && grant_drop(root, UINT_MAX, 2) && grant_drop(root, 0, 0) &&
            grant_drop(root, Slots - 1, 2) && grant_drop(root, Slots - 1, UINT_MAX),
            "invalid arena range accepted");
    expect_access(first, 1, 1);
    require(*first == 0xa7 && *last == 0xa7, "denial or write probe damaged a live alias");

    require(!grant_drop(root, 0, 1), "dropping a live alias failed");
    expect_access(first, 0, 0);
    expect_access(first, 1, 0);
    require(*last == 0xa7, "dropping one alias damaged another");

    require(!grant_map(root, 0, CodeFrame, Read | Execute), "code grant failed");
    require(grant_map(root, 0, CodeFrame, Read | Write) &&
            grant_map(root, 0, CodeFrame, Read | Write | Execute), "writable code grant accepted");
    unsigned char patch = 0xcc;
    require(pwrite(root->code_fd, &patch, 1, 0) == -1 && errno == EPERM, "code frame seal is not enforced");
    expect_access(first, 0, 1);
    expect_access(first, 1, 0);
    require(((int (*)(void))first)() == 42, "sealed code did not return 42");

    require(!grant_drop(root, 0, Slots), "dropping the arena range failed");
    expect_access(first, 0, 0);
    expect_access(last, 1, 0);
    require_empty(root);
}

static void run_root(void *base)
{
    /* endbr64; mov eax,42; ret */
    static const unsigned char code[] = { 0xf3, 0x0f, 0x1e, 0xfa, 0xb8, 42, 0, 0, 0, 0xc3 };
    struct Root root = {
        .base = base,
        .data_fd = memfd_create("paging-data", MFD_CLOEXEC),
        .code_fd = memfd_create("paging-code", MFD_CLOEXEC | MFD_ALLOW_SEALING),
    };
    require(root.data_fd >= 0 && root.code_fd >= 0, "creating frame backing failed");
    require(ftruncate(root.data_fd, DataFrames * Page) == 0 && ftruncate(root.code_fd, Page) == 0,
            "sizing frame backing failed");
    require(pwrite(root.code_fd, code, sizeof(code), 0) == (ssize_t)sizeof(code) &&
            fcntl(root.code_fd, F_ADD_SEALS, F_SEAL_WRITE | F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_SEAL) == 0,
            "sealing the code frame failed");

    arm_run(&root);
    require_empty(&root);
    require(root.flushes >= 2, "arm did not flush twice");
    check_provider(&root);

    require(munmap(base, ArenaSize) == 0, "releasing the arena failed");
    require(close(root.code_fd) == 0 && close(root.data_fd) == 0, "closing frame backing failed");
}

int main(void)
{
    require(sysconf(_SC_PAGESIZE) == Page, "host page size is not 4096 bytes");
    /* Reserve once, so each new process starts with the same inaccessible VA range. */
    void *base = mmap(NULL, ArenaSize, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    require(base != MAP_FAILED, "reserving the arena failed");
    for (unsigned run = 0; run < 2; ++run) {
        pid_t child = fork();
        require(child >= 0, "forking a fresh root failed");
        if (!child) {
            run_root(base);
            return EXIT_SUCCESS;
        }
        int status;
        pid_t waited;
        do {
            waited = waitpid(child, &status, 0);
        } while (waited < 0 && errno == EINTR);
        require(waited == child && WIFEXITED(status) && WEXITSTATUS(status) == EXIT_SUCCESS,
                "fresh root failed");
        expect_access(base, 0, 0);
        expect_access((unsigned char *)base + (Slots - 1) * Page, 1, 0);
    }
    require(munmap(base, ArenaSize) == 0, "releasing the arena reservation failed");
    puts("paging: both isolated roots passed");
    return EXIT_SUCCESS;
}
