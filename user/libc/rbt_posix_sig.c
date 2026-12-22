/* Capability-scoped POSIX signal wrapper layer for user/libc/.
 *
 * Pure C11, strictly freestanding: zero hosted libc dependencies,
 * zero global mutable state, zero heap allocations, zero Linux syscalls.
 */
#include "rbt_posix_sig.h"

/* --------------------------------------------------------------------------
 * Special SIG_IGN sentinel (strictly ISO C11, no int-to-fn-ptr cast).
 * -------------------------------------------------------------------------- */

void rbt_posix_sig_ign_handler(int signo) {
    (void)signo;
}

/* --------------------------------------------------------------------------
 * Default PAL signal ops table wired directly to user/dotnet-pal/rbt_pal.h
 * -------------------------------------------------------------------------- */

#ifndef RBT_PAL_HOST_MOCK

static int sig_pal_finish_rc(int rc) {
    if (rc == 0) {
        return RBT_OK;
    }
    int *ep = rbt_pal_errno();
    if (ep != NULL && *ep > 0) {
        return -(*ep);
    }
    return -RBT_EPERM;
}

static int sig_def_register_sig_handler(void *user,
                                        int32_t sig,
                                        rbt_pal_sigaction_handler_t handler,
                                        uint64_t flags,
                                        uint64_t mask,
                                        rbt_pal_sigrestorer_t restorer) {
    (void)user;
    return sig_pal_finish_rc(
        rbt_pal_register_sig_handler(sig, handler, flags, mask, restorer));
}

static int sig_def_sigreturn(void *user, const rbt_ucontext_t *uctx) {
    (void)user;
    return sig_pal_finish_rc(rbt_pal_sigreturn(uctx));
}

static int sig_def_thread_signal(void *user, int64_t target_tid, int32_t sig) {
    (void)user;
    return sig_pal_finish_rc(rbt_pal_thread_signal(target_tid, sig));
}

static int *sig_def_get_errno(void *user) {
    (void)user;
    return rbt_pal_errno();
}

static const rbt_sig_pal_ops_t g_default_sig_pal_ops = {
    .user                 = NULL,
    .register_sig_handler = sig_def_register_sig_handler,
    .sigreturn            = sig_def_sigreturn,
    .thread_signal        = sig_def_thread_signal,
    .get_errno            = sig_def_get_errno,
};

const rbt_sig_pal_ops_t *rbt_posix_sig_default_ops(void) {
    return &g_default_sig_pal_ops;
}

#else

const rbt_sig_pal_ops_t *rbt_posix_sig_default_ops(void) {
    return NULL;
}

#endif /* RBT_PAL_HOST_MOCK */

/* --------------------------------------------------------------------------
 * Internal freestanding helpers
 * -------------------------------------------------------------------------- */

static void sig_zero(void *dst, size_t n) {
    uint8_t *p = (uint8_t *)dst;
    for (size_t i = 0U; i < n; i++) {
        p[i] = 0U;
    }
}

static bool sig_is_valid(int signo) {
    return signo >= RBT_SIG_MIN && signo <= RBT_POSIX_SIG_MAX;
}

static uint64_t sig_bit(int signo) {
    return 1ULL << (uint32_t)(signo - 1);
}

static uint64_t sig_uncatchable_mask(void) {
    return sig_bit(RBT_SIGKILL) | sig_bit(RBT_SIGSTOP);
}

static bool sig_is_uncatchable(int signo) {
    return signo == RBT_SIGKILL || signo == RBT_SIGSTOP;
}

static bool sig_is_pal_supported(int signo) {
    return signo == RBT_SIGILL ||
           signo == RBT_SIGTRAP ||
           signo == RBT_SIGBUS ||
           signo == RBT_SIGFPE ||
           signo == RBT_SIGUSR1 ||
           signo == RBT_SIGSEGV ||
           signo == RBT_SIGUSR2 ||
           signo == RBT_SIGALRM;
}

static int sig_normalize_pal_rc(const rbt_sig_pal_ops_t *pal, int rc) {
    if (rc == 0) {
        return RBT_OK;
    }
    if (rc < -1) {
        return rc;
    }
    if (pal != NULL && pal->get_errno != NULL) {
        int *ep = pal->get_errno(pal->user);
        if (ep != NULL && *ep > 0) {
            return -(*ep);
        }
    }
    return -RBT_EPERM;
}

static bool sig_action_is_default(const rbt_posix_sigaction_t *act) {
    if ((act->sa_flags & RBT_SA_SIGINFO) != 0U) {
        return act->sa_sigaction == NULL;
    }
    return act->sa_handler == RBT_SIG_DFL;
}

static bool sig_action_is_ignored(const rbt_posix_sigaction_t *act) {
    if ((act->sa_flags & RBT_SA_SIGINFO) != 0U) {
        return false;
    }
    return act->sa_handler == RBT_SIG_IGN;
}

/* --------------------------------------------------------------------------
 * sigset_t helpers
 * -------------------------------------------------------------------------- */

int rbt_posix_sig_emptyset(rbt_sigset_t *set) {
    if (set == NULL) {
        return -RBT_EINVAL;
    }
    set->bits = 0ULL;
    return RBT_OK;
}

int rbt_posix_sig_fillset(rbt_sigset_t *set) {
    if (set == NULL) {
        return -RBT_EINVAL;
    }
    set->bits = RBT_SIGSET_ALL_MASK;
    return RBT_OK;
}

int rbt_posix_sig_addset(rbt_sigset_t *set, int signo) {
    if (set == NULL || !sig_is_valid(signo)) {
        return -RBT_EINVAL;
    }
    set->bits |= sig_bit(signo);
    return RBT_OK;
}

int rbt_posix_sig_delset(rbt_sigset_t *set, int signo) {
    if (set == NULL || !sig_is_valid(signo)) {
        return -RBT_EINVAL;
    }
    set->bits &= ~sig_bit(signo);
    return RBT_OK;
}

int rbt_posix_sig_ismember(const rbt_sigset_t *set, int signo) {
    if (set == NULL || !sig_is_valid(signo)) {
        return -RBT_EINVAL;
    }
    return ((set->bits & sig_bit(signo)) != 0ULL) ? 1 : 0;
}

/* --------------------------------------------------------------------------
 * Lifecycle & sigaction
 * -------------------------------------------------------------------------- */

int rbt_posix_sig_init(rbt_posix_sig_ctx_t *ctx, const rbt_posix_sig_cfg_t *cfg) {
    if (ctx == NULL) {
        return -RBT_EINVAL;
    }
    sig_zero(ctx, sizeof(*ctx));
    if (cfg != NULL) {
        ctx->pal = (cfg->pal != NULL) ? cfg->pal : rbt_posix_sig_default_ops();
        ctx->kernel_trampoline = cfg->kernel_trampoline;
        ctx->self_tid = cfg->self_tid;
        ctx->auto_sigreturn = cfg->auto_sigreturn;
    } else {
        ctx->pal = rbt_posix_sig_default_ops();
    }
    ctx->altstack.ss_flags = RBT_SS_DISABLE;
    ctx->initialized = true;
    return RBT_OK;
}

int rbt_posix_sig_action(rbt_posix_sig_ctx_t *ctx,
                         int signo,
                         const rbt_posix_sigaction_t *act,
                         rbt_posix_sigaction_t *oldact) {
    if (ctx == NULL || !ctx->initialized || !sig_is_valid(signo)) {
        return -RBT_EINVAL;
    }

    if (act != NULL) {
        if ((act->sa_flags & ~RBT_SA_SUPPORTED_FLAGS_MASK) != 0U) {
            return -RBT_EINVAL;
        }
        /* POSIX: SIGKILL and SIGSTOP cannot be caught or ignored. */
        if (sig_is_uncatchable(signo) && !sig_action_is_default(act)) {
            return -RBT_EINVAL;
        }

        rbt_posix_sigaction_t normalized;
        sig_zero(&normalized, sizeof(normalized));
        normalized.sa_flags = act->sa_flags;
        normalized.sa_mask.bits =
            act->sa_mask.bits & RBT_SIGSET_ALL_MASK & ~sig_uncatchable_mask();
        normalized.sa_restorer = act->sa_restorer;

        if ((act->sa_flags & RBT_SA_SIGINFO) != 0U) {
            normalized.sa_sigaction = act->sa_sigaction;
            if (normalized.sa_sigaction == NULL) {
                normalized.sa_flags = 0U;
                normalized.sa_mask.bits = 0ULL;
                normalized.sa_restorer = NULL;
            }
        } else {
            normalized.sa_handler = act->sa_handler;
            if (normalized.sa_handler == RBT_SIG_DFL) {
                normalized.sa_mask.bits = 0ULL;
                normalized.sa_restorer = NULL;
            }
        }

        /* Sync kernel registration for PAL-supported signals before committing. */
        if (sig_is_pal_supported(signo) &&
            ctx->pal != NULL &&
            ctx->pal->register_sig_handler != NULL) {
            bool has_user_handler =
                !sig_action_is_default(&normalized) &&
                !sig_action_is_ignored(&normalized);
            rbt_pal_sigaction_handler_t reg_fn =
                has_user_handler ? ctx->kernel_trampoline : NULL;
            uint64_t reg_flags = (reg_fn != NULL) ? (uint64_t)RBT_SA_SIGINFO : 0ULL;
            uint64_t reg_mask = (reg_fn != NULL) ? normalized.sa_mask.bits : 0ULL;
            rbt_pal_sigrestorer_t reg_restorer =
                (reg_fn != NULL) ? normalized.sa_restorer : NULL;

            int rc = ctx->pal->register_sig_handler(ctx->pal->user,
                                                    (int32_t)signo,
                                                    reg_fn,
                                                    reg_flags,
                                                    reg_mask,
                                                    reg_restorer);
            rc = sig_normalize_pal_rc(ctx->pal, rc);
            if (rc != RBT_OK) {
                return rc;
            }
        }

        if (oldact != NULL) {
            *oldact = ctx->actions[signo];
        }
        ctx->actions[signo] = normalized;
        return RBT_OK;
    }

    if (oldact != NULL) {
        *oldact = ctx->actions[signo];
    }
    return RBT_OK;
}

/* --------------------------------------------------------------------------
 * Pending drain helper (internal)
 * -------------------------------------------------------------------------- */

static int sig_lowest_ready_signal(const rbt_posix_sig_ctx_t *ctx) {
    uint64_t ready = (ctx->pending.bits & ~ctx->blocked.bits) & RBT_SIGSET_ALL_MASK;
    if (ready == 0ULL) {
        return 0;
    }
    for (int signo = RBT_SIG_MIN; signo <= RBT_POSIX_SIG_MAX; signo++) {
        if ((ready & sig_bit(signo)) != 0ULL) {
            return signo;
        }
    }
    return 0;
}

static int sig_drain_pending(rbt_posix_sig_ctx_t *ctx) {
    int first_err = RBT_OK;
    /* Bounded iteration budget prevents livelock if a handler re-queues forever. */
    for (uint32_t iter = 0U; iter < 128U; iter++) {
        int signo = sig_lowest_ready_signal(ctx);
        if (signo == 0) {
            break;
        }
        rbt_siginfo_t info;
        sig_zero(&info, sizeof(info));
        info.si_signo = (int32_t)signo;
        info.si_tid = (int32_t)ctx->self_tid;

        int rc = rbt_posix_sig_dispatch(ctx, signo, &info, NULL);
        if (rc != RBT_OK && first_err == RBT_OK) {
            first_err = rc;
            break;
        }
    }
    return first_err;
}

/* --------------------------------------------------------------------------
 * procmask / pending / altstack
 * -------------------------------------------------------------------------- */

int rbt_posix_sig_procmask(rbt_posix_sig_ctx_t *ctx,
                           int how,
                           const rbt_sigset_t *set,
                           rbt_sigset_t *oldset) {
    if (ctx == NULL || !ctx->initialized) {
        return -RBT_EINVAL;
    }
    if (oldset != NULL) {
        *oldset = ctx->blocked;
    }
    if (set == NULL) {
        return RBT_OK;
    }

    uint64_t uncatchable = sig_uncatchable_mask();
    uint64_t req = set->bits & RBT_SIGSET_ALL_MASK & ~uncatchable;
    uint64_t next = ctx->blocked.bits;

    switch (how) {
    case RBT_SIG_BLOCK:
        next |= req;
        break;
    case RBT_SIG_UNBLOCK:
        next &= ~req;
        break;
    case RBT_SIG_SETMASK:
        next = req;
        break;
    default:
        return -RBT_EINVAL;
    }

    /* Enforce SIGKILL/SIGSTOP are never masked. */
    next &= (RBT_SIGSET_ALL_MASK & ~uncatchable);
    ctx->blocked.bits = next;

    /* Deliver any pending signals that just became unblocked when at top level. */
    if (ctx->dispatch_depth == 0U && sig_lowest_ready_signal(ctx) != 0) {
        return sig_drain_pending(ctx);
    }
    return RBT_OK;
}

int rbt_posix_sig_pending(const rbt_posix_sig_ctx_t *ctx, rbt_sigset_t *set) {
    if (ctx == NULL || !ctx->initialized || set == NULL) {
        return -RBT_EINVAL;
    }
    set->bits = ctx->pending.bits & RBT_SIGSET_ALL_MASK;
    return RBT_OK;
}

int rbt_posix_sig_altstack(rbt_posix_sig_ctx_t *ctx,
                           const rbt_stack_t *ss,
                           rbt_stack_t *old_ss) {
    if (ctx == NULL || !ctx->initialized) {
        return -RBT_EINVAL;
    }

    if (ss != NULL) {
        /* Reject unknown flags (only SS_DISABLE is caller-settable). */
        if ((ss->ss_flags & ~RBT_SS_DISABLE) != 0U) {
            return -RBT_EINVAL;
        }
        /* POSIX: cannot change alternate stack while executing on it. */
        if (ctx->on_altstack) {
            return -RBT_EPERM;
        }
        if ((ss->ss_flags & RBT_SS_DISABLE) != 0U) {
            if (old_ss != NULL) {
                *old_ss = ctx->altstack;
            }
            ctx->altstack.ss_sp = NULL;
            ctx->altstack.ss_size = 0U;
            ctx->altstack.ss_flags = RBT_SS_DISABLE;
            return RBT_OK;
        }
        if (ss->ss_sp == NULL || ss->ss_size < RBT_MINSIGSTKSZ) {
            return -RBT_EINVAL;
        }
        if (old_ss != NULL) {
            *old_ss = ctx->altstack;
        }
        ctx->altstack.ss_sp = ss->ss_sp;
        ctx->altstack.ss_size = ss->ss_size;
        ctx->altstack.ss_flags = 0U;
        return RBT_OK;
    }

    if (old_ss != NULL) {
        *old_ss = ctx->altstack;
    }
    return RBT_OK;
}

/* --------------------------------------------------------------------------
 * raise / thread_kill
 * -------------------------------------------------------------------------- */

int rbt_posix_sig_raise(rbt_posix_sig_ctx_t *ctx, int signo) {
    if (ctx == NULL || !ctx->initialized || !sig_is_valid(signo)) {
        return -RBT_EINVAL;
    }
    rbt_siginfo_t info;
    sig_zero(&info, sizeof(info));
    info.si_signo = (int32_t)signo;
    info.si_tid = (int32_t)ctx->self_tid;
    return rbt_posix_sig_dispatch(ctx, signo, &info, NULL);
}

int rbt_posix_sig_thread_kill(rbt_posix_sig_ctx_t *ctx,
                              int64_t target_tid,
                              int signo) {
    if (ctx == NULL || !ctx->initialized) {
        return -RBT_EINVAL;
    }
    if (target_tid <= 0) {
        return -RBT_EINVAL;
    }
    if (signo != 0 && !sig_is_valid(signo)) {
        return -RBT_EINVAL;
    }
    if (ctx->pal == NULL || ctx->pal->thread_signal == NULL) {
        return -RBT_ENOSYS;
    }
    int rc = ctx->pal->thread_signal(ctx->pal->user, target_tid, (int32_t)signo);
    return sig_normalize_pal_rc(ctx->pal, rc);
}

/* --------------------------------------------------------------------------
 * Central trampoline / dispatcher
 * -------------------------------------------------------------------------- */

int rbt_posix_sig_dispatch(rbt_posix_sig_ctx_t *ctx,
                           int signo,
                           const rbt_siginfo_t *info,
                           rbt_ucontext_t *uctx) {
    if (ctx == NULL || !ctx->initialized || !sig_is_valid(signo)) {
        return -RBT_EINVAL;
    }

    uint64_t bit = sig_bit(signo);
    uint64_t uncatchable = sig_uncatchable_mask();

    /* SIGKILL and SIGSTOP cannot be masked, ignored, or caught. */
    if (sig_is_uncatchable(signo)) {
        ctx->pending.bits &= ~bit;
        ctx->default_action_count++;
        ctx->last_default_sig = (int32_t)signo;
        return RBT_OK;
    }

    /* Respect blocked mask: defer signal by latching into pending set. */
    if ((ctx->blocked.bits & bit) != 0ULL) {
        ctx->pending.bits |= bit;
        return RBT_OK;
    }

    rbt_posix_sigaction_t act = ctx->actions[signo];
    ctx->pending.bits &= ~bit;

    bool is_default = sig_action_is_default(&act);
    bool is_ignored = sig_action_is_ignored(&act);

    if (is_default || is_ignored) {
        if (is_default) {
            ctx->default_action_count++;
            ctx->last_default_sig = (int32_t)signo;
        } else {
            ctx->ignored_count++;
        }
        if (ctx->auto_sigreturn && uctx != NULL &&
            ctx->pal != NULL && ctx->pal->sigreturn != NULL) {
            ctx->sigreturn_count++;
            return sig_normalize_pal_rc(
                ctx->pal, ctx->pal->sigreturn(ctx->pal->user, uctx));
        }
        return RBT_OK;
    }

    /* SA_RESETHAND: reset disposition to SIG_DFL prior to invoking handler. */
    if ((act.sa_flags & RBT_SA_RESETHAND) != 0U) {
        sig_zero(&ctx->actions[signo], sizeof(ctx->actions[signo]));
    }

    /* Save prior signal mask (and expose it in uctx->sigmask if available). */
    rbt_sigset_t saved_mask = ctx->blocked;
    if (uctx != NULL) {
        uctx->sigmask = saved_mask.bits;
    }

    /* Block sa_mask, and block `signo` itself unless SA_NODEFER is set. */
    uint64_t handler_mask = act.sa_mask.bits & RBT_SIGSET_ALL_MASK;
    if ((act.sa_flags & RBT_SA_NODEFER) == 0U) {
        handler_mask |= bit;
    }
    handler_mask &= ~uncatchable;
    ctx->blocked.bits |= handler_mask;

    /* Alternate signal stack activation for SA_ONSTACK. */
    bool entered_altstack = false;
    if ((act.sa_flags & RBT_SA_ONSTACK) != 0U &&
        (ctx->altstack.ss_flags & RBT_SS_DISABLE) == 0U &&
        !ctx->on_altstack &&
        ctx->altstack.ss_sp != NULL &&
        ctx->altstack.ss_size >= RBT_MINSIGSTKSZ) {
        uintptr_t top = ((uintptr_t)ctx->altstack.ss_sp + ctx->altstack.ss_size) &
                        ~(uintptr_t)15U;
        ctx->on_altstack = true;
        ctx->altstack.ss_flags |= RBT_SS_ONSTACK;
        ctx->altstack_entries++;
        ctx->last_dispatch_rsp = (uint64_t)top;
        entered_altstack = true;
    }

    /* Build fallback siginfo if caller passed NULL. */
    rbt_siginfo_t local_info;
    const rbt_siginfo_t *eff_info = info;
    if (eff_info == NULL) {
        sig_zero(&local_info, sizeof(local_info));
        local_info.si_signo = (int32_t)signo;
        local_info.si_tid = (int32_t)ctx->self_tid;
        eff_info = &local_info;
    }

    ctx->dispatch_depth++;
    ctx->delivered_count++;

    if ((act.sa_flags & RBT_SA_SIGINFO) != 0U) {
        act.sa_sigaction(signo, eff_info, uctx);
    } else {
        act.sa_handler(signo);
    }

    ctx->dispatch_depth--;

    if (entered_altstack) {
        ctx->on_altstack = false;
        ctx->altstack.ss_flags &= ~RBT_SS_ONSTACK;
    }

    /* Restore mask (allowing a handler to update uctx->sigmask if desired). */
    uint64_t restored = (uctx != NULL) ? uctx->sigmask : saved_mask.bits;
    ctx->blocked.bits = restored & RBT_SIGSET_ALL_MASK & ~uncatchable;

    /* At top level, drain any pending signals that became unblocked on return. */
    int drain_rc = RBT_OK;
    if (ctx->dispatch_depth == 0U && sig_lowest_ready_signal(ctx) != 0) {
        drain_rc = sig_drain_pending(ctx);
    }

    if (ctx->auto_sigreturn && uctx != NULL &&
        ctx->pal != NULL && ctx->pal->sigreturn != NULL) {
        ctx->sigreturn_count++;
        int sr_rc = sig_normalize_pal_rc(
            ctx->pal, ctx->pal->sigreturn(ctx->pal->user, uctx));
        if (sr_rc != RBT_OK) {
            return sr_rc;
        }
    }

    return drain_rc;
}
