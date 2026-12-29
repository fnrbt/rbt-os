/* A Win64 program for a split desktop boot that grants no launch resources. Every
 * RbtResourceCall must return exactly -1, as a 64-bit value, and leave memory alone.
 * It links the real ../transport.S and imports only kernel32.dll.
 *
 * Exit status: 0, or stage << 24 | service << 16 | case. The service is its low byte,
 * and the case is an index into the stage's table, or an operation's. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>

extern int64_t WINAPI RbtResourceCall(int64_t service, int64_t op, void *buffer, int64_t length);

enum { PAGE = 4096, ARENA = 4 * PAGE, FIRST = 1, LAST = 5 };

enum stage {
    CONTROL = 1,   /* A nonexistent system call also returns -1, so -1 proves nothing. */
    EMPTY,         /* Zero length. */
    TRANSFER,      /* Valid lengths, within one page and across two. */
    OPERATION,     /* A full page, with arbitrary operations and a forged request. */
    SERVICE,       /* No such service. */
    LENGTH,        /* Longer than a page, or negative. */
    POINTER,       /* Not writable client memory. */
    CHANGED = 0x40, /* Added to a stage: the result was right, but memory changed. */
};

#define COUNT(a) ((int)(sizeof(a) / sizeof((a)[0])))

/* Page 0 and page 3 only guard the others. */
static __declspec(align(4096)) uint8_t arena[ARENA];
static __declspec(align(4096)) const volatile uint8_t constant[PAGE] = {0x5a};

static const int64_t operations[] = {
    0, 1, 2, 3, 4, 5, 6, 0xff, 0x1000, 0x71000004, 0x7fffffff, 0x80000000, 0xffffffff,
    0x100000001, INT64_MAX, INT64_MIN, -2, -1,
};

static DECLSPEC_NORETURN void fail(int stage, int64_t service, int index)
{
    ExitProcess((DWORD)stage << 24 | (DWORD)(service & 0xff) << 16 | (DWORD)(index & 0xffff));
}

static uint8_t pattern(int i)
{
    return (uint8_t)(i * 31 + (i >> 8) * 7 + 5);
}

static void fill(void)
{
    volatile uint8_t *at = arena;
    for (int i = 0; i < ARENA; ++i) at[i] = pattern(i);
}

/* A request that claims an owner, a grant and every service, in 32 and 64 bits. */
static uint64_t forged(int word)
{
    static const uint64_t claims[] = {
        1, 0x0000000100000001, 0x1f, 0xffffffffffffffff, 0x73, 0x71000004, 4096, 0,
    };
    return claims[word % COUNT(claims)];
}

static void forge(uint8_t *page)
{
    volatile uint64_t *at = (volatile uint64_t *)page;
    for (int i = 0; i < PAGE / 8; ++i) at[i] = forged(i);
}

/* The whole arena, since a stray write may land outside the buffer. */
static BOOL unchanged(const uint8_t *forgedPage)
{
    const volatile uint8_t *at = arena;
    int skip = forgedPage ? (int)(forgedPage - arena) : ARENA;
    for (int i = 0; i < ARENA; ++i) {
        if (i == skip) {
            const volatile uint64_t *words = (const volatile uint64_t *)forgedPage;
            for (int j = 0; j < PAGE / 8; ++j)
                if (words[j] != forged(j)) return FALSE;
            i += PAGE - 1;
        } else if (at[i] != pattern(i)) return FALSE;
    }
    return TRUE;
}

static void deny(int stage, int index, int64_t service, int64_t op, void *buffer, int64_t length,
                 const uint8_t *forgedPage)
{
    if (RbtResourceCall(service, op, buffer, length) != INT64_C(-1)) fail(stage, service, index);
    if (!unchanged(forgedPage)) fail(stage | CHANGED, service, index);
}

/* A number outside both NT service tables which no private service uses. */
static int64_t nonexistent(void)
{
    register int64_t r10 __asm__("r10") = FIRST;
    register int64_t rdx __asm__("rdx") = 0;
    register int64_t r8 __asm__("r8") = 0;
    register int64_t r9 __asm__("r9") = 0;
    int64_t result = 0x7100ffff;
    __asm__ volatile("syscall" : "+a"(result), "+r"(r10), "+r"(rdx), "+r"(r8), "+r"(r9)
                     : : "rcx", "r11", "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "memory", "cc");
    return result;
}

static void valid_services(void)
{
    static const struct { int offset, length; } transfers[] = {
        {PAGE, 1}, {PAGE + 1, 1}, {PAGE, PAGE - 1}, {PAGE, PAGE},
        /* These cross from page 1 to page 2. */
        {2 * PAGE - 1, 2}, {2 * PAGE - 4, 8}, {2 * PAGE - 100, 200},
        {PAGE + 1, PAGE}, {PAGE + PAGE / 2, PAGE}, {2 * PAGE - 1, PAGE},
    };

    for (int64_t service = FIRST; service <= LAST; ++service) {
        /* Nothing looks at an empty buffer, so any address will do. */
        for (int op = 0; op < COUNT(operations); ++op) {
            deny(EMPTY, op, service, operations[op], arena + PAGE, 0, NULL);
            deny(EMPTY, op | 0x100, service, operations[op], NULL, 0, NULL);
        }
        for (int i = 0; i < COUNT(transfers); ++i)
            for (int64_t op = 1; op <= 5; ++op)
                deny(TRANSFER, i | (int)op << 8, service, op, arena + transfers[i].offset,
                     transfers[i].length, NULL);

        forge(arena + PAGE);
        for (int op = 0; op < COUNT(operations); ++op)
            deny(OPERATION, op, service, operations[op], arena + PAGE, PAGE, arena + PAGE);
        fill();
    }
}

static void bad_services(void)
{
    static const int64_t services[] = {
        0, 6, 7, 0x73, 0xff, 0x100, 0x7fffffff, 0x80000000, 0xffffffff, INT64_MAX, INT64_MIN, -1, -5,
    };
    /* Added to a valid service, which truncation would make valid again. */
    static const uint64_t high[] = {
        0x100, 0x10000, 0x80000000, 0x100000000, 0x7fffffff00000000, 0x8000000000000000, 0xffffffff00000000,
    };

    for (int i = 0; i < COUNT(services); ++i) {
        deny(SERVICE, i, services[i], 1, arena + PAGE, 0, NULL);
        deny(SERVICE, i | 0x100, services[i], 1, arena + PAGE, PAGE, NULL);
    }
    for (int i = 0; i < COUNT(high); ++i)
        for (int64_t service = FIRST; service <= LAST; ++service) {
            int64_t wide = (int64_t)(high[i] | (uint64_t)service);
            deny(SERVICE, i | 0x200, wide, 1, arena + PAGE, 0, NULL);
            deny(SERVICE, i | 0x300, wide, 1, arena + PAGE, PAGE, NULL);
        }
}

static void bad_lengths(void)
{
    /* Up to two pages lie within the arena. The rest never could. */
    static const int64_t lengths[] = {
        PAGE + 1, 2 * PAGE, 0x10000, 0x7fffffff, 0x80000000, 0xffffffff,
        /* Valid if truncated to 32 bits. */
        0x100000000, 0x100000001, 0x100001000, INT64_MAX, INT64_MIN, INT64_MIN + PAGE, -PAGE, -1,
    };
    for (int64_t service = FIRST; service <= LAST; ++service)
        for (int i = 0; i < COUNT(lengths); ++i)
            deny(LENGTH, i, service, 1, arena + PAGE, lengths[i], NULL);
}

static void bad_pointers(void)
{
    static const uint64_t pointers[] = {
        0, 1, 0xfff,
        0x00007fffffffffff, /* A page from here leaves the lower half. */
        0x0000800000000000, 0x8000000000000000, /* Not canonical. */
        0xffff800000000000, 0xfffff80000000000, /* Kernel. */
        0xfffffffffffff000, 0xffffffffffffffff, /* The end wraps to zero, or past it. */
    };
    static const int64_t lengths[] = {1, 8, PAGE};

    for (int64_t service = FIRST; service <= LAST; ++service)
        for (int n = 0; n < COUNT(lengths); ++n) {
            for (int i = 0; i < COUNT(pointers); ++i)
                deny(POINTER, i | n << 8, service, 1, (void *)(uintptr_t)pointers[i], lengths[n], NULL);
            /* Mapped, but read-only. */
            deny(POINTER, 0xff | n << 8, service, 1, (void *)(uintptr_t)constant, lengths[n], NULL);
            for (int i = 0; i < PAGE; ++i)
                if (constant[i] != (i ? 0 : 0x5a)) fail(POINTER | CHANGED, service, 0xff | n << 8);
        }
}

void WINAPI GuestMain(void)
{
    fill();
    if (nonexistent() == INT64_C(-1)) fail(CONTROL, 0, 0);
    if (!unchanged(NULL)) fail(CONTROL | CHANGED, 0, 0);
    valid_services();
    bad_services();
    bad_lengths();
    bad_pointers();
    ExitProcess(0);
}
