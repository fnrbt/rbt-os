// Compare this project's d3dx9_34 with Wine's builtin one, on valid synthetic input only. wine.sh
// builds and runs this. Wine's DLL is a static import; ours is rbt_d3dx9_34.dll beside this program.
//
// Exits with 0 if they agree, 1 if they differ, or 2 if either is not the DLL it should be.
//
// Known difference, not compared: Wine reports `dcl_2d s0` of a ps_2_0 shader as an input. A sampler
// is none, and consumer.c checks that we leave it out.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>
#include <stdio.h>
#include <string.h>

#define COUNT(array) (sizeof(array) / sizeof *(array))

typedef __typeof__(&D3DXGetShaderInputSemantics) InputSemantics;
typedef __typeof__(&D3DXFloat32To16Array) ToHalves;

// The import table's entries. The plain names may be thunks in this program.
extern InputSemantics __imp_D3DXGetShaderInputSemantics;
extern ToHalves __imp_D3DXFloat32To16Array;

enum { Wine, Ours, Providers };
static const char *const names[Providers] = {"wine", "ours"};
static InputSemantics inputSemantics[Providers];
static ToHalves toHalves[Providers];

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

static int findProviders(void)
{
    static const char file[] = "rbt_d3dx9_34.dll";
    char path[MAX_PATH + sizeof file];
    HMODULE modules[Providers];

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
        if (!inputSemantics[i] || !toHalves[i]) return refuse("an export is missing or forwarded");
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

int main(void)
{
    // Keep the diagnostics if a provider crashes.
    setvbuf(stdout, NULL, _IONBF, 0);
    const int refused = findProviders();
    if (refused) return refused;
    const UINT different = compareShaders() + compareHalves();
    printf("%s\n", different ? "FAIL: the providers differ" : "PASS: the providers agree");
    return different != 0;
}
