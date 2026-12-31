#include "native.h"

enum {
    CreateEvent = 1, OpenEvent, SetEvent, ResetEvent, PollEvent, Close, WaitEvent, ReferenceSection,
    DuplicateEvent = 9, QueryEvent, CreateMutant, ReleaseMutant, CreateSemaphore, ReleaseSemaphore,
    WaitMultiple, DelayExecution,
    Manual = 1, Signaled = 2, OpenIf = 4,
    WaitLimit = 8, MillisecondLimit = 1000, TicksPerMillisecond = 10000,
    RecordLimit = 64, SectionSize = 4096,
    SectionRights = SECTION_MAP_READ | SECTION_MAP_WRITE,
    VmAllocate = 1, VmProtect, VmRelease, PageSize = 4096,
    FastSyncSlots = 64,
    FastHandleTag = 0x72000000U,
    FastHandleMask = 0xFF000000U
};

typedef struct {
    uint8_t op;
    uint8_t flags;
    uint16_t name_bytes;
    uint32_t handle;
    uint32_t argument;
} RecordHeader;

_Static_assert(sizeof(WCHAR) == 2 && sizeof(NTSTATUS) == 4, "Win64 native ABI");
_Static_assert(sizeof(RecordHeader) == 12 && offsetof(RecordHeader, handle) == 4 &&
    offsetof(RecordHeader, argument) == 8, "NT record wire ABI");
_Static_assert(sizeof(OBJECT_BASIC_INFORMATION) == 56, "Win64 object information ABI");
_Static_assert(sizeof(PROCESS_BASIC_INFORMATION) == 48 &&
    offsetof(PROCESS_BASIC_INFORMATION, UniqueProcessId) == 32, "Win64 process information ABI");
_Static_assert(sizeof(RTL_CRITICAL_SECTION) == 40 &&
    offsetof(RTL_CRITICAL_SECTION, LockCount) == 8 &&
    offsetof(RTL_CRITICAL_SECTION, RecursionCount) == 12 &&
    offsetof(RTL_CRITICAL_SECTION, OwningThread) == 16, "Win64 RTL_CRITICAL_SECTION ABI");
_Static_assert(offsetof(RBT_CLOCK_PAGE, version) == 8 &&
    offsetof(RBT_CLOCK_PAGE, tsc_freq_hz) == 16 &&
    offsetof(RBT_CLOCK_PAGE, tsc_mult) == 24 &&
    offsetof(RBT_CLOCK_PAGE, tsc_shift) == 28 &&
    offsetof(RBT_CLOCK_PAGE, tsc_base) == 32 &&
    offsetof(RBT_CLOCK_PAGE, mono_ns_base) == 40 &&
    offsetof(RBT_CLOCK_PAGE, wall_unix_ns_base) == 48 &&
    offsetof(RBT_CLOCK_PAGE, tick_count_ms) == 56 &&
    offsetof(RBT_CLOCK_PAGE, qpc_freq_hz) == 64, "RBT_CLOCK_PAGE ABI");
_Static_assert(offsetof(RBT_PROC_STATUS_PAGE, win32_msg_seq) == 16 &&
    offsetof(RBT_PROC_STATUS_PAGE, win32_pending) == 20, "RBT_PROC_STATUS_PAGE ABI");

#define Exchange ((volatile RecordHeader *)(uintptr_t)UINT64_C(0x8000030000))
#define PrivateBase UINT64_C(0x8000100000)
#define PageMask ((SIZE_T)PageSize - 1)

uint64_t NtRecordCall(uint32_t length);
uintptr_t NtMapCall(uint32_t handle, uint32_t rights);
NTSTATUS NtUnmapCall(void *address);
uint64_t NtVmCall(uint32_t op, uintptr_t address, SIZE_T bytes, ULONG protection);
NTSTATUS NtExitCall(uint32_t code);
int64_t NtFutexCall(uint32_t op, volatile uint32_t *uaddr, uint32_t arg2, uint64_t arg3);
int64_t NtQpcFallbackCall(void);

/* ============================================================================
 * Zero-Syscall Mapped RO Clock Page (0x803FFFE000) + RDTSC Seqlock Reader
 * ============================================================================ */

static const volatile RBT_CLOCK_PAGE *g_nt_clock_override = NULL;
static uint64_t g_nt_mono_floor_ns = 0;

#ifdef NT_HOST_UNIT_TEST
void NtTestSetClockPage(const volatile RBT_CLOCK_PAGE *page)
{
    g_nt_clock_override = page;
    __atomic_store_n(&g_nt_mono_floor_ns, 0ULL, __ATOMIC_RELEASE);
}
static uint64_t g_nt_test_tid = 1;
void NtTestSetCurrentTid(uint64_t tid)
{
    g_nt_test_tid = tid ? tid : 1;
}
#endif

static inline uint64_t rbt_rdtsc_ordered(void)
{
    uint32_t lo, hi;
    __asm__ volatile("lfence\n\trdtsc" : "=a"(lo), "=d"(hi) : : "memory");
    return ((uint64_t)hi << 32) | (uint64_t)lo;
}

static inline uint64_t current_tid(void)
{
#ifdef NT_HOST_UNIT_TEST
    return g_nt_test_tid;
#else
    uint64_t tid = 0;
    __asm__ volatile("movq %%gs:0x48, %0" : "=r"(tid));
    return tid ? tid : 1ULL;
#endif
}

static inline const volatile RBT_CLOCK_PAGE *clock_page_ptr(void)
{
    const volatile RBT_CLOCK_PAGE *p = g_nt_clock_override;
    if (p)
        return p;
#ifdef NT_HOST_UNIT_TEST
    return NULL;
#else
    return (const volatile RBT_CLOCK_PAGE *)(uintptr_t)RBT_CLOCK_PAGE_VA;
#endif
}

static uint64_t monotonic_floor_update(uint64_t candidate)
{
    uint64_t prev = __atomic_load_n(&g_nt_mono_floor_ns, __ATOMIC_RELAXED);
    while (candidate > prev) {
        if (__atomic_compare_exchange_n(&g_nt_mono_floor_ns, &prev, candidate, 1,
                __ATOMIC_RELEASE, __ATOMIC_RELAXED))
            return candidate;
    }
    return prev;
}

/* Read monotonic nanoseconds and QPC frequency from the RO clock page (0 syscalls).
 * Returns 1 on fast-path success, 0 if clock page is unmapped/invalid (caller falls back). */
static int clock_read_fast(uint64_t *out_mono_ns, uint64_t *out_qpc_freq)
{
    const volatile RBT_CLOCK_PAGE *cp = clock_page_ptr();
    if (!cp)
        return 0;

    for (;;) {
        uint32_t v1 = __atomic_load_n(&cp->version, __ATOMIC_ACQUIRE);
        if (v1 & 1U) {
            __asm__ volatile("pause" ::: "memory");
            continue;
        }
        if (cp->magic != RBT_CLOCK_MAGIC || !(cp->flags & RBT_CLOCK_FLAG_VALID))
            return 0;

        uint64_t tsc_base = cp->tsc_base;
        uint64_t mono_base = cp->mono_ns_base;
        uint32_t mult = cp->tsc_mult;
        uint32_t shift = cp->tsc_shift;
        uint64_t qpc_freq = cp->qpc_freq_hz;
        uint64_t tick_ms = cp->tick_count_ms;
        uint32_t flags = cp->flags;

        uint64_t now_tsc = (mult != 0U && (flags & RBT_CLOCK_FLAG_TSC_INV)) ? rbt_rdtsc_ordered() : tsc_base;
        __atomic_thread_fence(__ATOMIC_ACQUIRE);
        uint32_t v2 = __atomic_load_n(&cp->version, __ATOMIC_RELAXED);
        if (v1 != v2) {
            __asm__ volatile("pause" ::: "memory");
            continue;
        }

        uint64_t ns;
        if (mult != 0U && shift < 64U && (flags & RBT_CLOCK_FLAG_TSC_INV)) {
            uint64_t delta = (now_tsc >= tsc_base) ? (now_tsc - tsc_base) : 0ULL;
            uint64_t delta_ns = (uint64_t)(((__uint128_t)delta * (uint64_t)mult) >> shift);
            ns = mono_base + delta_ns;
        } else {
            uint64_t tick_ns = tick_ms * UINT64_C(1000000);
            ns = (mono_base >= tick_ns) ? mono_base : tick_ns;
        }

        if (ns < __atomic_load_n(&g_nt_mono_floor_ns, __ATOMIC_RELAXED))
            ns = monotonic_floor_update(ns);
        else
            __atomic_store_n(&g_nt_mono_floor_ns, ns, __ATOMIC_RELAXED);
        if (out_mono_ns)
            *out_mono_ns = ns;
        if (out_qpc_freq)
            *out_qpc_freq = qpc_freq ? qpc_freq : UINT64_C(1000000);
        return 1;
    }
}

static uint64_t mono_ns_to_qpc(uint64_t ns, uint64_t freq)
{
    if (freq == UINT64_C(1000000))
        return ns / UINT64_C(1000);
    if (freq == UINT64_C(10000000))
        return ns / UINT64_C(100);
    if (freq == UINT64_C(1000000000))
        return ns;
    uint64_t sec = ns / UINT64_C(1000000000);
    uint64_t rem = ns % UINT64_C(1000000000);
    return sec * freq + (rem * freq) / UINT64_C(1000000000);
}

NTSTATUS NTAPI NtQueryPerformanceCounter(LARGE_INTEGER *counter, LARGE_INTEGER *frequency)
{
    if (!counter)
        return STATUS_INVALID_PARAMETER;

    uint64_t ns = 0, freq = UINT64_C(1000000);
    if (clock_read_fast(&ns, &freq)) {
        counter->QuadPart = (long long)mono_ns_to_qpc(ns, freq);
        if (frequency)
            frequency->QuadPart = (long long)freq;
        return STATUS_SUCCESS;
    }

    int64_t fallback_us = NtQpcFallbackCall();
    if (fallback_us < 0)
        return STATUS_UNSUCCESSFUL;
    counter->QuadPart = (long long)fallback_us;
    if (frequency)
        frequency->QuadPart = 1000000LL;
    return STATUS_SUCCESS;
}

BOOLEAN NTAPI RtlQueryPerformanceCounter(LARGE_INTEGER *counter)
{
    return NT_SUCCESS(NtQueryPerformanceCounter(counter, NULL)) ? 1 : 0;
}

BOOLEAN NTAPI RtlQueryPerformanceFrequency(LARGE_INTEGER *frequency)
{
    if (!frequency)
        return 0;
    const volatile RBT_CLOCK_PAGE *cp = clock_page_ptr();
    if (cp && cp->magic == RBT_CLOCK_MAGIC && (cp->flags & RBT_CLOCK_FLAG_VALID)) {
        uint64_t f = cp->qpc_freq_hz;
        frequency->QuadPart = (long long)(f ? f : UINT64_C(1000000));
        return 1;
    }
    frequency->QuadPart = 1000000LL;
    return 1;
}

int NTAPI QueryPerformanceCounter(LARGE_INTEGER *counter)
{
    return RtlQueryPerformanceCounter(counter) ? 1 : 0;
}

int NTAPI QueryPerformanceFrequency(LARGE_INTEGER *frequency)
{
    return RtlQueryPerformanceFrequency(frequency) ? 1 : 0;
}

uint64_t NTAPI GetTickCount64(void)
{
    uint64_t ns = 0;
    if (clock_read_fast(&ns, NULL))
        return ns / UINT64_C(1000000);
    int64_t fallback_us = NtQpcFallbackCall();
    return (fallback_us > 0) ? ((uint64_t)fallback_us / UINT64_C(1000)) : 0ULL;
}

/* ============================================================================
 * Userspace Atomic Sync Fast-Path (CriticalSection, Event, Mutant, Semaphore)
 *   - Uncontended acquire/release execute purely via lock cmpxchg / lock xadd
 *     (0 syscalls).
 *   - Contended acquire/release invoke SYS_FUTEX (0x64) doorbell ONLY when
 *     blocking or waking parked waiters.
 * ============================================================================ */

static inline volatile uint32_t *cs_futex_word(RTL_CRITICAL_SECTION *cs)
{
    return (volatile uint32_t *)(void *)&cs->LockSemaphore;
}

NTSTATUS NTAPI RtlInitializeCriticalSectionAndSpinCount(RTL_CRITICAL_SECTION *cs, ULONG spin_count)
{
    if (!cs)
        return STATUS_INVALID_PARAMETER;
    cs->DebugInfo = NULL;
    cs->LockCount = -1;
    cs->RecursionCount = 0;
    cs->OwningThread = NULL;
    cs->LockSemaphore = NULL;
    cs->SpinCount = (ULONG_PTR)spin_count;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI RtlInitializeCriticalSection(RTL_CRITICAL_SECTION *cs)
{
    return RtlInitializeCriticalSectionAndSpinCount(cs, 0);
}

BOOLEAN NTAPI RtlTryEnterCriticalSection(RTL_CRITICAL_SECTION *cs)
{
    if (!cs)
        return 0;
    uint64_t tid = current_tid();
    if (cs->OwningThread == (HANDLE)(uintptr_t)tid) {
        cs->RecursionCount += 1;
        return 1;
    }
    volatile uint32_t *word = cs_futex_word(cs);
    uint32_t expected = 0U;
    if (__atomic_compare_exchange_n(word, &expected, 1U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
        cs->OwningThread = (HANDLE)(uintptr_t)tid;
        cs->RecursionCount = 1;
        cs->LockCount = 0;
        return 1;
    }
    return 0;
}

NTSTATUS NTAPI RtlEnterCriticalSection(RTL_CRITICAL_SECTION *cs)
{
    if (!cs)
        return STATUS_INVALID_PARAMETER;
    uint64_t tid = current_tid();
    if (cs->OwningThread == (HANDLE)(uintptr_t)tid) {
        cs->RecursionCount += 1;
        return STATUS_SUCCESS;
    }

    volatile uint32_t *word = cs_futex_word(cs);
    uint32_t expected = 0U;
    if (__atomic_compare_exchange_n(word, &expected, 1U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
        cs->OwningThread = (HANDLE)(uintptr_t)tid;
        cs->RecursionCount = 1;
        cs->LockCount = 0;
        return STATUS_SUCCESS;
    }

    ULONG_PTR spins = cs->SpinCount;
    if (spins > 4000U)
        spins = 4000U;
    for (ULONG_PTR i = 0; i < spins; ++i) {
        __asm__ volatile("pause" ::: "memory");
        expected = 0U;
        if (__atomic_compare_exchange_n(word, &expected, 1U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
            cs->OwningThread = (HANDLE)(uintptr_t)tid;
            cs->RecursionCount = 1;
            cs->LockCount = 0;
            return STATUS_SUCCESS;
        }
    }

    /* Genuinely contended: escalate state to 2 and park via SYS_FUTEX(0x64). */
    while (__atomic_exchange_n(word, 2U, __ATOMIC_ACQUIRE) != 0U) {
        (void)NtFutexCall(RBT_FUTEX_WAIT, word, 2U, 0ULL);
    }
    cs->OwningThread = (HANDLE)(uintptr_t)tid;
    cs->RecursionCount = 1;
    cs->LockCount = 0;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI RtlLeaveCriticalSection(RTL_CRITICAL_SECTION *cs)
{
    if (!cs)
        return STATUS_INVALID_PARAMETER;
    if (cs->RecursionCount > 1) {
        cs->RecursionCount -= 1;
        return STATUS_SUCCESS;
    }
    cs->RecursionCount = 0;
    cs->OwningThread = NULL;
    cs->LockCount = -1;

    volatile uint32_t *word = cs_futex_word(cs);
    if (__atomic_exchange_n(word, 0U, __ATOMIC_RELEASE) == 2U) {
        /* Contended waiters exist: ring SYS_FUTEX(0x64) WAKE doorbell. */
        (void)NtFutexCall(RBT_FUTEX_WAKE, word, 1U, 0ULL);
    }
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI RtlDeleteCriticalSection(RTL_CRITICAL_SECTION *cs)
{
    if (!cs)
        return STATUS_INVALID_PARAMETER;
    cs->DebugInfo = NULL;
    cs->LockCount = -1;
    cs->RecursionCount = 0;
    cs->OwningThread = NULL;
    cs->LockSemaphore = NULL;
    cs->SpinCount = 0;
    return STATUS_SUCCESS;
}

/* Process-local anonymous NT Event / Mutant / Semaphore fast-path table.
 * Named events remain backed by the kernel record service for cross-process sharing. */
enum {
    FastFree = 0,
    FastManualEvent = 1,
    FastAutoEvent = 2,
    FastMutant = 3,
    FastSemaphore = 4
};

typedef struct {
    volatile uint32_t token;
    uint32_t generation;
    uint32_t kind;
    ACCESS_MASK rights;
    uint32_t limit;
    volatile uint32_t state;
    volatile uint32_t waiters;
    volatile uint64_t owner_tid;
    volatile int32_t recursion;
} FastSyncSlot;

static FastSyncSlot g_fast_sync[FastSyncSlots];
static volatile uint32_t g_fast_table_lock = 0;

static void fast_table_lock(void)
{
    uint32_t expected = 0U;
    if (__atomic_compare_exchange_n(&g_fast_table_lock, &expected, 1U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED))
        return;
    while (__atomic_exchange_n(&g_fast_table_lock, 1U, __ATOMIC_ACQUIRE) != 0U)
        __asm__ volatile("pause" ::: "memory");
}

static void fast_table_unlock(void)
{
    __atomic_store_n(&g_fast_table_lock, 0U, __ATOMIC_RELEASE);
}

static inline int is_fast_handle(HANDLE h)
{
    uintptr_t v = (uintptr_t)h;
    return v <= UINT32_MAX && (((uint32_t)v & FastHandleMask) == FastHandleTag);
}

static FastSyncSlot *fast_lookup(HANDLE h)
{
    if (!is_fast_handle(h))
        return NULL;
    uint32_t token = (uint32_t)(uintptr_t)h;
    uint32_t idx = token & 0x3FU;
    FastSyncSlot *slot = &g_fast_sync[idx];
    if (__atomic_load_n(&slot->token, __ATOMIC_ACQUIRE) != token || slot->kind == FastFree)
        return NULL;
    return slot;
}

static NTSTATUS fast_alloc(uint32_t kind, ACCESS_MASK rights, uint32_t initial,
                           uint32_t limit, uint64_t owner_tid, int32_t recursion, HANDLE *out)
{
    fast_table_lock();
    for (uint32_t i = 0; i < FastSyncSlots; ++i) {
        FastSyncSlot *s = &g_fast_sync[i];
        if (s->token == 0U && s->kind == FastFree) {
            s->generation = (s->generation + 1U) & 0xFFFFU;
            if (s->generation == 0U)
                s->generation = 1U;
            uint32_t tok = FastHandleTag | (s->generation << 8) | i;
            s->kind = kind;
            s->rights = rights;
            s->limit = limit;
            s->waiters = 0U;
            s->owner_tid = owner_tid;
            s->recursion = recursion;
            __atomic_store_n(&s->state, initial, __ATOMIC_RELEASE);
            __atomic_store_n(&s->token, tok, __ATOMIC_RELEASE);
            fast_table_unlock();
            *out = (HANDLE)(uintptr_t)tok;
            return STATUS_SUCCESS;
        }
    }
    fast_table_unlock();
    return STATUS_UNSUCCESSFUL;
}

static int fast_try_acquire_now(FastSyncSlot *s, uint64_t tid)
{
    if (s->kind == FastManualEvent) {
        return __atomic_load_n(&s->state, __ATOMIC_ACQUIRE) != 0U;
    }
    if (s->kind == FastAutoEvent) {
        uint32_t expected = 1U;
        return __atomic_compare_exchange_n(&s->state, &expected, 0U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED);
    }
    if (s->kind == FastSemaphore) {
        uint32_t cur = __atomic_load_n(&s->state, __ATOMIC_ACQUIRE);
        while (cur > 0U) {
            if (__atomic_compare_exchange_n(&s->state, &cur, cur - 1U, 1, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED))
                return 1;
        }
        return 0;
    }
    if (s->kind == FastMutant) {
        if (__atomic_load_n(&s->owner_tid, __ATOMIC_ACQUIRE) == tid) {
            s->recursion += 1;
            return 1;
        }
        uint32_t expected = 0U;
        if (__atomic_compare_exchange_n(&s->state, &expected, 1U, 0, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
            __atomic_store_n(&s->owner_tid, tid, __ATOMIC_RELEASE);
            s->recursion = 1;
            return 1;
        }
        return 0;
    }
    return 0;
}

static void fast_undo_acquire(FastSyncSlot *s, uint64_t tid)
{
    if (s->kind == FastAutoEvent) {
        __atomic_store_n(&s->state, 1U, __ATOMIC_RELEASE);
    } else if (s->kind == FastSemaphore) {
        __atomic_fetch_add(&s->state, 1U, __ATOMIC_RELEASE);
    } else if (s->kind == FastMutant && s->owner_tid == tid) {
        if (s->recursion > 1) {
            s->recursion -= 1;
        } else {
            s->recursion = 0;
            __atomic_store_n(&s->owner_tid, 0ULL, __ATOMIC_RELEASE);
            __atomic_store_n(&s->state, 0U, __ATOMIC_RELEASE);
        }
    }
}

static NTSTATUS fast_wait_single(FastSyncSlot *s, int is_poll, uint64_t timeout_ns)
{
    if (!(s->rights & SYNCHRONIZE))
        return STATUS_ACCESS_DENIED;
    uint64_t tid = current_tid();
    if (fast_try_acquire_now(s, tid))
        return STATUS_SUCCESS;
    if (is_poll)
        return STATUS_TIMEOUT;

    /* Blocking wait: mark waiters and call SYS_FUTEX(0x64) doorbell. */
    uint64_t start_ns = 0;
    if (timeout_ns > 0ULL)
        (void)clock_read_fast(&start_ns, NULL);

    __atomic_fetch_add(&s->waiters, 1U, __ATOMIC_SEQ_CST);
    NTSTATUS status = STATUS_SUCCESS;
    for (;;) {
        if (s->kind == FastMutant) {
            if (__atomic_exchange_n(&s->state, 2U, __ATOMIC_ACQUIRE) == 0U) {
                __atomic_store_n(&s->owner_tid, tid, __ATOMIC_RELEASE);
                s->recursion = 1;
                break;
            }
            uint64_t rem_ns = timeout_ns;
            if (timeout_ns > 0ULL) {
                uint64_t now_ns = 0;
                if (clock_read_fast(&now_ns, NULL) && now_ns >= start_ns) {
                    uint64_t elapsed = now_ns - start_ns;
                    if (elapsed >= timeout_ns) {
                        status = STATUS_TIMEOUT;
                        break;
                    }
                    rem_ns = timeout_ns - elapsed;
                }
            }
            int64_t rc = NtFutexCall(RBT_FUTEX_WAIT, &s->state, 2U, rem_ns);
            if (rc == -110) {
                status = STATUS_TIMEOUT;
                break;
            }
        } else {
            if (fast_try_acquire_now(s, tid))
                break;
            uint64_t rem_ns = timeout_ns;
            if (timeout_ns > 0ULL) {
                uint64_t now_ns = 0;
                if (clock_read_fast(&now_ns, NULL) && now_ns >= start_ns) {
                    uint64_t elapsed = now_ns - start_ns;
                    if (elapsed >= timeout_ns) {
                        status = STATUS_TIMEOUT;
                        break;
                    }
                    rem_ns = timeout_ns - elapsed;
                }
            }
            int64_t rc = NtFutexCall(RBT_FUTEX_WAIT, &s->state, 0U, rem_ns);
            if (rc == -110) {
                status = STATUS_TIMEOUT;
                break;
            }
        }
    }
    __atomic_fetch_sub(&s->waiters, 1U, __ATOMIC_SEQ_CST);
    return status;
}

/* ============================================================================
 * Kernel Record Transport Helpers (named cross-process objects / sections / VM)
 * ============================================================================ */

static uint64_t record(uint8_t op, uint8_t flags, uint32_t handle, uint32_t argument,
                       uint16_t name_bytes, uint32_t extra_bytes)
{
    Exchange->op = op;
    Exchange->flags = flags;
    Exchange->name_bytes = name_bytes;
    Exchange->handle = handle;
    Exchange->argument = argument;
    return NtRecordCall(sizeof(*Exchange) + name_bytes + extra_bytes);
}

static NTSTATUS reply_status(uint64_t reply)
{
    return (NTSTATUS)(uint32_t)reply;
}

static uint32_t reply_output(uint64_t reply)
{
    return (uint32_t)(reply >> 32);
}

static NTSTATUS return_handle(uint64_t reply, HANDLE *result)
{
    NTSTATUS status = reply_status(reply);
    if (NT_SUCCESS(status))
        *result = (HANDLE)(uintptr_t)reply_output(reply);
    return status;
}

static int flat_attributes(const OBJECT_ATTRIBUTES *attributes, ULONG allowed)
{
    return attributes && attributes->Length == sizeof(*attributes) && !attributes->RootDirectory &&
        !(attributes->Attributes & ~allowed) && !attributes->SecurityDescriptor &&
        !attributes->SecurityQualityOfService;
}

static NTSTATUS named_event(uint8_t op, uint8_t flags, HANDLE *event, ACCESS_MASK access,
                           const OBJECT_ATTRIBUTES *attributes)
{
    if (!event || !flat_attributes(attributes, op == CreateEvent ? OBJ_OPENIF : 0) ||
        !attributes->ObjectName)
        return STATUS_INVALID_PARAMETER;

    const UNICODE_STRING *name = attributes->ObjectName;
    uint16_t bytes = name->Length;
    if (bytes == 0 || bytes > RecordLimit - sizeof(*Exchange) || bytes % sizeof(WCHAR) ||
        bytes > name->MaximumLength || !name->Buffer)
        return STATUS_INVALID_PARAMETER;

    volatile WCHAR *destination = (volatile WCHAR *)(Exchange + 1);
    for (size_t i = 0; i < bytes / sizeof(WCHAR); ++i) {
        WCHAR code = name->Buffer[i];
        if (!code || code == L'\\')
            return STATUS_INVALID_PARAMETER;
        destination[i] = code;
    }
    if (attributes->Attributes & OBJ_OPENIF)
        flags |= OpenIf;
    return return_handle(record(op, flags, 0, access, bytes, 0), event);
}

static uint64_t handle_request(uint8_t op, HANDLE handle, uint32_t argument)
{
    if ((uintptr_t)handle > UINT32_MAX)
        return (uint32_t)STATUS_INVALID_HANDLE;
    return record(op, 0, (uint32_t)(uintptr_t)handle, argument, 0, 0);
}

static NTSTATUS handle_operation(uint8_t op, HANDLE handle)
{
    return reply_status(handle_request(op, handle, 0));
}

static int anonymous_attributes(const OBJECT_ATTRIBUTES *attributes)
{
    return !attributes || (flat_attributes(attributes, 0) && !attributes->ObjectName);
}

static int relative_milliseconds(const LARGE_INTEGER *timeout, uint32_t *milliseconds)
{
    if (!timeout)
        return 0;
    long long ticks = timeout->QuadPart;
    if (ticks > 0 || ticks < -(long long)MillisecondLimit * TicksPerMillisecond)
        return 0;
    // Round up so sub-millisecond intervals cannot turn into polls.
    *milliseconds = (uint32_t)((-ticks + TicksPerMillisecond - 1) / TicksPerMillisecond);
    return 1;
}

NTSTATUS NTAPI NtCreateEvent(HANDLE *event, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes,
                             EVENT_TYPE type, BOOLEAN initial)
{
    if (!event || (type != NotificationEvent && type != SynchronizationEvent))
        return STATUS_INVALID_PARAMETER;
    /* Anonymous events use the userspace atomic fast-path (0 syscalls when uncontended). */
    if (anonymous_attributes(attributes)) {
        if (access & ~(SYNCHRONIZE | EVENT_MODIFY_STATE))
            return STATUS_ACCESS_DENIED;
        uint32_t kind = (type == NotificationEvent) ? FastManualEvent : FastAutoEvent;
        return fast_alloc(kind, access, initial ? 1U : 0U, 1U, 0ULL, 0, event);
    }
    return named_event(CreateEvent, (type == NotificationEvent ? Manual : 0) | (initial ? Signaled : 0),
        event, access, attributes);
}

NTSTATUS NTAPI NtOpenEvent(HANDLE *event, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes)
{
    return named_event(OpenEvent, 0, event, access, attributes);
}

NTSTATUS NTAPI NtSetEvent(HANDLE event, LONG *previous)
{
    if (is_fast_handle(event)) {
        FastSyncSlot *s = fast_lookup(event);
        if (!s)
            return STATUS_INVALID_HANDLE;
        if (s->kind != FastManualEvent && s->kind != FastAutoEvent)
            return STATUS_OBJECT_TYPE_MISMATCH;
        if (!(s->rights & EVENT_MODIFY_STATE))
            return STATUS_ACCESS_DENIED;
        uint32_t prev = __atomic_exchange_n(&s->state, 1U, __ATOMIC_RELEASE);
        if (previous)
            *previous = (LONG)prev;
        if (__atomic_load_n(&s->waiters, __ATOMIC_ACQUIRE) != 0U) {
            uint32_t max_wake = (s->kind == FastManualEvent) ? 0x7FFFFFFFU : 1U;
            (void)NtFutexCall(RBT_FUTEX_WAKE, &s->state, max_wake, 0ULL);
        }
        return STATUS_SUCCESS;
    }
    return previous ? STATUS_INVALID_PARAMETER : handle_operation(SetEvent, event);
}

NTSTATUS NTAPI NtResetEvent(HANDLE event, LONG *previous)
{
    if (is_fast_handle(event)) {
        FastSyncSlot *s = fast_lookup(event);
        if (!s)
            return STATUS_INVALID_HANDLE;
        if (s->kind != FastManualEvent && s->kind != FastAutoEvent)
            return STATUS_OBJECT_TYPE_MISMATCH;
        if (!(s->rights & EVENT_MODIFY_STATE))
            return STATUS_ACCESS_DENIED;
        uint32_t prev = __atomic_exchange_n(&s->state, 0U, __ATOMIC_RELEASE);
        if (previous)
            *previous = (LONG)prev;
        return STATUS_SUCCESS;
    }
    return previous ? STATUS_INVALID_PARAMETER : handle_operation(ResetEvent, event);
}

NTSTATUS NTAPI NtClearEvent(HANDLE event)
{
    return NtResetEvent(event, NULL);
}

NTSTATUS NTAPI NtDuplicateObject(HANDLE source_process, HANDLE source, HANDLE target_process,
    HANDLE *target, ACCESS_MASK access, ULONG attributes, ULONG options)
{
    if (source_process != NtCurrentProcess() || target_process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (!target || attributes || options)
        return STATUS_INVALID_PARAMETER;
    if (is_fast_handle(source)) {
        FastSyncSlot *s = fast_lookup(source);
        if (!s)
            return STATUS_INVALID_HANDLE;
        if ((access & ~s->rights) != 0U)
            return STATUS_ACCESS_DENIED;
        return STATUS_OBJECT_TYPE_MISMATCH;
    }
    return return_handle(handle_request(DuplicateEvent, source, access), target);
}

NTSTATUS NTAPI NtQueryObject(HANDLE handle, OBJECT_INFORMATION_CLASS info_class, void *information,
    ULONG length, ULONG *return_length)
{
    if (info_class != ObjectBasicInformation)
        return STATUS_INVALID_INFO_CLASS;
    if (return_length)
        *return_length = sizeof(OBJECT_BASIC_INFORMATION);
    if (length < sizeof(OBJECT_BASIC_INFORMATION))
        return STATUS_INFO_LENGTH_MISMATCH;
    if (!information)
        return STATUS_INVALID_PARAMETER;

    if (is_fast_handle(handle)) {
        FastSyncSlot *s = fast_lookup(handle);
        if (!s)
            return STATUS_INVALID_HANDLE;
        OBJECT_BASIC_INFORMATION *basic = information;
        RtlZeroMemory(basic, sizeof(*basic));
        basic->GrantedAccess = s->rights;
        return STATUS_SUCCESS;
    }

    uint64_t reply = handle_request(QueryEvent, handle, 0);
    NTSTATUS status = reply_status(reply);
    if (NT_SUCCESS(status)) {
        OBJECT_BASIC_INFORMATION *basic = information;
        // The event service reports only the rights of this handle.
        RtlZeroMemory(basic, sizeof(*basic));
        basic->GrantedAccess = reply_output(reply);
    }
    return status;
}

NTSTATUS NTAPI NtCreateMutant(HANDLE *mutant, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes,
    BOOLEAN initial_owner)
{
    if (!mutant || !anonymous_attributes(attributes))
        return STATUS_INVALID_PARAMETER;
    if (access & ~(SYNCHRONIZE | MUTANT_QUERY_STATE))
        return STATUS_ACCESS_DENIED;
    uint64_t owner = initial_owner ? current_tid() : 0ULL;
    return fast_alloc(FastMutant, access, initial_owner ? 1U : 0U, 1U,
        owner, initial_owner ? 1 : 0, mutant);
}

static NTSTATUS release(uint8_t op, HANDLE handle, uint32_t argument, LONG *previous)
{
    uint64_t reply = handle_request(op, handle, argument);
    NTSTATUS status = reply_status(reply);
    if (previous && NT_SUCCESS(status))
        *previous = (LONG)reply_output(reply);
    return status;
}

NTSTATUS NTAPI NtReleaseMutant(HANDLE mutant, LONG *previous)
{
    if (is_fast_handle(mutant)) {
        FastSyncSlot *s = fast_lookup(mutant);
        if (!s)
            return STATUS_INVALID_HANDLE;
        if (s->kind != FastMutant)
            return STATUS_OBJECT_TYPE_MISMATCH;
        uint64_t tid = current_tid();
        if (__atomic_load_n(&s->owner_tid, __ATOMIC_ACQUIRE) != tid || s->recursion <= 0)
            return STATUS_MUTANT_NOT_OWNED;
        LONG prev = (LONG)(1 - s->recursion);
        s->recursion -= 1;
        if (s->recursion == 0) {
            __atomic_store_n(&s->owner_tid, 0ULL, __ATOMIC_RELEASE);
            uint32_t old_state = __atomic_exchange_n(&s->state, 0U, __ATOMIC_RELEASE);
            if (old_state == 2U || __atomic_load_n(&s->waiters, __ATOMIC_ACQUIRE) != 0U) {
                (void)NtFutexCall(RBT_FUTEX_WAKE, &s->state, 1U, 0ULL);
            }
        }
        if (previous)
            *previous = prev;
        return STATUS_SUCCESS;
    }
    return release(ReleaseMutant, mutant, 0, previous);
}

NTSTATUS NTAPI NtCreateSemaphore(HANDLE *semaphore, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes,
    LONG initial, LONG limit)
{
    if (!semaphore || !anonymous_attributes(attributes) || initial < 0 || limit <= 0 || initial > limit)
        return STATUS_INVALID_PARAMETER;
    if (access & ~(SYNCHRONIZE | SEMAPHORE_MODIFY_STATE))
        return STATUS_ACCESS_DENIED;
    return fast_alloc(FastSemaphore, access, (uint32_t)initial, (uint32_t)limit, 0ULL, 0, semaphore);
}

NTSTATUS NTAPI NtReleaseSemaphore(HANDLE semaphore, LONG count, LONG *previous)
{
    if (count <= 0)
        return STATUS_INVALID_PARAMETER;
    if (is_fast_handle(semaphore)) {
        FastSyncSlot *s = fast_lookup(semaphore);
        if (!s)
            return STATUS_INVALID_HANDLE;
        if (s->kind != FastSemaphore)
            return STATUS_OBJECT_TYPE_MISMATCH;
        if (!(s->rights & SEMAPHORE_MODIFY_STATE))
            return STATUS_ACCESS_DENIED;
        uint32_t cur = __atomic_load_n(&s->state, __ATOMIC_ACQUIRE);
        for (;;) {
            if ((uint64_t)cur + (uint64_t)(uint32_t)count > (uint64_t)s->limit)
                return STATUS_SEMAPHORE_LIMIT_EXCEEDED;
            if (__atomic_compare_exchange_n(&s->state, &cur, cur + (uint32_t)count, 1,
                    __ATOMIC_RELEASE, __ATOMIC_RELAXED))
                break;
        }
        if (previous)
            *previous = (LONG)cur;
        if (__atomic_load_n(&s->waiters, __ATOMIC_ACQUIRE) != 0U) {
            (void)NtFutexCall(RBT_FUTEX_WAKE, &s->state, (uint32_t)count, 0ULL);
        }
        return STATUS_SUCCESS;
    }
    return release(ReleaseSemaphore, semaphore, (uint32_t)count, previous);
}

NTSTATUS NTAPI NtWaitForSingleObject(HANDLE handle, BOOLEAN alertable, LARGE_INTEGER *timeout)
{
    if (alertable || (timeout && timeout->QuadPart != 0))
        return STATUS_INVALID_PARAMETER;
    if (is_fast_handle(handle)) {
        FastSyncSlot *s = fast_lookup(handle);
        if (!s)
            return STATUS_INVALID_HANDLE;
        return fast_wait_single(s, timeout != NULL, 0ULL);
    }
    return handle_operation(timeout ? PollEvent : WaitEvent, handle);
}

NTSTATUS NTAPI NtWaitForMultipleObjects(ULONG count, HANDLE handles[], WAIT_TYPE type, BOOLEAN alertable,
    LARGE_INTEGER *timeout)
{
    uint32_t milliseconds;
    if (!count || count > WaitLimit)
        return STATUS_INVALID_PARAMETER_1;
    if (!handles || (type != WaitAll && type != WaitAny) || alertable ||
        !relative_milliseconds(timeout, &milliseconds))
        return STATUS_INVALID_PARAMETER;

    /* Check if all handles are userspace fast-path objects. */
    int all_fast = 1;
    for (ULONG i = 0; i < count; ++i) {
        if (!is_fast_handle(handles[i])) {
            all_fast = 0;
            break;
        }
    }

    if (all_fast) {
        FastSyncSlot *slots[WaitLimit];
        for (ULONG i = 0; i < count; ++i) {
            slots[i] = fast_lookup(handles[i]);
            if (!slots[i])
                return STATUS_INVALID_HANDLE;
            if (!(slots[i]->rights & SYNCHRONIZE))
                return STATUS_ACCESS_DENIED;
            if (type == WaitAll) {
                for (ULONG j = 0; j < i; ++j) {
                    if (slots[j] == slots[i])
                        return STATUS_INVALID_PARAMETER_MIX;
                }
            }
        }
        uint64_t tid = current_tid();
        uint64_t start_ns = 0;
        uint64_t deadline_ns = (uint64_t)milliseconds * UINT64_C(1000000);
        if (milliseconds > 0U)
            (void)clock_read_fast(&start_ns, NULL);

        for (;;) {
            if (type == WaitAny) {
                for (ULONG i = 0; i < count; ++i) {
                    if (fast_try_acquire_now(slots[i], tid))
                        return (NTSTATUS)i;
                }
            } else {
                ULONG acquired = 0;
                for (ULONG i = 0; i < count; ++i) {
                    if (fast_try_acquire_now(slots[i], tid)) {
                        acquired += 1;
                    } else {
                        for (ULONG j = acquired; j > 0; --j)
                            fast_undo_acquire(slots[j - 1], tid);
                        acquired = 0;
                        break;
                    }
                }
                if (acquired == count)
                    return STATUS_SUCCESS;
            }

            if (milliseconds == 0U)
                return STATUS_TIMEOUT;

            uint64_t now_ns = 0;
            if (clock_read_fast(&now_ns, NULL) && now_ns >= start_ns) {
                uint64_t elapsed = now_ns - start_ns;
                if (elapsed >= deadline_ns)
                    return STATUS_TIMEOUT;
                uint64_t rem = deadline_ns - elapsed;
                uint32_t expected = __atomic_load_n(&slots[0]->state, __ATOMIC_RELAXED);
                (void)NtFutexCall(RBT_FUTEX_WAIT, &slots[0]->state, expected, rem);
            } else {
                LARGE_INTEGER delay = { .QuadPart = -(long long)milliseconds * TicksPerMillisecond };
                (void)NtDelayExecution(0, &delay);
                return STATUS_TIMEOUT;
            }
        }
    }

    volatile uint32_t *targets = (volatile uint32_t *)(Exchange + 1);
    for (ULONG i = 0; i < count; ++i) {
        uintptr_t token = (uintptr_t)handles[i];
        if (token > UINT32_MAX)
            return STATUS_INVALID_HANDLE;
        targets[i] = (uint32_t)token;
    }
    return reply_status(record(WaitMultiple, (uint8_t)type, count, milliseconds, 0,
        count * sizeof(*targets)));
}

NTSTATUS NTAPI NtDelayExecution(BOOLEAN alertable, LARGE_INTEGER *interval)
{
    uint32_t milliseconds;
    if (alertable || !relative_milliseconds(interval, &milliseconds))
        return STATUS_INVALID_PARAMETER;
    return reply_status(record(DelayExecution, 0, 0, milliseconds, 0, 0));
}

NTSTATUS NTAPI NtCreateSection(HANDLE *section, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes,
                              LARGE_INTEGER *maximum, ULONG protection, ULONG allocation, HANDLE file)
{
    if (!section || access != SectionRights || !maximum || maximum->QuadPart != SectionSize ||
        protection != PAGE_READWRITE || allocation != SEC_COMMIT || file ||
        !anonymous_attributes(attributes))
        return STATUS_INVALID_PARAMETER;
    return return_handle(record(ReferenceSection, 0, 0, access, 0, 0), section);
}

NTSTATUS NTAPI NtMapViewOfSection(HANDLE section, HANDLE process, void **base, ULONG_PTR zero_bits,
    SIZE_T commit, LARGE_INTEGER *offset, SIZE_T *size, SECTION_INHERIT inherit, ULONG allocation,
    ULONG protection)
{
    if (process != NtCurrentProcess() || (uintptr_t)section > UINT32_MAX)
        return STATUS_INVALID_HANDLE;
    if (!base || *base || !size || (*size && *size != SectionSize) || zero_bits || commit ||
        (offset && offset->QuadPart != 0) || (inherit != ViewShare && inherit != ViewUnmap) ||
        allocation || protection != PAGE_READWRITE)
        return STATUS_INVALID_PARAMETER;

    uintptr_t mapped = NtMapCall((uint32_t)(uintptr_t)section, SectionRights);
    if (!mapped)
        return STATUS_UNSUCCESSFUL;
    *base = (void *)mapped;
    *size = SectionSize;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI NtUnmapViewOfSection(HANDLE process, void *base)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    return NtUnmapCall(base);
}

NTSTATUS NTAPI NtClose(HANDLE handle)
{
    if (is_fast_handle(handle)) {
        fast_table_lock();
        FastSyncSlot *s = fast_lookup(handle);
        if (!s) {
            fast_table_unlock();
            return STATUS_INVALID_HANDLE;
        }
        __atomic_store_n(&s->token, 0U, __ATOMIC_RELEASE);
        s->kind = FastFree;
        s->rights = 0U;
        s->owner_tid = 0ULL;
        s->recursion = 0;
        fast_table_unlock();
        return STATUS_SUCCESS;
    }
    return handle_operation(Close, handle);
}

static SIZE_T page_span(SIZE_T bytes, SIZE_T offset)
{
    if (!bytes || bytes > SIZE_MAX - offset - PageMask)
        return 0;
    return (bytes + offset + PageMask) & ~PageMask;
}

NTSTATUS NTAPI NtAllocateVirtualMemory(HANDLE process, void **base, ULONG_PTR zero_bits,
    SIZE_T *size, ULONG allocation, ULONG protection)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (!base || !size || *base || zero_bits || allocation != (MEM_RESERVE | MEM_COMMIT) ||
        protection != PAGE_READWRITE)
        return STATUS_INVALID_PARAMETER;

    SIZE_T bytes = page_span(*size, 0);
    if (!bytes)
        return STATUS_INVALID_PARAMETER;

    uint64_t reply = NtVmCall(VmAllocate, 0, bytes, protection);
    NTSTATUS status = (NTSTATUS)(uint32_t)reply;
    if (NT_SUCCESS(status)) {
        uintptr_t page = (reply >> 32) - 1;
        *base = (void *)(PrivateBase + page * PageSize);
        *size = bytes;
    }
    return status;
}

NTSTATUS NTAPI NtFreeVirtualMemory(HANDLE process, void **base, SIZE_T *size, ULONG free_type)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (!base || !size || !*base || *size || free_type != MEM_RELEASE)
        return STATUS_INVALID_PARAMETER;

    // The wire protocol releases a whole allocation without reporting its size.
    return (NTSTATUS)(uint32_t)NtVmCall(VmRelease, (uintptr_t)*base, 0, 0);
}

NTSTATUS NTAPI NtProtectVirtualMemory(HANDLE process, void **base, SIZE_T *size,
    ULONG protection, ULONG *old_protection)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (!base || !size || !old_protection || !*base ||
        (protection != PAGE_READONLY && protection != PAGE_READWRITE))
        return STATUS_INVALID_PARAMETER;

    uintptr_t address = (uintptr_t)*base;
    SIZE_T bytes = page_span(*size, address & PageMask);
    if (!bytes)
        return STATUS_INVALID_PARAMETER;

    address &= ~PageMask;
    uint64_t reply = NtVmCall(VmProtect, address, bytes, protection);
    NTSTATUS status = (NTSTATUS)(uint32_t)reply;
    if (NT_SUCCESS(status)) {
        *base = (void *)address;
        *size = bytes;
        *old_protection = (ULONG)(reply >> 32);
    }
    return status;
}

NTSTATUS NTAPI NtQueryInformationProcess(HANDLE process, PROCESSINFOCLASS info_class,
    void *information, ULONG length, ULONG *return_length)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (info_class != ProcessBasicInformation)
        return STATUS_INVALID_INFO_CLASS;
    if (return_length)
        *return_length = sizeof(PROCESS_BASIC_INFORMATION);
    if (length < sizeof(PROCESS_BASIC_INFORMATION))
        return STATUS_INFO_LENGTH_MISMATCH;
    if (!information)
        return STATUS_INVALID_PARAMETER;

    PROCESS_BASIC_INFORMATION *basic = information;
    void *peb;
    ULONG_PTR pid;
    __asm__("movq %%gs:0x60, %0\n\tmovq %%gs:0x40, %1" : "=r"(peb), "=r"(pid));
    basic->ExitStatus = STATUS_PENDING;
    basic->PebBaseAddress = peb;
    basic->UniqueProcessId = pid;
    // These values are not present in the native environment.
    basic->AffinityMask = 0;
    basic->BasePriority = 0;
    basic->InheritedFromUniqueProcessId = 0;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI NtTerminateProcess(HANDLE process, NTSTATUS status)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    return NtExitCall((uint32_t)status);
}
