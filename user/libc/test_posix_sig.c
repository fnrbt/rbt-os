/* Host C11 unit test suite for user/libc/rbt_posix_sig.{h,c}.
 *
 * Covers:
 *   1. sigset_t operations (emptyset, fillset, addset, delset, ismember, bounds)
 *   2. sigaction install, query, replace, PAL registration, SIGKILL/SIGSTOP rejection
 *   3. sigprocmask (BLOCK/UNBLOCK/SETMASK), uncatchable guard, pending & deferred delivery
 *   4. SA_SIGINFO delivery and ucontext_t RIP rewrite + siginfo fields
 *   5. SA_RESETHAND one-shot disposition reset to SIG_DFL
 *   6. Masked reentrancy (default) vs SA_NODEFER immediate reentrancy
 *   7. sigaltstack validation, SS_DISABLE, SS_ONSTACK active flag, EPERM while active
 *   8. thread_kill wiring to thread_signal PAL op and cross-sandbox -RBT_EPERM propagation
 *   9. Central dispatcher auto_sigreturn invocation and error propagation
 */
#include "rbt_posix_sig.h"

#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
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
 * Mock PAL signal backend (strictly per-test, zero global mutable state)
 * -------------------------------------------------------------------------- */

typedef struct mock_sig_pal {
    int                         reg_calls;
    int32_t                     last_reg_sig;
    rbt_pal_sigaction_handler_t last_reg_handler;
    uint64_t                    last_reg_flags;
    uint64_t                    last_reg_mask;
    rbt_pal_sigrestorer_t       last_reg_restorer;
    int                         reg_rc;

    int                         sigreturn_calls;
    uint64_t                    last_sigreturn_rip;
    uint64_t                    last_sigreturn_sigmask;
    int                         sigreturn_rc;

    int                         thread_sig_calls;
    int64_t                     last_target_tid;
    int32_t                     last_thread_sig;
    int64_t                     allowed_sandbox_min_tid;
    int64_t                     allowed_sandbox_max_tid;
    int                         thread_sig_rc;

    int                         mock_errno;
} mock_sig_pal_t;

static int mock_register_sig_handler(void *user,
                                     int32_t sig,
                                     rbt_pal_sigaction_handler_t handler,
                                     uint64_t flags,
                                     uint64_t mask,
                                     rbt_pal_sigrestorer_t restorer) {
    mock_sig_pal_t *m = (mock_sig_pal_t *)user;
    m->reg_calls++;
    m->last_reg_sig = sig;
    m->last_reg_handler = handler;
    m->last_reg_flags = flags;
    m->last_reg_mask = mask;
    m->last_reg_restorer = restorer;
    return m->reg_rc;
}

static int mock_sigreturn(void *user, const rbt_ucontext_t *uctx) {
    mock_sig_pal_t *m = (mock_sig_pal_t *)user;
    m->sigreturn_calls++;
    if (uctx != NULL) {
        m->last_sigreturn_rip = uctx->rip;
        m->last_sigreturn_sigmask = uctx->sigmask;
    }
    return m->sigreturn_rc;
}

static int mock_thread_signal(void *user, int64_t target_tid, int32_t sig) {
    mock_sig_pal_t *m = (mock_sig_pal_t *)user;
    m->thread_sig_calls++;
    m->last_target_tid = target_tid;
    m->last_thread_sig = sig;
    if (m->thread_sig_rc != 0) {
        return m->thread_sig_rc;
    }
    if (target_tid < m->allowed_sandbox_min_tid ||
        target_tid > m->allowed_sandbox_max_tid) {
        m->mock_errno = RBT_EPERM;
        return -1;
    }
    return 0;
}

static int *mock_get_errno(void *user) {
    mock_sig_pal_t *m = (mock_sig_pal_t *)user;
    return &m->mock_errno;
}

static rbt_sig_pal_ops_t make_mock_ops(mock_sig_pal_t *m) {
    rbt_sig_pal_ops_t ops;
    memset(&ops, 0, sizeof(ops));
    ops.user = m;
    ops.register_sig_handler = mock_register_sig_handler;
    ops.sigreturn = mock_sigreturn;
    ops.thread_signal = mock_thread_signal;
    ops.get_errno = mock_get_errno;
    return ops;
}

static void dummy_trampoline(int32_t sig, const rbt_siginfo_t *info, rbt_ucontext_t *uctx) {
    (void)sig;
    (void)info;
    (void)uctx;
}

static void dummy_restorer(void) {
}

static void init_test_ctx(rbt_posix_sig_ctx_t *ctx,
                          mock_sig_pal_t *m,
                          rbt_sig_pal_ops_t *ops,
                          bool auto_sigreturn) {
    memset(m, 0, sizeof(*m));
    m->allowed_sandbox_min_tid = 100;
    m->allowed_sandbox_max_tid = 199;
    *ops = make_mock_ops(m);

    rbt_posix_sig_cfg_t cfg;
    memset(&cfg, 0, sizeof(cfg));
    cfg.pal = ops;
    cfg.kernel_trampoline = dummy_trampoline;
    cfg.self_tid = 101;
    cfg.auto_sigreturn = auto_sigreturn;
    assert(rbt_posix_sig_init(ctx, &cfg) == RBT_OK);
}

/* --------------------------------------------------------------------------
 * Handler state (scoped per-test; handlers cannot take void *user in POSIX).
 * -------------------------------------------------------------------------- */

static int g_hits = 0;
static int g_last_sig = 0;
static uint64_t g_last_addr = 0;
static int32_t g_last_tid = 0;
static int g_cur_depth = 0;
static int g_max_depth = 0;
static int g_saw_pending_inside = 0;
static int g_saw_onstack_inside = 0;
static int g_altstack_eperm_inside = 0;
static rbt_posix_sig_ctx_t *g_active_ctx = NULL;

static void reset_handler_trace(rbt_posix_sig_ctx_t *ctx) {
    g_hits = 0;
    g_last_sig = 0;
    g_last_addr = 0;
    g_last_tid = 0;
    g_cur_depth = 0;
    g_max_depth = 0;
    g_saw_pending_inside = 0;
    g_saw_onstack_inside = 0;
    g_altstack_eperm_inside = 0;
    g_active_ctx = ctx;
}

static void simple_handler(int signo) {
    g_hits++;
    g_last_sig = signo;
}

static void siginfo_rip_rewrite_handler(int signo,
                                        const rbt_siginfo_t *info,
                                        rbt_ucontext_t *uctx) {
    g_hits++;
    g_last_sig = signo;
    assert(info != NULL);
    g_last_addr = info->si_addr;
    g_last_tid = info->si_tid;
    assert(uctx != NULL);
    assert(uctx->magic == RBT_UCONTEXT_MAGIC);
    assert(uctx->rip == 0x0000000000401000ULL);
    uctx->rip = 0x0000000000401004ULL; /* Skip faulting instruction */
    uctx->rax = 0xCAFEBABEULL;
}

static void reentrant_handler(int signo) {
    g_cur_depth++;
    if (g_cur_depth > g_max_depth) {
        g_max_depth = g_cur_depth;
    }
    g_hits++;
    g_last_sig = signo;

    if (g_hits == 1 && g_active_ctx != NULL) {
        assert(rbt_posix_sig_raise(g_active_ctx, signo) == RBT_OK);
        rbt_sigset_t pend;
        assert(rbt_posix_sig_pending(g_active_ctx, &pend) == RBT_OK);
        if (rbt_posix_sig_ismember(&pend, signo) == 1) {
            g_saw_pending_inside = 1;
        }
    }
    g_cur_depth--;
}

static void altstack_probe_handler(int signo) {
    g_hits++;
    g_last_sig = signo;
    if (g_active_ctx != NULL) {
        rbt_stack_t cur;
        assert(rbt_posix_sig_altstack(g_active_ctx, NULL, &cur) == RBT_OK);
        if ((cur.ss_flags & RBT_SS_ONSTACK) != 0U) {
            g_saw_onstack_inside = 1;
        }
        static uint8_t replacement[RBT_MINSIGSTKSZ];
        rbt_stack_t new_ss = { replacement, 0U, sizeof(replacement) };
        if (rbt_posix_sig_altstack(g_active_ctx, &new_ss, NULL) == -RBT_EPERM) {
            g_altstack_eperm_inside = 1;
        }
    }
}

/* --------------------------------------------------------------------------
 * Tests
 * -------------------------------------------------------------------------- */

static void test_sigset_ops(void) {
    rbt_sigset_t s;
    assert(rbt_posix_sig_emptyset(NULL) == -RBT_EINVAL);
    assert(rbt_posix_sig_fillset(NULL) == -RBT_EINVAL);
    assert(rbt_posix_sig_addset(NULL, RBT_SIGUSR1) == -RBT_EINVAL);
    assert(rbt_posix_sig_delset(NULL, RBT_SIGUSR1) == -RBT_EINVAL);
    assert(rbt_posix_sig_ismember(NULL, RBT_SIGUSR1) == -RBT_EINVAL);

    assert(rbt_posix_sig_emptyset(&s) == RBT_OK);
    assert(s.bits == 0ULL);
    assert(rbt_posix_sig_ismember(&s, RBT_SIGUSR1) == 0);

    assert(rbt_posix_sig_addset(&s, 0) == -RBT_EINVAL);
    assert(rbt_posix_sig_addset(&s, RBT_POSIX_SIG_MAX + 1) == -RBT_EINVAL);
    assert(rbt_posix_sig_delset(&s, -1) == -RBT_EINVAL);
    assert(rbt_posix_sig_ismember(&s, RBT_POSIX_SIG_MAX + 5) == -RBT_EINVAL);

    assert(rbt_posix_sig_addset(&s, RBT_SIGUSR1) == RBT_OK);
    assert(rbt_posix_sig_addset(&s, RBT_SIGSEGV) == RBT_OK);
    assert(rbt_posix_sig_addset(&s, 35) == RBT_OK); /* musl SIGRTMIN */
    assert(rbt_posix_sig_addset(&s, RBT_POSIX_SIG_MAX) == RBT_OK);
    assert(rbt_posix_sig_ismember(&s, RBT_SIGUSR1) == 1);
    assert(rbt_posix_sig_ismember(&s, RBT_SIGSEGV) == 1);
    assert(rbt_posix_sig_ismember(&s, 35) == 1);
    assert(rbt_posix_sig_ismember(&s, RBT_POSIX_SIG_MAX) == 1);
    assert(rbt_posix_sig_ismember(&s, RBT_SIGALRM) == 0);

    assert(rbt_posix_sig_delset(&s, RBT_SIGUSR1) == RBT_OK);
    assert(rbt_posix_sig_ismember(&s, RBT_SIGUSR1) == 0);
    assert(rbt_posix_sig_ismember(&s, RBT_SIGSEGV) == 1);

    assert(rbt_posix_sig_fillset(&s) == RBT_OK);
    for (int sig = RBT_SIG_MIN; sig <= RBT_POSIX_SIG_MAX; sig++) {
        assert(rbt_posix_sig_ismember(&s, sig) == 1);
    }
    assert(s.bits == RBT_SIGSET_ALL_MASK);
}

static void test_sigaction_install_query_replace_and_reject(void) {
    mock_sig_pal_t mock;
    rbt_sig_pal_ops_t ops;
    rbt_posix_sig_ctx_t ctx;
    init_test_ctx(&ctx, &mock, &ops, false);

    /* Reject invalid signal numbers and unknown flags. */
    rbt_posix_sigaction_t act, old;
    memset(&act, 0, sizeof(act));
    act.sa_handler = simple_handler;
    assert(rbt_posix_sig_action(&ctx, 0, &act, NULL) == -RBT_EINVAL);
    assert(rbt_posix_sig_action(&ctx, RBT_POSIX_SIG_MAX + 1, &act, NULL) == -RBT_EINVAL);
    /* RT signal (musl SIGRTMIN = 35) is accepted and tracked purely in user space. */
    assert(rbt_posix_sig_action(&ctx, 35, &act, NULL) == RBT_OK);
    assert(mock.reg_calls == 0);
    assert(rbt_posix_sig_action(&ctx, 35, NULL, &old) == RBT_OK);
    assert(old.sa_handler == simple_handler);
    assert(rbt_posix_sig_action(&ctx, RBT_POSIX_SIG_MAX, &act, NULL) == RBT_OK);
    assert(mock.reg_calls == 0);

    act.sa_flags = 0x00000001U; /* unsupported flag */
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, &act, NULL) == -RBT_EINVAL);
    assert(mock.reg_calls == 0);

    /* Reject catching or ignoring SIGKILL and SIGSTOP; allow SIG_DFL and query. */
    memset(&act, 0, sizeof(act));
    act.sa_handler = simple_handler;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGKILL, &act, NULL) == -RBT_EINVAL);
    assert(rbt_posix_sig_action(&ctx, RBT_SIGSTOP, &act, NULL) == -RBT_EINVAL);
    act.sa_handler = RBT_SIG_IGN;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGKILL, &act, NULL) == -RBT_EINVAL);
    assert(rbt_posix_sig_action(&ctx, RBT_SIGSTOP, &act, NULL) == -RBT_EINVAL);
    act.sa_flags = RBT_SA_SIGINFO;
    act.sa_sigaction = siginfo_rip_rewrite_handler;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGKILL, &act, NULL) == -RBT_EINVAL);
    assert(rbt_posix_sig_action(&ctx, RBT_SIGSTOP, &act, NULL) == -RBT_EINVAL);

    assert(rbt_posix_sig_action(&ctx, RBT_SIGKILL, NULL, &old) == RBT_OK);
    assert(old.sa_handler == RBT_SIG_DFL);
    memset(&act, 0, sizeof(act));
    act.sa_handler = RBT_SIG_DFL;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGSTOP, &act, NULL) == RBT_OK);

    /* Install handler with sa_mask containing SIGKILL/SIGSTOP -> stripped. */
    memset(&act, 0, sizeof(act));
    act.sa_handler = simple_handler;
    assert(rbt_posix_sig_emptyset(&act.sa_mask) == RBT_OK);
    assert(rbt_posix_sig_addset(&act.sa_mask, RBT_SIGUSR2) == RBT_OK);
    assert(rbt_posix_sig_addset(&act.sa_mask, RBT_SIGKILL) == RBT_OK);
    assert(rbt_posix_sig_addset(&act.sa_mask, RBT_SIGSTOP) == RBT_OK);
    act.sa_restorer = dummy_restorer;

    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, &act, &old) == RBT_OK);
    assert(old.sa_handler == RBT_SIG_DFL);
    assert(mock.reg_calls == 1);
    assert(mock.last_reg_sig == RBT_SIGUSR1);
    assert(mock.last_reg_handler == dummy_trampoline);
    assert(mock.last_reg_flags == RBT_SA_SIGINFO);
    assert(mock.last_reg_restorer == dummy_restorer);
    assert(rbt_posix_sig_ismember((const rbt_sigset_t *)&mock.last_reg_mask, RBT_SIGUSR2) == 1);
    assert(rbt_posix_sig_ismember((const rbt_sigset_t *)&mock.last_reg_mask, RBT_SIGKILL) == 0);
    assert(rbt_posix_sig_ismember((const rbt_sigset_t *)&mock.last_reg_mask, RBT_SIGSTOP) == 0);

    /* Query installed handler. */
    memset(&old, 0, sizeof(old));
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, NULL, &old) == RBT_OK);
    assert(old.sa_handler == simple_handler);
    assert(rbt_posix_sig_ismember(&old.sa_mask, RBT_SIGUSR2) == 1);
    assert(rbt_posix_sig_ismember(&old.sa_mask, RBT_SIGKILL) == 0);

    /* Replace with SIG_IGN and verify unregister with PAL. */
    memset(&act, 0, sizeof(act));
    act.sa_handler = RBT_SIG_IGN;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, &act, &old) == RBT_OK);
    assert(old.sa_handler == simple_handler);
    assert(mock.reg_calls == 2);
    assert(mock.last_reg_handler == NULL);

    reset_handler_trace(&ctx);
    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR1) == RBT_OK);
    assert(g_hits == 0);
    assert(ctx.ignored_count == 1);

    /* PAL registration failure must not commit state or clobber oldact. */
    mock.reg_rc = -RBT_EPERM;
    memset(&act, 0, sizeof(act));
    act.sa_handler = simple_handler;
    old.sa_handler = simple_handler;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, &act, &old) == -RBT_EPERM);
    assert(old.sa_handler == simple_handler);
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, NULL, &old) == RBT_OK);
    assert(old.sa_handler == RBT_SIG_IGN);
}

static void test_procmask_pending_and_deferred_delivery(void) {
    mock_sig_pal_t mock;
    rbt_sig_pal_ops_t ops;
    rbt_posix_sig_ctx_t ctx;
    init_test_ctx(&ctx, &mock, &ops, false);
    reset_handler_trace(&ctx);

    rbt_posix_sigaction_t act;
    memset(&act, 0, sizeof(act));
    act.sa_handler = simple_handler;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, &act, NULL) == RBT_OK);
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR2, &act, NULL) == RBT_OK);

    /* Fillset block must never mask SIGKILL or SIGSTOP. */
    rbt_sigset_t set, old, pend;
    assert(rbt_posix_sig_fillset(&set) == RBT_OK);
    assert(rbt_posix_sig_procmask(&ctx, RBT_SIG_SETMASK, &set, &old) == RBT_OK);
    assert(old.bits == 0ULL);
    assert(rbt_posix_sig_procmask(&ctx, RBT_SIG_BLOCK, NULL, &old) == RBT_OK);
    assert(rbt_posix_sig_ismember(&old, RBT_SIGUSR1) == 1);
    assert(rbt_posix_sig_ismember(&old, RBT_SIGKILL) == 0);
    assert(rbt_posix_sig_ismember(&old, RBT_SIGSTOP) == 0);

    /* Raise blocked signals -> latched in pending, not yet delivered. */
    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR1) == RBT_OK);
    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR2) == RBT_OK);
    assert(g_hits == 0);

    assert(rbt_posix_sig_pending(&ctx, &pend) == RBT_OK);
    assert(rbt_posix_sig_ismember(&pend, RBT_SIGUSR1) == 1);
    assert(rbt_posix_sig_ismember(&pend, RBT_SIGUSR2) == 1);

    /* SIGKILL ignores mask and hits default action immediately. */
    assert(rbt_posix_sig_raise(&ctx, RBT_SIGKILL) == RBT_OK);
    assert(ctx.default_action_count == 1);
    assert(ctx.last_default_sig == RBT_SIGKILL);

    /* Unblock only SIGUSR1 -> delivered immediately; SIGUSR2 stays pending. */
    assert(rbt_posix_sig_emptyset(&set) == RBT_OK);
    assert(rbt_posix_sig_addset(&set, RBT_SIGUSR1) == RBT_OK);
    assert(rbt_posix_sig_procmask(&ctx, RBT_SIG_UNBLOCK, &set, NULL) == RBT_OK);
    assert(g_hits == 1);
    assert(g_last_sig == RBT_SIGUSR1);

    assert(rbt_posix_sig_pending(&ctx, &pend) == RBT_OK);
    assert(rbt_posix_sig_ismember(&pend, RBT_SIGUSR1) == 0);
    assert(rbt_posix_sig_ismember(&pend, RBT_SIGUSR2) == 1);

    /* Clear mask with SIG_SETMASK -> SIGUSR2 delivered immediately. */
    assert(rbt_posix_sig_emptyset(&set) == RBT_OK);
    assert(rbt_posix_sig_procmask(&ctx, RBT_SIG_SETMASK, &set, NULL) == RBT_OK);
    assert(g_hits == 2);
    assert(g_last_sig == RBT_SIGUSR2);

    assert(rbt_posix_sig_pending(&ctx, &pend) == RBT_OK);
    assert(pend.bits == 0ULL);

    /* Invalid `how` value rejected. */
    assert(rbt_posix_sig_procmask(&ctx, 99, &set, NULL) == -RBT_EINVAL);
}

static void test_sa_siginfo_and_ucontext_rip_rewrite(void) {
    mock_sig_pal_t mock;
    rbt_sig_pal_ops_t ops;
    rbt_posix_sig_ctx_t ctx;
    init_test_ctx(&ctx, &mock, &ops, true);
    reset_handler_trace(&ctx);

    rbt_posix_sigaction_t act;
    memset(&act, 0, sizeof(act));
    act.sa_flags = RBT_SA_SIGINFO;
    act.sa_sigaction = siginfo_rip_rewrite_handler;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGSEGV, &act, NULL) == RBT_OK);

    rbt_siginfo_t info;
    memset(&info, 0, sizeof(info));
    info.si_signo = RBT_SIGSEGV;
    info.si_tid = 101;
    info.si_addr = 0xDEADBEEF0000ULL;

    rbt_ucontext_t uctx;
    memset(&uctx, 0, sizeof(uctx));
    uctx.magic = RBT_UCONTEXT_MAGIC;
    uctx.version = RBT_UCONTEXT_VERSION;
    uctx.signo = RBT_SIGSEGV;
    uctx.rip = 0x0000000000401000ULL;
    uctx.fault_addr = info.si_addr;

    assert(rbt_posix_sig_dispatch(&ctx, RBT_SIGSEGV, &info, &uctx) == RBT_OK);
    assert(g_hits == 1);
    assert(g_last_sig == RBT_SIGSEGV);
    assert(g_last_addr == 0xDEADBEEF0000ULL);
    assert(g_last_tid == 101);
    assert(uctx.rip == 0x0000000000401004ULL);
    assert(uctx.rax == 0xCAFEBABEULL);

    /* auto_sigreturn invoked with the modified ucontext_t. */
    assert(mock.sigreturn_calls == 1);
    assert(mock.last_sigreturn_rip == 0x0000000000401004ULL);
    assert(ctx.sigreturn_count == 1);
}

static void test_sa_resethand(void) {
    mock_sig_pal_t mock;
    rbt_sig_pal_ops_t ops;
    rbt_posix_sig_ctx_t ctx;
    init_test_ctx(&ctx, &mock, &ops, false);
    reset_handler_trace(&ctx);

    rbt_posix_sigaction_t act, cur;
    memset(&act, 0, sizeof(act));
    act.sa_handler = simple_handler;
    act.sa_flags = RBT_SA_RESETHAND;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, &act, NULL) == RBT_OK);

    /* First delivery runs handler and resets disposition to SIG_DFL. */
    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR1) == RBT_OK);
    assert(g_hits == 1);
    assert(ctx.default_action_count == 0);

    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, NULL, &cur) == RBT_OK);
    assert(cur.sa_handler == RBT_SIG_DFL);
    assert(cur.sa_flags == 0U);

    /* Second delivery executes default action rather than handler. */
    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR1) == RBT_OK);
    assert(g_hits == 1);
    assert(ctx.default_action_count == 1);
    assert(ctx.last_default_sig == RBT_SIGUSR1);
}

static void test_masked_reentrancy_vs_sa_nodefer(void) {
    mock_sig_pal_t mock;
    rbt_sig_pal_ops_t ops;
    rbt_posix_sig_ctx_t ctx;
    init_test_ctx(&ctx, &mock, &ops, false);

    /* Default (no SA_NODEFER): signal masked during handler execution. */
    reset_handler_trace(&ctx);
    rbt_posix_sigaction_t act;
    memset(&act, 0, sizeof(act));
    act.sa_handler = reentrant_handler;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, &act, NULL) == RBT_OK);

    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR1) == RBT_OK);
    assert(g_max_depth == 1);
    assert(g_saw_pending_inside == 1);
    assert(g_hits == 2); /* deferred signal drained after outer handler returned */

    rbt_sigset_t pend;
    assert(rbt_posix_sig_pending(&ctx, &pend) == RBT_OK);
    assert(pend.bits == 0ULL);

    /* With SA_NODEFER: inner raise reenters immediately (depth == 2). */
    reset_handler_trace(&ctx);
    memset(&act, 0, sizeof(act));
    act.sa_handler = reentrant_handler;
    act.sa_flags = RBT_SA_NODEFER;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR1, &act, NULL) == RBT_OK);

    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR1) == RBT_OK);
    assert(g_max_depth == 2);
    assert(g_saw_pending_inside == 0);
    assert(g_hits == 2);
}

static void test_sigaltstack_validation_and_onstack_flag(void) {
    mock_sig_pal_t mock;
    rbt_sig_pal_ops_t ops;
    rbt_posix_sig_ctx_t ctx;
    init_test_ctx(&ctx, &mock, &ops, false);
    reset_handler_trace(&ctx);

    static uint8_t alt_buf[RBT_SIGSTKSZ];
    rbt_stack_t ss, old;

    /* Initial state is SS_DISABLE. */
    assert(rbt_posix_sig_altstack(&ctx, NULL, &old) == RBT_OK);
    assert(old.ss_flags == RBT_SS_DISABLE);

    /* Reject undersized stack, NULL sp, and invalid flags (caller setting SS_ONSTACK). */
    ss.ss_sp = alt_buf;
    ss.ss_size = RBT_MINSIGSTKSZ - 1U;
    ss.ss_flags = 0U;
    assert(rbt_posix_sig_altstack(&ctx, &ss, NULL) == -RBT_EINVAL);

    ss.ss_sp = NULL;
    ss.ss_size = RBT_SIGSTKSZ;
    ss.ss_flags = 0U;
    assert(rbt_posix_sig_altstack(&ctx, &ss, NULL) == -RBT_EINVAL);

    ss.ss_sp = alt_buf;
    ss.ss_size = RBT_SIGSTKSZ;
    ss.ss_flags = RBT_SS_ONSTACK;
    assert(rbt_posix_sig_altstack(&ctx, &ss, NULL) == -RBT_EINVAL);

    /* Valid altstack registration. */
    ss.ss_sp = alt_buf;
    ss.ss_size = sizeof(alt_buf);
    ss.ss_flags = 0U;
    assert(rbt_posix_sig_altstack(&ctx, &ss, &old) == RBT_OK);
    assert(old.ss_flags == RBT_SS_DISABLE);

    /* Dispatch with SA_ONSTACK activates SS_ONSTACK and rejects modification. */
    rbt_posix_sigaction_t act;
    memset(&act, 0, sizeof(act));
    act.sa_handler = altstack_probe_handler;
    act.sa_flags = RBT_SA_ONSTACK;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGUSR2, &act, NULL) == RBT_OK);

    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR2) == RBT_OK);
    assert(g_hits == 1);
    assert(g_saw_onstack_inside == 1);
    assert(g_altstack_eperm_inside == 1);
    assert(ctx.altstack_entries == 1);
    assert((ctx.last_dispatch_rsp & 15ULL) == 0ULL);
    assert(ctx.last_dispatch_rsp >= (uint64_t)(uintptr_t)alt_buf);
    assert(ctx.last_dispatch_rsp <= (uint64_t)(uintptr_t)(alt_buf + sizeof(alt_buf)));

    /* SS_ONSTACK cleared after handler returns. */
    assert(rbt_posix_sig_altstack(&ctx, NULL, &old) == RBT_OK);
    assert(old.ss_flags == 0U);
    assert(old.ss_sp == alt_buf);

    /* SS_DISABLE clears active altstack. */
    ss.ss_sp = NULL;
    ss.ss_size = 0U;
    ss.ss_flags = RBT_SS_DISABLE;
    assert(rbt_posix_sig_altstack(&ctx, &ss, &old) == RBT_OK);
    assert(old.ss_sp == alt_buf);
    assert(ctx.altstack.ss_flags == RBT_SS_DISABLE);

    /* Dispatch after disable does not enter altstack. */
    reset_handler_trace(&ctx);
    assert(rbt_posix_sig_raise(&ctx, RBT_SIGUSR2) == RBT_OK);
    assert(g_hits == 1);
    assert(g_saw_onstack_inside == 0);
}

static void test_thread_kill_and_cross_sandbox_eperm(void) {
    mock_sig_pal_t mock;
    rbt_sig_pal_ops_t ops;
    rbt_posix_sig_ctx_t ctx;
    init_test_ctx(&ctx, &mock, &ops, false);

    /* Invalid args. */
    assert(rbt_posix_sig_thread_kill(&ctx, 0, RBT_SIGUSR1) == -RBT_EINVAL);
    assert(rbt_posix_sig_thread_kill(&ctx, -5, RBT_SIGUSR1) == -RBT_EINVAL);
    assert(rbt_posix_sig_thread_kill(&ctx, 102, RBT_POSIX_SIG_MAX + 1) == -RBT_EINVAL);

    /* Same-sandbox liveness probe (sig == 0) and signal send succeed. */
    assert(rbt_posix_sig_thread_kill(&ctx, 102, 0) == RBT_OK);
    assert(mock.thread_sig_calls == 1);
    assert(mock.last_target_tid == 102);
    assert(mock.last_thread_sig == 0);

    assert(rbt_posix_sig_thread_kill(&ctx, 105, RBT_SIGUSR1) == RBT_OK);
    assert(mock.thread_sig_calls == 2);
    assert(mock.last_target_tid == 105);
    assert(mock.last_thread_sig == RBT_SIGUSR1);

    /* Cross-sandbox thread ID returns -1 with errno=RBT_EPERM -> propagated as -RBT_EPERM. */
    assert(rbt_posix_sig_thread_kill(&ctx, 999, RBT_SIGUSR1) == -RBT_EPERM);
    assert(mock.thread_sig_calls == 3);

    /* Direct negative -RBT_EPERM return from PAL op also propagates. */
    mock.thread_sig_rc = -RBT_EPERM;
    assert(rbt_posix_sig_thread_kill(&ctx, 102, RBT_SIGUSR1) == -RBT_EPERM);

    /* Missing PAL op returns -RBT_ENOSYS. */
    rbt_posix_sig_ctx_t bare;
    assert(rbt_posix_sig_init(&bare, NULL) == RBT_OK);
    assert(rbt_posix_sig_thread_kill(&bare, 102, RBT_SIGUSR1) == -RBT_ENOSYS);
}

static void test_sigreturn_error_propagation(void) {
    mock_sig_pal_t mock;
    rbt_sig_pal_ops_t ops;
    rbt_posix_sig_ctx_t ctx;
    init_test_ctx(&ctx, &mock, &ops, true);
    reset_handler_trace(&ctx);

    rbt_posix_sigaction_t act;
    memset(&act, 0, sizeof(act));
    act.sa_handler = simple_handler;
    assert(rbt_posix_sig_action(&ctx, RBT_SIGALRM, &act, NULL) == RBT_OK);

    rbt_ucontext_t uctx;
    memset(&uctx, 0, sizeof(uctx));
    uctx.magic = RBT_UCONTEXT_MAGIC;
    uctx.version = RBT_UCONTEXT_VERSION;
    uctx.signo = RBT_SIGALRM;
    uctx.rip = 0x5000ULL;

    mock.sigreturn_rc = -RBT_EINVAL;
    assert(rbt_posix_sig_dispatch(&ctx, RBT_SIGALRM, NULL, &uctx) == -RBT_EINVAL);
    assert(mock.sigreturn_calls == 1);
    assert(mock.last_sigreturn_rip == 0x5000ULL);
    assert(g_hits == 1);
}

int main(void) {
    RUN_TEST(test_sigset_ops);
    RUN_TEST(test_sigaction_install_query_replace_and_reject);
    RUN_TEST(test_procmask_pending_and_deferred_delivery);
    RUN_TEST(test_sa_siginfo_and_ucontext_rip_rewrite);
    RUN_TEST(test_sa_resethand);
    RUN_TEST(test_masked_reentrancy_vs_sa_nodefer);
    RUN_TEST(test_sigaltstack_validation_and_onstack_flag);
    RUN_TEST(test_thread_kill_and_cross_sandbox_eperm);
    RUN_TEST(test_sigreturn_error_propagation);
    printf("All %d POSIX signal wrapper tests passed.\n", g_passed);
    return 0;
}
