/* Freestanding ring-3 smoke guest for rbt-posix-libc on rbt-os UserProcess.
 *
 * Linked with rbt_crt0.c (sets up %fs TLS and invokes main), rbt_freestanding.c,
 * rbt_pal.c, rbt_posix.c, rbt_posix_pal_adapter.c, rbt_dl.c, rbt_dl_pal.c, and
 * rbt_posix_sig.c. Zero hosted libc dependencies, zero Linux syscalls.
 */
#include "../dotnet-pal/rbt_pal.h"
#include "rbt_dl.h"
#include "rbt_dl_pal.h"
#include "rbt_posix.h"
#include "rbt_posix_pal_adapter.h"
#include "rbt_posix_sig.h"

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

/* All large contexts live in .bss to stay well within the 16 KiB ring-3 stack. */
static rbt_posix_sig_ctx_t g_sig_ctx;
static rbt_posix_ctx_t     g_posix_ctx;
static rbt_pal_log_sink_t  g_log_sink;
static rbt_dl_pal_ctx_t    g_dl_pal_ctx;
static rbt_dl_ctx_t        g_dl_ctx;
static _Alignas(16) uint8_t g_altstack[RBT_SIGSTKSZ];

static volatile int32_t  g_sig_caught_count;
static volatile int32_t  g_sig_last_signo;
static volatile uint32_t g_sig_last_on_altstack;

static size_t guest_strlen(const char *s) {
    size_t n = 0U;
    while (s[n] != '\0') {
        n++;
    }
    return n;
}

static int guest_memcmp(const void *a, const void *b, size_t n) {
    const uint8_t *pa = (const uint8_t *)a;
    const uint8_t *pb = (const uint8_t *)b;
    for (size_t i = 0U; i < n; i++) {
        if (pa[i] != pb[i]) {
            return (int)pa[i] - (int)pb[i];
        }
    }
    return 0;
}

static void guest_log(const char *msg) {
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, msg, guest_strlen(msg));
}

static int guest_fail(const char *msg, int code) {
    guest_log("[POSIX-GUEST] FAIL: ");
    guest_log(msg);
    guest_log("\n");
    return code;
}

static void guest_sig_trampoline(int32_t sig,
                                 const rbt_siginfo_t *info,
                                 rbt_ucontext_t *uctx) {
    (void)rbt_posix_sig_dispatch(&g_sig_ctx, (int)sig, info, uctx);
}

static void guest_sigusr1_handler(int signo,
                                  const rbt_siginfo_t *info,
                                  rbt_ucontext_t *uctx) {
    (void)info;
    (void)uctx;
    g_sig_last_signo = (int32_t)signo;
    g_sig_last_on_altstack = g_sig_ctx.on_altstack ? 1U : 0U;
    g_sig_caught_count++;
}

static int test_signals(void) {
    rbt_posix_sig_cfg_t cfg;
    cfg.pal = NULL; /* default rbt_pal_* ops */
    cfg.kernel_trampoline = guest_sig_trampoline;
    cfg.self_tid = 1;
    cfg.auto_sigreturn = false;

    if (rbt_posix_sig_init(&g_sig_ctx, &cfg) != RBT_OK) {
        return guest_fail("sig_init", 10);
    }

    rbt_sigset_t set;
    rbt_sigset_t pend;
    rbt_sigset_t old_mask;
    if (rbt_posix_sig_emptyset(&set) != RBT_OK) {
        return guest_fail("sig_emptyset", 11);
    }
    if (rbt_posix_sig_addset(&set, RBT_SIGUSR1) != RBT_OK) {
        return guest_fail("sig_addset", 12);
    }
    if (rbt_posix_sig_ismember(&set, RBT_SIGUSR1) != 1) {
        return guest_fail("sig_ismember", 13);
    }

    rbt_stack_t ss;
    rbt_stack_t old_ss;
    ss.ss_sp = g_altstack;
    ss.ss_flags = 0U;
    ss.ss_size = sizeof(g_altstack);
    if (rbt_posix_sig_altstack(&g_sig_ctx, &ss, &old_ss) != RBT_OK) {
        return guest_fail("sig_altstack", 14);
    }
    if ((old_ss.ss_flags & RBT_SS_DISABLE) == 0U) {
        return guest_fail("sig_altstack_old_disabled", 15);
    }

    rbt_posix_sigaction_t act;
    rbt_posix_sigaction_t old_act;
    act.sa_handler = RBT_SIG_DFL;
    act.sa_sigaction = guest_sigusr1_handler;
    (void)rbt_posix_sig_emptyset(&act.sa_mask);
    act.sa_flags = RBT_SA_SIGINFO | RBT_SA_ONSTACK;
    act.sa_restorer = NULL;

    if (rbt_posix_sig_action(&g_sig_ctx, RBT_SIGUSR1, &act, &old_act) != RBT_OK) {
        return guest_fail("sig_action_usr1", 16);
    }
    if (rbt_posix_sig_action(&g_sig_ctx, RBT_SIGKILL, &act, NULL) != -RBT_EINVAL) {
        return guest_fail("sig_action_sigkill_reject", 17);
    }

    if (rbt_posix_sig_procmask(&g_sig_ctx, RBT_SIG_BLOCK, &set, &old_mask) != RBT_OK) {
        return guest_fail("sig_procmask_block", 18);
    }

    g_sig_caught_count = 0;
    g_sig_last_signo = 0;
    g_sig_last_on_altstack = 0U;

    if (rbt_posix_sig_raise(&g_sig_ctx, RBT_SIGUSR1) != RBT_OK) {
        return guest_fail("sig_raise_blocked", 19);
    }
    if (g_sig_caught_count != 0) {
        return guest_fail("sig_delivered_while_blocked", 20);
    }
    if (rbt_posix_sig_pending(&g_sig_ctx, &pend) != RBT_OK ||
        rbt_posix_sig_ismember(&pend, RBT_SIGUSR1) != 1) {
        return guest_fail("sig_pending_missing", 21);
    }

    if (rbt_posix_sig_procmask(&g_sig_ctx, RBT_SIG_UNBLOCK, &set, NULL) != RBT_OK) {
        return guest_fail("sig_procmask_unblock", 22);
    }
    if (g_sig_caught_count != 1 ||
        g_sig_last_signo != RBT_SIGUSR1 ||
        g_sig_last_on_altstack != 1U ||
        g_sig_ctx.altstack_entries != 1U) {
        return guest_fail("sig_delivery_mismatch", 23);
    }
    if (rbt_posix_sig_pending(&g_sig_ctx, &pend) != RBT_OK ||
        rbt_posix_sig_ismember(&pend, RBT_SIGUSR1) != 0) {
        return guest_fail("sig_pending_not_cleared", 24);
    }
    return 0;
}

static int test_posix_adapter_tmpfs(void) {
    const rbt_pal_backend_t *backend = rbt_pal_default_backend();
    if (backend == NULL) {
        return guest_fail("pal_default_backend_null", 30);
    }
    if (rbt_pal_err_to_posix(RBT_EREVOKED) != EPERM) {
        return guest_fail("pal_err_to_posix", 31);
    }

    g_log_sink.pal = backend;
    g_log_sink.log_cap = RBT_PAL_LOG_CAP_DEFAULT;

    rbt_posix_cfg_t cfg = {
        .stdio_ops = rbt_pal_log_stdio_ops(),
        .stdio_user = &g_log_sink,
        .socket_ops = NULL,
        .socket_user = NULL,
        .clock_now_ns = rbt_pal_adapter_clock_now_ns,
        .clock_user = (void *)backend,
        .sleep_ns = NULL,
        .sleep_user = NULL,
        .spawn = NULL,
        .spawn_user = NULL,
    };

    if (rbt_posix_init(&g_posix_ctx, &cfg) != 0) {
        return guest_fail("posix_init", 32);
    }
    if (rbt_vfs_mount_tmpfs(&g_posix_ctx, "/tmp", 64U * 1024U) != 0) {
        return guest_fail("mount_tmpfs", 33);
    }

    int fd = rbt_posix_open(&g_posix_ctx,
                            "/tmp/smoke.txt",
                            RBT_O_CREAT | RBT_O_RDWR | RBT_O_TRUNC,
                            0644U);
    if (fd < 0) {
        return guest_fail("tmpfs_open", 34);
    }

    static const char payload[] = "rbt-posix-guest-ok";
    const size_t payload_len = sizeof(payload) - 1U;

    if (rbt_posix_write(&g_posix_ctx, fd, payload, payload_len) != (int64_t)payload_len) {
        (void)rbt_posix_close(&g_posix_ctx, fd);
        return guest_fail("tmpfs_write", 35);
    }

    rbt_stat_t st;
    if (rbt_posix_fstat(&g_posix_ctx, fd, &st) != 0 ||
        (st.st_mode & RBT_S_IFMT) != RBT_S_IFREG ||
        st.st_size != (int64_t)payload_len) {
        (void)rbt_posix_close(&g_posix_ctx, fd);
        return guest_fail("tmpfs_fstat", 36);
    }

    if (rbt_posix_lseek(&g_posix_ctx, fd, 0, RBT_SEEK_SET) != 0) {
        (void)rbt_posix_close(&g_posix_ctx, fd);
        return guest_fail("tmpfs_lseek", 37);
    }

    char buf[32];
    int64_t nread = rbt_posix_read(&g_posix_ctx, fd, buf, sizeof(buf));
    if (nread != (int64_t)payload_len || guest_memcmp(buf, payload, payload_len) != 0) {
        (void)rbt_posix_close(&g_posix_ctx, fd);
        return guest_fail("tmpfs_read_verify", 38);
    }

    if (rbt_posix_close(&g_posix_ctx, fd) != 0) {
        return guest_fail("tmpfs_close", 39);
    }
    return 0;
}

static int test_dl_pal(void) {
    if (rbt_dl_pal_init(&g_dl_pal_ctx, &g_posix_ctx, NULL, NULL, "/usr/lib") != RBT_DL_OK) {
        return guest_fail("dl_pal_init", 50);
    }
    rbt_dl_ops_t ops = rbt_dl_pal_ops(&g_dl_pal_ctx);
    if (rbt_dl_init(&g_dl_ctx, &ops, NULL, 0U) != RBT_DL_OK) {
        return guest_fail("dl_init", 51);
    }

    static const char *const bad_sonames[] = {
        "../escape.so",
        "/etc/passwd",
        "sub//dup.so",
        "sub\\win.so",
        "./dot.so",
        "",
        NULL,
    };
    for (size_t i = 0U; i < sizeof(bad_sonames) / sizeof(bad_sonames[0]); i++) {
        if (rbt_dl_open(&g_dl_ctx, bad_sonames[i]) != NULL) {
            return guest_fail("dl_open_bad_soname_accepted", 52);
        }
        if (rbt_dl_error(&g_dl_ctx) == NULL) {
            return guest_fail("dl_open_bad_soname_no_error", 53);
        }
    }
    return 0;
}

int main(void) {
    int rc = test_signals();
    if (rc != 0) {
        return rc;
    }
    rc = test_posix_adapter_tmpfs();
    if (rc != 0) {
        return rc;
    }
    rc = test_dl_pal();
    if (rc != 0) {
        return rc;
    }
    guest_log("[POSIX-GUEST] PASS sig=1 fs=1 dl=1\n");
    return 0;
}
