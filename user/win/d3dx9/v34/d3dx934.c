// d3dx9_34.dll: only the fourteen exports in d3dx9_34.def, and D3DXCompileShader if build.sh is given
// --compile. D3dx934.fs parses shaders, adjusts texture requests and stores texels; this file is the
// Win64 ABI, the calls to Direct3D and to the fill callback, and ID3DXBuffer. D3DXDisassembleShader is
// in disassembly.c and Disassembly.fs. Loading surfaces and filtering textures are in surfaces.c and
// Surfaces.fs. D3DXGetShaderConstantTable is in constants.c and Constants.fs. Saving surfaces and
// textures is in save.c, SaveJpeg.fs and Save.fs. D3DXCompileShader is in compile.c.
//
// The DLL has no entry point. By default it has no state of its own either, and imports only the
// functions in kernel32.def: those of the process heap, and those that save.c writes files with. With
// --compile it also contains vkd3d-shader, which has static data and imports msvcrt.dll and a little
// more of KERNEL32; see compile.sh.
//
// References, for behavior only:
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxgetshaderinputsemantics
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxfloat32to16array
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxcreatetexture
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxfilltexture
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxcreatebuffer
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/id3dxbuffer
//   Wine 9's ID3DXBuffer: contents start as zeros, and a size of 0 is valid.
//   Wine's public tests, dlls/d3dx9_36/tests/shader.c and math.c: a null count is accepted, and
//   halves have finite values with exponent 31 (80000 is 0x7ce2) instead of infinities. NaN is
//   0x7fff with its sign, and subnormals are cut to 13 fractional bits before rounding.
//
// Limitations:
//   - Shader models other than vs and ps 2_0, 2_x and 3_0 are D3DXERR_INVALIDDATA. So are the
//     software profiles.
//   - The API passes no length. The code must be readable up to its END token, or for 64 KiB, the
//     most that is examined.
//   - This is no validator. Tokens are checked as far as walking them and naming the inputs needs;
//     a register that is declared twice, for example, is reported twice.
//   - A texture format that CheckDeviceFormat refuses is an error. No similar one is substituted,
//     and the pool makes no difference, although a scratch texture might be possible.
//   - Cube and volume textures need the device's caps, which ../../d3d9 does not claim. Two-
//     dimensional mipmaps are requested even without D3DPTEXTURECAPS_MIPMAP, NONPOW2CONDITIONAL
//     does not relax POW2, and MaxTextureAspectRatio is not applied. The device has the last word.
//   - Only DXT1 to DXT5 are aligned to blocks, not the formats of packed pixel pairs.
//   - D3DXFillTexture knows the formats of texelBytes in D3dx934.fs; others are
//     D3DERR_INVALIDCALL. Unused bits become 0. The texture must be lockable, as nothing is staged,
//     and levels that were filled before an error stay so.
#define COBJMACROS
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <d3dx9.h>

_Static_assert(sizeof(D3DXSEMANTIC) == 8 && offsetof(D3DXSEMANTIC, UsageIndex) == 4, "D3dx934.fs semantics");
_Static_assert(MAXD3DDECLLENGTH == 64, "D3dx934.fs MaxSemantics");
_Static_assert(sizeof(D3DXFLOAT16) == 2, "D3dx934.fs halves");

_Static_assert(D3DFMT_A8R8G8B8 == 21 && D3DFMT_X8R8G8B8 == 22 && D3DFMT_R5G6B5 == 23 && D3DFMT_X1R5G5B5 == 24 &&
               D3DFMT_A1R5G5B5 == 25 && D3DFMT_A4R4G4B4 == 26 && D3DFMT_X4R4G4B4 == 30 &&
               D3DFMT_A8B8G8R8 == 32 && D3DFMT_X8B8G8R8 == 33 && D3DFMT_R16F == 111 && D3DFMT_G16R16F == 112 &&
               D3DFMT_A16B16G16R16F == 113 && D3DFMT_R32F == 114 && D3DFMT_G32R32F == 115 &&
               D3DFMT_A32B32G32R32F == 116 && D3DFMT_DXT1 == 0x31545844, "D3dx934.fs formats");
_Static_assert(sizeof(D3DXVECTOR4) == 16 && offsetof(D3DXVECTOR4, w) == 12, "D3dx934.fs colors");
_Static_assert(D3DX_DEFAULT == 0xffffffff, "D3dx934.fs Unspecified");

// A texture request, with what matters of the caps
struct Shape {
    int64_t width, height, depth, levels, format; // DxShape replaces these
    int64_t maxWidth, maxHeight, maxDepth;
    int64_t cube, powerOfTwo, square, mipmaps, autogen; // 0 or 1
};
_Static_assert(offsetof(struct Shape, format) == 4 * 8 && offsetof(struct Shape, maxDepth) == 7 * 8 &&
               offsetof(struct Shape, autogen) == 12 * 8, "D3dx934.fs Shape");

// D3dx934.fs
int64_t DxInputSemantics(const DWORD *code, D3DXSEMANTIC *out);
void DxSingleToHalf(D3DXFLOAT16 *out, const FLOAT *source, int64_t count);
int64_t DxShape(struct Shape *);
int64_t DxTexelBytes(int64_t format);
void DxStoreTexel(int64_t format, const D3DXVECTOR4 *color, void *texel);

// `semantics`, if not null, has room for MAXD3DDECLLENGTH elements. Failure writes nothing.
HRESULT WINAPI D3DXGetShaderInputSemantics(const DWORD *code, D3DXSEMANTIC *semantics, UINT *count)
{
    D3DXSEMANTIC found[MAXD3DDECLLENGTH];
    if (!code) return D3DERR_INVALIDCALL;
    const int64_t total = DxInputSemantics(code, found);
    if (total < 0) return D3DXERR_INVALIDDATA;
    if (semantics)
        for (int64_t i = 0; i < total; ++i) semantics[i] = found[i];
    if (count) *count = (UINT)total;
    return D3D_OK;
}

D3DXFLOAT16 *WINAPI D3DXFloat32To16Array(D3DXFLOAT16 *out, const FLOAT *source, UINT count)
{
    DxSingleToHalf(out, source, count);
    return out;
}

// --- buffers ------------------------------------------------------------------------

// One heap allocation. The heap aligns to 16 bytes on Win64, and so the contents are aligned too.
struct Buffer {
    ID3DXBuffer iface; // first, so that a pointer to it is one to the Buffer
    LONG references;   // atomic
    DWORD size;
    _Alignas(16) BYTE data[];
};
_Static_assert(offsetof(struct Buffer, iface) == 0 && offsetof(struct Buffer, data) == 16 &&
               sizeof(struct Buffer) == 16, "a buffer's header");

static const GUID unknown_iid = {0x00000000, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
static const GUID buffer_iid = {0x8ba5fb08, 0x5195, 0x40e2, {0xac, 0x58, 0x0d, 0x98, 0x9c, 0x3a, 0x01, 0x02}};

// IsEqualGUID needs memcmp.
static BOOL same_iid(const GUID *a, const GUID *b)
{
    uint64_t left[2], right[2];
    __builtin_memcpy(left, a, sizeof left);
    __builtin_memcpy(right, b, sizeof right);
    return left[0] == right[0] && left[1] == right[1];
}

static ULONG WINAPI buffer_add_ref(ID3DXBuffer *iface)
{
    struct Buffer *const buffer = (struct Buffer *)iface;
    return (ULONG)__atomic_add_fetch(&buffer->references, 1, __ATOMIC_RELAXED);
}

static ULONG WINAPI buffer_release(ID3DXBuffer *iface)
{
    struct Buffer *const buffer = (struct Buffer *)iface;
    // Other threads' writes to the contents happen before the buffer is freed.
    const LONG left = __atomic_sub_fetch(&buffer->references, 1, __ATOMIC_ACQ_REL);
    if (!left) HeapFree(GetProcessHeap(), 0, buffer);
    return (ULONG)left;
}

static HRESULT WINAPI buffer_query(ID3DXBuffer *iface, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!iid) return E_POINTER;
    if (!same_iid(iid, &unknown_iid) && !same_iid(iid, &buffer_iid)) return E_NOINTERFACE;
    buffer_add_ref(iface);
    *out = iface;
    return S_OK;
}

static void *WINAPI buffer_pointer(ID3DXBuffer *iface) { return ((struct Buffer *)iface)->data; }
static DWORD WINAPI buffer_size(ID3DXBuffer *iface) { return ((struct Buffer *)iface)->size; }

static const ID3DXBufferVtbl buffer_methods = {
    .QueryInterface = buffer_query, .AddRef = buffer_add_ref, .Release = buffer_release,
    .GetBufferPointer = buffer_pointer, .GetBufferSize = buffer_size
};
_Static_assert(sizeof buffer_methods == 5 * sizeof(void *), "ID3DXBuffer has five methods");

// `*out` is null after a failure. The caller owns the only reference.
HRESULT WINAPI D3DXCreateBuffer(DWORD size, ID3DXBuffer **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    // The sum has 64 bits, so that no size wraps.
    struct Buffer *const buffer = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof *buffer + (size_t)size);
    if (!buffer) return E_OUTOFMEMORY;
    buffer->iface.lpVtbl = &buffer_methods;
    buffer->references = 1;
    buffer->size = size;
    *out = &buffer->iface;
    return D3D_OK;
}

// --- texture creation -------------------------------------------------------------

// Whether the device's adapter supports the format in its current display mode
static HRESULT check_format(IDirect3DDevice9 *device, D3DRESOURCETYPE type, DWORD usage, D3DFORMAT format)
{
    IDirect3D9 *d3d = NULL;
    HRESULT hr = IDirect3DDevice9_GetDirect3D(device, &d3d);
    if (FAILED(hr)) return hr;
    D3DDEVICE_CREATION_PARAMETERS creation;
    D3DDISPLAYMODE mode;
    hr = IDirect3DDevice9_GetCreationParameters(device, &creation);
    if (SUCCEEDED(hr)) hr = IDirect3DDevice9_GetDisplayMode(device, 0, &mode);
    if (SUCCEEDED(hr))
        hr = IDirect3D9_CheckDeviceFormat(d3d, creation.AdapterOrdinal, creation.DeviceType, mode.Format, usage,
                                          type, format);
    IDirect3D9_Release(d3d);
    return hr;
}

// Replace a request by what the device can create, or fail. The caller sets the first five fields
// of `shape`; a cube texture's edge is both its width and its height.
static HRESULT adjust(IDirect3DDevice9 *device, D3DRESOURCETYPE type, DWORD usage, D3DPOOL pool, struct Shape *shape)
{
    // These are for vertex and index buffers.
    const DWORD invalid = D3DUSAGE_WRITEONLY | D3DUSAGE_DONOTCLIP | D3DUSAGE_POINTS | D3DUSAGE_RTPATCHES |
                          D3DUSAGE_NPATCHES;
    if (usage & invalid) return D3DERR_INVALIDCALL;
    if (pool != D3DPOOL_DEFAULT && pool != D3DPOOL_MANAGED && pool != D3DPOOL_SYSTEMMEM && pool != D3DPOOL_SCRATCH)
        return D3DERR_INVALIDCALL;

    D3DCAPS9 caps;
    HRESULT hr = IDirect3DDevice9_GetDeviceCaps(device, &caps);
    if (FAILED(hr)) return hr;
    const BOOL cube = type == D3DRTYPE_CUBETEXTURE, volume = type == D3DRTYPE_VOLUMETEXTURE;
    const DWORD needed = cube ? D3DPTEXTURECAPS_CUBEMAP : volume ? D3DPTEXTURECAPS_VOLUMEMAP : 0;
    const DWORD power = cube ? D3DPTEXTURECAPS_CUBEMAP_POW2 : volume ? D3DPTEXTURECAPS_VOLUMEMAP_POW2
                                                                     : D3DPTEXTURECAPS_POW2;
    const DWORD mipmaps = cube ? D3DPTEXTURECAPS_MIPCUBEMAP : D3DPTEXTURECAPS_MIPVOLUMEMAP;
    if ((caps.TextureCaps & needed) != needed) return D3DERR_NOTAVAILABLE;
    shape->maxWidth = volume ? caps.MaxVolumeExtent : caps.MaxTextureWidth;
    shape->maxHeight = volume ? caps.MaxVolumeExtent : cube ? caps.MaxTextureWidth : caps.MaxTextureHeight;
    shape->maxDepth = volume ? caps.MaxVolumeExtent : 1;
    shape->cube = cube;
    shape->powerOfTwo = (caps.TextureCaps & power) != 0;
    shape->square = !cube && !volume && (caps.TextureCaps & D3DPTEXTURECAPS_SQUAREONLY);
    shape->mipmaps = (!cube && !volume) || (caps.TextureCaps & mipmaps);
    shape->autogen = (usage & D3DUSAGE_AUTOGENMIPMAP) != 0;
    if (!DxShape(shape)) return D3DERR_NOTAVAILABLE;
    return check_format(device, type, usage, (D3DFORMAT)shape->format);
}

// `*out` is null after a failure.
HRESULT WINAPI D3DXCreateTexture(IDirect3DDevice9 *device, UINT width, UINT height, UINT levels, DWORD usage,
                                 D3DFORMAT format, D3DPOOL pool, IDirect3DTexture9 **out)
{
    if (out) *out = NULL;
    if (!device || !out) return D3DERR_INVALIDCALL;
    struct Shape shape = {.width = width, .height = height, .depth = 1, .levels = levels, .format = (DWORD)format};
    HRESULT hr = adjust(device, D3DRTYPE_TEXTURE, usage, pool, &shape);
    if (FAILED(hr)) return hr;
    IDirect3DTexture9 *texture = NULL;
    hr = IDirect3DDevice9_CreateTexture(device, (UINT)shape.width, (UINT)shape.height, (UINT)shape.levels, usage,
                                        (D3DFORMAT)shape.format, pool, &texture, NULL);
    if (SUCCEEDED(hr)) *out = texture;
    return hr;
}

HRESULT WINAPI D3DXCreateCubeTexture(IDirect3DDevice9 *device, UINT edge, UINT levels, DWORD usage,
                                     D3DFORMAT format, D3DPOOL pool, IDirect3DCubeTexture9 **out)
{
    if (out) *out = NULL;
    if (!device || !out) return D3DERR_INVALIDCALL;
    struct Shape shape = {.width = edge, .height = edge, .depth = 1, .levels = levels, .format = (DWORD)format};
    HRESULT hr = adjust(device, D3DRTYPE_CUBETEXTURE, usage, pool, &shape);
    if (FAILED(hr)) return hr;
    IDirect3DCubeTexture9 *texture = NULL;
    hr = IDirect3DDevice9_CreateCubeTexture(device, (UINT)shape.width, (UINT)shape.levels, usage,
                                            (D3DFORMAT)shape.format, pool, &texture, NULL);
    if (SUCCEEDED(hr)) *out = texture;
    return hr;
}

HRESULT WINAPI D3DXCreateVolumeTexture(IDirect3DDevice9 *device, UINT width, UINT height, UINT depth, UINT levels,
                                       DWORD usage, D3DFORMAT format, D3DPOOL pool, IDirect3DVolumeTexture9 **out)
{
    if (out) *out = NULL;
    if (!device || !out) return D3DERR_INVALIDCALL;
    struct Shape shape = {.width = width, .height = height, .depth = depth, .levels = levels, .format = (DWORD)format};
    HRESULT hr = adjust(device, D3DRTYPE_VOLUMETEXTURE, usage, pool, &shape);
    if (FAILED(hr)) return hr;
    IDirect3DVolumeTexture9 *texture = NULL;
    hr = IDirect3DDevice9_CreateVolumeTexture(device, (UINT)shape.width, (UINT)shape.height, (UINT)shape.depth,
                                              (UINT)shape.levels, usage, (D3DFORMAT)shape.format, pool, &texture,
                                              NULL);
    if (SUCCEEDED(hr)) *out = texture;
    return hr;
}

// --- texture contents ---------------------------------------------------------------

// Call `function` for the center of each texel, row by row, and store what it returns. A texel has
// `bytes` bytes.
static void fill_level(const D3DSURFACE_DESC *desc, const D3DLOCKED_RECT *lock, int64_t bytes, LPD3DXFILL2D function,
                       void *data)
{
    const D3DXVECTOR2 size = {1.f / desc->Width, 1.f / desc->Height};
    for (UINT y = 0; y < desc->Height; ++y) {
        BYTE *const row = (BYTE *)lock->pBits + (int64_t)y * lock->Pitch;
        const FLOAT centerY = (y + 0.5f) / desc->Height;
        for (UINT x = 0; x < desc->Width; ++x) {
            const D3DXVECTOR2 center = {(x + 0.5f) / desc->Width, centerY};
            D3DXVECTOR4 color = {0.f, 0.f, 0.f, 0.f};
            function(&color, &center, &size, data);
            DxStoreTexel(desc->Format, &color, row + x * bytes);
        }
    }
}

HRESULT WINAPI D3DXFillTexture(IDirect3DTexture9 *texture, LPD3DXFILL2D function, void *data)
{
    if (!texture || !function) return D3DERR_INVALIDCALL;
    const DWORD levels = IDirect3DTexture9_GetLevelCount(texture);
    int64_t bytes = 0; // per texel, the same for all levels
    for (DWORD level = 0; level < levels; ++level) {
        D3DSURFACE_DESC desc;
        D3DLOCKED_RECT lock;
        HRESULT hr = IDirect3DTexture9_GetLevelDesc(texture, level, &desc);
        if (FAILED(hr)) return hr;
        if (level == 0) bytes = DxTexelBytes((DWORD)desc.Format);
        if (!bytes) return D3DERR_INVALIDCALL;
        hr = IDirect3DTexture9_LockRect(texture, level, &lock, NULL, 0);
        if (FAILED(hr)) return hr;
        fill_level(&desc, &lock, bytes, function, data);
        hr = IDirect3DTexture9_UnlockRect(texture, level);
        if (FAILED(hr)) return hr;
    }
    return D3D_OK;
}
