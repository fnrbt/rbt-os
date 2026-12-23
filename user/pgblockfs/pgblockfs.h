/* PgBlockFs: dumb, zero-cache, zero-journal, 8 KiB-aligned, A/B double-buffered
 * flat-extent block filesystem for PostgreSQL PGDATA over a raw BlockLease/Block/1
 * shaped device.
 *
 * Pure freestanding-friendly C11: zero raw syscalls, zero heap allocation,
 * zero libc file I/O dependencies.
 */
#ifndef PGBLOCKFS_H
#define PGBLOCKFS_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* --------------------------------------------------------------------------
 * Geometry & on-disk layout constants
 * -------------------------------------------------------------------------- */

#define PGBLK_BLOCK_SIZE          4096U       /* Matches rbt-os BlockLease / Block/1 */
#define PGFS_BLCKSZ               8192U       /* PostgreSQL 8 KiB page granularity */
#define PGFS_BLOCKS_PER_PAGE      (PGFS_BLCKSZ / PGBLK_BLOCK_SIZE) /* 2 */

#define PGFS_SB_MAGIC             0x0031464B4C424750ULL /* "PGBLKF1\0" */
#define PGFS_SB_VERSION           1U

/* Fixed on-disk metadata layout (little-endian, 4 KiB blocks):
 *   LBA 0:                    Superblock slot A
 *   LBA 1:                    Superblock slot B
 *   LBA 2 .. 33:              Flat file/extent table slot A (128 KiB)
 *   LBA 34 .. 65:             Flat file/extent table slot B (128 KiB)
 *   LBA 66 .. total_blocks-1: 8 KiB-aligned data extent pool
 */
#define PGFS_SB_SLOT_A_LBA        0ULL
#define PGFS_SB_SLOT_B_LBA        1ULL
#define PGFS_TABLE_BLOCKS         64U         /* 64 * 4096 = 262144 bytes */
#define PGFS_TABLE_SLOT_A_LBA     2ULL
#define PGFS_TABLE_SLOT_B_LBA     (PGFS_TABLE_SLOT_A_LBA + PGFS_TABLE_BLOCKS)
#define PGFS_DATA_START_LBA       (PGFS_TABLE_SLOT_B_LBA + PGFS_TABLE_BLOCKS) /* 130 (even = 8 KiB aligned) */

#define PGFS_MAX_FILES            512U
#define PGFS_MAX_FDS              128U
#define PGFS_MAX_PATH             128U        /* Includes NUL terminator */
#define PGFS_MAX_EXTENTS_PER_FILE 80U
#define PGFS_MAX_FREE_RANGES      512U

/* Coarse extent sizes (in 4 KiB blocks; all even / 8 KiB-aligned powers of 2). */
#define PGFS_EXT_SMALL_BLOCKS     16U         /* 64 KiB */
#define PGFS_EXT_REL_BLOCKS       256U        /* 1 MiB */
#define PGFS_EXT_WAL_BLOCKS       4096U       /* 16 MiB */

/* Record flags */
#define PGFS_REC_IN_USE           (1U << 0)
#define PGFS_REC_DIR              (1U << 1)

/* File class tags */
#define PGFS_CLASS_SMALL          0U          /* Control files, configs, pg_xact, archive_status */
#define PGFS_CLASS_RELATION       1U          /* base/..., global/... relations: 64 KiB first, 1 MiB stride */
#define PGFS_CLASS_WAL            2U          /* pg_wal/<segment>: 16 MiB contiguous slabs */

/* Open flags (POSIX-shaped) */
#define PGFS_O_RDONLY             0x0000
#define PGFS_O_WRONLY             0x0001
#define PGFS_O_RDWR               0x0002
#define PGFS_O_ACCMODE            0x0003
#define PGFS_O_CREAT              0x0040
#define PGFS_O_EXCL               0x0080
#define PGFS_O_TRUNC              0x0200

/* Status / error codes (returned negated by API functions) */
#define PGFS_OK                   0
#define PGFS_ENOENT               2
#define PGFS_EIO                  5
#define PGFS_EBADF                9
#define PGFS_EACCES               13
#define PGFS_EBUSY                16
#define PGFS_EEXIST               17
#define PGFS_ENOTDIR              20
#define PGFS_EISDIR               21
#define PGFS_EINVAL               22
#define PGFS_EMFILE               24
#define PGFS_ENOSPC               28
#define PGFS_ENAMETOOLONG         36
#define PGFS_ENOTEMPTY            39
#define PGFS_ECORRUPT             117

/* --------------------------------------------------------------------------
 * Raw block device interface (matches rbt-os BlockLease / Block/1)
 * -------------------------------------------------------------------------- */

typedef struct pgblk_dev {
    void    *ctx;
    uint32_t block_size;   /* Must be 4096 */
    uint64_t total_blocks;
    int    (*read_blocks)(void *ctx, uint64_t lba, uint32_t count, void *buf);
    int    (*write_blocks)(void *ctx, uint64_t lba, uint32_t count, const void *buf);
    int    (*flush)(void *ctx);
} pgblk_dev_t;

/* --------------------------------------------------------------------------
 * On-disk structures (fixed-size, little-endian serialized explicitly)
 * -------------------------------------------------------------------------- */

#define PGFS_FILE_REC_DISK_BYTES  512U
#define PGFS_TABLE_DISK_BYTES     (PGFS_MAX_FILES * PGFS_FILE_REC_DISK_BYTES)

typedef struct pgfs_file_rec {
    uint64_t file_id;
    uint64_t size;
    uint32_t flags;
    uint32_t file_class;
    uint32_t first_ext_blocks;
    uint32_t stride_blocks;
    uint32_t extent_count;
    uint32_t reserved;
    char     path[PGFS_MAX_PATH];
    uint32_t extents[PGFS_MAX_EXTENTS_PER_FILE]; /* 4 KiB LBA of each extent (even = 8 KiB aligned) */
} pgfs_file_rec_t;

typedef struct pgfs_stat {
    uint64_t file_id;
    uint64_t size;
    uint64_t allocated_bytes;
    uint32_t flags;
    uint32_t file_class;
    uint32_t extent_count;
    bool     is_dir;
} pgfs_stat_t;

typedef struct pgfs_dirent {
    char     name[PGFS_MAX_PATH];
    uint64_t file_id;
    uint64_t size;
    bool     is_dir;
} pgfs_dirent_t;

typedef struct pgfs_fd {
    bool     in_use;
    int      flags;
    uint32_t rec_idx;
    uint64_t file_id;
} pgfs_fd_t;

typedef struct pgfs_free_range {
    uint64_t start_lba;
    uint64_t block_count;
} pgfs_free_range_t;

typedef struct pgfs_extent_info {
    uint32_t extent_count;
    uint32_t first_ext_blocks;
    uint32_t stride_blocks;
    uint64_t first_lba;
    uint64_t allocated_blocks;
} pgfs_extent_info_t;

typedef struct pgfs {
    pgblk_dev_t       dev;
    bool              mounted;
    bool              meta_dirty;
    bool              recovered_fallback;
    uint32_t          active_slot;       /* 0 = A, 1 = B */
    uint64_t          generation;
    uint64_t          next_file_id;
    uint64_t          data_start_lba;
    uint64_t          total_blocks;
    uint64_t          alloc_hint_lba;

    pgfs_file_rec_t   files[PGFS_MAX_FILES];
    pgfs_fd_t         fds[PGFS_MAX_FDS];
    pgfs_free_range_t free_ranges[PGFS_MAX_FREE_RANGES];
    uint32_t          free_range_count;
    bool              free_list_overflow;

    /* Single internal 8 KiB scratch buffer (dynamically 4 KiB-aligned inside
     * scratch_raw so pgfs_t never requires over-aligned malloc/calloc) for
     * unaligned/small control-file I/O and metadata block serialization.
     */
    uint8_t           scratch_raw[PGFS_BLCKSZ + PGBLK_BLOCK_SIZE];
} pgfs_t;

/* --------------------------------------------------------------------------
 * Public API
 * -------------------------------------------------------------------------- */

int     pgfs_format(pgfs_t *fs, const pgblk_dev_t *dev);
int     pgfs_mount(pgfs_t *fs, const pgblk_dev_t *dev);
int     pgfs_unmount(pgfs_t *fs);

int     pgfs_open(pgfs_t *fs, const char *path, int flags);
int     pgfs_close(pgfs_t *fs, int fd);

int64_t pgfs_pread(pgfs_t *fs, int fd, void *buf, size_t count, uint64_t offset);
int64_t pgfs_pwrite(pgfs_t *fs, int fd, const void *buf, size_t count, uint64_t offset);

int     pgfs_fstat(pgfs_t *fs, int fd, pgfs_stat_t *st);
int     pgfs_stat(pgfs_t *fs, const char *path, pgfs_stat_t *st);
int     pgfs_ftruncate(pgfs_t *fs, int fd, uint64_t length);
int     pgfs_fsync(pgfs_t *fs, int fd);

int     pgfs_rename(pgfs_t *fs, const char *oldpath, const char *newpath);
int     pgfs_unlink(pgfs_t *fs, const char *path);
int     pgfs_mkdir(pgfs_t *fs, const char *path);
int     pgfs_readdir(pgfs_t *fs, const char *dir_path,
                     pgfs_dirent_t *out, size_t max_entries, size_t *out_count);

/* Inspection & checksum helpers */
uint32_t pgfs_crc32c_update(uint32_t crc, const void *data, size_t len);
uint32_t pgfs_crc32c(const void *data, size_t len);
uint64_t pgfs_generation(const pgfs_t *fs);
uint32_t pgfs_active_slot(const pgfs_t *fs);
bool     pgfs_did_recover_fallback(const pgfs_t *fs);
int      pgfs_file_extents(const pgfs_t *fs, const char *path, pgfs_extent_info_t *out);

#ifdef __cplusplus
}
#endif

#endif /* PGBLOCKFS_H */
