/* An interleaved control for resident-scene-waits.c, which measures each operation in a phase
 * of its own. This runs one of each operation per round, for 16 rounds in a fixed order, so
 * that a slow period cannot be charged to one operation alone. The first operation does
 * nothing, and so gives the cost of the measurement itself.
 *
 * It is a freestanding Win64 program for the Windows GUI subsystem, not the console one, and
 * imports only KERNEL32 and NTDLL. Its entry is WaitMain, as in resident-scene-waits.c, and it
 * takes that program's place in the package:
 *
 *   x86_64-w64-mingw32-gcc -std=gnu2x -Wall -Wextra -Werror -O2 -ffreestanding -fwrapv \
 *       -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables -nostdlib \
 *       -Wl,--entry=WaitMain,--subsystem,windows,--dynamicbase,--nxcompat \
 *       -o resident-waits.exe resident-scene-control.c -lkernel32 -lntdll
 *
 * A sample is LFENCE RDTSC LFENCE, QPC, one operation, QPC, LFENCE RDTSC LFENCE. Its cycles
 * therefore include both QPC calls. BEGIN follows the warmup, and nothing is logged between
 * BEGIN and END. Costs are only reported. What must hold is every return value, that no clock
 * goes backward, and that QPC and the system time advance across the operations which time out.
 *
 * TSC values are reported as read, so that a host trace can be matched to them: s and e are the
 * start and end, of the whole bracket in END and of one sample in the lines after it. There, q
 * is the QPC start relative to the bracket's, and t the QPC ticks taken.
 *
 * Success ends with "RESIDENT-CONTROL: PASS" and exit code 0. Each kind of failure prints one
 * "RESIDENT-CONTROL: FAIL" line and has its own exit code. Every line is below 128 bytes. */
typedef int NTSTATUS;
typedef int BOOL;
typedef unsigned int ULONG;
typedef unsigned long long ULONG64;
typedef long long LONG64;
typedef void *HANDLE;

_Static_assert(sizeof(void *) == 8 && sizeof(ULONG64) == 8 && sizeof(ULONG) == 4, "Win64 ABI");

#define IMPORT __declspec(dllimport)
IMPORT NTSTATUS NtQuerySystemTime(LONG64 *);
IMPORT ULONG __cdecl DbgPrint(const char *, ...);
IMPORT __attribute__((noreturn)) void ExitProcess(ULONG);
IMPORT ULONG GetLastError(void);
IMPORT BOOL QueryPerformanceFrequency(LONG64 *);
IMPORT BOOL QueryPerformanceCounter(LONG64 *);
IMPORT void Sleep(ULONG);
IMPORT HANDLE CreateEventA(void *, BOOL, BOOL, const char *);
IMPORT BOOL SetEvent(HANDLE);
IMPORT ULONG WaitForSingleObject(HANDLE, ULONG);
IMPORT ULONG WaitForMultipleObjects(ULONG, const HANDLE *, BOOL, ULONG);
IMPORT HANDLE CreateThread(void *, ULONG64, ULONG (*)(void *), void *, ULONG, ULONG *);
IMPORT BOOL GetExitCodeThread(HANDLE, ULONG *);
IMPORT BOOL CloseHandle(HANDLE);

#define WAIT_OBJECT_0 0u
#define WAIT_TIMEOUT  258u

#define ROUNDS   16u
#define LIMIT_MS 2000u /* Bounds each wait for the other thread. */

/* Exit codes. Those shared with resident-scene-waits.c have the same values. */
enum {
    BAD_FREQUENCY = 1, BAD_COUNTER, COUNTER_BACKWARD, BAD_TIME, TIME_BACKWARD, CYCLES_BACKWARD,
    CREATE_EVENT = 10, CLOSE_EVENT,
    COUNTER_STOPPED = 15, TIME_STOPPED,
    WAIT1_RESULT = 20,
    POLL2_RESULT = 30, POLL1_RESULT,
    CONSUME_SET = 40, CONSUME_RESULT, EVENT_LEFT,
    HANDOFF_CREATE = 50, HANDOFF_SET, HANDOFF_WAIT, HANDOFF_JOIN, HANDOFF_QUERY,
    HANDOFF_EXIT, HANDOFF_LEFT, HANDOFF_CLOSE,
    WORKER_WAIT = 60, WORKER_SET,
};

static HANDLE events[2];
static HANDLE ping, pong;
static ULONG worker_error; /* Atomic: the worker's own exit code, if it failed. */
static LONG64 latest_counter, latest_time;
static ULONG64 latest_cycles;

static __attribute__((noreturn, noinline)) void fail(ULONG code, const char *what, ULONG64 value)
{
    DbgPrint("RESIDENT-CONTROL: FAIL code=%lu %s value=%I64u\n", code, what, value);
    ExitProcess(code);
}

static LONG64 counter(void)
{
    LONG64 now = -1;
    if (!QueryPerformanceCounter(&now)) fail(BAD_COUNTER, "QueryPerformanceCounter, last error", GetLastError());
    if (now < 0) fail(BAD_COUNTER, "QueryPerformanceCounter, negative count", (ULONG64)now);
    if (now < latest_counter) fail(COUNTER_BACKWARD, "QPC went backward", (ULONG64)now);
    latest_counter = now;
    return now;
}

static LONG64 system_time(void)
{
    LONG64 now = -1;
    NTSTATUS status = NtQuerySystemTime(&now);
    if (status) fail(BAD_TIME, "NtQuerySystemTime, status", (ULONG)status);
    if (now < 0) fail(BAD_TIME, "NtQuerySystemTime, negative time", (ULONG64)now);
    if (now < latest_time) fail(TIME_BACKWARD, "system time went backward", (ULONG64)now);
    latest_time = now;
    return now;
}

static ULONG64 cycles(void)
{
    ULONG low, high;
    __asm__ volatile("lfence\n\trdtsc\n\tlfence" : "=a"(low), "=d"(high) : : "memory");
    ULONG64 now = (ULONG64)high << 32 | low;
    if (now < latest_cycles) fail(CYCLES_BACKWARD, "TSC went backward", now);
    latest_cycles = now;
    return now;
}

static HANDLE new_event(void)
{
    HANDLE event = CreateEventA(0, 0, 0, 0); /* Auto-reset, unsignaled. */
    if (!event) fail(CREATE_EVENT, "CreateEventA, last error", GetLastError());
    return event;
}

static void close(HANDLE handle, ULONG code)
{
    if (!CloseHandle(handle)) fail(code, "CloseHandle, last error", GetLastError());
}

static void empty(void) {}

static void systime(void) { system_time(); }

static void poll1(void)
{
    ULONG result = WaitForSingleObject(events[0], 0);
    if (result != WAIT_TIMEOUT) fail(POLL1_RESULT, "poll1 result", result);
}

static void poll2(void)
{
    ULONG result = WaitForMultipleObjects(2, events, 0, 0);
    if (result != WAIT_TIMEOUT) fail(POLL2_RESULT, "poll2 result", result);
}

static void consume(void)
{
    if (!SetEvent(events[0])) fail(CONSUME_SET, "consume SetEvent, last error", GetLastError());
    ULONG result = WaitForSingleObject(events[0], 0);
    if (result != WAIT_OBJECT_0) fail(CONSUME_RESULT, "consume result", result);
}

static void handoff(void)
{
    if (!SetEvent(ping)) fail(HANDOFF_SET, "handoff SetEvent, last error", GetLastError());
    ULONG result = WaitForSingleObject(pong, LIMIT_MS);
    if (result == WAIT_OBJECT_0) return;
    ULONG error = __atomic_load_n(&worker_error, __ATOMIC_ACQUIRE);
    if (error) fail(error, "handoff worker failed, main's wait result", result);
    fail(HANDOFF_WAIT, "handoff result", result);
}

static void sleep1(void) { Sleep(1); }

static void wait1(void)
{
    ULONG result = WaitForSingleObject(events[0], 1);
    if (result != WAIT_TIMEOUT) fail(WAIT1_RESULT, "wait1 result", result);
}

/* In the order of each round. resident-scene-control.py has the same table. The sleep comes
 * after the handoff so that the worker can block again before the next short operation. */
static const struct {
    const char *name;
    void (*run)(void);
    BOOL timed; /* Must take QPC time over all rounds. */
} operations[] = {
    { "empty", empty, 0 }, { "systime", systime, 0 }, { "poll1", poll1, 0 }, { "poll2", poll2, 0 },
    { "consume", consume, 0 }, { "handoff", handoff, 0 }, { "sleep1", sleep1, 1 }, { "wait1", wait1, 1 },
};
#define OPERATIONS (sizeof(operations) / sizeof(operations[0]))

/* Exactly one page, which the warmup writes. */
static _Alignas(4096) struct { ULONG64 start_tsc, end_tsc, start_qpc, ticks; } samples[ROUNDS][OPERATIONS];
_Static_assert(sizeof(samples) == 128 * 32 && sizeof(samples) == 4096, "128 samples on one page");

static void run_round(ULONG round, LONG64 base)
{
    for (ULONG i = 0; i < OPERATIONS; ++i) {
        ULONG64 first = cycles();
        LONG64 start = counter();
        operations[i].run();
        LONG64 end = counter();
        ULONG64 last = cycles();
        samples[round][i].start_tsc = first;
        samples[round][i].end_tsc = last;
        samples[round][i].start_qpc = (ULONG64)(start - base);
        samples[round][i].ticks = (ULONG64)(end - start);
    }
}

/* The event must be unsignaled once its last signal was consumed. */
static void check_unsignaled(HANDLE event, ULONG code)
{
    ULONG result = WaitForSingleObject(event, 0);
    if (result != WAIT_TIMEOUT) fail(code, "event is still signaled, result", result);
}

static ULONG worker_fail(ULONG code)
{
    __atomic_store_n(&worker_error, code, __ATOMIC_RELEASE);
    return code;
}

/* Answers the warmup, every round, and a last handoff after the measurement, then exits.
 * So it stays alive, and blocked except during handoffs, while anything is measured. */
static ULONG worker(void *argument)
{
    (void)argument;
    for (ULONG i = 0; i < ROUNDS + 2; ++i) {
        if (WaitForSingleObject(ping, LIMIT_MS) != WAIT_OBJECT_0) return worker_fail(WORKER_WAIT);
        if (!SetEvent(pong)) return worker_fail(WORKER_SET);
    }
    return 0;
}

static void join(HANDLE thread)
{
    ULONG code = ~0u;
    ULONG result = WaitForSingleObject(thread, LIMIT_MS);
    if (result != WAIT_OBJECT_0) fail(HANDOFF_JOIN, "worker did not exit, result", result);
    if (!GetExitCodeThread(thread, &code)) fail(HANDOFF_QUERY, "GetExitCodeThread, last error", GetLastError());
    if (code) fail(HANDOFF_EXIT, "worker's exit code", code);
    check_unsignaled(ping, HANDOFF_LEFT);
    check_unsignaled(pong, HANDOFF_LEFT);
    close(thread, HANDOFF_CLOSE);
    close(ping, HANDOFF_CLOSE);
    close(pong, HANDOFF_CLOSE);
}

/* With four 20-digit values, the longest line is 121 bytes, and END is 122. */
static void report(void)
{
    for (ULONG round = 0; round < ROUNDS; ++round)
        for (ULONG i = 0; i < OPERATIONS; ++i)
            DbgPrint("RESIDENT-CONTROL: %lu %s s=%I64u e=%I64u q=%I64u t=%I64u\n", round, operations[i].name,
                     samples[round][i].start_tsc, samples[round][i].end_tsc,
                     samples[round][i].start_qpc, samples[round][i].ticks);
}

__attribute__((noreturn)) void WaitMain(void)
{
    LONG64 frequency = 0;
    if (!QueryPerformanceFrequency(&frequency))
        fail(BAD_FREQUENCY, "QueryPerformanceFrequency, last error", GetLastError());
    if (frequency <= 0) fail(BAD_FREQUENCY, "QPC frequency is not positive", (ULONG64)frequency);
    events[0] = new_event();
    events[1] = new_event();
    ping = new_event();
    pong = new_event();

    HANDLE thread = CreateThread(0, 0, worker, 0, 0, 0);
    if (!thread) fail(HANDOFF_CREATE, "CreateThread, last error", GetLastError());
    run_round(0, 0); /* The warmup. Round 0 overwrites its samples. */
    DbgPrint("RESIDENT-CONTROL: BEGIN hz=%I64u\n", (ULONG64)frequency);

    LONG64 time = system_time();
    ULONG64 first = cycles();
    LONG64 base = counter();
    for (ULONG round = 0; round < ROUNDS; ++round) run_round(round, base);
    ULONG64 ticks = (ULONG64)(counter() - base);
    ULONG64 last = cycles();
    ULONG64 elapsed = (ULONG64)(system_time() - time);

    handoff(); /* Lets the worker exit before its wait can time out during the report. */
    DbgPrint("RESIDENT-CONTROL: END s=%I64u e=%I64u ticks=%I64u nt100=%I64u\n", first, last, ticks, elapsed);
    report();

    for (ULONG i = 0; i < OPERATIONS; ++i) {
        ULONG64 sum = 0;
        for (ULONG round = 0; round < ROUNDS; ++round) sum += samples[round][i].ticks;
        if (operations[i].timed && !sum) fail(COUNTER_STOPPED, operations[i].name, sum);
    }
    if (!elapsed) fail(TIME_STOPPED, "system time did not advance", elapsed);
    join(thread);
    check_unsignaled(events[0], EVENT_LEFT);
    check_unsignaled(events[1], EVENT_LEFT);
    close(events[0], CLOSE_EVENT);
    close(events[1], CLOSE_EVENT);
    DbgPrint("RESIDENT-CONTROL: PASS\n");
    ExitProcess(0);
}
