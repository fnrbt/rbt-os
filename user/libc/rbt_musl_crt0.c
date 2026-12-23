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
#include "rbt_musl_dl.h"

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
#define RBT_PKG_INDEX_HASH_HI 0x52504B3149445831ULL /* "RPK1IDX1" */
#define RBT_PKG_INDEX_HASH_LO 0x0000000000000001ULL
#define RBT_PKG_INDEX_MAX_BUF 65536U

static rbt_posix_ctx_t        g_rbt_default_posix;
static rbt_posix_sig_ctx_t    g_rbt_default_sig;
static rbt_pal_vfs_adapter_t  g_rbt_default_vfs;
static rbt_pal_pkg_adapter_t  g_rbt_default_pkg;
static rbt_pal_log_sink_t     g_rbt_default_log;
static uint8_t                g_rbt_pkg_idx_buf[RBT_PKG_INDEX_MAX_BUF];
static int                    g_rbt_default_bound;

static uint32_t rbt_crt_u32_le(const uint8_t *p) {
    return ((uint32_t)p[0]) |
           ((uint32_t)p[1] << 8U) |
           ((uint32_t)p[2] << 16U) |
           ((uint32_t)p[3] << 24U);
}

static uint64_t rbt_crt_u64_le(const uint8_t *p) {
    return ((uint64_t)rbt_crt_u32_le(p)) |
           ((uint64_t)rbt_crt_u32_le(p + 4U) << 32U);
}

static void rbt_crt_mount_pkg(rbt_posix_ctx_t *posix, const rbt_pal_backend_t *pal) {
    if (rbt_pal_pkg_adapter_init(&g_rbt_default_pkg, pal, RBT_PAL_PKG_CAP_DEFAULT) != 0) {
        return;
    }

    if (pal->pkg_open_asset != NULL && pal->pkg_read_asset != NULL && pal->pkg_close_asset != NULL) {
        uint64_t idx_size = 0ULL;
        int64_t h = pal->pkg_open_asset(pal->user, RBT_PAL_PKG_CAP_DEFAULT,
                                        RBT_PKG_INDEX_HASH_HI, RBT_PKG_INDEX_HASH_LO,
                                        &idx_size);
        if (h > 0) {
            if (idx_size >= 8ULL && idx_size <= (uint64_t)sizeof(g_rbt_pkg_idx_buf)) {
                size_t got = 0U;
                size_t want = (size_t)idx_size;
                while (got < want) {
                    int64_t n = pal->pkg_read_asset(pal->user, h, (uint64_t)got,
                                                    g_rbt_pkg_idx_buf + got, want - got);
                    if (n <= 0) {
                        break;
                    }
                    got += (size_t)n;
                }
                if (got == want &&
                    g_rbt_pkg_idx_buf[0] == (uint8_t)'R' &&
                    g_rbt_pkg_idx_buf[1] == (uint8_t)'P' &&
                    g_rbt_pkg_idx_buf[2] == (uint8_t)'K' &&
                    g_rbt_pkg_idx_buf[3] == (uint8_t)'I') {
                    uint32_t count = rbt_crt_u32_le(g_rbt_pkg_idx_buf + 4U);
                    if (count <= RBT_PAL_PKG_MAX_ASSETS) {
                        size_t pos = 8U;
                        for (uint32_t i = 0U; i < count; i++) {
                            if (pos + 4U > want) {
                                break;
                            }
                            uint32_t plen = rbt_crt_u32_le(g_rbt_pkg_idx_buf + pos);
                            pos += 4U;
                            if (plen == 0U || plen >= RBT_POSIX_PATH_MAX || pos + plen + 24U > want) {
                                break;
                            }
                            char rel_path[RBT_POSIX_PATH_MAX];
                            for (uint32_t k = 0U; k < plen; k++) {
                                rel_path[k] = (char)g_rbt_pkg_idx_buf[pos + k];
                            }
                            rel_path[plen] = '\0';
                            pos += plen;
                            uint64_t hi = rbt_crt_u64_le(g_rbt_pkg_idx_buf + pos);
                            uint64_t lo = rbt_crt_u64_le(g_rbt_pkg_idx_buf + pos + 8U);
                            pos += 24U; /* hi + lo + size */
                            (void)rbt_pal_pkg_adapter_register(&g_rbt_default_pkg, rel_path, hi, lo);
                        }
                    }
                }
            }
            (void)pal->pkg_close_asset(pal->user, h);
        }
    }

    (void)rbt_posix_mount_pal_pkg(posix, "/pkg", &g_rbt_default_pkg);
}
#endif

#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
static void rbt_crt_sleep_ns(void *user, uint64_t ns) {
    (void)user;
    if (ns == 0ULL) {
        return;
    }
    uint32_t dummy = 0U;
    uint64_t saved = 0ULL;
    __asm__ volatile ("movq %%fs:8, %0" : "=r"(saved));
    (void)rbt_pal_futex_wait(&dummy, 0U, ns);
    __asm__ volatile ("movq %0, %%fs:8" : : "r"(saved) : "memory");
}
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
    pcfg.sleep_ns = rbt_crt_sleep_ns;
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
        rbt_crt_mount_pkg(&g_rbt_default_posix, pal);
        (void)rbt_musl_dl_bind(&g_rbt_default_posix, pal, NULL, NULL);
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
    rbt_musl_bridge_probe_pipe(RBT_PAL_PIPE_CAP_DEFAULT);
#endif
}

__attribute__((weak)) void _init(void) {
    rbt_musl_ring3_bind();
    /* Note: musl's __libc_start_init() runs [__init_array_start, __init_array_end)
     * immediately after calling _init(), so constructors must NOT be invoked here.
     */
}

__attribute__((weak)) void _fini(void) {}

/* Satisfy hidden __dso_handle referenced by C++ / .NET NativeAOT __cxa_atexit
 * registrations inside .init_array constructors.
 */
__attribute__((weak, visibility("hidden"))) void *__dso_handle = (void *)0;

/* Optional mapped ELF64 header (provided by rbt-posix.ld FILEHDR PHDRS).
 * Exposing AT_PHDR/AT_PHENT/AT_PHNUM allows musl's __init_tls() to locate
 * PT_TLS and initialize thread-local storage (e.g. .NET NativeAOT).
 */
extern const unsigned char __ehdr_start[] __attribute__((weak));

static uint16_t rbt_crt_u16_le(const uint8_t *p) {
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8U));
}

static uint64_t rbt_crt_ehdr_u64_le(const uint8_t *p) {
    uint64_t lo = (uint64_t)p[0] |
                  ((uint64_t)p[1] << 8U) |
                  ((uint64_t)p[2] << 16U) |
                  ((uint64_t)p[3] << 24U);
    uint64_t hi = (uint64_t)p[4] |
                  ((uint64_t)p[5] << 8U) |
                  ((uint64_t)p[6] << 16U) |
                  ((uint64_t)p[7] << 24U);
    return lo | (hi << 32U);
}

static unsigned char g_rbt_aux_random[16] = {
    0x72, 0x62, 0x74, 0x2d, 0x6d, 0x75, 0x73, 0x6c,
    0x31, 0x2e, 0x32, 0x2e, 0x35, 0x2d, 0x6f, 0x73
};

#define RBT_MAX_INIT_ARGS 32
static long g_rbt_init_vec[1 + RBT_MAX_INIT_ARGS + 1 + 1 + 22];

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
    if (__ehdr_start != NULL &&
        __ehdr_start[0] == 0x7FU &&
        __ehdr_start[1] == (unsigned char)'E' &&
        __ehdr_start[2] == (unsigned char)'L' &&
        __ehdr_start[3] == (unsigned char)'F' &&
        __ehdr_start[4] == 2U) {
        uint64_t phoff = rbt_crt_ehdr_u64_le(__ehdr_start + 32U);
        uint16_t phent = rbt_crt_u16_le(__ehdr_start + 54U);
        uint16_t phnum = rbt_crt_u16_le(__ehdr_start + 56U);
        if (phoff >= 64ULL && phent >= 56U && phnum > 0U) {
            g_rbt_init_vec[k++] = 3L;                   /* AT_PHDR */
            g_rbt_init_vec[k++] = (long)(uintptr_t)(__ehdr_start + phoff);
            g_rbt_init_vec[k++] = 4L;                   /* AT_PHENT */
            g_rbt_init_vec[k++] = (long)phent;
            g_rbt_init_vec[k++] = 5L;                   /* AT_PHNUM */
            g_rbt_init_vec[k++] = (long)phnum;
            g_rbt_init_vec[k++] = 7L;                   /* AT_BASE */
            g_rbt_init_vec[k++] = 0L;
        }
    }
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

#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    /* Pre-bind the PAL backend before __libc_start_main() so musl's
     * __init_tls() can allocate PT_TLS (> builtin_tls, e.g. .NET NativeAOT)
     * via SYS_mmap -> rbt_pal_alloc_pages() and set %fs before _init() runs.
     * Avoids calloc() and %fs/errno access.
     */
    const rbt_pal_backend_t *early_pal = rbt_pal_default_backend();
    if (early_pal != NULL) {
        rbt_musl_bridge_cfg_t early_cfg;
        early_cfg.posix = NULL;
        early_cfg.net = NULL;
        early_cfg.sig = NULL;
        early_cfg.pal = early_pal;
        early_cfg.mem = NULL;
        early_cfg.pid = 1;
        early_cfg.ppid = 0;
        early_cfg.tid = 1;
        early_cfg.uid = 1000U;
        early_cfg.gid = 1000U;
        early_cfg.umask = 022U;
        rbt_musl_bridge_init(&early_cfg);
    }
#endif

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
