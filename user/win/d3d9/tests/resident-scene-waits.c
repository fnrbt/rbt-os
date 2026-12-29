/* The resident scene's timers and waits, without its graphics: a freestanding
 * Win64 program which imports only KERNEL32 and NTDLL. Its entry is WaitMain.
 *
 * Each phase warms up, then takes 16 samples of QPC ticks. A sample is one
 * operation, or a block of 16 where a single one may be below QPC's resolution.
 * Costs are only reported. What must hold is every return value, that neither
 * clock goes backward, and that both advance across the phases which time out.
 *
 * Success ends with "RESIDENT-WAIT: PASS" and exit code 0. Each kind of failure
 * prints one "RESIDENT-WAIT: FAIL" line and has its own exit code. */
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

#define SAMPLES  16u
#define BLOCK    16u
#define LIMIT_MS 2000u /* Bounds each wait for the other thread. */

/* Exit codes. */
enum {
    BAD_FREQUENCY = 1, BAD_COUNTER, COUNTER_BACKWARD, BAD_TIME, TIME_BACKWARD,
    CREATE_EVENT = 10, CLOSE_EVENT,
    COUNTER_STOPPED = 15, TIME_STOPPED,
    WAIT1_RESULT = 20,
    POLL2_RESULT = 30,
    CONSUME_SET = 40, CONSUME_RESULT, CONSUME_LEFT,
    HANDOFF_CREATE = 50, HANDOFF_SET, HANDOFF_WAIT, HANDOFF_JOIN, HANDOFF_QUERY,
    HANDOFF_EXIT, HANDOFF_LEFT, HANDOFF_CLOSE,
    WORKER_WAIT = 60, WORKER_SET,
};

static HANDLE events[2];
static HANDLE ping, pong;
static ULONG worker_error; /* Atomic: the worker's own exit code, if it failed. */
static LONG64 latest_counter, latest_time;

static __attribute__((noreturn, noinline)) void fail(ULONG code, const char *what, ULONG64 value)
{
    DbgPrint("RESIDENT-WAIT: FAIL code=%lu %s value=%I64u\n", code, what, value);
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

static void sleep1(void) { Sleep(1); }

static void wait1(void)
{
    ULONG result = WaitForSingleObject(events[0], 1);
    if (result != WAIT_TIMEOUT) fail(WAIT1_RESULT, "wait1 result", result);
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

/* Answers the warmup and every sample, then exits. */
static ULONG worker(void *argument)
{
    (void)argument;
    for (ULONG i = 0; i < SAMPLES + 1; ++i) {
        if (WaitForSingleObject(ping, LIMIT_MS) != WAIT_OBJECT_0) return worker_fail(WORKER_WAIT);
        if (!SetEvent(pong)) return worker_fail(WORKER_SET);
    }
    return 0;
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

/* The caller has warmed up. Nothing is logged until the phase is over. */
static void measure(const char *name, void (*operation)(void), ULONG batch, BOOL timed)
{
    ULONG64 total = 0, least = ~0ULL, most = 0;
    LONG64 before = system_time();
    for (ULONG sample = 0; sample < SAMPLES; ++sample) {
        LONG64 start = counter();
        for (ULONG i = 0; i < batch; ++i) operation();
        ULONG64 ticks = (ULONG64)(counter() - start);
        total += ticks;
        if (ticks < least) least = ticks;
        if (ticks > most) most = ticks;
    }
    ULONG64 elapsed = (ULONG64)(system_time() - before);
    if (timed && !total) fail(COUNTER_STOPPED, name, total);
    if (timed && !elapsed) fail(TIME_STOPPED, name, elapsed);
    DbgPrint("RESIDENT-WAIT: %s samples=%lu batch=%lu ticks=%I64u min=%I64u max=%I64u nt100=%I64u\n",
             name, SAMPLES, batch, total, least, most, elapsed);
}

static void run_handoff(void)
{
    ULONG code = ~0u;
    ping = new_event();
    pong = new_event();
    HANDLE thread = CreateThread(0, 0, worker, 0, 0, 0);
    if (!thread) fail(HANDOFF_CREATE, "CreateThread, last error", GetLastError());

    handoff(); /* Also waits for the worker to start. */
    measure("handoff", handoff, 1, 0);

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

__attribute__((noreturn)) void WaitMain(void)
{
    LONG64 frequency = 0;
    if (!QueryPerformanceFrequency(&frequency))
        fail(BAD_FREQUENCY, "QueryPerformanceFrequency, last error", GetLastError());
    if (frequency <= 0) fail(BAD_FREQUENCY, "QPC frequency is not positive", (ULONG64)frequency);
    events[0] = new_event();
    events[1] = new_event();
    counter();
    system_time();
    DbgPrint("RESIDENT-WAIT: BEGIN hz=%I64u\n", (ULONG64)frequency);

    sleep1();
    measure("sleep1", sleep1, 1, 1);

    wait1();
    measure("wait1", wait1, 1, 1);

    poll2();
    measure("poll2", poll2, BLOCK, 0);

    consume();
    check_unsignaled(events[0], CONSUME_LEFT);
    measure("consume", consume, BLOCK, 0);
    check_unsignaled(events[0], CONSUME_LEFT);

    run_handoff();

    close(events[0], CLOSE_EVENT);
    close(events[1], CLOSE_EVENT);
    DbgPrint("RESIDENT-WAIT: PASS\n");
    ExitProcess(0);
}
