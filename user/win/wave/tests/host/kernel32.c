// KERNEL32 over pthreads, and a device that follows harness/nt-host/engine/wave.c.
#include <stdbool.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include "host.h"
#include "windows.h"

struct Object {
    enum { Event, Thread, File } kind;
    bool manual, signaled;
    bool closed;                // A thread closed while running, which frees the object when it ends.
    unsigned waiters, released; // Auto-reset event: waits in progress, and those a pulse has ended.
    unsigned pulses;            // Manual-reset event: each pulse ends all waits begun before it.
    LPTHREAD_START_ROUTINE entry;
    LPVOID argument;
};

struct Host host = {.granted = true};

static pthread_mutex_t mutex = PTHREAD_MUTEX_INITIALIZER; // Guards objects and the device.
static pthread_cond_t changed = PTHREAD_COND_INITIALIZER;
static pthread_cond_t blockedChanged = PTHREAD_COND_INITIALIZER;
static unsigned blocked;     // Threads blocked in WaitForSingleObject.
static struct Object *owner; // File holding the claim.
static DWORD pending[HostPeriods]; // Sizes of the host.depth outstanding periods, a ring from `oldest`.
static DWORD oldest, polls;        // Polls of the oldest period so far.
static _Thread_local struct Object *currentThread;
static _Thread_local DWORD lastError;
static _Thread_local int lockDepth;

void host_hold(void)
{
    pthread_mutex_lock(&mutex);
    host.hold = true;
    pthread_mutex_unlock(&mutex);
}

int host_lock_depth(void) { return lockDepth; }

int host_await_blocked(unsigned count)
{
    struct timespec deadline;
    clock_gettime(CLOCK_REALTIME, &deadline);
    deadline.tv_sec += 30;
    int status = 0;
    pthread_mutex_lock(&mutex);
    while (blocked != count && !status) status = pthread_cond_timedwait(&blockedChanged, &mutex, &deadline);
    bool reached = blocked == count;
    pthread_mutex_unlock(&mutex);
    return reached;
}

static BOOL fail(DWORD error)
{
    lastError = error;
    return FALSE;
}

static struct Object *new_object(int kind)
{
    struct Object *object = calloc(1, sizeof(*object));
    if (!object) abort();
    object->kind = kind;
    ++host.handles;
    return object;
}

// --- threads and events -----------------------------------------------------

DWORD GetLastError(void) { return lastError; }

DWORD GetCurrentThreadId(void)
{
    static atomic_uint next = 1;
    static _Thread_local DWORD id;
    if (!id) id = next++;
    return id;
}

static void finish_thread(void)
{
    pthread_mutex_lock(&mutex);
    currentThread->signaled = true;
    if (currentThread->closed) free(currentThread);
    currentThread = NULL;
    pthread_cond_broadcast(&changed);
    pthread_mutex_unlock(&mutex);
}

struct Start {
    struct Object *object;
    DWORD id;
    bool ready;
};

static void *run_thread(void *argument)
{
    struct Start *start = argument;
    struct Object *object = currentThread = start->object;
    LPTHREAD_START_ROUTINE entry = object->entry;
    LPVOID parameter = object->argument;
    pthread_mutex_lock(&mutex);
    start->id = GetCurrentThreadId();
    start->ready = true; // `start` is gone after this.
    pthread_cond_broadcast(&changed);
    pthread_mutex_unlock(&mutex);
    entry(parameter);
    finish_thread();
    return NULL;
}

HANDLE CreateThread(void *security, size_t stack, LPTHREAD_START_ROUTINE entry, LPVOID argument, DWORD flags, DWORD *id)
{
    (void)security, (void)stack, (void)flags;
    struct Object *object = new_object(Thread);
    object->manual = true;
    object->entry = entry;
    object->argument = argument;
    struct Start start = {.object = object};
    pthread_t thread;
    if (pthread_create(&thread, NULL, run_thread, &start)) abort();
    pthread_detach(thread);
    pthread_mutex_lock(&mutex);
    while (!start.ready) pthread_cond_wait(&changed, &mutex);
    pthread_mutex_unlock(&mutex);
    if (id) *id = start.id;
    return object;
}

BOOL SetThreadPriority(HANDLE thread, int priority) { return (void)thread, (void)priority, TRUE; }

HANDLE CreateEventW(void *security, BOOL manual, BOOL signaled, LPCWSTR name)
{
    (void)security, (void)name;
    struct Object *object = new_object(Event);
    object->manual = manual;
    object->signaled = signaled;
    return object;
}

BOOL SetEvent(HANDLE handle)
{
    pthread_mutex_lock(&mutex);
    ((struct Object *)handle)->signaled = true;
    pthread_cond_broadcast(&changed);
    pthread_mutex_unlock(&mutex);
    return TRUE;
}

// End the waits in progress, all or one according to the event's kind, and leave it not signaled.
BOOL PulseEvent(HANDLE handle)
{
    struct Object *object = handle;
    pthread_mutex_lock(&mutex);
    // An earlier SetEvent whose waiter has not run yet has already ended that wait.
    if (object->signaled && object->released < object->waiters) ++object->released;
    if (object->released < object->waiters) ++object->released;
    ++object->pulses;
    object->signaled = false;
    pthread_cond_broadcast(&changed);
    pthread_mutex_unlock(&mutex);
    return TRUE;
}

DWORD WaitForSingleObject(HANDLE handle, DWORD milliseconds)
{
    struct Object *object = handle;
    struct timespec deadline;
    clock_gettime(CLOCK_REALTIME, &deadline);
    uint64_t nanoseconds = (uint64_t)deadline.tv_nsec + (uint64_t)milliseconds * 1000000;
    deadline.tv_sec += (time_t)(nanoseconds / 1000000000);
    deadline.tv_nsec = (long)(nanoseconds % 1000000000);

    int status = 0;
    pthread_mutex_lock(&mutex);
    unsigned pulses = object->pulses;
    bool pulsed = false;
    if (!object->manual) ++object->waiters;
    // The mutex is held from here until the thread sleeps, so whoever sees the count finds it asleep.
    bool blocks = !object->signaled;
    if (blocks) {
        ++blocked;
        pthread_cond_broadcast(&blockedChanged);
    }
    while (!object->signaled && !pulsed && !status) {
        status = milliseconds == INFINITE ? pthread_cond_wait(&changed, &mutex)
                                          : pthread_cond_timedwait(&changed, &mutex, &deadline);
        pulsed = object->manual ? object->pulses != pulses : object->released > 0;
    }
    if (blocks) {
        --blocked;
        pthread_cond_broadcast(&blockedChanged);
    }
    bool signaled = object->signaled || pulsed;
    if (!object->manual) {
        --object->waiters;
        if (pulsed) --object->released;
        else object->signaled = false;
    }
    pthread_mutex_unlock(&mutex);
    return signaled ? WAIT_OBJECT_0 : WAIT_TIMEOUT;
}

void InitializeCriticalSection(CRITICAL_SECTION *section)
{
    pthread_mutexattr_t attributes;
    pthread_mutexattr_init(&attributes);
    pthread_mutexattr_settype(&attributes, PTHREAD_MUTEX_RECURSIVE);
    pthread_mutex_init(section, &attributes);
    pthread_mutexattr_destroy(&attributes);
}

void DeleteCriticalSection(CRITICAL_SECTION *section) { pthread_mutex_destroy(section); }

void EnterCriticalSection(CRITICAL_SECTION *section)
{
    pthread_mutex_lock(section);
    ++lockDepth;
}

void LeaveCriticalSection(CRITICAL_SECTION *section)
{
    --lockDepth;
    pthread_mutex_unlock(section);
}

// --- time and modules -------------------------------------------------------

DWORD GetTickCount(void)
{
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (DWORD)((uint64_t)now.tv_sec * 1000 + (uint64_t)now.tv_nsec / 1000000) + host.skew;
}

void Sleep(DWORD milliseconds)
{
    struct timespec time = {milliseconds / 1000, (long)(milliseconds % 1000) * 1000000};
    nanosleep(&time, NULL);
}

BOOL DisableThreadLibraryCalls(HMODULE module) { return (void)module, TRUE; }

BOOL GetModuleHandleExW(DWORD flags, LPCWSTR address, HMODULE *module)
{
    if (flags != GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS || !address) return fail(ERROR_INVALID_PARAMETER);
    ++host.modules;
    *module = &host;
    return TRUE;
}

BOOL FreeLibrary(HMODULE module)
{
    if (module != &host) abort();
    --host.modules;
    return TRUE;
}

void FreeLibraryAndExitThread(HMODULE module, DWORD code)
{
    (void)code;
    FreeLibrary(module);
    finish_thread();
    pthread_exit(NULL);
}

// --- device -----------------------------------------------------------------

HANDLE CreateFileW(LPCWSTR path, DWORD access, DWORD share, void *security, DWORD disposition, DWORD flags, HANDLE template)
{
    static const WCHAR expected[] = L"\\\\.\\RbtWave";
    (void)security, (void)template;
    if (memcmp(path, expected, sizeof(expected)) || access != (GENERIC_READ | GENERIC_WRITE) ||
        share != (FILE_SHARE_READ | FILE_SHARE_WRITE) || disposition != OPEN_EXISTING || flags) {
        ++host.violations;
        fail(ERROR_INVALID_PARAMETER);
        return INVALID_HANDLE_VALUE;
    }
    if (!host.granted) {
        fail(ERROR_FILE_NOT_FOUND);
        return INVALID_HANDLE_VALUE;
    }
    return new_object(File);
}

BOOL CloseHandle(HANDLE handle)
{
    struct Object *object = handle;
    if (!object || handle == INVALID_HANDLE_VALUE) abort();
    pthread_mutex_lock(&mutex);
    if (owner == object) owner = NULL; // As in wave.c, pending periods outlive their owner.
    bool running = object->kind == Thread && !object->signaled;
    if (running) object->closed = true;
    pthread_mutex_unlock(&mutex);
    --host.handles;
    if (!running) free(object);
    return TRUE;
}

static DWORD retire_oldest(void)
{
    DWORD bytes = pending[oldest];
    oldest = (oldest + 1) % HostPeriods;
    polls = 0;
    --host.depth;
    return bytes;
}

// Completion is retired by the poll that reports it, one period at a time, never by time.
static DWORD poll_device(void)
{
    if (!host.depth || (host.hold && !host.step) || !polls++) return 0;
    if (host.step) --host.step;
    host.consumed += pending[oldest]; // Before depth, so that depth 0 means all is counted.
    return retire_oldest();
}

static DWORD control(struct Object *file, DWORD code, const void *in, DWORD inBytes, void *out, DWORD outBytes, DWORD *returned)
{
    switch (code) {
    case 0x222000:
        if (inBytes || outBytes) break;
        return host.granted ? 0 : ERROR_NOT_READY;
    case 0x222004:
        if (inBytes || outBytes) break;
        if (host.foreign || (owner && owner != file)) return ERROR_SHARING_VIOLATION;
        if (host.busyClaims) {
            --host.busyClaims;
            return ERROR_BUSY;
        }
        poll_device();
        if (host.depth) return ERROR_BUSY;
        owner = file;
        return 0;
    case 0x222008:
        if (lockDepth) ++host.violations; // Device I/O under a lock would stall the application.
        if (owner != file || !in || outBytes || inBytes < 4 || inBytes > 4096 || inBytes % 4 ||
            host.depth == HostPeriods) break;
        if (host.failSubmit) return ERROR_IO_DEVICE;
        if (host.bytes + inBytes > sizeof(host.captured)) abort();
        memcpy(host.captured + host.bytes, in, inBytes);
        host.bytes += inBytes;
        pending[(oldest + host.depth) % HostPeriods] = inBytes;
        ++host.submissions; // Before depth, so that a test seeing the depth sees this, too.
        ++host.depth;
        return 0;
    case 0x22200c:
        if (lockDepth) ++host.violations;
        if (owner != file || inBytes || !out || outBytes != 4) break;
        if (host.failPoll) {
            if (host.depth) retire_oldest(); // Failed, not consumed.
            return ERROR_IO_DEVICE;
        }
        DWORD consumed = poll_device();
        if (consumed && host.shortCount) consumed -= 4;
        memcpy(out, &consumed, 4);
        *returned = 4;
        return 0;
    }
    ++host.violations;
    return ERROR_INVALID_PARAMETER;
}

BOOL DeviceIoControl(HANDLE file, DWORD code, void *in, DWORD inBytes, void *out, DWORD outBytes, DWORD *returned, void *overlapped)
{
    if (!returned || overlapped) abort();
    *returned = 0;
    pthread_mutex_lock(&mutex);
    DWORD error = control(file, code, in, inBytes, out, outBytes, returned);
    pthread_mutex_unlock(&mutex);
    return error ? fail(error) : TRUE;
}
