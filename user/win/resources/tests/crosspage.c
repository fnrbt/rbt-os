/* A Win64 program for a split desktop boot that grants print and trust together:
 * opt/fsc/engine-print is the string RAW1, and opt/fsc/engine-trust is one DER root.
 * It uses a buffer like the one in Crypt32.fs, a whole page at offset 256 and so across
 * two pages, and does not touch it before the first call. A service that cannot reach
 * memory which is not mapped yet therefore fails here.
 * It links the real ../transport.S and imports only kernel32.dll.
 *
 * Exit status: 0, or stage << 24 | negative << 23 | the low 23 bits of the absolute value. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>

extern int64_t WINAPI RbtResourceCall(int64_t service, int64_t op, void *buffer, int64_t length);

enum { PAGE = 4096, OFFSET = 256, PRINT = 3, TRUST = 4, AVAILABLE = 1, INFO = 1 };

enum stage {
    PRINT_FULL = 1, /* Available takes no bytes, so a whole page must be -87. */
    PRINT_EMPTY,    /* The same request, well formed: 0. */
    INFO_RESULT,    /* Info must return 8. */
    INFO_VERSION,   /* Its version must be 1. The value is the version. */
    INFO_ROOTS,     /* Its root count must be 1. The value is the count. */
    /* Added to an INFO stage, which is otherwise the same failure before and after the fill: */
    CHANGED = 0x20, /* Info failed again after the fill, but differently. This is the second failure. */
    FILLED = 0x40,  /* Info worked after the fill. This is the first failure. */
};

struct failure { int stage; int64_t value; }; /* Stage 0: none. */

/* In .bss, and never initialized. */
static __declspec(align(4096)) uint8_t block[OFFSET + PAGE];

static DECLSPEC_NORETURN void fail(int stage, int64_t value)
{
    uint64_t size = value < 0 ? 0 - (uint64_t)value : (uint64_t)value;
    ExitProcess((DWORD)stage << 24 | (value < 0 ? 0x800000u : 0) | (DWORD)(size & 0x7fffff));
}

static uint32_t read32(int at)
{
    const volatile uint8_t *p = block + OFFSET + at;
    return p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24;
}

static struct failure info(void)
{
    int64_t result = RbtResourceCall(TRUST, INFO, block + OFFSET, PAGE);
    if (result != 8) return (struct failure){INFO_RESULT, result};
    uint32_t version = read32(0), roots = read32(4);
    if (version != 1) return (struct failure){INFO_VERSION, version};
    if (roots != 1) return (struct failure){INFO_ROOTS, roots};
    return (struct failure){0, 0};
}

void WINAPI GuestMain(void)
{
    int64_t result = RbtResourceCall(PRINT, AVAILABLE, block + OFFSET, PAGE);
    if (result != -87) fail(PRINT_FULL, result);
    result = RbtResourceCall(PRINT, AVAILABLE, block + OFFSET, 0);
    if (result != 0) fail(PRINT_EMPTY, result);

    struct failure first = info();
    if (first.stage) {
        /* Not a valid reply, so only the service can make the second attempt work. */
        volatile uint8_t *at = block + OFFSET;
        for (int i = 0; i < PAGE; ++i) at[i] = 0xa5;
        struct failure second = info();
        if (!second.stage) fail(first.stage | FILLED, first.value);
        if (second.stage != first.stage || second.value != first.value)
            fail(second.stage | CHANGED, second.value);
        fail(first.stage, first.value);
    }
    ExitProcess(0);
}
