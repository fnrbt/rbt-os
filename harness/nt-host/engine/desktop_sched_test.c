/* Host regression test of the connected desktop's scheduler. desktop_sched_test.sh
 * extracts it from boot.c into scheduler.inc, and NT's clock interrupt from the pinned
 * ke/time.c into nt_clock.inc. Only what lies around them is imitated: the host's clock
 * and poll, the display and input drivers, and NT's dispatcher. A thread switched to
 * runs on the stack of the one it preempts, until it waits. */
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

typedef void VOID, *PVOID;
typedef uint8_t BOOLEAN, UCHAR, KIRQL;
typedef int8_t SCHAR;
typedef uint16_t USHORT;
typedef int32_t LONG, *PLONG;
typedef uint32_t ULONG, *PULONG;
typedef int64_t LONG64, LONGLONG;
typedef uint64_t ULONG64, ULONGLONG, ULONG_PTR;
typedef PVOID PDEVICE_OBJECT;
typedef union { struct { ULONG LowPart; LONG HighPart; }; LONGLONG QuadPart; } LARGE_INTEGER, *PLARGE_INTEGER;
typedef union { struct { ULONG LowPart, HighPart; }; ULONGLONG QuadPart; } ULARGE_INTEGER;
typedef union { struct { ULONG LowPart; LONG High1Time, High2Time; }; ULONGLONG QuadPart; } KSYSTEM_TIME;
typedef struct { USHORT SegCs; UCHAR PreviousMode; ULONG EFlags; } KTRAP_FRAME, *PKTRAP_FRAME;
typedef struct {
    ULONG UserTime, KernelTime, ContextSwitches;
    SCHAR Quantum, QuantumReset, Priority, BasePriority, PriorityDecrement;
    PKTRAP_FRAME TrapFrame;
} KTHREAD, *PKTHREAD;
typedef struct { ULONG DpcCount, DpcQueueDepth; } KDPC_DATA;
typedef struct {
    PKTHREAD IdleThread, NextThread;
    ULONG ReadySummary;
    BOOLEAN SkipTick, DpcRoutineActive, DpcInterruptRequested, QuantumEnd;
    ULONG InterruptCount, UserTime, KernelTime, InterruptTime, DpcTime, DebugDpcTime;
    ULONG_PTR TimerRequest, TimerHand;
    KDPC_DATA DpcData[2];
    ULONG DpcLastCount, DpcRequestRate, MaximumDpcQueueDepth, AdjustDpcThreshold;
} KPRCB, *PKPRCB;
typedef struct { KSYSTEM_TIME InterruptTime, SystemTime, TickCount; } KUSER_SHARED_DATA;
typedef struct { ULARGE_INTEGER Time; } KTIMER_TABLE_ENTRY;
typedef struct { int Type; BOOLEAN State; } KEVENT, *PKEVENT;
typedef struct { int Pcb; } EPROCESS, *PEPROCESS;
typedef struct { int Unused; } KAPC_STATE;

#define NTAPI
#define FASTCALL
#define IN
#define OUT
#define FORCEINLINE static inline __attribute__((always_inline))
#define TRUE 1
#define FALSE 0
#define MAXULONG 0xffffffffu
#define PASSIVE_LEVEL 0
#define DISPATCH_LEVEL 2
#define CLOCK_LEVEL 13
#define MODE_MASK 1
#define EFLAGS_V86_MASK 0x20000
#define CLOCK_QUANTUM_DECREMENT 3
#define TIMER_TABLE_SIZE 512
#define LOW_REALTIME_PRIORITY 16
#define C_ASSERT(e) _Static_assert(e, #e)
#define UNREFERENCED_PARAMETER(p) (void)(p)
#define min(a, b) ((a) < (b) ? (a) : (b))
#define max(a, b) ((a) > (b) ? (a) : (b))
#define InterlockedExchangeAdd(p, n) __sync_fetch_and_add((p), (n))
#define InterlockedIncrement(p) __sync_add_and_fetch((p), 1)
#define KiUserTrap(trap) (((trap)->SegCs & MODE_MASK) != 0)
#define KiWriteSystemTime(to, value) (*(volatile ULONGLONG *)(to) = (value).QuadPart)
#define SharedUserData (&shared)
enum { NotificationEvent, Executive = 0, KernelMode = 0 };

#define CHECK(condition) \
    do { \
        if (!(condition)) { \
            fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #condition); \
            exit(1); \
        } \
    } while (0)
#define ASSERT CHECK

/* ---- NT's state and dispatcher ---- */

#define QUANTUM 6 /* Two clock interrupts. */

typedef struct {
    KTHREAD Tcb;
    BOOLEAN Ready, Attached;
    BOOLEAN Preempted; /* Ready too, but it can only go on once those above it return. */
    unsigned Runs;
    void (*Run)(void); /* From here until the thread waits again. */
} THREAD;

KUSER_SHARED_DATA shared;
volatile KSYSTEM_TIME KeTickCount;
KTIMER_TABLE_ENTRY KiTimerTableListHead[TIMER_TABLE_SIZE];
ULONG KeMaximumIncrement = 10000;
ULONG KiAdjustDpcThreshold = 20, KiIdealDpcRate = 20, KiMaximumDpcQueueDepth = 4;
static KPRCB prcb;
static KTHREAD idle;
static THREAD boot, client, worker, waiter, *current;
static THREAD *const threads[] = { &boot, &client, &worker, &waiter };
static KIRQL irql;
static BOOLEAN dispatchRequested;
static ULONG64 waiterDue; /* The one NT timer, in interrupt time. Zero when not set. */
static ULONG64 expiredAt; /* The tick count when it last expired. */
static void (*onExpire)(void); /* What else happens in that expiration. */
static unsigned expirations, quantumEnds, yields;
static BOOLEAN apcsDisabled, interruptsMasked;
static EPROCESS systemProcess;
static PEPROCESS PsInitialSystemProcess = &systemProcess;
static KTRAP_FRAME userTrap = { .SegCs = 0x33, .PreviousMode = 1, .EFlags = 0x202 };

PKPRCB KeGetCurrentPrcb(void) { return &prcb; }
PKTHREAD KeGetCurrentThread(void) { return &current->Tcb; }
KIRQL KeGetCurrentIrql(void) { return irql; }
ULONG64 KeQueryInterruptTime(void) { return shared.InterruptTime.QuadPart; }
BOOLEAN KeAreApcsDisabled(void) { return apcsDisabled; }
BOOLEAN KeIsAttachedProcess(void) { return current->Attached; }
UCHAR __readgsbyte(ULONG offset) { CHECK(offset == 0xc0); return interruptsMasked; }

/* No debugger is attached, so the clock interrupt must neither poll for one nor break. */
#define DBG_STATUS_CONTROL_C 1
BOOLEAN KdDebuggerEnabled = FALSE;

BOOLEAN KdPollBreakIn(void)
{
    fprintf(stderr, "desktop_sched_test: unexpected debugger poll\n");
    abort();
}

VOID DbgBreakPointWithStatus(ULONG status)
{
    fprintf(stderr, "desktop_sched_test: unexpected debugger break: %u\n", status);
    abort();
}

void KeInitializeEvent(PKEVENT event, int type, BOOLEAN state) { *event = (KEVENT){ type, state }; }

void KeStackAttachProcess(int *process, KAPC_STATE *apc)
{
    (void)apc;
    CHECK(process == &systemProcess.Pcb && !current->Attached);
    current->Attached = TRUE;
}

void KeUnstackDetachProcess(KAPC_STATE *apc)
{
    (void)apc;
    CHECK(current->Attached);
    current->Attached = FALSE;
}

void HalRequestSoftwareInterrupt(KIRQL level)
{
    CHECK(level == DISPATCH_LEVEL);
    dispatchRequested = TRUE;
}

static ULONG timer_slot(void) { return (ULONG)(waiterDue / KeMaximumIncrement) & (TIMER_TABLE_SIZE - 1); }

static void update_summary(void)
{
    prcb.ReadySummary = 0;
    for (unsigned i = 0; i < sizeof(threads) / sizeof(threads[0]); ++i)
        if (threads[i]->Ready || threads[i]->Preempted) prcb.ReadySummary |= 1u << threads[i]->Tcb.Priority;
}

static void make_ready(THREAD *thread)
{
    CHECK(thread != current && !thread->Preempted);
    thread->Ready = TRUE;
    update_summary();
}

/* As in KiTimerExpiration: from the requested hand to the current one. */
static void expire_timers(void)
{
    ULONG slot = (ULONG)prcb.TimerHand & (TIMER_TABLE_SIZE - 1);
    prcb.TimerRequest = 0;
    ++expirations;
    for (;; slot = (slot + 1) & (TIMER_TABLE_SIZE - 1)) {
        if (waiterDue && timer_slot() == slot && waiterDue <= KeQueryInterruptTime()) {
            KiTimerTableListHead[slot].Time.QuadPart = ~0ull;
            waiterDue = 0;
            expiredAt = KeTickCount.QuadPart;
            make_ready(&waiter);
            if (onExpire) onExpire();
        }
        if (slot == (KeTickCount.LowPart & (TIMER_TABLE_SIZE - 1))) return;
    }
}

/* A higher priority preempts at once, an equal one only at the quantum's end. */
static THREAD *next_thread(BOOLEAN quantumEnd)
{
    THREAD *best = NULL;
    for (unsigned i = 0; i < sizeof(threads) / sizeof(threads[0]); ++i) {
        THREAD *t = threads[i];
        if (t != current && t->Ready && t->Tcb.Priority + quantumEnd > current->Tcb.Priority &&
            (!best || t->Tcb.Priority > best->Tcb.Priority)) best = t;
    }
    return best;
}

static void run_thread(THREAD *next)
{
    THREAD *preempted = current;
    preempted->Preempted = TRUE;
    current = next;
    irql = PASSIVE_LEVEL;
    next->Ready = FALSE;
    update_summary();
    ++next->Tcb.ContextSwitches;
    ++next->Runs;
    if (next->Run) next->Run();
    CHECK(current == next && irql == PASSIVE_LEVEL);
    current = preempted;
    preempted->Preempted = FALSE;
    update_summary();
    ++preempted->Tcb.ContextSwitches;
}

/* As NT's: whoever is ready runs, even at a lower priority, and the caller gets a new
 * quantum behind its peers. It does not judge whether the caller should have called. */
LONG NtYieldExecution(void)
{
    CHECK(irql == PASSIVE_LEVEL && !dispatchRequested);
    ++yields;
    THREAD *next = NULL;
    for (unsigned i = 0; i < sizeof(threads) / sizeof(threads[0]); ++i)
        if (threads[i]->Ready && (!next || threads[i]->Tcb.Priority > next->Tcb.Priority)) next = threads[i];
    if (!next) return 0x40000024; /* STATUS_NO_YIELD_PERFORMED */
    current->Tcb.Quantum = current->Tcb.QuantumReset;
    do run_thread(next);
    while ((next = next_thread(TRUE)));
    return 0;
}

void KeRaiseIrql(KIRQL to, KIRQL *old)
{
    CHECK(to >= irql);
    *old = irql;
    irql = to;
}

void KeLowerIrql(KIRQL to)
{
    CHECK(to <= irql);
    irql = to;
    while (irql < DISPATCH_LEVEL && dispatchRequested) {
        dispatchRequested = FALSE;
        irql = DISPATCH_LEVEL;
        if (prcb.TimerRequest) expire_timers();
        BOOLEAN quantumEnd = prcb.QuantumEnd;
        prcb.QuantumEnd = FALSE;
        if (quantumEnd) {
            ++quantumEnds;
            current->Tcb.Quantum = current->Tcb.QuantumReset;
        }
        for (THREAD *next; (next = next_thread(quantumEnd));) run_thread(next);
        irql = to;
    }
}

/* ---- The host and the drivers ---- */

enum { MOST = 64 };
static LONG64 origin, micros; /* The host's clock at reset, and now. */
static struct { LONG64 At, Word; } script[2]; /* Input to come. */
static unsigned scripted, taken;
static unsigned reads, polls, presents, inputs, parks;
static ULONG delays[MOST], presentedAt[MOST], input[MOST];
static BOOLEAN programExited;

static ULONG host_elapsed(void) { return (ULONG)((micros - origin) / 1000); }

/* A real call each time, as in the engine, so that reads counts calls made. */
__attribute__((noinline)) LARGE_INTEGER RbtQueryPerformanceCounter(PLARGE_INTEGER frequency)
{
    __asm__ volatile("" : : : "memory");
    CHECK(!frequency);
    ++reads;
    return (LARGE_INTEGER){ .QuadPart = micros };
}

LONG64 RbtCall(ULONG word)
{
    ULONG delay = word & 0xff;
    CHECK(word - delay == 0x39000100u && irql == PASSIVE_LEVEL && polls < MOST);
    delays[polls++] = delay;
    LONG64 until = micros + delay * 1000ll;
    if (taken < scripted && script[taken].At <= until) {
        micros = max(micros, script[taken].At);
        return script[taken++].Word;
    }
    micros = until;
    return 0;
}

BOOLEAN RbtInput(PVOID device, ULONG event)
{
    (void)device;
    CHECK(irql == DISPATCH_LEVEL && inputs < MOST);
    input[inputs++] = event;
    return TRUE;
}

BOOLEAN RbtRefreshRootless(VOID)
{
    CHECK(irql == PASSIVE_LEVEL && presents < MOST);
    presentedAt[presents++] = host_elapsed();
    return TRUE;
}

BOOLEAN RbtPresentVideo(PDEVICE_OBJECT display)
{
    (void)display;
    CHECK(FALSE); /* These tests open a rootless desktop. */
    return FALSE;
}

__attribute__((noreturn)) void exit_instance(ULONG status)
{
    fprintf(stderr, "desktop_sched_test: the scheduler ended the instance: %u\n", status);
    exit(1);
}

ULONG DbgPrint(const char *format, ...)
{
    (void)format; /* The audit's evidence. A mismatch also ends the instance. */
    return 0;
}

LONG KeWaitForSingleObject(PVOID object, int reason, int mode, BOOLEAN alertable, PLARGE_INTEGER timeout);
VOID KeUpdateRunTime(PKTRAP_FRAME, KIRQL);
static VOID application_poll(VOID);

#include "scheduler.inc"
#include "nt_clock.inc"

static VOID application_poll(VOID)
{
    if (programExited && !desktop.Event) desktop.Event = DESKTOP_CLOSE;
}

/* Never signaled, so a real thread would stay here. */
LONG KeWaitForSingleObject(PVOID object, int reason, int mode, BOOLEAN alertable, PLARGE_INTEGER timeout)
{
    (void)reason, (void)mode;
    CHECK(object == &desktop.Parked && !alertable && !timeout && !current->Attached);
    ++parks;
    return 0;
}

/* ---- Tests ---- */

static ULONG64 startTick;
static PKTRAP_FRAME stopTrap; /* What stop passes. */

static THREAD new_thread(SCHAR priority)
{
    return (THREAD){ .Tcb = { .Quantum = QUANTUM, .QuantumReset = QUANTUM, .Priority = priority,
                              .BasePriority = priority, .TrapFrame = &userTrap } };
}

/* Open a rootless desktop, refreshed every 33 ms, between two of the host's ms. */
static void reset(ULONG hostMs, ULONG hand, THREAD *running)
{
    startTick = 4 * TIMER_TABLE_SIZE + hand;
    memset(&shared, 0, sizeof(shared));
    shared.InterruptTime.QuadPart = shared.SystemTime.QuadPart = startTick * KeMaximumIncrement;
    shared.TickCount.QuadPart = KeTickCount.QuadPart = startTick;
    KiTickOffset = (LONG)KeMaximumIncrement;
    KeTimeAdjustment = KeMaximumIncrement;
    for (int i = 0; i < TIMER_TABLE_SIZE; ++i) KiTimerTableListHead[i].Time.QuadPart = ~0ull;
    prcb = (KPRCB){ .IdleThread = &idle, .AdjustDpcThreshold = KiAdjustDpcThreshold,
                    .MaximumDpcQueueDepth = KiMaximumDpcQueueDepth };
    boot = new_thread(1);
    client = worker = new_thread(8);
    waiter = new_thread(9);
    current = running;
    stopTrap = &userTrap;
    apcsDisabled = interruptsMasked = FALSE;
    onExpire = NULL;
    expiredAt = 0;
    yields = 0;
    irql = PASSIVE_LEVEL;
    dispatchRequested = programExited = FALSE;
    waiterDue = 0;
    origin = micros = hostMs * 1000ll + 400;
    memset(&desktop, 0, sizeof(desktop));
    desktop_open(NULL, NULL, TRUE);
    expirations = quantumEnds = scripted = taken = 0;
    reads = polls = presents = inputs = parks = 0;
}

/* Set the host's clock to ms after reset. Returns its stamp. */
static ULONG at(ULONG ms)
{
    micros = origin + ms * 1000ll;
    return (ULONG)(micros / 1000) & DESKTOP_CLOCK_MASK;
}

static void script_input(ULONG ms, LONG64 word)
{
    script[scripted].At = origin + ms * 1000ll;
    script[scripted++].Word = word;
}

static void set_timer(ULONG64 after)
{
    waiterDue = KeQueryInterruptTime() + after;
    KiTimerTableListHead[timer_slot()].Time.QuadPart = waiterDue;
}

static ULONG64 ticks(void) { return KeTickCount.QuadPart - startTick; }

/* NT has seen exactly this many ms since reset, by each of its clocks. */
static void check_ticks(ULONG64 expected)
{
    ULONG64 time = (startTick + expected) * KeMaximumIncrement;
    CHECK(ticks() == expected && shared.TickCount.QuadPart == KeTickCount.QuadPart);
    CHECK(shared.InterruptTime.QuadPart == time && shared.SystemTime.QuadPart == time);
    CHECK(!desktop.Owed);
}

/* A client that only computes loses the CPU to its peer when its quantum ends. */
static void test_quantum(void)
{
    reset(5000, 100, &client);
    make_ready(&worker);
    RbtDesktopCollected(&userTrap, at(0));
    check_ticks(0);
    RbtDesktopCollected(&userTrap, at(1));
    check_ticks(1);
    CHECK(!worker.Runs);
    RbtDesktopCollected(&userTrap, at(2));
    check_ticks(2);
    CHECK(worker.Runs == 1 && quantumEnds == 1 && !expirations);
    make_ready(&worker);
    RbtDesktopCollected(&userTrap, at(3));
    CHECK(worker.Runs == 1);
    RbtDesktopCollected(&userTrap, at(4));
    CHECK(worker.Runs == 2 && client.Tcb.UserTime == 4 && !client.Tcb.KernelTime);
    CHECK(!reads && !polls && !yields);
}

/* A timed wait ends by NT's timer expiration, between two quantum ends. */
static void test_timer(void)
{
    reset(5000, 100, &client);
    set_timer(25000);
    RbtDesktopCollected(&userTrap, at(2));
    CHECK(!waiter.Runs && !expirations && quantumEnds == 1);
    RbtDesktopCollected(&userTrap, at(3));
    CHECK(waiter.Runs == 1 && expirations == 1 && quantumEnds == 1 && !yields);
    check_ticks(3);
}

static ULONG64 wokeAt;
static void note_wake(void) { wokeAt = ticks(); }

/* A client's stop at ms, stamped as its mode does. */
static void stop(ULONG ms)
{
    const ULONG stamp = at(ms);
    RbtDesktopCollected(stopTrap, RBT_NT_ASYNC ? DESKTOP_NOW : stamp);
}

/* The same stop with nothing but the clock's own delivery: no voluntary yield. */
static void plain_stop(ULONG ms)
{
    const ULONG stamp = at(ms);
    desktop_advance(RBT_NT_ASYNC ? desktop_clock() : stamp);
    desktop_ticks(stopTrap);
    desktop_safe_point(FALSE);
}

/* The client has a quantum of this many ticks, and the waiter its priority. The waiter's
 * timer expires on the given tick. */
static void open_peers(ULONG quantum, ULONG tick)
{
    reset(5000, 100, &client);
    client.Tcb.Quantum = client.Tcb.QuantumReset = (SCHAR)(quantum * CLOCK_QUANTUM_DECREMENT);
    waiter.Tcb.Priority = waiter.Tcb.BasePriority = client.Tcb.Priority;
    waiter.Run = note_wake;
    wokeAt = 0;
    set_timer(tick * 10000ull - 5000);
}

/* From the tick that expires a peer's wait to the one at which it runs. */
static ULONG wake_latency(void (*stopAt)(ULONG), ULONG tick)
{
    enum { TICKS = 6 };
    open_peers(TICKS, tick);
    for (ULONG ms = 1; ms <= TICKS; ++ms) stopAt(ms);
    check_ticks(TICKS);
    CHECK(waiter.Runs == 1 && expirations == 1 && expiredAt == startTick + tick);
    CHECK(client.Tcb.UserTime == TICKS && !client.Tcb.KernelTime && !polls);
    const BOOLEAN yielded = stopAt == stop && tick < TICKS;
    CHECK(yields == yielded && quantumEnds == !yielded);
    /* NT began a new quantum at the switch, and has charged every tick since. */
    const ULONG left = yielded ? tick : TICKS;
    CHECK(client.Tcb.Quantum == (SCHAR)(left * CLOCK_QUANTUM_DECREMENT));
    return (ULONG)(wokeAt - tick);
}

static void test_wake_latency(void)
{
    ULONG plain = 0, handed = 0;
    for (ULONG tick = 1; tick <= 6; ++tick) {
        const ULONG before = wake_latency(plain_stop, tick), after = wake_latency(stop, tick);
        CHECK(before == 6 - tick && !after);
        plain += before;
        handed += after;
    }
    printf("equal-priority wake (%s): %u ticks late in all over 6 expirations by quantum alone, %u with the handoff\n",
           RBT_NT_ASYNC ? "async" : "sync", plain, handed);
}

static KTRAP_FRAME otherTrap = { .SegCs = 0x33, .PreviousMode = 1, .EFlags = 0x202 };
static KTRAP_FRAME systemTrap = { .SegCs = 0x10, .EFlags = 0x202 };

static void set_priority(SCHAR priority) { client.Tcb.Priority = client.Tcb.BasePriority = priority; }
static void set_both(SCHAR priority)
{
    set_priority(priority);
    waiter.Tcb.Priority = waiter.Tcb.BasePriority = priority;
}

static void peer_ready(void) { make_ready(&worker); }
static void lower_ready(void) { make_ready(&boot); }
static void higher_ready(void) { worker.Tcb.Priority = 9; make_ready(&worker); }
static void lower_waiter(void) { waiter.Tcb.Priority = waiter.Tcb.BasePriority = 7; }
static void select_next(void) { prcb.NextThread = &worker.Tcb; }
static void summarize_higher(void) { prcb.ReadySummary |= 1u << 9; }
static void realtime(void) { set_both(LOW_REALTIME_PRIORITY); }
static void highest_dynamic(void) { set_both(LOW_REALTIME_PRIORITY - 1); }
static void zero_priority(void) { set_both(0); }
static void boosted(void) { set_both(9); client.Tcb.BasePriority = 8; }
static void decrement(void) { client.Tcb.PriorityDecrement = 1; }
static void rebase(void) { client.Tcb.BasePriority = 7; }
static void raise_priority(void) { set_priority(9); }
static void lower_priority(void) { set_priority(7); }
static void guard(void) { apcsDisabled = TRUE; }
static void mask(void) { interruptsMasked = TRUE; }
static void attach(void) { client.Attached = TRUE; }
static void unlink_trap(void) { client.Tcb.TrapFrame = &otherTrap; }
static void kernel_trap(void) { client.Tcb.TrapFrame = stopTrap = &systemTrap; }
static void start_closing(void) { desktop.State = DESKTOP_CLOSING; }

/* The waiter's timer expires on the second of three stops, long before the quantum's
 * end. Something may differ from the first stop on, or change as the timer expires. */
static void test_yield_conditions(void)
{
    static const struct {
        const char *Name;
        void (*Before)(void), (*During)(void);
        unsigned Yields, Runs;
    } cases[] = {
        { "peer wakes", NULL, NULL, 1, 1 },
        { "highest dynamic priority", highest_dynamic, NULL, 1, 1 },
        { "lower thread also ready", lower_ready, NULL, 1, 1 },
        { "only a lower thread wakes", lower_waiter, NULL, 0, 0 },
        { "peer ready before", peer_ready, NULL, 0, 0 },
        { "higher thread ready before", higher_ready, NULL, 0, 0 },
        { "successor selected before", select_next, NULL, 0, 0 },
        { "realtime", realtime, NULL, 0, 0 },
        { "priority zero", zero_priority, NULL, 0, 0 },
        { "boosted", boosted, NULL, 0, 0 },
        { "decrement pending", decrement, NULL, 0, 0 },
        { "guarded", guard, NULL, 0, 0 },
        { "frame not linked", unlink_trap, NULL, 0, 0 },
        { "kernel frame", kernel_trap, NULL, 0, 0 },
        { "successor selected meanwhile", NULL, select_next, 0, 0 },
        { "higher thread ready meanwhile", NULL, summarize_higher, 0, 0 },
        { "priority raised meanwhile", NULL, raise_priority, 0, 0 },
        { "priority lowered meanwhile", NULL, lower_priority, 0, 1 }, /* NT preempts it. */
        { "boosted meanwhile", NULL, rebase, 0, 0 },
        { "decrement meanwhile", NULL, decrement, 0, 0 },
        { "guarded meanwhile", NULL, guard, 0, 0 },
        { "interrupts masked meanwhile", NULL, mask, 0, 0 },
        { "attached meanwhile", NULL, attach, 0, 0 },
        { "frame unlinked meanwhile", NULL, unlink_trap, 0, 0 },
        { "closing meanwhile", NULL, start_closing, 0, 0 },
    };
    for (unsigned i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        open_peers(20, 2);
        if (cases[i].Before) cases[i].Before();
        onExpire = cases[i].During;
        stop(1);
        CHECK(!yields && !waiter.Runs);
        stop(2);
        CHECK(expirations == 1);
        /* No stop may begin like this. By now the waiter is no longer newly ready. */
        interruptsMasked = client.Attached = FALSE;
        stop(3);
        if (yields != cases[i].Yields || waiter.Runs != cases[i].Runs || boot.Runs || quantumEnds) {
            fprintf(stderr, "desktop_sched_test: %s: %u yields, %u runs\n", cases[i].Name, yields, waiter.Runs);
            exit(1);
        }
        CHECK(!desktop.Owed);
    }

    /* A client with no peer never yields, nor does a stop within the same ms. */
    reset(5000, 100, &client);
    for (ULONG ms = 1; ms <= 7; ++ms) stop(ms);
    check_ticks(7);
    make_ready(&worker);
    stop(7);
    CHECK(!yields && !worker.Runs);
}

static void stop_in_turn(void)
{
    CHECK(ticks() == 2 && yields == 1);
    stop(4);
    check_ticks(4);
}

/* Switched out before it delivers its own two ticks. */
static void leave_debt(void) { desktop_advance(at(4)); }

static void wake_before_pump(void)
{
    CHECK(!polls && !client.Attached);
    note_wake();
}

static void test_yield_replay(void)
{
    /* A peer that wakes inside a longer replay runs after its last tick. */
    open_peers(20, 2);
    stop(5);
    check_ticks(5);
    CHECK(yields == 1 && waiter.Runs == 1 && wokeAt == 5 && !quantumEnds);

    /* Unless the quantum ends first. Then it has had its turn. */
    open_peers(4, 2);
    stop(6);
    check_ticks(6);
    CHECK(!yields && waiter.Runs == 1 && wokeAt == 4 && quantumEnds == 1);

    /* A higher thread runs, and wakes a peer. That one waits for the quantum's end. */
    open_peers(6, 2);
    waiter.Tcb.Priority = waiter.Tcb.BasePriority = 9;
    waiter.Run = peer_ready;
    for (ULONG ms = 1; ms <= 5; ++ms) stop(ms);
    CHECK(!yields && waiter.Runs == 1 && !worker.Runs);
    stop(6);
    CHECK(!yields && worker.Runs == 1);

    /* So do both the peer that was ready before and the one that wakes. */
    open_peers(6, 2);
    make_ready(&worker);
    for (ULONG ms = 1; ms <= 5; ++ms) stop(ms);
    CHECK(!yields && !waiter.Runs && !worker.Runs);
    stop(6);
    CHECK(!yields && waiter.Runs == 1 && worker.Runs == 1 && wokeAt == 6);

    /* The peer's own stop, in its turn, does not yield back. */
    open_peers(20, 2);
    waiter.Run = stop_in_turn;
    stop(2);
    check_ticks(4);
    CHECK(yields == 1 && client.Tcb.UserTime == 2 && waiter.Tcb.UserTime == 2);
    stop(5);
    check_ticks(5);
    CHECK(yields == 1 && !polls);

    /* What it leaves owed is delivered before the client goes on. */
    open_peers(20, 2);
    waiter.Run = leave_debt;
    stop(2);
    check_ticks(4);
    CHECK(yields == 1 && client.Tcb.UserTime == 4);

    /* If it closes the desktop, the client parks. */
    open_peers(20, 2);
    waiter.Run = start_closing;
    stop(2);
    check_ticks(2);
    CHECK(yields == 1 && parks == 1 && !polls);

    /* The handoff goes before a pump that is due. */
    open_peers(20, 8);
    waiter.Run = wake_before_pump;
    stop(8);
    check_ticks(8);
    CHECK(yields == 1 && wokeAt == 8 && polls == 1 && !client.Attached);

    /* A pump's own ticks never yield. */
    open_peers(20, 2);
    at(8);
    RbtDesktopSafePoint();
    check_ticks(8);
    CHECK(!yields && !waiter.Runs && expirations == 1 && polls == 1);
}

static void stop_inside_replay(void)
{
    CHECK(ticks() == 2);
    RbtDesktopCollected(&userTrap, at(7));
    check_ticks(7);
}

/* The client owes five ticks. The second lets its peer run, whose own stop two ms
 * later delivers the rest of them and its own. */
static void test_reentry(void)
{
    reset(5000, 100, &client);
    make_ready(&worker);
    worker.Run = stop_inside_replay;
    RbtDesktopCollected(&userTrap, at(5));
    check_ticks(7);
    CHECK(worker.Runs == 1 && client.Tcb.UserTime == 2 && worker.Tcb.UserTime == 5);
    /* A stamp from before that adds nothing. */
    RbtDesktopCollected(&userTrap, at(6));
    check_ticks(7);
    CHECK(!reads && !polls);
    /* Now the client's pump is due. It never waits. */
    RbtDesktopCollected(&userTrap, at(8));
    check_ticks(8);
    CHECK(polls == 1 && !delays[0] && reads == 1 && !presents && !client.Attached && !yields);
}

static void test_clock_wrap(void)
{
    reset(DESKTOP_CLOCK_MASK - 1, 510, &client);
    for (ULONG ms = 1; ms <= 5; ++ms) {
        RbtDesktopCollected(&userTrap, at(ms));
        check_ticks(ms);
    }
    CHECK(desktop.Clock == 3 && !reads);
    at(6);
    RbtDesktopCollected(&userTrap, DESKTOP_NOW);
    check_ticks(6);
    CHECK(desktop.Clock == 4 && reads == 1 && !polls);
}

/* One stop, as split_desktop.inc makes it. The compiler can neither merge nor drop any. */
static __attribute__((noinline)) void warm_stop(ULONG stamp)
{
    __asm__ volatile("" : "+r"(stamp) : : "memory");
    RbtDesktopCollected(&userTrap, stamp);
    __asm__ volatile("" : : : "memory");
}

/* Stops within one ms never poll the host. A sync stop brings its stamp and reads no
 * clock; an async one brings none and reads the clock once. Reports the scheduler's
 * cost, with the imitated clock and not the real one's; sets no limit. */
static void test_warm(void)
{
    enum { STOPS = 100000 };
    struct timespec from, to;
    reset(5000, 100, &client);
    for (ULONG ms = 1; ms <= 7; ++ms)
        for (int i = 0; i < 100; ++i) RbtDesktopCollected(&userTrap, at(ms));
    check_ticks(7);
    CHECK(!reads && !polls);
    const ULONG sampled = at(7), stamp = RBT_NT_ASYNC ? DESKTOP_NOW : sampled;
    const unsigned expected = RBT_NT_ASYNC ? STOPS : 0;
    clock_gettime(CLOCK_MONOTONIC, &from);
    for (int i = 0; i < STOPS; ++i) warm_stop(stamp);
    clock_gettime(CLOCK_MONOTONIC, &to);
    check_ticks(7);
    CHECK(reads == expected && !polls && !yields);
    long long ns = (to.tv_sec - from.tv_sec) * 1000000000ll + (to.tv_nsec - from.tv_nsec);
    printf("warm (%s): %d stops within one ms, %u clock reads, %u polls, %lld ns\n",
           RBT_NT_ASYNC ? "async" : "sync", STOPS, reads, polls, ns);
}

/* The idle pump waits until the refresh or the timer, whichever is first. */
static void test_idle(void)
{
    static const struct { ULONG Hand, After, Wait; } timers[] = {
        { 100, 5000, 1 }, { 100, 10000, 1 }, { 100, 25000, 3 }, /* This hand, the next, a later one. */
        { 511, 5000, 1 }, { 511, 10000, 1 }, { 511, 15000, 2 }, /* The same, as the table wraps. */
        { 100, TIMER_TABLE_SIZE * 10000 + 15000, 0 },           /* Due a whole turn later. */
    };
    reset(5000, 100, &boot);
    script_input(40, DESKTOP_CLOSE);
    desktop_run();
    check_ticks(40);
    CHECK(polls == 2 && delays[0] == 33 && delays[1] == 33);
    CHECK(presents == 1 && presentedAt[0] == 33 && inputs == 1);
    CHECK(prcb.KernelTime == 40 && !prcb.UserTime);

    for (unsigned i = 0; i < sizeof(timers) / sizeof(timers[0]); ++i) {
        const ULONG wait = timers[i].Wait;
        reset(5000, timers[i].Hand, &boot);
        waiter.Run = note_wake;
        wokeAt = 0;
        set_timer(timers[i].After);
        script_input(5, DESKTOP_CLOSE);
        desktop_run();
        check_ticks(5);
        CHECK(wokeAt == wait && waiter.Runs == (wait != 0));
        CHECK(polls == (wait ? 2u : 1u) && delays[0] == (wait ? wait : 33u));
        CHECK(!wait || delays[1] == 33 - wait);
        CHECK(!presents && !yields);
    }
}

/* Input brings two frames, each 8 ms after what came before it, and none sooner. */
static void test_input(void)
{
    reset(5000, 100, &boot);
    script_input(10, 0x01000041);
    script_input(30, DESKTOP_CLOSE);
    desktop_run();
    check_ticks(30);
    CHECK(polls == 4 && delays[0] == 33 && delays[1] == 8 && delays[2] == 8 && delays[3] == 33);
    CHECK(presents == 2 && presentedAt[0] == 18 && presentedAt[1] == 26);
    CHECK(inputs == 2 && input[0] == 0x01000041 && input[1] == 0x05000000);
}

static void exit_program(void) { programExited = TRUE; }

static void test_closing(void)
{
    /* The program's exit ends the idle pump without another wait. */
    reset(5000, 100, &boot);
    waiter.Run = exit_program;
    set_timer(30000);
    desktop_run();
    check_ticks(3);
    CHECK(desktop.State == DESKTOP_CLOSING && polls == 1 && delays[0] == 3);
    CHECK(inputs == 1 && input[0] == 0x05000000 && !presents);

    /* A client's pump takes the close, and its thread parks. Then time stands still. */
    reset(5000, 100, &client);
    script_input(8, DESKTOP_CLOSE);
    RbtDesktopCollected(&userTrap, at(8));
    check_ticks(8);
    CHECK(desktop.State == DESKTOP_CLOSING && inputs == 1 && input[0] == 0x05000000);
    CHECK(parks == 1 && polls == 1 && reads == 1);
    at(50);
    RbtDesktopCollected(&userTrap, DESKTOP_NOW);
    check_ticks(8);
    CHECK(parks == 2 && polls == 1 && reads == 1 && !presents);
    desktop_run();
    CHECK(polls == 1);
}

int main(void)
{
    test_quantum();
    test_timer();
    test_wake_latency();
    test_yield_conditions();
    test_yield_replay();
    test_reentry();
    test_clock_wrap();
    test_warm();
    test_idle();
    test_input();
    test_closing();
    printf("PASS: desktop scheduler over NT's clock interrupt (%s)\n", RBT_NT_ASYNC ? "async" : "sync");
    return 0;
}
