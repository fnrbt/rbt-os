// Compare this project's d3dx9_34 with Wine's builtin one, on valid synthetic input only. wine.sh
// builds and runs this. Wine's DLL is a static import; ours is rbt_d3dx9_34.dll beside this program.
//
// Exits with 0 if they agree except for the known bug below, 1 if anything else is wrong, or 2 if either
// is not the DLL it should be or there is no device to test with.
//
// Known bug, reported but no failure: D3DXFillTexture of Wine 9 corrupts float formats. expectFloats
// computes both the right texels, which ours must equal, and exactly what that bug makes of them.
//
// With -DTEXTURES=1 it also compares textures, on a real device of Wine's builtin d3d9. Otherwise that
// code is still compiled, but optimized out together with its imports.
//
// Known difference, not compared: Wine reports `dcl_2d s0` of a ps_2_0 shader as an input. A sampler
// is none, and consumer.c checks that we leave it out.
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

// The import table's entries. The plain names may be thunks in this program.
extern InputSemantics __imp_D3DXGetShaderInputSemantics;
extern ToHalves __imp_D3DXFloat32To16Array;
extern __typeof__(&Direct3DCreate9) __imp_Direct3DCreate9;

enum { Wine, Ours, Providers };
static const char *const names[Providers] = {"wine", "ours"};
static InputSemantics inputSemantics[Providers];
static ToHalves toHalves[Providers];
static struct TextureApi {
    __typeof__(&D3DXCreateTexture) create;
    __typeof__(&D3DXCreateCubeTexture) createCube;
    __typeof__(&D3DXCreateVolumeTexture) createVolume;
    __typeof__(&D3DXFillTexture) fill;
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
    return api->create && api->createCube && api->createVolume && api->fill;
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

// Releases the device.
static UINT compareTextures(IDirect3DDevice9 *device)
{
    UINT different = compareCreation(device) + compareFills(device);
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
    if (TEXTURES) {
        IDirect3DDevice9 *const device = createDevice();
        if (!device) return 2;
        different += compareTextures(device);
    }
    if (different) printf("FAIL: unexpected results, see above\n");
    else if (knownBugs) printf("PASS: ours is as expected, but the providers differ by Wine's known bug in %u fills\n",
                               knownBugs);
    else printf("PASS: the providers agree\n");
    return different != 0;
}
