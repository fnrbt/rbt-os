// D3DXLoadSurfaceFromMemory, D3DXLoadSurfaceFromSurface and D3DXFilterTexture of d3dx9_34.dll. Surfaces.fs
// converts and filters texels; this file is the Win64 ABI, the checks and the calls to Direct3D.
//
// References, for behavior only:
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxloadsurfacefrommemory
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxloadsurfacefromsurface
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxfiltertexture
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dx-filter
//
// Formats: A8R8G8B8, X8R8G8B8, A8B8G8R8, X8B8G8R8, R8G8B8, R5G6B5, X1R5G5B5, A1R5G5B5, A4R4G4B4, X4R4G4B4
// and A8, in any combination. Unused bits survive a plain copy, and otherwise read and are written as
// opaque. DXT1, DXT3 and DXT5 can only be copied: the same format and size, whole blocks and no color key.
//
// Filters:
//   - All of them keep the texels if the size stays the same.
//   - LINEAR takes the four texels around the center, also to shrink. TRIANGLE widens its tent to shrink, so
//     that every texel contributes. BOX is the mean of the covered area for any size, and so of 2x2 texels
//     for the usual mipmaps. Outside of the source rectangle, it repeats or is mirrored.
//   - Channels are rounded to 8 bits, and then cut to fewer. DITHER chooses between the two nearest codes
//     with a 4x4 pattern that starts at the target rectangle. It changes no value that has an exact code.
//   - Alpha is a channel like the others: colors are not weighted by it.
//
// Errors:
//   - D3DERR_INVALIDCALL: a null or impossible argument.
//   - E_NOTIMPL: D3DX has it, but this file does not: sRGB, error diffusion, palettes, palettized formats,
//     volume textures and any other use of compressed formats.
//   - D3DXERR_INVALIDDATA: a format that is not mentioned above.
//   - Those of Direct3D are passed on. Surfaces must be lockable, as nothing is staged.
//
// Levels that D3DXFilterTexture wrote before an error stay so.
//
// Only a surface that is both source and target needs memory, for a copy of the source rectangle, as it
// cannot be locked twice. Two interface pointers for one surface are not recognized: Direct3D then
// refuses the second lock.
#define COBJMACROS
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <d3dx9.h>

enum {
    MaxExtent = 65536,
    ModeMask = 0xffff,
    ErrorDiffusion = 0x100000 // D3DX_FILTER_DITHER_DIFFUSION
};

_Static_assert(D3DX_FILTER_NONE == 1 && D3DX_FILTER_POINT == 2 && D3DX_FILTER_LINEAR == 3 &&
               D3DX_FILTER_TRIANGLE == 4 && D3DX_FILTER_BOX == 5 && D3DX_FILTER_MIRROR_U == 0x10000 &&
               D3DX_FILTER_MIRROR_V == 0x20000 && D3DX_FILTER_DITHER == 0x80000, "Surfaces.fs filters");
_Static_assert(D3DFMT_R8G8B8 == 20 && D3DFMT_A8 == 28 && D3DFMT_DXT1 == 0x31545844 && D3DFMT_DXT3 == 0x33545844 &&
               D3DFMT_DXT5 == 0x35545844, "Surfaces.fs formats"); // d3dx934.c checks the others.

// A rectangle of texels
struct Side {
    uint8_t *bits; // its top left texel
    int64_t pitch, format, width, height;
};

struct Transfer {
    struct Side source, target;
    int64_t filter, key;
};
_Static_assert(offsetof(struct Side, pitch) == 1 * 8 && offsetof(struct Side, format) == 2 * 8 &&
               offsetof(struct Side, width) == 3 * 8 && offsetof(struct Side, height) == 4 * 8 &&
               offsetof(struct Transfer, target) == 5 * 8 && offsetof(struct Transfer, filter) == 10 * 8 &&
               offsetof(struct Transfer, key) == 11 * 8, "Surfaces.fs Transfer");

// Surfaces.fs
int64_t DxSurfaceUnit(int64_t format);
void DxCopyRows(void *target, int64_t targetPitch, const void *source, int64_t sourcePitch, int64_t rowBytes,
                int64_t rows);
void DxTransfer(const struct Transfer *);

// --- checks ---------------------------------------------------------------------------

static BOOL is_compressed(int64_t format)
{
    return format == D3DFMT_DXT1 || format == D3DFMT_DXT2 || format == D3DFMT_DXT3 || format == D3DFMT_DXT4 ||
           format == D3DFMT_DXT5;
}

// The side of a block in texels
static int64_t block_side(int64_t format) { return is_compressed(format) ? 4 : 1; }

static int64_t blocks(int64_t texels, int64_t format)
{
    return is_compressed(format) ? (texels + 3) / 4 : texels;
}

static HRESULT check_format(int64_t format)
{
    if (DxSurfaceUnit(format)) return D3D_OK;
    if (is_compressed(format) || format == D3DFMT_P8 || format == D3DFMT_A8P8) return E_NOTIMPL;
    return D3DXERR_INVALIDDATA;
}

static HRESULT check_filter(DWORD filter)
{
    const DWORD unsupported = D3DX_FILTER_SRGB | ErrorDiffusion, mode = filter & ModeMask;
    if (mode < D3DX_FILTER_NONE || mode > D3DX_FILTER_BOX) return D3DERR_INVALIDCALL;
    if (filter & ~(ModeMask | D3DX_FILTER_MIRROR | D3DX_FILTER_DITHER | unsupported)) return D3DERR_INVALIDCALL;
    return (filter & unsupported) ? E_NOTIMPL : D3D_OK;
}

// Not empty, not inverted, not too large, and with an origin that is not negative
static BOOL is_valid(const RECT *rect)
{
    return rect->left >= 0 && rect->top >= 0 && rect->left < rect->right && rect->top < rect->bottom &&
           rect->right - rect->left <= MaxExtent && rect->bottom - rect->top <= MaxExtent;
}

// Whether both sides can be combined, given that each is supported by itself
static HRESULT check_pair(const struct Side *source, const struct Side *target, D3DCOLOR key)
{
    if (!is_compressed(source->format) && !is_compressed(target->format)) return D3D_OK;
    const BOOL copies = source->format == target->format && source->width == target->width &&
                        source->height == target->height && !key;
    return copies ? D3D_OK : E_NOTIMPL;
}

// --- sides ------------------------------------------------------------------------------

static HRESULT describe_memory(const void *memory, D3DFORMAT format, UINT pitch, const RECT *rect, struct Side *side)
{
    if (!is_valid(rect)) return D3DERR_INVALIDCALL;
    side->format = (DWORD)format;
    side->pitch = pitch;
    side->width = rect->right - rect->left;
    side->height = rect->bottom - rect->top;
    const HRESULT hr = check_format(side->format);
    if (FAILED(hr)) return hr;

    const int64_t unit = DxSurfaceUnit(side->format), block = block_side(side->format);
    if (pitch < blocks(rect->right, side->format) * unit) return D3DERR_INVALIDCALL;
    // The product is below 2^63. The memory must not go past the end of the address space.
    const uint64_t size = (uint64_t)blocks(rect->bottom, side->format) * pitch;
    uint64_t end;
    if (__builtin_add_overflow((uint64_t)(uintptr_t)memory, size, &end)) return D3DERR_INVALIDCALL;
    // The target's rectangle decides whether an incomplete block at the right or bottom is allowed.
    if (rect->left % block || rect->top % block) return E_NOTIMPL;
    // This is only read.
    side->bits = (uint8_t *)(uintptr_t)memory + rect->top / block * side->pitch + rect->left / block * unit;
    return D3D_OK;
}

struct Surface {
    IDirect3DSurface9 *object;
    RECT area;
    BOOL whole;       // `area` is all of the surface.
    struct Side side; // its bits and pitch only while it is locked
};

// `rect` may be null for the whole surface.
static HRESULT describe_surface(IDirect3DSurface9 *object, const RECT *rect, struct Surface *surface)
{
    D3DSURFACE_DESC desc;
    HRESULT hr = IDirect3DSurface9_GetDesc(object, &desc);
    if (FAILED(hr)) return hr;
    if (desc.Width > MaxExtent || desc.Height > MaxExtent) return D3DERR_INVALIDCALL;
    const LONG width = (LONG)desc.Width, height = (LONG)desc.Height;
    RECT *const area = &surface->area;
    area->left = rect ? rect->left : 0;
    area->top = rect ? rect->top : 0;
    area->right = rect ? rect->right : width;
    area->bottom = rect ? rect->bottom : height;
    if (!is_valid(area) || area->right > width || area->bottom > height) return D3DERR_INVALIDCALL;

    surface->object = object;
    surface->whole = !area->left && !area->top && area->right == width && area->bottom == height;
    surface->side.bits = NULL;
    surface->side.pitch = 0;
    surface->side.format = (DWORD)desc.Format;
    surface->side.width = area->right - area->left;
    surface->side.height = area->bottom - area->top;
    hr = check_format(surface->side.format);
    if (FAILED(hr)) return hr;
    // Blocks are only incomplete at the edges of the surface.
    const LONG block = (LONG)block_side(surface->side.format);
    const BOOL aligned = !(area->left % block) && !(area->top % block) &&
                         (!(area->right % block) || area->right == width) &&
                         (!(area->bottom % block) || area->bottom == height);
    return aligned ? D3D_OK : E_NOTIMPL;
}

static HRESULT lock(struct Surface *surface, DWORD flags)
{
    D3DLOCKED_RECT locked;
    const HRESULT hr = IDirect3DSurface9_LockRect(surface->object, &locked, surface->whole ? NULL : &surface->area,
                                                  flags);
    if (FAILED(hr)) return hr;
    surface->side.bits = locked.pBits;
    surface->side.pitch = locked.Pitch;
    return hr;
}

static HRESULT unlock(struct Surface *surface) { return IDirect3DSurface9_UnlockRect(surface->object); }

// --- transfers ------------------------------------------------------------------------------

static int64_t row_bytes(const struct Side *side)
{
    return blocks(side->width, side->format) * DxSurfaceUnit(side->format);
}

static void copy_side(const struct Side *source, void *target, int64_t targetPitch)
{
    DxCopyRows(target, targetPitch, source->bits, source->pitch, row_bytes(source),
               blocks(source->height, source->format));
}

// Lock the target and write it. The source is readable, and check_pair has accepted both.
static HRESULT write_target(const struct Side *source, struct Surface *target, DWORD filter, D3DCOLOR key)
{
    const HRESULT hr = lock(target, 0);
    if (FAILED(hr)) return hr;
    if (is_compressed(source->format)) copy_side(source, target->side.bits, target->side.pitch);
    else {
        const struct Transfer transfer = {.source = *source, .target = target->side, .filter = filter, .key = key};
        DxTransfer(&transfer);
    }
    return unlock(target);
}

// The source and the target are the same surface, and may overlap.
static HRESULT load_within(struct Surface *source, struct Surface *target, DWORD filter, D3DCOLOR key)
{
    // At most 2^34 bytes
    const int64_t pitch = row_bytes(&source->side);
    const int64_t size = pitch * blocks(source->side.height, source->side.format);
    uint8_t *const copy = HeapAlloc(GetProcessHeap(), 0, (SIZE_T)size);
    if (!copy) return E_OUTOFMEMORY;
    HRESULT hr = lock(source, D3DLOCK_READONLY);
    if (SUCCEEDED(hr)) {
        copy_side(&source->side, copy, pitch);
        hr = unlock(source);
    }
    if (SUCCEEDED(hr)) {
        source->side.bits = copy;
        source->side.pitch = pitch;
        hr = write_target(&source->side, target, filter, key);
    }
    HeapFree(GetProcessHeap(), 0, copy);
    return hr;
}

// `filter` has been checked.
static HRESULT load_surface(IDirect3DSurface9 *targetObject, const RECT *targetRect, IDirect3DSurface9 *sourceObject,
                            const RECT *sourceRect, DWORD filter, D3DCOLOR key)
{
    struct Surface source, target;
    HRESULT hr = describe_surface(sourceObject, sourceRect, &source);
    if (FAILED(hr)) return hr;
    hr = describe_surface(targetObject, targetRect, &target);
    if (FAILED(hr)) return hr;
    hr = check_pair(&source.side, &target.side, key);
    if (FAILED(hr)) return hr;
    if (sourceObject == targetObject) return load_within(&source, &target, filter, key);

    hr = lock(&source, D3DLOCK_READONLY);
    if (FAILED(hr)) return hr;
    hr = write_target(&source.side, &target, filter, key);
    const HRESULT unlocked = unlock(&source);
    return FAILED(hr) ? hr : unlocked;
}

static DWORD load_filter(DWORD filter)
{
    return filter == D3DX_DEFAULT ? D3DX_FILTER_TRIANGLE | D3DX_FILTER_DITHER : filter;
}

HRESULT WINAPI D3DXLoadSurfaceFromMemory(IDirect3DSurface9 *targetObject, const PALETTEENTRY *targetPalette,
                                         const RECT *targetRect, const void *memory, D3DFORMAT format, UINT pitch,
                                         const PALETTEENTRY *sourcePalette, const RECT *sourceRect, DWORD filter,
                                         D3DCOLOR key)
{
    if (!targetObject || !memory || !sourceRect) return D3DERR_INVALIDCALL;
    filter = load_filter(filter);
    HRESULT hr = check_filter(filter);
    if (FAILED(hr)) return hr;
    if (targetPalette || sourcePalette) return E_NOTIMPL;

    struct Side source;
    struct Surface target;
    hr = describe_memory(memory, format, pitch, sourceRect, &source);
    if (FAILED(hr)) return hr;
    hr = describe_surface(targetObject, targetRect, &target);
    if (FAILED(hr)) return hr;
    hr = check_pair(&source, &target.side, key);
    if (FAILED(hr)) return hr;
    return write_target(&source, &target, filter, key);
}

HRESULT WINAPI D3DXLoadSurfaceFromSurface(IDirect3DSurface9 *targetObject, const PALETTEENTRY *targetPalette,
                                          const RECT *targetRect, IDirect3DSurface9 *sourceObject,
                                          const PALETTEENTRY *sourcePalette, const RECT *sourceRect, DWORD filter,
                                          D3DCOLOR key)
{
    if (!targetObject || !sourceObject) return D3DERR_INVALIDCALL;
    filter = load_filter(filter);
    const HRESULT hr = check_filter(filter);
    if (FAILED(hr)) return hr;
    if (targetPalette || sourcePalette) return E_NOTIMPL;
    return load_surface(targetObject, targetRect, sourceObject, sourceRect, filter, key);
}

// --- mipmaps -----------------------------------------------------------------------------------

// The caller releases `*out` after success. `face` is 0 unless it is a cube texture.
static HRESULT acquire(IDirect3DBaseTexture9 *texture, D3DRESOURCETYPE type, UINT face, UINT level,
                       IDirect3DSurface9 **out)
{
    *out = NULL;
    if (type == D3DRTYPE_CUBETEXTURE)
        return IDirect3DCubeTexture9_GetCubeMapSurface((IDirect3DCubeTexture9 *)texture, (D3DCUBEMAP_FACES)face, level,
                                                       out);
    return IDirect3DTexture9_GetSurfaceLevel((IDirect3DTexture9 *)texture, level, out);
}

// BOX, with DITHER unless both sides of the source level are powers of two
static HRESULT default_filter(IDirect3DSurface9 *source, DWORD *filter)
{
    D3DSURFACE_DESC desc;
    const HRESULT hr = IDirect3DSurface9_GetDesc(source, &desc);
    if (FAILED(hr)) return hr;
    const BOOL power = !(desc.Width & (desc.Width - 1)) && !(desc.Height & (desc.Height - 1));
    *filter = power ? D3DX_FILTER_BOX : D3DX_FILTER_BOX | D3DX_FILTER_DITHER;
    return hr;
}

// Compute each level of a face below `sourceLevel` from the one above it.
static HRESULT filter_face(IDirect3DBaseTexture9 *texture, D3DRESOURCETYPE type, UINT face, UINT sourceLevel,
                           UINT levels, DWORD filter)
{
    IDirect3DSurface9 *source, *target;
    HRESULT hr = acquire(texture, type, face, sourceLevel, &source);
    if (FAILED(hr)) return hr;
    if (filter == D3DX_DEFAULT) hr = default_filter(source, &filter);
    for (UINT level = sourceLevel + 1; SUCCEEDED(hr) && level < levels; ++level) {
        hr = acquire(texture, type, face, level, &target);
        if (FAILED(hr)) break;
        hr = load_surface(target, NULL, source, NULL, filter, 0);
        IDirect3DSurface9_Release(source);
        source = target;
    }
    IDirect3DSurface9_Release(source);
    return hr;
}

// Without a level below `sourceLevel` there is nothing to do.
HRESULT WINAPI D3DXFilterTexture(IDirect3DBaseTexture9 *texture, const PALETTEENTRY *palette, UINT sourceLevel,
                                 DWORD filter)
{
    if (!texture) return D3DERR_INVALIDCALL;
    HRESULT hr = filter == D3DX_DEFAULT ? D3D_OK : check_filter(filter);
    if (FAILED(hr)) return hr;
    const D3DRESOURCETYPE type = IDirect3DBaseTexture9_GetType(texture);
    if (type == D3DRTYPE_VOLUMETEXTURE) return E_NOTIMPL;
    if (type != D3DRTYPE_TEXTURE && type != D3DRTYPE_CUBETEXTURE) return D3DERR_INVALIDCALL;
    const DWORD levels = IDirect3DBaseTexture9_GetLevelCount(texture);
    if (sourceLevel == D3DX_DEFAULT) sourceLevel = 0;
    if (sourceLevel >= levels) return D3DERR_INVALIDCALL;
    if (palette) return E_NOTIMPL;
    if (sourceLevel + 1 == levels) return D3D_OK;

    const UINT faces = type == D3DRTYPE_CUBETEXTURE ? 6 : 1;
    for (UINT face = 0; face < faces; ++face) {
        hr = filter_face(texture, type, face, sourceLevel, levels, filter);
        if (FAILED(hr)) return hr;
    }
    return D3D_OK;
}
