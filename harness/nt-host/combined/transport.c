#include "platform.h"

#define CHECK(x) do { if (!(x)) grant_fail(#x); } while (0)
#define APERTURE_BASE 0x8004000000ULL
#define WINABI __attribute__((ms_abi))

enum { ApertureSlots = 300, FrameCount = 32, Vacant = 0, Revoked = FrameCount + 1 };

struct Root {
    /* A live slot contains its PFN. Revoked marks an acknowledged drop. */
    unsigned char slots[ApertureSlots];
};

static struct Root image_root;

WINABI struct Root *open_root(void)
{
    return &image_root;
}

static LONG64 request(unsigned word)
{
    LONG64 result;
    __asm__ volatile("syscall" : "=a"(result) : "a"(0x66ULL), "D"((ULONG64)word)
                     : "rcx", "r11", "memory", "cc");
    return result;
}

#ifdef HOST_NATIVE_PROCESS
void report(unsigned word)
{
    CHECK(word <= 0xffffff && !request(0x0c000000 | word));
}
void rendezvous(void) { CHECK(!request(0x0d000000)); }
#endif

ROOTS_SYSV void grant_fail(const char *reason)
{
#ifdef HOST_NATIVE_PROCESS
    /* Numeric component-local diagnostic, not a pointer to dereference. */
    request(0x0c000000 | ((ULONG_PTR)reason & 0xffffff));
#else
    (void)reason;
#endif
    __asm__ volatile("syscall; ud2" : : "a"(0x62ULL), "D"(91ULL)
                     : "rcx", "r11", "memory", "cc");
    __builtin_unreachable();
}

ROOTS_SYSV void *grant_base(struct Root *root)
{
    (void)root;
    return (void *)APERTURE_BASE;
}

ROOTS_SYSV int grant_map(struct Root *root, unsigned slot, unsigned long long pfn, unsigned rights)
{
    if (slot >= ApertureSlots || !pfn || pfn > FrameCount ||
        (rights != GrantRead && rights != (GrantRead | GrantWrite)))
        return -1;
    if (request((rights << 24) | ((unsigned)pfn << 12) | slot) != 0)
        return -1;
    root->slots[slot] = (unsigned char)pfn;
    return 0;
}

static int is_live(unsigned state)
{
    return state != Vacant && state != Revoked;
}

ROOTS_SYSV int grant_drop(struct Root *root, unsigned slot, unsigned count)
{
    if (slot >= ApertureSlots || !count || count > ApertureSlots - slot)
        return -1;
    const unsigned end = slot + count;
    while (slot < end) {
        if (!is_live(root->slots[slot])) {
            ++slot;
            continue;
        }
        unsigned first = slot++;
        while (slot < end && is_live(root->slots[slot]))
            ++slot;
        /* The port only accepts ranges whose slots are all live. */
        if (request(0x02000000u | ((slot - first) << 12) | first) != 0)
            return -1;
        for (; first < slot; ++first)
            root->slots[first] = Revoked;
    }
    return 0;
}

ROOTS_SYSV void grant_flush(struct Root *root)
{
    (void)root;
    /* The port updates translations before replying; order the guest's accesses. */
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
}

ROOTS_SYSV void roots_retarget(struct Root *root, unsigned slot, unsigned long long pfn)
{
    CHECK(slot < ApertureSlots && is_live(root->slots[slot]) && root->slots[slot] != pfn);
    /* Warm the old translation before asking the port to replace it. */
    (void)((const volatile unsigned char *)grant_base(root))[slot * PageBytes];
    CHECK(grant_map(root, slot, pfn, GrantRead | GrantWrite) == 0);
}

ROOTS_SYSV void roots_expect_guard(void *address)
{
    ULONG_PTR offset = (ULONG_PTR)address - APERTURE_BASE;
    CHECK(offset < ApertureSlots * PageBytes && image_root.slots[offset / PageBytes] == Revoked);
}

WINABI void finish(unsigned mode)
{
    CHECK(request(0x0f000000u | mode) == 0);
}

WINABI void arm_faults(void)
{
    CHECK(request(0x0e000000u) == 0);
}

WINABI void *HostWin_memcpy(void *dst, const void *src, SIZE_T size)
{
    void *out = dst;
    __asm__ volatile("rep movsb" : "+D"(out), "+S"(src), "+c"(size) : : "memory");
    return dst;
}

WINABI void *HostWin_memset(void *dst, int value, SIZE_T size)
{
    void *out = dst;
    __asm__ volatile("rep stosb" : "+D"(out), "+c"(size) : "a"((unsigned char)value) : "memory");
    return dst;
}

WINABI void *HostWin_memmove(void *dst, const void *src, SIZE_T size)
{
    ULONG_PTR delta = (ULONG_PTR)dst - (ULONG_PTR)src;
    if (!delta || !size)
        return dst;
    if (delta >= size)
        return HostWin_memcpy(dst, src, size);

    /* Copy backwards without setting DF across a possible page fault. */
    volatile unsigned char *out = dst;
    const unsigned char *in = src;
    do {
        --size;
        out[size] = in[size];
    } while (size);
    return dst;
}
