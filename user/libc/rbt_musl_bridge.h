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
    /* Optional refcounted shared-frame backing (memfd_create + mmap(MAP_SHARED))
     * for strict-W^X RX/RW dual-VA mapping (e.g. CoreCLR DoubleMapper).
     */
    int64_t (*memfd_create)(void *user, size_t page_count, uint32_t flags, int *out_err);
    int     (*memfd_map)(void *user, int64_t handle, uint64_t hint_va,
                         size_t offset_pages, size_t page_count, uint32_t prot,
                         uint64_t *out_va, int *out_err);
    int     (*memfd_unmap)(void *user, void *addr, size_t page_count);
    int     (*memfd_close)(void *user, int64_t handle);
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

/* Reserved virtual descriptor ranges for memfd backing and read-only /proc. */
#define RBT_MEMFD_FD_BASE 2048
#define RBT_PROC_FD_BASE  3072
/* Managed compilers can hold one or more views per referenced assembly. */
#define RBT_MEMFD_MAX     (RBT_PROC_FD_BASE - RBT_MEMFD_FD_BASE)
#define RBT_PROC_MAX_FDS  16U

/* Translated x86-64 #PF -> POSIX SIGSEGV context (for CoreCLR fault upcalls). */
typedef struct rbt_musl_sigsegv_info {
    int32_t  si_signo;
    int32_t  si_errno;
    int32_t  si_code;   /* 1 = SEGV_MAPERR (P=0), 2 = SEGV_ACCERR (P=1) */
    uint64_t si_addr;   /* Faulting VA (CR2) */
    uint64_t rip;
    uint64_t rsp;
    uint64_t rbp;
    uint64_t rax;
    uint64_t rbx;
    uint64_t rcx;
    uint64_t rdx;
    uint64_t rsi;
    uint64_t rdi;
    uint64_t r8;
    uint64_t r9;
    uint64_t r10;
    uint64_t r11;
    uint64_t r12;
    uint64_t r13;
    uint64_t r14;
    uint64_t r15;
    uint64_t rflags;
    uint64_t err;       /* Hardware #PF error code */
} rbt_musl_sigsegv_info_t;

/* Translate an rbt-os ring-3 #PF fault upcall + optional validated rbt_ucontext_t
 * into a POSIX SIGSEGV register/siginfo view. Returns 0 or -EINVAL.
 */
int rbt_musl_translate_pf_to_sigsegv(
    uint64_t fault_va,
    uint64_t error_code,
    const rbt_ucontext_t *src_uctx,
    rbt_musl_sigsegv_info_t *out_info);

/* Dispatch a #PF fault upcall as SIGSEGV through the bound rbt_posix_sig_ctx_t,
 * populating si_signo, si_code (SEGV_MAPERR/SEGV_ACCERR), si_addr, and uctx fields.
 */
int rbt_musl_dispatch_pf_sigsegv(
    uint64_t fault_va,
    uint64_t error_code,
    rbt_ucontext_t *uctx);

/* Primary syscall dispatch entry point invoked by patched musl 1.2.5.
 * Returns >= 0 (or canonical mapped VA for mmap/brk) on success, or
 * negative -errno on failure (Linux x86-64 syscall return convention).
 */
long rbt_musl_syscall(long n, long a1, long a2, long a3, long a4, long a5, long a6);

#ifdef __cplusplus
}
#endif

#endif /* RBT_MUSL_BRIDGE_H */
