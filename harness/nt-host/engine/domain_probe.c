/* domaina.exe and domainb.exe: two ordinary external Win64 programs which run at
 * the same time, each in its own launch. Both create the same named objects and
 * must find only their own. A has no print service and B has one. domain_probe.sh
 * compiles this file once for each, with DOMAIN_B as 0 or 1.
 *
 * The launcher passes two events as standard handles. Each program signals its
 * output when it holds its objects, then waits for its input:
 *   A HELD -> start B; B HELD -> release A; A reaped -> release B.
 * B's one print job is open throughout. It gets a byte before HELD and another
 * after RECHECK, so closing B's print service must show "PRINT-DATA 4142".
 *
 * Each kind of failure has its own exit code and prints one "DOMAIN-x: FAIL"
 * line. Success prints "DOMAIN-x: PASS" and exits with 0. */
#ifndef DOMAIN_B
#error "DOMAIN_B must be 0 or 1"
#endif
#if DOMAIN_B
#define SAY "DOMAIN-B: "
#else
#define SAY "DOMAIN-A: "
#endif

typedef int BOOL;
typedef int NTSTATUS;
typedef unsigned char BOOLEAN;
typedef unsigned short WCHAR;
typedef unsigned int ULONG;
typedef unsigned long long ULONG64;
typedef long long LONG64;
typedef void *HANDLE;

typedef struct {
    unsigned short Length, MaximumLength;
    WCHAR *Buffer;
} UNICODE_STRING;

typedef struct {
    ULONG Length;
    HANDLE RootDirectory;
    UNICODE_STRING *ObjectName;
    ULONG Attributes;
    void *SecurityDescriptor, *SecurityQualityOfService;
} OBJECT_ATTRIBUTES;

_Static_assert(sizeof(void *) == 8 && sizeof(UNICODE_STRING) == 16 && sizeof(OBJECT_ATTRIBUTES) == 48, "Win64 ABI");

#define COUNT(array) (sizeof(array) / sizeof(*(array)))
#define FALSE 0
#define TRUE 1

#define STATUS_SUCCESS               0u
#define STATUS_OBJECT_NAME_EXISTS    0x40000000u
#define STATUS_ACCESS_DENIED         0xc0000022u
#define STATUS_OBJECT_NAME_NOT_FOUND 0xc0000034u
#define STATUS_OBJECT_NAME_COLLISION 0xc0000035u
#define ERROR_SUCCESS        0u
#define ERROR_FILE_NOT_FOUND 2u
#define ERROR_ALREADY_EXISTS 183u
#define WAIT_OBJECT_0 0u
#define WAIT_TIMEOUT  258u

#define OBJ_OPENIF 0x80u
#define DIRECTORY_QUERY         1u
#define DIRECTORY_TRAVERSE      2u
#define DIRECTORY_CREATE_OBJECT 4u
#define SYNCHRONIZE            0x100000u
#define EVENT_MODIFY_STATE     2u
#define MUTEX_MODIFY_STATE     1u
#define SEMAPHORE_MODIFY_STATE 2u
#define NOTIFICATION_EVENT 0
#define STD_INPUT_HANDLE  ((ULONG)-10)
#define STD_OUTPUT_HANDLE ((ULONG)-11)

#define WORKER_MS  10000u
#define BARRIER_MS 30000u
#define WORKER_DONE 0x600du

/* The print service. See PrintGrant.fs. */
#define SERVICE_PRINT   3
#define PRINT_AVAILABLE 1
#define PRINT_BEGIN     2
#define PRINT_APPEND    3
#define PRINT_COMMIT    4
#define PRINT_CANCEL    5
#define JOB_BYTES       4
#define JOB_MAX         0x7fffffffu
#define JOB_UNSET       0xa5a5a5a5u /* Not a valid job. */
#define JOB_FIRST       1u          /* A's guess at B's job. */
#define DENIED          (-1LL)
#define GUARD           0x5aa5c33c0ff01ee1ULL

/* Exit codes. */
enum {
    BAD_RELOCATION = 1,
    BAD_DIRECTORY,
    NOT_ABSENT = 10, NESTED_STATUS,
    CREATE_FAILED = 20, INITIAL_STATE,
    OPEN_FAILED = 30, ALIAS_STATE, ALIAS_CALL,
    DUPLICATE_STATUS = 40, DUPLICATE_HANDLE,
    ANONYMOUS_STATUS = 50, ANONYMOUS_STATE, ANONYMOUS_CALL,
    WORKER_START = 60, WORKER_JOIN, WORKER_EXIT, WORKER_MUTEX, WORKER_CALL, WORKER_STATE,
    HELD_STATE = 70, HELD_CALL,
    PRINT_AVAILABILITY = 80, PRINT_BEGIN_RESULT, PRINT_JOB, PRINT_GUARD, PRINT_CANCEL_RESULT,
    PRINT_APPEND_RESULT, PRINT_COMMIT_RESULT,
    BARRIER_HANDLE = 90, BARRIER_SIGNAL, BARRIER_WAIT,
    RELEASE_FAILED = 100, CLOSE_FAILED,
};

#define IMPORT __declspec(dllimport)
IMPORT ULONG __cdecl DbgPrint(const char *, ...);
IMPORT NTSTATUS NtOpenDirectoryObject(HANDLE *, ULONG, OBJECT_ATTRIBUTES *);
IMPORT NTSTATUS NtCreateEvent(HANDLE *, ULONG, OBJECT_ATTRIBUTES *, int, BOOLEAN);
IMPORT NTSTATUS NtCreateMutant(HANDLE *, ULONG, OBJECT_ATTRIBUTES *, BOOLEAN);
IMPORT NTSTATUS NtCreateSemaphore(HANDLE *, ULONG, OBJECT_ATTRIBUTES *, int, int);
IMPORT NTSTATUS NtOpenEvent(HANDLE *, ULONG, OBJECT_ATTRIBUTES *);
IMPORT NTSTATUS NtOpenMutant(HANDLE *, ULONG, OBJECT_ATTRIBUTES *);
IMPORT NTSTATUS NtOpenSemaphore(HANDLE *, ULONG, OBJECT_ATTRIBUTES *);

IMPORT HANDLE CreateEventW(void *, BOOL, BOOL, const WCHAR *);
IMPORT HANDLE CreateMutexW(void *, BOOL, const WCHAR *);
IMPORT HANDLE CreateSemaphoreW(void *, int, int, const WCHAR *);
IMPORT HANDLE OpenEventW(ULONG, BOOL, const WCHAR *);
IMPORT HANDLE OpenMutexW(ULONG, BOOL, const WCHAR *);
IMPORT HANDLE OpenSemaphoreW(ULONG, BOOL, const WCHAR *);
IMPORT BOOL SetEvent(HANDLE);
IMPORT BOOL ResetEvent(HANDLE);
IMPORT BOOL ReleaseMutex(HANDLE);
IMPORT BOOL ReleaseSemaphore(HANDLE, int, int *);
IMPORT ULONG WaitForSingleObject(HANDLE, ULONG);
IMPORT BOOL CloseHandle(HANDLE);
IMPORT HANDLE CreateThread(void *, ULONG64, ULONG (*)(void *), void *, ULONG, ULONG *);
IMPORT BOOL GetExitCodeThread(HANDLE, ULONG *);
IMPORT HANDLE GetStdHandle(ULONG);
IMPORT ULONG GetCurrentProcessId(void);
IMPORT ULONG GetLastError(void);
IMPORT void SetLastError(ULONG);
IMPORT __attribute__((noreturn)) void ExitProcess(ULONG);

/* user/win/resources/transport.S */
LONG64 RbtResourceCall(LONG64 service, LONG64 op, void *buffer, LONG64 length);

enum { EVENT, MUTEX, SEMAPHORE, KINDS };
enum { PLAIN, GLOBAL, LOCAL, ABSOLUTE, RELATIVE, ROUTES }; /* From ABSOLUTE on, through NTDLL. */
enum { SETS = 3 };

static const struct {
    const char *Label;
    const WCHAR *Suffix;
    ULONG Access;
} kinds[KINDS] = {
    {"event", L"Event", SYNCHRONIZE | EVENT_MODIFY_STATE},
    {"mutex", L"Mutex", SYNCHRONIZE | MUTEX_MODIFY_STATE},
    {"semaphore", L"Semaphore", SYNCHRONIZE | SEMAPHORE_MODIFY_STATE},
};

static const struct {
    const char *Label;
    const WCHAR *Prefix;
} routes[ROUTES] = {
    {"win32", L""},
    {"win32-global", L"Global\\"},
    {"win32-local", L"Local\\"},
    {"native-absolute", L"\\BaseNamedObjects\\"},
    {"native-relative", L""}, /* Below the opened directory. */
};

/* Each set is created by one route, and the worker reopens it by another. */
static const struct {
    const WCHAR *Leaf;
    ULONG Create, Reopen;
} sets[SETS] = {
    {L"RbtDomainWin32", PLAIN, ABSOLUTE},
    {L"RbtDomainAbsolute", ABSOLUTE, PLAIN},
    {L"RbtDomainRelative", RELATIVE, PLAIN},
};

typedef struct {
    WCHAR Text[64];
    UNICODE_STRING String;
    OBJECT_ATTRIBUTES Attributes;
} NAME;

typedef struct {
    HANDLE Handle;
    ULONG Code; /* An NTSTATUS from a native route, otherwise a Win32 error. */
} RESULT;

static HANDLE directory;              /* \BaseNamedObjects */
static HANDLE objects[SETS][KINDS];   /* The creators' handles, never closed. */
static const char *subject = "-", *subject_route = "-"; /* For fail(). Main and the worker take turns. */
static ULONG subject_set;

static struct {
    ULONG64 Before;
    ULONG Job, Tail;
    ULONG64 After;
} print;

/* ---- Failure ---- */

static __attribute__((noreturn, noinline)) void fail(ULONG code, const char *what, ULONG64 observed, ULONG64 expected)
{
    DbgPrint(SAY "FAIL code=%lu %s (%s set=%lu route=%s) observed=%I64x expected=%I64x\n",
             code, what, subject, subject_set, subject_route, observed, expected);
    ExitProcess(code);
}

static void expect(ULONG code, const char *what, ULONG64 observed, ULONG64 expected)
{
    if (observed != expected) fail(code, what, observed, expected);
}

/* A Win32 call that returns nonzero for success. */
static void require(ULONG code, const char *what, BOOL ok)
{
    if (!ok) fail(code, what, GetLastError(), ERROR_SUCCESS);
}

static void about(const char *what, ULONG set, const char *route)
{
    subject = what;
    subject_set = set;
    subject_route = route;
}

static void close(HANDLE handle)
{
    require(CLOSE_FAILED, "CloseHandle", CloseHandle(handle));
}

/* ---- Names and handles ---- */

static BOOL is_native(ULONG route)
{
    return route >= ABSOLUTE;
}

static WCHAR *append(WCHAR *to, const WCHAR *from)
{
    while ((*to = *from++)) ++to;
    return to;
}

/* Describes the text already in the name, which stops at end. */
static void describe(NAME *name, const WCHAR *end, HANDLE root, ULONG flags)
{
    name->String.Length = (unsigned short)((end - name->Text) * sizeof(WCHAR));
    name->String.MaximumLength = name->String.Length + sizeof(WCHAR);
    name->String.Buffer = name->Text;
    name->Attributes = (OBJECT_ATTRIBUTES){
        .Length = sizeof(OBJECT_ATTRIBUTES),
        .RootDirectory = root,
        .ObjectName = &name->String,
        .Attributes = flags,
    };
}

static void build(NAME *name, ULONG set, ULONG kind, ULONG route, ULONG flags)
{
    WCHAR *end = append(append(append(name->Text, routes[route].Prefix), sets[set].Leaf), kinds[kind].Suffix);
    describe(name, end, route == RELATIVE ? directory : 0, flags);
    about(kinds[kind].Label, set, routes[route].Label);
}

/* An event is manual and not signaled, a mutex is owned by the caller, and a
 * semaphore has count 0 of 1. Without a name, the object is anonymous. */
static RESULT create(ULONG kind, ULONG route, NAME *name)
{
    RESULT result = {0, 0};
    if (is_native(route)) {
        OBJECT_ATTRIBUTES *attributes = name ? &name->Attributes : 0;
        ULONG access = kinds[kind].Access;
        NTSTATUS status;
        if (kind == EVENT) status = NtCreateEvent(&result.Handle, access, attributes, NOTIFICATION_EVENT, FALSE);
        else if (kind == MUTEX) status = NtCreateMutant(&result.Handle, access, attributes, TRUE);
        else status = NtCreateSemaphore(&result.Handle, access, attributes, 0, 1);
        result.Code = (ULONG)status;
    } else {
        const WCHAR *text = name ? name->Text : 0;
        SetLastError(ERROR_SUCCESS);
        if (kind == EVENT) result.Handle = CreateEventW(0, TRUE, FALSE, text);
        else if (kind == MUTEX) result.Handle = CreateMutexW(0, TRUE, text);
        else result.Handle = CreateSemaphoreW(0, 0, 1, text);
        result.Code = GetLastError(); /* ERROR_ALREADY_EXISTS comes with a handle. */
    }
    return result;
}

static ULONG open_native(ULONG kind, NAME *name, HANDLE *handle)
{
    ULONG access = kinds[kind].Access;
    if (kind == EVENT) return (ULONG)NtOpenEvent(handle, access, &name->Attributes);
    if (kind == MUTEX) return (ULONG)NtOpenMutant(handle, access, &name->Attributes);
    return (ULONG)NtOpenSemaphore(handle, access, &name->Attributes);
}

static RESULT open(ULONG set, ULONG kind, ULONG route)
{
    NAME name;
    RESULT result = {0, 0};
    ULONG access = kinds[kind].Access;
    build(&name, set, kind, route, 0);
    if (is_native(route)) {
        result.Code = open_native(kind, &name, &result.Handle);
    } else {
        SetLastError(ERROR_SUCCESS);
        if (kind == EVENT) result.Handle = OpenEventW(access, FALSE, name.Text);
        else if (kind == MUTEX) result.Handle = OpenMutexW(access, FALSE, name.Text);
        else result.Handle = OpenSemaphoreW(access, FALSE, name.Text);
        result.Code = result.Handle ? ERROR_SUCCESS : GetLastError();
    }
    return result;
}

static HANDLE open_existing(ULONG set, ULONG kind, ULONG route)
{
    RESULT result = open(set, kind, route);
    expect(OPEN_FAILED, "open", result.Code, 0);
    if (!result.Handle) fail(OPEN_FAILED, "open returned no handle", 0, 1);
    return result.Handle;
}

static void expect_wait(ULONG code, const char *what, HANDLE handle, ULONG expected)
{
    expect(code, what, WaitForSingleObject(handle, 0), expected);
}

/* ---- Stages before the barrier ---- */

static void open_directory(void)
{
    WCHAR text[] = L"\\BaseNamedObjects";
    UNICODE_STRING string = {sizeof(text) - sizeof(WCHAR), sizeof(text), text};
    OBJECT_ATTRIBUTES attributes = {.Length = sizeof(attributes), .ObjectName = &string};
    NTSTATUS status = NtOpenDirectoryObject(&directory, DIRECTORY_TRAVERSE | DIRECTORY_CREATE_OBJECT | DIRECTORY_QUERY,
                                            &attributes);
    expect(BAD_DIRECTORY, "NtOpenDirectoryObject", (ULONG)status, STATUS_SUCCESS);
    if (!directory) fail(BAD_DIRECTORY, "NtOpenDirectoryObject returned no handle", 0, 1);
}

/* When B gets here, A holds objects with all of these names. */
static void check_absent(void)
{
    for (ULONG set = 0; set < SETS; ++set)
        for (ULONG kind = 0; kind < KINDS; ++kind)
            for (ULONG route = 0; route < ROUTES; ++route)
                expect(NOT_ABSENT, "open before create", open(set, kind, route).Code,
                       is_native(route) ? STATUS_OBJECT_NAME_NOT_FOUND : ERROR_FILE_NOT_FOUND);
}

/* Only one leaf may follow the base directory. A name in a subdirectory is
 * refused, not looked up. See NtObjectScope.fs. */
static void check_nested(void)
{
    for (ULONG kind = 0; kind < KINDS; ++kind) {
        NAME name;
        HANDLE handle = 0;
        WCHAR *end = append(append(name.Text, L"\\BaseNamedObjects\\RbtDomainNested\\"), kinds[kind].Suffix);
        describe(&name, end, 0, 0);
        about(kinds[kind].Label, 0, "native-nested");
        expect(NESTED_STATUS, "open in a subdirectory", open_native(kind, &name, &handle), STATUS_ACCESS_DENIED);
    }
}

static void create_objects(void)
{
    for (ULONG set = 0; set < SETS; ++set) {
        for (ULONG kind = 0; kind < KINDS; ++kind) {
            NAME name;
            build(&name, set, kind, sets[set].Create, 0);
            RESULT result = create(kind, sets[set].Create, &name);
            expect(CREATE_FAILED, "fresh create", result.Code, 0);
            if (!result.Handle) fail(CREATE_FAILED, "fresh create returned no handle", 0, 1);
            objects[set][kind] = result.Handle;
            /* Only another thread can tell that the mutex is owned: see worker(). */
            if (kind != MUTEX) expect_wait(INITIAL_STATE, "initial state", result.Handle, WAIT_TIMEOUT);
        }
    }
}

/* Every route must open the very object that was created: a change through one
 * handle shows in the other. Leaves the initial state. */
static void check_aliases(void)
{
    for (ULONG set = 0; set < SETS; ++set) {
        for (ULONG route = 0; route < ROUTES; ++route) {
            HANDLE original = objects[set][EVENT], alias = open_existing(set, EVENT, route);
            require(ALIAS_CALL, "SetEvent", SetEvent(alias));
            expect_wait(ALIAS_STATE, "original after SetEvent", original, WAIT_OBJECT_0);
            require(ALIAS_CALL, "ResetEvent", ResetEvent(original));
            expect_wait(ALIAS_STATE, "alias after ResetEvent", alias, WAIT_TIMEOUT);
            close(alias);

            original = objects[set][SEMAPHORE];
            alias = open_existing(set, SEMAPHORE, route);
            require(ALIAS_CALL, "ReleaseSemaphore", ReleaseSemaphore(alias, 1, 0));
            expect_wait(ALIAS_STATE, "original after ReleaseSemaphore", original, WAIT_OBJECT_0);
            expect_wait(ALIAS_STATE, "alias after the original's wait", alias, WAIT_TIMEOUT);
            close(alias);

            /* The owner may acquire it again. worker() checks that it is the same mutex. */
            alias = open_existing(set, MUTEX, route);
            expect_wait(ALIAS_STATE, "recursive wait", alias, WAIT_OBJECT_0);
            require(ALIAS_CALL, "ReleaseMutex", ReleaseMutex(objects[set][MUTEX]));
            close(alias);
        }
    }
}

static void check_duplicates(void)
{
    for (ULONG set = 0; set < SETS; ++set) {
        for (ULONG kind = 0; kind < KINDS; ++kind) {
            for (ULONG route = 0; route < ROUTES; ++route) {
                NAME name;
                if (is_native(route)) {
                    build(&name, set, kind, route, 0);
                    expect(DUPLICATE_STATUS, "create without OBJ_OPENIF", create(kind, route, &name).Code,
                           STATUS_OBJECT_NAME_COLLISION);
                }
                build(&name, set, kind, route, OBJ_OPENIF); /* KERNEL32 always asks for this. */
                RESULT result = create(kind, route, &name);
                expect(DUPLICATE_STATUS, "create of an existing name", result.Code,
                       is_native(route) ? STATUS_OBJECT_NAME_EXISTS : ERROR_ALREADY_EXISTS);
                if (!result.Handle) fail(DUPLICATE_HANDLE, "create of an existing name returned no handle", 0, 1);
                close(result.Handle);
            }
        }
    }
}

/* Two anonymous objects are fresh and independent. */
static void check_anonymous(void)
{
    static const ULONG through[] = {PLAIN, ABSOLUTE};
    for (ULONG i = 0; i < COUNT(through); ++i) {
        for (ULONG kind = 0; kind < KINDS; ++kind) {
            HANDLE pair[2];
            about(kinds[kind].Label, 0, is_native(through[i]) ? "native-anonymous" : "win32-anonymous");
            for (ULONG j = 0; j < COUNT(pair); ++j) {
                RESULT result = create(kind, through[i], 0);
                expect(ANONYMOUS_STATUS, "anonymous create", result.Code, 0);
                if (!result.Handle) fail(ANONYMOUS_STATUS, "anonymous create returned no handle", 0, 1);
                pair[j] = result.Handle;
            }
            if (kind == MUTEX) {
                for (ULONG j = 0; j < COUNT(pair); ++j)
                    require(ANONYMOUS_CALL, "ReleaseMutex", ReleaseMutex(pair[j]));
            } else {
                require(ANONYMOUS_CALL, "signal", kind == EVENT ? SetEvent(pair[0]) : ReleaseSemaphore(pair[0], 1, 0));
                expect_wait(ANONYMOUS_STATE, "signaled object", pair[0], WAIT_OBJECT_0);
                expect_wait(ANONYMOUS_STATE, "other object", pair[1], WAIT_TIMEOUT);
            }
            for (ULONG j = 0; j < COUNT(pair); ++j) close(pair[j]);
        }
    }
}

/* Another thread of this program. With a parameter, it also signals each set's
 * event and semaphore. */
static ULONG worker(void *signal)
{
    for (ULONG set = 0; set < SETS; ++set) {
        for (ULONG route = 0; route < ROUTES; ++route) {
            HANDLE mutex = open_existing(set, MUTEX, route);
            expect_wait(WORKER_MUTEX, "worker's wait for main's mutex", mutex, WAIT_TIMEOUT);
            close(mutex);
        }
        if (!signal) continue;
        HANDLE event = open_existing(set, EVENT, sets[set].Reopen);
        require(WORKER_CALL, "worker's SetEvent", SetEvent(event));
        close(event);
        HANDLE semaphore = open_existing(set, SEMAPHORE, sets[set].Reopen);
        require(WORKER_CALL, "worker's ReleaseSemaphore", ReleaseSemaphore(semaphore, 1, 0));
        close(semaphore);
    }
    return WORKER_DONE;
}

static void run_worker(void *signal)
{
    ULONG code = 0;
    about("worker", 0, "-");
    HANDLE thread = CreateThread(0, 0, worker, signal, 0, 0);
    require(WORKER_START, "CreateThread", thread != 0);
    expect(WORKER_JOIN, "join", WaitForSingleObject(thread, WORKER_MS), WAIT_OBJECT_0);
    require(WORKER_EXIT, "GetExitCodeThread", GetExitCodeThread(thread, &code));
    expect(WORKER_EXIT, "worker's exit code", code, WORKER_DONE);
    close(thread);
}

/* Afterwards A's events and semaphores stay signaled, and B's do not. */
static void check_worker(void)
{
    run_worker(&directory); /* Any pointer but NULL. */
    for (ULONG set = 0; set < SETS; ++set) {
        HANDLE event = objects[set][EVENT], semaphore = objects[set][SEMAPHORE];
        about(kinds[EVENT].Label, set, "creator");
        expect_wait(WORKER_STATE, "event after the worker", event, WAIT_OBJECT_0);
        if (DOMAIN_B) require(HELD_CALL, "ResetEvent", ResetEvent(event));
        about(kinds[SEMAPHORE].Label, set, "creator");
        expect_wait(WORKER_STATE, "semaphore after the worker", semaphore, WAIT_OBJECT_0);
        expect_wait(WORKER_STATE, "semaphore after its only count", semaphore, WAIT_TIMEOUT);
        if (!DOMAIN_B) require(HELD_CALL, "ReleaseSemaphore", ReleaseSemaphore(semaphore, 1, 0));
    }
}

/* The state check_worker() left, through every route. Does not change it. */
static void check_held(void)
{
    ULONG expected = DOMAIN_B ? WAIT_TIMEOUT : WAIT_OBJECT_0;
    for (ULONG set = 0; set < SETS; ++set) {
        for (ULONG route = 0; route < ROUTES; ++route) {
            HANDLE event = open_existing(set, EVENT, route);
            expect_wait(HELD_STATE, "held event", event, expected);
            close(event);
            HANDLE semaphore = open_existing(set, SEMAPHORE, route);
            expect_wait(HELD_STATE, "held semaphore", semaphore, expected);
            if (!DOMAIN_B) {
                expect_wait(HELD_STATE, "held semaphore's second count", semaphore, WAIT_TIMEOUT);
                require(HELD_CALL, "ReleaseSemaphore", ReleaseSemaphore(semaphore, 1, 0));
            }
            close(semaphore);
        }
    }
}

/* ---- The print service ---- */

static void check_available(void)
{
    about("print", 0, "-");
    expect(PRINT_AVAILABILITY, "availability", (ULONG64)RbtResourceCall(SERVICE_PRINT, PRINT_AVAILABLE, 0, 0),
           (ULONG64)(DOMAIN_B ? 0 : DENIED));
}

static void check_guards(void)
{
    expect(PRINT_GUARD, "bytes before the job", print.Before, GUARD);
    expect(PRINT_GUARD, "bytes after the job", print.Tail, JOB_UNSET);
    expect(PRINT_GUARD, "bytes after the job", print.After, GUARD);
}

/* A is refused and its buffer left alone. B gets a job. */
static void check_begin(void)
{
    about("print", 0, "-");
    print.Before = print.After = GUARD;
    print.Job = print.Tail = JOB_UNSET;
    LONG64 result = RbtResourceCall(SERVICE_PRINT, PRINT_BEGIN, &print.Job, JOB_BYTES);
    expect(PRINT_BEGIN_RESULT, "begin", (ULONG64)result, (ULONG64)(DOMAIN_B ? JOB_BYTES : DENIED));
    check_guards();
    if (!DOMAIN_B) expect(PRINT_JOB, "refused job", print.Job, JOB_UNSET);
    else if (!print.Job || print.Job > JOB_MAX) fail(PRINT_JOB, "job is not in 1..expected", print.Job, JOB_MAX);
}

static void append_byte(unsigned char byte)
{
    struct __attribute__((packed)) {
        ULONG Job;
        unsigned char Byte;
    } request = {print.Job, byte};
    _Static_assert(sizeof(request) == JOB_BYTES + 1, "append request");
    expect(PRINT_APPEND_RESULT, "append",
           (ULONG64)RbtResourceCall(SERVICE_PRINT, PRINT_APPEND, &request, sizeof(request)), 0);
}

static void check_print(void)
{
    check_available();
    check_begin();
    if (DOMAIN_B) append_byte(0x41);
}

/* A is still refused, even with B's likely job. B's job outlived A: it takes
 * another byte and is committed. */
static void recheck_print(void)
{
    check_available();
    if (DOMAIN_B) {
        append_byte(0x42);
        expect(PRINT_COMMIT_RESULT, "commit",
               (ULONG64)RbtResourceCall(SERVICE_PRINT, PRINT_COMMIT, &print.Job, JOB_BYTES), 0);
    } else {
        check_begin();
        print.Job = JOB_FIRST;
        expect(PRINT_CANCEL_RESULT, "cancel of a guessed job",
               (ULONG64)RbtResourceCall(SERVICE_PRINT, PRINT_CANCEL, &print.Job, JOB_BYTES), (ULONG64)DENIED);
        expect(PRINT_JOB, "guessed job", print.Job, JOB_FIRST);
    }
    check_guards();
}

/* ---- Barrier and exit ---- */

static HANDLE standard_handle(ULONG which, const char *what)
{
    HANDLE handle = GetStdHandle(which);
    if (!handle || handle == (HANDLE)-1LL) fail(BARRIER_HANDLE, what, (ULONG64)handle, 1);
    return handle;
}

static void wait_at_barrier(void)
{
    about("barrier", 0, "-");
    HANDLE held = standard_handle(STD_OUTPUT_HANDLE, "standard output is not a handle");
    HANDLE release = standard_handle(STD_INPUT_HANDLE, "standard input is not a handle");
    DbgPrint(SAY "HELD\n");
    require(BARRIER_SIGNAL, "SetEvent", SetEvent(held));
    ULONG result = WaitForSingleObject(release, BARRIER_MS);
    expect(BARRIER_WAIT, "wait for the launcher", result, WAIT_OBJECT_0);
}

static void release_mutexes(void)
{
    for (ULONG set = 0; set < SETS; ++set) {
        about(kinds[MUTEX].Label, set, "creator");
        require(RELEASE_FAILED, "ReleaseMutex", ReleaseMutex(objects[set][MUTEX]));
    }
}

/* Absolute pointers, so the image needs real DIR64 relocations. Volatile: they
 * must be read from the image, not folded into the code. */
static const volatile struct {
    void (*Run)(void);
    const char *Name;
} stages[] = {
    {open_directory, "directory"},
    {check_absent, "absent"},
    {check_nested, "nested"},
    {create_objects, "create"},
    {check_aliases, "aliases"},
    {check_duplicates, "duplicates"},
    {check_anonymous, "anonymous"},
    {check_worker, "worker"},
    {check_held, "state"},
    {check_print, "print"},
};

__attribute__((noreturn)) void DomainProofEntry(void)
{
    DbgPrint(SAY "START pid=%lu\n", GetCurrentProcessId());
    /* The right-hand side is RIP-relative. */
    if (stages[0].Run != open_directory)
        fail(BAD_RELOCATION, "relocated table", (ULONG64)stages[0].Run, (ULONG64)open_directory);
    for (ULONG i = 0; i < COUNT(stages); ++i) {
        stages[i].Run();
        DbgPrint(SAY "ok %s\n", stages[i].Name);
    }

    wait_at_barrier();
    if (DOMAIN_B) DbgPrint(SAY "RECHECK\n");

    check_held();
    run_worker(0);
    DbgPrint(SAY "ok state after barrier\n");
    recheck_print();
    DbgPrint(SAY "ok print after barrier\n");
    release_mutexes();
    DbgPrint(SAY "PASS\n");
    ExitProcess(0);
}
