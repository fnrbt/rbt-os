// A multimedia timer application. The device is absent throughout: timers must not need it.
//
// Times are only checked against lower bounds, which hold on a machine of any load. host.skew moves
// GetTickCount but not waits in progress; setting another timer makes the worker look at the clock.
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include "host.h"
#include <windows.h>
#include <mmsystem.h>

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "timers.c:%d: %s\n", __LINE__, #condition); \
        exit(1); \
    } \
} while (0)
#define OK(call) CHECK((call) == TIMERR_NOERROR)
// Wait for another thread. Bounded by real time, whatever host.skew is.
#define EVENTUALLY(condition) do { \
    int tries = 10000; \
    while (!(condition) && --tries) Sleep(1); \
    CHECK(tries); \
} while (0)

enum { MaxDelay = 1000000, MaxTicks = 16, MaxIds = 1000 };

BOOL WINAPI WinmmMain(HINSTANCE, DWORD, LPVOID);

struct Probe {
    atomic_int calls;             // Counted when a callback is about to return.
    atomic_uint id;               // As the callback was told.
    atomic_uint ticks[MaxTicks];  // When the first callbacks began.
    DWORD busy;                   // Sleep this long in each.
    DWORD skew;                   // Advance the clock by this in the first.
};

static void check_callback(UINT message, DWORD_PTR first, DWORD_PTR second)
{
    CHECK(host_lock_depth() == 0 && message == 0 && first == 0 && second == 0);
}

static void probe_callback(UINT id, UINT message, DWORD_PTR user, DWORD_PTR first, DWORD_PTR second)
{
    struct Probe *probe = (struct Probe *)user;
    check_callback(message, first, second);
    int call = probe->calls;
    CHECK(id && (!call || probe->id == id));
    probe->id = id;
    if (!call) host.skew += probe->skew;
    if (call < MaxTicks) probe->ticks[call] = timeGetTime();
    if (probe->busy) Sleep(probe->busy);
    ++probe->calls;
}

static UINT set_probe(struct Probe *probe, UINT delay, UINT flags)
{
    UINT id = timeSetEvent(delay, 0, probe_callback, (DWORD_PTR)probe, flags);
    CHECK(id);
    return id;
}

// The worker has gone, with its event and module reference. The test holds `handles` of its own.
static void check_released(int handles)
{
    EVENTUALLY(host.handles == handles && host.modules == 0);
    CHECK(host.violations == 0 && host.submissions == 0);
}

// Make the worker look at the clock, and wait until it has.
static void nudge(void)
{
    struct Probe probe = {0};
    set_probe(&probe, 1, TIME_ONESHOT);
    EVENTUALLY(probe.calls == 1);
}

// --- periods and parameters -------------------------------------------------

static void test_periods(void)
{
    TIMECAPS caps = {0};
    CHECK(timeGetDevCaps(NULL, sizeof(caps)) == TIMERR_NOCANDO);
    CHECK(timeGetDevCaps(&caps, sizeof(caps) - 1) == TIMERR_NOCANDO && !caps.wPeriodMax);
    OK(timeGetDevCaps(&caps, sizeof(caps)));
    CHECK(caps.wPeriodMin == 1 && caps.wPeriodMax == MaxDelay);

    CHECK(timeBeginPeriod(0) == TIMERR_NOCANDO && timeEndPeriod(0) == TIMERR_NOCANDO);
    CHECK(timeBeginPeriod(MaxDelay + 1) == TIMERR_NOCANDO && timeEndPeriod(MaxDelay + 1) == TIMERR_NOCANDO);
    CHECK(timeEndPeriod(1) == TIMERR_NOCANDO);
    OK(timeBeginPeriod(1));
    OK(timeBeginPeriod(MaxDelay));
    OK(timeBeginPeriod(1));
    CHECK(timeEndPeriod(2) == TIMERR_NOCANDO);
    OK(timeEndPeriod(MaxDelay));
    CHECK(timeEndPeriod(MaxDelay) == TIMERR_NOCANDO);
    OK(timeEndPeriod(1));
    OK(timeEndPeriod(1));
    CHECK(timeEndPeriod(1) == TIMERR_NOCANDO);

    // The record of distinct periods is bounded. When it is full, those in it still work.
    UINT count = 0;
    while (count < MaxIds && timeBeginPeriod(count + 1) == TIMERR_NOERROR) ++count;
    CHECK(count >= 16 && count < MaxIds);
    CHECK(timeEndPeriod(count + 1) == TIMERR_NOCANDO);
    OK(timeBeginPeriod(1));
    OK(timeEndPeriod(1));
    for (UINT period = 1; period <= count; ++period) OK(timeEndPeriod(period));
    CHECK(timeEndPeriod(1) == TIMERR_NOCANDO);
    check_released(0);
}

static void test_parameters(void)
{
    struct Probe probe = {0};
    DWORD_PTR user = (DWORD_PTR)&probe;
    CHECK(!timeSetEvent(0, 0, probe_callback, user, TIME_ONESHOT));
    CHECK(!timeSetEvent(MaxDelay + 1, 0, probe_callback, user, TIME_ONESHOT));
    CHECK(!timeSetEvent(0xffffffff, 0, probe_callback, user, TIME_PERIODIC));
    CHECK(!timeSetEvent(1, 0, NULL, user, TIME_ONESHOT));
    CHECK(!timeSetEvent(1, 0, NULL, user, TIME_CALLBACK_EVENT_SET));
    CHECK(!timeSetEvent(1, 0, probe_callback, user, 2));
    CHECK(!timeSetEvent(1, 0, probe_callback, user, 0x80000000));
    CHECK(!timeSetEvent(1, 0, probe_callback, user, TIME_CALLBACK_EVENT_SET | TIME_CALLBACK_EVENT_PULSE));
    CHECK(host.handles == 0 && host.modules == 0);
    CHECK(timeKillEvent(0) == MMSYSERR_INVALPARAM);
    CHECK(timeKillEvent(12345) == MMSYSERR_INVALPARAM);
    CHECK(timeKillEvent(0xffffffff) == MMSYSERR_INVALPARAM);
    Sleep(20);
    CHECK(probe.calls == 0);
}

// --- delivery ---------------------------------------------------------------

static const DWORD_PTR Wide = 0xfedcba9876543210;
static atomic_int wideCalls;

static void wide_callback(UINT id, UINT message, DWORD_PTR user, DWORD_PTR first, DWORD_PTR second)
{
    check_callback(message, first, second);
    CHECK(id && user == Wide);
    ++wideCalls;
}

static void test_one_shot(void)
{
    CHECK(timeSetEvent(1, 1, wide_callback, Wide, TIME_ONESHOT));
    EVENTUALLY(wideCalls == 1);

    struct Probe probe = {0};
    DWORD before = timeGetTime();
    UINT id = set_probe(&probe, 30, TIME_ONESHOT | TIME_KILL_SYNCHRONOUS);
    EVENTUALLY(probe.calls == 1);
    CHECK(probe.id == id && probe.ticks[0] - before >= 30);
    check_released(0);
    CHECK(timeKillEvent(id) == MMSYSERR_INVALPARAM);
    Sleep(50);
    CHECK(probe.calls == 1 && wideCalls == 1);

    // Killed before it is due, even though that is long from now: the worker leaves at once.
    probe = (struct Probe){0};
    id = set_probe(&probe, MaxDelay, TIME_ONESHOT);
    OK(timeKillEvent(id));
    CHECK(timeKillEvent(id) == MMSYSERR_INVALPARAM);
    check_released(0);
    CHECK(probe.calls == 0);
}

static void test_periodic(void)
{
    struct Probe probe = {0};
    DWORD before = timeGetTime();
    UINT id = set_probe(&probe, 10, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
    EVENTUALLY(probe.calls >= 5);
    OK(timeKillEvent(id));
    int calls = probe.calls;
    CHECK(probe.id == id);
    for (int i = 0; i < 5; ++i) CHECK(probe.ticks[i] - before >= (i + 1) * 10u);
    Sleep(40);
    CHECK(probe.calls == calls);
    check_released(0);
}

// A periodic timer that is a hundred periods late runs once for them, not a hundred times.
static void test_catch_up(void)
{
    struct Probe probe = {.skew = 1000};
    UINT id = set_probe(&probe, 10, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
    EVENTUALLY(probe.calls >= 5);
    OK(timeKillEvent(id));
    CHECK(probe.ticks[4] - probe.ticks[0] > 30);
    check_released(0);
}

// Callbacks that take longer than their period hold up neither other timers nor timeKillEvent.
static void test_starvation(void)
{
    struct Probe slow[2] = {{.busy = 5}, {.busy = 5}}, other = {0}, once = {0};
    UINT first = set_probe(&slow[0], 1, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
    UINT second = set_probe(&slow[1], 1, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
    UINT third = set_probe(&other, 5, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
    set_probe(&once, 20, TIME_ONESHOT);
    EVENTUALLY(slow[0].calls >= 5 && slow[1].calls >= 5 && other.calls >= 5 && once.calls == 1);
    OK(timeKillEvent(first));
    OK(timeKillEvent(second));
    OK(timeKillEvent(third));
    check_released(0);
}

static void test_wraparound(void)
{
    struct Probe once = {0}, periodic = {0};
    host.skew += (0xffffffffu - 200) - GetTickCount();
    DWORD before = timeGetTime();
    set_probe(&once, 300, TIME_ONESHOT);
    UINT id = set_probe(&periodic, 50, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
    EVENTUALLY(once.calls == 1 && periodic.calls >= 6);
    OK(timeKillEvent(id));
    CHECK(once.ticks[0] < before && once.ticks[0] - before >= 300); // Across the wrap.
    for (int i = 0; i < 6; ++i) CHECK(periodic.ticks[i] - before >= (i + 1) * 50u);
    check_released(0);

    // The longest delay, neither early nor lost.
    struct Probe distant = {0};
    host.skew += (0xffffffffu - MaxDelay / 2) - GetTickCount();
    before = timeGetTime();
    set_probe(&distant, MaxDelay, TIME_ONESHOT);
    host.skew += 900000;
    nudge();
    CHECK(distant.calls == 0);
    host.skew += 100000;
    nudge();
    EVENTUALLY(distant.calls == 1);
    CHECK(distant.ticks[0] - before >= MaxDelay);
    check_released(0);
}

// --- cancellation -----------------------------------------------------------

struct Blocker {
    HANDLE entered, gate;
    atomic_bool returned;
    UINT id;
    atomic_int killed, stale; // Results of kill_thread.
};

static void blocking_callback(UINT id, UINT message, DWORD_PTR user, DWORD_PTR first, DWORD_PTR second)
{
    struct Blocker *blocker = (struct Blocker *)user;
    (void)id;
    check_callback(message, first, second);
    SetEvent(blocker->entered);
    CHECK(WaitForSingleObject(blocker->gate, INFINITE) == WAIT_OBJECT_0); // The test's own waits are bounded.
    blocker->returned = true;
}

static DWORD kill_thread(LPVOID argument)
{
    struct Blocker *blocker = argument;
    MMRESULT result = timeKillEvent(blocker->id);
    CHECK(blocker->returned);
    CHECK(result == TIMERR_NOERROR || result == MMSYSERR_INVALPARAM);
    ++*(result == TIMERR_NOERROR ? &blocker->killed : &blocker->stale);
    return 0;
}

static void check_kill_running(UINT kind)
{
    struct Blocker blocker = {
        .entered = CreateEventW(NULL, FALSE, FALSE, NULL), .gate = CreateEventW(NULL, FALSE, FALSE, NULL),
    };
    // Without the flag, the kill does not wait.
    blocker.id = timeSetEvent(1, 0, blocking_callback, (DWORD_PTR)&blocker, kind);
    CHECK(blocker.id && WaitForSingleObject(blocker.entered, 10000) == WAIT_OBJECT_0);
    OK(timeKillEvent(blocker.id));
    CHECK(!blocker.returned);
    CHECK(timeKillEvent(blocker.id) == MMSYSERR_INVALPARAM);
    SetEvent(blocker.gate);
    check_released(2);
    CHECK(blocker.returned && WaitForSingleObject(blocker.entered, 0) == WAIT_TIMEOUT);

    // With it, every kill waits for the callback, and one of them is the one that succeeds.
    blocker.returned = false;
    blocker.id = timeSetEvent(1, 0, blocking_callback, (DWORD_PTR)&blocker, kind | TIME_KILL_SYNCHRONOUS);
    CHECK(blocker.id && WaitForSingleObject(blocker.entered, 10000) == WAIT_OBJECT_0);
    CHECK(host_await_blocked(1)); // The callback, at the gate.
    HANDLE threads[3];
    for (int i = 0; i < 3; ++i) threads[i] = CreateThread(NULL, 0, kill_thread, &blocker, 0, NULL);
    CHECK(host_await_blocked(4)); // And every kill. Only now may the callback return.
    CHECK(!blocker.returned && blocker.killed == 0 && blocker.stale == 0);
    SetEvent(blocker.gate);
    for (int i = 0; i < 3; ++i) {
        CHECK(WaitForSingleObject(threads[i], 10000) == WAIT_OBJECT_0);
        CloseHandle(threads[i]);
    }
    CHECK(blocker.killed == 1 && blocker.stale == 2);
    check_released(2);
    CHECK(WaitForSingleObject(blocker.entered, 0) == WAIT_TIMEOUT);
    CloseHandle(blocker.entered);
    CloseHandle(blocker.gate);
}

struct Chain {
    atomic_int calls;
    UINT victim; // Another timer to kill.
    int again;   // Timers still to set, each from the callback of the one before.
};

static void chain_callback(UINT id, UINT message, DWORD_PTR user, DWORD_PTR first, DWORD_PTR second)
{
    struct Chain *chain = (struct Chain *)user;
    check_callback(message, first, second);
    OK(timeKillEvent(id)); // Itself, which must not wait.
    CHECK(timeKillEvent(id) == MMSYSERR_INVALPARAM);
    if (chain->victim) OK(timeKillEvent(chain->victim));
    chain->victim = 0;
    if (chain->again) {
        --chain->again;
        UINT next = timeSetEvent(1, 0, chain_callback, user, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
        CHECK(next && next != id);
    }
    ++chain->calls;
}

static void test_cancellation(void)
{
    check_kill_running(TIME_ONESHOT);
    check_kill_running(TIME_PERIODIC);

    struct Probe victim = {0};
    struct Chain chain = {.again = 5};
    chain.victim = set_probe(&victim, MaxDelay, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
    CHECK(timeSetEvent(1, 0, chain_callback, (DWORD_PTR)&chain, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS));
    EVENTUALLY(chain.calls == 6);
    check_released(0);
    CHECK(chain.calls == 6 && victim.calls == 0);
}

// --- events -----------------------------------------------------------------

static UINT set_event_timer(HANDLE event, UINT delay, UINT flags)
{
    UINT id = timeSetEvent(delay, 0, (LPTIMECALLBACK)event, 0, flags);
    CHECK(id);
    return id;
}

static void test_events(void)
{
    HANDLE event = CreateEventW(NULL, FALSE, FALSE, NULL), manual = CreateEventW(NULL, TRUE, FALSE, NULL);
    UINT id = set_event_timer(event, 5, TIME_CALLBACK_EVENT_SET);
    CHECK(WaitForSingleObject(event, 10000) == WAIT_OBJECT_0);
    CHECK(timeKillEvent(id) == MMSYSERR_INVALPARAM);
    check_released(2);

    // Once the kill returns there are no more signals, so the event can be closed.
    id = set_event_timer(event, 5, TIME_PERIODIC | TIME_CALLBACK_EVENT_SET | TIME_KILL_SYNCHRONOUS);
    for (int i = 0; i < 3; ++i) CHECK(WaitForSingleObject(event, 10000) == WAIT_OBJECT_0);
    OK(timeKillEvent(id));
    WaitForSingleObject(event, 0); // Perhaps signaled just before.
    CHECK(WaitForSingleObject(event, 30) == WAIT_TIMEOUT);
    check_released(2);

    // A pulse ends a wait but, unlike a set, leaves nothing behind.
    HANDLE events[] = {event, manual};
    for (int i = 0; i < 2; ++i) {
        id = set_event_timer(events[i], 5, TIME_PERIODIC | TIME_CALLBACK_EVENT_PULSE);
        for (int j = 0; j < 3; ++j) CHECK(WaitForSingleObject(events[i], 10000) == WAIT_OBJECT_0);
        OK(timeKillEvent(id));
        CHECK(WaitForSingleObject(events[i], 0) == WAIT_TIMEOUT);
        set_event_timer(events[i], 1, TIME_ONESHOT | TIME_CALLBACK_EVENT_PULSE);
        check_released(2);
        CHECK(WaitForSingleObject(events[i], 0) == WAIT_TIMEOUT);
    }
    CloseHandle(event);
    CloseHandle(manual);
    check_released(0);
}

// --- capacity and races -----------------------------------------------------

static void test_capacity(void)
{
    static UINT ids[MaxIds];
    struct Probe probe = {0};
    int count = 0;
    while (count < MaxIds) {
        UINT id = timeSetEvent(MaxDelay, 0, probe_callback, (DWORD_PTR)&probe, TIME_KILL_SYNCHRONOUS);
        if (!id) break;
        for (int i = 0; i < count; ++i) CHECK(ids[i] != id);
        ids[count++] = id;
    }
    CHECK(count >= 16 && count < MaxIds);
    CHECK(host.modules == 1 && host.handles == count + 1); // One worker, and nothing left by the failure.

    OK(timeKillEvent(ids[count / 2])); // Its entry can be used again, under another id.
    UINT id = set_probe(&probe, MaxDelay, TIME_ONESHOT);
    for (int i = 0; i < count; ++i) CHECK(ids[i] != id);
    CHECK(timeKillEvent(ids[count / 2]) == MMSYSERR_INVALPARAM);
    ids[count / 2] = id;
    for (int i = 0; i < count; ++i) OK(timeKillEvent(ids[i]));
    check_released(0);
    CHECK(probe.calls == 0);
}

// After a synchronous kill, the probe goes out of scope: AddressSanitizer reports a later callback.
static DWORD race_thread(LPVOID argument)
{
    for (int i = 0; i < 300; ++i) {
        struct Probe probe = {0};
        UINT kind = i & 1 ? TIME_PERIODIC : TIME_ONESHOT;
        UINT id = set_probe(&probe, 1 + i % 2, kind | TIME_KILL_SYNCHRONOUS);
        Sleep((DWORD)(i + (int)(intptr_t)argument) % 4);
        MMRESULT result = timeKillEvent(id);
        int calls = probe.calls;
        if (kind == TIME_PERIODIC) CHECK(result == TIMERR_NOERROR);
        else CHECK(calls <= 1 && (result == TIMERR_NOERROR || (result == MMSYSERR_INVALPARAM && calls == 1)));
        sched_yield();
        CHECK(probe.calls == calls);
    }
    return 0;
}

static void test_races(void)
{
    for (int count = 1; count <= 4; count += 3) { // Alone, a thread makes workers start and exit most.
        HANDLE threads[4];
        for (int i = 0; i < count; ++i)
            threads[i] = CreateThread(NULL, 0, race_thread, (LPVOID)(intptr_t)i, 0, NULL);
        for (int i = 0; i < count; ++i) {
            CHECK(WaitForSingleObject(threads[i], 30000) == WAIT_OBJECT_0);
            CloseHandle(threads[i]);
        }
        check_released(0);
    }
}

int main(void)
{
    host.granted = false;
    CHECK(WinmmMain(NULL, DLL_PROCESS_ATTACH, NULL));
    CHECK(waveOutGetNumDevs() == 0);
#define RUN(test) (test(), puts("PASS " #test))
    RUN(test_periods);
    RUN(test_parameters);
    RUN(test_one_shot);
    RUN(test_periodic);
    RUN(test_catch_up);
    RUN(test_starvation);
    RUN(test_wraparound);
    RUN(test_cancellation);
    RUN(test_events);
    RUN(test_capacity);
    RUN(test_races);
    CHECK(WinmmMain(NULL, DLL_PROCESS_DETACH, NULL));
}
