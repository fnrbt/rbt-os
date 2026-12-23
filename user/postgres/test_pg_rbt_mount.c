/* Host unit test for pg_rbt_mount: verifies PgBlockFs mounted at /pgdata
 * through rbt_posix + rbt_musl_syscall() bridge.
 *
 * Tests:
 *   1. CRUD (open, write, read, pread, pwrite, lseek, ftruncate, stat, fstat, unlink)
 *   2. rename (atomic A/B flip) and fsync
 *   3. mkdir, rmdir, and readdir / getdents64
 *   4. Persistence across unmount/remount over the same 64 MiB raw block buffer
 *   5. Steady-state 8 KiB overwrites produce meta_wr=0, flushes=0, and DMA hits
 *   6. PG17 bridge syscalls: setsid, flock, umask, getrusage, setitimer/getitimer/alarm,
 *      and synthetic /etc/passwd + /etc/group
 */
#define _POSIX_C_SOURCE 200112L
#include "pg_rbt_mount.h"
#include "../libc/rbt_musl_bridge.h"

#include <assert.h>
#include <inttypes.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

struct test_kdirent64_hdr {
    uint64_t d_ino;
    int64_t  d_off;
    uint16_t d_reclen;
    uint8_t  d_type;
} __attribute__((packed));

int main(void) {
    uint8_t *raw = (uint8_t *)calloc((size_t)PG_RBT_DEFAULT_DEV_BLOCKS, PGBLK_BLOCK_SIZE);
    assert(raw != NULL);

    pg_rbt_mount_t *mnt = (pg_rbt_mount_t *)calloc(1U, sizeof(pg_rbt_mount_t));
    assert(mnt != NULL);

    assert(pg_rbt_mount_init(mnt, raw, PG_RBT_DEFAULT_DEV_BLOCKS, true) == 0);

    rbt_posix_ctx_t posix;
    assert(rbt_posix_init(&posix, NULL) == 0);
    assert(pg_rbt_mount_attach(mnt, &posix, PG_RBT_DEFAULT_MOUNT_PATH) == 0);

    rbt_musl_bridge_cfg_t bcfg;
    memset(&bcfg, 0, sizeof(bcfg));
    bcfg.posix = &posix;
    bcfg.pid = 42;
    bcfg.uid = 1000U;
    bcfg.gid = 1000U;
    bcfg.umask = 022U;
    rbt_musl_bridge_init(&bcfg);

    /* 1. Bridge syscall checks for PG17 */
    assert(rbt_musl_syscall(112, 0, 0, 0, 0, 0, 0) == 42L); /* setsid */
    assert(rbt_musl_syscall(95, 077, 0, 0, 0, 0, 0) == 022L); /* umask */
    assert(rbt_musl_syscall(95, 022, 0, 0, 0, 0, 0) == 077L);
    uint8_t rusage[144];
    memset(rusage, 0xAA, sizeof(rusage));
    assert(rbt_musl_syscall(98, 0, (long)(uintptr_t)rusage, 0, 0, 0, 0) == 0L); /* getrusage */
    for (size_t i = 0U; i < sizeof(rusage); ++i) {
        assert(rusage[i] == 0U);
    }
    uint8_t itv_old[32], itv_new[32];
    memset(itv_old, 0x55, sizeof(itv_old));
    memset(itv_new, 0, sizeof(itv_new));
    assert(rbt_musl_syscall(38, 0, (long)(uintptr_t)itv_new, (long)(uintptr_t)itv_old, 0, 0, 0) == 0L); /* setitimer */
    for (size_t i = 0U; i < sizeof(itv_old); ++i) {
        assert(itv_old[i] == 0U);
    }
    memset(itv_old, 0x77, sizeof(itv_old));
    assert(rbt_musl_syscall(36, 0, (long)(uintptr_t)itv_old, 0, 0, 0, 0) == 0L); /* getitimer */
    assert(rbt_musl_syscall(37, 5, 0, 0, 0, 0, 0) == 0L); /* alarm */

    /* Synthetic /etc/passwd and /etc/group */
    long pfd = rbt_musl_syscall(257, -100, (long)(uintptr_t)"/etc/passwd", RBT_O_RDONLY, 0, 0, 0);
    assert(pfd >= 0);
    char pbuf[128];
    memset(pbuf, 0, sizeof(pbuf));
    long pn = rbt_musl_syscall(0, pfd, (long)(uintptr_t)pbuf, sizeof(pbuf) - 1U, 0, 0, 0);
    assert(pn > 0 && strstr(pbuf, "postgres:x:1000:1000:postgres:/pgdata:/bin/sh") != NULL);
    assert(rbt_musl_syscall(3, pfd, 0, 0, 0, 0, 0) == 0L);

    long gfd = rbt_musl_syscall(257, -100, (long)(uintptr_t)"/etc/group", RBT_O_RDONLY, 0, 0, 0);
    assert(gfd >= 0);
    memset(pbuf, 0, sizeof(pbuf));
    pn = rbt_musl_syscall(0, gfd, (long)(uintptr_t)pbuf, sizeof(pbuf) - 1U, 0, 0, 0);
    assert(pn > 0 && strstr(pbuf, "postgres:x:1000:postgres") != NULL);
    assert(rbt_musl_syscall(3, gfd, 0, 0, 0, 0, 0) == 0L);
    printf("  [PASS] PG17 bridge syscalls (setsid, umask, getrusage, itimer/alarm, /etc/passwd, /etc/group)\n");

    /* 2. mkdir, CRUD, flock, lseek, ftruncate, fsync, fstat, stat */
    assert(rbt_posix_mkdir(&posix, "/pgdata/base", 0700) == 0);
    assert(rbt_posix_mkdir(&posix, "/pgdata/base/16384", 0700) == 0);
    assert(rbt_posix_mkdir(&posix, "/pgdata/global", 0700) == 0);
    assert(rbt_posix_mkdir(&posix, "/pgdata/empty_dir", 0700) == 0);
    assert(rbt_posix_rmdir(&posix, "/pgdata/empty_dir") == 0);

    int fd = rbt_posix_open(&posix, "/pgdata/base/16384/16385", RBT_O_RDWR | RBT_O_CREAT, 0600);
    assert(fd >= 0);
    assert(rbt_musl_syscall(73, fd, 2, 0, 0, 0, 0) == 0L); /* flock(LOCK_EX) */
    assert(rbt_musl_syscall(73, 999, 2, 0, 0, 0, 0) == -EBADF);

    void *aligned = NULL;
    assert(posix_memalign(&aligned, 4096U, PGFS_BLCKSZ) == 0 && aligned != NULL);
    uint8_t *page = (uint8_t *)aligned;
    memset(page, 0x42, PGFS_BLCKSZ);

    /* Initial extend write: 2 pages (16 KiB). */
    assert(rbt_posix_pwrite(&posix, fd, page, PGFS_BLCKSZ, 0) == (int64_t)PGFS_BLCKSZ);
    assert(rbt_posix_pwrite(&posix, fd, page, PGFS_BLCKSZ, PGFS_BLCKSZ) == (int64_t)PGFS_BLCKSZ);

    /* Steady-state overwrite: MUST have meta_wr=0, flushes=0, dma_hits=1! */
    pg_rbt_mount_reset_stats(mnt);
    memset(page, 0x7A, PGFS_BLCKSZ);
    assert(rbt_posix_pwrite(&posix, fd, page, PGFS_BLCKSZ, 0) == (int64_t)PGFS_BLCKSZ);
    pg_rbt_io_stats_t st_io;
    pg_rbt_mount_get_stats(mnt, &st_io);
    assert(st_io.meta_write_blocks == 0ULL);
    assert(st_io.flushes == 0ULL);
    assert(st_io.data_write_blocks == PGFS_BLOCKS_PER_PAGE);
    assert(st_io.dma_hits == 1ULL);

    /* Verify pread direct DMA */
    pg_rbt_mount_reset_stats(mnt);
    memset(page, 0, PGFS_BLCKSZ);
    assert(rbt_posix_pread(&posix, fd, page, PGFS_BLCKSZ, 0) == (int64_t)PGFS_BLCKSZ);
    pg_rbt_mount_get_stats(mnt, &st_io);
    assert(st_io.meta_write_blocks == 0ULL);
    assert(st_io.dma_hits == 1ULL);
    for (size_t i = 0U; i < PGFS_BLCKSZ; ++i) {
        assert(page[i] == 0x7AU);
    }

    /* fsync syscall routes through rbt_posix_fsync -> pgfs_fsync -> blk_flush */
    pg_rbt_mount_reset_stats(mnt);
    assert(rbt_musl_syscall(74, fd, 0, 0, 0, 0, 0) == 0L); /* fsync */
    assert(rbt_musl_syscall(75, fd, 0, 0, 0, 0, 0) == 0L); /* fdatasync */
    pg_rbt_mount_get_stats(mnt, &st_io);
    assert(st_io.flushes == 2ULL);

    /* ftruncate + lseek + write + read */
    assert(rbt_posix_ftruncate(&posix, fd, PGFS_BLCKSZ) == 0);
    rbt_stat_t rst;
    assert(rbt_posix_fstat(&posix, fd, &rst) == 0 && rst.st_size == (int64_t)PGFS_BLCKSZ);
    assert(rbt_posix_lseek(&posix, fd, 0, RBT_SEEK_END) == (int64_t)PGFS_BLCKSZ);
    assert(rbt_posix_close(&posix, fd) == 0);
    printf("  [PASS] CRUD, flock, steady-state meta_wr=0, dma_hits, fsync/fdatasync\n");

    /* 3. Control file write + atomic rename + unlink + readdir + getdents64 */
    int cfd = rbt_posix_open(&posix, "/pgdata/global/pg_control.tmp", RBT_O_RDWR | RBT_O_CREAT, 0600);
    assert(cfd >= 0);
    const char *payload = "PG17-CONTROL-V1";
    assert(rbt_posix_write(&posix, cfd, payload, strlen(payload)) == (int64_t)strlen(payload));
    assert(rbt_posix_fsync(&posix, cfd) == 0);
    assert(rbt_posix_close(&posix, cfd) == 0);
    assert(rbt_posix_rename(&posix, "/pgdata/global/pg_control.tmp", "/pgdata/global/pg_control") == 0);
    assert(rbt_posix_stat(&posix, "/pgdata/global/pg_control.tmp", &rst) == -1);
    assert(rbt_posix_stat(&posix, "/pgdata/global/pg_control", &rst) == 0);
    assert(rst.st_size == (int64_t)strlen(payload));

    /* readdir via rbt_posix_list */
    rbt_dirent_t ents[16];
    uint64_t total = 0ULL;
    int64_t n = rbt_posix_list(&posix, "/pgdata", ents, 16, &total);
    assert(n == 2 && total == 2ULL); /* base, global */

    /* getdents64 via musl bridge */
    long dfd = rbt_musl_syscall(257, -100, (long)(uintptr_t)"/pgdata/global", RBT_O_RDONLY | RBT_O_DIRECTORY, 0, 0, 0);
    assert(dfd >= 0);
    uint8_t dbuf[512];
    long dn = rbt_musl_syscall(217, dfd, (long)(uintptr_t)dbuf, sizeof(dbuf), 0, 0, 0);
    assert(dn > 0);
    bool found_ctrl = false;
    size_t pos = 0U;
    while (pos < (size_t)dn) {
        struct test_kdirent64_hdr *h = (struct test_kdirent64_hdr *)(dbuf + pos);
        const char *name = (const char *)(dbuf + pos + sizeof(*h));
        if (strcmp(name, "pg_control") == 0) {
            found_ctrl = true;
        }
        pos += h->d_reclen;
    }
    assert(found_ctrl);
    assert(rbt_musl_syscall(3, dfd, 0, 0, 0, 0, 0) == 0L);

    /* Unlink test */
    int ufd = rbt_posix_open(&posix, "/pgdata/global/tmp_del", RBT_O_RDWR | RBT_O_CREAT, 0600);
    assert(ufd >= 0 && rbt_posix_close(&posix, ufd) == 0);
    assert(rbt_posix_unlink(&posix, "/pgdata/global/tmp_del") == 0);
    assert(rbt_posix_stat(&posix, "/pgdata/global/tmp_del", &rst) == -1);
    printf("  [PASS] rename, unlink, rmdir, readdir, getdents64\n");

    /* 4. Unmount & remount persistence over the exact same raw 64 MiB buffer */
    assert(pg_rbt_mount_remount(mnt) == 0);
    cfd = rbt_posix_open(&posix, "/pgdata/global/pg_control", RBT_O_RDONLY, 0);
    assert(cfd >= 0);
    char rbuf[64];
    memset(rbuf, 0, sizeof(rbuf));
    assert(rbt_posix_read(&posix, cfd, rbuf, sizeof(rbuf)) == (int64_t)strlen(payload));
    assert(strcmp(rbuf, payload) == 0);
    assert(rbt_posix_close(&posix, cfd) == 0);

    fd = rbt_posix_open(&posix, "/pgdata/base/16384/16385", RBT_O_RDONLY, 0);
    assert(fd >= 0);
    memset(page, 0, PGFS_BLCKSZ);
    assert(rbt_posix_pread(&posix, fd, page, PGFS_BLCKSZ, 0) == (int64_t)PGFS_BLCKSZ);
    for (size_t i = 0U; i < PGFS_BLCKSZ; ++i) {
        assert(page[i] == 0x7AU);
    }
    assert(rbt_posix_close(&posix, fd) == 0);
    printf("  [PASS] persistence across unmount/remount\n");

    assert(pg_rbt_mount_unmount(mnt) == 0);
    rbt_posix_destroy(&posix);
    free(aligned);
    free(mnt);
    free(raw);
    printf("ALL PG_RBT_MOUNT TESTS PASSED\n");
    return 0;
}
