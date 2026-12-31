/* Freestanding x86-64 capability syscall wrappers for rbt-os ring-3 user processes.
 * Zero Linux syscalls, zero ambient paths, zero libc dependency.
 *
 * All per-service operations (Vfs/1, Packages/1, Blob/1, Log/1, Surface/1,
 * Block/1, Net/1) are marshaled as CapRpc (RVL1) frames over the pre-granted
 * synchronous OsChan (RBT_PAL_CHAN_CAP_DEFAULT = 10) and Shm/1 capabilities.
 *
 * IMPORTANT AUDIT INVARIANT: Every raw `syscall` instruction MUST remain
 * inside an exported `rbt_pal_*` function (verified by build_musl_sysroot.sh).
 */
#include "rbt_pal.h"
#include "rbt_ring.h"

#ifndef __x86_64__
#error "user/dotnet-pal requires x86-64"
#endif

static inline int64_t rbt_syscall6(
    int64_t nr,
    int64_t a0,
    int64_t a1,
    int64_t a2,
    int64_t a3,
    int64_t a4,
    int64_t a5)
{
    int64_t ret;
    register int64_t r10 __asm__("r10") = a3;
    register int64_t r8  __asm__("r8")  = a4;
    register int64_t r9  __asm__("r9")  = a5;
    __asm__ volatile(
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a0), "S"(a1), "d"(a2), "r"(r10), "r"(r8), "r"(r9)
        : "rcx", "r11", "memory");
    return ret;
}

static inline int64_t rbt_syscall1(int64_t nr, int64_t a0) {
    return rbt_syscall6(nr, a0, 0, 0, 0, 0, 0);
}

static inline int64_t rbt_syscall2(int64_t nr, int64_t a0, int64_t a1) {
    return rbt_syscall6(nr, a0, a1, 0, 0, 0, 0);
}

static inline int64_t rbt_syscall3(int64_t nr, int64_t a0, int64_t a1, int64_t a2) {
    return rbt_syscall6(nr, a0, a1, a2, 0, 0, 0);
}

static inline int64_t rbt_syscall4(int64_t nr, int64_t a0, int64_t a1, int64_t a2, int64_t a3) {
    return rbt_syscall6(nr, a0, a1, a2, a3, 0, 0);
}

static inline int64_t rbt_syscall5(
    int64_t nr, int64_t a0, int64_t a1, int64_t a2, int64_t a3, int64_t a4) {
    return rbt_syscall6(nr, a0, a1, a2, a3, a4, 0);
}

/* Read the current thread's control block pointer via `%fs:0` (SysV TLS self-pointer). */
rbt_pal_tls_t *rbt_pal_current_tls(void) {
    rbt_pal_tls_t *tls;
    __asm__ volatile("movq %%fs:0, %0" : "=r"(tls) : : "memory");
    return tls;
}

#ifdef RBT_PAL_USE_LIBC_ERRNO
extern int *__errno_location(void);

int *rbt_pal_errno(void) {
    return __errno_location();
}

static inline void rbt_set_errno(int err) {
    *__errno_location() = err;
}
#else
/* Read the thread-local errno pointer via `%fs:0` (SysV TLS self-pointer). */
int *rbt_pal_errno(void) {
    return (int *)&rbt_pal_current_tls()->err;
}

static inline void rbt_set_errno(int err) {
    __asm__ volatile("movl %0, %%fs:8" : : "r"(err) : "memory");
}
#endif

static inline int rbt_is_valid_prot(uint32_t prot) {
    return prot <= RBT_PROT_EXECREAD;
}

static inline int rbt_finish_int(int64_t res) {
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return 0;
}

/* ============================================================================
 * Core kernel capability syscalls (all `syscall` instructions live in rbt_pal_*)
 * ============================================================================ */

int rbt_pal_set_fs_base(uint64_t fs_base) {
    int64_t res = rbt_syscall1(RBT_SYS_SET_FS_BASE, (int64_t)fs_base);
    if (res < 0) {
        return (int)(-res);
    }
    return RBT_OK;
}

int rbt_pal_init_tls(rbt_pal_tls_t *tls) {
    if (tls == NULL) {
        return RBT_EINVAL;
    }
    tls->self = tls;
    tls->err = 0;
    tls->reserved = 0;
    tls->user_data = 0;
    for (uint32_t i = 0; i < RBT_PAL_TLS_SLOTS; i++) {
        tls->slots[i] = NULL;
        tls->slot_gen[i] = 0U;
    }
    return rbt_pal_set_fs_base((uint64_t)(uintptr_t)tls);
}

void *rbt_pal_alloc_pages(uint64_t hint_va, size_t page_count, uint32_t prot) {
    if (page_count == 0 || !rbt_is_valid_prot(prot)) {
        rbt_set_errno(RBT_EINVAL);
        return NULL;
    }
    int64_t res = rbt_syscall3(
        RBT_SYS_ALLOC_PAGES,
        (int64_t)hint_va,
        (int64_t)page_count,
        (int64_t)prot);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return NULL;
    }
    return (void *)(uintptr_t)(uint64_t)res;
}

int rbt_pal_free_pages(void *addr, size_t page_count) {
    if (addr == NULL || page_count == 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_FREE_PAGES,
        (int64_t)(uintptr_t)addr,
        (int64_t)page_count));
}

int rbt_pal_protect_pages_ex(void *addr, size_t page_count, uint32_t prot, uint32_t *out_old_prot) {
    if (addr == NULL ||
        page_count == 0 ||
        !rbt_is_valid_prot(prot) ||
        (out_old_prot != NULL && (((uintptr_t)out_old_prot & 3U) != 0U))) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall4(
        RBT_SYS_PROTECT_PAGES,
        (int64_t)(uintptr_t)addr,
        (int64_t)page_count,
        (int64_t)prot,
        (int64_t)(uintptr_t)out_old_prot));
}

int rbt_pal_protect_pages(void *addr, size_t page_count, uint32_t prot) {
    return rbt_pal_protect_pages_ex(addr, page_count, prot, NULL);
}

int64_t rbt_pal_spawn_thread(rbt_pal_thread_entry_t entry, void *stack_top, uint64_t arg0) {
    if (entry == NULL || stack_top == NULL || (((uintptr_t)stack_top & 15U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall3(
        RBT_SYS_SPAWN_THREAD,
        (int64_t)(uintptr_t)entry,
        (int64_t)(uintptr_t)stack_top,
        (int64_t)arg0);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

_Noreturn void rbt_pal_exit_thread(int64_t code) {
    (void)rbt_syscall1(RBT_SYS_EXIT_THREAD, code);
    for (;;) {
        __asm__ volatile("ud2");
    }
}

int rbt_pal_futex_wait(uint32_t *word, uint32_t expected, uint64_t timeout_ns) {
    if (word == NULL || (((uintptr_t)word & 3U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall3(
        RBT_SYS_FUTEX_WAIT,
        (int64_t)(uintptr_t)word,
        (int64_t)expected,
        (int64_t)timeout_ns));
}

int64_t rbt_pal_net_generation(void) {
    return rbt_syscall1(RBT_SYS_FUTEX_WAIT_IO, 0);
}

int rbt_pal_futex_wait_io(uint32_t *word, uint32_t expected, uint64_t timeout_ns, int64_t generation) {
    if (!word || generation < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall4(RBT_SYS_FUTEX_WAIT_IO, (int64_t)(uintptr_t)word,
                                       expected, (int64_t)timeout_ns, generation));
}

/* 0 unlocked, 1 uncontended, 2 contended. Avoid errno/TLS access here:
 * these locks also protect the dynamic loader and the thread registry. */
void rbt_pal_mutex_lock(uint32_t *word) {
    uint32_t expected = 0;
    if (__atomic_compare_exchange_n(word, &expected, 1, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) return;
    while (__atomic_exchange_n(word, 2, __ATOMIC_ACQUIRE) != 0) {
        (void)rbt_syscall3(RBT_SYS_FUTEX_WAIT, (int64_t)(uintptr_t)word, 2, 0);
    }
}

void rbt_pal_mutex_unlock(uint32_t *word) {
    if (__atomic_exchange_n(word, 0, __ATOMIC_RELEASE) == 2) {
        (void)rbt_syscall2(RBT_SYS_FUTEX_WAKE, (int64_t)(uintptr_t)word, 1);
    }
}

int64_t rbt_pal_futex_wake(uint32_t *word, uint32_t max_wake) {
    if (word == NULL || (((uintptr_t)word & 3U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall2(
        RBT_SYS_FUTEX_WAKE,
        (int64_t)(uintptr_t)word,
        (int64_t)max_wake);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_register_fault_upcall(rbt_pal_fault_upcall_t handler) {
    if (handler == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(
        RBT_SYS_REGISTER_FAULT_UPCALL,
        (int64_t)(uintptr_t)handler));
}

/* Default RX trampoline placed at the return slot of pushed signal frames.
 * On handler `ret`, %rsp points directly to the 16-byte-aligned rbt_ucontext_t.
 */
__asm__(
    ".text\n"
    ".global rbt_pal_sigreturn_trampoline\n"
    ".type rbt_pal_sigreturn_trampoline, @function\n"
    "rbt_pal_sigreturn_trampoline:\n"
    "    movq %rsp, %rdi\n"
    "    movl $0x1020, %eax\n"
    "    syscall\n"
    "    ud2\n"
    ".size rbt_pal_sigreturn_trampoline, .-rbt_pal_sigreturn_trampoline\n"
);
extern void rbt_pal_sigreturn_trampoline(void);

static inline int rbt_is_supported_signal(int32_t sig) {
    return sig == RBT_SIGILL ||
           sig == RBT_SIGTRAP ||
           sig == RBT_SIGBUS ||
           sig == RBT_SIGFPE ||
           sig == RBT_SIGUSR1 ||
           sig == RBT_SIGSEGV ||
           sig == RBT_SIGUSR2 ||
           sig == RBT_SIGALRM;
}

int rbt_pal_register_sig_handler(
    int32_t sig,
    rbt_pal_sigaction_handler_t handler,
    uint64_t flags,
    uint64_t mask,
    rbt_pal_sigrestorer_t restorer)
{
    if (!rbt_is_supported_signal(sig) || (flags & ~(uint64_t)RBT_SA_SIGINFO) != 0ULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    rbt_pal_sigrestorer_t effective_restorer = restorer;
    if (handler != NULL && effective_restorer == NULL) {
        effective_restorer = rbt_pal_sigreturn_trampoline;
    } else if (handler == NULL) {
        effective_restorer = NULL;
    }
    return rbt_finish_int(rbt_syscall5(
        RBT_SYS_REGISTER_SIG_HANDLER,
        (int64_t)sig,
        (int64_t)(uintptr_t)handler,
        (int64_t)flags,
        (int64_t)mask,
        (int64_t)(uintptr_t)effective_restorer));
}

int rbt_pal_sigreturn(const rbt_ucontext_t *uctx) {
    if (uctx == NULL || (((uintptr_t)uctx & 7U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(
        RBT_SYS_SIGRETURN,
        (int64_t)(uintptr_t)uctx));
}

int rbt_pal_thread_signal(int64_t target_tid, int32_t sig) {
    if (target_tid <= 0 || target_tid > (int64_t)INT32_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (sig != 0 && !rbt_is_supported_signal(sig)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_THREAD_SIGNAL,
        target_tid,
        (int64_t)sig));
}

static const volatile rbt_clock_page_t *g_rbt_clock_override = NULL;
static uint64_t g_rbt_mono_floor_ns = 0ULL;

void rbt_pal_set_clock_page_override(const volatile rbt_clock_page_t *page) {
    g_rbt_clock_override = page;
    __atomic_store_n(&g_rbt_mono_floor_ns, 0ULL, __ATOMIC_RELEASE);
}

static inline uint64_t rbt_pal_rdtsc_ordered(void) {
    uint32_t lo, hi;
    __asm__ volatile("lfence\n\trdtsc" : "=a"(lo), "=d"(hi) : : "memory");
    return ((uint64_t)hi << 32) | (uint64_t)lo;
}

static inline const volatile rbt_clock_page_t *rbt_pal_clock_page_ptr(void) {
    const volatile rbt_clock_page_t *p = g_rbt_clock_override;
    if (p != NULL) {
        return p;
    }
#ifdef RBT_PAL_HOST_UNIT_TEST
    return NULL;
#else
    return (const volatile rbt_clock_page_t *)(uintptr_t)RBT_CLOCK_PAGE_VA;
#endif
}

static int rbt_pal_clock_read_seqlock(uint64_t *out_mono_ns, uint64_t *out_wall_ns, uint64_t *out_tick_ms) {
    const volatile rbt_clock_page_t *cp = rbt_pal_clock_page_ptr();
    if (cp == NULL) {
        return 0;
    }
    for (;;) {
        uint32_t v1 = __atomic_load_n(&cp->version, __ATOMIC_ACQUIRE);
        if ((v1 & 1U) != 0U) {
            __asm__ volatile("pause" ::: "memory");
            continue;
        }
        if (cp->magic != RBT_CLOCK_MAGIC || (cp->flags & RBT_CLOCK_FLAG_VALID) == 0U) {
            return 0;
        }
        uint64_t tsc_base = cp->tsc_base;
        uint64_t mono_base = cp->mono_ns_base;
        uint64_t wall_base = cp->wall_unix_ns_base;
        uint64_t tick_ms = cp->tick_count_ms;
        uint32_t mult = cp->tsc_mult;
        uint32_t shift = cp->tsc_shift;
        uint32_t flags = cp->flags;

        uint64_t now_tsc = ((flags & RBT_CLOCK_FLAG_TSC_INVARIANT) != 0U && mult != 0U)
            ? rbt_pal_rdtsc_ordered()
            : tsc_base;
        __atomic_thread_fence(__ATOMIC_ACQUIRE);
        uint32_t v2 = __atomic_load_n(&cp->version, __ATOMIC_RELAXED);
        if (v1 != v2) {
            __asm__ volatile("pause" ::: "memory");
            continue;
        }

        uint64_t delta_ns = 0ULL;
        if ((flags & RBT_CLOCK_FLAG_TSC_INVARIANT) != 0U && mult != 0U && shift < 64U) {
            uint64_t delta = (now_tsc >= tsc_base) ? (now_tsc - tsc_base) : 0ULL;
            delta_ns = (uint64_t)(((__uint128_t)delta * (uint64_t)mult) >> shift);
        }
        uint64_t mono_ns = mono_base + delta_ns;
        /* Enforce cross-call monotonicity without a lock-prefixed CAS on the hot path. */
        uint64_t prev = __atomic_load_n(&g_rbt_mono_floor_ns, __ATOMIC_RELAXED);
        if (mono_ns < prev) {
            mono_ns = prev;
        } else {
            __atomic_store_n(&g_rbt_mono_floor_ns, mono_ns, __ATOMIC_RELAXED);
        }

        if (out_mono_ns != NULL) {
            *out_mono_ns = mono_ns;
        }
        if (out_wall_ns != NULL) {
            *out_wall_ns = ((flags & RBT_CLOCK_FLAG_WALL_VALID) != 0U) ? (wall_base + delta_ns) : 0ULL;
        }
        if (out_tick_ms != NULL) {
            uint64_t calc_ms = mono_ns / UINT64_C(1000000);
            *out_tick_ms = (calc_ms >= tick_ms) ? calc_ms : tick_ms;
        }
        return 1;
    }
}

int rbt_pal_clock_monotonic_ns(uint64_t *out_ns) {
    if (out_ns == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (rbt_pal_clock_read_seqlock(out_ns, NULL, NULL)) {
        return 0;
    }
    int64_t res = rbt_syscall1(RBT_SYS_CLOCK_NOW_NS, (int64_t)(uintptr_t)out_ns);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return 0;
}

int rbt_pal_clock_wall_unix_ns(uint64_t *out_ns) {
    if (out_ns == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint64_t wall = 0ULL;
    if (rbt_pal_clock_read_seqlock(NULL, &wall, NULL) && wall > 0ULL) {
        *out_ns = wall;
        return 0;
    }
    return rbt_pal_clock_monotonic_ns(out_ns);
}

uint64_t rbt_pal_clock_tick_ms(void) {
    uint64_t ms = 0ULL;
    if (rbt_pal_clock_read_seqlock(NULL, NULL, &ms)) {
        return ms;
    }
    uint64_t ns = 0ULL;
    if (rbt_pal_clock_monotonic_ns(&ns) == 0) {
        return ns / UINT64_C(1000000);
    }
    return 0ULL;
}

int rbt_pal_clock_now_ns(uint64_t *out_ns) {
    return rbt_pal_clock_monotonic_ns(out_ns);
}

int rbt_pal_get_random(void *buf, size_t len) {
    if (len == 0) {
        return 0;
    }
    if (buf == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_GET_RANDOM,
        (int64_t)(uintptr_t)buf,
        (int64_t)len));
}

int64_t rbt_pal_alloc_dual_code(uint64_t hint_va, size_t page_count, uint64_t *out_va) {
    if (page_count == 0 || page_count > (size_t)INT64_MAX || out_va == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall3(
        RBT_SYS_ALLOC_DUAL_CODE,
        (int64_t)hint_va,
        (int64_t)page_count,
        (int64_t)(uintptr_t)out_va);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_write_dual_code(int64_t region_id, uint64_t offset, const void *src, size_t len) {
    if (region_id < 0 ||
        (len > 0 && src == NULL) ||
        offset > (uint64_t)INT64_MAX ||
        len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall4(
        RBT_SYS_WRITE_DUAL_CODE,
        region_id,
        (int64_t)offset,
        (int64_t)(uintptr_t)src,
        (int64_t)len));
}

int rbt_pal_seal_code_rx(int64_t region_id) {
    if (region_id < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(RBT_SYS_SEAL_CODE_RX, region_id));
}

/* ============================================================================
 * Zero-syscall Ring-3 <-> Ring-3 rbt_ring fast-path registry & Rbt.Pipe bulk
 * ============================================================================ */

#define RBT_PAL_MAX_RINGS 8U

typedef struct rbt_pal_ring_slot {
    uint64_t chan_cap;
    rbt_ring ring;
    int      active;
} rbt_pal_ring_slot_t;

static rbt_pal_ring_slot_t g_pal_rings[RBT_PAL_MAX_RINGS];
static rbt_pal_ring_stats_t g_pal_ring_stats;

static rbt_pal_ring_slot_t *pal_ring_find(uint64_t chan_cap) {
    if (chan_cap == 0ULL) return NULL;
    for (uint32_t i = 0U; i < RBT_PAL_MAX_RINGS; i++) {
        if (g_pal_rings[i].active && g_pal_rings[i].chan_cap == chan_cap) {
            return &g_pal_rings[i];
        }
    }
    return NULL;
}

static int pal_ring_err_to_errno(int64_t rc) {
    switch (rc) {
        case -RBT_RING_EAGAIN:   return RBT_EAGAIN;
        case -RBT_RING_ENOMEM:   return RBT_ENOMEM;
        case -RBT_RING_EMSGSIZE: return RBT_ENOMEM;
        case -RBT_RING_EINVAL:   return RBT_EINVAL;
        case -RBT_RING_EPIPE:    return RBT_EPERM;
        case -RBT_RING_EPROTO:   return RBT_EPERM;
        case -RBT_RING_EHASCAP:  return RBT_EINVAL;
        default:                 return (rc < 0) ? (int)(-rc) : RBT_EINVAL;
    }
}

int rbt_pal_chan_attach_ring(uint64_t chan_cap, void *ring_base) {
    if (chan_cap == 0ULL || ring_base == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    rbt_pal_ring_slot_t *slot = pal_ring_find(chan_cap);
    if (slot == NULL) {
        for (uint32_t i = 0U; i < RBT_PAL_MAX_RINGS; i++) {
            if (!g_pal_rings[i].active) {
                slot = &g_pal_rings[i];
                break;
            }
        }
    }
    if (slot == NULL) {
        rbt_set_errno(RBT_ENOMEM);
        return -1;
    }
    rbt_ring_init(&slot->ring, ring_base);
    if (slot->ring.base == NULL || slot->ring.error != 0) {
        slot->active = 0;
        slot->chan_cap = 0ULL;
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    slot->chan_cap = chan_cap;
    slot->active = 1;
    return 0;
}

int rbt_pal_chan_detach_ring(uint64_t chan_cap) {
    rbt_pal_ring_slot_t *slot = pal_ring_find(chan_cap);
    if (slot == NULL) {
        rbt_set_errno(RBT_ENOENT);
        return -1;
    }
    slot->active = 0;
    slot->chan_cap = 0ULL;
    slot->ring.base = NULL;
    return 0;
}

int rbt_pal_chan_has_ring(uint64_t chan_cap) {
    return pal_ring_find(chan_cap) != NULL ? 1 : 0;
}

int64_t rbt_pal_ring_send(uint64_t chan_cap, uint32_t tag, const void *buf, size_t len) {
    if (len > 0U && buf == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    rbt_pal_ring_slot_t *slot = pal_ring_find(chan_cap);
    if (slot == NULL) {
        rbt_set_errno(RBT_ENOENT);
        return -1;
    }
    int peer_waiting = (rbt_ring_load(rbt_ring_word(&slot->ring, RBT_RING_PAGE_PEER, RBT_RING_OFF_WAITING)) != 0U);
    int64_t rc = rbt_ring_send(&slot->ring, tag, buf, len);
    if (rc < 0) {
        rbt_set_errno(pal_ring_err_to_errno(rc));
        return -1;
    }
    __atomic_add_fetch(&g_pal_ring_stats.ring_sends, 1ULL, __ATOMIC_RELAXED);
    if (peer_waiting) {
        __atomic_add_fetch(&g_pal_ring_stats.ring_doorbell_notifies, 1ULL, __ATOMIC_RELAXED);
    }
    return rc;
}

int64_t rbt_pal_ring_recv(uint64_t chan_cap, uint32_t *out_tag, void *buf, size_t cap) {
    if (cap > 0U && buf == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    rbt_pal_ring_slot_t *slot = pal_ring_find(chan_cap);
    if (slot == NULL) {
        rbt_set_errno(RBT_ENOENT);
        return -1;
    }
    uint32_t tag = 0U;
    int peer_waiting = (rbt_ring_load(rbt_ring_word(&slot->ring, RBT_RING_PAGE_PEER, RBT_RING_OFF_WAITING)) != 0U);
    int64_t rc = rbt_ring_recv(&slot->ring, &tag, buf, cap);
    if (rc < 0) {
        rbt_set_errno(pal_ring_err_to_errno(rc));
        return -1;
    }
    if (out_tag != NULL) {
        *out_tag = tag;
    }
    __atomic_add_fetch(&g_pal_ring_stats.ring_recvs, 1ULL, __ATOMIC_RELAXED);
    if (peer_waiting) {
        __atomic_add_fetch(&g_pal_ring_stats.ring_doorbell_notifies, 1ULL, __ATOMIC_RELAXED);
    }
    return rc;
}

int64_t rbt_pal_ring_poll(uint64_t chan_cap, uint32_t ev_mask, uint64_t timeout_ns) {
    rbt_pal_ring_slot_t *slot = pal_ring_find(chan_cap);
    if (slot == NULL) {
        rbt_set_errno(RBT_ENOENT);
        return -1;
    }
    int ring_ev = (int)(ev_mask & (uint32_t)(RBT_RING_READ | RBT_RING_WRITE));
    if (ring_ev == 0) {
        ring_ev = RBT_RING_READ | RBT_RING_WRITE;
    }
    __atomic_add_fetch(&g_pal_ring_stats.ring_polls, 1ULL, __ATOMIC_RELAXED);
    int pr = rbt_ring_poll_events(&slot->ring, ring_ev);
    if (pr == -RBT_RING_EPIPE) {
        return 4L; /* OsChan PollClosed */
    }
    if (pr < 0) {
        rbt_set_errno(pal_ring_err_to_errno(pr));
        return -1;
    }
    if (pr > 0 || timeout_ns == 0ULL) {
        return (int64_t)pr;
    }
    __atomic_add_fetch(&g_pal_ring_stats.ring_doorbell_waits, 1ULL, __ATOMIC_RELAXED);
    int wr = rbt_ring_wait(&slot->ring, ring_ev);
    if (wr == -RBT_RING_EPIPE) {
        return 4L; /* OsChan PollClosed */
    }
    if (wr < 0) {
        rbt_set_errno(pal_ring_err_to_errno(wr));
        return -1;
    }
    return (int64_t)wr;
}

int64_t rbt_pal_ring_send_cap(
    uint64_t chan_cap, uint32_t tag, const void *buf, size_t len,
    const void *grant, size_t grant_len)
{
    rbt_pal_ring_slot_t *slot = pal_ring_find(chan_cap);
    if (slot == NULL) {
        rbt_set_errno(RBT_ENOENT);
        return -1;
    }
    int64_t rc = rbt_ring_send_cap(&slot->ring, tag, buf, len, grant, grant_len);
    if (rc < 0) {
        rbt_set_errno(pal_ring_err_to_errno(rc));
        return -1;
    }
    __atomic_add_fetch(&g_pal_ring_stats.ring_sends, 1ULL, __ATOMIC_RELAXED);
    return rc;
}

int64_t rbt_pal_ring_recv_cap(
    uint64_t chan_cap, uint32_t *out_tag, void *buf, size_t cap,
    void *grant, size_t grant_cap, size_t *out_grant_len)
{
    rbt_pal_ring_slot_t *slot = pal_ring_find(chan_cap);
    if (slot == NULL) {
        rbt_set_errno(RBT_ENOENT);
        return -1;
    }
    uint32_t tag = 0U;
    size_t glen = 0U;
    int64_t rc = rbt_ring_recv_cap(&slot->ring, &tag, buf, cap, grant, grant_cap, &glen);
    if (out_grant_len != NULL) {
        *out_grant_len = glen;
    }
    if (rc < 0) {
        rbt_set_errno(pal_ring_err_to_errno(rc));
        return -1;
    }
    if (out_tag != NULL) {
        *out_tag = tag;
    }
    __atomic_add_fetch(&g_pal_ring_stats.ring_recvs, 1ULL, __ATOMIC_RELAXED);
    return rc;
}

int rbt_pal_ring_close(uint64_t chan_cap) {
    rbt_pal_ring_slot_t *slot = pal_ring_find(chan_cap);
    if (slot == NULL) {
        rbt_set_errno(RBT_ENOENT);
        return -1;
    }
    int rc = rbt_ring_close(&slot->ring);
    slot->active = 0;
    slot->chan_cap = 0ULL;
    if (rc < 0) {
        rbt_set_errno(pal_ring_err_to_errno(rc));
        return -1;
    }
    return 0;
}

int rbt_pal_bulk_pipe_init(
    rbt_pal_bulk_pipe_t *pipe,
    uint64_t chan_cap,
    void *bulk_base,
    size_t bulk_bytes,
    int64_t shm_handle)
{
    if (pipe == NULL || chan_cap == 0ULL || bulk_base == NULL || bulk_bytes < 64U) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    pipe->chan_cap = chan_cap;
    pipe->bulk_base = (uint8_t *)bulk_base;
    pipe->bulk_bytes = bulk_bytes;
    pipe->tx_cursor = 0U;
    pipe->next_seq = 1U;
    pipe->shm_handle = shm_handle;
    return 0;
}

void *rbt_pal_bulk_pipe_alloc_tx(rbt_pal_bulk_pipe_t *pipe, size_t len, uint32_t *out_offset) {
    if (pipe == NULL || pipe->bulk_base == NULL || len == 0U || len > pipe->bulk_bytes || out_offset == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return NULL;
    }
    /* Align slices to 64-byte cache lines to avoid false sharing across peers. */
    size_t aligned = (len + 63U) & ~(size_t)63U;
    if (aligned > pipe->bulk_bytes) {
        aligned = len;
    }
    if (pipe->tx_cursor > pipe->bulk_bytes - aligned) {
        pipe->tx_cursor = 0U;
    }
    uint32_t off = (uint32_t)pipe->tx_cursor;
    pipe->tx_cursor += aligned;
    if (pipe->tx_cursor >= pipe->bulk_bytes) {
        pipe->tx_cursor = 0U;
    }
    *out_offset = off;
    return pipe->bulk_base + off;
}

int64_t rbt_pal_bulk_pipe_commit_tx(
    rbt_pal_bulk_pipe_t *pipe,
    uint32_t tag,
    uint32_t offset,
    uint32_t length,
    uint32_t flags)
{
    if (pipe == NULL || pipe->bulk_base == NULL ||
        (size_t)offset > pipe->bulk_bytes ||
        (size_t)length > pipe->bulk_bytes - (size_t)offset) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    rbt_pal_bulk_desc_t desc;
    desc.offset = offset;
    desc.length = length;
    desc.seq = pipe->next_seq++;
    desc.flags = flags;
    /* Release fence ensures bulk payload stores are visible before descriptor publish. */
    __atomic_thread_fence(__ATOMIC_RELEASE);
    int64_t rc = rbt_pal_chan_send(pipe->chan_cap, tag, &desc, sizeof(desc));
    if (rc < 0) {
        return -1;
    }
    __atomic_add_fetch(&g_pal_ring_stats.ring_bulk_tx, 1ULL, __ATOMIC_RELAXED);
    return (int64_t)length;
}

int64_t rbt_pal_bulk_pipe_recv_rx(
    rbt_pal_bulk_pipe_t *pipe,
    uint32_t *out_tag,
    const void **out_ptr,
    uint32_t *out_len,
    uint32_t *out_seq,
    uint32_t *out_flags)
{
    if (pipe == NULL || pipe->bulk_base == NULL || out_ptr == NULL || out_len == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    rbt_pal_bulk_desc_t desc;
    uint32_t tag = 0U;
    int64_t rc = rbt_pal_chan_recv(pipe->chan_cap, &tag, &desc, sizeof(desc));
    if (rc < 0) {
        return -1;
    }
    if ((size_t)rc != sizeof(desc) ||
        (size_t)desc.offset > pipe->bulk_bytes ||
        (size_t)desc.length > pipe->bulk_bytes - (size_t)desc.offset) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
    if (out_tag != NULL) *out_tag = tag;
    *out_ptr = pipe->bulk_base + desc.offset;
    *out_len = desc.length;
    if (out_seq != NULL) *out_seq = desc.seq;
    if (out_flags != NULL) *out_flags = desc.flags;
    __atomic_add_fetch(&g_pal_ring_stats.ring_bulk_rx, 1ULL, __ATOMIC_RELAXED);
    return (int64_t)desc.length;
}

void rbt_pal_ring_get_stats(rbt_pal_ring_stats_t *out_stats) {
    if (out_stats != NULL) {
        *out_stats = g_pal_ring_stats;
    }
}

void rbt_pal_ring_reset_stats(void) {
    g_pal_ring_stats.ring_sends = 0ULL;
    g_pal_ring_stats.ring_recvs = 0ULL;
    g_pal_ring_stats.ring_polls = 0ULL;
    g_pal_ring_stats.ring_doorbell_notifies = 0ULL;
    g_pal_ring_stats.ring_doorbell_waits = 0ULL;
    g_pal_ring_stats.ring_bulk_tx = 0ULL;
    g_pal_ring_stats.ring_bulk_rx = 0ULL;
    g_pal_ring_stats.legacy_chan_syscalls = 0ULL;
}

int rbt_pal_chan_create(uint32_t ring_bytes, uint64_t *out_a, uint64_t *out_b) {
    if (out_a == NULL || out_b == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall3(
        RBT_SYS_CHAN_CREATE,
        (int64_t)ring_bytes,
        (int64_t)(uintptr_t)out_a,
        (int64_t)(uintptr_t)out_b));
}

__attribute__((noinline)) int64_t rbt_pal_chan_send(uint64_t chan_cap, uint32_t tag, const void *buf, size_t len) {
    if (len > 0U && buf == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (len <= RBT_RING_MAX_DATA && pal_ring_find(chan_cap) != NULL) {
        return rbt_pal_ring_send(chan_cap, tag, buf, len);
    }
    __atomic_add_fetch(&g_pal_ring_stats.legacy_chan_syscalls, 1ULL, __ATOMIC_RELAXED);
    int64_t res = rbt_syscall4(
        RBT_SYS_CHAN_SEND,
        (int64_t)chan_cap,
        (int64_t)tag,
        (int64_t)(uintptr_t)buf,
        (int64_t)len);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

__attribute__((noinline)) int64_t rbt_pal_chan_recv(uint64_t chan_cap, uint32_t *out_tag, void *buf, size_t cap) {
    if (cap > 0U && buf == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (pal_ring_find(chan_cap) != NULL) {
        return rbt_pal_ring_recv(chan_cap, out_tag, buf, cap);
    }
    __atomic_add_fetch(&g_pal_ring_stats.legacy_chan_syscalls, 1ULL, __ATOMIC_RELAXED);
    int64_t res = rbt_syscall4(
        RBT_SYS_CHAN_RECV,
        (int64_t)chan_cap,
        (int64_t)(uintptr_t)out_tag,
        (int64_t)(uintptr_t)buf,
        (int64_t)cap);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_chan_poll(uint64_t chan_cap, uint32_t ev_mask, uint64_t timeout_ns) {
    if (pal_ring_find(chan_cap) != NULL) {
        return rbt_pal_ring_poll(chan_cap, ev_mask, timeout_ns);
    }
    __atomic_add_fetch(&g_pal_ring_stats.legacy_chan_syscalls, 1ULL, __ATOMIC_RELAXED);
    int64_t res = rbt_syscall3(
        RBT_SYS_CHAN_POLL,
        (int64_t)chan_cap,
        (int64_t)ev_mask,
        (int64_t)timeout_ns);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_chan_poll_futex(
    uint64_t chan_cap,
    uint32_t ev_mask,
    int64_t timeout_ns,
    uint32_t *futex_word)
{
    if (pal_ring_find(chan_cap) != NULL) {
        if (futex_word != NULL && __atomic_load_n(futex_word, __ATOMIC_ACQUIRE) != 0U) {
            return 0;
        }
        return rbt_pal_ring_poll(chan_cap, ev_mask, (uint64_t)timeout_ns);
    }
    __atomic_add_fetch(&g_pal_ring_stats.legacy_chan_syscalls, 1ULL, __ATOMIC_RELAXED);
    int64_t res = rbt_syscall4(
        RBT_SYS_CHAN_POLL,
        (int64_t)chan_cap,
        (int64_t)ev_mask,
        timeout_ns,
        (int64_t)(uintptr_t)futex_word);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_chan_send_cap(
    uint64_t chan_cap,
    uint32_t tag,
    const void *buf,
    size_t len,
    int64_t shm_handle,
    uint32_t flags)
{
    if (len > 0U && buf == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall6(
        RBT_SYS_CHAN_SEND_CAP,
        (int64_t)chan_cap,
        (int64_t)tag,
        (int64_t)(uintptr_t)buf,
        (int64_t)len,
        shm_handle,
        (int64_t)flags);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

__attribute__((noinline)) int64_t rbt_pal_chan_recv_cap(
    uint64_t chan_cap,
    uint32_t *out_tag,
    void *buf,
    size_t cap,
    int64_t *out_shm_handle)
{
    if (cap > 0U && buf == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall5(
        RBT_SYS_CHAN_RECV_CAP,
        (int64_t)chan_cap,
        (int64_t)(uintptr_t)out_tag,
        (int64_t)(uintptr_t)buf,
        (int64_t)cap,
        (int64_t)(uintptr_t)out_shm_handle);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_shm_create(size_t page_count, uint32_t rights_mask) {
    if (page_count == 0 || page_count > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall2(
        RBT_SYS_SHM_CREATE,
        (int64_t)page_count,
        (int64_t)rights_mask);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_shm_map(
    int64_t shm_handle,
    uint64_t hint_va,
    size_t offset_pages,
    size_t page_count,
    uint32_t prot,
    uint64_t *out_va)
{
    if (shm_handle <= 0 ||
        page_count == 0 ||
        page_count > (size_t)INT64_MAX ||
        offset_pages > (size_t)INT64_MAX ||
        !rbt_is_valid_prot(prot) ||
        out_va == NULL ||
        (hint_va != 0ULL && (hint_va & 4095ULL) != 0ULL)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall5(
        RBT_SYS_SHM_MAP,
        shm_handle,
        (int64_t)offset_pages,
        (int64_t)page_count,
        (int64_t)prot,
        (int64_t)hint_va);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    *out_va = (uint64_t)res;
    return 0;
}

int rbt_pal_shm_unmap(void *addr) {
    if (addr == NULL || (((uintptr_t)addr & 4095U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(RBT_SYS_SHM_UNMAP, (int64_t)(uintptr_t)addr));
}

__attribute__((noinline)) int rbt_pal_shm_close(int64_t shm_handle) {
    if (shm_handle <= 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(RBT_SYS_SHM_CLOSE, shm_handle));
}

_Noreturn void rbt_pal_exit(int64_t code) {
    (void)rbt_syscall1(RBT_SYS_EXIT, code);
    for (;;) {
        __asm__ volatile("ud2");
    }
}

/* ============================================================================
 * Retired MemPipe and Shm-backed memfd compatibility shims
 * ============================================================================ */

int rbt_pal_pipe_map(uint64_t pipe_cap, uint64_t *out_va, uint64_t *out_bytes) {
    (void)pipe_cap;
    (void)out_va;
    (void)out_bytes;
    rbt_set_errno(RBT_ENOSYS);
    return -1;
}

int64_t rbt_pal_memfd_create(size_t page_count, uint32_t flags) {
    (void)flags;
    return rbt_pal_shm_create(
        page_count,
        RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE | RBT_SHM_RIGHT_SEAL | RBT_SHM_RIGHT_DUAL_EXEC);
}

int rbt_pal_memfd_map(
    int64_t memfd_handle,
    uint64_t hint_va,
    size_t offset_pages,
    size_t page_count,
    uint32_t prot,
    uint64_t *out_va)
{
    return rbt_pal_shm_map(memfd_handle, hint_va, offset_pages, page_count, prot, out_va);
}

/* ============================================================================
 * Compact freestanding CapRpc (RVL1) client over RBT_PAL_CHAN_CAP_DEFAULT (10)
 * ============================================================================ */

#define RBT_RVAL1_MAGIC        0x314C5652U /* "RVL1" */
#define RBT_CAPRPC_MSG_CALL    1U
#define RBT_CAPRPC_MSG_REPLY   2U
#define RBT_CAPRPC_FLAG_CAP    1U

#define RBT_RV_EMPTY           0U
#define RBT_RV_WORD            1U
#define RBT_RV_TEXT            2U
#define RBT_RV_BYTES           3U
#define RBT_RV_OBJECT          4U
#define RBT_RV_DESC            5U
#define RBT_RV_ERROR           6U
#define RBT_RV_BOOL            10U
#define RBT_RV_TUPLE           11U
#define RBT_RV_LIST            12U
#define RBT_RV_RECORD          13U

#define RBT_PAL_RPC_BUF_CAP    73728U
#define RBT_PAL_RPC_CHUNK_MAX  32768U
#define RBT_PAL_BLK_SIZE       4096U
#define RBT_PAL_BLK_CHUNK_MAX  8U

static uint32_t g_pal_rpc_lock;
static uint32_t g_pal_next_req_id = 1U;
static uint8_t g_pal_tx_buf[RBT_PAL_RPC_BUF_CAP];
static uint8_t g_pal_rx_buf[RBT_PAL_RPC_BUF_CAP];

static inline void pal_lock(void) {
    rbt_pal_mutex_lock(&g_pal_rpc_lock);
}

static inline void pal_unlock(void) {
    rbt_pal_mutex_unlock(&g_pal_rpc_lock);
}

static inline void pal_copy(uint8_t *dst, const uint8_t *src, size_t n) {
    if (n != 0U) {
        rbt_ring_copy(dst, src, n);
    }
}

static inline int pal_str_eq_len(const uint8_t *a, uint32_t alen, const char *b) {
    uint32_t i = 0;
    while (i < alen && b[i] != '\0') {
        if (a[i] != (uint8_t)b[i]) return 0;
        i++;
    }
    return i == alen && b[i] == '\0';
}

static inline void pal_wr_u8(uint8_t *buf, uint32_t *pos, uint32_t cap, uint8_t v, int *ok) {
    if (*pos >= cap) { *ok = 0; return; }
    buf[(*pos)++] = v;
}

static inline void pal_wr_u32(uint8_t *buf, uint32_t *pos, uint32_t cap, uint32_t v, int *ok) {
    if (*pos > cap || cap - *pos < 4U) { *ok = 0; return; }
    buf[*pos + 0] = (uint8_t)(v & 0xFFU);
    buf[*pos + 1] = (uint8_t)((v >> 8) & 0xFFU);
    buf[*pos + 2] = (uint8_t)((v >> 16) & 0xFFU);
    buf[*pos + 3] = (uint8_t)((v >> 24) & 0xFFU);
    *pos += 4U;
}

static inline void pal_wr_i64(uint8_t *buf, uint32_t *pos, uint32_t cap, int64_t v, int *ok) {
    if (*pos > cap || cap - *pos < 8U) { *ok = 0; return; }
    uint64_t u = (uint64_t)v;
    for (uint32_t i = 0; i < 8U; i++) {
        buf[*pos + i] = (uint8_t)((u >> (i * 8U)) & 0xFFULL);
    }
    *pos += 8U;
}

static inline void pal_wr_bytes_raw(uint8_t *buf, uint32_t *pos, uint32_t cap, const uint8_t *src, uint32_t len, int *ok) {
    if (*pos > cap || len > cap - *pos) { *ok = 0; return; }
    if (len > 0U) {
        pal_copy(buf + *pos, src, len);
        *pos += len;
    }
}

static inline void pal_rv_empty(uint32_t *pos, int *ok) {
    pal_wr_u8(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, (uint8_t)RBT_RV_EMPTY, ok);
}

static inline void pal_rv_word(uint32_t *pos, int64_t v, int *ok) {
    pal_wr_u8(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, (uint8_t)RBT_RV_WORD, ok);
    pal_wr_i64(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, v, ok);
}

static inline void pal_rv_text(uint32_t *pos, const char *s, uint32_t len, int *ok) {
    pal_wr_u8(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, (uint8_t)RBT_RV_TEXT, ok);
    pal_wr_u32(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, len, ok);
    pal_wr_bytes_raw(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, (const uint8_t *)s, len, ok);
}

static inline void pal_rv_bytes(uint32_t *pos, const uint8_t *b, uint32_t len, int *ok) {
    pal_wr_u8(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, (uint8_t)RBT_RV_BYTES, ok);
    pal_wr_u32(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, len, ok);
    pal_wr_bytes_raw(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, b, len, ok);
}

static inline void pal_rv_tuple(uint32_t *pos, uint32_t count, int *ok) {
    pal_wr_u8(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, (uint8_t)RBT_RV_TUPLE, ok);
    pal_wr_u32(g_pal_tx_buf, pos, RBT_PAL_RPC_BUF_CAP, count, ok);
}

static inline int pal_rd_u8(const uint8_t *buf, uint32_t len, uint32_t *pos, uint8_t *out) {
    if (*pos + 1U > len) return 0;
    *out = buf[(*pos)++];
    return 1;
}

static inline int pal_rd_u32(const uint8_t *buf, uint32_t len, uint32_t *pos, uint32_t *out) {
    if (*pos + 4U > len) return 0;
    *out = (uint32_t)buf[*pos + 0]
         | ((uint32_t)buf[*pos + 1] << 8)
         | ((uint32_t)buf[*pos + 2] << 16)
         | ((uint32_t)buf[*pos + 3] << 24);
    *pos += 4U;
    return 1;
}

static inline int pal_rd_i32(const uint8_t *buf, uint32_t len, uint32_t *pos, int32_t *out) {
    uint32_t u = 0U;
    if (!pal_rd_u32(buf, len, pos, &u)) return 0;
    *out = (int32_t)u;
    return 1;
}

static inline int pal_rd_i64(const uint8_t *buf, uint32_t len, uint32_t *pos, int64_t *out) {
    if (*pos + 8U > len) return 0;
    uint64_t u = 0ULL;
    for (uint32_t i = 0; i < 8U; i++) {
        u |= ((uint64_t)buf[*pos + i] << (i * 8U));
    }
    *pos += 8U;
    *out = (int64_t)u;
    return 1;
}

static inline int pal_map_rpc_err(int32_t code) {
    switch (code) {
        case 2: return RBT_ENOENT;
        case 3: return RBT_EINVAL;
        case 4: return RBT_ENOMEM;
        case 5: return RBT_EPERM;
        case 1: return RBT_EPERM;
        default: return RBT_EPERM;
    }
}

static uint32_t pal_fmt_u64_dec(char *dst, uint64_t v) {
    char tmp[24];
    uint32_t n = 0U;
    if (v == 0ULL) {
        dst[0] = '0';
        return 1U;
    }
    while (v > 0ULL && n < 24U) {
        tmp[n++] = (char)('0' + (v % 10ULL));
        v /= 10ULL;
    }
    for (uint32_t i = 0; i < n; i++) {
        dst[i] = tmp[n - 1U - i];
    }
    return n;
}

static int pal_parse_u64_dec(const uint8_t *src, uint32_t start, uint32_t end, uint64_t *out) {
    if (end <= start) return 0;
    uint64_t v = 0ULL;
    for (uint32_t i = start; i < end; i++) {
        uint8_t c = src[i];
        if (c < '0' || c > '9') return 0;
        uint64_t d = (uint64_t)(c - '0');
        if (v > (UINT64_MAX - d) / 10ULL) return 0;
        v = v * 10ULL + d;
    }
    *out = v;
    return 1;
}

static uint32_t pal_rpc_begin(uint64_t target, uint32_t method_id, uint32_t *out_req_id, int *ok) {
    uint32_t req_id = g_pal_next_req_id++;
    if (req_id == 0U) req_id = g_pal_next_req_id++;
    *out_req_id = req_id;
    uint32_t pos = 0U;
    *ok = 1;
    pal_wr_u32(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, req_id, ok);
    pal_wr_i64(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, (int64_t)target, ok);
    pal_wr_u32(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, method_id, ok);
    pal_wr_u32(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, 0U, ok);
    pal_wr_u32(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, RBT_RVAL1_MAGIC, ok);
    return pos;
}

/* Send encoded call frame in g_pal_tx_buf[0..tx_len), receive RVL1 reply into
 * g_pal_rx_buf[0..*out_rx_len), check RVL1 magic and Error tag.
 * Caller holds g_pal_rpc_lock.
 * Returns 0 on success (with *out_pos pointing to the RVal1 tag), or -1 with errno set.
 */
static int pal_rpc_transact_ex(
    uint32_t req_id,
    uint32_t tx_len,
    int64_t send_shm_h,
    uint32_t *out_rx_len,
    uint32_t *out_pos,
    int64_t *out_shm_handle)
{
    if (out_shm_handle != NULL) *out_shm_handle = 0;
    int64_t tx_rc;
    if (send_shm_h > 0) {
        tx_rc = rbt_pal_chan_send_cap(RBT_PAL_CHAN_CAP_DEFAULT, RBT_CAPRPC_MSG_CALL, g_pal_tx_buf, tx_len, send_shm_h, 0U);
    } else {
        tx_rc = rbt_pal_chan_send(RBT_PAL_CHAN_CAP_DEFAULT, RBT_CAPRPC_MSG_CALL, g_pal_tx_buf, tx_len);
    }
    if (tx_rc < 0) {
        return -1;
    }
    uint32_t rx_tag = 0U;
    int64_t shm_h = 0;
    int64_t rx_rc;
    if (out_shm_handle != NULL) {
        rx_rc = rbt_pal_chan_recv_cap(RBT_PAL_CHAN_CAP_DEFAULT, &rx_tag, g_pal_rx_buf, RBT_PAL_RPC_BUF_CAP, &shm_h);
    } else {
        rx_rc = rbt_pal_chan_recv(RBT_PAL_CHAN_CAP_DEFAULT, &rx_tag, g_pal_rx_buf, RBT_PAL_RPC_BUF_CAP);
    }
    if (rx_rc < 0) {
        return -1;
    }
    uint32_t rx_len = (uint32_t)rx_rc;
    uint32_t pos = 0U;
    uint32_t r_req_id = 0U;
    uint32_t r_flags = 0U;
    uint32_t magic = 0U;
    if (rx_tag != RBT_CAPRPC_MSG_REPLY ||
        !pal_rd_u32(g_pal_rx_buf, rx_len, &pos, &r_req_id) ||
        !pal_rd_u32(g_pal_rx_buf, rx_len, &pos, &r_flags) ||
        r_req_id != req_id ||
        !pal_rd_u32(g_pal_rx_buf, rx_len, &pos, &magic) ||
        magic != RBT_RVAL1_MAGIC ||
        pos >= rx_len) {
        if (shm_h > 0) (void)rbt_pal_shm_close(shm_h);
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (g_pal_rx_buf[pos] == RBT_RV_ERROR) {
        pos++;
        int32_t err_code = 0;
        if (shm_h > 0) (void)rbt_pal_shm_close(shm_h);
        if (!pal_rd_i32(g_pal_rx_buf, rx_len, &pos, &err_code)) {
            rbt_set_errno(RBT_EINVAL);
        } else {
            rbt_set_errno(pal_map_rpc_err(err_code));
        }
        return -1;
    }
    if (out_shm_handle != NULL) {
        *out_shm_handle = shm_h;
    }
    *out_rx_len = rx_len;
    *out_pos = pos;
    return 0;
}

static int pal_rpc_transact(
    uint32_t req_id,
    uint32_t tx_len,
    uint32_t *out_rx_len,
    uint32_t *out_pos,
    int64_t *out_shm_handle)
{
    return pal_rpc_transact_ex(req_id, tx_len, 0, out_rx_len, out_pos, out_shm_handle);
}

static int pal_expect_empty(uint32_t rx_len, uint32_t *pos) {
    uint8_t tag = 0U;
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, pos, &tag) || tag != RBT_RV_EMPTY) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return 0;
}

static int pal_expect_word(uint32_t rx_len, uint32_t *pos, int64_t *out) {
    uint8_t tag = 0U;
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, pos, &tag) || tag != RBT_RV_WORD ||
        !pal_rd_i64(g_pal_rx_buf, rx_len, pos, out)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return 0;
}

static int pal_expect_bool(uint32_t rx_len, uint32_t *pos, int *out) {
    uint8_t tag = 0U;
    uint8_t b = 0U;
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, pos, &tag) || tag != RBT_RV_BOOL ||
        !pal_rd_u8(g_pal_rx_buf, rx_len, pos, &b)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    *out = (b != 0U) ? 1 : 0;
    return 0;
}

static int pal_expect_object(uint32_t rx_len, uint32_t *pos, int64_t *out) {
    uint8_t tag = 0U;
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, pos, &tag) || tag != RBT_RV_OBJECT ||
        !pal_rd_i64(g_pal_rx_buf, rx_len, pos, out)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return 0;
}

/* Standard method 1: release a dynamic object. Caller holds g_pal_rpc_lock. */
static int pal_drop_object(int64_t object) {
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    uint32_t pos = pal_rpc_begin((uint64_t)object, 1U /* drop */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    return (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
            pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
}

static int pal_expect_bytes_slice(uint32_t rx_len, uint32_t *pos, const uint8_t **out_ptr, uint32_t *out_len) {
    uint8_t tag = 0U;
    uint32_t n = 0U;
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, pos, &tag) || tag != RBT_RV_BYTES ||
        !pal_rd_u32(g_pal_rx_buf, rx_len, pos, &n) || n > rx_len - *pos) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    *out_ptr = g_pal_rx_buf + *pos;
    *out_len = n;
    *pos += n;
    return 0;
}

static int pal_expect_text_slice(uint32_t rx_len, uint32_t *pos, const uint8_t **out_ptr, uint32_t *out_len) {
    uint8_t tag = 0U;
    uint32_t n = 0U;
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, pos, &tag) || tag != RBT_RV_TEXT ||
        !pal_rd_u32(g_pal_rx_buf, rx_len, pos, &n) || n > rx_len - *pos) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    *out_ptr = g_pal_rx_buf + *pos;
    *out_len = n;
    *pos += n;
    return 0;
}

static int pal_expect_record_hdr(uint32_t rx_len, uint32_t *pos, uint32_t *out_fields) {
    uint8_t tag = 0U;
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, pos, &tag) || tag != RBT_RV_RECORD ||
        !pal_rd_u32(g_pal_rx_buf, rx_len, pos, out_fields)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return 0;
}

static int pal_read_field_key(uint32_t rx_len, uint32_t *pos, const uint8_t **out_key, uint32_t *out_klen) {
    uint32_t klen = 0U;
    if (!pal_rd_u32(g_pal_rx_buf, rx_len, pos, &klen) || klen > rx_len - *pos) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    *out_key = g_pal_rx_buf + *pos;
    *out_klen = klen;
    *pos += klen;
    return 0;
}

static int pal_skip_rval(uint32_t rx_len, uint32_t *pos, uint32_t depth) {
    if (depth > 32U) return 0;
    uint8_t tag = 0U;
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, pos, &tag)) return 0;
    switch (tag) {
        case RBT_RV_EMPTY:
            return 1;
        case RBT_RV_BOOL: {
            uint8_t b = 0U;
            return pal_rd_u8(g_pal_rx_buf, rx_len, pos, &b);
        }
        case RBT_RV_WORD:
        case RBT_RV_OBJECT: {
            int64_t v = 0;
            return pal_rd_i64(g_pal_rx_buf, rx_len, pos, &v);
        }
        case RBT_RV_ERROR: {
            int32_t e = 0;
            return pal_rd_i32(g_pal_rx_buf, rx_len, pos, &e);
        }
        case RBT_RV_TEXT:
        case RBT_RV_BYTES: {
            uint32_t n = 0U;
            if (!pal_rd_u32(g_pal_rx_buf, rx_len, pos, &n) || n > rx_len - *pos) return 0;
            *pos += n;
            return 1;
        }
        case RBT_RV_TUPLE:
        case RBT_RV_LIST: {
            uint32_t cnt = 0U;
            if (!pal_rd_u32(g_pal_rx_buf, rx_len, pos, &cnt)) return 0;
            for (uint32_t i = 0; i < cnt; i++) {
                if (!pal_skip_rval(rx_len, pos, depth + 1U)) return 0;
            }
            return 1;
        }
        case RBT_RV_RECORD: {
            uint32_t cnt = 0U;
            if (!pal_rd_u32(g_pal_rx_buf, rx_len, pos, &cnt)) return 0;
            for (uint32_t i = 0; i < cnt; i++) {
                const uint8_t *k = NULL;
                uint32_t kl = 0U;
                if (pal_read_field_key(rx_len, pos, &k, &kl) != 0) return 0;
                if (!pal_skip_rval(rx_len, pos, depth + 1U)) return 0;
            }
            return 1;
        }
        default:
            return 0;
    }
}

/* ============================================================================
 * Surface/1 over CapRpc + Shm/1
 * ============================================================================ */

int rbt_pal_surface_map(uint64_t surface_cap, rbt_pal_surface_info_t *out_info) {
    if (surface_cap == 0ULL || out_info == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, fields = 0U;
    int ok = 1;
    int64_t shm_h = 0;
    uint32_t width = 0U, height = 0U, stride = 0U, format = 0U, size_bytes = 0U, flags = 0U;

    pal_lock();
    uint32_t pos = pal_rpc_begin(surface_cap, 2U, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, &shm_h) != 0) {
        if (!ok) rbt_set_errno(RBT_EINVAL);
        pal_unlock();
        return -1;
    }
    if (shm_h <= 0 || pal_expect_record_hdr(rx_len, &rpos, &fields) != 0) {
        if (shm_h > 0) (void)rbt_pal_shm_close(shm_h);
        rbt_set_errno(RBT_EINVAL);
        pal_unlock();
        return -1;
    }
    for (uint32_t i = 0; i < fields; i++) {
        const uint8_t *k = NULL;
        uint32_t kl = 0U;
        int64_t v = 0;
        if (pal_read_field_key(rx_len, &rpos, &k, &kl) != 0) {
            (void)rbt_pal_shm_close(shm_h);
            pal_unlock();
            return -1;
        }
        if (pal_str_eq_len(k, kl, "width") && pal_expect_word(rx_len, &rpos, &v) == 0) width = (uint32_t)v;
        else if (pal_str_eq_len(k, kl, "height") && pal_expect_word(rx_len, &rpos, &v) == 0) height = (uint32_t)v;
        else if (pal_str_eq_len(k, kl, "stride") && pal_expect_word(rx_len, &rpos, &v) == 0) stride = (uint32_t)v;
        else if (pal_str_eq_len(k, kl, "format") && pal_expect_word(rx_len, &rpos, &v) == 0) format = (uint32_t)v;
        else if (pal_str_eq_len(k, kl, "size_bytes") && pal_expect_word(rx_len, &rpos, &v) == 0) size_bytes = (uint32_t)v;
        else if (pal_str_eq_len(k, kl, "flags") && pal_expect_word(rx_len, &rpos, &v) == 0) flags = (uint32_t)v;
        else if (!pal_skip_rval(rx_len, &rpos, 0U)) {
            (void)rbt_pal_shm_close(shm_h);
            rbt_set_errno(RBT_EINVAL);
            pal_unlock();
            return -1;
        }
    }
    pal_unlock();

    if (size_bytes == 0U) {
        (void)rbt_pal_shm_close(shm_h);
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    size_t pages = ((size_t)size_bytes + 4095U) / 4096U;
    uint64_t fb_va = 0ULL;
    if (rbt_pal_shm_map(shm_h, 0ULL, 0U, pages, RBT_PROT_READWRITE, &fb_va) != 0) {
        int saved_err = *rbt_pal_errno();
        (void)rbt_pal_shm_close(shm_h);
        rbt_set_errno(saved_err);
        return -1;
    }
    /* Underlying SharedRegion frames stay loaned until unmapped/process exit. */
    (void)rbt_pal_shm_close(shm_h);

    out_info->fb_va = fb_va;
    out_info->width = width;
    out_info->height = height;
    out_info->stride = stride;
    out_info->format = format;
    out_info->size_bytes = size_bytes;
    out_info->flags = flags;
    return 0;
}

/* ============================================================================
 * Packages/1 + Blob/1 over CapRpc
 * ============================================================================ */

int64_t rbt_pal_pkg_open_asset(uint64_t pkg_cap, uint64_t hash_hi, uint64_t hash_lo, uint64_t *out_size) {
    if (pkg_cap == 0ULL || out_size == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    int64_t blob_target = 0;
    int64_t sz = 0;

    pal_lock();
    uint32_t pos = pal_rpc_begin(pkg_cap, 6U /* open_hash */, &req_id, &ok);
    pal_rv_tuple(&pos, 2U, &ok);
    pal_rv_word(&pos, (int64_t)hash_hi, &ok);
    pal_rv_word(&pos, (int64_t)hash_lo, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_object(rx_len, &rpos, &blob_target) != 0 || blob_target <= 0) {
        if (!ok) rbt_set_errno(RBT_EINVAL);
        pal_unlock();
        return -1;
    }
    /* Query Blob/1 method 2 ("size"). */
    pos = pal_rpc_begin((uint64_t)blob_target, 2U /* size */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_word(rx_len, &rpos, &sz) != 0 || sz < 0) {
        int saved_err = *rbt_pal_errno();
        (void)pal_drop_object(blob_target);
        rbt_set_errno(saved_err);
        pal_unlock();
        return -1;
    }
    pal_unlock();

    *out_size = (uint64_t)sz;
    return blob_target;
}

int64_t rbt_pal_pkg_read_asset(int64_t asset_handle, uint64_t offset, void *dst, size_t len) {
    if (asset_handle <= 0 ||
        (len > 0U && dst == NULL) ||
        offset > (uint64_t)INT64_MAX ||
        len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (len == 0U) {
        return 0;
    }
    uint8_t *out = (uint8_t *)dst;
    size_t total = 0U;
    while (total < len) {
        size_t want = len - total;
        if (want > RBT_PAL_RPC_CHUNK_MAX) want = RBT_PAL_RPC_CHUNK_MAX;
        char spec[64];
        uint32_t slen = pal_fmt_u64_dec(spec, offset + (uint64_t)total);
        spec[slen++] = ':';
        slen += pal_fmt_u64_dec(spec + slen, (uint64_t)want);

        uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, blen = 0U;
        const uint8_t *bptr = NULL;
        int ok = 1;

        pal_lock();
        uint32_t pos = pal_rpc_begin((uint64_t)asset_handle, 5U /* Blob/1 read */, &req_id, &ok);
        pal_rv_text(&pos, spec, slen, &ok);
        if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
            pal_expect_bytes_slice(rx_len, &rpos, &bptr, &blen) != 0) {
            int saved_err = *rbt_pal_errno();
            pal_unlock();
            if (total > 0U && saved_err == RBT_EINVAL) {
                break;
            }
            rbt_set_errno(saved_err);
            return -1;
        }
        uint32_t copy_n = (blen < want) ? blen : (uint32_t)want;
        if (copy_n > 0U) {
            pal_copy(out + total, bptr, copy_n);
        }
        pal_unlock();
        total += copy_n;
        if (copy_n < want) {
            break;
        }
    }
    return (int64_t)total;
}

int rbt_pal_pkg_close_asset(int64_t asset_handle) {
    if (asset_handle <= 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    pal_lock();
    int rc = pal_drop_object(asset_handle);
    pal_unlock();
    return rc;
}

/* ============================================================================
 * Log/1 over CapRpc
 * ============================================================================ */

int64_t rbt_pal_write_log(uint64_t log_cap, const void *buf, size_t len) {
    if ((len > 0U && buf == NULL) || len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (len == 0U) {
        return 0;
    }
    const uint8_t *src = (const uint8_t *)buf;
    size_t sent = 0U;
    while (sent < len) {
        size_t chunk = len - sent;
        if (chunk > RBT_PAL_RPC_CHUNK_MAX) chunk = RBT_PAL_RPC_CHUNK_MAX;
        uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
        int ok = 1;
        pal_lock();
        uint32_t pos = pal_rpc_begin(log_cap, 2U /* Log/1 write */, &req_id, &ok);
        pal_rv_text(&pos, (const char *)(src + sent), (uint32_t)chunk, &ok);
        int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
                  pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
        pal_unlock();
        if (rc != 0) {
            return -1;
        }
        sent += chunk;
    }
    return (int64_t)sent;
}

/* ============================================================================
 * Vfs/1 over CapRpc
 * ============================================================================ */

int64_t rbt_pal_vfs_open(uint64_t vfs_cap, const char *rel_path, size_t path_len, uint32_t open_rights) {
    if ((path_len > 0U && rel_path == NULL) || path_len > RBT_PAL_RPC_CHUNK_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    int64_t fd = -1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 2U /* open */, &req_id, &ok);
    pal_rv_tuple(&pos, 2U, &ok);
    pal_rv_text(&pos, rel_path != NULL ? rel_path : "", (uint32_t)path_len, &ok);
    pal_rv_word(&pos, (int64_t)open_rights, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_word(rx_len, &rpos, &fd) == 0) ? 0 : -1;
    pal_unlock();
    return (rc == 0) ? fd : -1;
}

int64_t rbt_pal_vfs_read(uint64_t vfs_cap, int64_t fd, uint64_t offset, void *dst, size_t len) {
    if (offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX || (len > 0U && dst == NULL)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (len == 0U) {
        return 0;
    }
    uint8_t *out = (uint8_t *)dst;
    size_t total = 0U;
    while (total < len) {
        size_t want = len - total;
        if (want > RBT_PAL_RPC_CHUNK_MAX) want = RBT_PAL_RPC_CHUNK_MAX;
        uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, blen = 0U;
        const uint8_t *bptr = NULL;
        int ok = 1;
        pal_lock();
        uint32_t pos = pal_rpc_begin(vfs_cap, 3U /* read */, &req_id, &ok);
        pal_rv_tuple(&pos, 3U, &ok);
        pal_rv_word(&pos, fd, &ok);
        pal_rv_word(&pos, (int64_t)(offset + (uint64_t)total), &ok);
        pal_rv_word(&pos, (int64_t)want, &ok);
        if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
            pal_expect_bytes_slice(rx_len, &rpos, &bptr, &blen) != 0) {
            pal_unlock();
            return -1;
        }
        uint32_t copy_n = (blen < want) ? blen : (uint32_t)want;
        if (copy_n > 0U) {
            pal_copy(out + total, bptr, copy_n);
        }
        pal_unlock();
        total += copy_n;
        if (copy_n < want) {
            break;
        }
    }
    return (int64_t)total;
}

int64_t rbt_pal_vfs_write(uint64_t vfs_cap, int64_t fd, uint64_t offset, const void *src, size_t len) {
    if (offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX || (len > 0U && src == NULL)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (len == 0U) {
        uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
        int ok = 1;
        int64_t w = 0;
        pal_lock();
        uint32_t pos = pal_rpc_begin(vfs_cap, 4U /* write */, &req_id, &ok);
        pal_rv_tuple(&pos, 3U, &ok);
        pal_rv_word(&pos, fd, &ok);
        pal_rv_word(&pos, (int64_t)offset, &ok);
        pal_rv_bytes(&pos, (const uint8_t *)"", 0U, &ok);
        int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
                  pal_expect_word(rx_len, &rpos, &w) == 0) ? 0 : -1;
        pal_unlock();
        return (rc == 0) ? w : -1;
    }
    const uint8_t *in = (const uint8_t *)src;
    size_t total = 0U;
    while (total < len) {
        size_t chunk = len - total;
        if (chunk > RBT_PAL_RPC_CHUNK_MAX) chunk = RBT_PAL_RPC_CHUNK_MAX;
        uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
        int ok = 1;
        int64_t wrote = 0;
        pal_lock();
        uint32_t pos = pal_rpc_begin(vfs_cap, 4U /* write */, &req_id, &ok);
        pal_rv_tuple(&pos, 3U, &ok);
        pal_rv_word(&pos, fd, &ok);
        pal_rv_word(&pos, (int64_t)(offset + (uint64_t)total), &ok);
        pal_rv_bytes(&pos, in + total, (uint32_t)chunk, &ok);
        int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
                  pal_expect_word(rx_len, &rpos, &wrote) == 0) ? 0 : -1;
        pal_unlock();
        if (rc != 0 || wrote < 0) {
            return -1;
        }
        total += (size_t)wrote;
        if ((size_t)wrote < chunk) {
            break;
        }
    }
    return (int64_t)total;
}

int rbt_pal_vfs_stat(uint64_t vfs_cap, const char *rel_path, size_t path_len, rbt_pal_vfs_stat_t *out_stat) {
    if (out_stat == NULL || (path_len > 0U && rel_path == NULL) || path_len > RBT_PAL_RPC_CHUNK_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, fields = 0U;
    int ok = 1;
    int is_dir = 0;
    int64_t size = 0;
    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 5U /* stat */, &req_id, &ok);
    pal_rv_text(&pos, rel_path != NULL ? rel_path : "", (uint32_t)path_len, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_record_hdr(rx_len, &rpos, &fields) != 0) {
        pal_unlock();
        return -1;
    }
    for (uint32_t i = 0; i < fields; i++) {
        const uint8_t *k = NULL;
        uint32_t kl = 0U;
        if (pal_read_field_key(rx_len, &rpos, &k, &kl) != 0) {
            pal_unlock();
            return -1;
        }
        if (pal_str_eq_len(k, kl, "is_dir")) {
            if (pal_expect_bool(rx_len, &rpos, &is_dir) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "size")) {
            if (pal_expect_word(rx_len, &rpos, &size) != 0) { pal_unlock(); return -1; }
        } else if (!pal_skip_rval(rx_len, &rpos, 0U)) {
            rbt_set_errno(RBT_EINVAL);
            pal_unlock();
            return -1;
        }
    }
    pal_unlock();
    out_stat->is_dir = (uint32_t)(is_dir ? 1 : 0);
    out_stat->reserved = 0U;
    out_stat->size = size;
    return 0;
}

int rbt_pal_vfs_close(uint64_t vfs_cap, int64_t fd) {
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 6U /* close */, &req_id, &ok);
    pal_rv_word(&pos, fd, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
    pal_unlock();
    return rc;
}

int rbt_pal_vfs_unlink(uint64_t vfs_cap, const char *rel_path, size_t path_len) {
    if ((path_len > 0U && rel_path == NULL) || path_len > RBT_PAL_RPC_CHUNK_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 7U /* unlink */, &req_id, &ok);
    pal_rv_text(&pos, rel_path != NULL ? rel_path : "", (uint32_t)path_len, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
    pal_unlock();
    return rc;
}

int rbt_pal_vfs_mkdir(uint64_t vfs_cap, const char *rel_path, size_t path_len) {
    if ((path_len > 0U && rel_path == NULL) || path_len > RBT_PAL_RPC_CHUNK_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 8U /* mkdir */, &req_id, &ok);
    pal_rv_text(&pos, rel_path != NULL ? rel_path : "", (uint32_t)path_len, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
    pal_unlock();
    return rc;
}

int64_t rbt_pal_vfs_list(
    uint64_t vfs_cap,
    const char *rel_path,
    size_t path_len,
    rbt_pal_vfs_dirent_t *out_entries,
    size_t max_entries,
    uint64_t *out_total)
{
    if ((path_len > 0U && rel_path == NULL) ||
        path_len > RBT_PAL_RPC_CHUNK_MAX ||
        max_entries > (size_t)INT64_MAX ||
        (max_entries > 0U && out_entries == NULL) ||
        (out_total != NULL && (((uintptr_t)out_total & 7U) != 0U))) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, count = 0U;
    uint8_t tag = 0U;
    int ok = 1;
    size_t written = 0U;

    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 9U /* list */, &req_id, &ok);
    pal_rv_text(&pos, rel_path != NULL ? rel_path : "", (uint32_t)path_len, &ok);
    if (!ok) {
        rbt_set_errno(RBT_EINVAL);
        pal_unlock();
        return -1;
    }
    if (pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0) {
        pal_unlock();
        return -1;
    }
    if (!pal_rd_u8(g_pal_rx_buf, rx_len, &rpos, &tag) || tag != RBT_RV_LIST ||
        !pal_rd_u32(g_pal_rx_buf, rx_len, &rpos, &count)) {
        rbt_set_errno(RBT_EINVAL);
        pal_unlock();
        return -1;
    }
    for (uint32_t i = 0; i < count; i++) {
        uint32_t fields = 0U;
        if (pal_expect_record_hdr(rx_len, &rpos, &fields) != 0) {
            pal_unlock();
            return -1;
        }
        rbt_pal_vfs_dirent_t ent;
        ent.is_dir = 0U;
        ent.name_len = 0U;
        ent.size = 0;
        for (uint32_t z = 0; z < sizeof(ent.name); z++) ent.name[z] = '\0';
        for (uint32_t f = 0; f < fields; f++) {
            const uint8_t *k = NULL;
            uint32_t kl = 0U;
            if (pal_read_field_key(rx_len, &rpos, &k, &kl) != 0) {
                pal_unlock();
                return -1;
            }
            if (pal_str_eq_len(k, kl, "name")) {
                const uint8_t *np = NULL;
                uint32_t nl = 0U;
                if (pal_expect_text_slice(rx_len, &rpos, &np, &nl) != 0) { pal_unlock(); return -1; }
                /* Never alias distinct names by returning a truncated prefix. */
                if (nl > RBT_PAL_VFS_NAME_MAX) {
                    rbt_set_errno(RBT_EINVAL);
                    pal_unlock();
                    return -1;
                }
                if (nl > 0U) pal_copy((uint8_t *)ent.name, np, nl);
                ent.name[nl] = '\0';
                ent.name_len = nl;
            } else if (pal_str_eq_len(k, kl, "is_dir")) {
                int d = 0;
                if (pal_expect_bool(rx_len, &rpos, &d) != 0) { pal_unlock(); return -1; }
                ent.is_dir = (uint32_t)(d ? 1 : 0);
            } else if (pal_str_eq_len(k, kl, "size")) {
                int64_t sz = 0;
                if (pal_expect_word(rx_len, &rpos, &sz) != 0) { pal_unlock(); return -1; }
                ent.size = sz;
            } else if (!pal_skip_rval(rx_len, &rpos, 0U)) {
                rbt_set_errno(RBT_EINVAL);
                pal_unlock();
                return -1;
            }
        }
        if (written < max_entries) {
            out_entries[written++] = ent;
        }
    }
    pal_unlock();
    if (out_total != NULL) {
        *out_total = (uint64_t)count;
    }
    return (int64_t)written;
}

int rbt_pal_vfs_revoke(uint64_t vfs_cap) {
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 10U /* revoke */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
    pal_unlock();
    return rc;
}

int rbt_pal_vfs_rename(
    uint64_t vfs_cap,
    const char *old_rel_path,
    size_t old_path_len,
    const char *new_rel_path,
    size_t new_path_len)
{
    if ((old_path_len > 0U && old_rel_path == NULL) ||
        (new_path_len > 0U && new_rel_path == NULL) ||
        old_path_len > RBT_PAL_RPC_CHUNK_MAX ||
        new_path_len > RBT_PAL_RPC_CHUNK_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 11U /* rename */, &req_id, &ok);
    pal_rv_tuple(&pos, 2U, &ok);
    pal_rv_text(&pos, old_rel_path != NULL ? old_rel_path : "", (uint32_t)old_path_len, &ok);
    pal_rv_text(&pos, new_rel_path != NULL ? new_rel_path : "", (uint32_t)new_path_len, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
    pal_unlock();
    return rc;
}

int rbt_pal_vfs_truncate(uint64_t vfs_cap, int64_t fd, uint64_t new_size) {
    if (fd <= 0 || new_size > (uint64_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(vfs_cap, 12U /* truncate */, &req_id, &ok);
    pal_rv_tuple(&pos, 2U, &ok);
    pal_rv_word(&pos, fd, &ok);
    pal_rv_word(&pos, (int64_t)new_size, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
    pal_unlock();
    return rc;
}

/* ============================================================================
 * Block/1 over CapRpc
 * ============================================================================ */

int rbt_pal_blk_info(uint64_t blk_cap, rbt_pal_blk_info_t *out_info) {
    if (blk_cap == 0ULL || out_info == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, tlen = 0U;
    const uint8_t *tptr = NULL;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(blk_cap, 2U /* info */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_text_slice(rx_len, &rpos, &tptr, &tlen) != 0) {
        pal_unlock();
        return -1;
    }
    uint32_t sep1 = 0U;
    while (sep1 < tlen && tptr[sep1] != '|') sep1++;
    uint32_t sep2 = sep1 + 1U;
    while (sep2 < tlen && tptr[sep2] != '|') sep2++;
    uint64_t total = 0ULL, bs = 0ULL, rmask = 0ULL;
    int parsed = (sep1 < tlen && sep2 < tlen &&
                  pal_parse_u64_dec(tptr, 0U, sep1, &total) &&
                  pal_parse_u64_dec(tptr, sep1 + 1U, sep2, &bs) &&
                  pal_parse_u64_dec(tptr, sep2 + 1U, tlen, &rmask));
    pal_unlock();
    if (!parsed) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    out_info->total_blocks = total;
    out_info->block_size = (uint32_t)bs;
    out_info->writable = ((rmask & 2ULL) != 0ULL) ? 1U : 0U;
    return 0;
}

int rbt_pal_blk_read(uint64_t blk_cap, uint64_t lba, uint32_t count, void *dst) {
    if (blk_cap == 0ULL || (count > 0U && dst == NULL) || lba > (uint64_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint8_t *out = (uint8_t *)dst;
    uint32_t done = 0U;
    while (done < count) {
        uint32_t chunk = count - done;
        if (chunk > RBT_PAL_BLK_CHUNK_MAX) chunk = RBT_PAL_BLK_CHUNK_MAX;
        char spec[64];
        uint32_t slen = pal_fmt_u64_dec(spec, lba + (uint64_t)done);
        spec[slen++] = ':';
        slen += pal_fmt_u64_dec(spec + slen, (uint64_t)chunk);

        uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, blen = 0U;
        const uint8_t *bptr = NULL;
        int ok = 1;
        uint32_t expect_bytes = chunk * RBT_PAL_BLK_SIZE;

        pal_lock();
        uint32_t pos = pal_rpc_begin(blk_cap, 3U /* read */, &req_id, &ok);
        pal_rv_text(&pos, spec, slen, &ok);
        if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
            pal_expect_bytes_slice(rx_len, &rpos, &bptr, &blen) != 0 || blen != expect_bytes) {
            pal_unlock();
            return -1;
        }
        pal_copy(out + (size_t)done * RBT_PAL_BLK_SIZE, bptr, expect_bytes);
        pal_unlock();
        done += chunk;
    }
    return 0;
}

int rbt_pal_blk_write(uint64_t blk_cap, uint64_t lba, uint32_t count, const void *src) {
    if (blk_cap == 0ULL || (count > 0U && src == NULL) || lba > (uint64_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    const uint8_t *in = (const uint8_t *)src;
    uint32_t done = 0U;
    while (done < count) {
        uint32_t chunk = count - done;
        if (chunk > RBT_PAL_BLK_CHUNK_MAX) chunk = RBT_PAL_BLK_CHUNK_MAX;
        uint32_t raw_bytes = chunk * RBT_PAL_BLK_SIZE;
        uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
        int ok = 1;
        int64_t wrote = 0;

        pal_lock();
        uint32_t pos = pal_rpc_begin(blk_cap, 4U /* write */, &req_id, &ok);
        pal_wr_u8(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, (uint8_t)RBT_RV_BYTES, &ok);
        pal_wr_u32(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, 12U + raw_bytes, &ok);
        pal_wr_i64(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, (int64_t)(lba + (uint64_t)done), &ok);
        pal_wr_u32(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, chunk, &ok);
        pal_wr_bytes_raw(g_pal_tx_buf, &pos, RBT_PAL_RPC_BUF_CAP, in + (size_t)done * RBT_PAL_BLK_SIZE, raw_bytes, &ok);
        int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
                  pal_expect_word(rx_len, &rpos, &wrote) == 0 && wrote == (int64_t)raw_bytes) ? 0 : -1;
        pal_unlock();
        if (rc != 0) {
            return -1;
        }
        done += chunk;
    }
    return 0;
}

int rbt_pal_blk_flush(uint64_t blk_cap) {
    if (blk_cap == 0ULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1, flushed = 0;
    pal_lock();
    uint32_t pos = pal_rpc_begin(blk_cap, 5U /* flush */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_bool(rx_len, &rpos, &flushed) == 0 && flushed != 0) ? 0 : -1;
    pal_unlock();
    return rc;
}

#define RBT_PAL_BLK_SHM_CHUNK_MAX 256U

/* Block/1 methods 6 (read_shm) and 7 (write_shm) take CapRpc.Text
 * "lba:count:shmHandle:shmOff" (matching services/storage/block_cap.fs) and return Word
 * equal to count * RBT_PAL_BLK_SIZE.
 */
static int pal_blk_shm_xfer(
    uint64_t blk_cap,
    uint32_t method_id,
    uint64_t lba,
    uint32_t count,
    int64_t shm_handle,
    uint64_t shm_offset)
{
    if (blk_cap == 0ULL ||
        shm_handle <= 0 ||
        lba > (uint64_t)INT64_MAX ||
        shm_offset > (uint64_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t done = 0U;
    while (done < count) {
        uint32_t chunk = count - done;
        if (chunk > RBT_PAL_BLK_SHM_CHUNK_MAX) chunk = RBT_PAL_BLK_SHM_CHUNK_MAX;
        if ((uint64_t)done > (uint64_t)INT64_MAX - lba ||
            (uint64_t)done > ((uint64_t)INT64_MAX - shm_offset) / RBT_PAL_BLK_SIZE) {
            rbt_set_errno(RBT_EINVAL);
            return -1;
        }
        uint64_t cur_lba = lba + (uint64_t)done;
        uint64_t cur_off = shm_offset + (uint64_t)done * RBT_PAL_BLK_SIZE;
        char spec[128];
        uint32_t slen = pal_fmt_u64_dec(spec, cur_lba);
        spec[slen++] = ':';
        slen += pal_fmt_u64_dec(spec + slen, (uint64_t)chunk);
        spec[slen++] = ':';
        slen += pal_fmt_u64_dec(spec + slen, (uint64_t)shm_handle);
        spec[slen++] = ':';
        slen += pal_fmt_u64_dec(spec + slen, cur_off);

        uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
        int ok = 1;
        int64_t xfer = 0;
        uint32_t expect_bytes = chunk * RBT_PAL_BLK_SIZE;

        pal_lock();
        uint32_t pos = pal_rpc_begin(blk_cap, method_id, &req_id, &ok);
        pal_rv_text(&pos, spec, slen, &ok);
        int rc = -1;
        if (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
            pal_expect_word(rx_len, &rpos, &xfer) == 0) {
            if (xfer == (int64_t)expect_bytes) {
                rc = 0;
            } else {
                rbt_set_errno(RBT_EINVAL);
            }
        }
        pal_unlock();
        if (rc != 0) {
            return -1;
        }
        done += chunk;
    }
    return 0;
}

int rbt_pal_blk_read_shm(uint64_t blk_cap, uint64_t lba, uint32_t count, int64_t shm_handle, uint64_t shm_offset) {
    return pal_blk_shm_xfer(blk_cap, 6U /* read_shm */, lba, count, shm_handle, shm_offset);
}

int rbt_pal_blk_write_shm(uint64_t blk_cap, uint64_t lba, uint32_t count, int64_t shm_handle, uint64_t shm_offset) {
    return pal_blk_shm_xfer(blk_cap, 7U /* write_shm */, lba, count, shm_handle, shm_offset);
}

/* ============================================================================
 * Net/1 over CapRpc
 * ============================================================================ */

int64_t rbt_pal_net_tcp_listen(uint64_t net_cap, uint32_t port) {
    if (net_cap == 0ULL || port == 0U || port > 65535U) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    int64_t sock = -1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(net_cap, 2U /* tcp_listen */, &req_id, &ok);
    pal_rv_word(&pos, (int64_t)port, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_word(rx_len, &rpos, &sock) == 0) ? 0 : -1;
    pal_unlock();
    return (rc == 0) ? sock : -1;
}

int64_t rbt_pal_net_tcp_accept(uint64_t net_cap, int64_t listen_sock, uint32_t *out_peer_ip, uint16_t *out_peer_port) {
    if (net_cap == 0ULL || listen_sock < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, fields = 0U;
    int ok = 1, ready = 0;
    int64_t sock = 0, ip = 0, port = 0;
    pal_lock();
    uint32_t pos = pal_rpc_begin(net_cap, 3U /* tcp_accept */, &req_id, &ok);
    pal_rv_word(&pos, listen_sock, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_record_hdr(rx_len, &rpos, &fields) != 0) {
        pal_unlock();
        return -1;
    }
    for (uint32_t i = 0; i < fields; i++) {
        const uint8_t *k = NULL;
        uint32_t kl = 0U;
        if (pal_read_field_key(rx_len, &rpos, &k, &kl) != 0) { pal_unlock(); return -1; }
        if (pal_str_eq_len(k, kl, "ready")) {
            if (pal_expect_bool(rx_len, &rpos, &ready) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "sock")) {
            if (pal_expect_word(rx_len, &rpos, &sock) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "ip")) {
            if (pal_expect_word(rx_len, &rpos, &ip) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "port")) {
            if (pal_expect_word(rx_len, &rpos, &port) != 0) { pal_unlock(); return -1; }
        } else if (!pal_skip_rval(rx_len, &rpos, 0U)) {
            rbt_set_errno(RBT_EINVAL);
            pal_unlock();
            return -1;
        }
    }
    pal_unlock();
    if (!ready) {
        rbt_set_errno(RBT_EAGAIN);
        return -1;
    }
    if (out_peer_ip != NULL) *out_peer_ip = (uint32_t)ip;
    if (out_peer_port != NULL) *out_peer_port = (uint16_t)port;
    return sock;
}

int64_t rbt_pal_net_tcp_recv(uint64_t net_cap, int64_t sock, void *dst, size_t max_len) {
    if (net_cap == 0ULL || sock < 0 || (max_len > 0U && dst == NULL) || max_len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    size_t want = (max_len > RBT_PAL_RPC_CHUNK_MAX) ? RBT_PAL_RPC_CHUNK_MAX : max_len;
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, fields = 0U, blen = 0U;
    const uint8_t *bptr = NULL;
    int ok = 1, ready = 0;

    pal_lock();
    uint32_t pos = pal_rpc_begin(net_cap, 4U /* tcp_recv */, &req_id, &ok);
    pal_rv_tuple(&pos, 2U, &ok);
    pal_rv_word(&pos, sock, &ok);
    pal_rv_word(&pos, (int64_t)want, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_record_hdr(rx_len, &rpos, &fields) != 0) {
        pal_unlock();
        return -1;
    }
    for (uint32_t i = 0; i < fields; i++) {
        const uint8_t *k = NULL;
        uint32_t kl = 0U;
        if (pal_read_field_key(rx_len, &rpos, &k, &kl) != 0) { pal_unlock(); return -1; }
        if (pal_str_eq_len(k, kl, "ready")) {
            if (pal_expect_bool(rx_len, &rpos, &ready) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "data")) {
            if (pal_expect_bytes_slice(rx_len, &rpos, &bptr, &blen) != 0) { pal_unlock(); return -1; }
        } else if (!pal_skip_rval(rx_len, &rpos, 0U)) {
            rbt_set_errno(RBT_EINVAL);
            pal_unlock();
            return -1;
        }
    }
    if (!ready) {
        pal_unlock();
        rbt_set_errno(RBT_EAGAIN);
        return -1;
    }
    uint32_t copy_n = (blen < want) ? blen : (uint32_t)want;
    if (copy_n > 0U && dst != NULL) {
        pal_copy((uint8_t *)dst, bptr, copy_n);
    }
    pal_unlock();
    return (int64_t)copy_n;
}

int64_t rbt_pal_net_tcp_send(uint64_t net_cap, int64_t sock, const void *src, size_t len) {
    if (net_cap == 0ULL || sock < 0 || (len > 0U && src == NULL) || len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (len == 0U) {
        return 0;
    }
    size_t chunk = (len > RBT_PAL_RPC_CHUNK_MAX) ? RBT_PAL_RPC_CHUNK_MAX : len;
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    int64_t sent = 0;
    pal_lock();
    uint32_t pos = pal_rpc_begin(net_cap, 5U /* tcp_send */, &req_id, &ok);
    pal_rv_tuple(&pos, 2U, &ok);
    pal_rv_word(&pos, sock, &ok);
    pal_rv_bytes(&pos, (const uint8_t *)src, (uint32_t)chunk, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_word(rx_len, &rpos, &sent) == 0) ? 0 : -1;
    pal_unlock();
    if (rc == 0 && sent == 0) {
        rbt_set_errno(RBT_EAGAIN);
        return -1;
    }
    return (rc == 0) ? sent : -1;
}

int rbt_pal_net_tcp_close(uint64_t net_cap, int64_t sock) {
    if (net_cap == 0ULL || sock < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(net_cap, 6U /* tcp_close */, &req_id, &ok);
    pal_rv_word(&pos, sock, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_empty(rx_len, &rpos) == 0) ? 0 : -1;
    pal_unlock();
    return rc;
}

int rbt_pal_net_tcp_poll(uint64_t net_cap, int64_t sock, int32_t req_events) {
    if (net_cap == 0ULL || sock < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int ok = 1;
    int64_t rev = 0;
    pal_lock();
    uint32_t pos = pal_rpc_begin(net_cap, 7U /* tcp_poll */, &req_id, &ok);
    pal_rv_tuple(&pos, 2U, &ok);
    pal_rv_word(&pos, sock, &ok);
    pal_rv_word(&pos, (int64_t)req_events, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_word(rx_len, &rpos, &rev) == 0) ? 0 : -1;
    pal_unlock();
    return (rc == 0) ? (int)rev : -1;
}

int rbt_pal_net_status(uint64_t net_cap, uint32_t *out_local_ip, uint32_t *out_gw_ip) {
    if (net_cap == 0ULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, fields = 0U;
    int ok = 1, configured = 0;
    int64_t ip = 0, gw = 0;
    pal_lock();
    uint32_t pos = pal_rpc_begin(net_cap, 8U /* status */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_record_hdr(rx_len, &rpos, &fields) != 0) {
        pal_unlock();
        return -1;
    }
    for (uint32_t i = 0; i < fields; i++) {
        const uint8_t *k = NULL;
        uint32_t kl = 0U;
        if (pal_read_field_key(rx_len, &rpos, &k, &kl) != 0) { pal_unlock(); return -1; }
        if (pal_str_eq_len(k, kl, "ip")) {
            if (pal_expect_word(rx_len, &rpos, &ip) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "gateway")) {
            if (pal_expect_word(rx_len, &rpos, &gw) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "configured")) {
            if (pal_expect_bool(rx_len, &rpos, &configured) != 0) { pal_unlock(); return -1; }
        } else if (!pal_skip_rval(rx_len, &rpos, 0U)) {
            rbt_set_errno(RBT_EINVAL);
            pal_unlock();
            return -1;
        }
    }
    pal_unlock();
    if (!configured) {
        rbt_set_errno(RBT_EAGAIN);
        return -1;
    }
    if (out_local_ip != NULL) *out_local_ip = (uint32_t)ip;
    if (out_gw_ip != NULL) *out_gw_ip = (uint32_t)gw;
    return 0;
}

/* ============================================================================
 * Gpu/1 VirGL3D submission over CapRpc + Shm/1 sidecar
 * ============================================================================ */

int rbt_pal_gpu_caps(uint64_t gpu_cap, rbt_pal_gpu_caps_t *out_caps) {
    if (gpu_cap == 0ULL || out_caps == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, fields = 0U;
    int ok = 1;
    int64_t ready = 0, max_res = 0, max_sub = 0, width = 0, height = 0;
    pal_lock();
    uint32_t pos = pal_rpc_begin(gpu_cap, 2U /* caps */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_record_hdr(rx_len, &rpos, &fields) != 0) {
        pal_unlock();
        return -1;
    }
    for (uint32_t i = 0; i < fields; i++) {
        const uint8_t *k = NULL;
        uint32_t kl = 0U;
        if (pal_read_field_key(rx_len, &rpos, &k, &kl) != 0) {
            pal_unlock();
            return -1;
        }
        if (pal_str_eq_len(k, kl, "ready")) {
            if (pal_expect_word(rx_len, &rpos, &ready) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "max_resources")) {
            if (pal_expect_word(rx_len, &rpos, &max_res) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "max_submit_bytes")) {
            if (pal_expect_word(rx_len, &rpos, &max_sub) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "width")) {
            if (pal_expect_word(rx_len, &rpos, &width) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "height")) {
            if (pal_expect_word(rx_len, &rpos, &height) != 0) { pal_unlock(); return -1; }
        } else if (!pal_skip_rval(rx_len, &rpos, 0U)) {
            rbt_set_errno(RBT_EINVAL);
            pal_unlock();
            return -1;
        }
    }
    pal_unlock();
    out_caps->ready = (uint32_t)(ready ? 1U : 0U);
    out_caps->max_resources = (uint32_t)max_res;
    out_caps->max_submit_bytes = (uint32_t)max_sub;
    out_caps->width = (uint32_t)width;
    out_caps->height = (uint32_t)height;
    return 0;
}

/* Dynamic objects start here; smaller values are the static grants. */
#define PAL_DYNAMIC_CAP_MIN 100

int64_t rbt_pal_gpu_open_session(uint64_t gpu_cap) {
    if (gpu_cap == 0ULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int64_t session = 0;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(gpu_cap, 12U /* open_session */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_object(rx_len, &rpos, &session) == 0) ? 0 : -1;
    pal_unlock();
    if (rc != 0) return -1;
    if (session < PAL_DYNAMIC_CAP_MIN) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return session;
}

int rbt_pal_gpu_close_session(int64_t session) {
    if (session < PAL_DYNAMIC_CAP_MIN) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    pal_lock();
    int rc = pal_drop_object(session);
    pal_unlock();
    return rc;
}

int rbt_pal_gpu_submit3d(
    uint64_t gpu_cap,
    const rbt_pal_gpu_res_t *resources,
    size_t res_count,
    const uint32_t *stream_words,
    size_t word_count,
    int64_t shm_handle,
    uint64_t upload_offset,
    uint32_t upload_len,
    int32_t readback_res_idx,
    uint64_t readback_offset,
    uint32_t readback_len)
{
    if (gpu_cap == 0ULL || resources == NULL || res_count == 0U || res_count > 24U ||
        stream_words == NULL || word_count == 0U || word_count > 16376U) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t res_bytes = (uint32_t)(res_count * sizeof(rbt_pal_gpu_res_t));
    uint32_t stream_bytes = (uint32_t)(word_count * 4U);
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int64_t gpu_rc = -1;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(gpu_cap, 3U /* submit3d */, &req_id, &ok);
    pal_rv_tuple(&pos, 7U, &ok);
    pal_rv_bytes(&pos, (const uint8_t *)resources, res_bytes, &ok);
    pal_rv_bytes(&pos, (const uint8_t *)stream_words, stream_bytes, &ok);
    pal_rv_word(&pos, (int64_t)upload_offset, &ok);
    pal_rv_word(&pos, (int64_t)upload_len, &ok);
    pal_rv_word(&pos, (int64_t)readback_res_idx, &ok);
    pal_rv_word(&pos, (int64_t)readback_offset, &ok);
    pal_rv_word(&pos, (int64_t)readback_len, &ok);
    int rc = (ok && pal_rpc_transact_ex(req_id, pos, shm_handle, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_word(rx_len, &rpos, &gpu_rc) == 0) ? 0 : -1;
    pal_unlock();
    if (rc != 0) return -1;
    /* Positive values are image tickets: forward them whole or not at all. */
    if (gpu_rc < (int64_t)INT32_MIN || gpu_rc > (int64_t)INT32_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return (int)gpu_rc;
}

int rbt_pal_gpu_release_texture(uint64_t gpu_cap, uint32_t key) {
    if (gpu_cap == 0ULL || key == 0U || key > (uint32_t)INT32_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int64_t gpu_rc = -1;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(gpu_cap, 11U /* release_texture */, &req_id, &ok);
    pal_rv_word(&pos, (int64_t)key, &ok);
    int rc = (ok && pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_word(rx_len, &rpos, &gpu_rc) == 0) ? 0 : -1;
    pal_unlock();
    if (rc != 0) return -1;
    if (gpu_rc < (int64_t)INT32_MIN || gpu_rc > 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return (int)gpu_rc;
}

int rbt_pal_gpu_present(
    uint64_t gpu_cap,
    int64_t shm_handle,
    uint64_t offset,
    uint32_t width,
    uint32_t height)
{
    if (gpu_cap == 0ULL || shm_handle <= 0 || width == 0U || height == 0U) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U;
    int64_t gpu_rc = -1;
    int ok = 1;
    pal_lock();
    uint32_t pos = pal_rpc_begin(gpu_cap, 4U /* present */, &req_id, &ok);
    pal_rv_tuple(&pos, 3U, &ok);
    pal_rv_word(&pos, (int64_t)offset, &ok);
    pal_rv_word(&pos, (int64_t)width, &ok);
    pal_rv_word(&pos, (int64_t)height, &ok);
    int rc = (ok && pal_rpc_transact_ex(req_id, pos, shm_handle, &rx_len, &rpos, NULL) == 0 &&
              pal_expect_word(rx_len, &rpos, &gpu_rc) == 0) ? 0 : -1;
    pal_unlock();
    if (rc != 0) return -1;
    return (int)gpu_rc;
}

int rbt_pal_gpu_poll_event(uint64_t gpu_cap, rbt_pal_gpu_event_t *out_ev) {
    if (gpu_cap == 0ULL || out_ev == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    uint32_t req_id = 0U, rx_len = 0U, rpos = 0U, fields = 0U;
    int ok = 1;
    int64_t kind = 0, code = 0, value = 0, mods = 0;
    pal_lock();
    uint32_t pos = pal_rpc_begin(gpu_cap, 5U /* poll_event */, &req_id, &ok);
    pal_rv_empty(&pos, &ok);
    if (!ok || pal_rpc_transact(req_id, pos, &rx_len, &rpos, NULL) != 0 ||
        pal_expect_record_hdr(rx_len, &rpos, &fields) != 0) {
        pal_unlock();
        return -1;
    }
    for (uint32_t i = 0; i < fields; i++) {
        const uint8_t *k = NULL;
        uint32_t kl = 0U;
        if (pal_read_field_key(rx_len, &rpos, &k, &kl) != 0) {
            pal_unlock();
            return -1;
        }
        if (pal_str_eq_len(k, kl, "kind")) {
            if (pal_expect_word(rx_len, &rpos, &kind) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "code")) {
            if (pal_expect_word(rx_len, &rpos, &code) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "value")) {
            if (pal_expect_word(rx_len, &rpos, &value) != 0) { pal_unlock(); return -1; }
        } else if (pal_str_eq_len(k, kl, "mods")) {
            if (pal_expect_word(rx_len, &rpos, &mods) != 0) { pal_unlock(); return -1; }
        } else if (!pal_skip_rval(rx_len, &rpos, 0U)) {
            rbt_set_errno(RBT_EINVAL);
            pal_unlock();
            return -1;
        }
    }
    pal_unlock();
    out_ev->kind = (uint32_t)kind;
    out_ev->mods = (uint32_t)mods;
    out_ev->code = (int32_t)code;
    out_ev->value = (int32_t)value;
    return 0;
}
