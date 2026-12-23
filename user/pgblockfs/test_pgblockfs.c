/* Comprehensive host test suite for PgBlockFs.
 *
 * Tests:
 *   1. Format / mount / unmount / remount persistence over raw BlockLease-shaped RAM backend
 *   2. PostgreSQL relation workload (base/16384/16385): 8 KiB page write + random read,
 *      direct zero-copy DMA check, and strict assertion of ZERO metadata writes during
 *      steady-state overwrites
 *   3. PostgreSQL WAL recycling workload (pg_wal/000000010000000000000001 -> 00000002):
 *      assert 1 single contiguous 16 MiB extent, 0 metadata writes while filling, fsync,
 *      atomic rename, remount, and full integrity verification
 *   4. Small/unaligned control files (PG_VERSION, global/pg_control, postgresql.conf,
 *      pg_xact/0000), pgfs_readdir prefix scan, pgfs_ftruncate (shrink + grow), pgfs_unlink
 *   5. Crash recovery: corrupt/tear slot B superblock and slot B table mid-commit, remount,
 *      verify automatic fallback to valid slot A with zero data loss
 */
#define _POSIX_C_SOURCE 200112L
#include "pgblockfs.h"

#include <assert.h>
#include <inttypes.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define RAM_TOTAL_BLOCKS  16384ULL /* 64 MiB raw block volume (4 KiB blocks) */

typedef struct ram_io_stats {
    uint64_t data_read_blocks;
    uint64_t data_write_blocks;
    uint64_t meta_read_blocks;
    uint64_t meta_write_blocks;
    uint64_t read_ops;
    uint64_t write_ops;
    uint64_t flushes;
} ram_io_stats_t;

typedef struct ram_bdev {
    uint8_t       *storage;
    uint64_t       total_blocks;
    ram_io_stats_t stats;
    /* Optional pointer check to prove direct zero-copy DMA. */
    const void    *expected_dma_ptr;
    uint64_t       dma_hits;
} ram_bdev_t;

static void stats_reset(ram_bdev_t *b) {
    memset(&b->stats, 0, sizeof(b->stats));
    b->dma_hits = 0ULL;
}

static int ram_read_blocks(void *ctx, uint64_t lba, uint32_t count, void *buf) {
    ram_bdev_t *b = (ram_bdev_t *)ctx;
    if (lba + count > b->total_blocks) {
        return -1;
    }
    memcpy(buf, b->storage + lba * PGBLK_BLOCK_SIZE, (size_t)count * PGBLK_BLOCK_SIZE);
    b->stats.read_ops++;
    if (lba < PGFS_DATA_START_LBA) {
        b->stats.meta_read_blocks += count;
    } else {
        b->stats.data_read_blocks += count;
        if (b->expected_dma_ptr != NULL && buf == b->expected_dma_ptr) {
            b->dma_hits++;
        }
    }
    return 0;
}

static int ram_write_blocks(void *ctx, uint64_t lba, uint32_t count, const void *buf) {
    ram_bdev_t *b = (ram_bdev_t *)ctx;
    if (lba + count > b->total_blocks) {
        return -1;
    }
    memcpy(b->storage + lba * PGBLK_BLOCK_SIZE, buf, (size_t)count * PGBLK_BLOCK_SIZE);
    b->stats.write_ops++;
    if (lba < PGFS_DATA_START_LBA) {
        b->stats.meta_write_blocks += count;
    } else {
        b->stats.data_write_blocks += count;
        if (b->expected_dma_ptr != NULL && buf == b->expected_dma_ptr) {
            b->dma_hits++;
        }
    }
    return 0;
}

static int ram_flush(void *ctx) {
    ram_bdev_t *b = (ram_bdev_t *)ctx;
    b->stats.flushes++;
    return 0;
}

static uint64_t page_pattern(uint32_t seed, uint32_t page_idx, uint32_t word_idx) {
    uint64_t x = ((uint64_t)seed << 40) ^ ((uint64_t)page_idx << 16) ^ (uint64_t)word_idx;
    x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9ULL;
    x = (x ^ (x >> 27)) * 0x94D049BB133111EBULL;
    return x ^ (x >> 31);
}

static void fill_page(uint8_t *buf, uint32_t seed, uint32_t page_idx) {
    uint64_t *w = (uint64_t *)buf;
    for (uint32_t i = 0U; i < PGFS_BLCKSZ / sizeof(uint64_t); ++i) {
        w[i] = page_pattern(seed, page_idx, i);
    }
}

static bool verify_page(const uint8_t *buf, uint32_t seed, uint32_t page_idx) {
    const uint64_t *w = (const uint64_t *)buf;
    for (uint32_t i = 0U; i < PGFS_BLCKSZ / sizeof(uint64_t); ++i) {
        if (w[i] != page_pattern(seed, page_idx, i)) {
            return false;
        }
    }
    return true;
}

static void print_stats(const char *label, const ram_io_stats_t *s) {
    printf("  [I/O] %-34s data_rd=%4" PRIu64 " blk  data_wr=%4" PRIu64
           " blk  meta_wr=%4" PRIu64 " blk  flushes=%2" PRIu64 "\n",
           label, s->data_read_blocks, s->data_write_blocks,
           s->meta_write_blocks, s->flushes);
}

int main(void) {
    uint8_t *raw = (uint8_t *)calloc((size_t)RAM_TOTAL_BLOCKS, PGBLK_BLOCK_SIZE);
    assert(raw != NULL);

    ram_bdev_t bdev;
    memset(&bdev, 0, sizeof(bdev));
    bdev.storage = raw;
    bdev.total_blocks = RAM_TOTAL_BLOCKS;

    pgblk_dev_t dev;
    dev.ctx = &bdev;
    dev.block_size = PGBLK_BLOCK_SIZE;
    dev.total_blocks = RAM_TOTAL_BLOCKS;
    dev.read_blocks = ram_read_blocks;
    dev.write_blocks = ram_write_blocks;
    dev.flush = ram_flush;

    pgfs_t *fs = (pgfs_t *)calloc(1U, sizeof(pgfs_t));
    assert(fs != NULL);

    /* Aligned 8 KiB page buffer (simulates PostgreSQL shared_buffers slot). */
    void *aligned_mem = NULL;
    int prc = posix_memalign(&aligned_mem, 4096U, PGFS_BLCKSZ);
    assert(prc == 0 && aligned_mem != NULL);
    uint8_t *page = (uint8_t *)aligned_mem;

    printf("PgBlockFs test suite (64 MiB raw Block/1 RAM device, BLCKSZ=%u, data_start_lba=%" PRIu64 ")\n",
           PGFS_BLCKSZ, (uint64_t)PGFS_DATA_START_LBA);

    /* ----------------------------------------------------------------------
     * Test 1: Format, mount, unmount, remount persistence
     * ---------------------------------------------------------------------- */
    stats_reset(&bdev);
    assert(pgfs_format(fs, &dev) == PGFS_OK);
    assert(pgfs_generation(fs) == 1ULL);
    assert(pgfs_active_slot(fs) == 0U);
    assert(!pgfs_did_recover_fallback(fs));
    print_stats("format (slot A gen 1)", &bdev.stats);

    assert(pgfs_mkdir(fs, "base") == PGFS_OK);
    assert(pgfs_mkdir(fs, "base/16384") == PGFS_OK);
    assert(pgfs_mkdir(fs, "global") == PGFS_OK);
    assert(pgfs_mkdir(fs, "pg_wal") == PGFS_OK);
    assert(pgfs_mkdir(fs, "pg_xact") == PGFS_OK);
    assert(pgfs_unmount(fs) == PGFS_OK);

    assert(pgfs_mount(fs, &dev) == PGFS_OK);
    assert(pgfs_generation(fs) == 6ULL);
    assert(pgfs_active_slot(fs) == 1U);
    assert(!pgfs_did_recover_fallback(fs));
    printf("  [PASS] Test 1: format/mkdir/unmount/remount (gen=%" PRIu64 ", slot=%u)\n",
           pgfs_generation(fs), pgfs_active_slot(fs));

    /* ----------------------------------------------------------------------
     * Test 2: PostgreSQL relation workload (base/16384/16385)
     * ---------------------------------------------------------------------- */
    const uint32_t rel_pages = 32U; /* 256 KiB: crosses 64 KiB ext[0] into 1 MiB ext[1] */
    int rfd = pgfs_open(fs, "base/16384/16385", PGFS_O_RDWR | PGFS_O_CREAT);
    assert(rfd >= 0);

    /* Initial write: allocates 64 KiB ext[0] + 1 MiB ext[1]. */
    stats_reset(&bdev);
    for (uint32_t p = 0U; p < rel_pages; ++p) {
        fill_page(page, 0x1111U, p);
        assert(pgfs_pwrite(fs, rfd, page, PGFS_BLCKSZ, (uint64_t)p * PGFS_BLCKSZ) == (int64_t)PGFS_BLCKSZ);
    }
    print_stats("rel initial extend (32 x 8K)", &bdev.stats);

    pgfs_extent_info_t rei;
    assert(pgfs_file_extents(fs, "base/16384/16385", &rei) == PGFS_OK);
    assert(rei.extent_count == 2U); /* 64 KiB first + 1 MiB second */
    assert(rei.first_ext_blocks == PGFS_EXT_SMALL_BLOCKS);
    assert(rei.stride_blocks == PGFS_EXT_REL_BLOCKS);
    assert((rei.first_lba % PGFS_BLOCKS_PER_PAGE) == 0ULL);

    /* Steady-state random 8 KiB overwrites: MUST issue ZERO metadata writes & direct DMA! */
    stats_reset(&bdev);
    bdev.expected_dma_ptr = page;
    uint32_t perm[32] = {
        17, 3, 29, 0, 12, 24, 8, 31, 5, 19, 1, 27, 14, 22, 6, 30,
        10, 2, 25, 15, 4, 28, 9, 20, 13, 26, 7, 18, 11, 23, 16, 21
    };
    for (uint32_t i = 0U; i < rel_pages; ++i) {
        uint32_t p = perm[i];
        fill_page(page, 0x2222U, p);
        assert(pgfs_pwrite(fs, rfd, page, PGFS_BLCKSZ, (uint64_t)p * PGFS_BLCKSZ) == (int64_t)PGFS_BLCKSZ);
    }
    assert(bdev.stats.meta_write_blocks == 0ULL);
    assert(bdev.stats.flushes == 0ULL);
    assert(bdev.dma_hits == (uint64_t)rel_pages);
    print_stats("rel steady overwrite (ASSERT 0m)", &bdev.stats);

    /* Random 8 KiB direct DMA reads. */
    stats_reset(&bdev);
    bdev.expected_dma_ptr = page;
    for (uint32_t i = 0U; i < rel_pages; ++i) {
        uint32_t p = perm[rel_pages - 1U - i];
        memset(page, 0, PGFS_BLCKSZ);
        assert(pgfs_pread(fs, rfd, page, PGFS_BLCKSZ, (uint64_t)p * PGFS_BLCKSZ) == (int64_t)PGFS_BLCKSZ);
        assert(verify_page(page, 0x2222U, p));
    }
    assert(bdev.stats.meta_write_blocks == 0ULL);
    assert(bdev.dma_hits == (uint64_t)rel_pages);
    print_stats("rel random read (zero-copy DMA)", &bdev.stats);
    bdev.expected_dma_ptr = NULL;

    assert(pgfs_fsync(fs, rfd) == PGFS_OK);
    assert(pgfs_close(fs, rfd) == PGFS_OK);
    printf("  [PASS] Test 2: base/16384/16385 (extents=%u, steady meta_wr=0, dma_hits=%u/%u)\n",
           rei.extent_count, rel_pages, rel_pages);

    /* ----------------------------------------------------------------------
     * Test 3: WAL 16 MiB slab + fsync + atomic rename recycling + remount
     * ---------------------------------------------------------------------- */
    const uint64_t wal_bytes = 16ULL * 1024ULL * 1024ULL;
    const uint32_t wal_pages = (uint32_t)(wal_bytes / PGFS_BLCKSZ); /* 2048 */
    const char *wal1 = "pg_wal/000000010000000000000001";
    const char *wal2 = "pg_wal/000000010000000000000002";

    int wfd = pgfs_open(fs, wal1, PGFS_O_RDWR | PGFS_O_CREAT);
    assert(wfd >= 0);
    assert(pgfs_ftruncate(fs, wfd, wal_bytes) == PGFS_OK);

    pgfs_extent_info_t wei;
    assert(pgfs_file_extents(fs, wal1, &wei) == PGFS_OK);
    assert(wei.extent_count == 1U);
    assert(wei.first_ext_blocks == PGFS_EXT_WAL_BLOCKS); /* 4096 * 4K = 16 MiB */
    assert(wei.allocated_blocks == PGFS_EXT_WAL_BLOCKS);
    assert((wei.first_lba % PGFS_BLOCKS_PER_PAGE) == 0ULL);

    stats_reset(&bdev);
    bdev.expected_dma_ptr = page;
    for (uint32_t p = 0U; p < wal_pages; ++p) {
        fill_page(page, 0xCAFEU, p);
        assert(pgfs_pwrite(fs, wfd, page, PGFS_BLCKSZ, (uint64_t)p * PGFS_BLCKSZ) == (int64_t)PGFS_BLCKSZ);
    }
    assert(bdev.stats.meta_write_blocks == 0ULL);
    assert(bdev.stats.flushes == 0ULL);
    assert(bdev.stats.data_write_blocks == PGFS_EXT_WAL_BLOCKS);
    assert(bdev.dma_hits == (uint64_t)wal_pages);
    print_stats("WAL 16MiB fill (ASSERT 0m)", &bdev.stats);
    bdev.expected_dma_ptr = NULL;

    assert(pgfs_fsync(fs, wfd) == PGFS_OK);
    assert(pgfs_close(fs, wfd) == PGFS_OK);

    stats_reset(&bdev);
    assert(pgfs_rename(fs, wal1, wal2) == PGFS_OK);
    print_stats("WAL atomic rename (A/B flip)", &bdev.stats);

    pgfs_stat_t wst;
    assert(pgfs_stat(fs, wal1, &wst) == -PGFS_ENOENT);
    assert(pgfs_stat(fs, wal2, &wst) == PGFS_OK);
    assert(wst.size == wal_bytes && wst.extent_count == 1U);

    assert(pgfs_unmount(fs) == PGFS_OK);
    assert(pgfs_mount(fs, &dev) == PGFS_OK);

    wfd = pgfs_open(fs, wal2, PGFS_O_RDONLY);
    assert(wfd >= 0);
    for (uint32_t p = 0U; p < wal_pages; ++p) {
        memset(page, 0, PGFS_BLCKSZ);
        assert(pgfs_pread(fs, wfd, page, PGFS_BLCKSZ, (uint64_t)p * PGFS_BLCKSZ) == (int64_t)PGFS_BLCKSZ);
        assert(verify_page(page, 0xCAFEU, p));
    }
    assert(pgfs_close(fs, wfd) == PGFS_OK);
    printf("  [PASS] Test 3: WAL 16 MiB (1 contiguous extent @ LBA %" PRIu64 ", 0 meta_wr on fill, renamed+verified)\n",
           wei.first_lba);

    /* ----------------------------------------------------------------------
     * Test 4: Small/unaligned control files, readdir, ftruncate, unlink
     * ---------------------------------------------------------------------- */
    const char *pg_ver = "17\n";
    int fd = pgfs_open(fs, "PG_VERSION", PGFS_O_RDWR | PGFS_O_CREAT);
    assert(fd >= 0);
    assert(pgfs_pwrite(fs, fd, pg_ver, 3U, 0U) == 3);
    assert(pgfs_close(fs, fd) == PGFS_OK);

    const char *pg_conf = "listen_addresses = '*'\nport = 5432\nshared_buffers = 128MB\n";
    fd = pgfs_open(fs, "postgresql.conf", PGFS_O_RDWR | PGFS_O_CREAT);
    assert(fd >= 0);
    assert(pgfs_pwrite(fs, fd, pg_conf, strlen(pg_conf), 0U) == (int64_t)strlen(pg_conf));
    assert(pgfs_close(fs, fd) == PGFS_OK);

    uint8_t ctrl[8192];
    for (size_t i = 0U; i < sizeof(ctrl); ++i) {
        ctrl[i] = (uint8_t)((i * 37U + 13U) & 0xFFU);
    }
    fd = pgfs_open(fs, "global/pg_control.tmp", PGFS_O_RDWR | PGFS_O_CREAT);
    assert(fd >= 0);
    assert(pgfs_pwrite(fs, fd, ctrl, sizeof(ctrl), 0U) == (int64_t)sizeof(ctrl));
    /* Unaligned overwrite in middle of control file. */
    const uint8_t patch[13] = { 0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
    assert(pgfs_pwrite(fs, fd, patch, sizeof(patch), 123U) == (int64_t)sizeof(patch));
    memcpy(ctrl + 123U, patch, sizeof(patch));
    assert(pgfs_fsync(fs, fd) == PGFS_OK);
    assert(pgfs_close(fs, fd) == PGFS_OK);
    assert(pgfs_rename(fs, "global/pg_control.tmp", "global/pg_control") == PGFS_OK);

    /* Unaligned multi-block write/read across 4 KiB boundary in pg_xact/0000. */
    uint8_t xact[5000];
    for (size_t i = 0U; i < sizeof(xact); ++i) {
        xact[i] = (uint8_t)(0x55U ^ (i & 0xFFU));
    }
    fd = pgfs_open(fs, "pg_xact/0000", PGFS_O_RDWR | PGFS_O_CREAT);
    assert(fd >= 0);
    assert(pgfs_pwrite(fs, fd, xact, sizeof(xact), 777U) == (int64_t)sizeof(xact));
    uint8_t xact_rd[5000];
    memset(xact_rd, 0, sizeof(xact_rd));
    assert(pgfs_pread(fs, fd, xact_rd, sizeof(xact_rd), 777U) == (int64_t)sizeof(xact_rd));
    assert(memcmp(xact_rd, xact, sizeof(xact)) == 0);
    /* Shrink then verify size + tail zeroing on re-grow. */
    assert(pgfs_ftruncate(fs, fd, 1000U) == PGFS_OK);
    pgfs_stat_t xst;
    assert(pgfs_fstat(fs, fd, &xst) == PGFS_OK && xst.size == 1000U);
    assert(pgfs_ftruncate(fs, fd, 2000U) == PGFS_OK);
    uint8_t tail_chk[1000];
    assert(pgfs_pread(fs, fd, tail_chk, sizeof(tail_chk), 1000U) == (int64_t)sizeof(tail_chk));
    for (size_t i = 0U; i < sizeof(tail_chk); ++i) {
        assert(tail_chk[i] == 0U);
    }
    assert(pgfs_close(fs, fd) == PGFS_OK);

    /* Verify PG_VERSION & global/pg_control. */
    char vbuf[16];
    memset(vbuf, 0, sizeof(vbuf));
    fd = pgfs_open(fs, "PG_VERSION", PGFS_O_RDONLY);
    assert(fd >= 0);
    assert(pgfs_pread(fs, fd, vbuf, sizeof(vbuf), 0U) == 3);
    assert(strcmp(vbuf, pg_ver) == 0);
    assert(pgfs_close(fs, fd) == PGFS_OK);

    uint8_t ctrl_rd[8192];
    memset(ctrl_rd, 0, sizeof(ctrl_rd));
    fd = pgfs_open(fs, "global/pg_control", PGFS_O_RDONLY);
    assert(fd >= 0);
    assert(pgfs_pread(fs, fd, ctrl_rd, sizeof(ctrl_rd), 0U) == (int64_t)sizeof(ctrl_rd));
    assert(memcmp(ctrl_rd, ctrl, sizeof(ctrl)) == 0);
    assert(pgfs_close(fs, fd) == PGFS_OK);

    /* Readdir prefix scans. */
    pgfs_dirent_t ents[32];
    size_t nents = 0U;
    assert(pgfs_readdir(fs, "", ents, 32U, &nents) == PGFS_OK);
    assert(nents == 6U); /* base, global, pg_wal, pg_xact, PG_VERSION, postgresql.conf */

    assert(pgfs_readdir(fs, "pg_wal", ents, 32U, &nents) == PGFS_OK);
    assert(nents == 1U && strcmp(ents[0].name, "000000010000000000000002") == 0);

    /* Unlink temporary file test. */
    fd = pgfs_open(fs, "pg_wal/temp_unlink", PGFS_O_RDWR | PGFS_O_CREAT);
    assert(fd >= 0);
    assert(pgfs_pwrite(fs, fd, "abc", 3U, 0U) == 3);
    assert(pgfs_unlink(fs, "pg_wal/temp_unlink") == -PGFS_EBUSY); /* Open fd guard */
    assert(pgfs_close(fs, fd) == PGFS_OK);
    assert(pgfs_unlink(fs, "pg_wal/temp_unlink") == PGFS_OK);
    assert(pgfs_stat(fs, "pg_wal/temp_unlink", &xst) == -PGFS_ENOENT);
    printf("  [PASS] Test 4: control files, unaligned RMW, readdir, ftruncate, unlink\n");

    /* ----------------------------------------------------------------------
     * Test 5: Crash recovery — tear/corrupt slot B mid-commit, fall back to A
     * ---------------------------------------------------------------------- */
    /* Ensure latest committed generation is in slot A (0). */
    if (pgfs_active_slot(fs) != 0U) {
        assert(pgfs_mkdir(fs, "tmp_flip_dir") == PGFS_OK);
    }
    uint64_t safe_gen_a = pgfs_generation(fs);
    assert(pgfs_active_slot(fs) == 0U);

    /* Perform one more commit to land gen+1 in slot B (1). */
    fd = pgfs_open(fs, "lost_on_crash.txt", PGFS_O_RDWR | PGFS_O_CREAT);
    assert(fd >= 0);
    assert(pgfs_close(fs, fd) == PGFS_OK);
    assert(pgfs_active_slot(fs) == 1U);
    assert(pgfs_generation(fs) == safe_gen_a + 1ULL);
    assert(pgfs_unmount(fs) == PGFS_OK);

    /* Save clean slot B superblock, test (5a) torn slot B table CRC, then (5b) torn slot B SB CRC. */
    uint8_t saved_sb_b[PGBLK_BLOCK_SIZE];
    memcpy(saved_sb_b, raw + PGFS_SB_SLOT_B_LBA * PGBLK_BLOCK_SIZE, PGBLK_BLOCK_SIZE);

    /* (5a) Corrupt a byte inside Table Slot B (SB B itself still looks valid!). */
    raw[PGFS_TABLE_SLOT_B_LBA * PGBLK_BLOCK_SIZE + 123U] ^= 0xFFU;
    assert(pgfs_mount(fs, &dev) == PGFS_OK);
    assert(pgfs_did_recover_fallback(fs));
    assert(pgfs_active_slot(fs) == 0U);
    assert(pgfs_generation(fs) == safe_gen_a);
    assert(pgfs_stat(fs, "global/pg_control", &xst) == PGFS_OK && xst.size == sizeof(ctrl));
    assert(pgfs_stat(fs, "base/16384/16385", &xst) == PGFS_OK && xst.size == (uint64_t)rel_pages * PGFS_BLCKSZ);
    assert(pgfs_stat(fs, wal2, &xst) == PGFS_OK && xst.size == wal_bytes);
    assert(pgfs_unmount(fs) == PGFS_OK);

    /* (5b) Corrupt Slot B superblock itself (bad CRC32C). */
    memcpy(raw + PGFS_SB_SLOT_B_LBA * PGBLK_BLOCK_SIZE, saved_sb_b, PGBLK_BLOCK_SIZE);
    raw[PGFS_SB_SLOT_B_LBA * PGBLK_BLOCK_SIZE + 16U] ^= 0x5AU;
    assert(pgfs_mount(fs, &dev) == PGFS_OK);
    assert(pgfs_did_recover_fallback(fs));
    assert(pgfs_active_slot(fs) == 0U);
    assert(pgfs_generation(fs) == safe_gen_a);

    /* Verify zero data loss in relation & WAL after recovery. */
    rfd = pgfs_open(fs, "base/16384/16385", PGFS_O_RDONLY);
    assert(rfd >= 0);
    for (uint32_t p = 0U; p < rel_pages; ++p) {
        assert(pgfs_pread(fs, rfd, page, PGFS_BLCKSZ, (uint64_t)p * PGFS_BLCKSZ) == (int64_t)PGFS_BLCKSZ);
        assert(verify_page(page, 0x2222U, p));
    }
    assert(pgfs_close(fs, rfd) == PGFS_OK);

    fd = pgfs_open(fs, "global/pg_control", PGFS_O_RDONLY);
    assert(fd >= 0);
    assert(pgfs_pread(fs, fd, ctrl_rd, sizeof(ctrl_rd), 0U) == (int64_t)sizeof(ctrl_rd));
    assert(memcmp(ctrl_rd, ctrl, sizeof(ctrl)) == 0);
    assert(pgfs_close(fs, fd) == PGFS_OK);

    assert(pgfs_unmount(fs) == PGFS_OK);
    printf("  [PASS] Test 5: crash recovery (torn table B + torn SB B -> clean fallback to slot A gen=%" PRIu64 ")\n",
           safe_gen_a);

    free(aligned_mem);
    free(fs);
    free(raw);
    printf("ALL PGBLOCKFS TESTS PASSED\n");
    return 0;
}
