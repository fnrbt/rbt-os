/* asyncproof.exe: an ordinary external Win64 program for the desktop split.
 * It compares NTDLL's NtQuerySystemTime, which may use the ring, with the same
 * service through a syscall instruction, computes without any service between
 * two debug lines, and sleeps. NT's time must advance across both. Last, it
 * trades turns with a second thread while both only compute, so each must be
 * preempted: "ASYNC-PROOF: ok preempt". Each kind of failure has its own exit
 * code and prints one "ASYNC-PROOF: FAIL" line. Success prints
 * "ASYNC-PROOF: PASS" and exits with 0. All of it must hold with RBT_NT_ASYNC
 * and without.
 *
 * With ASYNC_CANCEL this is asynccancel.exe instead. After some valid requests
 * it breaks the protocol of its own ring and computes without any service. The
 * executive must end it meanwhile, so it cannot report success. That takes
 * "ASYNC-CANCEL: BEGIN", then the executive's "Desktop client ... ended: ring
 * protocol, status=c0000037", and no "ASYNC-CANCEL: FAIL" at all: after a FAIL,
 * the executive may still notice the ring. */
#include "async_services.h" /* SERVICE_QUERY_SYSTEM_TIME, from the pinned sysfuncs.h. */

typedef int NTSTATUS;
typedef unsigned int ULONG;
typedef unsigned long long ULONG64;
typedef long long LONG64;

_Static_assert(sizeof(void *) == 8 && sizeof(ULONG64) == 8, "Win64 ABI");

#define STATUS_SUCCESS          ((NTSTATUS)0)
#define STATUS_ACCESS_VIOLATION ((NTSTATUS)0xc0000005)

/* The executive's entry page: valid in its root, never in a client's. */
#define EXECUTIVE_PAGE ((LONG64 *)0x8000001000ULL)

#define CALLS 256u /* The ring has 16 slots, so this wraps it 16 times. */
#define GUARD 0x5aa5c33c0ff01ee1ULL
#define SLEEP_MS 15u

/* Each step needs the previous one: a multiply and an add, about 4 cycles. So
 * this is about 160M cycles, 50 ms at 3.2 GHz. The work is fixed, not the time:
 * losing the CPU cannot shorten it, and every run has the same checksum. */
#define CHUNKS     10000u
#define CHUNK      4096u
#define STEPS      ((ULONG64)CHUNKS * CHUNK)
#define MULTIPLIER 6364136223846793005ULL
#define INCREMENT  1442695040888963407ULL

#ifdef ASYNC_CANCEL
#define PROOF "ASYNC-CANCEL"
#else
#define PROOF "ASYNC-PROOF"
#endif

/* Exit codes. */
enum {
    BAD_RELOCATION = 1,
    BAD_TEB,
    RING_STATUS = 10, RING_GUARD, RING_INVALID, RING_BACKWARD,
    DIRECT_STATUS = 20, DIRECT_GUARD, DIRECT_INVALID, DIRECT_BACKWARD,
    RING_NOT_DENIED = 30, DIRECT_NOT_DENIED, RING_CODE_NOT_DENIED, DIRECT_CODE_NOT_DENIED, CODE_CHANGED,
    COMPUTE_TEB = 40, COMPUTE_CLOCK, COMPUTE_CHECKSUM, COMPUTE_TIME,
    SLEEP_TIME = 50,
    RING_UNUSED = 60, RING_BUSY, NOT_CANCELLED,
    PREEMPT_CREATE = 70, PREEMPT_READY, PREEMPT_LIMIT, PREEMPT_JOIN, PREEMPT_CLOSE,
    PREEMPT_TEB, PREEMPT_CHECKSUM, PREEMPT_CLOCK, PREEMPT_TIME,
    PEER_TEB = 80, PEER_START, PEER_QUERY, PEER_TIME, PEER_ORDER, PEER_LIMIT, PEER_CHECKSUM,
};

typedef NTSTATUS QUERY(LONG64 *);
__declspec(dllimport) QUERY NtQuerySystemTime;
__declspec(dllimport) ULONG __cdecl DbgPrint(const char *, ...);
__declspec(dllimport) __attribute__((noreturn)) void ExitProcess(ULONG);
__declspec(dllimport) void Sleep(ULONG);

/* The stock veneer's ABI. The caller's Win64 frame is the service frame. */
QUERY DirectQuerySystemTime;
#define TEXT_(value) #value
#define TEXT(value) TEXT_(value)
__asm__(
    ".text\n"
    ".p2align 4\n"
    ".globl DirectQuerySystemTime\n"
    "DirectQuerySystemTime:\n"
    "    mov %rcx, %r10\n"
    "    mov $" TEXT(SERVICE_QUERY_SYSTEM_TIME) ", %eax\n"
    "    syscall\n"
    "    ret\n");

static volatile ULONG64 seed = 0x0123456789abcdefULL;
static LONG64 latest; /* The latest time from either path. */

static __attribute__((noreturn, noinline)) void fail(ULONG code, const char *what, ULONG64 value)
{
    DbgPrint(PROOF ": FAIL code=%lu %s value=%p\n", code, what, (void *)value);
    ExitProcess(code);
}

static inline ULONG64 teb_word(ULONG offset)
{
    ULONG64 value;
    __asm__ volatile("movq %%gs:(%1), %0" : "=r"(value) : "r"((ULONG64)offset));
    return value;
}

static inline ULONG64 cycles(void)
{
    ULONG low, high;
    __asm__ volatile("lfence\n\trdtsc\n\tlfence" : "=a"(low), "=d"(high) : : "memory");
    return (ULONG64)high << 32 | low;
}

/* User-mode GS must be this thread's TEB: NT_TIB.Self and the stack bounds. */
static void check_teb(void)
{
    ULONG64 teb = teb_word(0x30), here = (ULONG64)__builtin_frame_address(0);
    if (!teb || *(volatile ULONG64 *)(teb + 0x30) != teb) fail(BAD_TEB, "GS is not the TEB", teb);
    if (here >= teb_word(0x08) || here < teb_word(0x10)) fail(BAD_TEB, "stack is outside the TEB's bounds", here);
}

/* One valid request. codes is RING_STATUS or DIRECT_STATUS. */
static void query(QUERY *service, ULONG codes, const char *path)
{
    volatile struct {
        ULONG64 before;
        LONG64 time;
        ULONG64 after;
    } out = {GUARD, -1, GUARD};
    NTSTATUS status = service((LONG64 *)&out.time);
    if (status != STATUS_SUCCESS) fail(codes, path, (ULONG)status);
    if (out.before != GUARD || out.after != GUARD) fail(codes + 1, path, out.before ^ out.after);
    /* Zero is a valid time, and equal times are expected: NT's clock is coarse. */
    if (out.time < 0) fail(codes + 2, path, (ULONG64)out.time);
    if (out.time < latest) fail(codes + 3, path, (ULONG64)out.time);
    latest = out.time;
}

static void ring_query(void) { query(NtQuerySystemTime, RING_STATUS, "ntdll time"); }
static void direct_query(void) { query(DirectQuerySystemTime, DIRECT_STATUS, "direct time"); }

#ifndef ASYNC_CANCEL
static void run_sequential(void)
{
    LONG64 start;
    ring_query();
    start = latest;
    for (ULONG i = 1; i < CALLS; ++i) ring_query();
    DbgPrint("ASYNC-PROOF: ok ntdll calls=%lu first=%I64d last=%I64d\n", CALLS, start, latest);
    direct_query();
    start = latest;
    for (ULONG i = 1; i < CALLS; ++i) direct_query();
    DbgPrint("ASYNC-PROOF: ok direct calls=%lu first=%I64d last=%I64d\n", CALLS, start, latest);
    /* Each path must also see the other's time. */
    for (ULONG i = 0; i < CALLS; ++i) {
        ring_query();
        direct_query();
    }
    DbgPrint("ASYNC-PROOF: ok alternating pairs=%lu last=%I64d\n", CALLS, latest);
}

static void run_denied(void)
{
    NTSTATUS ring = NtQuerySystemTime(EXECUTIVE_PAGE);
    if (ring != STATUS_ACCESS_VIOLATION) fail(RING_NOT_DENIED, "ntdll supervisor output", (ULONG)ring);
    NTSTATUS direct = DirectQuerySystemTime(EXECUTIVE_PAGE);
    if (direct != STATUS_ACCESS_VIOLATION) fail(DIRECT_NOT_DENIED, "direct supervisor output", (ULONG)direct);
    DbgPrint("ASYNC-PROOF: ok denied supervisor ntdll=%08lx direct=%08lx\n", (ULONG)ring, (ULONG)direct);

    /* This program's own code: mapped and aligned, but read-only. The veneer
     * cannot reject it by address, so an asynchronous one faults on its store. */
    LONG64 *code = (LONG64 *)DirectQuerySystemTime;
    LONG64 bytes = *(volatile LONG64 *)code;
    ring = NtQuerySystemTime(code);
    if (ring != STATUS_ACCESS_VIOLATION) fail(RING_CODE_NOT_DENIED, "ntdll read-only output", (ULONG)ring);
    if (*(volatile LONG64 *)code != bytes) fail(CODE_CHANGED, "ntdll wrote to code", (ULONG64)code);
    direct = DirectQuerySystemTime(code);
    if (direct != STATUS_ACCESS_VIOLATION) fail(DIRECT_CODE_NOT_DENIED, "direct read-only output", (ULONG)direct);
    if (*(volatile LONG64 *)code != bytes) fail(CODE_CHANGED, "direct wrote to code", (ULONG64)code);

    /* A refusal must not break either path. */
    ring_query();
    direct_query();
    DbgPrint("ASYNC-PROOF: ok denied read-only ntdll=%08lx direct=%08lx\n", (ULONG)ring, (ULONG)direct);
}

/* The state after a number of steps, in logarithmic time. */
static ULONG64 skip(ULONG64 state, ULONG64 steps)
{
    ULONG64 multiplier = MULTIPLIER, increment = INCREMENT;
    for (; steps; steps >>= 1) {
        if (steps & 1) state = state * multiplier + increment;
        increment *= multiplier + 1;
        multiplier *= multiplier;
    }
    return state;
}

static void run_compute(void)
{
    ULONG64 first = seed, state = first, teb = teb_word(0x30), moved = 0;
    ring_query();
    LONG64 before = latest;

    DbgPrint("ASYNC-PROOF: BEGIN compute steps=%I64u seed=%p\n", STEPS, (void *)first);
    /* No call and no service until END. */
    ULONG64 start = cycles();
    for (ULONG chunk = 0; chunk < CHUNKS; ++chunk) {
        for (ULONG i = 0; i < CHUNK; ++i) {
            state = state * MULTIPLIER + INCREMENT;
            __asm__("" : "+r"(state)); /* Keep every step. */
        }
        moved |= teb_word(0x30) ^ teb; /* An interrupt must preserve GS. */
    }
    ULONG64 elapsed = cycles() - start;
    DbgPrint("ASYNC-PROOF: END compute checksum=%p cycles=%I64u\n", (void *)state, elapsed);

    if (moved) fail(COMPUTE_TEB, "GS changed while computing", moved);
    /* A step takes about 4 core cycles. This allows for a slower TSC, but not
     * for one which is stopped or went backward. */
    if (elapsed < STEPS || elapsed >> 63) fail(COMPUTE_CLOCK, "implausible cycle count", elapsed);
    ULONG64 expected = skip(first, STEPS);
    if (state != expected || state == skip(first, STEPS - 1))
        fail(COMPUTE_CHECKSUM, "checksum", state ^ expected);

    /* The work spans several clock ticks, which the executive must account for
     * although this thread requested nothing while computing. */
    ring_query();
    if (latest <= before) fail(COMPUTE_TIME, "NT time did not advance while computing", (ULONG64)latest);
    LONG64 after = latest;
    direct_query();
    DbgPrint("ASYNC-PROOF: ok compute, NT time advanced %I64d x 100 ns\n", after - before);
}

/* A timeout may not expire without NT time passing. How much passes is only
 * reported: ticks are coarse, and the thread may run late. */
static void run_sleep(void)
{
    ring_query();
    LONG64 before = latest;
    ULONG64 start = cycles();
    Sleep(SLEEP_MS);
    ULONG64 elapsed = cycles() - start;
    ring_query();
    if (latest <= before) fail(SLEEP_TIME, "NT time did not advance during Sleep", (ULONG64)latest);
    LONG64 after = latest;
    direct_query();
    DbgPrint("ASYNC-PROOF: ok sleep ms=%lu, NT time advanced %I64d x 100 ns, cycles=%I64u\n",
             SLEEP_MS, after - before, elapsed);
}

/* Preemption. NT has one processor here, so while one thread computes, the other
 * runs only if NT takes the CPU away. This thread's side of the exchange has no
 * call from its first turn to the last. The peer first sees that turn, sleeps on
 * NT's clock and answers; after that it requests no service either. Each then
 * waits for the other by computing, so both must be preempted repeatedly. */
__declspec(dllimport) void *CreateThread(void *, ULONG64, ULONG (*)(void *), void *, ULONG, ULONG *);
__declspec(dllimport) ULONG WaitForSingleObject(void *, ULONG);
__declspec(dllimport) int CloseHandle(void *);

/* The turn only counts up. This thread makes the odd ones, the peer the even. */
#define TURN_BUSY 1u  /* This thread has begun to compute. */
#define TURN_WOKE 2u  /* The peer saw that, and has slept since. */
#define TURN_LAST 10u /* Four more turns each. */

/* Limits count work or sleeps, never cycles or time. A thread uses up its chunks
 * only while it runs: about 5 s of its own CPU at 3.2 GHz, for a fraction of a
 * second's need. */
#define PREEMPT_CHUNKS 1000000u
#define POLLS          10000u /* Of at least 1 ms each. */
#define JOIN_MS        60000u

static struct {
    ULONG ready, turn, stop; /* Atomic. */
    ULONG code;              /* Atomic: the peer's failure, after what and value. */
    const char *what;
    ULONG64 value;
    ULONG64 teb;             /* This thread's, for the peer to compare. */
    LONG64 before, after;    /* NT time around the peer's sleep. */
    ULONG64 chunks;          /* The peer's work. */
} peer;

static inline ULONG get(ULONG *flag) { return __atomic_load_n(flag, __ATOMIC_ACQUIRE); }
static inline void set(ULONG *flag, ULONG value) { __atomic_store_n(flag, value, __ATOMIC_RELEASE); }

static inline __attribute__((always_inline)) ULONG64 compute_chunk(ULONG64 state)
{
    for (ULONG i = 0; i < CHUNK; ++i) {
        state = state * MULTIPLIER + INCREMENT;
        __asm__("" : "+r"(state)); /* Keep every step. */
    }
    return state;
}

/* The peer only records a failure. The other thread reports it after the join. */
static ULONG peer_fail(ULONG code, const char *what, ULONG64 value)
{
    peer.what = what;
    peer.value = value;
    set(&peer.code, code);
    return code;
}

static ULONG peer_main(void *argument)
{
    ULONG64 teb = teb_word(0x30), here = (ULONG64)__builtin_frame_address(0);
    ULONG64 first = ~seed, state = first, chunks = 0, moved = 0;
    LONG64 before = -1, after = -1;
    (void)argument;
    if (!teb || teb == peer.teb || *(volatile ULONG64 *)(teb + 0x30) != teb ||
        here >= teb_word(0x08) || here < teb_word(0x10))
        return peer_fail(PEER_TEB, "peer's TEB", teb);

    set(&peer.ready, 1);
    for (ULONG i = 0; get(&peer.turn) != TURN_BUSY; ++i) {
        if (get(&peer.stop)) return 0;
        if (i == POLLS) return peer_fail(PEER_START, "peer saw no computing", i);
        Sleep(1);
    }

    /* The other thread is computing now, and stays at it until the last turn. So
     * this timeout can only expire if NT's clock runs meanwhile. */
    NTSTATUS status = NtQuerySystemTime(&before);
    if (status != STATUS_SUCCESS) return peer_fail(PEER_QUERY, "peer's time", (ULONG)status);
    Sleep(1);
    status = NtQuerySystemTime(&after);
    if (status != STATUS_SUCCESS) return peer_fail(PEER_QUERY, "peer's time", (ULONG)status);
    if (before < 0 || after <= before) return peer_fail(PEER_TIME, "NT time did not advance in peer", (ULONG64)after);
    peer.before = before;
    peer.after = after;
    if (get(&peer.stop)) return 0;
    if (get(&peer.turn) != TURN_BUSY) return peer_fail(PEER_ORDER, "turn changed during sleep", get(&peer.turn));
    set(&peer.turn, TURN_WOKE);

    /* No service until the last turn, unless this fails. */
    for (ULONG turn = TURN_WOKE + 1; turn < TURN_LAST; turn += 2) {
        do {
            if (get(&peer.stop)) return 0;
            if (chunks == PREEMPT_CHUNKS) return peer_fail(PEER_LIMIT, "peer was not preempted, turn", get(&peer.turn));
            state = compute_chunk(state);
            ++chunks;
            moved |= teb_word(0x30) ^ teb;
        } while (get(&peer.turn) != turn);
        if (turn == TURN_LAST - 1) {
            /* Before the last turn, which publishes the result. */
            if (moved) return peer_fail(PEER_TEB, "GS changed in peer", moved);
            if (state != skip(first, chunks * CHUNK))
                return peer_fail(PEER_CHECKSUM, "peer's checksum", state);
            peer.chunks = chunks;
        }
        set(&peer.turn, turn + 1);
    }
    return 0;
}

static void run_preempt(void)
{
    ULONG64 first = seed, state = first, teb = teb_word(0x30), chunks = 0, moved = 0;
    ULONG turn = 0, code;

    peer.teb = teb;
    set(&peer.turn, 0); /* The first write may fault, so not during the exchange. */
    void *thread = CreateThread(0, 0, peer_main, 0, 0, 0);
    if (!thread) fail(PREEMPT_CREATE, "CreateThread, last error", (ULONG)teb_word(0x68));
    for (ULONG i = 0; !get(&peer.ready) && !get(&peer.code); ++i) {
        if (i == POLLS) fail(PREEMPT_READY, "peer did not start", i);
        Sleep(1);
    }

    ring_query();
    LONG64 before = latest;
    DbgPrint("ASYNC-PROOF: BEGIN preempt turns=%lu seed=%p\n", TURN_LAST, (void *)first);
    /* No call and no service until END. The peer cannot answer before this turn. */
    ULONG64 start = cycles();
    set(&peer.turn, TURN_BUSY);
    while (chunks < PREEMPT_CHUNKS) {
        state = compute_chunk(state);
        ++chunks;
        moved |= teb_word(0x30) ^ teb;
        turn = get(&peer.turn);
        if (turn == TURN_LAST || get(&peer.code)) break;
        if (!(turn & 1)) set(&peer.turn, turn + 1);
    }
    ULONG64 elapsed = cycles() - start;
    set(&peer.stop, 1);
    DbgPrint("ASYNC-PROOF: END preempt turn=%lu checksum=%p cycles=%I64u\n", turn, (void *)state, elapsed);

    ring_query();
    LONG64 after = latest;
    ULONG wait = WaitForSingleObject(thread, JOIN_MS);
    if (wait) fail(PREEMPT_JOIN, "peer did not exit, wait", wait);
    if (!CloseHandle(thread)) fail(PREEMPT_CLOSE, "CloseHandle, last error", (ULONG)teb_word(0x68));

    code = get(&peer.code);
    if (code) fail(code, peer.what, peer.value);
    /* The turn as the loop last saw it: a later answer does not count. */
    if (turn != TURN_LAST) fail(PREEMPT_LIMIT, "not preempted while computing, turn", turn);
    if (moved) fail(PREEMPT_TEB, "GS changed during preemption", moved);
    if (state != skip(first, chunks * CHUNK)) fail(PREEMPT_CHECKSUM, "checksum after preemption", state);
    /* The span is only reported, but the counter must have gone forward. */
    if (!elapsed || elapsed >> 63) fail(PREEMPT_CLOCK, "implausible cycle count", elapsed);
    /* The peer's sleep lies within the exchange, so its time must too. */
    if (after <= before || peer.before < before || peer.after > after)
        fail(PREEMPT_TIME, "NT time did not span the peer's sleep", (ULONG64)after);
    direct_query();
    DbgPrint("ASYNC-PROOF: ok preempt turns=%lu, NT time advanced %I64d x 100 ns, peer slept %I64d x 100 ns, "
             "cycles=%I64u chunks=%I64u+%I64u\n",
             turn, after - before, peer.after - peer.before, elapsed, chunks, peer.chunks);
}

#define STAGES(X) \
    X(0, run_sequential) X(1, run_denied) X(2, run_compute) X(3, run_sleep) X(4, run_preempt)

#else /* ASYNC_CANCEL */

/* This process's own ring, as in probe_fast.S. The loader's NTDLL uses it too. */
#define RING_WORD(offset) (*(volatile ULONG *)(0x800c000000ULL + (offset)))
#define RING_HEAD      0x0    /* Own control page. */
#define RING_TAIL      0x40
#define RING_OWNER     0x100  /* Bit 0: a thread owns the ring. */
#define RING_PEER_HEAD 0x1000 /* The executive's control page, read-only. */
#define RING_PEER_TAIL 0x1040
#define RING_CLOSED    0x2000
#define RING_TX        0x3000 /* 16 slots of one page. */

#define VALID_CALLS   32u
#define CANCEL_CHUNKS (20 * CHUNKS) /* About one second at 3.2 GHz. */

static void run_valid(void)
{
    ULONG head = RING_WORD(RING_HEAD);
    for (ULONG i = 0; i < VALID_CALLS; ++i) ring_query();
    /* Otherwise the calls went direct, and what follows would prove nothing. */
    ULONG used = RING_WORD(RING_HEAD) - head;
    if (used != VALID_CALLS) fail(RING_UNUSED, "ring requests", used);
    direct_query();
    DbgPrint("ASYNC-CANCEL: ok valid ring requests=%lu last=%I64d\n", used, latest);
}

static void run_idle(void)
{
    Sleep(SLEEP_MS);
    ring_query();
    direct_query();
    DbgPrint("ASYNC-CANCEL: ok valid after sleep last=%I64d\n", latest);
}

/* The only fault in the request must be the one that run_cancel puts there. */
static void run_quiescent(void)
{
    ULONG head = RING_WORD(RING_HEAD), tail = RING_WORD(RING_TAIL);
    if (RING_WORD(RING_CLOSED)) fail(RING_BUSY, "ring is closed", RING_WORD(RING_CLOSED));
    if (RING_WORD(RING_OWNER)) fail(RING_BUSY, "ring is owned", RING_WORD(RING_OWNER));
    if (RING_WORD(RING_PEER_TAIL) != head) fail(RING_BUSY, "request is pending", head);
    if (RING_WORD(RING_PEER_HEAD) != tail) fail(RING_BUSY, "reply is unread", tail);
    DbgPrint("ASYNC-CANCEL: ok quiescent head=%lu tail=%lu\n", head, tail);
}

static void run_cancel(void)
{
    ULONG64 state = seed;
    DbgPrint("ASYNC-CANCEL: BEGIN malformed length, then compute steps=%I64u\n",
             (ULONG64)CANCEL_CHUNKS * CHUNK);
    if (__atomic_fetch_or(&RING_WORD(RING_OWNER), 1, __ATOMIC_SEQ_CST) & 1)
        fail(RING_BUSY, "ring is owned", 1);

    /* The time request takes no arguments, so its length must be zero. */
    ULONG head = RING_WORD(RING_HEAD), slot = RING_TX + head % 16 * 0x1000;
    RING_WORD(slot) = SERVICE_QUERY_SYSTEM_TIME;
    RING_WORD(slot + 4) = 8;
    RING_WORD(slot + 8) = 0;
    RING_WORD(slot + 12) = 0;
    __atomic_store_n(&RING_WORD(RING_HEAD), head + 1, __ATOMIC_RELEASE);

    /* No call and no service: only the executive can end this early. */
    ULONG64 start = cycles();
    for (ULONG chunk = 0; chunk < CANCEL_CHUNKS; ++chunk) {
        for (ULONG i = 0; i < CHUNK; ++i) {
            state = state * MULTIPLIER + INCREMENT;
            __asm__("" : "+r"(state)); /* Keep every step. */
        }
    }
    fail(NOT_CANCELLED, "still running after a malformed request, cycles", cycles() - start);
}

#define STAGES(X) X(0, run_valid) X(1, run_idle) X(2, run_quiescent) X(3, run_cancel)
#endif

/* Absolute pointers, so the image needs real DIR64 relocations. Volatile: they
 * must be read from the image, not folded into the code. */
#define STAGE_POINTER(index, stage) stage,
static void (*const volatile stages[])(void) = {STAGES(STAGE_POINTER)};

/* The right-hand side is RIP-relative. */
#define CHECK_STAGE(index, stage) \
    if (stages[index] != stage) fail(BAD_RELOCATION, "relocated table", (ULONG64)stages[index]);

__attribute__((noreturn)) void AsyncProofEntry(void)
{
    STAGES(CHECK_STAGE)
    check_teb();
    DbgPrint(PROOF ": start entry=%p teb=%p service=%lu\n", (void *)AsyncProofEntry,
             (void *)teb_word(0x30), (ULONG)SERVICE_QUERY_SYSTEM_TIME);
    for (ULONG i = 0; i < sizeof(stages) / sizeof(*stages); ++i) stages[i]();
#ifdef ASYNC_CANCEL
    fail(NOT_CANCELLED, "the last stage returned", 0);
#else
    check_teb();
    DbgPrint("ASYNC-PROOF: PASS\n");
    ExitProcess(0);
#endif
}
