/* Adapter mounting PgBlockFs into rbt_posix as a custom VFS mount (e.g. /pgdata)
 * over a raw 4 KiB-block device (64 MiB default).
 *
 * Zero page cache, zero data journaling, 8 KiB-aligned direct DMA tracking.
 */
#ifndef PG_RBT_MOUNT_H
#define PG_RBT_MOUNT_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#include "../libc/rbt_posix.h"
#include "../pgblockfs/pgblockfs.h"

#ifdef __cplusplus
extern "C" {
#endif

#define PG_RBT_DEFAULT_DEV_BYTES   (64ULL * 1024ULL * 1024ULL)
#define PG_RBT_DEFAULT_DEV_BLOCKS  (PG_RBT_DEFAULT_DEV_BYTES / PGBLK_BLOCK_SIZE) /* 16384 */
#define PG_RBT_DEFAULT_MOUNT_PATH  "/pgdata"

typedef struct pg_rbt_io_stats {
    uint64_t data_read_blocks;
    uint64_t data_write_blocks;
    uint64_t meta_read_blocks;
    uint64_t meta_write_blocks;
    uint64_t read_ops;
    uint64_t write_ops;
    uint64_t flushes;
    uint64_t dma_hits;
} pg_rbt_io_stats_t;

typedef struct pg_rbt_mount {
    uint8_t           *storage;
    uint64_t           total_blocks;
    pgblk_dev_t        ext_dev;
    bool               use_ext_dev;
    pgblk_dev_t        dev;
    pgfs_t             fs;
    pg_rbt_io_stats_t  stats;
    bool               initialized;
    bool               dir_handles[PGFS_MAX_FDS];
    pgfs_dirent_t      dir_scratch[PGFS_MAX_FILES];
} pg_rbt_mount_t;

int  pg_rbt_mount_init(pg_rbt_mount_t *m, uint8_t *storage, uint64_t total_blocks, bool format);
int  pg_rbt_mount_init_dev(pg_rbt_mount_t *m, const pgblk_dev_t *dev, bool format);
int  pg_rbt_mount_attach(pg_rbt_mount_t *m, rbt_posix_ctx_t *ctx, const char *mount_path);
int  pg_rbt_mount_remount(pg_rbt_mount_t *m);
int  pg_rbt_mount_unmount(pg_rbt_mount_t *m);

void pg_rbt_mount_reset_stats(pg_rbt_mount_t *m);
void pg_rbt_mount_get_stats(const pg_rbt_mount_t *m, pg_rbt_io_stats_t *out);

const rbt_vfs_ops_t *pg_rbt_mount_vfs_ops(void);

#ifdef __cplusplus
}
#endif

#endif /* PG_RBT_MOUNT_H */
