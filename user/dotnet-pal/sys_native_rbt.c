/* Freestanding capability-backed System.Native + CoreCLR PAL foundation.
 * Zero Linux syscalls, zero ambient paths, zero libc dependency, strict W^X.
 */
#include "sys_native_rbt.h"

#define PAL_MAX_RANDOM_CHUNK 4096U
#define PAL_MAX_FUTEX_WAKE   0x7FFFFFFFU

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
    if (rbt_pal_clock_now_ns(&ns) != 0) {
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

void *PalVirtualAlloc(void *lpAddress, size_t dwSize, uint32_t flProtect) {
    size_t pages = 0;
    if (pal_size_to_pages(dwSize, &pages) != 0 ||
        (lpAddress != NULL && !pal_is_page_aligned(lpAddress)) ||
        flProtect > PAL_PAGE_EXECUTE_READ) {
        *rbt_pal_errno() = RBT_EINVAL;
        return NULL;
    }
    return rbt_pal_alloc_pages((uint64_t)(uintptr_t)lpAddress, pages, flProtect);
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
    return rbt_pal_protect_pages_ex(lpAddress, pages, flNewProtect, lpflOldProtect);
}

int PalVirtualFree(void *lpAddress, size_t dwSize) {
    size_t pages = 0;
    if (lpAddress == NULL ||
        !pal_is_page_aligned(lpAddress) ||
        pal_size_to_pages(dwSize, &pages) != 0) {
        *rbt_pal_errno() = RBT_EINVAL;
        return -1;
    }
    return rbt_pal_free_pages(lpAddress, pages);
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
