/* Phase 2 PAL adapter and pthread primitives for user/libc/.
 *
 * Bridges user/libc/rbt_posix.{h,c} to the freestanding capability-only ABI in
 * user/dotnet-pal/rbt_pal.h:
 *   - Concrete rbt_vfs_ops_t backed by rbt_pal_vfs_* (VfsScope).
 *   - Concrete rbt_pkg_ops_t backed by rbt_pal_pkg_* (Packages/1 RO assets)
 *     with a fixed path -> (hash_hi, hash_lo) lookup table.
 *   - Clock callback (rbt_pal_clock_now_ns), getentropy/getrandom
 *     (rbt_pal_get_random), and capability log sink (rbt_pal_write_log).
 *   - Strict rbt_posix_pthread_* wrappers over rbt_pal_spawn_thread,
 *     rbt_pal_exit_thread, rbt_pal_futex_wait, rbt_pal_futex_wake, and
 *     rbt_pal_init_tls (zero ambient pthreads, zero Linux syscalls).
 *
 * Zero global mutable state: every adapter and PAL backend is injected
 * explicitly. For real ring-3 builds (without -DRBT_PAL_HOST_MOCK),
 * rbt_pal_default_backend() returns a static const table wired directly to
 * rbt_pal_*().
 */
#ifndef RBT_POSIX_PAL_ADAPTER_H
#define RBT_POSIX_PAL_ADAPTER_H

#include "rbt_posix.h"
#include "../dotnet-pal/rbt_pal.h"

#include <stdatomic.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Ensure POSIX errno codes used by the adapter exist on minimal headers. */
#ifndef EFAULT
#define EFAULT 14
#endif

/* getrandom flags */
#define RBT_GRND_NONBLOCK             0x0001U
#define RBT_GRND_RANDOM               0x0002U
#define RBT_PAL_GETENTROPY_MAX        256U

/* Packages/1 fixed path -> SHA/content-hash lookup table capacity. */
#define RBT_PAL_PKG_MAX_ASSETS        512U

/* POSIX minimum destructor iterations on thread exit. */
#define RBT_POSIX_PTHREAD_DTOR_ITERS  4U

/* --------------------------------------------------------------------------
 * Injected PAL backend vtable (matches user/dotnet-pal/rbt_pal.h).
 * -------------------------------------------------------------------------- */

typedef struct rbt_pal_backend {
    void *user;

    /* Per-thread errno & TLS */
    int            *(*get_errno)(void *user);
    rbt_pal_tls_t  *(*current_tls)(void *user);
    int             (*init_tls)(void *user, rbt_pal_tls_t *tls);

    /* Shared-CR3 threads & futex synchronization */
    int64_t         (*spawn_thread)(void *user, rbt_pal_thread_entry_t entry,
                                    void *stack_top, uint64_t arg0);
    void            (*exit_thread)(void *user, int64_t code);
    int             (*futex_wait)(void *user, uint32_t *word,
                                  uint32_t expected, uint64_t timeout_ns);
    int64_t         (*futex_wake)(void *user, uint32_t *word, uint32_t max_wake);

    /* Monotonic clock, cryptographic entropy, and capability log */
    int             (*clock_now_ns)(void *user, uint64_t *out_ns);
    int             (*get_random)(void *user, void *buf, size_t len);
    int64_t         (*write_log)(void *user, uint64_t log_cap,
                                 const void *buf, size_t len);

    /* Packages/1 RO content-addressed assets */
    int64_t         (*pkg_open_asset)(void *user, uint64_t pkg_cap,
                                      uint64_t hash_hi, uint64_t hash_lo,
                                      uint64_t *out_size);
    int64_t         (*pkg_read_asset)(void *user, int64_t asset_handle,
                                      uint64_t offset, void *dst, size_t len);
    int             (*pkg_close_asset)(void *user, int64_t asset_handle);

    /* VfsScope capability-scoped file/dir operations */
    int64_t         (*vfs_open)(void *user, uint64_t vfs_cap,
                                const char *rel_path, size_t path_len,
                                uint32_t open_rights);
    int64_t         (*vfs_read)(void *user, uint64_t vfs_cap, int64_t fd,
                                uint64_t offset, void *dst, size_t len);
    int64_t         (*vfs_write)(void *user, uint64_t vfs_cap, int64_t fd,
                                 uint64_t offset, const void *src, size_t len);
    int             (*vfs_stat)(void *user, uint64_t vfs_cap,
                                const char *rel_path, size_t path_len,
                                rbt_pal_vfs_stat_t *out_stat);
    int             (*vfs_close)(void *user, uint64_t vfs_cap, int64_t fd);
    int             (*vfs_unlink)(void *user, uint64_t vfs_cap,
                                  const char *rel_path, size_t path_len);
    int             (*vfs_mkdir)(void *user, uint64_t vfs_cap,
                                 const char *rel_path, size_t path_len);
    int64_t         (*vfs_list)(void *user, uint64_t vfs_cap,
                                const char *rel_path, size_t path_len,
                                rbt_pal_vfs_dirent_t *out_entries,
                                size_t max_entries, uint64_t *out_total);
    int             (*vfs_rename)(void *user, uint64_t vfs_cap,
                                  const char *old_rel_path, size_t old_path_len,
                                  const char *new_rel_path, size_t new_path_len);
    int             (*vfs_truncate)(void *user, uint64_t vfs_cap,
                                    int64_t fd, uint64_t new_size);
} rbt_pal_backend_t;

/* Returns the direct rbt_pal_* backend table on ring-3 builds, or NULL when
 * compiled with -DRBT_PAL_HOST_MOCK.
 */
const rbt_pal_backend_t *rbt_pal_default_backend(void);

/* Translate an RBT_E* status code (positive or negative) to a positive POSIX
 * errno value. RBT_EREVOKED maps to EPERM (revoked capability).
 */
int rbt_pal_err_to_posix(int rbt_err);

/* --------------------------------------------------------------------------
 * Concrete rbt_vfs_ops_t adapter over rbt_pal_vfs_* (VfsScope)
 * -------------------------------------------------------------------------- */

typedef struct rbt_pal_vfs_adapter {
    const rbt_pal_backend_t *pal;
    uint64_t                 vfs_cap;
} rbt_pal_vfs_adapter_t;

int rbt_pal_vfs_adapter_init(rbt_pal_vfs_adapter_t *adapter,
                             const rbt_pal_backend_t *pal,
                             uint64_t vfs_cap);
const rbt_vfs_ops_t *rbt_pal_vfs_adapter_ops(void);
int rbt_posix_mount_pal_vfs(rbt_posix_ctx_t *ctx,
                            const char *mount_path,
                            bool read_only,
                            rbt_pal_vfs_adapter_t *adapter);

/* --------------------------------------------------------------------------
 * Concrete rbt_pkg_ops_t adapter over rbt_pal_pkg_* (Packages/1 RO)
 * -------------------------------------------------------------------------- */

typedef struct rbt_pal_pkg_entry {
    bool     in_use;
    char     rel_path[RBT_POSIX_PATH_MAX];
    uint64_t hash_hi;
    uint64_t hash_lo;
    uint64_t cached_size;
} rbt_pal_pkg_entry_t;

typedef struct rbt_pal_pkg_adapter {
    const rbt_pal_backend_t *pal;
    uint64_t                 pkg_cap;
    rbt_pal_pkg_entry_t      entries[RBT_PAL_PKG_MAX_ASSETS];
    size_t                   entry_count;
} rbt_pal_pkg_adapter_t;

int rbt_pal_pkg_adapter_init(rbt_pal_pkg_adapter_t *adapter,
                             const rbt_pal_backend_t *pal,
                             uint64_t pkg_cap);
int rbt_pal_pkg_adapter_register(rbt_pal_pkg_adapter_t *adapter,
                                 const char *rel_path,
                                 uint64_t hash_hi,
                                 uint64_t hash_lo);
int rbt_pal_pkg_adapter_lookup(const rbt_pal_pkg_adapter_t *adapter,
                               const char *rel_path,
                               uint64_t *out_hash_hi,
                               uint64_t *out_hash_lo);
const rbt_pkg_ops_t *rbt_pal_pkg_adapter_ops(void);
int rbt_posix_mount_pal_pkg(rbt_posix_ctx_t *ctx,
                            const char *mount_path,
                            rbt_pal_pkg_adapter_t *adapter);

/* --------------------------------------------------------------------------
 * Clock, RNG (getentropy / getrandom), and capability log adapters
 * -------------------------------------------------------------------------- */

/* Matches rbt_clock_now_ns_fn in rbt_posix.h (`user` is rbt_pal_backend_t *
 * or NULL for rbt_pal_default_backend()).
 */
int rbt_pal_adapter_clock_now_ns(void *user, uint64_t *out_ns);

/* POSIX getentropy() helper: fills [buf, buf+len) for len <= 256.
 * Returns 0 on success, or -1 with errno set on error.
 */
int rbt_pal_adapter_getentropy(const rbt_pal_backend_t *pal,
                               void *buf, size_t len);

/* getrandom() helper: accepts RBT_GRND_NONBLOCK | RBT_GRND_RANDOM.
 * Returns bytes written on success, or -1 with errno set on error.
 */
int64_t rbt_pal_adapter_getrandom(const rbt_pal_backend_t *pal,
                                  void *buf, size_t len, uint32_t flags);

/* Bounded write to an explicit log capability (zero ambient stdout). */
int64_t rbt_pal_adapter_write_log(const rbt_pal_backend_t *pal,
                                  uint64_t log_cap,
                                  const void *buf, size_t len);

/* rbt_stdio_ops_t sink routing fd writes (stdout/stderr) to rbt_pal_write_log. */
typedef struct rbt_pal_log_sink {
    const rbt_pal_backend_t *pal;
    uint64_t                 log_cap;
} rbt_pal_log_sink_t;

const rbt_stdio_ops_t *rbt_pal_log_stdio_ops(void);

/* Zero-syscall Ring-3 <-> Ring-3 rbt_ring pipe adapter over rbt_pal_ring_*. */
typedef struct rbt_pal_ring_pipe_ctx {
    uint64_t chan_cap;
} rbt_pal_ring_pipe_ctx_t;

const rbt_ring_pipe_ops_t *rbt_pal_ring_pipe_ops(void);

/* --------------------------------------------------------------------------
 * Strict pthread primitives over rbt_pal_* (POSIX positive errno returns)
 * -------------------------------------------------------------------------- */

typedef struct rbt_posix_thread {
    int64_t tid;
    void   *stack_top;
} rbt_posix_thread_t;

typedef struct rbt_posix_mutex {
    _Atomic uint32_t state; /* 0 = unlocked, 1 = locked, 2 = contended */
} rbt_posix_mutex_t;

#define RBT_POSIX_MUTEX_INITIALIZER { 0U }

typedef struct rbt_posix_cond {
    _Atomic uint32_t seq;
    _Atomic uint32_t waiters;
} rbt_posix_cond_t;

#define RBT_POSIX_COND_INITIALIZER { 0U, 0U }

typedef struct rbt_posix_once {
    _Atomic uint32_t state; /* 0 = uninit, 1 = in-progress, 2 = done */
} rbt_posix_once_t;

#define RBT_POSIX_ONCE_INITIALIZER { 0U }

typedef void (*rbt_posix_key_dtor_t)(void *value);
typedef uint32_t rbt_posix_key_t;

typedef struct rbt_posix_tls_slot_meta {
    _Atomic uint32_t     in_use;
    _Atomic uint32_t     gen;
    rbt_posix_key_dtor_t dtor;
} rbt_posix_tls_slot_meta_t;

typedef struct rbt_posix_tls_table {
    rbt_posix_tls_slot_meta_t meta[RBT_PAL_TLS_SLOTS];
} rbt_posix_tls_table_t;

/* Thread lifecycle & TLS setup */
int rbt_posix_pthread_create(const rbt_pal_backend_t *pal,
                             rbt_posix_thread_t *out_thread,
                             rbt_pal_thread_entry_t entry,
                             void *stack_top,
                             uint64_t arg0);
_Noreturn void rbt_posix_pthread_exit(const rbt_pal_backend_t *pal, int64_t code);
int rbt_posix_pthread_init_tls(const rbt_pal_backend_t *pal, rbt_pal_tls_t *tls);

/* Mutex (Drepper 3-state futex mutex) */
int rbt_posix_mutex_init(rbt_posix_mutex_t *mutex);
int rbt_posix_mutex_destroy(rbt_posix_mutex_t *mutex);
int rbt_posix_mutex_lock(const rbt_pal_backend_t *pal, rbt_posix_mutex_t *mutex);
int rbt_posix_mutex_trylock(rbt_posix_mutex_t *mutex);
int rbt_posix_mutex_unlock(const rbt_pal_backend_t *pal, rbt_posix_mutex_t *mutex);

/* Condition variable (sequence-counter futex condvar) */
int rbt_posix_cond_init(rbt_posix_cond_t *cond);
int rbt_posix_cond_destroy(rbt_posix_cond_t *cond);
int rbt_posix_cond_wait(const rbt_pal_backend_t *pal,
                        rbt_posix_cond_t *cond,
                        rbt_posix_mutex_t *mutex);
int rbt_posix_cond_signal(const rbt_pal_backend_t *pal, rbt_posix_cond_t *cond);
int rbt_posix_cond_broadcast(const rbt_pal_backend_t *pal, rbt_posix_cond_t *cond);

/* One-time initialization */
int rbt_posix_once(const rbt_pal_backend_t *pal,
                   rbt_posix_once_t *once_control,
                   void (*init_routine)(void));

/* TLS keys backed by rbt_pal_tls_t inline slots[] / slot_gen[] */
int   rbt_posix_tls_table_init(rbt_posix_tls_table_t *table);
int   rbt_posix_key_create(rbt_posix_tls_table_t *table,
                           rbt_posix_key_t *out_key,
                           rbt_posix_key_dtor_t dtor);
int   rbt_posix_key_delete(rbt_posix_tls_table_t *table,
                           rbt_posix_key_t key);
void *rbt_posix_getspecific(const rbt_pal_backend_t *pal,
                            const rbt_posix_tls_table_t *table,
                            rbt_posix_key_t key);
int   rbt_posix_setspecific(const rbt_pal_backend_t *pal,
                            const rbt_posix_tls_table_t *table,
                            rbt_posix_key_t key,
                            const void *value);
void  rbt_posix_tls_run_dtors(const rbt_pal_backend_t *pal,
                              const rbt_posix_tls_table_t *table);

#ifdef __cplusplus
}
#endif

#endif /* RBT_POSIX_PAL_ADAPTER_H */
