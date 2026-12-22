/* Capability-scoped POSIX signal wrapper layer for user/libc/.
 *
 * Bridges POSIX signal semantics (sigset_t, sigaction, sigprocmask,
 * sigpending, sigaltstack, raise, pthread_kill/thread_kill, and central
 * dispatch/trampoline) to the freestanding ring-3 ABI in
 * user/dotnet-pal/rbt_pal.h:
 *   - RBT_SYS_REGISTER_SIG_HANDLER (0x101F) -> rbt_pal_register_sig_handler
 *   - RBT_SYS_SIGRETURN            (0x1020) -> rbt_pal_sigreturn
 *   - RBT_SYS_THREAD_SIGNAL        (0x1021) -> rbt_pal_thread_signal
 *
 * Design constraints:
 *   - Pure C11, strictly freestanding (zero hosted libc dependencies).
 *   - Zero global mutable state: all signal state lives inside caller-owned
 *     rbt_posix_sig_ctx_t.
 *   - Zero heap allocations and zero Linux syscalls.
 *   - Injectable PAL ops table (rbt_sig_pal_ops_t) with default wiring to
 *     rbt_pal_* on real ring-3 builds (without -DRBT_PAL_HOST_MOCK).
 */
#ifndef RBT_POSIX_SIG_H
#define RBT_POSIX_SIG_H

#include "../dotnet-pal/rbt_pal.h"

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* --------------------------------------------------------------------------
 * Standard x86-64 POSIX/Linux signal numbers (1..RBT_SIG_MAX).
 * RBT_SIGILL/TRAP/BUS/FPE/USR1/SEGV/USR2/ALRM/SIG_MAX come from rbt_pal.h.
 * -------------------------------------------------------------------------- */
#define RBT_SIGHUP                    1
#define RBT_SIGINT                    2
#define RBT_SIGQUIT                   3
#define RBT_SIGABRT                   6
#define RBT_SIGKILL                   9
#define RBT_SIGPIPE                   13
#define RBT_SIGTERM                   15
#define RBT_SIGCHLD                   17
#define RBT_SIGCONT                   18
#define RBT_SIGSTOP                   19
#define RBT_SIGTSTP                   20

#define RBT_SIG_MIN                   1

/* POSIX/Linux signal space (1..64), including RT signals (e.g. musl SIGRTMIN=35).
 * Hardware/kernel-routed PAL signals remain bounded by RBT_SIG_MAX (31) in rbt_pal.h.
 */
#define RBT_POSIX_SIG_MAX             64

/* Valid bitmask covering signals 1..RBT_POSIX_SIG_MAX (bits 0..63). */
#define RBT_SIGSET_ALL_MASK           UINT64_MAX

/* sigaction sa_flags (RBT_SA_SIGINFO is defined in rbt_pal.h). */
#define RBT_SA_ONSTACK                0x08000000U
#define RBT_SA_RESTART                0x10000000U
#define RBT_SA_NODEFER                0x40000000U
#define RBT_SA_RESETHAND              0x80000000U

#define RBT_SA_SUPPORTED_FLAGS_MASK   \
    (RBT_SA_SIGINFO | RBT_SA_ONSTACK | RBT_SA_RESTART | RBT_SA_NODEFER | RBT_SA_RESETHAND)

/* sigprocmask `how` selector values. */
#define RBT_SIG_BLOCK                 0
#define RBT_SIG_UNBLOCK               1
#define RBT_SIG_SETMASK               2

/* sigaltstack flags and stack size constants. */
#define RBT_SS_ONSTACK                1U
#define RBT_SS_DISABLE                2U
#define RBT_MINSIGSTKSZ               2048U
#define RBT_SIGSTKSZ                  8192U

/* --------------------------------------------------------------------------
 * Signal set and handler types
 * -------------------------------------------------------------------------- */

typedef struct rbt_sigset {
    uint64_t bits;
} rbt_sigset_t;

typedef void (*rbt_posix_sighandler_t)(int signo);
typedef void (*rbt_posix_siginfo_handler_t)(int signo,
                                            const rbt_siginfo_t *info,
                                            rbt_ucontext_t *uctx);

/* ISO C11-clean special dispositions (avoids -Wpedantic int-to-fn-ptr casts). */
void rbt_posix_sig_ign_handler(int signo);

#define RBT_SIG_DFL                   ((rbt_posix_sighandler_t)0)
#define RBT_SIG_IGN                   (&rbt_posix_sig_ign_handler)

typedef struct rbt_posix_sigaction {
    rbt_posix_sighandler_t      sa_handler;
    rbt_posix_siginfo_handler_t sa_sigaction;
    rbt_sigset_t                sa_mask;
    uint32_t                    sa_flags;
    rbt_pal_sigrestorer_t       sa_restorer;
} rbt_posix_sigaction_t;

typedef struct rbt_stack {
    void    *ss_sp;
    uint32_t ss_flags;
    size_t   ss_size;
} rbt_stack_t;

/* --------------------------------------------------------------------------
 * Injectable PAL signal ops table (syscalls 0x101F..0x1021)
 *
 * Callbacks return 0 on success, or negative -RBT_E* on failure.
 * If a callback returns -1 and `get_errno` is non-NULL with a positive errno,
 * that errno is negated and propagated; otherwise -RBT_EPERM is propagated.
 * -------------------------------------------------------------------------- */

typedef struct rbt_sig_pal_ops {
    void *user;
    int  (*register_sig_handler)(void *user,
                                 int32_t sig,
                                 rbt_pal_sigaction_handler_t handler,
                                 uint64_t flags,
                                 uint64_t mask,
                                 rbt_pal_sigrestorer_t restorer);
    int  (*sigreturn)(void *user, const rbt_ucontext_t *uctx);
    int  (*thread_signal)(void *user, int64_t target_tid, int32_t sig);
    int *(*get_errno)(void *user);
} rbt_sig_pal_ops_t;

/* Returns the direct rbt_pal_* signal ops table on ring-3 builds, or NULL
 * when compiled with -DRBT_PAL_HOST_MOCK.
 */
const rbt_sig_pal_ops_t *rbt_posix_sig_default_ops(void);

/* --------------------------------------------------------------------------
 * Context configuration and state (zero global mutable state)
 * -------------------------------------------------------------------------- */

typedef struct rbt_posix_sig_cfg {
    const rbt_sig_pal_ops_t    *pal;               /* NULL -> rbt_posix_sig_default_ops() */
    rbt_pal_sigaction_handler_t kernel_trampoline; /* Optional C trampoline for PAL reg */
    int64_t                     self_tid;          /* Optional caller thread ID */
    bool                        auto_sigreturn;    /* If true, dispatch calls pal->sigreturn */
} rbt_posix_sig_cfg_t;

typedef struct rbt_posix_sig_ctx {
    const rbt_sig_pal_ops_t    *pal;
    rbt_pal_sigaction_handler_t kernel_trampoline;
    rbt_posix_sigaction_t       actions[RBT_POSIX_SIG_MAX + 1U];
    rbt_sigset_t                blocked;
    rbt_sigset_t                pending;
    rbt_stack_t                 altstack;
    bool                        on_altstack;
    uint32_t                    dispatch_depth;
    uint64_t                    altstack_entries;
    uint64_t                    last_dispatch_rsp;
    uint64_t                    delivered_count;
    uint64_t                    default_action_count;
    uint64_t                    ignored_count;
    uint64_t                    sigreturn_count;
    int32_t                     last_default_sig;
    bool                        auto_sigreturn;
    int64_t                     self_tid;
    bool                        initialized;
} rbt_posix_sig_ctx_t;

/* --------------------------------------------------------------------------
 * sigset_t helpers (return 0 on success, -RBT_EINVAL on invalid input;
 * ismember returns 1 if present, 0 if absent, -RBT_EINVAL on invalid input)
 * -------------------------------------------------------------------------- */

int rbt_posix_sig_emptyset(rbt_sigset_t *set);
int rbt_posix_sig_fillset(rbt_sigset_t *set);
int rbt_posix_sig_addset(rbt_sigset_t *set, int signo);
int rbt_posix_sig_delset(rbt_sigset_t *set, int signo);
int rbt_posix_sig_ismember(const rbt_sigset_t *set, int signo);

/* --------------------------------------------------------------------------
 * Capability-scoped POSIX signal APIs (return 0 on success, -RBT_E* on error)
 * -------------------------------------------------------------------------- */

int rbt_posix_sig_init(rbt_posix_sig_ctx_t *ctx, const rbt_posix_sig_cfg_t *cfg);

int rbt_posix_sig_action(rbt_posix_sig_ctx_t *ctx,
                         int signo,
                         const rbt_posix_sigaction_t *act,
                         rbt_posix_sigaction_t *oldact);

int rbt_posix_sig_procmask(rbt_posix_sig_ctx_t *ctx,
                           int how,
                           const rbt_sigset_t *set,
                           rbt_sigset_t *oldset);

int rbt_posix_sig_pending(const rbt_posix_sig_ctx_t *ctx, rbt_sigset_t *set);

int rbt_posix_sig_altstack(rbt_posix_sig_ctx_t *ctx,
                           const rbt_stack_t *ss,
                           rbt_stack_t *old_ss);

int rbt_posix_sig_raise(rbt_posix_sig_ctx_t *ctx, int signo);

int rbt_posix_sig_thread_kill(rbt_posix_sig_ctx_t *ctx,
                              int64_t target_tid,
                              int signo);

/* Central trampoline/dispatcher invoked when a signal is delivered by the
 * kernel trampoline or locally via rbt_posix_sig_raise().
 */
int rbt_posix_sig_dispatch(rbt_posix_sig_ctx_t *ctx,
                           int signo,
                           const rbt_siginfo_t *info,
                           rbt_ucontext_t *uctx);

#ifdef __cplusplus
}
#endif

#endif /* RBT_POSIX_SIG_H */
