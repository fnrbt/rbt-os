/* Capability-scoped POSIX runtime layer for ring-3 processes on rbt-os.
 *
 * Pure C11 implementation: zero Linux syscalls, zero ambient host paths,
 * zero global mutable state.
 */
#include "rbt_posix.h"

#include <limits.h>
#include <stdlib.h>
#include <string.h>
#if __STDC_HOSTED__
#include <threads.h>
#include <time.h>
struct rbt_host_wait {
    mtx_t lock;
    cnd_t changed;
};
#else
#include "../dotnet-pal/rbt_pal.h"
#endif

/* --------------------------------------------------------------------------
 * Internal helpers
 * -------------------------------------------------------------------------- */

static int set_err(rbt_posix_ctx_t *ctx, int err) {
    if (err < 0) err = -err;
    if (err == 0) err = EIO;
    if (ctx) ctx->last_errno = err;
    errno = err;
    return -1;
}

static int64_t set_err64(rbt_posix_ctx_t *ctx, int err) {
    (void)set_err(ctx, err);
    return -1;
}

static void clear_err(rbt_posix_ctx_t *ctx) {
    if (ctx) ctx->last_errno = 0;
}

static bool has_bad_char(const char *s, size_t len) {
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        if (c < 0x20U || c == 0x7FU) return true;
    }
    return false;
}

static bool is_valid_fd_num(int fd) {
    return fd >= 0 && (size_t)fd < RBT_POSIX_MAX_FDS;
}

static uint64_t get_now_ns(const rbt_posix_ctx_t *ctx) {
    uint64_t ns = 0;
    if (ctx && ctx->cfg.clock_now_ns) {
        if (ctx->cfg.clock_now_ns(ctx->cfg.clock_user, &ns) == 0) {
            return ns;
        }
    }
#if __STDC_HOSTED__
    struct timespec ts;
    if (timespec_get(&ts, TIME_UTC)) return (uint64_t)ts.tv_sec * 1000000000ULL + (uint64_t)ts.tv_nsec;
#else
    if (rbt_pal_clock_now_ns(&ns) == 0) return ns;
#endif
    return 0;
}

static bool timespec_valid(const rbt_timespec_t *ts) {
    if (!ts) return false;
    return ts->tv_sec >= 0 && ts->tv_nsec >= 0 && ts->tv_nsec < 1000000000LL;
}

static bool timespec_to_ns(const rbt_timespec_t *ts, uint64_t *out_ns) {
    if (!timespec_valid(ts) || !out_ns) return false;
    uint64_t sec = (uint64_t)ts->tv_sec;
    uint64_t nsec = (uint64_t)ts->tv_nsec;
    if (sec > (UINT64_MAX - nsec) / 1000000000ULL) return false;
    *out_ns = sec * 1000000000ULL + nsec;
    return true;
}

static void ns_to_timespec(uint64_t ns, rbt_timespec_t *out) {
    out->tv_sec = (int64_t)(ns / 1000000000ULL);
    out->tv_nsec = (int64_t)(ns % 1000000000ULL);
}

static bool is_write_open(uint32_t flags) {
    uint32_t acc = flags & RBT_O_ACCMODE;
    return acc == RBT_O_WRONLY || acc == RBT_O_RDWR;
}

static bool is_read_open(uint32_t flags) {
    uint32_t acc = flags & RBT_O_ACCMODE;
    return acc == RBT_O_RDONLY || acc == RBT_O_RDWR;
}

static bool is_dir_mode(uint32_t mode) {
    return (mode & RBT_S_IFMT) == RBT_S_IFDIR;
}

static size_t cstr_len_bounded(const char *s, size_t max_len) {
    if (!s) return max_len;
    size_t i = 0;
    while (i < max_len && s[i] != '\0') i++;
    return i;
}

static int copy_str(char *dst, size_t dst_sz, const char *src, size_t len) {
    if (!dst || dst_sz == 0 || len >= dst_sz) return ENAMETOOLONG;
    if (len > 0) memcpy(dst, src, len);
    dst[len] = '\0';
    return 0;
}

/* --------------------------------------------------------------------------
 * Built-in RAM tmpfs (parent-id + name tree, strict byte quota, refcounted)
 * -------------------------------------------------------------------------- */

typedef struct rbt_tmpfs_node {
    bool     in_use;
    bool     unlinked;
    bool     is_dir;
    uint64_t id;
    uint64_t parent_id;
    uint32_t refcount;
    uint32_t mode;
    uint64_t mtime_ns;
    char     name[RBT_POSIX_NAME_MAX];
    uint8_t *data;
    size_t   size;
    size_t   cap;
} rbt_tmpfs_node_t;

struct rbt_tmpfs {
    rbt_tmpfs_node_t *nodes;
    size_t            node_cap;
    uint64_t          next_id;
    size_t            used_bytes;
    size_t            quota_bytes;
};

static rbt_tmpfs_t *tmpfs_create(size_t quota_bytes) {
    rbt_tmpfs_t *fs = (rbt_tmpfs_t *)calloc(1, sizeof(*fs));
    if (!fs) return NULL;
    fs->node_cap = 32;
    fs->nodes = (rbt_tmpfs_node_t *)calloc(fs->node_cap, sizeof(*fs->nodes));
    if (!fs->nodes) {
        free(fs);
        return NULL;
    }
    fs->next_id = 2;
    fs->used_bytes = 0;
    fs->quota_bytes = quota_bytes;

    rbt_tmpfs_node_t *root = &fs->nodes[0];
    root->in_use = true;
    root->unlinked = false;
    root->is_dir = true;
    root->id = 1;
    root->parent_id = 0;
    root->refcount = 1; /* pinned */
    root->mode = RBT_S_IFDIR | 0755U;
    root->name[0] = '\0';
    return fs;
}

static void tmpfs_destroy(rbt_tmpfs_t *fs) {
    if (!fs) return;
    for (size_t i = 0; i < fs->node_cap; i++) {
        if (fs->nodes[i].in_use) {
            free(fs->nodes[i].data);
        }
    }
    free(fs->nodes);
    free(fs);
}

static rbt_tmpfs_node_t *tmpfs_find_by_id(rbt_tmpfs_t *fs, uint64_t id) {
    if (!fs || id == 0) return NULL;
    for (size_t i = 0; i < fs->node_cap; i++) {
        if (fs->nodes[i].in_use && fs->nodes[i].id == id) {
            return &fs->nodes[i];
        }
    }
    return NULL;
}

static rbt_tmpfs_node_t *tmpfs_find_child(rbt_tmpfs_t *fs, uint64_t parent_id,
                                          const char *name, size_t name_len) {
    for (size_t i = 0; i < fs->node_cap; i++) {
        rbt_tmpfs_node_t *n = &fs->nodes[i];
        if (!n->in_use || n->unlinked || n->parent_id != parent_id) continue;
        if (strlen(n->name) == name_len && memcmp(n->name, name, name_len) == 0) {
            return n;
        }
    }
    return NULL;
}

static bool tmpfs_dir_has_children(rbt_tmpfs_t *fs, uint64_t dir_id) {
    for (size_t i = 0; i < fs->node_cap; i++) {
        rbt_tmpfs_node_t *n = &fs->nodes[i];
        if (n->in_use && !n->unlinked && n->parent_id == dir_id) return true;
    }
    return false;
}

static bool tmpfs_is_descendant(rbt_tmpfs_t *fs, uint64_t candidate_id, uint64_t ancestor_id) {
    uint64_t cur = candidate_id;
    size_t guard = 0;
    while (cur != 0 && guard++ <= fs->node_cap) {
        if (cur == ancestor_id) return true;
        rbt_tmpfs_node_t *n = tmpfs_find_by_id(fs, cur);
        if (!n) break;
        cur = n->parent_id;
    }
    return false;
}

static rbt_tmpfs_node_t *tmpfs_alloc_node(rbt_tmpfs_t *fs) {
    for (size_t i = 0; i < fs->node_cap; i++) {
        if (!fs->nodes[i].in_use) {
            memset(&fs->nodes[i], 0, sizeof(fs->nodes[i]));
            fs->nodes[i].in_use = true;
            fs->nodes[i].id = fs->next_id++;
            return &fs->nodes[i];
        }
    }
    if (fs->node_cap > SIZE_MAX / 2 / sizeof(*fs->nodes)) return NULL;
    size_t new_cap = fs->node_cap * 2;
    rbt_tmpfs_node_t *grown = (rbt_tmpfs_node_t *)realloc(fs->nodes, new_cap * sizeof(*grown));
    if (!grown) return NULL;
    memset(grown + fs->node_cap, 0, (new_cap - fs->node_cap) * sizeof(*grown));
    fs->nodes = grown;
    size_t idx = fs->node_cap;
    fs->node_cap = new_cap;
    fs->nodes[idx].in_use = true;
    fs->nodes[idx].id = fs->next_id++;
    return &fs->nodes[idx];
}

static void tmpfs_maybe_reap(rbt_tmpfs_t *fs, rbt_tmpfs_node_t *n) {
    if (!fs || !n || !n->in_use) return;
    if (n->unlinked && n->refcount == 0) {
        if (n->size <= fs->used_bytes) {
            fs->used_bytes -= n->size;
        } else {
            fs->used_bytes = 0;
        }
        free(n->data);
        memset(n, 0, sizeof(*n));
    }
}

static int tmpfs_lookup(rbt_tmpfs_t *fs, const char *rel_path,
                        rbt_tmpfs_node_t **out_node) {
    uint64_t cur_id = 1; /* root */
    const char *p = rel_path;
    while (*p != '\0') {
        while (*p == '/') p++;
        if (*p == '\0') break;
        const char *seg = p;
        while (*p != '\0' && *p != '/') p++;
        size_t seg_len = (size_t)(p - seg);
        if (seg_len >= RBT_POSIX_NAME_MAX) return ENAMETOOLONG;
        rbt_tmpfs_node_t *cur = tmpfs_find_by_id(fs, cur_id);
        if (!cur || !cur->is_dir) return ENOTDIR;
        rbt_tmpfs_node_t *child = tmpfs_find_child(fs, cur_id, seg, seg_len);
        if (!child) return ENOENT;
        cur_id = child->id;
    }
    rbt_tmpfs_node_t *res = tmpfs_find_by_id(fs, cur_id);
    if (!res || res->unlinked) return ENOENT;
    *out_node = res;
    return 0;
}

static int tmpfs_lookup_parent(rbt_tmpfs_t *fs, const char *rel_path,
                               rbt_tmpfs_node_t **out_parent,
                               char *out_name, size_t out_name_sz,
                               size_t *out_name_len) {
    if (!rel_path || rel_path[0] == '\0') return EINVAL;
    const char *slash = strrchr(rel_path, '/');
    const char *name = slash ? slash + 1 : rel_path;
    size_t name_len = strlen(name);
    if (name_len == 0) return EINVAL;
    if (name_len >= RBT_POSIX_NAME_MAX || name_len >= out_name_sz) return ENAMETOOLONG;

    rbt_tmpfs_node_t *parent = NULL;
    if (!slash) {
        parent = tmpfs_find_by_id(fs, 1);
    } else {
        char parent_rel[RBT_POSIX_PATH_MAX];
        size_t plen = (size_t)(slash - rel_path);
        if (plen >= sizeof(parent_rel)) return ENAMETOOLONG;
        memcpy(parent_rel, rel_path, plen);
        parent_rel[plen] = '\0';
        int rc = tmpfs_lookup(fs, parent_rel, &parent);
        if (rc != 0) return rc;
    }
    if (!parent || !parent->is_dir) return ENOTDIR;
    memcpy(out_name, name, name_len);
    out_name[name_len] = '\0';
    *out_parent = parent;
    *out_name_len = name_len;
    return 0;
}

static int tmpfs_resize(rbt_tmpfs_t *fs, rbt_tmpfs_node_t *n, size_t new_size) {
    if (n->is_dir) return EISDIR;
    if (new_size == n->size) return 0;

    if (new_size < n->size) {
        size_t delta = n->size - new_size;
        if (new_size == 0) {
            free(n->data);
            n->data = NULL;
            n->cap = 0;
        } else {
            uint8_t *shrunk = (uint8_t *)realloc(n->data, new_size);
            if (shrunk) {
                n->data = shrunk;
                n->cap = new_size;
            }
        }
        n->size = new_size;
        fs->used_bytes -= delta;
        return 0;
    }

    size_t grow = new_size - n->size;
    if (grow > fs->quota_bytes || fs->used_bytes > fs->quota_bytes - grow) {
        return ENOSPC;
    }
    if (new_size > n->cap) {
        size_t new_cap = n->cap ? n->cap : 64;
        while (new_cap < new_size) {
            if (new_cap > SIZE_MAX / 2) {
                new_cap = new_size;
                break;
            }
            new_cap *= 2;
        }
        uint8_t *buf = (uint8_t *)realloc(n->data, new_cap);
        if (!buf) {
            buf = (uint8_t *)realloc(n->data, new_size);
            if (!buf) return ENOMEM;
            new_cap = new_size;
        }
        n->data = buf;
        n->cap = new_cap;
    }
    memset(n->data + n->size, 0, grow);
    n->size = new_size;
    fs->used_bytes += grow;
    return 0;
}

static void tmpfs_fill_stat(const rbt_tmpfs_node_t *n, rbt_stat_t *st) {
    memset(st, 0, sizeof(*st));
    st->st_ino = n->id;
    st->st_mode = n->mode;
    st->st_nlink = n->unlinked ? 0U : (n->is_dir ? 2U : 1U);
    st->st_size = (int64_t)n->size;
    st->st_mtime_ns = n->mtime_ns;
}

/* --------------------------------------------------------------------------
 * IPC / Multiplexing backing objects
 * -------------------------------------------------------------------------- */

typedef struct rbt_pipe {
    uint8_t buf[RBT_POSIX_PIPE_BUF_SIZE];
    size_t  head;
    size_t  len;
    uint32_t readers;
    uint32_t writers;
#if __STDC_HOSTED__
    mtx_t lock;
#else
    uint32_t lock;
#endif
} rbt_pipe_t;

#if __STDC_HOSTED__
static void pipe_lock(rbt_pipe_t *p) { mtx_lock(&p->lock); }
static void pipe_unlock(rbt_pipe_t *p) { mtx_unlock(&p->lock); }
#else
static void pipe_lock(rbt_pipe_t *p) { rbt_pal_mutex_lock(&p->lock); }
static void pipe_unlock(rbt_pipe_t *p) { rbt_pal_mutex_unlock(&p->lock); }
#endif

static void pipe_free(rbt_pipe_t *p) {
#if __STDC_HOSTED__
    mtx_destroy(&p->lock);
#endif
    free(p);
}

/* Snapshot before looking at descriptors. Register before comparing the
 * generation again, so an intervening transition cannot strand a waiter. */
static uint32_t io_snapshot(const rbt_posix_ctx_t *ctx) {
    return __atomic_load_n(&ctx->io_generation, __ATOMIC_SEQ_CST);
}

static void io_changed(rbt_posix_ctx_t *ctx) {
    __atomic_add_fetch(&ctx->io_generation, 1U, __ATOMIC_SEQ_CST);
    if (!__atomic_load_n(&ctx->io_waiters, __ATOMIC_SEQ_CST)) return;
#if __STDC_HOSTED__
    mtx_lock(&ctx->host_wait->lock);
    cnd_broadcast(&ctx->host_wait->changed);
    mtx_unlock(&ctx->host_wait->lock);
#else
    (void)rbt_pal_futex_wake(&ctx->io_generation, UINT32_MAX);
#endif
}

static int64_t net_snapshot(const rbt_posix_ctx_t *ctx, int timeout_ms) {
#if __STDC_HOSTED__
    (void)ctx;
    (void)timeout_ms;
    return -1;
#else
    return timeout_ms && ctx->cfg.socket_ops ? rbt_pal_net_generation() : -1;
#endif
}

/* Return 1 to rescan, 0 for a stopped clock, -1 on interruption/error.
 * UINT64_MAX means no descriptor timer or caller deadline. */
static int io_wait(rbt_posix_ctx_t *ctx, uint32_t seen, int64_t net, uint64_t due) {
    uint64_t ns = UINT64_MAX;
    if (due != UINT64_MAX) {
        uint64_t now = get_now_ns(ctx);
        if (now >= due) return 1;
        ns = due - now;
    }
    int result = 1;
    __atomic_add_fetch(&ctx->io_waiters, 1U, __ATOMIC_SEQ_CST);
#if __STDC_HOSTED__
    (void)net;
    struct rbt_host_wait *w = ctx->host_wait;
    if (ns != UINT64_MAX && ctx->cfg.sleep_ns) {
        /* An injected virtual clock advances directly to the next deadline. */
        if (io_snapshot(ctx) == seen) {
            uint64_t now = get_now_ns(ctx);
            ctx->cfg.sleep_ns(ctx->cfg.sleep_user, ns);
            if (io_snapshot(ctx) == seen && get_now_ns(ctx) == now) result = 0;
        }
    } else {
        mtx_lock(&w->lock);
        if (io_snapshot(ctx) == seen) {
            int rc;
            if (ns == UINT64_MAX) rc = cnd_wait(&w->changed, &w->lock);
            else {
                struct timespec ts;
                timespec_get(&ts, TIME_UTC);
                uint64_t total = (uint64_t)ts.tv_nsec + ns % 1000000000ULL;
                ts.tv_sec += (time_t)(ns / 1000000000ULL + total / 1000000000ULL);
                ts.tv_nsec = (long)(total % 1000000000ULL);
                rc = cnd_timedwait(&w->changed, &w->lock, &ts);
            }
            if (rc != thrd_success && rc != thrd_timedout) result = set_err(ctx, EIO);
        }
        mtx_unlock(&w->lock);
    }
#else
    uint64_t timeout = ns == UINT64_MAX ? 0 : ns;
    int rc = net < 0 ? rbt_pal_futex_wait(&ctx->io_generation, seen, timeout)
                     : rbt_pal_futex_wait_io(&ctx->io_generation, seen, timeout, net);
    if (rc < 0 && errno != EAGAIN && errno != ETIMEDOUT) result = set_err(ctx, errno);
#endif
    __atomic_sub_fetch(&ctx->io_waiters, 1U, __ATOMIC_SEQ_CST);
    return result;
}

typedef struct rbt_eventfd {
    uint64_t counter;
    bool     semaphore;
} rbt_eventfd_t;

typedef struct rbt_timerfd {
    uint64_t next_expire_ns;
    uint64_t interval_ns;
    uint64_t pending;
} rbt_timerfd_t;

typedef struct rbt_epoll_entry {
    bool             active;
    int              fd;
    uint64_t         ofd_id;
    uint32_t         events;
    uint32_t         last_reported;
    bool             oneshot_disabled;
    rbt_epoll_data_t data;
} rbt_epoll_entry_t;

typedef struct rbt_epoll {
    rbt_epoll_entry_t entries[RBT_POSIX_MAX_EPOLL_EV];
} rbt_epoll_t;

typedef struct rbt_ring_pipe {
    const rbt_ring_pipe_ops_t *ops;
    void                      *ops_user;
    uint8_t                   *bulk_base;
    size_t                     bulk_bytes;
    size_t                     tx_cursor;
    uint32_t                   next_seq;
    int64_t                    shm_handle;
} rbt_ring_pipe_t;

/* Open File Description (shared across dup/dup2/F_DUPFD). */
struct rbt_ofd {
    uint64_t      id;
    uint32_t      refcount;
    rbt_fd_kind_t kind;
    uint32_t      status_flags; /* O_ACCMODE | O_APPEND | O_NONBLOCK */
    int64_t       offset;
    bool          is_dir;
    char          path[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *mount;
    uint64_t      tmpfs_node_id;
    int64_t       backing_handle;
    int           stdio_slot;
    rbt_pipe_t   *pipe;
    rbt_ring_pipe_t *ring_pipe;
    rbt_eventfd_t *eventfd;
    rbt_timerfd_t *timerfd;
    rbt_epoll_t  *epoll;
};

/* --------------------------------------------------------------------------
 * FD table helpers
 * -------------------------------------------------------------------------- */

static rbt_ofd_t *ofd_alloc(rbt_posix_ctx_t *ctx, rbt_fd_kind_t kind, uint32_t status_flags) {
    rbt_ofd_t *ofd = (rbt_ofd_t *)calloc(1, sizeof(*ofd));
    if (!ofd) return NULL;
    ofd->id = ctx->fds.next_ofd_id++;
    if (ofd->id == 0) ofd->id = ctx->fds.next_ofd_id++;
    ofd->refcount = 1;
    ofd->kind = kind;
    ofd->status_flags = status_flags & (RBT_O_ACCMODE | RBT_O_APPEND | RBT_O_NONBLOCK);
    ofd->backing_handle = -1;
    ofd->stdio_slot = -1;
    return ofd;
}

static void ofd_release(rbt_posix_ctx_t *ctx, rbt_ofd_t *ofd) {
    if (!ofd) return;
    if (--ofd->refcount > 0) return;

    switch (ofd->kind) {
        case RBT_FD_STDIO:
            if (ctx->cfg.stdio_ops && ctx->cfg.stdio_ops->close) {
                (void)ctx->cfg.stdio_ops->close(ctx->cfg.stdio_user, ofd->stdio_slot);
            }
            break;
        case RBT_FD_VFS:
            if (ofd->mount && ofd->mount->u.vfs.close && ofd->backing_handle >= 0) {
                (void)ofd->mount->u.vfs.close(ofd->mount->ops_user,
                                              ofd->mount->cap_handle,
                                              ofd->backing_handle);
            }
            break;
        case RBT_FD_PKG:
            if (ofd->mount && ofd->mount->u.pkg.close && ofd->backing_handle >= 0) {
                (void)ofd->mount->u.pkg.close(ofd->mount->ops_user,
                                              ofd->mount->cap_handle,
                                              ofd->backing_handle);
            }
            break;
        case RBT_FD_TMPFS:
            if (ofd->mount && ofd->mount->u.tmpfs.fs && ofd->tmpfs_node_id != 0) {
                rbt_tmpfs_t *fs = ofd->mount->u.tmpfs.fs;
                rbt_tmpfs_node_t *n = tmpfs_find_by_id(fs, ofd->tmpfs_node_id);
                if (n && n->refcount > 0) {
                    n->refcount--;
                    tmpfs_maybe_reap(fs, n);
                }
            }
            break;
        case RBT_FD_PIPE_R:
            if (ofd->pipe) {
                rbt_pipe_t *p = ofd->pipe;
                pipe_lock(p);
                if (p->readers > 0) p->readers--;
                bool do_free = (p->readers == 0 && p->writers == 0);
                pipe_unlock(p);
                if (do_free) pipe_free(p);
            }
            break;
        case RBT_FD_PIPE_W:
            if (ofd->pipe) {
                rbt_pipe_t *p = ofd->pipe;
                pipe_lock(p);
                if (p->writers > 0) p->writers--;
                bool do_free = (p->readers == 0 && p->writers == 0);
                pipe_unlock(p);
                if (do_free) pipe_free(p);
            }
            break;
        case RBT_FD_EVENTFD:
            free(ofd->eventfd);
            break;
        case RBT_FD_TIMERFD:
            free(ofd->timerfd);
            break;
        case RBT_FD_SOCKET:
            if (ctx->cfg.socket_ops && ctx->cfg.socket_ops->close && ofd->backing_handle >= 0) {
                (void)ctx->cfg.socket_ops->close(ctx->cfg.socket_user, ofd->backing_handle);
            }
            break;
        case RBT_FD_EPOLL:
            free(ofd->epoll);
            break;
        case RBT_FD_RING_PIPE:
            if (ofd->ring_pipe) {
                if (ofd->ring_pipe->ops && ofd->ring_pipe->ops->close) {
                    (void)ofd->ring_pipe->ops->close(ofd->ring_pipe->ops_user);
                }
                free(ofd->ring_pipe);
            }
            break;
        case RBT_FD_VIRTFILE:
        case RBT_FD_NONE:
            break;
    }

    free(ofd);
}

static int fd_alloc_from(rbt_posix_ctx_t *ctx, int min_fd, rbt_ofd_t *ofd, uint32_t fd_flags) {
    if (min_fd < 0) return set_err(ctx, EINVAL);
    for (int fd = min_fd; (size_t)fd < RBT_POSIX_MAX_FDS; fd++) {
        if (!ctx->fds.slots[fd].ofd) {
            ctx->fds.slots[fd].ofd = ofd;
            ctx->fds.slots[fd].fd_flags = fd_flags & RBT_FD_CLOEXEC;
            return fd;
        }
    }
    return set_err(ctx, EMFILE);
}

static rbt_ofd_t *fd_get(const rbt_posix_ctx_t *ctx, int fd, uint32_t *out_fd_flags) {
    if (!ctx || !ctx->initialized || !is_valid_fd_num(fd)) return NULL;
    if (!ctx->fds.slots[fd].ofd) return NULL;
    if (out_fd_flags) *out_fd_flags = ctx->fds.slots[fd].fd_flags;
    return ctx->fds.slots[fd].ofd;
}

/* --------------------------------------------------------------------------
 * Mount lookup & strict path normalization / containment
 * -------------------------------------------------------------------------- */

static bool mount_matches_abs(const rbt_mount_t *m, const char *abs_path, size_t abs_len) {
    if (!m->active) return false;
    if (m->kind == RBT_MNT_VIRTFILE) {
        return abs_len == m->path_len && memcmp(abs_path, m->path, abs_len) == 0;
    }
    if (m->path_len == 1 && m->path[0] == '/') {
        return abs_len >= 1 && abs_path[0] == '/';
    }
    if (abs_len == m->path_len && memcmp(abs_path, m->path, m->path_len) == 0) {
        return true;
    }
    if (abs_len > m->path_len &&
        memcmp(abs_path, m->path, m->path_len) == 0 &&
        abs_path[m->path_len] == '/') {
        return true;
    }
    return false;
}

static const rbt_mount_t *find_mount_longest(const rbt_vfs_ns_t *ns,
                                             const char *abs_path, size_t abs_len) {
    const rbt_mount_t *best = NULL;
    size_t best_len = 0;
    for (size_t i = 0; i < RBT_POSIX_MAX_MOUNTS; i++) {
        const rbt_mount_t *m = &ns->mounts[i];
        if (!mount_matches_abs(m, abs_path, abs_len)) continue;
        if (!best || m->path_len > best_len ||
            (m->path_len == best_len && m->kind == RBT_MNT_VIRTFILE)) {
            best = m;
            best_len = m->path_len;
        }
    }
    return best;
}

static size_t count_path_depth(const char *abs_path) {
    if (!abs_path || abs_path[0] != '/' || abs_path[1] == '\0') return 0;
    size_t depth = 0;
    const char *p = abs_path;
    while (*p) {
        while (*p == '/') p++;
        if (!*p) break;
        depth++;
        while (*p && *p != '/') p++;
    }
    return depth;
}

static int build_abs_from_segs(char segs[][RBT_POSIX_NAME_MAX],
                               const size_t seg_lens[], size_t depth,
                               char *out_abs, size_t out_abs_sz) {
    if (out_abs_sz < 2) return ENAMETOOLONG;
    if (depth == 0) {
        out_abs[0] = '/';
        out_abs[1] = '\0';
        return 0;
    }
    size_t pos = 0;
    for (size_t i = 0; i < depth; i++) {
        if (pos + 1 + seg_lens[i] >= out_abs_sz) return ENAMETOOLONG;
        out_abs[pos++] = '/';
        memcpy(out_abs + pos, segs[i], seg_lens[i]);
        pos += seg_lens[i];
    }
    out_abs[pos] = '\0';
    return 0;
}

static int split_into_segs(const char *abs_path,
                           char segs[][RBT_POSIX_NAME_MAX],
                           size_t seg_lens[], size_t max_segs, size_t *out_depth) {
    size_t depth = 0;
    const char *p = abs_path;
    while (*p) {
        while (*p == '/') p++;
        if (!*p) break;
        const char *seg = p;
        while (*p && *p != '/') p++;
        size_t len = (size_t)(p - seg);
        if (len >= RBT_POSIX_NAME_MAX) return ENAMETOOLONG;
        if (depth >= max_segs) return ENAMETOOLONG;
        memcpy(segs[depth], seg, len);
        segs[depth][len] = '\0';
        seg_lens[depth] = len;
        depth++;
    }
    *out_depth = depth;
    return 0;
}

static int resolve_path_len(const rbt_posix_ctx_t *ctx, int dirfd,
                            const char *path, size_t path_len,
                            char *out_abs, size_t out_abs_sz,
                            const rbt_mount_t **out_mount,
                            char *out_rel, size_t out_rel_sz) {
    if (!ctx || !ctx->initialized || !path || path_len == 0) return EINVAL;
    if (path_len >= RBT_POSIX_PATH_MAX) return ENAMETOOLONG;
    if (has_bad_char(path, path_len)) return EINVAL;

    char segs[64][RBT_POSIX_NAME_MAX];
    size_t seg_lens[64];
    size_t depth = 0;
    size_t min_depth = 0;

    if (path[0] != '/') {
        const char *base = ctx->ns.cwd[0] ? ctx->ns.cwd : "/";
        if (dirfd != RBT_AT_FDCWD) {
            const rbt_ofd_t *dofd = fd_get(ctx, dirfd, NULL);
            if (!dofd) return EBADF;
            if (!dofd->is_dir) return ENOTDIR;
            base = dofd->path;
            if (dofd->mount) {
                min_depth = count_path_depth(dofd->mount->path);
            }
        }
        int rc = split_into_segs(base, segs, seg_lens, 64, &depth);
        if (rc != 0) return rc;
        /* Check if base itself matches a mount and lock min_depth to at least that root. */
        size_t base_len = strlen(base);
        const rbt_mount_t *bm = find_mount_longest(&ctx->ns, base, base_len);
        if (bm) {
            size_t md = count_path_depth(bm->path);
            if (md > min_depth) min_depth = md;
        }
    }

    char cur_abs[RBT_POSIX_PATH_MAX];
    size_t i = 0;
    while (i < path_len) {
        while (i < path_len && path[i] == '/') i++;
        if (i >= path_len) break;
        size_t start = i;
        while (i < path_len && path[i] != '/') i++;
        size_t seg_len = i - start;
        const char *seg = path + start;

        if (seg_len == 1 && seg[0] == '.') {
            continue;
        }
        if (seg_len == 2 && seg[0] == '.' && seg[1] == '.') {
            /* Before popping, ensure we don't escape the deepest matched mount root or '/'. */
            if (depth == 0 || depth <= min_depth) {
                return EACCES;
            }
            depth--;
            continue;
        }
        if (seg_len >= RBT_POSIX_NAME_MAX || depth >= 64) {
            return ENAMETOOLONG;
        }
        memcpy(segs[depth], seg, seg_len);
        segs[depth][seg_len] = '\0';
        seg_lens[depth] = seg_len;
        depth++;

        /* Lock min_depth whenever descending enters a mount root. */
        int rc = build_abs_from_segs(segs, seg_lens, depth, cur_abs, sizeof(cur_abs));
        if (rc != 0) return rc;
        const rbt_mount_t *m = find_mount_longest(&ctx->ns, cur_abs, strlen(cur_abs));
        if (m) {
            size_t md = count_path_depth(m->path);
            if (md > min_depth && depth >= md) {
                min_depth = md;
            }
        }
    }

    int rc = build_abs_from_segs(segs, seg_lens, depth, cur_abs, sizeof(cur_abs));
    if (rc != 0) return rc;

    size_t abs_len = strlen(cur_abs);
    if (out_abs) {
        rc = copy_str(out_abs, out_abs_sz, cur_abs, abs_len);
        if (rc != 0) return rc;
    }

    const rbt_mount_t *mount = find_mount_longest(&ctx->ns, cur_abs, abs_len);
    if (out_mount) *out_mount = mount;
    if (out_rel) {
        if (!mount) {
            if (out_rel_sz > 0) out_rel[0] = '\0';
        } else if (mount->kind == RBT_MNT_VIRTFILE) {
            rc = copy_str(out_rel, out_rel_sz, "", 0);
            if (rc != 0) return rc;
        } else if (mount->path_len == 1 && mount->path[0] == '/') {
            const char *rel = cur_abs + 1;
            rc = copy_str(out_rel, out_rel_sz, rel, strlen(rel));
            if (rc != 0) return rc;
        } else if (abs_len == mount->path_len) {
            rc = copy_str(out_rel, out_rel_sz, "", 0);
            if (rc != 0) return rc;
        } else {
            const char *rel = cur_abs + mount->path_len + 1;
            rc = copy_str(out_rel, out_rel_sz, rel, strlen(rel));
            if (rc != 0) return rc;
        }
    }
    return 0;
}

int rbt_vfs_resolve_path(const rbt_posix_ctx_t *ctx, int dirfd, const char *path,
                         char *out_abs, size_t out_abs_sz,
                         const rbt_mount_t **out_mount,
                         char *out_rel, size_t out_rel_sz) {
    if (!path) return EINVAL;
    size_t len = cstr_len_bounded(path, RBT_POSIX_PATH_MAX);
    if (len >= RBT_POSIX_PATH_MAX) return ENAMETOOLONG;
    return resolve_path_len(ctx, dirfd, path, len, out_abs, out_abs_sz,
                            out_mount, out_rel, out_rel_sz);
}

static int validate_mount_path(const char *path, char *out_norm, size_t out_sz, size_t *out_len) {
    if (!path || path[0] != '/') return EINVAL;
    size_t len = cstr_len_bounded(path, RBT_POSIX_PATH_MAX);
    if (len == 0 || len >= RBT_POSIX_PATH_MAX) return ENAMETOOLONG;
    if (has_bad_char(path, len)) return EINVAL;

    char segs[64][RBT_POSIX_NAME_MAX];
    size_t seg_lens[64];
    size_t depth = 0;
    size_t i = 0;
    while (i < len) {
        while (i < len && path[i] == '/') i++;
        if (i >= len) break;
        size_t start = i;
        while (i < len && path[i] != '/') i++;
        size_t slen = i - start;
        if ((slen == 1 && path[start] == '.') ||
            (slen == 2 && path[start] == '.' && path[start + 1] == '.')) {
            return EINVAL;
        }
        if (slen >= RBT_POSIX_NAME_MAX || depth >= 64) return ENAMETOOLONG;
        memcpy(segs[depth], path + start, slen);
        segs[depth][slen] = '\0';
        seg_lens[depth] = slen;
        depth++;
    }
    int rc = build_abs_from_segs(segs, seg_lens, depth, out_norm, out_sz);
    if (rc != 0) return rc;
    *out_len = strlen(out_norm);
    return 0;
}

static rbt_mount_t *alloc_mount_slot(rbt_posix_ctx_t *ctx, const char *norm_path,
                                     size_t norm_len, rbt_mount_kind_t kind) {
    for (size_t i = 0; i < RBT_POSIX_MAX_MOUNTS; i++) {
        rbt_mount_t *m = &ctx->ns.mounts[i];
        if (m->active && m->path_len == norm_len &&
            memcmp(m->path, norm_path, norm_len) == 0) {
            (void)set_err(ctx, EEXIST);
            return NULL;
        }
    }
    for (size_t i = 0; i < RBT_POSIX_MAX_MOUNTS; i++) {
        rbt_mount_t *m = &ctx->ns.mounts[i];
        if (!m->active) {
            memset(m, 0, sizeof(*m));
            m->active = true;
            m->kind = kind;
            memcpy(m->path, norm_path, norm_len + 1);
            m->path_len = norm_len;
            ctx->ns.mount_count++;
            return m;
        }
    }
    (void)set_err(ctx, ENOSPC);
    return NULL;
}

/* --------------------------------------------------------------------------
 * Context lifecycle & mount registration
 * -------------------------------------------------------------------------- */

int rbt_posix_init(rbt_posix_ctx_t *ctx, const rbt_posix_cfg_t *cfg) {
    if (!ctx) return set_err(NULL, EINVAL);
    memset(ctx, 0, sizeof(*ctx));
    if (cfg) ctx->cfg = *cfg;
    ctx->ns.cwd[0] = '/';
    ctx->ns.cwd[1] = '\0';
    ctx->fds.next_ofd_id = 1;
#if __STDC_HOSTED__
    struct rbt_host_wait *w = malloc(sizeof(*w));
    if (!w) return set_err(ctx, ENOMEM);
    if (mtx_init(&w->lock, mtx_plain) != thrd_success) {
        free(w);
        return set_err(ctx, ENOMEM);
    }
    if (cnd_init(&w->changed) != thrd_success) {
        mtx_destroy(&w->lock);
        free(w);
        return set_err(ctx, ENOMEM);
    }
    ctx->host_wait = w;
#endif
    ctx->initialized = true;
    clear_err(ctx);
    return 0;
}

void rbt_posix_destroy(rbt_posix_ctx_t *ctx) {
    if (!ctx || !ctx->initialized) return;

    /* Close all open FDs before destroying tmpfs/virtfile backing mounts. */
    for (size_t i = 0; i < RBT_POSIX_MAX_FDS; i++) {
        if (ctx->fds.slots[i].ofd) {
            ofd_release(ctx, ctx->fds.slots[i].ofd);
            ctx->fds.slots[i].ofd = NULL;
            ctx->fds.slots[i].fd_flags = 0;
        }
    }

    for (size_t i = 0; i < RBT_POSIX_MAX_MOUNTS; i++) {
        rbt_mount_t *m = &ctx->ns.mounts[i];
        if (!m->active) continue;
        if (m->kind == RBT_MNT_TMPFS) {
            tmpfs_destroy(m->u.tmpfs.fs);
        } else if (m->kind == RBT_MNT_VIRTFILE) {
            free(m->u.virtfile.data);
        }
        memset(m, 0, sizeof(*m));
    }
    ctx->ns.mount_count = 0;
#if __STDC_HOSTED__
    cnd_destroy(&ctx->host_wait->changed);
    mtx_destroy(&ctx->host_wait->lock);
    free(ctx->host_wait);
#endif
    ctx->initialized = false;
}

int rbt_posix_errno(const rbt_posix_ctx_t *ctx) {
    return ctx ? ctx->last_errno : errno;
}

int rbt_posix_attach_stdio(rbt_posix_ctx_t *ctx, int fd, uint32_t accmode) {
    if (!ctx || !ctx->initialized || !is_valid_fd_num(fd)) return set_err(ctx, EINVAL);
    uint32_t acc = accmode & RBT_O_ACCMODE;
    if (acc != RBT_O_RDONLY && acc != RBT_O_WRONLY && acc != RBT_O_RDWR) {
        return set_err(ctx, EINVAL);
    }
    if (ctx->fds.slots[fd].ofd) {
        ofd_release(ctx, ctx->fds.slots[fd].ofd);
        ctx->fds.slots[fd].ofd = NULL;
    }
    rbt_ofd_t *ofd = ofd_alloc(ctx, RBT_FD_STDIO, acc);
    if (!ofd) return set_err(ctx, ENOMEM);
    ofd->stdio_slot = fd;
    ctx->fds.slots[fd].ofd = ofd;
    ctx->fds.slots[fd].fd_flags = 0;
    clear_err(ctx);
    return fd;
}

int rbt_posix_register_socket(rbt_posix_ctx_t *ctx, int64_t sock_handle,
                              uint32_t status_flags, uint32_t fd_flags) {
    if (!ctx || !ctx->initialized || sock_handle < 0) return set_err(ctx, EINVAL);
    rbt_ofd_t *ofd = ofd_alloc(ctx, RBT_FD_SOCKET, RBT_O_RDWR | (status_flags & RBT_O_NONBLOCK));
    if (!ofd) return set_err(ctx, ENOMEM);
    ofd->backing_handle = sock_handle;
    int fd = fd_alloc_from(ctx, 0, ofd, fd_flags);
    if (fd < 0) {
        ofd_release(ctx, ofd);
        return -1;
    }
    clear_err(ctx);
    return fd;
}

int rbt_posix_socket_handle(const rbt_posix_ctx_t *ctx, int fd, int64_t *out_handle) {
    if (!ctx || !ctx->initialized || !out_handle) return EINVAL;
    const rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return EBADF;
    if (ofd->kind != RBT_FD_SOCKET) return EINVAL;
    *out_handle = ofd->backing_handle;
    return 0;
}

int rbt_vfs_mount_pkg(rbt_posix_ctx_t *ctx, const char *mount_path,
                      uint64_t pkg_cap, const rbt_pkg_ops_t *ops, void *user) {
    if (!ctx || !ctx->initialized || !ops) return set_err(ctx, EINVAL);
    char norm[RBT_POSIX_PATH_MAX];
    size_t norm_len = 0;
    int rc = validate_mount_path(mount_path, norm, sizeof(norm), &norm_len);
    if (rc != 0) return set_err(ctx, rc);
    rbt_mount_t *m = alloc_mount_slot(ctx, norm, norm_len, RBT_MNT_PKG);
    if (!m) return -1;
    m->read_only = true;
    m->cap_handle = pkg_cap;
    m->ops_user = user;
    m->u.pkg = *ops;
    clear_err(ctx);
    return 0;
}

int rbt_vfs_mount_vfs(rbt_posix_ctx_t *ctx, const char *mount_path,
                      uint64_t vfs_cap, bool read_only,
                      const rbt_vfs_ops_t *ops, void *user) {
    if (!ctx || !ctx->initialized || !ops) return set_err(ctx, EINVAL);
    char norm[RBT_POSIX_PATH_MAX];
    size_t norm_len = 0;
    int rc = validate_mount_path(mount_path, norm, sizeof(norm), &norm_len);
    if (rc != 0) return set_err(ctx, rc);
    rbt_mount_t *m = alloc_mount_slot(ctx, norm, norm_len, RBT_MNT_VFS);
    if (!m) return -1;
    m->read_only = read_only;
    m->cap_handle = vfs_cap;
    m->ops_user = user;
    m->u.vfs = *ops;
    clear_err(ctx);
    return 0;
}

int rbt_vfs_mount_tmpfs(rbt_posix_ctx_t *ctx, const char *mount_path,
                        size_t quota_bytes) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    char norm[RBT_POSIX_PATH_MAX];
    size_t norm_len = 0;
    int rc = validate_mount_path(mount_path, norm, sizeof(norm), &norm_len);
    if (rc != 0) return set_err(ctx, rc);
    rbt_tmpfs_t *fs = tmpfs_create(quota_bytes);
    if (!fs) return set_err(ctx, ENOMEM);
    rbt_mount_t *m = alloc_mount_slot(ctx, norm, norm_len, RBT_MNT_TMPFS);
    if (!m) {
        tmpfs_destroy(fs);
        return -1;
    }
    m->read_only = false;
    m->u.tmpfs.fs = fs;
    clear_err(ctx);
    return 0;
}

int rbt_vfs_mount_virtfile(rbt_posix_ctx_t *ctx, const char *file_path,
                           const void *data, size_t len) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    if (len > 0 && !data) return set_err(ctx, EINVAL);
    char norm[RBT_POSIX_PATH_MAX];
    size_t norm_len = 0;
    int rc = validate_mount_path(file_path, norm, sizeof(norm), &norm_len);
    if (rc != 0) return set_err(ctx, rc);
    if (norm_len == 1) return set_err(ctx, EINVAL); /* cannot mount virtfile at "/" */

    uint8_t *copy = NULL;
    if (len > 0) {
        copy = (uint8_t *)malloc(len);
        if (!copy) return set_err(ctx, ENOMEM);
        memcpy(copy, data, len);
    }
    rbt_mount_t *m = alloc_mount_slot(ctx, norm, norm_len, RBT_MNT_VIRTFILE);
    if (!m) {
        free(copy);
        return -1;
    }
    m->read_only = true;
    m->u.virtfile.data = copy;
    m->u.virtfile.len = len;
    clear_err(ctx);
    return 0;
}

int rbt_vfs_tmpfs_usage(const rbt_posix_ctx_t *ctx, const char *mount_path,
                        size_t *out_used, size_t *out_quota) {
    if (!ctx || !ctx->initialized || !mount_path) return EINVAL;
    char norm[RBT_POSIX_PATH_MAX];
    size_t norm_len = 0;
    int rc = validate_mount_path(mount_path, norm, sizeof(norm), &norm_len);
    if (rc != 0) return rc;
    for (size_t i = 0; i < RBT_POSIX_MAX_MOUNTS; i++) {
        const rbt_mount_t *m = &ctx->ns.mounts[i];
        if (m->active && m->kind == RBT_MNT_TMPFS &&
            m->path_len == norm_len && memcmp(m->path, norm, norm_len) == 0) {
            if (out_used) *out_used = m->u.tmpfs.fs->used_bytes;
            if (out_quota) *out_quota = m->u.tmpfs.fs->quota_bytes;
            return 0;
        }
    }
    return ENOENT;
}

int rbt_posix_chdir(rbt_posix_ctx_t *ctx, const char *path) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    char abs_path[RBT_POSIX_PATH_MAX];
    char rel_path[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *mount = NULL;
    int rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, path, abs_path, sizeof(abs_path),
                                  &mount, rel_path, sizeof(rel_path));
    if (rc != 0) return set_err(ctx, rc);
    if (!mount) return set_err(ctx, ENOENT);
    rbt_stat_t st;
    rc = rbt_posix_stat(ctx, abs_path, &st);
    if (rc != 0) return -1;
    if (!is_dir_mode(st.st_mode)) return set_err(ctx, ENOTDIR);
    memcpy(ctx->ns.cwd, abs_path, strlen(abs_path) + 1);
    clear_err(ctx);
    return 0;
}

const char *rbt_posix_getcwd(const rbt_posix_ctx_t *ctx, char *buf, size_t size) {
    if (!ctx || !ctx->initialized || !buf || size == 0) {
        errno = EINVAL;
        return NULL;
    }
    size_t len = strlen(ctx->ns.cwd);
    if (len >= size) {
        errno = ENAMETOOLONG;
        return NULL;
    }
    memcpy(buf, ctx->ns.cwd, len + 1);
    return buf;
}

/* --------------------------------------------------------------------------
 * open / openat
 * -------------------------------------------------------------------------- */

int rbt_posix_openat(rbt_posix_ctx_t *ctx, int dirfd, const char *path,
                     uint32_t flags, uint32_t mode) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    char abs_path[RBT_POSIX_PATH_MAX];
    char rel_path[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *mount = NULL;
    int rc = rbt_vfs_resolve_path(ctx, dirfd, path, abs_path, sizeof(abs_path),
                                  &mount, rel_path, sizeof(rel_path));
    if (rc != 0) return set_err(ctx, rc);
    if (!mount) return set_err(ctx, ENOENT);

    bool wants_write = is_write_open(flags) ||
                       (flags & (RBT_O_CREAT | RBT_O_TRUNC | RBT_O_APPEND)) != 0;
    if (mount->read_only && wants_write) {
        return set_err(ctx, EROFS);
    }

    uint32_t fd_flags = (flags & RBT_O_CLOEXEC) ? RBT_FD_CLOEXEC : 0U;
    rbt_ofd_t *ofd = NULL;

    switch (mount->kind) {
        case RBT_MNT_VIRTFILE: {
            if (flags & RBT_O_DIRECTORY) return set_err(ctx, ENOTDIR);
            if (rel_path[0] != '\0') return set_err(ctx, ENOENT);
            ofd = ofd_alloc(ctx, RBT_FD_VIRTFILE, flags);
            if (!ofd) return set_err(ctx, ENOMEM);
            ofd->mount = mount;
            ofd->is_dir = false;
            break;
        }
        case RBT_MNT_PKG: {
            if (!mount->u.pkg.open) return set_err(ctx, ENOSYS);
            int64_t handle = -1;
            uint64_t sz = 0;
            uint32_t is_dir = 0;
            rc = mount->u.pkg.open(mount->ops_user, mount->cap_handle,
                                   rel_path, &handle, &sz, &is_dir);
            if (rc < 0) return set_err(ctx, -rc);
            if (rc > 0) return set_err(ctx, rc);
            if ((flags & RBT_O_DIRECTORY) && !is_dir) {
                if (mount->u.pkg.close) {
                    (void)mount->u.pkg.close(mount->ops_user, mount->cap_handle, handle);
                }
                return set_err(ctx, ENOTDIR);
            }
            ofd = ofd_alloc(ctx, RBT_FD_PKG, flags);
            if (!ofd) {
                if (mount->u.pkg.close) {
                    (void)mount->u.pkg.close(mount->ops_user, mount->cap_handle, handle);
                }
                return set_err(ctx, ENOMEM);
            }
            ofd->mount = mount;
            ofd->backing_handle = handle;
            ofd->is_dir = is_dir != 0;
            break;
        }
        case RBT_MNT_VFS: {
            if (!mount->u.vfs.open) return set_err(ctx, ENOSYS);
            int64_t handle = -1;
            uint32_t is_dir = 0;
            rc = mount->u.vfs.open(mount->ops_user, mount->cap_handle,
                                   rel_path, flags, mode, &handle, &is_dir);
            if (rc < 0) return set_err(ctx, -rc);
            if (rc > 0) return set_err(ctx, rc);
            if ((flags & RBT_O_DIRECTORY) && !is_dir) {
                if (mount->u.vfs.close) {
                    (void)mount->u.vfs.close(mount->ops_user, mount->cap_handle, handle);
                }
                return set_err(ctx, ENOTDIR);
            }
            if (is_dir && is_write_open(flags)) {
                if (mount->u.vfs.close) {
                    (void)mount->u.vfs.close(mount->ops_user, mount->cap_handle, handle);
                }
                return set_err(ctx, EISDIR);
            }
            ofd = ofd_alloc(ctx, RBT_FD_VFS, flags);
            if (!ofd) {
                if (mount->u.vfs.close) {
                    (void)mount->u.vfs.close(mount->ops_user, mount->cap_handle, handle);
                }
                return set_err(ctx, ENOMEM);
            }
            ofd->mount = mount;
            ofd->backing_handle = handle;
            ofd->is_dir = is_dir != 0;
            break;
        }
        case RBT_MNT_TMPFS: {
            rbt_tmpfs_t *fs = mount->u.tmpfs.fs;
            rbt_tmpfs_node_t *node = NULL;
            rc = tmpfs_lookup(fs, rel_path, &node);
            if (rc == 0) {
                if ((flags & (RBT_O_CREAT | RBT_O_EXCL)) == (RBT_O_CREAT | RBT_O_EXCL)) {
                    return set_err(ctx, EEXIST);
                }
                if ((flags & RBT_O_DIRECTORY) && !node->is_dir) {
                    return set_err(ctx, ENOTDIR);
                }
                if (node->is_dir && is_write_open(flags)) {
                    return set_err(ctx, EISDIR);
                }
                if ((flags & RBT_O_TRUNC) && is_write_open(flags)) {
                    rc = tmpfs_resize(fs, node, 0);
                    if (rc != 0) return set_err(ctx, rc);
                    node->mtime_ns = get_now_ns(ctx);
                }
            } else if (rc == ENOENT && (flags & RBT_O_CREAT)) {
                if (flags & RBT_O_DIRECTORY) return set_err(ctx, ENOTDIR);
                rbt_tmpfs_node_t *parent = NULL;
                char name[RBT_POSIX_NAME_MAX];
                size_t name_len = 0;
                rc = tmpfs_lookup_parent(fs, rel_path, &parent, name, sizeof(name), &name_len);
                if (rc != 0) return set_err(ctx, rc);
                node = tmpfs_alloc_node(fs);
                if (!node) return set_err(ctx, ENOMEM);
                node->parent_id = parent->id;
                node->is_dir = false;
                node->mode = RBT_S_IFREG | (mode & 0777U ? (mode & 0777U) : 0644U);
                node->mtime_ns = get_now_ns(ctx);
                memcpy(node->name, name, name_len + 1);
            } else {
                return set_err(ctx, rc);
            }

            ofd = ofd_alloc(ctx, RBT_FD_TMPFS, flags);
            if (!ofd) return set_err(ctx, ENOMEM);
            node->refcount++;
            ofd->mount = mount;
            ofd->tmpfs_node_id = node->id;
            ofd->is_dir = node->is_dir;
            break;
        }
        case RBT_MNT_NONE:
            return set_err(ctx, ENOENT);
    }

    memcpy(ofd->path, abs_path, strlen(abs_path) + 1);
    int fd = fd_alloc_from(ctx, 0, ofd, fd_flags);
    if (fd < 0) {
        ofd_release(ctx, ofd);
        return -1;
    }
    clear_err(ctx);
    return fd;
}

int rbt_posix_open(rbt_posix_ctx_t *ctx, const char *path, uint32_t flags, uint32_t mode) {
    return rbt_posix_openat(ctx, RBT_AT_FDCWD, path, flags, mode);
}

/* --------------------------------------------------------------------------
 * timerfd expiration helper
 * -------------------------------------------------------------------------- */

static void timerfd_refresh(const rbt_posix_ctx_t *ctx, rbt_timerfd_t *t) {
    if (!t || t->next_expire_ns == 0) return;
    uint64_t now = get_now_ns(ctx);
    if (now < t->next_expire_ns) return;
    if (t->interval_ns == 0) {
        if (t->pending < UINT64_MAX) t->pending++;
        t->next_expire_ns = 0;
    } else {
        uint64_t delta = now - t->next_expire_ns;
        uint64_t ticks = 1ULL + (delta / t->interval_ns);
        if (ticks > UINT64_MAX - t->pending) {
            t->pending = UINT64_MAX;
        } else {
            t->pending += ticks;
        }
        if (ticks <= (UINT64_MAX - t->next_expire_ns) / t->interval_ns) {
            t->next_expire_ns += ticks * t->interval_ns;
        } else {
            t->next_expire_ns = 0;
        }
    }
}

/* --------------------------------------------------------------------------
 * read / write / pread / pwrite / lseek
 * -------------------------------------------------------------------------- */

static int64_t read_at(rbt_posix_ctx_t *ctx, rbt_ofd_t *ofd, void *buf, size_t count,
                       int64_t offset, bool update_offset) {
    if (!is_read_open(ofd->status_flags)) return set_err64(ctx, EBADF);
    if (offset < 0) return set_err64(ctx, EINVAL);
    if (ofd->is_dir) return set_err64(ctx, EISDIR);
    if (count == 0) {
        clear_err(ctx);
        return 0;
    }

    int64_t n = 0;
    switch (ofd->kind) {
        case RBT_FD_VIRTFILE: {
            const uint8_t *data = ofd->mount->u.virtfile.data;
            size_t total = ofd->mount->u.virtfile.len;
            if ((uint64_t)offset >= (uint64_t)total) return 0;
            size_t avail = total - (size_t)offset;
            size_t take = count < avail ? count : avail;
            memcpy(buf, data + (size_t)offset, take);
            n = (int64_t)take;
            break;
        }
        case RBT_FD_TMPFS: {
            rbt_tmpfs_node_t *node = tmpfs_find_by_id(ofd->mount->u.tmpfs.fs, ofd->tmpfs_node_id);
            if (!node) return set_err64(ctx, EIO);
            if ((uint64_t)offset >= (uint64_t)node->size) return 0;
            size_t avail = node->size - (size_t)offset;
            size_t take = count < avail ? count : avail;
            memcpy(buf, node->data + (size_t)offset, take);
            n = (int64_t)take;
            break;
        }
        case RBT_FD_PKG:
            if (!ofd->mount->u.pkg.read) return set_err64(ctx, ENOSYS);
            n = ofd->mount->u.pkg.read(ofd->mount->ops_user, ofd->mount->cap_handle,
                                       ofd->backing_handle, (uint64_t)offset, buf, count);
            if (n < 0) return set_err64(ctx, (int)(-n));
            break;
        case RBT_FD_VFS:
            if (!ofd->mount->u.vfs.read) return set_err64(ctx, ENOSYS);
            n = ofd->mount->u.vfs.read(ofd->mount->ops_user, ofd->mount->cap_handle,
                                       ofd->backing_handle, (uint64_t)offset, buf, count);
            if (n == -EINVAL && offset > 0) {
                /* os/pal_probe.fs:sysVfsRead returns -RBT_EINVAL when offset > file_size.
                 * POSIX read()/pread() must report 0 (EOF) at or past EOF. */
                rbt_stat_t st;
                memset(&st, 0, sizeof(st));
                int src = -1;
                if (ofd->mount->u.vfs.fstat) {
                    src = ofd->mount->u.vfs.fstat(ofd->mount->ops_user,
                                                  ofd->mount->cap_handle,
                                                  ofd->backing_handle, &st);
                } else if (ofd->mount->u.vfs.stat) {
                    size_t plen = ofd->mount->path_len;
                    const char *rel = (plen == 1) ? ofd->path + 1 :
                                      (strlen(ofd->path) == plen ? "" : ofd->path + plen + 1);
                    src = ofd->mount->u.vfs.stat(ofd->mount->ops_user,
                                                 ofd->mount->cap_handle, rel, &st);
                }
                if (src == 0 && st.st_size >= 0 && (uint64_t)offset >= (uint64_t)st.st_size) {
                    n = 0;
                    break;
                }
            }
            if (n < 0) return set_err64(ctx, (int)(-n));
            break;
        default:
            return set_err64(ctx, ESPIPE);
    }

    if (update_offset && n > 0) {
        ofd->offset = offset + n;
    }
    clear_err(ctx);
    return n;
}

static int64_t write_at(rbt_posix_ctx_t *ctx, rbt_ofd_t *ofd, const void *buf, size_t count,
                        int64_t offset, bool update_offset, bool is_append) {
    if (!is_write_open(ofd->status_flags)) return set_err64(ctx, EBADF);
    if (offset < 0) return set_err64(ctx, EINVAL);
    if (ofd->is_dir) return set_err64(ctx, EISDIR);

    switch (ofd->kind) {
        case RBT_FD_VIRTFILE:
        case RBT_FD_PKG:
            return set_err64(ctx, EROFS);
        case RBT_FD_TMPFS: {
            rbt_tmpfs_t *fs = ofd->mount->u.tmpfs.fs;
            rbt_tmpfs_node_t *node = tmpfs_find_by_id(fs, ofd->tmpfs_node_id);
            if (!node) return set_err64(ctx, EIO);
            int64_t pos = is_append ? (int64_t)node->size : offset;
            if (count == 0) {
                clear_err(ctx);
                return 0;
            }
            if ((uint64_t)pos > SIZE_MAX - count) return set_err64(ctx, EFBIG);
            size_t end = (size_t)pos + count;
            if (end > node->size) {
                int rc = tmpfs_resize(fs, node, end);
                if (rc != 0) return set_err64(ctx, rc);
            }
            memcpy(node->data + (size_t)pos, buf, count);
            node->mtime_ns = get_now_ns(ctx);
            if (update_offset) ofd->offset = pos + (int64_t)count;
            clear_err(ctx);
            return (int64_t)count;
        }
        case RBT_FD_VFS: {
            if (ofd->mount->read_only) return set_err64(ctx, EROFS);
            if (!ofd->mount->u.vfs.write) return set_err64(ctx, ENOSYS);
            int64_t pos = offset;
            if (is_append) {
                rbt_stat_t st;
                memset(&st, 0, sizeof(st));
                int src = -1;
                if (ofd->mount->u.vfs.fstat) {
                    src = ofd->mount->u.vfs.fstat(ofd->mount->ops_user,
                                                  ofd->mount->cap_handle,
                                                  ofd->backing_handle, &st);
                } else if (ofd->mount->u.vfs.stat) {
                    size_t plen = ofd->mount->path_len;
                    const char *rel = (plen == 1) ? ofd->path + 1 :
                                      (strlen(ofd->path) == plen ? "" : ofd->path + plen + 1);
                    src = ofd->mount->u.vfs.stat(ofd->mount->ops_user,
                                                 ofd->mount->cap_handle, rel, &st);
                }
                if (src < 0) return set_err64(ctx, -src);
                if (src > 0) return set_err64(ctx, src);
                pos = st.st_size >= 0 ? st.st_size : 0;
            }
            if (count == 0) {
                clear_err(ctx);
                return 0;
            }
            int64_t n = ofd->mount->u.vfs.write(ofd->mount->ops_user, ofd->mount->cap_handle,
                                                ofd->backing_handle, (uint64_t)pos, buf, count);
            if (n < 0) return set_err64(ctx, (int)(-n));
            if (update_offset && n > 0) ofd->offset = pos + n;
            clear_err(ctx);
            return n;
        }
        default:
            return set_err64(ctx, ESPIPE);
    }
}

int64_t rbt_posix_read(rbt_posix_ctx_t *ctx, int fd, void *buf, size_t count) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err64(ctx, EBADF);
    if (count > 0 && !buf) return set_err64(ctx, EINVAL);

    switch (ofd->kind) {
        case RBT_FD_STDIO:
            if (!is_read_open(ofd->status_flags)) return set_err64(ctx, EBADF);
            if (!ctx->cfg.stdio_ops || !ctx->cfg.stdio_ops->read) {
                return set_err64(ctx, ENOSYS);
            }
            {
                int64_t n = ctx->cfg.stdio_ops->read(ctx->cfg.stdio_user,
                                                     ofd->stdio_slot, buf, count);
                if (n < 0) return set_err64(ctx, (int)(-n));
                clear_err(ctx);
                return n;
            }
        case RBT_FD_PIPE_R: {
            rbt_pipe_t *p = ofd->pipe;
            if (!p) return set_err64(ctx, EIO);
            if (count == 0) return 0;
            for (;;) {
                uint32_t seen = io_snapshot(ctx);
                pipe_lock(p);
                if (p->len > 0) {
                    size_t take = count < p->len ? count : p->len;
                    uint8_t *dst = (uint8_t *)buf;
                    size_t first = RBT_POSIX_PIPE_BUF_SIZE - p->head;
                    if (first > take) first = take;
                    memcpy(dst, p->buf + p->head, first);
                    if (take > first) {
                        memcpy(dst + first, p->buf, take - first);
                    }
                    p->head = (p->head + take) % RBT_POSIX_PIPE_BUF_SIZE;
                    p->len -= take;
                    pipe_unlock(p);
                    io_changed(ctx);
                    clear_err(ctx);
                    return (int64_t)take;
                }
                bool no_writers = (p->writers == 0);
                pipe_unlock(p);
                if (no_writers) {
                    clear_err(ctx);
                    return 0; /* EOF */
                }
                if (ofd->status_flags & RBT_O_NONBLOCK) return set_err64(ctx, EAGAIN);
                if (io_wait(ctx, seen, -1, UINT64_MAX) < 0) return -1;
            }
        }
        case RBT_FD_EVENTFD: {
            if (count < sizeof(uint64_t)) return set_err64(ctx, EINVAL);
            rbt_eventfd_t *e = ofd->eventfd;
            if (!e) return set_err64(ctx, EIO);
            if (e->counter == 0) return set_err64(ctx, EAGAIN);
            uint64_t val = e->semaphore ? 1ULL : e->counter;
            e->counter -= val;
            io_changed(ctx);
            memcpy(buf, &val, sizeof(val));
            clear_err(ctx);
            return (int64_t)sizeof(val);
        }
        case RBT_FD_TIMERFD: {
            if (count < sizeof(uint64_t)) return set_err64(ctx, EINVAL);
            rbt_timerfd_t *t = ofd->timerfd;
            if (!t) return set_err64(ctx, EIO);
            timerfd_refresh(ctx, t);
            if (t->pending == 0) return set_err64(ctx, EAGAIN);
            uint64_t val = t->pending;
            t->pending = 0;
            io_changed(ctx);
            memcpy(buf, &val, sizeof(val));
            clear_err(ctx);
            return (int64_t)sizeof(val);
        }
        case RBT_FD_SOCKET: {
            if (!ctx->cfg.socket_ops || !ctx->cfg.socket_ops->read) {
                return set_err64(ctx, ENOSYS);
            }
            bool nb = (ofd->status_flags & RBT_O_NONBLOCK) != 0;
            int64_t n = ctx->cfg.socket_ops->read(ctx->cfg.socket_user,
                                                  ofd->backing_handle, buf, count, nb);
            if (n < 0) return set_err64(ctx, (int)(-n));
            clear_err(ctx);
            return n;
        }
        case RBT_FD_RING_PIPE: {
            rbt_ring_pipe_t *rp = ofd->ring_pipe;
            if (!rp || !rp->ops || !rp->ops->recv) return set_err64(ctx, ENOSYS);
            if (count == 0) {
                clear_err(ctx);
                return 0;
            }
            uint32_t tag = 0U;
            uint8_t desc_buf[sizeof(rbt_ring_pipe_bulk_desc_t)];
            size_t cap = count;
            void *dst = buf;
            if (rp->bulk_base != NULL && count > RBT_RING_PIPE_INLINE_MAX) {
                dst = desc_buf;
                cap = sizeof(desc_buf);
            }
            int64_t rc = rp->ops->recv(rp->ops_user, &tag, dst, cap);
            if (rc < 0) return set_err64(ctx, (int)(-rc));
            if (tag == RBT_RING_PIPE_TAG_BULK && rp->bulk_base != NULL &&
                (size_t)rc == sizeof(rbt_ring_pipe_bulk_desc_t)) {
                rbt_ring_pipe_bulk_desc_t d;
                memcpy(&d, dst, sizeof(d));
                if ((size_t)d.offset > rp->bulk_bytes ||
                    (size_t)d.length > rp->bulk_bytes - (size_t)d.offset) {
                    return set_err64(ctx, EIO);
                }
                size_t take = (size_t)d.length < count ? (size_t)d.length : count;
                if (take > 0) {
                    memcpy(buf, rp->bulk_base + d.offset, take);
                }
                clear_err(ctx);
                return (int64_t)take;
            }
            if (dst == desc_buf && rc > 0) {
                size_t take = (size_t)rc < count ? (size_t)rc : count;
                memcpy(buf, desc_buf, take);
                clear_err(ctx);
                return (int64_t)take;
            }
            clear_err(ctx);
            return rc;
        }
        case RBT_FD_PIPE_W:
            return set_err64(ctx, EBADF);
        case RBT_FD_EPOLL:
            return set_err64(ctx, EINVAL);
        default:
            return read_at(ctx, ofd, buf, count, ofd->offset, true);
    }
}

int64_t rbt_posix_write(rbt_posix_ctx_t *ctx, int fd, const void *buf, size_t count) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err64(ctx, EBADF);
    if (count > 0 && !buf) return set_err64(ctx, EINVAL);

    switch (ofd->kind) {
        case RBT_FD_STDIO:
            if (!is_write_open(ofd->status_flags)) return set_err64(ctx, EBADF);
            if (!ctx->cfg.stdio_ops || !ctx->cfg.stdio_ops->write) {
                return set_err64(ctx, ENOSYS);
            }
            {
                int64_t n = ctx->cfg.stdio_ops->write(ctx->cfg.stdio_user,
                                                      ofd->stdio_slot, buf, count);
                if (n < 0) return set_err64(ctx, (int)(-n));
                clear_err(ctx);
                return n;
            }
        case RBT_FD_PIPE_W: {
            rbt_pipe_t *p = ofd->pipe;
            if (!p) return set_err64(ctx, EIO);
            pipe_lock(p);
            if (p->readers == 0) {
                pipe_unlock(p);
                return set_err64(ctx, EPIPE);
            }
            if (count == 0) {
                pipe_unlock(p);
                clear_err(ctx);
                return 0;
            }
            size_t avail = RBT_POSIX_PIPE_BUF_SIZE - p->len;
            if (avail == 0) {
                pipe_unlock(p);
                return set_err64(ctx, EAGAIN);
            }
            size_t put = count < avail ? count : avail;
            size_t tail = (p->head + p->len) % RBT_POSIX_PIPE_BUF_SIZE;
            size_t first = RBT_POSIX_PIPE_BUF_SIZE - tail;
            if (first > put) first = put;
            const uint8_t *src = (const uint8_t *)buf;
            memcpy(p->buf + tail, src, first);
            if (put > first) {
                memcpy(p->buf, src + first, put - first);
            }
            p->len += put;
            pipe_unlock(p);
            io_changed(ctx);
            clear_err(ctx);
            return (int64_t)put;
        }
        case RBT_FD_EVENTFD: {
            if (count < sizeof(uint64_t)) return set_err64(ctx, EINVAL);
            rbt_eventfd_t *e = ofd->eventfd;
            if (!e) return set_err64(ctx, EIO);
            uint64_t val = 0;
            memcpy(&val, buf, sizeof(val));
            if (val == UINT64_MAX) return set_err64(ctx, EINVAL);
            uint64_t max_val = UINT64_MAX - 1ULL;
            if (val > max_val - e->counter) return set_err64(ctx, EAGAIN);
            e->counter += val;
            if (val != 0) io_changed(ctx);
            clear_err(ctx);
            return (int64_t)sizeof(val);
        }
        case RBT_FD_SOCKET: {
            if (!ctx->cfg.socket_ops || !ctx->cfg.socket_ops->write) {
                return set_err64(ctx, ENOSYS);
            }
            bool nb = (ofd->status_flags & RBT_O_NONBLOCK) != 0;
            int64_t n = ctx->cfg.socket_ops->write(ctx->cfg.socket_user,
                                                   ofd->backing_handle, buf, count, nb);
            if (n < 0) return set_err64(ctx, (int)(-n));
            clear_err(ctx);
            return n;
        }
        case RBT_FD_RING_PIPE: {
            rbt_ring_pipe_t *rp = ofd->ring_pipe;
            if (!rp || !rp->ops || !rp->ops->send) return set_err64(ctx, ENOSYS);
            if (count == 0) {
                clear_err(ctx);
                return 0;
            }
            if (count <= RBT_RING_PIPE_INLINE_MAX) {
                int64_t rc = rp->ops->send(rp->ops_user, RBT_RING_PIPE_TAG_INLINE, buf, count);
                if (rc < 0) return set_err64(ctx, (int)(-rc));
                clear_err(ctx);
                return rc;
            }
            if (rp->bulk_base == NULL || count > rp->bulk_bytes) {
                return set_err64(ctx, EINVAL);
            }
            size_t aligned = (count + 63U) & ~(size_t)63U;
            if (aligned > rp->bulk_bytes) aligned = count;
            if (rp->tx_cursor > rp->bulk_bytes - aligned) rp->tx_cursor = 0U;
            uint32_t off = (uint32_t)rp->tx_cursor;
            rp->tx_cursor += aligned;
            if (rp->tx_cursor >= rp->bulk_bytes) rp->tx_cursor = 0U;
            memcpy(rp->bulk_base + off, buf, count);
            rbt_ring_pipe_bulk_desc_t desc;
            desc.offset = off;
            desc.length = (uint32_t)count;
            desc.seq = rp->next_seq++;
            desc.flags = 0U;
            __atomic_thread_fence(__ATOMIC_RELEASE);
            int64_t rc = rp->ops->send(rp->ops_user, RBT_RING_PIPE_TAG_BULK, &desc, sizeof(desc));
            if (rc < 0) return set_err64(ctx, (int)(-rc));
            clear_err(ctx);
            return (int64_t)count;
        }
        case RBT_FD_PIPE_R:
            return set_err64(ctx, EBADF);
        case RBT_FD_TIMERFD:
        case RBT_FD_EPOLL:
            return set_err64(ctx, EINVAL);
        default:
            return write_at(ctx, ofd, buf, count, ofd->offset, true,
                            (ofd->status_flags & RBT_O_APPEND) != 0);
    }
}

int64_t rbt_posix_pread(rbt_posix_ctx_t *ctx, int fd, void *buf, size_t count, int64_t offset) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err64(ctx, EBADF);
    if (count > 0 && !buf) return set_err64(ctx, EINVAL);
    return read_at(ctx, ofd, buf, count, offset, false);
}

int64_t rbt_posix_pwrite(rbt_posix_ctx_t *ctx, int fd, const void *buf, size_t count, int64_t offset) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err64(ctx, EBADF);
    if (count > 0 && !buf) return set_err64(ctx, EINVAL);
    return write_at(ctx, ofd, buf, count, offset, false, false);
}

int64_t rbt_posix_lseek(rbt_posix_ctx_t *ctx, int fd, int64_t offset, int whence) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err64(ctx, EBADF);
    switch (ofd->kind) {
        case RBT_FD_VIRTFILE:
        case RBT_FD_TMPFS:
        case RBT_FD_PKG:
        case RBT_FD_VFS:
            break;
        default:
            return set_err64(ctx, ESPIPE);
    }

    int64_t base = 0;
    if (whence == RBT_SEEK_SET) {
        base = 0;
    } else if (whence == RBT_SEEK_CUR) {
        base = ofd->offset;
    } else if (whence == RBT_SEEK_END) {
        rbt_stat_t st;
        if (rbt_posix_fstat(ctx, fd, &st) != 0) return -1;
        base = st.st_size;
    } else {
        return set_err64(ctx, EINVAL);
    }

    int64_t next = 0;
    if (offset > 0 && base > INT64_MAX - offset) return set_err64(ctx, EINVAL);
    if (offset < 0 && base < -offset) return set_err64(ctx, EINVAL);
    next = base + offset;
    ofd->offset = next;
    clear_err(ctx);
    return next;
}

/* --------------------------------------------------------------------------
 * Metadata & directory operations
 * -------------------------------------------------------------------------- */

int rbt_posix_fstat(rbt_posix_ctx_t *ctx, int fd, rbt_stat_t *out_stat) {
    if (!out_stat) return set_err(ctx, EINVAL);
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err(ctx, EBADF);
    memset(out_stat, 0, sizeof(*out_stat));

    switch (ofd->kind) {
        case RBT_FD_VIRTFILE:
            out_stat->st_mode = RBT_S_IFREG | 0444U;
            out_stat->st_nlink = 1;
            out_stat->st_size = (int64_t)ofd->mount->u.virtfile.len;
            break;
        case RBT_FD_TMPFS: {
            rbt_tmpfs_node_t *node = tmpfs_find_by_id(ofd->mount->u.tmpfs.fs, ofd->tmpfs_node_id);
            if (!node) return set_err(ctx, EIO);
            tmpfs_fill_stat(node, out_stat);
            break;
        }
        case RBT_FD_PKG: {
            if (!ofd->mount->u.pkg.stat) return set_err(ctx, ENOSYS);
            size_t plen = ofd->mount->path_len;
            const char *rel = (plen == 1) ? ofd->path + 1 :
                              (strlen(ofd->path) == plen ? "" : ofd->path + plen + 1);
            int rc = ofd->mount->u.pkg.stat(ofd->mount->ops_user, ofd->mount->cap_handle,
                                            rel, out_stat);
            if (rc < 0) return set_err(ctx, -rc);
            if (rc > 0) return set_err(ctx, rc);
            break;
        }
        case RBT_FD_VFS: {
            int rc = ENOSYS;
            if (ofd->mount->u.vfs.fstat) {
                rc = ofd->mount->u.vfs.fstat(ofd->mount->ops_user, ofd->mount->cap_handle,
                                             ofd->backing_handle, out_stat);
            } else if (ofd->mount->u.vfs.stat) {
                size_t plen = ofd->mount->path_len;
                const char *rel = (plen == 1) ? ofd->path + 1 :
                                  (strlen(ofd->path) == plen ? "" : ofd->path + plen + 1);
                rc = ofd->mount->u.vfs.stat(ofd->mount->ops_user, ofd->mount->cap_handle,
                                            rel, out_stat);
            }
            if (rc < 0) return set_err(ctx, -rc);
            if (rc > 0) return set_err(ctx, rc);
            break;
        }
        case RBT_FD_PIPE_R:
        case RBT_FD_PIPE_W:
            out_stat->st_mode = RBT_S_IFIFO | 0600U;
            out_stat->st_nlink = 1;
            out_stat->st_size = ofd->pipe ? (int64_t)ofd->pipe->len : 0;
            break;
        case RBT_FD_RING_PIPE:
            out_stat->st_mode = RBT_S_IFIFO | 0600U;
            out_stat->st_nlink = 1;
            out_stat->st_size = ofd->ring_pipe ? (int64_t)ofd->ring_pipe->bulk_bytes : 0;
            break;
        case RBT_FD_SOCKET:
            out_stat->st_mode = RBT_S_IFSOCK | 0600U;
            out_stat->st_nlink = 1;
            break;
        case RBT_FD_STDIO:
            out_stat->st_mode = RBT_S_IFCHR | 0600U;
            out_stat->st_nlink = 1;
            break;
        default:
            out_stat->st_mode = 0600U;
            out_stat->st_nlink = 1;
            break;
    }
    clear_err(ctx);
    return 0;
}

int rbt_posix_stat(rbt_posix_ctx_t *ctx, const char *path, rbt_stat_t *out_stat) {
    if (!ctx || !ctx->initialized || !out_stat) return set_err(ctx, EINVAL);
    char abs_path[RBT_POSIX_PATH_MAX];
    char rel_path[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *mount = NULL;
    int rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, path, abs_path, sizeof(abs_path),
                                  &mount, rel_path, sizeof(rel_path));
    if (rc != 0) return set_err(ctx, rc);
    if (!mount) return set_err(ctx, ENOENT);

    memset(out_stat, 0, sizeof(*out_stat));
    switch (mount->kind) {
        case RBT_MNT_VIRTFILE:
            out_stat->st_mode = RBT_S_IFREG | 0444U;
            out_stat->st_nlink = 1;
            out_stat->st_size = (int64_t)mount->u.virtfile.len;
            break;
        case RBT_MNT_TMPFS: {
            rbt_tmpfs_node_t *node = NULL;
            rc = tmpfs_lookup(mount->u.tmpfs.fs, rel_path, &node);
            if (rc != 0) return set_err(ctx, rc);
            tmpfs_fill_stat(node, out_stat);
            break;
        }
        case RBT_MNT_PKG:
            if (!mount->u.pkg.stat) return set_err(ctx, ENOSYS);
            rc = mount->u.pkg.stat(mount->ops_user, mount->cap_handle, rel_path, out_stat);
            if (rc < 0) return set_err(ctx, -rc);
            if (rc > 0) return set_err(ctx, rc);
            break;
        case RBT_MNT_VFS:
            if (!mount->u.vfs.stat) return set_err(ctx, ENOSYS);
            rc = mount->u.vfs.stat(mount->ops_user, mount->cap_handle, rel_path, out_stat);
            if (rc < 0) return set_err(ctx, -rc);
            if (rc > 0) return set_err(ctx, rc);
            break;
        case RBT_MNT_NONE:
            return set_err(ctx, ENOENT);
    }
    clear_err(ctx);
    return 0;
}

int rbt_posix_unlink(rbt_posix_ctx_t *ctx, const char *path) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    char abs_path[RBT_POSIX_PATH_MAX];
    char rel_path[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *mount = NULL;
    int rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, path, abs_path, sizeof(abs_path),
                                  &mount, rel_path, sizeof(rel_path));
    if (rc != 0) return set_err(ctx, rc);
    if (!mount) return set_err(ctx, ENOENT);
    if (mount->read_only) return set_err(ctx, EROFS);

    if (mount->kind == RBT_MNT_TMPFS) {
        rbt_tmpfs_t *fs = mount->u.tmpfs.fs;
        rbt_tmpfs_node_t *node = NULL;
        rc = tmpfs_lookup(fs, rel_path, &node);
        if (rc != 0) return set_err(ctx, rc);
        if (node->is_dir) return set_err(ctx, EISDIR);
        node->unlinked = true;
        tmpfs_maybe_reap(fs, node);
        clear_err(ctx);
        return 0;
    }
    if (mount->kind == RBT_MNT_VFS) {
        if (!mount->u.vfs.unlink) return set_err(ctx, ENOSYS);
        rc = mount->u.vfs.unlink(mount->ops_user, mount->cap_handle, rel_path);
        if (rc < 0) return set_err(ctx, -rc);
        if (rc > 0) return set_err(ctx, rc);
        clear_err(ctx);
        return 0;
    }
    return set_err(ctx, EROFS);
}

int rbt_posix_mkdir(rbt_posix_ctx_t *ctx, const char *path, uint32_t mode) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    char abs_path[RBT_POSIX_PATH_MAX];
    char rel_path[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *mount = NULL;
    int rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, path, abs_path, sizeof(abs_path),
                                  &mount, rel_path, sizeof(rel_path));
    if (rc != 0) return set_err(ctx, rc);
    if (!mount) return set_err(ctx, ENOENT);
    if (mount->read_only) return set_err(ctx, EROFS);

    if (mount->kind == RBT_MNT_TMPFS) {
        if (rel_path[0] == '\0') return set_err(ctx, EEXIST);
        rbt_tmpfs_t *fs = mount->u.tmpfs.fs;
        rbt_tmpfs_node_t *existing = NULL;
        if (tmpfs_lookup(fs, rel_path, &existing) == 0) {
            return set_err(ctx, EEXIST);
        }
        rbt_tmpfs_node_t *parent = NULL;
        char name[RBT_POSIX_NAME_MAX];
        size_t name_len = 0;
        rc = tmpfs_lookup_parent(fs, rel_path, &parent, name, sizeof(name), &name_len);
        if (rc != 0) return set_err(ctx, rc);
        rbt_tmpfs_node_t *node = tmpfs_alloc_node(fs);
        if (!node) return set_err(ctx, ENOMEM);
        node->parent_id = parent->id;
        node->is_dir = true;
        node->mode = RBT_S_IFDIR | (mode & 0777U ? (mode & 0777U) : 0755U);
        node->mtime_ns = get_now_ns(ctx);
        memcpy(node->name, name, name_len + 1);
        clear_err(ctx);
        return 0;
    }
    if (mount->kind == RBT_MNT_VFS) {
        if (!mount->u.vfs.mkdir) return set_err(ctx, ENOSYS);
        rc = mount->u.vfs.mkdir(mount->ops_user, mount->cap_handle, rel_path, mode);
        if (rc < 0) return set_err(ctx, -rc);
        if (rc > 0) return set_err(ctx, rc);
        clear_err(ctx);
        return 0;
    }
    return set_err(ctx, EROFS);
}

int rbt_posix_rmdir(rbt_posix_ctx_t *ctx, const char *path) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    char abs_path[RBT_POSIX_PATH_MAX];
    char rel_path[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *mount = NULL;
    int rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, path, abs_path, sizeof(abs_path),
                                  &mount, rel_path, sizeof(rel_path));
    if (rc != 0) return set_err(ctx, rc);
    if (!mount) return set_err(ctx, ENOENT);
    if (mount->read_only) return set_err(ctx, EROFS);

    if (mount->kind == RBT_MNT_TMPFS) {
        if (rel_path[0] == '\0') return set_err(ctx, EBUSY);
        rbt_tmpfs_t *fs = mount->u.tmpfs.fs;
        rbt_tmpfs_node_t *node = NULL;
        rc = tmpfs_lookup(fs, rel_path, &node);
        if (rc != 0) return set_err(ctx, rc);
        if (!node->is_dir) return set_err(ctx, ENOTDIR);
        if (tmpfs_dir_has_children(fs, node->id)) return set_err(ctx, ENOTEMPTY);
        node->unlinked = true;
        tmpfs_maybe_reap(fs, node);
        clear_err(ctx);
        return 0;
    }
    if (mount->kind == RBT_MNT_VFS) {
        if (!mount->u.vfs.unlink) return set_err(ctx, ENOSYS);
        rc = mount->u.vfs.unlink(mount->ops_user, mount->cap_handle, rel_path);
        if (rc < 0) return set_err(ctx, -rc);
        if (rc > 0) return set_err(ctx, rc);
        clear_err(ctx);
        return 0;
    }
    return set_err(ctx, EROFS);
}

int rbt_posix_rename(rbt_posix_ctx_t *ctx, const char *oldpath, const char *newpath) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    char old_abs[RBT_POSIX_PATH_MAX], old_rel[RBT_POSIX_PATH_MAX];
    char new_abs[RBT_POSIX_PATH_MAX], new_rel[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *old_m = NULL, *new_m = NULL;

    int rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, oldpath, old_abs, sizeof(old_abs),
                                  &old_m, old_rel, sizeof(old_rel));
    if (rc != 0) return set_err(ctx, rc);
    rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, newpath, new_abs, sizeof(new_abs),
                              &new_m, new_rel, sizeof(new_rel));
    if (rc != 0) return set_err(ctx, rc);
    if (!old_m || !new_m) return set_err(ctx, ENOENT);
    if (old_m->read_only || new_m->read_only) return set_err(ctx, EROFS);
    if (old_m != new_m) return set_err(ctx, EXDEV);

    if (old_m->kind == RBT_MNT_TMPFS) {
        if (old_rel[0] == '\0' || new_rel[0] == '\0') return set_err(ctx, EBUSY);
        rbt_tmpfs_t *fs = old_m->u.tmpfs.fs;
        rbt_tmpfs_node_t *src = NULL;
        rc = tmpfs_lookup(fs, old_rel, &src);
        if (rc != 0) return set_err(ctx, rc);

        rbt_tmpfs_node_t *new_parent = NULL;
        char new_name[RBT_POSIX_NAME_MAX];
        size_t new_name_len = 0;
        rc = tmpfs_lookup_parent(fs, new_rel, &new_parent, new_name, sizeof(new_name), &new_name_len);
        if (rc != 0) return set_err(ctx, rc);

        if (src->is_dir && tmpfs_is_descendant(fs, new_parent->id, src->id)) {
            return set_err(ctx, EINVAL);
        }

        rbt_tmpfs_node_t *dst = tmpfs_find_child(fs, new_parent->id, new_name, new_name_len);
        if (dst == src) {
            clear_err(ctx);
            return 0;
        }
        if (dst) {
            if (src->is_dir && !dst->is_dir) return set_err(ctx, ENOTDIR);
            if (!src->is_dir && dst->is_dir) return set_err(ctx, EISDIR);
            if (dst->is_dir && tmpfs_dir_has_children(fs, dst->id)) {
                return set_err(ctx, ENOTEMPTY);
            }
            dst->unlinked = true;
            tmpfs_maybe_reap(fs, dst);
        }

        src->parent_id = new_parent->id;
        memcpy(src->name, new_name, new_name_len + 1);
        src->mtime_ns = get_now_ns(ctx);
        clear_err(ctx);
        return 0;
    }
    if (old_m->kind == RBT_MNT_VFS) {
        if (!old_m->u.vfs.rename) return set_err(ctx, ENOSYS);
        rc = old_m->u.vfs.rename(old_m->ops_user, old_m->cap_handle, old_rel, new_rel);
        if (rc < 0) return set_err(ctx, -rc);
        if (rc > 0) return set_err(ctx, rc);
        clear_err(ctx);
        return 0;
    }
    return set_err(ctx, EROFS);
}

int rbt_posix_ftruncate(rbt_posix_ctx_t *ctx, int fd, int64_t length) {
    if (length < 0) return set_err(ctx, EINVAL);
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err(ctx, EBADF);
    if (!is_write_open(ofd->status_flags)) return set_err(ctx, EINVAL);

    switch (ofd->kind) {
        case RBT_FD_VIRTFILE:
        case RBT_FD_PKG:
            return set_err(ctx, EROFS);
        case RBT_FD_TMPFS: {
            rbt_tmpfs_t *fs = ofd->mount->u.tmpfs.fs;
            rbt_tmpfs_node_t *node = tmpfs_find_by_id(fs, ofd->tmpfs_node_id);
            if (!node) return set_err(ctx, EIO);
            int rc = tmpfs_resize(fs, node, (size_t)length);
            if (rc != 0) return set_err(ctx, rc);
            node->mtime_ns = get_now_ns(ctx);
            clear_err(ctx);
            return 0;
        }
        case RBT_FD_VFS: {
            if (ofd->mount->read_only) return set_err(ctx, EROFS);
            if (!ofd->mount->u.vfs.truncate) return set_err(ctx, ENOSYS);
            int rc = ofd->mount->u.vfs.truncate(ofd->mount->ops_user,
                                                ofd->mount->cap_handle,
                                                ofd->backing_handle,
                                                (uint64_t)length);
            if (rc < 0) return set_err(ctx, -rc);
            if (rc > 0) return set_err(ctx, rc);
            clear_err(ctx);
            return 0;
        }
        default:
            return set_err(ctx, EINVAL);
    }
}

int rbt_posix_fsync(rbt_posix_ctx_t *ctx, int fd) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err(ctx, EBADF);
    if (ofd->kind == RBT_FD_VFS && ofd->mount && ofd->mount->u.vfs.fsync) {
        int rc = ofd->mount->u.vfs.fsync(ofd->mount->ops_user,
                                         ofd->mount->cap_handle,
                                         ofd->backing_handle);
        if (rc < 0) return set_err(ctx, -rc);
        if (rc > 0) return set_err(ctx, rc);
    }
    clear_err(ctx);
    return 0;
}

int64_t rbt_posix_list(rbt_posix_ctx_t *ctx, const char *path,
                       rbt_dirent_t *out_entries, size_t max_entries, uint64_t *out_total) {
    if (!ctx || !ctx->initialized) return set_err64(ctx, EINVAL);
    if (max_entries > 0 && !out_entries) return set_err64(ctx, EINVAL);
    char abs_path[RBT_POSIX_PATH_MAX], rel_path[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *mount = NULL;
    int rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, path, abs_path, sizeof(abs_path),
                                  &mount, rel_path, sizeof(rel_path));
    if (rc != 0) return set_err64(ctx, rc);
    if (!mount) return set_err64(ctx, ENOENT);

    if (mount->kind == RBT_MNT_TMPFS) {
        rbt_tmpfs_t *fs = mount->u.tmpfs.fs;
        rbt_tmpfs_node_t *dir = NULL;
        rc = tmpfs_lookup(fs, rel_path, &dir);
        if (rc != 0) return set_err64(ctx, rc);
        if (!dir->is_dir) return set_err64(ctx, ENOTDIR);
        uint64_t total = 0;
        size_t written = 0;
        for (size_t i = 0; i < fs->node_cap; i++) {
            rbt_tmpfs_node_t *n = &fs->nodes[i];
            if (!n->in_use || n->unlinked || n->parent_id != dir->id) continue;
            total++;
            if (written < max_entries) {
                rbt_dirent_t *de = &out_entries[written++];
                memset(de, 0, sizeof(*de));
                de->is_dir = n->is_dir ? 1U : 0U;
                size_t nlen = strlen(n->name);
                de->name_len = (uint32_t)nlen;
                de->size = (int64_t)n->size;
                memcpy(de->name, n->name, nlen + 1);
            }
        }
        if (out_total) *out_total = total;
        clear_err(ctx);
        return (int64_t)written;
    }
    if (mount->kind == RBT_MNT_VFS) {
        if (!mount->u.vfs.list) return set_err64(ctx, ENOSYS);
        int64_t n = mount->u.vfs.list(mount->ops_user, mount->cap_handle,
                                      rel_path, out_entries, max_entries, out_total);
        if (n < 0) return set_err64(ctx, (int)(-n));
        clear_err(ctx);
        return n;
    }
    if (mount->kind == RBT_MNT_PKG) {
        if (!mount->u.pkg.list) return set_err64(ctx, ENOSYS);
        int64_t n = mount->u.pkg.list(mount->ops_user, mount->cap_handle,
                                      rel_path, out_entries, max_entries, out_total);
        if (n < 0) return set_err64(ctx, (int)(-n));
        clear_err(ctx);
        return n;
    }
    return set_err64(ctx, ENOTDIR);
}

/* --------------------------------------------------------------------------
 * close / dup / dup2 / fcntl
 * -------------------------------------------------------------------------- */

int rbt_posix_close(rbt_posix_ctx_t *ctx, int fd) {
    if (!ctx || !ctx->initialized || !is_valid_fd_num(fd) || !ctx->fds.slots[fd].ofd) {
        return set_err(ctx, EBADF);
    }
    rbt_ofd_t *ofd = ctx->fds.slots[fd].ofd;
    ctx->fds.slots[fd].ofd = NULL;
    ctx->fds.slots[fd].fd_flags = 0;
    ofd_release(ctx, ofd);
    io_changed(ctx);
    clear_err(ctx);
    return 0;
}

int rbt_posix_dup(rbt_posix_ctx_t *ctx, int oldfd) {
    rbt_ofd_t *ofd = fd_get(ctx, oldfd, NULL);
    if (!ofd) return set_err(ctx, EBADF);
    int newfd = fd_alloc_from(ctx, 0, ofd, 0);
    if (newfd < 0) return -1;
    ofd->refcount++;
    clear_err(ctx);
    return newfd;
}

int rbt_posix_dup2(rbt_posix_ctx_t *ctx, int oldfd, int newfd) {
    rbt_ofd_t *ofd = fd_get(ctx, oldfd, NULL);
    if (!ofd || !is_valid_fd_num(newfd)) return set_err(ctx, EBADF);
    if (oldfd == newfd) {
        clear_err(ctx);
        return newfd;
    }
    if (ctx->fds.slots[newfd].ofd) {
        rbt_ofd_t *prev = ctx->fds.slots[newfd].ofd;
        ctx->fds.slots[newfd].ofd = NULL;
        ctx->fds.slots[newfd].fd_flags = 0;
        ofd_release(ctx, prev);
    }
    ofd->refcount++;
    ctx->fds.slots[newfd].ofd = ofd;
    ctx->fds.slots[newfd].fd_flags = 0; /* POSIX: dup2 clears FD_CLOEXEC */
    io_changed(ctx);
    clear_err(ctx);
    return newfd;
}

int rbt_posix_fcntl(rbt_posix_ctx_t *ctx, int fd, int cmd, uint64_t arg) {
    uint32_t fd_flags = 0;
    rbt_ofd_t *ofd = fd_get(ctx, fd, &fd_flags);
    if (!ofd) return set_err(ctx, EBADF);

    switch (cmd) {
        case RBT_F_GETFD:
            clear_err(ctx);
            return (int)fd_flags;
        case RBT_F_SETFD:
            ctx->fds.slots[fd].fd_flags = (uint32_t)(arg & RBT_FD_CLOEXEC);
            clear_err(ctx);
            return 0;
        case RBT_F_GETFL:
            clear_err(ctx);
            return (int)ofd->status_flags;
        case RBT_F_SETFL: {
            uint32_t mutable_mask = RBT_O_APPEND | RBT_O_NONBLOCK;
            ofd->status_flags = (ofd->status_flags & ~mutable_mask) |
                                ((uint32_t)arg & mutable_mask);
            clear_err(ctx);
            return 0;
        }
        case RBT_F_DUPFD:
        case RBT_F_DUPFD_CLOEXEC: {
            if (arg >= RBT_POSIX_MAX_FDS) return set_err(ctx, EINVAL);
            uint32_t new_flags = (cmd == RBT_F_DUPFD_CLOEXEC) ? RBT_FD_CLOEXEC : 0U;
            int newfd = fd_alloc_from(ctx, (int)arg, ofd, new_flags);
            if (newfd < 0) return -1;
            ofd->refcount++;
            clear_err(ctx);
            return newfd;
        }
        default:
            return set_err(ctx, EINVAL);
    }
}

rbt_fd_kind_t rbt_posix_fd_kind(const rbt_posix_ctx_t *ctx, int fd) {
    const rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    return ofd ? ofd->kind : RBT_FD_NONE;
}

/* --------------------------------------------------------------------------
 * pipe / pipe2 / eventfd / timerfd
 * -------------------------------------------------------------------------- */

int rbt_posix_pipe2(rbt_posix_ctx_t *ctx, int fds[2], uint32_t flags) {
    if (!ctx || !ctx->initialized || !fds) return set_err(ctx, EINVAL);
    if (flags & ~(RBT_O_NONBLOCK | RBT_O_CLOEXEC)) return set_err(ctx, EINVAL);

    rbt_pipe_t *p = (rbt_pipe_t *)calloc(1, sizeof(*p));
    if (!p) return set_err(ctx, ENOMEM);
#if __STDC_HOSTED__
    if (mtx_init(&p->lock, mtx_plain) != thrd_success) {
        free(p);
        return set_err(ctx, ENOMEM);
    }
#endif
    p->readers = 1;
    p->writers = 1;

    uint32_t st_flags = (flags & RBT_O_NONBLOCK);
    uint32_t fd_flags = (flags & RBT_O_CLOEXEC) ? RBT_FD_CLOEXEC : 0U;

    rbt_ofd_t *r_ofd = ofd_alloc(ctx, RBT_FD_PIPE_R, RBT_O_RDONLY | st_flags);
    rbt_ofd_t *w_ofd = ofd_alloc(ctx, RBT_FD_PIPE_W, RBT_O_WRONLY | st_flags);
    if (!r_ofd || !w_ofd) {
        free(r_ofd);
        free(w_ofd);
        pipe_free(p);
        return set_err(ctx, ENOMEM);
    }
    r_ofd->pipe = p;
    w_ofd->pipe = p;

    int rfd = fd_alloc_from(ctx, 0, r_ofd, fd_flags);
    if (rfd < 0) {
        ofd_release(ctx, r_ofd);
        ofd_release(ctx, w_ofd);
        return -1;
    }
    int wfd = fd_alloc_from(ctx, rfd + 1, w_ofd, fd_flags);
    if (wfd < 0) {
        ctx->fds.slots[rfd].ofd = NULL;
        ctx->fds.slots[rfd].fd_flags = 0;
        ofd_release(ctx, r_ofd);
        ofd_release(ctx, w_ofd);
        return -1;
    }
    fds[0] = rfd;
    fds[1] = wfd;
    clear_err(ctx);
    return 0;
}

int rbt_posix_pipe(rbt_posix_ctx_t *ctx, int fds[2]) {
    return rbt_posix_pipe2(ctx, fds, 0);
}

int rbt_posix_attach_ring_pipe(rbt_posix_ctx_t *ctx,
                               const rbt_ring_pipe_ops_t *ops,
                               void *ops_user,
                               void *bulk_base,
                               size_t bulk_bytes,
                               int64_t shm_handle,
                               uint32_t status_flags,
                               uint32_t fd_flags) {
    if (!ctx || !ctx->initialized || !ops || !ops->send || !ops->recv) {
        return set_err(ctx, EINVAL);
    }
    if (bulk_bytes > 0U && bulk_base == NULL) {
        return set_err(ctx, EINVAL);
    }
    rbt_ring_pipe_t *rp = (rbt_ring_pipe_t *)calloc(1, sizeof(*rp));
    if (!rp) return set_err(ctx, ENOMEM);
    rp->ops = ops;
    rp->ops_user = ops_user;
    rp->bulk_base = (uint8_t *)bulk_base;
    rp->bulk_bytes = bulk_bytes;
    rp->tx_cursor = 0U;
    rp->next_seq = 1U;
    rp->shm_handle = shm_handle;

    rbt_ofd_t *ofd = ofd_alloc(ctx, RBT_FD_RING_PIPE, RBT_O_RDWR | (status_flags & RBT_O_NONBLOCK));
    if (!ofd) {
        free(rp);
        return set_err(ctx, ENOMEM);
    }
    ofd->ring_pipe = rp;
    int fd = fd_alloc_from(ctx, 0, ofd, fd_flags);
    if (fd < 0) {
        ofd_release(ctx, ofd);
        return -1;
    }
    clear_err(ctx);
    return fd;
}

void *rbt_posix_ring_pipe_alloc_tx(rbt_posix_ctx_t *ctx, int fd, size_t len, uint32_t *out_offset) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd || ofd->kind != RBT_FD_RING_PIPE || !ofd->ring_pipe) {
        (void)set_err(ctx, EBADF);
        return NULL;
    }
    rbt_ring_pipe_t *rp = ofd->ring_pipe;
    if (!rp->bulk_base || len == 0U || len > rp->bulk_bytes || !out_offset) {
        (void)set_err(ctx, EINVAL);
        return NULL;
    }
    size_t aligned = (len + 63U) & ~(size_t)63U;
    if (aligned > rp->bulk_bytes) aligned = len;
    if (rp->tx_cursor > rp->bulk_bytes - aligned) rp->tx_cursor = 0U;
    uint32_t off = (uint32_t)rp->tx_cursor;
    rp->tx_cursor += aligned;
    if (rp->tx_cursor >= rp->bulk_bytes) rp->tx_cursor = 0U;
    *out_offset = off;
    clear_err(ctx);
    return rp->bulk_base + off;
}

int64_t rbt_posix_ring_pipe_commit_tx(rbt_posix_ctx_t *ctx, int fd, uint32_t offset, uint32_t len, uint32_t flags) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd || ofd->kind != RBT_FD_RING_PIPE || !ofd->ring_pipe) {
        return set_err64(ctx, EBADF);
    }
    rbt_ring_pipe_t *rp = ofd->ring_pipe;
    if (!rp->bulk_base || (size_t)offset > rp->bulk_bytes || (size_t)len > rp->bulk_bytes - (size_t)offset) {
        return set_err64(ctx, EINVAL);
    }
    rbt_ring_pipe_bulk_desc_t desc;
    desc.offset = offset;
    desc.length = len;
    desc.seq = rp->next_seq++;
    desc.flags = flags;
    __atomic_thread_fence(__ATOMIC_RELEASE);
    int64_t rc = rp->ops->send(rp->ops_user, RBT_RING_PIPE_TAG_BULK, &desc, sizeof(desc));
    if (rc < 0) return set_err64(ctx, (int)(-rc));
    clear_err(ctx);
    return (int64_t)len;
}

int64_t rbt_posix_ring_pipe_recv_zc(rbt_posix_ctx_t *ctx, int fd, const void **out_ptr, uint32_t *out_len, uint32_t *out_flags) {
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd || ofd->kind != RBT_FD_RING_PIPE || !ofd->ring_pipe) {
        return set_err64(ctx, EBADF);
    }
    rbt_ring_pipe_t *rp = ofd->ring_pipe;
    if (!rp->bulk_base || !out_ptr || !out_len) {
        return set_err64(ctx, EINVAL);
    }
    rbt_ring_pipe_bulk_desc_t desc;
    uint32_t tag = 0U;
    int64_t rc = rp->ops->recv(rp->ops_user, &tag, &desc, sizeof(desc));
    if (rc < 0) return set_err64(ctx, (int)(-rc));
    if (tag != RBT_RING_PIPE_TAG_BULK || (size_t)rc != sizeof(desc) ||
        (size_t)desc.offset > rp->bulk_bytes ||
        (size_t)desc.length > rp->bulk_bytes - (size_t)desc.offset) {
        return set_err64(ctx, EIO);
    }
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
    *out_ptr = rp->bulk_base + desc.offset;
    *out_len = desc.length;
    if (out_flags) *out_flags = desc.flags;
    clear_err(ctx);
    return (int64_t)desc.length;
}

int rbt_posix_fd_shm_region(const rbt_posix_ctx_t *ctx, int fd,
                            void **out_base, size_t *out_bytes, int64_t *out_shm_handle) {
    const rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return EBADF;
    if (ofd->kind == RBT_FD_RING_PIPE && ofd->ring_pipe && ofd->ring_pipe->bulk_base) {
        if (out_base) *out_base = ofd->ring_pipe->bulk_base;
        if (out_bytes) *out_bytes = ofd->ring_pipe->bulk_bytes;
        if (out_shm_handle) *out_shm_handle = ofd->ring_pipe->shm_handle;
        return 0;
    }
    if (ofd->kind == RBT_FD_VIRTFILE && ofd->mount && ofd->mount->u.virtfile.data) {
        if (out_base) *out_base = ofd->mount->u.virtfile.data;
        if (out_bytes) *out_bytes = ofd->mount->u.virtfile.len;
        if (out_shm_handle) *out_shm_handle = 0;
        return 0;
    }
    return ENODEV;
}

int rbt_posix_eventfd(rbt_posix_ctx_t *ctx, uint32_t initval, uint32_t flags) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    if (flags & ~(RBT_EFD_SEMAPHORE | RBT_EFD_CLOEXEC | RBT_EFD_NONBLOCK)) {
        return set_err(ctx, EINVAL);
    }
    rbt_eventfd_t *e = (rbt_eventfd_t *)calloc(1, sizeof(*e));
    if (!e) return set_err(ctx, ENOMEM);
    e->counter = initval;
    e->semaphore = (flags & RBT_EFD_SEMAPHORE) != 0;

    uint32_t st_flags = RBT_O_RDWR | ((flags & RBT_EFD_NONBLOCK) ? RBT_O_NONBLOCK : 0U);
    uint32_t fd_flags = (flags & RBT_EFD_CLOEXEC) ? RBT_FD_CLOEXEC : 0U;
    rbt_ofd_t *ofd = ofd_alloc(ctx, RBT_FD_EVENTFD, st_flags);
    if (!ofd) {
        free(e);
        return set_err(ctx, ENOMEM);
    }
    ofd->eventfd = e;
    int fd = fd_alloc_from(ctx, 0, ofd, fd_flags);
    if (fd < 0) {
        ofd_release(ctx, ofd);
        return -1;
    }
    clear_err(ctx);
    return fd;
}

int rbt_posix_timerfd_create(rbt_posix_ctx_t *ctx, int clockid, uint32_t flags) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    if (clockid != RBT_CLOCK_MONOTONIC) return set_err(ctx, EINVAL);
    if (flags & ~(RBT_TFD_CLOEXEC | RBT_TFD_NONBLOCK)) return set_err(ctx, EINVAL);

    rbt_timerfd_t *t = (rbt_timerfd_t *)calloc(1, sizeof(*t));
    if (!t) return set_err(ctx, ENOMEM);
    uint32_t st_flags = RBT_O_RDONLY | ((flags & RBT_TFD_NONBLOCK) ? RBT_O_NONBLOCK : 0U);
    uint32_t fd_flags = (flags & RBT_TFD_CLOEXEC) ? RBT_FD_CLOEXEC : 0U;
    rbt_ofd_t *ofd = ofd_alloc(ctx, RBT_FD_TIMERFD, st_flags);
    if (!ofd) {
        free(t);
        return set_err(ctx, ENOMEM);
    }
    ofd->timerfd = t;
    int fd = fd_alloc_from(ctx, 0, ofd, fd_flags);
    if (fd < 0) {
        ofd_release(ctx, ofd);
        return -1;
    }
    clear_err(ctx);
    return fd;
}

int rbt_posix_timerfd_gettime(rbt_posix_ctx_t *ctx, int fd, rbt_itimerspec_t *curr_value) {
    if (!curr_value) return set_err(ctx, EINVAL);
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err(ctx, EBADF);
    if (ofd->kind != RBT_FD_TIMERFD || !ofd->timerfd) return set_err(ctx, EINVAL);

    rbt_timerfd_t *t = ofd->timerfd;
    memset(curr_value, 0, sizeof(*curr_value));
    timerfd_refresh(ctx, t);
    ns_to_timespec(t->interval_ns, &curr_value->it_interval);
    if (t->next_expire_ns > 0) {
        uint64_t now = get_now_ns(ctx);
        uint64_t rem = (t->next_expire_ns > now) ? (t->next_expire_ns - now) : 0;
        ns_to_timespec(rem, &curr_value->it_value);
    }
    clear_err(ctx);
    return 0;
}

int rbt_posix_timerfd_settime(rbt_posix_ctx_t *ctx, int fd, uint32_t flags,
                              const rbt_itimerspec_t *new_value,
                              rbt_itimerspec_t *old_value) {
    if (!new_value) return set_err(ctx, EINVAL);
    if (flags & ~RBT_TFD_TIMER_ABSTIME) return set_err(ctx, EINVAL);
    rbt_ofd_t *ofd = fd_get(ctx, fd, NULL);
    if (!ofd) return set_err(ctx, EBADF);
    if (ofd->kind != RBT_FD_TIMERFD || !ofd->timerfd) return set_err(ctx, EINVAL);

    uint64_t val_ns = 0, int_ns = 0;
    if (!timespec_to_ns(&new_value->it_value, &val_ns) ||
        !timespec_to_ns(&new_value->it_interval, &int_ns)) {
        return set_err(ctx, EINVAL);
    }

    if (old_value) {
        if (rbt_posix_timerfd_gettime(ctx, fd, old_value) != 0) return -1;
    }

    rbt_timerfd_t *t = ofd->timerfd;
    t->pending = 0;
    t->interval_ns = int_ns;
    if (val_ns == 0) {
        t->next_expire_ns = 0;
    } else if (flags & RBT_TFD_TIMER_ABSTIME) {
        t->next_expire_ns = val_ns;
    } else {
        uint64_t now = get_now_ns(ctx);
        if (val_ns > UINT64_MAX - now) return set_err(ctx, EINVAL);
        t->next_expire_ns = now + val_ns;
    }
    io_changed(ctx);
    clear_err(ctx);
    return 0;
}

/* --------------------------------------------------------------------------
 * Readiness multiplexing: poll / epoll
 * -------------------------------------------------------------------------- */

static int16_t check_ofd_readiness(const rbt_posix_ctx_t *ctx, rbt_ofd_t *ofd, int16_t req) {
    int16_t rev = 0;
    switch (ofd->kind) {
        case RBT_FD_PIPE_R:
            if (ofd->pipe) {
                pipe_lock(ofd->pipe);
                if ((req & RBT_POLLIN) && ofd->pipe->len > 0) rev |= RBT_POLLIN;
                if (ofd->pipe->writers == 0) rev |= RBT_POLLHUP;
                pipe_unlock(ofd->pipe);
            }
            break;
        case RBT_FD_PIPE_W:
            if (ofd->pipe) {
                pipe_lock(ofd->pipe);
                if (ofd->pipe->readers == 0) {
                    rev |= RBT_POLLERR;
                } else if ((req & RBT_POLLOUT) && ofd->pipe->len < RBT_POSIX_PIPE_BUF_SIZE) {
                    rev |= RBT_POLLOUT;
                }
                pipe_unlock(ofd->pipe);
            }
            break;
        case RBT_FD_EVENTFD:
            if (ofd->eventfd) {
                if ((req & RBT_POLLIN) && ofd->eventfd->counter > 0) rev |= RBT_POLLIN;
                if ((req & RBT_POLLOUT) && ofd->eventfd->counter < UINT64_MAX - 1ULL) rev |= RBT_POLLOUT;
            }
            break;
        case RBT_FD_TIMERFD:
            if (ofd->timerfd) {
                timerfd_refresh(ctx, ofd->timerfd);
                if ((req & RBT_POLLIN) && ofd->timerfd->pending > 0) rev |= RBT_POLLIN;
            }
            break;
        case RBT_FD_SOCKET:
            if (ctx->cfg.socket_ops && ctx->cfg.socket_ops->poll) {
                int16_t raw = ctx->cfg.socket_ops->poll(ctx->cfg.socket_user,
                                                        ofd->backing_handle, req);
                rev = (int16_t)(raw & (req | RBT_POLLERR | RBT_POLLHUP | RBT_POLLRDHUP));
            }
            break;
        case RBT_FD_RING_PIPE:
            if (ofd->ring_pipe && ofd->ring_pipe->ops && ofd->ring_pipe->ops->poll) {
                uint32_t mask = 0U;
                if (req & RBT_POLLIN) mask |= 1U;
                if (req & RBT_POLLOUT) mask |= 2U;
                int64_t pr = ofd->ring_pipe->ops->poll(ofd->ring_pipe->ops_user, mask, 0ULL);
                if (pr > 0) {
                    if ((pr & 1L) && (req & RBT_POLLIN)) rev |= RBT_POLLIN;
                    if ((pr & 2L) && (req & RBT_POLLOUT)) rev |= RBT_POLLOUT;
                    if (pr & 4L) rev |= RBT_POLLHUP;
                } else if (pr < 0) {
                    rev |= RBT_POLLERR;
                }
            }
            break;
        case RBT_FD_STDIO:
            if (ctx->cfg.stdio_ops && ctx->cfg.stdio_ops->poll) {
                int16_t raw = ctx->cfg.stdio_ops->poll(ctx->cfg.stdio_user,
                                                       ofd->stdio_slot, req);
                rev = (int16_t)(raw & (req | RBT_POLLERR | RBT_POLLHUP));
            } else {
                if ((req & RBT_POLLOUT) && is_write_open(ofd->status_flags)) rev |= RBT_POLLOUT;
            }
            break;
        case RBT_FD_VFS:
        case RBT_FD_PKG:
        case RBT_FD_TMPFS:
        case RBT_FD_VIRTFILE:
            if ((req & RBT_POLLIN) && is_read_open(ofd->status_flags)) rev |= RBT_POLLIN;
            if ((req & RBT_POLLOUT) && is_write_open(ofd->status_flags)) rev |= RBT_POLLOUT;
            break;
        default:
            break;
    }
    return rev;
}

static uint64_t next_timer_deadline(const rbt_ofd_t *ofd, uint64_t due) {
    if (ofd->kind == RBT_FD_TIMERFD && ofd->timerfd && !ofd->timerfd->pending) {
        uint64_t expiry = ofd->timerfd->next_expire_ns;
        if (expiry && expiry < due) return expiry;
    }
    return due;
}

static uint64_t poll_deadline(const rbt_posix_ctx_t *ctx, int timeout_ms) {
    if (timeout_ms < 0) return UINT64_MAX;
    if (timeout_ms == 0) return 0;
    uint64_t start = get_now_ns(ctx);
    uint64_t delay = (uint64_t)timeout_ms * 1000000ULL;
    return delay < UINT64_MAX - start ? start + delay : UINT64_MAX - 1;
}

int rbt_posix_poll(rbt_posix_ctx_t *ctx, rbt_pollfd_t *fds, size_t nfds, int timeout_ms) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    if (nfds > 0 && !fds) return set_err(ctx, EINVAL);

    uint64_t deadline_ns = poll_deadline(ctx, timeout_ms);

    for (;;) {
        int ready = 0;
        uint32_t seen = io_snapshot(ctx);
        int64_t net = net_snapshot(ctx, timeout_ms);
        uint64_t due = deadline_ns;
        bool sockets = false;

        for (size_t i = 0; i < nfds; i++) {
            fds[i].revents = 0;
            if (fds[i].fd < 0) continue;
            rbt_ofd_t *ofd = fd_get(ctx, fds[i].fd, NULL);
            if (!ofd) {
                fds[i].revents = RBT_POLLNVAL;
                ready++;
                continue;
            }
            if (ofd->kind == RBT_FD_SOCKET) sockets = true;
            fds[i].revents = check_ofd_readiness(ctx, ofd, fds[i].events);
            if (fds[i].revents != 0) {
                ready++;
            } else if (fds[i].events & RBT_POLLIN) {
                due = next_timer_deadline(ofd, due);
            }
        }

        if (ready > 0 || timeout_ms == 0) {
            clear_err(ctx);
            return ready;
        }
        if (deadline_ns != UINT64_MAX && get_now_ns(ctx) >= deadline_ns) {
            clear_err(ctx);
            return 0;
        }
        int rc = io_wait(ctx, seen, sockets ? net : -1, due);
        if (rc <= 0) return rc;
    }
}

int rbt_posix_epoll_create1(rbt_posix_ctx_t *ctx, uint32_t flags) {
    if (!ctx || !ctx->initialized) return set_err(ctx, EINVAL);
    if (flags & ~RBT_EPOLL_CLOEXEC) return set_err(ctx, EINVAL);

    rbt_epoll_t *ep = (rbt_epoll_t *)calloc(1, sizeof(*ep));
    if (!ep) return set_err(ctx, ENOMEM);
    rbt_ofd_t *ofd = ofd_alloc(ctx, RBT_FD_EPOLL, RBT_O_RDONLY);
    if (!ofd) {
        free(ep);
        return set_err(ctx, ENOMEM);
    }
    ofd->epoll = ep;
    uint32_t fd_flags = (flags & RBT_EPOLL_CLOEXEC) ? RBT_FD_CLOEXEC : 0U;
    int fd = fd_alloc_from(ctx, 0, ofd, fd_flags);
    if (fd < 0) {
        ofd_release(ctx, ofd);
        return -1;
    }
    clear_err(ctx);
    return fd;
}

int rbt_posix_epoll_ctl(rbt_posix_ctx_t *ctx, int epfd, int op, int fd,
                        const rbt_epoll_event_t *event) {
    rbt_ofd_t *ep_ofd = fd_get(ctx, epfd, NULL);
    if (!ep_ofd) return set_err(ctx, EBADF);
    if (ep_ofd->kind != RBT_FD_EPOLL || !ep_ofd->epoll) return set_err(ctx, EINVAL);
    if (epfd == fd) return set_err(ctx, EINVAL);

    rbt_ofd_t *target = fd_get(ctx, fd, NULL);
    if (!target) return set_err(ctx, EBADF);
    rbt_epoll_t *ep = ep_ofd->epoll;

    size_t match = RBT_POSIX_MAX_EPOLL_EV;
    size_t free_slot = RBT_POSIX_MAX_EPOLL_EV;
    for (size_t i = 0; i < RBT_POSIX_MAX_EPOLL_EV; i++) {
        if (ep->entries[i].active) {
            if (ep->entries[i].fd == fd && ep->entries[i].ofd_id == target->id) {
                match = i;
                break;
            }
        } else if (free_slot == RBT_POSIX_MAX_EPOLL_EV) {
            free_slot = i;
        }
    }

    switch (op) {
        case RBT_EPOLL_CTL_ADD:
            if (!event) return set_err(ctx, EINVAL);
            if (match != RBT_POSIX_MAX_EPOLL_EV) return set_err(ctx, EEXIST);
            if (free_slot == RBT_POSIX_MAX_EPOLL_EV) return set_err(ctx, ENOSPC);
            memset(&ep->entries[free_slot], 0, sizeof(ep->entries[free_slot]));
            ep->entries[free_slot].active = true;
            ep->entries[free_slot].fd = fd;
            ep->entries[free_slot].ofd_id = target->id;
            ep->entries[free_slot].events = event->events;
            ep->entries[free_slot].data = event->data;
            io_changed(ctx);
            clear_err(ctx);
            return 0;
        case RBT_EPOLL_CTL_MOD:
            if (!event) return set_err(ctx, EINVAL);
            if (match == RBT_POSIX_MAX_EPOLL_EV) return set_err(ctx, ENOENT);
            ep->entries[match].events = event->events;
            ep->entries[match].data = event->data;
            ep->entries[match].last_reported = 0;
            ep->entries[match].oneshot_disabled = false;
            io_changed(ctx);
            clear_err(ctx);
            return 0;
        case RBT_EPOLL_CTL_DEL:
            if (match == RBT_POSIX_MAX_EPOLL_EV) return set_err(ctx, ENOENT);
            memset(&ep->entries[match], 0, sizeof(ep->entries[match]));
            io_changed(ctx);
            clear_err(ctx);
            return 0;
        default:
            return set_err(ctx, EINVAL);
    }
}

static uint32_t poll_to_epoll(int16_t rev) {
    uint32_t ev = 0;
    if (rev & RBT_POLLIN)    ev |= RBT_EPOLLIN;
    if (rev & RBT_POLLOUT)   ev |= RBT_EPOLLOUT;
    if (rev & RBT_POLLERR)   ev |= RBT_EPOLLERR;
    if (rev & RBT_POLLHUP)   ev |= RBT_EPOLLHUP;
    if (rev & RBT_POLLRDHUP) ev |= RBT_EPOLLRDHUP;
    return ev;
}

static int16_t epoll_to_poll(uint32_t ev) {
    int16_t req = 0;
    if (ev & RBT_EPOLLIN)    req |= RBT_POLLIN;
    if (ev & RBT_EPOLLOUT)   req |= RBT_POLLOUT;
    if (ev & RBT_EPOLLRDHUP) req |= RBT_POLLRDHUP;
    return req;
}

int rbt_posix_epoll_wait(rbt_posix_ctx_t *ctx, int epfd,
                         rbt_epoll_event_t *events, int maxevents, int timeout_ms) {
    rbt_ofd_t *ep_ofd = fd_get(ctx, epfd, NULL);
    if (!ep_ofd) return set_err(ctx, EBADF);
    if (ep_ofd->kind != RBT_FD_EPOLL || !ep_ofd->epoll) return set_err(ctx, EINVAL);
    if (!events || maxevents <= 0) return set_err(ctx, EINVAL);

    rbt_epoll_t *ep = ep_ofd->epoll;
    uint64_t deadline_ns = poll_deadline(ctx, timeout_ms);

    for (;;) {
        int out_n = 0;
        uint32_t seen = io_snapshot(ctx);
        int64_t net = net_snapshot(ctx, timeout_ms);
        uint64_t due = deadline_ns;
        bool sockets = false;

        for (size_t i = 0; i < RBT_POSIX_MAX_EPOLL_EV && out_n < maxevents; i++) {
            rbt_epoll_entry_t *ent = &ep->entries[i];
            if (!ent->active || ent->oneshot_disabled) continue;

            rbt_ofd_t *target = fd_get(ctx, ent->fd, NULL);
            if (!target || target->id != ent->ofd_id) {
                /* Target FD was closed; auto-remove stale registration. */
                memset(ent, 0, sizeof(*ent));
                continue;
            }

            if (target->kind == RBT_FD_SOCKET) sockets = true;
            int16_t req = epoll_to_poll(ent->events);
            int16_t rev = check_ofd_readiness(ctx, target, req);
            uint32_t ev = poll_to_epoll(rev);

            if (ent->events & RBT_EPOLLET) {
                uint32_t rising = ev & ~ent->last_reported;
                ent->last_reported = ev;
                ev = rising;
            }

            if (ev != 0) {
                events[out_n].events = ev;
                events[out_n].data = ent->data;
                out_n++;
                if (ent->events & RBT_EPOLLONESHOT) {
                    ent->oneshot_disabled = true;
                }
            } else if (ent->events & RBT_EPOLLIN) {
                due = next_timer_deadline(target, due);
            }
        }

        if (out_n > 0 || timeout_ms == 0) {
            clear_err(ctx);
            return out_n;
        }
        if (deadline_ns != UINT64_MAX && get_now_ns(ctx) >= deadline_ns) {
            clear_err(ctx);
            return 0;
        }
        int rc = io_wait(ctx, seen, sockets ? net : -1, due);
        if (rc <= 0) return rc;
    }
}

/* --------------------------------------------------------------------------
 * Process creation: NO fork() CoW; posix_spawn & vfork_exec only
 * -------------------------------------------------------------------------- */

int rbt_posix_fork(rbt_posix_ctx_t *ctx) {
    return set_err(ctx, ENOSYS);
}

int rbt_posix_spawn_file_actions_init(rbt_posix_spawn_file_actions_t *fa) {
    if (!fa) return EINVAL;
    memset(fa, 0, sizeof(*fa));
    return 0;
}

int rbt_posix_spawn_file_actions_destroy(rbt_posix_spawn_file_actions_t *fa) {
    if (!fa) return EINVAL;
    free(fa->items);
    memset(fa, 0, sizeof(*fa));
    return 0;
}

static int spawn_fa_push(rbt_posix_spawn_file_actions_t *fa, const rbt_spawn_fa_t *item) {
    if (fa->count == fa->capacity) {
        size_t new_cap = fa->capacity ? fa->capacity * 2 : 8;
        rbt_spawn_fa_t *grown = (rbt_spawn_fa_t *)realloc(fa->items, new_cap * sizeof(*grown));
        if (!grown) return ENOMEM;
        fa->items = grown;
        fa->capacity = new_cap;
    }
    fa->items[fa->count++] = *item;
    return 0;
}

int rbt_posix_spawn_file_actions_addopen(rbt_posix_spawn_file_actions_t *fa,
                                         int fd, const char *path,
                                         uint32_t oflag, uint32_t mode) {
    if (!fa || !is_valid_fd_num(fd) || !path) return EINVAL;
    size_t len = cstr_len_bounded(path, RBT_POSIX_PATH_MAX);
    if (len == 0 || len >= RBT_POSIX_PATH_MAX) return EINVAL;
    if (has_bad_char(path, len)) return EINVAL;
    rbt_spawn_fa_t item;
    memset(&item, 0, sizeof(item));
    item.kind = RBT_SPAWN_FA_OPEN;
    item.fd = fd;
    item.oflag = oflag;
    item.mode = mode;
    memcpy(item.path, path, len + 1);
    return spawn_fa_push(fa, &item);
}

int rbt_posix_spawn_file_actions_addclose(rbt_posix_spawn_file_actions_t *fa, int fd) {
    if (!fa || !is_valid_fd_num(fd)) return EINVAL;
    rbt_spawn_fa_t item;
    memset(&item, 0, sizeof(item));
    item.kind = RBT_SPAWN_FA_CLOSE;
    item.fd = fd;
    return spawn_fa_push(fa, &item);
}

int rbt_posix_spawn_file_actions_adddup2(rbt_posix_spawn_file_actions_t *fa,
                                         int fd, int newfd) {
    if (!fa || !is_valid_fd_num(fd) || !is_valid_fd_num(newfd)) return EINVAL;
    rbt_spawn_fa_t item;
    memset(&item, 0, sizeof(item));
    item.kind = RBT_SPAWN_FA_DUP2;
    item.fd = fd;
    item.newfd = newfd;
    return spawn_fa_push(fa, &item);
}

int rbt_posix_spawnattr_init(rbt_posix_spawnattr_t *attr) {
    if (!attr) return EINVAL;
    memset(attr, 0, sizeof(*attr));
    return 0;
}

int rbt_posix_spawnattr_destroy(rbt_posix_spawnattr_t *attr) {
    if (!attr) return EINVAL;
    memset(attr, 0, sizeof(*attr));
    return 0;
}

int rbt_posix_spawnattr_setcwd(rbt_posix_spawnattr_t *attr, const char *cwd) {
    if (!attr || !cwd) return EINVAL;
    char norm[RBT_POSIX_PATH_MAX];
    size_t norm_len = 0;
    int rc = validate_mount_path(cwd, norm, sizeof(norm), &norm_len);
    if (rc != 0) return rc;
    memcpy(attr->cwd, norm, norm_len + 1);
    attr->flags |= RBT_SPAWN_ATTR_SET_CWD;
    return 0;
}

int rbt_posix_spawnattr_addcap(rbt_posix_spawnattr_t *attr,
                               rbt_mount_kind_t kind, const char *mount_path,
                               uint64_t cap_handle, bool read_only) {
    if (!attr || !mount_path) return EINVAL;
    if (attr->cap_count >= RBT_POSIX_MAX_SPAWN_CAPS) return ENOSPC;
    char norm[RBT_POSIX_PATH_MAX];
    size_t norm_len = 0;
    int rc = validate_mount_path(mount_path, norm, sizeof(norm), &norm_len);
    if (rc != 0) return rc;
    rbt_spawn_cap_grant_t *g = &attr->caps[attr->cap_count++];
    g->kind = kind;
    g->cap_handle = cap_handle;
    g->read_only = read_only;
    memcpy(g->mount_path, norm, norm_len + 1);
    attr->flags |= RBT_SPAWN_ATTR_EXPLICIT_CAPS;
    return 0;
}

typedef struct rbt_spawn_stage_fd {
    bool                present;
    bool                cloexec;
    rbt_spawn_fd_desc_t desc;
} rbt_spawn_stage_fd_t;

static int spawn_impl(rbt_posix_ctx_t *ctx, int32_t *out_pid,
                      const char *path,
                      const rbt_posix_spawn_file_actions_t *file_actions,
                      const rbt_posix_spawnattr_t *attrp,
                      const char *const argv[],
                      const char *const envp[],
                      bool is_vfork_exec) {
    if (!ctx || !ctx->initialized || !path) return set_err(ctx, EINVAL);
    if (!ctx->cfg.spawn) return set_err(ctx, ENOSYS);

    char abs_exec[RBT_POSIX_PATH_MAX];
    char rel_exec[RBT_POSIX_PATH_MAX];
    const rbt_mount_t *exec_mount = NULL;
    int rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, path, abs_exec, sizeof(abs_exec),
                                  &exec_mount, rel_exec, sizeof(rel_exec));
    if (rc != 0) return set_err(ctx, rc);
    if (!exec_mount) return set_err(ctx, ENOENT);

    rbt_spawn_plan_t *plan = (rbt_spawn_plan_t *)calloc(1, sizeof(*plan));
    rbt_spawn_stage_fd_t *stage =
        (rbt_spawn_stage_fd_t *)calloc(RBT_POSIX_MAX_FDS, sizeof(*stage));
    if (!plan || !stage) {
        free(plan);
        free(stage);
        return set_err(ctx, ENOMEM);
    }

    memcpy(plan->path, abs_exec, strlen(abs_exec) + 1);
    if (attrp && (attrp->flags & RBT_SPAWN_ATTR_SET_CWD)) {
        memcpy(plan->cwd, attrp->cwd, strlen(attrp->cwd) + 1);
    } else {
        memcpy(plan->cwd, ctx->ns.cwd, strlen(ctx->ns.cwd) + 1);
    }
    plan->argv = argv;
    if (argv) {
        while (argv[plan->argc]) plan->argc++;
    }
    plan->envp = envp;
    if (envp) {
        while (envp[plan->envc]) plan->envc++;
    }
    plan->is_vfork_exec = is_vfork_exec;
    plan->clone_address_space = false; /* strictly zero CoW fork */

    /* Stage parent's open FDs (including CLOEXEC ones so file_actions can dup2 them). */
    for (int fd = 0; (size_t)fd < RBT_POSIX_MAX_FDS; fd++) {
        const rbt_ofd_t *ofd = ctx->fds.slots[fd].ofd;
        if (!ofd) continue;
        rbt_spawn_stage_fd_t *s = &stage[fd];
        s->present = true;
        s->cloexec = (ctx->fds.slots[fd].fd_flags & RBT_FD_CLOEXEC) != 0;
        s->desc.child_fd = fd;
        s->desc.source_fd = fd;
        s->desc.kind = ofd->kind;
        s->desc.status_flags = ofd->status_flags;
        s->desc.cap_handle = ofd->mount ? ofd->mount->cap_handle : 0;
        s->desc.backing_handle = ofd->backing_handle;
        s->desc.from_action_open = false;
        memcpy(s->desc.path, ofd->path, strlen(ofd->path) + 1);
    }

    /* Apply file_actions in order. */
    if (file_actions) {
        for (size_t i = 0; i < file_actions->count; i++) {
            const rbt_spawn_fa_t *fa = &file_actions->items[i];
            if (fa->kind == RBT_SPAWN_FA_CLOSE) {
                if (!is_valid_fd_num(fa->fd)) {
                    rc = EBADF;
                    goto fail;
                }
                memset(&stage[fa->fd], 0, sizeof(stage[fa->fd]));
            } else if (fa->kind == RBT_SPAWN_FA_DUP2) {
                if (!is_valid_fd_num(fa->fd) || !is_valid_fd_num(fa->newfd) ||
                    !stage[fa->fd].present) {
                    rc = EBADF;
                    goto fail;
                }
                if (fa->fd == fa->newfd) {
                    /* POSIX: dup2(fd, fd) in spawn clears FD_CLOEXEC. */
                    stage[fa->fd].cloexec = false;
                } else {
                    stage[fa->newfd] = stage[fa->fd];
                    stage[fa->newfd].desc.child_fd = fa->newfd;
                    stage[fa->newfd].cloexec = false;
                }
            } else if (fa->kind == RBT_SPAWN_FA_OPEN) {
                if (!is_valid_fd_num(fa->fd)) {
                    rc = EBADF;
                    goto fail;
                }
                char fa_abs[RBT_POSIX_PATH_MAX];
                char fa_rel[RBT_POSIX_PATH_MAX];
                const rbt_mount_t *fa_mount = NULL;
                rc = rbt_vfs_resolve_path(ctx, RBT_AT_FDCWD, fa->path,
                                          fa_abs, sizeof(fa_abs),
                                          &fa_mount, fa_rel, sizeof(fa_rel));
                if (rc != 0) goto fail;
                if (!fa_mount) {
                    rc = ENOENT;
                    goto fail;
                }
                bool wants_write = is_write_open(fa->oflag) ||
                                   (fa->oflag & (RBT_O_CREAT | RBT_O_TRUNC | RBT_O_APPEND)) != 0;
                if (fa_mount->read_only && wants_write) {
                    rc = EROFS;
                    goto fail;
                }
                rbt_spawn_stage_fd_t *s = &stage[fa->fd];
                memset(s, 0, sizeof(*s));
                s->present = true;
                s->cloexec = (fa->oflag & RBT_O_CLOEXEC) != 0;
                s->desc.child_fd = fa->fd;
                s->desc.source_fd = -1;
                s->desc.status_flags = fa->oflag & (RBT_O_ACCMODE | RBT_O_APPEND | RBT_O_NONBLOCK);
                s->desc.cap_handle = fa_mount->cap_handle;
                s->desc.backing_handle = -1;
                s->desc.from_action_open = true;
                s->desc.open_flags = fa->oflag;
                s->desc.open_mode = fa->mode;
                switch (fa_mount->kind) {
                    case RBT_MNT_PKG:      s->desc.kind = RBT_FD_PKG; break;
                    case RBT_MNT_VFS:      s->desc.kind = RBT_FD_VFS; break;
                    case RBT_MNT_TMPFS:    s->desc.kind = RBT_FD_TMPFS; break;
                    case RBT_MNT_VIRTFILE: s->desc.kind = RBT_FD_VIRTFILE; break;
                    case RBT_MNT_NONE:     s->desc.kind = RBT_FD_NONE; break;
                }
                memcpy(s->desc.path, fa_abs, strlen(fa_abs) + 1);
            }
        }
    }

    /* Filter out every FD marked CLOEXEC before handing plan to spawn backend. */
    for (int fd = 0; (size_t)fd < RBT_POSIX_MAX_FDS; fd++) {
        if (!stage[fd].present || stage[fd].cloexec) continue;
        if (plan->fd_count >= RBT_POSIX_MAX_SPAWN_FDS) {
            rc = EMFILE;
            goto fail;
        }
        plan->fds[plan->fd_count++] = stage[fd].desc;
    }

    /* Populate explicit capability inheritance plan. */
    if (attrp && (attrp->flags & RBT_SPAWN_ATTR_EXPLICIT_CAPS)) {
        for (size_t i = 0; i < attrp->cap_count; i++) {
            plan->caps[plan->cap_count++] = attrp->caps[i];
        }
    } else {
        for (size_t i = 0; i < RBT_POSIX_MAX_MOUNTS; i++) {
            const rbt_mount_t *m = &ctx->ns.mounts[i];
            if (!m->active) continue;
            if (plan->cap_count >= RBT_POSIX_MAX_SPAWN_CAPS) break;
            rbt_spawn_cap_grant_t *g = &plan->caps[plan->cap_count++];
            g->kind = m->kind;
            g->cap_handle = m->cap_handle;
            g->read_only = m->read_only;
            memcpy(g->mount_path, m->path, m->path_len + 1);
        }
    }

    rc = ctx->cfg.spawn(ctx->cfg.spawn_user, plan, out_pid);
    free(stage);
    free(plan);
    if (rc < 0) return set_err(ctx, -rc);
    if (rc > 0) return set_err(ctx, rc);
    clear_err(ctx);
    return 0;

fail:
    free(stage);
    free(plan);
    return set_err(ctx, rc);
}

int rbt_posix_posix_spawn(rbt_posix_ctx_t *ctx, int32_t *out_pid,
                          const char *path,
                          const rbt_posix_spawn_file_actions_t *file_actions,
                          const rbt_posix_spawnattr_t *attrp,
                          const char *const argv[],
                          const char *const envp[]) {
    return spawn_impl(ctx, out_pid, path, file_actions, attrp, argv, envp, false);
}

int rbt_posix_vfork_exec(rbt_posix_ctx_t *ctx, int32_t *out_pid,
                         const char *path,
                         const rbt_posix_spawn_file_actions_t *file_actions,
                         const rbt_posix_spawnattr_t *attrp,
                         const char *const argv[],
                         const char *const envp[]) {
    return spawn_impl(ctx, out_pid, path, file_actions, attrp, argv, envp, true);
}
