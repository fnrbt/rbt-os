/* Phase 2 PAL adapter and pthread primitives for user/libc/.
 *
 * Pure C11 implementation: zero ambient pthreads, zero Linux syscalls,
 * zero heap allocations, zero global mutable state.
 */
#include "rbt_posix_pal_adapter.h"

#include <limits.h>
#include <string.h>

_Static_assert(sizeof(_Atomic uint32_t) == sizeof(uint32_t),
               "atomic uint32_t must match futex word size");
_Static_assert(_Alignof(_Atomic uint32_t) == _Alignof(uint32_t),
               "atomic uint32_t must match futex word alignment");

/* --------------------------------------------------------------------------
 * Default PAL backend wiring directly to user/dotnet-pal/rbt_pal.h
 * -------------------------------------------------------------------------- */

#ifndef RBT_PAL_HOST_MOCK

static int *pal_def_get_errno(void *u) {
    (void)u;
    return rbt_pal_errno();
}

static rbt_pal_tls_t *pal_def_current_tls(void *u) {
    (void)u;
    return rbt_pal_current_tls();
}

static int pal_def_init_tls(void *u, rbt_pal_tls_t *tls) {
    (void)u;
    return rbt_pal_init_tls(tls);
}

static int64_t pal_def_spawn_thread(void *u, rbt_pal_thread_entry_t entry,
                                    void *stack_top, uint64_t arg0) {
    (void)u;
    return rbt_pal_spawn_thread(entry, stack_top, arg0);
}

static void pal_def_exit_thread(void *u, int64_t code) {
    (void)u;
    rbt_pal_exit_thread(code);
}

static int pal_def_futex_wait(void *u, uint32_t *word,
                              uint32_t expected, uint64_t timeout_ns) {
    (void)u;
    return rbt_pal_futex_wait(word, expected, timeout_ns);
}

static int64_t pal_def_futex_wake(void *u, uint32_t *word, uint32_t max_wake) {
    (void)u;
    return rbt_pal_futex_wake(word, max_wake);
}

static int pal_def_clock_now_ns(void *u, uint64_t *out_ns) {
    (void)u;
    return rbt_pal_clock_now_ns(out_ns);
}

static int pal_def_get_random(void *u, void *buf, size_t len) {
    (void)u;
    return rbt_pal_get_random(buf, len);
}

static int64_t pal_def_write_log(void *u, uint64_t log_cap,
                                 const void *buf, size_t len) {
    (void)u;
    return rbt_pal_write_log(log_cap, buf, len);
}

static int64_t pal_def_pkg_open_asset(void *u, uint64_t pkg_cap,
                                      uint64_t hash_hi, uint64_t hash_lo,
                                      uint64_t *out_size) {
    (void)u;
    return rbt_pal_pkg_open_asset(pkg_cap, hash_hi, hash_lo, out_size);
}

static int64_t pal_def_pkg_read_asset(void *u, int64_t asset_handle,
                                      uint64_t offset, void *dst, size_t len) {
    (void)u;
    return rbt_pal_pkg_read_asset(asset_handle, offset, dst, len);
}

static int pal_def_pkg_close_asset(void *u, int64_t asset_handle) {
    (void)u;
    return rbt_pal_pkg_close_asset(asset_handle);
}

static int64_t pal_def_vfs_open(void *u, uint64_t vfs_cap,
                                const char *rel_path, size_t path_len,
                                uint32_t open_rights) {
    (void)u;
    return rbt_pal_vfs_open(vfs_cap, rel_path, path_len, open_rights);
}

static int64_t pal_def_vfs_read(void *u, uint64_t vfs_cap, int64_t fd,
                                uint64_t offset, void *dst, size_t len) {
    (void)u;
    return rbt_pal_vfs_read(vfs_cap, fd, offset, dst, len);
}

static int64_t pal_def_vfs_write(void *u, uint64_t vfs_cap, int64_t fd,
                                 uint64_t offset, const void *src, size_t len) {
    (void)u;
    return rbt_pal_vfs_write(vfs_cap, fd, offset, src, len);
}

static int pal_def_vfs_stat(void *u, uint64_t vfs_cap,
                            const char *rel_path, size_t path_len,
                            rbt_pal_vfs_stat_t *out_stat) {
    (void)u;
    return rbt_pal_vfs_stat(vfs_cap, rel_path, path_len, out_stat);
}

static int pal_def_vfs_close(void *u, uint64_t vfs_cap, int64_t fd) {
    (void)u;
    return rbt_pal_vfs_close(vfs_cap, fd);
}

static int pal_def_vfs_unlink(void *u, uint64_t vfs_cap,
                              const char *rel_path, size_t path_len) {
    (void)u;
    return rbt_pal_vfs_unlink(vfs_cap, rel_path, path_len);
}

static int pal_def_vfs_mkdir(void *u, uint64_t vfs_cap,
                             const char *rel_path, size_t path_len) {
    (void)u;
    return rbt_pal_vfs_mkdir(vfs_cap, rel_path, path_len);
}

static int64_t pal_def_vfs_list(void *u, uint64_t vfs_cap,
                                const char *rel_path, size_t path_len,
                                rbt_pal_vfs_dirent_t *out_entries,
                                size_t max_entries, uint64_t *out_total) {
    (void)u;
    return rbt_pal_vfs_list(vfs_cap, rel_path, path_len,
                            out_entries, max_entries, out_total);
}

static int pal_def_vfs_rename(void *u, uint64_t vfs_cap,
                              const char *old_rel_path, size_t old_path_len,
                              const char *new_rel_path, size_t new_path_len) {
    (void)u;
    return rbt_pal_vfs_rename(vfs_cap, old_rel_path, old_path_len,
                              new_rel_path, new_path_len);
}

static int pal_def_vfs_truncate(void *u, uint64_t vfs_cap,
                                int64_t fd, uint64_t new_size) {
    (void)u;
    return rbt_pal_vfs_truncate(vfs_cap, fd, new_size);
}

static const rbt_pal_backend_t g_default_pal_backend = {
    .user            = NULL,
    .get_errno       = pal_def_get_errno,
    .current_tls     = pal_def_current_tls,
    .init_tls        = pal_def_init_tls,
    .spawn_thread    = pal_def_spawn_thread,
    .exit_thread     = pal_def_exit_thread,
    .futex_wait      = pal_def_futex_wait,
    .futex_wake      = pal_def_futex_wake,
    .clock_now_ns    = pal_def_clock_now_ns,
    .get_random      = pal_def_get_random,
    .write_log       = pal_def_write_log,
    .pkg_open_asset  = pal_def_pkg_open_asset,
    .pkg_read_asset  = pal_def_pkg_read_asset,
    .pkg_close_asset = pal_def_pkg_close_asset,
    .vfs_open        = pal_def_vfs_open,
    .vfs_read        = pal_def_vfs_read,
    .vfs_write       = pal_def_vfs_write,
    .vfs_stat        = pal_def_vfs_stat,
    .vfs_close       = pal_def_vfs_close,
    .vfs_unlink      = pal_def_vfs_unlink,
    .vfs_mkdir       = pal_def_vfs_mkdir,
    .vfs_list        = pal_def_vfs_list,
    .vfs_rename      = pal_def_vfs_rename,
    .vfs_truncate    = pal_def_vfs_truncate,
};

const rbt_pal_backend_t *rbt_pal_default_backend(void) {
    return &g_default_pal_backend;
}

#else

const rbt_pal_backend_t *rbt_pal_default_backend(void) {
    return NULL;
}

#endif /* RBT_PAL_HOST_MOCK */

/* --------------------------------------------------------------------------
 * Internal helpers
 * -------------------------------------------------------------------------- */

static const rbt_pal_backend_t *resolve_pal(const rbt_pal_backend_t *pal) {
    return pal ? pal : rbt_pal_default_backend();
}

static int read_pal_errno(const rbt_pal_backend_t *pal) {
    if (pal && pal->get_errno) {
        int *p = pal->get_errno(pal->user);
        if (p) return *p;
    }
    return RBT_EPERM;
}

static uint32_t *futex_word_ptr(_Atomic uint32_t *word) {
    return (uint32_t *)word;
}

static size_t bounded_strnlen(const char *s, size_t max_len) {
    if (!s) return max_len;
    size_t n = 0;
    while (n < max_len && s[n] != '\0') n++;
    return n;
}

static bool rel_path_has_bad_char(const char *s, size_t len) {
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        if (c < 0x20U || c == 0x7FU) return true;
    }
    return false;
}

int rbt_pal_err_to_posix(int rbt_err) {
    if (rbt_err == 0) return 0;
    int code = rbt_err < 0 ? -rbt_err : rbt_err;
    switch (code) {
        case RBT_EPERM:    return EPERM;
        case RBT_ENOENT:   return ENOENT;
        case RBT_EAGAIN:   return EAGAIN;
        case RBT_ENOMEM:   return ENOMEM;
        case RBT_EACCES:   return EACCES;
        case RBT_EINVAL:   return EINVAL;
        case RBT_ENOSYS:   return ENOSYS;
        case RBT_EREVOKED: return EPERM;
        default:           return code > 0 ? code : EIO;
    }
}

static int pal_neg_err(const rbt_pal_backend_t *pal) {
    int err = read_pal_errno(pal);
    int pe = rbt_pal_err_to_posix(err);
    return -(pe > 0 ? pe : EIO);
}

static int64_t pal_neg_err64(const rbt_pal_backend_t *pal) {
    return (int64_t)pal_neg_err(pal);
}

static void fill_stat_from_pal(const rbt_pal_vfs_stat_t *src, rbt_stat_t *dst) {
    memset(dst, 0, sizeof(*dst));
    if (src->is_dir) {
        dst->st_mode = RBT_S_IFDIR | 0755U;
        dst->st_nlink = 2U;
        dst->st_size = 0;
    } else {
        dst->st_mode = RBT_S_IFREG | 0644U;
        dst->st_nlink = 1U;
        dst->st_size = src->size;
    }
}

/* --------------------------------------------------------------------------
 * Concrete rbt_vfs_ops_t adapter over rbt_pal_vfs_* (VfsScope)
 * -------------------------------------------------------------------------- */

static int pal_vfs_op_open(void *user, uint64_t vfs_cap, const char *rel_path,
                           uint32_t open_flags, uint32_t mode,
                           int64_t *out_handle, uint32_t *out_is_dir) {
    (void)mode;
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_open || !rel_path || !out_handle || !out_is_dir) {
        return -EINVAL;
    }
    const rbt_pal_backend_t *pal = ad->pal;
    size_t rel_len = bounded_strnlen(rel_path, RBT_POSIX_PATH_MAX);
    if (rel_len >= RBT_POSIX_PATH_MAX) return -ENAMETOOLONG;

    uint32_t acc = open_flags & RBT_O_ACCMODE;
    uint32_t rights = 0U;
    if (acc == RBT_O_RDONLY) {
        rights = RBT_VFS_RIGHT_READ;
    } else if (acc == RBT_O_WRONLY) {
        rights = RBT_VFS_RIGHT_WRITE;
    } else if (acc == RBT_O_RDWR) {
        rights = RBT_VFS_RIGHT_READ | RBT_VFS_RIGHT_WRITE;
    } else {
        return -EINVAL;
    }

    bool exists = false;
    bool is_dir = false;
    if (pal->vfs_stat) {
        rbt_pal_vfs_stat_t st;
        memset(&st, 0, sizeof(st));
        if (pal->vfs_stat(pal->user, vfs_cap, rel_path, rel_len, &st) == 0) {
            exists = true;
            is_dir = st.is_dir != 0U;
        } else {
            int err = rbt_pal_err_to_posix(read_pal_errno(pal));
            if (err != ENOENT) {
                return -err;
            }
        }
    }

    if (exists) {
        if ((open_flags & (RBT_O_CREAT | RBT_O_EXCL)) == (RBT_O_CREAT | RBT_O_EXCL)) {
            return -EEXIST;
        }
        if (is_dir && acc != RBT_O_RDONLY) {
            return -EISDIR;
        }
        if ((open_flags & RBT_O_DIRECTORY) && !is_dir) {
            return -ENOTDIR;
        }
    } else if (pal->vfs_stat) {
        if (!(open_flags & RBT_O_CREAT)) {
            return -ENOENT;
        }
        if (open_flags & RBT_O_DIRECTORY) {
            return -ENOTDIR;
        }
    }

    if (exists && is_dir) {
        /* Some VfsScope implementations reject opening directories directly.
         * Call vfs_open to honor capability/revocation checks; if it rejects
         * with EISDIR, keep a pseudo-handle (-1) so openat()/close() still work.
         */
        int64_t h = pal->vfs_open(pal->user, vfs_cap, rel_path, rel_len, RBT_VFS_RIGHT_READ);
        if (h < 0) {
            int err = rbt_pal_err_to_posix(read_pal_errno(pal));
            if (err == EISDIR || err == EINVAL) {
                *out_handle = -1;
                *out_is_dir = 1U;
                return 0;
            }
            return -err;
        }
        *out_handle = h;
        *out_is_dir = 1U;
        return 0;
    }

    int64_t h = pal->vfs_open(pal->user, vfs_cap, rel_path, rel_len, rights);
    if (h < 0) return pal_neg_err(pal);

    if ((open_flags & RBT_O_TRUNC) && (rights & RBT_VFS_RIGHT_WRITE)) {
        if (!pal->vfs_truncate) {
            if (pal->vfs_close) (void)pal->vfs_close(pal->user, vfs_cap, h);
            return -ENOSYS;
        }
        if (pal->vfs_truncate(pal->user, vfs_cap, h, 0ULL) != 0) {
            int err = pal_neg_err(pal);
            if (pal->vfs_close) (void)pal->vfs_close(pal->user, vfs_cap, h);
            return err;
        }
    }

    *out_handle = h;
    *out_is_dir = is_dir ? 1U : 0U;
    return 0;
}

#define RBT_PAL_VFS_CHUNK_MAX 65536U

static int64_t pal_vfs_op_read(void *user, uint64_t vfs_cap, int64_t handle,
                               uint64_t offset, void *dst, size_t len) {
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_read) return -ENOSYS;
    if (handle < 0) return -EBADF;
    if (offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX) return -EINVAL;
    if (len == 0U) {
        int64_t n = ad->pal->vfs_read(ad->pal->user, vfs_cap, handle, offset, dst, 0U);
        if (n < 0) return pal_neg_err64(ad->pal);
        return n;
    }
    uint8_t *out = (uint8_t *)dst;
    size_t done = 0U;
    while (done < len) {
        size_t chunk = len - done;
        if (chunk > RBT_PAL_VFS_CHUNK_MAX) chunk = RBT_PAL_VFS_CHUNK_MAX;
        if (offset > (uint64_t)INT64_MAX - (uint64_t)done) break;
        int64_t n = ad->pal->vfs_read(ad->pal->user, vfs_cap, handle,
                                      offset + (uint64_t)done, out + done, chunk);
        if (n < 0) {
            return (done > 0U) ? (int64_t)done : pal_neg_err64(ad->pal);
        }
        if (n == 0) break;
        done += (size_t)n;
        if ((size_t)n < chunk) break;
    }
    return (int64_t)done;
}

static int64_t pal_vfs_op_write(void *user, uint64_t vfs_cap, int64_t handle,
                                uint64_t offset, const void *src, size_t len) {
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_write) return -ENOSYS;
    if (handle < 0) return -EBADF;
    if (offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX) return -EINVAL;
    if (len == 0U) {
        int64_t n = ad->pal->vfs_write(ad->pal->user, vfs_cap, handle, offset, src, 0U);
        if (n < 0) return pal_neg_err64(ad->pal);
        return n;
    }
    const uint8_t *in = (const uint8_t *)src;
    size_t done = 0U;
    while (done < len) {
        size_t chunk = len - done;
        if (chunk > RBT_PAL_VFS_CHUNK_MAX) chunk = RBT_PAL_VFS_CHUNK_MAX;
        if (offset > (uint64_t)INT64_MAX - (uint64_t)done) break;
        int64_t n = ad->pal->vfs_write(ad->pal->user, vfs_cap, handle,
                                       offset + (uint64_t)done, in + done, chunk);
        if (n < 0) {
            return (done > 0U) ? (int64_t)done : pal_neg_err64(ad->pal);
        }
        if (n == 0) break;
        done += (size_t)n;
        if ((size_t)n < chunk) break;
    }
    return (int64_t)done;
}

static uint64_t pal_vfs_path_ino(uint64_t vfs_cap, const char *rel_path, size_t rel_len) {
    uint64_t h = 14695981039346656037ULL;
    for (size_t i = 0; i < 8U; i++) {
        h ^= (vfs_cap >> (i * 8U)) & 0xFFULL;
        h *= 1099511628211ULL;
    }
    for (size_t i = 0; i < rel_len; i++) {
        h ^= (uint64_t)(unsigned char)rel_path[i];
        h *= 1099511628211ULL;
    }
    return h != 0ULL ? h : 1ULL;
}

static int pal_vfs_op_stat(void *user, uint64_t vfs_cap, const char *rel_path,
                           rbt_stat_t *out_stat) {
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_stat) return -ENOSYS;
    if (!rel_path || !out_stat) return -EINVAL;
    size_t rel_len = bounded_strnlen(rel_path, RBT_POSIX_PATH_MAX);
    if (rel_len >= RBT_POSIX_PATH_MAX) return -ENAMETOOLONG;
    rbt_pal_vfs_stat_t raw;
    memset(&raw, 0, sizeof(raw));
    if (ad->pal->vfs_stat(ad->pal->user, vfs_cap, rel_path, rel_len, &raw) != 0) {
        return pal_neg_err(ad->pal);
    }
    fill_stat_from_pal(&raw, out_stat);
    out_stat->st_ino = pal_vfs_path_ino(vfs_cap, rel_path, rel_len);
    return 0;
}

static int pal_vfs_op_truncate(void *user, uint64_t vfs_cap, int64_t handle,
                               uint64_t new_size) {
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_truncate) return -ENOSYS;
    if (handle < 0 || new_size > (uint64_t)INT64_MAX) return -EINVAL;
    if (ad->pal->vfs_truncate(ad->pal->user, vfs_cap, handle, new_size) != 0) {
        return pal_neg_err(ad->pal);
    }
    return 0;
}

static int pal_vfs_op_close(void *user, uint64_t vfs_cap, int64_t handle) {
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_close) return -ENOSYS;
    if (handle < 0) return 0;
    if (ad->pal->vfs_close(ad->pal->user, vfs_cap, handle) != 0) {
        return pal_neg_err(ad->pal);
    }
    return 0;
}

static int pal_vfs_op_unlink(void *user, uint64_t vfs_cap, const char *rel_path) {
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_unlink) return -ENOSYS;
    if (!rel_path) return -EINVAL;
    size_t rel_len = bounded_strnlen(rel_path, RBT_POSIX_PATH_MAX);
    if (rel_len >= RBT_POSIX_PATH_MAX) return -ENAMETOOLONG;
    if (ad->pal->vfs_unlink(ad->pal->user, vfs_cap, rel_path, rel_len) != 0) {
        return pal_neg_err(ad->pal);
    }
    return 0;
}

static int pal_vfs_op_mkdir(void *user, uint64_t vfs_cap, const char *rel_path,
                          uint32_t mode) {
    (void)mode;
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_mkdir) return -ENOSYS;
    if (!rel_path) return -EINVAL;
    size_t rel_len = bounded_strnlen(rel_path, RBT_POSIX_PATH_MAX);
    if (rel_len >= RBT_POSIX_PATH_MAX) return -ENAMETOOLONG;
    if (ad->pal->vfs_mkdir(ad->pal->user, vfs_cap, rel_path, rel_len) != 0) {
        return pal_neg_err(ad->pal);
    }
    return 0;
}

static int pal_vfs_op_rename(void *user, uint64_t vfs_cap,
                           const char *old_rel_path, const char *new_rel_path) {
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_rename) return -ENOSYS;
    if (!old_rel_path || !new_rel_path) return -EINVAL;
    size_t old_len = bounded_strnlen(old_rel_path, RBT_POSIX_PATH_MAX);
    size_t new_len = bounded_strnlen(new_rel_path, RBT_POSIX_PATH_MAX);
    if (old_len >= RBT_POSIX_PATH_MAX || new_len >= RBT_POSIX_PATH_MAX) {
        return -ENAMETOOLONG;
    }
    if (ad->pal->vfs_rename(ad->pal->user, vfs_cap,
                            old_rel_path, old_len,
                            new_rel_path, new_len) != 0) {
        return pal_neg_err(ad->pal);
    }
    return 0;
}

static int64_t pal_vfs_op_list(void *user, uint64_t vfs_cap, const char *rel_path,
                               rbt_dirent_t *out_entries, size_t max_entries,
                               uint64_t *out_total) {
    rbt_pal_vfs_adapter_t *ad = (rbt_pal_vfs_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->vfs_list) return -ENOSYS;
    if (!rel_path || (max_entries > 0 && !out_entries)) return -EINVAL;
    size_t rel_len = bounded_strnlen(rel_path, RBT_POSIX_PATH_MAX);
    if (rel_len >= RBT_POSIX_PATH_MAX) return -ENAMETOOLONG;

    size_t cap = max_entries;
    if (cap > RBT_PAL_VFS_MAX_LIST_ENTRIES) {
        cap = RBT_PAL_VFS_MAX_LIST_ENTRIES;
    }
    rbt_pal_vfs_dirent_t raw[RBT_PAL_VFS_MAX_LIST_ENTRIES];
    uint64_t total = 0;
    int64_t n = ad->pal->vfs_list(ad->pal->user, vfs_cap, rel_path, rel_len,
                                  cap > 0 ? raw : NULL, cap, &total);
    if (n < 0) return pal_neg_err64(ad->pal);
    if ((uint64_t)n > (uint64_t)cap) n = (int64_t)cap;

    for (int64_t i = 0; i < n; i++) {
        rbt_dirent_t *dst = &out_entries[i];
        const rbt_pal_vfs_dirent_t *src = &raw[i];
        memset(dst, 0, sizeof(*dst));
        dst->is_dir = src->is_dir;
        dst->size = src->size;
        size_t nlen = src->name_len;
        if (nlen >= sizeof(src->name)) nlen = bounded_strnlen(src->name, sizeof(src->name) - 1U);
        if (nlen >= sizeof(dst->name)) nlen = sizeof(dst->name) - 1U;
        dst->name_len = (uint32_t)nlen;
        if (nlen > 0) memcpy(dst->name, src->name, nlen);
        dst->name[nlen] = '\0';
    }
    if (out_total) *out_total = total;
    return n;
}

static const rbt_vfs_ops_t g_pal_vfs_ops = {
    .open     = pal_vfs_op_open,
    .read     = pal_vfs_op_read,
    .write    = pal_vfs_op_write,
    .stat     = pal_vfs_op_stat,
    .fstat    = NULL, /* falls back to stat() inside rbt_posix_fstat */
    .truncate = pal_vfs_op_truncate,
    .close    = pal_vfs_op_close,
    .unlink   = pal_vfs_op_unlink,
    .mkdir    = pal_vfs_op_mkdir,
    .rename   = pal_vfs_op_rename,
    .list     = pal_vfs_op_list,
};

int rbt_pal_vfs_adapter_init(rbt_pal_vfs_adapter_t *adapter,
                             const rbt_pal_backend_t *pal,
                             uint64_t vfs_cap) {
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!adapter || !resolved || vfs_cap == 0ULL) return -EINVAL;
    memset(adapter, 0, sizeof(*adapter));
    adapter->pal = resolved;
    adapter->vfs_cap = vfs_cap;
    return 0;
}

const rbt_vfs_ops_t *rbt_pal_vfs_adapter_ops(void) {
    return &g_pal_vfs_ops;
}

int rbt_posix_mount_pal_vfs(rbt_posix_ctx_t *ctx,
                            const char *mount_path,
                            bool read_only,
                            rbt_pal_vfs_adapter_t *adapter) {
    if (!ctx || !mount_path || !adapter || !adapter->pal) return -EINVAL;
    return rbt_vfs_mount_vfs(ctx, mount_path, adapter->vfs_cap, read_only,
                             &g_pal_vfs_ops, adapter);
}

/* --------------------------------------------------------------------------
 * Concrete rbt_pkg_ops_t adapter over rbt_pal_pkg_* (Packages/1 RO)
 * -------------------------------------------------------------------------- */

static int find_pkg_entry(const rbt_pal_pkg_adapter_t *adapter, const char *rel_path) {
    if (!adapter || !rel_path) return -1;
    for (size_t i = 0; i < RBT_PAL_PKG_MAX_ASSETS; i++) {
        if (adapter->entries[i].in_use &&
            strcmp(adapter->entries[i].rel_path, rel_path) == 0) {
            return (int)i;
        }
    }
    return -1;
}

static bool pkg_path_is_valid_rel(const char *rel_path, size_t len) {
    if (len == 0 || len >= RBT_POSIX_PATH_MAX) return false;
    if (rel_path[0] == '/' || rel_path[len - 1U] == '/') return false;
    if (rel_path_has_bad_char(rel_path, len)) return false;

    size_t i = 0;
    while (i < len) {
        size_t start = i;
        while (i < len && rel_path[i] != '/') i++;
        size_t seg_len = i - start;
        if (seg_len == 0) return false; /* reject "//" */
        if ((seg_len == 1 && rel_path[start] == '.') ||
            (seg_len == 2 && rel_path[start] == '.' && rel_path[start + 1] == '.')) {
            return false;
        }
        if (i < len) i++;
    }
    return true;
}

static bool pkg_has_dir_prefix(const rbt_pal_pkg_adapter_t *adapter,
                               const char *rel_dir) {
    size_t dlen = strlen(rel_dir);
    if (dlen == 0) return true;
    for (size_t i = 0; i < RBT_PAL_PKG_MAX_ASSETS; i++) {
        if (!adapter->entries[i].in_use) continue;
        const char *p = adapter->entries[i].rel_path;
        if (strncmp(p, rel_dir, dlen) == 0 && p[dlen] == '/') {
            return true;
        }
    }
    return false;
}

int rbt_pal_pkg_adapter_init(rbt_pal_pkg_adapter_t *adapter,
                             const rbt_pal_backend_t *pal,
                             uint64_t pkg_cap) {
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!adapter || !resolved || pkg_cap == 0ULL) return -EINVAL;
    memset(adapter, 0, sizeof(*adapter));
    adapter->pal = resolved;
    adapter->pkg_cap = pkg_cap;
    return 0;
}

int rbt_pal_pkg_adapter_register(rbt_pal_pkg_adapter_t *adapter,
                                 const char *rel_path,
                                 uint64_t hash_hi,
                                 uint64_t hash_lo) {
    if (!adapter || !rel_path) return -EINVAL;
    size_t len = bounded_strnlen(rel_path, RBT_POSIX_PATH_MAX);
    if (len >= RBT_POSIX_PATH_MAX) return -ENAMETOOLONG;
    if (!pkg_path_is_valid_rel(rel_path, len)) return -EINVAL;
    if (find_pkg_entry(adapter, rel_path) >= 0) return -EEXIST;

    for (size_t i = 0; i < RBT_PAL_PKG_MAX_ASSETS; i++) {
        if (!adapter->entries[i].in_use) {
            rbt_pal_pkg_entry_t *e = &adapter->entries[i];
            memset(e, 0, sizeof(*e));
            e->in_use = true;
            memcpy(e->rel_path, rel_path, len + 1U);
            e->hash_hi = hash_hi;
            e->hash_lo = hash_lo;
            adapter->entry_count++;
            return 0;
        }
    }
    return -ENOSPC;
}

int rbt_pal_pkg_adapter_lookup(const rbt_pal_pkg_adapter_t *adapter,
                               const char *rel_path,
                               uint64_t *out_hash_hi,
                               uint64_t *out_hash_lo) {
    if (!adapter || !rel_path) return -EINVAL;
    int idx = find_pkg_entry(adapter, rel_path);
    if (idx < 0) return -ENOENT;
    if (out_hash_hi) *out_hash_hi = adapter->entries[idx].hash_hi;
    if (out_hash_lo) *out_hash_lo = adapter->entries[idx].hash_lo;
    return 0;
}

static int pal_pkg_op_open(void *user, uint64_t pkg_cap, const char *rel_path,
                           int64_t *out_handle, uint64_t *out_size,
                           uint32_t *out_is_dir) {
    rbt_pal_pkg_adapter_t *ad = (rbt_pal_pkg_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->pkg_open_asset ||
        !rel_path || !out_handle || !out_size || !out_is_dir) {
        return -EINVAL;
    }

    if (rel_path[0] == '\0' || pkg_has_dir_prefix(ad, rel_path)) {
        *out_handle = -1;
        *out_size = 0;
        *out_is_dir = 1U;
        return 0;
    }

    int idx = find_pkg_entry(ad, rel_path);
    if (idx < 0) return -ENOENT;

    rbt_pal_pkg_entry_t *e = &ad->entries[idx];
    uint64_t size = 0;
    int64_t h = ad->pal->pkg_open_asset(ad->pal->user, pkg_cap,
                                        e->hash_hi, e->hash_lo, &size);
    if (h < 0) return pal_neg_err(ad->pal);

    e->cached_size = size;
    *out_handle = h;
    *out_size = size;
    *out_is_dir = 0U;
    return 0;
}

static int64_t pal_pkg_op_read(void *user, uint64_t pkg_cap, int64_t handle,
                               uint64_t offset, void *dst, size_t len) {
    (void)pkg_cap;
    rbt_pal_pkg_adapter_t *ad = (rbt_pal_pkg_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->pkg_read_asset) return -ENOSYS;
    if (handle <= 0) return -EBADF;
    if (offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX) return -EINVAL;
    int64_t n = ad->pal->pkg_read_asset(ad->pal->user, handle, offset, dst, len);
    if (n < 0) return pal_neg_err64(ad->pal);
    return n;
}

static int pal_pkg_op_close(void *user, uint64_t pkg_cap, int64_t handle) {
    (void)pkg_cap;
    rbt_pal_pkg_adapter_t *ad = (rbt_pal_pkg_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->pkg_close_asset) return -ENOSYS;
    if (handle < 0) return 0; /* virtual directory pseudo-handle */
    if (ad->pal->pkg_close_asset(ad->pal->user, handle) != 0) {
        return pal_neg_err(ad->pal);
    }
    return 0;
}

static int pal_pkg_op_stat(void *user, uint64_t pkg_cap, const char *rel_path,
                           rbt_stat_t *out_stat) {
    rbt_pal_pkg_adapter_t *ad = (rbt_pal_pkg_adapter_t *)user;
    if (!ad || !ad->pal || !ad->pal->pkg_open_asset || !ad->pal->pkg_close_asset ||
        !rel_path || !out_stat) {
        return -EINVAL;
    }

    memset(out_stat, 0, sizeof(*out_stat));
    if (rel_path[0] == '\0' || pkg_has_dir_prefix(ad, rel_path)) {
        out_stat->st_mode = RBT_S_IFDIR | 0555U;
        out_stat->st_nlink = 2U;
        out_stat->st_size = 0;
        return 0;
    }

    int idx = find_pkg_entry(ad, rel_path);
    if (idx < 0) return -ENOENT;

    rbt_pal_pkg_entry_t *e = &ad->entries[idx];
    uint64_t size = 0;
    int64_t h = ad->pal->pkg_open_asset(ad->pal->user, pkg_cap,
                                        e->hash_hi, e->hash_lo, &size);
    if (h < 0) return pal_neg_err(ad->pal);
    (void)ad->pal->pkg_close_asset(ad->pal->user, h);

    e->cached_size = size;
    out_stat->st_mode = RBT_S_IFREG | 0444U;
    out_stat->st_nlink = 1U;
    out_stat->st_size = (int64_t)size;
    return 0;
}

static int64_t pal_pkg_op_list(void *user, uint64_t pkg_cap, const char *rel_path,
                               rbt_dirent_t *out_entries, size_t max_entries,
                               uint64_t *out_total) {
    (void)pkg_cap;
    rbt_pal_pkg_adapter_t *ad = (rbt_pal_pkg_adapter_t *)user;
    if (!ad || !rel_path || (max_entries > 0 && !out_entries)) return -EINVAL;

    if (rel_path[0] != '\0' && !pkg_has_dir_prefix(ad, rel_path)) {
        return find_pkg_entry(ad, rel_path) >= 0 ? -ENOTDIR : -ENOENT;
    }

    size_t dlen = strlen(rel_path);
    char seen[RBT_PAL_PKG_MAX_ASSETS][RBT_POSIX_NAME_MAX];
    size_t seen_count = 0;
    size_t written = 0;

    for (size_t i = 0; i < RBT_PAL_PKG_MAX_ASSETS; i++) {
        if (!ad->entries[i].in_use) continue;
        const char *p = ad->entries[i].rel_path;
        const char *rem = NULL;
        if (dlen == 0) {
            rem = p;
        } else if (strncmp(p, rel_path, dlen) == 0 && p[dlen] == '/') {
            rem = p + dlen + 1U;
        } else {
            continue;
        }

        const char *slash = strchr(rem, '/');
        bool is_dir = slash != NULL;
        size_t nlen = is_dir ? (size_t)(slash - rem) : strlen(rem);
        if (nlen == 0 || nlen >= RBT_POSIX_NAME_MAX) continue;

        bool dup = false;
        for (size_t j = 0; j < seen_count; j++) {
            if (strlen(seen[j]) == nlen && memcmp(seen[j], rem, nlen) == 0) {
                dup = true;
                break;
            }
        }
        if (dup) continue;
        if (seen_count < RBT_PAL_PKG_MAX_ASSETS) {
            memcpy(seen[seen_count], rem, nlen);
            seen[seen_count][nlen] = '\0';
            seen_count++;
        }

        if (written < max_entries) {
            rbt_dirent_t *de = &out_entries[written++];
            memset(de, 0, sizeof(*de));
            de->is_dir = is_dir ? 1U : 0U;
            de->name_len = (uint32_t)nlen;
            de->size = is_dir ? 0 : (int64_t)ad->entries[i].cached_size;
            memcpy(de->name, rem, nlen);
            de->name[nlen] = '\0';
        }
    }

    if (out_total) *out_total = (uint64_t)seen_count;
    return (int64_t)written;
}

static const rbt_pkg_ops_t g_pal_pkg_ops = {
    .open  = pal_pkg_op_open,
    .read  = pal_pkg_op_read,
    .close = pal_pkg_op_close,
    .stat  = pal_pkg_op_stat,
    .list  = pal_pkg_op_list,
};

const rbt_pkg_ops_t *rbt_pal_pkg_adapter_ops(void) {
    return &g_pal_pkg_ops;
}

int rbt_posix_mount_pal_pkg(rbt_posix_ctx_t *ctx,
                            const char *mount_path,
                            rbt_pal_pkg_adapter_t *adapter) {
    if (!ctx || !mount_path || !adapter || !adapter->pal) return -EINVAL;
    return rbt_vfs_mount_pkg(ctx, mount_path, adapter->pkg_cap,
                             &g_pal_pkg_ops, adapter);
}

/* --------------------------------------------------------------------------
 * Clock, RNG (getentropy / getrandom), and capability log adapters
 * -------------------------------------------------------------------------- */

int rbt_pal_adapter_clock_now_ns(void *user, uint64_t *out_ns) {
    const rbt_pal_backend_t *pal = resolve_pal((const rbt_pal_backend_t *)user);
    if (!pal || !pal->clock_now_ns || !out_ns) return -EINVAL;
    if (pal->clock_now_ns(pal->user, out_ns) != 0) {
        return pal_neg_err(pal);
    }
    return 0;
}

int rbt_pal_adapter_getentropy(const rbt_pal_backend_t *pal,
                               void *buf, size_t len) {
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (len > RBT_PAL_GETENTROPY_MAX) {
        errno = EIO;
        return -1;
    }
    if (len == 0) return 0;
    if (!buf) {
        errno = EFAULT;
        return -1;
    }
    if (!resolved || !resolved->get_random) {
        errno = ENOSYS;
        return -1;
    }
    if (resolved->get_random(resolved->user, buf, len) != 0) {
        errno = rbt_pal_err_to_posix(read_pal_errno(resolved));
        return -1;
    }
    return 0;
}

int64_t rbt_pal_adapter_getrandom(const rbt_pal_backend_t *pal,
                                  void *buf, size_t len, uint32_t flags) {
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if ((flags & ~(RBT_GRND_NONBLOCK | RBT_GRND_RANDOM)) != 0U) {
        errno = EINVAL;
        return -1;
    }
    if (len > (size_t)INT64_MAX) {
        errno = EINVAL;
        return -1;
    }
    if (len == 0) return 0;
    if (!buf) {
        errno = EFAULT;
        return -1;
    }
    if (!resolved || !resolved->get_random) {
        errno = ENOSYS;
        return -1;
    }
    if (resolved->get_random(resolved->user, buf, len) != 0) {
        errno = rbt_pal_err_to_posix(read_pal_errno(resolved));
        return -1;
    }
    return (int64_t)len;
}

int64_t rbt_pal_adapter_write_log(const rbt_pal_backend_t *pal,
                                  uint64_t log_cap,
                                  const void *buf, size_t len) {
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!resolved || !resolved->write_log) {
        errno = ENOSYS;
        return -1;
    }
    if ((len > 0 && !buf) || len > (size_t)INT64_MAX) {
        errno = EINVAL;
        return -1;
    }
    int64_t n = resolved->write_log(resolved->user, log_cap, buf, len);
    if (n < 0) {
        errno = rbt_pal_err_to_posix(read_pal_errno(resolved));
        return -1;
    }
    return n;
}

static int64_t pal_log_stdio_read(void *user, int fd_slot, void *dst, size_t len) {
    (void)user;
    (void)fd_slot;
    (void)dst;
    (void)len;
    return -EBADF;
}

#define RBT_PAL_LOG_CHUNK_MAX 256U

static int64_t pal_log_stdio_write(void *user, int fd_slot,
                                   const void *src, size_t len) {
    (void)fd_slot;
    rbt_pal_log_sink_t *sink = (rbt_pal_log_sink_t *)user;
    if (!sink || !sink->pal || !sink->pal->write_log) return -ENOSYS;
    if (len == 0U) {
        int64_t n = sink->pal->write_log(sink->pal->user, sink->log_cap, src, 0U);
        if (n < 0) return pal_neg_err64(sink->pal);
        return n;
    }
    const uint8_t *in = (const uint8_t *)src;
    size_t done = 0U;
    while (done < len) {
        size_t chunk = len - done;
        if (chunk > RBT_PAL_LOG_CHUNK_MAX) chunk = RBT_PAL_LOG_CHUNK_MAX;
        int64_t n = sink->pal->write_log(sink->pal->user, sink->log_cap,
                                         in + done, chunk);
        if (n < 0) {
            return done > 0U ? (int64_t)done : pal_neg_err64(sink->pal);
        }
        if (n == 0) break;
        done += (size_t)n;
        if ((size_t)n < chunk) break;
    }
    return (int64_t)done;
}

static int16_t pal_log_stdio_poll(void *user, int fd_slot, int16_t req) {
    (void)user;
    (void)fd_slot;
    return (int16_t)(req & RBT_POLLOUT);
}

static int pal_log_stdio_close(void *user, int fd_slot) {
    (void)user;
    (void)fd_slot;
    return 0;
}

static const rbt_stdio_ops_t g_pal_log_stdio_ops = {
    .read  = pal_log_stdio_read,
    .write = pal_log_stdio_write,
    .poll  = pal_log_stdio_poll,
    .close = pal_log_stdio_close,
};

const rbt_stdio_ops_t *rbt_pal_log_stdio_ops(void) {
    return &g_pal_log_stdio_ops;
}

/* --------------------------------------------------------------------------
 * Strict pthread primitives over rbt_pal_* (positive POSIX error returns)
 * -------------------------------------------------------------------------- */

int rbt_posix_pthread_create(const rbt_pal_backend_t *pal,
                             rbt_posix_thread_t *out_thread,
                             rbt_pal_thread_entry_t entry,
                             void *stack_top,
                             uint64_t arg0) {
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!out_thread || !entry || !stack_top ||
        (((uintptr_t)stack_top & 15U) != 0U)) {
        return EINVAL;
    }
    if (!resolved || !resolved->spawn_thread) return ENOSYS;
    int64_t tid = resolved->spawn_thread(resolved->user, entry, stack_top, arg0);
    if (tid < 0) {
        return rbt_pal_err_to_posix(read_pal_errno(resolved));
    }
    out_thread->tid = tid;
    out_thread->stack_top = stack_top;
    return 0;
}

_Noreturn void rbt_posix_pthread_exit(const rbt_pal_backend_t *pal, int64_t code) {
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (resolved && resolved->exit_thread) {
        resolved->exit_thread(resolved->user, code);
    }
    for (;;) {
#if defined(__x86_64__)
        __asm__ volatile("ud2");
#endif
    }
}

int rbt_posix_pthread_init_tls(const rbt_pal_backend_t *pal, rbt_pal_tls_t *tls) {
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!tls) return EINVAL;
    if (!resolved || !resolved->init_tls) return ENOSYS;
    int rc = resolved->init_tls(resolved->user, tls);
    return rc == 0 ? 0 : rbt_pal_err_to_posix(rc);
}

int rbt_posix_mutex_init(rbt_posix_mutex_t *mutex) {
    if (!mutex) return EINVAL;
    atomic_init(&mutex->state, 0U);
    return 0;
}

int rbt_posix_mutex_destroy(rbt_posix_mutex_t *mutex) {
    if (!mutex) return EINVAL;
    if (atomic_load_explicit(&mutex->state, memory_order_acquire) != 0U) {
        return EBUSY;
    }
    return 0;
}

int rbt_posix_mutex_trylock(rbt_posix_mutex_t *mutex) {
    if (!mutex) return EINVAL;
    uint32_t expected = 0U;
    if (atomic_compare_exchange_strong_explicit(&mutex->state, &expected, 1U,
                                                memory_order_acquire,
                                                memory_order_relaxed)) {
        return 0;
    }
    return EBUSY;
}

int rbt_posix_mutex_lock(const rbt_pal_backend_t *pal, rbt_posix_mutex_t *mutex) {
    if (!mutex) return EINVAL;
    uint32_t expected = 0U;
    if (atomic_compare_exchange_strong_explicit(&mutex->state, &expected, 1U,
                                                memory_order_acquire,
                                                memory_order_relaxed)) {
        return 0;
    }

    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!resolved || !resolved->futex_wait) return ENOSYS;

    if (expected != 2U) {
        expected = atomic_exchange_explicit(&mutex->state, 2U, memory_order_acquire);
    }
    while (expected != 0U) {
        int rc = resolved->futex_wait(resolved->user, futex_word_ptr(&mutex->state),
                                      2U, 0ULL);
        if (rc < 0) {
            int err = rbt_pal_err_to_posix(read_pal_errno(resolved));
            if (err != EAGAIN) {
                return err;
            }
        }
        expected = atomic_exchange_explicit(&mutex->state, 2U, memory_order_acquire);
    }
    return 0;
}

int rbt_posix_mutex_unlock(const rbt_pal_backend_t *pal, rbt_posix_mutex_t *mutex) {
    if (!mutex) return EINVAL;
    uint32_t prev = atomic_exchange_explicit(&mutex->state, 0U, memory_order_release);
    if (prev == 0U) return EPERM;
    if (prev == 2U) {
        const rbt_pal_backend_t *resolved = resolve_pal(pal);
        if (!resolved || !resolved->futex_wake) return ENOSYS;
        if (resolved->futex_wake(resolved->user, futex_word_ptr(&mutex->state), 1U) < 0) {
            return rbt_pal_err_to_posix(read_pal_errno(resolved));
        }
    }
    return 0;
}

int rbt_posix_cond_init(rbt_posix_cond_t *cond) {
    if (!cond) return EINVAL;
    atomic_init(&cond->seq, 0U);
    atomic_init(&cond->waiters, 0U);
    return 0;
}

int rbt_posix_cond_destroy(rbt_posix_cond_t *cond) {
    if (!cond) return EINVAL;
    if (atomic_load_explicit(&cond->waiters, memory_order_acquire) != 0U) {
        return EBUSY;
    }
    return 0;
}

int rbt_posix_cond_wait(const rbt_pal_backend_t *pal,
                        rbt_posix_cond_t *cond,
                        rbt_posix_mutex_t *mutex) {
    if (!cond || !mutex) return EINVAL;
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!resolved || !resolved->futex_wait) return ENOSYS;

    uint32_t seq = atomic_load_explicit(&cond->seq, memory_order_seq_cst);
    atomic_fetch_add_explicit(&cond->waiters, 1U, memory_order_seq_cst);

    int urc = rbt_posix_mutex_unlock(resolved, mutex);
    if (urc != 0) {
        atomic_fetch_sub_explicit(&cond->waiters, 1U, memory_order_seq_cst);
        return urc;
    }

    int werr = 0;
    int wrc = resolved->futex_wait(resolved->user, futex_word_ptr(&cond->seq),
                                   seq, 0ULL);
    if (wrc < 0) {
        int err = rbt_pal_err_to_posix(read_pal_errno(resolved));
        if (err != EAGAIN) {
            werr = err;
        }
    }

    atomic_fetch_sub_explicit(&cond->waiters, 1U, memory_order_seq_cst);
    int lrc = rbt_posix_mutex_lock(resolved, mutex);
    return lrc != 0 ? lrc : werr;
}

static int cond_wake_impl(const rbt_pal_backend_t *pal,
                          rbt_posix_cond_t *cond,
                          uint32_t max_wake) {
    if (!cond) return EINVAL;
    atomic_fetch_add_explicit(&cond->seq, 1U, memory_order_seq_cst);
    if (atomic_load_explicit(&cond->waiters, memory_order_seq_cst) > 0U) {
        const rbt_pal_backend_t *resolved = resolve_pal(pal);
        if (!resolved || !resolved->futex_wake) return ENOSYS;
        if (resolved->futex_wake(resolved->user, futex_word_ptr(&cond->seq),
                                 max_wake) < 0) {
            return rbt_pal_err_to_posix(read_pal_errno(resolved));
        }
    }
    return 0;
}

int rbt_posix_cond_signal(const rbt_pal_backend_t *pal, rbt_posix_cond_t *cond) {
    return cond_wake_impl(pal, cond, 1U);
}

int rbt_posix_cond_broadcast(const rbt_pal_backend_t *pal, rbt_posix_cond_t *cond) {
    return cond_wake_impl(pal, cond, UINT32_MAX);
}

int rbt_posix_once(const rbt_pal_backend_t *pal,
                   rbt_posix_once_t *once_control,
                   void (*init_routine)(void)) {
    if (!once_control || !init_routine) return EINVAL;
    if (atomic_load_explicit(&once_control->state, memory_order_acquire) == 2U) {
        return 0;
    }

    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    for (;;) {
        uint32_t expected = 0U;
        if (atomic_compare_exchange_strong_explicit(&once_control->state, &expected, 1U,
                                                    memory_order_acquire,
                                                    memory_order_acquire)) {
            init_routine();
            atomic_store_explicit(&once_control->state, 2U, memory_order_release);
            if (resolved && resolved->futex_wake) {
                (void)resolved->futex_wake(resolved->user,
                                           futex_word_ptr(&once_control->state),
                                           UINT32_MAX);
            }
            return 0;
        }
        if (expected == 2U) {
            return 0;
        }
        if (!resolved || !resolved->futex_wait) return ENOSYS;
        int rc = resolved->futex_wait(resolved->user,
                                      futex_word_ptr(&once_control->state),
                                      1U, 0ULL);
        if (rc < 0) {
            int err = rbt_pal_err_to_posix(read_pal_errno(resolved));
            if (err != EAGAIN) return err;
        }
    }
}

/* --------------------------------------------------------------------------
 * TLS keys backed by rbt_pal_tls_t.slots[] / slot_gen[]
 * -------------------------------------------------------------------------- */

static uint32_t tls_next_gen(uint32_t prev) {
    uint32_t next = (prev + 1U) & 0x00FFFFFFU;
    return next == 0U ? 1U : next;
}

static bool tls_key_decode(const rbt_posix_tls_table_t *table,
                           rbt_posix_key_t key,
                           uint32_t *out_slot,
                           uint32_t *out_gen) {
    if (!table) return false;
    uint32_t slot = key & 0xFFU;
    uint32_t gen = (key >> 8) & 0x00FFFFFFU;
    if (slot >= RBT_PAL_TLS_SLOTS || gen == 0U) return false;
    const rbt_posix_tls_slot_meta_t *m = &table->meta[slot];
    if (atomic_load_explicit(&m->in_use, memory_order_acquire) == 0U) return false;
    if (atomic_load_explicit(&m->gen, memory_order_acquire) != gen) return false;
    if (out_slot) *out_slot = slot;
    if (out_gen) *out_gen = gen;
    return true;
}

int rbt_posix_tls_table_init(rbt_posix_tls_table_t *table) {
    if (!table) return EINVAL;
    for (uint32_t i = 0; i < RBT_PAL_TLS_SLOTS; i++) {
        atomic_init(&table->meta[i].in_use, 0U);
        atomic_init(&table->meta[i].gen, 1U);
        table->meta[i].dtor = NULL;
    }
    return 0;
}

int rbt_posix_key_create(rbt_posix_tls_table_t *table,
                         rbt_posix_key_t *out_key,
                         rbt_posix_key_dtor_t dtor) {
    if (!table || !out_key) return EINVAL;
    for (uint32_t i = 0; i < RBT_PAL_TLS_SLOTS; i++) {
        rbt_posix_tls_slot_meta_t *m = &table->meta[i];
        uint32_t expected = 0U;
        if (atomic_compare_exchange_strong_explicit(&m->in_use, &expected, 1U,
                                                    memory_order_acquire,
                                                    memory_order_relaxed)) {
            uint32_t gen = tls_next_gen(atomic_load_explicit(&m->gen, memory_order_relaxed));
            m->dtor = dtor;
            atomic_store_explicit(&m->gen, gen, memory_order_release);
            *out_key = (gen << 8) | i;
            return 0;
        }
    }
    return EAGAIN;
}

int rbt_posix_key_delete(rbt_posix_tls_table_t *table, rbt_posix_key_t key) {
    uint32_t slot = 0U;
    uint32_t gen = 0U;
    if (!tls_key_decode(table, key, &slot, &gen)) return EINVAL;
    rbt_posix_tls_slot_meta_t *m = &table->meta[slot];
    atomic_store_explicit(&m->gen, tls_next_gen(gen), memory_order_release);
    m->dtor = NULL;
    atomic_store_explicit(&m->in_use, 0U, memory_order_release);
    return 0;
}

void *rbt_posix_getspecific(const rbt_pal_backend_t *pal,
                            const rbt_posix_tls_table_t *table,
                            rbt_posix_key_t key) {
    uint32_t slot = 0U;
    uint32_t gen = 0U;
    if (!tls_key_decode(table, key, &slot, &gen)) return NULL;
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!resolved || !resolved->current_tls) return NULL;
    rbt_pal_tls_t *tls = resolved->current_tls(resolved->user);
    if (!tls || tls->slot_gen[slot] != gen) return NULL;
    return tls->slots[slot];
}

int rbt_posix_setspecific(const rbt_pal_backend_t *pal,
                          const rbt_posix_tls_table_t *table,
                          rbt_posix_key_t key,
                          const void *value) {
    uint32_t slot = 0U;
    uint32_t gen = 0U;
    if (!tls_key_decode(table, key, &slot, &gen)) return EINVAL;
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!resolved || !resolved->current_tls) return ENOSYS;
    rbt_pal_tls_t *tls = resolved->current_tls(resolved->user);
    if (!tls) return EINVAL;
    /* Strip const to match POSIX pthread_setspecific API / rbt_pal_tls_t.slots. */
    tls->slots[slot] = (void *)(uintptr_t)value;
    tls->slot_gen[slot] = gen;
    return 0;
}

/* --------------------------------------------------------------------------
 * Zero-syscall Ring-3 <-> Ring-3 rbt_ring pipe ops over rbt_pal_ring_*
 * -------------------------------------------------------------------------- */

#ifndef RBT_PAL_HOST_MOCK
static int64_t pal_ring_pipe_send(void *user, uint32_t tag, const void *buf, size_t len) {
    const rbt_pal_ring_pipe_ctx_t *rc = (const rbt_pal_ring_pipe_ctx_t *)user;
    if (!rc || rc->chan_cap == 0ULL) return -EINVAL;
    int64_t n = rbt_pal_ring_send(rc->chan_cap, tag, buf, len);
    if (n < 0) return -rbt_pal_err_to_posix(*rbt_pal_errno());
    return n;
}

static int64_t pal_ring_pipe_recv(void *user, uint32_t *out_tag, void *buf, size_t cap) {
    const rbt_pal_ring_pipe_ctx_t *rc = (const rbt_pal_ring_pipe_ctx_t *)user;
    if (!rc || rc->chan_cap == 0ULL) return -EINVAL;
    int64_t n = rbt_pal_ring_recv(rc->chan_cap, out_tag, buf, cap);
    if (n < 0) return -rbt_pal_err_to_posix(*rbt_pal_errno());
    return n;
}

static int64_t pal_ring_pipe_poll(void *user, uint32_t ev_mask, uint64_t timeout_ns) {
    const rbt_pal_ring_pipe_ctx_t *rc = (const rbt_pal_ring_pipe_ctx_t *)user;
    if (!rc || rc->chan_cap == 0ULL) return -EINVAL;
    int64_t r = rbt_pal_ring_poll(rc->chan_cap, ev_mask, timeout_ns);
    if (r < 0) return -rbt_pal_err_to_posix(*rbt_pal_errno());
    return r;
}

static int pal_ring_pipe_close(void *user) {
    const rbt_pal_ring_pipe_ctx_t *rc = (const rbt_pal_ring_pipe_ctx_t *)user;
    if (!rc || rc->chan_cap == 0ULL) return -EINVAL;
    int r = rbt_pal_ring_close(rc->chan_cap);
    if (r < 0) return -rbt_pal_err_to_posix(*rbt_pal_errno());
    return 0;
}

static const rbt_ring_pipe_ops_t g_pal_ring_pipe_ops = {
    .send  = pal_ring_pipe_send,
    .recv  = pal_ring_pipe_recv,
    .poll  = pal_ring_pipe_poll,
    .close = pal_ring_pipe_close,
};

const rbt_ring_pipe_ops_t *rbt_pal_ring_pipe_ops(void) {
    return &g_pal_ring_pipe_ops;
}
#else
const rbt_ring_pipe_ops_t *rbt_pal_ring_pipe_ops(void) {
    return NULL;
}
#endif

void rbt_posix_tls_run_dtors(const rbt_pal_backend_t *pal,
                             const rbt_posix_tls_table_t *table) {
    if (!table) return;
    const rbt_pal_backend_t *resolved = resolve_pal(pal);
    if (!resolved || !resolved->current_tls) return;
    rbt_pal_tls_t *tls = resolved->current_tls(resolved->user);
    if (!tls) return;

    for (uint32_t iter = 0; iter < RBT_POSIX_PTHREAD_DTOR_ITERS; iter++) {
        bool ran_any = false;
        for (uint32_t i = 0; i < RBT_PAL_TLS_SLOTS; i++) {
            const rbt_posix_tls_slot_meta_t *m = &table->meta[i];
            if (atomic_load_explicit(&m->in_use, memory_order_acquire) == 0U) continue;
            uint32_t gen = atomic_load_explicit(&m->gen, memory_order_acquire);
            if (tls->slot_gen[i] != gen || tls->slots[i] == NULL || !m->dtor) continue;
            void *val = tls->slots[i];
            tls->slots[i] = NULL;
            m->dtor(val);
            ran_any = true;
        }
        if (!ran_any) break;
    }
}
