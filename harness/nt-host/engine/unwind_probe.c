/* Win64 unwinding across two real images, without a CRT. unwind_probe.sh
 * compiles this file twice: with UNWIND_PROBE_DLL for unwind_probe.dll, and
 * without it for unwind_probe.exe, which imports the DLL statically.
 *
 * capture: a DLL function captures its own context and virtually unwinds three
 *          live compiler-built frames, DLL -> DLL -> EXE -> EXE.
 * request: EXE -> DLL -> EXE callback, left normally, by an exception, and then
 *          normally again, with a __finally in each of the three.
 *
 * Progress goes to standard output and DbgPrint. The first failed check prints
 * "RBT-UNWIND: FAIL" and exits with its own code; the exit code is 0 only after
 * every check. Exit codes:
 *   10-15    setup and capture bookkeeping
 *   20-30    frame 0, capture_frame (DLL)
 *   40-50    frame 1, ProbeCapture (DLL export)
 *   60-70    frame 2, capture_inner (EXE)
 *   80-84    frame 3, capture_outer (EXE), only reached, not unwound
 *   110-114  request, normal
 *   120-124  request, exception
 *   130-134  request, normal reuse
 * An exception that is not ours stays unhandled and ends the process.
 *
 * UNWIND_PROBE_HOST_RTL (unwind_probe.sh --host-rtl) only changes the output: a
 * mixed host build says so first and in its pass line. Every check is the same. */
#include <windows.h>

#define NOINLINE __attribute__((noinline))
#ifdef UNWIND_PROBE_DLL
#define PROBE_API __declspec(dllexport)
#else
#define PROBE_API __declspec(dllimport)
#endif

#ifndef UNW_FLAG_NHANDLER
#define UNW_FLAG_NHANDLER 0
#endif

/* Must be read in the function whose caller is wanted. */
#define RETURN_PC() ((ULONG_PTR)__builtin_return_address(0))

#define DLL_FRAMES 2U
#define FRAMES 3U
/* Return address, 32 bytes of home space for callees, and alignment. */
#define FRAME_MIN 48U
#define FRAME_MAX 16384U

/* What each frame recorded about itself while running, innermost first. */
typedef struct Walk {
    HMODULE exe;
    HMODULE dll;
    ULONG_PTR return_pc[FRAMES];
    ULONG_PTR local[FRAMES]; /* address of a local variable */
    ULONG unwound;
} Walk;

/* order gains one hex digit per event: 1 filter, 2 callback __finally, 3 DLL
 * __finally, 4 EXE __finally, 5 handler, 9 RaiseException returned. Comparing
 * it exactly also proves that each event happened once. */
typedef struct Trace {
    volatile ULONG order;
    volatile ULONG abnormal; /* one bit per __finally that saw abnormal exit */
    volatile ULONG resumed;  /* functions that ran past their nested call */
    volatile ULONG invalid;  /* one bit per wrong exception record field */
    BOOL raise;
    ULONG_PTR cookie;
} Trace;

typedef void (*Callback)(Trace *trace);

PROBE_API void ProbeCapture(Walk *walk);
PROBE_API void ProbeInvoke(Callback callback, Trace *trace);

__declspec(dllimport) ULONG __cdecl DbgPrint(const char *format, ...);

/* Reporting, compiled into both images */

typedef struct Line {
    ULONG length;
    char text[256];
} Line;

static void add_text(Line *line, const char *text)
{
    while (*text && line->length < sizeof(line->text) - 1) line->text[line->length++] = *text++;
}

static void add_number(Line *line, ULONG64 value, ULONG radix)
{
    char digits[24];
    ULONG at = sizeof(digits) - 1;
    digits[at] = 0;
    do {
        digits[--at] = "0123456789ABCDEF"[value % radix];
        value /= radix;
    } while (value);
    add_text(line, digits + at);
}

/* Best effort: the guest may have no standard output. */
static void send_line(Line *line)
{
    HANDLE console = GetStdHandle(STD_OUTPUT_HANDLE);
    DWORD written;
    line->text[line->length] = 0;
    DbgPrint("%s", line->text);
    if (console && console != INVALID_HANDLE_VALUE)
        WriteFile(console, line->text, line->length, &written, NULL);
}

static __declspec(noreturn) NOINLINE void fail(ULONG code, const char *what, ULONG64 actual, ULONG64 expected)
{
    Line line;
    line.length = 0;
    add_text(&line, "RBT-UNWIND: FAIL code=");
    add_number(&line, code, 10);
    add_text(&line, " actual=0x");
    add_number(&line, actual, 16);
    add_text(&line, " expected=0x");
    add_number(&line, expected, 16);
    add_text(&line, ": ");
    add_text(&line, what);
    add_text(&line, "\n");
    send_line(&line);
    ExitProcess(code);
}

#define CHECK(code, condition) \
    do { if (!(condition)) fail((code), #condition, 0, 1); } while (0)
#define CHECK_EQUAL(code, actual, expected) \
    do { \
        ULONG64 actual_ = (ULONG64)(actual), expected_ = (ULONG64)(expected); \
        if (actual_ != expected_) fail((code), #actual " == " #expected, actual_, expected_); \
    } while (0)

static void mark(Trace *trace, ULONG event)
{
    trace->order = trace->order << 4 | event;
}

static void mark_cleanup(Trace *trace, ULONG event, ULONG bit, BOOL abnormal)
{
    if (abnormal) trace->abnormal = trace->abnormal | bit;
    mark(trace, event);
}

#ifdef UNWIND_PROBE_DLL

static HMODULE probe_module;

BOOL WINAPI ProbeDllEntry(HINSTANCE module, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) probe_module = module;
    return TRUE;
}

/* Both lookups must place pc in module. The entry itself stays opaque. */
static PRUNTIME_FUNCTION check_pc(ULONG code, ULONG_PTR pc, HMODULE module)
{
    PVOID header = NULL;
    DWORD64 image = 0;
    PRUNTIME_FUNCTION entry;
    CHECK_EQUAL(code + 0, RtlPcToFileHeader((PVOID)pc, &header), module);
    CHECK_EQUAL(code + 1, header, module);
    entry = RtlLookupFunctionEntry(pc, &image, NULL);
    CHECK(code + 2, entry != NULL);
    CHECK_EQUAL(code + 3, image, module);
    return entry;
}

/* Every frame walked here is live until this function returns, so its stack
 * slots can be read. The context is only ever a snapshot: it is unwound in
 * place and never restored. */
static NOINLINE void capture_frame(Walk *walk)
{
    CONTEXT context;
    walk->return_pc[0] = RETURN_PC();
    walk->local[0] = (ULONG_PTR)&context;
    RtlCaptureContext(&context);

    for (ULONG i = 0; i < FRAMES; i++) {
        const ULONG code = 20 + 20 * i;
        const HMODULE module = i < DLL_FRAMES ? walk->dll : walk->exe;
        const ULONG_PTR sp = context.Rsp;
        PRUNTIME_FUNCTION entry = check_pc(code, context.Rip, module);
        PEXCEPTION_ROUTINE handler;
        PVOID handler_data = NULL;
        DWORD64 establisher = 0;
        ULONG_PTR size;

        CHECK_EQUAL(code + 4, sp % 16, 0);
        handler = RtlVirtualUnwind(UNW_FLAG_NHANDLER, (ULONG_PTR)module, context.Rip, entry,
                                   &context, &handler_data, &establisher, NULL);
        CHECK(code + 5, handler == NULL);
        CHECK_EQUAL(code + 6, context.Rip, walk->return_pc[i]);
        /* An unwind in the wrong direction wraps to a huge size. */
        size = context.Rsp - sp;
        if (size < FRAME_MIN || size > FRAME_MAX)
            fail(code + 7, "frame size (expected value is the minimum)", size, FRAME_MIN);
        /* The return address was popped from just below the new stack pointer. */
        CHECK_EQUAL(code + 8, *(const volatile ULONG_PTR *)(context.Rsp - 8), walk->return_pc[i]);
        CHECK(code + 9, walk->local[i] >= sp && walk->local[i] < context.Rsp - 8);
        CHECK(code + 10, establisher >= sp && establisher < context.Rsp);
        walk->unwound = i + 1;
    }
    check_pc(80, context.Rip, walk->exe);
    CHECK_EQUAL(84, context.Rsp % 16, 0);
}

/* The escaping local gives this function a frame and prevents a tail call. */
PROBE_API NOINLINE void ProbeCapture(Walk *walk)
{
    volatile ULONG marker = 0x50524F42;
    CHECK_EQUAL(12, walk->dll, probe_module);
    walk->return_pc[1] = RETURN_PC();
    walk->local[1] = (ULONG_PTR)&marker;
    capture_frame(walk);
    CHECK_EQUAL(13, marker, 0x50524F42);
}

/* The volatile update after the call keeps this a real frame. */
static NOINLINE void call_back(Callback callback, Trace *trace)
{
    callback(trace);
    trace->resumed = trace->resumed + 1;
}

PROBE_API NOINLINE void ProbeInvoke(Callback callback, Trace *trace)
{
    __try {
        call_back(callback, trace);
    } __finally {
        mark_cleanup(trace, 3, 2, __abnormal_termination());
    }
    trace->resumed = trace->resumed + 1;
}

#else /* unwind_probe.exe */

/* Application-defined: error severity, customer bit set, reserved bit clear. */
#define PROBE_EXCEPTION 0xE0555750UL

static void say(const char *what, const char *stage)
{
    Line line;
    line.length = 0;
    add_text(&line, "RBT-UNWIND: ");
    add_text(&line, what);
    add_text(&line, stage);
    add_text(&line, "\n");
    send_line(&line);
}

static NOINLINE void capture_inner(Walk *walk)
{
    volatile ULONG marker = 0x494E4E52;
    walk->return_pc[2] = RETURN_PC();
    walk->local[2] = (ULONG_PTR)&marker;
    ProbeCapture(walk);
    CHECK_EQUAL(14, marker, 0x494E4E52);
}

static NOINLINE void capture_outer(HMODULE exe, HMODULE dll)
{
    Walk walk;
    walk.exe = exe;
    walk.dll = dll;
    walk.unwound = 0;
    capture_inner(&walk);
    CHECK_EQUAL(15, walk.unwound, FRAMES);
}

static NOINLINE void raise_request(Trace *trace)
{
    if (trace->raise) {
        ULONG_PTR arguments[3] = { trace->cookie, (ULONG_PTR)trace, ~trace->cookie };
        RaiseException(PROBE_EXCEPTION, 0, 3, arguments);
        mark(trace, 9);
    }
    trace->resumed = trace->resumed + 1;
}

static NOINLINE void exe_callback(Trace *trace)
{
    __try {
        raise_request(trace);
    } __finally {
        mark_cleanup(trace, 2, 1, __abnormal_termination());
    }
    trace->resumed = trace->resumed + 1;
}

static NOINLINE void exe_frame(Trace *trace)
{
    __try {
        ProbeInvoke(exe_callback, trace);
    } __finally {
        mark_cleanup(trace, 4, 4, __abnormal_termination());
    }
    trace->resumed = trace->resumed + 1;
}

/* Wrong details of our own exception are recorded and still handled, so that
 * check_request can report them. */
static LONG request_filter(const EXCEPTION_POINTERS *pointers, Trace *trace)
{
    const EXCEPTION_RECORD *record = pointers->ExceptionRecord;
    ULONG invalid = 0;
    if (record->ExceptionCode != PROBE_EXCEPTION) return EXCEPTION_CONTINUE_SEARCH;
    /* Newer systems set 0x80, software originate. No other flag is expected. */
    if (record->ExceptionFlags & ~0x80UL) invalid |= 1;
    if (record->NumberParameters != 3) invalid |= 2;
    if (record->ExceptionInformation[0] != trace->cookie) invalid |= 4;
    if (record->ExceptionInformation[1] != (ULONG_PTR)trace) invalid |= 8;
    if (record->ExceptionInformation[2] != ~trace->cookie) invalid |= 16;
    if (!pointers->ContextRecord) invalid |= 32;
    trace->invalid = trace->invalid | invalid;
    mark(trace, 1);
    return EXCEPTION_EXECUTE_HANDLER;
}

static NOINLINE ULONG catch_request(Trace *trace)
{
    ULONG caught = 0;
    __try {
        exe_frame(trace);
    } __except (request_filter(__exception_info(), trace)) {
        caught = __exception_code();
        mark(trace, 5);
    }
    return caught;
}

static NOINLINE void check_request(ULONG code, const char *stage, Trace *trace, BOOL raise)
{
    ULONG caught;
    say("begin ", stage);
    trace->order = 0;
    trace->abnormal = 0;
    trace->resumed = 0;
    trace->invalid = 0;
    trace->raise = raise;
    trace->cookie = 0x5EED0000U + code;
    caught = catch_request(trace);
    /* The filter runs before any cleanup, and the handler after all of it. */
    CHECK_EQUAL(code + 0, trace->order, raise ? 0x12345 : 0x234);
    CHECK_EQUAL(code + 1, caught, raise ? PROBE_EXCEPTION : 0);
    CHECK_EQUAL(code + 2, trace->invalid, 0);
    CHECK_EQUAL(code + 3, trace->abnormal, raise ? 7 : 0);
    /* raise_request, exe_callback, call_back, ProbeInvoke and exe_frame */
    CHECK_EQUAL(code + 4, trace->resumed, raise ? 0 : 5);
    say("ok ", stage);
}

void WINAPI ProbeExeEntry(void)
{
    Trace trace;
    HMODULE exe = GetModuleHandleW(NULL);
    HMODULE dll = GetModuleHandleW(L"unwind_probe.dll");
#ifdef UNWIND_PROBE_HOST_RTL
    say("MIXED HOST DIAGNOSTIC: ", "linked ReactOS RTL, host dispatch; not native NT evidence");
#endif
    CHECK(10, exe != NULL);
    CHECK(11, dll != NULL && dll != exe);

    say("begin ", "capture");
    capture_outer(exe, dll);
    say("ok ", "capture");

    check_request(110, "request-normal", &trace, FALSE);
    check_request(120, "request-exception", &trace, TRUE);
    check_request(130, "request-reuse", &trace, FALSE);

#ifdef UNWIND_PROBE_HOST_RTL
    say("MIXED HOST PASS", "");
#else
    say("PASS", "");
#endif
    ExitProcess(0);
}

#endif
