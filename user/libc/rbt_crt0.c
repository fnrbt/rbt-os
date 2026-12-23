/* Minimal freestanding x86-64 entry stub for rbt-os ring-3 POSIX guests.
 *
 * Initializes the main thread's %fs TLS control block (enabling %fs:0 / %fs:8
 * errno access inside rbt_pal.c and __errno_location()) before invoking main(),
 * then terminates the user process with main()'s exit code via rbt_pal_exit().
 */
#include "../dotnet-pal/rbt_pal.h"

extern int main(int argc, char **argv);

static rbt_pal_tls_t g_rbt_main_tls;

void __attribute__((used, noreturn)) rbt_crt_start(void) {
    if (rbt_pal_init_tls(&g_rbt_main_tls) != RBT_OK) {
        rbt_pal_exit(126);
    }
    int rc = main(0, NULL);
    rbt_pal_exit((int64_t)rc);
}

__attribute__((naked, noreturn)) void _start(void) {
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call rbt_crt_start\n"
        "ud2\n");
}
