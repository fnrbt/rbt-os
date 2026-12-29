/* Host regression test of desktop_admit for waits, and for signals without an output.
 * wait_capture_test.sh extracts the code under test into guest.inc and production.inc.
 * Only what lies below it is imitated: client memory and its probe (admit), the pool,
 * and the current thread.
 *
 * The probe and pool counts come from those doubles. Before waits had storage in GUEST,
 * each one took the generic path, which still serves waits inside a callback. By the
 * source, that path probes each input twice (policy, then split_buffer) and allocates one
 * CAPTURE plus one buffer per input:
 *
 *                              probes      allocations
 *                              old  new    old  new
 *     no timeout, one object    0    0      1    0
 *     timeout, one object       2    1      2    0
 *     timeout, many objects     4    2      3    0
 *     signal, no output         0    0      1    0
 *
 * "measure" runs both paths and checks these counts. Its times are only reported. */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <time.h>

typedef uint64_t ULONG64;
typedef uint32_t ULONG;
typedef int32_t LONG;
typedef uint16_t USHORT, WCHAR;
typedef int32_t NTSTATUS;
typedef uint8_t BOOLEAN, UCHAR;
typedef size_t SIZE_T;
typedef void *PVOID, *HANDLE;
typedef union { int64_t QuadPart; } LARGE_INTEGER;
#define VOID void
#define TRUE 1
#define FALSE 0
#define MAXLONG 0x7fffffff
#define PAGE_SIZE 4096
#define GUEST_ARGS 16
#define GUI_BASE 0x1000u
#define MAXIMUM_WAIT_OBJECTS 64
#define RBT_NT_SPLIT_TRACE 1
#define DECLSPEC_ALIGN(n) __attribute__((aligned(n)))
#define NT_SUCCESS(status) ((status) >= 0)
#define NtCurrentProcess() ((HANDLE)(intptr_t)-1)
#define NtCurrentThread()  ((HANDLE)(intptr_t)-2)
#define RtlCopyMemory(to, from, size) memcpy(to, from, size)
#define RtlZeroMemory(to, size)       memset(to, 0, size)
#define STATUS_SUCCESS                ((NTSTATUS)0)
#define STATUS_PENDING                ((NTSTATUS)0x00000103)
#define STATUS_ACCESS_VIOLATION       ((NTSTATUS)0xC0000005)
#define STATUS_INVALID_HANDLE         ((NTSTATUS)0xC0000008)
#define STATUS_INVALID_PARAMETER      ((NTSTATUS)0xC000000D)
#define STATUS_ACCESS_DENIED          ((NTSTATUS)0xC0000022)
#define STATUS_INSUFFICIENT_RESOURCES ((NTSTATUS)0xC000009A)
#define STATUS_NOT_SUPPORTED          ((NTSTATUS)0xC00000BB)
#define STATUS_INVALID_PARAMETER_1    ((NTSTATUS)0xC00000EF)
#define STATUS_DRIVER_INTERNAL_ERROR  ((NTSTATUS)0xC0000183)
#define STATUS_RETRY                  ((NTSTATUS)0xC000022D)

#define CHECK(condition) \
    do { \
        if (!(condition)) { \
            fprintf(stderr, "%s:%d: %s: %s\n", __FILE__, __LINE__, __func__, #condition); \
            exit(1); \
        } \
    } while (0)

/* For split_capture.h, which no wait uses this part of. */
typedef struct { USHORT Length, MaximumLength; WCHAR *Buffer; } UNICODE_STRING;
typedef struct { union { NTSTATUS Status; PVOID Pointer; }; ULONG64 Information; } IO_STATUS_BLOCK;

/* split.c numbers these from NT's own table. Here they need only differ. */
enum {
    SERVICE_WaitForSingleObject = 1, SERVICE_WaitForMultipleObjects, SERVICE_DelayExecution,
    SERVICE_SignalAndWaitForSingleObject, SERVICE_WaitForKeyedEvent, SERVICE_ReleaseKeyedEvent,
    SERVICE_SetEvent, SERVICE_ResetEvent, SERVICE_PulseEvent, SERVICE_ReleaseMutant,
    SERVICE_ReleaseSemaphore, SERVICE_CancelTimer, SERVICE_ClearEvent,
    SERVICE_SetEventBoostPriority, SERVICE_SetIoCompletion, /* These share a policy case with the last. */
    SERVICE_TestAlert, SERVICE_CreateKey, SERVICE_OpenKey, SERVICE_Continue, SERVICE_RaiseException,
    SERVICE_CallbackReturn, SERVICE_ReadFile, SERVICE_WriteFile, SERVICE_UnmapViewOfSection,
    SERVICE_FreeVirtualMemory, SERVICE_ProtectVirtualMemory, SERVICES
};

#include "guest.inc"
static GUEST guest;

/* ---- The current thread, and its kernel stack: a nested call is at a lower address. */
typedef struct { PVOID CallbackStack; ULONG ContextSwitches; } KTHREAD;
typedef struct { ULONG64 Unused; } KTRAP_FRAME, *PKTRAP_FRAME;
static KTHREAD thread;
static KTRAP_FRAME frames[2];
#define NESTED (&frames[0])
#define OUTER  (&frames[1])
static KTHREAD *KeGetCurrentThread(VOID) { return &thread; }
static PVOID PsGetCurrentThread(VOID) { return &thread; }
static PVOID PsGetCurrentProcess(VOID) { return &frames; }

/* ---- The pool */
enum { NonPagedPool, PagedPool };
static unsigned long allocations, frees;
static PVOID ExAllocatePoolWithTag(int type, SIZE_T size, ULONG tag)
{
    (void)type;
    (void)tag;
    PVOID block = malloc(size);
    CHECK(block);
    ++allocations;
    return block;
}
static VOID ExFreePool(PVOID block)
{
    ++frees;
    free(block);
}
static VOID ObDereferenceObject(PVOID object) { CHECK(!object); }

static unsigned lines; /* Of trace output. */
static VOID DbgPrint(const char *format, ...)
{
    (void)format;
    ++lines;
}

/* ---- Client memory */
#define PAGES 3
static unsigned char *client;
static BOOLEAN mapped[PAGES];
static unsigned long probes;
static VOID (*onProbe)(VOID);  /* What other threads do while a probe yields. */
static unsigned long yieldAt;  /* The probe that yields, or zero for all of them. */
static BOOLEAN outputs;        /* Set by a test whose calls have outputs. No wait has any. */

/* The yield comes after the verdict: an answer that is already stale is the worst case. */
static BOOLEAN admit(GUEST *g, ULONG64 va, SIZE_T size, BOOLEAN write)
{
    const ULONG64 start = (ULONG64)client, end = va + size;
    CHECK(g == &guest && (!write || outputs));
    ++probes;
    if (!size || end <= va || va < start || end > start + PAGES * PAGE_SIZE) return FALSE;
    for (SIZE_T page = (va - start) / PAGE_SIZE; page <= (end - 1 - start) / PAGE_SIZE; ++page)
        if (!mapped[page]) return FALSE;
    if (onProbe && (!yieldAt || probes == yieldAt)) {
        ++thread.ContextSwitches;
        onProbe();
    }
    return TRUE;
}

/* A wait uses little of this header. */
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wunused-function"
#include "split_capture.h"
#pragma GCC diagnostic pop

/* ---- What desktop_admit calls for other services only */
static BOOLEAN split_extent(ULONG64 va, ULONG64 *start, ULONG64 *end)
{
    (void)va;
    (void)start;
    (void)end;
    abort();
}
static BOOLEAN split_resident(GUEST *g, ULONG64 va, SIZE_T size, BOOLEAN write)
{
    (void)g;
    (void)va;
    (void)size;
    (void)write;
    abort();
}
static NTSTATUS split_gui_capture(CAPTURE *cap, ULONG service, ULONG64 *a, ULONG count)
{
    (void)cap;
    (void)service;
    (void)a;
    (void)count;
    abort();
}
static NTSTATUS desktop_context(GUEST *g, ULONG64 *argument)
{
    (void)g;
    (void)argument;
    abort();
}
static NTSTATUS desktop_record(GUEST *g, ULONG64 *argument)
{
    (void)g;
    (void)argument;
    abort();
}
static NTSTATUS desktop_result(GUEST *g, ULONG64 *argument)
{
    (void)g;
    (void)argument;
    abort();
}
static BOOLEAN desktop_classes_open(ULONG64 *argument)
{
    (void)argument;
    abort();
}
static BOOLEAN desktop_classes_root(const VOID *attributes)
{
    (void)attributes;
    abort();
}
static const UCHAR ntArguments[SERVICES];

#include "production.inc"

/* ---- The test */
#define HANDLES ((ULONG64)client + 8)
#define TIMEOUT ((ULONG64)client + PAGE_SIZE + 3) /* NT's own copy accepts any alignment. */
#define UNMAPPED ((ULONG64)client + 2 * PAGE_SIZE)
#define PROCESS (~0ull)
#define THREAD  (~1ull)
#define KERNEL  0xffffffff80000004ull
#define FILL    0xa5

static ULONG64 call[GUEST_ARGS], asked[GUEST_ARGS];

static VOID access_page(SIZE_T page, BOOLEAN allow)
{
    CHECK(!mprotect(client + page * PAGE_SIZE, PAGE_SIZE, allow ? PROT_READ | PROT_WRITE : PROT_NONE));
    mapped[page] = allow;
}

static VOID client_store(ULONG64 va, ULONG64 value) { memcpy((PVOID)va, &value, sizeof(value)); }
static ULONG64 load(ULONG64 va)
{
    ULONG64 value;
    memcpy(&value, (PVOID)va, sizeof(value));
    return value;
}

static VOID reset(VOID)
{
    CHECK(!captures && !captureBytes && allocations == frees);
    memset(&thread, 0, sizeof(thread));
    memset(&guest, FILL, sizeof(guest));
    access_page(0, TRUE);
    access_page(1, TRUE);
    access_page(2, FALSE);
    for (ULONG i = 0; i < MAXIMUM_WAIT_OBJECTS + 1; ++i) client_store(HANDLES + 8 * i, 4 * (i + 1));
    client_store(TIMEOUT, (ULONG64)-10000);
    allocations = frees = probes = 0;
    onProbe = NULL;
    yieldAt = 0;
    outputs = FALSE;
}

/* As RbtSplitBegin does it. The arguments that a service does not have are filled too,
 * to show that nothing changes them. */
static NTSTATUS ask(PKTRAP_FRAME trap, ULONG service, ULONG64 a, ULONG64 b, ULONG64 c, ULONG64 d, ULONG64 e)
{
    const ULONG64 given[] = { a, b, c, d, e };
    ULONG number = service;
    memset(call, FILL, sizeof(call));
    memcpy(call, given, sizeof(given));
    memcpy(asked, call, sizeof(call));
    NTSTATUS status = desktop_admit(&guest, trap, &number, call, 5);
    CHECK(number == service);
    return status;
}

/* Every argument but these is what the client passed. */
static BOOLEAN kept(unsigned but)
{
    for (ULONG i = 0; i < GUEST_ARGS; ++i)
        if (!(but & (1u << i)) && call[i] != asked[i]) return FALSE;
    return TRUE;
}

static BOOLEAN untouched(const VOID *at, SIZE_T size)
{
    for (SIZE_T i = 0; i < size; ++i)
        if (((const UCHAR *)at)[i] != FILL) return FALSE;
    return TRUE;
}

/* The end of a call that took the generic path. */
static VOID finish(PKTRAP_FRAME trap)
{
    CAPTURE *cap = split_find(&thread, trap);
    CHECK(cap && cap->Sealed);
    CHECK(split_finish(cap, 0, FALSE) == 0);
}

static const struct { ULONG Service, Timeout; BOOLEAN Required; } single[] = {
    { SERVICE_DelayExecution, 1, TRUE },
    { SERVICE_WaitForSingleObject, 2, FALSE },
    { SERVICE_SignalAndWaitForSingleObject, 3, FALSE },
    { SERVICE_WaitForKeyedEvent, 3, FALSE },
    { SERVICE_ReleaseKeyedEvent, 3, FALSE },
};

/* Two table handles, or whatever else is a plain value there, and the timeout. */
static NTSTATUS ask_single(unsigned i, ULONG64 timeout)
{
    ULONG64 a[5] = { 4, 8, 1, 1, 0x1234567800000001ull };
    a[single[i].Timeout] = timeout;
    return ask(OUTER, single[i].Service, a[0], a[1], a[2], a[3], a[4]);
}

static VOID test_timeouts(VOID)
{
    for (unsigned i = 0; i < sizeof(single) / sizeof(single[0]); ++i) {
        const ULONG t = single[i].Timeout;
        reset();
        CHECK(ask_single(i, TIMEOUT) == STATUS_SUCCESS);
        CHECK(probes == 1 && !allocations && !captures);
        CHECK(call[t] == (ULONG64)&guest.WaitTimeout && kept(1u << t));
        client_store(TIMEOUT, 77);
        CHECK(guest.WaitTimeout.QuadPart == -10000);
        CHECK(untouched(guest.WaitHandles, sizeof(guest.WaitHandles)));

        reset();
        CHECK(ask_single(i, 0) == (single[i].Required ? STATUS_ACCESS_VIOLATION : STATUS_SUCCESS));
        CHECK(kept(0) && !allocations && untouched(&guest, sizeof(guest)));
        CHECK(probes == (single[i].Required ? 1 : 0));

        /* Not mapped, half mapped, above everything, and wrapping. */
        const ULONG64 bad[] = { UNMAPPED, UNMAPPED - 4, 0x7ffffffffff8ull, ~0ull - 3 };
        for (unsigned j = 0; j < sizeof(bad) / sizeof(bad[0]); ++j) {
            reset();
            CHECK(ask_single(i, bad[j]) == STATUS_ACCESS_VIOLATION);
            CHECK(kept(0) && probes == 1 && !allocations && untouched(&guest, sizeof(guest)));
        }
    }
}

static VOID test_handles(VOID)
{
    static const struct { ULONG Service; ULONG64 First, Second; NTSTATUS Status; } cases[] = {
        { SERVICE_WaitForSingleObject, PROCESS, 0, STATUS_SUCCESS },
        { SERVICE_WaitForSingleObject, THREAD, 0, STATUS_SUCCESS },
        { SERVICE_WaitForSingleObject, MAXLONG, 0, STATUS_SUCCESS },
        { SERVICE_WaitForSingleObject, 0, 0, STATUS_INVALID_HANDLE },
        { SERVICE_WaitForSingleObject, KERNEL, 0, STATUS_INVALID_HANDLE },
        { SERVICE_WaitForSingleObject, 0x80000000ull, 0, STATUS_INVALID_HANDLE },
        { SERVICE_WaitForSingleObject, 0x100000004ull, 0, STATUS_INVALID_HANDLE },
        { SERVICE_SignalAndWaitForSingleObject, 4, PROCESS, STATUS_SUCCESS },
        { SERVICE_SignalAndWaitForSingleObject, 4, THREAD, STATUS_SUCCESS },
        { SERVICE_SignalAndWaitForSingleObject, PROCESS, 4, STATUS_INVALID_HANDLE },
        { SERVICE_SignalAndWaitForSingleObject, KERNEL, 4, STATUS_INVALID_HANDLE },
        { SERVICE_SignalAndWaitForSingleObject, 4, KERNEL, STATUS_INVALID_HANDLE },
        { SERVICE_SignalAndWaitForSingleObject, 4, 0, STATUS_INVALID_HANDLE },
        /* The second argument is a key, which may be any value. */
        { SERVICE_WaitForKeyedEvent, 0, KERNEL, STATUS_SUCCESS },
        { SERVICE_WaitForKeyedEvent, PROCESS, 1, STATUS_INVALID_HANDLE },
        { SERVICE_WaitForKeyedEvent, KERNEL, 1, STATUS_INVALID_HANDLE },
        { SERVICE_ReleaseKeyedEvent, 0, KERNEL, STATUS_SUCCESS },
        { SERVICE_ReleaseKeyedEvent, THREAD, 1, STATUS_INVALID_HANDLE },
    };
    for (unsigned i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        reset();
        CHECK(ask(OUTER, cases[i].Service, cases[i].First, cases[i].Second, 0, 0, 0) == cases[i].Status);
        CHECK(kept(0) && !probes && !allocations && untouched(&guest, sizeof(guest)));
    }
}

static VOID test_many(VOID)
{
    static const ULONG64 counts[] = { 1, 2, MAXIMUM_WAIT_OBJECTS, 0xabcd000000000003ull };
    for (unsigned i = 0; i < sizeof(counts) / sizeof(counts[0]); ++i) {
        const ULONG count = (ULONG)counts[i];
        reset();
        client_store(HANDLES, PROCESS);
        if (count > 1) client_store(HANDLES + 8, THREAD);
        CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, counts[i], HANDLES, 1, 0x100, TIMEOUT) == STATUS_SUCCESS);
        CHECK(probes == 2 && !allocations && !captures && kept(1u << 1 | 1u << 4));
        CHECK(call[1] == (ULONG64)guest.WaitHandles && call[4] == (ULONG64)&guest.WaitTimeout);
        memset(client, 0, 2 * PAGE_SIZE);
        CHECK(guest.WaitTimeout.QuadPart == -10000);
        for (ULONG j = 0; j < count; ++j)
            CHECK(guest.WaitHandles[j] == (j == 0 ? PROCESS : j == 1 ? THREAD : 4 * (j + 1)));
        CHECK(untouched(&guest.WaitHandles[count], (MAXIMUM_WAIT_OBJECTS - count) * sizeof(guest.WaitHandles[0])));

        reset();
        CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, counts[i], HANDLES, 1, 0, 0) == STATUS_SUCCESS);
        CHECK(probes == 1 && !allocations && kept(1u << 1) && untouched(&guest.WaitTimeout, sizeof(LARGE_INTEGER)));
    }

    static const ULONG64 badCounts[] = { 0, MAXIMUM_WAIT_OBJECTS + 1, 0xffffffffull, 0x100000000ull };
    for (unsigned i = 0; i < sizeof(badCounts) / sizeof(badCounts[0]); ++i) {
        reset();
        CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, badCounts[i], HANDLES, 1, 0, TIMEOUT) ==
              STATUS_INVALID_PARAMETER_1);
        CHECK(kept(0) && !probes && !allocations && untouched(&guest, sizeof(guest)));
    }

    static const ULONG64 badHandles[] = { 0, KERNEL, 0x80000000ull, ~2ull };
    for (unsigned i = 0; i < sizeof(badHandles) / sizeof(badHandles[0]); ++i) {
        reset();
        client_store(HANDLES + 8 * (MAXIMUM_WAIT_OBJECTS - 1), badHandles[i]);
        CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, MAXIMUM_WAIT_OBJECTS, HANDLES, 1, 0, TIMEOUT) ==
              STATUS_INVALID_HANDLE);
        CHECK(kept(0) && !allocations && untouched(&guest.WaitTimeout, sizeof(LARGE_INTEGER)));
        /* A bad pointer is reported before a bad handle. */
        CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, MAXIMUM_WAIT_OBJECTS, HANDLES, 1, 0, UNMAPPED) ==
              STATUS_ACCESS_VIOLATION);
        CHECK(kept(0) && !allocations);
    }

    static const ULONG64 badArrays[] = { 0, 1, ~0ull - 7 };
    for (unsigned i = 0; i < sizeof(badArrays) / sizeof(badArrays[0]); ++i) {
        reset();
        CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, 2, badArrays[i], 1, 0, 0) == STATUS_ACCESS_VIOLATION);
        CHECK(kept(0) && probes == 1 && !allocations && untouched(&guest, sizeof(guest)));
    }
    reset(); /* The second handle is on a page that is not mapped. */
    CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, 2, UNMAPPED - 8, 1, 0, 0) == STATUS_ACCESS_VIOLATION);
    CHECK(kept(0) && !allocations && untouched(&guest, sizeof(guest)));
}

/* ---- Another thread runs while a probe yields */
static VOID change_timeout(VOID) { client_store(TIMEOUT, (ULONG64)-20000); }
static VOID change_handles(VOID) { client_store(HANDLES, 0x40); }
static VOID spoil_handles(VOID) { client_store(HANDLES, KERNEL); }
static VOID revoke_handles(VOID) { access_page(0, FALSE); }
static VOID revoke_timeout(VOID) { access_page(1, FALSE); }
static VOID do_nothing(VOID) { }

static VOID test_switches(VOID)
{
    reset();
    onProbe = change_timeout;
    yieldAt = 1;
    CHECK(ask(OUTER, SERVICE_WaitForSingleObject, 4, 0, TIMEOUT, 0, 0) == STATUS_SUCCESS);
    CHECK(probes == 2 && !allocations && guest.WaitTimeout.QuadPart == -20000);

    /* The admitted page is gone. To read it before the retry would be a SIGSEGV. */
    for (unsigned i = 0; i < sizeof(single) / sizeof(single[0]); ++i) {
        reset();
        onProbe = revoke_timeout;
        yieldAt = 1;
        CHECK(ask_single(i, TIMEOUT) == STATUS_ACCESS_VIOLATION);
        CHECK(probes == 2 && !allocations && kept(0) && untouched(&guest, sizeof(guest)));
    }

    /* The second probe is the timeout's, after the handles have been captured. */
    static const struct { VOID (*Hook)(VOID); NTSTATUS Status; unsigned long Probes; } many[] = {
        { change_handles, STATUS_SUCCESS, 4 },
        { change_timeout, STATUS_SUCCESS, 4 },
        /* The first attempt passes on the handles that it captured. */
        { spoil_handles, STATUS_INVALID_HANDLE, 4 },
        { revoke_handles, STATUS_ACCESS_VIOLATION, 3 },
        { revoke_timeout, STATUS_ACCESS_VIOLATION, 4 },
    };
    for (unsigned i = 0; i < sizeof(many) / sizeof(many[0]); ++i) {
        reset();
        onProbe = many[i].Hook;
        yieldAt = 2;
        CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, 2, HANDLES, 1, 0, TIMEOUT) == many[i].Status);
        CHECK(probes == many[i].Probes && !allocations);
        if (many[i].Status == STATUS_SUCCESS) {
            CHECK(guest.WaitHandles[0] == (many[i].Hook == change_handles ? 0x40 : 4) && guest.WaitHandles[1] == 8);
            CHECK(guest.WaitTimeout.QuadPart == (many[i].Hook == change_timeout ? -20000 : -10000));
        } else CHECK(kept(0) && untouched(&guest.WaitTimeout, sizeof(LARGE_INTEGER)));
    }
}

static VOID test_exhaustion(VOID)
{
    reset();
    onProbe = do_nothing;
    unsigned before = lines;
    CHECK(ask(OUTER, SERVICE_WaitForSingleObject, 4, 0, TIMEOUT, 0, 0) == STATUS_RETRY);
    CHECK(probes == CAPTURE_ATTEMPTS && !allocations && kept(0) && untouched(&guest, sizeof(guest)));
    CHECK(lines == before + 1);
    /* Each service is reported once. */
    CHECK(ask(OUTER, SERVICE_WaitForSingleObject, 4, 0, TIMEOUT, 0, 0) == STATUS_RETRY && lines == before + 1);

    reset();
    onProbe = do_nothing;
    CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, 2, HANDLES, 1, 0, TIMEOUT) == STATUS_RETRY);
    CHECK(probes == 2 * CAPTURE_ATTEMPTS && !allocations && kept(0));
    CHECK(untouched(&guest.WaitTimeout, sizeof(LARGE_INTEGER)));
}

/* A wait inside a callback takes the generic path and leaves the snapshot alone. */
static VOID test_nested(VOID)
{
    GUEST outer;
    reset();
    CHECK(ask(OUTER, SERVICE_WaitForMultipleObjects, 3, HANDLES, 1, 0, TIMEOUT) == STATUS_SUCCESS && !allocations);
    memcpy(&outer, &guest, sizeof(guest));
    thread.CallbackStack = &frames;
    client_store(HANDLES, 0x40);
    client_store(TIMEOUT, (ULONG64)-20000);

    probes = 0;
    CHECK(ask(NESTED, SERVICE_WaitForMultipleObjects, 2, HANDLES, 1, 0, TIMEOUT) == STATUS_SUCCESS);
    CHECK(allocations == 3 && probes == 4 && kept(1u << 1 | 1u << 4));
    CHECK(call[1] != HANDLES && call[1] != (ULONG64)guest.WaitHandles);
    CHECK(call[4] != TIMEOUT && call[4] != (ULONG64)&guest.WaitTimeout);
    CHECK(load(call[1]) == 0x40 && load(call[1] + 8) == 8 && (int64_t)load(call[4]) == -20000);
    finish(NESTED);
    CHECK(!memcmp(&outer, &guest, sizeof(guest)));

    for (unsigned i = 0; i < sizeof(single) / sizeof(single[0]); ++i) {
        ULONG64 a[5] = { 4, 8, 1, 1, 0 };
        const ULONG t = single[i].Timeout;
        a[t] = TIMEOUT;
        const unsigned long before = allocations;
        CHECK(ask(NESTED, single[i].Service, a[0], a[1], a[2], a[3], a[4]) == STATUS_SUCCESS);
        CHECK(allocations == before + 2 && call[t] != (ULONG64)&guest.WaitTimeout);
        CHECK((int64_t)load(call[t]) == -20000);
        finish(NESTED);
    }

    /* Refused calls neither. */
    client_store(HANDLES, KERNEL);
    CHECK(ask(NESTED, SERVICE_WaitForMultipleObjects, 2, HANDLES, 1, 0, TIMEOUT) == STATUS_INVALID_HANDLE);
    CHECK(ask(NESTED, SERVICE_WaitForSingleObject, 4, 0, UNMAPPED, 0, 0) == STATUS_ACCESS_VIOLATION);
    CHECK(!memcmp(&outer, &guest, sizeof(guest)) && !captures);
}

/* A call that a callback abandoned must not be there when the wait returns. */
static VOID test_unwind(VOID)
{
    reset();
    thread.CallbackStack = &frames;
    CHECK(ask(NESTED, SERVICE_WaitForSingleObject, 4, 0, TIMEOUT, 0, 0) == STATUS_SUCCESS);
    CHECK(split_find(&thread, NESTED) && frees == 0);
    thread.CallbackStack = NULL;
    CHECK(ask(OUTER, SERVICE_WaitForSingleObject, 4, 0, TIMEOUT, 0, 0) == STATUS_SUCCESS);
    CHECK(!captures && allocations == 2 && frees == 2);
}

/* ---- Signals. Output is the argument for the previous state or count, if there is one. */
static const struct { ULONG Service, Output; SIZE_T Bytes; } signals[] = {
    { SERVICE_SetEvent, 1, 4 },
    { SERVICE_ResetEvent, 1, 4 },
    { SERVICE_PulseEvent, 1, 4 },
    { SERVICE_ReleaseMutant, 1, 4 },
    { SERVICE_ReleaseSemaphore, 2, 4 },
    { SERVICE_CancelTimer, 1, 1 },
    { SERVICE_ClearEvent, 0, 0 },
};
#define SIGNALS (sizeof(signals) / sizeof(signals[0]))

/* The other arguments are not zero, so only the right one can stand for "no output". */
static NTSTATUS ask_signal(PKTRAP_FRAME trap, unsigned i, ULONG64 handle, ULONG64 output)
{
    ULONG64 a[5] = { handle, 1, 1, 1, 1 };
    if (signals[i].Output) a[signals[i].Output] = output;
    return ask(trap, signals[i].Service, a[0], a[1], a[2], a[3], a[4]);
}

static VOID test_signals(VOID)
{
    static const struct { ULONG64 Handle; NTSTATUS Status; } handles[] = {
        { 4, STATUS_SUCCESS },
        { MAXLONG, STATUS_SUCCESS },
        { 0, STATUS_INVALID_HANDLE },
        { PROCESS, STATUS_INVALID_HANDLE },
        { THREAD, STATUS_INVALID_HANDLE },
        { KERNEL, STATUS_INVALID_HANDLE },
        { 0x80000000ull, STATUS_INVALID_HANDLE },
        { 0x100000004ull, STATUS_INVALID_HANDLE },
    };
    for (unsigned i = 0; i < SIGNALS; ++i)
        for (unsigned j = 0; j < sizeof(handles) / sizeof(handles[0]); ++j) {
            reset();
            CHECK(ask_signal(OUTER, i, handles[j].Handle, 0) == handles[j].Status);
            CHECK(kept(0) && !probes && !allocations && !captures && untouched(&guest, sizeof(guest)));
        }
}

/* With an output, a signal takes the generic path and publishes as before. */
static VOID test_signal_outputs(VOID)
{
    for (unsigned i = 0; i < SIGNALS; ++i) {
        const ULONG out = signals[i].Output;
        const SIZE_T bytes = signals[i].Bytes;
        UCHAR expected[8];
        if (!out) continue;
        reset();
        outputs = TRUE;
        memcpy(expected, (PVOID)TIMEOUT, sizeof(expected));
        CHECK(ask_signal(OUTER, i, 4, TIMEOUT) == STATUS_SUCCESS);
        CHECK(allocations == 2 && probes == 2 && kept(1u << out) && call[out] != TIMEOUT);
        CHECK(untouched(&guest, sizeof(guest)));
        /* What the service does. The client sees it at the end of the call, and no more than it. */
        memset((PVOID)call[out], 0x11, bytes);
        CHECK(!memcmp(expected, (PVOID)TIMEOUT, sizeof(expected)));
        finish(OUTER);
        memset(expected, 0x11, bytes);
        CHECK(!memcmp(expected, (PVOID)TIMEOUT, sizeof(expected)));

        /* Not mapped, in the kernel, and zero in the low half only. */
        const ULONG64 bad[] = { UNMAPPED, KERNEL, 0x100000000ull };
        for (unsigned j = 0; j < sizeof(bad) / sizeof(bad[0]); ++j) {
            reset();
            outputs = TRUE;
            CHECK(ask_signal(OUTER, i, 4, bad[j]) == STATUS_ACCESS_VIOLATION);
            CHECK(kept(0) && probes == 1 && !allocations && untouched(&guest, sizeof(guest)));
        }
        reset();
        CHECK(ask_signal(OUTER, i, KERNEL, TIMEOUT) == STATUS_INVALID_HANDLE);
        CHECK(kept(0) && !probes && !allocations);
    }
}

/* Inside a callback a signal has a CAPTURE even without an output, and leaves both the
 * interrupted call and the wait snapshot alone. */
static VOID test_signal_nested(VOID)
{
    reset();
    CHECK(ask(OUTER, SERVICE_TestAlert, 0, 0, 0, 0, 0) == STATUS_SUCCESS);
    CAPTURE *outer = split_find(&thread, OUTER);
    CHECK(outer && allocations == 1);
    thread.CallbackStack = &frames;
    for (unsigned i = 0; i < SIGNALS; ++i) {
        const unsigned long before = allocations;
        CHECK(ask_signal(NESTED, i, 4, 0) == STATUS_SUCCESS);
        CHECK(allocations == before + 1 && !probes && kept(0));
        finish(NESTED);
        CHECK(ask_signal(NESTED, i, KERNEL, 0) == STATUS_INVALID_HANDLE);
        CHECK(!split_find(&thread, NESTED) && split_find(&thread, OUTER) == outer);
    }
    CHECK(untouched(&guest, sizeof(guest)));
    thread.CallbackStack = NULL;
    finish(OUTER);

    /* A call that a callback abandoned must be gone, whether the signal is admitted or not. */
    for (unsigned i = 0; i < SIGNALS; ++i)
        for (unsigned refused = 0; refused < 2; ++refused) {
            reset();
            thread.CallbackStack = &frames;
            CHECK(ask_signal(NESTED, i, 4, 0) == STATUS_SUCCESS && captures && !frees);
            thread.CallbackStack = NULL;
            CHECK(ask_signal(OUTER, i, refused ? KERNEL : 4, 0) ==
                  (refused ? STATUS_INVALID_HANDLE : STATUS_SUCCESS));
            CHECK(!captures && allocations == 1 && frees == 1);
        }
}

static VOID test_others(VOID)
{
    static const ULONG64 none[GUEST_ARGS];
    ULONG64 all[GUEST_ARGS];
    unsigned waits = 0, silent = 0;
    memset(all, FILL, sizeof(all));
    for (ULONG service = 0; service < 2 * GUI_BASE; ++service) {
        ULONG t = 0, again = 0;
        const BOOLEAN direct = desktop_direct(service, none, &t), full = desktop_direct(service, all, &again);
        CHECK(t == again && (direct || (!full && !t)));
        if (!direct) continue;
        if (t) {
            ++waits;
            CHECK(full && service >= SERVICE_WaitForSingleObject && service <= SERVICE_ReleaseKeyedEvent);
        } else {
            ++silent;
            CHECK(service >= SERVICE_SetEvent && service <= SERVICE_ClearEvent);
            CHECK(full == (service == SERVICE_ClearEvent));
        }
    }
    CHECK(waits == 6 && silent == SIGNALS);
    reset();
    CHECK(ask(OUTER, SERVICE_TestAlert, 0, 0, 0, 0, 0) == STATUS_SUCCESS);
    CHECK(allocations == 1 && kept(0) && untouched(&guest, sizeof(guest)));
    finish(OUTER);
}

/* ---- The measurement */
#define ROUNDS 1000000u

static double nanoseconds(VOID)
{
    struct timespec now;
    CHECK(!clock_gettime(CLOCK_MONOTONIC, &now));
    return (double)now.tv_sec * 1e9 + (double)now.tv_nsec;
}

typedef struct { double Time; unsigned long Probes, Allocations; } COST;

/* From admission to the end of the call, without the service. */
static COST measure_path(ULONG service, const ULONG64 *given, BOOLEAN generic)
{
    COST cost = { 0, 0, 0 };
    ULONG64 arguments[GUEST_ARGS];
    reset();
    /* The generic path is chosen as in a callback. */
    thread.CallbackStack = generic ? &frames : NULL;
    for (int warm = 0; warm < 2; ++warm) {
        const unsigned rounds = warm ? ROUNDS : ROUNDS / 10;
        allocations = frees = probes = 0;
        const double start = nanoseconds();
        for (unsigned i = 0; i < rounds; ++i) {
            ULONG number = service;
            memcpy(arguments, given, sizeof(arguments));
            CHECK(desktop_admit(&guest, OUTER, &number, arguments, 5) == STATUS_SUCCESS);
            /* As RbtSplitReturn does it. */
            CAPTURE *cap = split_find(&thread, OUTER);
            CHECK(!cap == !generic);
            if (cap) split_finish(cap, 0, FALSE);
        }
        cost.Time = (nanoseconds() - start) / rounds;
        CHECK(allocations == frees && !(probes % rounds) && !(allocations % rounds));
        cost.Probes = probes / rounds;
        cost.Allocations = allocations / rounds;
    }
    return cost;
}

static VOID measure(VOID)
{
    const struct { const char *Name; ULONG Service; ULONG64 Args[GUEST_ARGS]; unsigned long Inputs; } shapes[] = {
        { "single, infinite", SERVICE_WaitForSingleObject, { 4, 0, 0 }, 0 },
        { "single, timeout", SERVICE_WaitForSingleObject, { 4, 0, TIMEOUT }, 1 },
        { "delay", SERVICE_DelayExecution, { 0, TIMEOUT }, 1 },
        { "2 objects, infinite", SERVICE_WaitForMultipleObjects, { 2, HANDLES, 1, 0, 0 }, 1 },
        { "2 objects, timeout", SERVICE_WaitForMultipleObjects, { 2, HANDLES, 1, 0, TIMEOUT }, 2 },
        { "64 objects, timeout", SERVICE_WaitForMultipleObjects, { 64, HANDLES, 1, 0, TIMEOUT }, 2 },
        { "SetEvent(h, NULL)", SERVICE_SetEvent, { 4, 0 }, 0 },
    };
    puts("MEASURED on this host per call, old -> new. A probe is a real system call in the engine, and\n"
         "the pool is NT's, so these times contain neither cost. The counts are the engine's.");
    for (unsigned i = 0; i < sizeof(shapes) / sizeof(shapes[0]); ++i) {
        const COST old = measure_path(shapes[i].Service, shapes[i].Args, TRUE);
        const COST new = measure_path(shapes[i].Service, shapes[i].Args, FALSE);
        printf("  %-20s probes %lu -> %lu, allocations %lu -> %lu, %.1f -> %.1f ns\n", shapes[i].Name,
               old.Probes, new.Probes, old.Allocations, new.Allocations, old.Time, new.Time);
        CHECK(old.Probes == 2 * shapes[i].Inputs && old.Allocations == 1 + shapes[i].Inputs);
        CHECK(new.Probes == shapes[i].Inputs && !new.Allocations);
    }
}

int main(int count, char **arguments)
{
    client = mmap(NULL, PAGES * PAGE_SIZE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(client != MAP_FAILED);
    test_timeouts();
    test_handles();
    test_many();
    test_switches();
    test_exhaustion();
    test_nested();
    test_unwind();
    test_signals();
    test_signal_outputs();
    test_signal_nested();
    test_others();
    if (count > 1 && !strcmp(arguments[1], "measure")) measure();
    reset();
    puts("PASS: wait and signal admission, snapshots, retries and nesting");
    return 0;
}
