/* Minimal freestanding x86-64 entry stub for musl 1.2.5 ring-3 guests on rbt-os.
 *
 * Constructs a contiguous {argc, argv[], envp[], auxv[]} vector (without
 * relying on a Linux kernel-provided stack frame or %fs TLS), then invokes
 * musl's __libc_start_main(), which initializes TLS via
 * rbt_musl_syscall(SYS_arch_prctl, ARCH_SET_FS, ...), runs _init() (which
 * binds the default capability-scoped rbt_pal backend unless overridden by a
 * strong rbt_musl_ring3_bind() symbol), calls main(), and exits via
 * rbt_musl_syscall(SYS_exit_group, ...).
 */
#include <stddef.h>
#include <stdint.h>

#include "rbt_musl_bridge.h"

extern int main(int argc, char **argv, char **envp);
extern int __libc_start_main(
    int (*main_fn)(int, char **, char **),
    int argc,
    char **argv,
    void (*init_fn)(void),
    void (*fini_fn)(void),
    void (*ldso_fini_fn)(void));

/* Override this weak function by linking a tiny args .o to pass custom
 * argv (e.g. {"python3", "-I", "-S", "-c", "...", NULL}) to unmodified
 * upstream binaries without patching their source code. Using a weak
 * function (rather than a weak const int) prevents GCC -O2 from
 * constant-folding argc to 1 inside rbt_musl_crt_start().
 */
static const char *const g_rbt_fallback_argv[] = {
    "rbt-guest",
    NULL
};

__attribute__((weak, noinline)) int rbt_musl_get_argv(const char *const **out_argv) {
    if (out_argv != NULL) {
        *out_argv = g_rbt_fallback_argv;
    }
    return 1;
}

#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
static rbt_posix_ctx_t        g_rbt_default_posix;
static rbt_posix_sig_ctx_t    g_rbt_default_sig;
static rbt_pal_vfs_adapter_t  g_rbt_default_vfs;
static rbt_pal_log_sink_t     g_rbt_default_log;
static int                    g_rbt_default_bound;
#endif

__attribute__((weak)) void rbt_musl_ring3_bind(void) {
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    if (g_rbt_default_bound) {
        return;
    }
    const rbt_pal_backend_t *pal = rbt_pal_default_backend();
    if (pal == NULL) {
        return;
    }
    g_rbt_default_bound = 1;

    /* First bind the PAL backend so calloc() inside rbt_posix_attach_stdio()
     * and rbt_posix_mount_pal_vfs() can allocate pages via rbt_musl_syscall().
     */
    rbt_musl_bridge_cfg_t bcfg;
    bcfg.posix = NULL;
    bcfg.net = NULL;
    bcfg.sig = NULL;
    bcfg.pal = pal;
    bcfg.mem = NULL;
    bcfg.pid = 1;
    bcfg.ppid = 0;
    bcfg.tid = 1;
    bcfg.uid = 1000U;
    bcfg.gid = 1000U;
    bcfg.umask = 022U;
    rbt_musl_bridge_init(&bcfg);

    g_rbt_default_log.pal = pal;
    g_rbt_default_log.log_cap = RBT_PAL_LOG_CAP_DEFAULT;

    rbt_posix_cfg_t pcfg;
    pcfg.stdio_ops = rbt_pal_log_stdio_ops();
    pcfg.stdio_user = &g_rbt_default_log;
    pcfg.socket_ops = NULL;
    pcfg.socket_user = NULL;
    pcfg.clock_now_ns = rbt_pal_adapter_clock_now_ns;
    pcfg.clock_user = (void *)pal;
    pcfg.sleep_ns = NULL;
    pcfg.sleep_user = NULL;
    pcfg.spawn = NULL;
    pcfg.spawn_user = NULL;

    if (rbt_posix_init(&g_rbt_default_posix, &pcfg) == 0) {
        (void)rbt_posix_attach_stdio(&g_rbt_default_posix, 0, RBT_O_RDONLY);
        (void)rbt_posix_attach_stdio(&g_rbt_default_posix, 1, RBT_O_WRONLY);
        (void)rbt_posix_attach_stdio(&g_rbt_default_posix, 2, RBT_O_WRONLY);
        if (rbt_pal_vfs_adapter_init(&g_rbt_default_vfs, pal, RBT_PAL_VFS_CAP_DEFAULT) == 0) {
            (void)rbt_posix_mount_pal_vfs(&g_rbt_default_posix, "/", false, &g_rbt_default_vfs);
        }
    }

    rbt_posix_sig_cfg_t scfg;
    scfg.pal = rbt_posix_sig_default_ops();
    scfg.kernel_trampoline = NULL;
    scfg.self_tid = 1;
    scfg.auto_sigreturn = true;
    (void)rbt_posix_sig_init(&g_rbt_default_sig, &scfg);

    bcfg.posix = &g_rbt_default_posix;
    bcfg.sig = &g_rbt_default_sig;
    rbt_musl_bridge_init(&bcfg);
#endif
}

__attribute__((weak)) void _init(void) {
    rbt_musl_ring3_bind();
}

__attribute__((weak)) void _fini(void) {}

static unsigned char g_rbt_aux_random[16] = {
    0x72, 0x62, 0x74, 0x2d, 0x6d, 0x75, 0x73, 0x6c,
    0x31, 0x2e, 0x32, 0x2e, 0x35, 0x2d, 0x6f, 0x73
};

#define RBT_MAX_INIT_ARGS 32
static long g_rbt_init_vec[1 + RBT_MAX_INIT_ARGS + 1 + 1 + 14];

void __attribute__((used, noreturn)) rbt_musl_crt_start(void) {
    const char *const *default_argv = g_rbt_fallback_argv;
    int argc = rbt_musl_get_argv(&default_argv);
    if (argc < 0 || default_argv == NULL) {
        argc = 0;
    }
    if (argc > RBT_MAX_INIT_ARGS) {
        argc = RBT_MAX_INIT_ARGS;
    }

    size_t k = 0U;
    g_rbt_init_vec[k++] = (long)argc;
    char **argv_ptr = (char **)&g_rbt_init_vec[k];
    for (int i = 0; i < argc; i++) {
        g_rbt_init_vec[k++] = (long)(uintptr_t)default_argv[i];
    }
    g_rbt_init_vec[k++] = 0L;                           /* argv[argc] = NULL */
    g_rbt_init_vec[k++] = 0L;                           /* envp[0] = NULL */
    g_rbt_init_vec[k++] = 6L;                           /* AT_PAGESZ */
    g_rbt_init_vec[k++] = 4096L;
    g_rbt_init_vec[k++] = 11L;                          /* AT_UID */
    g_rbt_init_vec[k++] = 1000L;
    g_rbt_init_vec[k++] = 12L;                          /* AT_EUID */
    g_rbt_init_vec[k++] = 1000L;
    g_rbt_init_vec[k++] = 13L;                          /* AT_GID */
    g_rbt_init_vec[k++] = 1000L;
    g_rbt_init_vec[k++] = 14L;                          /* AT_EGID */
    g_rbt_init_vec[k++] = 1000L;
    g_rbt_init_vec[k++] = 25L;                          /* AT_RANDOM */
    g_rbt_init_vec[k++] = (long)(uintptr_t)g_rbt_aux_random;
    g_rbt_init_vec[k++] = 0L;                           /* AT_NULL */
    g_rbt_init_vec[k++] = 0L;

    __libc_start_main(main, argc, argv_ptr, _init, _fini, NULL);
    for (;;) {
        __asm__ volatile("ud2");
    }
}

__attribute__((naked, noreturn)) void _start(void) {
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call rbt_musl_crt_start\n"
        "ud2\n");
}
