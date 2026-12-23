/* Capability-scoped Linux x86-64 syscall bridge for musl 1.2.5 on rbt-os.
 *
 * Routes musl's __syscall0..__syscall6() (and patched assembly trampolines)
 * to rbt_posix_*, rbt_posix_net_*, rbt_posix_sig_*, and rbt_pal_* with:
 *   - ZERO raw Linux `syscall` instructions inside this module (all ring-0
 *     capability calls stay inside rbt_pal.o).
 *   - ZERO CoW fork() (fork/vfork/clone3/execve and non-thread clone always
 *     return -ENOSYS).
 *   - Strict W^X (mmap/mprotect reject PROT_WRITE|PROT_EXEC with -EACCES).
 *   - ZERO ambient authority (FS/FD/Net/Sig/Mem/Clock/RNG/Futex/Thread
 *     syscalls fail closed with -EACCES when the corresponding capability
 *     context is unbound).
 *
 * Process-local early-init queries/bookkeeping (set_tid_address,
 * set_robust_list, arch_prctl, set_thread_area, getpid/getppid/gettid,
 * getuid/geteuid/getgid/getegid, getgroups, uname, sysinfo, getrlimit,
 * setrlimit, prlimit64, getrusage, times, sched_yield, sched_getaffinity,
 * prctl, exit, exit_group) operate without ambient host authority so musl's
 * __init_libc() / __init_tp() can complete before capability binding.
 */
#ifndef RBT_MUSL_BRIDGE_H
#define RBT_MUSL_BRIDGE_H

#include "rbt_posix.h"
#include "rbt_posix_global.h"
#include "rbt_posix_net.h"
#include "rbt_posix_pal_adapter.h"
#include "rbt_posix_sig.h"

#ifdef __cplusplus
extern "C" {
#endif

/* Optional memory-page capability callbacks (used by host tests or custom
 * user processes; when NULL on ring-3 builds, the bridge uses rbt_pal_* directly
 * with %fs:8 DTV preservation).
 */
typedef struct rbt_musl_mem_ops {
    void *user;
    void *(*alloc_pages)(void *user, uint64_t hint_va, size_t page_count, uint32_t prot, int *out_err);
    int   (*free_pages)(void *user, void *addr, size_t page_count);
    int   (*protect_pages)(void *user, void *addr, size_t page_count, uint32_t prot);
} rbt_musl_mem_ops_t;

/* Optional user process identity / initial context configuration. */
typedef struct rbt_musl_bridge_cfg {
    rbt_posix_ctx_t          *posix;
    rbt_posix_net_ctx_t      *net;
    rbt_posix_sig_ctx_t      *sig;
    const rbt_pal_backend_t  *pal;
    const rbt_musl_mem_ops_t *mem;
    int64_t                   pid;
    int64_t                   ppid;
    int64_t                   tid;
    uint32_t                  uid;
    uint32_t                  gid;
    uint32_t                  umask;
} rbt_musl_bridge_cfg_t;

/* Bind capability contexts (via rbt_posix_global) and initialize bridge-local
 * process identity, umask, and memory/directory tracking state.
 */
void rbt_musl_bridge_init(const rbt_musl_bridge_cfg_t *cfg);

/* Reset bridge-local state (brk shadow, dirfd cursors, umask, fs_base shadow,
 * exit status) and optionally unbind global contexts via rbt_posix_global_reset().
 */
void rbt_musl_bridge_reset(void);

/* Bind an already-mapped shared-memory pipe capability as reserved fd 1024. */
#define RBT_MEMPIPE_FD 1024
void rbt_musl_bridge_bind_pipe(uint64_t va, uint64_t bytes);
void rbt_musl_bridge_probe_pipe(uint64_t pipe_cap);
int rbt_musl_bridge_mempipe_fd(void);

/* Primary syscall dispatch entry point invoked by patched musl 1.2.5.
 * Returns >= 0 (or canonical mapped VA for mmap/brk) on success, or
 * negative -errno on failure (Linux x86-64 syscall return convention).
 */
long rbt_musl_syscall(long n, long a1, long a2, long a3, long a4, long a5, long a6);

#ifdef __cplusplus
}
#endif

#endif /* RBT_MUSL_BRIDGE_H */
