/* G: section windows, using the header that nls.c maps them with. Reads go to
 * a real sparse file, with data on both sides of 4 GiB.
 *
 *   cc -std=c11 -Wall -Wextra -Werror scripts/test_nt_game_window.c -o /tmp/test_nt_game_window
 *   /tmp/test_nt_game_window
 *
 * TMPDIR selects the filesystem, which must support sparse files. */
#define _GNU_SOURCE
#define _FILE_OFFSET_BITS 64
#include <errno.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <unistd.h>
#include "../harness/nt-host/engine/game_window.h"

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "%s:%d: failed: %s (errno %d)\n", __FILE__, __LINE__, #condition, errno); \
        exit(1); \
    } \
} while (0)

#define GIB4 (1LL << 32)
#define LBA 129u /* The file's extent does not start the volume. */
#define DATA (GIB4 - RGW_GRANULARITY)
#define LAST (GIB4 + 3LL * RGW_GRANULARITY)
#define DATA_END (LAST + RGW_GRANULARITY)
#define SIZE (LAST + 2 * RGW_PAGE + 10)

/* Never zero, and different in neighbouring sectors. */
static unsigned char pattern(long long offset)
{
    return (unsigned char)(1 + (offset + offset / RGW_SECTOR * 7) % 255);
}

static int create_media(void)
{
    const char *directory = getenv("TMPDIR");
    char path[PATH_MAX];
    int length = snprintf(path, sizeof(path), "%s/rbt-game-window-XXXXXX",
                          directory && *directory ? directory : "/tmp");
    CHECK(length > 0 && (size_t)length < sizeof(path));
    int fd = mkstemp(path);
    CHECK(fd >= 0);
    CHECK(!unlink(path));

    long long base = (long long)LBA * RGW_SECTOR;
    CHECK(!ftruncate(fd, base + DATA_END));
    unsigned char sector[RGW_SECTOR];
    for (long long at = DATA; at < DATA_END; at += RGW_SECTOR) {
        for (int i = 0; i < RGW_SECTOR; ++i) sector[i] = pattern(at + i);
        CHECK(pwrite(fd, sector, sizeof(sector), base + at) == (ssize_t)sizeof(sector));
    }
    return fd;
}

/* Plan, read and clear one window as nls.c does, then check every byte. */
static void check_view(int fd, long long size, long long start, rgw_u64 view, rgw_u32 length, rgw_u32 window)
{
    rgw_plan plan;
    CHECK(rgw_map(size, LBA, start, view, &plan) == RGW_OK);
    CHECK(plan.length == length);
    CHECK(plan.window == window);
    CHECK(plan.lba == LBA + start / RGW_SECTOR);
    CHECK(plan.sectors == (length + RGW_SECTOR - 1) / RGW_SECTOR);

    /* The guard page faults on any access past the window. */
    unsigned char *bytes = mmap(NULL, (size_t)window + RGW_PAGE, PROT_READ | PROT_WRITE,
                                MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(bytes != MAP_FAILED);
    CHECK(!mprotect(bytes + window, RGW_PAGE, PROT_NONE));
    memset(bytes, 0xa5, window);

    size_t count = (size_t)plan.sectors * RGW_SECTOR, done = 0;
    while (done < count) {
        ssize_t got = pread(fd, bytes + done, count - done, (off_t)plan.lba * RGW_SECTOR + (off_t)done);
        if (got < 0 && errno == EINTR) continue;
        CHECK(got > 0);
        done += (size_t)got;
    }
    /* The media really does have data after the section's maximum. */
    for (size_t i = length; i < count; ++i) CHECK(bytes[i] == pattern(start + (long long)i) && bytes[i]);

    rgw_zero_tail(bytes, plan.window, plan.length);
    CHECK(!mprotect(bytes, window, PROT_READ));
    for (rgw_u32 i = 0; i < window; ++i) {
        long long at = start + i;
        CHECK(bytes[i] == (i >= length || at < DATA ? 0 : pattern(at)));
    }
    CHECK(!munmap(bytes, (size_t)window + RGW_PAGE));
}

static void check_reject(rgw_status expected, long long size, rgw_u32 lba, long long start, rgw_u64 view)
{
    const rgw_plan before = {1, 2, 3, 4};
    rgw_plan plan = before;
    CHECK(rgw_map(size, lba, start, view, &plan) == expected);
    CHECK(!memcmp(&plan, &before, sizeof(plan)));
}

static void test_views(int fd)
{
    /* A 10-byte tail: the rest of its sector is file data, and must go. */
    check_view(fd, SIZE, LAST, 0, 2 * RGW_PAGE + 10, 3 * RGW_PAGE);
    check_view(fd, SIZE, LAST, 2 * RGW_PAGE + 10, 2 * RGW_PAGE + 10, 3 * RGW_PAGE);
    check_view(fd, SIZE, LAST, 2 * RGW_PAGE + 1, 2 * RGW_PAGE + 10, 3 * RGW_PAGE);
    check_view(fd, LAST + 10, LAST, 0, 10, RGW_PAGE);

    /* A short request still sees its whole last page. */
    check_view(fd, SIZE, LAST, 1, RGW_PAGE, RGW_PAGE);
    check_view(fd, SIZE, LAST, RGW_PAGE + 1, 2 * RGW_PAGE, 2 * RGW_PAGE);

    /* No tail, and a tail that starts on a sector boundary. */
    check_view(fd, LAST + 2 * RGW_PAGE, LAST, 0, 2 * RGW_PAGE, 2 * RGW_PAGE);
    check_view(fd, LAST + RGW_SECTOR, LAST, 0, RGW_SECTOR, RGW_PAGE);

    /* Zero means the rest of the section, not of the granule. */
    check_view(fd, SIZE, GIB4, 0, (rgw_u32)(SIZE - GIB4), (rgw_u32)(SIZE - GIB4) - 10 + RGW_PAGE);

    /* Across 4 GiB, and the largest window. */
    check_view(fd, SIZE, DATA, 2 * RGW_GRANULARITY, 2 * RGW_GRANULARITY, 2 * RGW_GRANULARITY);
    check_view(fd, SIZE, GIB4 + RGW_GRANULARITY - RGW_WINDOW_MAX, RGW_WINDOW_MAX, RGW_WINDOW_MAX, RGW_WINDOW_MAX);
}

static void test_rejects(void)
{
    check_reject(RGW_MISALIGNED, SIZE, LBA, LAST + 1, 1);
    check_reject(RGW_MISALIGNED, SIZE, LBA, LAST + RGW_SECTOR, 1);
    check_reject(RGW_MISALIGNED, SIZE, LBA, LAST + RGW_PAGE, 1);

    check_reject(RGW_RANGE, SIZE, LBA, LAST, SIZE - LAST + 1);
    check_reject(RGW_RANGE, SIZE, LBA, LAST, ULLONG_MAX);
    check_reject(RGW_RANGE, SIZE, LBA, SIZE, 0);
    check_reject(RGW_RANGE, SIZE, LBA, LAST + RGW_GRANULARITY, 0);
    check_reject(RGW_RANGE, SIZE, LBA, LLONG_MAX, 1);
    check_reject(RGW_RANGE, SIZE, LBA, -RGW_GRANULARITY, 1);
    check_reject(RGW_RANGE, SIZE, LBA, LLONG_MIN, 0);

    /* Inside the section, but more than one section can back. */
    check_reject(RGW_TOO_LARGE, SIZE, LBA, 0, RGW_WINDOW_MAX + 1ULL);
    check_reject(RGW_TOO_LARGE, SIZE, LBA, 0, 0);
    check_reject(RGW_TOO_LARGE, SIZE, LBA, 0, GIB4 + 1); /* Not one byte. */

    /* 2^32 sectors is the whole LBA space. */
    const long long limit = (1LL << 32) * RGW_SECTOR;
    rgw_plan plan;
    CHECK(rgw_map(limit, 0, limit - RGW_GRANULARITY, 0, &plan) == RGW_OK);
    CHECK(plan.lba == UINT_MAX - 127 && plan.sectors == 128);
    CHECK(rgw_map(10, UINT_MAX, 0, 0, &plan) == RGW_OK);
    CHECK(plan.lba == UINT_MAX && plan.sectors == 1);
    check_reject(RGW_EXTENT, limit + 1, 0, 0, 1);
    check_reject(RGW_EXTENT, limit - RGW_SECTOR + 1, 1, 0, 1);
    check_reject(RGW_EXTENT, RGW_SECTOR + 1, UINT_MAX, 0, 1);
    check_reject(RGW_EXTENT, LLONG_MAX, 0, 0, 1);
    check_reject(RGW_EXTENT, 0, LBA, 0, 0);
    check_reject(RGW_EXTENT, -1, LBA, 0, 0);
}

int main(void)
{
    int fd = create_media();
    test_views(fd);
    CHECK(!close(fd));
    test_rejects();
    puts("nt game window: PASS");
    return 0;
}
