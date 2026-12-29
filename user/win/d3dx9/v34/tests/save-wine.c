// Save synthetic surfaces and textures with D3DXSaveSurfaceToFileA and D3DXSaveTextureToFileA of Wine's
// builtin d3dx9_34 and of ours, read the files back and check them. save-wine.sh builds and runs this.
// Wine's DLL is a static import; ours is rbt_d3dx9_34.dll beside this program. With the argument
// --oracle, ours is not loaded, and only Wine is observed.
//
// Every file is checked against the pixels that were saved, not just against the other provider's file:
// DDS, BMP, DIB, HDR and PFM are parsed here, and PNG and JPG are decoded by WIC. So two equally wrong files
// do not pass. JPG is lossy, and its colors are only compared within bounds.
//
// TGA and PPM cannot be saved, as documented: both must return E_NOTIMPL and create no file.
//
// Exits with 0 if all is as expected, 1 if not, or 2 if either is not the DLL it should be.
//
// Wine may refuse the cases marked `optional` with E_NOTIMPL: these are reported as "not implemented", and
// ours must still pass them. If Wine does implement one, its file is checked like any other.
// Different but valid encodings, such as another bit depth or row order, are reported as "encoding
// differs" and are no failure. Arguments for which Wine 9 differs from ours have a rule for each provider,
// see enum Rule.
//
// There is no device: surfaces and textures are fakes with padded rows, always lockable.
// Not covered: cube and volume textures, palettes, and surfaces that cannot be locked.
#define COBJMACROS
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <wincodec.h>
#include <d3dx9.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define COUNT(array) (sizeof(array) / sizeof *(array))

typedef __typeof__(&D3DXSaveSurfaceToFileA) SaveSurface;
typedef __typeof__(&D3DXSaveTextureToFileA) SaveTexture;

// The import table's entries. The plain names may be thunks in this program.
extern SaveSurface __imp_D3DXSaveSurfaceToFileA;
extern SaveTexture __imp_D3DXSaveTextureToFileA;

enum { Wine, Ours, MaxProviders };
static const char *const names[MaxProviders] = {"wine", "ours"};
static SaveSurface saveSurface[MaxProviders];
static SaveTexture saveTexture[MaxProviders];
static int providers = MaxProviders;

// --- provenance, as in wine.c ---------------------------------------------------------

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
    HMODULE modules[MaxProviders] = {NULL, NULL};

    modules[Wine] = GetModuleHandleA("d3dx9_34.dll");
    if (!modules[Wine]) return refuse("d3dx9_34.dll is not loaded");
    if (!isBuiltin(modules[Wine])) return refuse("d3dx9_34.dll is not Wine's builtin");
    if (providers > Ours) {
        // Name the directory, so that nothing is searched for.
        const DWORD length = GetModuleFileNameA(NULL, path, MAX_PATH);
        char *const slash = length && length < MAX_PATH ? strrchr(path, '\\') : NULL;
        if (!slash) return refuse("no path of this program");
        strcpy(slash + 1, file);
        modules[Ours] = LoadLibraryA(path);
        if (!modules[Ours]) return refuse("cannot load rbt_d3dx9_34.dll");
        if (modules[Ours] == modules[Wine]) return refuse("both providers are one module");
        if (isBuiltin(modules[Ours])) return refuse("rbt_d3dx9_34.dll is a Wine builtin");
    }
    for (int i = 0; i < providers; ++i) {
        saveSurface[i] = (SaveSurface)exported(modules[i], "D3DXSaveSurfaceToFileA");
        saveTexture[i] = (SaveTexture)exported(modules[i], "D3DXSaveTextureToFileA");
        if (!saveSurface[i] || !saveTexture[i]) {
            printf("%s: ", names[i]);
            return refuse("an export is missing or forwarded");
        }
        if (!GetModuleFileNameA(modules[i], path, MAX_PATH)) return refuse("a module has no path");
        printf("%s: %s at %p\n", names[i], path, (void *)modules[i]);
    }
    if (saveSurface[Wine] != __imp_D3DXSaveSurfaceToFileA || saveTexture[Wine] != __imp_D3DXSaveTextureToFileA)
        return refuse("the static imports are not d3dx9_34.dll's exports");
    return 0;
}

// --- images ---------------------------------------------------------------------------

enum Format { Argb, Xrgb, Rgb565, Dxt1, Dxt5, Halves, Floats };

static const struct {
    const char *name;
    D3DFORMAT format;
    UINT unit, block;                    // bytes of a block, and its side in texels
    DWORD red, green, blue, alpha;       // masks, or all 0 if DDS has a FourCC for it
    DWORD unused;                        // bits that need not be kept
} formats[] = {
    [Argb] = {"A8R8G8B8", D3DFMT_A8R8G8B8, 4, 1, 0xff0000, 0xff00, 0xff, 0xff000000, 0},
    [Xrgb] = {"X8R8G8B8", D3DFMT_X8R8G8B8, 4, 1, 0xff0000, 0xff00, 0xff, 0, 0xff000000},
    [Rgb565] = {"R5G6B5", D3DFMT_R5G6B5, 2, 1, 0xf800, 0x07e0, 0x001f, 0, 0},
    [Dxt1] = {"DXT1", D3DFMT_DXT1, 8, 4, 0, 0, 0, 0, 0},
    [Dxt5] = {"DXT5", D3DFMT_DXT5, 16, 4, 0, 0, 0, 0, 0},
    [Halves] = {"A16B16G16R16F", D3DFMT_A16B16G16R16F, 8, 1, 0, 0, 0, 0, 0},
    [Floats] = {"A32B32G32R32F", D3DFMT_A32B32G32R32F, 16, 1, 0, 0, 0, 0, 0}
};

enum { ImageWidth = 4, ImageHeight = 3 };

// As A8R8G8B8 and as R5G6B5. The colors are those of wine.c, for which truncating, rounding and repeating
// bits all give the same.
static const DWORD swatches[ImageHeight][ImageWidth][2] = {
    {{0xffff0000, 0xf800}, {0xff00ff00, 0x07e0}, {0xff0000ff, 0x001f}, {0xffffffff, 0xffff}},
    {{0x40848208, 0x8401}, {0xff000000, 0x0000}, {0x80000000, 0x0000}, {0xfe000000, 0x0000}},
    {{0xc008207b, 0x090f}, {0x007b41ff, 0x7a1f}, {0xff42ff84, 0x47f0}, {0x7fff0442, 0xf828}}
};

// Red, green and blue of the same image in floats. No channel is negative, as HDR has no sign.
static const FLOAT lights[ImageHeight][ImageWidth][3] = {
    {{0.0f, 0.0f, 0.0f}, {1.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}},
    {{0.25f, 0.5f, 0.75f}, {1.5f, 3.0f, 6.0f}, {100.0f, 50.0f, 25.0f}, {1000.0f, 1.0f, 0.5f}},
    {{0.001f, 0.002f, 0.003f}, {0.9f, 0.1f, 0.4f}, {16.0f, 8.5f, 4.25f}, {0.125f, 64.0f, 2.0f}}
};

// The image for JPG: each channel has another slope, so that exchanged channels, flips and shifts show.
enum { SmoothWidth = 20, SmoothHeight = 16 };
static DWORD smooth(LONG x, LONG y)
{
    const LONG alpha = (x * 13 + y * 7) & 255; // to be ignored
    return (DWORD)alpha << 24 | (DWORD)(24 + 10 * x) << 16 | (DWORD)(210 - 8 * y) << 8 | (DWORD)(40 + 4 * x + 3 * y);
}

enum { Margin = 32, Padding = 12, SurfaceBytes = 2048, MaxLevels = 4 };

static struct Surface {
    IDirect3DSurface9 iface; // first, so that a pointer to it is one to the Surface
    enum Format format;
    LONG width, height, pitch, references;
    BOOL locked, misused;
    BYTE bytes[SurfaceBytes], before[SurfaceBytes]; // the first texel is at Margin
} levels[MaxLevels];

static struct Texture {
    IDirect3DTexture9 iface; // first, as above
    UINT levels;
    LONG references;
    BOOL misused;
} texture;

static UINT strayCalls; // of methods that a provider was not expected to need

static LONG blocksOf(LONG texels, enum Format format)
{
    const LONG side = (LONG)formats[format].block;
    return (texels + side - 1) / side;
}

static LONG mip(LONG size, UINT level) { return size >> level ? size >> level : 1; }

// Every channel of the float formats is finite.
static void setupSurface(struct Surface *s, enum Format format, LONG width, LONG height, UINT seed)
{
    const LONG unit = (LONG)formats[format].unit, rowBytes = blocksOf(width, format) * unit;
    s->format = format;
    s->width = width;
    s->height = height;
    s->pitch = rowBytes + Padding;
    s->references = 1;
    s->locked = s->misused = FALSE;
    memset(s->before, 0xcc, sizeof s->before);
    for (LONG y = 0; y < blocksOf(height, format); ++y) {
        BYTE *const row = s->before + Margin + y * s->pitch;
        for (LONG x = 0; x < rowBytes; ++x) row[x] = (BYTE)(x * 37 + y * 101 + (LONG)seed * 59 + 11);
        if (format == Halves)
            for (LONG x = 0; x < rowBytes / 2; ++x) {
                const WORD half = (WORD)(0x3000 + x * 0x35 + y * 0x111 + (LONG)seed * 0x400 + (x & 1) * 0x8000);
                memcpy(row + x * 2, &half, sizeof half);
            }
        if (format == Floats)
            for (LONG x = 0; x < rowBytes / 4; ++x) {
                const FLOAT value = (FLOAT)x * 0.37f - (FLOAT)y * 5.1f - 2.0f + (FLOAT)seed;
                memcpy(row + x * 4, &value, sizeof value);
            }
        // The first level of an image that decoders check
        if (format <= Rgb565 && width == ImageWidth && height == ImageHeight)
            for (LONG x = 0; x < width; ++x) memcpy(row + x * unit, &swatches[y][x][format == Rgb565], (SIZE_T)unit);
        if (format == Floats && width == ImageWidth && height == ImageHeight)
            for (LONG x = 0; x < width; ++x) memcpy(row + x * unit, lights[y][x], sizeof lights[y][x]);
        if (format <= Xrgb && width == SmoothWidth && height == SmoothHeight)
            for (LONG x = 0; x < width; ++x) {
                const DWORD color = smooth(x, y);
                memcpy(row + x * unit, &color, sizeof color);
            }
    }
    memcpy(s->bytes, s->before, sizeof s->bytes);
}

// The bytes of `rect` without padding, after `size` others in `out`. Returns the new size.
static UINT appendTexels(BYTE *out, UINT size, const struct Surface *s, const RECT *rect)
{
    const LONG side = (LONG)formats[s->format].block, unit = (LONG)formats[s->format].unit;
    const LONG rowBytes = blocksOf(rect->right - rect->left, s->format) * unit;
    for (LONG y = 0; y < blocksOf(rect->bottom - rect->top, s->format); ++y) {
        memcpy(out + size, s->before + Margin + (rect->top / side + y) * s->pitch + rect->left / side * unit,
               (SIZE_T)rowBytes);
        size += (UINT)rowBytes;
    }
    return size;
}

// --- fake objects ---------------------------------------------------------------------

// For any slot below: in the Win64 ABI the caller cleans up, whatever the arguments are.
static HRESULT WINAPI strayMethod(void)
{
    ++strayCalls;
    return E_NOTIMPL;
}
#define STRAY ((void *)strayMethod)

static HRESULT WINAPI surfaceQuery(IDirect3DSurface9 *iface, REFIID id, void **out)
{
    (void)iface, (void)id;
    ++strayCalls;
    *out = NULL;
    return E_NOINTERFACE;
}

static ULONG WINAPI surfaceAddRef(IDirect3DSurface9 *iface) { return (ULONG)++((struct Surface *)iface)->references; }

static ULONG WINAPI surfaceRelease(IDirect3DSurface9 *iface)
{
    struct Surface *const s = (struct Surface *)iface;
    if (s->references <= 1 || s->locked) s->misused = TRUE;
    return (ULONG)--s->references;
}

static HRESULT WINAPI surfaceDevice(IDirect3DSurface9 *iface, IDirect3DDevice9 **out)
{
    (void)iface;
    ++strayCalls;
    *out = NULL;
    return D3DERR_INVALIDCALL;
}

static D3DRESOURCETYPE WINAPI surfaceType(IDirect3DSurface9 *iface) { (void)iface; return D3DRTYPE_SURFACE; }

static void describe(const struct Surface *s, D3DSURFACE_DESC *out)
{
    *out = (D3DSURFACE_DESC){.Format = formats[s->format].format, .Type = D3DRTYPE_SURFACE, .Usage = 0,
                             .Pool = D3DPOOL_SYSTEMMEM, .MultiSampleType = D3DMULTISAMPLE_NONE,
                             .MultiSampleQuality = 0, .Width = (UINT)s->width, .Height = (UINT)s->height};
}

static HRESULT WINAPI surfaceDesc(IDirect3DSurface9 *iface, D3DSURFACE_DESC *out)
{
    describe((struct Surface *)iface, out);
    return D3D_OK;
}

static HRESULT WINAPI surfaceLock(IDirect3DSurface9 *iface, D3DLOCKED_RECT *out, const RECT *rect, DWORD flags)
{
    struct Surface *const s = (struct Surface *)iface;
    const LONG side = (LONG)formats[s->format].block, unit = (LONG)formats[s->format].unit;
    (void)flags;
    out->pBits = NULL;
    out->Pitch = 0;
    if (s->locked || (rect && (rect->left < 0 || rect->top < 0 || rect->left >= rect->right ||
                               rect->top >= rect->bottom || rect->right > s->width || rect->bottom > s->height ||
                               rect->left % side || rect->top % side))) {
        s->misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    s->locked = TRUE;
    out->Pitch = (INT)s->pitch;
    out->pBits = s->bytes + Margin + (rect ? rect->top / side * s->pitch + rect->left / side * unit : 0);
    return D3D_OK;
}

static HRESULT WINAPI surfaceUnlock(IDirect3DSurface9 *iface)
{
    struct Surface *const s = (struct Surface *)iface;
    if (!s->locked) s->misused = TRUE;
    s->locked = FALSE;
    return D3D_OK;
}

static const IDirect3DSurface9Vtbl surfaceMethods = {
    .QueryInterface = surfaceQuery, .AddRef = surfaceAddRef, .Release = surfaceRelease, .GetDevice = surfaceDevice,
    .SetPrivateData = STRAY, .GetPrivateData = STRAY, .FreePrivateData = STRAY, .SetPriority = STRAY,
    .GetPriority = STRAY, .PreLoad = STRAY, .GetType = surfaceType, .GetContainer = surfaceQuery,
    .GetDesc = surfaceDesc, .LockRect = surfaceLock, .UnlockRect = surfaceUnlock, .GetDC = STRAY, .ReleaseDC = STRAY
};

static HRESULT WINAPI textureQuery(IDirect3DTexture9 *iface, REFIID id, void **out)
{
    (void)iface, (void)id;
    ++strayCalls;
    *out = NULL;
    return E_NOINTERFACE;
}

static ULONG WINAPI textureAddRef(IDirect3DTexture9 *iface) { return (ULONG)++((struct Texture *)iface)->references; }

static ULONG WINAPI textureRelease(IDirect3DTexture9 *iface)
{
    struct Texture *const t = (struct Texture *)iface;
    if (t->references <= 1) t->misused = TRUE;
    return (ULONG)--t->references;
}

static HRESULT WINAPI textureDevice(IDirect3DTexture9 *iface, IDirect3DDevice9 **out)
{
    (void)iface;
    ++strayCalls;
    *out = NULL;
    return D3DERR_INVALIDCALL;
}

static D3DRESOURCETYPE WINAPI textureType(IDirect3DTexture9 *iface) { (void)iface; return D3DRTYPE_TEXTURE; }
static DWORD WINAPI textureLevels(IDirect3DTexture9 *iface) { return ((struct Texture *)iface)->levels; }

static struct Surface *levelOf(IDirect3DTexture9 *iface, UINT level)
{
    struct Texture *const t = (struct Texture *)iface;
    if (level < t->levels) return &levels[level];
    t->misused = TRUE;
    return NULL;
}

static HRESULT WINAPI textureDesc(IDirect3DTexture9 *iface, UINT level, D3DSURFACE_DESC *out)
{
    const struct Surface *const s = levelOf(iface, level);
    if (!s) return D3DERR_INVALIDCALL;
    describe(s, out);
    return D3D_OK;
}

static HRESULT WINAPI textureSurface(IDirect3DTexture9 *iface, UINT level, IDirect3DSurface9 **out)
{
    struct Surface *const s = levelOf(iface, level);
    *out = NULL;
    if (!s) return D3DERR_INVALIDCALL;
    ++s->references;
    *out = &s->iface;
    return D3D_OK;
}

static HRESULT WINAPI textureLock(IDirect3DTexture9 *iface, UINT level, D3DLOCKED_RECT *out, const RECT *rect,
                                  DWORD flags)
{
    struct Surface *const s = levelOf(iface, level);
    return s ? surfaceLock(&s->iface, out, rect, flags) : D3DERR_INVALIDCALL;
}

static HRESULT WINAPI textureUnlock(IDirect3DTexture9 *iface, UINT level)
{
    struct Surface *const s = levelOf(iface, level);
    return s ? surfaceUnlock(&s->iface) : D3DERR_INVALIDCALL;
}

static const IDirect3DTexture9Vtbl textureMethods = {
    .QueryInterface = textureQuery, .AddRef = textureAddRef, .Release = textureRelease, .GetDevice = textureDevice,
    .SetPrivateData = STRAY, .GetPrivateData = STRAY, .FreePrivateData = STRAY, .SetPriority = STRAY,
    .GetPriority = STRAY, .PreLoad = STRAY, .GetType = textureType, .SetLOD = STRAY, .GetLOD = STRAY,
    .GetLevelCount = textureLevels, .SetAutoGenFilterType = STRAY, .GetAutoGenFilterType = STRAY,
    .GenerateMipSubLevels = STRAY, .GetLevelDesc = textureDesc, .GetSurfaceLevel = textureSurface,
    .LockRect = textureLock, .UnlockRect = textureUnlock, .AddDirtyRect = STRAY
};

static void setupImage(enum Format format, LONG width, LONG height, UINT count)
{
    texture.iface.lpVtbl = &textureMethods;
    texture.levels = count;
    texture.references = 1;
    texture.misused = FALSE;
    for (UINT i = 0; i < count; ++i) {
        levels[i].iface.lpVtbl = &surfaceMethods;
        setupSurface(&levels[i], format, mip(width, i), mip(height, i), i);
    }
}

// Whether nothing is left locked, referenced or changed. Prints what is.
static BOOL settled(void)
{
    BOOL valid = texture.references == 1 && !texture.misused;
    if (!valid) printf("    texture: %ld references, misused %d\n", texture.references, texture.misused);
    for (UINT i = 0; i < texture.levels; ++i) {
        const struct Surface *const s = &levels[i];
        const BOOL changed = memcmp(s->bytes, s->before, sizeof s->bytes) != 0;
        if (s->references == 1 && !s->locked && !s->misused && !changed) continue;
        printf("    level %u: %ld references, locked %d, misused %d, changed %d\n", i, s->references, s->locked,
               s->misused, changed);
        valid = FALSE;
    }
    return valid;
}

// --- files ------------------------------------------------------------------------------

enum { StaleBytes = 0x10000, MaxFile = 0x20000 };
static BYTE data[MaxFile + 1]; // with a NUL after the file
static UINT dataSize;

// Read `path` to `data`. Returns FALSE if it is missing or too large.
static BOOL readFile(const char *path)
{
    DWORD got = 0;
    dataSize = 0;
    const HANDLE file = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (file == INVALID_HANDLE_VALUE) return FALSE;
    const DWORD size = GetFileSize(file, NULL);
    const BOOL valid = size <= MaxFile && ReadFile(file, data, size, &got, NULL) && got == size;
    CloseHandle(file);
    if (valid) dataSize = size;
    data[dataSize] = 0;
    return valid;
}

// A larger file that saving must replace, not only overwrite in part
static BOOL writeStale(const char *path)
{
    DWORD written = 0;
    memset(data, 0xee, StaleBytes);
    const HANDLE file = CreateFileA(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, 0, NULL);
    if (file == INVALID_HANDLE_VALUE) return FALSE;
    const BOOL valid = WriteFile(file, data, StaleBytes, &written, NULL) && written == StaleBytes;
    CloseHandle(file);
    return valid;
}

// Little-endian, and 0 past the end
static DWORD read32(UINT at)
{
    DWORD value = 0;
    for (UINT i = 0; i < 4 && at + i < dataSize; ++i) value |= (DWORD)data[at + i] << 8 * i;
    return value;
}
static DWORD read16(UINT at) { return read32(at) & 0xffff; }
static DWORD readBig32(UINT at) { return __builtin_bswap32(read32(at)); }

// --- decoders ---------------------------------------------------------------------------

enum { MaxPixels = SmoothWidth * SmoothHeight, MaxNotes = 320 };

struct Decoded {
    UINT width, height;
    BOOL alpha;            // whether the file has any
    DWORD pixels[MaxPixels]; // A8R8G8B8, from the top left
    FLOAT samples[MaxPixels][3]; // red, green and blue instead, for HDR and PFM
    char notes[MaxNotes];  // how it is encoded
};

// Each returns null or what is wrong.
typedef const char *Decode(const char *path, struct Decoded *out);

static BOOL fits(const struct Decoded *image)
{
    return image->width && image->height && image->width <= MaxPixels && image->height <= MaxPixels &&
           image->width * image->height <= MaxPixels;
}

// A channel, scaled to 8 bits
static DWORD channel(DWORD value, DWORD mask)
{
    if (!mask) return 0;
    const int shift = __builtin_ctz(mask);
    const unsigned long long max = mask >> shift;
    return (DWORD)((((value & mask) >> shift) * 255ull + max / 2) / max);
}

enum { BmpFileHeader = 14 };

// `base` is where the information header starts: BmpFileHeader, or 0 in a DIB, which has no file header.
static const char *readBitmap(UINT base, struct Decoded *out)
{
    if (dataSize < base + 40) return "no bitmap header";
    const UINT header = read32(base), bits = read16(base + 14), compression = read32(base + 16);
    const UINT start = base ? read32(10) : header + (header == 40 && compression == BI_BITFIELDS ? 12 : 0);
    const LONG height = (LONG)read32(base + 8);
    DWORD red = 0xff0000, green = 0xff00, blue = 0xff, alpha = 0;
    out->width = read32(base + 4);
    out->height = height < 0 ? 0u - (UINT)height : (UINT)height;
    snprintf(out->notes, MaxNotes, "%s, header %u, pixels at %u, %u bits, compression %u, %s", base ? "BMP" : "DIB",
             header, start, bits, compression, height < 0 ? "top-down" : "bottom-up");
    if (header < 40 || header > dataSize - base || !fits(out)) return "wrong BMP header size or dimensions";
    if (read16(base + 12) != 1) return "wrong number of BMP planes";
    if (bits == 16) red = 0x7c00, green = 0x3e0, blue = 0x1f;
    else if (bits != 24 && bits != 32) return "BMP bit depth that this test does not decode";
    if (compression == BI_BITFIELDS && bits != 24) {
        red = read32(base + 40);
        green = read32(base + 44);
        blue = read32(base + 48);
        if (header >= 56) alpha = read32(base + 52);
    } else if (compression != BI_RGB) return "BMP compression that this test does not decode";
    const UINT stride = (out->width * bits + 31) / 32 * 4;
    if (start < base + header || start > dataSize || stride * out->height > dataSize - start) return "truncated BMP";
    if (base && read32(2) != dataSize) return "BMP file size is not that in its header";
    if (dataSize - start - stride * out->height > 3) return "extra data after the BMP";

    out->alpha = alpha != 0;
    DWORD any = 0, all = 0xffffffff;
    for (UINT y = 0; y < out->height; ++y)
        for (UINT x = 0; x < out->width; ++x) {
            const UINT row = height < 0 ? y : out->height - 1 - y;
            const DWORD raw = read32(start + row * stride + x * bits / 8);
            const DWORD value = bits == 32 ? raw : raw & ((1u << bits) - 1);
            any |= value;
            all &= value;
            out->pixels[y * out->width + x] = (alpha ? channel(value, alpha) : 0xff) << 24 | channel(value, red) << 16 |
                                              channel(value, green) << 8 | channel(value, blue);
        }
    if (bits == 32 && !alpha) {
        const SIZE_T length = strlen(out->notes);
        snprintf(out->notes + length, MaxNotes - length, ", no alpha mask, fourth bytes %s",
                 !(any >> 24) ? "all 00" : all >> 24 == 0xff ? "all ff" : "vary");
    }
    return NULL;
}

static const char *decodeBmp(const char *path, struct Decoded *out)
{
    (void)path;
    return data[0] == 'B' && data[1] == 'M' ? readBitmap(BmpFileHeader, out) : "no BMP header";
}

static const char *decodeDib(const char *path, struct Decoded *out)
{
    (void)path;
    return readBitmap(0, out);
}

// Skip `text` at `*at`, if it is there.
static BOOL skipText(UINT *at, const char *text)
{
    const UINT length = (UINT)strlen(text);
    if (length > dataSize - *at || memcmp(data + *at, text, length)) return FALSE;
    *at += length;
    return TRUE;
}

// Read a decimal number of at most 5 digits.
static BOOL readNumber(UINT *at, UINT *value)
{
    const UINT first = *at;
    for (*value = 0; *at - first < 5 && data[*at] >= '0' && data[*at] <= '9'; ++*at)
        *value = *value * 10 + data[*at] - '0';
    return *at != first;
}

// Little-endian floats, from the bottom up
static const char *decodePfm(const char *path, struct Decoded *out)
{
    UINT at = 0;
    char *end;
    (void)path;
    if (!skipText(&at, "PF\n") || !readNumber(&at, &out->width) || !skipText(&at, " ") ||
        !readNumber(&at, &out->height) || !skipText(&at, "\n")) return "wrong PFM header";
    const double scale = strtod((const char *)data + at, &end);
    at = (UINT)((BYTE *)end - data);
    snprintf(out->notes, MaxNotes, "PFM, scale %g", scale);
    if (scale != -1.0 || !skipText(&at, "\n")) return "wrong PFM scale";
    if (!fits(out)) return "wrong PFM dimensions";
    if (dataSize - at != out->width * out->height * 12) return "wrong PFM size";
    for (UINT y = out->height; y-- > 0;) {
        memcpy(out->samples[y * out->width], data + at, out->width * 12);
        at += out->width * 12;
    }
    return NULL;
}

// Radiance RGBE, from the top down. Images this narrow have no run lengths by scanline.
static const char *decodeHdr(const char *path, struct Decoded *out)
{
    static const char format[] = "FORMAT=32-bit_rle_rgbe\n";
    BOOL known = FALSE;
    UINT at = 0;
    (void)path;
    if (!skipText(&at, "#?RADIANCE\n") && !skipText(&at, "#?RGBE\n")) return "no HDR signature";
    while (!skipText(&at, "\n")) {
        const char *const line = (const char *)data + at, *const end = strchr(line, '\n');
        if (!end) return "HDR header without an end";
        if (!strncmp(line, format, sizeof format - 1)) known = TRUE;
        at += (UINT)(end - line) + 1;
    }
    if (!known) return "HDR header without the RGBE format";
    if (!skipText(&at, "-Y ") || !readNumber(&at, &out->height) || !skipText(&at, " +X ") ||
        !readNumber(&at, &out->width) || !skipText(&at, "\n")) return "wrong HDR resolution or orientation";
    snprintf(out->notes, MaxNotes, "HDR, RGBE, top-down");
    if (!fits(out)) return "wrong HDR dimensions";
    if (dataSize - at != out->width * out->height * 4) return "wrong HDR size";
    for (UINT i = 0; i < out->width * out->height; ++i, at += 4) {
        if (data[at] == 1 && data[at + 1] == 1 && data[at + 2] == 1) return "HDR pixel that is a run";
        for (UINT j = 0; j < 3; ++j)
            out->samples[i][j] = data[at + 3] ? ldexpf((FLOAT)data[at + j], data[at + 3] - 136) : 0.0f;
    }
    return NULL;
}

// Local, so that no GUID library is needed
static const GUID factoryClass = {0xcacaf262, 0x9370, 0x4615, {0xa1, 0x3b, 0x9f, 0x55, 0x39, 0xda, 0x4c, 0x0a}};
static const GUID factoryId = {0xec5ec8a9, 0xc395, 0x4314, {0x9c, 0x77, 0x54, 0xd7, 0xa9, 0x35, 0xff, 0x70}};
static const GUID bgraFormat = {0x6fddc324, 0x4e03, 0x4bfe, {0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x0f}};

static HRESULT readWithWic(const char *path, struct Decoded *out)
{
    IWICImagingFactory *factory = NULL;
    IWICBitmapDecoder *decoder = NULL;
    IWICBitmapFrameDecode *frame = NULL;
    IWICFormatConverter *converter = NULL;
    WCHAR wide[MAX_PATH];
    if (!MultiByteToWideChar(CP_ACP, 0, path, -1, wide, MAX_PATH)) return E_INVALIDARG;
    HRESULT hr = CoCreateInstance(&factoryClass, NULL, CLSCTX_INPROC_SERVER, &factoryId, (void **)&factory);
    if (SUCCEEDED(hr))
        hr = IWICImagingFactory_CreateDecoderFromFilename(factory, wide, NULL, GENERIC_READ,
                                                          WICDecodeMetadataCacheOnDemand, &decoder);
    if (SUCCEEDED(hr)) hr = IWICBitmapDecoder_GetFrame(decoder, 0, &frame);
    if (SUCCEEDED(hr)) hr = IWICImagingFactory_CreateFormatConverter(factory, &converter);
    if (SUCCEEDED(hr))
        hr = IWICFormatConverter_Initialize(converter, (IWICBitmapSource *)frame, &bgraFormat,
                                            WICBitmapDitherTypeNone, NULL, 0.0, WICBitmapPaletteTypeCustom);
    if (SUCCEEDED(hr)) hr = IWICFormatConverter_GetSize(converter, &out->width, &out->height);
    if (SUCCEEDED(hr) && !fits(out)) hr = E_FAIL;
    if (SUCCEEDED(hr))
        hr = IWICFormatConverter_CopyPixels(converter, NULL, out->width * 4, out->width * out->height * 4,
                                            (BYTE *)out->pixels);
    if (converter) IWICFormatConverter_Release(converter);
    if (frame) IWICBitmapFrameDecode_Release(frame);
    if (decoder) IWICBitmapDecoder_Release(decoder);
    if (factory) IWICImagingFactory_Release(factory);
    return hr;
}

static const char *decodeWithWic(const char *path, struct Decoded *out)
{
    static char problem[64];
    // COM is only initialized here, so that a provider that relies on its caller for that fails.
    HRESULT hr = CoInitializeEx(NULL, COINIT_APARTMENTTHREADED);
    if (SUCCEEDED(hr)) {
        hr = readWithWic(path, out);
        CoUninitialize();
    }
    if (SUCCEEDED(hr)) return NULL;
    snprintf(problem, sizeof problem, "WIC cannot decode the file, result %08lx", (unsigned long)hr);
    return problem;
}

// Only baseline JPEG with 8 bits and three components
static const char *decodeJpeg(const char *path, struct Decoded *out)
{
    BOOL baseline = FALSE;
    UINT at = 2;
    if (dataSize < 4 || data[0] != 0xff || data[1] != 0xd8) return "no JPEG header";
    if (data[dataSize - 2] != 0xff || data[dataSize - 1] != 0xd9) return "JPEG without an end";
    for (UINT marker = 0; marker != 0xda;) { // up to the scan
        if (dataSize - at < 4 || data[at] != 0xff) return "wrong JPEG segment";
        marker = data[at + 1];
        const UINT length = (UINT)data[at + 2] << 8 | data[at + 3];
        if (length < 2 || length > dataSize - at - 2) return "truncated JPEG segment";
        if (marker == 0xc0) {
            if (length != 17 || data[at + 4] != 8 || data[at + 9] != 3) return "JPEG frame is not 8-bit color";
            snprintf(out->notes, MaxNotes, "JPEG, baseline, sampling %02x %02x %02x", data[at + 11], data[at + 14],
                     data[at + 17]);
            baseline = TRUE;
        }
        at += 2 + length;
    }
    return baseline ? decodeWithWic(path, out) : "JPEG is not baseline";
}

static const char *decodePng(const char *path, struct Decoded *out)
{
    static const BYTE signature[] = {0x89, 'P', 'N', 'G', '\r', '\n', 0x1a, '\n'};
    if (dataSize < 33 || memcmp(data, signature, sizeof signature) || memcmp(data + 12, "IHDR", 4))
        return "no PNG header";
    const UINT type = data[25];
    snprintf(out->notes, MaxNotes, "PNG, %u bits, color type %u, interlace %u", data[24], type, data[28]);
    out->alpha = type == 4 || type == 6;
    UINT at = sizeof signature;
    for (BOOL ended = FALSE; !ended;) {
        if (dataSize - at < 12) return "PNG without an end";
        const UINT length = readBig32(at);
        if (length > dataSize - at - 12) return "truncated PNG chunk";
        if (!memcmp(data + at + 4, "tRNS", 4)) out->alpha = TRUE;
        ended = !memcmp(data + at + 4, "IEND", 4);
        at += 12 + length;
    }
    return at == dataSize ? decodeWithWic(path, out) : "extra data after the PNG";
}

// --- cases --------------------------------------------------------------------------------

static const RECT cut = {1, 1, 4, 3};       // of 4x3
static const RECT cutBlocks = {4, 0, 8, 8}; // of 8x8
static const RECT cutSmooth = {3, 2, 16, 13}; // 13x11 of 20x16, so that JPG has incomplete blocks at both edges

enum { Required = FALSE, Optional = TRUE };

static const struct Case {
    BOOL texture;
    D3DXIMAGE_FILEFORMAT file;
    enum Format format;
    LONG width, height;
    UINT levels;
    const RECT *rect;
    BOOL optional; // for Wine only, see the top of this file
} cases[] = {
    {FALSE, D3DXIFF_DDS, Argb, 4, 3, 1, NULL, Required},
    {FALSE, D3DXIFF_DDS, Xrgb, 4, 3, 1, NULL, Required},
    {FALSE, D3DXIFF_DDS, Rgb565, 4, 3, 1, NULL, Required},
    // Wine 9 has no FourCC formats: d3dformat_to_dds_pixel_format in its dlls/d3dx9_36/surface.c only finds those
    // with masks, in rgb_pixel_formats, and returns E_NOTIMPL for others.
    {FALSE, D3DXIFF_DDS, Dxt1, 8, 8, 1, NULL, Optional},
    {FALSE, D3DXIFF_DDS, Dxt5, 8, 8, 1, NULL, Optional},
    {FALSE, D3DXIFF_DDS, Halves, 4, 3, 1, NULL, Optional},
    {FALSE, D3DXIFF_DDS, Floats, 4, 3, 1, NULL, Optional},
    {FALSE, D3DXIFF_DDS, Argb, 4, 3, 1, &cut, Optional},
    {FALSE, D3DXIFF_DDS, Dxt1, 8, 8, 1, &cutBlocks, Optional},
    // The last levels of DXT1 are smaller than a block.
    {TRUE, D3DXIFF_DDS, Argb, 8, 4, 4, NULL, Optional},
    {TRUE, D3DXIFF_DDS, Dxt1, 8, 8, 4, NULL, Optional},
    {TRUE, D3DXIFF_DDS, Halves, 4, 2, 3, NULL, Optional},

    {FALSE, D3DXIFF_BMP, Argb, 4, 3, 1, NULL, Required},
    {FALSE, D3DXIFF_BMP, Argb, 4, 3, 1, &cut, Required},
    {FALSE, D3DXIFF_BMP, Xrgb, 4, 3, 1, NULL, Required},
    {FALSE, D3DXIFF_BMP, Rgb565, 4, 3, 1, &cut, Required},
    {TRUE, D3DXIFF_BMP, Argb, 4, 3, 3, NULL, Required}, // the first level
    {FALSE, D3DXIFF_PNG, Argb, 4, 3, 1, NULL, Required},
    {FALSE, D3DXIFF_PNG, Argb, 4, 3, 1, &cut, Required},
    {FALSE, D3DXIFF_PNG, Xrgb, 4, 3, 1, NULL, Required},
    {FALSE, D3DXIFF_PNG, Rgb565, 4, 3, 1, &cut, Required},
    {TRUE, D3DXIFF_PNG, Argb, 4, 3, 3, NULL, Required},
    {FALSE, D3DXIFF_DIB, Argb, 4, 3, 1, NULL, Required},
    {FALSE, D3DXIFF_DIB, Argb, 4, 3, 1, &cut, Required},
    {TRUE, D3DXIFF_DIB, Xrgb, 4, 3, 3, NULL, Required},
    {FALSE, D3DXIFF_JPG, Argb, SmoothWidth, SmoothHeight, 1, NULL, Required},
    {FALSE, D3DXIFF_JPG, Argb, SmoothWidth, SmoothHeight, 1, &cutSmooth, Required},
    {FALSE, D3DXIFF_JPG, Xrgb, SmoothWidth, SmoothHeight, 1, &cutSmooth, Required},
    {TRUE, D3DXIFF_JPG, Argb, SmoothWidth, SmoothHeight, 3, NULL, Required},

    {FALSE, D3DXIFF_HDR, Floats, 4, 3, 1, NULL, Optional},
    {FALSE, D3DXIFF_HDR, Floats, 4, 3, 1, &cut, Optional},
    {FALSE, D3DXIFF_HDR, Argb, 4, 3, 1, NULL, Optional},
    {TRUE, D3DXIFF_HDR, Floats, 4, 3, 3, NULL, Optional},
    {FALSE, D3DXIFF_PFM, Floats, 4, 3, 1, NULL, Optional},
    {FALSE, D3DXIFF_PFM, Floats, 4, 3, 1, &cut, Optional},
    {FALSE, D3DXIFF_PFM, Argb, 4, 3, 1, NULL, Optional},
    {TRUE, D3DXIFF_PFM, Floats, 4, 3, 3, NULL, Optional}
};

static const char *const fileNames[] = {"BMP", "JPG", "TGA", "PNG", "DDS", "PPM", "DIB", "HDR", "PFM"};

#define WRONG(...) do { printf("    " __VA_ARGS__); printf("\n"); valid = FALSE; } while (0)

enum { DdsHeader = 128 };

static BOOL checkDds(const struct Case *c, const RECT *rect, char *notes)
{
    static BYTE expected[MaxLevels * SurfaceBytes];
    const LONG width = rect->right - rect->left, height = rect->bottom - rect->top;
    const enum Format format = c->format;
    BOOL valid = TRUE;
    UINT size = appendTexels(expected, 0, &levels[0], rect);
    const UINT firstSize = size, rowBytes = (UINT)blocksOf(width, format) * formats[format].unit;
    for (UINT i = 1; i < c->levels; ++i) {
        const RECT all = {0, 0, levels[i].width, levels[i].height};
        size = appendTexels(expected, size, &levels[i], &all);
    }

    if (dataSize < DdsHeader || read32(0) != MAKEFOURCC('D', 'D', 'S', ' ')) {
        WRONG("no DDS header");
        return FALSE;
    }
    const DWORD flags = read32(8), pitch = read32(20), mips = read32(28), pixelFlags = read32(80), caps = read32(108);
    snprintf(notes, MaxNotes, "DDS, flags %lx, pitch %lu, depth %lu, mips %lu, pixel flags %lx, FourCC %lx, %lu bits, "
             "masks %lx %lx %lx %lx, caps %lx %lx", flags, pitch, read32(24), mips, pixelFlags, read32(84), read32(88),
             read32(92), read32(96), read32(100), read32(104), caps, read32(112));

    if (read32(4) != 124 || read32(76) != 32) WRONG("DDS structure sizes are %lu and %lu", read32(4), read32(76));
    if ((flags & 0x1007) != 0x1007) WRONG("DDS flags lack caps, height, width or pixel format");
    if (read32(16) != (DWORD)width || read32(12) != (DWORD)height)
        WRONG("DDS is %lux%lu, expected %ldx%ld", read32(16), read32(12), width, height);
    if (flags & 0x8 && pitch != rowBytes) WRONG("DDS pitch is %lu, expected %u", pitch, rowBytes);
    if (flags & 0x80000 && pitch != firstSize) WRONG("DDS linear size is %lu, expected %u", pitch, firstSize);
    if (!(caps & 0x1000)) WRONG("DDS caps lack TEXTURE");
    if (read32(112)) WRONG("DDS claims to be a cube or volume");
    if (c->levels > 1) {
        if (!(flags & 0x20000) || mips != c->levels) WRONG("DDS has %lu mips, expected %u and their flag", mips, c->levels);
        if ((caps & 0x400008) != 0x400008) WRONG("DDS caps lack COMPLEX or MIPMAP");
    } else if (mips > 1) WRONG("DDS has %lu mips, expected 1", mips);

    if (!formats[format].red) {
        if (!(pixelFlags & 0x4) || read32(84) != (DWORD)formats[format].format)
            WRONG("DDS FourCC is not that of %s", formats[format].name);
    } else {
        const DWORD alpha = pixelFlags & 0x1 ? read32(104) : 0;
        if (pixelFlags & 0x4 || !(pixelFlags & 0x40) || read32(88) != formats[format].unit * 8 ||
            read32(92) != formats[format].red || read32(96) != formats[format].green ||
            read32(100) != formats[format].blue || alpha != formats[format].alpha)
            WRONG("DDS pixel format is not %s", formats[format].name);
    }

    if (dataSize != DdsHeader + size) {
        WRONG("DDS has %u bytes, expected %u", dataSize, DdsHeader + size);
        return FALSE;
    }
    UINT different = 0, first = 0;
    for (UINT i = 0; i < size; ++i)
        if ((data[DdsHeader + i] ^ expected[i]) & ~(formats[format].unused >> i % 4 * 8) & 0xff && !different++) first = i;
    if (different) WRONG("DDS data: %u of %u bytes are wrong, the first at %u is %02x, expected %02x", different, size,
                         first, data[DdsHeader + first], expected[first]);
    return valid;
}

// A8R8G8B8 as Wine saves it: a BITMAPV4HEADER with all four masks, directly followed by the pixels
static BOOL checkAlphaHeader(UINT base)
{
    BOOL valid = TRUE;
    if (read32(base) != 108 || read16(base + 14) != 32 || read32(base + 16) != BI_BITFIELDS ||
        (base && read32(10) != 122)) WRONG("not a BITMAPV4HEADER with 32 bits, BI_BITFIELDS and the pixels after it");
    if (read32(base + 40) != 0xff0000 || read32(base + 44) != 0xff00 || read32(base + 48) != 0xff ||
        read32(base + 52) != 0xff000000)
        WRONG("masks are %08lx %08lx %08lx %08lx", read32(base + 40), read32(base + 44), read32(base + 48),
              read32(base + 52));
    return valid;
}

// JPG: a shift by one texel changes red or green by 8 or more on average, which is above the bound.
static BOOL checkSmooth(const struct Decoded *image, const RECT *rect)
{
    enum { MostError = 24, MeanError = 6 };
    static const char *const channels[] = {"blue", "green", "red"};
    const UINT count = image->width * image->height;
    BOOL valid = TRUE;
    for (UINT i = 0; i < COUNT(channels); ++i) {
        UINT sum = 0, most = 0, worst = 0;
        for (UINT j = 0; j < count; ++j) {
            const DWORD expected = smooth(rect->left + (LONG)(j % image->width), rect->top + (LONG)(j / image->width));
            const int difference = (int)(image->pixels[j] >> i * 8 & 255) - (int)(expected >> i * 8 & 255);
            const UINT error = (UINT)abs(difference);
            sum += error;
            if (error > most) most = error, worst = j;
        }
        if (most > MostError || sum > MeanError * count)
            WRONG("%s is off by %u at x %u, y %u, and by %u / %u on average", channels[i], most, worst % image->width,
                  worst / image->width, sum, count);
    }
    return valid;
}

// PFM keeps floats exactly. HDR has 8 bits for the brightest channel, which the others share the exponent of.
static BOOL checkSamples(const struct Case *c, const struct Decoded *image, const RECT *rect)
{
    BOOL valid = TRUE;
    for (UINT y = 0; y < image->height; ++y)
        for (UINT x = 0; x < image->width; ++x) {
            const LONG column = rect->left + (LONG)x, row = rect->top + (LONG)y;
            const FLOAT *const found = image->samples[y * image->width + x];
            FLOAT expected[3], brightest = 0.0f;
            for (UINT i = 0; i < 3; ++i) {
                expected[i] = c->format == Floats ? lights[row][column][i]
                                                  : (FLOAT)(swatches[row][column][0] >> (16 - i * 8) & 255) / 255.0f;
                if (expected[i] > brightest) brightest = expected[i];
            }
            const FLOAT bound = c->file == D3DXIFF_HDR ? brightest / 128.0f : c->format == Floats ? 0.0f : 1e-6f;
            for (UINT i = 0; i < 3; ++i)
                if (!(fabsf(found[i] - expected[i]) <= bound)) // also if it is NaN
                    WRONG("x %u, y %u, channel %u: %.9g, expected %.9g", x, y, i, found[i], expected[i]);
        }
    return valid;
}

static BOOL checkImage(const struct Case *c, const RECT *rect, const char *path, char *notes)
{
    static struct Decoded image;
    static Decode *const decoders[] = {
        [D3DXIFF_BMP] = decodeBmp, [D3DXIFF_JPG] = decodeJpeg, [D3DXIFF_PNG] = decodePng, [D3DXIFF_DIB] = decodeDib,
        [D3DXIFF_HDR] = decodeHdr, [D3DXIFF_PFM] = decodePfm
    };
    Decode *const decode = decoders[c->file];
    const UINT width = (UINT)(rect->right - rect->left), height = (UINT)(rect->bottom - rect->top);
    BOOL valid = TRUE;
    memset(&image, 0, sizeof image);
    const char *const problem = decode(path, &image);
    memcpy(notes, image.notes, MaxNotes);
    if (problem) {
        WRONG("%s", problem);
        return FALSE;
    }
    if (image.width != width || image.height != height) {
        WRONG("the image is %ux%u, expected %ux%u", image.width, image.height, width, height);
        return FALSE;
    }
    if (c->file == D3DXIFF_JPG) return checkSmooth(&image, rect);
    if (c->file == D3DXIFF_HDR || c->file == D3DXIFF_PFM) return checkSamples(c, &image, rect);
    if (c->format == Argb && !image.alpha) WRONG("alpha is lost");
    if (c->format == Argb && c->file != D3DXIFF_PNG && !checkAlphaHeader(c->file == D3DXIFF_BMP ? BmpFileHeader : 0))
        valid = FALSE;
    const DWORD mask = image.alpha ? 0xffffffff : 0x00ffffff;
    for (UINT y = 0; y < height; ++y)
        for (UINT x = 0; x < width; ++x) {
            const DWORD color = swatches[rect->top + (LONG)y][rect->left + (LONG)x][0];
            const DWORD expected = c->format == Argb ? color : color | 0xff000000;
            const DWORD found = image.pixels[y * width + x];
            if ((expected ^ found) & mask)
                WRONG("x %u, y %u: ARGB %08lx, expected %08lx in the bits %08lx", x, y, found, expected, mask);
        }
    return valid;
}

enum Outcome { Bad, NotImplemented, Good };

static enum Outcome tryCase(UINT index, int provider, char *notes)
{
    const struct Case *const c = &cases[index];
    char path[64];
    notes[0] = 0;
    snprintf(path, sizeof path, "%s-%u.bin", names[provider], index);
    setupImage(c->format, c->width, c->height, c->levels);
    if (!writeStale(path)) {
        printf("  %s: cannot write %s (error %lu)\n", names[provider], path, GetLastError());
        return Bad;
    }
    const HRESULT hr = c->texture
        ? saveTexture[provider](path, c->file, (IDirect3DBaseTexture9 *)&texture.iface, NULL)
        : saveSurface[provider](path, c->file, &levels[0].iface, NULL, c->rect);
    printf("  %s: result %08lx\n", names[provider], (unsigned long)hr);
    BOOL valid = settled();
    if (hr == E_NOTIMPL) return valid ? NotImplemented : Bad;
    if (hr != D3D_OK) return Bad;
    if (!readFile(path)) {
        printf("    cannot read the file, or it is too large\n");
        return Bad;
    }
    const RECT all = {0, 0, c->width, c->height}, *const rect = c->rect ? c->rect : &all;
    if (!(c->file == D3DXIFF_DDS ? checkDds(c, rect, notes) : checkImage(c, rect, path, notes))) valid = FALSE;
    printf("    %u bytes: %s\n", dataSize, notes);
    return valid ? Good : Bad;
}

static UINT runCases(void)
{
    UINT wrong = 0, missing = 0, encodings = 0;
    for (UINT i = 0; i < COUNT(cases); ++i) {
        static char notes[MaxProviders][MaxNotes];
        const struct Case *const c = &cases[i];
        enum Outcome outcomes[MaxProviders] = {Bad, Bad};
        printf("%s of %s %s %ldx%ld, %u levels%s\n", fileNames[c->file], c->texture ? "texture" : "surface",
               formats[c->format].name, c->width, c->height, c->levels, c->rect ? ", cropped" : "");
        for (int j = 0; j < providers; ++j) {
            outcomes[j] = tryCase(i, j, notes[j]);
            const BOOL refused = outcomes[j] == NotImplemented && j == Wine && c->optional;
            if (refused) {
                ++missing;
                printf("    known difference: wine has not implemented this\n");
            } else if (outcomes[j] != Good) {
                ++wrong;
                printf("    UNEXPECTED\n");
            }
        }
        if (providers > Ours && outcomes[Wine] == Good && outcomes[Ours] == Good && strcmp(notes[Wine], notes[Ours])) {
            ++encodings;
            printf("  encoding differs, contents are right\n");
        }
    }
    printf("saves: %u cases, %u not implemented by wine, %u encoded differently, %u unexpected results\n",
           (UINT)COUNT(cases), missing, encodings, wrong);
    return wrong;
}

// --- arguments ------------------------------------------------------------------------------

static const RECT inverted = {3, 0, 1, 2}, negative = {-1, 0, 2, 2}, outside = {0, 0, 5, 3}, empty = {1, 1, 1, 1};

// A file must exist after success, and only then.
enum Rule {
    Invalid,     // D3DERR_INVALIDCALL
    Unsupported, // E_NOTIMPL
    NoDirectory, // ERROR_PATH_NOT_FOUND as an HRESULT
    // From here on, Wine 9 differs:
    EmptyBmp,    // Ours: D3DERR_INVALIDCALL. Wine: success, and 64 bytes that are no image.
    EmptyDds,    // Ours: D3DERR_INVALIDCALL. Wine: E_NOTIMPL.
    Converts     // Ours: success and the right pixels. Wine: E_NOTIMPL, or the same as ours if it is newer.
};

static const struct Probe {
    const char *name;
    enum Rule rule;
    BOOL texture, null;   // which function, and whether to pass a null object
    const char *path;     // "" for one that can be written
    int file;
    enum Format format;
    const RECT *rect;
} probes[] = {
    {"surface, null path", Invalid, FALSE, FALSE, NULL, D3DXIFF_BMP, Argb, NULL},
    {"texture, null path", Invalid, TRUE, FALSE, NULL, D3DXIFF_BMP, Argb, NULL},
    {"null surface", Invalid, FALSE, TRUE, "", D3DXIFF_BMP, Argb, NULL},
    {"null texture", Invalid, TRUE, TRUE, "", D3DXIFF_BMP, Argb, NULL},
    {"surface, file format 99", Invalid, FALSE, FALSE, "", 99, Argb, NULL},
    {"texture, file format 99", Invalid, TRUE, FALSE, "", 99, Argb, NULL},
    {"inverted rectangle", Invalid, FALSE, FALSE, "", D3DXIFF_BMP, Argb, &inverted},
    {"negative rectangle", Invalid, FALSE, FALSE, "", D3DXIFF_BMP, Argb, &negative},
    {"rectangle outside", Invalid, FALSE, FALSE, "", D3DXIFF_BMP, Argb, &outside},
    {"surface, TGA", Unsupported, FALSE, FALSE, "", D3DXIFF_TGA, Argb, NULL},
    {"texture, TGA", Unsupported, TRUE, FALSE, "", D3DXIFF_TGA, Argb, NULL},
    {"surface, PPM", Unsupported, FALSE, FALSE, "", D3DXIFF_PPM, Argb, NULL},
    {"texture, PPM", Unsupported, TRUE, FALSE, "", D3DXIFF_PPM, Argb, NULL},
    {"surface, missing directory", NoDirectory, FALSE, FALSE, "missing\\file.bmp", D3DXIFF_BMP, Argb, NULL},
    {"texture, missing directory", NoDirectory, TRUE, FALSE, "missing\\file.bmp", D3DXIFF_BMP, Argb, NULL},
    {"empty rectangle, BMP", EmptyBmp, FALSE, FALSE, "", D3DXIFF_BMP, Argb, &empty},
    {"empty rectangle, DDS", EmptyDds, FALSE, FALSE, "", D3DXIFF_DDS, Argb, &empty},
    {"PNG of floats", Converts, FALSE, FALSE, "", D3DXIFF_PNG, Floats, NULL},
    {"BMP of halves", Converts, FALSE, FALSE, "", D3DXIFF_BMP, Halves, NULL}
};

static HRESULT expectedResult(enum Rule rule, int provider)
{
    switch (rule) {
    case Unsupported: return E_NOTIMPL;
    case NoDirectory: return HRESULT_FROM_WIN32(ERROR_PATH_NOT_FOUND);
    case EmptyBmp: return provider == Wine ? D3D_OK : D3DERR_INVALIDCALL;
    case EmptyDds: return provider == Wine ? E_NOTIMPL : D3DERR_INVALIDCALL;
    case Converts: return provider == Wine ? E_NOTIMPL : D3D_OK;
    default: return D3DERR_INVALIDCALL;
    }
}

// Red, green, blue or alpha that was saved, from Halves or Floats. No half is subnormal, infinite or NaN.
static double savedChannel(UINT x, UINT y, UINT i)
{
    const struct Surface *const s = &levels[0];
    const BYTE *const texel = s->before + Margin + (LONG)y * s->pitch + x * formats[s->format].unit;
    if (s->format == Floats) {
        FLOAT value;
        memcpy(&value, texel + i * 4, sizeof value);
        return value;
    }
    WORD half;
    memcpy(&half, texel + i * 2, sizeof half);
    const double value = ldexp((half & 0x3ff) | 0x400, (half >> 10 & 31) - 25);
    return half & 0x8000 ? -value : value;
}

// The file in `data` must have all channels clamped to 0 .. 1 and rounded to 8 bits. Wine may be off by one, as
// arithmetic in floats is: 0.9f * 255 is just below 229.5.
static BOOL checkConverted(const struct Probe *p, int provider, const char *path)
{
    static struct Decoded image;
    static const UINT shifts[] = {16, 8, 0, 24};
    const int bound = provider == Wine ? 1 : 0;
    BOOL valid = TRUE;
    memset(&image, 0, sizeof image);
    const char *const problem = p->file == D3DXIFF_PNG ? decodePng(path, &image) : decodeBmp(path, &image);
    if (problem) {
        WRONG("%s", problem);
        return FALSE;
    }
    if (image.width != ImageWidth || image.height != ImageHeight) {
        WRONG("the image is %ux%u, expected %dx%d", image.width, image.height, ImageWidth, ImageHeight);
        return FALSE;
    }
    if (!image.alpha) WRONG("alpha is lost");
    for (UINT y = 0; y < image.height; ++y)
        for (UINT x = 0; x < image.width; ++x)
            for (UINT i = 0; i < COUNT(shifts); ++i) {
                const double value = savedChannel(x, y, i);
                const int expected = value <= 0.0 ? 0 : value >= 1.0 ? 255 : (int)(value * 255.0 + 0.5);
                const int found = (int)(image.pixels[y * image.width + x] >> shifts[i] & 255);
                if (abs(found - expected) > bound)
                    WRONG("x %u, y %u, channel %u: %d, expected %d", x, y, i, found, expected);
            }
    return valid;
}

static BOOL tryProbe(UINT index, int provider, HRESULT *result)
{
    const struct Probe *const p = &probes[index];
    const D3DXIMAGE_FILEFORMAT file = (D3DXIMAGE_FILEFORMAT)p->file;
    char own[64];
    snprintf(own, sizeof own, "%s-probe-%u.bin", names[provider], index);
    const char *const path = p->path && !*p->path ? own : p->path;
    setupImage(p->format, ImageWidth, ImageHeight, 1);
    const HRESULT hr = *result = p->texture
        ? saveTexture[provider](path, file, p->null ? NULL : (IDirect3DBaseTexture9 *)&texture.iface, NULL)
        : saveSurface[provider](path, file, p->null ? NULL : &levels[0].iface, NULL, p->rect);
    const BOOL exists = path && readFile(path);
    printf("  %s: result %08lx, ", names[provider], (unsigned long)hr);
    if (exists) {
        printf("%u bytes:", dataSize);
        for (UINT i = 0; i < 16 && i < dataSize; ++i) printf(" %02x", data[i]);
        printf("\n");
    } else printf("no file\n");

    BOOL valid = settled();
    const HRESULT expected = expectedResult(p->rule, provider);
    const BOOL newer = provider == Wine && p->rule == Converts && hr == D3D_OK;
    if (hr != expected && !newer) WRONG("expected %08lx", (unsigned long)expected);
    if (hr != D3D_OK && exists) WRONG("expected no file");
    if (hr == D3D_OK && !exists) WRONG("success without a file");
    if (hr == D3D_OK && exists && p->rule == Converts && !checkConverted(p, provider, path)) valid = FALSE;
    if (provider == Wine && p->rule == EmptyBmp && exists) {
        static struct Decoded image;
        if (dataSize != 64 || !decodeBmp(path, &image)) WRONG("expected 64 bytes that are no image");
    }
    if (valid && provider == Wine && p->rule >= EmptyBmp && !newer)
        printf("    known difference: %s\n", p->rule == EmptyBmp ? "wine 9 writes 64 bytes that are no image"
                                             : p->rule == EmptyDds ? "wine 9 returns E_NOTIMPL, not D3DERR_INVALIDCALL"
                                                                   : "wine 9 has not implemented this");
    return valid;
}

static UINT runProbes(void)
{
    static const char *const rules[] = {
        [Invalid] = "must be invalid", [Unsupported] = "must not be implemented", [NoDirectory] = "must find no path",
        [EmptyBmp] = "must be invalid", [EmptyDds] = "must be invalid", [Converts] = "must be converted"
    };
    UINT wrong = 0, results = 0;
    for (UINT i = 0; i < COUNT(probes); ++i) {
        HRESULT found[MaxProviders] = {D3D_OK, D3D_OK};
        printf("%s, %s\n", probes[i].name, rules[probes[i].rule]);
        for (int j = 0; j < providers; ++j)
            if (!tryProbe(i, j, &found[j])) {
                ++wrong;
                printf("    UNEXPECTED\n");
            }
        if (providers > Ours && found[Wine] != found[Ours]) {
            ++results;
            printf("  results differ\n");
        }
    }
    printf("arguments: %u probes, %u with different results, %u unexpected results\n", (UINT)COUNT(probes), results,
           wrong);
    return wrong;
}

int main(int argc, char **argv)
{
    // Keep the diagnostics if a provider crashes.
    setvbuf(stdout, NULL, _IONBF, 0);
    if (argc == 2 && !strcmp(argv[1], "--oracle")) providers = Ours; // only those before it
    else if (argc != 1) {
        printf("usage: save.exe [--oracle]\n");
        return 2;
    }
    const int refused = findProviders();
    if (refused) return refused;
    const UINT wrong = runCases() + runProbes();
    if (strayCalls) printf("fakes: %u calls of methods that are only stubs\n", strayCalls);
    if (wrong) {
        printf("FAIL: %u unexpected results, see above\n", wrong);
        return 1;
    }
    printf(providers > Ours ? "PASS: ours is as expected, and wine is too except for the known differences above\n"
                            : "PASS: wine is as expected except for the known differences above; ours was NOT tested\n");
    return 0;
}
