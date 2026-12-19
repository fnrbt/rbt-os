#include "rtl.h"
#include <stdio.h>
#include <string.h>

/* The selected Wine tests are appended verbatim by run.sh. */
typedef unsigned char BYTE;
typedef ULONG *PULONG;
static _Alignas(ULONG) BYTE buff[256];
static RTL_BITMAP bm;
static unsigned assertions, failures;
#define ok(condition, ...) do { \
    ++assertions; \
    if (!(condition)) { \
        ++failures; \
        fprintf(stderr, "%s:%d: ", __func__, __LINE__); \
        fprintf(stderr, __VA_ARGS__); \
    } \
} while (0)
#define pRtlInitializeBitMap(bitmap, buffer, size) \
    RtlInitializeBitMap((bitmap), (ULONG *)(buffer), (size))
/* Wine's optional entry point checks are true for these linked exports. */
static void (*const pRtlSetAllBits)(PRTL_BITMAP) = RtlSetAllBits;
static void (*const pRtlClearAllBits)(PRTL_BITMAP) = RtlClearAllBits;
static void (*const pRtlSetBits)(PRTL_BITMAP, ULONG, ULONG) = RtlSetBits;
static void (*const pRtlClearBits)(PRTL_BITMAP, ULONG, ULONG) = RtlClearBits;
