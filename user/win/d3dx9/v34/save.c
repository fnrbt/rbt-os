// D3DXSaveSurfaceToFileA and D3DXSaveTextureToFileA of d3dx9_34.dll. Save.fs converts texels and lays out
// the files, except for JPG, which SaveJpeg.fs encodes; this file is the Win64 ABI, the checks and the calls
// to Direct3D and kernel32.
//
// References, for behavior only:
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxsavesurfacetofile
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dxsavetexturetofile
//   https://learn.microsoft.com/en-us/windows/win32/direct3d9/d3dximage-fileformat
//   https://learn.microsoft.com/en-us/windows/win32/direct3ddds/dx-graphics-dds-pguide
//
// The file is composed in memory and only then created. Before that, no error touches an existing file. If
// writing fails, an incomplete file stays behind.
//
// Files:
//   - DDS keeps the texels as they are, with tightly packed rows. A texture is saved with all of its levels
//     and faces or slices.
//   - The others have one image, the first level of a texture and the +X face of a cube.
//   - BMP, DIB (a BMP without its file header) and PNG have 8 bits per channel, and straight alpha if the
//     format has alpha. BMP and DIB then have a BITMAPV4HEADER with BI_BITFIELDS, whose masks include alpha.
//     As in Wine 9, they keep the texels of X8R8G8B8, with 32 bits and BI_RGB, and of R5G6B5, with 16 bits
//     and BI_BITFIELDS, after a BITMAPINFOHEADER; and PNG has opaque alpha for R5G6B5. PNG is not compressed.
//   - JPG is baseline with 8 bits per channel, and PFM and HDR have floats. None has alpha.
//   - For 8 bits, wider channels are clamped to 0 .. 1 and rounded, without a gamma curve. Colors that a
//     format lacks are 1 as in a sampler, except that A8 is black.
//
// Formats: those of surfaces.c, A2R10G10B10, A2B10G10R10, G16R16, A16B16G16R16, L8, L16, A8L8, A4L4, R3G3B2,
// A8R3G3B2, the six of 16 and 32-bit floats, and DXT1 to DXT5. DDS also has V8U8, Q8W8V8U8, V16U16 and
// Q16W16V16U16.
//
// Errors:
//   - D3DERR_INVALIDCALL: a null argument, a palette, an unknown file format, a rectangle that is empty,
//     inverted or outside, an image too large for the file's header, a DDS of levels or cube faces with
//     impossible sizes, or a lock that succeeds with an impossible pointer or pitch. Wine 9 instead writes 64
//     bytes that are no image for an empty rectangle.
//   - E_NOTIMPL: TGA and PPM, which Microsoft's and Wine's D3DX do not save either; palettized formats; signed
//     ones, DXT2 and DXT4 (premultiplied) in anything but DDS; volume textures in anything but DDS; DDS of a
//     rectangle that cuts through compressed blocks.
//   - D3DXERR_INVALIDDATA: a format that is not mentioned above.
//   - E_OUTOFMEMORY, and those of Direct3D and, as HRESULT_FROM_WIN32, of kernel32.
//
// Surfaces that cannot be locked are only staged if they are render targets in the default pool. Multisampled
// ones are not resolved.
#define COBJMACROS
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <d3dx9.h>

enum {
    MaxExtent = 65536,
    MaxLevels = 17, // of MaxExtent
    MaxWrite = 1 << 30,
    DdsHeaderBytes = 128,
    MaxJpegExtent = 65535,
    JpegScratchBytes = 4800
};

_Static_assert(D3DXIFF_BMP == 0 && D3DXIFF_PNG == 3 && D3DXIFF_DIB == 6 && D3DXIFF_HDR == 7 && D3DXIFF_PFM == 8,
               "Save.fs kinds");
_Static_assert(D3DFMT_R3G3B2 == 27 && D3DFMT_A8R3G3B2 == 29 && D3DFMT_A2B10G10R10 == 31 && D3DFMT_G16R16 == 34 &&
               D3DFMT_A2R10G10B10 == 35 && D3DFMT_A16B16G16R16 == 36 && D3DFMT_L8 == 50 && D3DFMT_A8L8 == 51 &&
               D3DFMT_A4L4 == 52 && D3DFMT_V8U8 == 60 && D3DFMT_Q8W8V8U8 == 63 && D3DFMT_V16U16 == 64 &&
               D3DFMT_L16 == 81 && D3DFMT_Q16W16V16U16 == 110 && D3DFMT_A16B16G16R16F == 113 &&
               D3DFMT_DXT2 == 0x32545844 && D3DFMT_DXT4 == 0x34545844, "Save.fs formats");

struct Image {
    const uint8_t *bits; // of the whole surface
    int64_t pitch, format, width, height; // the size of the rectangle
    int64_t left, top;
    uint8_t *out;
    uint32_t *table;
    int64_t kind;
};
_Static_assert(offsetof(struct Image, pitch) == 1 * 8 && offsetof(struct Image, format) == 2 * 8 &&
               offsetof(struct Image, width) == 3 * 8 && offsetof(struct Image, height) == 4 * 8 &&
               offsetof(struct Image, left) == 5 * 8 && offsetof(struct Image, top) == 6 * 8 &&
               offsetof(struct Image, out) == 7 * 8 && offsetof(struct Image, table) == 8 * 8 &&
               offsetof(struct Image, kind) == 9 * 8, "Save.fs Image");

// Save.fs
int64_t DxSaveUnit(int64_t format);
int64_t DxSaveConverts(int64_t format);
int64_t DxSaveSize(int64_t kind, int64_t format, int64_t width, int64_t height);
void DxSaveImage(const struct Image *);
void DxSaveDdsHeader(uint8_t *out, int64_t format, int64_t width, int64_t height, int64_t depth, int64_t levels);
// SaveJpeg.fs. `scratch` has JpegScratchBytes, aligned to 8. Returns the size, or 0 if `capacity` is too small.
int64_t DxSaveJpeg(const struct Image *, void *output, int64_t capacity, void *scratch);
// Surfaces.fs
void DxCopyRows(void *target, int64_t targetPitch, const void *source, int64_t sourcePitch, int64_t rowBytes,
                int64_t rows);

// --- files ----------------------------------------------------------------------------

static HRESULT last_error(void)
{
    const DWORD error = GetLastError();
    return error ? HRESULT_FROM_WIN32(error) : E_FAIL;
}

static HRESULT write_file(const char *path, const uint8_t *data, int64_t size)
{
    const HANDLE file = CreateFileA(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return last_error();
    HRESULT hr = D3D_OK;
    while (size > 0) {
        const DWORD wanted = size < MaxWrite ? (DWORD)size : MaxWrite;
        DWORD count = 0;
        if (!WriteFile(file, data, wanted, &count, NULL)) hr = last_error();
        else if (!count || count > wanted) hr = HRESULT_FROM_WIN32(ERROR_WRITE_FAULT);
        if (FAILED(hr)) break;
        data += count;
        size -= count;
    }
    // The first error counts.
    if (!CloseHandle(file) && SUCCEEDED(hr)) hr = last_error();
    return hr;
}

// `flags` is 0 or HEAP_ZERO_MEMORY.
static uint8_t *allocate(int64_t size, DWORD flags) { return HeapAlloc(GetProcessHeap(), flags, (SIZE_T)size); }

static void release(uint8_t *data)
{
    if (data) HeapFree(GetProcessHeap(), 0, data);
}

// Free `data`, and write it first unless `hr` is a failure.
static HRESULT finish(HRESULT hr, const char *path, uint8_t *data, int64_t size)
{
    if (SUCCEEDED(hr)) hr = write_file(path, data, size);
    release(data);
    return hr;
}

// --- checks -----------------------------------------------------------------------------

static HRESULT check_kind(D3DXIMAGE_FILEFORMAT kind)
{
    if ((DWORD)kind > D3DXIFF_PFM) return D3DERR_INVALIDCALL;
    return kind == D3DXIFF_TGA || kind == D3DXIFF_PPM ? E_NOTIMPL : D3D_OK;
}

static HRESULT check_format(D3DXIMAGE_FILEFORMAT kind, int64_t format)
{
    if (format == D3DFMT_P8 || format == D3DFMT_A8P8) return E_NOTIMPL;
    if (!DxSaveUnit(format)) return D3DXERR_INVALIDDATA;
    return kind == D3DXIFF_DDS || DxSaveConverts(format) ? D3D_OK : E_NOTIMPL;
}

static BOOL is_compressed(int64_t format)
{
    return format == D3DFMT_DXT1 || format == D3DFMT_DXT2 || format == D3DFMT_DXT3 || format == D3DFMT_DXT4 ||
           format == D3DFMT_DXT5;
}

static int64_t blocks(int64_t texels, int64_t format) { return is_compressed(format) ? (texels + 3) / 4 : texels; }
static int64_t row_bytes(int64_t width, int64_t format) { return blocks(width, format) * DxSaveUnit(format); }

// --- locks ------------------------------------------------------------------------------------

struct Extent {
    int64_t format, width, height, depth; // the depth is 1 unless it is a volume
};

static int64_t magnitude(int64_t value) { return value < 0 ? -value : value; }

// Whether a lock of all of `extent` can be right: rows and slices do not overlap, and nothing is at or below
// address 0 or wraps around. Pitches may be negative. Sides are at most 2^16, so that nothing overflows.
static BOOL is_readable(const void *bits, int64_t rowPitch, int64_t slicePitch, const struct Extent *extent)
{
    const int64_t bytes = row_bytes(extent->width, extent->format);
    // From the first row to the last, and from the first slice to the last
    const int64_t down = (blocks(extent->height, extent->format) - 1) * rowPitch;
    const int64_t deep = (extent->depth - 1) * slicePitch;
    if (magnitude(rowPitch) < bytes) return FALSE;
    if (extent->depth > 1 && magnitude(slicePitch) < magnitude(down) + bytes) return FALSE;
    const uint64_t before = (uint64_t)((down < 0 ? -down : 0) + (deep < 0 ? -deep : 0));
    const uint64_t after = (uint64_t)((down > 0 ? down : 0) + (deep > 0 ? deep : 0) + bytes);
    const uint64_t address = (uintptr_t)bits;
    return address > before && after <= UINT64_MAX - address;
}

struct Lock {
    IDirect3DSurface9 *object;  // what is locked
    IDirect3DSurface9 *staging; // the same if it has to be released, or null
    D3DLOCKED_RECT rect;
};

// Copy a render target to a new surface in system memory. The caller releases `*out` after success.
static HRESULT stage(IDirect3DSurface9 *object, const D3DSURFACE_DESC *desc, IDirect3DSurface9 **out)
{
    IDirect3DDevice9 *device = NULL;
    IDirect3DSurface9 *staging = NULL;
    HRESULT hr = IDirect3DSurface9_GetDevice(object, &device);
    if (FAILED(hr)) return hr;
    hr = IDirect3DDevice9_CreateOffscreenPlainSurface(device, desc->Width, desc->Height, desc->Format,
                                                      D3DPOOL_SYSTEMMEM, &staging, NULL);
    if (SUCCEEDED(hr)) {
        hr = IDirect3DDevice9_GetRenderTargetData(device, object, staging);
        if (FAILED(hr)) IDirect3DSurface9_Release(staging);
        else *out = staging;
    }
    IDirect3DDevice9_Release(device);
    return hr;
}

static HRESULT unlock(struct Lock *held)
{
    const HRESULT hr = IDirect3DSurface9_UnlockRect(held->object);
    if (held->staging) IDirect3DSurface9_Release(held->staging);
    return hr;
}

static HRESULT lock_object(struct Lock *held)
{
    // is_readable refuses these if they stay.
    held->rect.pBits = NULL;
    held->rect.Pitch = 0;
    return IDirect3DSurface9_LockRect(held->object, &held->rect, NULL, D3DLOCK_READONLY);
}

// Lock all of a surface for reading, as compressed ones do not allow every rectangle. The format has been
// checked, and the sides are 1 to MaxExtent. After a failure nothing is held.
static HRESULT lock(IDirect3DSurface9 *object, const D3DSURFACE_DESC *desc, struct Lock *out)
{
    out->object = object;
    out->staging = NULL;
    HRESULT hr = lock_object(out);
    if (FAILED(hr)) {
        if (desc->Pool != D3DPOOL_DEFAULT || !(desc->Usage & D3DUSAGE_RENDERTARGET)) return hr;
        hr = stage(object, desc, &out->staging);
        if (FAILED(hr)) return hr;
        out->object = out->staging;
        hr = lock_object(out);
        if (FAILED(hr)) {
            IDirect3DSurface9_Release(out->staging);
            return hr;
        }
    }
    const struct Extent extent = {(DWORD)desc->Format, desc->Width, desc->Height, 1};
    if (is_readable(out->rect.pBits, out->rect.Pitch, 0, &extent)) return hr;
    unlock(out);
    return D3DERR_INVALIDCALL;
}

// --- one surface --------------------------------------------------------------------------------

// Whether DDS can have the rectangle: blocks are only incomplete at the edges of the surface.
static BOOL is_aligned(const RECT *area, const D3DSURFACE_DESC *desc)
{
    if (!is_compressed((DWORD)desc->Format)) return TRUE;
    return !(area->left % 4) && !(area->top % 4) && (!(area->right % 4) || area->right == (LONG)desc->Width) &&
           (!(area->bottom % 4) || area->bottom == (LONG)desc->Height);
}

// Save.fs expects zeros. The texels after the header are all written, and so are not cleared.
static void put_dds_header(uint8_t *out, int64_t format, int64_t width, int64_t height, int64_t depth, int64_t levels)
{
    uint64_t *const words = (uint64_t *)out; // The heap aligns it.
    for (int i = 0; i < DdsHeaderBytes / 8; ++i) words[i] = 0;
    DxSaveDdsHeader(out, format, width, height, depth, levels);
}

// Encode to a new buffer, which the caller frees after success. Few images need more than the first capacity,
// and none more than `most`.
static HRESULT compose_jpeg(const struct Image *image, uint8_t **data, int64_t *size)
{
    const int64_t most = 416 + 1248 * ((image->width + 7) / 8) * ((image->height + 7) / 8);
    int64_t capacity = 2048 + 2 * image->width * image->height;
    uint8_t *const scratch = allocate(JpegScratchBytes, 0); // too large for the stack without __chkstk
    if (!scratch) return E_OUTOFMEMORY;
    HRESULT hr = D3D_OK;
    for (;; capacity *= 2) {
        if (capacity > most) capacity = most;
        uint8_t *const out = allocate(capacity, 0);
        if (!out) {
            hr = E_OUTOFMEMORY;
            break;
        }
        const int64_t count = DxSaveJpeg(image, out, capacity, scratch);
        if (count > 0 && count <= capacity) {
            *data = out;
            *size = count;
            break;
        }
        release(out);
        if (count || capacity == most) {
            hr = E_FAIL; // a defect of the encoder
            break;
        }
    }
    release(scratch);
    return hr;
}

static void compose_dds(const struct Image *image)
{
    const int64_t format = image->format, bytes = row_bytes(image->width, format);
    const int64_t block = is_compressed(format) ? 4 : 1;
    const uint8_t *const from = image->bits + image->top / block * image->pitch +
                                image->left / block * DxSaveUnit(format);
    put_dds_header(image->out, format, image->width, image->height, 0, 1);
    DxCopyRows(image->out + DdsHeaderBytes, bytes, from, image->pitch, bytes, blocks(image->height, format));
}

// `rect` may be null for the whole surface. `kind` has been checked.
static HRESULT save_surface(const char *path, D3DXIMAGE_FILEFORMAT kind, IDirect3DSurface9 *object, const RECT *rect)
{
    D3DSURFACE_DESC desc;
    HRESULT hr = IDirect3DSurface9_GetDesc(object, &desc);
    if (FAILED(hr)) return hr;
    if (desc.Width > MaxExtent || desc.Height > MaxExtent) return D3DERR_INVALIDCALL;
    RECT area;
    area.left = rect ? rect->left : 0;
    area.top = rect ? rect->top : 0;
    area.right = rect ? rect->right : (LONG)desc.Width;
    area.bottom = rect ? rect->bottom : (LONG)desc.Height;
    if (area.left < 0 || area.top < 0 || area.left >= area.right || area.top >= area.bottom ||
        area.right > (LONG)desc.Width || area.bottom > (LONG)desc.Height) return D3DERR_INVALIDCALL;
    const int64_t format = (DWORD)desc.Format;
    hr = check_format(kind, format);
    if (FAILED(hr)) return hr;
    if (kind == D3DXIFF_DDS && !is_aligned(&area, &desc)) return E_NOTIMPL;

    // Sides are at most 2^16 and texels 16 bytes, so that nothing overflows.
    const int64_t width = area.right - area.left, height = area.bottom - area.top;
    int64_t size = 0;
    uint8_t *data = NULL; // compose_jpeg allocates its own.
    if (kind == D3DXIFF_JPG) {
        if (width > MaxJpegExtent || height > MaxJpegExtent) return D3DERR_INVALIDCALL;
    } else {
        if (kind == D3DXIFF_DDS) {
            size = row_bytes(width, format) * blocks(height, format);
            if (is_compressed(format) && size > UINT32_MAX) return D3DERR_INVALIDCALL; // the linear size
            size += DdsHeaderBytes;
        } else size = DxSaveSize(kind, format, width, height);
        if (!size) return D3DERR_INVALIDCALL;
        data = allocate(size, kind == D3DXIFF_DDS ? 0 : HEAP_ZERO_MEMORY);
        if (!data) return E_OUTOFMEMORY;
    }
    struct Lock held;
    hr = lock(object, &desc, &held);
    if (SUCCEEDED(hr)) {
        uint32_t table[256]; // scratch space
        struct Image image;
        image.bits = held.rect.pBits;
        image.pitch = held.rect.Pitch;
        image.format = format;
        image.width = width;
        image.height = height;
        image.left = area.left;
        image.top = area.top;
        image.out = data;
        image.table = table;
        image.kind = kind;
        if (kind == D3DXIFF_DDS) compose_dds(&image);
        else if (kind == D3DXIFF_JPG) hr = compose_jpeg(&image, &data, &size);
        else DxSaveImage(&image);
        const HRESULT unlocked = unlock(&held);
        if (SUCCEEDED(hr)) hr = unlocked;
    }
    return finish(hr, path, data, size);
}

HRESULT WINAPI D3DXSaveSurfaceToFileA(const char *path, D3DXIMAGE_FILEFORMAT kind, IDirect3DSurface9 *surface,
                                      const PALETTEENTRY *palette, const RECT *rect)
{
    if (!path || !surface || palette) return D3DERR_INVALIDCALL;
    const HRESULT hr = check_kind(kind);
    return FAILED(hr) ? hr : save_surface(path, kind, surface, rect);
}

// --- textures as DDS --------------------------------------------------------------------------------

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

static HRESULT describe_level(IDirect3DBaseTexture9 *texture, D3DRESOURCETYPE type, UINT level, struct Extent *extent)
{
    HRESULT hr;
    extent->depth = 1;
    if (type == D3DRTYPE_VOLUMETEXTURE) {
        D3DVOLUME_DESC desc;
        hr = IDirect3DVolumeTexture9_GetLevelDesc((IDirect3DVolumeTexture9 *)texture, level, &desc);
        if (FAILED(hr)) return hr;
        extent->format = (DWORD)desc.Format;
        extent->width = desc.Width;
        extent->height = desc.Height;
        extent->depth = desc.Depth;
        return hr;
    }
    D3DSURFACE_DESC desc;
    hr = type == D3DRTYPE_CUBETEXTURE
             ? IDirect3DCubeTexture9_GetLevelDesc((IDirect3DCubeTexture9 *)texture, level, &desc)
             : IDirect3DTexture9_GetLevelDesc((IDirect3DTexture9 *)texture, level, &desc);
    if (FAILED(hr)) return hr;
    extent->format = (DWORD)desc.Format;
    extent->width = desc.Width;
    extent->height = desc.Height;
    return hr;
}

static int64_t mip(int64_t size, UINT level) { return size >> level ? size >> level : 1; }

static int64_t slice_bytes(const struct Extent *extent)
{
    return row_bytes(extent->width, extent->format) * blocks(extent->height, extent->format);
}

static void copy_slice(const struct Extent *extent, uint8_t *out, const void *bits, int64_t pitch)
{
    const int64_t bytes = row_bytes(extent->width, extent->format);
    DxCopyRows(out, bytes, bits, pitch, bytes, blocks(extent->height, extent->format));
}

static HRESULT copy_volume(IDirect3DVolumeTexture9 *texture, UINT level, const struct Extent *extent, uint8_t *out)
{
    D3DLOCKED_BOX box;
    box.pBits = NULL;
    box.RowPitch = box.SlicePitch = 0;
    const HRESULT hr = IDirect3DVolumeTexture9_LockBox(texture, level, &box, NULL, D3DLOCK_READONLY);
    if (FAILED(hr)) return hr;
    if (!is_readable(box.pBits, box.RowPitch, box.SlicePitch, extent)) {
        IDirect3DVolumeTexture9_UnlockBox(texture, level);
        return D3DERR_INVALIDCALL;
    }
    for (int64_t z = 0; z < extent->depth; ++z)
        copy_slice(extent, out + z * slice_bytes(extent), (const uint8_t *)box.pBits + z * box.SlicePitch,
                   box.RowPitch);
    return IDirect3DVolumeTexture9_UnlockBox(texture, level);
}

static HRESULT copy_level(IDirect3DBaseTexture9 *texture, D3DRESOURCETYPE type, UINT face, UINT level,
                          const struct Extent *extent, uint8_t *out)
{
    if (type == D3DRTYPE_VOLUMETEXTURE)
        return copy_volume((IDirect3DVolumeTexture9 *)texture, level, extent, out);
    IDirect3DSurface9 *surface;
    HRESULT hr = acquire(texture, type, face, level, &surface);
    if (FAILED(hr)) return hr;
    D3DSURFACE_DESC desc;
    struct Lock held;
    hr = IDirect3DSurface9_GetDesc(surface, &desc);
    if (SUCCEEDED(hr) && ((DWORD)desc.Format != extent->format || desc.Width != extent->width ||
                          desc.Height != extent->height)) hr = D3DERR_INVALIDCALL;
    if (SUCCEEDED(hr)) hr = lock(surface, &desc, &held);
    if (SUCCEEDED(hr)) {
        copy_slice(extent, out, held.rect.pBits, held.rect.Pitch);
        hr = unlock(&held);
    }
    IDirect3DSurface9_Release(surface);
    return hr;
}

static HRESULT save_dds(const char *path, IDirect3DBaseTexture9 *texture, D3DRESOURCETYPE type)
{
    const BOOL cube = type == D3DRTYPE_CUBETEXTURE, volume = type == D3DRTYPE_VOLUMETEXTURE;
    const UINT faces = cube ? 6 : 1, levels = IDirect3DBaseTexture9_GetLevelCount(texture);
    if (!levels || levels > MaxLevels) return D3DERR_INVALIDCALL;

    struct Extent extents[MaxLevels];
    int64_t chain = 0; // the bytes of a face, below 2^53
    for (UINT level = 0; level < levels; ++level) {
        struct Extent *const extent = &extents[level], *const top = &extents[0];
        HRESULT hr = describe_level(texture, type, level, extent);
        if (FAILED(hr)) return hr;
        if (!level) {
            if (!top->width || !top->height || !top->depth || top->width > MaxExtent || top->height > MaxExtent ||
                top->depth > MaxExtent || (cube && top->width != top->height)) return D3DERR_INVALIDCALL;
            // The last possible level is 1x1x1. The largest side has the highest bit.
            if (!((top->width | top->height | top->depth) >> (levels - 1))) return D3DERR_INVALIDCALL;
            hr = check_format(D3DXIFF_DDS, top->format);
            if (FAILED(hr)) return hr;
            // The linear size
            if (is_compressed(top->format) && slice_bytes(top) * top->depth > UINT32_MAX) return D3DERR_INVALIDCALL;
        } else if (extent->format != top->format || extent->width != mip(top->width, level) ||
                   extent->height != mip(top->height, level) || extent->depth != mip(top->depth, level))
            return D3DERR_INVALIDCALL; // Readers of the file expect the usual sizes.
        chain += slice_bytes(extent) * extent->depth;
    }

    const int64_t size = DdsHeaderBytes + chain * faces;
    uint8_t *const data = allocate(size, 0);
    if (!data) return E_OUTOFMEMORY;
    put_dds_header(data, extents[0].format, extents[0].width, extents[0].height,
                   cube ? -1 : volume ? extents[0].depth : 0, levels);
    uint8_t *out = data + DdsHeaderBytes;
    HRESULT hr = D3D_OK;
    for (UINT face = 0; SUCCEEDED(hr) && face < faces; ++face)
        for (UINT level = 0; SUCCEEDED(hr) && level < levels; ++level) {
            hr = copy_level(texture, type, face, level, &extents[level], out);
            out += slice_bytes(&extents[level]) * extents[level].depth;
        }
    return finish(hr, path, data, size);
}

HRESULT WINAPI D3DXSaveTextureToFileA(const char *path, D3DXIMAGE_FILEFORMAT kind, IDirect3DBaseTexture9 *texture,
                                      const PALETTEENTRY *palette)
{
    if (!path || !texture || palette) return D3DERR_INVALIDCALL;
    HRESULT hr = check_kind(kind);
    if (FAILED(hr)) return hr;
    const D3DRESOURCETYPE type = IDirect3DBaseTexture9_GetType(texture);
    if (type != D3DRTYPE_TEXTURE && type != D3DRTYPE_CUBETEXTURE && type != D3DRTYPE_VOLUMETEXTURE)
        return D3DERR_INVALIDCALL;
    if (kind == D3DXIFF_DDS) return save_dds(path, texture, type);
    if (type == D3DRTYPE_VOLUMETEXTURE) return E_NOTIMPL;

    IDirect3DSurface9 *surface;
    hr = acquire(texture, type, 0, 0, &surface);
    if (FAILED(hr)) return hr;
    hr = save_surface(path, kind, surface, NULL);
    IDirect3DSurface9_Release(surface);
    return hr;
}
