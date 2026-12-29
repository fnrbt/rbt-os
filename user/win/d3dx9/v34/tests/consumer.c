// An SDK consumer of d3dx9_34: only d3dx9.h declares what is called here. check.sh runs this image
// with ../../../d3d9/tests/texture-host.c.
//
// TestMain returns 0 or the failing line, plus DisassemblyLines if it is one of disassembly.c,
// SurfaceLines if it is one of surfaces.c, ConstantLines if it is one of constants.c, or SaveLines if
// it is one of save.c. When a table of cases is involved, the line alone does not name the case. All
// expected values here were worked out by hand from the token and number formats.
//
// The Direct3D objects here are fakes that record calls. The slots of methods that D3DX has no reason
// to call are null, so that calling one is a memory fault. The process heap is a fake, too, which
// tracks a few blocks of static storage. Buffers are the real ones.
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define COUNT(array) (sizeof(array) / sizeof *(array))
#define INVALID_DATA ((HRESULT)D3DXERR_INVALIDDATA)
#define CALL(object, method, ...) ((object)->lpVtbl->method((object) __VA_OPT__(,) __VA_ARGS__))

enum { Untouched = 0x5a5a5a5a };

// check.sh knows these offsets, and texture-host.c the first.
enum { DisassemblyLines = 10000, SurfaceLines = 20000, ConstantLines = 30000, SaveLines = 40000 };
int testDisassembly(void); // disassembly.c
int testSurfaces(void);    // surfaces.c
int testConstants(void);   // constants.c
int testSave(void);        // save.c, which also has the import slots of the file functions

// --- the process heap ---------------------------------------------------------------

enum { HeapBlocks = 8, HeapBlockBytes = 128 << 10, HeapGuard = 64, Dirty = 0xc3 };
#define PROCESS_HEAP ((HANDLE)(ULONG_PTR)0x4560)

static struct {
    _Alignas(16) BYTE bytes[HeapBlockBytes + HeapGuard];
    SIZE_T size;
    BOOL used;
} heapBlocks[HeapBlocks];
static UINT heapLive;      // blocks not yet freed
static UINT heapRequests;  // allocations, including those that failed
static SIZE_T heapRequest; // the size of the last one
static UINT heapFailAfter; // if not 0, the allocation with this number fails, as do all later ones
static BOOL heapMisused;   // a wrong argument, a bad or second free, or a write past the end of a block

static HANDLE WINAPI fakeProcessHeap(void) { return PROCESS_HEAP; }

// Memory is dirty unless zeros were asked for.
static void *WINAPI fakeHeapAlloc(HANDLE heap, DWORD flags, SIZE_T size)
{
    ++heapRequests;
    heapRequest = size;
    if (heap != PROCESS_HEAP || (flags != 0 && flags != HEAP_ZERO_MEMORY)) heapMisused = TRUE;
    if (heapFailAfter && heapFailAfter-- == 1) {
        heapFailAfter = 1;
        return NULL;
    }
    if (size > HeapBlockBytes) return NULL;
    for (UINT i = 0; i < HeapBlocks; ++i) {
        if (heapBlocks[i].used) continue;
        heapBlocks[i].used = TRUE;
        heapBlocks[i].size = size;
        for (SIZE_T j = 0; j < size + HeapGuard; ++j)
            heapBlocks[i].bytes[j] = j < size && flags == HEAP_ZERO_MEMORY ? 0 : Dirty;
        ++heapLive;
        return heapBlocks[i].bytes;
    }
    return NULL;
}

static BOOL WINAPI fakeHeapFree(HANDLE heap, DWORD flags, void *memory)
{
    if (heap != PROCESS_HEAP || flags) heapMisused = TRUE;
    for (UINT i = 0; i < HeapBlocks; ++i) {
        if (!heapBlocks[i].used || memory != heapBlocks[i].bytes) continue;
        const SIZE_T size = heapBlocks[i].size;
        for (SIZE_T j = 0; j < HeapGuard; ++j)
            if (heapBlocks[i].bytes[size + j] != Dirty) heapMisused = TRUE;
        for (SIZE_T j = 0; j < size; ++j) heapBlocks[i].bytes[j] = Dirty;
        heapBlocks[i].used = FALSE;
        --heapLive;
        return TRUE;
    }
    heapMisused = TRUE;
    return FALSE;
}

// The library's objects call through these import slots. The DLL has its own.
HANDLE (WINAPI *importProcessHeap)(void) __asm__("__imp_GetProcessHeap") = fakeProcessHeap;
void *(WINAPI *importHeapAlloc)(HANDLE, DWORD, SIZE_T) __asm__("__imp_HeapAlloc") = fakeHeapAlloc;
BOOL (WINAPI *importHeapFree)(HANDLE, DWORD, void *) __asm__("__imp_HeapFree") = fakeHeapFree;

// --- buffers --------------------------------------------------------------------------

static const GUID unknownIid = {0x00000000, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
static const GUID bufferIid = {0x8ba5fb08, 0x5195, 0x40e2, {0xac, 0x58, 0x0d, 0x98, 0x9c, 0x3a, 0x01, 0x02}};

static BOOL filled(const BYTE *bytes, UINT count, BYTE value)
{
    for (UINT i = 0; i < count; ++i)
        if (bytes[i] != value) return FALSE;
    return TRUE;
}

static void fill(BYTE *bytes, UINT count, BYTE value)
{
    for (UINT i = 0; i < count; ++i) bytes[i] = value;
}

static ULONG references(ID3DXBuffer *buffer)
{
    CALL(buffer, AddRef);
    return CALL(buffer, Release);
}

static int testBufferContents(void)
{
    static const DWORD lengths[] = {0, 1, 15, 16, 17, 4096, 65536};
    for (UINT i = 0; i < COUNT(lengths); ++i) {
        const DWORD size = lengths[i];
        const UINT requests = heapRequests;
        // They start as garbage.
        ID3DXBuffer *first = (void *)&heapLive, *second = (void *)&heapLive;
        CHECK(D3DXCreateBuffer(size, &first) == D3D_OK && first && first != (void *)&heapLive);
        CHECK(heapRequests == requests + 1 && heapLive == 1);
        BYTE *const bytes = CALL(first, GetBufferPointer);
        CHECK(bytes && !((ULONG_PTR)bytes & 15) && CALL(first, GetBufferSize) == size);
        CHECK(filled(bytes, size, 0));
        fill(bytes, size, 0x11);

        CHECK(D3DXCreateBuffer(size, &second) == D3D_OK && second && second != first);
        CHECK(heapRequests == requests + 2 && heapLive == 2);
        BYTE *const others = CALL(second, GetBufferPointer);
        CHECK(others && others != bytes && filled(others, size, 0));
        fill(others, size, 0x22);
        // Neither the other buffer nor the calls changed anything.
        CHECK(CALL(first, GetBufferPointer) == bytes && CALL(first, GetBufferSize) == size);
        CHECK(filled(bytes, size, 0x11));

        CHECK(CALL(first, Release) == 0 && heapLive == 1);
        CHECK(CALL(second, GetBufferPointer) == others && CALL(second, GetBufferSize) == size);
        CHECK(filled(others, size, 0x22));

        // This one gets the memory of the first, which is dirty.
        CHECK(D3DXCreateBuffer(size, &first) == D3D_OK && filled(CALL(first, GetBufferPointer), size, 0));
        CHECK(CALL(second, Release) == 0 && heapLive == 1);
        CHECK(CALL(first, Release) == 0 && heapLive == 0);
        CHECK(!heapMisused);
    }
    return 0;
}

static int testBufferReferences(void)
{
    ID3DXBuffer *buffer = NULL;
    CHECK(D3DXCreateBuffer(20, &buffer) == D3D_OK && buffer);
    BYTE *const bytes = CALL(buffer, GetBufferPointer);
    fill(bytes, 20, 0x33);
    CHECK(CALL(buffer, AddRef) == 2 && CALL(buffer, AddRef) == 3);
    CHECK(CALL(buffer, Release) == 2 && CALL(buffer, Release) == 1 && heapLive == 1);

    // Both interfaces are the same object and share its count.
    void *unknown = NULL, *same = NULL;
    CHECK(CALL(buffer, QueryInterface, &unknownIid, &unknown) == S_OK && unknown == buffer);
    CHECK(references(buffer) == 2);
    IUnknown *const base = unknown;
    CHECK(CALL(base, QueryInterface, &bufferIid, &same) == S_OK && same == buffer);
    CHECK(references(buffer) == 3);

    // Every single wrong byte matters. A failure adds no reference.
    for (UINT i = 0; i < 2 * sizeof(GUID); ++i) {
        GUID bad = i < sizeof(GUID) ? unknownIid : bufferIid;
        ((BYTE *)&bad)[i % sizeof(GUID)] ^= 1;
        void *none = buffer;
        CHECK(CALL(buffer, QueryInterface, &bad, &none) == E_NOINTERFACE && !none);
    }
    void *none = buffer;
    CHECK(CALL(buffer, QueryInterface, NULL, &none) == E_POINTER && !none);
    CHECK(CALL(buffer, QueryInterface, &bufferIid, NULL) == E_POINTER);
    CHECK(CALL(buffer, QueryInterface, NULL, NULL) == E_POINTER);
    CHECK(references(buffer) == 3);

    // The object lives until its last reference, whichever interface that is.
    CHECK(CALL(buffer, Release) == 2 && CALL(buffer, Release) == 1 && heapLive == 1);
    ID3DXBuffer *const last = same;
    CHECK(CALL(last, GetBufferPointer) == bytes && CALL(last, GetBufferSize) == 20 && filled(bytes, 20, 0x33));
    CHECK(CALL(base, Release) == 0 && heapLive == 0 && !heapMisused);
    return 0;
}

static int testBufferFailures(void)
{
    // Adding a header to these does not fit in a DWORD.
    static const DWORD large[] = {0xfffffff0, 0xfffffff8, 0xffffffff};
    ID3DXBuffer *buffer = (void *)&heapLive;
    const UINT requests = heapRequests;
    CHECK(D3DXCreateBuffer(0, NULL) == D3DERR_INVALIDCALL && D3DXCreateBuffer(16, NULL) == D3DERR_INVALIDCALL);
    CHECK(heapRequests == requests);

    heapFailAfter = 1;
    const HRESULT hr = D3DXCreateBuffer(16, &buffer);
    heapFailAfter = 0;
    CHECK(hr == E_OUTOFMEMORY && !buffer && heapRequests == requests + 1);
    for (UINT i = 0; i < COUNT(large); ++i) {
        buffer = (void *)&heapLive;
        CHECK(D3DXCreateBuffer(large[i], &buffer) == E_OUTOFMEMORY && !buffer);
        CHECK(heapRequests == requests + 2 + i && heapRequest > large[i]);
    }
    CHECK(heapLive == 0);

    // Failures do not last.
    CHECK(D3DXCreateBuffer(16, &buffer) == D3D_OK && buffer && filled(CALL(buffer, GetBufferPointer), 16, 0));
    CHECK(CALL(buffer, Release) == 0 && heapLive == 0 && !heapMisused);
    return 0;
}

// --- shader inputs ----------------------------------------------------------------

#define VS(major, minor) (0xfffe0000u | (major) << 8 | (minor))
#define PS(major, minor) (0xffff0000u | (major) << 8 | (minor))
#define END 0x0000ffffu
#define DCL 0x0200001fu
#define USAGE(usage, index) (0x80000000u | (index) << 16 | (usage))
#define NO_USAGE 0x80000000u
// Registers with a full write mask
#define V(n) (0x900f0000u | (n))
#define T(n) (0xb00f0000u | (n))
#define O(n) (0xe00f0000u | (n))
#define SAMPLER(n) (0xa00f0800u | (n))
#define TEXTURE_2D 0x90000000u
#define TEXTURE_CUBE 0x98000000u
#define TEXTURE_VOLUME 0xa0000000u
#define VPOS 0x90031000u  // .xy
#define VFACE 0x90081001u // .w

static const DWORD vertex3[] = {
    VS(3, 0),
    0x0004fffe, END, DCL, USAGE(D3DDECLUSAGE_FOG, 0), V(5),     // a comment
    0x05000051, 0xa00f0000, END, DCL, 0x0004fffe, 0x3f800000,   // def c0
    0x05000030, 0xf00f0000, END, 1, 0xffffffff, 0,              // defi i0
    0x0200002f, 0xe00f0800, 1,                                  // defb b0
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 0), V(2),
    DCL, TEXTURE_2D, SAMPLER(0),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), V(0),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), O(0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), O(11),
    0x0000fffe,                                                 // an empty comment
    DCL, USAGE(D3DDECLUSAGE_BLENDWEIGHT, 15), V(15),
    0x0300005f, 0x800f0000, 0x90e40002, 0xa0e40800,             // texldl r0, v2, s0
    0x02000001, 0xe00f0000, 0x90e40000,                         // mov o0, v0
    0x02000001, 0xe00f000b, 0x80e40000,                         // mov o11, r0
    END,
    DCL, USAGE(D3DDECLUSAGE_NORMAL, 0), V(3), END               // not part of the shader
};
static const D3DXSEMANTIC vertex3Inputs[] = {
    {D3DDECLUSAGE_TEXCOORD, 0}, {D3DDECLUSAGE_POSITION, 0}, {D3DDECLUSAGE_BLENDWEIGHT, 15}
};

static const DWORD vertex2[] = {
    VS(2, 0),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), V(0),
    DCL, USAGE(D3DDECLUSAGE_NORMAL, 0), V(1),
    DCL, USAGE(D3DDECLUSAGE_COLOR, 1), V(3),
    0x0200002e, 0xb0010000, 0x90000001,                         // mova a0.x, v1.x
    0x03000001, 0x800f0000, 0xa0e42000, 0xb0000000,             // mov r0, c0[a0.x]
    0x03000014, 0xc00f0000, 0x90e40000, 0xa0e40000,             // m4x4 oPos, v0, c0
    0x02000001, 0xd00f0000, 0x90e40003,                         // mov oD0, v3
    END
};
static const D3DXSEMANTIC vertex2Inputs[] = {
    {D3DDECLUSAGE_POSITION, 0}, {D3DDECLUSAGE_NORMAL, 0}, {D3DDECLUSAGE_COLOR, 1}
};

static const DWORD pixel3[] = {
    PS(3, 0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), 0x90030000,           // v0.xy
    DCL, NO_USAGE, VPOS,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 4), 0x900c0000,           // v0.zw
    DCL, NO_USAGE, VFACE,
    DCL, TEXTURE_VOLUME, SAMPLER(15),
    DCL, USAGE(D3DDECLUSAGE_COLOR, 0), V(9),
    0x13000001, 0x800f0000, 0xb0e41000, 0x90e40000,             // (p0) mov r0, v0
    0x02000001, 0x800f0800, 0x90e40009,                         // mov oC0, v9
    END
};
static const D3DXSEMANTIC pixel3Inputs[] = {
    {D3DDECLUSAGE_TEXCOORD, 3}, {D3DDECLUSAGE_TEXCOORD, 4}, {D3DDECLUSAGE_COLOR, 0}
};

static const DWORD pixel2[] = {
    PS(2, 0),
    0x0002fffe, DCL, END,
    DCL, NO_USAGE, 0xb0030000,                                  // t0.xy
    DCL, NO_USAGE, V(0),
    DCL, TEXTURE_2D, SAMPLER(0),
    DCL, NO_USAGE, T(7),
    DCL, TEXTURE_CUBE, SAMPLER(15),
    DCL, NO_USAGE, V(1),
    0x03000042, 0x800f0000, 0xb0e40000, 0xa0e40800,             // texld r0, t0, s0
    0x03000005, 0x800f0000, 0x80e40000, 0x90e40000,             // mul r0, r0, v0
    0x02000001, 0x800f0800, 0x80e40000,                         // mov oC0, r0
    END
};
static const DWORD pixel2x[] = {
    PS(2, 1), DCL, NO_USAGE, T(0), DCL, NO_USAGE, V(0), DCL, NO_USAGE, T(7), DCL, NO_USAGE, V(1), END
};
static const D3DXSEMANTIC pixel2Inputs[] = {
    {D3DDECLUSAGE_TEXCOORD, 0}, {D3DDECLUSAGE_COLOR, 0}, {D3DDECLUSAGE_TEXCOORD, 7}, {D3DDECLUSAGE_COLOR, 1}
};

static const DWORD noInput3[] = {
    PS(3, 0), 0x05000051, 0xa00f0000, 0, 0, 0, END, DCL, NO_USAGE, VPOS, DCL, TEXTURE_2D, SAMPLER(0),
    0x02000001, 0x800f0800, 0xa0e40000, END
};
static const DWORD noInput2[] = {VS(2, 0), 0x02000001, 0xc00f0000, 0xa0e40000, END};
static const DWORD empty[] = {PS(2, 0), END};

static D3DXSEMANTIC semantics[MAXD3DDECLLENGTH + 1];

static void clear(void)
{
    for (UINT i = 0; i < COUNT(semantics); ++i) semantics[i].Usage = semantics[i].UsageIndex = Untouched;
}

// The first `count` semantics are as expected, and the others were not written.
static BOOL written(const D3DXSEMANTIC *expected, UINT count)
{
    for (UINT i = 0; i < COUNT(semantics); ++i) {
        const UINT usage = i < count ? expected[i].Usage : Untouched;
        const UINT index = i < count ? expected[i].UsageIndex : Untouched;
        if (semantics[i].Usage != usage || semantics[i].UsageIndex != index) return FALSE;
    }
    return TRUE;
}

// Both outputs are optional.
static int accepts(const DWORD *code, const D3DXSEMANTIC *expected, UINT expectedCount)
{
    UINT count = Untouched;
    clear();
    CHECK(D3DXGetShaderInputSemantics(code, NULL, NULL) == D3D_OK);
    CHECK(D3DXGetShaderInputSemantics(code, NULL, &count) == D3D_OK && count == expectedCount);
    CHECK(D3DXGetShaderInputSemantics(code, semantics, NULL) == D3D_OK && written(expected, expectedCount));
    clear();
    count = Untouched;
    CHECK(D3DXGetShaderInputSemantics(code, semantics, &count) == D3D_OK);
    CHECK(count == expectedCount && written(expected, expectedCount));
    return 0;
}

// Failure writes nothing, even if inputs precede the error.
static int refuses(const DWORD *code, HRESULT error)
{
    UINT count = Untouched;
    clear();
    CHECK(D3DXGetShaderInputSemantics(code, semantics, &count) == error);
    CHECK(count == Untouched && written(NULL, 0));
    CHECK(D3DXGetShaderInputSemantics(code, NULL, &count) == error && count == Untouched);
    CHECK(D3DXGetShaderInputSemantics(code, NULL, NULL) == error);
    return 0;
}

static int testShaders(void)
{
    RUN(accepts(vertex3, vertex3Inputs, COUNT(vertex3Inputs)));
    RUN(accepts(vertex2, vertex2Inputs, COUNT(vertex2Inputs)));
    RUN(accepts(pixel3, pixel3Inputs, COUNT(pixel3Inputs)));
    RUN(accepts(pixel2, pixel2Inputs, COUNT(pixel2Inputs)));
    RUN(accepts(pixel2x, pixel2Inputs, COUNT(pixel2Inputs)));
    RUN(accepts(noInput3, NULL, 0));
    RUN(accepts(noInput2, NULL, 0));
    RUN(accepts(empty, NULL, 0));
    return 0;
}

static int testMalformed(void)
{
    // Each follows a valid declaration of v0.
    static const struct { DWORD version; UINT length; DWORD tokens[6]; } cases[] = {
        {PS(3, 0), 1, {DCL}},                                              // truncated
        {PS(3, 0), 2, {DCL, USAGE(5, 1)}},
        {PS(3, 0), 2, {0x02000001, 0x800f0000}},
        {PS(3, 0), 1, {0x05000051}},
        {PS(3, 0), 4, {0x0300001f, USAGE(5, 1), V(1), NO_USAGE}},          // wrong length
        {PS(3, 0), 5, {0x04000051, 0xa00f0000, 0, 0, 0}},
        {PS(3, 0), 3, {0x1200001f, USAGE(5, 1), V(1)}},                    // a predicated declaration
        {PS(3, 0), 3, {0x82000001, 0x800f0000, 0x90e40000}},               // reserved bit
        {PS(3, 0), 2, {0x8001fffe, 0}},
        {PS(3, 0), 1, {0x0001ffff}},                                       // not quite END
        {PS(3, 0), 1, {0x0000fffd}},                                       // PHASE
        {PS(3, 0), 1, {0x00000061}},                                       // no such opcode
        {PS(3, 0), 3, {DCL, USAGE(14, 0), V(1)}},                          // no such usage
        {PS(3, 0), 3, {DCL, USAGE(5, 1), V(10)}},                          // no such register
        {PS(3, 0), 3, {DCL, USAGE(5, 1), V(1) | 0x2000}},                  // relative
        {PS(3, 0), 3, {DCL, NO_USAGE, VPOS + 2}},
        {PS(3, 0), 3, {DCL, NO_USAGE, T(0)}},
        {PS(3, 0), 3, {DCL, USAGE(5, 1), O(0)}},
        {PS(3, 0), 3, {DCL, TEXTURE_2D, SAMPLER(16)}},
        {PS(2, 0), 3, {DCL, NO_USAGE, V(2)}},
        {PS(2, 0), 3, {DCL, NO_USAGE, T(8)}},
        {PS(2, 0), 3, {DCL, NO_USAGE, VPOS}},
        {VS(3, 0), 3, {DCL, USAGE(5, 1), V(16)}},
        {VS(3, 0), 3, {DCL, USAGE(5, 1), O(12)}},
        {VS(3, 0), 3, {DCL, NO_USAGE, VPOS}},
        {VS(3, 0), 3, {DCL, TEXTURE_2D, SAMPLER(4)}},
        {VS(2, 0), 3, {DCL, USAGE(5, 1), O(0)}},
        {VS(2, 0), 3, {DCL, TEXTURE_2D, SAMPLER(0)}}
    };
    static const DWORD versions[] = {
        0, VS(1, 1), PS(1, 4), VS(2, 0xff), PS(3, 0xff), PS(2, 2), VS(3, 1), VS(4, 0), 0xfffd0300, 0x43425844 // "DXBC"
    };
    static DWORD code[32];
    for (UINT i = 0; i < COUNT(cases); ++i) {
        UINT at = 0;
        code[at++] = cases[i].version;
        code[at++] = DCL;
        code[at++] = USAGE(D3DDECLUSAGE_TEXCOORD, 0);
        code[at++] = V(0);
        for (UINT j = 0; j < cases[i].length; ++j) code[at++] = cases[i].tokens[j];
        code[at++] = END;
        // Skipping that END does not find another.
        while (at < COUNT(code)) code[at++] = 0xffffffff;
        RUN(refuses(code, INVALID_DATA));
    }
    for (UINT i = 0; i < COUNT(versions); ++i) {
        code[0] = versions[i];
        code[1] = END;
        RUN(refuses(code, INVALID_DATA));
    }
    RUN(refuses(NULL, D3DERR_INVALIDCALL));
    return 0;
}

// The most tokens that are examined: 64 KiB
enum { MaxTokens = 16384 };

static int testBounds(void)
{
    static DWORD code[MaxTokens + 16];
    static D3DXSEMANTIC expected[MAXD3DDECLLENGTH];
    UINT at = 0;
    code[at++] = PS(3, 0);
    for (UINT i = 0; i < MAXD3DDECLLENGTH; ++i) {
        expected[i].Usage = i % 14;
        expected[i].UsageIndex = i % 16;
        code[at++] = DCL;
        code[at++] = USAGE(i % 14, i % 16);
        code[at++] = V(i % 10);
    }
    code[at] = END;
    RUN(accepts(code, expected, MAXD3DDECLLENGTH));
    // One input too many
    code[at++] = DCL;
    code[at++] = USAGE(D3DDECLUSAGE_COLOR, 0);
    code[at++] = V(0);
    code[at] = END;
    RUN(refuses(code, INVALID_DATA));

    // Fill up with a comment after one input. END is the last token within the limit.
    for (UINT i = 4; i < COUNT(code); ++i) code[i] = END;
    code[4] = (DWORD)(MaxTokens - 6) << 16 | 0xfffe;
    RUN(accepts(code, expected, 1));
    // END is the first token past it.
    code[4] = (DWORD)(MaxTokens - 5) << 16 | 0xfffe;
    RUN(refuses(code, INVALID_DATA));
    // The comment ends far past it.
    code[4] = 0x7ffffffe;
    RUN(refuses(code, INVALID_DATA));
    // The last instruction crosses it.
    code[4] = (DWORD)(MaxTokens - 9) << 16 | 0xfffe;
    code[MaxTokens - 4] = 0x05000051; // def c0
    code[MaxTokens - 3] = 0xa00f0000;
    RUN(refuses(code, INVALID_DATA));
    return 0;
}

// --- disassembly without memory -------------------------------------------------------
// disassembly.c tests the rest.

// Let each allocation in turn be the first that fails, until none does.
static int testDisassemblyExhaustion(void)
{
    enum { Most = 16 };
    static const DWORD code[] = {VS(2, 0), 0x02000001, 0xc00f0000, 0x90e40000, END}; // mov oPos, v0
    UINT count = 1;
    for (; count <= Most; ++count) {
        ID3DXBuffer *text = NULL;
        heapFailAfter = count;
        const HRESULT hr = D3DXDisassembleShader(code, FALSE, NULL, &text);
        heapFailAfter = 0;
        if (SUCCEEDED(hr)) {
            CHECK(text && CALL(text, GetBufferPointer) && CALL(text, GetBufferSize));
            CHECK(CALL(text, Release) == 0 && heapLive == 0);
            break;
        }
        CHECK(hr == E_OUTOFMEMORY && !text && heapLive == 0);
    }
    CHECK(count > 1 && count <= Most && !heapMisused);
    return 0;
}

static int disassemblyLine(int line) { return line ? DisassemblyLines + line : 0; }

// --- halves -------------------------------------------------------------------------

union Single { UINT bits; FLOAT value; };
union Half { WORD bits; D3DXFLOAT16 value; };
_Static_assert(sizeof(union Half) == 2, "an array of halves");

static const struct { UINT single; WORD half; } halves[] = {
    {0x00000000, 0x0000}, {0x80000000, 0x8000},
    {0x3f800000, 0x3c00}, {0xc0000000, 0xc000}, // 1, -2
    // Around 1, whose unit is 2^-10
    {0x3f800fff, 0x3c00}, {0x3f801000, 0x3c00}, // a tie, down to even
    {0x3f801001, 0x3c01}, {0x3f802fff, 0x3c01},
    {0x3f803000, 0x3c02}, {0xbf803000, 0xbc02}, // a tie, up to even
    {0x3fffefff, 0x3fff}, {0x3ffff000, 0x4000}, // carries into the exponent
    // Up to exponent 31, which is finite
    {0x477fe000, 0x7bff}, {0x477fef00, 0x7bff}, // 65504, 65519
    {0x477ff000, 0x7c00}, {0x477fff00, 0x7c00}, // 65520, 65535
    {0x47800000, 0x7c00}, {0xc7800000, 0xfc00}, // 65536
    {0x479c4000, 0x7ce2}, {0xc79c4000, 0xfce2}, // 80000
    {0x47ffc000, 0x7ffe}, {0x47ffd000, 0x7ffe}, // 130944, and a tie
    {0x47ffd001, 0x7fff}, {0x47ffe000, 0x7fff}, // 131008, the largest
    // Saturation
    {0x47fff000, 0x7fff}, {0x47ffffff, 0x7fff}, {0x48000000, 0x7fff}, {0xc8000000, 0xffff},
    {0x7f7fffff, 0x7fff}, {0xff7fffff, 0xffff}, {0x7f800000, 0x7fff}, {0xff800000, 0xffff},
    // NaN keeps its sign, quiet or signaling
    {0x7fc00000, 0x7fff}, {0xffc00000, 0xffff}, {0x7f800001, 0x7fff}, {0xff800001, 0xffff},
    {0x7fffffff, 0x7fff}, {0xffffffff, 0xffff},
    // The smallest normal, 2^-14. Normals round with all of their bits.
    {0x38800000, 0x0400}, {0xb8800000, 0x8400}, {0x38801000, 0x0400}, {0x38801001, 0x0401},
    // Subnormals, whose unit is 2^-24. Only 13 fractional bits of a unit count, so that a tie
    // extends up to the next multiple of 2^-13 units.
    {0x387fffff, 0x0400}, {0x387fe000, 0x0400}, {0xb87fe000, 0x8400}, // 1023.5 units, up to the normal
    {0x387fdfff, 0x03ff}, {0x387fc000, 0x03ff},
    {0x387fa000, 0x03fe}, {0x387fa001, 0x03fe}, {0x387fa002, 0x03ff}, // 1022.5 units
    {0x34600000, 0x0004}, {0x345fffff, 0x0003}, // 3.5 units
    {0x34200000, 0x0002}, {0x34200001, 0x0002}, {0x342001ff, 0x0002}, {0x34200200, 0x0003}, // 2.5 units
    {0x33c00000, 0x0002}, {0xb3c00000, 0x8002}, {0x33bfffff, 0x0001}, // 1.5 units
    {0x33800000, 0x0001}, {0x33000800, 0x0001}, {0xb3000800, 0x8001},
    {0x33000000, 0x0000}, {0xb3000000, 0x8000}, // half a unit
    {0x33000001, 0x0000}, {0x330007ff, 0x0000}, {0xb30007ff, 0x8000},
    {0x32ffffff, 0x0000}, {0x007fffff, 0x0000}, {0x00000001, 0x0000}, {0x80000001, 0x8000}
};

static int testHalves(void)
{
    enum { Guard = 0x5a5a };
    static union Single in[COUNT(halves)];
    static union Half out[COUNT(halves) + 2];
    for (UINT i = 0; i < COUNT(out); ++i) out[i].bits = Guard;
    for (UINT i = 0; i < COUNT(in); ++i) in[i].bits = halves[i].single;

    CHECK(D3DXFloat32To16Array(&out[1].value, &in[0].value, 0) == &out[1].value);
    for (UINT i = 0; i < COUNT(out); ++i) CHECK(out[i].bits == Guard);
    CHECK(D3DXFloat32To16Array(NULL, NULL, 0) == NULL);

    CHECK(D3DXFloat32To16Array(&out[1].value, &in[0].value, 1) == &out[1].value);
    CHECK(out[0].bits == Guard && out[1].bits == halves[0].half && out[2].bits == Guard);

    CHECK(D3DXFloat32To16Array(&out[1].value, &in[0].value, COUNT(in)) == &out[1].value);
    for (UINT i = 0; i < COUNT(in); ++i) CHECK(out[1 + i].bits == halves[i].half && in[i].bits == halves[i].single);
    CHECK(out[0].bits == Guard && out[COUNT(out) - 1].bits == Guard);
    return 0;
}

// --- a fake device --------------------------------------------------------------------

// Methods that are counted and can be made to fail
enum Step { GetCaps, GetFactory, GetCreation, GetMode, CheckFormat, Create, GetDesc, Lock, Unlock, Steps, Never = Steps };

struct Request {
    UINT width, height, depth, levels;
    DWORD usage, format;
};

static struct {
    // Set by the tests
    enum Step failing;
    HRESULT failure;
    DWORD caps;
    UINT maxWidth, maxHeight, maxVolume;
    // Recorded
    UINT calls[Steps];
    int parentRefs;
    BOOL misused; // an argument that is wrong in every test
    D3DRESOURCETYPE checkedType, createdType;
    DWORD checkedUsage, checkedFormat;
    struct Request created;
    D3DPOOL pool;
} fake;

static IDirect3DDevice9 device;
static IDirect3D9 parent;
static IDirect3DTexture9 flat;
static IDirect3DCubeTexture9 cube;
static IDirect3DVolumeTexture9 volume;

static void reset(DWORD caps)
{
    fake.failing = Never;
    fake.failure = E_FAIL;
    fake.caps = caps;
    fake.maxWidth = 4096;
    fake.maxHeight = 2048;
    fake.maxVolume = 256;
    for (UINT i = 0; i < Steps; ++i) fake.calls[i] = 0;
    fake.parentRefs = 0;
    fake.misused = FALSE;
}

static HRESULT step(enum Step which)
{
    ++fake.calls[which];
    return fake.failing == which ? fake.failure : D3D_OK;
}

static HRESULT WINAPI fakeCaps(IDirect3DDevice9 *, D3DCAPS9 *out)
{
    out->TextureCaps = fake.caps;
    out->MaxTextureWidth = fake.maxWidth;
    out->MaxTextureHeight = fake.maxHeight;
    out->MaxVolumeExtent = fake.maxVolume;
    return step(GetCaps);
}

static HRESULT WINAPI fakeParent(IDirect3DDevice9 *, IDirect3D9 **out)
{
    const HRESULT hr = step(GetFactory);
    if (FAILED(hr)) return hr;
    ++fake.parentRefs;
    *out = &parent;
    return hr;
}

static HRESULT WINAPI fakeCreation(IDirect3DDevice9 *, D3DDEVICE_CREATION_PARAMETERS *out)
{
    out->AdapterOrdinal = 3;
    out->DeviceType = D3DDEVTYPE_REF;
    return step(GetCreation);
}

static HRESULT WINAPI fakeMode(IDirect3DDevice9 *, UINT chain, D3DDISPLAYMODE *out)
{
    if (chain) fake.misused = TRUE;
    out->Format = D3DFMT_R5G6B5;
    return step(GetMode);
}

static ULONG WINAPI fakeRelease(IDirect3D9 *) { return (ULONG)--fake.parentRefs; }

static HRESULT WINAPI fakeCheck(IDirect3D9 *self, UINT adapter, D3DDEVTYPE type, D3DFORMAT display, DWORD usage,
                                D3DRESOURCETYPE resource, D3DFORMAT format)
{
    if (self != &parent || fake.parentRefs != 1 || adapter != 3 || type != D3DDEVTYPE_REF || display != D3DFMT_R5G6B5)
        fake.misused = TRUE;
    fake.checkedType = resource;
    fake.checkedUsage = usage;
    fake.checkedFormat = (DWORD)format;
    return step(CheckFormat);
}

static HRESULT created(D3DRESOURCETYPE type, UINT width, UINT height, UINT depth, UINT levels, DWORD usage,
                       D3DFORMAT format, D3DPOOL pool, const HANDLE *shared)
{
    if (shared) fake.misused = TRUE;
    fake.createdType = type;
    fake.created.width = width;
    fake.created.height = height;
    fake.created.depth = depth;
    fake.created.levels = levels;
    fake.created.usage = usage;
    fake.created.format = (DWORD)format;
    fake.pool = pool;
    return step(Create);
}

static HRESULT WINAPI fakeTexture(IDirect3DDevice9 *, UINT width, UINT height, UINT levels, DWORD usage,
                                  D3DFORMAT format, D3DPOOL pool, IDirect3DTexture9 **out, HANDLE *shared)
{
    const HRESULT hr = created(D3DRTYPE_TEXTURE, width, height, 1, levels, usage, format, pool, shared);
    if (SUCCEEDED(hr)) *out = &flat;
    return hr;
}

static HRESULT WINAPI fakeCube(IDirect3DDevice9 *, UINT edge, UINT levels, DWORD usage, D3DFORMAT format,
                               D3DPOOL pool, IDirect3DCubeTexture9 **out, HANDLE *shared)
{
    const HRESULT hr = created(D3DRTYPE_CUBETEXTURE, edge, edge, 1, levels, usage, format, pool, shared);
    if (SUCCEEDED(hr)) *out = &cube;
    return hr;
}

static HRESULT WINAPI fakeVolume(IDirect3DDevice9 *, UINT width, UINT height, UINT depth, UINT levels, DWORD usage,
                                 D3DFORMAT format, D3DPOOL pool, IDirect3DVolumeTexture9 **out, HANDLE *shared)
{
    const HRESULT hr = created(D3DRTYPE_VOLUMETEXTURE, width, height, depth, levels, usage, format, pool, shared);
    if (SUCCEEDED(hr)) *out = &volume;
    return hr;
}

static const IDirect3DDevice9Vtbl deviceMethods = {
    .GetDirect3D = fakeParent, .GetDeviceCaps = fakeCaps, .GetDisplayMode = fakeMode,
    .GetCreationParameters = fakeCreation, .CreateTexture = fakeTexture, .CreateVolumeTexture = fakeVolume,
    .CreateCubeTexture = fakeCube
};
static const IDirect3D9Vtbl parentMethods = {.Release = fakeRelease, .CheckDeviceFormat = fakeCheck};

// --- texture creation -------------------------------------------------------------------

#define HUGE_SIZE (D3DX_DEFAULT - 1)
#define ANY ((DWORD)D3DFMT_A8R8G8B8)
#define FLAT D3DRTYPE_TEXTURE
#define CUBE D3DRTYPE_CUBETEXTURE
#define VOLUME D3DRTYPE_VOLUMETEXTURE
#define CUBE_CAPS (D3DPTEXTURECAPS_CUBEMAP | D3DPTEXTURECAPS_MIPCUBEMAP)
#define VOLUME_CAPS (D3DPTEXTURECAPS_VOLUMEMAP | D3DPTEXTURECAPS_MIPVOLUMEMAP)

// `*out` starts as garbage. `*result` is set if it became the fake texture, or null after a failure.
static HRESULT create(D3DRESOURCETYPE type, const struct Request *r, D3DPOOL pool, BOOL *result)
{
    const D3DFORMAT format = (D3DFORMAT)r->format;
    HRESULT hr;
    if (type == CUBE) {
        IDirect3DCubeTexture9 *out = (void *)&fake;
        hr = D3DXCreateCubeTexture(&device, r->width, r->levels, r->usage, format, pool, &out);
        *result = out == (SUCCEEDED(hr) ? &cube : NULL);
    } else if (type == VOLUME) {
        IDirect3DVolumeTexture9 *out = (void *)&fake;
        hr = D3DXCreateVolumeTexture(&device, r->width, r->height, r->depth, r->levels, r->usage, format, pool, &out);
        *result = out == (SUCCEEDED(hr) ? &volume : NULL);
    } else {
        IDirect3DTexture9 *out = (void *)&fake;
        hr = D3DXCreateTexture(&device, r->width, r->height, r->levels, r->usage, format, pool, &out);
        *result = out == (SUCCEEDED(hr) ? &flat : NULL);
    }
    return hr;
}

// Sizes are width, height, depth and levels. The device allows 4096x2048, and 256 for volumes.
static const struct {
    D3DRESOURCETYPE type;
    DWORD caps;
    struct Request in;
    UINT width, height, depth, levels;
    DWORD format;
} shapes[] = {
    {FLAT, 0, {100, 50, 0, 0, 0, ANY}, 100, 50, 1, 7, ANY},
    {FLAT, 0, {100, 50, 0, 3, D3DUSAGE_DYNAMIC, D3DFMT_R16F}, 100, 50, 1, 3, D3DFMT_R16F},
    {FLAT, 0, {100, 50, 0, 7, 0, ANY}, 100, 50, 1, 7, ANY},
    {FLAT, 0, {100, 50, 0, 8, 0, ANY}, 100, 50, 1, 7, ANY},
    {FLAT, 0, {3, 64, 0, D3DX_DEFAULT, 0, ANY}, 3, 64, 1, 7, ANY},
    // Formats
    {FLAT, 0, {4, 4, 0, 1, 0, D3DFMT_UNKNOWN}, 4, 4, 1, 1, ANY},
    {FLAT, 0, {4, 4, 0, 1, 0, D3DX_DEFAULT}, 4, 4, 1, 1, ANY},
    // Zero and default
    {FLAT, 0, {0, 0, 0, 0, 0, ANY}, 1, 1, 1, 1, ANY},
    {FLAT, 0, {D3DX_DEFAULT, D3DX_DEFAULT, 0, 0, 0, ANY}, 256, 256, 1, 9, ANY},
    {FLAT, 0, {D3DX_DEFAULT, 64, 0, 0, 0, ANY}, 64, 64, 1, 7, ANY},
    {FLAT, 0, {32, D3DX_DEFAULT, 0, 0, 0, ANY}, 32, 32, 1, 6, ANY},
    {FLAT, 0, {D3DX_DEFAULT, 0, 0, 0, 0, ANY}, 1, 1, 1, 1, ANY},
    // Limits, powers of two and squares
    {FLAT, 0, {HUGE_SIZE, HUGE_SIZE, 0, 0, 0, ANY}, 4096, 2048, 1, 13, ANY},
    {FLAT, D3DPTEXTURECAPS_POW2, {100, 50, 0, 0, 0, ANY}, 128, 64, 1, 8, ANY},
    {FLAT, D3DPTEXTURECAPS_POW2, {HUGE_SIZE, 3, 0, 0, 0, ANY}, 4096, 4, 1, 13, ANY},
    {FLAT, D3DPTEXTURECAPS_SQUAREONLY, {100, 50, 0, 0, 0, ANY}, 100, 100, 1, 7, ANY},
    {FLAT, D3DPTEXTURECAPS_SQUAREONLY, {4000, 50, 0, 0, 0, ANY}, 2048, 2048, 1, 12, ANY},
    {FLAT, D3DPTEXTURECAPS_SQUAREONLY | D3DPTEXTURECAPS_POW2, {100, 300, 0, 0, 0, ANY}, 512, 512, 1, 10, ANY},
    {FLAT, D3DPTEXTURECAPS_CUBEMAP_POW2 | D3DPTEXTURECAPS_VOLUMEMAP_POW2, {5, 6, 0, 1, 0, ANY}, 5, 6, 1, 1, ANY},
    // Blocks
    {FLAT, 0, {5, 1, 0, 0, 0, D3DFMT_DXT1}, 8, 4, 1, 4, D3DFMT_DXT1},
    {FLAT, 0, {HUGE_SIZE, 13, 0, 1, 0, D3DFMT_DXT5}, 4096, 16, 1, 1, D3DFMT_DXT5},
    {FLAT, D3DPTEXTURECAPS_POW2, {1, 9, 0, 0, 0, D3DFMT_DXT3}, 4, 16, 1, 5, D3DFMT_DXT3},
    // Generated levels
    {FLAT, 0, {64, 64, 0, 0, D3DUSAGE_AUTOGENMIPMAP, ANY}, 64, 64, 1, 0, ANY},
    {FLAT, 0, {64, 64, 0, 1, D3DUSAGE_AUTOGENMIPMAP, ANY}, 64, 64, 1, 1, ANY},
    {FLAT, 0, {64, 64, 0, 2, D3DUSAGE_AUTOGENMIPMAP, ANY}, 64, 64, 1, 0, ANY},
    {FLAT, 0, {64, 64, 0, D3DX_DEFAULT, D3DUSAGE_AUTOGENMIPMAP, ANY}, 64, 64, 1, 0, ANY},

    {CUBE, CUBE_CAPS, {0, 0, 0, 0, 0, ANY}, 256, 256, 1, 9, ANY},
    {CUBE, CUBE_CAPS, {D3DX_DEFAULT, 0, 0, 2, 0, ANY}, 256, 256, 1, 2, ANY},
    {CUBE, CUBE_CAPS | D3DPTEXTURECAPS_POW2, {100, 0, 0, 0, 0, ANY}, 100, 100, 1, 7, ANY},
    {CUBE, CUBE_CAPS | D3DPTEXTURECAPS_CUBEMAP_POW2, {100, 0, 0, 0, 0, ANY}, 128, 128, 1, 8, ANY},
    {CUBE, CUBE_CAPS, {HUGE_SIZE, 0, 0, 0, 0, ANY}, 4096, 4096, 1, 13, ANY},
    {CUBE, CUBE_CAPS, {5, 0, 0, 0, 0, D3DFMT_DXT1}, 8, 8, 1, 4, D3DFMT_DXT1},
    {CUBE, D3DPTEXTURECAPS_CUBEMAP, {100, 0, 0, 0, 0, ANY}, 100, 100, 1, 1, ANY},

    {VOLUME, VOLUME_CAPS, {0, 0, 0, 0, 0, ANY}, 1, 1, 1, 1, ANY},
    {VOLUME, VOLUME_CAPS, {D3DX_DEFAULT, D3DX_DEFAULT, D3DX_DEFAULT, 0, 0, ANY}, 256, 256, 1, 9, ANY},
    {VOLUME, VOLUME_CAPS, {10, 20, 40, 0, 0, ANY}, 10, 20, 40, 6, ANY},
    {VOLUME, VOLUME_CAPS | D3DPTEXTURECAPS_VOLUMEMAP_POW2, {10, 20, 40, 0, 0, ANY}, 16, 32, 64, 7, ANY},
    {VOLUME, VOLUME_CAPS, {HUGE_SIZE, 1, HUGE_SIZE, 0, 0, ANY}, 256, 1, 256, 9, ANY},
    {VOLUME, VOLUME_CAPS, {5, 5, 5, 0, 0, D3DFMT_DXT5}, 8, 8, 5, 4, D3DFMT_DXT5},
    {VOLUME, D3DPTEXTURECAPS_VOLUMEMAP, {8, 8, 8, 0, 0, ANY}, 8, 8, 8, 1, ANY}
};

static int testShapes(void)
{
    static const D3DPOOL pools[] = {D3DPOOL_DEFAULT, D3DPOOL_MANAGED, D3DPOOL_SYSTEMMEM, D3DPOOL_SCRATCH};
    for (UINT i = 0; i < COUNT(shapes); ++i) {
        const D3DPOOL pool = pools[i % COUNT(pools)];
        BOOL result;
        reset(shapes[i].caps);
        CHECK(create(shapes[i].type, &shapes[i].in, pool, &result) == D3D_OK && result);
        for (enum Step s = GetCaps; s <= Create; ++s) CHECK(fake.calls[s] == 1);
        CHECK(!fake.misused && fake.parentRefs == 0);
        CHECK(fake.checkedType == shapes[i].type && fake.createdType == shapes[i].type);
        CHECK(fake.checkedUsage == shapes[i].in.usage && fake.created.usage == shapes[i].in.usage);
        CHECK(fake.checkedFormat == shapes[i].format && fake.created.format == shapes[i].format);
        CHECK(fake.created.width == shapes[i].width && fake.created.height == shapes[i].height);
        CHECK(fake.created.depth == shapes[i].depth && fake.created.levels == shapes[i].levels);
        CHECK(fake.pool == pool);
    }

    // Limits that are not themselves valid sizes
    static const struct Request large = {5000, 5000, 1, 1, 0, D3DFMT_DXT1};
    BOOL result;
    reset(D3DPTEXTURECAPS_POW2);
    fake.maxWidth = 3000;
    CHECK(create(FLAT, &large, D3DPOOL_MANAGED, &result) == D3D_OK && fake.created.width == 2048);
    reset(0);
    fake.maxWidth = 3002;
    CHECK(create(FLAT, &large, D3DPOOL_MANAGED, &result) == D3D_OK && fake.created.width == 3000);
    // No texture at all
    reset(0);
    fake.maxWidth = 0;
    CHECK(create(FLAT, &large, D3DPOOL_MANAGED, &result) == D3DERR_NOTAVAILABLE && result && !fake.calls[Create]);
    return 0;
}

static int testCreationFailures(void)
{
    static const D3DRESOURCETYPE types[] = {FLAT, CUBE, VOLUME};
    static const DWORD badUsages[] = {
        D3DUSAGE_WRITEONLY, D3DUSAGE_DONOTCLIP, D3DUSAGE_POINTS, D3DUSAGE_RTPATCHES, D3DUSAGE_NPATCHES, 0xffffffff
    };
    static const HRESULT failures[] = {D3DERR_DEVICELOST, E_OUTOFMEMORY, D3DERR_NOTAVAILABLE};
    struct Request request = {16, 16, 16, 1, 0, ANY};
    BOOL result;
    for (UINT i = 0; i < COUNT(types); ++i) {
        // Every step passes its error on, ends the call and leaks nothing.
        for (enum Step s = GetCaps; s <= Create; ++s) {
            reset(CUBE_CAPS | VOLUME_CAPS);
            fake.failing = s;
            fake.failure = failures[(i + s) % COUNT(failures)];
            CHECK(create(types[i], &request, D3DPOOL_MANAGED, &result) == fake.failure && result);
            for (enum Step t = GetCaps; t <= Create; ++t) CHECK(fake.calls[t] == (t <= s));
            CHECK(!fake.misused && fake.parentRefs == 0);
        }
        // Invalid arguments never reach the device.
        reset(CUBE_CAPS | VOLUME_CAPS);
        for (UINT j = 0; j < COUNT(badUsages); ++j) {
            request.usage = badUsages[j];
            CHECK(create(types[i], &request, D3DPOOL_MANAGED, &result) == D3DERR_INVALIDCALL && result);
        }
        request.usage = 0;
        CHECK(create(types[i], &request, (D3DPOOL)4, &result) == D3DERR_INVALIDCALL && result);
        CHECK(create(types[i], &request, (D3DPOOL)0x7fffffff, &result) == D3DERR_INVALIDCALL && result);
        CHECK(!fake.calls[GetCaps]);
    }

    // Each kind needs its own cap.
    reset(VOLUME_CAPS | D3DPTEXTURECAPS_MIPCUBEMAP);
    CHECK(create(CUBE, &request, D3DPOOL_MANAGED, &result) == D3DERR_NOTAVAILABLE && result);
    CHECK(fake.calls[GetCaps] == 1 && !fake.calls[GetFactory] && !fake.calls[Create]);
    reset(CUBE_CAPS | D3DPTEXTURECAPS_MIPVOLUMEMAP);
    CHECK(create(VOLUME, &request, D3DPOOL_MANAGED, &result) == D3DERR_NOTAVAILABLE && result);
    CHECK(fake.calls[GetCaps] == 1 && !fake.calls[GetFactory] && !fake.calls[Create]);

    IDirect3DTexture9 *noTexture = &flat;
    IDirect3DCubeTexture9 *noCube = &cube;
    IDirect3DVolumeTexture9 *noVolume = &volume;
    reset(CUBE_CAPS | VOLUME_CAPS);
    CHECK(D3DXCreateTexture(NULL, 1, 1, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &noTexture) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateCubeTexture(NULL, 1, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &noCube) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateVolumeTexture(NULL, 1, 1, 1, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &noVolume) ==
          D3DERR_INVALIDCALL);
    CHECK(!noTexture && !noCube && !noVolume);
    CHECK(D3DXCreateTexture(&device, 1, 1, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, NULL) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateCubeTexture(&device, 1, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, NULL) == D3DERR_INVALIDCALL);
    CHECK(D3DXCreateVolumeTexture(&device, 1, 1, 1, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, NULL) ==
          D3DERR_INVALIDCALL);
    CHECK(!fake.calls[GetCaps]);
    return 0;
}

// --- texture contents ---------------------------------------------------------------------

// The fake texture is 5x3 with all of its levels: 5x3, 2x1 and 1x1.
enum { FillLevels = 3, FillTexels = 5 * 3 + 2 * 1 + 1, Padding = 12, LevelBytes = 512, Fresh = 0xa5 };
static const struct { UINT width, height; } sizes[FillLevels] = {{5, 3}, {2, 1}, {1, 1}};

static struct {
    D3DFORMAT format;
    UINT unit;        // bytes per texel
    UINT failingLevel;
    BOOL locked[FillLevels];
    BYTE bytes[FillLevels][LevelBytes];
} image;

static HRESULT levelStep(enum Step which, UINT level)
{
    const HRESULT hr = step(which);
    return level == image.failingLevel ? hr : D3D_OK;
}

static DWORD WINAPI fakeLevels(IDirect3DTexture9 *) { return FillLevels; }

static HRESULT WINAPI fakeDesc(IDirect3DTexture9 *, UINT level, D3DSURFACE_DESC *out)
{
    out->Format = image.format;
    out->Width = sizes[level].width;
    out->Height = sizes[level].height;
    return levelStep(GetDesc, level);
}

static HRESULT WINAPI fakeLock(IDirect3DTexture9 *, UINT level, D3DLOCKED_RECT *out, const RECT *rect, DWORD flags)
{
    const HRESULT hr = levelStep(Lock, level);
    if (FAILED(hr)) return hr;
    if (rect || flags || image.locked[level]) fake.misused = TRUE;
    image.locked[level] = TRUE;
    out->Pitch = (INT)(sizes[level].width * image.unit + Padding);
    out->pBits = image.bytes[level];
    return hr;
}

static HRESULT WINAPI fakeUnlock(IDirect3DTexture9 *, UINT level)
{
    if (!image.locked[level]) fake.misused = TRUE;
    image.locked[level] = FALSE;
    return levelStep(Unlock, level);
}

static const IDirect3DTexture9Vtbl flatMethods = {
    .GetLevelCount = fakeLevels, .GetLevelDesc = fakeDesc, .LockRect = fakeLock, .UnlockRect = fakeUnlock
};

static struct Paint {
    const union Single *color; // of every texel, or null for one that depends on the call
    UINT calls;
    D3DXVECTOR2 centers[FillTexels], texels[FillTexels];
} paint;

static void WINAPI painter(D3DXVECTOR4 *out, const D3DXVECTOR2 *center, const D3DXVECTOR2 *texel, void *data)
{
    struct Paint *const p = data;
    if (p != &paint || p->calls >= FillTexels) {
        fake.misused = TRUE;
        return;
    }
    const UINT call = p->calls++;
    p->centers[call] = *center;
    p->texels[call] = *texel;
    out->x = p->color ? p->color[0].value : (FLOAT)call / 255.f;
    out->y = p->color ? p->color[1].value : (FLOAT)(call + 50) / 255.f;
    out->z = p->color ? p->color[2].value : (FLOAT)(call + 100) / 255.f;
    out->w = p->color ? p->color[3].value : (FLOAT)(call + 150) / 255.f;
}

static void prepare(DWORD format, UINT unit, const union Single *color)
{
    reset(0);
    image.format = (D3DFORMAT)format;
    image.unit = unit;
    image.failingLevel = 0;
    for (UINT level = 0; level < FillLevels; ++level) {
        image.locked[level] = FALSE;
        for (UINT i = 0; i < LevelBytes; ++i) image.bytes[level][i] = Fresh;
    }
    paint.color = color;
    paint.calls = 0;
}

static int testFill(void)
{
    static const struct { FLOAT x, y, width, height; } expected[FillTexels] = {
        {.1f, 1.f / 6, .2f, 1.f / 3}, {.3f, 1.f / 6, .2f, 1.f / 3}, {.5f, 1.f / 6, .2f, 1.f / 3},
        {.7f, 1.f / 6, .2f, 1.f / 3}, {.9f, 1.f / 6, .2f, 1.f / 3},
        {.1f, .5f, .2f, 1.f / 3}, {.3f, .5f, .2f, 1.f / 3}, {.5f, .5f, .2f, 1.f / 3},
        {.7f, .5f, .2f, 1.f / 3}, {.9f, .5f, .2f, 1.f / 3},
        {.1f, 5.f / 6, .2f, 1.f / 3}, {.3f, 5.f / 6, .2f, 1.f / 3}, {.5f, 5.f / 6, .2f, 1.f / 3},
        {.7f, 5.f / 6, .2f, 1.f / 3}, {.9f, 5.f / 6, .2f, 1.f / 3},
        {.25f, .5f, .5f, 1.f}, {.75f, .5f, .5f, 1.f},
        {.5f, .5f, 1.f, 1.f}
    };
    prepare(D3DFMT_A8R8G8B8, 4, NULL);
    CHECK(D3DXFillTexture(&flat, painter, &paint) == D3D_OK);
    CHECK(!fake.misused && paint.calls == FillTexels);
    CHECK(fake.calls[GetDesc] == FillLevels && fake.calls[Lock] == FillLevels && fake.calls[Unlock] == FillLevels);
    for (UINT i = 0; i < FillTexels; ++i) {
        CHECK(paint.centers[i].x == expected[i].x && paint.centers[i].y == expected[i].y);
        CHECK(paint.texels[i].x == expected[i].width && paint.texels[i].y == expected[i].height);
    }
    // Blue, green, red and alpha bytes in the order of the calls. Everything else is as it was.
    UINT call = 0;
    for (UINT level = 0; level < FillLevels; ++level) {
        const UINT row = sizes[level].width * 4, pitch = row + Padding;
        for (UINT i = 0; i < LevelBytes; ++i) {
            BYTE value = Fresh;
            if (i / pitch < sizes[level].height && i % pitch < row) {
                static const BYTE first[] = {100, 50, 0, 150};
                value = (BYTE)(first[i % pitch % 4] + call);
                if (i % pitch % 4 == 3) ++call;
            }
            CHECK(image.bytes[level][i] == value);
        }
    }
    return 0;
}

static int testFormats(void)
{
    // Red, green, blue, alpha
    static const union Single colors[][4] = {
        {{0x3f800000}, {0x3f000000}, {0x00000000}, {0x3e800000}}, // 1, 0.5, 0, 0.25
        {{0xbf800000}, {0x40000000}, {0x7fc00000}, {0x3f000000}}, // -1, 2, NaN, 0.5
        {{0x7f800000}, {0xff800000}, {0x3effffff}, {0x3f800000}}  // infinity, -infinity, almost 0.5, 1
    };
    static const struct { DWORD format; UINT unit, color; DWORD texel[4]; } cases[] = {
        {D3DFMT_A8R8G8B8, 4, 0, {0x40ff8000}}, {D3DFMT_X8R8G8B8, 4, 0, {0x00ff8000}},
        {D3DFMT_A8B8G8R8, 4, 0, {0x400080ff}}, {D3DFMT_X8B8G8R8, 4, 0, {0x000080ff}},
        {D3DFMT_R5G6B5, 2, 0, {0xfc00}}, {D3DFMT_X1R5G5B5, 2, 0, {0x7e00}}, {D3DFMT_A1R5G5B5, 2, 0, {0x7e00}},
        {D3DFMT_A4R4G4B4, 2, 0, {0x4f80}}, {D3DFMT_X4R4G4B4, 2, 0, {0x0f80}},
        {D3DFMT_R16F, 2, 0, {0x3c00}}, {D3DFMT_G16R16F, 4, 0, {0x38003c00}},
        {D3DFMT_A16B16G16R16F, 8, 0, {0x38003c00, 0x34000000}},
        {D3DFMT_R32F, 4, 0, {0x3f800000}}, {D3DFMT_G32R32F, 8, 0, {0x3f800000, 0x3f000000}},
        {D3DFMT_A32B32G32R32F, 16, 0, {0x3f800000, 0x3f000000, 0, 0x3e800000}},
        {D3DFMT_A8R8G8B8, 4, 1, {0x8000ff00}}, {D3DFMT_A1R5G5B5, 2, 1, {0x83e0}}, {D3DFMT_R5G6B5, 2, 1, {0x07e0}},
        {D3DFMT_A16B16G16R16F, 8, 1, {0x4000bc00, 0x38007fff}},
        {D3DFMT_A32B32G32R32F, 16, 1, {0xbf800000, 0x40000000, 0x7fc00000, 0x3f000000}},
        {D3DFMT_A8R8G8B8, 4, 2, {0xffff007f}}, {D3DFMT_A8B8G8R8, 4, 2, {0xff7f00ff}},
        {D3DFMT_A4R4G4B4, 2, 2, {0xff07}}
    };
    static const DWORD unsupported[] = {
        D3DFMT_UNKNOWN, D3DFMT_R8G8B8, D3DFMT_L8, D3DFMT_V8U8, D3DFMT_D16, D3DFMT_DXT1, D3DFMT_DXT5
    };
    for (UINT i = 0; i < COUNT(cases); ++i) {
        const UINT unit = cases[i].unit;
        prepare(cases[i].format, unit, colors[cases[i].color]);
        CHECK(D3DXFillTexture(&flat, painter, &paint) == D3D_OK && !fake.misused && paint.calls == FillTexels);
        // The last level is a single texel. The first one ends with another.
        const UINT last = 2 * (5 * unit + Padding) + 4 * unit;
        for (UINT j = 0; j < unit; ++j) {
            const BYTE value = (BYTE)(cases[i].texel[j / 4] >> j % 4 * 8);
            CHECK(image.bytes[2][j] == value && image.bytes[0][last + j] == value);
        }
        CHECK(image.bytes[2][unit] == Fresh && image.bytes[0][last + unit] == Fresh);
    }
    for (UINT i = 0; i < COUNT(unsupported); ++i) {
        prepare(unsupported[i], 4, NULL);
        CHECK(D3DXFillTexture(&flat, painter, &paint) == D3DERR_INVALIDCALL && !paint.calls && !fake.calls[Lock]);
    }
    return 0;
}

static int testFillFailures(void)
{
    // How many texels are filled, and levels locked and unlocked, if a method fails for level 1
    static const struct { enum Step failing; UINT texels, locks, unlocks; } cases[] = {
        {GetDesc, 15, 1, 1}, {Lock, 15, 2, 1}, {Unlock, 17, 2, 2}
    };
    for (UINT i = 0; i < COUNT(cases); ++i) {
        prepare(D3DFMT_A8R8G8B8, 4, NULL);
        fake.failing = cases[i].failing;
        fake.failure = D3DERR_DRIVERINTERNALERROR;
        image.failingLevel = 1;
        CHECK(D3DXFillTexture(&flat, painter, &paint) == D3DERR_DRIVERINTERNALERROR);
        CHECK(!fake.misused && paint.calls == cases[i].texels);
        CHECK(fake.calls[Lock] == cases[i].locks && fake.calls[Unlock] == cases[i].unlocks);
        for (UINT level = 0; level < FillLevels; ++level) CHECK(!image.locked[level]);
    }
    prepare(D3DFMT_A8R8G8B8, 4, NULL);
    CHECK(D3DXFillTexture(NULL, painter, &paint) == D3DERR_INVALIDCALL);
    CHECK(D3DXFillTexture(&flat, NULL, &paint) == D3DERR_INVALIDCALL);
    CHECK(!paint.calls && !fake.calls[GetDesc]);
    return 0;
}

// --- surfaces without memory ----------------------------------------------------------------
// surfaces.c tests the rest.

static int surfaceLine(int line) { return line ? SurfaceLines + line : 0; }

static HRESULT WINAPI smallDesc(IDirect3DSurface9 *, D3DSURFACE_DESC *out)
{
    out->Format = D3DFMT_A8R8G8B8;
    out->Width = out->Height = 4;
    return D3D_OK;
}

// Loading a surface from itself needs memory for the source. Without any, it is not even locked.
static int testSurfaceExhaustion(void)
{
    static const IDirect3DSurface9Vtbl methods = {.GetDesc = smallDesc};
    static const RECT from = {0, 0, 3, 2}, to = {1, 1, 4, 3};
    IDirect3DSurface9 surface = {.lpVtbl = &methods};
    const UINT requests = heapRequests;
    heapFailAfter = 1;
    const HRESULT hr = D3DXLoadSurfaceFromSurface(&surface, NULL, &to, &surface, NULL, &from, D3DX_FILTER_NONE, 0);
    heapFailAfter = 0;
    CHECK(hr == E_OUTOFMEMORY && heapRequests == requests + 1 && heapRequest == 3 * 2 * 4);
    CHECK(heapLive == 0 && !heapMisused);
    return 0;
}

// --- constant tables without memory -----------------------------------------------------------
// constants.c tests the rest.

// A table is a single allocation.
static int testConstantExhaustion(void)
{
    static const DWORD code[] = {
        VS(2, 0),
        0x0012fffe, 0x42415443,             // a comment of 18 tokens, "CTAB". Offsets count from here:
        28, 0, VS(2, 0), 1, 28, 0, 0,       //  0: the header, with one constant at 28
        64, D3DXRS_FLOAT4, 1, 48, 0,        // 28: its name is at 64, its type at 48, and it has c0
        D3DXPC_SCALAR | D3DXPT_FLOAT << 16, // 48: a float
        1 | 1 << 16, 1, 0,                  //     1x1, one element, no members
        'x',                                // 64: "x"
        END
    };
    ID3DXConstantTable *table = NULL;
    D3DXCONSTANTTABLE_DESC desc;
    UINT requests = heapRequests;
    CHECK(D3DXGetShaderConstantTable(code, &table) == D3D_OK && table);
    CHECK(heapRequests == requests + 1 && heapLive == 1);
    CHECK(CALL(table, GetDesc, &desc) == D3D_OK && desc.Constants == 1);
    CHECK(CALL(table, Release) == 0 && heapLive == 0);

    table = (void *)&heapLive;
    requests = heapRequests;
    heapFailAfter = 1;
    const HRESULT hr = D3DXGetShaderConstantTable(code, &table);
    heapFailAfter = 0;
    CHECK(hr == E_OUTOFMEMORY && !table && heapRequests == requests + 1);
    CHECK(heapLive == 0 && !heapMisused);
    return 0;
}

// --- constant tables and files ----------------------------------------------------------------
// constants.c and save.c test them.

static int constantLine(int line) { return line ? ConstantLines + line : 0; }
static int saveLine(int line) { return line ? SaveLines + line : 0; }

int WINAPI TestMain(const void *callbacks)
{
    (void)callbacks;
    device.lpVtbl = &deviceMethods;
    parent.lpVtbl = &parentMethods;
    flat.lpVtbl = &flatMethods;
    RUN(testShaders());
    RUN(testMalformed());
    RUN(testBounds());
    RUN(testHalves());
    RUN(testShapes());
    RUN(testCreationFailures());
    RUN(testFill());
    RUN(testFormats());
    RUN(testFillFailures());
    CHECK(!heapRequests); // Nothing up to here uses the heap.
    RUN(testBufferContents());
    RUN(testBufferReferences());
    RUN(testBufferFailures());
    RUN(disassemblyLine(testDisassembly()));
    CHECK(heapLive == 0 && !heapMisused);
    RUN(testDisassemblyExhaustion());
    RUN(surfaceLine(testSurfaces()));
    CHECK(heapLive == 0 && !heapMisused);
    RUN(testSurfaceExhaustion());
    RUN(constantLine(testConstants()));
    CHECK(heapLive == 0 && !heapMisused);
    RUN(testConstantExhaustion());
    RUN(saveLine(testSave()));
    CHECK(heapLive == 0 && !heapMisused);
    return 0;
}
