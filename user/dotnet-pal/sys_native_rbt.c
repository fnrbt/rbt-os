/* Freestanding capability-backed System.Native + CoreCLR PAL foundation.
 * Zero Linux syscalls, zero ambient paths, zero libc dependency, strict W^X.
 */
#include "sys_native_rbt.h"

#define PAL_MAX_RANDOM_CHUNK 4096U
#define PAL_MAX_FUTEX_WAKE   0x7FFFFFFFU
#define PAL_VM_MASK_WORDS    (PAL_VM_MAX_RES_PAGES / 64U)
#define PAL_NET_MAX_HOSTNAME 253U

/* Pure BSS reservation tracker (zero heap pointers, strict W^X exec latch). */
typedef struct pal_vm_res {
    uint32_t  active;
    uint32_t  reserved;
    uintptr_t base;
    size_t    pages;
    uint64_t  committed[PAL_VM_MASK_WORDS];
    uint64_t  ever_exec[PAL_VM_MASK_WORDS];
} pal_vm_res_t;

static pal_mutex_t g_vm_lock = PAL_MUTEX_INITIALIZER;
static pal_vm_res_t g_vm_res[PAL_VM_MAX_RESERVATIONS];

static inline int vm_bit_get(const uint64_t words[PAL_VM_MASK_WORDS], size_t idx) {
    return (int)((words[idx >> 6] >> (idx & 63U)) & 1ULL);
}

static inline void vm_bit_set(uint64_t words[PAL_VM_MASK_WORDS], size_t idx) {
    words[idx >> 6] |= (1ULL << (idx & 63U));
}

static inline void vm_bit_clear(uint64_t words[PAL_VM_MASK_WORDS], size_t idx) {
    words[idx >> 6] &= ~(1ULL << (idx & 63U));
}

static int vm_range_any_exec(const pal_vm_res_t *r, size_t start_pg, size_t count) {
    for (size_t i = 0; i < count; i++) {
        if (vm_bit_get(r->ever_exec, start_pg + i)) {
            return 1;
        }
    }
    return 0;
}

static void vm_range_set(uint64_t words[PAL_VM_MASK_WORDS], size_t start_pg, size_t count) {
    for (size_t i = 0; i < count; i++) {
        vm_bit_set(words, start_pg + i);
    }
}

static void vm_range_clear(uint64_t words[PAL_VM_MASK_WORDS], size_t start_pg, size_t count) {
    for (size_t i = 0; i < count; i++) {
        vm_bit_clear(words, start_pg + i);
    }
}

static int vm_ranges_overlap(uintptr_t a_base, size_t a_pages, uintptr_t b_base, size_t b_pages) {
    size_t a_bytes = a_pages * PAL_PAGE_SIZE;
    size_t b_bytes = b_pages * PAL_PAGE_SIZE;
    uintptr_t a_end = a_base + a_bytes;
    uintptr_t b_end = b_base + b_bytes;
    return (a_base < b_end) && (b_base < a_end);
}

static int vm_find_containing(uintptr_t addr, size_t pages, size_t *out_idx, size_t *out_start_pg) {
    for (size_t i = 0; i < PAL_VM_MAX_RESERVATIONS; i++) {
        const pal_vm_res_t *r = &g_vm_res[i];
        if (!r->active || addr < r->base) {
            continue;
        }
        size_t start_pg = (addr - r->base) / PAL_PAGE_SIZE;
        if (start_pg < r->pages && pages <= r->pages - start_pg) {
            *out_idx = i;
            *out_start_pg = start_pg;
            return 0;
        }
    }
    return -1;
}

static int vm_find_exact_base(uintptr_t addr, size_t *out_idx) {
    for (size_t i = 0; i < PAL_VM_MAX_RESERVATIONS; i++) {
        if (g_vm_res[i].active && g_vm_res[i].base == addr) {
            *out_idx = i;
            return 0;
        }
    }
    return -1;
}

static void vm_latch_exec_overlap(uintptr_t addr, size_t pages) {
    if (pages > SIZE_MAX / PAL_PAGE_SIZE || pages * PAL_PAGE_SIZE > UINTPTR_MAX - addr) {
        return;
    }
    uintptr_t end = addr + pages * PAL_PAGE_SIZE;
    for (size_t i = 0; i < PAL_VM_MAX_RESERVATIONS; i++) {
        pal_vm_res_t *r = &g_vm_res[i];
        if (!r->active) {
            continue;
        }
        uintptr_t r_end = r->base + r->pages * PAL_PAGE_SIZE;
        if (addr >= r_end || end <= r->base) {
            continue;
        }
        uintptr_t ov_lo = (addr > r->base) ? addr : r->base;
        uintptr_t ov_hi = (end < r_end) ? end : r_end;
        size_t pg_lo = (ov_lo - r->base) / PAL_PAGE_SIZE;
        size_t pg_cnt = (ov_hi - ov_lo) / PAL_PAGE_SIZE;
        vm_range_set(r->ever_exec, pg_lo, pg_cnt);
    }
}

static void vm_clear_slot(pal_vm_res_t *r) {
    r->active = 0U;
    r->reserved = 0U;
    r->base = 0U;
    r->pages = 0U;
    for (size_t w = 0; w < PAL_VM_MASK_WORDS; w++) {
        r->committed[w] = 0ULL;
        r->ever_exec[w] = 0ULL;
    }
}

static int pal_size_to_pages(size_t size, size_t *out_pages) {
    if (size == 0 || out_pages == NULL) {
        return -1;
    }
    if (size > SIZE_MAX - (PAL_PAGE_SIZE - 1ULL)) {
        return -1;
    }
    *out_pages = (size + (PAL_PAGE_SIZE - 1ULL)) / PAL_PAGE_SIZE;
    return 0;
}

static int pal_is_page_aligned(const void *ptr) {
    return (((uintptr_t)ptr & (PAL_PAGE_SIZE - 1ULL)) == 0ULL);
}

static void pal_zero_bytes(uint8_t *buf, size_t len) {
    volatile uint8_t *p = (volatile uint8_t *)buf;
    for (size_t i = 0; i < len; i++) {
        p[i] = 0U;
    }
}

int32_t SystemNative_GetCryptographicallySecureRandomBytes(uint8_t *buffer, int32_t bufferLength) {
    if (bufferLength < 0) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    if (bufferLength == 0) {
        return 0;
    }
    if (buffer == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }

    size_t remaining = (size_t)bufferLength;
    size_t offset = 0;
    while (remaining > 0) {
        size_t chunk = remaining > PAL_MAX_RANDOM_CHUNK ? PAL_MAX_RANDOM_CHUNK : remaining;
        if (rbt_pal_get_random(buffer + offset, chunk) != 0) {
            pal_zero_bytes(buffer, (size_t)bufferLength);
            return -1;
        }
        offset += chunk;
        remaining -= chunk;
    }
    return 0;
}

int64_t SystemNative_GetTimestamp(void) {
    uint64_t ns = 0;
    if (rbt_pal_clock_monotonic_ns(&ns) != 0) {
        return 0;
    }
    if (ns > (uint64_t)INT64_MAX) {
        return INT64_MAX;
    }
    return (int64_t)ns;
}

int64_t SystemNative_GetTimestampResolution(void) {
    return 1000000000LL;
}

void *PalVirtualAllocEx(void *lpAddress, size_t dwSize, uint32_t flAllocationType, uint32_t flProtect) {
    size_t pages = 0;
    const uint32_t valid_alloc = PAL_MEM_RESERVE | PAL_MEM_COMMIT;
    if (flAllocationType == 0U ||
        (flAllocationType & ~valid_alloc) != 0U ||
        pal_size_to_pages(dwSize, &pages) != 0 ||
        (lpAddress != NULL && !pal_is_page_aligned(lpAddress)) ||
        flProtect > PAL_PAGE_EXECUTE_READ) {
        *rbt_pal_errno() = RBT_EINVAL;
        return NULL;
    }

    int do_reserve = (flAllocationType & PAL_MEM_RESERVE) != 0U;
    int do_commit = (flAllocationType & PAL_MEM_COMMIT) != 0U;

    if (do_reserve) {
        if (pages > PAL_VM_MAX_RES_PAGES) {
            *rbt_pal_errno() = RBT_ENOMEM;
            return NULL;
        }
        if (pal_mutex_lock(&g_vm_lock) != 0) {
            return NULL;
        }
        size_t free_idx = PAL_VM_MAX_RESERVATIONS;
        for (size_t i = 0; i < PAL_VM_MAX_RESERVATIONS; i++) {
            if (!g_vm_res[i].active) {
                free_idx = i;
                break;
            }
        }
        if (free_idx == PAL_VM_MAX_RESERVATIONS) {
            (void)pal_mutex_unlock(&g_vm_lock);
            *rbt_pal_errno() = RBT_ENOMEM;
            return NULL;
        }
        uint32_t map_prot = do_commit ? flProtect : PAL_PAGE_NOACCESS;
        void *ptr = rbt_pal_alloc_pages((uint64_t)(uintptr_t)lpAddress, pages, map_prot);
        if (ptr == NULL) {
            int err = *rbt_pal_errno();
            (void)pal_mutex_unlock(&g_vm_lock);
            *rbt_pal_errno() = err;
            return NULL;
        }
        uintptr_t base = (uintptr_t)ptr;
        if (pages > SIZE_MAX / PAL_PAGE_SIZE || pages * PAL_PAGE_SIZE > UINTPTR_MAX - base) {
            (void)rbt_pal_free_pages(ptr, pages);
            (void)pal_mutex_unlock(&g_vm_lock);
            *rbt_pal_errno() = RBT_EINVAL;
            return NULL;
        }
        for (size_t i = 0; i < PAL_VM_MAX_RESERVATIONS; i++) {
            if (g_vm_res[i].active &&
                vm_ranges_overlap(base, pages, g_vm_res[i].base, g_vm_res[i].pages)) {
                (void)pal_mutex_unlock(&g_vm_lock);
                *rbt_pal_errno() = RBT_EINVAL;
                return NULL;
            }
        }
        pal_vm_res_t *r = &g_vm_res[free_idx];
        vm_clear_slot(r);
        r->active = 1U;
        r->base = base;
        r->pages = pages;
        if (do_commit) {
            vm_range_set(r->committed, 0U, pages);
            if (flProtect == PAL_PAGE_EXECUTE_READ) {
                vm_range_set(r->ever_exec, 0U, pages);
            }
        }
        (void)pal_mutex_unlock(&g_vm_lock);
        return ptr;
    }

    /* Commit-only: must fall strictly within an active reservation. */
    if (lpAddress == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return NULL;
    }
    if (pal_mutex_lock(&g_vm_lock) != 0) {
        return NULL;
    }
    size_t idx = 0;
    size_t start_pg = 0;
    if (vm_find_containing((uintptr_t)lpAddress, pages, &idx, &start_pg) != 0) {
        (void)pal_mutex_unlock(&g_vm_lock);
        *rbt_pal_errno() = RBT_EINVAL;
        return NULL;
    }
    pal_vm_res_t *r = &g_vm_res[idx];
    if (flProtect == PAL_PAGE_READWRITE && vm_range_any_exec(r, start_pg, pages)) {
        (void)pal_mutex_unlock(&g_vm_lock);
        *rbt_pal_errno() = RBT_EACCES;
        return NULL;
    }
    if (rbt_pal_protect_pages(lpAddress, pages, flProtect) != 0) {
        int err = *rbt_pal_errno();
        (void)pal_mutex_unlock(&g_vm_lock);
        *rbt_pal_errno() = err;
        return NULL;
    }
    vm_range_set(r->committed, start_pg, pages);
    if (flProtect == PAL_PAGE_EXECUTE_READ) {
        vm_range_set(r->ever_exec, start_pg, pages);
    }
    (void)pal_mutex_unlock(&g_vm_lock);
    return lpAddress;
}

void *PalVirtualAlloc(void *lpAddress, size_t dwSize, uint32_t flProtect) {
    return PalVirtualAllocEx(lpAddress, dwSize, PAL_MEM_RESERVE | PAL_MEM_COMMIT, flProtect);
}

int PalVirtualProtect(void *lpAddress, size_t dwSize, uint32_t flNewProtect, uint32_t *lpflOldProtect) {
    size_t pages = 0;
    if (lpAddress == NULL ||
        !pal_is_page_aligned(lpAddress) ||
        pal_size_to_pages(dwSize, &pages) != 0 ||
        flNewProtect > PAL_PAGE_EXECUTE_READ ||
        (lpflOldProtect != NULL && (((uintptr_t)lpflOldProtect & 3U) != 0U))) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    int rc = rbt_pal_protect_pages_ex(lpAddress, pages, flNewProtect, lpflOldProtect);
    if (rc == 0 && flNewProtect == PAL_PAGE_EXECUTE_READ) {
        if (pal_mutex_lock(&g_vm_lock) == 0) {
            vm_latch_exec_overlap((uintptr_t)lpAddress, pages);
            (void)pal_mutex_unlock(&g_vm_lock);
        }
    }
    return rc;
}

int PalVirtualFreeEx(void *lpAddress, size_t dwSize, uint32_t dwFreeType) {
    if (lpAddress == NULL ||
        !pal_is_page_aligned(lpAddress) ||
        (dwFreeType != PAL_MEM_DECOMMIT && dwFreeType != PAL_MEM_RELEASE)) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }

    if (dwFreeType == PAL_MEM_DECOMMIT) {
        size_t pages = 0;
        if (pal_size_to_pages(dwSize, &pages) != 0) {
            *rbt_pal_errno() = RBT_EINVAL;
            return -1;
        }
        if (pal_mutex_lock(&g_vm_lock) != 0) {
            return -1;
        }
        size_t idx = 0;
        size_t start_pg = 0;
        if (vm_find_containing((uintptr_t)lpAddress, pages, &idx, &start_pg) != 0) {
            (void)pal_mutex_unlock(&g_vm_lock);
            *rbt_pal_errno() = RBT_EINVAL;
            return -1;
        }
        pal_vm_res_t *r = &g_vm_res[idx];
        if (vm_range_any_exec(r, start_pg, pages)) {
            (void)pal_mutex_unlock(&g_vm_lock);
            *rbt_pal_errno() = RBT_EACCES;
            return -1;
        }
        if (rbt_pal_protect_pages(lpAddress, pages, RBT_PROT_NOACCESS) != 0) {
            int err = *rbt_pal_errno();
            (void)pal_mutex_unlock(&g_vm_lock);
            *rbt_pal_errno() = err;
            return -1;
        }
        vm_range_clear(r->committed, start_pg, pages);
        (void)pal_mutex_unlock(&g_vm_lock);
        return 0;
    }

    /* PAL_MEM_RELEASE: must pass reservation base and either dwSize == 0 or exact reservation size. */
    if (pal_mutex_lock(&g_vm_lock) != 0) {
        return -1;
    }
    size_t idx = 0;
    if (vm_find_exact_base((uintptr_t)lpAddress, &idx) != 0) {
        (void)pal_mutex_unlock(&g_vm_lock);
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    pal_vm_res_t *r = &g_vm_res[idx];
    if (dwSize != 0U) {
        size_t pages = 0;
        if (pal_size_to_pages(dwSize, &pages) != 0 || pages != r->pages) {
            (void)pal_mutex_unlock(&g_vm_lock);
            *rbt_pal_errno() = RBT_EINVAL;
            return -1;
        }
    }
    if (vm_range_any_exec(r, 0U, r->pages)) {
        (void)pal_mutex_unlock(&g_vm_lock);
        *rbt_pal_errno() = RBT_EACCES;
        return -1;
    }
    if (rbt_pal_free_pages(lpAddress, r->pages) != 0) {
        int err = *rbt_pal_errno();
        (void)pal_mutex_unlock(&g_vm_lock);
        *rbt_pal_errno() = err;
        return -1;
    }
    vm_clear_slot(r);
    (void)pal_mutex_unlock(&g_vm_lock);
    return 0;
}

int PalVirtualFree(void *lpAddress, size_t dwSize) {
    if (dwSize == 0U) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    return PalVirtualFreeEx(lpAddress, dwSize, PAL_MEM_RELEASE);
}

int64_t PalCreateThread(rbt_pal_thread_entry_t entry, void *stack_base, size_t stack_size, uint64_t arg0) {
    if (entry == NULL || stack_base == NULL || stack_size < PAL_PAGE_SIZE) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    uintptr_t base = (uintptr_t)stack_base;
    if (stack_size > UINTPTR_MAX - base) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    uintptr_t top = (base + stack_size) & ~(uintptr_t)15U;
    if (top <= base + 16U) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    top -= 16U;
    return rbt_pal_spawn_thread(entry, (void *)top, arg0);
}

int pal_mutex_init(pal_mutex_t *m) {
    if (m == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    __atomic_store_n(&m->state, 0U, __ATOMIC_RELEASE);
    return 0;
}

int pal_mutex_trylock(pal_mutex_t *m) {
    if (m == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    uint32_t expected = 0U;
    if (__atomic_compare_exchange_n(
            &m->state, &expected, 1U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
        return 0;
    }
    *rbt_pal_errno() = RBT_EAGAIN;
    return -1;
}

int pal_mutex_lock(pal_mutex_t *m) {
    if (m == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    uint32_t expected = 0U;
    if (__atomic_compare_exchange_n(
            &m->state, &expected, 1U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
        return 0;
    }
    if (expected != 2U) {
        expected = __atomic_exchange_n(&m->state, 2U, __ATOMIC_ACQUIRE);
    }
    while (expected != 0U) {
        int rc = rbt_pal_futex_wait(&m->state, 2U, 0ULL);
        if (rc < 0 && *rbt_pal_errno() != RBT_EAGAIN) {
            return -1;
        }
        expected = __atomic_exchange_n(&m->state, 2U, __ATOMIC_ACQUIRE);
    }
    return 0;
}

int pal_mutex_unlock(pal_mutex_t *m) {
    if (m == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    if (__atomic_load_n(&m->state, __ATOMIC_RELAXED) == 0U) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    uint32_t prev = __atomic_exchange_n(&m->state, 0U, __ATOMIC_RELEASE);
    if (prev == 0U) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    if (prev == 2U) {
        if (rbt_pal_futex_wake(&m->state, 1U) < 0) {
            return -1;
        }
    }
    return 0;
}

int pal_cond_init(pal_cond_t *c) {
    if (c == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    __atomic_store_n(&c->seq, 0U, __ATOMIC_RELEASE);
    return 0;
}

int pal_cond_wait(pal_cond_t *c, pal_mutex_t *m) {
    if (c == NULL || m == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    uint32_t seq = __atomic_load_n(&c->seq, __ATOMIC_RELAXED);
    if (pal_mutex_unlock(m) != 0) {
        return -1;
    }
    int wait_rc = rbt_pal_futex_wait(&c->seq, seq, 0ULL);
    int wait_err = (wait_rc < 0) ? *rbt_pal_errno() : RBT_OK;
    int lock_rc = pal_mutex_lock(m);
    if (lock_rc != 0) {
        return -1;
    }
    if (wait_rc < 0 && wait_err != RBT_EAGAIN) {
        *rbt_pal_errno() = wait_err;
        return -1;
    }
    return 0;
}

int pal_cond_signal(pal_cond_t *c) {
    if (c == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    __atomic_fetch_add(&c->seq, 1U, __ATOMIC_RELEASE);
    return (rbt_pal_futex_wake(&c->seq, 1U) < 0) ? -1 : 0;
}

int pal_cond_broadcast(pal_cond_t *c) {
    if (c == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    __atomic_fetch_add(&c->seq, 1U, __ATOMIC_RELEASE);
    return (rbt_pal_futex_wake(&c->seq, PAL_MAX_FUTEX_WAKE) < 0) ? -1 : 0;
}

/* ---- Futex-backed manual/auto-reset event primitives ---- */

int pal_event_init(pal_event_t *ev, int manual_reset, int initial_state) {
    if (ev == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    ev->manual_reset = manual_reset ? 1U : 0U;
    __atomic_store_n(&ev->signaled, initial_state ? 1U : 0U, __ATOMIC_RELEASE);
    return 0;
}

int pal_event_set(pal_event_t *ev) {
    if (ev == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    __atomic_store_n(&ev->signaled, 1U, __ATOMIC_RELEASE);
    uint32_t max_wake = ev->manual_reset ? PAL_MAX_FUTEX_WAKE : 1U;
    return (rbt_pal_futex_wake(&ev->signaled, max_wake) < 0) ? -1 : 0;
}

int pal_event_reset(pal_event_t *ev) {
    if (ev == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    __atomic_store_n(&ev->signaled, 0U, __ATOMIC_RELEASE);
    return 0;
}

int pal_event_wait(pal_event_t *ev) {
    if (ev == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    if (ev->manual_reset) {
        while (__atomic_load_n(&ev->signaled, __ATOMIC_ACQUIRE) == 0U) {
            int rc = rbt_pal_futex_wait(&ev->signaled, 0U, 0ULL);
            if (rc < 0 && *rbt_pal_errno() != RBT_EAGAIN) {
                return -1;
            }
        }
        return 0;
    }
    for (;;) {
        uint32_t expected = 1U;
        if (__atomic_compare_exchange_n(
                &ev->signaled, &expected, 0U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
            return 0;
        }
        int rc = rbt_pal_futex_wait(&ev->signaled, 0U, 0ULL);
        if (rc < 0 && *rbt_pal_errno() != RBT_EAGAIN) {
            return -1;
        }
    }
}

/* ---- Capability-scoped Packages/1 & log helpers (no PalGetModuleFileName) ---- */

int64_t PalPkgOpen(uint64_t pkg_cap, uint64_t hash_hi, uint64_t hash_lo, uint64_t *out_size) {
    return rbt_pal_pkg_open_asset(pkg_cap, hash_hi, hash_lo, out_size);
}

int64_t PalPkgRead(int64_t asset_handle, uint64_t offset, void *dst, size_t len) {
    return rbt_pal_pkg_read_asset(asset_handle, offset, dst, len);
}

int PalPkgClose(int64_t asset_handle) {
    return rbt_pal_pkg_close_asset(asset_handle);
}

int64_t PalWriteLog(uint64_t log_cap, const void *buf, size_t len) {
    return rbt_pal_write_log(log_cap, buf, len);
}

/* ---- Per-thread TLS slots backed by rbt_pal_tls_t ---- */

static uint32_t g_tls_alloc_mask;
static uint32_t g_tls_gen[PAL_TLS_MAX_SLOTS];

uint32_t PalTlsAlloc(void) {
    uint32_t mask = __atomic_load_n(&g_tls_alloc_mask, __ATOMIC_ACQUIRE);
    for (;;) {
        if (mask == 0xFFFFFFFFU) {
            *rbt_pal_errno() = RBT_ENOMEM;
            return PAL_TLS_INVALID_INDEX;
        }
        uint32_t idx = 0U;
        while (idx < PAL_TLS_MAX_SLOTS && ((mask & (1U << idx)) != 0U)) {
            idx++;
        }
        uint32_t desired = mask | (1U << idx);
        if (__atomic_compare_exchange_n(
                &g_tls_alloc_mask, &mask, desired, 0, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
            if (__atomic_load_n(&g_tls_gen[idx], __ATOMIC_RELAXED) == 0U) {
                __atomic_store_n(&g_tls_gen[idx], 1U, __ATOMIC_RELEASE);
            }
            return idx;
        }
    }
}

int PalTlsFree(uint32_t slot_index) {
    if (slot_index >= PAL_TLS_MAX_SLOTS) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    uint32_t bit = 1U << slot_index;
    if ((__atomic_load_n(&g_tls_alloc_mask, __ATOMIC_ACQUIRE) & bit) == 0U) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    rbt_pal_tls_t *tls = rbt_pal_current_tls();
    tls->slots[slot_index] = NULL;
    tls->slot_gen[slot_index] = 0U;
    uint32_t next_gen = __atomic_add_fetch(&g_tls_gen[slot_index], 1U, __ATOMIC_RELEASE);
    if (next_gen == 0U) {
        __atomic_store_n(&g_tls_gen[slot_index], 1U, __ATOMIC_RELEASE);
    }
    __atomic_fetch_and(&g_tls_alloc_mask, ~bit, __ATOMIC_RELEASE);
    return 0;
}

void *PalTlsGet(uint32_t slot_index) {
    if (slot_index >= PAL_TLS_MAX_SLOTS ||
        ((__atomic_load_n(&g_tls_alloc_mask, __ATOMIC_ACQUIRE) & (1U << slot_index)) == 0U)) {
        *rbt_pal_errno() = RBT_EINVAL;
        return NULL;
    }
    uint32_t gen = __atomic_load_n(&g_tls_gen[slot_index], __ATOMIC_ACQUIRE);
    rbt_pal_tls_t *tls = rbt_pal_current_tls();
    if (tls->slot_gen[slot_index] != gen) {
        return NULL;
    }
    return tls->slots[slot_index];
}

int PalTlsSet(uint32_t slot_index, void *value) {
    if (slot_index >= PAL_TLS_MAX_SLOTS ||
        ((__atomic_load_n(&g_tls_alloc_mask, __ATOMIC_ACQUIRE) & (1U << slot_index)) == 0U)) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    uint32_t gen = __atomic_load_n(&g_tls_gen[slot_index], __ATOMIC_ACQUIRE);
    rbt_pal_tls_t *tls = rbt_pal_current_tls();
    tls->slots[slot_index] = value;
    tls->slot_gen[slot_index] = gen;
    return 0;
}

/* ---- Full-barrier Interlocked* atomics ---- */

int32_t PalInterlockedIncrement32(volatile int32_t *addend) {
    return __atomic_add_fetch(addend, 1, __ATOMIC_SEQ_CST);
}

int32_t PalInterlockedDecrement32(volatile int32_t *addend) {
    return __atomic_sub_fetch(addend, 1, __ATOMIC_SEQ_CST);
}

int32_t PalInterlockedExchange32(volatile int32_t *target, int32_t value) {
    return __atomic_exchange_n(target, value, __ATOMIC_SEQ_CST);
}

int32_t PalInterlockedCompareExchange32(volatile int32_t *dest, int32_t exchange, int32_t comparand) {
    __atomic_compare_exchange_n(dest, &comparand, exchange, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return comparand;
}

int32_t PalInterlockedAdd32(volatile int32_t *addend, int32_t value) {
    return __atomic_add_fetch(addend, value, __ATOMIC_SEQ_CST);
}

int64_t PalInterlockedIncrement64(volatile int64_t *addend) {
    return __atomic_add_fetch(addend, 1LL, __ATOMIC_SEQ_CST);
}

int64_t PalInterlockedDecrement64(volatile int64_t *addend) {
    return __atomic_sub_fetch(addend, 1LL, __ATOMIC_SEQ_CST);
}

int64_t PalInterlockedExchange64(volatile int64_t *target, int64_t value) {
    return __atomic_exchange_n(target, value, __ATOMIC_SEQ_CST);
}

int64_t PalInterlockedCompareExchange64(volatile int64_t *dest, int64_t exchange, int64_t comparand) {
    __atomic_compare_exchange_n(dest, &comparand, exchange, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return comparand;
}

int64_t PalInterlockedAdd64(volatile int64_t *addend, int64_t value) {
    return __atomic_add_fetch(addend, value, __ATOMIC_SEQ_CST);
}

/* ---- Capability-scoped VfsScope syscalls (0x1014..0x101E) & netsvc ABI stubs ---- */

static int pal_vfs_check_cap(const pal_vfs_cap_t *cap, uint32_t required_rights) {
    if (cap == NULL || cap->handle == 0ULL || cap->generation == 0ULL) {
        *rbt_pal_errno() = RBT_EPERM;
        return -1;
    }
    if ((cap->rights & required_rights) != required_rights) {
        *rbt_pal_errno() = RBT_EPERM;
        return -1;
    }
    return 0;
}

static int pal_vfs_validate_rel_path(const char *path, int allow_empty, size_t *out_len) {
    if (path == NULL || out_len == NULL) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    if (path[0] == '\0') {
        if (allow_empty) {
            *out_len = 0U;
            return 0;
        }
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    /* Reject ambient absolute paths immediately. */
    if (path[0] == '/') {
        *rbt_pal_errno() = RBT_EPERM;
        return -1;
    }
    size_t segments = 0U;
    size_t seg_len = 0U;
    size_t seg_start = 0U;
    size_t max_total = (size_t)PAL_VFS_MAX_SEGMENTS * ((size_t)PAL_VFS_MAX_SEGMENT_LEN + 1U);
    for (size_t i = 0; i <= max_total; i++) {
        unsigned char c = (unsigned char)path[i];
        if (c == '\0' || c == '/') {
            if (seg_len == 0U || seg_len > PAL_VFS_MAX_SEGMENT_LEN) {
                *rbt_pal_errno() = RBT_EINVAL;
                return -1;
            }
            if (seg_len == 1U && path[seg_start] == '.') {
                *rbt_pal_errno() = RBT_EINVAL;
                return -1;
            }
            if (seg_len == 2U && path[seg_start] == '.' && path[seg_start + 1U] == '.') {
                *rbt_pal_errno() = RBT_EPERM;
                return -1;
            }
            segments++;
            if (segments > PAL_VFS_MAX_SEGMENTS) {
                *rbt_pal_errno() = RBT_EINVAL;
                return -1;
            }
            if (c == '\0') {
                *out_len = i;
                return 0;
            }
            seg_start = i + 1U;
            seg_len = 0U;
        } else {
            if (c < 0x20U || c >= 0x7FU || c == '\\') {
                *rbt_pal_errno() = RBT_EINVAL;
                return -1;
            }
            seg_len++;
            if (seg_len > PAL_VFS_MAX_SEGMENT_LEN) {
                *rbt_pal_errno() = RBT_EINVAL;
                return -1;
            }
        }
    }
    *rbt_pal_errno() = RBT_EINVAL;
    return -1;
}

static int pal_net_check_cap(const pal_net_cap_t *cap, uint32_t required_rights) {
    if (cap == NULL || cap->handle == 0ULL || cap->generation == 0ULL) {
        *rbt_pal_errno() = RBT_EPERM;
        return -1;
    }
    if ((cap->rights & required_rights) != required_rights) {
        *rbt_pal_errno() = RBT_EPERM;
        return -1;
    }
    return 0;
}

static int pal_net_validate_hostname(const char *hostname) {
    if (hostname == NULL || hostname[0] == '\0') {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    for (size_t i = 0; i <= PAL_NET_MAX_HOSTNAME; i++) {
        unsigned char c = (unsigned char)hostname[i];
        if (c == '\0') {
            return (i > 0U) ? 0 : -1;
        }
        if (i == PAL_NET_MAX_HOSTNAME || c <= 0x20U || c >= 0x7FU || c == '/') {
            *rbt_pal_errno() = RBT_EINVAL;
            return -1;
        }
    }
    *rbt_pal_errno() = RBT_EINVAL;
    return -1;
}

pal_fd_t PalVfsOpen(const pal_vfs_cap_t *cap, const char *rel_path, uint32_t open_rights) {
    if (pal_vfs_check_cap(cap, 0U) != 0) {
        return -1;
    }
    const uint32_t valid_rights = PAL_VFS_RIGHT_READ | PAL_VFS_RIGHT_WRITE;
    if (open_rights == 0U || (open_rights & ~valid_rights) != 0U) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    if (pal_vfs_check_cap(cap, open_rights) != 0) {
        return -1;
    }
    size_t path_len = 0U;
    if (pal_vfs_validate_rel_path(rel_path, 0, &path_len) != 0) {
        return -1;
    }
    return rbt_pal_vfs_open(cap->handle, rel_path, path_len, open_rights);
}

int64_t PalVfsRead(const pal_vfs_cap_t *cap, pal_fd_t fd, uint64_t offset, void *dst, size_t len) {
    if (pal_vfs_check_cap(cap, PAL_VFS_RIGHT_READ) != 0) {
        return -1;
    }
    if (fd <= 0 || offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX || (len > 0U && dst == NULL)) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    return rbt_pal_vfs_read(cap->handle, fd, offset, dst, len);
}

int64_t PalVfsWrite(const pal_vfs_cap_t *cap, pal_fd_t fd, uint64_t offset, const void *src, size_t len) {
    if (pal_vfs_check_cap(cap, PAL_VFS_RIGHT_WRITE) != 0) {
        return -1;
    }
    if (fd <= 0 || offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX || (len > 0U && src == NULL)) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    return rbt_pal_vfs_write(cap->handle, fd, offset, src, len);
}

int PalVfsStat(const pal_vfs_cap_t *cap, const char *rel_path, pal_vfs_stat_t *out_stat) {
    if (pal_vfs_check_cap(cap, PAL_VFS_RIGHT_READ) != 0) {
        return -1;
    }
    size_t path_len = 0U;
    if (out_stat == NULL || pal_vfs_validate_rel_path(rel_path, 1, &path_len) != 0) {
        if (out_stat == NULL) {
            *rbt_pal_errno() = RBT_EINVAL;
        }
        return -1;
    }
    rbt_pal_vfs_stat_t raw_st = { 0U, 0U, 0LL };
    if (rbt_pal_vfs_stat(cap->handle, rel_path, path_len, &raw_st) != 0) {
        return -1;
    }
    out_stat->is_dir = raw_st.is_dir;
    out_stat->reserved = raw_st.reserved;
    out_stat->size = raw_st.size;
    return 0;
}

int PalVfsClose(const pal_vfs_cap_t *cap, pal_fd_t fd) {
    if (pal_vfs_check_cap(cap, 0U) != 0) {
        return -1;
    }
    if (fd <= 0) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    return rbt_pal_vfs_close(cap->handle, fd);
}

_Static_assert(sizeof(rbt_pal_vfs_dirent_t) == 80U, "rbt_pal_vfs_dirent_t ABI size");
_Static_assert(sizeof(pal_vfs_dirent_t) == sizeof(rbt_pal_vfs_dirent_t), "pal_vfs_dirent_t ABI size");
_Static_assert(_Alignof(pal_vfs_dirent_t) == _Alignof(rbt_pal_vfs_dirent_t), "pal_vfs_dirent_t align");

int PalVfsUnlink(const pal_vfs_cap_t *cap, const char *rel_path) {
    if (pal_vfs_check_cap(cap, PAL_VFS_RIGHT_WRITE) != 0) {
        return -1;
    }
    size_t path_len = 0U;
    if (pal_vfs_validate_rel_path(rel_path, 0, &path_len) != 0) {
        return -1;
    }
    return rbt_pal_vfs_unlink(cap->handle, rel_path, path_len);
}

int PalVfsMkdir(const pal_vfs_cap_t *cap, const char *rel_path) {
    if (pal_vfs_check_cap(cap, PAL_VFS_RIGHT_WRITE) != 0) {
        return -1;
    }
    size_t path_len = 0U;
    if (pal_vfs_validate_rel_path(rel_path, 0, &path_len) != 0) {
        return -1;
    }
    return rbt_pal_vfs_mkdir(cap->handle, rel_path, path_len);
}

/* Route granted PalVfsRename through RBT_SYS_VFS_RENAME (0x101D) backed by
 * VfsScope.rename; keep capability, write-right, and path containment guards.
 */
int PalVfsRename(const pal_vfs_cap_t *cap, const char *old_rel_path, const char *new_rel_path) {
    if (pal_vfs_check_cap(cap, PAL_VFS_RIGHT_WRITE) != 0) {
        return -1;
    }
    size_t old_len = 0U;
    size_t new_len = 0U;
    if (pal_vfs_validate_rel_path(old_rel_path, 0, &old_len) != 0 ||
        pal_vfs_validate_rel_path(new_rel_path, 0, &new_len) != 0) {
        return -1;
    }
    return rbt_pal_vfs_rename(cap->handle, old_rel_path, old_len, new_rel_path, new_len);
}

/* Route granted PalVfsTruncate through RBT_SYS_VFS_TRUNCATE (0x101E) backed by
 * VfsScope.truncate; keep capability, write-right, fd, and size bounds guards.
 */
int PalVfsTruncate(const pal_vfs_cap_t *cap, pal_fd_t fd, uint64_t new_size) {
    if (pal_vfs_check_cap(cap, PAL_VFS_RIGHT_WRITE) != 0) {
        return -1;
    }
    if (fd <= 0 || new_size > (uint64_t)INT64_MAX) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    return rbt_pal_vfs_truncate(cap->handle, fd, new_size);
}

int64_t PalVfsList(
    const pal_vfs_cap_t *cap,
    const char *rel_path,
    pal_vfs_dirent_t *out_entries,
    size_t max_entries,
    uint64_t *out_total)
{
    if (pal_vfs_check_cap(cap, PAL_VFS_RIGHT_READ) != 0) {
        return -1;
    }
    size_t path_len = 0U;
    if (pal_vfs_validate_rel_path(rel_path, 1, &path_len) != 0) {
        return -1;
    }
    if ((max_entries > 0U && out_entries == NULL) ||
        max_entries > (size_t)RBT_PAL_VFS_MAX_LIST_ENTRIES ||
        (out_total != NULL && (((uintptr_t)out_total & 7U) != 0U))) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    return rbt_pal_vfs_list(
        cap->handle,
        rel_path,
        path_len,
        (rbt_pal_vfs_dirent_t *)out_entries,
        max_entries,
        out_total);
}

int PalVfsRevoke(const pal_vfs_cap_t *cap) {
    if (pal_vfs_check_cap(cap, 0U) != 0) {
        return -1;
    }
    return rbt_pal_vfs_revoke(cap->handle);
}

pal_fd_t PalNetSocket(const pal_net_cap_t *cap, uint32_t kind) {
    if (pal_net_check_cap(cap, 0U) != 0) {
        return -1;
    }
    if (kind != PAL_NET_RIGHT_TCP_CLIENT &&
        kind != PAL_NET_RIGHT_TCP_LISTEN &&
        kind != PAL_NET_RIGHT_UDP) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    if (pal_net_check_cap(cap, kind) != 0) {
        return -1;
    }
    *rbt_pal_errno() = RBT_ENOSYS;
    return -1;
}

int PalNetConnect(const pal_net_cap_t *cap, pal_fd_t sock, const pal_net_endpoint_t *ep) {
    if (pal_net_check_cap(cap, 0U) != 0) {
        return -1;
    }
    if ((cap->rights & (PAL_NET_RIGHT_TCP_CLIENT | PAL_NET_RIGHT_UDP)) == 0U) {
        *rbt_pal_errno() = RBT_EPERM;
        return -1;
    }
    if (sock <= 0 || ep == NULL || (ep->addr_len != 4U && ep->addr_len != 16U) || ep->port == 0U) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    *rbt_pal_errno() = RBT_ENOSYS;
    return -1;
}

int64_t PalNetSend(const pal_net_cap_t *cap, pal_fd_t sock, const void *buf, size_t len) {
    if (pal_net_check_cap(cap, 0U) != 0) {
        return -1;
    }
    if ((cap->rights & (PAL_NET_RIGHT_TCP_CLIENT | PAL_NET_RIGHT_TCP_LISTEN | PAL_NET_RIGHT_UDP)) == 0U) {
        *rbt_pal_errno() = RBT_EPERM;
        return -1;
    }
    if (sock <= 0 || len > (size_t)INT64_MAX || (len > 0U && buf == NULL)) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    *rbt_pal_errno() = RBT_ENOSYS;
    return -1;
}

int64_t PalNetRecv(const pal_net_cap_t *cap, pal_fd_t sock, void *buf, size_t len) {
    if (pal_net_check_cap(cap, 0U) != 0) {
        return -1;
    }
    if ((cap->rights & (PAL_NET_RIGHT_TCP_CLIENT | PAL_NET_RIGHT_TCP_LISTEN | PAL_NET_RIGHT_UDP)) == 0U) {
        *rbt_pal_errno() = RBT_EPERM;
        return -1;
    }
    if (sock <= 0 || len > (size_t)INT64_MAX || (len > 0U && buf == NULL)) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    *rbt_pal_errno() = RBT_ENOSYS;
    return -1;
}

int PalNetClose(const pal_net_cap_t *cap, pal_fd_t sock) {
    if (pal_net_check_cap(cap, 0U) != 0) {
        return -1;
    }
    if (sock <= 0) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    *rbt_pal_errno() = RBT_ENOSYS;
    return -1;
}

int PalNetResolve(const pal_net_cap_t *cap, const char *hostname, pal_net_endpoint_t *out_ep) {
    if (pal_net_check_cap(cap, PAL_NET_RIGHT_DNS) != 0) {
        return -1;
    }
    if (out_ep == NULL || pal_net_validate_hostname(hostname) != 0) {
        if (out_ep == NULL) {
            *rbt_pal_errno() = RBT_EINVAL;
        }
        return -1;
    }
    *rbt_pal_errno() = RBT_ENOSYS;
    return -1;
}
