/* Capability-scoped POSIX runtime layer for ring-3 processes on rbt-os.
 *
 * Phase 1 design constraints:
 *   - Strictly NO fork() / CoW cloning: rbt_posix_fork() always returns -1
 *     with errno = ENOSYS. Use rbt_posix_posix_spawn() or
 *     rbt_posix_vfork_exec() to build explicit capability-scoped spawn plans.
 *   - Zero Linux syscalls and zero ambient host paths inside the core engine.
 *   - Zero global mutable state: every entry point takes an explicit
 *     rbt_posix_ctx_t *.
 *   - Clean C11 with explicit capability callbacks for Packages/1 (RO),
 *     VfsScope (RW/RO), stdio, sockets, monotonic clock, and spawn backend.
 */
#ifndef RBT_POSIX_H
#define RBT_POSIX_H

#include <errno.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Ensure POSIX errno codes exist even on minimal freestanding headers. */
#ifndef EPERM
#define EPERM        1
#endif
#ifndef ENOENT
#define ENOENT       2
#endif
#ifndef EIO
#define EIO          5
#endif
#ifndef EBADF
#define EBADF        9
#endif
#ifndef EAGAIN
#define EAGAIN       11
#endif
#ifndef ENOMEM
#define ENOMEM       12
#endif
#ifndef EACCES
#define EACCES       13
#endif
#ifndef EEXIST
#define EEXIST       17
#endif
#ifndef EXDEV
#define EXDEV        18
#endif
#ifndef ENOTDIR
#define ENOTDIR      20
#endif
#ifndef EISDIR
#define EISDIR       21
#endif
#ifndef EINVAL
#define EINVAL       22
#endif
#ifndef EMFILE
#define EMFILE       24
#endif
#ifndef ENOSPC
#define ENOSPC       28
#endif
#ifndef EFBIG
#define EFBIG        27
#endif
#ifndef ESPIPE
#define ESPIPE       29
#endif
#ifndef EROFS
#define EROFS        30
#endif
#ifndef EPIPE
#define EPIPE        32
#endif
#ifndef ENAMETOOLONG
#define ENAMETOOLONG 36
#endif
#ifndef ENOSYS
#define ENOSYS       38
#endif
#ifndef ENOTEMPTY
#define ENOTEMPTY    39
#endif
#ifndef EBUSY
#define EBUSY        16
#endif

/* Limits */
#define RBT_POSIX_PATH_MAX        512U
#define RBT_POSIX_NAME_MAX        128U
#define RBT_POSIX_MAX_MOUNTS      32U
#define RBT_POSIX_MAX_FDS         256U
#define RBT_POSIX_PIPE_BUF_SIZE   4096U
#define RBT_POSIX_MAX_SPAWN_CAPS  32U
#define RBT_POSIX_MAX_SPAWN_FDS   256U
#define RBT_POSIX_MAX_EPOLL_EV    128U

/* Special dirfd for openat() */
#define RBT_AT_FDCWD              (-100)

/* Open flags */
#define RBT_O_RDONLY              0x00000000U
#define RBT_O_WRONLY              0x00000001U
#define RBT_O_RDWR                0x00000002U
#define RBT_O_ACCMODE             0x00000003U
#define RBT_O_CREAT               0x00000040U
#define RBT_O_EXCL                0x00000080U
#define RBT_O_TRUNC               0x00000200U
#define RBT_O_APPEND              0x00000400U
#define RBT_O_NONBLOCK            0x00000800U
#define RBT_O_DIRECTORY           0x00010000U
#define RBT_O_CLOEXEC             0x00080000U

/* lseek whence */
#define RBT_SEEK_SET              0
#define RBT_SEEK_CUR              1
#define RBT_SEEK_END              2

/* fcntl commands and flags */
#define RBT_F_DUPFD               0
#define RBT_F_GETFD               1
#define RBT_F_SETFD               2
#define RBT_F_GETFL               3
#define RBT_F_SETFL               4
#define RBT_F_DUPFD_CLOEXEC       1030
#define RBT_FD_CLOEXEC            1U

/* eventfd flags */
#define RBT_EFD_SEMAPHORE         0x00000001U
#define RBT_EFD_CLOEXEC           RBT_O_CLOEXEC
#define RBT_EFD_NONBLOCK          RBT_O_NONBLOCK

/* timerfd clock IDs and flags */
#define RBT_CLOCK_MONOTONIC       1
#define RBT_TFD_CLOEXEC           RBT_O_CLOEXEC
#define RBT_TFD_NONBLOCK          RBT_O_NONBLOCK
#define RBT_TFD_TIMER_ABSTIME     0x00000001U

/* Stat file type and permission bits */
#define RBT_S_IFMT                0170000U
#define RBT_S_IFIFO               0010000U
#define RBT_S_IFCHR               0020000U
#define RBT_S_IFDIR               0040000U
#define RBT_S_IFREG               0100000U
#define RBT_S_IFSOCK              0140000U

/* poll() events */
#define RBT_POLLIN                0x0001
#define RBT_POLLPRI               0x0002
#define RBT_POLLOUT               0x0004
#define RBT_POLLERR               0x0008
#define RBT_POLLHUP               0x0010
#define RBT_POLLNVAL              0x0020
#define RBT_POLLRDHUP             0x2000

/* epoll constants */
#define RBT_EPOLL_CLOEXEC         RBT_O_CLOEXEC
#define RBT_EPOLL_CTL_ADD         1
#define RBT_EPOLL_CTL_DEL         2
#define RBT_EPOLL_CTL_MOD         3
#define RBT_EPOLLIN               0x00000001U
#define RBT_EPOLLOUT              0x00000004U
#define RBT_EPOLLERR              0x00000008U
#define RBT_EPOLLHUP              0x00000010U
#define RBT_EPOLLRDHUP            0x00002000U
#define RBT_EPOLLONESHOT          (1U << 30)
#define RBT_EPOLLET               (1U << 31)

/* File descriptor kinds */
typedef enum rbt_fd_kind {
    RBT_FD_NONE = 0,
    RBT_FD_STDIO,
    RBT_FD_VFS,
    RBT_FD_PKG,
    RBT_FD_TMPFS,
    RBT_FD_VIRTFILE,
    RBT_FD_PIPE_R,
    RBT_FD_PIPE_W,
    RBT_FD_EVENTFD,
    RBT_FD_TIMERFD,
    RBT_FD_SOCKET,
    RBT_FD_EPOLL,
    RBT_FD_RING_PIPE
} rbt_fd_kind_t;

/* Virtual filesystem mount kinds */
typedef enum rbt_mount_kind {
    RBT_MNT_NONE = 0,
    RBT_MNT_PKG,
    RBT_MNT_VFS,
    RBT_MNT_TMPFS,
    RBT_MNT_VIRTFILE
} rbt_mount_kind_t;

/* Portable stat structure */
typedef struct rbt_stat {
    uint64_t st_ino;
    uint32_t st_mode;
    uint32_t st_nlink;
    uint32_t st_uid;
    uint32_t st_gid;
    int64_t  st_size;
    uint64_t st_mtime_ns;
} rbt_stat_t;

/* Directory entry returned by list operations */
typedef struct rbt_dirent {
    uint32_t is_dir;
    uint32_t name_len;
    int64_t  size;
    char     name[RBT_POSIX_NAME_MAX];
} rbt_dirent_t;

/* Timespec / itimerspec for timerfd */
typedef struct rbt_timespec {
    int64_t tv_sec;
    int64_t tv_nsec;
} rbt_timespec_t;

typedef struct rbt_itimerspec {
    rbt_timespec_t it_interval;
    rbt_timespec_t it_value;
} rbt_itimerspec_t;

/* poll() descriptor */
typedef struct rbt_pollfd {
    int     fd;
    int16_t events;
    int16_t revents;
} rbt_pollfd_t;

/* epoll event data */
typedef union rbt_epoll_data {
    void    *ptr;
    int      fd;
    uint32_t u32;
    uint64_t u64;
} rbt_epoll_data_t;

typedef struct rbt_epoll_event {
    uint32_t         events;
    rbt_epoll_data_t data;
} rbt_epoll_event_t;

/* --------------------------------------------------------------------------
 * Injected capability callback interfaces (return 0 or >= 0 on success,
 * negative -errno on failure unless noted).
 * -------------------------------------------------------------------------- */

typedef struct rbt_pkg_ops {
    int     (*open)(void *user, uint64_t pkg_cap, const char *rel_path,
                    int64_t *out_handle, uint64_t *out_size, uint32_t *out_is_dir);
    int64_t (*read)(void *user, uint64_t pkg_cap, int64_t handle,
                    uint64_t offset, void *dst, size_t len);
    int     (*close)(void *user, uint64_t pkg_cap, int64_t handle);
    int     (*stat)(void *user, uint64_t pkg_cap, const char *rel_path,
                    rbt_stat_t *out_stat);
    int64_t (*list)(void *user, uint64_t pkg_cap, const char *rel_path,
                    rbt_dirent_t *out_entries, size_t max_entries, uint64_t *out_total);
} rbt_pkg_ops_t;

typedef struct rbt_vfs_ops {
    int     (*open)(void *user, uint64_t vfs_cap, const char *rel_path,
                    uint32_t open_flags, uint32_t mode, int64_t *out_handle, uint32_t *out_is_dir);
    int64_t (*read)(void *user, uint64_t vfs_cap, int64_t handle,
                    uint64_t offset, void *dst, size_t len);
    int64_t (*write)(void *user, uint64_t vfs_cap, int64_t handle,
                     uint64_t offset, const void *src, size_t len);
    int     (*stat)(void *user, uint64_t vfs_cap, const char *rel_path,
                    rbt_stat_t *out_stat);
    int     (*fstat)(void *user, uint64_t vfs_cap, int64_t handle,
                     rbt_stat_t *out_stat);
    int     (*truncate)(void *user, uint64_t vfs_cap, int64_t handle,
                        uint64_t new_size);
    int     (*close)(void *user, uint64_t vfs_cap, int64_t handle);
    int     (*unlink)(void *user, uint64_t vfs_cap, const char *rel_path);
    int     (*mkdir)(void *user, uint64_t vfs_cap, const char *rel_path, uint32_t mode);
    int     (*rename)(void *user, uint64_t vfs_cap, const char *old_rel_path,
                      const char *new_rel_path);
    int64_t (*list)(void *user, uint64_t vfs_cap, const char *rel_path,
                    rbt_dirent_t *out_entries, size_t max_entries, uint64_t *out_total);
    int     (*fsync)(void *user, uint64_t vfs_cap, int64_t handle);
} rbt_vfs_ops_t;

typedef struct rbt_stdio_ops {
    int64_t (*read)(void *user, int fd_slot, void *dst, size_t len);
    int64_t (*write)(void *user, int fd_slot, const void *src, size_t len);
    int16_t (*poll)(void *user, int fd_slot, int16_t requested_events);
    int     (*close)(void *user, int fd_slot);
} rbt_stdio_ops_t;

typedef struct rbt_socket_ops {
    int64_t (*read)(void *user, int64_t sock_handle, void *dst, size_t len, bool nonblock);
    int64_t (*write)(void *user, int64_t sock_handle, const void *src, size_t len, bool nonblock);
    int16_t (*poll)(void *user, int64_t sock_handle, int16_t requested_events);
    int     (*close)(void *user, int64_t sock_handle);
} rbt_socket_ops_t;

/* Zero-syscall Ring-3 <-> Ring-3 rbt_ring + shared bulk-memory pipe ops.
 * Implementations route through rbt_pal_ring_* (0x10B0 doorbell ONLY when parked).
 */
#define RBT_RING_PIPE_TAG_INLINE  0x52425449U /* "RBTI" */
#define RBT_RING_PIPE_TAG_BULK    0x52425450U /* "RBTP" */
#define RBT_RING_PIPE_INLINE_MAX  4080U

typedef struct rbt_ring_pipe_bulk_desc {
    uint32_t offset;
    uint32_t length;
    uint32_t seq;
    uint32_t flags;
} rbt_ring_pipe_bulk_desc_t;

typedef struct rbt_ring_pipe_ops {
    int64_t (*send)(void *user, uint32_t tag, const void *buf, size_t len);
    int64_t (*recv)(void *user, uint32_t *out_tag, void *buf, size_t cap);
    int64_t (*poll)(void *user, uint32_t ev_mask, uint64_t timeout_ns);
    int     (*close)(void *user);
} rbt_ring_pipe_ops_t;

typedef int (*rbt_clock_now_ns_fn)(void *user, uint64_t *out_ns);
typedef void (*rbt_sleep_ns_fn)(void *user, uint64_t duration_ns);

/* --------------------------------------------------------------------------
 * Spawn file actions, attributes, and explicit capability-scoped spawn plan.
 * -------------------------------------------------------------------------- */

typedef enum rbt_spawn_fa_kind {
    RBT_SPAWN_FA_OPEN = 1,
    RBT_SPAWN_FA_CLOSE,
    RBT_SPAWN_FA_DUP2
} rbt_spawn_fa_kind_t;

typedef struct rbt_spawn_fa {
    rbt_spawn_fa_kind_t kind;
    int                 fd;
    int                 newfd;
    uint32_t            oflag;
    uint32_t            mode;
    char                path[RBT_POSIX_PATH_MAX];
} rbt_spawn_fa_t;

typedef struct rbt_posix_spawn_file_actions {
    rbt_spawn_fa_t *items;
    size_t          count;
    size_t          capacity;
} rbt_posix_spawn_file_actions_t;

typedef struct rbt_spawn_cap_grant {
    rbt_mount_kind_t kind;
    uint64_t         cap_handle;
    bool             read_only;
    char             mount_path[RBT_POSIX_PATH_MAX];
} rbt_spawn_cap_grant_t;

#define RBT_SPAWN_ATTR_SET_CWD         (1U << 0)
#define RBT_SPAWN_ATTR_EXPLICIT_CAPS   (1U << 1)

typedef struct rbt_posix_spawnattr {
    uint32_t              flags;
    char                  cwd[RBT_POSIX_PATH_MAX];
    rbt_spawn_cap_grant_t caps[RBT_POSIX_MAX_SPAWN_CAPS];
    size_t                cap_count;
} rbt_posix_spawnattr_t;

typedef struct rbt_spawn_fd_desc {
    int           child_fd;
    int           source_fd;       /* -1 if created by file_actions addopen */
    rbt_fd_kind_t kind;
    uint32_t      status_flags;    /* O_CLOEXEC stripped after filtering */
    uint64_t      cap_handle;
    int64_t       backing_handle;
    bool          from_action_open;
    uint32_t      open_flags;
    uint32_t      open_mode;
    char          path[RBT_POSIX_PATH_MAX];
} rbt_spawn_fd_desc_t;

typedef struct rbt_spawn_plan {
    char                  path[RBT_POSIX_PATH_MAX];
    char                  cwd[RBT_POSIX_PATH_MAX];
    const char *const    *argv;
    size_t                argc;
    const char *const    *envp;
    size_t                envc;
    bool                  is_vfork_exec;
    bool                  clone_address_space; /* Always false (no CoW fork) */
    rbt_spawn_fd_desc_t   fds[RBT_POSIX_MAX_SPAWN_FDS];
    size_t                fd_count;
    rbt_spawn_cap_grant_t caps[RBT_POSIX_MAX_SPAWN_CAPS];
    size_t                cap_count;
} rbt_spawn_plan_t;

typedef int (*rbt_spawn_fn)(void *user, const rbt_spawn_plan_t *plan, int32_t *out_pid);

/* --------------------------------------------------------------------------
 * Per-process virtual FS namespace and FD table (opaque internals).
 * -------------------------------------------------------------------------- */

typedef struct rbt_tmpfs rbt_tmpfs_t;
typedef struct rbt_ofd   rbt_ofd_t;

typedef struct rbt_mount {
    bool             active;
    rbt_mount_kind_t kind;
    bool             read_only;
    char             path[RBT_POSIX_PATH_MAX];
    size_t           path_len;
    uint64_t         cap_handle;
    void            *ops_user;
    union {
        rbt_pkg_ops_t pkg;
        rbt_vfs_ops_t vfs;
        struct {
            rbt_tmpfs_t *fs;
        } tmpfs;
        struct {
            uint8_t *data;
            size_t   len;
        } virtfile;
    } u;
} rbt_mount_t;

typedef struct rbt_vfs_ns {
    rbt_mount_t mounts[RBT_POSIX_MAX_MOUNTS];
    size_t      mount_count;
    char        cwd[RBT_POSIX_PATH_MAX];
} rbt_vfs_ns_t;

typedef struct rbt_fd_slot {
    rbt_ofd_t *ofd;
    uint32_t   fd_flags; /* RBT_FD_CLOEXEC */
} rbt_fd_slot_t;

typedef struct rbt_fd_table {
    rbt_fd_slot_t slots[RBT_POSIX_MAX_FDS];
    uint64_t      next_ofd_id;
} rbt_fd_table_t;

typedef struct rbt_posix_cfg {
    const rbt_stdio_ops_t  *stdio_ops;
    void                   *stdio_user;
    const rbt_socket_ops_t *socket_ops;
    void                   *socket_user;
    rbt_clock_now_ns_fn     clock_now_ns;
    void                   *clock_user;
    rbt_sleep_ns_fn         sleep_ns;
    void                   *sleep_user;
    rbt_spawn_fn            spawn;
    void                   *spawn_user;
} rbt_posix_cfg_t;

typedef struct rbt_posix_ctx {
    rbt_vfs_ns_t    ns;
    rbt_fd_table_t  fds;
    rbt_posix_cfg_t cfg;
    int             last_errno;
    bool            initialized;
    uint32_t        io_generation;
    uint32_t        io_waiters;
    struct rbt_host_wait *host_wait;
} rbt_posix_ctx_t;

/* --------------------------------------------------------------------------
 * Context lifecycle & diagnostics
 * -------------------------------------------------------------------------- */

int  rbt_posix_init(rbt_posix_ctx_t *ctx, const rbt_posix_cfg_t *cfg);
void rbt_posix_destroy(rbt_posix_ctx_t *ctx);
int  rbt_posix_errno(const rbt_posix_ctx_t *ctx);

/* Attach an explicit stdio slot (typically 0=stdin, 1=stdout, 2=stderr). */
int  rbt_posix_attach_stdio(rbt_posix_ctx_t *ctx, int fd, uint32_t accmode);

/* Register an external socket handle into the FD table. Returns fd or -1. */
int  rbt_posix_register_socket(rbt_posix_ctx_t *ctx, int64_t sock_handle,
                               uint32_t status_flags, uint32_t fd_flags);

/* Query the backing handle of a socket FD. Returns 0 on success or positive errno. */
int  rbt_posix_socket_handle(const rbt_posix_ctx_t *ctx, int fd, int64_t *out_handle);

/* --------------------------------------------------------------------------
 * Virtual FS namespace mounting & path resolution
 * -------------------------------------------------------------------------- */

int rbt_vfs_mount_pkg(rbt_posix_ctx_t *ctx, const char *mount_path,
                      uint64_t pkg_cap, const rbt_pkg_ops_t *ops, void *user);
int rbt_vfs_mount_vfs(rbt_posix_ctx_t *ctx, const char *mount_path,
                      uint64_t vfs_cap, bool read_only,
                      const rbt_vfs_ops_t *ops, void *user);
int rbt_vfs_mount_tmpfs(rbt_posix_ctx_t *ctx, const char *mount_path,
                        size_t quota_bytes);
int rbt_vfs_mount_virtfile(rbt_posix_ctx_t *ctx, const char *file_path,
                           const void *data, size_t len);
int rbt_vfs_tmpfs_usage(const rbt_posix_ctx_t *ctx, const char *mount_path,
                        size_t *out_used, size_t *out_quota);

/* Normalize and resolve a path against cwd or dirfd, enforcing strict
 * containment (rejects NUL, control chars, .. escapes).
 */
int rbt_vfs_resolve_path(const rbt_posix_ctx_t *ctx, int dirfd, const char *path,
                         char *out_abs, size_t out_abs_sz,
                         const rbt_mount_t **out_mount,
                         char *out_rel, size_t out_rel_sz);

int         rbt_posix_chdir(rbt_posix_ctx_t *ctx, const char *path);
const char *rbt_posix_getcwd(const rbt_posix_ctx_t *ctx, char *buf, size_t size);

/* --------------------------------------------------------------------------
 * File, directory, and FD operations
 * -------------------------------------------------------------------------- */

int     rbt_posix_open(rbt_posix_ctx_t *ctx, const char *path, uint32_t flags, uint32_t mode);
int     rbt_posix_openat(rbt_posix_ctx_t *ctx, int dirfd, const char *path,
                         uint32_t flags, uint32_t mode);
int64_t rbt_posix_read(rbt_posix_ctx_t *ctx, int fd, void *buf, size_t count);
int64_t rbt_posix_write(rbt_posix_ctx_t *ctx, int fd, const void *buf, size_t count);
int64_t rbt_posix_pread(rbt_posix_ctx_t *ctx, int fd, void *buf, size_t count, int64_t offset);
int64_t rbt_posix_pwrite(rbt_posix_ctx_t *ctx, int fd, const void *buf, size_t count, int64_t offset);
int64_t rbt_posix_lseek(rbt_posix_ctx_t *ctx, int fd, int64_t offset, int whence);
int     rbt_posix_fstat(rbt_posix_ctx_t *ctx, int fd, rbt_stat_t *out_stat);
int     rbt_posix_stat(rbt_posix_ctx_t *ctx, const char *path, rbt_stat_t *out_stat);
int     rbt_posix_unlink(rbt_posix_ctx_t *ctx, const char *path);
int     rbt_posix_mkdir(rbt_posix_ctx_t *ctx, const char *path, uint32_t mode);
int     rbt_posix_rmdir(rbt_posix_ctx_t *ctx, const char *path);
int     rbt_posix_rename(rbt_posix_ctx_t *ctx, const char *oldpath, const char *newpath);
int     rbt_posix_ftruncate(rbt_posix_ctx_t *ctx, int fd, int64_t length);
int     rbt_posix_fsync(rbt_posix_ctx_t *ctx, int fd);
int64_t rbt_posix_list(rbt_posix_ctx_t *ctx, const char *path,
                       rbt_dirent_t *out_entries, size_t max_entries, uint64_t *out_total);
int     rbt_posix_close(rbt_posix_ctx_t *ctx, int fd);
int     rbt_posix_dup(rbt_posix_ctx_t *ctx, int oldfd);
int     rbt_posix_dup2(rbt_posix_ctx_t *ctx, int oldfd, int newfd);
int     rbt_posix_fcntl(rbt_posix_ctx_t *ctx, int fd, int cmd, uint64_t arg);

/* Inspect the FD kind (useful for tests/diagnostics). */
rbt_fd_kind_t rbt_posix_fd_kind(const rbt_posix_ctx_t *ctx, int fd);

/* Pipes, eventfd, timerfd */
int rbt_posix_pipe(rbt_posix_ctx_t *ctx, int fds[2]);
int rbt_posix_pipe2(rbt_posix_ctx_t *ctx, int fds[2], uint32_t flags);
/* Attach a Ring-3 <-> Ring-3 rbt_ring + optional pinned shared bulk memory slice
 * (Rbt.Pipe / Shm/1 pages) as a zero-syscall POSIX FD supporting read/write/poll/close
 * and zero-copy bulk slice transfers. */
int rbt_posix_attach_ring_pipe(rbt_posix_ctx_t *ctx,
                               const rbt_ring_pipe_ops_t *ops,
                               void *ops_user,
                               void *bulk_base,
                               size_t bulk_bytes,
                               int64_t shm_handle,
                               uint32_t status_flags,
                               uint32_t fd_flags);
void   *rbt_posix_ring_pipe_alloc_tx(rbt_posix_ctx_t *ctx, int fd, size_t len, uint32_t *out_offset);
int64_t rbt_posix_ring_pipe_commit_tx(rbt_posix_ctx_t *ctx, int fd, uint32_t offset, uint32_t len, uint32_t flags);
int64_t rbt_posix_ring_pipe_recv_zc(rbt_posix_ctx_t *ctx, int fd, const void **out_ptr, uint32_t *out_len, uint32_t *out_flags);
int     rbt_posix_fd_shm_region(const rbt_posix_ctx_t *ctx, int fd,
                                void **out_base, size_t *out_bytes, int64_t *out_shm_handle);
int rbt_posix_eventfd(rbt_posix_ctx_t *ctx, uint32_t initval, uint32_t flags);
int rbt_posix_timerfd_create(rbt_posix_ctx_t *ctx, int clockid, uint32_t flags);
int rbt_posix_timerfd_settime(rbt_posix_ctx_t *ctx, int fd, uint32_t flags,
                              const rbt_itimerspec_t *new_value,
                              rbt_itimerspec_t *old_value);
int rbt_posix_timerfd_gettime(rbt_posix_ctx_t *ctx, int fd,
                              rbt_itimerspec_t *curr_value);

/* Readiness multiplexing */
int rbt_posix_poll(rbt_posix_ctx_t *ctx, rbt_pollfd_t *fds, size_t nfds, int timeout_ms);
int rbt_posix_epoll_create1(rbt_posix_ctx_t *ctx, uint32_t flags);
int rbt_posix_epoll_ctl(rbt_posix_ctx_t *ctx, int epfd, int op, int fd,
                        const rbt_epoll_event_t *event);
int rbt_posix_epoll_wait(rbt_posix_ctx_t *ctx, int epfd,
                         rbt_epoll_event_t *events, int maxevents, int timeout_ms);

/* --------------------------------------------------------------------------
 * Process creation (strictly NO fork() CoW)
 * -------------------------------------------------------------------------- */

int rbt_posix_fork(rbt_posix_ctx_t *ctx); /* Always -1 with errno = ENOSYS */

int rbt_posix_spawn_file_actions_init(rbt_posix_spawn_file_actions_t *fa);
int rbt_posix_spawn_file_actions_destroy(rbt_posix_spawn_file_actions_t *fa);
int rbt_posix_spawn_file_actions_addopen(rbt_posix_spawn_file_actions_t *fa,
                                         int fd, const char *path,
                                         uint32_t oflag, uint32_t mode);
int rbt_posix_spawn_file_actions_addclose(rbt_posix_spawn_file_actions_t *fa, int fd);
int rbt_posix_spawn_file_actions_adddup2(rbt_posix_spawn_file_actions_t *fa,
                                         int fd, int newfd);

int rbt_posix_spawnattr_init(rbt_posix_spawnattr_t *attr);
int rbt_posix_spawnattr_destroy(rbt_posix_spawnattr_t *attr);
int rbt_posix_spawnattr_setcwd(rbt_posix_spawnattr_t *attr, const char *cwd);
int rbt_posix_spawnattr_addcap(rbt_posix_spawnattr_t *attr,
                               rbt_mount_kind_t kind, const char *mount_path,
                               uint64_t cap_handle, bool read_only);

int rbt_posix_posix_spawn(rbt_posix_ctx_t *ctx, int32_t *out_pid,
                          const char *path,
                          const rbt_posix_spawn_file_actions_t *file_actions,
                          const rbt_posix_spawnattr_t *attrp,
                          const char *const argv[],
                          const char *const envp[]);

int rbt_posix_vfork_exec(rbt_posix_ctx_t *ctx, int32_t *out_pid,
                         const char *path,
                         const rbt_posix_spawn_file_actions_t *file_actions,
                         const rbt_posix_spawnattr_t *attrp,
                         const char *const argv[],
                         const char *const envp[]);

#ifdef __cplusplus
}
#endif

#endif /* RBT_POSIX_H */
