/* Minimal freestanding x86-64 entry stub for musl 1.2.5 ring-3 guests on rbt-os.
 *
 * Constructs a minimal contiguous {argc, argv[], envp[], auxv[]} vector
 * (without relying on a Linux kernel-provided stack frame or %fs TLS), then
 * invokes musl's __libc_start_main(), which initializes TLS via
 * rbt_musl_syscall(SYS_arch_prctl, ARCH_SET_FS, ...), runs constructors, calls
 * main(), and exits via rbt_musl_syscall(SYS_exit_group, ...).
 */
#include <stddef.h>
#include <stdint.h>

extern int main(int argc, char **argv, char **envp);
extern int __libc_start_main(
    int (*main_fn)(int, char **, char **),
    int argc,
    char **argv,
    void (*init_fn)(void),
    void (*fini_fn)(void),
    void (*ldso_fini_fn)(void));

__attribute__((weak)) void _init(void) {}
__attribute__((weak)) void _fini(void) {}

static unsigned char g_rbt_aux_random[16] = {
    0x72, 0x62, 0x74, 0x2d, 0x6d, 0x75, 0x73, 0x6c,
    0x31, 0x2e, 0x32, 0x2e, 0x35, 0x2d, 0x6f, 0x73
};

static long g_rbt_init_vec[17];

void __attribute__((used, noreturn)) rbt_musl_crt_start(void) {
    /* argc = 0, argv = { NULL }, envp = { NULL }, auxv = { AT_*, AT_NULL } */
    g_rbt_init_vec[0] = 0L;                             /* argc */
    g_rbt_init_vec[1] = 0L;                             /* argv[0] = NULL */
    g_rbt_init_vec[2] = 0L;                             /* envp[0] = NULL */
    g_rbt_init_vec[3] = 6L;                             /* AT_PAGESZ */
    g_rbt_init_vec[4] = 4096L;
    g_rbt_init_vec[5] = 11L;                            /* AT_UID */
    g_rbt_init_vec[6] = 1000L;
    g_rbt_init_vec[7] = 12L;                            /* AT_EUID */
    g_rbt_init_vec[8] = 1000L;
    g_rbt_init_vec[9] = 13L;                            /* AT_GID */
    g_rbt_init_vec[10] = 1000L;
    g_rbt_init_vec[11] = 14L;                           /* AT_EGID */
    g_rbt_init_vec[12] = 1000L;
    g_rbt_init_vec[13] = 25L;                           /* AT_RANDOM */
    g_rbt_init_vec[14] = (long)(uintptr_t)g_rbt_aux_random;
    g_rbt_init_vec[15] = 0L;                            /* AT_NULL */
    g_rbt_init_vec[16] = 0L;

    __libc_start_main(main, 0, (char **)&g_rbt_init_vec[1], _init, _fini, NULL);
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
