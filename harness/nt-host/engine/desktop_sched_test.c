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
typedef struct { ULONG UserTime, KernelTime; SCHAR Quantum; } KTHREAD, *PKTHREAD;
typedef struct { ULONG DpcCount, DpcQueueDepth; } KDPC_DATA;
typedef struct {
    PKTHREAD IdleThread;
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
    int Priority;
    BOOLEAN Ready, Attached;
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
static unsigned expirations, quantumEnds;
static EPROCESS systemProcess;
static PEPROCESS PsInitialSystemProcess = &systemProcess;
static KTRAP_FRAME userTrap = { .SegCs = 0x33, .PreviousMode = 1, .EFlags = 0x202 };

PKPRCB KeGetCurrentPrcb(void) { return &prcb; }
PKTHREAD KeGetCurrentThread(void) { return &current->Tcb; }
KIRQL KeGetCurrentIrql(void) { return irql; }
ULONG64 KeQueryInterruptTime(void) { return shared.InterruptTime.QuadPart; }
BOOLEAN KeAreApcsDisabled(void) { return FALSE; }
BOOLEAN KeIsAttachedProcess(void) { return current->Attached; }
UCHAR __readgsbyte(ULONG offset) { CHECK(offset == 0xc0); return 0; }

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
            waiter.Ready = TRUE;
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
        if (t != current && t->Ready && t->Priority + quantumEnd > current->Priority &&
            (!best || t->Priority > best->Priority)) best = t;
    }
    return best;
}

static void run_thread(THREAD *next)
{
    THREAD *preempted = current;
    current = next;
    irql = PASSIVE_LEVEL;
    next->Ready = FALSE;
    ++next->Runs;
    if (next->Run) next->Run();
    CHECK(current == next && irql == PASSIVE_LEVEL);
    current = preempted;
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
            current->Tcb.Quantum = QUANTUM;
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
    boot = (THREAD){ .Tcb.Quantum = QUANTUM, .Priority = 1 };
    client = worker = (THREAD){ .Tcb.Quantum = QUANTUM, .Priority = 8 };
    waiter = (THREAD){ .Tcb.Quantum = QUANTUM, .Priority = 9 };
    current = running;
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
    worker.Ready = TRUE;
    RbtDesktopCollected(&userTrap, at(0));
    check_ticks(0);
    RbtDesktopCollected(&userTrap, at(1));
    check_ticks(1);
    CHECK(!worker.Runs);
    RbtDesktopCollected(&userTrap, at(2));
    check_ticks(2);
    CHECK(worker.Runs == 1 && quantumEnds == 1 && !expirations);
    worker.Ready = TRUE;
    RbtDesktopCollected(&userTrap, at(3));
    CHECK(worker.Runs == 1);
    RbtDesktopCollected(&userTrap, at(4));
    CHECK(worker.Runs == 2 && client.Tcb.UserTime == 4 && !client.Tcb.KernelTime);
    CHECK(!reads && !polls);
}

/* A timed wait ends by NT's timer expiration, between two quantum ends. */
static void test_timer(void)
{
    reset(5000, 100, &client);
    set_timer(25000);
    RbtDesktopCollected(&userTrap, at(2));
    CHECK(!waiter.Runs && !expirations && quantumEnds == 1);
    RbtDesktopCollected(&userTrap, at(3));
    CHECK(waiter.Runs == 1 && expirations == 1 && quantumEnds == 1);
    check_ticks(3);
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
    worker.Ready = TRUE;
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
    CHECK(polls == 1 && !delays[0] && reads == 1 && !presents && !client.Attached);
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
    CHECK(reads == expected && !polls);
    long long ns = (to.tv_sec - from.tv_sec) * 1000000000ll + (to.tv_nsec - from.tv_nsec);
    printf("warm (%s): %d stops within one ms, %u clock reads, %u polls, %lld ns\n",
           RBT_NT_ASYNC ? "async" : "sync", STOPS, reads, polls, ns);
}

static ULONG64 wokeAt;
static void note_wake(void) { wokeAt = ticks(); }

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
        CHECK(!presents);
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
    test_reentry();
    test_clock_wrap();
    test_warm();
    test_idle();
    test_input();
    test_closing();
    printf("PASS: desktop scheduler over NT's clock interrupt (%s)\n", RBT_NT_ASYNC ? "async" : "sync");
    return 0;
}
