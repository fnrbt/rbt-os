/* Freestanding guest smoke test for the rbt-os capability PAL.
 * Exercises ALL 13 PAL syscalls under UmSandbox cooperative multi-threading:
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
 */
#include "rbt_pal.h"

static rbt_pal_tls_t g_main_tls;
static rbt_pal_tls_t g_worker_tls;
static rbt_pal_tls_t g_fault_tls;
static _Alignas(16) uint8_t g_worker_stack[4096];
static _Alignas(16) uint8_t g_fault_stack[4096];

static uint32_t g_futex_word;
static uint32_t g_fault_done_futex;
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

    /* 7. Open a package asset by capability handle + content hash (zero paths). */
    uint64_t asset_size = 0;
    int64_t asset_handle = rbt_pal_pkg_open_asset(
        pkg_cap,
        0x0123456789ABCDEFULL,
        0xFEDCBA9876543210ULL,
        &asset_size);
    if (asset_handle <= 0 || asset_size != 15ULL) {
        rbt_pal_exit(13);
    }

    (void)entropy;
    rbt_pal_exit(0);
}

__attribute__((naked, noreturn)) void _start(void) {
    __asm__ volatile(
        "andq $-16, %rsp\n"
        "call pal_main\n"
        "ud2\n");
}
