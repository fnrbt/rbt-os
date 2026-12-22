/* Standard POSIX <signal.h> facade routing to bound rbt_posix_sig_ctx_t. */
#ifndef RBT_LIBC_POSIX_SIGNAL_H
#define RBT_LIBC_POSIX_SIGNAL_H

#include "../rbt_posix_global.h"

#include <stddef.h>
#include <stdint.h>

#ifndef RBT_LIBC_SIG_ATOMIC_T_DEFINED
#define RBT_LIBC_SIG_ATOMIC_T_DEFINED
typedef int sig_atomic_t;
#endif

typedef rbt_sigset_t           sigset_t;
typedef rbt_posix_sighandler_t sighandler_t;
typedef rbt_siginfo_t          siginfo_t;
typedef rbt_ucontext_t         ucontext_t;
typedef rbt_stack_t            stack_t;

struct sigaction {
    rbt_posix_sighandler_t      sa_handler;
    rbt_posix_siginfo_handler_t sa_sigaction;
    sigset_t                    sa_mask;
    int                         sa_flags;
    rbt_pal_sigrestorer_t       sa_restorer;
};

#ifndef SIGHUP
#define SIGHUP    RBT_SIGHUP
#endif
#ifndef SIGINT
#define SIGINT    RBT_SIGINT
#endif
#ifndef SIGQUIT
#define SIGQUIT   RBT_SIGQUIT
#endif
#ifndef SIGILL
#define SIGILL    RBT_SIGILL
#endif
#ifndef SIGTRAP
#define SIGTRAP   RBT_SIGTRAP
#endif
#ifndef SIGABRT
#define SIGABRT   RBT_SIGABRT
#endif
#ifndef SIGBUS
#define SIGBUS    RBT_SIGBUS
#endif
#ifndef SIGFPE
#define SIGFPE    RBT_SIGFPE
#endif
#ifndef SIGKILL
#define SIGKILL   RBT_SIGKILL
#endif
#ifndef SIGUSR1
#define SIGUSR1   RBT_SIGUSR1
#endif
#ifndef SIGSEGV
#define SIGSEGV   RBT_SIGSEGV
#endif
#ifndef SIGUSR2
#define SIGUSR2   RBT_SIGUSR2
#endif
#ifndef SIGPIPE
#define SIGPIPE   RBT_SIGPIPE
#endif
#ifndef SIGALRM
#define SIGALRM   RBT_SIGALRM
#endif
#ifndef SIGTERM
#define SIGTERM   RBT_SIGTERM
#endif
#ifndef SIGCHLD
#define SIGCHLD   RBT_SIGCHLD
#endif
#ifndef SIGCONT
#define SIGCONT   RBT_SIGCONT
#endif
#ifndef SIGSTOP
#define SIGSTOP   RBT_SIGSTOP
#endif
#ifndef SIGTSTP
#define SIGTSTP   RBT_SIGTSTP
#endif
#ifndef NSIG
#define NSIG      (RBT_SIG_MAX + 1)
#endif

#ifndef SIG_DFL
#define SIG_DFL RBT_SIG_DFL
#endif
#ifndef SIG_IGN
#define SIG_IGN RBT_SIG_IGN
#endif
#ifndef SIG_ERR
#define SIG_ERR (&rbt_posix_sig_err_sentinel)
#endif

#ifndef SA_SIGINFO
#define SA_SIGINFO   ((int)RBT_SA_SIGINFO)
#endif
#ifndef SA_ONSTACK
#define SA_ONSTACK   ((int)RBT_SA_ONSTACK)
#endif
#ifndef SA_RESTART
#define SA_RESTART   ((int)RBT_SA_RESTART)
#endif
#ifndef SA_NODEFER
#define SA_NODEFER   ((int)RBT_SA_NODEFER)
#endif
#ifndef SA_RESETHAND
#define SA_RESETHAND ((int)RBT_SA_RESETHAND)
#endif

#ifndef SIG_BLOCK
#define SIG_BLOCK   RBT_SIG_BLOCK
#endif
#ifndef SIG_UNBLOCK
#define SIG_UNBLOCK RBT_SIG_UNBLOCK
#endif
#ifndef SIG_SETMASK
#define SIG_SETMASK RBT_SIG_SETMASK
#endif

#ifndef SS_ONSTACK
#define SS_ONSTACK  RBT_SS_ONSTACK
#endif
#ifndef SS_DISABLE
#define SS_DISABLE  RBT_SS_DISABLE
#endif
#ifndef MINSIGSTKSZ
#define MINSIGSTKSZ RBT_MINSIGSTKSZ
#endif
#ifndef SIGSTKSZ
#define SIGSTKSZ    RBT_SIGSTKSZ
#endif

static inline int rbt_libc_sig_rc(int rc) {
    if (rc < 0) {
        errno = -rc;
        return -1;
    }
    return rc;
}

static inline int sigemptyset(sigset_t *set) {
    return rbt_libc_sig_rc(rbt_posix_sig_emptyset(set));
}

static inline int sigfillset(sigset_t *set) {
    return rbt_libc_sig_rc(rbt_posix_sig_fillset(set));
}

static inline int sigaddset(sigset_t *set, int signum) {
    return rbt_libc_sig_rc(rbt_posix_sig_addset(set, signum));
}

static inline int sigdelset(sigset_t *set, int signum) {
    return rbt_libc_sig_rc(rbt_posix_sig_delset(set, signum));
}

static inline int sigismember(const sigset_t *set, int signum) {
    return rbt_libc_sig_rc(rbt_posix_sig_ismember(set, signum));
}

static inline int sigaction(int signum, const struct sigaction *act,
                            struct sigaction *oldact) {
    rbt_posix_sig_ctx_t *ctx = rbt_posix_get_sig_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    rbt_posix_sigaction_t in_act;
    rbt_posix_sigaction_t out_act;
    const rbt_posix_sigaction_t *in_ptr = NULL;
    rbt_posix_sigaction_t *out_ptr = NULL;
    if (act != NULL) {
        in_act.sa_handler   = act->sa_handler;
        in_act.sa_sigaction = act->sa_sigaction;
        in_act.sa_mask      = act->sa_mask;
        in_act.sa_flags     = (uint32_t)act->sa_flags;
        in_act.sa_restorer  = act->sa_restorer;
        in_ptr = &in_act;
    }
    if (oldact != NULL) {
        out_ptr = &out_act;
    }
    int rc = rbt_posix_sig_action(ctx, signum, in_ptr, out_ptr);
    if (rc < 0) {
        errno = -rc;
        return -1;
    }
    if (oldact != NULL) {
        oldact->sa_handler   = out_act.sa_handler;
        oldact->sa_sigaction = out_act.sa_sigaction;
        oldact->sa_mask      = out_act.sa_mask;
        oldact->sa_flags     = (int)out_act.sa_flags;
        oldact->sa_restorer  = out_act.sa_restorer;
    }
    return 0;
}

static inline int sigprocmask(int how, const sigset_t *set, sigset_t *oldset) {
    rbt_posix_sig_ctx_t *ctx = rbt_posix_get_sig_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_libc_sig_rc(rbt_posix_sig_procmask(ctx, how, set, oldset));
}

static inline int sigpending(sigset_t *set) {
    rbt_posix_sig_ctx_t *ctx = rbt_posix_get_sig_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_libc_sig_rc(rbt_posix_sig_pending(ctx, set));
}

static inline int sigaltstack(const stack_t *ss, stack_t *old_ss) {
    rbt_posix_sig_ctx_t *ctx = rbt_posix_get_sig_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_libc_sig_rc(rbt_posix_sig_altstack(ctx, ss, old_ss));
}

static inline int raise(int sig) {
    rbt_posix_sig_ctx_t *ctx = rbt_posix_get_sig_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_libc_sig_rc(rbt_posix_sig_raise(ctx, sig));
}

static inline sighandler_t signal(int signum, sighandler_t handler) {
    struct sigaction act;
    struct sigaction oldact;
    act.sa_handler = handler;
    act.sa_sigaction = NULL;
    if (sigemptyset(&act.sa_mask) != 0) {
        return SIG_ERR;
    }
    act.sa_flags = SA_RESTART;
    act.sa_restorer = NULL;
    if (sigaction(signum, &act, &oldact) != 0) {
        return SIG_ERR;
    }
    return oldact.sa_handler;
}

#endif /* RBT_LIBC_POSIX_SIGNAL_H */
