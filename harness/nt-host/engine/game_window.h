#pragma once
/* Views of G: sections: bounds, the exact sectors to read, and the zero tail.
 *
 * Portable, freestanding C that needs only memset. The caller owns the memory,
 * the transfer, the protection checks and the mapping. Shared by nls.c and
 * scripts/test_nt_game_window.c. */
#include <string.h>

typedef unsigned int rgw_u32;
typedef unsigned long long rgw_u64;

enum {
    RGW_SECTOR = 512,
    RGW_PAGE = 4096,
    RGW_GRANULARITY = 65536,
    /* The projection port backs at most 4096 pages per section. */
    RGW_WINDOW_MAX = 4096 * RGW_PAGE,
};

typedef enum {
    RGW_OK,
    RGW_EXTENT,     /* The section is empty, or a sector has no 32-bit LBA. */
    RGW_RANGE,      /* The view is not inside the section. */
    RGW_MISALIGNED, /* The offset is not on an allocation boundary. */
    RGW_TOO_LARGE,  /* The view needs more pages than one section can have. */
} rgw_status;

typedef struct {
    rgw_u32 lba, sectors; /* The transfer. It always fits in the window. */
    rgw_u32 length;       /* Section bytes in the window; zeroes follow. */
    rgw_u32 window;       /* Whole pages. */
} rgw_plan;

static inline int rgw_extent_valid(long long size, rgw_u32 lba)
{
    return size > 0 && ((rgw_u64)size + RGW_SECTOR - 1) / RGW_SECTOR <= (1ULL << 32) - lba;
}

/* size is the section's maximum, which can be less than the file's length.
 * A zero view asks for the rest of the section. Fills plan only on success. */
static inline rgw_status rgw_map(long long size, rgw_u32 lba, long long start, rgw_u64 view, rgw_plan *plan)
{
    rgw_u64 remaining;
    if (!rgw_extent_valid(size, lba)) return RGW_EXTENT;
    if (start < 0 || start >= size) return RGW_RANGE;
    if (start & (RGW_GRANULARITY - 1)) return RGW_MISALIGNED;

    /* Compare against the remainder, so that no sum can overflow. */
    remaining = (rgw_u64)(size - start);
    if (!view) view = remaining;
    if (view > remaining) return RGW_RANGE;
    if (view > RGW_WINDOW_MAX) return RGW_TOO_LARGE;

    /* The rest of the last page is visible too. It holds file bytes up to
     * the section's maximum, and zeroes after that. */
    plan->window = ((rgw_u32)view + RGW_PAGE - 1) / RGW_PAGE * RGW_PAGE;
    plan->length = plan->window < remaining ? plan->window : (rgw_u32)remaining;
    plan->lba = lba + (rgw_u32)(start / RGW_SECTOR);
    plan->sectors = (plan->length + RGW_SECTOR - 1) / RGW_SECTOR;
    return RGW_OK;
}

/* Clears everything after the first length bytes, including what a partial
 * last sector brought in from beyond the section. */
static inline void rgw_zero_tail(void *view, rgw_u64 size, rgw_u64 length)
{
    memset((unsigned char *)view + length, 0, size - length);
}
