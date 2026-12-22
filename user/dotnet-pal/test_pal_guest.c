/* Freestanding guest smoke test for the rbt-os capability PAL.
 * Exercises ALL 19 PAL syscalls under UmSandbox cooperative multi-threading:
 *   1. SYS_SET_FS_BASE           (per-thread %fs TLS & %fs-relative errno)
 *   2. SYS_ALLOC_PAGES           (anonymous RW pages)
 *   3. SYS_PROTECT_PAGES         (strict W^X rejection, RO, NoAccess guard, RW restore)
 *   4. SYS_FREE_PAGES            (release allocated pages)
 *   5. SYS_REGISTER_FAULT_UPCALL (hardware #PF upcall trampoline + deterministic recovery)
 *   6. SYS_CLOCK_NOW_NS          (monotonic clock read)
 *   7. SYS_GET_RANDOM            (entropy fill)
 *   8. SYS_PKG_OPEN_ASSET        (Packages/1 capability asset open, zero paths)
 *   9. SYS_SPAWN_THREAD          (shared-CR3 worker & fault threads)
 *  10. SYS_FUTEX_WAIT            (park until woken)
 *  11. SYS_FUTEX_WAKE            (wake blocked waiter)
 *  12. SYS_EXIT_THREAD           (clean per-thread exit)
 *  13. SYS_EXIT                  (terminate sandbox with exit code 0)
 *  14. SYS_ALLOC_DUAL_CODE       (Phase-2 W^X DualCodeWx region allocation)
 *  15. SYS_WRITE_DUAL_CODE       (emit x86-64 machine code via kernel RW alias)
 *  16. SYS_SEAL_CODE_RX          (one-way seal to immutable CodeRx + post-seal denial)
 *  17. SYS_PKG_READ_ASSET        (bounds-checked slice read from FrozenBuf handle)
 *  18. SYS_PKG_CLOSE_ASSET       (release handle + stale read rejection)
 *  19. SYS_WRITE_LOG             (bounded capability log write, zero ambient stdout)
 * Also exercises sys_native_rbt.c (SystemNative RNG/timestamp, PalVirtual*,
 * PalCreateThread, futex mutex & condvar).
 */
#include "rbt_pal.h"
#include "sys_native_rbt.h"

static rbt_pal_tls_t g_main_tls;
static rbt_pal_tls_t g_worker_tls;
static rbt_pal_tls_t g_fault_tls;
static rbt_pal_tls_t g_sync_tls;
static _Alignas(16) uint8_t g_worker_stack[4096];
static _Alignas(16) uint8_t g_fault_stack[4096];
static _Alignas(16) uint8_t g_sync_stack[4096];

static uint32_t g_futex_word;
static uint32_t g_fault_done_futex;
static pal_mutex_t g_sync_mutex = PAL_MUTEX_INITIALIZER;
static pal_cond_t g_sync_cond = PAL_COND_INITIALIZER;
static uint32_t g_sync_ready;
static volatile uint32_t g_fault_recovered;
static volatile uint64_t g_last_fault_va;
static volatile uint64_t g_last_fault_err;
static void *volatile g_guard_page;

/* Called by fault_upcall_trampoline with (rdi = fault_va, rsi = error_code)
 * under an aligned SysV stack frame. Restores the guard page to READWRITE,
 * wakes the main thread, and exits the faulting thread deterministically
 * (UmSandbox upcalls are register-redirects, not C call frames).
 */
void __attribute__((used)) fault_upcall_c(uint64_t fault_va, uint64_t error_code) {
    g_last_fault_va = fault_va;
    g_last_fault_err = error_code;

    void *page = (void *)(uintptr_t)(fault_va & ~0xFFFULL);
    if (page == g_guard_page &&
        rbt_pal_protect_pages(page, 1, RBT_PROT_READWRITE) == 0) {
        __atomic_store_n(&g_fault_recovered, 1U, __ATOMIC_RELEASE);
    }

    __atomic_store_n(&g_fault_done_futex, 1U, __ATOMIC_RELEASE);
    (void)rbt_pal_futex_wake(&g_fault_done_futex, 1U);
    rbt_pal_exit_thread(0);
}

__attribute__((naked)) static void fault_upcall_trampoline(void) {
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call fault_upcall_c\n"
        "ud2\n");
}

static void worker_entry(uint64_t arg0) {
    if (rbt_pal_init_tls(&g_worker_tls) != RBT_OK) {
        rbt_pal_exit_thread(10);
    }
    *rbt_pal_errno() = (int)(arg0 & 0x7FFFFFFFU);
    if (*rbt_pal_errno() != 42) {
        rbt_pal_exit_thread(11);
    }
    /* Signal main thread that worker completed TLS setup. */
    __atomic_store_n(&g_futex_word, 1U, __ATOMIC_RELEASE);
    (void)rbt_pal_futex_wake(&g_futex_word, 1U);
    rbt_pal_exit_thread(0);
}

static void fault_thread_entry(uint64_t guard_va) {
    if (rbt_pal_init_tls(&g_fault_tls) != RBT_OK) {
        rbt_pal_exit_thread(20);
    }
    /* Deliberately read the NoAccess guard page to trigger hardware #PF upcall. */
    volatile uint32_t *p = (volatile uint32_t *)(uintptr_t)guard_va;
    (void)*p;
    /* Upcall exits this thread directly; reaching here means #PF never fired. */
    rbt_pal_exit_thread(21);
}

static void sync_worker_entry(uint64_t arg0) {
    if (rbt_pal_init_tls(&g_sync_tls) != RBT_OK) {
        rbt_pal_exit_thread(30);
    }
    if (pal_mutex_lock(&g_sync_mutex) != 0) {
        rbt_pal_exit_thread(31);
    }
    g_sync_ready = (uint32_t)(arg0 & 0xFFFFFFFFU);
    if (pal_cond_signal(&g_sync_cond) != 0) {
        (void)pal_mutex_unlock(&g_sync_mutex);
        rbt_pal_exit_thread(32);
    }
    if (pal_mutex_unlock(&g_sync_mutex) != 0) {
        rbt_pal_exit_thread(33);
    }
    rbt_pal_exit_thread(0);
}

static int pal_bytes_eq(const uint8_t *a, const char *b, size_t n) {
    for (size_t i = 0; i < n; i++) {
        if (a[i] != (uint8_t)b[i]) {
            return 0;
        }
    }
    return 1;
}

typedef int32_t (*jit_add41_fn_t)(int32_t x);

void __attribute__((used)) pal_main(uint64_t pkg_cap) {
    /* 1. %fs TLS & errno slot. */
    if (rbt_pal_init_tls(&g_main_tls) != RBT_OK) {
        rbt_pal_exit(1);
    }
    *rbt_pal_errno() = 7;
    if (*rbt_pal_errno() != 7) {
        rbt_pal_exit(2);
    }

    /* 2. Page alloc, write/readback, protect (strict no RWX), RO, free. */
    void *page = rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    if (page == NULL) {
        rbt_pal_exit(3);
    }
    volatile uint32_t *pw = (volatile uint32_t *)page;
    *pw = 0xCAFEBABEU;
    if (*pw != 0xCAFEBABEU) {
        rbt_pal_exit(14);
    }
    /* Attempting an out-of-range (RWX-like) flag must fail with RBT_EINVAL. */
    if (rbt_pal_protect_pages(page, 1, 99U) != -1 || *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(4);
    }
    if (rbt_pal_protect_pages(page, 1, RBT_PROT_READONLY) != 0) {
        rbt_pal_exit(5);
    }
    if (*pw != 0xCAFEBABEU) {
        rbt_pal_exit(15);
    }
    if (rbt_pal_free_pages(page, 1) != 0) {
        rbt_pal_exit(6);
    }

    /* 3. Register #PF fault upcall trampoline. */
    if (rbt_pal_register_fault_upcall(
            (rbt_pal_fault_upcall_t)(uintptr_t)fault_upcall_trampoline) != 0) {
        rbt_pal_exit(7);
    }

    /* 4. Monotonic clock + entropy. */
    uint64_t t0 = 0;
    uint64_t t1 = 0;
    uint8_t entropy[16];
    if (rbt_pal_clock_now_ns(&t0) != 0 || rbt_pal_clock_now_ns(&t1) != 0 || t1 < t0) {
        rbt_pal_exit(8);
    }
    if (rbt_pal_get_random(entropy, sizeof(entropy)) != 0) {
        rbt_pal_exit(9);
    }

    /* 5. Spawn worker thread + futex wait/wake. */
    __atomic_store_n(&g_futex_word, 0U, __ATOMIC_RELEASE);
    void *worker_sp = &g_worker_stack[sizeof(g_worker_stack) - 16];
    int64_t tid = rbt_pal_spawn_thread(worker_entry, worker_sp, 42U);
    if (tid < 0) {
        rbt_pal_exit(10);
    }
    while (__atomic_load_n(&g_futex_word, __ATOMIC_ACQUIRE) == 0U) {
        if (rbt_pal_futex_wait(&g_futex_word, 0U, 0) < 0 && *rbt_pal_errno() != RBT_EAGAIN) {
            rbt_pal_exit(11);
        }
    }
    /* Main thread's %fs errno must be untouched by worker thread's TLS write. */
    if (*rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(12);
    }

    /* 6. Guard page NoAccess -> hardware #PF upcall -> restore READWRITE -> verify data. */
    void *guard = rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    if (guard == NULL) {
        rbt_pal_exit(16);
    }
    volatile uint32_t *gw = (volatile uint32_t *)guard;
    *gw = 0x5A5AA5A5U;
    g_guard_page = guard;
    if (rbt_pal_protect_pages(guard, 1, RBT_PROT_NOACCESS) != 0) {
        rbt_pal_exit(17);
    }
    __atomic_store_n(&g_fault_done_futex, 0U, __ATOMIC_RELEASE);
    __atomic_store_n(&g_fault_recovered, 0U, __ATOMIC_RELEASE);
    void *fault_sp = &g_fault_stack[sizeof(g_fault_stack) - 16];
    int64_t ftid = rbt_pal_spawn_thread(
        fault_thread_entry,
        fault_sp,
        (uint64_t)(uintptr_t)guard);
    if (ftid < 0) {
        rbt_pal_exit(18);
    }
    while (__atomic_load_n(&g_fault_done_futex, __ATOMIC_ACQUIRE) == 0U) {
        if (rbt_pal_futex_wait(&g_fault_done_futex, 0U, 0) < 0 && *rbt_pal_errno() != RBT_EAGAIN) {
            rbt_pal_exit(19);
        }
    }
    if (__atomic_load_n(&g_fault_recovered, __ATOMIC_ACQUIRE) != 1U ||
        g_last_fault_va != (uint64_t)(uintptr_t)guard ||
        (g_last_fault_err & 1ULL) != 0ULL) {
        rbt_pal_exit(20);
    }
    if (*gw != 0x5A5AA5A5U) {
        rbt_pal_exit(21);
    }
    if (rbt_pal_free_pages(guard, 1) != 0) {
        rbt_pal_exit(22);
    }

    /* 7. Open, read (full + slice + EOF + OOB), and close a Packages/1 FrozenBuf asset. */
    uint64_t asset_size = 0;
    int64_t asset_handle = rbt_pal_pkg_open_asset(
        pkg_cap,
        0x0123456789ABCDEFULL,
        0xFEDCBA9876543210ULL,
        &asset_size);
    if (asset_handle <= 0 || asset_size != 15ULL) {
        rbt_pal_exit(13);
    }
    uint8_t asset_buf[16];
    for (size_t i = 0; i < sizeof(asset_buf); i++) {
        asset_buf[i] = 0U;
    }
    if (rbt_pal_pkg_read_asset(asset_handle, 0ULL, asset_buf, sizeof(asset_buf)) != 15 ||
        !pal_bytes_eq(asset_buf, "from-packages-1", 15U)) {
        rbt_pal_exit(23);
    }
    uint8_t slice_buf[8];
    if (rbt_pal_pkg_read_asset(asset_handle, 5ULL, slice_buf, sizeof(slice_buf)) != 8 ||
        !pal_bytes_eq(slice_buf, "packages", 8U)) {
        rbt_pal_exit(24);
    }
    /* Reading at EOF yields 0 bytes; reading past EOF fails with RBT_EINVAL. */
    if (rbt_pal_pkg_read_asset(asset_handle, 15ULL, slice_buf, sizeof(slice_buf)) != 0) {
        rbt_pal_exit(25);
    }
    if (rbt_pal_pkg_read_asset(asset_handle, 16ULL, slice_buf, 1U) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(26);
    }
    if (rbt_pal_pkg_close_asset(asset_handle) != 0) {
        rbt_pal_exit(27);
    }
    /* Stale handle read and double-close must fail with RBT_ENOENT or RBT_EINVAL. */
    if (rbt_pal_pkg_read_asset(asset_handle, 0ULL, slice_buf, 4U) != -1 ||
        (*rbt_pal_errno() != RBT_ENOENT && *rbt_pal_errno() != RBT_EINVAL)) {
        rbt_pal_exit(28);
    }
    if (rbt_pal_pkg_close_asset(asset_handle) != -1 ||
        (*rbt_pal_errno() != RBT_ENOENT && *rbt_pal_errno() != RBT_EINVAL)) {
        rbt_pal_exit(29);
    }

    /* 8. Phase-2 W^X JIT: alloc DualCodeWx -> write x86-64 code -> seal RX -> execute -> reject write. */
    uint64_t code_va = 0;
    int64_t code_rid = rbt_pal_alloc_dual_code(0ULL, 1U, &code_va);
    if (code_rid < 0 || code_va == 0ULL || (code_va & 0xFFFULL) != 0ULL) {
        rbt_pal_exit(30);
    }
    /* x86-64 SysV ABI: mov eax, edi; add eax, 41; ret */
    static const uint8_t jit_code[] = { 0x89U, 0xF8U, 0x83U, 0xC0U, 0x29U, 0xC3U };
    if (rbt_pal_write_dual_code(code_rid, 0ULL, jit_code, sizeof(jit_code)) != 0) {
        rbt_pal_exit(31);
    }
    if (rbt_pal_seal_code_rx(code_rid) != 0) {
        rbt_pal_exit(32);
    }
    jit_add41_fn_t jit_fn = (jit_add41_fn_t)(uintptr_t)code_va;
    if (jit_fn(1) != 42 || jit_fn(100) != 141) {
        rbt_pal_exit(33);
    }
    /* Post-seal write must fail with RBT_EACCES or RBT_EPERM. */
    static const uint8_t patch[] = { 0x90U };
    if (rbt_pal_write_dual_code(code_rid, 0ULL, patch, sizeof(patch)) != -1 ||
        (*rbt_pal_errno() != RBT_EACCES && *rbt_pal_errno() != RBT_EPERM)) {
        rbt_pal_exit(34);
    }
    /* Upgrading sealed CodeRx to ReadWrite must fail with RBT_EACCES. */
    if (rbt_pal_protect_pages((void *)(uintptr_t)code_va, 1U, RBT_PROT_READWRITE) != -1 ||
        *rbt_pal_errno() != RBT_EACCES) {
        rbt_pal_exit(35);
    }
    if (jit_fn(1) != 42) {
        rbt_pal_exit(36);
    }

    /* 9. Bounded capability log write (reject zero cap, emit verified message). */
    static const char log_msg[] = "dotnet-pal W1: JIT sealed, asset read/closed\n";
    if (rbt_pal_write_log(0ULL, log_msg, 4U) != -1 || *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(37);
    }
    if (rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, log_msg, sizeof(log_msg) - 1U) !=
        (int64_t)(sizeof(log_msg) - 1U)) {
        rbt_pal_exit(38);
    }

    /* 10. System.Native + CoreCLR PAL foundation smoke checks. */
    uint8_t sys_rand[32];
    if (SystemNative_GetCryptographicallySecureRandomBytes(sys_rand, (int32_t)sizeof(sys_rand)) != 0) {
        rbt_pal_exit(39);
    }
    int64_t ts0 = SystemNative_GetTimestamp();
    int64_t ts1 = SystemNative_GetTimestamp();
    if (ts1 < ts0 || SystemNative_GetTimestampResolution() != 1000000000LL) {
        rbt_pal_exit(40);
    }
    void *vm = PalVirtualAlloc(NULL, PAL_PAGE_SIZE, PAL_PAGE_READWRITE);
    if (vm == NULL) {
        rbt_pal_exit(41);
    }
    *(volatile uint32_t *)vm = 0x12345678U;
    uint32_t old_prot = 0xFFFFFFFFU;
    if (PalVirtualProtect(vm, PAL_PAGE_SIZE, PAL_PAGE_READONLY, &old_prot) != 0 ||
        old_prot != 0U ||
        *(volatile uint32_t *)vm != 0x12345678U) {
        rbt_pal_exit(42);
    }
    if (PalVirtualFree(vm, PAL_PAGE_SIZE) != 0) {
        rbt_pal_exit(43);
    }
    if (pal_mutex_init(&g_sync_mutex) != 0 || pal_cond_init(&g_sync_cond) != 0) {
        rbt_pal_exit(44);
    }
    g_sync_ready = 0U;
    if (PalCreateThread(sync_worker_entry, g_sync_stack, sizeof(g_sync_stack), 99U) < 0) {
        rbt_pal_exit(45);
    }
    if (pal_mutex_lock(&g_sync_mutex) != 0) {
        rbt_pal_exit(46);
    }
    while (g_sync_ready == 0U) {
        if (pal_cond_wait(&g_sync_cond, &g_sync_mutex) != 0) {
            rbt_pal_exit(47);
        }
    }
    if (g_sync_ready != 99U || pal_mutex_unlock(&g_sync_mutex) != 0) {
        rbt_pal_exit(48);
    }

    (void)entropy;
    (void)sys_rand;
    rbt_pal_exit(0);
}

__attribute__((naked, noreturn)) void _start(void) {
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call pal_main\n"
        "ud2\n");
}
