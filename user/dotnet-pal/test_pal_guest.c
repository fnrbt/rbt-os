/* Tiny freestanding guest smoke test for the rbt-os capability PAL.
 * Exercises:
 *   1. Per-thread %fs TLS setup & %fs-relative errno slot
 *   2. Page alloc / protect (including strict W^X rejection) / free
 *   3. Multi-thread spawn + futex wait/wake + exit_thread
 *   4. #PF fault upcall registration
 *   5. Monotonic clock + RNG
 *   6. Content-addressed Packages/1 asset open (capability handle, zero paths)
 */
#include "rbt_pal.h"

static rbt_pal_tls_t g_main_tls;
static rbt_pal_tls_t g_worker_tls;
static _Alignas(16) uint8_t g_worker_stack[4096];
static uint32_t g_futex_word;
static volatile uint64_t g_last_fault_va;
static volatile uint64_t g_last_fault_err;

static void fault_upcall(uint64_t fault_va, uint64_t error_code) {
    g_last_fault_va = fault_va;
    g_last_fault_err = error_code;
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

_Noreturn void _start(uint64_t pkg_cap) {
    /* 1. %fs TLS & errno slot. */
    if (rbt_pal_init_tls(&g_main_tls) != RBT_OK) {
        rbt_pal_exit(1);
    }
    *rbt_pal_errno() = 7;
    if (*rbt_pal_errno() != 7) {
        rbt_pal_exit(2);
    }

    /* 2. Page alloc, protect (strict no RWX), free. */
    void *page = rbt_pal_alloc_pages(0, 1, RBT_PROT_READWRITE);
    if (page == NULL) {
        rbt_pal_exit(3);
    }
    /* Attempting an out-of-range (RWX-like) flag must fail with RBT_EINVAL. */
    if (rbt_pal_protect_pages(page, 1, 99U) != -1 || *rbt_pal_errno() != RBT_EINVAL) {
        rbt_pal_exit(4);
    }
    if (rbt_pal_protect_pages(page, 1, RBT_PROT_READONLY) != 0) {
        rbt_pal_exit(5);
    }
    if (rbt_pal_free_pages(page, 1) != 0) {
        rbt_pal_exit(6);
    }

    /* 3. Register #PF fault upcall. */
    if (rbt_pal_register_fault_upcall(fault_upcall) != 0) {
        rbt_pal_exit(7);
    }

    /* 4. Monotonic clock + entropy. */
    uint64_t now_ns = 0;
    uint8_t entropy[16];
    if (rbt_pal_clock_now_ns(&now_ns) != 0) {
        rbt_pal_exit(8);
    }
    if (rbt_pal_get_random(entropy, sizeof(entropy)) != 0) {
        rbt_pal_exit(9);
    }

    /* 5. Spawn worker thread + futex wait/wake. */
    __atomic_store_n(&g_futex_word, 0U, __ATOMIC_RELEASE);
    void *worker_sp = &g_worker_stack[sizeof(g_worker_stack)];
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

    /* 6. Open a package asset by capability handle + content hash (zero paths). */
    uint64_t asset_size = 0;
    int64_t asset_handle = rbt_pal_pkg_open_asset(
        pkg_cap,
        0x0123456789ABCDEFULL,
        0xFEDCBA9876543210ULL,
        &asset_size);
    if (asset_handle < 0) {
        rbt_pal_exit(13);
    }

    (void)now_ns;
    (void)entropy;
    (void)asset_size;
    rbt_pal_exit(0);
}
