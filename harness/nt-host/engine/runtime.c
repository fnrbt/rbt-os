/* runtime.exe: an independent Win64 consumer of the loader, TLS, threads,
 * memory, clocks and structured exceptions. It needs only kernel32, ntdll and
 * workpool++.dll (runtime_dll.c). Each stage prints "RBT-RT: begin" and "ok".
 * The first failed check prints "RBT-RT: FAIL" and ends the process with exit
 * code 1. "RBT-RT: PASS" is printed once, after every check. */
#include <windows.h>

#define NOINLINE __attribute__((noinline))
#define WP_API __declspec(dllimport)

/* Interface of workpool++.dll, kept identical to runtime_dll.c. */
typedef struct WpState {
    HMODULE module;
    ULONG process_tid;
    LONG process_attach;
    LONG process_detach;
    LONG thread_attach;
    LONG detach_mask;
    LONG static_load;
} WpState;

typedef struct WpTrace {
    volatile LONG order;
    volatile LONG finally_count;
    volatile LONG abnormal;
    volatile LONG returned;
    volatile LONG invalid;
    LONG raise;
    ULONG_PTR cookie;
} WpTrace;

#define WP_EXCEPTION 0xE0525401UL

WP_API void WpQuery(WpState *out);
WP_API ULONG WpBindThread(LONG id);
WP_API ULONG WpCheckThread(LONG id);
WP_API ULONG_PTR WpTlsAddress(void);
WP_API ULONG64 WpSeed(ULONG64 index);
WP_API void WpTransform(const ULONG64 *in, ULONG64 *out, ULONG begin, ULONG end, ULONG total);
WP_API BOOL WpDirectory(const void *image, ULONG index, ULONG *rva, ULONG *size);
WP_API BOOL WpIsCode(const void *image, ULONG_PTR address);
WP_API ULONG WpVerifyTable(void);
WP_API void WpRaise(ULONG depth, WpTrace *trace);

__declspec(dllimport) ULONG __cdecl DbgPrint(const char *format, ...);

#define WORKERS 4
#define WORKER_MASK ((1L << WORKERS) - 1)
#define MAIN_ID 8
#define PHASES 5
#define ITEMS 65536U /* a power of two, divisible by WORKERS */
#define PART (ITEMS / WORKERS)
#define ARRAY_BYTES ((SIZE_T)ITEMS * sizeof(ULONG64))
#define TAIL_BYTES ((SIZE_T)65536)
#define REGION_BYTES (2 * ARRAY_BYTES + TAIL_BYTES)
#define BUCKETS 256U
#define WAIT_LIMIT 60000U
#define EXIT_BASE 0x5200U
#define RAISE_DEPTH 3U
#define TLS_WORDS 3
#define PAGE_BYTES ((SIZE_T)4096)
#define PAGE_WORDS ((ULONG)(PAGE_BYTES / sizeof(ULONG64)))
#define SPARSE_BYTES ((SIZE_T)256 << 20)

/* The linker's default bases. runtime.sh checks that both files have them. */
#define EXE_PREFERRED 0x140000000ULL
#define DLL_PREFERRED 0x180000000ULL

typedef struct Worker {
    LONG id;
    HANDLE thread;
    HANDLE done;
    ULONG tid;
    ULONG_PTR exe_tls;
    ULONG_PTR dll_tls;
    ULONG *histogram;
    ULONG64 digest;
    WpTrace trace;
} Worker;

static Worker workers[WORKERS];
static HANDLE go[PHASES];
static LONG entered[PHASES];
static ULONG64 *input;
static ULONG64 *output;
static ULONG dynamic_slot;
static LONG failed;

/* Reporting */

static __declspec(noreturn) NOINLINE void fail(ULONG line, const char *what, ULONG64 value)
{
    ULONG error = GetLastError();
    /* Only the first failing thread reports. */
    if (!__atomic_exchange_n(&failed, 1, __ATOMIC_SEQ_CST)) {
        DbgPrint("RBT-RT: FAIL runtime.c:%lu tid=%lu value=%p error=%lu: %s\n",
                 line, GetCurrentThreadId(), (void *)value, error, what);
        ExitProcess(1);
    }
    for (;;) Sleep(INFINITE);
}

#define CHECK(condition) \
    do { if (!(condition)) fail(__LINE__, #condition, 0); } while (0)
#define CHECK_EQUAL(actual, expected) \
    do { \
        ULONG64 actual_ = (ULONG64)(actual); \
        if (actual_ != (ULONG64)(expected)) fail(__LINE__, #actual " == " #expected, actual_); \
    } while (0)

static void begin(const char *stage) { DbgPrint("RBT-RT: begin %s\n", stage); }
static void ok(const char *stage) { DbgPrint("RBT-RT: ok %s\n", stage); }

/* Static TLS and a PE TLS callback, without a CRT. Clang puts thread
 * variables in .tls$, which the linker sorts between the two markers. */

static void NTAPI tls_callback(PVOID image, DWORD reason, PVOID reserved);
static const PIMAGE_TLS_CALLBACK tls_callbacks[] = { tls_callback, NULL };

__attribute__((section(".tls"), aligned(16))) char _tls_start = 0;
__attribute__((section(".tls$ZZZ"))) char _tls_end = 0;
ULONG _tls_index = 0;
const IMAGE_TLS_DIRECTORY64 _tls_used = {
    .StartAddressOfRawData = (ULONG_PTR)&_tls_start,
    .EndAddressOfRawData = (ULONG_PTR)&_tls_end,
    .AddressOfIndex = (ULONG_PTR)&_tls_index,
    .AddressOfCallBacks = (ULONG_PTR)tls_callbacks,
};

/* Volatile: every access must go through the thread's own TLS block. */
static __thread volatile ULONG64 tls_words[TLS_WORDS] = {
    0xA5A55A5AC3C33C3CULL, 0x0123456789ABCDEFULL, 0xFEDCBA9876543210ULL,
};
static __thread volatile ULONG tls_callback_tid;
static __thread volatile LONG tls_id = -1;

static PVOID callback_image;
static LONG callback_process;
static LONG callback_threads;
static LONG callback_detach_mask;

static void NTAPI tls_callback(PVOID image, DWORD reason, PVOID reserved)
{
    (void)reserved;
    switch (reason) {
    case DLL_PROCESS_ATTACH:
        callback_image = image;
        tls_callback_tid = GetCurrentThreadId();
        __atomic_add_fetch(&callback_process, 1, __ATOMIC_SEQ_CST);
        break;
    case DLL_THREAD_ATTACH:
        tls_callback_tid = GetCurrentThreadId();
        __atomic_add_fetch(&callback_threads, 1, __ATOMIC_SEQ_CST);
        break;
    case DLL_THREAD_DETACH:
        if (tls_id >= 0) __atomic_fetch_or(&callback_detach_mask, 1L << tls_id, __ATOMIC_SEQ_CST);
        break;
    }
}

static ULONG64 thread_word(LONG id, ULONG index)
{
    return 0xE4E0000000000000ULL + ((ULONG64)(ULONG)id << 16) + index;
}

static NOINLINE void check_thread_tls(LONG id)
{
    CHECK(tls_id == id);
    for (ULONG i = 0; i < TLS_WORDS; i++) CHECK_EQUAL(tls_words[i], thread_word(id, i));
    CHECK_EQUAL(WpCheckThread(id), 0);
}

/* First use on a thread: expect both templates, then diverge from them. */
static NOINLINE void bind_thread_tls(LONG id)
{
    CHECK_EQUAL(tls_words[0], 0xA5A55A5AC3C33C3CULL);
    CHECK_EQUAL(tls_words[1], 0x0123456789ABCDEFULL);
    CHECK_EQUAL(tls_words[2], 0xFEDCBA9876543210ULL);
    CHECK(tls_id == -1);
    CHECK_EQUAL(tls_callback_tid, GetCurrentThreadId());
    for (ULONG i = 0; i < TLS_WORDS; i++) tls_words[i] = thread_word(id, i);
    tls_id = id;
    CHECK_EQUAL(WpBindThread(id), 0);
    check_thread_tls(id);
}

/* Structured exceptions. trace->order gains one digit per event: 1 inner
 * filter, 2 outer filter, 3 DLL __finally, 4 handler. Both filters must run
 * before the unwind starts, so an exception leaves 1234. */

static LONG inner_filter(WpTrace *trace)
{
    trace->order = trace->order * 10 + 1;
    return EXCEPTION_CONTINUE_SEARCH;
}

static LONG outer_filter(const EXCEPTION_POINTERS *pointers, WpTrace *trace)
{
    const EXCEPTION_RECORD *record = pointers->ExceptionRecord;
    if (record->ExceptionCode != WP_EXCEPTION || record->ExceptionFlags != 0 ||
        record->NumberParameters != 2 || record->ExceptionInformation[0] != trace->cookie ||
        record->ExceptionInformation[1] != (ULONG_PTR)trace || !pointers->ContextRecord)
        trace->invalid = 1;
    trace->order = trace->order * 10 + 2;
    return EXCEPTION_EXECUTE_HANDLER;
}

static NOINLINE void pass_through(WpTrace *trace)
{
    __try {
        WpRaise(RAISE_DEPTH, trace);
    } __except (inner_filter(trace)) {
        trace->invalid = 2;
    }
    trace->returned = trace->returned + 1;
}

static NOINLINE ULONG catch_exception(WpTrace *trace)
{
    ULONG code = 0;
    __try {
        pass_through(trace);
    } __except (outer_filter(__exception_info(), trace)) {
        code = __exception_code();
        trace->order = trace->order * 10 + 4;
    }
    return code;
}

static void reset_trace(WpTrace *trace, LONG raise, ULONG_PTR cookie)
{
    trace->order = 0;
    trace->finally_count = 0;
    trace->abnormal = 0;
    trace->returned = 0;
    trace->invalid = 0;
    trace->raise = raise;
    trace->cookie = cookie;
}

static NOINLINE void check_exceptions(WpTrace *trace, ULONG_PTR cookie)
{
    /* Normal exit: __finally runs once and every frame returns. */
    reset_trace(trace, FALSE, cookie);
    CHECK_EQUAL(catch_exception(trace), 0);
    CHECK_EQUAL(trace->order, 3);
    CHECK_EQUAL(trace->finally_count, 1);
    CHECK_EQUAL(trace->abnormal, 0);
    CHECK_EQUAL(trace->returned, RAISE_DEPTH + 3);
    CHECK_EQUAL(trace->invalid, 0);

    /* Exceptional exit: no abandoned frame resumes. */
    reset_trace(trace, TRUE, cookie);
    CHECK_EQUAL(catch_exception(trace), WP_EXCEPTION);
    CHECK_EQUAL(trace->order, 1234);
    CHECK_EQUAL(trace->finally_count, 1);
    CHECK_EQUAL(trace->abnormal, 1);
    CHECK_EQUAL(trace->returned, 0);
    CHECK_EQUAL(trace->invalid, 0);
}

/* Reference results, computed without workpool++.dll */

static ULONG64 rotate(ULONG64 value, ULONG count)
{
    count &= 63;
    return (value << count) | (value >> ((64 - count) & 63));
}

static ULONG64 reference_seed(ULONG64 index)
{
    ULONG64 z = (index + 1) * 0x9E3779B97F4A7C15ULL;
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ULL;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBULL;
    return z ^ (z >> 31);
}

static ULONG64 reference_output(ULONG i)
{
    ULONG64 a = reference_seed(i);
    ULONG64 b = reference_seed((i * 40503U + 12289U) % ITEMS);
    switch (i % 4) {
    case 0: return a + rotate(b, 13);
    case 1: return a ^ (b * 0x9E3779B97F4A7C15ULL);
    case 2: return (a - b) ^ (a >> 29);
    default: return rotate(a, (ULONG)(b % 64)) + b;
    }
}

static ULONG64 digest_step(ULONG64 digest, ULONG64 value)
{
    return (rotate(digest, 7) ^ value) * 0x100000001B3ULL;
}

/* Worker phases, each ended by a barrier in run_workers */

static void phase_tls(Worker *worker)
{
    bind_thread_tls(worker->id);
    worker->tid = GetCurrentThreadId();
    worker->exe_tls = (ULONG_PTR)&tls_words[0];
    worker->dll_tls = WpTlsAddress();
    SetLastError(ERROR_GEN_FAILURE);
    CHECK(TlsGetValue(dynamic_slot) == NULL);
    CHECK_EQUAL(GetLastError(), ERROR_SUCCESS);
    CHECK(TlsSetValue(dynamic_slot, worker));
}

static void phase_fill(Worker *worker)
{
    ULONG first = (ULONG)worker->id * PART;
    SIZE_T bytes = PART * sizeof(ULONG64);
    /* Other workers have written their TLS since the last phase. */
    check_thread_tls(worker->id);
    CHECK(TlsGetValue(dynamic_slot) == worker);
    CHECK(VirtualAlloc(input + first, bytes, MEM_COMMIT, PAGE_READWRITE) == input + first);
    CHECK(VirtualAlloc(output + first, bytes, MEM_COMMIT, PAGE_READWRITE) == output + first);
    for (ULONG i = first; i < first + PART; i++) {
        CHECK_EQUAL(input[i], 0);
        CHECK_EQUAL(output[i], 0);
        input[i] = WpSeed(i);
    }
}

/* Reads inputs from every partition, so it depends on the fill barrier. */
static void phase_transform(Worker *worker)
{
    ULONG first = (ULONG)worker->id * PART;
    WpTransform(input, output, first, first + PART, ITEMS);
}

static void phase_reduce(Worker *worker)
{
    ULONG first = (ULONG)worker->id * PART;
    ULONG64 digest = 0;
    ULONG *histogram = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, BUCKETS * sizeof(ULONG));
    CHECK(histogram != NULL);
    for (ULONG i = 0; i < BUCKETS; i++) CHECK_EQUAL(histogram[i], 0);
    for (ULONG i = first; i < first + PART; i++) {
        histogram[output[i] % BUCKETS]++;
        digest = digest_step(digest, output[i]);
    }
    worker->digest = digest;
    worker->histogram = histogram;
}

static void phase_exceptions(Worker *worker)
{
    check_exceptions(&worker->trace, 0xC00C1E00U + (ULONG)worker->id);
    check_thread_tls(worker->id);
    CHECK(TlsGetValue(dynamic_slot) == worker);
}

typedef void (*Phase)(Worker *);

/* Needs DIR64 relocations. Volatile: calls must load the stored pointers. */
static Phase volatile phase_table[PHASES] = {
    phase_tls, phase_fill, phase_transform, phase_reduce, phase_exceptions,
};
static const char *const phase_names[PHASES] = {
    "phase-tls", "phase-fill", "phase-transform", "phase-reduce", "phase-exceptions",
};

static DWORD WINAPI worker_main(LPVOID argument)
{
    Worker *worker = argument;
    for (ULONG i = 0; i < PHASES; i++) {
        CHECK_EQUAL(WaitForSingleObject(go[i], WAIT_LIMIT), WAIT_OBJECT_0);
        __atomic_add_fetch(&entered[i], 1, __ATOMIC_SEQ_CST);
        phase_table[i](worker);
        CHECK(SetEvent(worker->done));
    }
    return EXIT_BASE + (ULONG)worker->id;
}

/* Main-thread stages */

static NOINLINE void check_images(HMODULE exe, HMODULE dll)
{
    /* Volatile stores force RIP-relative addresses, not relocated constants. */
    volatile ULONG_PTR expected[PHASES];
    MEMORY_BASIC_INFORMATION memory;
    ULONG rva, size;
    begin("relocations");
    expected[0] = (ULONG_PTR)phase_tls;
    expected[1] = (ULONG_PTR)phase_fill;
    expected[2] = (ULONG_PTR)phase_transform;
    expected[3] = (ULONG_PTR)phase_reduce;
    expected[4] = (ULONG_PTR)phase_exceptions;
    DbgPrint("RBT-RT: exe=%p (preferred %p) dll=%p (preferred %p)\n",
             exe, (void *)EXE_PREFERRED, dll, (void *)DLL_PREFERRED);
    CHECK(exe != NULL && dll != NULL && exe != dll);
    /* Both images must have moved, or correct pointers would prove nothing.
     * Do not compare with the mapped headers: a loader may update ImageBase.
     * Do not read .reloc: it is discardable. runtime.sh checks its entries. */
    CHECK((ULONG_PTR)exe != EXE_PREFERRED);
    CHECK((ULONG_PTR)dll != DLL_PREFERRED);
    for (ULONG i = 0; i < PHASES; i++) {
        ULONG_PTR value = (ULONG_PTR)phase_table[i];
        CHECK_EQUAL(value, expected[i]);
        CHECK(WpIsCode(exe, value));
    }
    CHECK_EQUAL(WpVerifyTable(), 0);
    CHECK(WpIsCode(dll, (ULONG_PTR)WpSeed));
    CHECK(!WpIsCode(exe, (ULONG_PTR)WpSeed));

    CHECK_EQUAL(VirtualQuery((const void *)expected[0], &memory, sizeof(memory)), sizeof(memory));
    CHECK(memory.AllocationBase == (PVOID)exe);
    CHECK_EQUAL(memory.State, MEM_COMMIT);
    CHECK_EQUAL(memory.Type, MEM_IMAGE);

    CHECK(WpDirectory(exe, IMAGE_DIRECTORY_ENTRY_TLS, &rva, &size));
    CHECK_EQUAL((ULONG_PTR)exe + rva, (ULONG_PTR)&_tls_used);
    CHECK_EQUAL(size, sizeof(_tls_used));
    ok("relocations");
}

typedef ULONG64 (*SeedFunction)(ULONG64);

static NOINLINE void check_loader(HMODULE dll)
{
    WpState state;
    HMODULE loaded;
    FARPROC address;
    SeedFunction seed;
    begin("loader");
    WpQuery(&state);
    CHECK(state.module == dll);
    CHECK_EQUAL(state.process_attach, 1);
    CHECK_EQUAL(state.process_detach, 0);
    CHECK_EQUAL(state.process_tid, GetCurrentThreadId());
    CHECK(state.static_load);

    /* The first two published SplitMix64 outputs for seed zero. */
    CHECK_EQUAL(WpSeed(0), 0xE220A8397B1DCDAFULL);
    CHECK_EQUAL(WpSeed(1), 0x6E789E6AA1B965F4ULL);

    loaded = LoadLibraryW(L"workpool++.dll");
    CHECK(loaded == dll);
    address = GetProcAddress(loaded, "WpSeed");
    CHECK(address != NULL);
    seed = (SeedFunction)(void (*)(void))address;
    CHECK(seed == WpSeed);
    CHECK_EQUAL(seed(2), reference_seed(2));
    SetLastError(ERROR_SUCCESS);
    CHECK(GetProcAddress(loaded, "WpNoSuchExport") == NULL);
    CHECK_EQUAL(GetLastError(), ERROR_PROC_NOT_FOUND);

    /* The static import must keep the DLL mapped and initialized. */
    CHECK(FreeLibrary(loaded));
    CHECK(GetModuleHandleW(L"workpool++.dll") == dll);
    CHECK_EQUAL(seed(3), reference_seed(3));
    WpQuery(&state);
    CHECK_EQUAL(state.process_attach, 1);
    CHECK_EQUAL(state.process_detach, 0);
    ok("loader");
}

static NOINLINE void check_main_tls(HMODULE exe)
{
    begin("main-tls");
    CHECK_EQUAL(__atomic_load_n(&callback_process, __ATOMIC_SEQ_CST), 1);
    CHECK(callback_image == (PVOID)exe);
    /* Workers must later see the templates, not a copy of these writes. */
    bind_thread_tls(MAIN_ID);
    dynamic_slot = TlsAlloc();
    CHECK(dynamic_slot != TLS_OUT_OF_INDEXES);
    CHECK(TlsGetValue(dynamic_slot) == NULL);
    CHECK(TlsSetValue(dynamic_slot, &dynamic_slot));
    CHECK(TlsGetValue(dynamic_slot) == &dynamic_slot);
    ok("main-tls");
}

static void check_function_entry(HMODULE module, ULONG_PTR pc, BOOL is_start)
{
    DWORD64 base = 0;
    ULONG rva, size;
    ULONG_PTR table;
    const RUNTIME_FUNCTION *entry = RtlLookupFunctionEntry(pc, &base, NULL);
    CHECK(entry != NULL);
    CHECK_EQUAL(base, (ULONG_PTR)module);
    CHECK(entry->BeginAddress <= pc - base && pc - base < entry->EndAddress);
    if (is_start) CHECK_EQUAL(entry->BeginAddress, pc - base);
    CHECK(entry->UnwindData != 0);
    CHECK(WpDirectory(module, IMAGE_DIRECTORY_ENTRY_EXCEPTION, &rva, &size));
    table = (ULONG_PTR)module + rva;
    CHECK((ULONG_PTR)entry >= table && (ULONG_PTR)entry + sizeof(*entry) <= table + size);
}

static NOINLINE void check_unwind_data(HMODULE exe, HMODULE dll)
{
    begin("unwind-data");
    check_function_entry(exe, (ULONG_PTR)catch_exception, TRUE);
    check_function_entry(dll, (ULONG_PTR)WpRaise, TRUE);
    /* An address inside the live caller's body, not a function start. */
    check_function_entry(exe, (ULONG_PTR)__builtin_return_address(0), FALSE);
    ok("unwind-data");
}

static ULONG64 elapsed_ms(LARGE_INTEGER from, LARGE_INTEGER to, LARGE_INTEGER frequency)
{
    return (ULONG64)(to.QuadPart - from.QuadPart) * 1000 / (ULONG64)frequency.QuadPart;
}

static ULONG64 system_time(void)
{
    FILETIME time;
    GetSystemTimeAsFileTime(&time);
    return (ULONG64)time.dwHighDateTime << 32 | time.dwLowDateTime;
}

/* Lower bounds are below the requested delays to allow for tick rounding.
 * Upper bounds only have to catch a wait that ignores its deadline. */
static NOINLINE void check_clocks(void)
{
    LARGE_INTEGER frequency, start, previous, now, due;
    ULONG64 time_start, milliseconds;
    ULONG tick_start, ticks;
    HANDLE event, timer;

    begin("clocks");
    CHECK(QueryPerformanceFrequency(&frequency));
    CHECK(frequency.QuadPart > 0);
    CHECK(QueryPerformanceCounter(&previous));
    for (ULONG i = 0; i < 4096; i++) {
        CHECK(QueryPerformanceCounter(&now));
        CHECK(now.QuadPart >= previous.QuadPart);
        previous = now;
    }
    ok("clocks");

    begin("wait-timeout");
    event = CreateEventW(NULL, TRUE, FALSE, NULL);
    CHECK(event != NULL);
    CHECK(QueryPerformanceCounter(&start));
    CHECK_EQUAL(WaitForSingleObject(event, 100), WAIT_TIMEOUT);
    CHECK(QueryPerformanceCounter(&now));
    milliseconds = elapsed_ms(start, now, frequency);
    DbgPrint("RBT-RT: 100 ms timeout took %lu ms\n", (ULONG)milliseconds);
    CHECK(milliseconds >= 60 && milliseconds < WAIT_LIMIT);
    CHECK(CloseHandle(event));
    ok("wait-timeout");

    begin("waitable-timer");
    timer = CreateWaitableTimerW(NULL, TRUE, NULL);
    CHECK(timer != NULL);
    CHECK_EQUAL(WaitForSingleObject(timer, 0), WAIT_TIMEOUT);
    due.QuadPart = -1000000; /* 100 ms from now, in 100 ns units */
    time_start = system_time();
    CHECK(time_start != 0);
    tick_start = GetTickCount();
    CHECK(QueryPerformanceCounter(&start));
    CHECK(SetWaitableTimer(timer, &due, 0, NULL, NULL, FALSE));
    CHECK_EQUAL(WaitForSingleObject(timer, WAIT_LIMIT), WAIT_OBJECT_0);
    CHECK(QueryPerformanceCounter(&now));
    ticks = GetTickCount() - tick_start;
    milliseconds = elapsed_ms(start, now, frequency);
    DbgPrint("RBT-RT: 100 ms timer took %lu ms, %lu ms by tick count\n", (ULONG)milliseconds, ticks);
    CHECK(milliseconds >= 60 && milliseconds < WAIT_LIMIT);
    CHECK(ticks >= 60 && ticks < 2 * WAIT_LIMIT);
    CHECK(system_time() > time_start);
    /* A manual-reset timer stays signaled. */
    CHECK_EQUAL(WaitForSingleObject(timer, 0), WAIT_OBJECT_0);
    CHECK(CloseHandle(timer));
    ok("waitable-timer");
}

static void check_region(const void *address, const void *allocation, ULONG state, SIZE_T size)
{
    MEMORY_BASIC_INFORMATION memory;
    CHECK_EQUAL(VirtualQuery(address, &memory, sizeof(memory)), sizeof(memory));
    CHECK(memory.BaseAddress == address);
    CHECK(memory.AllocationBase == allocation);
    CHECK_EQUAL(memory.State, state);
    CHECK_EQUAL(memory.Type, MEM_PRIVATE);
    CHECK_EQUAL(memory.RegionSize, size);
    if (state == MEM_COMMIT) CHECK_EQUAL(memory.Protect, PAGE_READWRITE);
}

static void check_free(const void *address)
{
    MEMORY_BASIC_INFORMATION memory;
    CHECK_EQUAL(VirtualQuery(address, &memory, sizeof(memory)), sizeof(memory));
    CHECK_EQUAL(memory.State, MEM_FREE);
}

/* Commit one reserved page, expect zeros, then fill it with seed + index. */
static void commit_page(volatile ULONG64 *page, ULONG64 seed)
{
    CHECK(VirtualAlloc((void *)page, PAGE_BYTES, MEM_COMMIT, PAGE_READWRITE) == (void *)page);
    for (ULONG i = 0; i < PAGE_WORDS; i++) CHECK_EQUAL(page[i], 0);
    for (ULONG i = 0; i < PAGE_WORDS; i++) page[i] = seed + i;
}

static void check_page(const volatile ULONG64 *page, ULONG64 seed)
{
    for (ULONG i = 0; i < PAGE_WORDS; i++) CHECK_EQUAL(page[i], seed + i);
}

/* A large reservation with only its two end pages ever committed. The middle
 * is queried but never touched, so it should not need backing memory. */
static NOINLINE void check_sparse_memory(void)
{
    const ULONG64 first_seed = 0xF1F1000000000000ULL, last_seed = 0x1A57000000000000ULL;
    BYTE *base, *middle, *last;
    begin("sparse-reserve");
    base = VirtualAlloc(NULL, SPARSE_BYTES, MEM_RESERVE, PAGE_READWRITE);
    CHECK(base != NULL);
    middle = base + PAGE_BYTES;
    last = base + SPARSE_BYTES - PAGE_BYTES;
    DbgPrint("RBT-RT: sparse reservation %p-%p\n", base, base + SPARSE_BYTES);
    check_region(base, base, MEM_RESERVE, SPARSE_BYTES);
    ok("sparse-reserve");

    begin("sparse-commit");
    commit_page((volatile ULONG64 *)base, first_seed);
    commit_page((volatile ULONG64 *)last, last_seed);
    check_page((volatile ULONG64 *)base, first_seed);
    check_page((volatile ULONG64 *)last, last_seed);
    check_region(base, base, MEM_COMMIT, PAGE_BYTES);
    check_region(middle, base, MEM_RESERVE, SPARSE_BYTES - 2 * PAGE_BYTES);
    check_region(last, base, MEM_COMMIT, PAGE_BYTES);
    ok("sparse-commit");

    begin("sparse-decommit");
    CHECK(VirtualFree(last, PAGE_BYTES, MEM_DECOMMIT));
    check_region(middle, base, MEM_RESERVE, SPARSE_BYTES - PAGE_BYTES);
    check_region(last, base, MEM_RESERVE, PAGE_BYTES);
    check_page((volatile ULONG64 *)base, first_seed);
    /* The old contents must not come back. */
    commit_page((volatile ULONG64 *)last, ~last_seed);
    check_page((volatile ULONG64 *)last, ~last_seed);
    check_page((volatile ULONG64 *)base, first_seed);
    check_region(last, base, MEM_COMMIT, PAGE_BYTES);
    ok("sparse-decommit");

    begin("sparse-release");
    CHECK(VirtualFree(base, 0, MEM_RELEASE));
    check_free(base);
    check_free(middle);
    check_free(last);
    ok("sparse-release");
}

static NOINLINE void reserve_memory(void)
{
    begin("reserve");
    input = VirtualAlloc(NULL, REGION_BYTES, MEM_RESERVE, PAGE_READWRITE);
    CHECK(input != NULL);
    output = input + ITEMS;
    check_region(input, input, MEM_RESERVE, REGION_BYTES);
    ok("reserve");
}

static NOINLINE void run_workers(HANDLE *threads)
{
    HANDLE done[WORKERS];
    begin("create-threads");
    for (ULONG i = 0; i < PHASES; i++) {
        go[i] = CreateEventW(NULL, TRUE, FALSE, NULL);
        CHECK(go[i] != NULL);
    }
    for (ULONG i = 0; i < WORKERS; i++) {
        workers[i].id = (LONG)i;
        done[i] = workers[i].done = CreateEventW(NULL, FALSE, FALSE, NULL);
        CHECK(done[i] != NULL);
    }
    for (ULONG i = 0; i < WORKERS; i++) {
        threads[i] = workers[i].thread = CreateThread(NULL, 0, worker_main, &workers[i], 0, NULL);
        CHECK(threads[i] != NULL);
    }
    ok("create-threads");

    for (ULONG i = 0; i < PHASES; i++) {
        begin(phase_names[i]);
        CHECK_EQUAL(__atomic_load_n(&entered[i], __ATOMIC_SEQ_CST), 0);
        CHECK(SetEvent(go[i]));
        CHECK_EQUAL(WaitForMultipleObjects(WORKERS, done, TRUE, WAIT_LIMIT), WAIT_OBJECT_0);
        CHECK_EQUAL(__atomic_load_n(&entered[i], __ATOMIC_SEQ_CST), WORKERS);
        ok(phase_names[i]);
    }
}

static NOINLINE void join_workers(const HANDLE *threads)
{
    WpState state;
    ULONG code, result;
    begin("join");
    result = WaitForMultipleObjects(WORKERS, threads, TRUE, WAIT_LIMIT);
    CHECK_EQUAL(result, WAIT_OBJECT_0);
    for (ULONG i = 0; i < WORKERS; i++) {
        CHECK(GetExitCodeThread(threads[i], &code));
        CHECK_EQUAL(code, EXIT_BASE + i);
    }
    ok("join");

    begin("thread-notifications");
    /* Each worker checked its own attach calls in phase-tls. Other threads
     * may exist, so the totals are lower bounds and detaches go by worker. */
    WpQuery(&state);
    CHECK(state.thread_attach >= WORKERS);
    CHECK_EQUAL(state.detach_mask, WORKER_MASK);
    CHECK_EQUAL(state.process_attach, 1);
    CHECK_EQUAL(state.process_detach, 0);
    CHECK_EQUAL(__atomic_load_n(&callback_process, __ATOMIC_SEQ_CST), 1);
    CHECK(__atomic_load_n(&callback_threads, __ATOMIC_SEQ_CST) >= WORKERS);
    CHECK_EQUAL(__atomic_load_n(&callback_detach_mask, __ATOMIC_SEQ_CST), WORKER_MASK);
    ok("thread-notifications");

    begin("tls-independence");
    /* The blocks were all live at once, between phase-tls and the join. */
    for (ULONG i = 0; i < WORKERS; i++) {
        CHECK(workers[i].tid != GetCurrentThreadId());
        CHECK(workers[i].exe_tls != (ULONG_PTR)&tls_words[0]);
        CHECK(workers[i].dll_tls != WpTlsAddress());
        for (ULONG j = 0; j < i; j++) {
            CHECK(workers[i].tid != workers[j].tid);
            CHECK(workers[i].exe_tls != workers[j].exe_tls);
            CHECK(workers[i].dll_tls != workers[j].dll_tls);
        }
    }
    check_thread_tls(MAIN_ID);
    CHECK(TlsGetValue(dynamic_slot) == &dynamic_slot);
    ok("tls-independence");
}

static NOINLINE void check_results(void)
{
    HANDLE heap = GetProcessHeap();
    ULONG *expected;
    ULONG total = 0;
    begin("results");
    check_region(input, input, MEM_COMMIT, 2 * ARRAY_BYTES);
    check_region(output + ITEMS, input, MEM_RESERVE, TAIL_BYTES);
    expected = HeapAlloc(heap, HEAP_ZERO_MEMORY, BUCKETS * sizeof(ULONG));
    CHECK(expected != NULL);
    for (ULONG w = 0; w < WORKERS; w++) {
        ULONG64 digest = 0;
        for (ULONG i = w * PART; i < (w + 1) * PART; i++) {
            ULONG64 value = reference_output(i);
            CHECK_EQUAL(input[i], reference_seed(i));
            CHECK_EQUAL(output[i], value);
            expected[value % BUCKETS]++;
            digest = digest_step(digest, value);
        }
        CHECK_EQUAL(workers[w].digest, digest);
        DbgPrint("RBT-RT: partition %lu digest %p\n", w, (void *)digest);
    }
    for (ULONG bucket = 0; bucket < BUCKETS; bucket++) {
        ULONG sum = 0;
        for (ULONG w = 0; w < WORKERS; w++) sum += workers[w].histogram[bucket];
        CHECK_EQUAL(sum, expected[bucket]);
        total += sum;
    }
    CHECK_EQUAL(total, ITEMS);
    ok("results");

    begin("cleanup");
    for (ULONG w = 0; w < WORKERS; w++) {
        /* Allocated by a thread that has exited. */
        CHECK(HeapFree(heap, 0, workers[w].histogram));
        CHECK(CloseHandle(workers[w].thread));
        CHECK(CloseHandle(workers[w].done));
    }
    CHECK(HeapFree(heap, 0, expected));
    for (ULONG i = 0; i < PHASES; i++) CHECK(CloseHandle(go[i]));
    CHECK(TlsFree(dynamic_slot));
    CHECK(VirtualFree(input, 0, MEM_RELEASE));
    check_free(input);
    ok("cleanup");
}

void WINAPI RuntimeEntry(void)
{
    HANDLE threads[WORKERS];
    WpTrace trace;
    HMODULE exe, dll;
    DbgPrint("RBT-RT: start\n");
    exe = GetModuleHandleW(NULL);
    dll = GetModuleHandleW(L"workpool++.dll");
    check_images(exe, dll);
    check_loader(dll);
    check_main_tls(exe);
    check_unwind_data(exe, dll);
    begin("exceptions");
    check_exceptions(&trace, 0xC00C1EFFU);
    ok("exceptions");
    check_clocks();
    check_sparse_memory();
    reserve_memory();
    run_workers(threads);
    join_workers(threads);
    check_results();
    CHECK_EQUAL(__atomic_load_n(&failed, __ATOMIC_SEQ_CST), 0);
    DbgPrint("RBT-RT: PASS\n");
    ExitProcess(0);
}
