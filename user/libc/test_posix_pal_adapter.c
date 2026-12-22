/* Host C11 test suite for user/libc/rbt_posix_pal_adapter.{h,c}.
 *
 * Exercises every adapter branch using deterministic in-memory mock PAL
 * callbacks (VfsScope, Packages/1, clock, RNG, log, threads, futex, TLS).
 * Zero ambient host paths, zero Linux syscalls, zero host pthreads.
 */
#include "rbt_posix_pal_adapter.h"

#include <assert.h>
#include <setjmp.h>
#include <stdio.h>
#include <string.h>

static int g_passed = 0;

#define RUN_TEST(fn)                                    \
    do {                                                \
        fn();                                           \
        g_passed++;                                     \
        printf("[PASS] %s\n", #fn);                     \
    } while (0)

/* --------------------------------------------------------------------------
 * Deterministic mock PAL state
 * -------------------------------------------------------------------------- */

#define MOCK_VFS_MAX_NODES   32U
#define MOCK_VFS_MAX_DATA    1024U
#define MOCK_VFS_MAX_FDS     32U
#define MOCK_PKG_MAX_BLOBS   16U
#define MOCK_PKG_MAX_HANDLES 16U
#define MOCK_FUTEX_LOG_MAX   32U

typedef struct mock_vfs_node {
    bool    used;
    bool    is_dir;
    char    rel_path[128];
    uint8_t data[MOCK_VFS_MAX_DATA];
    size_t  size;
} mock_vfs_node_t;

typedef struct mock_vfs_fd {
    bool     used;
    uint64_t cap;
    size_t   node_idx;
    uint32_t rights;
} mock_vfs_fd_t;

typedef struct mock_pkg_blob {
    bool     used;
    uint64_t hash_hi;
    uint64_t hash_lo;
    uint8_t  data[512];
    size_t   size;
} mock_pkg_blob_t;

typedef struct mock_pkg_handle {
    bool     used;
    uint64_t cap;
    size_t   blob_idx;
} mock_pkg_handle_t;

typedef struct mock_thread_ctx {
    rbt_pal_tls_t tls;
    int64_t       tid;
    void         *stack_top;
    uint64_t      arg0;
    rbt_pal_thread_entry_t entry;
} mock_thread_ctx_t;

typedef struct mock_pal_state mock_pal_state_t;

typedef int (*mock_futex_wait_hook_t)(mock_pal_state_t *st,
                                      uint32_t *word,
                                      uint32_t expected,
                                      uint64_t timeout_ns);

struct mock_pal_state {
    /* Threads & TLS (two deterministic mock thread contexts) */
    mock_thread_ctx_t      threads[2];
    int                    cur_thread;
    int64_t                next_tid;
    int                    spawn_count;
    bool                   exit_called;
    int64_t                exit_code;
    jmp_buf                exit_jmp;

    /* Futex instrumentation & deterministic contention hook */
    int                    futex_wait_calls;
    int                    futex_wake_calls;
    uint32_t              *last_wake_word;
    uint32_t               last_wake_max;
    mock_futex_wait_hook_t futex_wait_hook;
    void                  *hook_ctx;

    /* Clock, RNG, Log */
    uint64_t               now_ns;
    uint64_t               rng_seed;
    int                    rng_force_err;
    uint64_t               log_last_cap;
    char                   log_buf[1024];
    size_t                 log_len;
    size_t                 log_calls;

    /* Packages/1 RO store */
    uint64_t               pkg_cap;
    bool                   pkg_revoked;
    mock_pkg_blob_t        pkg_blobs[MOCK_PKG_MAX_BLOBS];
    mock_pkg_handle_t      pkg_handles[MOCK_PKG_MAX_HANDLES];
    int                    pkg_open_count;
    int                    pkg_close_count;
    uint64_t               pkg_last_hash_hi;
    uint64_t               pkg_last_hash_lo;

    /* VfsScope store */
    uint64_t               vfs_cap;
    bool                   vfs_revoked;
    bool                   vfs_reject_dir_open;
    mock_vfs_node_t        vfs_nodes[MOCK_VFS_MAX_NODES];
    mock_vfs_fd_t          vfs_fds[MOCK_VFS_MAX_FDS];
    int                    vfs_open_count;
    int                    vfs_close_count;
};

static void mock_set_err(mock_pal_state_t *st, int err) {
    st->threads[st->cur_thread].tls.err = err;
}

static int *mp_get_errno(void *u) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    return &st->threads[st->cur_thread].tls.err;
}

static rbt_pal_tls_t *mp_current_tls(void *u) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    return &st->threads[st->cur_thread].tls;
}

static int mp_init_tls(void *u, rbt_pal_tls_t *tls) {
    (void)u;
    if (!tls) return RBT_EINVAL;
    memset(tls, 0, sizeof(*tls));
    tls->self = tls;
    return RBT_OK;
}

static int64_t mp_spawn_thread(void *u, rbt_pal_thread_entry_t entry,
                               void *stack_top, uint64_t arg0) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!entry || !stack_top || (((uintptr_t)stack_top & 15U) != 0U)) {
        mock_set_err(st, RBT_EINVAL);
        return -1;
    }
    int64_t tid = st->next_tid++;
    if (st->spawn_count < 2) {
        mock_thread_ctx_t *t = &st->threads[1];
        t->tid = tid;
        t->entry = entry;
        t->stack_top = stack_top;
        t->arg0 = arg0;
    }
    st->spawn_count++;
    return tid;
}

static void mp_exit_thread(void *u, int64_t code) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    st->exit_called = true;
    st->exit_code = code;
    longjmp(st->exit_jmp, 1);
}

static int mp_futex_wait(void *u, uint32_t *word,
                         uint32_t expected, uint64_t timeout_ns) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    st->futex_wait_calls++;
    if (st->futex_wait_hook) {
        return st->futex_wait_hook(st, word, expected, timeout_ns);
    }
    if (*word != expected) {
        mock_set_err(st, RBT_EAGAIN);
        return -1;
    }
    return 0;
}

static int64_t mp_futex_wake(void *u, uint32_t *word, uint32_t max_wake) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    st->futex_wake_calls++;
    st->last_wake_word = word;
    st->last_wake_max = max_wake;
    return max_wake > 0 ? 1 : 0;
}

static int mp_clock_now_ns(void *u, uint64_t *out_ns) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!out_ns) {
        mock_set_err(st, RBT_EINVAL);
        return -1;
    }
    *out_ns = st->now_ns;
    return 0;
}

static int mp_get_random(void *u, void *buf, size_t len) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (st->rng_force_err != 0) {
        mock_set_err(st, st->rng_force_err);
        return -1;
    }
    uint8_t *out = (uint8_t *)buf;
    for (size_t i = 0; i < len; i++) {
        st->rng_seed = st->rng_seed * 6364136223846793005ULL + 1442695040888963407ULL;
        out[i] = (uint8_t)(st->rng_seed >> 56);
    }
    return 0;
}

static int64_t mp_write_log(void *u, uint64_t log_cap,
                            const void *buf, size_t len) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (log_cap != RBT_PAL_LOG_CAP_DEFAULT) {
        mock_set_err(st, RBT_EPERM);
        return -1;
    }
    if (len > 256U) {
        /* Mirror os/pal_probe.fs:maxLogWriteBytes = 256. */
        mock_set_err(st, RBT_EINVAL);
        return -1;
    }
    size_t room = sizeof(st->log_buf) - st->log_len;
    size_t take = len < room ? len : room;
    if (take > 0) memcpy(st->log_buf + st->log_len, buf, take);
    st->log_len += take;
    st->log_calls++;
    st->log_last_cap = log_cap;
    return (int64_t)take;
}

/* Mock Packages/1 */
static int64_t mp_pkg_open_asset(void *u, uint64_t pkg_cap,
                                 uint64_t hash_hi, uint64_t hash_lo,
                                 uint64_t *out_size) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (pkg_cap != st->pkg_cap) {
        mock_set_err(st, RBT_EPERM);
        return -1;
    }
    if (st->pkg_revoked) {
        mock_set_err(st, RBT_EREVOKED);
        return -1;
    }
    st->pkg_last_hash_hi = hash_hi;
    st->pkg_last_hash_lo = hash_lo;
    for (size_t i = 0; i < MOCK_PKG_MAX_BLOBS; i++) {
        mock_pkg_blob_t *b = &st->pkg_blobs[i];
        if (b->used && b->hash_hi == hash_hi && b->hash_lo == hash_lo) {
            for (size_t h = 1; h < MOCK_PKG_MAX_HANDLES; h++) {
                if (!st->pkg_handles[h].used) {
                    st->pkg_handles[h].used = true;
                    st->pkg_handles[h].cap = pkg_cap;
                    st->pkg_handles[h].blob_idx = i;
                    *out_size = b->size;
                    st->pkg_open_count++;
                    return (int64_t)h;
                }
            }
            mock_set_err(st, RBT_ENOMEM);
            return -1;
        }
    }
    mock_set_err(st, RBT_ENOENT);
    return -1;
}

static int64_t mp_pkg_read_asset(void *u, int64_t asset_handle,
                                 uint64_t offset, void *dst, size_t len) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (st->pkg_revoked) {
        mock_set_err(st, RBT_EREVOKED);
        return -1;
    }
    if (asset_handle <= 0 || (size_t)asset_handle >= MOCK_PKG_MAX_HANDLES ||
        !st->pkg_handles[asset_handle].used) {
        mock_set_err(st, RBT_ENOENT);
        return -1;
    }
    const mock_pkg_blob_t *b = &st->pkg_blobs[st->pkg_handles[asset_handle].blob_idx];
    if (offset >= b->size) return 0;
    size_t take = b->size - (size_t)offset;
    if (take > len) take = len;
    if (take > 0) memcpy(dst, b->data + offset, take);
    return (int64_t)take;
}

static int mp_pkg_close_asset(void *u, int64_t asset_handle) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (asset_handle <= 0 || (size_t)asset_handle >= MOCK_PKG_MAX_HANDLES ||
        !st->pkg_handles[asset_handle].used) {
        mock_set_err(st, RBT_EINVAL);
        return -1;
    }
    st->pkg_handles[asset_handle].used = false;
    st->pkg_close_count++;
    return 0;
}

/* Mock VfsScope */
static int mv_find_node(const mock_pal_state_t *st, const char *rel_path, size_t len) {
    for (size_t i = 0; i < MOCK_VFS_MAX_NODES; i++) {
        const mock_vfs_node_t *n = &st->vfs_nodes[i];
        if (n->used && strlen(n->rel_path) == len &&
            (len == 0 || memcmp(n->rel_path, rel_path, len) == 0)) {
            return (int)i;
        }
    }
    return -1;
}

static bool mv_check_vfs(mock_pal_state_t *st, uint64_t vfs_cap) {
    if (vfs_cap != st->vfs_cap) {
        mock_set_err(st, RBT_EPERM);
        return false;
    }
    if (st->vfs_revoked) {
        mock_set_err(st, RBT_EREVOKED);
        return false;
    }
    return true;
}

static int64_t mp_vfs_open(void *u, uint64_t vfs_cap,
                           const char *rel_path, size_t path_len,
                           uint32_t open_rights) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    int idx = mv_find_node(st, rel_path, path_len);
    if (idx >= 0 && st->vfs_nodes[idx].is_dir && st->vfs_reject_dir_open) {
        mock_set_err(st, EISDIR);
        return -1;
    }
    if (idx < 0) {
        if (!(open_rights & RBT_VFS_RIGHT_WRITE)) {
            mock_set_err(st, RBT_ENOENT);
            return -1;
        }
        for (size_t i = 0; i < MOCK_VFS_MAX_NODES; i++) {
            if (!st->vfs_nodes[i].used) {
                mock_vfs_node_t *n = &st->vfs_nodes[i];
                memset(n, 0, sizeof(*n));
                n->used = true;
                if (path_len >= sizeof(n->rel_path)) {
                    mock_set_err(st, ENAMETOOLONG);
                    return -1;
                }
                if (path_len > 0) memcpy(n->rel_path, rel_path, path_len);
                n->rel_path[path_len] = '\0';
                idx = (int)i;
                break;
            }
        }
        if (idx < 0) {
            mock_set_err(st, ENOSPC);
            return -1;
        }
    }
    for (size_t h = 1; h < MOCK_VFS_MAX_FDS; h++) {
        if (!st->vfs_fds[h].used) {
            st->vfs_fds[h].used = true;
            st->vfs_fds[h].cap = vfs_cap;
            st->vfs_fds[h].node_idx = (size_t)idx;
            st->vfs_fds[h].rights = open_rights;
            st->vfs_open_count++;
            return (int64_t)h;
        }
    }
    mock_set_err(st, EMFILE);
    return -1;
}

static int64_t mp_vfs_read(void *u, uint64_t vfs_cap, int64_t fd,
                           uint64_t offset, void *dst, size_t len) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    if (fd <= 0 || (size_t)fd >= MOCK_VFS_MAX_FDS || !st->vfs_fds[fd].used) {
        mock_set_err(st, EBADF);
        return -1;
    }
    if (!(st->vfs_fds[fd].rights & RBT_VFS_RIGHT_READ)) {
        mock_set_err(st, RBT_EACCES);
        return -1;
    }
    const mock_vfs_node_t *n = &st->vfs_nodes[st->vfs_fds[fd].node_idx];
    if (offset > n->size) {
        /* Mirror os/pal_probe.fs:sysVfsRead returning -RBT_EINVAL past EOF. */
        mock_set_err(st, RBT_EINVAL);
        return -1;
    }
    if (offset == n->size) return 0;
    size_t take = n->size - (size_t)offset;
    if (take > len) take = len;
    memcpy(dst, n->data + offset, take);
    return (int64_t)take;
}

static int64_t mp_vfs_write(void *u, uint64_t vfs_cap, int64_t fd,
                            uint64_t offset, const void *src, size_t len) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    if (fd <= 0 || (size_t)fd >= MOCK_VFS_MAX_FDS || !st->vfs_fds[fd].used) {
        mock_set_err(st, EBADF);
        return -1;
    }
    if (!(st->vfs_fds[fd].rights & RBT_VFS_RIGHT_WRITE)) {
        mock_set_err(st, RBT_EACCES);
        return -1;
    }
    mock_vfs_node_t *n = &st->vfs_nodes[st->vfs_fds[fd].node_idx];
    if (offset > sizeof(n->data) || len > sizeof(n->data) - (size_t)offset) {
        mock_set_err(st, ENOSPC);
        return -1;
    }
    memcpy(n->data + offset, src, len);
    if (offset + len > n->size) n->size = (size_t)(offset + len);
    return (int64_t)len;
}

static int mp_vfs_stat(void *u, uint64_t vfs_cap,
                       const char *rel_path, size_t path_len,
                       rbt_pal_vfs_stat_t *out_stat) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    int idx = mv_find_node(st, rel_path, path_len);
    if (idx < 0) {
        mock_set_err(st, RBT_ENOENT);
        return -1;
    }
    const mock_vfs_node_t *n = &st->vfs_nodes[idx];
    out_stat->is_dir = n->is_dir ? 1U : 0U;
    out_stat->reserved = 0U;
    out_stat->size = n->is_dir ? 0 : (int64_t)n->size;
    return 0;
}

static int mp_vfs_close(void *u, uint64_t vfs_cap, int64_t fd) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    if (fd <= 0 || (size_t)fd >= MOCK_VFS_MAX_FDS || !st->vfs_fds[fd].used) {
        mock_set_err(st, EBADF);
        return -1;
    }
    st->vfs_fds[fd].used = false;
    st->vfs_close_count++;
    return 0;
}

static int mp_vfs_unlink(void *u, uint64_t vfs_cap,
                         const char *rel_path, size_t path_len) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    int idx = mv_find_node(st, rel_path, path_len);
    if (idx < 0) {
        mock_set_err(st, RBT_ENOENT);
        return -1;
    }
    st->vfs_nodes[idx].used = false;
    return 0;
}

static int mp_vfs_mkdir(void *u, uint64_t vfs_cap,
                        const char *rel_path, size_t path_len) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    if (mv_find_node(st, rel_path, path_len) >= 0) {
        mock_set_err(st, EEXIST);
        return -1;
    }
    for (size_t i = 0; i < MOCK_VFS_MAX_NODES; i++) {
        if (!st->vfs_nodes[i].used) {
            mock_vfs_node_t *n = &st->vfs_nodes[i];
            memset(n, 0, sizeof(*n));
            n->used = true;
            n->is_dir = true;
            if (path_len > 0) memcpy(n->rel_path, rel_path, path_len);
            n->rel_path[path_len] = '\0';
            return 0;
        }
    }
    mock_set_err(st, ENOSPC);
    return -1;
}

static int64_t mp_vfs_list(void *u, uint64_t vfs_cap,
                           const char *rel_path, size_t path_len,
                           rbt_pal_vfs_dirent_t *out_entries,
                           size_t max_entries, uint64_t *out_total) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    int didx = mv_find_node(st, rel_path, path_len);
    if (didx < 0) {
        mock_set_err(st, RBT_ENOENT);
        return -1;
    }
    if (!st->vfs_nodes[didx].is_dir) {
        mock_set_err(st, ENOTDIR);
        return -1;
    }
    uint64_t total = 0;
    size_t written = 0;
    for (size_t i = 0; i < MOCK_VFS_MAX_NODES; i++) {
        const mock_vfs_node_t *n = &st->vfs_nodes[i];
        if (!n->used || n->rel_path[0] == '\0') continue;
        const char *rem = NULL;
        if (path_len == 0) {
            rem = n->rel_path;
        } else if (strlen(n->rel_path) > path_len + 1U &&
                   memcmp(n->rel_path, rel_path, path_len) == 0 &&
                   n->rel_path[path_len] == '/') {
            rem = n->rel_path + path_len + 1U;
        } else {
            continue;
        }
        if (strchr(rem, '/') != NULL) continue;
        total++;
        if (written < max_entries) {
            rbt_pal_vfs_dirent_t *de = &out_entries[written++];
            memset(de, 0, sizeof(*de));
            de->is_dir = n->is_dir ? 1U : 0U;
            size_t nlen = strlen(rem);
            assert(nlen <= RBT_PAL_VFS_NAME_MAX);
            de->name_len = (uint32_t)nlen;
            de->size = n->is_dir ? 0 : (int64_t)n->size;
            memcpy(de->name, rem, nlen + 1U);
        }
    }
    if (out_total) *out_total = total;
    return (int64_t)written;
}

static int mp_vfs_rename(void *u, uint64_t vfs_cap,
                         const char *old_rel_path, size_t old_path_len,
                         const char *new_rel_path, size_t new_path_len) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    int idx = mv_find_node(st, old_rel_path, old_path_len);
    if (idx < 0) {
        mock_set_err(st, RBT_ENOENT);
        return -1;
    }
    if (new_path_len >= sizeof(st->vfs_nodes[idx].rel_path)) {
        mock_set_err(st, ENAMETOOLONG);
        return -1;
    }
    if (new_path_len > 0) memcpy(st->vfs_nodes[idx].rel_path, new_rel_path, new_path_len);
    st->vfs_nodes[idx].rel_path[new_path_len] = '\0';
    return 0;
}

static int mp_vfs_truncate(void *u, uint64_t vfs_cap,
                           int64_t fd, uint64_t new_size) {
    mock_pal_state_t *st = (mock_pal_state_t *)u;
    if (!mv_check_vfs(st, vfs_cap)) return -1;
    if (fd <= 0 || (size_t)fd >= MOCK_VFS_MAX_FDS || !st->vfs_fds[fd].used) {
        mock_set_err(st, EBADF);
        return -1;
    }
    if (!(st->vfs_fds[fd].rights & RBT_VFS_RIGHT_WRITE)) {
        mock_set_err(st, RBT_EACCES);
        return -1;
    }
    mock_vfs_node_t *n = &st->vfs_nodes[st->vfs_fds[fd].node_idx];
    if (new_size > sizeof(n->data)) {
        mock_set_err(st, ENOSPC);
        return -1;
    }
    if (new_size > n->size) {
        memset(n->data + n->size, 0, (size_t)(new_size - n->size));
    }
    n->size = (size_t)new_size;
    return 0;
}

static void init_mock_pal(mock_pal_state_t *st, rbt_pal_backend_t *pal) {
    memset(st, 0, sizeof(*st));
    st->next_tid = 10;
    st->now_ns = 1000000000ULL;
    st->rng_seed = 0xCAFEBABE12345678ULL;
    st->pkg_cap = RBT_PAL_PKG_CAP_DEFAULT;
    st->vfs_cap = RBT_PAL_VFS_CAP_DEFAULT;

    st->vfs_nodes[0].used = true;
    st->vfs_nodes[0].is_dir = true;
    st->vfs_nodes[0].rel_path[0] = '\0';

    assert(mp_init_tls(st, &st->threads[0].tls) == RBT_OK);
    assert(mp_init_tls(st, &st->threads[1].tls) == RBT_OK);

    memset(pal, 0, sizeof(*pal));
    pal->user            = st;
    pal->get_errno       = mp_get_errno;
    pal->current_tls     = mp_current_tls;
    pal->init_tls        = mp_init_tls;
    pal->spawn_thread    = mp_spawn_thread;
    pal->exit_thread     = mp_exit_thread;
    pal->futex_wait      = mp_futex_wait;
    pal->futex_wake      = mp_futex_wake;
    pal->clock_now_ns    = mp_clock_now_ns;
    pal->get_random      = mp_get_random;
    pal->write_log       = mp_write_log;
    pal->pkg_open_asset  = mp_pkg_open_asset;
    pal->pkg_read_asset  = mp_pkg_read_asset;
    pal->pkg_close_asset = mp_pkg_close_asset;
    pal->vfs_open        = mp_vfs_open;
    pal->vfs_read        = mp_vfs_read;
    pal->vfs_write       = mp_vfs_write;
    pal->vfs_stat        = mp_vfs_stat;
    pal->vfs_close       = mp_vfs_close;
    pal->vfs_unlink      = mp_vfs_unlink;
    pal->vfs_mkdir       = mp_vfs_mkdir;
    pal->vfs_list        = mp_vfs_list;
    pal->vfs_rename      = mp_vfs_rename;
    pal->vfs_truncate    = mp_vfs_truncate;
}

static void add_pkg_blob(mock_pal_state_t *st, size_t idx,
                         uint64_t hi, uint64_t lo, const char *text) {
    mock_pkg_blob_t *b = &st->pkg_blobs[idx];
    b->used = true;
    b->hash_hi = hi;
    b->hash_lo = lo;
    b->size = strlen(text);
    memcpy(b->data, text, b->size);
}

/* --------------------------------------------------------------------------
 * Tests
 * -------------------------------------------------------------------------- */

static void test_pal_err_to_posix_mapping(void) {
    assert(rbt_pal_err_to_posix(RBT_OK) == 0);
    assert(rbt_pal_err_to_posix(RBT_EPERM) == EPERM);
    assert(rbt_pal_err_to_posix(-RBT_EPERM) == EPERM);
    assert(rbt_pal_err_to_posix(RBT_ENOENT) == ENOENT);
    assert(rbt_pal_err_to_posix(RBT_EAGAIN) == EAGAIN);
    assert(rbt_pal_err_to_posix(RBT_ENOMEM) == ENOMEM);
    assert(rbt_pal_err_to_posix(RBT_EACCES) == EACCES);
    assert(rbt_pal_err_to_posix(RBT_EINVAL) == EINVAL);
    assert(rbt_pal_err_to_posix(RBT_ENOSYS) == ENOSYS);
    assert(rbt_pal_err_to_posix(RBT_EREVOKED) == EPERM);
    assert(rbt_pal_err_to_posix(-RBT_EREVOKED) == EPERM);
}

static void test_pal_vfs_crud_and_revocation(void) {
    mock_pal_state_t st;
    rbt_pal_backend_t pal;
    init_mock_pal(&st, &pal);
    st.vfs_reject_dir_open = true;

    rbt_pal_vfs_adapter_t vfs_ad;
    assert(rbt_pal_vfs_adapter_init(&vfs_ad, &pal, RBT_PAL_VFS_CAP_DEFAULT) == 0);
    assert(rbt_pal_vfs_adapter_init(&vfs_ad, &pal, 0ULL) == -EINVAL);

    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, NULL) == 0);
    assert(rbt_posix_mount_pal_vfs(&ctx, "/work", false, &vfs_ad) == 0);

    /* mkdir + open(O_CREAT|O_EXCL) + write + read + stat + fstat + ftruncate */
    assert(rbt_posix_mkdir(&ctx, "/work/sub", 0755) == 0);
    assert(rbt_posix_mkdir(&ctx, "/work/sub", 0755) == -1 && errno == EEXIST);

    int fd = rbt_posix_open(&ctx, "/work/sub/data.txt", RBT_O_RDWR | RBT_O_CREAT | RBT_O_EXCL, 0644);
    assert(fd >= 0);
    assert(rbt_posix_open(&ctx, "/work/sub/data.txt", RBT_O_RDWR | RBT_O_CREAT | RBT_O_EXCL, 0644) == -1 &&
           errno == EEXIST);
    assert(rbt_posix_open(&ctx, "/work/missing.txt", RBT_O_RDONLY, 0) == -1 &&
           errno == ENOENT);

    assert(rbt_posix_write(&ctx, fd, "hello world!", 12) == 12);
    char buf[32] = {0};
    assert(rbt_posix_pread(&ctx, fd, buf, sizeof(buf), 0) == 12);
    assert(strcmp(buf, "hello world!") == 0);

    rbt_stat_t pst;
    assert(rbt_posix_stat(&ctx, "/work/sub/data.txt", &pst) == 0);
    assert((pst.st_mode & RBT_S_IFMT) == RBT_S_IFREG && pst.st_size == 12);
    assert(rbt_posix_fstat(&ctx, fd, &pst) == 0 && pst.st_size == 12);

    assert(rbt_posix_ftruncate(&ctx, fd, 5) == 0);
    assert(rbt_posix_fstat(&ctx, fd, &pst) == 0 && pst.st_size == 5);
    assert(rbt_posix_close(&ctx, fd) == 0);

    /* O_TRUNC on re-open zeroes file */
    fd = rbt_posix_open(&ctx, "/work/sub/data.txt", RBT_O_RDWR | RBT_O_TRUNC, 0644);
    assert(fd >= 0);
    assert(rbt_posix_fstat(&ctx, fd, &pst) == 0 && pst.st_size == 0);
    assert(rbt_posix_write(&ctx, fd, "abc", 3) == 3);
    assert(rbt_posix_close(&ctx, fd) == 0);

    /* rename + list + openat on directory pseudo-handle */
    assert(rbt_posix_rename(&ctx, "/work/sub/data.txt", "/work/sub/renamed.txt") == 0);
    rbt_dirent_t ents[8];
    uint64_t total = 0;
    assert(rbt_posix_list(&ctx, "/work/sub", ents, 8, &total) == 1);
    assert(total == 1 && ents[0].is_dir == 0 && strcmp(ents[0].name, "renamed.txt") == 0 &&
           ents[0].size == 3);

    int dfd = rbt_posix_open(&ctx, "/work/sub", RBT_O_RDONLY | RBT_O_DIRECTORY, 0);
    assert(dfd >= 0);
    assert(rbt_posix_open(&ctx, "/work/sub", RBT_O_WRONLY, 0) == -1 && errno == EISDIR);
    assert(rbt_posix_open(&ctx, "/work/sub/renamed.txt", RBT_O_RDONLY | RBT_O_DIRECTORY, 0) == -1 &&
           errno == ENOTDIR);
    int rfd = rbt_posix_openat(&ctx, dfd, "renamed.txt", RBT_O_RDONLY, 0);
    assert(rfd >= 0);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_read(&ctx, rfd, buf, sizeof(buf)) == 3 && strcmp(buf, "abc") == 0);
    /* Reading past EOF when PAL returns -RBT_EINVAL must yield POSIX EOF (0). */
    assert(rbt_posix_pread(&ctx, rfd, buf, 16, 4096) == 0);
    /* Distinct VFS paths must have distinct non-zero st_ino (SQLite findInodeInfo). */
    int fd2 = rbt_posix_open(&ctx, "/work/sub/other.txt", RBT_O_RDWR | RBT_O_CREAT, 0644);
    assert(fd2 >= 0);
    rbt_stat_t st1, st2;
    assert(rbt_posix_fstat(&ctx, rfd, &st1) == 0 && st1.st_ino != 0ULL);
    assert(rbt_posix_fstat(&ctx, fd2, &st2) == 0 && st2.st_ino != 0ULL);
    assert(st1.st_ino != st2.st_ino);
    assert(rbt_posix_close(&ctx, fd2) == 0);
    assert(rbt_posix_unlink(&ctx, "/work/sub/other.txt") == 0);
    assert(rbt_posix_close(&ctx, rfd) == 0);
    assert(rbt_posix_close(&ctx, dfd) == 0);

    /* Keep an open writable fd across revocation to verify every revoked op -> EPERM. */
    int live_fd = rbt_posix_open(&ctx, "/work/sub/renamed.txt", RBT_O_RDWR, 0);
    assert(live_fd >= 0);

    st.vfs_revoked = true;
    assert(rbt_posix_open(&ctx, "/work/sub/renamed.txt", RBT_O_RDONLY, 0) == -1 && errno == EPERM);
    assert(rbt_posix_read(&ctx, live_fd, buf, 1) == -1 && errno == EPERM);
    assert(rbt_posix_write(&ctx, live_fd, "x", 1) == -1 && errno == EPERM);
    assert(rbt_posix_ftruncate(&ctx, live_fd, 1) == -1 && errno == EPERM);
    assert(rbt_posix_stat(&ctx, "/work/sub/renamed.txt", &pst) == -1 && errno == EPERM);
    assert(rbt_posix_unlink(&ctx, "/work/sub/renamed.txt") == -1 && errno == EPERM);
    assert(rbt_posix_mkdir(&ctx, "/work/sub2", 0755) == -1 && errno == EPERM);
    assert(rbt_posix_rename(&ctx, "/work/sub/renamed.txt", "/work/sub/x") == -1 && errno == EPERM);
    assert(rbt_posix_list(&ctx, "/work/sub", ents, 8, &total) == -1 && errno == EPERM);

    /* Unrevoke to close cleanly and test unlink. */
    st.vfs_revoked = false;
    assert(rbt_posix_close(&ctx, live_fd) == 0);
    assert(rbt_posix_unlink(&ctx, "/work/sub/renamed.txt") == 0);
    assert(rbt_posix_stat(&ctx, "/work/sub/renamed.txt", &pst) == -1 && errno == ENOENT);

    /* RO PAL VfsScope mount rejects mutations with EROFS. */
    rbt_pal_vfs_adapter_t ro_ad;
    assert(rbt_pal_vfs_adapter_init(&ro_ad, &pal, RBT_PAL_VFS_CAP_DEFAULT) == 0);
    assert(rbt_posix_mount_pal_vfs(&ctx, "/ro", true, &ro_ad) == 0);
    assert(rbt_posix_open(&ctx, "/ro/x", RBT_O_WRONLY | RBT_O_CREAT, 0644) == -1 && errno == EROFS);
    assert(rbt_posix_mkdir(&ctx, "/ro/d", 0755) == -1 && errno == EROFS);
    assert(rbt_posix_unlink(&ctx, "/ro/x") == -1 && errno == EROFS);
    assert(rbt_posix_rename(&ctx, "/ro/x", "/ro/y") == -1 && errno == EROFS);

    rbt_posix_destroy(&ctx);
    assert(st.vfs_open_count == st.vfs_close_count);
}

static void test_pal_pkg_ro_hash_lookup(void) {
    mock_pal_state_t st;
    rbt_pal_backend_t pal;
    init_mock_pal(&st, &pal);

    add_pkg_blob(&st, 0, 0x1111111122222222ULL, 0x3333333344444444ULL, "ELF-APP-PAYLOAD");
    add_pkg_blob(&st, 1, 0xAAAABBBBCCCCDDDDULL, 0x0102030405060708ULL, "{\"name\":\"demo\"}");
    add_pkg_blob(&st, 2, 0x5555666677778888ULL, 0x9999AAAABBBBCCCCULL, "CORE-LIB");

    rbt_pal_pkg_adapter_t pkg_ad;
    assert(rbt_pal_pkg_adapter_init(&pkg_ad, &pal, RBT_PAL_PKG_CAP_DEFAULT) == 0);
    assert(rbt_pal_pkg_adapter_register(&pkg_ad, "bin/app.elf",
                                        0x1111111122222222ULL, 0x3333333344444444ULL) == 0);
    assert(rbt_pal_pkg_adapter_register(&pkg_ad, "manifest.json",
                                        0xAAAABBBBCCCCDDDDULL, 0x0102030405060708ULL) == 0);
    assert(rbt_pal_pkg_adapter_register(&pkg_ad, "lib/core.dll",
                                        0x5555666677778888ULL, 0x9999AAAABBBBCCCCULL) == 0);

    /* Reject duplicates and unsafe relative paths. */
    assert(rbt_pal_pkg_adapter_register(&pkg_ad, "manifest.json", 1ULL, 2ULL) == -EEXIST);
    assert(rbt_pal_pkg_adapter_register(&pkg_ad, "/abs/path", 1ULL, 2ULL) == -EINVAL);
    assert(rbt_pal_pkg_adapter_register(&pkg_ad, "../escape", 1ULL, 2ULL) == -EINVAL);
    assert(rbt_pal_pkg_adapter_register(&pkg_ad, "a//b", 1ULL, 2ULL) == -EINVAL);
    assert(rbt_pal_pkg_adapter_register(&pkg_ad, "", 1ULL, 2ULL) == -EINVAL);

    uint64_t hi = 0, lo = 0;
    assert(rbt_pal_pkg_adapter_lookup(&pkg_ad, "bin/app.elf", &hi, &lo) == 0);
    assert(hi == 0x1111111122222222ULL && lo == 0x3333333344444444ULL);
    assert(rbt_pal_pkg_adapter_lookup(&pkg_ad, "nope", &hi, &lo) == -ENOENT);

    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, NULL) == 0);
    assert(rbt_posix_mount_pal_pkg(&ctx, "/pkg", &pkg_ad) == 0);

    /* RO enforcement */
    assert(rbt_posix_open(&ctx, "/pkg/manifest.json", RBT_O_WRONLY, 0) == -1 && errno == EROFS);
    assert(rbt_posix_open(&ctx, "/pkg/new.txt", RBT_O_RDWR | RBT_O_CREAT, 0644) == -1 && errno == EROFS);
    assert(rbt_posix_unlink(&ctx, "/pkg/manifest.json") == -1 && errno == EROFS);
    assert(rbt_posix_mkdir(&ctx, "/pkg/sub", 0755) == -1 && errno == EROFS);
    assert(rbt_posix_rename(&ctx, "/pkg/manifest.json", "/pkg/m2") == -1 && errno == EROFS);

    /* Unknown asset -> ENOENT */
    assert(rbt_posix_open(&ctx, "/pkg/unknown.bin", RBT_O_RDONLY, 0) == -1 && errno == ENOENT);
    rbt_stat_t pst;
    assert(rbt_posix_stat(&ctx, "/pkg/unknown.bin", &pst) == -1 && errno == ENOENT);

    /* Hash-matched reads (full + offset slice + EOF) */
    int fd = rbt_posix_open(&ctx, "/pkg/bin/app.elf", RBT_O_RDONLY, 0);
    assert(fd >= 0);
    assert(st.pkg_last_hash_hi == 0x1111111122222222ULL &&
           st.pkg_last_hash_lo == 0x3333333344444444ULL);
    char buf[32] = {0};
    assert(rbt_posix_read(&ctx, fd, buf, 4) == 4 && strcmp(buf, "ELF-") == 0);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_read(&ctx, fd, buf, sizeof(buf)) == 11 && strcmp(buf, "APP-PAYLOAD") == 0);
    assert(rbt_posix_read(&ctx, fd, buf, sizeof(buf)) == 0); /* EOF */
    assert(rbt_posix_fstat(&ctx, fd, &pst) == 0);
    assert((pst.st_mode & RBT_S_IFMT) == RBT_S_IFREG && pst.st_size == 15);
    assert(rbt_posix_close(&ctx, fd) == 0);

    /* Stat & list implied directories */
    assert(rbt_posix_stat(&ctx, "/pkg", &pst) == 0 && (pst.st_mode & RBT_S_IFMT) == RBT_S_IFDIR);
    assert(rbt_posix_stat(&ctx, "/pkg/lib", &pst) == 0 && (pst.st_mode & RBT_S_IFMT) == RBT_S_IFDIR);
    rbt_dirent_t ents[8];
    uint64_t total = 0;
    assert(rbt_posix_list(&ctx, "/pkg", ents, 8, &total) == 3 && total == 3);
    assert(rbt_posix_list(&ctx, "/pkg/lib", ents, 8, &total) == 1 && total == 1);
    assert(strcmp(ents[0].name, "core.dll") == 0 && ents[0].is_dir == 0);
    int dfd = rbt_posix_open(&ctx, "/pkg/lib", RBT_O_RDONLY | RBT_O_DIRECTORY, 0);
    assert(dfd >= 0);
    assert(rbt_posix_close(&ctx, dfd) == 0);

    /* Revoked pkg cap -> EPERM */
    st.pkg_revoked = true;
    assert(rbt_posix_open(&ctx, "/pkg/manifest.json", RBT_O_RDONLY, 0) == -1 && errno == EPERM);
    assert(rbt_posix_stat(&ctx, "/pkg/manifest.json", &pst) == -1 && errno == EPERM);

    rbt_posix_destroy(&ctx);
    assert(st.pkg_open_count == st.pkg_close_count);
}

static void test_pal_clock_rng_and_log(void) {
    mock_pal_state_t st;
    rbt_pal_backend_t pal;
    init_mock_pal(&st, &pal);

    rbt_pal_log_sink_t sink = { &pal, RBT_PAL_LOG_CAP_DEFAULT };
    rbt_posix_cfg_t cfg = {
        .stdio_ops    = rbt_pal_log_stdio_ops(),
        .stdio_user   = &sink,
        .clock_now_ns = rbt_pal_adapter_clock_now_ns,
        .clock_user   = &pal,
    };
    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, &cfg) == 0);
    assert(rbt_posix_attach_stdio(&ctx, 1, RBT_O_WRONLY) == 1);
    assert(rbt_posix_attach_stdio(&ctx, 2, RBT_O_WRONLY) == 2);

    /* Capability log sink routes stdout/stderr directly to rbt_pal_write_log. */
    assert(rbt_posix_write(&ctx, 1, "hello ", 6) == 6);
    assert(rbt_posix_write(&ctx, 2, "pal!", 4) == 4);
    assert(st.log_last_cap == RBT_PAL_LOG_CAP_DEFAULT);
    assert(st.log_len == 10 && memcmp(st.log_buf, "hello pal!", 10) == 0);
    /* Writes > 256B must chunk cleanly to obey os/pal_probe.fs:maxLogWriteBytes. */
    char big_log[600];
    for (size_t i = 0; i < sizeof(big_log); i++) big_log[i] = (char)('A' + (i % 26));
    st.log_len = 0;
    st.log_calls = 0;
    assert(rbt_posix_write(&ctx, 1, big_log, sizeof(big_log)) == (int64_t)sizeof(big_log));
    assert(st.log_len == sizeof(big_log) && st.log_calls == 3U);
    assert(memcmp(st.log_buf, big_log, sizeof(big_log)) == 0);
    assert(rbt_pal_adapter_write_log(&pal, 999ULL, "x", 1) == -1 && errno == EPERM);

    /* PAL clock drives timerfd expiration deterministically. */
    int tfd = rbt_posix_timerfd_create(&ctx, RBT_CLOCK_MONOTONIC, RBT_TFD_NONBLOCK);
    assert(tfd >= 0);
    rbt_itimerspec_t spec = { .it_interval = {0, 0}, .it_value = {0, 25000000LL} };
    assert(rbt_posix_timerfd_settime(&ctx, tfd, 0, &spec, NULL) == 0);
    uint64_t ticks = 0;
    assert(rbt_posix_read(&ctx, tfd, &ticks, 8) == -1 && errno == EAGAIN);
    st.now_ns += 30000000ULL;
    assert(rbt_posix_read(&ctx, tfd, &ticks, 8) == 8 && ticks == 1);
    assert(rbt_posix_close(&ctx, tfd) == 0);

    /* getentropy & getrandom */
    uint8_t rbuf1[32] = {0}, rbuf2[32] = {0};
    assert(rbt_pal_adapter_getentropy(&pal, NULL, 0) == 0);
    assert(rbt_pal_adapter_getentropy(&pal, NULL, 8) == -1 && errno == EFAULT);
    assert(rbt_pal_adapter_getentropy(&pal, rbuf1, 257) == -1 && errno == EIO);
    assert(rbt_pal_adapter_getentropy(&pal, rbuf1, sizeof(rbuf1)) == 0);
    assert(rbt_pal_adapter_getrandom(&pal, rbuf2, sizeof(rbuf2),
                                     RBT_GRND_NONBLOCK | RBT_GRND_RANDOM) == 32);
    assert(memcmp(rbuf1, rbuf2, sizeof(rbuf1)) != 0);
    assert(rbt_pal_adapter_getrandom(&pal, rbuf2, 4, 0x80U) == -1 && errno == EINVAL);

    st.rng_force_err = RBT_EREVOKED;
    assert(rbt_pal_adapter_getentropy(&pal, rbuf1, 16) == -1 && errno == EPERM);
    assert(rbt_pal_adapter_getrandom(&pal, rbuf1, 16, 0U) == -1 && errno == EPERM);

    rbt_posix_destroy(&ctx);
}

/* Deterministic contention hook state for mutex / cond / once tests */
typedef struct mutex_hook_ctx {
    const rbt_pal_backend_t *pal;
    rbt_posix_mutex_t       *mutex;
    int                      fired;
} mutex_hook_ctx_t;

static int mutex_contention_hook(mock_pal_state_t *st, uint32_t *word,
                                 uint32_t expected, uint64_t timeout_ns) {
    (void)timeout_ns;
    mutex_hook_ctx_t *hc = (mutex_hook_ctx_t *)st->hook_ctx;
    assert(word == (uint32_t *)&hc->mutex->state);
    assert(expected == 2U);
    assert(hc->fired == 0);
    hc->fired++;
    /* Simulate owning thread releasing contended mutex while waiter sleeps. */
    assert(rbt_posix_mutex_unlock(hc->pal, hc->mutex) == 0);
    return 0;
}

typedef struct cond_hook_ctx {
    const rbt_pal_backend_t *pal;
    rbt_posix_mutex_t       *mutex;
    rbt_posix_cond_t        *cond;
    bool                    *ready;
    bool                     use_broadcast;
    int                      fired;
} cond_hook_ctx_t;

static int cond_signal_hook(mock_pal_state_t *st, uint32_t *word,
                            uint32_t expected, uint64_t timeout_ns) {
    (void)timeout_ns;
    cond_hook_ctx_t *hc = (cond_hook_ctx_t *)st->hook_ctx;
    assert(word == (uint32_t *)&hc->cond->seq);
    assert(*word == expected);
    hc->fired++;
    /* Simulate producer thread acquiring mutex, updating predicate, signaling. */
    assert(rbt_posix_mutex_lock(hc->pal, hc->mutex) == 0);
    *hc->ready = true;
    if (hc->use_broadcast) {
        assert(rbt_posix_cond_broadcast(hc->pal, hc->cond) == 0);
    } else {
        assert(rbt_posix_cond_signal(hc->pal, hc->cond) == 0);
    }
    assert(rbt_posix_mutex_unlock(hc->pal, hc->mutex) == 0);
    return 0;
}

static int cond_early_signal_hook(mock_pal_state_t *st, uint32_t *word,
                                  uint32_t expected, uint64_t timeout_ns) {
    (void)timeout_ns;
    cond_hook_ctx_t *hc = (cond_hook_ctx_t *)st->hook_ctx;
    /* Producer bumped seq before kernel entered wait -> futex_wait returns EAGAIN. */
    assert(word == (uint32_t *)&hc->cond->seq);
    assert(*word == expected);
    assert(rbt_posix_cond_signal(hc->pal, hc->cond) == 0);
    *hc->ready = true;
    hc->fired++;
    mock_set_err(st, RBT_EAGAIN);
    return -1;
}

static int g_once_runs = 0;
static void test_once_init_fn(void) {
    g_once_runs++;
}

static int once_contention_hook(mock_pal_state_t *st, uint32_t *word,
                                uint32_t expected, uint64_t timeout_ns) {
    (void)timeout_ns;
    rbt_posix_once_t *once = (rbt_posix_once_t *)st->hook_ctx;
    assert(word == (uint32_t *)&once->state);
    assert(expected == 1U);
    /* Simulate thread 0 completing init while thread 1 waits. */
    test_once_init_fn();
    atomic_store_explicit(&once->state, 2U, memory_order_release);
    return 0;
}

static int g_dtor_calls = 0;
static void *g_dtor_last_val = NULL;
static void test_tls_dtor(void *val) {
    g_dtor_calls++;
    g_dtor_last_val = val;
}

static void dummy_thread_entry(uint64_t arg0) {
    (void)arg0;
}

static void test_pal_pthread_mutex_cond_once_tls(void) {
    mock_pal_state_t st;
    rbt_pal_backend_t pal;
    init_mock_pal(&st, &pal);

    /* Thread create validation + exit */
    _Alignas(16) uint8_t stack[256];
    void *aligned_top = stack + sizeof(stack);
    rbt_posix_thread_t th;
    assert(rbt_posix_pthread_create(&pal, &th, dummy_thread_entry, stack + 13, 7ULL) == EINVAL);
    assert(rbt_posix_pthread_create(&pal, &th, dummy_thread_entry, aligned_top, 42ULL) == 0);
    assert(th.tid == 10 && st.spawn_count == 1 && st.threads[1].arg0 == 42ULL);

    if (setjmp(st.exit_jmp) == 0) {
        rbt_posix_pthread_exit(&pal, 99);
    }
    assert(st.exit_called && st.exit_code == 99);

    /* TLS init on both mock thread contexts */
    assert(rbt_posix_pthread_init_tls(&pal, &st.threads[0].tls) == 0);
    assert(rbt_posix_pthread_init_tls(&pal, &st.threads[1].tls) == 0);
    assert(st.threads[0].tls.self == &st.threads[0].tls);
    assert(st.threads[1].tls.self == &st.threads[1].tls);

    /* Mutex fast path (zero futex calls) + trylock + destroy + unlock checks */
    rbt_posix_mutex_t m = RBT_POSIX_MUTEX_INITIALIZER;
    assert(rbt_posix_mutex_unlock(&pal, &m) == EPERM);
    assert(rbt_posix_mutex_lock(&pal, &m) == 0);
    assert(rbt_posix_mutex_trylock(&m) == EBUSY);
    assert(rbt_posix_mutex_destroy(&m) == EBUSY);
    assert(rbt_posix_mutex_unlock(&pal, &m) == 0);
    assert(st.futex_wait_calls == 0 && st.futex_wake_calls == 0);
    assert(rbt_posix_mutex_trylock(&m) == 0);
    assert(rbt_posix_mutex_unlock(&pal, &m) == 0);
    assert(rbt_posix_mutex_destroy(&m) == 0);

    /* Mutex contention + unlock-wake */
    assert(rbt_posix_mutex_init(&m) == 0);
    assert(rbt_posix_mutex_lock(&pal, &m) == 0);
    mutex_hook_ctx_t mh = { &pal, &m, 0 };
    st.futex_wait_hook = mutex_contention_hook;
    st.hook_ctx = &mh;
    assert(rbt_posix_mutex_lock(&pal, &m) == 0);
    assert(mh.fired == 1);
    assert(st.futex_wait_calls == 1 && st.futex_wake_calls == 1);
    assert(st.last_wake_word == (uint32_t *)&m.state && st.last_wake_max == 1U);
    assert(rbt_posix_mutex_unlock(&pal, &m) == 0);

    /* Condvar wait + signal */
    rbt_posix_cond_t cv = RBT_POSIX_COND_INITIALIZER;
    bool ready = false;
    cond_hook_ctx_t ch = { &pal, &m, &cv, &ready, false, 0 };
    st.futex_wait_hook = cond_signal_hook;
    st.hook_ctx = &ch;
    st.futex_wake_calls = 0;
    assert(rbt_posix_mutex_lock(&pal, &m) == 0);
    assert(rbt_posix_cond_wait(&pal, &cv, &m) == 0);
    assert(ready && ch.fired == 1);
    assert(st.futex_wake_calls == 1 && st.last_wake_max == 1U);
    assert(rbt_posix_mutex_unlock(&pal, &m) == 0);

    /* Condvar wait + broadcast */
    ready = false;
    ch.use_broadcast = true;
    st.futex_wake_calls = 0;
    assert(rbt_posix_mutex_lock(&pal, &m) == 0);
    assert(rbt_posix_cond_wait(&pal, &cv, &m) == 0);
    assert(ready && st.futex_wake_calls == 1 && st.last_wake_max == UINT32_MAX);
    assert(rbt_posix_mutex_unlock(&pal, &m) == 0);

    /* Condvar EAGAIN race (signal arrived just before sleep) */
    ready = false;
    ch.fired = 0;
    st.futex_wait_hook = cond_early_signal_hook;
    assert(rbt_posix_mutex_lock(&pal, &m) == 0);
    assert(rbt_posix_cond_wait(&pal, &cv, &m) == 0);
    assert(ready && ch.fired == 1);
    assert(rbt_posix_mutex_unlock(&pal, &m) == 0);
    assert(rbt_posix_cond_destroy(&cv) == 0);

    /* Once: exactly once (sequential) */
    st.futex_wait_hook = NULL;
    st.hook_ctx = NULL;
    st.futex_wake_calls = 0;
    g_once_runs = 0;
    rbt_posix_once_t once1 = RBT_POSIX_ONCE_INITIALIZER;
    assert(rbt_posix_once(&pal, &once1, test_once_init_fn) == 0);
    assert(rbt_posix_once(&pal, &once1, test_once_init_fn) == 0);
    assert(rbt_posix_once(&pal, &once1, test_once_init_fn) == 0);
    assert(g_once_runs == 1 && st.futex_wake_calls == 1);

    /* Once: contended waiter observes state==1, waits, returns without re-running */
    g_once_runs = 0;
    rbt_posix_once_t once2 = { 1U };
    st.futex_wait_hook = once_contention_hook;
    st.hook_ctx = &once2;
    assert(rbt_posix_once(&pal, &once2, test_once_init_fn) == 0);
    assert(g_once_runs == 1);
    st.futex_wait_hook = NULL;
    st.hook_ctx = NULL;

    /* TLS isolation across two mock thread contexts + generation invalidation + dtors */
    rbt_posix_tls_table_t tbl;
    assert(rbt_posix_tls_table_init(&tbl) == 0);
    rbt_posix_key_t k1 = 0, k2 = 0;
    assert(rbt_posix_key_create(&tbl, &k1, test_tls_dtor) == 0);
    assert(rbt_posix_key_create(&tbl, &k2, NULL) == 0);

    int t0_val = 111, t1_val = 222, t0_aux = 333;
    st.cur_thread = 0;
    assert(rbt_posix_getspecific(&pal, &tbl, k1) == NULL);
    assert(rbt_posix_setspecific(&pal, &tbl, k1, &t0_val) == 0);
    assert(rbt_posix_setspecific(&pal, &tbl, k2, &t0_aux) == 0);

    st.cur_thread = 1;
    assert(rbt_posix_getspecific(&pal, &tbl, k1) == NULL);
    assert(rbt_posix_setspecific(&pal, &tbl, k1, &t1_val) == 0);
    assert(rbt_posix_getspecific(&pal, &tbl, k2) == NULL);

    /* Verify strict per-thread isolation. */
    st.cur_thread = 0;
    assert(rbt_posix_getspecific(&pal, &tbl, k1) == &t0_val);
    assert(rbt_posix_getspecific(&pal, &tbl, k2) == &t0_aux);
    st.cur_thread = 1;
    assert(rbt_posix_getspecific(&pal, &tbl, k1) == &t1_val);

    /* Destructors run ONLY for current thread's non-NULL values. */
    g_dtor_calls = 0;
    g_dtor_last_val = NULL;
    st.cur_thread = 0;
    rbt_posix_tls_run_dtors(&pal, &tbl);
    assert(g_dtor_calls == 1 && g_dtor_last_val == &t0_val);
    assert(rbt_posix_getspecific(&pal, &tbl, k1) == NULL);
    st.cur_thread = 1;
    assert(rbt_posix_getspecific(&pal, &tbl, k1) == &t1_val);

    /* Deleting & recreating key bumps generation so stale key cannot read T1's slot. */
    assert(rbt_posix_key_delete(&tbl, k1) == 0);
    assert(rbt_posix_getspecific(&pal, &tbl, k1) == NULL);
    assert(rbt_posix_setspecific(&pal, &tbl, k1, &t0_val) == EINVAL);
    rbt_posix_key_t k1_new = 0;
    assert(rbt_posix_key_create(&tbl, &k1_new, NULL) == 0);
    assert(k1_new != k1);
    assert(rbt_posix_getspecific(&pal, &tbl, k1_new) == NULL);

    /* Exhaust all RBT_PAL_TLS_SLOTS keys -> EAGAIN. */
    rbt_posix_key_t extra[RBT_PAL_TLS_SLOTS];
    size_t extra_n = 0;
    while (rbt_posix_key_create(&tbl, &extra[extra_n], NULL) == 0) {
        extra_n++;
        assert(extra_n <= RBT_PAL_TLS_SLOTS);
    }
    assert(extra_n == RBT_PAL_TLS_SLOTS - 2U);
    assert(rbt_posix_key_create(&tbl, &k1, NULL) == EAGAIN);
    for (size_t i = 0; i < extra_n; i++) {
        assert(rbt_posix_key_delete(&tbl, extra[i]) == 0);
    }
    assert(rbt_posix_key_delete(&tbl, k1_new) == 0);
    assert(rbt_posix_key_delete(&tbl, k2) == 0);
}

int main(void) {
    RUN_TEST(test_pal_err_to_posix_mapping);
    RUN_TEST(test_pal_vfs_crud_and_revocation);
    RUN_TEST(test_pal_pkg_ro_hash_lookup);
    RUN_TEST(test_pal_clock_rng_and_log);
    RUN_TEST(test_pal_pthread_mutex_cond_once_tls);
    printf("\nAll %d PAL adapter tests passed.\n", g_passed);
    return 0;
}
