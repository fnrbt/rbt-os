/* Adapter mounting PgBlockFs into rbt_posix as a custom VFS mount (/pgdata). */
#include "pg_rbt_mount.h"

#include <string.h>

#define PG_RBT_DIR_HANDLE_BASE 0x10000LL

static int pgfs_err_to_neg_errno(int rc) {
    if (rc >= 0) {
        return rc;
    }
    int err = -rc;
    switch (err) {
    case PGFS_ENOENT:       return -ENOENT;
    case PGFS_EIO:          return -EIO;
    case PGFS_EBADF:        return -EBADF;
    case PGFS_EACCES:       return -EACCES;
    case PGFS_EBUSY:        return -EBUSY;
    case PGFS_EEXIST:       return -EEXIST;
    case PGFS_ENOTDIR:      return -ENOTDIR;
    case PGFS_EISDIR:       return -EISDIR;
    case PGFS_EINVAL:       return -EINVAL;
    case PGFS_EMFILE:       return -EMFILE;
    case PGFS_ENOSPC:       return -ENOSPC;
    case PGFS_ENAMETOOLONG: return -ENAMETOOLONG;
    case PGFS_ENOTEMPTY:    return -ENOTEMPTY;
    case PGFS_ECORRUPT:     return -EIO;
    default:                return -EIO;
    }
}

static bool is_direct_dma_buf(const pg_rbt_mount_t *m, uint64_t lba, uint32_t count, const void *buf) {
    if (lba < PGFS_DATA_START_LBA) {
        return false;
    }
    if (count < PGFS_BLOCKS_PER_PAGE || (count % PGFS_BLOCKS_PER_PAGE) != 0U) {
        return false;
    }
    uintptr_t addr = (uintptr_t)buf;
    if ((addr % PGBLK_BLOCK_SIZE) != 0U) {
        return false;
    }
    uintptr_t s_start = (uintptr_t)m->fs.scratch_raw;
    uintptr_t s_end = s_start + sizeof(m->fs.scratch_raw);
    if (addr >= s_start && addr < s_end) {
        return false;
    }
    return true;
}

static int blk_read_blocks(void *ctx, uint64_t lba, uint32_t count, void *buf) {
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)ctx;
    if (!m || lba > m->total_blocks || (uint64_t)count > m->total_blocks - lba) {
        return -1;
    }
    if (m->use_ext_dev) {
        if (!m->ext_dev.read_blocks) {
            return -1;
        }
        int rc = m->ext_dev.read_blocks(m->ext_dev.ctx, lba, count, buf);
        if (rc != 0) {
            return rc;
        }
    } else {
        if (!m->storage) {
            return -1;
        }
        size_t bytes = (size_t)count * PGBLK_BLOCK_SIZE;
        memcpy(buf, m->storage + (size_t)(lba * PGBLK_BLOCK_SIZE), bytes);
    }
    m->stats.read_ops++;
    if (lba < PGFS_DATA_START_LBA) {
        m->stats.meta_read_blocks += count;
    } else {
        m->stats.data_read_blocks += count;
        if (is_direct_dma_buf(m, lba, count, buf)) {
            m->stats.dma_hits++;
        }
    }
    return 0;
}

static int blk_write_blocks(void *ctx, uint64_t lba, uint32_t count, const void *buf) {
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)ctx;
    if (!m || lba > m->total_blocks || (uint64_t)count > m->total_blocks - lba) {
        return -1;
    }
    if (m->use_ext_dev) {
        if (!m->ext_dev.write_blocks) {
            return -1;
        }
        int rc = m->ext_dev.write_blocks(m->ext_dev.ctx, lba, count, buf);
        if (rc != 0) {
            return rc;
        }
    } else {
        if (!m->storage) {
            return -1;
        }
        size_t bytes = (size_t)count * PGBLK_BLOCK_SIZE;
        memcpy(m->storage + (size_t)(lba * PGBLK_BLOCK_SIZE), buf, bytes);
    }
    m->stats.write_ops++;
    if (lba < PGFS_DATA_START_LBA) {
        m->stats.meta_write_blocks += count;
    } else {
        m->stats.data_write_blocks += count;
        if (is_direct_dma_buf(m, lba, count, buf)) {
            m->stats.dma_hits++;
        }
    }
    return 0;
}

static int blk_flush(void *ctx) {
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)ctx;
    if (!m) {
        return -1;
    }
    if (m->use_ext_dev && m->ext_dev.flush) {
        int rc = m->ext_dev.flush(m->ext_dev.ctx);
        if (rc != 0) {
            return rc;
        }
    }
    m->stats.flushes++;
    return 0;
}

static void fill_rbt_stat(const pgfs_stat_t *src, rbt_stat_t *dst) {
    memset(dst, 0, sizeof(*dst));
    dst->st_ino = src->file_id ? src->file_id : 1ULL;
    dst->st_mode = src->is_dir ? (RBT_S_IFDIR | 0700U) : (RBT_S_IFREG | 0600U);
    dst->st_nlink = src->is_dir ? 2U : 1U;
    dst->st_uid = 1000U;
    dst->st_gid = 1000U;
    dst->st_size = src->is_dir ? 4096LL : (int64_t)src->size;
    dst->st_mtime_ns = 0ULL;
}

static int alloc_dir_handle(pg_rbt_mount_t *m, int64_t *out_handle) {
    for (size_t i = 0U; i < PGFS_MAX_FDS; ++i) {
        if (!m->dir_handles[i]) {
            m->dir_handles[i] = true;
            *out_handle = PG_RBT_DIR_HANDLE_BASE + (int64_t)i;
            return 0;
        }
    }
    return -EMFILE;
}

static bool is_dir_handle(const pg_rbt_mount_t *m, int64_t handle) {
    if (handle < PG_RBT_DIR_HANDLE_BASE) {
        return false;
    }
    int64_t idx = handle - PG_RBT_DIR_HANDLE_BASE;
    return idx >= 0 && (size_t)idx < PGFS_MAX_FDS && m->dir_handles[idx];
}

static int vfs_op_open(void *user, uint64_t vfs_cap, const char *rel_path,
                       uint32_t open_flags, uint32_t mode,
                       int64_t *out_handle, uint32_t *out_is_dir) {
    (void)vfs_cap;
    (void)mode;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized || !rel_path || !out_handle || !out_is_dir) {
        return -EINVAL;
    }

    /* Check if opening the mount root or an existing directory. */
    pgfs_stat_t st;
    if (rel_path[0] == '\0' || (pgfs_stat(&m->fs, rel_path, &st) == PGFS_OK && st.is_dir)) {
        if ((open_flags & (RBT_O_CREAT | RBT_O_EXCL)) == (RBT_O_CREAT | RBT_O_EXCL)) {
            return -EEXIST;
        }
        int rc = alloc_dir_handle(m, out_handle);
        if (rc != 0) {
            return rc;
        }
        *out_is_dir = 1U;
        return 0;
    }

    int pg_flags = 0;
    uint32_t acc = open_flags & RBT_O_ACCMODE;
    if (acc == RBT_O_RDONLY) {
        pg_flags |= PGFS_O_RDONLY;
    } else if (acc == RBT_O_WRONLY) {
        pg_flags |= PGFS_O_WRONLY;
    } else if (acc == RBT_O_RDWR) {
        pg_flags |= PGFS_O_RDWR;
    } else {
        return -EINVAL;
    }
    if ((open_flags & RBT_O_CREAT) != 0U) {
        pg_flags |= PGFS_O_CREAT;
    }
    if ((open_flags & RBT_O_EXCL) != 0U) {
        pg_flags |= PGFS_O_EXCL;
    }
    if ((open_flags & RBT_O_TRUNC) != 0U) {
        pg_flags |= PGFS_O_TRUNC;
    }

    int fd = pgfs_open(&m->fs, rel_path, pg_flags);
    if (fd < 0) {
        return pgfs_err_to_neg_errno(fd);
    }
    *out_handle = (int64_t)fd;
    *out_is_dir = 0U;
    return 0;
}

static int64_t vfs_op_read(void *user, uint64_t vfs_cap, int64_t handle,
                           uint64_t offset, void *dst, size_t len) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized) {
        return -EBADF;
    }
    if (is_dir_handle(m, handle)) {
        return -EISDIR;
    }
    int64_t n = pgfs_pread(&m->fs, (int)handle, dst, len, offset);
    if (n < 0) {
        return (int64_t)pgfs_err_to_neg_errno((int)n);
    }
    return n;
}

static int64_t vfs_op_write(void *user, uint64_t vfs_cap, int64_t handle,
                            uint64_t offset, const void *src, size_t len) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized) {
        return -EBADF;
    }
    if (is_dir_handle(m, handle)) {
        return -EISDIR;
    }
    int64_t n = pgfs_pwrite(&m->fs, (int)handle, src, len, offset);
    if (n < 0) {
        return (int64_t)pgfs_err_to_neg_errno((int)n);
    }
    return n;
}

static int vfs_op_stat(void *user, uint64_t vfs_cap, const char *rel_path,
                       rbt_stat_t *out_stat) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized || !rel_path || !out_stat) {
        return -EINVAL;
    }
    pgfs_stat_t st;
    int rc = pgfs_stat(&m->fs, rel_path, &st);
    if (rc != PGFS_OK) {
        return pgfs_err_to_neg_errno(rc);
    }
    fill_rbt_stat(&st, out_stat);
    return 0;
}

static int vfs_op_fstat(void *user, uint64_t vfs_cap, int64_t handle,
                        rbt_stat_t *out_stat) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized || !out_stat) {
        return -EINVAL;
    }
    if (is_dir_handle(m, handle)) {
        pgfs_stat_t st;
        memset(&st, 0, sizeof(st));
        st.file_id = 1ULL;
        st.is_dir = true;
        fill_rbt_stat(&st, out_stat);
        return 0;
    }
    pgfs_stat_t st;
    int rc = pgfs_fstat(&m->fs, (int)handle, &st);
    if (rc != PGFS_OK) {
        return pgfs_err_to_neg_errno(rc);
    }
    fill_rbt_stat(&st, out_stat);
    return 0;
}

static int vfs_op_truncate(void *user, uint64_t vfs_cap, int64_t handle,
                           uint64_t new_size) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized) {
        return -EBADF;
    }
    if (is_dir_handle(m, handle)) {
        return -EISDIR;
    }
    int rc = pgfs_ftruncate(&m->fs, (int)handle, new_size);
    return pgfs_err_to_neg_errno(rc);
}

static int vfs_op_close(void *user, uint64_t vfs_cap, int64_t handle) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized) {
        return -EBADF;
    }
    if (is_dir_handle(m, handle)) {
        m->dir_handles[handle - PG_RBT_DIR_HANDLE_BASE] = false;
        return 0;
    }
    int rc = pgfs_close(&m->fs, (int)handle);
    return pgfs_err_to_neg_errno(rc);
}

static int vfs_op_unlink(void *user, uint64_t vfs_cap, const char *rel_path) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized || !rel_path) {
        return -EINVAL;
    }
    int rc = pgfs_unlink(&m->fs, rel_path);
    return pgfs_err_to_neg_errno(rc);
}

static int vfs_op_mkdir(void *user, uint64_t vfs_cap, const char *rel_path, uint32_t mode) {
    (void)vfs_cap;
    (void)mode;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized || !rel_path) {
        return -EINVAL;
    }
    if (rel_path[0] == '\0') {
        return -EEXIST;
    }
    int rc = pgfs_mkdir(&m->fs, rel_path);
    return pgfs_err_to_neg_errno(rc);
}

static int vfs_op_rename(void *user, uint64_t vfs_cap,
                         const char *old_rel_path, const char *new_rel_path) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized || !old_rel_path || !new_rel_path) {
        return -EINVAL;
    }
    int rc = pgfs_rename(&m->fs, old_rel_path, new_rel_path);
    return pgfs_err_to_neg_errno(rc);
}

static int64_t vfs_op_list(void *user, uint64_t vfs_cap, const char *rel_path,
                           rbt_dirent_t *out_entries, size_t max_entries,
                           uint64_t *out_total) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized || !rel_path) {
        return -EINVAL;
    }
    size_t count = 0U;
    int rc = pgfs_readdir(&m->fs, rel_path, m->dir_scratch, PGFS_MAX_FILES, &count);
    if (rc != PGFS_OK) {
        return (int64_t)pgfs_err_to_neg_errno(rc);
    }
    if (out_total != NULL) {
        *out_total = (uint64_t)count;
    }
    size_t copy_n = (count < max_entries) ? count : max_entries;
    for (size_t i = 0U; i < copy_n; ++i) {
        rbt_dirent_t *dst = &out_entries[i];
        const pgfs_dirent_t *src = &m->dir_scratch[i];
        memset(dst, 0, sizeof(*dst));
        dst->is_dir = src->is_dir ? 1U : 0U;
        dst->size = (int64_t)src->size;
        size_t nlen = strlen(src->name);
        if (nlen >= RBT_POSIX_NAME_MAX) {
            nlen = RBT_POSIX_NAME_MAX - 1U;
        }
        memcpy(dst->name, src->name, nlen);
        dst->name[nlen] = '\0';
        dst->name_len = (uint32_t)nlen;
    }
    return (int64_t)copy_n;
}

static int vfs_op_fsync(void *user, uint64_t vfs_cap, int64_t handle) {
    (void)vfs_cap;
    pg_rbt_mount_t *m = (pg_rbt_mount_t *)user;
    if (!m || !m->initialized) {
        return -EBADF;
    }
    int fd = is_dir_handle(m, handle) ? -1 : (int)handle;
    int rc = pgfs_fsync(&m->fs, fd);
    return pgfs_err_to_neg_errno(rc);
}

static const rbt_vfs_ops_t g_pg_rbt_vfs_ops = {
    .open     = vfs_op_open,
    .read     = vfs_op_read,
    .write    = vfs_op_write,
    .stat     = vfs_op_stat,
    .fstat    = vfs_op_fstat,
    .truncate = vfs_op_truncate,
    .close    = vfs_op_close,
    .unlink   = vfs_op_unlink,
    .mkdir    = vfs_op_mkdir,
    .rename   = vfs_op_rename,
    .list     = vfs_op_list,
    .fsync    = vfs_op_fsync,
};

const rbt_vfs_ops_t *pg_rbt_mount_vfs_ops(void) {
    return &g_pg_rbt_vfs_ops;
}

int pg_rbt_mount_init_dev(pg_rbt_mount_t *m, const pgblk_dev_t *dev, bool format) {
    if (!m || !dev || dev->block_size != PGBLK_BLOCK_SIZE ||
        !dev->read_blocks || !dev->write_blocks ||
        dev->total_blocks <= PGFS_DATA_START_LBA + PGFS_BLOCKS_PER_PAGE) {
        return -EINVAL;
    }
    memset(m, 0, sizeof(*m));
    m->ext_dev = *dev;
    m->use_ext_dev = true;
    m->total_blocks = dev->total_blocks;
    m->dev.ctx = m;
    m->dev.block_size = PGBLK_BLOCK_SIZE;
    m->dev.total_blocks = dev->total_blocks;
    m->dev.read_blocks = blk_read_blocks;
    m->dev.write_blocks = blk_write_blocks;
    m->dev.flush = blk_flush;

    int rc = format ? pgfs_format(&m->fs, &m->dev) : pgfs_mount(&m->fs, &m->dev);
    if (rc != PGFS_OK) {
        return pgfs_err_to_neg_errno(rc);
    }
    m->initialized = true;
    return 0;
}

int pg_rbt_mount_init(pg_rbt_mount_t *m, uint8_t *storage, uint64_t total_blocks, bool format) {
    if (!m || !storage || total_blocks <= PGFS_DATA_START_LBA + PGFS_BLOCKS_PER_PAGE) {
        return -EINVAL;
    }
    memset(m, 0, sizeof(*m));
    m->storage = storage;
    m->use_ext_dev = false;
    m->total_blocks = total_blocks;
    m->dev.ctx = m;
    m->dev.block_size = PGBLK_BLOCK_SIZE;
    m->dev.total_blocks = total_blocks;
    m->dev.read_blocks = blk_read_blocks;
    m->dev.write_blocks = blk_write_blocks;
    m->dev.flush = blk_flush;

    int rc = format ? pgfs_format(&m->fs, &m->dev) : pgfs_mount(&m->fs, &m->dev);
    if (rc != PGFS_OK) {
        return pgfs_err_to_neg_errno(rc);
    }
    m->initialized = true;
    return 0;
}

int pg_rbt_mount_attach(pg_rbt_mount_t *m, rbt_posix_ctx_t *ctx, const char *mount_path) {
    if (!m || !m->initialized || !ctx || !mount_path) {
        return -EINVAL;
    }
    return rbt_vfs_mount_vfs(ctx, mount_path, 1ULL, false, &g_pg_rbt_vfs_ops, m);
}

int pg_rbt_mount_remount(pg_rbt_mount_t *m) {
    if (!m || !m->initialized) {
        return -EINVAL;
    }
    int rc = pgfs_unmount(&m->fs);
    if (rc != PGFS_OK) {
        return pgfs_err_to_neg_errno(rc);
    }
    memset(m->dir_handles, 0, sizeof(m->dir_handles));
    rc = pgfs_mount(&m->fs, &m->dev);
    if (rc != PGFS_OK) {
        m->initialized = false;
        return pgfs_err_to_neg_errno(rc);
    }
    return 0;
}

int pg_rbt_mount_unmount(pg_rbt_mount_t *m) {
    if (!m || !m->initialized) {
        return -EINVAL;
    }
    int rc = pgfs_unmount(&m->fs);
    memset(m->dir_handles, 0, sizeof(m->dir_handles));
    m->initialized = false;
    return pgfs_err_to_neg_errno(rc);
}

void pg_rbt_mount_reset_stats(pg_rbt_mount_t *m) {
    if (m) {
        memset(&m->stats, 0, sizeof(m->stats));
    }
}

void pg_rbt_mount_get_stats(const pg_rbt_mount_t *m, pg_rbt_io_stats_t *out) {
    if (out) {
        if (m) {
            *out = m->stats;
        } else {
            memset(out, 0, sizeof(*out));
        }
    }
}
