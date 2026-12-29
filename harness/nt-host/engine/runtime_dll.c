/* workpool++.dll: the imported half of the guest runtime test. See runtime.c,
 * which repeats the interface below. No CRT: entry point and TLS are ours. */
#include <windows.h>

#define WP_API __declspec(dllexport)
#define NOINLINE __attribute__((noinline))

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
#define TLS_WORDS 3

/* Static TLS without a CRT. Clang puts thread variables in .tls$, which the
 * linker sorts between these two markers. The loader fills in _tls_index. */
__attribute__((section(".tls"), aligned(16))) char _tls_start = 0;
__attribute__((section(".tls$ZZZ"))) char _tls_end = 0;
ULONG _tls_index = 0;
const IMAGE_TLS_DIRECTORY64 _tls_used = {
    .StartAddressOfRawData = (ULONG_PTR)&_tls_start,
    .EndAddressOfRawData = (ULONG_PTR)&_tls_end,
    .AddressOfIndex = (ULONG_PTR)&_tls_index,
};

/* Volatile: every access must go through the thread's own TLS block. */
static __thread volatile ULONG64 tls_words[TLS_WORDS] = {
    0x1122334455667788ULL, 0x99AABBCCDDEEFF01ULL, 0x0F1E2D3C4B5A6978ULL,
};
static __thread volatile ULONG tls_attach_tid;
static __thread volatile LONG tls_id = -1;

static WpState state;

BOOL WINAPI WorkpoolEntry(HINSTANCE module, DWORD reason, LPVOID reserved)
{
    switch (reason) {
    case DLL_PROCESS_ATTACH:
        state.module = module;
        state.process_tid = GetCurrentThreadId();
        state.static_load = reserved != NULL;
        tls_attach_tid = GetCurrentThreadId();
        __atomic_add_fetch(&state.process_attach, 1, __ATOMIC_SEQ_CST);
        break;
    case DLL_THREAD_ATTACH:
        tls_attach_tid = GetCurrentThreadId();
        __atomic_add_fetch(&state.thread_attach, 1, __ATOMIC_SEQ_CST);
        break;
    case DLL_THREAD_DETACH:
        if (tls_id >= 0) __atomic_fetch_or(&state.detach_mask, 1L << tls_id, __ATOMIC_SEQ_CST);
        break;
    case DLL_PROCESS_DETACH:
        __atomic_add_fetch(&state.process_detach, 1, __ATOMIC_SEQ_CST);
        break;
    }
    return TRUE;
}

WP_API void WpQuery(WpState *out)
{
    out->module = state.module;
    out->process_tid = state.process_tid;
    out->process_attach = __atomic_load_n(&state.process_attach, __ATOMIC_SEQ_CST);
    out->process_detach = __atomic_load_n(&state.process_detach, __ATOMIC_SEQ_CST);
    out->thread_attach = __atomic_load_n(&state.thread_attach, __ATOMIC_SEQ_CST);
    out->detach_mask = __atomic_load_n(&state.detach_mask, __ATOMIC_SEQ_CST);
    out->static_load = state.static_load;
}

/* Static TLS */

static ULONG64 thread_word(LONG id, ULONG index)
{
    return 0xD11D000000000000ULL + ((ULONG64)(ULONG)id << 16) + index;
}

WP_API ULONG WpCheckThread(LONG id)
{
    if (tls_id != id) return 1;
    for (ULONG i = 0; i < TLS_WORDS; i++)
        if (tls_words[i] != thread_word(id, i)) return 2 + i;
    return 0;
}

/* First use on a thread: expect the image's template, then diverge from it. */
WP_API ULONG WpBindThread(LONG id)
{
    if (tls_words[0] != 0x1122334455667788ULL) return 10;
    if (tls_words[1] != 0x99AABBCCDDEEFF01ULL) return 11;
    if (tls_words[2] != 0x0F1E2D3C4B5A6978ULL) return 12;
    if (tls_id != -1) return 13;
    if (tls_attach_tid != GetCurrentThreadId()) return 14;
    for (ULONG i = 0; i < TLS_WORDS; i++) tls_words[i] = thread_word(id, i);
    tls_id = id;
    return WpCheckThread(id);
}

WP_API ULONG_PTR WpTlsAddress(void)
{
    return (ULONG_PTR)&tls_words[0];
}

/* Workload, dispatched through a table that needs DIR64 relocations */

typedef ULONG64 (*Operation)(ULONG64, ULONG64);

static ULONG64 rotate(ULONG64 value, ULONG count)
{
    count &= 63;
    return (value << count) | (value >> ((64 - count) & 63));
}

static ULONG64 op_add(ULONG64 a, ULONG64 b) { return a + rotate(b, 13); }
static ULONG64 op_mul(ULONG64 a, ULONG64 b) { return a ^ (b * 0x9E3779B97F4A7C15ULL); }
static ULONG64 op_sub(ULONG64 a, ULONG64 b) { return (a - b) ^ (a >> 29); }
static ULONG64 op_rot(ULONG64 a, ULONG64 b) { return rotate(a, (ULONG)(b & 63)) + b; }

static Operation volatile operations[4] = { op_add, op_mul, op_sub, op_rot };

/* SplitMix64 output number index, for seed zero. */
WP_API ULONG64 WpSeed(ULONG64 index)
{
    ULONG64 z = (index + 1) * 0x9E3779B97F4A7C15ULL;
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ULL;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBULL;
    return z ^ (z >> 31);
}

/* total is a power of two, so the odd multiplier permutes the whole input. */
WP_API void WpTransform(const ULONG64 *in, ULONG64 *out, ULONG begin, ULONG end, ULONG total)
{
    for (ULONG i = begin; i < end; i++) {
        ULONG partner = (i * 40503U + 12289U) & (total - 1);
        out[i] = operations[i & 3](in[i], in[partner]);
    }
}

/* Image inspection, used on both modules */

static const IMAGE_NT_HEADERS64 *nt_headers(const void *image)
{
    const IMAGE_DOS_HEADER *dos = image;
    const IMAGE_NT_HEADERS64 *nt;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return NULL;
    nt = (const void *)((const BYTE *)image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return NULL;
    return nt;
}

WP_API BOOL WpDirectory(const void *image, ULONG index, ULONG *rva, ULONG *size)
{
    const IMAGE_NT_HEADERS64 *nt = nt_headers(image);
    if (!nt || index >= nt->OptionalHeader.NumberOfRvaAndSizes) return FALSE;
    *rva = nt->OptionalHeader.DataDirectory[index].VirtualAddress;
    *size = nt->OptionalHeader.DataDirectory[index].Size;
    return *rva && *size;
}

/* Is address inside an executable section of this image? */
WP_API BOOL WpIsCode(const void *image, ULONG_PTR address)
{
    const IMAGE_NT_HEADERS64 *nt = nt_headers(image);
    const IMAGE_SECTION_HEADER *section;
    ULONG_PTR rva = address - (ULONG_PTR)image;
    if (!nt) return FALSE;
    section = (const void *)((const BYTE *)&nt->OptionalHeader + nt->FileHeader.SizeOfOptionalHeader);
    for (ULONG i = 0; i < nt->FileHeader.NumberOfSections; i++) {
        ULONG_PTR start = section[i].VirtualAddress;
        if (rva >= start && rva - start < section[i].Misc.VirtualSize)
            return (section[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) != 0;
    }
    return FALSE;
}

/* Compare each table slot with the RIP-relative address of its function.
 * Volatile stores keep the expected values out of relocated constant data.
 * runtime.sh checks the slots' DIR64 entries: .reloc may not be mapped here. */
WP_API ULONG WpVerifyTable(void)
{
    volatile ULONG_PTR expected[4];
    expected[0] = (ULONG_PTR)op_add;
    expected[1] = (ULONG_PTR)op_mul;
    expected[2] = (ULONG_PTR)op_sub;
    expected[3] = (ULONG_PTR)op_rot;
    for (ULONG i = 0; i < 4; i++) {
        ULONG_PTR value = (ULONG_PTR)operations[i];
        if (value != expected[i]) return 10 + i;
        if (!WpIsCode(state.module, value)) return 20 + i;
    }
    return 0;
}

/* Structured exceptions */

/* The volatile update after each call keeps every level a real frame. */
static NOINLINE void raise_nested(ULONG depth, WpTrace *trace)
{
    if (depth) {
        raise_nested(depth - 1, trace);
    } else if (trace->raise) {
        ULONG_PTR arguments[2] = { trace->cookie, (ULONG_PTR)trace };
        RaiseException(WP_EXCEPTION, 0, 2, arguments);
    }
    trace->returned = trace->returned + 1;
}

WP_API NOINLINE void WpRaise(ULONG depth, WpTrace *trace)
{
    __try {
        raise_nested(depth, trace);
    } __finally {
        if (__abnormal_termination()) trace->abnormal = trace->abnormal + 1;
        trace->finally_count = trace->finally_count + 1;
        trace->order = trace->order * 10 + 3;
    }
    trace->returned = trace->returned + 1;
}
