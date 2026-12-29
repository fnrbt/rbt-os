// Compare this project's d3dx9_34 with Wine's builtin one, on valid synthetic input only. wine.sh
// builds and runs this. Wine's DLL is a static import; ours is rbt_d3dx9_34.dll beside this program.
//
// Exits with 0 if they agree except for the known differences below, 1 if anything else is wrong, or
// 2 if either is not the DLL it should be or there is no device to test with.
//
// Known dialect, reported but no failure: D3DXDisassembleShader of Wine 9 spells out .xyzw and usage index
// 0, and drops the masks of pixel shader input declarations. `listings` has the full text of both.
//
// Known bug, reported but no failure: D3DXFillTexture of Wine 9 corrupts float formats. expectFloats
// computes both the right texels, which ours must equal, and exactly what that bug makes of them.
//
// Known differences of D3DXFilterTexture, reported but no failure: with D3DX_FILTER_POINT, Wine 9 takes the
// first of the texels that a new one covers, and ours the one at its center. For D3DX_FILTER_BOX Wine 9
// falls back to POINT. `filterings` has the exact texels of both.
//
// With -DTEXTURES=1 it also compares textures and surfaces, on a real device of Wine's builtin d3d9.
// Otherwise that code is still compiled, but optimized out together with its imports.
//
// Not compared: how a channel is rounded to fewer bits or expanded to more. The colors in `swatches` are
// those for which truncating, rounding and repeating bits all give the same.
//
// Known difference, not compared: Wine reports `dcl_2d s0` of a ps_2_0 shader as an input. A sampler
// is none, and consumer.c checks that we leave it out.
//
// Not called with Wine: D3DXDisassembleShader without an output, which its public contract does not cover.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>
#include <stdio.h>
#include <string.h>

#ifndef TEXTURES
#define TEXTURES 0
#endif

#define COUNT(array) (sizeof(array) / sizeof *(array))

typedef __typeof__(&D3DXGetShaderInputSemantics) InputSemantics;
typedef __typeof__(&D3DXFloat32To16Array) ToHalves;
typedef __typeof__(&D3DXCreateBuffer) CreateBuffer;
typedef __typeof__(&D3DXDisassembleShader) DisassembleShader;

// In constants-wine.c. Returns the number of unexpected differences. The known behavior of Wine 9 for
// SetValue of structs is checked independently there.
UINT compareConstantTables(HMODULE wine, HMODULE ours);

// The import table's entries. The plain names may be thunks in this program.
extern InputSemantics __imp_D3DXGetShaderInputSemantics;
extern ToHalves __imp_D3DXFloat32To16Array;
extern __typeof__(&Direct3DCreate9) __imp_Direct3DCreate9;

enum { Wine, Ours, Providers };
static const char *const names[Providers] = {"wine", "ours"};
static HMODULE modules[Providers]; // set and checked by findProviders
static InputSemantics inputSemantics[Providers];
static ToHalves toHalves[Providers];
static CreateBuffer createBuffer[Providers];
static DisassembleShader disassembleShader[Providers];
static struct TextureApi {
    __typeof__(&D3DXCreateTexture) create;
    __typeof__(&D3DXCreateCubeTexture) createCube;
    __typeof__(&D3DXCreateVolumeTexture) createVolume;
    __typeof__(&D3DXFillTexture) fill;
    __typeof__(&D3DXFilterTexture) filter;
    __typeof__(&D3DXLoadSurfaceFromMemory) loadMemory;
    __typeof__(&D3DXLoadSurfaceFromSurface) loadSurface;
} textureApi[Providers];

// --- provenance ---------------------------------------------------------------------

static int refuse(const char *reason)
{
    printf("provenance: %s (error %lu)\n", reason, GetLastError());
    return 2;
}

// Wine marks its own DLLs after the DOS header.
static BOOL isBuiltin(HMODULE module)
{
    static const char mark[] = "Wine builtin DLL";
    return !memcmp((const char *)module + sizeof(IMAGE_DOS_HEADER), mark, sizeof mark);
}

// The export `name` of `module`, or null if it is missing or some other module's code
static void *exported(HMODULE module, const char *name)
{
    HMODULE owner = NULL;
    void *const address = (void *)GetProcAddress(module, name);
    const DWORD flags = GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT;
    if (!address || !GetModuleHandleExA(flags, address, &owner) || owner != module) return NULL;
    return address;
}

static BOOL findTextureApi(HMODULE module, struct TextureApi *api)
{
    api->create = (__typeof__(api->create))exported(module, "D3DXCreateTexture");
    api->createCube = (__typeof__(api->createCube))exported(module, "D3DXCreateCubeTexture");
    api->createVolume = (__typeof__(api->createVolume))exported(module, "D3DXCreateVolumeTexture");
    api->fill = (__typeof__(api->fill))exported(module, "D3DXFillTexture");
    api->filter = (__typeof__(api->filter))exported(module, "D3DXFilterTexture");
    api->loadMemory = (__typeof__(api->loadMemory))exported(module, "D3DXLoadSurfaceFromMemory");
    api->loadSurface = (__typeof__(api->loadSurface))exported(module, "D3DXLoadSurfaceFromSurface");
    return api->create && api->createCube && api->createVolume && api->fill && api->filter && api->loadMemory &&
           api->loadSurface;
}

static int findProviders(void)
{
    static const char file[] = "rbt_d3dx9_34.dll";
    char path[MAX_PATH + sizeof file];

    modules[Wine] = GetModuleHandleA("d3dx9_34.dll");
    if (!modules[Wine]) return refuse("d3dx9_34.dll is not loaded");
    if (!isBuiltin(modules[Wine])) return refuse("d3dx9_34.dll is not Wine's builtin");

    // Name the directory, so that nothing is searched for.
    const DWORD length = GetModuleFileNameA(NULL, path, MAX_PATH);
    char *const slash = length && length < MAX_PATH ? strrchr(path, '\\') : NULL;
    if (!slash) return refuse("no path of this program");
    strcpy(slash + 1, file);
    modules[Ours] = LoadLibraryA(path);
    if (!modules[Ours]) return refuse("cannot load rbt_d3dx9_34.dll");
    if (modules[Ours] == modules[Wine]) return refuse("both providers are one module");
    if (isBuiltin(modules[Ours])) return refuse("rbt_d3dx9_34.dll is a Wine builtin");

    for (int i = 0; i < Providers; ++i) {
        inputSemantics[i] = (InputSemantics)exported(modules[i], "D3DXGetShaderInputSemantics");
        toHalves[i] = (ToHalves)exported(modules[i], "D3DXFloat32To16Array");
        createBuffer[i] = (CreateBuffer)exported(modules[i], "D3DXCreateBuffer");
        disassembleShader[i] = (DisassembleShader)exported(modules[i], "D3DXDisassembleShader");
        if (!inputSemantics[i] || !toHalves[i] || !createBuffer[i] || !disassembleShader[i]) {
            printf("%s: ", names[i]);
            return refuse("an export is missing or forwarded");
        }
        if (TEXTURES && !findTextureApi(modules[i], &textureApi[i])) {
            printf("%s: ", names[i]);
            return refuse("a texture export is missing or forwarded");
        }
        if (!GetModuleFileNameA(modules[i], path, MAX_PATH)) return refuse("a module has no path");
        printf("%s: %s at %p\n", names[i], path, (void *)modules[i]);
    }
    if (inputSemantics[Wine] != __imp_D3DXGetShaderInputSemantics || toHalves[Wine] != __imp_D3DXFloat32To16Array)
        return refuse("the static imports are not d3dx9_34.dll's exports");
    return 0;
}

// --- shader inputs ------------------------------------------------------------------

#define VS(major, minor) (0xfffe0000u | (major) << 8 | (minor))
#define PS(major, minor) (0xffff0000u | (major) << 8 | (minor))
#define END 0x0000ffffu
#define DCL 0x0200001fu
#define MOV 0x02000001u
#define DEF 0x05000051u
#define USAGE(usage, index) (0x80000000u | (index) << 16 | (usage))
#define NO_USAGE 0x80000000u
#define V(n) (0x900f0000u | (n))
#define T(n) (0xb00f0000u | (n))
#define O(n) (0xe00f0000u | (n))
#define SAMPLER(n) (0xa00f0800u | (n))
#define TEXTURE_2D 0x90000000u
#define TEXTURE_VOLUME 0xa0000000u
#define VPOS 0x90031000u  // .xy
#define VFACE 0x90081001u // .w
#define FROM_V(n) (0x90e40000u | (n))
#define FROM_C(n) (0xa0e40000u | (n))
#define OC0 0x800f0800u
#define OPOS 0xc00f0000u
// A comment that looks like the end and a declaration
#define FAKE_COMMENT 0x0004fffeu, END, DCL, USAGE(D3DDECLUSAGE_FOG, 0), V(5)

static const DWORD vertex3[] = {
    VS(3, 0), FAKE_COMMENT,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 2), V(2), // neither in the order of registers nor of usages
    DCL, TEXTURE_2D, SAMPLER(0),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), V(0),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), O(0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), O(1),
    FAKE_COMMENT,
    DCL, USAGE(D3DDECLUSAGE_BLENDWEIGHT, 15), V(15),
    MOV, O(0), FROM_V(0), MOV, O(1), FROM_V(2), END
};
static const DWORD pixel3[] = {
    PS(3, 0), FAKE_COMMENT,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), V(4),
    DCL, NO_USAGE, VPOS,
    DCL, USAGE(D3DDECLUSAGE_COLOR, 1), V(0),
    DCL, NO_USAGE, VFACE,
    DCL, TEXTURE_VOLUME, SAMPLER(15),
    DCL, USAGE(D3DDECLUSAGE_NORMAL, 0), V(9),
    MOV, OC0, FROM_V(0), END
};
static const DWORD pixel3NoInput[] = {
    PS(3, 0), DEF, 0xa00f0000, 0x3f800000, 0, 0, 0x3f800000,
    DCL, NO_USAGE, VPOS, DCL, TEXTURE_2D, SAMPLER(0), MOV, OC0, FROM_C(0), END
};
static const DWORD vertex2[] = {
    VS(2, 0), FAKE_COMMENT,
    DCL, USAGE(D3DDECLUSAGE_NORMAL, 0), V(1),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), V(0),
    DCL, USAGE(D3DDECLUSAGE_COLOR, 1), V(3),
    MOV, OPOS, FROM_V(0), END
};
static const DWORD vertex2NoInput[] = {VS(2, 0), MOV, OPOS, FROM_C(0), END};
// No samplers, see above
static const DWORD pixel2[] = {
    PS(2, 0), FAKE_COMMENT,
    DCL, NO_USAGE, 0xb0030000, // t0.xy
    DCL, NO_USAGE, V(0),
    DCL, NO_USAGE, T(7),
    DCL, NO_USAGE, V(1),
    MOV, OC0, FROM_V(0), END
};
static const DWORD pixel2x[] = {PS(2, 1), DCL, NO_USAGE, V(1), DCL, NO_USAGE, T(3), MOV, OC0, FROM_V(1), END};

// The count keeps two equally wrong answers from passing.
static const struct { const char *name; const DWORD *code; UINT inputs; } shaders[] = {
    {"vs_3_0", vertex3, 3}, {"ps_3_0", pixel3, 3}, {"ps_3_0 without inputs", pixel3NoInput, 0},
    {"vs_2_0", vertex2, 3}, {"vs_2_0 without inputs", vertex2NoInput, 0},
    {"ps_2_0", pixel2, 4}, {"ps_2_x", pixel2x, 2}
};

enum { Untouched = 0x5a };

struct Answer {
    HRESULT result;
    UINT count;
    D3DXSEMANTIC semantics[MAXD3DDECLLENGTH + 1];
};

static void printAnswer(const char *name, const struct Answer *answer)
{
    UINT untouched;
    memset(&untouched, Untouched, sizeof untouched);
    printf("  %s: result %08lx, count ", name, (unsigned long)answer->result);
    if (answer->count == untouched) printf("not written");
    else printf("%u", answer->count);
    printf(", usage.index");
    for (UINT i = 0; i < COUNT(answer->semantics); ++i)
        if (answer->semantics[i].Usage != untouched || answer->semantics[i].UsageIndex != untouched)
            printf(" %u.%u", answer->semantics[i].Usage, answer->semantics[i].UsageIndex);
    printf("\n");
}

static UINT compareShaders(void)
{
    UINT calls = 0, different = 0;
    for (UINT i = 0; i < COUNT(shaders); ++i) {
        // Both outputs are optional: bit 0 asks for the semantics and bit 1 for the count.
        for (UINT outputs = 0; outputs < 4; ++outputs) {
            static struct Answer answers[Providers];
            // Elements that are not written compare equal.
            memset(answers, Untouched, sizeof answers);
            for (int j = 0; j < Providers; ++j)
                answers[j].result = inputSemantics[j](shaders[i].code, outputs & 1 ? answers[j].semantics : NULL,
                                                      outputs & 2 ? &answers[j].count : NULL);
            ++calls;
            if (answers[Wine].result == D3D_OK && (!(outputs & 2) || answers[Wine].count == shaders[i].inputs) &&
                !memcmp(&answers[Wine], &answers[Ours], sizeof *answers))
                continue;
            ++different;
            printf("%s, semantics %s, count %s: expected %u inputs\n", shaders[i].name,
                   outputs & 1 ? "given" : "null", outputs & 2 ? "given" : "null", shaders[i].inputs);
            for (int j = 0; j < Providers; ++j) printAnswer(names[j], &answers[j]);
        }
    }
    printf("shader inputs: %u shaders, %u calls, %u different\n", (UINT)COUNT(shaders), calls, different);
    return different;
}

// --- halves ---------------------------------------------------------------------------

union Single { UINT bits; FLOAT value; };
union Half { WORD bits; D3DXFLOAT16 value; };

enum { Batch = 4096, MaxReports = 20 };
static union Single batch[Batch];
static UINT batched, compared, differentHalves;

static void reportHalf(const char *what, UINT single, UINT wine, UINT ours)
{
    if (differentHalves++ < MaxReports) printf("%s %08x: wine %04x, ours %04x\n", what, single, wine, ours);
}

static void flush(void)
{
    // An element on either side must stay as it is.
    static union Half out[Providers][Batch + 2];
    memset(out, Untouched, sizeof out);
    for (int i = 0; i < Providers; ++i)
        if (toHalves[i](&out[i][1].value, &batch[0].value, batched) != &out[i][1].value) {
            printf("%s: wrong return value for %u floats\n", names[i], batched);
            ++differentHalves;
        }
    for (UINT i = 0; i < batched; ++i)
        if (out[Wine][1 + i].bits != out[Ours][1 + i].bits)
            reportHalf("float", batch[i].bits, out[Wine][1 + i].bits, out[Ours][1 + i].bits);
    for (UINT i = batched + 1; i < Batch + 2; ++i)
        if (out[Wine][i].bits != out[Ours][i].bits)
            reportHalf("past the end, element", i - 1, out[Wine][i].bits, out[Ours][i].bits);
    if (out[Wine][0].bits != out[Ours][0].bits)
        reportHalf("before the start, element", 0, out[Wine][0].bits, out[Ours][0].bits);
    compared += batched;
    batched = 0;
}

static void compare(UINT bits)
{
    batch[batched++].bits = bits;
    if (batched == Batch) flush();
}

static void compareBothSigns(UINT bits)
{
    compare(bits & 0x7fffffff);
    compare(bits | 0x80000000);
}

static UINT compareHalves(void)
{
    static const UINT examples[] = {
        0x00000000, 0x00000001, 0x007fffff, 0x00800000,             // zero and tiny
        0x3f800000, 0x40490fdb, 0x42f6e979, 0x3dcccccd,             // 1, pi, 123.456, 0.1
        0x477fe000, 0x477ff000, 0x47800000, 0x479c4000, 0x47ffe000, // up to exponent 31: 80000, 131008
        0x47ffefff, 0x47fff000, 0x47ffffff, 0x48000000, 0x7f7fffff, // overflow
        0x7f800000, 0x7f800001, 0x7fbfffff, 0x7fc00000, 0x7fffffff, // infinity and NaN
        0x32ffffff, 0x33000000, 0x33000001, 0x330007ff, 0x33000800, 0x33bfffff, 0x33c00000,
        0x34200000, 0x342001ff, 0x34200200, 0x387fa001, 0x387fa002, 0x387fdfff, 0x387fe000,
        0x387fffff, 0x38800000
    };
    static const UINT lows[] = {0, 1, 0x7ff, 0x800, 0xfff, 0x1000, 0x1001, 0x2fff, 0x3000, 0x3001, 0xf000, 0xffff};

    flush(); // no elements at all
    for (UINT i = 0; i < COUNT(examples); ++i) compareBothSigns(examples[i]);
    flush(); // a batch that is not full

    // Every sign, exponent and upper part of the fraction
    for (UINT high = 0; high < 0x10000; ++high)
        for (UINT i = 0; i < COUNT(lows); ++i) compare(high << 16 | lows[i]);

    // Around the tie above every half. For normals its bits follow from those of the half.
    for (UINT half = 0x400; half < 0x8000; ++half) {
        const UINT tie = 0x38000000 + (half << 13) + 0x1000;
        for (UINT bits = tie - 1; bits <= tie + 1; ++bits) compareBothSigns(bits);
    }
    // For subnormals it extends over the bits that are discarded.
    for (UINT half = 0; half < 0x400; ++half) {
        const union Single tie = {.value = ((FLOAT)half + 0.5f) * 0x1p-24f};
        const UINT discarded = 1u << (113 - (tie.bits >> 23));
        compareBothSigns(tie.bits - 1);
        compareBothSigns(tie.bits);
        compareBothSigns(tie.bits + 1);
        compareBothSigns(tie.bits + discarded - 1);
        compareBothSigns(tie.bits + discarded);
    }
    // From below the smallest subnormal to above the smallest normal
    for (UINT bits = 0x32000000; bits < 0x39000000; bits += 251) compareBothSigns(bits);

    // xorshift32 from a fixed seed
    UINT random = 0x9e3779b9;
    for (UINT i = 0; i < 1u << 20; ++i) {
        random ^= random << 13;
        random ^= random >> 17;
        random ^= random << 5;
        compare(random);
    }
    flush();
    if (differentHalves > MaxReports) printf("%u more are not shown\n", differentHalves - MaxReports);
    printf("halves: %u floats, %u different\n", compared, differentHalves);
    return differentHalves;
}

// --- buffers ----------------------------------------------------------------------------

// Local, so that no GUID library is needed
static const GUID unknownId = {0x00000000, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
static const GUID bufferId = {0x8ba5fb08, 0x5195, 0x40e2, {0xac, 0x58, 0x0d, 0x98, 0x9c, 0x3a, 0x01, 0x02}};
static const GUID unsupportedId = {0x5d0f3c11, 0x27a4, 0x4b6e, {0x91, 0x3a, 0x68, 0xe2, 0x0b, 0x7c, 0xd4, 0x5f}};

// What is observed of a buffer, in this order
enum Observation {
    CreateResult, BufferSize, NonzeroBytes, UnknownResult, UnknownSame, BufferResult, BufferSame,
    UnsupportedResult, UnsupportedNull, AliasDataSame, AliasSize, AfterAddRef, AfterRelease1, AfterRelease2,
    AfterRelease3, WrongBytes, FinalRelease, Observations
};
static const char *const observationNames[Observations] = {
    "D3DXCreateBuffer", "size", "bytes that are not zero at first", "QueryInterface(IUnknown)",
    "IUnknown is the same object", "QueryInterface(ID3DXBuffer)", "ID3DXBuffer is the same object",
    "QueryInterface(unsupported)", "unsupported interface is null", "alias has the same data", "size of the alias",
    "references after AddRef", "references after release 1", "references after release 2",
    "references after release 3", "wrong bytes read back", "references after the final release"
};
enum { NotObserved = 0xdeadbee };

static BYTE pattern(DWORD i)
{
    return (BYTE)(i * 31 + (i >> 8) + 7);
}

// It stops at a failure that makes going on unsafe, and leaves the rest NotObserved, which is never
// expected. The buffer then leaks.
static void observeBuffer(CreateBuffer create, DWORD size, UINT seen[Observations])
{
    ID3DXBuffer *buffer = NULL;
    void *unknown = NULL, *same = NULL, *unsupported = NULL;
    for (UINT i = 0; i < Observations; ++i) seen[i] = NotObserved;

    seen[CreateResult] = (UINT)create(size, &buffer);
    if (seen[CreateResult] != D3D_OK || !buffer) return;
    seen[BufferSize] = buffer->lpVtbl->GetBufferSize(buffer);
    BYTE *const data = buffer->lpVtbl->GetBufferPointer(buffer);
    if (seen[BufferSize] != size || (size && !data)) return;
    seen[NonzeroBytes] = 0;
    for (DWORD i = 0; i < size; ++i) seen[NonzeroBytes] += data[i] != 0;

    seen[UnknownResult] = (UINT)buffer->lpVtbl->QueryInterface(buffer, &unknownId, &unknown);
    seen[UnknownSame] = unknown == buffer;
    seen[BufferResult] = (UINT)buffer->lpVtbl->QueryInterface(buffer, &bufferId, &same);
    seen[BufferSame] = same == buffer;
    seen[UnsupportedResult] = (UINT)buffer->lpVtbl->QueryInterface(buffer, &unsupportedId, &unsupported);
    seen[UnsupportedNull] = !unsupported;
    if (seen[UnknownResult] != D3D_OK || !seen[UnknownSame] || seen[BufferResult] != D3D_OK || !seen[BufferSame])
        return;

    ID3DXBuffer *const alias = same;
    BYTE *const aliasData = alias->lpVtbl->GetBufferPointer(alias);
    seen[AliasDataSame] = aliasData == data;
    seen[AliasSize] = alias->lpVtbl->GetBufferSize(alias);
    if (!seen[AliasDataSame]) return;
    // Write alternately through both, and below read every byte through the other one.
    for (DWORD i = 0; i < size; ++i) (i & 1 ? aliasData : data)[i] = pattern(i);

    // One reference each from the creation, both successful queries and this. Go on only while the
    // counts are right, so that nothing is released too often.
    seen[AfterAddRef] = alias->lpVtbl->AddRef(alias);
    if (seen[AfterAddRef] != 4) return;
    for (UINT i = 0; i < 3; ++i) {
        seen[AfterRelease1 + i] = alias->lpVtbl->Release(alias);
        if (seen[AfterRelease1 + i] != 3 - i) return;
    }
    // The last reference keeps the contents.
    seen[WrongBytes] = 0;
    for (DWORD i = 0; i < size; ++i) seen[WrongBytes] += (i & 1 ? data : aliasData)[i] != pattern(i);
    seen[FinalRelease] = buffer->lpVtbl->Release(buffer);
}

static UINT compareBuffers(void)
{
    static const DWORD sizes[] = {0, 1, 3, 17, 4097, 1048577};
    UINT buffers = 0, different = 0;
    // The second round is likely to get memory that the first one has written to.
    for (UINT round = 0; round < 2; ++round)
        for (UINT i = 0; i < COUNT(sizes); ++i) {
            const UINT expected[Observations] = {
                [CreateResult] = (UINT)D3D_OK, [BufferSize] = sizes[i], [NonzeroBytes] = 0,
                [UnknownResult] = (UINT)D3D_OK, [UnknownSame] = TRUE,
                [BufferResult] = (UINT)D3D_OK, [BufferSame] = TRUE,
                [UnsupportedResult] = (UINT)E_NOINTERFACE, [UnsupportedNull] = TRUE,
                [AliasDataSame] = TRUE, [AliasSize] = sizes[i],
                [AfterAddRef] = 4, [AfterRelease1] = 3, [AfterRelease2] = 2, [AfterRelease3] = 1,
                [WrongBytes] = 0, [FinalRelease] = 0
            };
            UINT seen[Providers][Observations];
            BOOL same = TRUE;
            for (int j = 0; j < Providers; ++j) observeBuffer(createBuffer[j], sizes[i], seen[j]);
            for (UINT j = 0; j < Observations; ++j) {
                if (seen[Wine][j] == expected[j] && seen[Ours][j] == expected[j]) continue;
                same = FALSE;
                printf("buffer of %lu bytes, round %u, %s: expected %#x, wine %#x, ours %#x (%#x: not observed)\n",
                       (unsigned long)sizes[i], round, observationNames[j], expected[j], seen[Wine][j],
                       seen[Ours][j], (UINT)NotObserved);
            }
            ++buffers;
            different += !same;
        }

    const HRESULT wine = createBuffer[Wine](16, NULL), ours = createBuffer[Ours](16, NULL);
    if (wine != D3DERR_INVALIDCALL || ours != D3DERR_INVALIDCALL) {
        ++different;
        printf("buffer with null output: expected %08lx, wine %08lx, ours %08lx\n",
               (unsigned long)D3DERR_INVALIDCALL, (unsigned long)wine, (unsigned long)ours);
    }
    printf("buffers: %u buffers and a null output, %u different\n", buffers, different);
    return different;
}

// --- disassembly ------------------------------------------------------------------------

#define ADD 0x03000002u
#define MUL 0x03000005u
#define R(n) (0x800f0000u | (n))
#define FROM_R(n) (0x80e40000u | (n))
#define FROM_T(n) (0xb0e40000u | (n))
#define MASKED(destination, mask) (((destination) & ~0x000f0000u) | (mask) << 16)
#define SWIZZLED(source, swizzle) (((source) & ~0x00ff0000u) | (swizzle) << 16)
enum { XY = 3, XZ = 5, YW = 10, XW = 9, XYZ = 7 }; // masks
enum { XXXX = 0x00, YYYY = 0x55, WZYX = 0x1b, YXWZ = 0xb1, YZXW = 0xc9, ZXYW = 0xd2 }; // swizzles

static const DWORD arithmeticVertex2[] = {
    VS(2, 0), FAKE_COMMENT,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 1), V(0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 2), V(3),
    MUL, R(0), SWIZZLED(FROM_V(0), WZYX), FROM_C(1),
    FAKE_COMMENT,
    ADD, MASKED(R(0), XZ), FROM_R(0), SWIZZLED(FROM_C(2), YXWZ),
    MOV, OPOS, FROM_R(0),
    MOV, MASKED(O(0), XY), SWIZZLED(FROM_V(3), XXXX), END
};
static const DWORD arithmeticPixel2[] = {
    PS(2, 0), FAKE_COMMENT,
    DCL, NO_USAGE, V(0),
    DCL, NO_USAGE, MASKED(T(1), XY),
    MUL, R(0), SWIZZLED(FROM_V(0), WZYX), FROM_C(3),
    ADD, MASKED(R(0), XYZ), FROM_R(0), SWIZZLED(FROM_C(4), XXXX),
    MOV, R(1), SWIZZLED(FROM_R(0), YZXW),
    ADD, MASKED(R(1), XY), FROM_R(1), FROM_T(1),
    MOV, OC0, FROM_R(1), END
};
static const DWORD arithmeticVertex3[] = {
    VS(3, 0), FAKE_COMMENT,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 1), V(0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 2), V(1),
    DCL, USAGE(D3DDECLUSAGE_POSITION, 0), O(0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), O(1),
    MUL, R(0), SWIZZLED(FROM_V(0), ZXYW), FROM_C(0),
    ADD, MASKED(R(0), YW), FROM_R(0), SWIZZLED(FROM_C(5), WZYX),
    MOV, O(0), FROM_R(0),
    MOV, O(1), SWIZZLED(FROM_V(1), YYYY), END
};
static const DWORD arithmeticPixel3[] = {
    PS(3, 0), FAKE_COMMENT,
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 3), V(0),
    DCL, USAGE(D3DDECLUSAGE_TEXCOORD, 4), MASKED(V(1), XY),
    MUL, R(0), SWIZZLED(FROM_V(0), YXWZ), FROM_C(1),
    FAKE_COMMENT,
    ADD, MASKED(R(0), XW), FROM_R(0), SWIZZLED(FROM_V(1), YYYY),
    MOV, OC0, SWIZZLED(FROM_R(0), WZYX), END
};

// The full texts, as normalize writes them. Ours must equal `expected`, and Wine's either that or
// `dialect`, which is what Wine 9.0 wrote. `unmasked` is the declaration whose mask `dialect` lacks.
static const struct Listing {
    const char *name;
    const DWORD *code;
    const char *expected, *dialect, *unmasked;
} listings[] = {
    {"vs_2_0", arithmeticVertex2,
        "vs_2_0\n"
        "dcl_texcoord1 v0\n"
        "dcl_texcoord2 v3\n"
        "mul r0,v0.wzyx,c1\n"
        "add r0.xz,r0,c2.yxwz\n"
        "mov oPos,r0\n"
        "mov oT0.xy,v3.x\n",
        "vs_2_0\n"
        "dcl_texcoord1 v0\n"
        "dcl_texcoord2 v3\n"
        "mul r0.xyzw,v0.wzyx,c1.xyzw\n"
        "add r0.xz,r0.xyzw,c2.yxwz\n"
        "mov oPos.xyzw,r0.xyzw\n"
        "mov oT0.xy,v3.x\n",
        NULL},
    {"ps_2_0", arithmeticPixel2,
        "ps_2_0\n"
        "dcl v0\n"
        "dcl t1.xy\n"
        "mul r0,v0.wzyx,c3\n"
        "add r0.xyz,r0,c4.x\n"
        "mov r1,r0.yzxw\n"
        "add r1.xy,r1,t1\n"
        "mov oC0,r1\n",
        "ps_2_0\n"
        "dcl v0\n"
        "dcl t1\n"
        "mul r0.xyzw,v0.wzyx,c3.xyzw\n"
        "add r0.xyz,r0.xyzw,c4.x\n"
        "mov r1.xyzw,r0.yzxw\n"
        "add r1.xy,r1.xyzw,t1.xyzw\n"
        "mov oC0.xyzw,r1.xyzw\n",
        "dcl t1.xy"},
    {"vs_3_0", arithmeticVertex3,
        "vs_3_0\n"
        "dcl_texcoord1 v0\n"
        "dcl_texcoord2 v1\n"
        "dcl_position o0\n"
        "dcl_texcoord3 o1\n"
        "mul r0,v0.zxyw,c0\n"
        "add r0.yw,r0,c5.wzyx\n"
        "mov o0,r0\n"
        "mov o1,v1.y\n",
        "vs_3_0\n"
        "dcl_texcoord1 v0\n"
        "dcl_texcoord2 v1\n"
        "dcl_position0 o0\n"
        "dcl_texcoord3 o1\n"
        "mul r0.xyzw,v0.zxyw,c0.xyzw\n"
        "add r0.yw,r0.xyzw,c5.wzyx\n"
        "mov o0.xyzw,r0.xyzw\n"
        "mov o1.xyzw,v1.y\n",
        NULL},
    {"ps_3_0", arithmeticPixel3,
        "ps_3_0\n"
        "dcl_texcoord3 v0\n"
        "dcl_texcoord4 v1.xy\n"
        "mul r0,v0.yxwz,c1\n"
        "add r0.xw,r0,v1.y\n"
        "mov oC0,r0.wzyx\n",
        "ps_3_0\n"
        "dcl_texcoord3 v0\n"
        "dcl_texcoord4 v1\n"
        "mul r0.xyzw,v0.yxwz,c1.xyzw\n"
        "add r0.xw,r0.xyzw,v1.y\n"
        "mov oC0.xyzw,r0.wzyx\n",
        "dcl_texcoord4 v1.xy"}
};
static BOOL inDialect[COUNT(listings)]; // where Wine wrote exactly `dialect`, and ours was as expected
static UINT knownDialects;              // how many of them

enum { MaxText = 4096 };

// Copy text without what is only layout: a final NUL, CR before LF, indentation, blank lines, spaces at
// the end of a line or around commas, and the length of other space. Every line of `out` ends with LF.
// Returns FALSE if the text is too long or has any other control or non-ASCII character.
static BOOL normalize(const char *text, SIZE_T size, char out[MaxText])
{
    SIZE_T length = 0;
    BOOL space = FALSE;
    if (size && !text[size - 1]) --size;
    if (size > MaxText - 2) return FALSE; // room for a last LF and NUL
    for (SIZE_T i = 0; i < size; ++i) {
        const char c = text[i], last = length ? out[length - 1] : '\n';
        if (c == '\r' && i + 1 < size && text[i + 1] == '\n') continue;
        if (c == ' ' || c == '\t') {
            space = TRUE;
            continue;
        }
        if (c == '\n') {
            if (last != '\n') out[length++] = c;
        } else {
            if (c < ' ' || c > '~') return FALSE;
            if (space && last != '\n' && last != ',' && c != ',') out[length++] = ' ';
            out[length++] = c;
        }
        space = FALSE;
    }
    if (length && out[length - 1] != '\n') out[length++] = '\n';
    out[length] = 0;
    return TRUE;
}

// Print two normalized texts from the first line that differs.
static void printDifference(const char *nameA, const char *a, const char *nameB, const char *b)
{
    UINT line = 1;
    SIZE_T start = 0;
    for (SIZE_T i = 0; a[i] && a[i] == b[i]; ++i)
        if (a[i] == '\n') {
            ++line;
            start = i + 1;
        }
    printf("  %s, normalized, from line %u on:\n%s", nameA, line, a + start);
    printf("  %s, normalized, from line %u on:\n%s", nameB, line, b + start);
}

// Disassemble with one provider and check the result by itself. `text` is empty if there is none.
static BOOL disassemble(int provider, const struct Listing *listing, char text[MaxText])
{
    ID3DXBuffer *buffer = NULL;
    BOOL valid = FALSE;
    text[0] = 0;
    const HRESULT result = disassembleShader[provider](listing->code, FALSE, NULL, &buffer);
    if (result != D3D_OK || !buffer) {
        printf("disassembly of %s, %s: result %08lx, buffer %p\n", listing->name, names[provider],
               (unsigned long)result, (void *)buffer);
        return FALSE;
    }

    // Wine's is really an ID3DBlob. These methods and Release are compatible, QueryInterface is not.
    const char *const raw = buffer->lpVtbl->GetBufferPointer(buffer);
    const DWORD size = buffer->lpVtbl->GetBufferSize(buffer);
    const char *problem = NULL;
    BOOL unexpected = FALSE;
    if (!raw || !size) problem = "no data";
    else if (provider == Ours && raw[size - 1]) problem = "no NUL at the end";
    else if (!normalize(raw, size, text)) {
        text[0] = 0;
        problem = "too long, or not plain text";
    } else if (!text[0]) problem = "empty text";
    else if (strcmp(text, listing->expected) && (provider != Wine || strcmp(text, listing->dialect))) {
        unexpected = TRUE;
        problem = "unexpected text";
    } else valid = TRUE;
    if (problem) {
        printf("disassembly of %s, %s: %s, %lu bytes at %p\n", listing->name, names[provider], problem,
               (unsigned long)size, (const void *)raw);
        // The precision bounds the read if there is no NUL.
        if (raw && size) printf("%.*s\n", (int)(size < MaxText ? size : MaxText), raw);
    }
    if (unexpected)
        printDifference(provider == Wine ? "Wine 9's dialect" : "expected",
                        provider == Wine ? listing->dialect : listing->expected, names[provider], text);

    const ULONG references = buffer->lpVtbl->Release(buffer);
    if (references) {
        printf("disassembly of %s, %s: %lu references are left\n", listing->name, names[provider], references);
        valid = FALSE;
    }
    return valid;
}

static UINT compareDisassemblies(void)
{
    static char texts[Providers][MaxText];
    UINT different = 0;
    for (UINT i = 0; i < COUNT(listings); ++i) {
        const BOOL wine = disassemble(Wine, &listings[i], texts[Wine]);
        const BOOL ours = disassemble(Ours, &listings[i], texts[Ours]);
        if (!wine || !ours) {
            ++different;
            continue;
        }
        // Ours is `expected`, so any difference is that of `dialect`.
        inDialect[i] = strcmp(texts[Wine], texts[Ours]) != 0;
        if (!inDialect[i]) continue;
        ++knownDialects;
        printf("disassembly of %s: ours is as expected, wine's is exactly its known dialect\n", listings[i].name);
        printDifference(names[Wine], texts[Wine], names[Ours], texts[Ours]);
    }

    // Only ours, see the top of this file
    const HRESULT result = disassembleShader[Ours](arithmeticVertex2, FALSE, NULL, NULL);
    if (result != D3DERR_INVALIDCALL) {
        ++different;
        printf("disassembly with null output, ours: result %08lx, expected %08lx\n", (unsigned long)result,
               (unsigned long)D3DERR_INVALIDCALL);
    }
    printf("disassembly: %u shaders, and a null output for ours only, %u in Wine's known dialect, "
           "%u otherwise different\n", (UINT)COUNT(listings), knownDialects, different);
    return different;
}

// --- textures ---------------------------------------------------------------------------

static HWND window;

// A windowed device of Wine's builtin d3d9 on a hidden window, or null
static IDirect3DDevice9 *createDevice(void)
{
    const HMODULE module = GetModuleHandleA("d3d9.dll");
    if (!module || !isBuiltin(module) || exported(module, "Direct3DCreate9") != (void *)__imp_Direct3DCreate9) {
        refuse("d3d9.dll is not Wine's builtin");
        return NULL;
    }
    window = CreateWindowExA(0, "STATIC", NULL, WS_POPUP, 0, 0, 16, 16, NULL, NULL, NULL, NULL);
    if (!window) {
        printf("device: cannot create a window (error %lu)\n", GetLastError());
        return NULL;
    }
    D3DPRESENT_PARAMETERS parameters = {
        .BackBufferWidth = 16, .BackBufferHeight = 16, .BackBufferFormat = D3DFMT_UNKNOWN,
        .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
    IDirect3DDevice9 *device = NULL;
    HRESULT result = E_FAIL;
    IDirect3D9 *const d3d = Direct3DCreate9(D3D_SDK_VERSION);
    if (d3d) {
        result = IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window,
                                         D3DCREATE_SOFTWARE_VERTEXPROCESSING | D3DCREATE_NOWINDOWCHANGES,
                                         &parameters, &device);
        IDirect3D9_Release(d3d); // The device keeps its own reference.
    }
    if (result == D3D_OK && device) return device;
    printf("device: %s failed, result %08lx\n", d3d ? "CreateDevice" : "Direct3DCreate9", (unsigned long)result);
    DestroyWindow(window);
    return NULL;
}

union Texture {
    IDirect3DBaseTexture9 *base;
    IDirect3DTexture9 *flat;
    IDirect3DCubeTexture9 *cube;
    IDirect3DVolumeTexture9 *volume;
};

struct Size { UINT width, height, depth, levels; };

// `expected` keeps two equally wrong answers from passing.
struct Request { D3DRESOURCETYPE type; D3DFORMAT format; struct Size asked, expected; };

#define DEFAULT D3DX_DEFAULT
// Only 2D has sizes that are not powers of 2: for the others a device may round them up.
static const struct Request requests[] = {
    {D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, {64, 16, 1, 0}, {64, 16, 1, 7}},
    {D3DRTYPE_TEXTURE, D3DFMT_R5G6B5, {100, 37, 1, 3}, {100, 37, 1, 3}},
    {D3DRTYPE_TEXTURE, D3DFMT_A4R4G4B4, {16, 64, 1, 20}, {16, 64, 1, 7}},
    {D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, {DEFAULT, DEFAULT, 1, DEFAULT}, {256, 256, 1, 9}},
    {D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, {DEFAULT, 64, 1, 0}, {64, 64, 1, 7}},
    {D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, {32, DEFAULT, 1, 2}, {32, 32, 1, 2}},
    {D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, {0, 0, 1, 0}, {1, 1, 1, 1}},
    {D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, {0, 8, 1, DEFAULT}, {1, 8, 1, 4}},
    // Both formats become A8R8G8B8, see expect.
    {D3DRTYPE_TEXTURE, D3DFMT_UNKNOWN, {32, 16, 1, 0}, {32, 16, 1, 6}},
    {D3DRTYPE_TEXTURE, (D3DFORMAT)D3DX_DEFAULT, {32, 16, 1, 0}, {32, 16, 1, 6}},
    // Rounded up to whole blocks of 4x4
    {D3DRTYPE_TEXTURE, D3DFMT_DXT1, {7, 5, 1, 0}, {8, 8, 1, 4}},
    // The height and depth of a cube are not passed.
    {D3DRTYPE_CUBETEXTURE, D3DFMT_A8R8G8B8, {32, 0, 0, 0}, {32, 32, 1, 6}},
    {D3DRTYPE_CUBETEXTURE, D3DFMT_R5G6B5, {64, 0, 0, 3}, {64, 64, 1, 3}},
    {D3DRTYPE_CUBETEXTURE, D3DFMT_A8R8G8B8, {16, 0, 0, 20}, {16, 16, 1, 5}},
    {D3DRTYPE_CUBETEXTURE, D3DFMT_A8R8G8B8, {DEFAULT, 0, 0, DEFAULT}, {256, 256, 1, 9}},
    // Unlike for the other types, an edge of 0 means the same as D3DX_DEFAULT: 256, not 1.
    {D3DRTYPE_CUBETEXTURE, D3DFMT_A8R8G8B8, {0, 0, 0, 0}, {256, 256, 1, 9}},
    {D3DRTYPE_VOLUMETEXTURE, D3DFMT_A8R8G8B8, {64, 16, 8, 0}, {64, 16, 8, 7}},
    {D3DRTYPE_VOLUMETEXTURE, D3DFMT_R5G6B5, {16, 32, 4, 2}, {16, 32, 4, 2}},
    {D3DRTYPE_VOLUMETEXTURE, D3DFMT_A8R8G8B8, {8, 4, 32, 20}, {8, 4, 32, 6}}, // deepest
    {D3DRTYPE_VOLUMETEXTURE, D3DFMT_A8R8G8B8, {DEFAULT, DEFAULT, DEFAULT, DEFAULT}, {256, 256, 1, 9}},
    {D3DRTYPE_VOLUMETEXTURE, D3DFMT_A8R8G8B8, {0, 0, 0, 0}, {1, 1, 1, 1}}
};
#undef DEFAULT

enum { MaxLevels = 16 };

// What a texture says of itself. It has no padding, so memcmp compares it.
struct Description {
    HRESULT result; // the first failure
    D3DRESOURCETYPE type;
    UINT levels;
    struct Level { UINT width, height, depth; D3DFORMAT format; DWORD usage; D3DPOOL pool; } level[MaxLevels];
};

static UINT mip(UINT size, UINT level)
{
    return size >> level ? size >> level : 1;
}

static void expect(const struct Request *request, struct Description *out)
{
    const struct Size *const size = &request->expected;
    const BOOL anyFormat = request->format == D3DFMT_UNKNOWN || request->format == (D3DFORMAT)D3DX_DEFAULT;
    const D3DFORMAT format = anyFormat ? D3DFMT_A8R8G8B8 : request->format;
    memset(out, 0, sizeof *out);
    out->result = D3D_OK;
    out->type = request->type;
    out->levels = size->levels;
    for (UINT i = 0; i < size->levels; ++i)
        out->level[i] = (struct Level){mip(size->width, i), mip(size->height, i), mip(size->depth, i),
                                       format, 0, D3DPOOL_MANAGED};
}

static HRESULT create(const struct TextureApi *api, IDirect3DDevice9 *device, const struct Request *request,
                      union Texture *out)
{
    const struct Size *const size = &request->asked;
    if (request->type == D3DRTYPE_CUBETEXTURE)
        return api->createCube(device, size->width, size->levels, 0, request->format, D3DPOOL_MANAGED, &out->cube);
    if (request->type == D3DRTYPE_VOLUMETEXTURE)
        return api->createVolume(device, size->width, size->height, size->depth, size->levels, 0, request->format,
                                 D3DPOOL_MANAGED, &out->volume);
    return api->create(device, size->width, size->height, size->levels, 0, request->format, D3DPOOL_MANAGED,
                       &out->flat);
}

static HRESULT describeLevel(union Texture texture, D3DRESOURCETYPE type, UINT level, struct Level *out)
{
    HRESULT result;
    if (type == D3DRTYPE_VOLUMETEXTURE) {
        D3DVOLUME_DESC volume;
        result = IDirect3DVolumeTexture9_GetLevelDesc(texture.volume, level, &volume);
        if (result == D3D_OK)
            *out = (struct Level){volume.Width, volume.Height, volume.Depth, volume.Format, volume.Usage, volume.Pool};
    } else {
        D3DSURFACE_DESC surface;
        result = type == D3DRTYPE_CUBETEXTURE ? IDirect3DCubeTexture9_GetLevelDesc(texture.cube, level, &surface)
                                              : IDirect3DTexture9_GetLevelDesc(texture.flat, level, &surface);
        if (result == D3D_OK)
            *out = (struct Level){surface.Width, surface.Height, 1, surface.Format, surface.Usage, surface.Pool};
    }
    return result;
}

static void describe(union Texture texture, D3DRESOURCETYPE requested, struct Description *out)
{
    out->type = IDirect3DBaseTexture9_GetType(texture.base);
    out->levels = IDirect3DBaseTexture9_GetLevelCount(texture.base);
    if (out->type != requested) return; // Its methods are not those of `requested`.
    for (UINT i = 0; i < out->levels && i < MaxLevels && out->result == D3D_OK; ++i)
        out->result = describeLevel(texture, requested, i, &out->level[i]);
}

static void printDescription(const char *name, const struct Description *description)
{
    printf("  %s: result %08lx, type %u, %u levels\n", name, (unsigned long)description->result,
           (UINT)description->type, description->levels);
    for (UINT i = 0; i < description->levels && i < MaxLevels; ++i) {
        const struct Level *const level = &description->level[i];
        printf("    %u: %ux%ux%u, format %u, usage %lx, pool %u\n", i, level->width, level->height, level->depth,
               (UINT)level->format, (unsigned long)level->usage, (UINT)level->pool);
    }
}

// Create the texture with both providers. Returns whether both are as expected, and so alike. The
// caller releases them in either case.
static BOOL createBoth(IDirect3DDevice9 *device, const struct Request *request, union Texture textures[Providers])
{
    struct Description expected, found[Providers];
    BOOL same = TRUE;
    expect(request, &expected);
    memset(found, 0, sizeof found);
    for (int i = 0; i < Providers; ++i) {
        textures[i].base = NULL;
        found[i].result = create(&textureApi[i], device, request, &textures[i]);
        if (found[i].result == D3D_OK) {
            if (textures[i].base) describe(textures[i], request->type, &found[i]);
            else found[i].result = E_POINTER;
        }
        if (memcmp(&found[i], &expected, sizeof expected)) same = FALSE;
    }
    if (!same) {
        const struct Size *const asked = &request->asked;
        printf("create type %u, format %u, asked for %dx%dx%d, %d levels\n", (UINT)request->type,
               (UINT)request->format, (int)asked->width, (int)asked->height, (int)asked->depth, (int)asked->levels);
        printDescription("expected", &expected);
        for (int i = 0; i < Providers; ++i) printDescription(names[i], &found[i]);
    }
    return same;
}

static void releaseBoth(union Texture textures[Providers])
{
    for (int i = 0; i < Providers; ++i)
        if (textures[i].base) IDirect3DBaseTexture9_Release(textures[i].base);
}

static UINT compareCreation(IDirect3DDevice9 *device)
{
    UINT different = 0;
    for (UINT i = 0; i < COUNT(requests); ++i) {
        union Texture textures[Providers];
        different += !createBoth(device, &requests[i], textures);
        releaseBoth(textures);
    }
    printf("texture creation: %u requests, %u different\n", (UINT)COUNT(requests), different);
    return different;
}

static const struct { const char *name; D3DFORMAT format; UINT bytes; } formats[] = {
    {"A8R8G8B8", D3DFMT_A8R8G8B8, 4}, {"A8B8G8R8", D3DFMT_A8B8G8R8, 4}, {"R5G6B5", D3DFMT_R5G6B5, 2},
    {"A1R5G5B5", D3DFMT_A1R5G5B5, 2}, {"A4R4G4B4", D3DFMT_A4R4G4B4, 2},
    {"A16B16G16R16F", D3DFMT_A16B16G16R16F, 8}, {"A32B32G32R32F", D3DFMT_A32B32G32R32F, 16}
};
static const struct Size fillSizes[] = {{32, 8, 1, 6}, {13, 5, 1, 4}};

// Enough for all levels of any of fillSizes in any of the formats
enum { MaxTexels = 512, MaxTexelBytes = 16, MaxTexelReports = 4 };

struct Gradient { FLOAT red; UINT calls; };

// Every component is within [0, 1] if `red` is within [0, 0.25].
static void WINAPI gradient(D3DXVECTOR4 *color, const D3DXVECTOR2 *center, const D3DXVECTOR2 *size, void *context)
{
    struct Gradient *const state = context;
    ++state->calls;
    color->x = state->red + 0.75f * center->x;
    color->y = 0.9f - 0.75f * center->y;
    color->z = (center->x + center->y + size->x) / 3;
    color->w = (center->x + size->y) / 2;
}

// Copy the texels of all levels to `copy`, without the padding of rows. If it is null, set every byte
// to `preset` instead.
static HRESULT accessTexels(IDirect3DTexture9 *texture, const struct Size *size, UINT bytes, BYTE *copy, int preset)
{
    for (UINT level = 0; level < size->levels; ++level) {
        const UINT rowBytes = mip(size->width, level) * bytes;
        D3DLOCKED_RECT locked;
        HRESULT result = IDirect3DTexture9_LockRect(texture, level, &locked, NULL, copy ? D3DLOCK_READONLY : 0);
        if (result != D3D_OK) return result;
        for (UINT y = 0; y < mip(size->height, level); ++y) {
            BYTE *const row = (BYTE *)locked.pBits + (SIZE_T)y * locked.Pitch;
            if (copy) {
                memcpy(copy, row, rowBytes);
                copy += rowBytes;
            } else memset(row, preset, rowBytes);
        }
        result = IDirect3DTexture9_UnlockRect(texture, level);
        if (result != D3D_OK) return result;
    }
    return D3D_OK;
}

static void printTexel(const char *name, const BYTE *texel, UINT bytes)
{
    printf(" %s ", name);
    for (UINT i = 0; i < bytes; ++i) printf("%02x", texel[i]);
}

// Print the first texels that differ and how many do. Returns that number.
static UINT compareTexels(const struct Size *size, UINT format, const char *nameA, const BYTE *a,
                          const char *nameB, const BYTE *b)
{
    const UINT bytes = formats[format].bytes;
    UINT total = 0, different = 0;
    for (UINT level = 0; level < size->levels; ++level)
        for (UINT y = 0; y < mip(size->height, level); ++y)
            for (UINT x = 0; x < mip(size->width, level); ++x, ++total, a += bytes, b += bytes) {
                if (!memcmp(a, b, bytes) || different++ >= MaxTexelReports) continue;
                printf("fill %s %ux%u, level %u, x %u, y %u, bytes in memory:", formats[format].name, size->width,
                       size->height, level, x, y);
                printTexel(nameA, a, bytes);
                printTexel(nameB, b, bytes);
                printf("\n");
            }
    if (different) printf("fill %s %ux%u, %s and %s: %u of %u texels differ\n", formats[format].name, size->width,
                          size->height, nameA, nameB, different, total);
    return different;
}

// Compute the texels of a float format without the providers' D3DXFillTexture: `right`, and `broken` as
// Wine 9 stores them. For every channel it visits all lower bytes of the texel too, and shifts a DWORD
// by their distance in bits. x86 takes that modulo 32, so the channel's low byte is also ORed into the
// bytes 4, 8 and 12 below it.
static void expectFloats(const struct Size *size, UINT bytes, FLOAT red, BYTE *right, BYTE *broken)
{
    struct Gradient state = {.red = red};
    const UINT channelBytes = bytes / 4;
    for (UINT level = 0; level < size->levels; ++level) {
        const UINT width = mip(size->width, level), height = mip(size->height, level);
        const D3DXVECTOR2 texelSize = {1.0f / (FLOAT)width, 1.0f / (FLOAT)height};
        for (UINT y = 0; y < height; ++y)
            for (UINT x = 0; x < width; ++x, right += bytes, broken += bytes) {
                const D3DXVECTOR2 center = {((FLOAT)x + 0.5f) / (FLOAT)width, ((FLOAT)y + 0.5f) / (FLOAT)height};
                D3DXVECTOR4 color;
                gradient(&color, &center, &texelSize, &state);
                if (channelBytes == sizeof(FLOAT)) memcpy(right, &color, sizeof color);
                else {
                    // Wine's conversion, which compareHalves checks against ours
                    D3DXFLOAT16 halves[4];
                    toHalves[Wine](halves, (const FLOAT *)&color, 4);
                    memcpy(right, halves, sizeof halves);
                }
                memcpy(broken, right, bytes);
                for (UINT low = channelBytes; low < bytes; low += channelBytes)
                    for (UINT i = low; i >= 4; i -= 4) broken[i - 4] |= right[low];
            }
    }
}

enum Outcome { Different, Alike, KnownBug };
static UINT knownBugs; // fills that differ by exactly Wine 9's bug, see expectFloats

// Fill both textures and compare them. For float formats ours must also be as computed here, and Wine's
// either that or, in all texels, what its known bug makes of it.
static enum Outcome fillBoth(union Texture textures[Providers], const struct Size *size, UINT format, UINT *texels)
{
    static BYTE copies[Providers][MaxTexels * MaxTexelBytes];
    static BYTE right[MaxTexels * MaxTexelBytes], broken[MaxTexels * MaxTexelBytes];
    // They differ, so that a texel neither provider writes is not alike.
    static const BYTE presets[Providers] = {0x5a, 0xa5};
    const UINT bytes = formats[format].bytes;
    const FLOAT red = 0.04f * (FLOAT)format;
    UINT total = 0;
    BOOL valid = TRUE;

    for (UINT level = 0; level < size->levels; ++level) total += mip(size->width, level) * mip(size->height, level);
    for (int i = 0; i < Providers; ++i) {
        struct Gradient state = {.red = red};
        const char *step = "preset";
        HRESULT result = accessTexels(textures[i].flat, size, bytes, NULL, presets[i]);
        if (result == D3D_OK) {
            step = "D3DXFillTexture";
            result = textureApi[i].fill(textures[i].flat, gradient, &state);
        }
        if (result == D3D_OK) {
            step = "read";
            result = accessTexels(textures[i].flat, size, bytes, copies[i], 0);
        }
        if (result == D3D_OK && state.calls == total) continue;
        valid = FALSE;
        printf("fill %s %ux%u, %s: %s result %08lx, %u callbacks, expected %u\n", formats[format].name, size->width,
               size->height, names[i], step, (unsigned long)result, state.calls, total);
    }
    if (!valid) return Different;

    *texels += total;
    const UINT different = compareTexels(size, format, names[Wine], copies[Wine], names[Ours], copies[Ours]);
    if (bytes <= 4) return different ? Different : Alike; // not a float format

    expectFloats(size, bytes, red, right, broken);
    if (compareTexels(size, format, "expected", right, names[Ours], copies[Ours])) return Different;
    if (!different) return Alike;
    if (compareTexels(size, format, "Wine 9's bug", broken, names[Wine], copies[Wine])) return Different;
    printf("fill %s %ux%u: ours is as expected, all of wine's texels are as its known bug makes them\n",
           formats[format].name, size->width, size->height);
    return KnownBug;
}

static UINT compareFills(IDirect3DDevice9 *device)
{
    UINT fills = 0, texels = 0, different = 0;
    enum Outcome previous[COUNT(formats)] = {Different}; // `Different` where there is none to compare with
    for (UINT i = 0; i < COUNT(fillSizes); ++i)
        for (UINT format = 0; format < COUNT(formats); ++format) {
            const struct Request request = {D3DRTYPE_TEXTURE, formats[format].format, fillSizes[i], fillSizes[i]};
            union Texture textures[Providers];
            ++fills;
            enum Outcome outcome = Different;
            if (createBoth(device, &request, textures)) outcome = fillBoth(textures, &fillSizes[i], format, &texels);
            releaseBoth(textures);
            if (outcome != Different && previous[format] != Different && outcome != previous[format]) {
                printf("fill %s: wine has its known bug for some sizes only\n", formats[format].name);
                outcome = Different;
            }
            if (outcome != Different) previous[format] = outcome;
            different += outcome == Different;
            knownBugs += outcome == KnownBug;
        }
    printf("texture fills: %u fills, %u texels compared, %u fills with Wine's known bug, %u otherwise different\n",
           fills, texels, knownBugs, different);
    return different;
}

// --- surfaces ---------------------------------------------------------------------------

// Copy all texels of a surface from `in` or, if that is null, to `out`. Neither has padding.
static HRESULT copyTexels(IDirect3DSurface9 *surface, UINT bytes, const BYTE *in, BYTE *out)
{
    D3DSURFACE_DESC desc;
    D3DLOCKED_RECT locked;
    HRESULT result = IDirect3DSurface9_GetDesc(surface, &desc);
    if (result == D3D_OK) result = IDirect3DSurface9_LockRect(surface, &locked, NULL, in ? 0 : D3DLOCK_READONLY);
    if (result != D3D_OK) return result;
    const SIZE_T rowBytes = (SIZE_T)desc.Width * bytes;
    for (UINT y = 0; y < desc.Height; ++y) {
        BYTE *const row = (BYTE *)locked.pBits + (SIZE_T)y * locked.Pitch;
        if (in) memcpy(row, in + y * rowBytes, rowBytes);
        else memcpy(out + y * rowBytes, row, rowBytes);
    }
    return IDirect3DSurface9_UnlockRect(surface);
}

// The only level of a new texture, made without the providers, or null
static IDirect3DSurface9 *newSurface(IDirect3DDevice9 *device, UINT width, UINT height, UINT format, D3DPOOL pool,
                                     const BYTE *texels)
{
    IDirect3DTexture9 *texture = NULL;
    IDirect3DSurface9 *surface = NULL;
    HRESULT result = IDirect3DDevice9_CreateTexture(device, width, height, 1, 0, formats[format].format, pool,
                                                    &texture, NULL);
    if (result == D3D_OK) {
        result = IDirect3DTexture9_GetSurfaceLevel(texture, 0, &surface);
        IDirect3DTexture9_Release(texture); // The surface keeps it.
    }
    if (result == D3D_OK) result = copyTexels(surface, formats[format].bytes, texels, NULL);
    if (result == D3D_OK) return surface;
    printf("surface %s %ux%u: cannot make it, result %08lx\n", formats[format].name, width, height,
           (unsigned long)result);
    if (surface) IDirect3DSurface9_Release(surface);
    return NULL;
}

// Whether all texels are as expected. Prints the first ones that are not.
static BOOL isExpected(const char *what, UINT bytes, UINT count, const BYTE *expected, const BYTE *found)
{
    UINT wrong = 0;
    for (UINT i = 0; i < count; ++i, expected += bytes, found += bytes) {
        if (!memcmp(expected, found, bytes) || wrong++ >= MaxTexelReports) continue;
        printf("%s, texel %u, bytes in memory:", what, i);
        printTexel("expected", expected, bytes);
        printTexel("found", found, bytes);
        printf("\n");
    }
    if (wrong) printf("%s: %u of %u texels are wrong\n", what, wrong, count);
    return !wrong;
}

enum Swatch { Argb, Abgr, Rgb565, SwatchFormats }; // the first of `formats`
enum {
    ImageWidth = 4, ImageHeight = 3, PaddingTexels = 3,
    CanvasWidth = 9, CanvasHeight = 7,                     // where a part of the image is put
    CutLeft = 1, CutTop = 1, CutWidth = 3, CutHeight = 2,  // that part
    PlacedLeft = 2, PlacedTop = 1                          // and its place, with a border even at double size
};
#define BLACK_KEY 0xff000000u

// The source image, with every color as it is in each format. These are literals, so that no conversion
// is needed to know what is right.
static const DWORD swatches[ImageHeight][ImageWidth][SwatchFormats] = {
    {{0xffff0000, 0xff0000ff, 0xf800}, {0xff00ff00, 0xff00ff00, 0x07e0},
     {0xff0000ff, 0xffff0000, 0x001f}, {0xffffffff, 0xffffffff, 0xffff}},
    // The key, which is opaque black as Wine 9 clears only alpha, and blacks that must not match it
    {{0x40848208, 0x40088284, 0x8401}, {BLACK_KEY, BLACK_KEY, 0x0000},
     {0x80000000, 0x80000000, 0x0000}, {0xfe000000, 0xfe000000, 0x0000}},
    {{0xc008207b, 0xc07b2008, 0x090f}, {0x007b41ff, 0x00ff417b, 0x7a1f},
     {0xff42ff84, 0xff84ff42, 0x47f0}, {0x7fff0442, 0x7f4204ff, 0xf828}}
};

// Each is done from memory with a padded pitch, and from a surface.
static const struct Load {
    enum Swatch from, to;
    BOOL cut;   // copy a part to within a larger surface, instead of all with null rectangles
    UINT scale; // 1 if not `cut`
    DWORD filter;
    D3DCOLOR key;
} loads[] = {
    {Argb, Argb, FALSE, 1, D3DX_FILTER_NONE, 0},
    {Argb, Argb, FALSE, 1, D3DX_DEFAULT, 0},
    {Argb, Abgr, FALSE, 1, D3DX_DEFAULT, 0},
    {Argb, Argb, TRUE, 1, D3DX_FILTER_NONE, 0},
    {Argb, Abgr, TRUE, 1, D3DX_FILTER_NONE, 0},
    {Abgr, Argb, TRUE, 1, D3DX_FILTER_POINT, 0},
    {Argb, Rgb565, TRUE, 1, D3DX_FILTER_NONE, 0},
    {Rgb565, Argb, TRUE, 1, D3DX_FILTER_NONE, 0},
    {Rgb565, Rgb565, TRUE, 1, D3DX_FILTER_NONE, 0},
    {Argb, Argb, TRUE, 2, D3DX_FILTER_POINT, 0},
    {Abgr, Argb, TRUE, 2, D3DX_FILTER_POINT, 0},
    {Rgb565, Rgb565, TRUE, 2, D3DX_FILTER_POINT, 0},
    {Argb, Argb, TRUE, 1, D3DX_FILTER_NONE, BLACK_KEY},
    {Abgr, Argb, FALSE, 1, D3DX_FILTER_NONE, BLACK_KEY},
    {Argb, Abgr, TRUE, 2, D3DX_FILTER_POINT, BLACK_KEY}
};

// The texel of the destination, in its low bytes
static DWORD expectLoaded(const struct Load *load, UINT x, UINT y)
{
    if (load->cut) {
        if (x < PlacedLeft || x >= PlacedLeft + CutWidth * load->scale || y < PlacedTop ||
            y >= PlacedTop + CutHeight * load->scale)
            return Untouched * 0x01010101u;
        x = CutLeft + (x - PlacedLeft) / load->scale;
        y = CutTop + (y - PlacedTop) / load->scale;
    }
    const DWORD *const color = swatches[y][x];
    if (load->key && color[Argb] == load->key) return 0;
    // A source without alpha is opaque.
    return load->from == Rgb565 && load->to != Rgb565 ? color[load->to] | 0xff000000 : color[load->to];
}

static BOOL checkLoad(IDirect3DDevice9 *device, int provider, const struct Load *load, BOOL fromSurface)
{
    static BYTE source[ImageHeight * (ImageWidth + PaddingTexels) * sizeof(DWORD)], original[sizeof source];
    static BYTE blank[CanvasHeight * CanvasWidth * sizeof(DWORD)], expected[sizeof blank], found[sizeof blank];
    const struct TextureApi *const api = &textureApi[provider];
    const UINT sourceBytes = formats[load->from].bytes, bytes = formats[load->to].bytes;
    const UINT stride = ImageWidth + (fromSurface ? 0 : PaddingTexels); // in texels
    const UINT width = load->cut ? CanvasWidth : ImageWidth, height = load->cut ? CanvasHeight : ImageHeight;
    const RECT all = {0, 0, ImageWidth, ImageHeight};
    const RECT cut = {CutLeft, CutTop, CutLeft + CutWidth, CutTop + CutHeight};
    const RECT placed = {PlacedLeft, PlacedTop, (LONG)(PlacedLeft + CutWidth * load->scale),
                         (LONG)(PlacedTop + CutHeight * load->scale)};
    char what[256];
    snprintf(what, sizeof what, "load %s to %s from %s, %s, scale %u, filter %#lx, key %08lx, %s",
             formats[load->from].name, formats[load->to].name, fromSurface ? "surface" : "memory",
             load->cut ? "rectangles" : "all", load->scale, (unsigned long)load->filter, (unsigned long)load->key,
             names[provider]);

    memset(original, 0xcc, sizeof original);
    for (UINT y = 0; y < ImageHeight; ++y)
        for (UINT x = 0; x < ImageWidth; ++x)
            memcpy(original + (y * stride + x) * sourceBytes, &swatches[y][x][load->from], sourceBytes);
    memcpy(source, original, sizeof source);
    memset(blank, Untouched, sizeof blank);
    memset(found, 0, sizeof found);
    for (UINT y = 0; y < height; ++y)
        for (UINT x = 0; x < width; ++x) {
            const DWORD texel = expectLoaded(load, x, y);
            memcpy(expected + (y * width + x) * bytes, &texel, bytes);
        }

    BOOL valid = FALSE;
    IDirect3DSurface9 *const target = newSurface(device, width, height, load->to, D3DPOOL_MANAGED, blank);
    IDirect3DSurface9 *const from =
        fromSurface ? newSurface(device, ImageWidth, ImageHeight, load->from, D3DPOOL_SYSTEMMEM, original) : NULL;
    if (target && (from || !fromSurface)) {
        const char *step = "load";
        HRESULT result;
        if (fromSurface)
            result = api->loadSurface(target, NULL, load->cut ? &placed : NULL, from, NULL, load->cut ? &cut : NULL,
                                      load->filter, load->key);
        else
            result = api->loadMemory(target, NULL, load->cut ? &placed : NULL, source, formats[load->from].format,
                                     stride * sourceBytes, NULL, load->cut ? &cut : &all, load->filter, load->key);
        if (result == D3D_OK) {
            step = "read";
            result = copyTexels(target, bytes, NULL, found);
        }
        if (result == D3D_OK && from) {
            step = "read of the source";
            result = copyTexels(from, sourceBytes, NULL, source);
        }
        if (result != D3D_OK) printf("%s: %s result %08lx\n", what, step, (unsigned long)result);
        else {
            valid = isExpected(what, bytes, width * height, expected, found);
            if (memcmp(source, original, sizeof source)) {
                printf("%s: the source has changed\n", what);
                valid = FALSE;
            }
        }
    }
    if (from) IDirect3DSurface9_Release(from);
    if (target) IDirect3DSurface9_Release(target);
    return valid;
}

// Calls with one null argument that must not be. Returns how many go wrong, and sets `calls`.
static UINT checkNulls(IDirect3DDevice9 *device, int provider, UINT *calls)
{
    const struct TextureApi *const api = &textureApi[provider];
    const RECT all = {0, 0, ImageWidth, ImageHeight};
    BYTE blank[ImageHeight * ImageWidth * sizeof(DWORD)], memory[sizeof blank], found[sizeof blank];
    UINT wrong = 0;
    memset(blank, Untouched, sizeof blank);
    memset(memory, 0x33, sizeof memory);
    memset(found, 0, sizeof found);
    IDirect3DSurface9 *const target = newSurface(device, ImageWidth, ImageHeight, Argb, D3DPOOL_MANAGED, blank);
    IDirect3DSurface9 *const from = newSurface(device, ImageWidth, ImageHeight, Argb, D3DPOOL_SYSTEMMEM, memory);
    if (target && from) {
        const UINT pitch = ImageWidth * sizeof(DWORD);
        const struct { const char *name; HRESULT result; } tried[] = {
            {"D3DXLoadSurfaceFromMemory, null destination",
             api->loadMemory(NULL, NULL, NULL, memory, D3DFMT_A8R8G8B8, pitch, NULL, &all, D3DX_FILTER_NONE, 0)},
            {"D3DXLoadSurfaceFromMemory, null memory",
             api->loadMemory(target, NULL, NULL, NULL, D3DFMT_A8R8G8B8, pitch, NULL, &all, D3DX_FILTER_NONE, 0)},
            {"D3DXLoadSurfaceFromMemory, null source rectangle",
             api->loadMemory(target, NULL, NULL, memory, D3DFMT_A8R8G8B8, pitch, NULL, NULL, D3DX_FILTER_NONE, 0)},
            {"D3DXLoadSurfaceFromSurface, null destination",
             api->loadSurface(NULL, NULL, NULL, from, NULL, NULL, D3DX_FILTER_NONE, 0)},
            {"D3DXLoadSurfaceFromSurface, null source",
             api->loadSurface(target, NULL, NULL, NULL, NULL, NULL, D3DX_FILTER_NONE, 0)},
            {"D3DXFilterTexture, null texture", api->filter(NULL, NULL, 0, D3DX_FILTER_POINT)}
        };
        *calls = COUNT(tried);
        for (UINT i = 0; i < COUNT(tried); ++i) {
            if (tried[i].result == D3DERR_INVALIDCALL) continue;
            ++wrong;
            printf("%s, %s: result %08lx, expected %08lx\n", tried[i].name, names[provider],
                   (unsigned long)tried[i].result, (unsigned long)D3DERR_INVALIDCALL);
        }
        const HRESULT result = copyTexels(target, sizeof(DWORD), NULL, found);
        if (result != D3D_OK || memcmp(found, blank, sizeof blank)) {
            ++wrong;
            printf("null arguments, %s: the destination has changed, or its read failed, result %08lx\n",
                   names[provider], (unsigned long)result);
        }
    } else ++wrong;
    if (from) IDirect3DSurface9_Release(from);
    if (target) IDirect3DSurface9_Release(target);
    return wrong;
}

static UINT compareLoads(IDirect3DDevice9 *device)
{
    UINT different = 0, nulls = 0;
    for (UINT i = 0; i < COUNT(loads); ++i)
        for (int fromSurface = 0; fromSurface < 2; ++fromSurface) {
            // Both must equal the same texels, and so each other.
            const BOOL wine = checkLoad(device, Wine, &loads[i], fromSurface);
            const BOOL ours = checkLoad(device, Ours, &loads[i], fromSurface);
            different += !wine || !ours;
        }
    for (int i = 0; i < Providers; ++i) different += checkNulls(device, i, &nulls);
    printf("surface loads: %u from memory, %u from surfaces, %u null arguments, %u different\n",
           (UINT)COUNT(loads), (UINT)COUNT(loads), nulls, different);
    return different;
}

// --- mipmaps ----------------------------------------------------------------------------

enum { MaxChain = 8 * 4 + 4 * 2 + 2 + 1, MaxFiltered = 4 * 2 + 2 + 1 };

// The A8R8G8B8 texel that a level has before filtering, different for all levels and places
#define AT(level, x, y) ((0x30u + (level)) << 24 | (0x10u + (x)) << 16 | (0x20u + (y)) << 8 | 0x5au)

// Two blocks of 2x2. The averages of either, and that of both averages, are whole numbers.
static const DWORD blocks[] = {
    0x40102000, 0x80306004, 0x900008fc, 0xb00010f8,
    0xc050a008, 0x0070e00c, 0x80ff18f4, 0xc00120f0
};

// `filtered` has the texels of all levels after `source`, each made from the level before it. Ours must
// equal ours, and Wine's either that too or, in all texels, what Wine 9 makes.
static const struct Filtering {
    const char *name;
    DWORD filter;
    struct Size size;
    UINT source;
    const DWORD *image; // of the level `source`, or null for AT
    DWORD filtered[Providers][MaxFiltered];
} filterings[] = {
    // Halving twice takes texel 3 of 4. Sampling level 0 directly would take texel 2.
    {"POINT 8x4", D3DX_FILTER_POINT, {8, 4, 1, 4}, 0, NULL, {
        [Wine] = {AT(0, 0, 0), AT(0, 2, 0), AT(0, 4, 0), AT(0, 6, 0),
                  AT(0, 0, 2), AT(0, 2, 2), AT(0, 4, 2), AT(0, 6, 2),
                  AT(0, 0, 0), AT(0, 4, 0),
                  AT(0, 0, 0)},
        [Ours] = {AT(0, 1, 1), AT(0, 3, 1), AT(0, 5, 1), AT(0, 7, 1),
                  AT(0, 1, 3), AT(0, 3, 3), AT(0, 5, 3), AT(0, 7, 3),
                  AT(0, 3, 3), AT(0, 7, 3),
                  AT(0, 7, 3)}}},
    {"POINT 5x3", D3DX_FILTER_POINT, {5, 3, 1, 3}, 0, NULL, {
        [Wine] = {AT(0, 0, 0), AT(0, 2, 0), AT(0, 0, 0)},
        [Ours] = {AT(0, 1, 1), AT(0, 3, 1), AT(0, 3, 1)}}},
    {"POINT 8x4 from level 1", D3DX_FILTER_POINT, {8, 4, 1, 4}, 1, NULL, {
        [Wine] = {AT(1, 0, 0), AT(1, 2, 0), AT(1, 0, 0)},
        [Ours] = {AT(1, 1, 1), AT(1, 3, 1), AT(1, 3, 1)}}},
    {"BOX 4x2", D3DX_FILTER_BOX, {4, 2, 1, 3}, 0, blocks, {
        [Wine] = {0x40102000, 0x900008fc, 0x40102000}, // as with POINT
        [Ours] = {0x60408006, 0xa04014f6, 0x80404a7e}}}
};
static UINT knownPoints, knownFallbacks; // filterings where Wine's texels are exactly the known other ones

// Copy the texels of all levels from `in` or, if that is null, to `out`.
static HRESULT copyLevels(IDirect3DTexture9 *texture, const struct Size *size, const DWORD *in, DWORD *out)
{
    HRESULT result = D3D_OK;
    UINT start = 0;
    for (UINT level = 0; level < size->levels && result == D3D_OK; ++level) {
        IDirect3DSurface9 *surface = NULL;
        result = IDirect3DTexture9_GetSurfaceLevel(texture, level, &surface);
        if (result != D3D_OK) break;
        result = copyTexels(surface, sizeof(DWORD), in ? (const BYTE *)(in + start) : NULL,
                            out ? (BYTE *)(out + start) : NULL);
        IDirect3DSurface9_Release(surface);
        start += mip(size->width, level) * mip(size->height, level);
    }
    return result;
}

static BOOL filter(IDirect3DDevice9 *device, int provider, const struct Filtering *filtering, const DWORD *before,
                   DWORD *after)
{
    const struct Size *const size = &filtering->size;
    IDirect3DTexture9 *texture = NULL;
    const char *step = "CreateTexture";
    HRESULT result = IDirect3DDevice9_CreateTexture(device, size->width, size->height, size->levels, 0,
                                                    D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &texture, NULL);
    if (result == D3D_OK) {
        step = "write";
        result = copyLevels(texture, size, before, NULL);
    }
    if (result == D3D_OK) {
        step = "D3DXFilterTexture";
        result = textureApi[provider].filter((IDirect3DBaseTexture9 *)texture, NULL, filtering->source,
                                             filtering->filter);
    }
    if (result == D3D_OK) {
        step = "read";
        result = copyLevels(texture, size, NULL, after);
    }
    if (result != D3D_OK)
        printf("filter %s, %s: %s result %08lx\n", filtering->name, names[provider], step, (unsigned long)result);
    if (texture) IDirect3DTexture9_Release(texture);
    return result == D3D_OK;
}

// Returns whether both are as expected, or Wine's as known.
static BOOL compareFiltering(IDirect3DDevice9 *device, const struct Filtering *filtering)
{
    static DWORD before[MaxChain], expected[Providers][MaxChain], after[Providers][MaxChain];
    const struct Size *const size = &filtering->size;
    UINT total = 0, kept = 0;
    for (UINT level = 0; level < size->levels; ++level) {
        const UINT width = mip(size->width, level), height = mip(size->height, level);
        for (UINT y = 0; y < height; ++y)
            for (UINT x = 0; x < width; ++x)
                before[total++] = level == filtering->source && filtering->image ? filtering->image[y * width + x]
                                                                                 : AT(level, x, y);
        if (level == filtering->source) kept = total;
    }
    BOOL valid = TRUE;
    for (int i = 0; i < Providers; ++i) {
        memcpy(expected[i], before, kept * sizeof *before);
        memcpy(expected[i] + kept, filtering->filtered[i], (total - kept) * sizeof *before);
        if (!filter(device, i, filtering, before, after[i])) valid = FALSE;
    }
    if (!valid) return FALSE;

    char what[128];
    snprintf(what, sizeof what, "filter %s, ours", filtering->name);
    valid = isExpected(what, sizeof(DWORD), total, (const BYTE *)expected[Ours], (const BYTE *)after[Ours]);
    if (!memcmp(after[Wine], expected[Ours], total * sizeof *before)) return valid;
    snprintf(what, sizeof what, "filter %s, wine, against what Wine 9 makes", filtering->name);
    if (!isExpected(what, sizeof(DWORD), total, (const BYTE *)expected[Wine], (const BYTE *)after[Wine])) return FALSE;
    const BOOL point = filtering->filter == D3DX_FILTER_POINT;
    ++*(point ? &knownPoints : &knownFallbacks);
    printf("filter %s: all of wine's texels are as known, %s\n", filtering->name,
           point ? "the first ones instead of those at the center" : "of its fallback to POINT");
    return valid;
}

static UINT compareFilterings(IDirect3DDevice9 *device)
{
    UINT points = 0, different = 0;
    for (UINT i = 0; i < COUNT(filterings); ++i) {
        points += filterings[i].filter == D3DX_FILTER_POINT;
        different += !compareFiltering(device, &filterings[i]);
    }
    if (!different && knownPoints && knownPoints != points) {
        printf("filter POINT: wine takes the first texels for some sizes only\n");
        ++different;
    }
    printf("texture filters: %u chains, %u with Wine's known POINT texels, %u with its known fallback to POINT, "
           "%u otherwise different\n", (UINT)COUNT(filterings), knownPoints, knownFallbacks, different);
    return different;
}

// Releases the device.
static UINT compareTextures(IDirect3DDevice9 *device)
{
    UINT different = compareCreation(device) + compareFills(device);
    different += compareLoads(device) + compareFilterings(device);
    const ULONG references = IDirect3DDevice9_Release(device);
    if (references) {
        printf("device: %lu references are left, a provider leaks\n", references);
        ++different;
    }
    DestroyWindow(window);
    return different;
}

int main(void)
{
    // Keep the diagnostics if a provider crashes.
    setvbuf(stdout, NULL, _IONBF, 0);
    const int refused = findProviders();
    if (refused) return refused;
    UINT different = compareShaders() + compareHalves();
    different += compareBuffers() + compareDisassemblies();
    different += compareConstantTables(modules[Wine], modules[Ours]);
    if (TEXTURES) {
        IDirect3DDevice9 *const device = createDevice();
        if (!device) return 2;
        different += compareTextures(device);
    }
    if (different) {
        printf("FAIL: unexpected results, see above\n");
        return 1;
    }
    if (!knownDialects && !knownBugs && !knownPoints && !knownFallbacks) {
        printf("PASS: the providers agree\n");
        return 0;
    }
    printf("PASS: ours is as expected, but the providers differ in known ways:\n");
    if (knownDialects)
        printf("  disassembly: the texts of %u shaders are not equal, Wine spells out .xyzw and usage index 0\n",
               knownDialects);
    for (UINT i = 0; i < COUNT(listings); ++i)
        if (inDialect[i] && listings[i].unmasked)
            printf("  disassembly of %s: only Wine lacks the mask of `%s`\n", listings[i].name, listings[i].unmasked);
    if (knownBugs) printf("  D3DXFillTexture: Wine's known bug in %u fills\n", knownBugs);
    if (knownPoints)
        printf("  D3DXFilterTexture: Wine's POINT takes the first texel and ours the center one, in %u chains\n",
               knownPoints);
    if (knownFallbacks)
        printf("  D3DXFilterTexture: Wine falls back from BOX to POINT in %u chains, only ours averages\n",
               knownFallbacks);
    return 0;
}
