#define _GNU_SOURCE
#include "fixture.h"

#include <asm/prctl.h>
#include <errno.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <sys/uio.h>
#include <unistd.h>

struct Root {
    unsigned char *base;
    int frames;
    unsigned pfn[Slots];
    unsigned retargets;
};

void grant_fail(const char *reason)
{
    fprintf(stderr, "roots: %s\n", reason);
    exit(EXIT_FAILURE);
}

#define CHECK(x) do { if (!(x)) grant_fail(#x); } while (0)

void *grant_base(struct Root *root) { return root->base; }

int grant_map(struct Root *root, unsigned slot, unsigned long long pfn, unsigned rights)
{
    if (slot >= Slots || !pfn || pfn > MaxPfn ||
        (rights != GrantRead && rights != (GrantRead | GrantWrite)))
        return -1;
    if (slot >= AliasSlots) {
        /* Observers are fixed frame views. Only the fixture's parent observer is read-only. */
        if (pfn != slot - AliasSlots + 1 || (rights & GrantWrite && pfn == ParentRoot))
            return -1;
    } else if (pfn == ParentRoot || pfn == KernelA || pfn == KernelB) {
        return -1;
    }

    int prot = PROT_READ | ((rights & GrantWrite) ? PROT_WRITE : 0);
    void *mapped = mmap(root->base + slot * PageBytes, PageBytes, prot,
                        MAP_SHARED | MAP_FIXED, root->frames, (off_t)(pfn - 1) * PageBytes);
    if (mapped == MAP_FAILED)
        return -1;
    root->pfn[slot] = pfn;
    return 0;
}

int grant_drop(struct Root *root, unsigned slot, unsigned count)
{
    if (slot >= Slots || !count || count > Slots - slot)
        return -1;
    void *mapped = mmap(root->base + slot * PageBytes, count * PageBytes, PROT_NONE,
                        MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0);
    if (mapped == MAP_FAILED)
        return -1;
    memset(&root->pfn[slot], 0, count * sizeof(root->pfn[0]));
    return 0;
}

void grant_flush(struct Root *root)
{
    (void)root;
    /* mmap replaced the host translation synchronously, including stale TLB entries. */
    atomic_thread_fence(memory_order_seq_cst);
}

void roots_retarget(struct Root *root, unsigned slot, unsigned long long pfn)
{
    CHECK(slot == SystemSlots - 1 && root->pfn[slot] && root->pfn[slot] != pfn);
    /* Explicitly touch the old translation before replacing it at the same address. */
    (void)*(volatile unsigned char *)(root->base + slot * PageBytes);
    CHECK(!grant_map(root, slot, pfn, GrantRead | GrantWrite));
    ++root->retargets;
}

void roots_expect_guard(void *address)
{
    char byte;
    struct iovec to = { .iov_base = &byte, .iov_len = sizeof(byte) };
    struct iovec from = { .iov_base = address, .iov_len = sizeof(byte) };
    CHECK(process_vm_readv(getpid(), &to, 1, &from, 1, 0) == -1 && errno == EFAULT);
}

void roots_install_pcr(void *pcr)
{
    CHECK(syscall(SYS_arch_prctl, ARCH_SET_GS, pcr) == 0);
}

#define WINABI __attribute__((ms_abi))
WINABI void *HostWin_memcpy(void *dst, const void *src, size_t size) { return memcpy(dst, src, size); }
WINABI void *HostWin_memmove(void *dst, const void *src, size_t size) { return memmove(dst, src, size); }
WINABI void *HostWin_memset(void *dst, int c, size_t size) { return memset(dst, c, size); }

int main(void)
{
    const size_t size = Slots * PageBytes;
    CHECK(sysconf(_SC_PAGESIZE) == PageBytes);
    struct Root root = {
        .base = mmap(NULL, size, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0),
        .frames = memfd_create("logical-nt-roots", MFD_CLOEXEC),
    };
    CHECK(root.base != MAP_FAILED && root.frames >= 0);
    CHECK(ftruncate(root.frames, MaxPfn * PageBytes) == 0);

    /* Seed only the current root, which the platform then presents read-only. */
    unsigned char *seed = mmap(NULL, PageBytes, PROT_READ | PROT_WRITE, MAP_SHARED, root.frames, 0);
    CHECK(seed != MAP_FAILED);
    extern WINABI void roots_seed_parent(void *);
    roots_seed_parent(seed);
    CHECK(munmap(seed, PageBytes) == 0);

    unsigned long saved_gs;
    CHECK(syscall(SYS_arch_prctl, ARCH_GET_GS, &saved_gs) == 0);
    roots_run(&root);
    CHECK(syscall(SYS_arch_prctl, ARCH_SET_GS, saved_gs) == 0);
    CHECK(root.retargets == 6);
    for (unsigned slot = 0; slot < Slots; ++slot) {
        CHECK(!root.pfn[slot]);
        roots_expect_guard(root.base + slot * PageBytes);
    }
    CHECK(munmap(root.base, size) == 0);
    CHECK(close(root.frames) == 0);
    puts("roots: two native child roots, six warm-alias retargets, all grants reclaimed");
    return EXIT_SUCCESS;
}
