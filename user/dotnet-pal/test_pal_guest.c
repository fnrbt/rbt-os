/* Freestanding guest smoke test for the rbt-os capability PAL.
 * Exercises the 28-syscall core kernel ABI plus CapRpc services over OsChan
 * (Packages/1, Log/1, Vfs/1) and zero-copy Shm/1 + OsChan ShmCap transfer
 * under UserProcess cooperative multi-threading:
 *   - Core memory/W^X/dual-code, TLS/%fs errno, threads, futex, #PF upcalls,
 *     monotonic clock, RNG, exit/exit_thread
 *   - Packages/1 (hash lookup, slice read, close, stale/unknown/bad-cap checks)
 *   - Log/1 (bounded capability log write, bad-cap rejection)
 *   - Vfs/1 (open/read/write/stat/close/unlink/mkdir/list/rename/truncate/revoke,
 *     64-fd table limit, quotas, path containment, cascade revoke)
 *   - Shm/1 (create/map/unmap/close, dual RW/RO mappings)
 *   - OsChan (create/send/recv/poll, send_cap/recv_cap ShmCap move transfer)
 * Also exercises sys_native_rbt.c (SystemNative RNG/timestamp, PalVirtual*,
 * PalCreateThread, futex mutex & condvar, PalVfs* wrappers, PalNet* stubs).
 */
#include "rbt_pal.h"
#include "sys_native_rbt.h"

static rbt_pal_tls_t g_main_tls;
static rbt_pal_tls_t g_worker_tls;
static rbt_pal_tls_t g_fault_tls;
static rbt_pal_tls_t g_watch_tls;
static rbt_pal_tls_t g_sync_tls;
static _Alignas(16) uint8_t g_worker_stack[4096];
static _Alignas(16) uint8_t g_fault_stack[4096];
static _Alignas(16) uint8_t g_watch_stack[4096];
static _Alignas(16) uint8_t g_sync_stack[4096];

static uint32_t g_futex_word;
static uint32_t g_fault_done_futex;
static uint32_t g_watch_done_futex;
static pal_mutex_t g_sync_mutex = PAL_MUTEX_INITIALIZER;
static pal_cond_t g_sync_cond = PAL_COND_INITIALIZER;
static pal_event_t g_manual_event = PAL_EVENT_INITIALIZER(1);
static pal_event_t g_auto_event = PAL_EVENT_INITIALIZER(0);
static uint32_t g_sync_ready;
static uint32_t g_test_tls_slot = PAL_TLS_INVALID_INDEX;
static volatile uint32_t g_worker_tls_ok;
static volatile uint32_t g_sync_tls_ok;
static volatile uint32_t g_fault_recovered;
static volatile uint32_t g_watch_recovered;
static volatile uint64_t g_dirty_cards;
static volatile uint64_t g_last_fault_va;
static volatile uint64_t g_last_fault_err;
static void *volatile g_guard_page;
static void *volatile g_watch_page;

/* Real SHA-256 first-128-bit prefixes for the two provisioned Packages/1 assets. */
#define PKG_HELLO_HASH_HI   0xF694CE8DD5ED3057ULL  /* sha256("from-packages-1") */
#define PKG_HELLO_HASH_LO   0x69B458AD8C5C2657ULL
#define PKG_CONFIG_HASH_HI  0xFB7E1B4715060B78ULL  /* sha256("rbt-pal-w2-config") */
#define PKG_CONFIG_HASH_LO  0xBAF03003C07846C4ULL
#define PKG_BOGUS_HASH_HI   0xDEADBEEFCAFEBABEULL
#define PKG_BOGUS_HASH_LO   0x0123456789ABCDEFULL

/* Called by fault_upcall_trampoline with (rdi = fault_va, rsi = error_code)
 * under an aligned SysV stack frame. Handles both:
 *   - NoAccess guard-page #PF: restores READWRITE and wakes g_fault_done_futex.
 *   - ReadOnly write-watch #PF (P=1, W=1): records the 512-byte dirty card bit
 *     in g_dirty_cards, restores READWRITE, and wakes g_watch_done_futex.
 * Exits the faulting thread deterministically (UserProcess upcalls are one-way
 * register-redirects, not C call frames; EXIT_THREAD clears InFaultUpcall).
 */
void __attribute__((used)) fault_upcall_c(uint64_t fault_va, uint64_t error_code) {
    g_last_fault_va = fault_va;
    g_last_fault_err = error_code;

    void *page = (void *)(uintptr_t)(fault_va & ~0xFFFULL);
    if (g_guard_page != NULL && page == g_guard_page) {
        if (rbt_pal_protect_pages(page, 1, RBT_PROT_READWRITE) == 0) {
            __atomic_store_n(&g_fault_recovered, 1U, __ATOMIC_RELEASE);
        }
        __atomic_store_n(&g_fault_done_futex, 1U, __ATOMIC_RELEASE);
        (void)rbt_pal_futex_wake(&g_fault_done_futex, 1U);
        rbt_pal_exit_thread(0);
    }
    if (g_watch_page != NULL && page == g_watch_page && (error_code & 3ULL) == 3ULL) {
        uint64_t card_bit = ((fault_va - (uint64_t)(uintptr_t)g_watch_page) >> 9) & 63ULL;
        if (rbt_pal_protect_pages(page, 1, RBT_PROT_READWRITE) == 0) {
            __atomic_fetch_or(&g_dirty_cards, 1ULL << card_bit, __ATOMIC_RELEASE);
            __atomic_store_n(&g_watch_recovered, 1U, __ATOMIC_RELEASE);
        }
        __atomic_store_n(&g_watch_done_futex, 1U, __ATOMIC_RELEASE);
        (void)rbt_pal_futex_wake(&g_watch_done_futex, 1U);
        rbt_pal_exit_thread(0);
    }

    __atomic_store_n(&g_fault_done_futex, 1U, __ATOMIC_RELEASE);
    (void)rbt_pal_futex_wake(&g_fault_done_futex, 1U);
    __atomic_store_n(&g_watch_done_futex, 1U, __ATOMIC_RELEASE);
    (void)rbt_pal_futex_wake(&g_watch_done_futex, 1U);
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
    /* Verify per-thread PalTls* slot isolation (must start NULL despite main's value). */
    if (g_test_tls_slot != PAL_TLS_INVALID_INDEX) {
        if (PalTlsGet(g_test_tls_slot) != NULL) {
            rbt_pal_exit_thread(12);
        }
        if (PalTlsSet(g_test_tls_slot, (void *)(uintptr_t)0x22222222ULL) != 0) {
            rbt_pal_exit_thread(13);
        }
        if (PalTlsGet(g_test_tls_slot) != (void *)(uintptr_t)0x22222222ULL) {
            rbt_pal_exit_thread(14);
        }
        __atomic_store_n(&g_worker_tls_ok, 1U, __ATOMIC_RELEASE);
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

static void watch_thread_entry(uint64_t watch_va) {
    if (rbt_pal_init_tls(&g_watch_tls) != RBT_OK) {
        __atomic_store_n(&g_watch_done_futex, 1U, __ATOMIC_RELEASE);
        (void)rbt_pal_futex_wake(&g_watch_done_futex, 1U);
        rbt_pal_exit_thread(40);
    }
    /* Deliberately write to a present ReadOnly page to trigger write-watch #PF. */
    volatile uint32_t *p = (volatile uint32_t *)(uintptr_t)watch_va;
    *p = 0xA55A1234U;
    /* Upcall exits this thread directly; reaching here means #PF never fired. */
    __atomic_store_n(&g_watch_done_futex, 1U, __ATOMIC_RELEASE);
    (void)rbt_pal_futex_wake(&g_watch_done_futex, 1U);
    rbt_pal_exit_thread(41);
}

static void sync_worker_entry(uint64_t arg0) {
    if (rbt_pal_init_tls(&g_sync_tls) != RBT_OK) {
        rbt_pal_exit_thread(30);
    }
    if (g_test_tls_slot != PAL_TLS_INVALID_INDEX) {
        if (PalTlsGet(g_test_tls_slot) != NULL) {
            rbt_pal_exit_thread(34);
        }
        if (PalTlsSet(g_test_tls_slot, (void *)(uintptr_t)0x33333333ULL) != 0) {
            rbt_pal_exit_thread(35);
        }
        if (PalTlsGet(g_test_tls_slot) != (void *)(uintptr_t)0x33333333ULL) {
            rbt_pal_exit_thread(36);
        }
        __atomic_store_n(&g_sync_tls_ok, 1U, __ATOMIC_RELEASE);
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
    (void)pal_event_set(&g_manual_event);
    (void)pal_event_set(&g_auto_event);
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

static int pal_dirent_eq(const pal_vfs_dirent_t *ent, const char *name, size_t n, uint32_t is_dir, int64_t size) {
    if (ent->is_dir != is_dir || ent->name_len != (uint32_t)n || ent->size != size) {
        return 0;
    }
    if (ent->name[n] != '\0') {
        return 0;
    }
    return pal_bytes_eq((const uint8_t *)ent->name, name, n);
}

typedef int32_t (*jit_add41_fn_t)(int32_t x);

void __attribute__((used)) pal_main(uint64_t pkg_cap) {
    /* 1. %fs TLS, errno slot & PalTls* slot allocation. */
    if (rbt_pal_init_tls(&g_main_tls) != RBT_OK) {
        rbt_pal_exit(1);
    }
    *rbt_pal_errno() = 7;
    if (*rbt_pal_errno() != 7) {
        rbt_pal_exit(2);
    }
    g_test_tls_slot = PalTlsAlloc();
    if (g_test_tls_slot == PAL_TLS_INVALID_INDEX ||
        PalTlsGet(g_test_tls_slot) != NULL ||
        PalTlsSet(g_test_tls_slot, (void *)(uintptr_t)0x11111111ULL) != 0 ||
        PalTlsGet(g_test_tls_slot) != (void *)(uintptr_t)0x11111111ULL) {
        rbt_pal_exit(49);
    }
    __atomic_store_n(&g_worker_tls_ok, 0U, __ATOMIC_RELEASE);
    __atomic_store_n(&g_sync_tls_ok, 0U, __ATOMIC_RELEASE);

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
    /* Main thread's %fs errno and PalTls* slot must be untouched by worker thread. */
    if (*rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(12);
    }
    if (__atomic_load_n(&g_worker_tls_ok, __ATOMIC_ACQUIRE) != 1U ||
        PalTlsGet(g_test_tls_slot) != (void *)(uintptr_t)0x11111111ULL) {
        rbt_pal_exit(50);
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
    g_guard_page = NULL;

    /* 6b. Write-watch dirty-card barrier: RW -> RO -> write #PF -> record card & restore RW -> verify. */
    void *watch = rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    if (watch == NULL) {
        rbt_pal_exit(104);
    }
    volatile uint32_t *ww_base = (volatile uint32_t *)watch;
    volatile uint32_t *ww_card1 = (volatile uint32_t *)((uint8_t *)watch + 512U);
    *ww_base = 0x55667788U;
    *ww_card1 = 0x11223344U;
    g_watch_page = watch;
    __atomic_store_n(&g_dirty_cards, 0ULL, __ATOMIC_RELEASE);
    __atomic_store_n(&g_watch_done_futex, 0U, __ATOMIC_RELEASE);
    __atomic_store_n(&g_watch_recovered, 0U, __ATOMIC_RELEASE);
    g_last_fault_va = 0ULL;
    g_last_fault_err = 0ULL;
    if (rbt_pal_protect_pages(watch, 1, RBT_PROT_READONLY) != 0) {
        rbt_pal_exit(105);
    }
    void *watch_sp = &g_watch_stack[sizeof(g_watch_stack) - 16];
    int64_t wtid = rbt_pal_spawn_thread(
        watch_thread_entry,
        watch_sp,
        (uint64_t)(uintptr_t)ww_card1);
    if (wtid < 0) {
        rbt_pal_exit(106);
    }
    while (__atomic_load_n(&g_watch_done_futex, __ATOMIC_ACQUIRE) == 0U) {
        if (rbt_pal_futex_wait(&g_watch_done_futex, 0U, 0) < 0 && *rbt_pal_errno() != RBT_EAGAIN) {
            rbt_pal_exit(107);
        }
    }
    if (__atomic_load_n(&g_watch_recovered, __ATOMIC_ACQUIRE) != 1U ||
        g_last_fault_va != (uint64_t)(uintptr_t)ww_card1 ||
        (g_last_fault_err & 3ULL) != 3ULL ||
        __atomic_load_n(&g_dirty_cards, __ATOMIC_ACQUIRE) != (1ULL << 1)) {
        rbt_pal_exit(108);
    }
    /* Confirm trapping write did not bypass RO protection, then replay write on restored RW page. */
    if (*ww_card1 != 0x11223344U || *ww_base != 0x55667788U) {
        rbt_pal_exit(109);
    }
    *ww_card1 = 0xA55A1234U;
    if (*ww_card1 != 0xA55A1234U ||
        *ww_base != 0x55667788U ||
        __atomic_load_n(&g_dirty_cards, __ATOMIC_ACQUIRE) != (1ULL << 1)) {
        rbt_pal_exit(110);
    }
    if (rbt_pal_free_pages(watch, 1) != 0) {
        rbt_pal_exit(111);
    }
    g_watch_page = NULL;

    /* 7. Multi-asset Packages/1 hash lookup (hello.txt + config.txt), unknown hash, wrong cap. */
    uint64_t asset_size = 0;
    /* Unknown hash must fail with -RBT_ENOENT. */
    if (rbt_pal_pkg_open_asset(pkg_cap, PKG_BOGUS_HASH_HI, PKG_BOGUS_HASH_LO, &asset_size) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(51);
    }
    /* Wrong capability handle: <100 fails with RBT_EPERM, >=100 fails with RBT_ENOENT under CapRpc. */
    if (rbt_pal_pkg_open_asset(99ULL, PKG_HELLO_HASH_HI, PKG_HELLO_HASH_LO, &asset_size) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_pkg_open_asset(0x99ULL, PKG_HELLO_HASH_HI, PKG_HELLO_HASH_LO, &asset_size) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(52);
    }
    int64_t asset_handle = rbt_pal_pkg_open_asset(
        pkg_cap,
        PKG_HELLO_HASH_HI,
        PKG_HELLO_HASH_LO,
        &asset_size);
    if (asset_handle <= 0 || asset_size != 15ULL) {
        rbt_pal_exit(13);
    }
    uint8_t asset_buf[20];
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
    /* Second provisioned asset ("config.txt") via PalPkg* helpers. */
    uint64_t cfg_size = 0;
    int64_t cfg_handle = PalPkgOpen(pkg_cap, PKG_CONFIG_HASH_HI, PKG_CONFIG_HASH_LO, &cfg_size);
    if (cfg_handle <= 0 || cfg_size != 17ULL) {
        rbt_pal_exit(53);
    }
    for (size_t i = 0; i < sizeof(asset_buf); i++) {
        asset_buf[i] = 0U;
    }
    if (PalPkgRead(cfg_handle, 0ULL, asset_buf, sizeof(asset_buf)) != 17 ||
        !pal_bytes_eq(asset_buf, "rbt-pal-w2-config", 17U)) {
        rbt_pal_exit(54);
    }
    if (PalPkgClose(cfg_handle) != 0) {
        rbt_pal_exit(55);
    }

    /* 8. Phase-2 W^X JIT: alloc DualCodeWx -> write x86-64 code -> seal RX -> execute -> reject write/free. */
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
    /* Upgrading sealed CodeRx to ReadWrite must fail with RBT_EACCES and preserve old_prot sentinel. */
    uint32_t sealed_old = 0x5A5AA5A5U;
    if (rbt_pal_protect_pages_ex((void *)(uintptr_t)code_va, 1U, RBT_PROT_READWRITE, &sealed_old) != -1 ||
        *rbt_pal_errno() != RBT_EACCES ||
        sealed_old != 0x5A5AA5A5U) {
        rbt_pal_exit(35);
    }
    /* Sealed CodeRx pages can never be freed or recycled into writable pools. */
    if (rbt_pal_free_pages((void *)(uintptr_t)code_va, 1U) != -1 ||
        *rbt_pal_errno() != RBT_EACCES) {
        rbt_pal_exit(56);
    }
    if (jit_fn(1) != 42) {
        rbt_pal_exit(36);
    }
    /* Unsealed DualCodeWx deallocation and reuse accounting. */
    uint64_t reuse_va1 = 0;
    int64_t reuse_rid1 = rbt_pal_alloc_dual_code(0ULL, 1U, &reuse_va1);
    if (reuse_rid1 < 0 || reuse_va1 == 0ULL || reuse_va1 == code_va) {
        rbt_pal_exit(57);
    }
    if (rbt_pal_write_dual_code(reuse_rid1, 0ULL, jit_code, sizeof(jit_code)) != 0) {
        rbt_pal_exit(58);
    }
    if (rbt_pal_free_pages((void *)(uintptr_t)reuse_va1, 1U) != 0) {
        rbt_pal_exit(59);
    }
    /* Writing to a freed/recycled DualCodeWx region must be rejected. */
    if (rbt_pal_write_dual_code(reuse_rid1, 0ULL, patch, sizeof(patch)) != -1 ||
        *rbt_pal_errno() != RBT_EACCES) {
        rbt_pal_exit(60);
    }
    uint64_t reuse_va2 = 0;
    int64_t reuse_rid2 = rbt_pal_alloc_dual_code(0ULL, 1U, &reuse_va2);
    if (reuse_rid2 < 0 || reuse_va2 != reuse_va1) {
        rbt_pal_exit(61);
    }
    /* Stale rid from the freed allocation must stay rejected even after VA reuse. */
    if (rbt_pal_write_dual_code(reuse_rid1, 0ULL, patch, sizeof(patch)) != -1 ||
        *rbt_pal_errno() != RBT_EACCES) {
        rbt_pal_exit(78);
    }
    if (rbt_pal_free_pages((void *)(uintptr_t)reuse_va2, 1U) != 0) {
        rbt_pal_exit(62);
    }

    /* W3: multi-page DualCodeWx coalesce, cross-page write, split, and independent sealing. */
    uint64_t mp_a_va = 0, mp_b_va = 0, mp_c_va = 0;
    int64_t mp_a_rid = rbt_pal_alloc_dual_code(0ULL, 1U, &mp_a_va);
    int64_t mp_b_rid = rbt_pal_alloc_dual_code(0ULL, 2U, &mp_b_va);
    int64_t mp_c_rid = rbt_pal_alloc_dual_code(0ULL, 1U, &mp_c_va);
    if (mp_a_rid < 0 || mp_b_rid < 0 || mp_c_rid < 0 ||
        mp_a_va != reuse_va1 ||
        mp_b_va != mp_a_va + PAL_PAGE_SIZE ||
        mp_c_va != mp_b_va + 2ULL * PAL_PAGE_SIZE) {
        rbt_pal_exit(79);
    }
    if (rbt_pal_free_pages((void *)(uintptr_t)mp_a_va, 1U) != 0 ||
        rbt_pal_free_pages((void *)(uintptr_t)mp_b_va, 2U) != 0) {
        rbt_pal_exit(80);
    }
    /* Coalesce freed [mp_a (1) + mp_b (2)] into one 3-page DualCodeWx region. */
    uint64_t mp_coal_va = 0;
    int64_t mp_coal_rid = rbt_pal_alloc_dual_code(0ULL, 3U, &mp_coal_va);
    if (mp_coal_rid < 0 || mp_coal_va != mp_a_va) {
        rbt_pal_exit(81);
    }
    /* Cross-page write spanning page 0 -> page 1 inside the coalesced region. */
    static const uint8_t cross_page_code[6] = { 0x90U, 0x90U, 0x90U, 0x90U, 0x90U, 0xC3U };
    if (rbt_pal_write_dual_code(mp_coal_rid, PAL_PAGE_SIZE - 2ULL, cross_page_code, sizeof(cross_page_code)) != 0) {
        rbt_pal_exit(82);
    }
    /* Out-of-bounds write past the 3-page logical region must fail with RBT_EINVAL. */
    if (rbt_pal_write_dual_code(mp_coal_rid, 3ULL * PAL_PAGE_SIZE - 1ULL, cross_page_code, 2U) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(83);
    }
    /* Stale pre-coalesce rids must remain rejected. */
    if (rbt_pal_write_dual_code(mp_a_rid, 0ULL, patch, sizeof(patch)) != -1 ||
        *rbt_pal_errno() != RBT_EACCES ||
        rbt_pal_write_dual_code(mp_b_rid, 0ULL, patch, sizeof(patch)) != -1 ||
        *rbt_pal_errno() != RBT_EACCES) {
        rbt_pal_exit(84);
    }
    if (rbt_pal_free_pages((void *)(uintptr_t)mp_coal_va, 3U) != 0) {
        rbt_pal_exit(85);
    }
    /* Split recycled 3-page run into 1-page (to seal RX) + 2-page (remains unsealed RW-alias). */
    uint64_t mp_split_rx_va = 0, mp_split_tail_va = 0;
    int64_t mp_split_rx_rid = rbt_pal_alloc_dual_code(0ULL, 1U, &mp_split_rx_va);
    int64_t mp_split_tail_rid = rbt_pal_alloc_dual_code(0ULL, 2U, &mp_split_tail_va);
    if (mp_split_rx_rid < 0 || mp_split_tail_rid < 0 ||
        mp_split_rx_va != mp_a_va ||
        mp_split_tail_va != mp_a_va + PAL_PAGE_SIZE) {
        rbt_pal_exit(86);
    }
    /* x86-64 SysV ABI: mov eax, edi; add eax, 7; ret */
    static const uint8_t jit_add7[] = { 0x89U, 0xF8U, 0x83U, 0xC0U, 0x07U, 0xC3U };
    if (rbt_pal_write_dual_code(mp_split_rx_rid, 0ULL, jit_add7, sizeof(jit_add7)) != 0 ||
        rbt_pal_seal_code_rx(mp_split_rx_rid) != 0) {
        rbt_pal_exit(87);
    }
    jit_add41_fn_t jit_fn2 = (jit_add41_fn_t)(uintptr_t)mp_split_rx_va;
    if (jit_fn2(35) != 42 || jit_fn(1) != 42) {
        rbt_pal_exit(88);
    }
    /* Sibling unsealed split region must stay writable while sealed page rejects write/free. */
    if (rbt_pal_write_dual_code(mp_split_tail_rid, 0ULL, jit_code, sizeof(jit_code)) != 0 ||
        rbt_pal_write_dual_code(mp_split_rx_rid, 0ULL, patch, sizeof(patch)) != -1 ||
        *rbt_pal_errno() != RBT_EACCES ||
        rbt_pal_free_pages((void *)(uintptr_t)mp_split_rx_va, 1U) != -1 ||
        *rbt_pal_errno() != RBT_EACCES) {
        rbt_pal_exit(89);
    }
    /* Free sibling unsealed tail + mp_c and verify they coalesce without touching sealed pages. */
    if (rbt_pal_free_pages((void *)(uintptr_t)mp_split_tail_va, 2U) != 0 ||
        rbt_pal_free_pages((void *)(uintptr_t)mp_c_va, 1U) != 0) {
        rbt_pal_exit(90);
    }
    uint64_t mp_recoal_va = 0;
    int64_t mp_recoal_rid = rbt_pal_alloc_dual_code(0ULL, 3U, &mp_recoal_va);
    if (mp_recoal_rid < 0 || mp_recoal_va != mp_split_tail_va || jit_fn2(35) != 42 || jit_fn(1) != 42) {
        rbt_pal_exit(91);
    }
    if (rbt_pal_free_pages((void *)(uintptr_t)mp_recoal_va, 3U) != 0) {
        rbt_pal_exit(92);
    }

    /* 9. Bounded capability log write via PalWriteLog (reject bad caps, emit verified message). */
    static const char log_msg[] = "dotnet-pal 28-syscall: CapRpc Vfs/Packages/Log + Shm/1 + OsChan ShmCap OK\n";
    if (PalWriteLog(0ULL, log_msg, 4U) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalWriteLog(99ULL, log_msg, 4U) != -1 || *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(37);
    }
    if (PalWriteLog(RBT_PAL_LOG_CAP_DEFAULT, log_msg, sizeof(log_msg) - 1U) !=
        (int64_t)(sizeof(log_msg) - 1U)) {
        rbt_pal_exit(38);
    }

    /* 10. System.Native + CoreCLR PAL Wave 2 checks. */
    uint8_t sys_rand[32];
    if (SystemNative_GetCryptographicallySecureRandomBytes(sys_rand, (int32_t)sizeof(sys_rand)) != 0) {
        rbt_pal_exit(39);
    }
    int64_t ts0 = SystemNative_GetTimestamp();
    int64_t ts1 = SystemNative_GetTimestamp();
    if (ts1 < ts0 || SystemNative_GetTimestampResolution() != 1000000000LL) {
        rbt_pal_exit(40);
    }
    /* lpflOldProtect transitions: RW -> RO -> RW, RW -> NoAccess -> RW. */
    void *vm = PalVirtualAlloc(NULL, PAL_PAGE_SIZE, PAL_PAGE_READWRITE);
    if (vm == NULL) {
        rbt_pal_exit(41);
    }
    *(volatile uint32_t *)vm = 0x12345678U;
    uint32_t old_prot = 0xFFFFFFFFU;
    if (PalVirtualProtect(vm, PAL_PAGE_SIZE, PAL_PAGE_READONLY, &old_prot) != 0 ||
        old_prot != PAL_PAGE_READWRITE ||
        *(volatile uint32_t *)vm != 0x12345678U) {
        rbt_pal_exit(42);
    }
    if (PalVirtualProtect(vm, PAL_PAGE_SIZE, PAL_PAGE_READWRITE, &old_prot) != 0 ||
        old_prot != PAL_PAGE_READONLY) {
        rbt_pal_exit(63);
    }
    *(volatile uint32_t *)vm = 0x87654321U;
    if (PalVirtualProtect(vm, PAL_PAGE_SIZE, PAL_PAGE_NOACCESS, &old_prot) != 0 ||
        old_prot != PAL_PAGE_READWRITE) {
        rbt_pal_exit(64);
    }
    if (PalVirtualProtect(vm, PAL_PAGE_SIZE, PAL_PAGE_READWRITE, &old_prot) != 0 ||
        old_prot != PAL_PAGE_NOACCESS ||
        *(volatile uint32_t *)vm != 0x87654321U) {
        rbt_pal_exit(65);
    }
    if (PalVirtualFree(vm, PAL_PAGE_SIZE) != 0) {
        rbt_pal_exit(43);
    }
    /* Double-release of a released reservation must fail with RBT_EINVAL. */
    if (PalVirtualFree(vm, PAL_PAGE_SIZE) != -1 || *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(93);
    }
    /* Dedicated page: RW -> RX succeeds (old_prot == RW), reject-upgrade back to RW & free. */
    void *vm_rx = PalVirtualAlloc(NULL, PAL_PAGE_SIZE, PAL_PAGE_READWRITE);
    if (vm_rx == NULL) {
        rbt_pal_exit(66);
    }
    if (PalVirtualProtect(vm_rx, PAL_PAGE_SIZE, PAL_PAGE_EXECUTE_READ, &old_prot) != 0 ||
        old_prot != PAL_PAGE_READWRITE) {
        rbt_pal_exit(67);
    }
    old_prot = 0xCAFEBABEU;
    if (PalVirtualProtect(vm_rx, PAL_PAGE_SIZE, PAL_PAGE_READWRITE, &old_prot) != -1 ||
        *rbt_pal_errno() != RBT_EACCES ||
        old_prot != 0xCAFEBABEU) {
        rbt_pal_exit(68);
    }
    if (PalVirtualFree(vm_rx, PAL_PAGE_SIZE) != -1 ||
        *rbt_pal_errno() != RBT_EACCES) {
        rbt_pal_exit(69);
    }

    /* W3: GC-segment reserve/commit/decommit/release splitting. */
    uint8_t *seg = (uint8_t *)PalVirtualAllocEx(NULL, 3ULL * PAL_PAGE_SIZE, PAL_MEM_RESERVE, PAL_PAGE_NOACCESS);
    if (seg == NULL) {
        rbt_pal_exit(94);
    }
    /* Out-of-bounds commit, partial release, and interior release must fail with RBT_EINVAL. */
    if (PalVirtualAllocEx(seg + 2ULL * PAL_PAGE_SIZE, 2ULL * PAL_PAGE_SIZE, PAL_MEM_COMMIT, PAL_PAGE_READWRITE) != NULL ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVirtualFreeEx(seg, PAL_PAGE_SIZE, PAL_MEM_RELEASE) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVirtualFreeEx(seg + PAL_PAGE_SIZE, 0U, PAL_MEM_RELEASE) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(95);
    }
    /* Commit middle page (RW), first page (RO), and third page (RW -> decommit -> re-commit). */
    if (PalVirtualAllocEx(seg + PAL_PAGE_SIZE, PAL_PAGE_SIZE, PAL_MEM_COMMIT, PAL_PAGE_READWRITE) != seg + PAL_PAGE_SIZE ||
        PalVirtualAllocEx(seg, PAL_PAGE_SIZE, PAL_MEM_COMMIT, PAL_PAGE_READONLY) != seg ||
        PalVirtualAllocEx(seg + 2ULL * PAL_PAGE_SIZE, PAL_PAGE_SIZE, PAL_MEM_COMMIT, PAL_PAGE_READWRITE) != seg + 2ULL * PAL_PAGE_SIZE) {
        rbt_pal_exit(96);
    }
    *(volatile uint32_t *)(seg + PAL_PAGE_SIZE) = 0x13579BDFU;
    *(volatile uint32_t *)(seg + 2ULL * PAL_PAGE_SIZE) = 0x2468ACE0U;
    if (*(volatile uint32_t *)(seg + PAL_PAGE_SIZE) != 0x13579BDFU ||
        PalVirtualFreeEx(seg + 2ULL * PAL_PAGE_SIZE, PAL_PAGE_SIZE, PAL_MEM_DECOMMIT) != 0 ||
        PalVirtualAllocEx(seg + 2ULL * PAL_PAGE_SIZE, PAL_PAGE_SIZE, PAL_MEM_COMMIT, PAL_PAGE_READWRITE) != seg + 2ULL * PAL_PAGE_SIZE ||
        *(volatile uint32_t *)(seg + 2ULL * PAL_PAGE_SIZE) != 0x2468ACE0U) {
        rbt_pal_exit(97);
    }
    /* Full release with dwSize == 0, then reject double-release and post-release commit. */
    if (PalVirtualFreeEx(seg, 0U, PAL_MEM_RELEASE) != 0 ||
        PalVirtualFreeEx(seg, 0U, PAL_MEM_RELEASE) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVirtualAllocEx(seg, PAL_PAGE_SIZE, PAL_MEM_COMMIT, PAL_PAGE_READWRITE) != NULL ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(98);
    }
    /* Reserve+commit RX page rejects re-commit RW, decommit, and release with RBT_EACCES. */
    void *seg_rx = PalVirtualAllocEx(NULL, PAL_PAGE_SIZE, PAL_MEM_RESERVE | PAL_MEM_COMMIT, PAL_PAGE_EXECUTE_READ);
    if (seg_rx == NULL ||
        PalVirtualAllocEx(seg_rx, PAL_PAGE_SIZE, PAL_MEM_COMMIT, PAL_PAGE_READWRITE) != NULL ||
        *rbt_pal_errno() != RBT_EACCES ||
        PalVirtualFreeEx(seg_rx, PAL_PAGE_SIZE, PAL_MEM_DECOMMIT) != -1 ||
        *rbt_pal_errno() != RBT_EACCES ||
        PalVirtualFreeEx(seg_rx, 0U, PAL_MEM_RELEASE) != -1 ||
        *rbt_pal_errno() != RBT_EACCES) {
        rbt_pal_exit(99);
    }

    /* W5/W6: Capability-scoped VfsScope syscalls (0x1014..0x101C) & netsvc ABI stubs. */
    const pal_vfs_cap_t vfs_none = PAL_VFS_CAP_NONE;
    const pal_vfs_cap_t vfs_bad = { 0x99ULL, RBT_PAL_VFS_GEN_DEFAULT, PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE, 0U };
    const pal_vfs_cap_t vfs_ro = { RBT_PAL_VFS_CAP_DEFAULT, RBT_PAL_VFS_GEN_DEFAULT, PAL_VFS_RIGHT_READ, 0U };
    const pal_vfs_cap_t vfs_wo = { RBT_PAL_VFS_CAP_DEFAULT, RBT_PAL_VFS_GEN_DEFAULT, PAL_VFS_RIGHT_WRITE, 0U };
    const pal_vfs_cap_t vfs_rw = { RBT_PAL_VFS_CAP_DEFAULT, RBT_PAL_VFS_GEN_DEFAULT, PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE, 0U };
    const pal_vfs_cap_t vfs_child_rw = { RBT_PAL_VFS_CHILD_CAP_DEFAULT, RBT_PAL_VFS_GEN_DEFAULT, PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE, 0U };
    const pal_vfs_cap_t vfs_gc_rw = { RBT_PAL_VFS_GC_CAP_DEFAULT, RBT_PAL_VFS_GEN_DEFAULT, PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE, 0U };
    pal_vfs_stat_t vfs_st = { 0U, 0U, 0LL };
    rbt_pal_vfs_stat_t raw_vfs_st = { 0U, 0U, 0LL };
    pal_vfs_dirent_t dir_entries[4];
    rbt_pal_vfs_dirent_t raw_entries[2];
    uint64_t dir_total = 0ULL;
    uint8_t io_buf[24];
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (PalVfsOpen(&vfs_none, "config.json", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRead(&vfs_none, 1, 0ULL, io_buf, sizeof(io_buf)) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsWrite(&vfs_none, 1, 0ULL, io_buf, sizeof(io_buf)) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsStat(&vfs_none, "config.json", &vfs_st) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsClose(&vfs_none, 1) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsUnlink(&vfs_none, "config.json") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsMkdir(&vfs_none, "d") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsList(&vfs_none, "", dir_entries, 4U, &dir_total) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRevoke(&vfs_none) != -1 || *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(100);
    }
    /* Wrong capability handle (<100 -> RBT_EPERM, >=100 -> RBT_ENOENT), insufficient rights, and path escapes. */
    const pal_vfs_cap_t vfs_bad_low = { 99ULL, RBT_PAL_VFS_GEN_DEFAULT, PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE, 0U };
    if (PalVfsOpen(&vfs_bad_low, "note.txt", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsOpen(&vfs_bad, "note.txt", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_bad, "", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsUnlink(&vfs_bad, "note.txt") != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsClose(&vfs_bad, 1) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsOpen(&vfs_ro, "/etc/passwd", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsOpen(&vfs_ro, "../secret", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsOpen(&vfs_ro, "a.txt", PAL_VFS_RIGHT_WRITE) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsUnlink(&vfs_ro, "a.txt") != -1 || *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(101);
    }
    /* Direct CapRpc Vfs/1 validation: absolute '/' and '..' traversal return InvalidPath (-RBT_EINVAL). */
    if (rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "/etc/passwd", 11U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "../secret", 9U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_stat(RBT_PAL_VFS_CAP_DEFAULT, "sub/../secret", 13U, &raw_vfs_st) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_unlink(RBT_PAL_VFS_CAP_DEFAULT, "/tmp/x", 6U) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(112);
    }
    /* Scope root stat reports directory with size 0. */
    if (PalVfsStat(&vfs_rw, "", &vfs_st) != 0 || vfs_st.is_dir != 1U || vfs_st.size != 0LL) {
        rbt_pal_exit(113);
    }
    /* Create/open -> write (plus append/seek write) -> stat -> seek/read -> EOF/OOB. */
    static const char vfs_part1[] = "hello-vfs-w5";
    static const char vfs_part2[] = "!";
    pal_fd_t vfd = PalVfsOpen(&vfs_rw, "note.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    if (vfd <= 0) {
        rbt_pal_exit(114);
    }
    if (PalVfsWrite(&vfs_rw, vfd, 0ULL, vfs_part1, 12U) != 12 ||
        PalVfsWrite(&vfs_rw, vfd, 12ULL, vfs_part2, 1U) != 1 ||
        PalVfsStat(&vfs_rw, "note.txt", &vfs_st) != 0 ||
        vfs_st.is_dir != 0U ||
        vfs_st.size != 13LL) {
        rbt_pal_exit(115);
    }
    if (PalVfsRead(&vfs_rw, vfd, 6ULL, io_buf, 7U) != 7 ||
        !pal_bytes_eq(io_buf, "vfs-w5!", 7U) ||
        PalVfsRead(&vfs_rw, vfd, 13ULL, io_buf, 4U) != 0 ||
        PalVfsRead(&vfs_rw, vfd, 14ULL, io_buf, 1U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(116);
    }
    /* Close -> double-close / stale read / invalid fd / buffer cap rejections. */
    if (PalVfsClose(&vfs_rw, vfd) != 0 ||
        PalVfsClose(&vfs_rw, vfd) != -1 ||
        (*rbt_pal_errno() != RBT_ENOENT && *rbt_pal_errno() != RBT_EINVAL) ||
        PalVfsRead(&vfs_rw, vfd, 0ULL, io_buf, 4U) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT ||
        rbt_pal_vfs_close(RBT_PAL_VFS_CAP_DEFAULT, 0) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsClose(&vfs_rw, 9999) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT ||
        rbt_pal_vfs_read(RBT_PAL_VFS_CAP_DEFAULT, 1, 0ULL, io_buf, sizeof(io_buf)) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT ||
        rbt_pal_vfs_write(RBT_PAL_VFS_CAP_DEFAULT, 1, 0ULL, io_buf, sizeof(io_buf)) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(117);
    }
    /* Reopen read-only -> verify persisted contents -> reject ring-0 write on RO fd -> close. */
    pal_fd_t vfd_ro = PalVfsOpen(&vfs_ro, "note.txt", PAL_VFS_RIGHT_READ);
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (vfd_ro <= 0 ||
        PalVfsRead(&vfs_ro, vfd_ro, 0ULL, io_buf, sizeof(io_buf)) != 13 ||
        !pal_bytes_eq(io_buf, "hello-vfs-w5!", 13U) ||
        rbt_pal_vfs_write(RBT_PAL_VFS_CAP_DEFAULT, vfd_ro, 0ULL, vfs_part2, 1U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        PalVfsClose(&vfs_ro, vfd_ro) != 0) {
        rbt_pal_exit(118);
    }
    /* Unlink -> verify stat/open/double-unlink all return RBT_ENOENT. */
    if (PalVfsUnlink(&vfs_rw, "note.txt") != 0 ||
        PalVfsStat(&vfs_rw, "note.txt", &vfs_st) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsOpen(&vfs_ro, "note.txt", PAL_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsUnlink(&vfs_rw, "note.txt") != -1 ||
        *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(119);
    }

    /* W6: mkdir (0x101A) validation: bad cap, no-write-right, escapes, control/DEL. */
    static const char bad_ctrl_path[] = { 'a', '\n', 'b' };
    static const char bad_del_path[] = { 'a', 0x7F, 'b' };
    if (PalVfsMkdir(&vfs_bad, "d") != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsMkdir(&vfs_bad_low, "d") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsMkdir(&vfs_ro, "d") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsMkdir(&vfs_rw, "/abs") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsMkdir(&vfs_rw, "../esc") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_mkdir(RBT_PAL_VFS_CAP_DEFAULT, "/abs", 4U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_mkdir(RBT_PAL_VFS_CAP_DEFAULT, "a/../b", 6U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_mkdir(RBT_PAL_VFS_CAP_DEFAULT, bad_ctrl_path, sizeof(bad_ctrl_path)) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_mkdir(RBT_PAL_VFS_CAP_DEFAULT, bad_del_path, sizeof(bad_del_path)) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(120);
    }
    /* Create dirs, reject duplicate, missing parent, and colliding file path. */
    if (PalVfsMkdir(&vfs_rw, "empty") != 0 ||
        PalVfsMkdir(&vfs_rw, "docs") != 0 ||
        PalVfsMkdir(&vfs_rw, "docs") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsMkdir(&vfs_rw, "missing/child") != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_rw, "docs", &vfs_st) != 0 || vfs_st.is_dir != 1U || vfs_st.size != 0LL) {
        rbt_pal_exit(121);
    }
    static const char doc_body[] = "doc-body";
    pal_fd_t dfd = PalVfsOpen(&vfs_rw, "docs/readme.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    if (dfd <= 0 ||
        PalVfsWrite(&vfs_rw, dfd, 0ULL, doc_body, 8U) != 8 ||
        PalVfsClose(&vfs_rw, dfd) != 0 ||
        PalVfsMkdir(&vfs_rw, "docs/readme.txt") != -1 || *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(122);
    }

    /* W6: list validation (note: rbt_pal.c:1450 currently overwrites RPC errno with RBT_EINVAL). */
    if (PalVfsList(&vfs_bad, "", dir_entries, 4U, &dir_total) != -1 ||
        (*rbt_pal_errno() != RBT_ENOENT && *rbt_pal_errno() != RBT_EINVAL) ||
        PalVfsList(&vfs_bad_low, "", dir_entries, 4U, &dir_total) != -1 ||
        (*rbt_pal_errno() != RBT_EPERM && *rbt_pal_errno() != RBT_EINVAL) ||
        PalVfsList(&vfs_wo, "", dir_entries, 4U, &dir_total) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_list(RBT_PAL_VFS_CAP_DEFAULT, "/etc", 4U, raw_entries, 2U, &dir_total) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_list(RBT_PAL_VFS_CAP_DEFAULT, "../x", 4U, raw_entries, 2U, &dir_total) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsList(&vfs_ro, "docs/readme.txt", dir_entries, 4U, &dir_total) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsList(&vfs_ro, "nope", dir_entries, 4U, &dir_total) != -1 ||
        (*rbt_pal_errno() != RBT_ENOENT && *rbt_pal_errno() != RBT_EINVAL) ||
        PalVfsList(&vfs_ro, "", dir_entries, 65U, &dir_total) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_list(RBT_PAL_VFS_CAP_DEFAULT, "", 0U, NULL, 1U, &dir_total) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(123);
    }
    /* List empty subdir, populated subdir, root dir, sizing query (max=0), and truncation (max=1). */
    dir_total = 99ULL;
    if (PalVfsList(&vfs_ro, "empty", dir_entries, 4U, &dir_total) != 0 || dir_total != 0ULL) {
        rbt_pal_exit(124);
    }
    dir_total = 0ULL;
    if (PalVfsList(&vfs_ro, "docs", dir_entries, 4U, &dir_total) != 1 ||
        dir_total != 1ULL ||
        !pal_dirent_eq(&dir_entries[0], "readme.txt", 10U, 0U, 8LL)) {
        rbt_pal_exit(125);
    }
    dir_total = 0ULL;
    if (PalVfsList(&vfs_ro, "", NULL, 0U, &dir_total) != 0 || dir_total != 3ULL) {
        rbt_pal_exit(126);
    }
    dir_total = 0ULL;
    if (PalVfsList(&vfs_ro, "", dir_entries, 1U, &dir_total) != 1 || dir_total != 3ULL) {
        rbt_pal_exit(127);
    }
    dir_total = 0ULL;
    if (PalVfsList(&vfs_ro, "", dir_entries, 4U, &dir_total) != 3 || dir_total != 3ULL) {
        rbt_pal_exit(128);
    }
    uint32_t found_mask = 0U;
    for (int i = 0; i < 3; i++) {
        if (pal_dirent_eq(&dir_entries[i], "sub", 3U, 1U, 0LL)) found_mask |= 1U;
        if (pal_dirent_eq(&dir_entries[i], "empty", 5U, 1U, 0LL)) found_mask |= 2U;
        if (pal_dirent_eq(&dir_entries[i], "docs", 4U, 1U, 0LL)) found_mask |= 4U;
    }
    if (found_mask != 7U) {
        rbt_pal_exit(129);
    }

    /* W9: PalVfsRename + RBT_SYS_VFS_RENAME (0x101D) validation & real file rename tests. */
    static const char bad_ctrl_cstr[] = { 'a', '\n', 'b', '\0' };
    static const char bad_del_cstr[] = { 'a', 0x7F, 'b', '\0' };
    static const char dup_body[] = "dup-keep";
    char long_path[262];
    char invalid_path[263];
    for (size_t i = 0; i < 6U; i++) {
        long_path[i] = "empty/"[i];
        invalid_path[i] = "empty/"[i];
    }
    for (size_t i = 0; i < 255U; i++) {
        long_path[6U + i] = 'a';
        invalid_path[6U + i] = 'a';
    }
    long_path[261] = '\0';
    invalid_path[261] = 'a';
    invalid_path[262] = '\0';
    if (PalVfsRename(NULL, "a", "b") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_none, "a", "b") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_ro, "a", "b") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_rw, "/etc/a", "b") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_rw, "a", "/tmp/b") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_rw, "../a", "b") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_rw, "a", "sub/../b") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_rw, "", "b") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRename(&vfs_rw, "a", "") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRename(&vfs_rw, "a\\b", "c") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRename(&vfs_rw, bad_ctrl_cstr, "c") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRename(&vfs_rw, bad_del_cstr, "c") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRename(&vfs_rw, invalid_path, "c") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRename(&vfs_rw, "docs/.", "docs/x") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRename(&vfs_rw, "docs/", "docs/x") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRename(&vfs_rw, "docs//a", "docs/x") != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        /* Direct ring-0 syscall validation for bad cap, traversal, and malformed paths. */
        rbt_pal_vfs_rename(99ULL, "a", 1U, "b", 1U) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_rename(0x99ULL, "a", 1U, "b", 1U) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, "/etc/a", 6U, "b", 1U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, "a", 1U, "/tmp/b", 6U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, "../a", 4U, "b", 1U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, "a", 1U, "sub/../b", 8U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, "", 0U, "b", 1U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, "a", 1U, "", 0U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, "a\\b", 3U, "c", 1U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, bad_ctrl_cstr, 3U, "c", 1U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, bad_del_cstr, 3U, "c", 1U) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CAP_DEFAULT, invalid_path, 262U, "c", 1U) != -1 || *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(143);
    }
    /* Same-directory rename: old path ENOENT, new path preserves size and bytes. */
    if (PalVfsRename(&vfs_rw, "docs/readme.txt", "docs/moved.txt") != 0 ||
        PalVfsStat(&vfs_ro, "docs/readme.txt", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsOpen(&vfs_ro, "docs/readme.txt", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_ro, "docs/moved.txt", &vfs_st) != 0 ||
        vfs_st.is_dir != 0U || vfs_st.size != 8LL) {
        rbt_pal_exit(150);
    }
    pal_fd_t rm_fd = PalVfsOpen(&vfs_ro, "docs/moved.txt", PAL_VFS_RIGHT_READ);
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (rm_fd <= 0 ||
        PalVfsRead(&vfs_ro, rm_fd, 0ULL, io_buf, sizeof(io_buf)) != 8 ||
        !pal_bytes_eq(io_buf, "doc-body", 8U) ||
        PalVfsClose(&vfs_ro, rm_fd) != 0) {
        rbt_pal_exit(150);
    }
    /* Cross-directory rename: old path ENOENT, new path preserves data. */
    if (PalVfsRename(&vfs_rw, "docs/moved.txt", "empty/relocated.txt") != 0 ||
        PalVfsStat(&vfs_ro, "docs/moved.txt", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_ro, "empty/relocated.txt", &vfs_st) != 0 ||
        vfs_st.is_dir != 0U || vfs_st.size != 8LL) {
        rbt_pal_exit(151);
    }
    rm_fd = PalVfsOpen(&vfs_ro, "empty/relocated.txt", PAL_VFS_RIGHT_READ);
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (rm_fd <= 0 ||
        PalVfsRead(&vfs_ro, rm_fd, 0ULL, io_buf, sizeof(io_buf)) != 8 ||
        !pal_bytes_eq(io_buf, "doc-body", 8U) ||
        PalVfsClose(&vfs_ro, rm_fd) != 0) {
        rbt_pal_exit(151);
    }
    /* Duplicate destination, self-rename, missing source/parent, and directory rename rejections. */
    pal_fd_t dup_fd = PalVfsOpen(&vfs_rw, "docs/dup.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    if (dup_fd <= 0 ||
        PalVfsWrite(&vfs_rw, dup_fd, 0ULL, dup_body, 8U) != 8 ||
        PalVfsClose(&vfs_rw, dup_fd) != 0 ||
        PalVfsRename(&vfs_rw, "empty/relocated.txt", "docs/dup.txt") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_rw, "docs/dup.txt", "docs/dup.txt") != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsRename(&vfs_rw, "docs/missing.txt", "docs/nope.txt") != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsRename(&vfs_rw, "empty/relocated.txt", "nodir/x.txt") != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsRename(&vfs_rw, "empty", "docs/empty2") != -1 || *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(152);
    }
    /* Write-only cap rename succeeds, both files preserved intact, then restore docs/readme.txt. */
    if (PalVfsRename(&vfs_wo, "docs/dup.txt", "docs/dup2.txt") != 0 ||
        PalVfsStat(&vfs_ro, "docs/dup.txt", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_ro, "docs/dup2.txt", &vfs_st) != 0 || vfs_st.size != 8LL) {
        rbt_pal_exit(153);
    }
    dup_fd = PalVfsOpen(&vfs_ro, "docs/dup2.txt", PAL_VFS_RIGHT_READ);
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (dup_fd <= 0 ||
        PalVfsRead(&vfs_ro, dup_fd, 0ULL, io_buf, sizeof(io_buf)) != 8 ||
        !pal_bytes_eq(io_buf, "dup-keep", 8U) ||
        PalVfsClose(&vfs_ro, dup_fd) != 0 ||
        PalVfsUnlink(&vfs_rw, "docs/dup2.txt") != 0 ||
        PalVfsRename(&vfs_rw, "empty/relocated.txt", "docs/readme.txt") != 0 ||
        PalVfsStat(&vfs_ro, "empty/relocated.txt", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_ro, "docs/readme.txt", &vfs_st) != 0 || vfs_st.size != 8LL) {
        rbt_pal_exit(153);
    }

    /* W10: PalVfsTruncate + RBT_SYS_VFS_TRUNCATE (0x101E) guards and real truncate lifecycle. */
    if (PalVfsTruncate(NULL, 1, 0ULL) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsTruncate(&vfs_none, 1, 0ULL) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsTruncate(&vfs_ro, 1, 0ULL) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsTruncate(&vfs_rw, 0, 0ULL) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsTruncate(&vfs_rw, -1, 0ULL) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsTruncate(&vfs_rw, 1, (uint64_t)INT64_MAX + 1ULL) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsTruncate(&vfs_rw, 1, (uint64_t)-1ULL) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_truncate(99ULL, 1, 0ULL) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_truncate(0x99ULL, 1, 0ULL) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        rbt_pal_vfs_truncate(RBT_PAL_VFS_CAP_DEFAULT, 0, 0ULL) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_truncate(RBT_PAL_VFS_CAP_DEFAULT, -1, 0ULL) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_truncate(RBT_PAL_VFS_CAP_DEFAULT, 1, (uint64_t)INT64_MAX + 1ULL) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_truncate(RBT_PAL_VFS_CAP_DEFAULT, 9999, 0ULL) != -1 || *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(144);
    }
    /* Direct negative signed new_size rejection (-RBT_EINVAL). */
    int64_t raw_trunc_neg = rbt_pal_vfs_truncate(RBT_PAL_VFS_CAP_DEFAULT, 1, (uint64_t)-1LL);
    if (raw_trunc_neg != -1 || *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(144);
    }
    static const char trunc_seed[] = "0123456789abcdef";
    pal_fd_t tr_rw = PalVfsOpen(&vfs_rw, "empty/trunc.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    pal_fd_t tr_ro = PalVfsOpen(&vfs_ro, "empty/trunc.txt", PAL_VFS_RIGHT_READ);
    if (tr_rw <= 0 || tr_ro <= 0 ||
        PalVfsWrite(&vfs_rw, tr_rw, 0ULL, trunc_seed, 16U) != 16 ||
        /* RO fd denied even with RW cap; huge size > 64 KiB rejected (-RBT_ENOMEM). */
        PalVfsTruncate(&vfs_rw, tr_ro, 4ULL) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_truncate(RBT_PAL_VFS_CAP_DEFAULT, tr_ro, 4ULL) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsTruncate(&vfs_rw, tr_rw, 65537ULL) != -1 || *rbt_pal_errno() != RBT_ENOMEM ||
        PalVfsStat(&vfs_ro, "empty/trunc.txt", &vfs_st) != 0 ||
        vfs_st.is_dir != 0U || vfs_st.size != 16LL) {
        rbt_pal_exit(155);
    }
    /* Shrink 16 -> 6, verify exact prefix, new EOF == 0, past EOF == -RBT_EINVAL, and no-op 6 -> 6. */
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0xAAU;
    }
    if (PalVfsTruncate(&vfs_rw, tr_rw, 6ULL) != 0 ||
        PalVfsStat(&vfs_ro, "empty/trunc.txt", &vfs_st) != 0 || vfs_st.size != 6LL ||
        PalVfsRead(&vfs_ro, tr_ro, 0ULL, io_buf, sizeof(io_buf)) != 6 ||
        !pal_bytes_eq(io_buf, "012345", 6U) ||
        PalVfsRead(&vfs_ro, tr_ro, 6ULL, io_buf, 4U) != 0 ||
        PalVfsRead(&vfs_ro, tr_ro, 7ULL, io_buf, 4U) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsTruncate(&vfs_rw, tr_rw, 6ULL) != 0 ||
        PalVfsStat(&vfs_ro, "empty/trunc.txt", &vfs_st) != 0 || vfs_st.size != 6LL) {
        rbt_pal_exit(156);
    }
    /* Extend 6 -> 14 and verify new tail bytes [6..13] are strictly zero-filled. */
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0xAAU;
    }
    if (PalVfsTruncate(&vfs_rw, tr_rw, 14ULL) != 0 ||
        PalVfsStat(&vfs_ro, "empty/trunc.txt", &vfs_st) != 0 || vfs_st.size != 14LL ||
        PalVfsRead(&vfs_ro, tr_ro, 0ULL, io_buf, sizeof(io_buf)) != 14 ||
        !pal_bytes_eq(io_buf, "012345", 6U)) {
        rbt_pal_exit(157);
    }
    for (size_t i = 6U; i < 14U; i++) {
        if (io_buf[i] != 0U) {
            rbt_pal_exit(157);
        }
    }
    /* Truncate to 0, extend 0 -> 4 (all zero), close, verify closed fd ENOENT, unlink. */
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0xAAU;
    }
    if (PalVfsTruncate(&vfs_rw, tr_rw, 0ULL) != 0 ||
        PalVfsStat(&vfs_ro, "empty/trunc.txt", &vfs_st) != 0 || vfs_st.size != 0LL ||
        PalVfsRead(&vfs_ro, tr_ro, 0ULL, io_buf, 4U) != 0 ||
        PalVfsRead(&vfs_ro, tr_ro, 1ULL, io_buf, 4U) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalVfsTruncate(&vfs_rw, tr_rw, 4ULL) != 0 ||
        PalVfsStat(&vfs_ro, "empty/trunc.txt", &vfs_st) != 0 || vfs_st.size != 4LL ||
        PalVfsRead(&vfs_ro, tr_ro, 0ULL, io_buf, sizeof(io_buf)) != 4 ||
        io_buf[0] != 0U || io_buf[1] != 0U || io_buf[2] != 0U || io_buf[3] != 0U ||
        PalVfsClose(&vfs_ro, tr_ro) != 0 ||
        PalVfsClose(&vfs_rw, tr_rw) != 0 ||
        PalVfsTruncate(&vfs_rw, tr_rw, 0ULL) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsUnlink(&vfs_rw, "empty/trunc.txt") != 0) {
        rbt_pal_exit(158);
    }

    /* W8: open mode flags, zero-length I/O, dir-open, and non-empty-unlink edge cases. */
    static const char wo_data[] = "wo-data";
    if (rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "docs/readme.txt", 15U, 0U) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "docs/readme.txt", 15U, 4U) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "docs/readme.txt", 15U, RBT_VFS_RIGHT_READ | 0x80U) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsOpen(&vfs_ro, "docs/readme.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        PalVfsOpen(&vfs_wo, "docs/readme.txt", PAL_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        PalVfsOpen(&vfs_ro, "docs", PAL_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsUnlink(&vfs_rw, "docs") != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(145);
    }
    pal_fd_t wofd = PalVfsOpen(&vfs_wo, "empty/wo.txt", PAL_VFS_RIGHT_WRITE);
    if (wofd <= 0 ||
        PalVfsWrite(&vfs_wo, wofd, 0ULL, wo_data, 7U) != 7 ||
        PalVfsWrite(&vfs_wo, wofd, 0ULL, NULL, 0U) != 0 ||
        rbt_pal_vfs_read(RBT_PAL_VFS_CAP_DEFAULT, wofd, 0ULL, io_buf, 7U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        PalVfsStat(&vfs_ro, "empty/wo.txt", &vfs_st) != 0 ||
        vfs_st.is_dir != 0U || vfs_st.size != 7LL ||
        PalVfsTruncate(&vfs_wo, wofd, 3ULL) != 0 ||
        PalVfsStat(&vfs_ro, "empty/wo.txt", &vfs_st) != 0 ||
        vfs_st.is_dir != 0U || vfs_st.size != 3LL ||
        PalVfsClose(&vfs_wo, wofd) != 0) {
        rbt_pal_exit(145);
    }
    pal_fd_t zfd = PalVfsOpen(&vfs_ro, "empty/wo.txt", PAL_VFS_RIGHT_READ);
    if (zfd <= 0 ||
        PalVfsRead(&vfs_ro, zfd, 0ULL, NULL, 0U) != 0 ||
        PalVfsClose(&vfs_ro, zfd) != 0 ||
        PalVfsUnlink(&vfs_rw, "empty/wo.txt") != 0) {
        rbt_pal_exit(145);
    }

    /* W8: max-fd 64-fd exhaustion (-RBT_ENOMEM), no partial file create, and clean reuse. */
    pal_fd_t fds[64];
    for (int i = 0; i < 64; i++) {
        fds[i] = PalVfsOpen(&vfs_ro, "docs/readme.txt", PAL_VFS_RIGHT_READ);
        if (fds[i] <= 0) {
            rbt_pal_exit(146);
        }
        for (int j = 0; j < i; j++) {
            if (fds[i] == fds[j]) {
                rbt_pal_exit(146);
            }
        }
    }
    if (PalVfsOpen(&vfs_ro, "docs/readme.txt", PAL_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_ENOMEM ||
        PalVfsOpen(&vfs_rw, "empty/no_slot.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE) != -1 ||
        *rbt_pal_errno() != RBT_ENOMEM ||
        PalVfsStat(&vfs_ro, "empty/no_slot.txt", &vfs_st) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(146);
    }
    for (int i = 0; i < 64; i++) {
        if (PalVfsClose(&vfs_ro, fds[i]) != 0) {
            rbt_pal_exit(146);
        }
    }
    if (PalVfsClose(&vfs_ro, fds[0]) != -1 || *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(146);
    }
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    pal_fd_t reuse_fd = PalVfsOpen(&vfs_ro, "docs/readme.txt", PAL_VFS_RIGHT_READ);
    if (reuse_fd <= 0 ||
        PalVfsRead(&vfs_ro, reuse_fd, 0ULL, io_buf, 8U) != 8 ||
        !pal_bytes_eq(io_buf, "doc-body", 8U) ||
        PalVfsClose(&vfs_ro, reuse_fd) != 0) {
        rbt_pal_exit(146);
    }

    /* W8: max-path segment 255B boundary & malformed relative-path rejections. */
    if (PalVfsOpen(&vfs_rw, invalid_path, PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsMkdir(&vfs_rw, invalid_path) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsStat(&vfs_ro, invalid_path, &vfs_st) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsUnlink(&vfs_rw, invalid_path) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, invalid_path, 262U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_mkdir(RBT_PAL_VFS_CAP_DEFAULT, invalid_path, 262U) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_stat(RBT_PAL_VFS_CAP_DEFAULT, invalid_path, 262U, &raw_vfs_st) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_unlink(RBT_PAL_VFS_CAP_DEFAULT, invalid_path, 262U) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsOpen(&vfs_ro, "docs/", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsOpen(&vfs_ro, "docs//readme.txt", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsOpen(&vfs_ro, "./docs", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsOpen(&vfs_ro, "docs/.", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsOpen(&vfs_ro, "docs\\readme.txt", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsOpen(&vfs_ro, "", PAL_VFS_RIGHT_READ) != -1 || *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "docs/", 5U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "docs//readme.txt", 16U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "docs/.", 6U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "docs\\readme.txt", 15U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        rbt_pal_vfs_open(RBT_PAL_VFS_CAP_DEFAULT, "", 0U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(147);
    }
    static const char body[] = "long";
    pal_fd_t long_fd = PalVfsOpen(&vfs_rw, long_path, PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    dir_total = 0ULL;
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (long_fd <= 0 ||
        PalVfsWrite(&vfs_rw, long_fd, 0ULL, body, 4U) != 4 ||
        PalVfsStat(&vfs_ro, long_path, &vfs_st) != 0 ||
        vfs_st.is_dir != 0U || vfs_st.size != 4LL ||
        /* A long name is accessible by path, but must not be shortened to
         * fit the fixed-width PAL directory entry. */
        PalVfsList(&vfs_ro, "empty", dir_entries, 4U, &dir_total) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL ||
        PalVfsRead(&vfs_rw, long_fd, 0ULL, io_buf, sizeof(io_buf)) != 4 ||
        !pal_bytes_eq(io_buf, "long", 4U) ||
        PalVfsClose(&vfs_rw, long_fd) != 0 ||
        PalVfsUnlink(&vfs_rw, long_path) != 0 ||
        PalVfsList(&vfs_ro, "empty", dir_entries, 4U, &dir_total) != 0 ||
        dir_total != 0ULL) {
        rbt_pal_exit(147);
    }

    /* W8: concurrent reader+writer fd lifecycle on the same file (both close orders). */
    static const char rw_a[] = "AAAA";
    static const char rw_b[] = "BBBBCC";
    static const char rw_bang[] = "!";
    pal_fd_t sh_w = PalVfsOpen(&vfs_rw, "empty/rw_share.txt", PAL_VFS_RIGHT_WRITE);
    pal_fd_t sh_r = PalVfsOpen(&vfs_ro, "empty/rw_share.txt", PAL_VFS_RIGHT_READ);
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (sh_w <= 0 || sh_r <= 0 || sh_w == sh_r ||
        PalVfsRead(&vfs_ro, sh_r, 0ULL, io_buf, sizeof(io_buf)) != 0 ||
        PalVfsWrite(&vfs_rw, sh_w, 0ULL, rw_a, 4U) != 4 ||
        PalVfsStat(&vfs_ro, "empty/rw_share.txt", &vfs_st) != 0 ||
        vfs_st.size != 4LL ||
        PalVfsRead(&vfs_ro, sh_r, 0ULL, io_buf, sizeof(io_buf)) != 4 ||
        !pal_bytes_eq(io_buf, "AAAA", 4U) ||
        PalVfsWrite(&vfs_rw, sh_w, 2ULL, rw_b, 6U) != 6 ||
        PalVfsStat(&vfs_ro, "empty/rw_share.txt", &vfs_st) != 0 ||
        vfs_st.size != 8LL ||
        PalVfsRead(&vfs_ro, sh_r, 0ULL, io_buf, sizeof(io_buf)) != 8 ||
        !pal_bytes_eq(io_buf, "AABBBBCC", 8U) ||
        PalVfsRead(&vfs_ro, sh_r, 2ULL, io_buf, 6U) != 6 ||
        !pal_bytes_eq(io_buf, "BBBBCC", 6U) ||
        PalVfsClose(&vfs_rw, sh_w) != 0 ||
        PalVfsWrite(&vfs_rw, sh_w, 0ULL, rw_bang, 1U) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsRead(&vfs_ro, sh_r, 0ULL, io_buf, sizeof(io_buf)) != 8 ||
        !pal_bytes_eq(io_buf, "AABBBBCC", 8U) ||
        PalVfsClose(&vfs_ro, sh_r) != 0) {
        rbt_pal_exit(148);
    }
    pal_fd_t sh_w2 = PalVfsOpen(&vfs_rw, "empty/rw_share.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    pal_fd_t sh_r2 = PalVfsOpen(&vfs_ro, "empty/rw_share.txt", PAL_VFS_RIGHT_READ);
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (sh_w2 <= 0 || sh_r2 <= 0 ||
        PalVfsClose(&vfs_ro, sh_r2) != 0 ||
        PalVfsRead(&vfs_ro, sh_r2, 0ULL, io_buf, 4U) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsWrite(&vfs_rw, sh_w2, 8ULL, rw_bang, 1U) != 1 ||
        PalVfsRead(&vfs_rw, sh_w2, 0ULL, io_buf, sizeof(io_buf)) != 9 ||
        !pal_bytes_eq(io_buf, "AABBBBCC!", 9U) ||
        PalVfsClose(&vfs_rw, sh_w2) != 0 ||
        PalVfsUnlink(&vfs_rw, "empty/rw_share.txt") != 0) {
        rbt_pal_exit(148);
    }

    /* W6: Pre-revoke child cap (handle=4, narrowed to "sub"), then revoke (0x101C). */
    static const char child_body[] = "child-ok";
    if (PalVfsMkdir(&vfs_child_rw, "nested") != 0) {
        rbt_pal_exit(130);
    }
    pal_fd_t cfd = PalVfsOpen(&vfs_child_rw, "nested/c.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (cfd <= 0 ||
        PalVfsWrite(&vfs_child_rw, cfd, 0ULL, child_body, 8U) != 8 ||
        PalVfsRead(&vfs_child_rw, cfd, 0ULL, io_buf, 8U) != 8 ||
        !pal_bytes_eq(io_buf, "child-ok", 8U) ||
        PalVfsStat(&vfs_child_rw, "nested/c.txt", &vfs_st) != 0 ||
        vfs_st.is_dir != 0U || vfs_st.size != 8LL ||
        PalVfsList(&vfs_child_rw, "nested", dir_entries, 4U, &dir_total) != 1 ||
        dir_total != 1ULL ||
        !pal_dirent_eq(&dir_entries[0], "c.txt", 5U, 0U, 8LL)) {
        rbt_pal_exit(131);
    }
    /* W8/W10: cross-cap fd isolation — root cap (3) cannot read/write/truncate/close child cap (4)'s fd. */
    if (PalVfsRead(&vfs_ro, cfd, 0ULL, io_buf, 8U) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsWrite(&vfs_rw, cfd, 0ULL, child_body, 1U) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsTruncate(&vfs_rw, cfd, 0ULL) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsClose(&vfs_rw, cfd) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsRead(&vfs_child_rw, cfd, 0ULL, io_buf, 8U) != 8 ||
        !pal_bytes_eq(io_buf, "child-ok", 8U)) {
        rbt_pal_exit(149);
    }
    /* W7: Grandchild cap (handle=5, narrowed from child "sub" -> "sub/gc", byteQuota=32, entryQuota=2). */
    /* Verify isolation: cannot see sibling/parent entries or escape via "..". */
    if (PalVfsStat(&vfs_gc_rw, "", &vfs_st) != 0 || vfs_st.is_dir != 1U || vfs_st.size != 0LL ||
        PalVfsStat(&vfs_gc_rw, "nested/c.txt", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_gc_rw, "../nested/c.txt", &vfs_st) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_stat(RBT_PAL_VFS_GC_CAP_DEFAULT, "../nested/c.txt", 15U, &raw_vfs_st) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(136);
    }
    /* Byte-quota exhaustion on file write: 16/32 succeeds, +17 and 33-byte overwrite return -RBT_ENOMEM. */
    static const char gc_body[] = "0123456789abcdef";
    static const char gc_over17[] = "ABCDEFGHIJKLMNOPQ";
    static const char gc_over33[] = "0123456789abcdef0123456789abcdefX";
    pal_fd_t gfd = PalVfsOpen(&vfs_gc_rw, "q.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    if (gfd <= 0 || PalVfsWrite(&vfs_gc_rw, gfd, 0ULL, gc_body, 16U) != 16) {
        rbt_pal_exit(137);
    }
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (PalVfsWrite(&vfs_gc_rw, gfd, 16ULL, gc_over17, 17U) != -1 || *rbt_pal_errno() != RBT_ENOMEM ||
        PalVfsWrite(&vfs_gc_rw, gfd, 0ULL, gc_over33, 33U) != -1 || *rbt_pal_errno() != RBT_ENOMEM ||
        PalVfsStat(&vfs_gc_rw, "q.txt", &vfs_st) != 0 ||
        vfs_st.is_dir != 0U || vfs_st.size != 16LL ||
        PalVfsRead(&vfs_gc_rw, gfd, 0ULL, io_buf, sizeof(io_buf)) != 16 ||
        !pal_bytes_eq(io_buf, "0123456789abcdef", 16U)) {
        rbt_pal_exit(138);
    }
    /* W10: Byte-quota exhaustion on truncate: 16->33 returns -RBT_ENOMEM preserving 16 bytes; 16->32->16 OK. */
    uint8_t gc_buf[32];
    for (size_t i = 0; i < sizeof(gc_buf); i++) {
        gc_buf[i] = 0xAAU;
    }
    if (PalVfsTruncate(&vfs_gc_rw, gfd, 33ULL) != -1 || *rbt_pal_errno() != RBT_ENOMEM ||
        PalVfsStat(&vfs_gc_rw, "q.txt", &vfs_st) != 0 || vfs_st.size != 16LL ||
        PalVfsRead(&vfs_gc_rw, gfd, 0ULL, gc_buf, sizeof(gc_buf)) != 16 ||
        !pal_bytes_eq(gc_buf, "0123456789abcdef", 16U) ||
        PalVfsTruncate(&vfs_gc_rw, gfd, 32ULL) != 0 ||
        PalVfsStat(&vfs_gc_rw, "q.txt", &vfs_st) != 0 || vfs_st.size != 32LL ||
        PalVfsRead(&vfs_gc_rw, gfd, 0ULL, gc_buf, sizeof(gc_buf)) != 32 ||
        !pal_bytes_eq(gc_buf, "0123456789abcdef", 16U)) {
        rbt_pal_exit(159);
    }
    for (size_t i = 16U; i < 32U; i++) {
        if (gc_buf[i] != 0U) {
            rbt_pal_exit(159);
        }
    }
    if (PalVfsTruncate(&vfs_gc_rw, gfd, 16ULL) != 0 ||
        PalVfsStat(&vfs_gc_rw, "q.txt", &vfs_st) != 0 || vfs_st.size != 16LL) {
        rbt_pal_exit(159);
    }
    /* Entry-quota exhaustion on mkdir (and create-open): 2/2 succeeds, 3rd returns -RBT_ENOMEM without corruption. */
    if (PalVfsMkdir(&vfs_gc_rw, "d1") != 0 ||
        PalVfsMkdir(&vfs_gc_rw, "d2") != -1 || *rbt_pal_errno() != RBT_ENOMEM ||
        PalVfsOpen(&vfs_gc_rw, "extra.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE) != -1 ||
        *rbt_pal_errno() != RBT_ENOMEM) {
        rbt_pal_exit(139);
    }
    dir_total = 0ULL;
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    if (PalVfsStat(&vfs_gc_rw, "d2", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_gc_rw, "extra.txt", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        PalVfsStat(&vfs_gc_rw, "d1", &vfs_st) != 0 || vfs_st.is_dir != 1U || vfs_st.size != 0LL ||
        PalVfsStat(&vfs_gc_rw, "q.txt", &vfs_st) != 0 || vfs_st.is_dir != 0U || vfs_st.size != 16LL ||
        PalVfsRead(&vfs_gc_rw, gfd, 0ULL, io_buf, sizeof(io_buf)) != 16 ||
        !pal_bytes_eq(io_buf, "0123456789abcdef", 16U) ||
        PalVfsList(&vfs_gc_rw, "", dir_entries, 4U, &dir_total) != 2 ||
        dir_total != 2ULL) {
        rbt_pal_exit(140);
    }
    uint32_t gc_mask = 0U;
    for (int i = 0; i < 2; i++) {
        if (pal_dirent_eq(&dir_entries[i], "q.txt", 5U, 0U, 16LL)) gc_mask |= 1U;
        if (pal_dirent_eq(&dir_entries[i], "d1", 2U, 1U, 0LL)) gc_mask |= 2U;
    }
    if (gc_mask != 3U) {
        rbt_pal_exit(140);
    }
    /* Reject revoking non-Vfs caps (pkg=1, log=2 -> ENOENT) and bogus handles (99 -> EPERM, 0x99 -> ENOENT).
     * Root Vfs/1 cap (3) is kept live for post-revoke subtree verification.
     */
    if (rbt_pal_vfs_revoke(RBT_PAL_PKG_CAP_DEFAULT) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        rbt_pal_vfs_revoke(RBT_PAL_LOG_CAP_DEFAULT) != -1 || *rbt_pal_errno() != RBT_ENOENT ||
        rbt_pal_vfs_revoke(99ULL) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_revoke(0x99ULL) != -1 || *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(132);
    }
    /* Revoke child cap (4) and verify double-revoke is idempotent. */
    if (PalVfsRevoke(&vfs_child_rw) != 0 || rbt_pal_vfs_revoke(RBT_PAL_VFS_CHILD_CAP_DEFAULT) != 0) {
        rbt_pal_exit(133);
    }
    /* All 9 VFS ops on revoked child cap must return CapRpc denied (-RBT_EPERM). */
    if (rbt_pal_vfs_open(RBT_PAL_VFS_CHILD_CAP_DEFAULT, "nested/c.txt", 12U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_read(RBT_PAL_VFS_CHILD_CAP_DEFAULT, cfd, 0ULL, io_buf, 8U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_write(RBT_PAL_VFS_CHILD_CAP_DEFAULT, cfd, 0ULL, child_body, 1U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_stat(RBT_PAL_VFS_CHILD_CAP_DEFAULT, "nested/c.txt", 12U, &raw_vfs_st) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_unlink(RBT_PAL_VFS_CHILD_CAP_DEFAULT, "nested/c.txt", 12U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_mkdir(RBT_PAL_VFS_CHILD_CAP_DEFAULT, "after", 5U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_list(RBT_PAL_VFS_CHILD_CAP_DEFAULT, "", 0U, raw_entries, 2U, &dir_total) != -1 ||
        (*rbt_pal_errno() != RBT_EPERM && *rbt_pal_errno() != RBT_EINVAL) ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_CHILD_CAP_DEFAULT, "nested/c.txt", 12U, "nested/c2.txt", 13U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_truncate(RBT_PAL_VFS_CHILD_CAP_DEFAULT, cfd, 0ULL) != -1 ||
        *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(134);
    }
    /* W7/W9/W10: Cascade revocation: all 9 VFS ops on grandchild cap (5) must return CapRpc denied (-RBT_EPERM). */
    if (rbt_pal_vfs_open(RBT_PAL_VFS_GC_CAP_DEFAULT, "q.txt", 5U, RBT_VFS_RIGHT_READ) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_read(RBT_PAL_VFS_GC_CAP_DEFAULT, gfd, 0ULL, io_buf, 8U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_write(RBT_PAL_VFS_GC_CAP_DEFAULT, gfd, 0ULL, gc_body, 1U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_stat(RBT_PAL_VFS_GC_CAP_DEFAULT, "q.txt", 5U, &raw_vfs_st) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_unlink(RBT_PAL_VFS_GC_CAP_DEFAULT, "q.txt", 5U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_mkdir(RBT_PAL_VFS_GC_CAP_DEFAULT, "after", 5U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_list(RBT_PAL_VFS_GC_CAP_DEFAULT, "", 0U, raw_entries, 2U, &dir_total) != -1 ||
        (*rbt_pal_errno() != RBT_EPERM && *rbt_pal_errno() != RBT_EINVAL) ||
        rbt_pal_vfs_rename(RBT_PAL_VFS_GC_CAP_DEFAULT, "q.txt", 5U, "q2.txt", 6U) != -1 ||
        *rbt_pal_errno() != RBT_EPERM ||
        rbt_pal_vfs_truncate(RBT_PAL_VFS_GC_CAP_DEFAULT, gfd, 0ULL) != -1 ||
        *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(141);
    }
    /* Root cap (3) must continue to work cleanly and see both child's and grandchild's intact files. */
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    pal_fd_t gcheck_fd = PalVfsOpen(&vfs_ro, "sub/gc/q.txt", PAL_VFS_RIGHT_READ);
    if (gcheck_fd <= 0 ||
        PalVfsRead(&vfs_ro, gcheck_fd, 0ULL, io_buf, sizeof(io_buf)) != 16 ||
        !pal_bytes_eq(io_buf, "0123456789abcdef", 16U) ||
        PalVfsClose(&vfs_ro, gcheck_fd) != 0 ||
        PalVfsStat(&vfs_ro, "sub/gc/d1", &vfs_st) != 0 ||
        vfs_st.is_dir != 1U || vfs_st.size != 0LL) {
        rbt_pal_exit(142);
    }
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0U;
    }
    /* W9: Root cap (3) can also rename inside revoked child's subtree, then clean up. */
    if (PalVfsRename(&vfs_rw, "sub/nested/c.txt", "sub/nested/c_renamed.txt") != 0 ||
        PalVfsStat(&vfs_ro, "sub/nested/c.txt", &vfs_st) != -1 || *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(154);
    }
    /* W10: Root cap (3) can also truncate inside revoked child's subtree, then clean up. */
    pal_fd_t rfd = PalVfsOpen(&vfs_rw, "sub/nested/c_renamed.txt", PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE);
    for (size_t i = 0; i < sizeof(io_buf); i++) {
        io_buf[i] = 0xAAU;
    }
    if (rfd <= 0 ||
        PalVfsRead(&vfs_rw, rfd, 0ULL, io_buf, sizeof(io_buf)) != 8 ||
        !pal_bytes_eq(io_buf, "child-ok", 8U) ||
        PalVfsTruncate(&vfs_rw, rfd, 5ULL) != 0 ||
        PalVfsStat(&vfs_ro, "sub/nested/c_renamed.txt", &vfs_st) != 0 || vfs_st.size != 5LL ||
        PalVfsRead(&vfs_rw, rfd, 0ULL, io_buf, sizeof(io_buf)) != 5 ||
        !pal_bytes_eq(io_buf, "child", 5U) ||
        PalVfsTruncate(&vfs_rw, rfd, 8ULL) != 0 ||
        PalVfsRead(&vfs_rw, rfd, 0ULL, io_buf, sizeof(io_buf)) != 8 ||
        !pal_bytes_eq(io_buf, "child", 5U) ||
        io_buf[5] != 0U || io_buf[6] != 0U || io_buf[7] != 0U ||
        PalVfsClose(&vfs_rw, rfd) != 0 ||
        PalVfsUnlink(&vfs_rw, "sub/gc/q.txt") != 0 ||
        PalVfsUnlink(&vfs_rw, "sub/gc/d1") != 0 ||
        PalVfsUnlink(&vfs_rw, "sub/gc") != 0 ||
        PalVfsUnlink(&vfs_rw, "sub/nested/c_renamed.txt") != 0 ||
        PalVfsUnlink(&vfs_rw, "sub/nested") != 0 ||
        PalVfsUnlink(&vfs_rw, "docs/readme.txt") != 0 ||
        PalVfsUnlink(&vfs_rw, "docs") != 0 ||
        PalVfsUnlink(&vfs_rw, "empty") != 0 ||
        PalVfsMkdir(&vfs_rw, "post") != 0 ||
        PalVfsList(&vfs_ro, "", dir_entries, 4U, &dir_total) != 2 ||
        dir_total != 2ULL ||
        PalVfsUnlink(&vfs_rw, "post") != 0) {
        rbt_pal_exit(135);
    }
    const pal_net_cap_t net_none = PAL_NET_CAP_NONE;
    const pal_net_cap_t net_dns = { 20ULL, 1ULL, PAL_NET_RIGHT_DNS, 0U };
    const pal_net_cap_t net_tcp = { 21ULL, 1ULL, PAL_NET_RIGHT_TCP_CLIENT, 0U };
    pal_net_endpoint_t ep = { 4U, 0U, 0x5000U, { 127U, 0U, 0U, 1U } };
    if (PalNetSocket(&net_none, PAL_NET_RIGHT_TCP_CLIENT) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalNetConnect(&net_none, 1, &ep) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalNetSend(&net_none, 1, io_buf, sizeof(io_buf)) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalNetRecv(&net_none, 1, io_buf, sizeof(io_buf)) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalNetClose(&net_none, 1) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalNetResolve(&net_none, "example.invalid", &ep) != -1 || *rbt_pal_errno() != RBT_EPERM) {
        rbt_pal_exit(102);
    }
    if (PalNetSocket(&net_dns, PAL_NET_RIGHT_TCP_CLIENT) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalNetResolve(&net_dns, "example.invalid", &ep) != -1 || *rbt_pal_errno() != RBT_ENOSYS ||
        PalNetSocket(&net_tcp, PAL_NET_RIGHT_TCP_LISTEN) != -1 || *rbt_pal_errno() != RBT_EPERM ||
        PalNetSocket(&net_tcp, PAL_NET_RIGHT_TCP_CLIENT) != -1 || *rbt_pal_errno() != RBT_ENOSYS ||
        PalNetConnect(&net_tcp, 1, &ep) != -1 || *rbt_pal_errno() != RBT_ENOSYS ||
        PalNetSend(&net_tcp, 1, io_buf, sizeof(io_buf)) != -1 || *rbt_pal_errno() != RBT_ENOSYS ||
        PalNetRecv(&net_tcp, 1, io_buf, sizeof(io_buf)) != -1 || *rbt_pal_errno() != RBT_ENOSYS ||
        PalNetClose(&net_tcp, 1) != -1 || *rbt_pal_errno() != RBT_ENOSYS) {
        rbt_pal_exit(103);
    }

    /* Full-barrier Interlocked* 32-bit and 64-bit atomics. */
    volatile int32_t a32 = 10;
    if (PalInterlockedIncrement32(&a32) != 11 ||
        PalInterlockedDecrement32(&a32) != 10 ||
        PalInterlockedAdd32(&a32, 5) != 15 ||
        PalInterlockedExchange32(&a32, 20) != 15 ||
        PalInterlockedCompareExchange32(&a32, 99, 15) != 20 ||
        PalInterlockedCompareExchange32(&a32, 42, 20) != 20 ||
        a32 != 42) {
        rbt_pal_exit(70);
    }
    volatile int64_t a64 = 100LL;
    if (PalInterlockedIncrement64(&a64) != 101LL ||
        PalInterlockedDecrement64(&a64) != 100LL ||
        PalInterlockedAdd64(&a64, 25LL) != 125LL ||
        PalInterlockedExchange64(&a64, 200LL) != 125LL ||
        PalInterlockedCompareExchange64(&a64, 999LL, 125LL) != 200LL ||
        PalInterlockedCompareExchange64(&a64, 420LL, 200LL) != 200LL ||
        a64 != 420LL) {
        rbt_pal_exit(71);
    }

    /* Futex mutex, condvar, manual/auto-reset events & sync worker TLS isolation. */
    if (pal_mutex_init(&g_sync_mutex) != 0 ||
        pal_cond_init(&g_sync_cond) != 0 ||
        pal_event_init(&g_manual_event, 1, 0) != 0 ||
        pal_event_init(&g_auto_event, 0, 0) != 0) {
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
    if (pal_event_wait(&g_manual_event) != 0 ||
        pal_event_wait(&g_manual_event) != 0 ||   /* manual-reset stays signaled */
        pal_event_reset(&g_manual_event) != 0 ||
        pal_event_wait(&g_auto_event) != 0) {
        rbt_pal_exit(72);
    }
    if (__atomic_load_n(&g_sync_tls_ok, __ATOMIC_ACQUIRE) != 1U ||
        PalTlsGet(g_test_tls_slot) != (void *)(uintptr_t)0x11111111ULL) {
        rbt_pal_exit(73);
    }
    /* Free TLS slot, verify invalid-slot rejection, and verify generation reset on reuse. */
    if (PalTlsFree(g_test_tls_slot) != 0) {
        rbt_pal_exit(74);
    }
    if (PalTlsGet(g_test_tls_slot) != NULL || *rbt_pal_errno() != RBT_EINVAL ||
        PalTlsSet(g_test_tls_slot, (void *)(uintptr_t)1ULL) != -1 || *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(75);
    }
    uint32_t reused_slot = PalTlsAlloc();
    if (reused_slot == PAL_TLS_INVALID_INDEX || PalTlsGet(reused_slot) != NULL) {
        rbt_pal_exit(76);
    }
    if (PalTlsFree(reused_slot) != 0) {
        rbt_pal_exit(77);
    }

    /* Shm/1 + OsChan + ShmCap transfer self-test (syscalls 0x1031..0x103A). */
    if (rbt_pal_shm_create(0U, RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE) != -1 ||
        *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(160);
    }
    int64_t shm_h = rbt_pal_shm_create(2U, RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE);
    if (shm_h <= 0) {
        rbt_pal_exit(161);
    }
    uint64_t shm_va_rw = 0ULL;
    uint64_t shm_va_ro = 0ULL;
    if (rbt_pal_shm_map(shm_h, 0ULL, 0U, 2U, RBT_PROT_READWRITE, &shm_va_rw) != 0 ||
        shm_va_rw == 0ULL || (shm_va_rw & 0xFFFULL) != 0ULL) {
        rbt_pal_exit(162);
    }
    volatile uint64_t *shm_p0 = (volatile uint64_t *)(uintptr_t)shm_va_rw;
    volatile uint64_t *shm_p1 = (volatile uint64_t *)(uintptr_t)(shm_va_rw + PAL_PAGE_SIZE);
    *shm_p0 = 0x53484D3050414745ULL;
    *shm_p1 = 0x53484D3150414745ULL;
    if (rbt_pal_shm_map(shm_h, 0ULL, 0U, 1U, RBT_PROT_READONLY, &shm_va_ro) != 0 ||
        shm_va_ro == 0ULL || shm_va_ro == shm_va_rw ||
        *(volatile uint64_t *)(uintptr_t)shm_va_ro != 0x53484D3050414745ULL) {
        rbt_pal_exit(163);
    }
    uint64_t ch_a = 0ULL;
    uint64_t ch_b = 0ULL;
    if (rbt_pal_chan_create(0U, &ch_a, &ch_b) != 0 ||
        ch_a == 0ULL || ch_b == 0ULL || ch_a == ch_b) {
        rbt_pal_exit(164);
    }
    static const char chan_msg[] = "oschan-ping";
    static const char cap_msg[] = "shm-xfer";
    uint8_t ch_rx[32];
    uint32_t ch_tag = 0U;
    if (rbt_pal_chan_send(ch_a, 0x55AAU, chan_msg, sizeof(chan_msg) - 1U) != (int64_t)(sizeof(chan_msg) - 1U) ||
        (rbt_pal_chan_poll(ch_b, 1U, 0ULL) & 1LL) == 0LL ||
        rbt_pal_chan_recv(ch_b, &ch_tag, ch_rx, sizeof(ch_rx)) != (int64_t)(sizeof(chan_msg) - 1U) ||
        ch_tag != 0x55AAU ||
        !pal_bytes_eq(ch_rx, chan_msg, sizeof(chan_msg) - 1U)) {
        rbt_pal_exit(165);
    }
    if (rbt_pal_chan_send_cap(ch_a, 0x77U, cap_msg, sizeof(cap_msg) - 1U, shm_h, RBT_SHM_SEND_FLAG_MOVE) !=
        (int64_t)(sizeof(cap_msg) - 1U)) {
        rbt_pal_exit(166);
    }
    /* Move flag closed the sender handle. */
    if (rbt_pal_shm_close(shm_h) != -1 || *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(167);
    }
    int64_t rx_shm_h = 0;
    ch_tag = 0U;
    for (size_t i = 0; i < sizeof(ch_rx); i++) {
        ch_rx[i] = 0U;
    }
    if (rbt_pal_chan_recv_cap(ch_b, &ch_tag, ch_rx, sizeof(ch_rx), &rx_shm_h) != (int64_t)(sizeof(cap_msg) - 1U) ||
        ch_tag != 0x77U ||
        !pal_bytes_eq(ch_rx, cap_msg, sizeof(cap_msg) - 1U) ||
        rx_shm_h <= 0) {
        rbt_pal_exit(168);
    }
    uint64_t rx_shm_va = 0ULL;
    if (rbt_pal_shm_map(rx_shm_h, 0ULL, 0U, 2U, RBT_PROT_READONLY, &rx_shm_va) != 0 ||
        rx_shm_va == 0ULL ||
        *(volatile uint64_t *)(uintptr_t)rx_shm_va != 0x53484D3050414745ULL ||
        *(volatile uint64_t *)(uintptr_t)(rx_shm_va + PAL_PAGE_SIZE) != 0x53484D3150414745ULL) {
        rbt_pal_exit(169);
    }
    /* Sending/receiving with shm_handle = 0 reports out_shm_handle == 0. */
    int64_t no_shm_h = -1;
    ch_tag = 0U;
    if (rbt_pal_chan_send_cap(ch_a, 0x88U, "nocap", 5U, 0, 0U) != 5 ||
        rbt_pal_chan_recv_cap(ch_b, &ch_tag, ch_rx, sizeof(ch_rx), &no_shm_h) != 5 ||
        ch_tag != 0x88U ||
        !pal_bytes_eq(ch_rx, "nocap", 5U) ||
        no_shm_h != 0) {
        rbt_pal_exit(170);
    }
    if (rbt_pal_shm_unmap((void *)(uintptr_t)rx_shm_va) != 0 ||
        rbt_pal_shm_unmap((void *)(uintptr_t)shm_va_ro) != 0 ||
        rbt_pal_shm_unmap((void *)(uintptr_t)shm_va_rw) != 0 ||
        rbt_pal_shm_unmap((void *)(uintptr_t)shm_va_rw) != -1 ||
        rbt_pal_shm_close(rx_shm_h) != 0 ||
        rbt_pal_shm_close(rx_shm_h) != -1 ||
        *rbt_pal_errno() != RBT_ENOENT) {
        rbt_pal_exit(171);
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
