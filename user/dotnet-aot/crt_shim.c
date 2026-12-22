/* Freestanding CRT & NativeAOT runtime hook shim for user/dotnet-aot.
 *
 * Bridges rbt-os ring-3 entry (_start with rdi = pkg_cap) to the
 * ilc-compiled C# entry point dotnet_aot_main(uint64_t pkg_cap),
 * initializes the per-thread %fs TLS control block before entering
 * managed code, forwards rbt_pal_log -> rbt_pal_write_log, and provides
 * minimal no-op GC-transition hooks for NativeAOT in NoStdLib/no-GC mode.
 */
#include "../dotnet-pal/rbt_pal.h"

extern void dotnet_aot_main(uint64_t pkg_cap);

static rbt_pal_tls_t g_main_tls;

/* Stack-buffer security cookie initialized from CSPRNG before entering C#. */
uint64_t __security_cookie = 0x595E9FBD94FDA025ULL;

/* NativeAOT runtime GC poll flag / hooks (no GC / single-threaded freestanding mode). */
uint32_t RhpTrapThreads = 0U;
void RhpGcPoll(void) { }
void RhpReversePInvoke(void *frame) { (void)frame; }
void RhpReversePInvokeReturn(void *frame) { (void)frame; }
void RhpPInvoke(void *frame) { (void)frame; }
void RhpPInvokeReturn(void *frame) { (void)frame; }
void __attribute__((noreturn)) RhpFallbackFailFast(void) { rbt_pal_exit(97); }

/* Convenience symbol matching capability log call name from Program.cs. */
int64_t rbt_pal_log(uint64_t log_cap, const void *buf, size_t len) {
    return rbt_pal_write_log(log_cap, buf, len);
}

void __attribute__((used, noreturn)) rbt_aot_boot(uint64_t pkg_cap) {
    if (rbt_pal_init_tls(&g_main_tls) != RBT_OK) {
        rbt_pal_exit(99);
    }
    uint64_t cookie = 0;
    if (rbt_pal_get_random(&cookie, sizeof(cookie)) == 0 && cookie != 0) {
        __security_cookie = cookie;
    }
    dotnet_aot_main(pkg_cap);
    rbt_pal_exit(98);
}

__attribute__((naked, noreturn)) void _start(void) {
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call rbt_aot_boot\n"
        "ud2\n");
}
