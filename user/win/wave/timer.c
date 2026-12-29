// winmm.dll: multimedia timers. Independent of waveOut in winmm.c: they need no device or grant.
//
// One worker thread serves every timer. It starts with the first timer and exits, releasing its wake
// event and module reference, when none is left. All state is guarded by one lock, which is never
// held while calling the application.
//
// This is a separate file, with its own lock and entry point, because other tests link winmm.c alone.
#define WIN32_LEAN_AND_MEAN
#include <stdint.h>
#include <windows.h>
#include <mmsystem.h>

enum {
    // The kernel's clock interrupt is fixed at 1 ms (harness/nt-host/engine/boot.c).
    MinPeriod = 1, MaxPeriod = 1000000,
    MaxTimers = 64, // Must divide 2^32: a timer's index is its id modulo this.
    MaxRequests = 32,
};

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID); // winmm.c

struct Timer {
    UINT id; // Zero if the entry is free.
    UINT delay, flags;
    LPTIMECALLBACK target; // Or an event handle.
    DWORD_PTR user;
    uint64_t due;
    BOOL running;   // Its callback is being called.
    BOOL cancelled; // Killed or finished; the entry remains only for `running` and `waiters`.
    HANDLE done;    // For TIME_KILL_SYNCHRONOUS callbacks: set when the last call has returned.
    DWORD waiters;  // Threads in timeKillEvent that use `done`. The last one frees the entry.
};

static CRITICAL_SECTION lock;
static struct Timer timers[MaxTimers];
static UINT sequence; // Makes ids differ between uses of an entry.
static struct {
    HANDLE wake; // NULL if there is no worker.
    HMODULE module;
    DWORD threadId;
} scheduler;
static struct {
    UINT period;
    DWORD count;
} requests[MaxRequests];

// --- clock and periods ------------------------------------------------------

// GetTickCount extended to 64 bits. Lock held. While there are timers, the worker calls this at
// least every MaxPeriod, so no wrap is missed.
static uint64_t clock_now(void)
{
    static uint64_t now;
    now += (DWORD)(GetTickCount() - (DWORD)now);
    return now;
}

MMRESULT WINAPI timeGetDevCaps(LPTIMECAPS caps, UINT bytes)
{
    if (!caps || bytes < sizeof(*caps)) return TIMERR_NOCANDO;
    caps->wPeriodMin = MinPeriod;
    caps->wPeriodMax = MaxPeriod;
    return TIMERR_NOERROR;
}

// The clock always runs at MinPeriod, which satisfies every valid request. So there is no rate to
// change; requests are recorded only so that each timeEndPeriod must match a timeBeginPeriod.
MMRESULT WINAPI timeBeginPeriod(UINT period)
{
    if (period < MinPeriod || period > MaxPeriod) return TIMERR_NOCANDO;
    MMRESULT result = TIMERR_NOCANDO;
    int entry = -1;
    EnterCriticalSection(&lock);
    for (int i = 0; i < MaxRequests; ++i) {
        if (requests[i].count && requests[i].period == period) {
            entry = i;
            break;
        }
        if (!requests[i].count && entry < 0) entry = i;
    }
    if (entry >= 0 && requests[entry].count != 0xffffffff) {
        requests[entry].period = period;
        ++requests[entry].count;
        result = TIMERR_NOERROR;
    }
    LeaveCriticalSection(&lock);
    return result;
}

MMRESULT WINAPI timeEndPeriod(UINT period)
{
    MMRESULT result = TIMERR_NOCANDO;
    EnterCriticalSection(&lock);
    for (int i = 0; i < MaxRequests; ++i)
        if (requests[i].count && requests[i].period == period) {
            --requests[i].count;
            result = TIMERR_NOERROR;
            break;
        }
    LeaveCriticalSection(&lock);
    return result;
}

// --- worker -----------------------------------------------------------------

// Lock held, for this function and those below unless noted.
static void free_timer(struct Timer *timer)
{
    if (timer->done) CloseHandle(timer->done);
    timer->done = NULL;
    timer->id = 0;
}

static struct Timer *earliest(void)
{
    struct Timer *first = NULL;
    for (int i = 0; i < MaxTimers; ++i) {
        struct Timer *timer = &timers[i];
        if (timer->id && !timer->cancelled && (!first || timer->due < first->due)) first = timer;
    }
    return first;
}

// Deliver a due timer. Leaves the lock during a callback. An event is signaled under the lock, which
// cannot block, so that no signal follows timeKillEvent: the application may then close the event.
static void deliver(struct Timer *timer)
{
    if (timer->flags & TIME_CALLBACK_EVENT_SET) SetEvent((HANDLE)timer->target);
    else if (timer->flags & TIME_CALLBACK_EVENT_PULSE) PulseEvent((HANDLE)timer->target);
    else {
        LPTIMECALLBACK target = timer->target;
        UINT id = timer->id;
        DWORD_PTR user = timer->user;
        timer->running = TRUE;
        LeaveCriticalSection(&lock);
        target(id, 0, user, 0, 0);
        EnterCriticalSection(&lock);
        timer->running = FALSE;
    }

    if ((timer->flags & TIME_PERIODIC) && !timer->cancelled) {
        // Stay on the timer's original grid, but skip the points that have passed: a late timer does
        // not catch up in a burst. As it is due only in the future, overdue timers go first.
        uint64_t late = clock_now() - timer->due;
        DWORD missed = late > 0xffffffff ? 0xffffffff / timer->delay : (DWORD)late / timer->delay;
        timer->due += ((uint64_t)missed + 1) * timer->delay;
        return;
    }
    timer->cancelled = TRUE;
    if (timer->waiters) SetEvent(timer->done);
    else free_timer(timer);
}

// Called without the lock.
static DWORD WINAPI timer_worker(LPVOID unused)
{
    (void)unused;
    EnterCriticalSection(&lock);
    for (struct Timer *timer; (timer = earliest());) {
        uint64_t now = clock_now();
        if (timer->due <= now) {
            deliver(timer);
            continue;
        }
        DWORD wait = (DWORD)(timer->due - now); // At most MaxPeriod.
        HANDLE wake = scheduler.wake;
        LeaveCriticalSection(&lock);
        // It fails only if the application closed a handle that is not its own. Do not spin then.
        if (WaitForSingleObject(wake, wait) == WAIT_FAILED) Sleep(1);
        EnterCriticalSection(&lock);
    }
    // From here on, a new timer starts a new worker.
    HANDLE wake = scheduler.wake;
    HMODULE module = scheduler.module;
    scheduler.wake = NULL;
    LeaveCriticalSection(&lock);
    CloseHandle(wake);
    FreeLibraryAndExitThread(module, 0);
    return 0;
}

// Takes over both arguments if it succeeds. The new thread first waits for the lock.
static BOOL start_worker(HANDLE wake, HMODULE module)
{
    HANDLE thread = CreateThread(NULL, 0, timer_worker, NULL, 0, &scheduler.threadId);
    if (!thread) return FALSE;
    SetThreadPriority(thread, THREAD_PRIORITY_HIGHEST); // Best effort: callbacks are nearer their time.
    CloseHandle(thread); // Nobody joins the worker; its module reference keeps this code loaded.
    scheduler.wake = wake;
    scheduler.module = module;
    return TRUE;
}

// --- timers -----------------------------------------------------------------

// Returns the new timer's id, or zero. Every timer has the clock's resolution, the best there is,
// whatever `resolution` allows.
MMRESULT WINAPI timeSetEvent(UINT delay, UINT resolution, LPTIMECALLBACK target, DWORD_PTR user, UINT flags)
{
    (void)resolution;
    const UINT events = TIME_CALLBACK_EVENT_SET | TIME_CALLBACK_EVENT_PULSE;
    if (delay < MinPeriod || delay > MaxPeriod || !target) return 0;
    if (flags & ~(UINT)(TIME_PERIODIC | events | TIME_KILL_SYNCHRONOUS)) return 0;
    if ((flags & events) == events) return 0;

    UINT id = 0;
    HANDLE done = NULL, wake = NULL;
    HMODULE module = NULL;
    if ((flags & TIME_KILL_SYNCHRONOUS) && !(flags & events)) {
        done = CreateEventW(NULL, TRUE, FALSE, NULL);
        if (!done) return 0;
    }
    EnterCriticalSection(&lock);
    if (!scheduler.wake) {
        // Taking a module reference needs the loader lock, whose owner may be waiting for ours.
        LeaveCriticalSection(&lock);
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)timer_worker, &module)) {
            module = NULL;
            goto release;
        }
        wake = CreateEventW(NULL, FALSE, FALSE, NULL);
        if (!wake) goto release;
        EnterCriticalSection(&lock);
    }

    UINT index = 0;
    while (index < MaxTimers && timers[index].id) ++index;
    if (index == MaxTimers) goto unlock;
    if (!scheduler.wake) { // Otherwise another thread has started one meanwhile.
        if (!start_worker(wake, module)) goto unlock;
        wake = NULL;
        module = NULL;
    }
    do id = ++sequence * MaxTimers + index;
    while (!id);
    struct Timer *timer = &timers[index];
    timer->id = id;
    timer->delay = delay;
    timer->flags = flags;
    timer->target = target;
    timer->user = user;
    timer->due = clock_now() + delay;
    timer->running = timer->cancelled = FALSE;
    timer->done = done;
    timer->waiters = 0;
    done = NULL;
    SetEvent(scheduler.wake);
unlock:
    LeaveCriticalSection(&lock);
release:
    if (wake) CloseHandle(wake);
    if (module) FreeLibrary(module); // Not the last reference: our caller has one.
    if (done) CloseHandle(done);
    return id;
}

// With TIME_KILL_SYNCHRONOUS, no callback is running once this returns, whatever the result, unless
// it was called from a timer callback. Those all run on the worker, which cannot wait for itself.
MMRESULT WINAPI timeKillEvent(UINT id)
{
    struct Timer *timer = &timers[id % MaxTimers];
    MMRESULT result = MMSYSERR_INVALPARAM;
    EnterCriticalSection(&lock);
    if (!id || timer->id != id) goto unlock;
    if (!timer->cancelled) {
        timer->cancelled = TRUE;
        result = TIMERR_NOERROR;
        if (!timer->running) {
            free_timer(timer);
            SetEvent(scheduler.wake); // It may have been the last timer.
            goto unlock;
        }
    }
    // Either the callback is running, or it has returned and other threads are still leaving here.
    if (timer->done && GetCurrentThreadId() != scheduler.threadId) {
        HANDLE done = timer->done;
        ++timer->waiters;
        LeaveCriticalSection(&lock);
        WaitForSingleObject(done, INFINITE);
        EnterCriticalSection(&lock);
        if (!--timer->waiters) free_timer(timer);
    }
unlock:
    LeaveCriticalSection(&lock);
    return result;
}

// The DLL's entry point.
BOOL WINAPI WinmmMain(HINSTANCE instance, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) InitializeCriticalSection(&lock);
    BOOL result = DllMain(instance, reason, terminating);
    // A worker would have kept the DLL loaded, so there is none to wait for here.
    if (reason == DLL_PROCESS_DETACH && !terminating) DeleteCriticalSection(&lock);
    return result;
}
