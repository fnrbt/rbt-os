/* Standalone host C11 test suite for user/libc/rbt_posix.{h,c}. */
#include "rbt_posix.h"

#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int g_passed = 0;

#define RUN_TEST(fn)                                    \
    do {                                                \
        fn();                                           \
        g_passed++;                                     \
        printf("[PASS] %s\n", #fn);                     \
    } while (0)

/* --------------------------------------------------------------------------
 * Mock capability backends (zero host FS / zero Linux syscalls)
 * -------------------------------------------------------------------------- */

typedef struct mock_clock {
    uint64_t now_ns;
    uint64_t slept_ns;
} mock_clock_t;

static int mock_clock_now(void *user, uint64_t *out_ns) {
    mock_clock_t *c = (mock_clock_t *)user;
    *out_ns = c->now_ns;
    return 0;
}

static void mock_clock_sleep(void *user, uint64_t duration_ns) {
    mock_clock_t *c = (mock_clock_t *)user;
    c->now_ns += duration_ns;
    c->slept_ns += duration_ns;
}

typedef struct mock_pkg_file {
    const char *rel_path;
    const char *data;
    bool        is_dir;
} mock_pkg_file_t;

typedef struct mock_pkg_state {
    const mock_pkg_file_t *files;
    size_t                 count;
    uint64_t               last_cap;
    int                    open_count;
    int                    close_count;
} mock_pkg_state_t;

static int mock_pkg_open(void *user, uint64_t cap, const char *rel_path,
                         int64_t *out_handle, uint64_t *out_size, uint32_t *out_is_dir) {
    mock_pkg_state_t *st = (mock_pkg_state_t *)user;
    st->last_cap = cap;
    for (size_t i = 0; i < st->count; i++) {
        if (strcmp(st->files[i].rel_path, rel_path) == 0) {
            *out_handle = (int64_t)i;
            *out_size = st->files[i].is_dir ? 0 : strlen(st->files[i].data);
            *out_is_dir = st->files[i].is_dir ? 1U : 0U;
            st->open_count++;
            return 0;
        }
    }
    return -ENOENT;
}

static int64_t mock_pkg_read(void *user, uint64_t cap, int64_t handle,
                             uint64_t offset, void *dst, size_t len) {
    mock_pkg_state_t *st = (mock_pkg_state_t *)user;
    assert(cap == st->last_cap);
    if (handle < 0 || (size_t)handle >= st->count) return -EBADF;
    const mock_pkg_file_t *f = &st->files[handle];
    if (f->is_dir) return -EISDIR;
    size_t total = strlen(f->data);
    if (offset >= total) return 0;
    size_t take = total - (size_t)offset;
    if (take > len) take = len;
    memcpy(dst, f->data + offset, take);
    return (int64_t)take;
}

static int mock_pkg_close(void *user, uint64_t cap, int64_t handle) {
    mock_pkg_state_t *st = (mock_pkg_state_t *)user;
    (void)cap;
    (void)handle;
    st->close_count++;
    return 0;
}

static int mock_pkg_stat(void *user, uint64_t cap, const char *rel_path,
                         rbt_stat_t *out_stat) {
    mock_pkg_state_t *st = (mock_pkg_state_t *)user;
    st->last_cap = cap;
    for (size_t i = 0; i < st->count; i++) {
        if (strcmp(st->files[i].rel_path, rel_path) == 0) {
            memset(out_stat, 0, sizeof(*out_stat));
            if (st->files[i].is_dir) {
                out_stat->st_mode = RBT_S_IFDIR | 0555U;
            } else {
                out_stat->st_mode = RBT_S_IFREG | 0444U;
                out_stat->st_size = (int64_t)strlen(st->files[i].data);
            }
            return 0;
        }
    }
    return -ENOENT;
}

static const rbt_pkg_ops_t g_mock_pkg_ops = {
    .open  = mock_pkg_open,
    .read  = mock_pkg_read,
    .close = mock_pkg_close,
    .stat  = mock_pkg_stat,
    .list  = NULL,
};

/* Simple in-memory mock VfsScope backend */
typedef struct mock_vfs_entry {
    bool     used;
    bool     is_dir;
    char     rel_path[128];
    uint8_t  data[1024];
    size_t   size;
} mock_vfs_entry_t;

typedef struct mock_vfs_state {
    mock_vfs_entry_t entries[16];
    uint64_t         cap;
    int              open_count;
    int              close_count;
    char             last_rel_path[128];
} mock_vfs_state_t;

static int mock_vfs_find(mock_vfs_state_t *st, const char *rel) {
    for (size_t i = 0; i < 16; i++) {
        if (st->entries[i].used && strcmp(st->entries[i].rel_path, rel) == 0) {
            return (int)i;
        }
    }
    return -1;
}

static int mock_vfs_open(void *user, uint64_t cap, const char *rel_path,
                         uint32_t open_flags, uint32_t mode,
                         int64_t *out_handle, uint32_t *out_is_dir) {
    (void)mode;
    mock_vfs_state_t *st = (mock_vfs_state_t *)user;
    assert(cap == st->cap);
    strncpy(st->last_rel_path, rel_path, sizeof(st->last_rel_path) - 1);
    st->last_rel_path[sizeof(st->last_rel_path) - 1] = '\0';

    int idx = mock_vfs_find(st, rel_path);
    if (idx < 0) {
        if (!(open_flags & RBT_O_CREAT)) return -ENOENT;
        for (size_t i = 0; i < 16; i++) {
            if (!st->entries[i].used) {
                memset(&st->entries[i], 0, sizeof(st->entries[i]));
                st->entries[i].used = true;
                strncpy(st->entries[i].rel_path, rel_path, sizeof(st->entries[i].rel_path) - 1);
                idx = (int)i;
                break;
            }
        }
        if (idx < 0) return -ENOSPC;
    } else if ((open_flags & (RBT_O_CREAT | RBT_O_EXCL)) == (RBT_O_CREAT | RBT_O_EXCL)) {
        return -EEXIST;
    } else if ((open_flags & RBT_O_TRUNC) &&
               ((open_flags & RBT_O_ACCMODE) != RBT_O_RDONLY)) {
        st->entries[idx].size = 0;
    }
    *out_handle = (int64_t)idx;
    *out_is_dir = st->entries[idx].is_dir ? 1U : 0U;
    st->open_count++;
    return 0;
}

static int64_t mock_vfs_read(void *user, uint64_t cap, int64_t handle,
                             uint64_t offset, void *dst, size_t len) {
    mock_vfs_state_t *st = (mock_vfs_state_t *)user;
    assert(cap == st->cap);
    mock_vfs_entry_t *e = &st->entries[handle];
    if (offset >= e->size) return 0;
    size_t take = e->size - (size_t)offset;
    if (take > len) take = len;
    memcpy(dst, e->data + offset, take);
    return (int64_t)take;
}

static int64_t mock_vfs_write(void *user, uint64_t cap, int64_t handle,
                              uint64_t offset, const void *src, size_t len) {
    mock_vfs_state_t *st = (mock_vfs_state_t *)user;
    assert(cap == st->cap);
    mock_vfs_entry_t *e = &st->entries[handle];
    if (offset + len > sizeof(e->data)) return -ENOSPC;
    memcpy(e->data + offset, src, len);
    if (offset + len > e->size) e->size = (size_t)(offset + len);
    return (int64_t)len;
}

static int mock_vfs_stat(void *user, uint64_t cap, const char *rel_path, rbt_stat_t *out_stat) {
    mock_vfs_state_t *st = (mock_vfs_state_t *)user;
    assert(cap == st->cap);
    int idx = mock_vfs_find(st, rel_path);
    if (idx < 0) return -ENOENT;
    memset(out_stat, 0, sizeof(*out_stat));
    out_stat->st_mode = st->entries[idx].is_dir ? (RBT_S_IFDIR | 0755U) : (RBT_S_IFREG | 0644U);
    out_stat->st_size = (int64_t)st->entries[idx].size;
    return 0;
}

static int mock_vfs_fstat(void *user, uint64_t cap, int64_t handle, rbt_stat_t *out_stat) {
    mock_vfs_state_t *st = (mock_vfs_state_t *)user;
    assert(cap == st->cap);
    mock_vfs_entry_t *e = &st->entries[handle];
    memset(out_stat, 0, sizeof(*out_stat));
    out_stat->st_mode = e->is_dir ? (RBT_S_IFDIR | 0755U) : (RBT_S_IFREG | 0644U);
    out_stat->st_size = (int64_t)e->size;
    return 0;
}

static int mock_vfs_truncate(void *user, uint64_t cap, int64_t handle, uint64_t new_size) {
    mock_vfs_state_t *st = (mock_vfs_state_t *)user;
    assert(cap == st->cap);
    mock_vfs_entry_t *e = &st->entries[handle];
    if (new_size > sizeof(e->data)) return -ENOSPC;
    if (new_size > e->size) memset(e->data + e->size, 0, (size_t)(new_size - e->size));
    e->size = (size_t)new_size;
    return 0;
}

static int mock_vfs_close(void *user, uint64_t cap, int64_t handle) {
    mock_vfs_state_t *st = (mock_vfs_state_t *)user;
    (void)cap;
    (void)handle;
    st->close_count++;
    return 0;
}

static const rbt_vfs_ops_t g_mock_vfs_ops = {
    .open     = mock_vfs_open,
    .read     = mock_vfs_read,
    .write    = mock_vfs_write,
    .stat     = mock_vfs_stat,
    .fstat    = mock_vfs_fstat,
    .truncate = mock_vfs_truncate,
    .close    = mock_vfs_close,
    .unlink   = NULL,
    .mkdir    = NULL,
    .rename   = NULL,
    .list     = NULL,
};

/* Mock socket backend */
typedef struct mock_sock_state {
    int16_t ready_events;
    char    rx_buf[64];
    size_t  rx_len;
    char    tx_buf[64];
    size_t  tx_len;
    int     closed;
} mock_sock_state_t;

static int64_t mock_sock_read(void *user, int64_t h, void *dst, size_t len, bool nb) {
    mock_sock_state_t *s = (mock_sock_state_t *)user;
    (void)h;
    (void)nb;
    if (s->rx_len == 0) return -EAGAIN;
    size_t take = len < s->rx_len ? len : s->rx_len;
    memcpy(dst, s->rx_buf, take);
    memmove(s->rx_buf, s->rx_buf + take, s->rx_len - take);
    s->rx_len -= take;
    if (s->rx_len == 0) s->ready_events &= (int16_t)~RBT_POLLIN;
    return (int64_t)take;
}

static int64_t mock_sock_write(void *user, int64_t h, const void *src, size_t len, bool nb) {
    mock_sock_state_t *s = (mock_sock_state_t *)user;
    (void)h;
    (void)nb;
    size_t space = sizeof(s->tx_buf) - s->tx_len;
    if (space == 0) return -EAGAIN;
    size_t put = len < space ? len : space;
    memcpy(s->tx_buf + s->tx_len, src, put);
    s->tx_len += put;
    return (int64_t)put;
}

static int16_t mock_sock_poll(void *user, int64_t h, int16_t req) {
    mock_sock_state_t *s = (mock_sock_state_t *)user;
    (void)h;
    (void)req;
    return s->ready_events;
}

static int mock_sock_close(void *user, int64_t h) {
    mock_sock_state_t *s = (mock_sock_state_t *)user;
    (void)h;
    s->closed = 1;
    return 0;
}

static const rbt_socket_ops_t g_mock_sock_ops = {
    .read  = mock_sock_read,
    .write = mock_sock_write,
    .poll  = mock_sock_poll,
    .close = mock_sock_close,
};

/* Mock spawn recorder */
typedef struct mock_spawn_rec {
    int                   called;
    bool                  is_vfork_exec;
    bool                  clone_address_space;
    char                  path[RBT_POSIX_PATH_MAX];
    char                  cwd[RBT_POSIX_PATH_MAX];
    size_t                argc;
    size_t                envc;
    size_t                fd_count;
    rbt_spawn_fd_desc_t   fds[16];
    size_t                cap_count;
    rbt_spawn_cap_grant_t caps[16];
    int32_t               next_pid;
} mock_spawn_rec_t;

static int mock_spawn_cb(void *user, const rbt_spawn_plan_t *plan, int32_t *out_pid) {
    mock_spawn_rec_t *r = (mock_spawn_rec_t *)user;
    r->called++;
    r->is_vfork_exec = plan->is_vfork_exec;
    r->clone_address_space = plan->clone_address_space;
    memcpy(r->path, plan->path, sizeof(r->path));
    memcpy(r->cwd, plan->cwd, sizeof(r->cwd));
    r->argc = plan->argc;
    r->envc = plan->envc;
    r->fd_count = plan->fd_count;
    for (size_t i = 0; i < plan->fd_count && i < 16; i++) {
        r->fds[i] = plan->fds[i];
    }
    r->cap_count = plan->cap_count;
    for (size_t i = 0; i < plan->cap_count && i < 16; i++) {
        r->caps[i] = plan->caps[i];
    }
    if (out_pid) *out_pid = r->next_pid++;
    return 0;
}

/* --------------------------------------------------------------------------
 * Tests
 * -------------------------------------------------------------------------- */

static void test_mounts_longest_prefix_and_ro(void) {
    static const mock_pkg_file_t usr_files[] = {
        { "", NULL, true },
        { "hello.txt", "from-usr", false },
    };
    static const mock_pkg_file_t lib_files[] = {
        { "", NULL, true },
        { "libc.a", "LIBC-BYTES", false },
    };
    mock_pkg_state_t usr_st = { usr_files, 2, 0, 0, 0 };
    mock_pkg_state_t lib_st = { lib_files, 2, 0, 0, 0 };
    mock_vfs_state_t home_st;
    memset(&home_st, 0, sizeof(home_st));
    home_st.cap = 30;
    home_st.entries[0].used = true;
    home_st.entries[0].is_dir = true;

    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, NULL) == 0);
    assert(rbt_vfs_mount_pkg(&ctx, "/usr", 10, &g_mock_pkg_ops, &usr_st) == 0);
    assert(rbt_vfs_mount_pkg(&ctx, "/usr/lib", 20, &g_mock_pkg_ops, &lib_st) == 0);
    assert(rbt_vfs_mount_vfs(&ctx, "/home", 30, false, &g_mock_vfs_ops, &home_st) == 0);
    assert(rbt_vfs_mount_virtfile(&ctx, "/etc/resolv.conf", "nameserver 10.0.2.3\n", 20) == 0);

    /* Duplicate mount rejected with EEXIST. */
    assert(rbt_vfs_mount_tmpfs(&ctx, "/home", 1024) == -1 && errno == EEXIST);

    /* Longest-prefix match: /usr/lib/libc.a picks cap 20, not /usr (cap 10). */
    int fd = rbt_posix_open(&ctx, "/usr//lib/./libc.a", RBT_O_RDONLY, 0);
    assert(fd >= 0);
    char buf[32] = {0};
    assert(rbt_posix_read(&ctx, fd, buf, sizeof(buf)) == 10);
    assert(strcmp(buf, "LIBC-BYTES") == 0);
    assert(lib_st.last_cap == 20);
    assert(rbt_posix_close(&ctx, fd) == 0);

    /* Segment boundary check: /usr/lib2/foo must match /usr, NOT /usr/lib. */
    const rbt_mount_t *m = NULL;
    char abs_p[RBT_POSIX_PATH_MAX], rel_p[RBT_POSIX_PATH_MAX];
    assert(rbt_vfs_resolve_path(&ctx, RBT_AT_FDCWD, "/usr/lib2/foo",
                                abs_p, sizeof(abs_p), &m, rel_p, sizeof(rel_p)) == 0);
    assert(m != NULL && m->cap_handle == 10);
    assert(strcmp(rel_p, "lib2/foo") == 0);

    /* RO enforcement on Packages/1 mount. */
    assert(rbt_posix_open(&ctx, "/usr/lib/libc.a", RBT_O_WRONLY, 0) == -1 && errno == EROFS);
    assert(rbt_posix_open(&ctx, "/usr/lib/new", RBT_O_RDWR | RBT_O_CREAT, 0644) == -1 && errno == EROFS);
    assert(rbt_posix_unlink(&ctx, "/usr/lib/libc.a") == -1 && errno == EROFS);
    assert(rbt_posix_mkdir(&ctx, "/usr/lib/sub", 0755) == -1 && errno == EROFS);
    assert(rbt_posix_rename(&ctx, "/usr/lib/libc.a", "/usr/lib/other") == -1 && errno == EROFS);

    /* Virtfile read & RO enforcement & sub-path rejection. */
    int vfd = rbt_posix_open(&ctx, "/etc/resolv.conf", RBT_O_RDONLY, 0);
    assert(vfd >= 0);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_read(&ctx, vfd, buf, sizeof(buf)) == 20);
    assert(strcmp(buf, "nameserver 10.0.2.3\n") == 0);
    assert(rbt_posix_write(&ctx, vfd, "x", 1) == -1 && errno == EBADF);
    assert(rbt_posix_close(&ctx, vfd) == 0);
    assert(rbt_posix_open(&ctx, "/etc/resolv.conf", RBT_O_WRONLY, 0) == -1 && errno == EROFS);
    assert(rbt_posix_open(&ctx, "/etc/resolv.conf", RBT_O_RDONLY | RBT_O_DIRECTORY, 0) == -1 &&
           errno == ENOTDIR);
    assert(rbt_posix_open(&ctx, "/etc/resolv.conf/sub", RBT_O_RDONLY, 0) == -1 && errno == ENOENT);

    /* RW VfsScope mount */
    int hfd = rbt_posix_open(&ctx, "/home/note.txt", RBT_O_RDWR | RBT_O_CREAT, 0644);
    assert(hfd >= 0);
    assert(rbt_posix_write(&ctx, hfd, "hello", 5) == 5);
    assert(rbt_posix_lseek(&ctx, hfd, 0, RBT_SEEK_SET) == 0);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_read(&ctx, hfd, buf, 5) == 5);
    assert(strcmp(buf, "hello") == 0);
    assert(rbt_posix_ftruncate(&ctx, hfd, 2) == 0);
    rbt_stat_t st;
    assert(rbt_posix_fstat(&ctx, hfd, &st) == 0 && st.st_size == 2);
    assert(rbt_posix_close(&ctx, hfd) == 0);

    /* Path traversal & control-char rejection */
    assert(rbt_posix_open(&ctx, "/../etc/resolv.conf", RBT_O_RDONLY, 0) == -1 && errno == EACCES);
    assert(rbt_posix_open(&ctx, "/home/../etc/resolv.conf", RBT_O_RDONLY, 0) == -1 && errno == EACCES);
    assert(rbt_posix_open(&ctx, "/home/a/../../etc/resolv.conf", RBT_O_RDONLY, 0) == -1 && errno == EACCES);
    assert(rbt_posix_open(&ctx, "/usr/lib/../hello.txt", RBT_O_RDONLY, 0) == -1 && errno == EACCES);
    assert(rbt_posix_open(&ctx, "/home/bad\x07name", RBT_O_RDONLY, 0) == -1 && errno == EINVAL);
    assert(rbt_posix_open(&ctx, "/home/bad\nname", RBT_O_RDONLY, 0) == -1 && errno == EINVAL);
    assert(rbt_posix_open(&ctx, "", RBT_O_RDONLY, 0) == -1 && errno == EINVAL);

    /* Internal '..' staying within mount root succeeds. */
    assert(rbt_vfs_resolve_path(&ctx, RBT_AT_FDCWD, "/home/dir/../note.txt",
                                abs_p, sizeof(abs_p), &m, rel_p, sizeof(rel_p)) == 0);
    assert(strcmp(abs_p, "/home/note.txt") == 0);
    assert(strcmp(rel_p, "note.txt") == 0);

    /* openat containment against dirfd */
    int dfd = rbt_posix_open(&ctx, "/home", RBT_O_RDONLY | RBT_O_DIRECTORY, 0);
    assert(dfd >= 0);
    assert(rbt_posix_openat(&ctx, dfd, "../etc/resolv.conf", RBT_O_RDONLY, 0) == -1 && errno == EACCES);
    int rfd = rbt_posix_openat(&ctx, dfd, "note.txt", RBT_O_RDONLY, 0);
    assert(rfd >= 0);
    assert(rbt_posix_close(&ctx, rfd) == 0);
    assert(rbt_posix_close(&ctx, dfd) == 0);

    rbt_posix_destroy(&ctx);
    assert(lib_st.open_count == lib_st.close_count);
    assert(home_st.open_count == home_st.close_count);
}

static void test_tmpfs_quota_dirs_and_rename(void) {
    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, NULL) == 0);
    assert(rbt_vfs_mount_tmpfs(&ctx, "/tmp", 64) == 0);

    assert(rbt_posix_mkdir(&ctx, "/tmp/dir1", 0755) == 0);
    assert(rbt_posix_mkdir(&ctx, "/tmp/dir1", 0755) == -1 && errno == EEXIST);
    assert(rbt_posix_mkdir(&ctx, "/tmp/missing/sub", 0755) == -1 && errno == ENOENT);

    int fd = rbt_posix_open(&ctx, "/tmp/dir1/a.bin", RBT_O_RDWR | RBT_O_CREAT | RBT_O_EXCL, 0644);
    assert(fd >= 0);
    assert(rbt_posix_open(&ctx, "/tmp/dir1/a.bin", RBT_O_RDWR | RBT_O_CREAT | RBT_O_EXCL, 0644) == -1 &&
           errno == EEXIST);

    char data[40];
    memset(data, 'A', sizeof(data));
    assert(rbt_posix_write(&ctx, fd, data, 40) == 40);
    /* Exceeding 64-byte quota fails with ENOSPC without changing used bytes. */
    assert(rbt_posix_write(&ctx, fd, data, 30) == -1 && errno == ENOSPC);
    size_t used = 0, quota = 0;
    assert(rbt_vfs_tmpfs_usage(&ctx, "/tmp", &used, &quota) == 0);
    assert(used == 40 && quota == 64);

    /* Shrink frees quota. */
    assert(rbt_posix_ftruncate(&ctx, fd, 16) == 0);
    assert(rbt_vfs_tmpfs_usage(&ctx, "/tmp", &used, &quota) == 0 && used == 16);

    /* Unlink while open keeps inode readable until close, charges quota until reap. */
    assert(rbt_posix_unlink(&ctx, "/tmp/dir1/a.bin") == 0);
    assert(rbt_posix_stat(&ctx, "/tmp/dir1/a.bin", &(rbt_stat_t){0}) == -1 && errno == ENOENT);
    char rbuf[16] = {0};
    assert(rbt_posix_pread(&ctx, fd, rbuf, 16, 0) == 16);
    assert(rbuf[0] == 'A' && rbuf[15] == 'A');
    assert(rbt_vfs_tmpfs_usage(&ctx, "/tmp", &used, &quota) == 0 && used == 16);
    assert(rbt_posix_close(&ctx, fd) == 0);
    assert(rbt_vfs_tmpfs_usage(&ctx, "/tmp", &used, &quota) == 0 && used == 0);

    /* Directory rename moves descendants and rejects cycle. */
    int fd2 = rbt_posix_open(&ctx, "/tmp/dir1/b.txt", RBT_O_RDWR | RBT_O_CREAT, 0644);
    assert(fd2 >= 0);
    assert(rbt_posix_write(&ctx, fd2, "hello", 5) == 5);
    assert(rbt_posix_close(&ctx, fd2) == 0);
    assert(rbt_posix_rename(&ctx, "/tmp/dir1", "/tmp/dir1/sub") == -1 && errno == EINVAL);
    assert(rbt_posix_rmdir(&ctx, "/tmp/dir1") == -1 && errno == ENOTEMPTY);
    assert(rbt_posix_rename(&ctx, "/tmp/dir1", "/tmp/dir2") == 0);

    rbt_dirent_t ents[8];
    uint64_t total = 0;
    assert(rbt_posix_list(&ctx, "/tmp/dir2", ents, 8, &total) == 1);
    assert(total == 1 && strcmp(ents[0].name, "b.txt") == 0 && ents[0].size == 5);

    assert(rbt_posix_unlink(&ctx, "/tmp/dir2/b.txt") == 0);
    assert(rbt_posix_rmdir(&ctx, "/tmp/dir2") == 0);

    rbt_posix_destroy(&ctx);
}

static void test_fd_table_dup_fcntl_pread_pwrite_append(void) {
    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, NULL) == 0);
    assert(rbt_vfs_mount_tmpfs(&ctx, "/tmp", 4096) == 0);

    int fd = rbt_posix_open(&ctx, "/tmp/f", RBT_O_RDWR | RBT_O_CREAT | RBT_O_CLOEXEC, 0644);
    assert(fd >= 0);
    assert(rbt_posix_fcntl(&ctx, fd, RBT_F_GETFD, 0) == (int)RBT_FD_CLOEXEC);

    /* pwrite / pread do not modify current offset. */
    assert(rbt_posix_write(&ctx, fd, "0123456789", 10) == 10);
    assert(rbt_posix_lseek(&ctx, fd, 0, RBT_SEEK_CUR) == 10);
    assert(rbt_posix_pwrite(&ctx, fd, "XY", 2, 2) == 2);
    assert(rbt_posix_lseek(&ctx, fd, 0, RBT_SEEK_CUR) == 10);
    char buf[16] = {0};
    assert(rbt_posix_pread(&ctx, fd, buf, 4, 1) == 4);
    assert(memcmp(buf, "1XY4", 4) == 0);
    assert(rbt_posix_lseek(&ctx, fd, 0, RBT_SEEK_CUR) == 10);

    /* dup shares offset and status flags; dup2 clears CLOEXEC. */
    int d1 = rbt_posix_dup(&ctx, fd);
    assert(d1 >= 0 && d1 != fd);
    assert(rbt_posix_fcntl(&ctx, d1, RBT_F_GETFD, 0) == 0);
    assert(rbt_posix_lseek(&ctx, d1, 0, RBT_SEEK_CUR) == 10);

    int d2 = rbt_posix_dup2(&ctx, fd, 15);
    assert(d2 == 15);
    assert(rbt_posix_fcntl(&ctx, d2, RBT_F_GETFD, 0) == 0);

    int d3 = rbt_posix_fcntl(&ctx, fd, RBT_F_DUPFD_CLOEXEC, 20);
    assert(d3 >= 20);
    assert(rbt_posix_fcntl(&ctx, d3, RBT_F_GETFD, 0) == (int)RBT_FD_CLOEXEC);

    /* O_APPEND via F_SETFL applies to shared open file description. */
    assert(rbt_posix_fcntl(&ctx, fd, RBT_F_SETFL, RBT_O_APPEND) == 0);
    assert((rbt_posix_fcntl(&ctx, d1, RBT_F_GETFL, 0) & (int)RBT_O_APPEND) != 0);
    assert(rbt_posix_lseek(&ctx, d1, 0, RBT_SEEK_SET) == 0);
    assert(rbt_posix_write(&ctx, d1, "END", 3) == 3);
    assert(rbt_posix_lseek(&ctx, fd, 0, RBT_SEEK_CUR) == 13);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_pread(&ctx, fd, buf, 13, 0) == 13);
    assert(strcmp(buf, "01XY456789END") == 0);

    /* Closing dup'd fd keeps original usable. */
    assert(rbt_posix_close(&ctx, d1) == 0);
    assert(rbt_posix_close(&ctx, d2) == 0);
    assert(rbt_posix_close(&ctx, d3) == 0);
    assert(rbt_posix_lseek(&ctx, fd, -3, RBT_SEEK_END) == 10);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_read(&ctx, fd, buf, 3) == 3 && strcmp(buf, "END") == 0);
    assert(rbt_posix_close(&ctx, fd) == 0);
    assert(rbt_posix_close(&ctx, fd) == -1 && errno == EBADF);

    rbt_posix_destroy(&ctx);
}

static void test_pipe_semantics(void) {
    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, NULL) == 0);

    int pf[2];
    assert(rbt_posix_pipe2(&ctx, pf, RBT_O_NONBLOCK | RBT_O_CLOEXEC) == 0);
    assert(rbt_posix_fd_kind(&ctx, pf[0]) == RBT_FD_PIPE_R);
    assert(rbt_posix_fd_kind(&ctx, pf[1]) == RBT_FD_PIPE_W);
    assert(rbt_posix_fcntl(&ctx, pf[0], RBT_F_GETFD, 0) == (int)RBT_FD_CLOEXEC);

    /* Empty pipe returns EAGAIN while writer is open. */
    char tmp[64];
    assert(rbt_posix_read(&ctx, pf[0], tmp, sizeof(tmp)) == -1 && errno == EAGAIN);
    assert(rbt_posix_lseek(&ctx, pf[0], 0, RBT_SEEK_SET) == -1 && errno == ESPIPE);

    /* Partial write up to pipe buffer capacity, then EAGAIN. */
    char big[RBT_POSIX_PIPE_BUF_SIZE + 512];
    memset(big, 'P', sizeof(big));
    int64_t nw = rbt_posix_write(&ctx, pf[1], big, sizeof(big));
    assert(nw == (int64_t)RBT_POSIX_PIPE_BUF_SIZE);
    assert(rbt_posix_write(&ctx, pf[1], "x", 1) == -1 && errno == EAGAIN);

    /* Partial read drains buffer and allows more writes. */
    assert(rbt_posix_read(&ctx, pf[0], tmp, 10) == 10 && tmp[0] == 'P');
    assert(rbt_posix_write(&ctx, pf[1], "1234567890", 10) == 10);

    /* Drain everything; closing dup'd writer does NOT trigger EOF until last writer closes. */
    int wdup = rbt_posix_dup(&ctx, pf[1]);
    assert(wdup >= 0);
    assert(rbt_posix_close(&ctx, pf[1]) == 0);
    char drain[RBT_POSIX_PIPE_BUF_SIZE];
    assert(rbt_posix_read(&ctx, pf[0], drain, sizeof(drain)) == (int64_t)RBT_POSIX_PIPE_BUF_SIZE);
    assert(rbt_posix_read(&ctx, pf[0], tmp, 1) == -1 && errno == EAGAIN);
    assert(rbt_posix_close(&ctx, wdup) == 0);
    assert(rbt_posix_read(&ctx, pf[0], tmp, 1) == 0); /* EOF */
    assert(rbt_posix_close(&ctx, pf[0]) == 0);

    /* Closing all readers causes EPIPE on write. */
    assert(rbt_posix_pipe(&ctx, pf) == 0);
    assert(rbt_posix_close(&ctx, pf[0]) == 0);
    assert(rbt_posix_write(&ctx, pf[1], "boom", 4) == -1 && errno == EPIPE);
    assert(rbt_posix_close(&ctx, pf[1]) == 0);

    rbt_posix_destroy(&ctx);
}

static void test_eventfd_and_timerfd(void) {
    mock_clock_t clk = { 1000000000ULL, 0 };
    rbt_posix_cfg_t cfg = {
        .clock_now_ns = mock_clock_now,
        .clock_user   = &clk,
        .sleep_ns     = mock_clock_sleep,
        .sleep_user   = &clk,
    };
    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, &cfg) == 0);

    /* eventfd counter mode */
    int efd = rbt_posix_eventfd(&ctx, 2, RBT_EFD_NONBLOCK | RBT_EFD_CLOEXEC);
    assert(efd >= 0);
    uint64_t v = 5;
    assert(rbt_posix_write(&ctx, efd, &v, 4) == -1 && errno == EINVAL);
    assert(rbt_posix_write(&ctx, efd, &v, sizeof(v)) == 8);
    v = UINT64_MAX;
    assert(rbt_posix_write(&ctx, efd, &v, sizeof(v)) == -1 && errno == EINVAL);
    uint64_t out = 0;
    assert(rbt_posix_read(&ctx, efd, &out, sizeof(out)) == 8 && out == 7);
    assert(rbt_posix_read(&ctx, efd, &out, sizeof(out)) == -1 && errno == EAGAIN);
    assert(rbt_posix_close(&ctx, efd) == 0);

    /* eventfd semaphore mode */
    int sfd = rbt_posix_eventfd(&ctx, 3, RBT_EFD_SEMAPHORE | RBT_EFD_NONBLOCK);
    assert(sfd >= 0);
    assert(rbt_posix_read(&ctx, sfd, &out, sizeof(out)) == 8 && out == 1);
    assert(rbt_posix_read(&ctx, sfd, &out, sizeof(out)) == 8 && out == 1);
    assert(rbt_posix_read(&ctx, sfd, &out, sizeof(out)) == 8 && out == 1);
    assert(rbt_posix_read(&ctx, sfd, &out, sizeof(out)) == -1 && errno == EAGAIN);
    assert(rbt_posix_close(&ctx, sfd) == 0);

    /* timerfd periodic + gettime + settime */
    int tfd = rbt_posix_timerfd_create(&ctx, RBT_CLOCK_MONOTONIC, RBT_TFD_NONBLOCK | RBT_TFD_CLOEXEC);
    assert(tfd >= 0);
    rbt_itimerspec_t spec = {
        .it_interval = { 0, 20000000LL }, /* 20ms */
        .it_value    = { 0, 50000000LL }, /* 50ms */
    };
    rbt_itimerspec_t old;
    assert(rbt_posix_timerfd_settime(&ctx, tfd, 0, &spec, &old) == 0);
    assert(old.it_value.tv_sec == 0 && old.it_value.tv_nsec == 0);
    assert(rbt_posix_read(&ctx, tfd, &out, sizeof(out)) == -1 && errno == EAGAIN);

    clk.now_ns += 30000000ULL;
    rbt_itimerspec_t cur;
    assert(rbt_posix_timerfd_gettime(&ctx, tfd, &cur) == 0);
    assert(cur.it_value.tv_sec == 0 && cur.it_value.tv_nsec == 20000000LL);

    /* Advance 65ms more -> 50ms initial + 20ms + 20ms = 3 expirations */
    clk.now_ns += 65000000ULL;
    assert(rbt_posix_read(&ctx, tfd, &out, sizeof(out)) == 8 && out == 3);
    assert(rbt_posix_read(&ctx, tfd, &out, sizeof(out)) == -1 && errno == EAGAIN);
    assert(rbt_posix_close(&ctx, tfd) == 0);

    rbt_posix_destroy(&ctx);
}

static void test_poll_and_epoll(void) {
    mock_clock_t clk = { 5000000000ULL, 0 };
    mock_sock_state_t sock = { 0, {0}, 0, {0}, 0, 0 };
    rbt_posix_cfg_t cfg = {
        .socket_ops   = &g_mock_sock_ops,
        .socket_user  = &sock,
        .clock_now_ns = mock_clock_now,
        .clock_user   = &clk,
        .sleep_ns     = mock_clock_sleep,
        .sleep_user   = &clk,
    };
    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, &cfg) == 0);
    assert(rbt_vfs_mount_tmpfs(&ctx, "/tmp", 1024) == 0);

    int pf[2];
    assert(rbt_posix_pipe2(&ctx, pf, RBT_O_NONBLOCK) == 0);
    int efd = rbt_posix_eventfd(&ctx, 0, RBT_EFD_NONBLOCK);
    int tfd = rbt_posix_timerfd_create(&ctx, RBT_CLOCK_MONOTONIC, RBT_TFD_NONBLOCK);
    int sfd = rbt_posix_register_socket(&ctx, 42, RBT_O_NONBLOCK, 0);
    int rfile = rbt_posix_open(&ctx, "/tmp/reg", RBT_O_RDWR | RBT_O_CREAT, 0644);
    assert(efd >= 0 && tfd >= 0 && sfd >= 0 && rfile >= 0);

    /* poll timeout returns 0 when nothing is ready */
    rbt_pollfd_t pfds[4] = {
        { pf[0], RBT_POLLIN, 0 },
        { efd,   RBT_POLLIN, 0 },
        { tfd,   RBT_POLLIN, 0 },
        { sfd,   RBT_POLLIN, 0 },
    };
    assert(rbt_posix_poll(&ctx, pfds, 4, 10) == 0);

    /* Arm timerfd for 15ms; poll wakes up and reports POLLIN on tfd. */
    rbt_itimerspec_t ts = { .it_interval = {0, 0}, .it_value = {0, 15000000LL} };
    assert(rbt_posix_timerfd_settime(&ctx, tfd, 0, &ts, NULL) == 0);
    assert(rbt_posix_poll(&ctx, pfds, 4, 50) == 1);
    assert(pfds[2].revents == RBT_POLLIN);
    uint64_t ticks = 0;
    assert(rbt_posix_read(&ctx, tfd, &ticks, 8) == 8 && ticks == 1);

    /* epoll ADD / MOD / DEL / IN / OUT / HUP / ERR */
    int ep = rbt_posix_epoll_create1(&ctx, RBT_EPOLL_CLOEXEC);
    assert(ep >= 0);
    rbt_epoll_event_t ev;
    memset(&ev, 0, sizeof(ev));

    ev.events = RBT_EPOLLIN;
    ev.data.u64 = 100;
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_ADD, pf[0], &ev) == 0);
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_ADD, pf[0], &ev) == -1 && errno == EEXIST);
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_ADD, ep, &ev) == -1 && errno == EINVAL);

    ev.events = RBT_EPOLLIN;
    ev.data.u64 = 200;
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_ADD, efd, &ev) == 0);

    ev.events = RBT_EPOLLIN;
    ev.data.u64 = 300;
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_ADD, sfd, &ev) == 0);

    ev.events = RBT_EPOLLOUT;
    ev.data.u64 = 400;
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_ADD, rfile, &ev) == 0);

    rbt_epoll_event_t out_evs[8];
    int n = rbt_posix_epoll_wait(&ctx, ep, out_evs, 8, 0);
    assert(n == 1 && out_evs[0].data.u64 == 400 && (out_evs[0].events & RBT_EPOLLOUT));

    /* MOD rfile out of interest by deleting it, then trigger pipe IN, efd IN, sock ERR. */
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_DEL, rfile, NULL) == 0);
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_DEL, rfile, NULL) == -1 && errno == ENOENT);

    assert(rbt_posix_write(&ctx, pf[1], "hi", 2) == 2);
    uint64_t one = 1;
    assert(rbt_posix_write(&ctx, efd, &one, 8) == 8);
    sock.ready_events = RBT_POLLERR;

    n = rbt_posix_epoll_wait(&ctx, ep, out_evs, 8, 0);
    assert(n == 3);
    uint32_t seen_mask = 0;
    for (int i = 0; i < n; i++) {
        if (out_evs[i].data.u64 == 100 && (out_evs[i].events & RBT_EPOLLIN)) seen_mask |= 1U;
        if (out_evs[i].data.u64 == 200 && (out_evs[i].events & RBT_EPOLLIN)) seen_mask |= 2U;
        if (out_evs[i].data.u64 == 300 && (out_evs[i].events & RBT_EPOLLERR)) seen_mask |= 4U;
    }
    assert(seen_mask == 7U);

    /* Close pipe writer -> EPOLLHUP appears alongside EPOLLIN on pipe reader. */
    assert(rbt_posix_close(&ctx, pf[1]) == 0);
    n = rbt_posix_epoll_wait(&ctx, ep, out_evs, 8, 0);
    bool got_hup = false;
    for (int i = 0; i < n; i++) {
        if (out_evs[i].data.u64 == 100 &&
            (out_evs[i].events & (RBT_EPOLLIN | RBT_EPOLLHUP)) == (RBT_EPOLLIN | RBT_EPOLLHUP)) {
            got_hup = true;
        }
    }
    assert(got_hup);

    /* MOD eventfd to EPOLLET: fires once until readiness transitions. */
    ev.events = RBT_EPOLLIN | RBT_EPOLLET;
    ev.data.u64 = 200;
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_MOD, efd, &ev) == 0);
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_DEL, pf[0], NULL) == 0);
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_DEL, sfd, NULL) == 0);
    assert(rbt_posix_epoll_wait(&ctx, ep, out_evs, 8, 0) == 1);
    assert(rbt_posix_epoll_wait(&ctx, ep, out_evs, 8, 0) == 0);

    rbt_posix_destroy(&ctx);
    assert(sock.closed == 1);
}

/* Reproduce a descriptor becoming ready after its slot was sampled but
 * before the final descriptor has returned from its readiness callback. */
typedef struct scan_change {
    rbt_posix_ctx_t *ctx;
    int event;
    bool pending;
} scan_change_t;

static int16_t signal_during_scan(void *user, int64_t handle, int16_t events) {
    (void)handle;
    (void)events;
    scan_change_t *change = user;
    if (change->pending) {
        uint64_t one = 1;
        change->pending = false;
        assert(rbt_posix_write(change->ctx, change->event, &one, sizeof(one)) == 8);
    }
    return 0;
}

static void test_readiness_during_scan(void) {
    rbt_posix_ctx_t ctx;
    scan_change_t change = { &ctx, -1, true };
    mock_clock_t clk = { 0, 0 };
    const rbt_socket_ops_t ops = { .poll = signal_during_scan };
    rbt_posix_cfg_t cfg = {
        .socket_ops = &ops, .socket_user = &change,
        .clock_now_ns = mock_clock_now, .clock_user = &clk,
        .sleep_ns = mock_clock_sleep, .sleep_user = &clk,
    };
    assert(rbt_posix_init(&ctx, &cfg) == 0);
    change.event = rbt_posix_eventfd(&ctx, 0, RBT_EFD_NONBLOCK);
    int sock = rbt_posix_register_socket(&ctx, 42, RBT_O_NONBLOCK, 0);
    assert(change.event >= 0 && sock >= 0);
    rbt_pollfd_t fds[] = { { change.event, RBT_POLLIN, 0 }, { sock, RBT_POLLIN, 0 } };
    assert(rbt_posix_poll(&ctx, fds, 2, 100) == 1);
    assert(fds[0].revents == RBT_POLLIN && clk.now_ns == 0);
    uint64_t count;
    assert(rbt_posix_read(&ctx, change.event, &count, sizeof(count)) == 8 && count == 1);
    int ep = rbt_posix_epoll_create1(&ctx, 0);
    rbt_epoll_event_t ev = { .events = RBT_EPOLLIN, .data.fd = change.event };
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_ADD, change.event, &ev) == 0);
    ev.data.fd = sock;
    assert(rbt_posix_epoll_ctl(&ctx, ep, RBT_EPOLL_CTL_ADD, sock, &ev) == 0);
    change.pending = true;
    assert(rbt_posix_epoll_wait(&ctx, ep, &ev, 1, 100) == 1);
    assert(ev.data.fd == change.event && ev.events == RBT_EPOLLIN && clk.now_ns == 0);
    rbt_posix_destroy(&ctx);
}

static void test_spawn_vfork_and_no_fork(void) {
    mock_spawn_rec_t rec;
    memset(&rec, 0, sizeof(rec));
    rec.next_pid = 77;

    rbt_posix_cfg_t cfg = {
        .spawn      = mock_spawn_cb,
        .spawn_user = &rec,
    };
    rbt_posix_ctx_t ctx;
    assert(rbt_posix_init(&ctx, &cfg) == 0);
    assert(rbt_vfs_mount_tmpfs(&ctx, "/tmp", 2048) == 0);
    assert(rbt_vfs_mount_virtfile(&ctx, "/bin/app", "ELF", 3) == 0);

    /* Strictly NO fork() CoW */
    assert(rbt_posix_fork(&ctx) == -1 && errno == ENOSYS);
    assert(rbt_posix_errno(&ctx) == ENOSYS);

    /* Attach stdio 0, 1, 2 */
    assert(rbt_posix_attach_stdio(&ctx, 0, RBT_O_RDONLY) == 0);
    assert(rbt_posix_attach_stdio(&ctx, 1, RBT_O_WRONLY) == 1);
    assert(rbt_posix_attach_stdio(&ctx, 2, RBT_O_WRONLY) == 2);

    /* Create one CLOEXEC pipe and one inherited pipe. */
    int secret_fd = rbt_posix_open(&ctx, "/tmp/secret", RBT_O_RDWR | RBT_O_CREAT | RBT_O_CLOEXEC, 0600);
    int keep_fd = rbt_posix_open(&ctx, "/tmp/keep", RBT_O_RDWR | RBT_O_CREAT, 0644);
    assert(secret_fd >= 0 && keep_fd >= 0);

    rbt_posix_spawn_file_actions_t fa;
    assert(rbt_posix_spawn_file_actions_init(&fa) == 0);
    assert(rbt_posix_spawn_file_actions_addclose(&fa, 2) == 0);
    assert(rbt_posix_spawn_file_actions_adddup2(&fa, keep_fd, 1) == 0);
    assert(rbt_posix_spawn_file_actions_addopen(&fa, 5, "/tmp/child.log",
                                                RBT_O_WRONLY | RBT_O_CREAT, 0644) == 0);

    rbt_posix_spawnattr_t attr;
    assert(rbt_posix_spawnattr_init(&attr) == 0);
    assert(rbt_posix_spawnattr_setcwd(&attr, "/tmp") == 0);
    assert(rbt_posix_spawnattr_addcap(&attr, RBT_MNT_TMPFS, "/tmp", 99, false) == 0);

    const char *argv[] = { "/bin/app", "--flag", NULL };
    const char *envp[] = { "A=1", NULL };
    int32_t pid = 0;

    assert(rbt_posix_posix_spawn(&ctx, &pid, "/bin/app", &fa, &attr, argv, envp) == 0);
    assert(pid == 77);
    assert(rec.called == 1);
    assert(rec.is_vfork_exec == false);
    assert(rec.clone_address_space == false);
    assert(strcmp(rec.path, "/bin/app") == 0);
    assert(strcmp(rec.cwd, "/tmp") == 0);
    assert(rec.argc == 2 && rec.envc == 1);
    assert(rec.cap_count == 1 && rec.caps[0].cap_handle == 99);

    /* Verify CLOEXEC secret_fd filtered out, fd 2 closed, fd 1 dup2'd, fd 5 opened. */
    bool has_0 = false, has_1_dup = false, has_2 = false, has_secret = false, has_5 = false;
    for (size_t i = 0; i < rec.fd_count; i++) {
        int cfd = rec.fds[i].child_fd;
        if (cfd == 0) has_0 = true;
        if (cfd == 1 && rec.fds[i].source_fd == keep_fd) has_1_dup = true;
        if (cfd == 2) has_2 = true;
        if (cfd == secret_fd) has_secret = true;
        if (cfd == 5 && rec.fds[i].from_action_open &&
            strcmp(rec.fds[i].path, "/tmp/child.log") == 0) has_5 = true;
    }
    assert(has_0 && has_1_dup && !has_2 && !has_secret && has_5);

    /* vfork_exec builds the exact same capability-scoped plan with is_vfork_exec=true. */
    assert(rbt_posix_vfork_exec(&ctx, &pid, "/bin/app", &fa, &attr, argv, envp) == 0);
    assert(pid == 78);
    assert(rec.called == 2);
    assert(rec.is_vfork_exec == true);
    assert(rec.clone_address_space == false);

    /* Spawn file_actions addopen targeting RO virtfile for write fails with EROFS. */
    rbt_posix_spawn_file_actions_t bad_fa;
    assert(rbt_posix_spawn_file_actions_init(&bad_fa) == 0);
    assert(rbt_posix_spawn_file_actions_addopen(&bad_fa, 6, "/bin/app", RBT_O_WRONLY, 0) == 0);
    assert(rbt_posix_posix_spawn(&ctx, &pid, "/bin/app", &bad_fa, &attr, argv, envp) == -1 &&
           errno == EROFS);

    rbt_posix_spawn_file_actions_destroy(&bad_fa);
    rbt_posix_spawn_file_actions_destroy(&fa);
    rbt_posix_spawnattr_destroy(&attr);
    rbt_posix_destroy(&ctx);
}

int main(void) {
    RUN_TEST(test_mounts_longest_prefix_and_ro);
    RUN_TEST(test_tmpfs_quota_dirs_and_rename);
    RUN_TEST(test_fd_table_dup_fcntl_pread_pwrite_append);
    RUN_TEST(test_pipe_semantics);
    RUN_TEST(test_eventfd_and_timerfd);
    RUN_TEST(test_poll_and_epoll);
    RUN_TEST(test_readiness_during_scan);
    RUN_TEST(test_spawn_vfork_and_no_fork);
    printf("All %d tests passed.\n", g_passed);
    return 0;
}
