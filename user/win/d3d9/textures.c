// Direct3D 9 textures and surfaces: COM objects, lifetime, locks and bindings.
//
// F# computes every layout, region and copy; texture-upload.inc talks to the
// renderer. Each subresource (one level of one face) is a D2 texture of its own.
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d9.h>
#include <stddef.h>
#include <stdint.h>
#include "textures.h"
#include "texture-upload.h"
#include "rbt_gpu_direct.h"
#ifdef D3D9_ENGINE
#include "engine.h"
extern struct RbtDirectGpuDesc *g_rbtDirectGpu;
// In texture-upload.inc.
static HRESULT txUpdate(UINT64 texture, const RECT *area, BOOL whole, D3DFORMAT format, const BYTE *data, UINT pitch);
#else
static struct RbtDirectGpuDesc *g_rbtDirectGpu = NULL;
#endif

// F# exports.
int64_t TexUnit(int64_t format);
int64_t TexLayout(int64_t format, int64_t width, int64_t height, int64_t desc);
int64_t TexRegion(int64_t format, int64_t width, int64_t height, int64_t pitch, int64_t rect);
void TexCopyRows(int64_t dst, int64_t dstPitch, int64_t src, int64_t srcPitch, int64_t rowBytes, int64_t rows);
void TexStretch(int64_t dst, int64_t dstPitch, int64_t dstWidth, int64_t dstHeight,
                int64_t src, int64_t srcPitch, int64_t srcWidth, int64_t srcHeight, int64_t linear, int64_t fill);
void TexFill(int64_t dst, int64_t pitch, int64_t width, int64_t height, int64_t value);

#define TEX_PTR(pointer) ((int64_t)(uintptr_t)(pointer))

enum {
    TexMaxSide = 4096,
    TexMaxBytes = 16 << 20, // CPU storage of one subresource
    TexMaxHdrBytes = 64 << 20, // one HDR target: the transport cap of VirGL's GPU/1
    TexHdrUnit = 8,         // bytes per HDR pixel
    TexTargetCount = 2,     // as in D3DCAPS9.NumSimultaneousRTs
    TexSamplerStates = D3DSAMP_DMAPOFFSET + 1,
    TexSamplers = 3 * 3 * 3 * 2 * 2 * 3, // address u, v, w; mag, min, mip (none/point/linear)
    TexMaxRetained = 2048
};
#define TEX_TARGET (D3DUSAGE_RENDERTARGET | D3DUSAGE_DEPTHSTENCIL)

struct TexResource;

struct TexSurface {
    IDirect3DSurface9 com; // first: this is the COM object
    struct TexResource *parent;
    BYTE *data;            // allocated by the first lock or update
    int64_t pitch, bytes;
    UINT64 texture, view;  // renderer handles, or 0
    UINT64 srgbView;       // of the same texture, created when first sampled as sRGB
    UINT64 frame;          // the last operation that used these handles; see TexFrameDone
    RECT dirty;            // for UpdateTexture; right is 0 if clean
    RECT pending;          // covers what texture lacks of data; right is 0 if nothing
    UINT width, height;
    DWORD lockFlags;
    BOOL locked;
    BOOL stale;            // data is newer than texture
    BOOL complete;         // all of texture has been uploaded from data at least once
};

// A texture, cube texture or standalone surface. Standalone surfaces only expose
// surfaces[0]; all surfaces share their parent's reference count.
struct TexResource {
    union {
        IDirect3DBaseTexture9 base;
        IDirect3DTexture9 texture;
        IDirect3DCubeTexture9 cube;
    } com; // first: this is the COM object
    struct TexResource *next, *previous;
    ULONG refs;  // external references, which together hold one device reference
    ULONG bound; // references by the device, which hold none
    D3DRESOURCETYPE type;
    D3DFORMAT format;
    DWORD usage;
    D3DPOOL pool;
    UINT levels, faces;
    int64_t unit; // bytes per pixel or block; 0 for targets, which have no CPU data
    BOOL implicit;
    DWORD lod, priority;
    struct TexSurface surfaces[];
};

_Static_assert(offsetof(struct TexSurface, com) == 0 && offsetof(struct TexResource, com) == 0,
               "COM objects come first");

// The offsets and values that Programs.fs and Engine.fs rely on.
_Static_assert(offsetof(struct TexSurface, parent) == 8 && offsetof(struct TexSurface, data) == 16 &&
               offsetof(struct TexSurface, pitch) == 24 && offsetof(struct TexSurface, texture) == 40 &&
               offsetof(struct TexSurface, view) == 48 && offsetof(struct TexSurface, srgbView) == 56 &&
               offsetof(struct TexSurface, frame) == 64 && offsetof(struct TexSurface, pending) == 88 &&
               offsetof(struct TexSurface, width) == 104 && offsetof(struct TexSurface, height) == 108 &&
               offsetof(struct TexSurface, lockFlags) == 112 && offsetof(struct TexSurface, locked) == 116 &&
               offsetof(struct TexSurface, stale) == 120 && offsetof(struct TexSurface, complete) == 124 &&
               sizeof(struct TexSurface) == 128, "TexSurface layout");
_Static_assert(offsetof(RECT, left) == 0 && offsetof(RECT, top) == 4 && offsetof(RECT, right) == 8 &&
               offsetof(RECT, bottom) == 12 && sizeof(RECT) == 16, "RECT layout");
_Static_assert(offsetof(struct TexResource, type) == 32 && offsetof(struct TexResource, format) == 36 &&
               offsetof(struct TexResource, usage) == 40 && offsetof(struct TexResource, pool) == 44 &&
               offsetof(struct TexResource, levels) == 48 && offsetof(struct TexResource, faces) == 52 &&
               offsetof(struct TexResource, unit) == 56 && offsetof(struct TexResource, surfaces) == 80,
               "TexResource layout");
_Static_assert(D3DRTYPE_CUBETEXTURE == 5 && D3DUSAGE_RENDERTARGET == 1 && D3DUSAGE_DEPTHSTENCIL == 2 &&
               D3DUSAGE_DYNAMIC == 0x200 && D3DLOCK_READONLY == 0x10, "resource values");
_Static_assert(D3DCUBEMAP_FACE_POSITIVE_X == 0 && D3DCUBEMAP_FACE_NEGATIVE_X == 1 &&
               D3DCUBEMAP_FACE_POSITIVE_Y == 2 && D3DCUBEMAP_FACE_NEGATIVE_Y == 3 &&
               D3DCUBEMAP_FACE_POSITIVE_Z == 4 && D3DCUBEMAP_FACE_NEGATIVE_Z == 5, "face order");
_Static_assert(D3DSAMP_ADDRESSU == 1 && D3DSAMP_ADDRESSV == 2 && D3DSAMP_ADDRESSW == 3 &&
               D3DSAMP_MAGFILTER == 5 && D3DSAMP_MINFILTER == 6 && D3DSAMP_MIPFILTER == 7 &&
               D3DSAMP_SRGBTEXTURE == 11 && D3DTADDRESS_CLAMP == 3 && D3DTEXF_NONE == 0 && D3DTEXF_POINT == 1,
               "sampler values");
_Static_assert(D3DFMT_R8G8B8 == 20 && D3DFMT_A8R8G8B8 == 21 && D3DFMT_X8R8G8B8 == 22 && D3DFMT_R5G6B5 == 23 &&
               D3DFMT_X1R5G5B5 == 24 && D3DFMT_A1R5G5B5 == 25 && D3DFMT_A4R4G4B4 == 26 && D3DFMT_A8 == 28 &&
               D3DFMT_X4R4G4B4 == 30 && D3DFMT_A2B10G10R10 == 31 && D3DFMT_A8B8G8R8 == 32 &&
               D3DFMT_X8B8G8R8 == 33 && D3DFMT_G16R16 == 34 && D3DFMT_A2R10G10B10 == 35 && D3DFMT_L8 == 50 &&
               D3DFMT_A8L8 == 51 && D3DFMT_A4L4 == 52 && D3DFMT_L16 == 81 && D3DFMT_DXT1 == 0x31545844 &&
               D3DFMT_DXT3 == 0x33545844 && D3DFMT_DXT5 == 0x35545844, "format values");

// Shared with Programs.fs and Engine.fs, which are linked into the same image. Not DLL exports.
HRESULT texFindSubresource(UINT stage, UINT face, UINT mip, struct TexSurface **out);
HRESULT texSampler(UINT stage, UINT64 *out);
HRESULT texUse(struct TexSurface *s);
#ifdef D3D9_ENGINE
// Make the renderer's copy current: of the whole cube if it can be sampled as one, or else of this
// surface alone, by texRefresh2D. In Engine.fs.
HRESULT texRefresh(struct TexSurface *s);
// The same for one subresource as a D2 texture, whatever the type of its parent.
HRESULT texRefresh2D(struct TexSurface *s);
#endif

static const IDirect3DTexture9Vtbl texTextureMethods;
static const IDirect3DCubeTexture9Vtbl texCubeMethods;
static const IDirect3DSurface9Vtbl texSurfaceMethods;

static struct {
    IDirect3DDevice9 *device;
    struct TexResource *all;
    struct TexResource *implicitColor, *implicitDepth;
    struct TexSurface *color, *second, *depth; // second is render target 1
    struct TexResource *textures[TexStages]; // by compact stage, as are the states
    DWORD states[TexStages][TexSamplerStates];
    UINT64 samplers[TexSamplers];
    // Replaced or released handles that the current operation still uses. The engine's queued
    // draws may use any handle: TxDestroy flushes them.
    struct { UINT64 texture, view, srgbView; } deferred[TexMaxRetained];
    UINT deferredCount;
    // Handles the operation uses, deferred ones included. Reserving the room when
    // a handle is first used means that deferring it later cannot fail.
    UINT retained;
} tex;
static UINT64 texFrame = 1;

_Static_assert(sizeof tex < 64 * 1024, "zero-filled storage stays small");

// --- formats --------------------------------------------------------------------

static BOOL texIsBlock(D3DFORMAT format)
{
    return format == D3DFMT_DXT1 || format == D3DFMT_DXT3 || format == D3DFMT_DXT5;
}

// Native GPU formats that LockRect backs directly with GPU-mapped DMA staging memory
// so UnlockRect emits a zero-copy GPU DMA upload descriptor without CPU conversion or txEnvelope copies.
static BOOL texIsDirectDmaFormat(D3DFORMAT format)
{
    return format == D3DFMT_A8R8G8B8 || format == D3DFMT_X8R8G8B8 ||
           format == D3DFMT_A8B8G8R8 || format == D3DFMT_X8B8G8R8 ||
           format == D3DFMT_DXT1 || format == D3DFMT_DXT3 || format == D3DFMT_DXT5 ||
           format == D3DFMT_R32F || format == D3DFMT_A16B16G16R16F;
}

static BOOL texIsBackBuffer(D3DFORMAT format)
{
    return format == D3DFMT_X8R8G8B8 || format == D3DFMT_A8R8G8B8;
}

// RGBA16Float in the renderer. It is only a render target: TexUnit is 0, so it has no CPU
// storage, and there is no sRGB view of it.
static BOOL texIsHdr(D3DFORMAT format)
{
    return format == D3DFMT_A16B16G16R16F;
}

static BOOL texIsFloatTarget(D3DFORMAT format)
{
    return format == D3DFMT_A16B16G16R16F || format == D3DFMT_G16R16F || format == D3DFMT_R16F ||
           format == D3DFMT_R32F || format == D3DFMT_A32B32G32R32F;
}

static BOOL texIsColorTarget(D3DFORMAT format)
{
    return texIsBackBuffer(format) || texIsFloatTarget(format);
}

// D32F_LOCKABLE names the renderer's real depth format, but cannot be locked here.
// It can be created, and TexFormat does not advertise it.
//
// D24S8 is backed by Depth24PlusStencil8. Its stencil can be cleared; the device must
// reject stencil testing.
static BOOL texIsDepthTarget(D3DFORMAT format)
{
    return format == D3DFMT_D16 || format == D3DFMT_D24X8 || format == D3DFMT_D24S8 ||
           format == D3DFMT_D32F_LOCKABLE;
}

static UINT texSoftBpp(D3DFORMAT format)
{
    switch ((DWORD)format) {
    case D3DFMT_A16B16G16R16F: return 8;
    case D3DFMT_A16B16G16R16:  return 8;
    case D3DFMT_G16R16F:       return 4;
    case D3DFMT_R16F:          return 2;
    case D3DFMT_R32F:          return 4;
    case D3DFMT_A32B32G32R32F: return 16;
    default:                   return 0;
    }
}

static BYTE texFloatToU8(float v)
{
    if (!(v > 0.0f)) return 0;
    if (v >= 1.0f) return 255;
    return (BYTE)(v * 255.0f + 0.5f);
}

static float texHalfToFloat(uint16_t h)
{
    uint32_t s = ((uint32_t)h & 0x8000u) << 16;
    uint32_t e = (h >> 10) & 0x1Fu;
    uint32_t m = h & 0x3FFu;
    uint32_t bits;
    if (e == 0) {
        if (m == 0) bits = s;
        else {
            float f = (float)m * (1.0f / 16777216.0f);
            return s ? -f : f;
        }
    } else if (e == 31) {
        bits = s | 0x7F800000u | (m << 13);
    } else {
        bits = s | ((e + 112u) << 23) | (m << 13);
    }
    union { uint32_t u; float f; } u = { bits };
    return u.f;
}

static void *texHighAlloc(SIZE_T bytes)
{
    static uintptr_t nextHigh = 0x8120000000ULL;
    SIZE_T aligned = (bytes + 0xFFFFu) & ~(SIZE_T)0xFFFFu;
    if (aligned && nextHigh + aligned <= 0x8280000000ULL) {
        void *p = VirtualAlloc((LPVOID)nextHigh, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (p) {
            nextHigh += aligned;
            return p;
        }
    }
    return VirtualAlloc(NULL, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
}

// Formats with CPU storage. TexUnit is 0 for all others, depth formats included.
static BOOL texIsPlain(D3DFORMAT format)
{
    return TexUnit((int64_t)(DWORD)format) > 0 || texSoftBpp(format) > 0;
}

// Signed normals can be stored and locked, but the renderer cannot sample them.
static BOOL texIsSampled(D3DFORMAT format)
{
    return format != D3DFMT_V8U8 && format != D3DFMT_V16U16 && format != D3DFMT_Q8W8V8U8 && texIsPlain(format);
}

BOOL TexFormat(D3DRESOURCETYPE type, D3DFORMAT format, DWORD usage)
{
    if (type == D3DRTYPE_SURFACE) {
        if (usage == D3DUSAGE_RENDERTARGET) return texIsColorTarget(format);
        // As for textures, blending can be queried alone.
        if ((usage & ~(DWORD)D3DUSAGE_RENDERTARGET) == D3DUSAGE_QUERY_POSTPIXELSHADER_BLENDING)
            return texIsBackBuffer(format);
        if (usage == D3DUSAGE_DEPTHSTENCIL)
            return format == D3DFMT_D16 || format == D3DFMT_D24X8 || format == D3DFMT_D24S8;
        return usage == 0 && texIsPlain(format);
    }
    // Cube textures can be created, but are not advertised: only the engine samples them, and only
    // those that Programs.cubeSurface accepts.
    if (type != D3DRTYPE_TEXTURE) return FALSE;
    const DWORD known = D3DUSAGE_RENDERTARGET | D3DUSAGE_DYNAMIC | D3DUSAGE_QUERY_FILTER |
                        D3DUSAGE_QUERY_POSTPIXELSHADER_BLENDING | D3DUSAGE_QUERY_SRGBREAD;
    if (usage & ~known) return FALSE;
    if ((usage & D3DUSAGE_RENDERTARGET) && (usage & D3DUSAGE_DYNAMIC)) return FALSE;
    if (texIsHdr(format)) {
        if (usage & D3DUSAGE_QUERY_SRGBREAD) return FALSE;
        return TRUE;
    }
    if ((usage & (D3DUSAGE_RENDERTARGET | D3DUSAGE_QUERY_POSTPIXELSHADER_BLENDING)) && !texIsColorTarget(format))
        return FALSE;
    return texIsSampled(format);
}

// --- changed regions --------------------------------------------------------------

static RECT texWhole(const struct TexSurface *s, const RECT *rect)
{
    return rect ? *rect : (RECT){0, 0, (LONG)s->width, (LONG)s->height};
}

static BOOL texIsWhole(const struct TexSurface *s, const RECT *rect)
{
    return !rect->left && !rect->top && rect->right == (LONG)s->width && rect->bottom == (LONG)s->height;
}

// The offset of a rectangle in the data, or negative if the format cannot address it.
static int64_t texRegion(const struct TexSurface *s, const RECT *rect)
{
    const UINT sbpp = texSoftBpp(s->parent->format);
    if (sbpp > 0) {
        if (!rect) return 0;
        if (rect->left < 0 || rect->top < 0 || rect->right <= rect->left || rect->bottom <= rect->top ||
            rect->right > (LONG)s->width || rect->bottom > (LONG)s->height) return -1;
        return (int64_t)rect->top * s->pitch + (int64_t)rect->left * (int64_t)sbpp;
    }
    return TexRegion((int64_t)(DWORD)s->parent->format, s->width, s->height, s->pitch, TEX_PTR(rect));
}

// Extend a region, which is empty if its right is 0.
static void texExtend(RECT *region, const RECT *area)
{
    if (region->right == 0) {
        *region = *area;
        return;
    }
    if (area->left < region->left) region->left = area->left;
    if (area->top < region->top) region->top = area->top;
    if (area->right > region->right) region->right = area->right;
    if (area->bottom > region->bottom) region->bottom = area->bottom;
}

// Record what the next upload must cover: a valid rectangle, or everything.
static void texPend(struct TexSurface *s, const RECT *rect)
{
    const RECT area = texWhole(s, texIsBlock(s->parent->format) ? NULL : rect);
    texExtend(&s->pending, &area);
}

// The data changed, anywhere.
static void texChanged(struct TexSurface *s)
{
    texPend(s, NULL);
    s->stale = TRUE;
}

// --- renderer handles -------------------------------------------------------------

static void texRetire(struct TexSurface *s)
{
    if (!s->texture && !s->view && !s->srgbView) return;
    if (s->frame == texFrame) {
        tex.deferred[tex.deferredCount].texture = s->texture;
        tex.deferred[tex.deferredCount].view = s->view;
        tex.deferred[tex.deferredCount].srgbView = s->srgbView;
        ++tex.deferredCount;
    } else {
        TxDestroy(s->texture, s->view, s->srgbView, 0);
    }
    s->texture = s->view = s->srgbView = s->frame = 0;
}

#ifdef D3D9_ENGINE
// Update the renderer's texture in place, keeping its views. Earlier draws are submitted first
// and the renderer works in order, so they still see the old contents. The current operation has
// not been submitted: if it uses the texture already, only a new one will do. Returns S_FALSE,
// having done nothing, if the texture must be replaced.
static HRESULT texUpdate(const struct TexSurface *s)
{
    if (!s->view || !s->data || s->frame == texFrame) return S_FALSE;
    RECT area = s->pending;
    BOOL whole = !s->complete || texIsWhole(s, &area);
    int64_t offset = whole ? 0 : texRegion(s, &area);
    if (offset < 0) { // as in TexDeviceUpdateTexture
        whole = TRUE;
        offset = 0;
    }
    if (whole) area = texWhole(s, NULL);
    return txUpdate(s->texture, &area, whole, s->parent->format, s->data + offset, (UINT)s->pitch);
}
#endif

// Make the renderer's copy current. Unless texUpdate can do it, changed data goes to a new
// texture, so that draws already queued keep what they were issued with. After a failure the
// data is still stale.
//
// This makes a D2 texture of the one subresource. In the engine, texRefresh is in Engine.fs: it
// gives a cube texture that can be sampled as one a single renderer texture with a cube view, and
// calls texRefresh2D for everything else.
static BOOL texAllocate(struct TexSurface *s);
#ifdef D3D9_ENGINE
HRESULT texRefresh2D(struct TexSurface *s)
#else
static HRESULT texRefresh(struct TexSurface *s)
#endif
{
    const struct TexResource *r = s->parent;
    if (s->view && (!s->stale || (r->usage & TEX_TARGET))) return S_OK;
    const UINT sbpp = !(r->usage & TEX_TARGET) ? texSoftBpp(r->format) : 0;
    if (sbpp > 0) {
        const SIZE_T outPitch = (SIZE_T)s->width * 4u;
        const SIZE_T outBytes = outPitch * (SIZE_T)s->height;
        BYTE *conv = texHighAlloc(outBytes);
        if (!conv) return E_OUTOFMEMORY;
        if (s->data) {
            for (UINT y = 0; y < s->height; ++y) {
                const BYTE *src = s->data + (SIZE_T)y * (SIZE_T)s->pitch;
                BYTE *dst = conv + (SIZE_T)y * outPitch;
                for (UINT x = 0; x < s->width; ++x) {
                    BYTE cr = 0, cg = 0, cb = 0, ca = 255;
                    if (r->format == D3DFMT_A16B16G16R16F) {
                        const uint16_t *p = (const uint16_t *)(src + x * 8u);
                        cr = texFloatToU8(texHalfToFloat(p[0]));
                        cg = texFloatToU8(texHalfToFloat(p[1]));
                        cb = texFloatToU8(texHalfToFloat(p[2]));
                        ca = texFloatToU8(texHalfToFloat(p[3]));
                    } else if (r->format == D3DFMT_A16B16G16R16) {
                        const uint16_t *p = (const uint16_t *)(src + x * 8u);
                        cr = (BYTE)(p[0] >> 8); cg = (BYTE)(p[1] >> 8);
                        cb = (BYTE)(p[2] >> 8); ca = (BYTE)(p[3] >> 8);
                    } else if (r->format == D3DFMT_G16R16F) {
                        const uint16_t *p = (const uint16_t *)(src + x * 4u);
                        cr = texFloatToU8(texHalfToFloat(p[0]));
                        cg = texFloatToU8(texHalfToFloat(p[1]));
                    } else if (r->format == D3DFMT_R16F) {
                        const uint16_t *p = (const uint16_t *)(src + x * 2u);
                        cr = cg = cb = texFloatToU8(texHalfToFloat(p[0]));
                    } else if (r->format == D3DFMT_R32F) {
                        const float *p = (const float *)(src + x * 4u);
                        cr = cg = cb = texFloatToU8(p[0]);
                    } else if (r->format == D3DFMT_A32B32G32R32F) {
                        const float *p = (const float *)(src + x * 16u);
                        cr = texFloatToU8(p[0]); cg = texFloatToU8(p[1]);
                        cb = texFloatToU8(p[2]); ca = texFloatToU8(p[3]);
                    }
                    // D3DFMT_A8R8G8B8 in memory (little-endian): B, G, R, A.
                    dst[x * 4u + 0u] = cb;
                    dst[x * 4u + 1u] = cg;
                    dst[x * 4u + 2u] = cr;
                    dst[x * 4u + 3u] = ca;
                }
            }
        }
        UINT64 texture = 0, view = 0;
        HRESULT hr = TxUpload(&texture, &view, s->width, s->height, D3DFMT_A8R8G8B8, conv, (UINT)outPitch, r->usage);
        VirtualFree(conv, 0, MEM_RELEASE);
        if (FAILED(hr)) return hr;
        texRetire(s);
        s->texture = texture;
        s->view = view;
        s->complete = s->data != NULL;
        s->pending.right = 0;
        s->stale = FALSE;
        return S_OK;
    }
    HRESULT hr = S_FALSE;
#ifdef D3D9_ENGINE
    hr = texUpdate(s);
    if (FAILED(hr)) return hr;
#endif
    if (hr == S_FALSE) {
        if (!(r->usage & TEX_TARGET) && !s->data) {
            if (!texAllocate(s)) return E_OUTOFMEMORY;
        }
        UINT64 texture = 0, view = 0;
        hr = TxUpload(&texture, &view, s->width, s->height, r->format, s->data, (UINT)s->pitch, r->usage);
        if (FAILED(hr)) return hr;
        texRetire(s);
        s->texture = texture;
        s->view = view;
    }
    s->complete = s->data != NULL;
    s->pending.right = 0;
    s->stale = FALSE;
    return S_OK;
}

// Keep the current handles until TexFrameDone.
HRESULT texUse(struct TexSurface *s)
{
    if (s->frame == texFrame) return S_OK;
    if (tex.retained >= TexMaxRetained) return D3DERR_OUTOFVIDEOMEMORY;
    ++tex.retained;
    s->frame = texFrame;
    return S_OK;
}

void TexFrameDone(void)
{
    const UINT count = tex.deferredCount;
    tex.deferredCount = 0;
    tex.retained = 0;
    ++texFrame;
    for (UINT i = 0; i < count; ++i)
        TxDestroy(tex.deferred[i].texture, tex.deferred[i].view, tex.deferred[i].srgbView, 0);
}

// --- creation and lifetime ----------------------------------------------------------

static BOOL texAllocate(struct TexSurface *s)
{
    if (!s->data) {
        // Direct zero-copy DMA path: native GPU formats allocate straight from the
        // process's IOMMU-mapped DMA staging pool so LockRect returns a GPU-visible pointer.
        if (texIsDirectDmaFormat(s->parent->format)) {
            s->data = (BYTE *)rbtGpuDirectDmaAlloc(g_rbtDirectGpu, (uint64_t)s->bytes, 256);
        }
        if (!s->data) {
            s->data = texHighAlloc((SIZE_T)s->bytes);
        }
    }
    return s->data != NULL;
}

static void texDestroy(struct TexResource *r)
{
    if (r->previous) r->previous->next = r->next;
    else tex.all = r->next;
    if (r->next) r->next->previous = r->previous;
    for (UINT i = 0; i < r->faces * r->levels; ++i) {
        struct TexSurface *s = &r->surfaces[i];
        texRetire(s);
        if (s->data && !rbtGpuDirectDmaGpuVa(g_rbtDirectGpu, s->data))
            VirtualFree(s->data, 0, MEM_RELEASE);
    }
    VirtualFree(r, 0, MEM_RELEASE);
}

static ULONG texAddRef(struct TexResource *r)
{
    const ULONG refs = ++r->refs;
    if (refs == 1) D3d9DeviceRef(TRUE);
    return refs;
}

static ULONG texRelease(struct TexResource *r)
{
    if (!r->refs) return 0;
    const ULONG refs = --r->refs;
    if (!refs) {
        if (!r->bound) texDestroy(r);
        // This may shut the device down, which frees bound resources. r is dead.
        D3d9DeviceRef(FALSE);
    }
    return refs;
}

static void texUnbind(struct TexResource *r)
{
    if (r && --r->bound == 0 && !r->refs) texDestroy(r);
}

static void texBindSurface(struct TexSurface **slot, struct TexSurface *s)
{
    struct TexSurface *old = *slot;
    if (s) ++s->parent->bound;
    *slot = s;
    if (old) texUnbind(old->parent);
}

static void texBindTexture(UINT stage, struct TexResource *r)
{
    struct TexResource *old = tex.textures[stage];
    if (r) ++r->bound;
    tex.textures[stage] = r;
    texUnbind(old);
}

// Record a change to a level and the levels below it, for UpdateTexture. The
// rectangle, if any, is within the level.
static void texMark(struct TexResource *r, UINT face, UINT level, const RECT *rect)
{
    for (UINT l = level; l < r->levels; ++l) {
        struct TexSurface *s = &r->surfaces[face * r->levels + l];
        const LONG width = (LONG)s->width, height = (LONG)s->height;
        LONG left = 0, top = 0, right = width, bottom = height;
        if (rect && !texIsBlock(r->format)) {
            const UINT shift = l - level;
            left = rect->left >> shift;
            top = rect->top >> shift;
            right = ((rect->right - 1) >> shift) + 1;
            bottom = ((rect->bottom - 1) >> shift) + 1;
            // Halving an odd size drops its last column or row.
            if (left >= width) left = width - 1;
            if (top >= height) top = height - 1;
            if (right > width) right = width;
            if (bottom > height) bottom = height;
        }
        texExtend(&s->dirty, &(RECT){left, top, right, bottom});
    }
}

// The arguments are valid. The result has no references yet.
static HRESULT texCreate(D3DRESOURCETYPE type, UINT width, UINT height, UINT levels, D3DFORMAT format,
                         DWORD usage, D3DPOOL pool, BOOL implicit, struct TexResource **out)
{
    const UINT faces = type == D3DRTYPE_CUBETEXTURE ? 6 : 1;
    const SIZE_T size = sizeof(struct TexResource) + (SIZE_T)(faces * levels) * sizeof(struct TexSurface);
    struct TexResource *r = texHighAlloc(size);
    if (!r) return E_OUTOFMEMORY;
    if (type == D3DRTYPE_CUBETEXTURE) r->com.cube.lpVtbl = &texCubeMethods;
    else if (type == D3DRTYPE_TEXTURE) r->com.texture.lpVtbl = &texTextureMethods;
    r->type = type;
    r->format = format;
    r->usage = usage;
    r->pool = pool;
    r->levels = levels;
    r->faces = faces;
    r->implicit = implicit;
    r->unit = (usage & TEX_TARGET) ? 0 : (texSoftBpp(format) ? (int64_t)texSoftBpp(format) : TexUnit((int64_t)(DWORD)format));
    r->next = tex.all;
    if (tex.all) tex.all->previous = r;
    tex.all = r;

    HRESULT hr = S_OK;
    for (UINT i = 0; i < faces * levels && SUCCEEDED(hr); ++i) {
        struct TexSurface *s = &r->surfaces[i];
        const UINT level = i % levels;
        s->com.lpVtbl = &texSurfaceMethods;
        s->parent = r;
        s->width = width >> level ? width >> level : 1;
        s->height = height >> level ? height >> level : 1;
        if (!(usage & TEX_TARGET)) {
            const UINT sbpp = texSoftBpp(format);
            if (sbpp > 0) {
                const int64_t pitch = (int64_t)s->width * (int64_t)sbpp;
                const int64_t bytes = pitch * (int64_t)s->height;
                if (bytes <= 0 || bytes > TexMaxHdrBytes) {
                    hr = D3DERR_OUTOFVIDEOMEMORY;
                } else {
                    s->pitch = pitch;
                    s->bytes = bytes;
                }
            } else {
                int64_t desc[3];
                const int64_t bytes = TexLayout((int64_t)(DWORD)format, s->width, s->height, TEX_PTR(desc));
                if (bytes <= 0 || bytes > TexMaxBytes) {
                    hr = D3DERR_OUTOFVIDEOMEMORY;
                } else {
                    s->pitch = desc[0];
                    s->bytes = bytes;
                }
            }
        } else if (texIsHdr(format) && (UINT64)s->width * s->height * TexHdrUnit > TexMaxHdrBytes) {
            // Each level is a renderer texture of its own, and the first is the largest.
            hr = D3DERR_OUTOFVIDEOMEMORY;
        } else if (!implicit) {
            hr = texRefresh(s);
        }
    }
    if (FAILED(hr)) {
        texDestroy(r);
        return hr;
    }
    // A new texture is dirty everywhere.
    for (UINT face = 0; face < faces; ++face) texMark(r, face, 0, NULL);
    *out = r;
    return S_OK;
}

static BOOL texSizeValid(UINT width, UINT height)
{
    return width - 1 < TexMaxSide && height - 1 < TexMaxSide;
}

static BOOL texPoolValid(D3DPOOL pool)
{
    return pool == D3DPOOL_DEFAULT || pool == D3DPOOL_MANAGED || pool == D3DPOOL_SYSTEMMEM || pool == D3DPOOL_SCRATCH;
}

static HRESULT texCreateTexture(D3DRESOURCETYPE type, UINT width, UINT height, UINT levels, DWORD usage,
                                D3DFORMAT format, D3DPOOL pool, const HANDLE *shared, struct TexResource **out)
{
    if (!texSizeValid(width, height) || !texPoolValid(pool)) return D3DERR_INVALIDCALL;
    if (shared || (usage & ~(DWORD)(D3DUSAGE_DYNAMIC | D3DUSAGE_RENDERTARGET))) return D3DERR_NOTAVAILABLE;
    if ((usage & D3DUSAGE_DYNAMIC) && pool != D3DPOOL_DEFAULT && pool != D3DPOOL_SYSTEMMEM) return D3DERR_INVALIDCALL;
    if (usage & D3DUSAGE_RENDERTARGET) {
        if (pool != D3DPOOL_DEFAULT || (usage & D3DUSAGE_DYNAMIC)) return D3DERR_INVALIDCALL;
        if (!texIsColorTarget(format)) return D3DERR_NOTAVAILABLE;
        if (texIsFloatTarget(format) && format != D3DFMT_A16B16G16R16F) format = D3DFMT_A16B16G16R16F;
        if (texIsHdr(format) && type != D3DRTYPE_TEXTURE) return D3DERR_NOTAVAILABLE;
    } else if (pool == D3DPOOL_DEFAULT || pool == D3DPOOL_MANAGED) {
        if (!texIsSampled(format)) return D3DERR_NOTAVAILABLE;
    } else if (!texIsPlain(format)) {
        return D3DERR_NOTAVAILABLE;
    }
    if (texIsBlock(format) && ((width | height) & 3)) return D3DERR_INVALIDCALL;
    UINT most = 1;
    for (UINT side = width > height ? width : height; side > 1; side >>= 1) ++most;
    if (levels > most) return D3DERR_INVALIDCALL;
    return texCreate(type, width, height, levels ? levels : most, format, usage, pool, FALSE, out);
}

static HRESULT texCreateSurface(UINT width, UINT height, D3DFORMAT format, DWORD usage, D3DPOOL pool,
                                const HANDLE *shared, IDirect3DSurface9 **out)
{
    if (!texSizeValid(width, height)) return D3DERR_INVALIDCALL;
    if (shared) return D3DERR_NOTAVAILABLE;
    struct TexResource *r = NULL;
    const HRESULT hr = texCreate(D3DRTYPE_SURFACE, width, height, 1, format, usage, pool, FALSE, &r);
    if (FAILED(hr)) return hr;
    texAddRef(r);
    *out = &r->surfaces[0].com;
    return S_OK;
}

// --- methods shared by all resources ------------------------------------------------

static BOOL texSameIid(const IID *a, const IID *b)
{
    if (a->Data1 != b->Data1 || a->Data2 != b->Data2 || a->Data3 != b->Data3) return FALSE;
    for (int i = 0; i < 8; ++i)
        if (a->Data4[i] != b->Data4[i]) return FALSE;
    return TRUE;
}

static HRESULT texQuery(struct TexResource *r, void *self, const IID *iid, void **out,
                        const IID *own, const IID *base)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!iid) return E_POINTER;
    if (!texSameIid(iid, &IID_IUnknown) && !texSameIid(iid, &IID_IDirect3DResource9) &&
        !texSameIid(iid, own) && !texSameIid(iid, base)) return E_NOINTERFACE;
    texAddRef(r);
    *out = self;
    return S_OK;
}

static HRESULT texGetDevice(IDirect3DDevice9 **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = tex.device;
    if (!tex.device) return D3DERR_INVALIDCALL;
    D3d9DeviceRef(TRUE);
    return S_OK;
}

// Priorities only exist in the managed pool.
static DWORD texSetPriority(struct TexResource *r, DWORD priority)
{
    const DWORD old = r->priority;
    if (r->pool == D3DPOOL_MANAGED) r->priority = priority;
    return old;
}

static BOOL texIsBeingWritten(const struct TexSurface *s)
{
    return s->locked && !(s->lockFlags & D3DLOCK_READONLY);
}

// Whether the current lock changes what the renderer should have. With NO_DIRTY_UPDATE a
// managed texture is only updated after AddDirtyRect. In the default pool the application has
// written to the texture itself.
static BOOL texLockUploads(const struct TexSurface *s)
{
    return texIsBeingWritten(s) &&
           !((s->lockFlags & D3DLOCK_NO_DIRTY_UPDATE) && s->parent->pool == D3DPOOL_MANAGED);
}

// PreLoad cannot report a failure; the draw will try again and does. If the upload finds that
// earlier draws failed, the device is lost.
static void texPreLoad(struct TexSurface *s)
{
    const struct TexResource *r = s->parent;
    if (r->type != D3DRTYPE_SURFACE && (r->pool == D3DPOOL_DEFAULT || r->pool == D3DPOOL_MANAGED) &&
        !texIsBeingWritten(s)) texRefresh(s);
}

static void texPreLoadAll(struct TexResource *r)
{
    for (UINT i = 0; i < r->faces * r->levels; ++i) texPreLoad(&r->surfaces[i]);
}

static struct TexSurface *texAt(struct TexResource *r, UINT face, UINT level)
{
    return face < r->faces && level < r->levels ? &r->surfaces[face * r->levels + level] : NULL;
}

static HRESULT texDesc(const struct TexSurface *s, D3DSURFACE_DESC *out)
{
    if (!s || !out) return D3DERR_INVALIDCALL;
    out->Format = s->parent->format;
    out->Type = D3DRTYPE_SURFACE;
    out->Usage = s->parent->usage;
    out->Pool = s->parent->pool;
    out->MultiSampleType = D3DMULTISAMPLE_NONE;
    out->MultiSampleQuality = 0;
    out->Width = s->width;
    out->Height = s->height;
    return S_OK;
}

static HRESULT texGetSurface(struct TexSurface *s, IDirect3DSurface9 **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    if (!s) return D3DERR_INVALIDCALL;
    texAddRef(s->parent);
    *out = &s->com;
    return S_OK;
}

extern unsigned long __cdecl DbgPrint(const char *fmt, ...);
static uint32_t tex_us_fail = 0, tex_sr_fail = 0, tex_lk_fail = 0;

static HRESULT texLock(struct TexSurface *s, D3DLOCKED_RECT *out, const RECT *rect, DWORD flags)
{
    if (!out) return D3DERR_INVALIDCALL;
    out->Pitch = 0;
    out->pBits = NULL;
    if (!s || s->locked) return D3DERR_INVALIDCALL;
    struct TexResource *r = s->parent;
    const DWORD known = D3DLOCK_READONLY | D3DLOCK_DISCARD | D3DLOCK_NOSYSLOCK | D3DLOCK_DONOTWAIT |
                        D3DLOCK_NO_DIRTY_UPDATE;
    if (flags & ~known) return D3DERR_INVALIDCALL;
    // Discarding applies to the whole level, so it excludes a rectangle.
    if ((flags & D3DLOCK_DISCARD) && (rect || (flags & D3DLOCK_READONLY) || !(r->usage & D3DUSAGE_DYNAMIC)))
        return D3DERR_INVALIDCALL;
    // Targets live in the renderer only unless backed by a lockable CPU shadow surface.
    if (r->usage & TEX_TARGET) {
        if ((r->usage & D3DUSAGE_RENDERTARGET) && texIsBackBuffer(r->format)) {
            if (!s->bytes) {
                s->pitch = (int64_t)s->width * 4;
                s->bytes = s->pitch * (int64_t)s->height;
            }
            const int64_t offset = rect ? ((int64_t)rect->top * s->pitch + (int64_t)rect->left * 4) : 0;
            if (!texAllocate(s)) return E_OUTOFMEMORY;
            s->locked = TRUE;
            s->lockFlags = flags | D3DLOCK_READONLY;
            out->Pitch = (INT)s->pitch;
            out->pBits = s->data + offset;
            return S_OK;
        }
        return D3DERR_INVALIDCALL;
    }
    if (r->type != D3DRTYPE_SURFACE && r->pool == D3DPOOL_DEFAULT && !(r->usage & D3DUSAGE_DYNAMIC)) {
        if (++tex_lk_fail <= 8) DbgPrint("[TEX] LockRect FAIL(def) #%u fmt=0x%x %ux%u use=0x%x flg=0x%x\n",
                                         tex_lk_fail, (unsigned)r->format, s->width, s->height, (unsigned)r->usage, (unsigned)flags);
        return D3DERR_INVALIDCALL;
    }
    const int64_t offset = texRegion(s, rect);
    if (offset < 0) {
        if (++tex_lk_fail <= 8) DbgPrint("[TEX] LockRect FAIL(reg) #%u fmt=0x%x %ux%u rect=%ld,%ld-%ld,%ld\n",
                                         tex_lk_fail, (unsigned)r->format, s->width, s->height,
                                         rect ? rect->left : -1L, rect ? rect->top : -1L, rect ? rect->right : -1L, rect ? rect->bottom : -1L);
        return D3DERR_INVALIDCALL;
    }
    if (!texAllocate(s)) return E_OUTOFMEMORY;
    if (!(flags & (D3DLOCK_READONLY | D3DLOCK_NO_DIRTY_UPDATE))) {
        const UINT index = (UINT)(s - r->surfaces);
        texMark(r, index / r->levels, index % r->levels, rect);
    }
    s->locked = TRUE;
    s->lockFlags = flags;
    // Nothing uploads this surface before texUnlock makes it stale.
    if (texLockUploads(s)) texPend(s, rect);
    out->Pitch = (INT)s->pitch;
    out->pBits = s->data + offset;
    return S_OK;
}

static HRESULT texUnlock(struct TexSurface *s)
{
    if (!s || !s->locked) return D3DERR_INVALIDCALL;
    if (texLockUploads(s)) {
        BOOL uploadedDirect = FALSE;
        struct RbtDirectGpuDesc *desc = rbtGpuDirectValid(g_rbtDirectGpu);
        const struct TexResource *r = s->parent;
        if (desc && s->data && r->type == D3DRTYPE_TEXTURE &&
            (r->pool == D3DPOOL_DEFAULT || r->pool == D3DPOOL_MANAGED) &&
            texIsDirectDmaFormat(r->format)) {
            const uint64_t baseGpuVa = rbtGpuDirectDmaGpuVa(desc, s->data);
            if (baseGpuVa) {
                if (!s->texture) {
                    const UINT64 texH = D3d9NextHandle();
                    const UINT64 viewH = D3d9NextHandle();
                    const uint64_t ext = ((uint64_t)s->width) | (((uint64_t)s->height) << 32);
                    const uint64_t fmtUsage = ((uint64_t)(uint32_t)r->format) | (((uint64_t)r->usage) << 32);
                    if (rbtGpuDirectEmitCmd(desc, RBT_GPU_CMD_CREATE_TEX, RBT_GPU_FLAG_ZERO_COPY_DMA,
                                            texH, viewH, ext, fmtUsage)) {
                        s->texture = texH;
                        s->view = viewH;
                    }
                }
                if (s->texture) {
                    RECT area = (!s->complete || s->pending.right == 0 || texIsWhole(s, &s->pending) ||
                                 texIsBlock(r->format))
                                    ? texWhole(s, NULL)
                                    : s->pending;
                    int64_t offset = texIsWhole(s, &area) ? 0 : texRegion(s, &area);
                    if (offset < 0) {
                        area = texWhole(s, NULL);
                        offset = 0;
                    }
                    const uint32_t w = (uint32_t)(area.right - area.left);
                    const uint32_t h = (uint32_t)(area.bottom - area.top);
                    const uint32_t rows = texIsBlock(r->format) ? ((h + 3u) >> 2) : h;
                    if (rbtGpuDirectEmitDmaTex(desc, s->texture, baseGpuVa + (uint64_t)offset,
                                               (uint32_t)area.left, (uint32_t)area.top,
                                               w, rows, (uint32_t)s->pitch, (uint32_t)r->format)) {
                        s->complete = TRUE;
                        s->pending.right = 0;
                        s->stale = FALSE;
                        uploadedDirect = TRUE;
                    }
                }
            }
        }
        if (!uploadedDirect) s->stale = TRUE;
    }
    s->locked = FALSE;
    s->lockFlags = 0;
    return S_OK;
}

static HRESULT texAddDirty(struct TexResource *r, UINT face, const RECT *rect)
{
    const struct TexSurface *top = texAt(r, face, 0);
    if (!top) return D3DERR_INVALIDCALL;
    if (rect && (rect->left < 0 || rect->top < 0 || rect->right <= rect->left || rect->bottom <= rect->top ||
                 rect->right > (LONG)top->width || rect->bottom > (LONG)top->height)) return D3DERR_INVALIDCALL;
    texMark(r, face, 0, rect);
    for (UINT level = 0; level < r->levels; ++level) texChanged(&r->surfaces[face * r->levels + level]);
    return S_OK;
}

static DWORD texSetLod(struct TexResource *r, DWORD lod)
{
    const DWORD old = r->lod;
    if (r->pool == D3DPOOL_MANAGED) r->lod = lod < r->levels ? lod : r->levels - 1;
    return old;
}

// --- IDirect3DTexture9 and IDirect3DCubeTexture9 --------------------------------------

// There is no private data and no mipmap generation: textures with
// D3DUSAGE_AUTOGENMIPMAP cannot be created, so GenerateMipSubLevels has no work.
#define TEX_BASE(prefix, type, iid, kind) \
    static struct TexResource *prefix##Of(type *self) { return (struct TexResource *)self; } \
    static HRESULT WINAPI prefix##Query(type *self, REFIID wanted, void **out) \
    { return texQuery(prefix##Of(self), self, wanted, out, &iid, &IID_IDirect3DBaseTexture9); } \
    static ULONG WINAPI prefix##AddRef(type *self) { return texAddRef(prefix##Of(self)); } \
    static ULONG WINAPI prefix##Release(type *self) { return texRelease(prefix##Of(self)); } \
    static HRESULT WINAPI prefix##Device(type *, IDirect3DDevice9 **out) { return texGetDevice(out); } \
    static HRESULT WINAPI prefix##SetData(type *, REFGUID, const void *, DWORD, DWORD) { return D3DERR_NOTAVAILABLE; } \
    static HRESULT WINAPI prefix##GetData(type *, REFGUID, void *, DWORD *) { return D3DERR_NOTFOUND; } \
    static HRESULT WINAPI prefix##FreeData(type *, REFGUID) { return D3DERR_NOTFOUND; } \
    static DWORD WINAPI prefix##SetPriority(type *self, DWORD value) { return texSetPriority(prefix##Of(self), value); } \
    static DWORD WINAPI prefix##GetPriority(type *self) { return prefix##Of(self)->priority; } \
    static void WINAPI prefix##PreLoad(type *self) { texPreLoadAll(prefix##Of(self)); } \
    static D3DRESOURCETYPE WINAPI prefix##Type(type *) { return kind; } \
    static DWORD WINAPI prefix##SetLod(type *self, DWORD lod) { return texSetLod(prefix##Of(self), lod); } \
    static DWORD WINAPI prefix##GetLod(type *self) { return prefix##Of(self)->lod; } \
    static DWORD WINAPI prefix##Levels(type *self) { return prefix##Of(self)->levels; } \
    static HRESULT WINAPI prefix##SetFilter(type *, D3DTEXTUREFILTERTYPE) { return D3DERR_NOTAVAILABLE; } \
    static D3DTEXTUREFILTERTYPE WINAPI prefix##GetFilter(type *) { return D3DTEXF_NONE; } \
    static void WINAPI prefix##Generate(type *) {} \
    static HRESULT WINAPI prefix##Desc(type *self, UINT level, D3DSURFACE_DESC *out) \
    { return texDesc(texAt(prefix##Of(self), 0, level), out); }
#define TEX_BASE_SLOTS(prefix) \
    .QueryInterface = prefix##Query, .AddRef = prefix##AddRef, .Release = prefix##Release, \
    .GetDevice = prefix##Device, .SetPrivateData = prefix##SetData, .GetPrivateData = prefix##GetData, \
    .FreePrivateData = prefix##FreeData, .SetPriority = prefix##SetPriority, .GetPriority = prefix##GetPriority, \
    .PreLoad = prefix##PreLoad, .GetType = prefix##Type, .SetLOD = prefix##SetLod, .GetLOD = prefix##GetLod, \
    .GetLevelCount = prefix##Levels, .SetAutoGenFilterType = prefix##SetFilter, \
    .GetAutoGenFilterType = prefix##GetFilter, .GenerateMipSubLevels = prefix##Generate, \
    .GetLevelDesc = prefix##Desc

TEX_BASE(texFlat, IDirect3DTexture9, IID_IDirect3DTexture9, D3DRTYPE_TEXTURE)
TEX_BASE(texCube, IDirect3DCubeTexture9, IID_IDirect3DCubeTexture9, D3DRTYPE_CUBETEXTURE)

static HRESULT WINAPI texFlatSurface(IDirect3DTexture9 *self, UINT level, IDirect3DSurface9 **out)
{
    return texGetSurface(texAt(texFlatOf(self), 0, level), out);
}

static HRESULT WINAPI texFlatLock(IDirect3DTexture9 *self, UINT level, D3DLOCKED_RECT *out,
                                  const RECT *rect, DWORD flags)
{
    return texLock(texAt(texFlatOf(self), 0, level), out, rect, flags);
}

static HRESULT WINAPI texFlatUnlock(IDirect3DTexture9 *self, UINT level)
{
    return texUnlock(texAt(texFlatOf(self), 0, level));
}

static HRESULT WINAPI texFlatDirty(IDirect3DTexture9 *self, const RECT *rect)
{
    return texAddDirty(texFlatOf(self), 0, rect);
}

static HRESULT WINAPI texCubeSurface(IDirect3DCubeTexture9 *self, D3DCUBEMAP_FACES face, UINT level,
                                     IDirect3DSurface9 **out)
{
    return texGetSurface(texAt(texCubeOf(self), (UINT)face, level), out);
}

static HRESULT WINAPI texCubeLock(IDirect3DCubeTexture9 *self, D3DCUBEMAP_FACES face, UINT level,
                                  D3DLOCKED_RECT *out, const RECT *rect, DWORD flags)
{
    return texLock(texAt(texCubeOf(self), (UINT)face, level), out, rect, flags);
}

static HRESULT WINAPI texCubeUnlock(IDirect3DCubeTexture9 *self, D3DCUBEMAP_FACES face, UINT level)
{
    return texUnlock(texAt(texCubeOf(self), (UINT)face, level));
}

static HRESULT WINAPI texCubeDirty(IDirect3DCubeTexture9 *self, D3DCUBEMAP_FACES face, const RECT *rect)
{
    return texAddDirty(texCubeOf(self), (UINT)face, rect);
}

static const IDirect3DTexture9Vtbl texTextureMethods = {
    TEX_BASE_SLOTS(texFlat), .GetSurfaceLevel = texFlatSurface,
    .LockRect = texFlatLock, .UnlockRect = texFlatUnlock, .AddDirtyRect = texFlatDirty
};
static const IDirect3DCubeTexture9Vtbl texCubeMethods = {
    TEX_BASE_SLOTS(texCube), .GetCubeMapSurface = texCubeSurface,
    .LockRect = texCubeLock, .UnlockRect = texCubeUnlock, .AddDirtyRect = texCubeDirty
};

// --- IDirect3DSurface9 ------------------------------------------------------------------

static struct TexSurface *texSurfaceOf(IDirect3DSurface9 *self) { return (struct TexSurface *)self; }

static HRESULT WINAPI texSurfaceQuery(IDirect3DSurface9 *self, REFIID iid, void **out)
{
    return texQuery(texSurfaceOf(self)->parent, self, iid, out, &IID_IDirect3DSurface9, &IID_IDirect3DSurface9);
}

static ULONG WINAPI texSurfaceAddRef(IDirect3DSurface9 *self) { return texAddRef(texSurfaceOf(self)->parent); }
static ULONG WINAPI texSurfaceRelease(IDirect3DSurface9 *self) { return texRelease(texSurfaceOf(self)->parent); }
static HRESULT WINAPI texSurfaceDevice(IDirect3DSurface9 *, IDirect3DDevice9 **out) { return texGetDevice(out); }
static HRESULT WINAPI texSurfaceSetData(IDirect3DSurface9 *, REFGUID, const void *, DWORD, DWORD) { return D3DERR_NOTAVAILABLE; }
static HRESULT WINAPI texSurfaceGetData(IDirect3DSurface9 *, REFGUID, void *, DWORD *) { return D3DERR_NOTFOUND; }
static HRESULT WINAPI texSurfaceFreeData(IDirect3DSurface9 *, REFGUID) { return D3DERR_NOTFOUND; }

static DWORD WINAPI texSurfaceSetPriority(IDirect3DSurface9 *self, DWORD value)
{
    return texSetPriority(texSurfaceOf(self)->parent, value);
}

static DWORD WINAPI texSurfaceGetPriority(IDirect3DSurface9 *self) { return texSurfaceOf(self)->parent->priority; }
static void WINAPI texSurfacePreLoad(IDirect3DSurface9 *self) { texPreLoad(texSurfaceOf(self)); }
static D3DRESOURCETYPE WINAPI texSurfaceType(IDirect3DSurface9 *) { return D3DRTYPE_SURFACE; }

// The container of a level is its texture; that of any other surface is the device.
static HRESULT WINAPI texSurfaceContainer(IDirect3DSurface9 *self, REFIID iid, void **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    struct TexResource *r = texSurfaceOf(self)->parent;
    if (r->type == D3DRTYPE_TEXTURE) return texFlatQuery(&r->com.texture, iid, out);
    if (r->type == D3DRTYPE_CUBETEXTURE) return texCubeQuery(&r->com.cube, iid, out);
    return tex.device ? tex.device->lpVtbl->QueryInterface(tex.device, iid, out) : D3DERR_INVALIDCALL;
}

static HRESULT WINAPI texSurfaceDesc(IDirect3DSurface9 *self, D3DSURFACE_DESC *out)
{
    return texDesc(texSurfaceOf(self), out);
}

static HRESULT WINAPI texSurfaceLock(IDirect3DSurface9 *self, D3DLOCKED_RECT *out, const RECT *rect, DWORD flags)
{
    return texLock(texSurfaceOf(self), out, rect, flags);
}

static HRESULT WINAPI texSurfaceUnlock(IDirect3DSurface9 *self) { return texUnlock(texSurfaceOf(self)); }

static HRESULT WINAPI texSurfaceGetDC(IDirect3DSurface9 *, HDC *out)
{
    if (out) *out = NULL;
    return D3DERR_NOTAVAILABLE;
}

static HRESULT WINAPI texSurfaceReleaseDC(IDirect3DSurface9 *, HDC) { return D3DERR_NOTAVAILABLE; }

static const IDirect3DSurface9Vtbl texSurfaceMethods = {
    .QueryInterface = texSurfaceQuery, .AddRef = texSurfaceAddRef, .Release = texSurfaceRelease,
    .GetDevice = texSurfaceDevice, .SetPrivateData = texSurfaceSetData, .GetPrivateData = texSurfaceGetData,
    .FreePrivateData = texSurfaceFreeData, .SetPriority = texSurfaceSetPriority,
    .GetPriority = texSurfaceGetPriority, .PreLoad = texSurfacePreLoad, .GetType = texSurfaceType,
    .GetContainer = texSurfaceContainer, .GetDesc = texSurfaceDesc,
    .LockRect = texSurfaceLock, .UnlockRect = texSurfaceUnlock,
    .GetDC = texSurfaceGetDC, .ReleaseDC = texSurfaceReleaseDC
};

// --- creation methods ---------------------------------------------------------------------

HRESULT WINAPI TexDeviceCreateTexture(IDirect3DDevice9 *, UINT width, UINT height, UINT levels, DWORD usage,
                                      D3DFORMAT format, D3DPOOL pool, IDirect3DTexture9 **out, HANDLE *shared)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    struct TexResource *r = NULL;
    const HRESULT hr = texCreateTexture(D3DRTYPE_TEXTURE, width, height, levels, usage, format, pool, shared, &r);
    if (FAILED(hr)) return hr;
    texAddRef(r);
    *out = &r->com.texture;
    return S_OK;
}

HRESULT WINAPI TexDeviceCreateCubeTexture(IDirect3DDevice9 *, UINT edge, UINT levels, DWORD usage,
                                          D3DFORMAT format, D3DPOOL pool, IDirect3DCubeTexture9 **out, HANDLE *shared)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    struct TexResource *r = NULL;
    const HRESULT hr = texCreateTexture(D3DRTYPE_CUBETEXTURE, edge, edge, levels, usage, format, pool, shared, &r);
    if (FAILED(hr)) return hr;
    texAddRef(r);
    *out = &r->com.cube;
    return S_OK;
}

HRESULT WINAPI TexDeviceCreateRenderTarget(IDirect3DDevice9 *, UINT width, UINT height, D3DFORMAT format,
                                           D3DMULTISAMPLE_TYPE samples, DWORD quality, BOOL lockable,
                                           IDirect3DSurface9 **out, HANDLE *shared)
{
    (void)lockable;
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    if (samples != D3DMULTISAMPLE_NONE || quality || !texIsColorTarget(format)) return D3DERR_NOTAVAILABLE;
    if (texIsFloatTarget(format) && format != D3DFMT_A16B16G16R16F) format = D3DFMT_A16B16G16R16F;
    return texCreateSurface(width, height, format, D3DUSAGE_RENDERTARGET, D3DPOOL_DEFAULT, shared, out);
}

// Discard is a permission, which is not used.
HRESULT WINAPI TexDeviceCreateDepthStencilSurface(IDirect3DDevice9 *, UINT width, UINT height, D3DFORMAT format,
                                                  D3DMULTISAMPLE_TYPE samples, DWORD quality, BOOL,
                                                  IDirect3DSurface9 **out, HANDLE *shared)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    if (samples != D3DMULTISAMPLE_NONE || quality || !texIsDepthTarget(format)) return D3DERR_NOTAVAILABLE;
    return texCreateSurface(width, height, format, D3DUSAGE_DEPTHSTENCIL, D3DPOOL_DEFAULT, shared, out);
}

HRESULT WINAPI TexDeviceCreateOffscreenPlainSurface(IDirect3DDevice9 *, UINT width, UINT height, D3DFORMAT format,
                                                    D3DPOOL pool, IDirect3DSurface9 **out, HANDLE *shared)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    if (!texPoolValid(pool) || pool == D3DPOOL_MANAGED) return D3DERR_INVALIDCALL;
    if (!texIsPlain(format)) return D3DERR_NOTAVAILABLE;
    return texCreateSurface(width, height, format, 0, pool, shared, out);
}

HRESULT WINAPI TexDeviceEvictManagedResources(IDirect3DDevice9 *)
{
    for (struct TexResource *r = tex.all; r; r = r->next)
        if (r->pool == D3DPOOL_MANAGED)
            for (UINT i = 0; i < r->faces * r->levels; ++i) texRetire(&r->surfaces[i]);
#ifdef D3D9_ENGINE
    return D3d9FlushDraws(); // Fails if destroying a texture lost the device.
#else
    return S_OK;
#endif
}

// --- render targets -------------------------------------------------------------------------

HRESULT WINAPI TexDeviceGetBackBuffer(IDirect3DDevice9 *, UINT chain, UINT index, D3DBACKBUFFER_TYPE type,
                                      IDirect3DSurface9 **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    if (chain || index || type != D3DBACKBUFFER_TYPE_MONO || !tex.implicitColor) return D3DERR_INVALIDCALL;
    return texGetSurface(&tex.implicitColor->surfaces[0], out);
}

static struct TexSurface *texCheckSurface(IDirect3DSurface9 *surface, DWORD usage)
{
    if (!surface || surface->lpVtbl != &texSurfaceMethods) return NULL;
    struct TexSurface *s = texSurfaceOf(surface);
    return (s->parent->usage & usage) == usage ? s : NULL;
}

HRESULT WINAPI TexDeviceSetRenderTarget(IDirect3DDevice9 *, DWORD index, IDirect3DSurface9 *surface)
{
    struct TexSurface *s = texCheckSurface(surface, D3DUSAGE_RENDERTARGET);
    if (index >= TexTargetCount || (!s && (surface || !index))) return D3DERR_INVALIDCALL;
    if (index) {
        // Applications change the targets one by one, so TexTargets checks that they agree.
        texBindSurface(&tex.second, s);
        return S_OK;
    }
    texBindSurface(&tex.color, s);
    D3d9TargetChanged(s->width, s->height);
    return S_OK;
}

HRESULT WINAPI TexDeviceGetRenderTarget(IDirect3DDevice9 *, DWORD index, IDirect3DSurface9 **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    if (index >= TexTargetCount) return D3DERR_INVALIDCALL;
    struct TexSurface *s = index ? tex.second : tex.color;
    return s ? texGetSurface(s, out) : D3DERR_NOTFOUND;
}

HRESULT WINAPI TexDeviceSetDepthStencilSurface(IDirect3DDevice9 *, IDirect3DSurface9 *surface)
{
    struct TexSurface *s = texCheckSurface(surface, D3DUSAGE_DEPTHSTENCIL);
    if (surface && !s) return D3DERR_INVALIDCALL;
    texBindSurface(&tex.depth, s);
    return S_OK;
}

HRESULT WINAPI TexDeviceGetDepthStencilSurface(IDirect3DDevice9 *, IDirect3DSurface9 **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    return tex.depth ? texGetSurface(tex.depth, out) : D3DERR_NOTFOUND;
}

HRESULT TexDepthFormat(D3DFORMAT *format)
{
    if (!format) return D3DERR_INVALIDCALL;
    *format = tex.depth ? tex.depth->parent->format : D3DFMT_UNKNOWN;
    return S_OK;
}

HRESULT TexColorFormat(D3DFORMAT *format)
{
    if (!format) return D3DERR_INVALIDCALL;
    *format = tex.color ? tex.color->parent->format : D3DFMT_UNKNOWN;
    return S_OK;
}

// Whether the bound targets can be used together. This has no side effects.
static BOOL texTargetsAgree(void)
{
    const struct TexSurface *color = tex.color, *second = tex.second, *depth = tex.depth;
    // RGCS requires all targets to have exactly the same size.
    if (!color || (depth && (depth->width != color->width || depth->height != color->height))) return FALSE;
    // The color targets share one pipeline state, so they also need the same format.
    return !second || (second != color && second->width == color->width && second->height == color->height &&
                       second->parent->format == color->parent->format);
}

HRESULT TexTargets(UINT64 *colorView,UINT64 *depthView, UINT *width, UINT *height)
{
    if (!colorView || !depthView || !width || !height) return D3DERR_INVALIDCALL;
    *colorView = 0;
    *depthView = UINT64_MAX;
    *width = *height = 0;
    if (!texTargetsAgree()) return D3DERR_INVALIDCALL;
    struct TexSurface *color = tex.color, *second = tex.second, *depth = tex.depth;
    HRESULT hr = color->parent->implicit ? S_OK : texUse(color);
    if (SUCCEEDED(hr) && second && !second->parent->implicit) hr = texUse(second);
    if (SUCCEEDED(hr) && depth && !depth->parent->implicit) hr = texUse(depth);
    if (FAILED(hr)) return hr;
    *colorView = color->view; // 0 for implicit surfaces
    if (depth) *depthView = depth->view;
    *width = color->width;
    *height = color->height;
    return S_OK;
}

HRESULT TexSecondTarget(UINT64 *view)
{
    if (!view) return D3DERR_INVALIDCALL;
    *view = tex.second ? tex.second->view : UINT64_MAX;
    return S_OK;
}

// --- updates ----------------------------------------------------------------------------------

static void texCopy(struct TexSurface *dst, int64_t dstOffset, const struct TexSurface *src, int64_t srcOffset,
                    LONG width, LONG height)
{
    const struct TexResource *r = dst->parent;
    const BOOL block = texIsBlock(r->format);
    const int64_t columns = block ? (width + 3) / 4 : width;
    const int64_t rows = block ? (height + 3) / 4 : height;
    TexCopyRows(TEX_PTR(dst->data + dstOffset), dst->pitch, TEX_PTR(src->data + srcOffset), src->pitch,
                columns * r->unit, rows);
    texChanged(dst);
}

HRESULT WINAPI TexDeviceUpdateSurface(IDirect3DDevice9 *, IDirect3DSurface9 *source, const RECT *rect,
                                      IDirect3DSurface9 *destination, const POINT *point)
{
    struct TexSurface *src = texCheckSurface(source, 0), *dst = texCheckSurface(destination, 0);
    if (!src || !dst || src->parent->pool != D3DPOOL_SYSTEMMEM || dst->parent->pool != D3DPOOL_DEFAULT ||
        src->parent->format != dst->parent->format || src->locked || dst->locked ||
        (dst->parent->usage & D3DUSAGE_DEPTHSTENCIL)) {
        if (++tex_us_fail <= 8)
            DbgPrint("[TEX] UpdateSurface FAIL #%u sPool=%u dPool=%u sFmt=0x%x dFmt=0x%x dUse=0x%x\n",
                     tex_us_fail, src ? (unsigned)src->parent->pool : 99u, dst ? (unsigned)dst->parent->pool : 99u,
                     src ? (unsigned)src->parent->format : 0u, dst ? (unsigned)dst->parent->format : 0u,
                     dst ? (unsigned)dst->parent->usage : 0u);
        return D3DERR_INVALIDCALL;
    }
    if (dst->parent->usage & D3DUSAGE_RENDERTARGET) {
        if (++tex_us_fail <= 8) DbgPrint("[TEX] UpdateSurface FAIL(RT) #%u fmt=0x%x\n", tex_us_fail, (unsigned)dst->parent->format);
        return D3DERR_NOTAVAILABLE;
    }
    const int64_t srcOffset = texRegion(src, rect);
    if (srcOffset < 0) {
        if (++tex_us_fail <= 8) DbgPrint("[TEX] UpdateSurface FAIL(srcOff) #%u fmt=0x%x\n", tex_us_fail, (unsigned)src->parent->format);
        return D3DERR_INVALIDCALL;
    }
    const LONG width = rect ? rect->right - rect->left : (LONG)src->width;
    const LONG height = rect ? rect->bottom - rect->top : (LONG)src->height;
    const LONG x = point ? point->x : 0, y = point ? point->y : 0;
    if (x < 0 || y < 0 || x > TexMaxSide || y > TexMaxSide) return D3DERR_INVALIDCALL;
    const RECT target = {x, y, x + width, y + height};
    const BOOL whole = !x && !y && width == (LONG)dst->width && height == (LONG)dst->height;
    const int64_t dstOffset = texRegion(dst, whole ? NULL : &target);
    if (dstOffset < 0) {
        if (++tex_us_fail <= 8) DbgPrint("[TEX] UpdateSurface FAIL(dstOff) #%u fmt=0x%x xy=%ld,%ld wh=%ld,%ld dst=%ux%u\n",
                                         tex_us_fail, (unsigned)dst->parent->format, x, y, width, height, dst->width, dst->height);
        return D3DERR_INVALIDCALL;
    }
    if (!texAllocate(src) || !texAllocate(dst)) return E_OUTOFMEMORY;
    texCopy(dst, dstOffset, src, srcOffset, width, height);
    return S_OK;
}

static struct TexResource *texCheckTexture(IDirect3DBaseTexture9 *texture)
{
    struct TexResource *r = (struct TexResource *)texture;
    if (!r || (r->com.texture.lpVtbl != &texTextureMethods && r->com.cube.lpVtbl != &texCubeMethods)) return NULL;
    return r;
}

HRESULT WINAPI TexDeviceUpdateTexture(IDirect3DDevice9 *, IDirect3DBaseTexture9 *source,
                                      IDirect3DBaseTexture9 *destination)
{
    static uint32_t ut_ok = 0, ut_fail = 0;
    struct TexResource *src = texCheckTexture(source), *dst = texCheckTexture(destination);
    if (!src || !dst || src->type != dst->type || src->format != dst->format ||
        src->pool != D3DPOOL_SYSTEMMEM || dst->pool != D3DPOOL_DEFAULT) {
        if (++ut_fail <= 8) DbgPrint("[TEX] UpdateTexture FAIL(arg) #%u sPool=%u dPool=%u sFmt=0x%x dFmt=0x%x\n",
                                     ut_fail, src ? (unsigned)src->pool : 99u, dst ? (unsigned)dst->pool : 99u,
                                     src ? (unsigned)src->format : 0u, dst ? (unsigned)dst->format : 0u);
        return D3DERR_INVALIDCALL;
    }
    if (dst->usage & TEX_TARGET) {
        if (++ut_fail <= 8) DbgPrint("[TEX] UpdateTexture FAIL(RT) #%u\n", ut_fail);
        return D3DERR_NOTAVAILABLE;
    }
    // The destination may start at a smaller level of the source.
    UINT skip = 0;
    while (skip < src->levels && (src->surfaces[skip].width != dst->surfaces[0].width ||
                                  src->surfaces[skip].height != dst->surfaces[0].height)) ++skip;
    if (src->levels - skip < dst->levels) {
        if (++ut_fail <= 8) DbgPrint("[TEX] UpdateTexture FAIL(lv) #%u sLv=%u dLv=%u skip=%u s=%ux%u d=%ux%u\n",
                                     ut_fail, src->levels, dst->levels, skip,
                                     src->surfaces[0].width, src->surfaces[0].height,
                                     dst->surfaces[0].width, dst->surfaces[0].height);
        return D3DERR_INVALIDCALL;
    }
    // Check and allocate everything first, so that a failure changes nothing.
    for (UINT i = 0; i < src->faces * src->levels; ++i)
        if (src->surfaces[i].locked) {
            if (++ut_fail <= 8) DbgPrint("[TEX] UpdateTexture FAIL(slock) #%u\n", ut_fail);
            return D3DERR_INVALIDCALL;
        }
    for (UINT i = 0; i < dst->faces * dst->levels; ++i)
        if (dst->surfaces[i].locked) {
            if (++ut_fail <= 8) DbgPrint("[TEX] UpdateTexture FAIL(dlock) #%u\n", ut_fail);
            return D3DERR_INVALIDCALL;
        }
    for (UINT face = 0; face < dst->faces; ++face)
        for (UINT level = 0; level < dst->levels; ++level) {
            const struct TexSurface *from = texAt(src, face, level + skip);
            if (from->data && from->dirty.right && !texAllocate(texAt(dst, face, level))) return E_OUTOFMEMORY;
        }
    for (UINT face = 0; face < dst->faces; ++face)
        for (UINT level = 0; level < dst->levels; ++level) {
            const struct TexSurface *from = texAt(src, face, level + skip);
            struct TexSurface *to = texAt(dst, face, level);
            // A level that was never written has undefined contents: leave the destination.
            if (!from->data || !from->dirty.right) continue;
            const RECT *dirty = &from->dirty;
            const int64_t offset = texIsWhole(from, dirty) ? -1 : texRegion(from, dirty);
            // Both have the same layout. A scaled rectangle that the format cannot
            // address (packed pixel pairs) becomes the whole level.
            if (offset < 0) texCopy(to, 0, from, 0, (LONG)from->width, (LONG)from->height);
            else texCopy(to, offset, from, offset, dirty->right - dirty->left, dirty->bottom - dirty->top);
        }
    for (UINT i = 0; i < src->faces * src->levels; ++i) src->surfaces[i].dirty.right = 0;
    if (++ut_ok <= 4) DbgPrint("[TEX] UpdateTexture OK #%u fmt=0x%x %ux%u\n", ut_ok, (unsigned)dst->format, dst->surfaces[0].width, dst->surfaces[0].height);
    return S_OK;
}

#ifdef D3D9_ENGINE
// --- readback, stretching and fills -------------------------------------------------------------

// The only copy of a target is the renderer's: pixels pass through temporary memory. The Tx
// functions flush queued draws first, and then wait for all of them, so it is current.

static BOOL texIsTarget(const struct TexSurface *s) { return (s->parent->usage & D3DUSAGE_RENDERTARGET) != 0; }

// Bits to set in a copy that involves this format: X8 reads and stores as opaque.
static DWORD texOpaque(D3DFORMAT format) { return format == D3DFMT_X8R8G8B8 ? 0xff000000 : 0; }

static HRESULT texTargetHandle(struct TexSurface *s, UINT64 *texture)
{
    if (s->parent->implicit) {
        *texture = EngineBackTexture();
    } else {
        const HRESULT hr = texRefresh(s);
        if (FAILED(hr)) return hr;
        *texture = s->texture;
    }
    return *texture ? S_OK : D3DERR_DEVICELOST;
}

static HRESULT texCheckBlit(const struct TexSurface *s, const RECT *rect)
{
    if (!s || s->parent->pool != D3DPOOL_DEFAULT || s->locked) return D3DERR_INVALIDCALL;
    if (!texIsBackBuffer(s->parent->format)) return D3DERR_NOTAVAILABLE;
    return texRegion(s, rect) < 0 ? D3DERR_INVALIDCALL : S_OK;
}

HRESULT WINAPI TexDeviceGetRenderTargetData(IDirect3DDevice9 *, IDirect3DSurface9 *source,
                                            IDirect3DSurface9 *destination)
{
    struct TexSurface *src = texCheckSurface(source, D3DUSAGE_RENDERTARGET), *dst = texCheckSurface(destination, 0);
    if (!src || !dst || dst->parent->pool != D3DPOOL_SYSTEMMEM || dst->locked ||
        src->parent->format != dst->parent->format || src->width != dst->width || src->height != dst->height)
        return D3DERR_INVALIDCALL;
    if (!texIsBackBuffer(src->parent->format)) return D3DERR_NOTAVAILABLE;
    UINT64 texture = 0;
    HRESULT hr = texTargetHandle(src, &texture);
    if (FAILED(hr)) return hr;
    if (!texAllocate(dst)) return E_OUTOFMEMORY;
    // Even a failed read may have changed some rows.
    struct TexResource *r = dst->parent;
    const UINT index = (UINT)(dst - r->surfaces);
    texMark(r, index / r->levels, index % r->levels, NULL);
    texChanged(dst);
    hr = TxReadPixels(texture, 0, 0, src->width, src->height, dst->data, (UINT)dst->pitch);
    const DWORD fill = texOpaque(r->format);
    if (SUCCEEDED(hr) && fill)
        TexStretch(TEX_PTR(dst->data), dst->pitch, dst->width, dst->height,
                   TEX_PTR(dst->data), dst->pitch, dst->width, dst->height, FALSE, fill);
    return hr;
}

HRESULT WINAPI TexDeviceStretchRect(IDirect3DDevice9 *, IDirect3DSurface9 *source, const RECT *sourceRect,
                                    IDirect3DSurface9 *destination, const RECT *destinationRect,
                                    D3DTEXTUREFILTERTYPE filter)
{
    struct TexSurface *src = texCheckSurface(source, 0), *dst = texCheckSurface(destination, 0);
    if (filter != D3DTEXF_NONE && filter != D3DTEXF_POINT && filter != D3DTEXF_LINEAR) return D3DERR_INVALIDCALL;
    HRESULT hr = texCheckBlit(src, sourceRect);
    if (SUCCEEDED(hr)) hr = texCheckBlit(dst, destinationRect);
    if (FAILED(hr)) {
        if (++tex_sr_fail <= 8) DbgPrint("[TEX] StretchRect FAIL #%u sFmt=0x%x dFmt=0x%x hr=0x%08x\n",
                                         tex_sr_fail, src ? (unsigned)src->parent->format : 0u,
                                         dst ? (unsigned)dst->parent->format : 0u, (unsigned)hr);
        return hr;
    }
    const BOOL read = texIsTarget(src), write = texIsTarget(dst);
    // Direct3D only writes to targets, and from one offscreen plain surface to another.
    if (!write && (read || src->parent->type != D3DRTYPE_SURFACE || dst->parent->type != D3DRTYPE_SURFACE))
        return D3DERR_INVALIDCALL;
    const RECT from = texWhole(src, sourceRect), to = texWhole(dst, destinationRect);
    const UINT srcWidth = (UINT)(from.right - from.left), srcHeight = (UINT)(from.bottom - from.top);
    const UINT width = (UINT)(to.right - to.left), height = (UINT)(to.bottom - to.top);
    const BOOL same = width == srcWidth && height == srcHeight;
    if (src == dst && !same) return D3DERR_INVALIDCALL;

    UINT64 srcTexture = 0, dstTexture = 0;
    if (read) hr = texTargetHandle(src, &srcTexture);
    if (SUCCEEDED(hr) && write) hr = texTargetHandle(dst, &dstTexture);
    if (FAILED(hr)) return hr;
    if (read && write && src != dst && same && src->parent->format == dst->parent->format &&
        width == src->width && height == src->height && width == dst->width && height == dst->height)
        return TxCopyTarget(srcTexture, dstTexture, width, height);

    if ((!read && !texAllocate(src)) || (!write && !texAllocate(dst))) return E_OUTOFMEMORY;
    // Rectangles of one surface may overlap, so that copy needs a temporary result too.
    const BOOL indirect = write || src == dst;
    const SIZE_T inputBytes = read ? (SIZE_T)srcWidth * srcHeight * 4 : 0;
    const SIZE_T outputBytes = indirect ? (SIZE_T)width * height * 4 : 0;
    BYTE *scratch = NULL;
    if (inputBytes + outputBytes) {
        scratch = VirtualAlloc(NULL, inputBytes + outputBytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (!scratch) return E_OUTOFMEMORY;
    }
    const BYTE *input = read ? scratch : src->data + texRegion(src, sourceRect);
    const int64_t inputPitch = read ? (int64_t)srcWidth * 4 : src->pitch;
    BYTE *output = indirect ? scratch + inputBytes : dst->data + texRegion(dst, destinationRect);
    const int64_t outputPitch = indirect ? (int64_t)width * 4 : dst->pitch;

    if (read) hr = TxReadPixels(srcTexture, (UINT)from.left, (UINT)from.top, srcWidth, srcHeight, scratch,
                                (UINT)inputPitch);
    if (SUCCEEDED(hr)) {
        TexStretch(TEX_PTR(output), outputPitch, width, height, TEX_PTR(input), inputPitch, srcWidth, srcHeight,
                   filter == D3DTEXF_LINEAR, texOpaque(src->parent->format) | texOpaque(dst->parent->format));
        if (write) {
            hr = TxWritePixels(dstTexture, (UINT)to.left, (UINT)to.top, width, height, output, (UINT)outputPitch);
        } else {
            if (indirect) TexCopyRows(TEX_PTR(dst->data + texRegion(dst, destinationRect)), dst->pitch,
                                      TEX_PTR(output), outputPitch, outputPitch, height);
            texChanged(dst);
        }
    }
    if (scratch) VirtualFree(scratch, 0, MEM_RELEASE);
    return hr;
}

HRESULT WINAPI TexDeviceColorFill(IDirect3DDevice9 *, IDirect3DSurface9 *surface, const RECT *rect, D3DCOLOR color)
{
    struct TexSurface *s = texCheckSurface(surface, 0);
    HRESULT hr = texCheckBlit(s, rect);
    if (FAILED(hr)) return hr;
    // Of textures, only targets can be filled.
    if (!texIsTarget(s) && s->parent->type != D3DRTYPE_SURFACE) return D3DERR_INVALIDCALL;
    const RECT area = texWhole(s, rect);
    const UINT width = (UINT)(area.right - area.left), height = (UINT)(area.bottom - area.top);
    const DWORD value = color | texOpaque(s->parent->format);
    if (!texIsTarget(s)) {
        if (!texAllocate(s)) return E_OUTOFMEMORY;
        TexFill(TEX_PTR(s->data + texRegion(s, rect)), s->pitch, width, height, value);
        texChanged(s);
        return S_OK;
    }
    UINT64 texture = 0;
    hr = texTargetHandle(s, &texture);
    if (FAILED(hr)) return hr;
    const UINT pitch = width * 4;
    BYTE *pixels = VirtualAlloc(NULL, (SIZE_T)pitch * height, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!pixels) return E_OUTOFMEMORY;
    TexFill(TEX_PTR(pixels), pitch, width, height, value);
    hr = TxWritePixels(texture, (UINT)area.left, (UINT)area.top, width, height, pixels, pitch);
    VirtualFree(pixels, 0, MEM_RELEASE);
    return hr;
}
#endif

// --- textures and samplers of the device --------------------------------------------------------

_Static_assert(D3DDMAPSAMPLER == 256 && D3DVERTEXTEXTURESAMPLER0 == 257 &&
               D3DVERTEXTEXTURESAMPLER3 == D3DVERTEXTEXTURESAMPLER0 + TexVertexStages - 1, "sampler stages");

// Convert Direct3D's number of a stage. The displacement sampler exists in the API, but not here.
static HRESULT texFindStage(DWORD stage, UINT *index)
{
    *index = TexCompactStage(stage);
    if (*index < TexStages) return S_OK;
    return stage == D3DDMAPSAMPLER ? D3DERR_NOTAVAILABLE : D3DERR_INVALIDCALL;
}

HRESULT WINAPI TexDeviceSetTexture(IDirect3DDevice9 *, DWORD stage, IDirect3DBaseTexture9 *texture)
{
    UINT index;
    const HRESULT hr = texFindStage(stage, &index);
    if (FAILED(hr)) return hr;
    struct TexResource *r = texCheckTexture(texture);
    if (texture && (!r || r->pool == D3DPOOL_SYSTEMMEM || r->pool == D3DPOOL_SCRATCH)) return D3DERR_INVALIDCALL;
    texBindTexture(index, r);
    return S_OK;
}

// Unlike GetSamplerState, this works on a pure device too: it returns a COM interface,
// with a reference for the caller as usual.
HRESULT WINAPI TexDeviceGetTexture(IDirect3DDevice9 *, DWORD stage, IDirect3DBaseTexture9 **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    UINT index;
    const HRESULT hr = texFindStage(stage, &index);
    if (FAILED(hr)) return hr;
    struct TexResource *r = tex.textures[index];
    if (r) {
        texAddRef(r);
        *out = &r->com.base;
    }
    return S_OK;
}

static HRESULT texCheckState(D3DSAMPLERSTATETYPE type, DWORD value)
{
    switch (type) {
    case D3DSAMP_ADDRESSU: case D3DSAMP_ADDRESSV: case D3DSAMP_ADDRESSW:
        if (value == D3DTADDRESS_WRAP || value == D3DTADDRESS_MIRROR || value == D3DTADDRESS_CLAMP) return S_OK;
        return value == D3DTADDRESS_BORDER || value == D3DTADDRESS_MIRRORONCE ? D3DERR_NOTAVAILABLE : D3DERR_INVALIDCALL;
    case D3DSAMP_MAGFILTER: case D3DSAMP_MINFILTER:
        if (value == D3DTEXF_POINT || value == D3DTEXF_LINEAR || value == D3DTEXF_ANISOTROPIC) return S_OK;
        return value == D3DTEXF_NONE || value > D3DTEXF_GAUSSIANQUAD ? D3DERR_INVALIDCALL : D3DERR_NOTAVAILABLE;
    case D3DSAMP_MIPFILTER:
        if (value == D3DTEXF_NONE || value == D3DTEXF_POINT || value == D3DTEXF_LINEAR) return S_OK;
        return value > D3DTEXF_GAUSSIANQUAD ? D3DERR_INVALIDCALL : D3DERR_NOTAVAILABLE;
    // Stored only. The first two have no effect without border addressing or
    // anisotropic filtering, nor the third with D3DTEXF_NONE as the MIPFILTER.
    case D3DSAMP_BORDERCOLOR: case D3DSAMP_MAXANISOTROPY: case D3DSAMP_MAXMIPLEVEL:
    case D3DSAMP_MIPMAPLODBIAS:
        return S_OK;
    case D3DSAMP_SRGBTEXTURE: // a boolean: any nonzero value selects the sRGB view
        return S_OK;
    case D3DSAMP_ELEMENTINDEX: case D3DSAMP_DMAPOFFSET:
        return value ? D3DERR_NOTAVAILABLE : S_OK;
    default:
        return D3DERR_INVALIDCALL;
    }
}

HRESULT WINAPI TexDeviceSetSamplerState(IDirect3DDevice9 *, DWORD stage, D3DSAMPLERSTATETYPE type, DWORD value)
{
    UINT index;
    HRESULT hr = texFindStage(stage, &index);
    if (SUCCEEDED(hr)) hr = texCheckState(type, value);
    if (FAILED(hr)) return hr;
    // While a state block is being recorded, the change belongs to it alone.
    if (!D3d9RecordSampler(stage, type, value)) tex.states[index][type] = value;
    return S_OK;
}

HRESULT TexReadSampler(DWORD stage, D3DSAMPLERSTATETYPE key, DWORD *out)
{
    if (!out) return D3DERR_INVALIDCALL;
    UINT index;
    const HRESULT hr = texFindStage(stage, &index);
    if (FAILED(hr)) return hr;
    if (key < D3DSAMP_ADDRESSU || key > D3DSAMP_DMAPOFFSET) return D3DERR_INVALIDCALL;
    *out = tex.states[index][key];
    return S_OK;
}

HRESULT WINAPI TexDeviceGetSamplerState(IDirect3DDevice9 *, DWORD stage, D3DSAMPLERSTATETYPE type, DWORD *out)
{
    return D3d9Pure() ? D3DERR_INVALIDCALL : TexReadSampler(stage, type, out);
}

// There are few enough distinct samplers to keep each until shutdown.
HRESULT texSampler(UINT stage, UINT64 *out)
{
    const DWORD *state = tex.states[stage];
    // CubeRules.validSampler in rbt-gpu requires ClampToEdge + Nearest/Nearest/Nearest for cube maps.
    const BOOL isCube = (stage < TexStages && tex.textures[stage] &&
                         tex.textures[stage]->type == D3DRTYPE_CUBETEXTURE);
    const DWORD u = isCube ? D3DTADDRESS_CLAMP : state[D3DSAMP_ADDRESSU];
    const DWORD v = isCube ? D3DTADDRESS_CLAMP : state[D3DSAMP_ADDRESSV];
    const DWORD w = isCube ? D3DTADDRESS_CLAMP : state[D3DSAMP_ADDRESSW];
    const DWORD mag = isCube ? D3DTEXF_POINT :
                      ((state[D3DSAMP_MAGFILTER] >= D3DTEXF_LINEAR) ? D3DTEXF_LINEAR : D3DTEXF_POINT);
    const DWORD min = isCube ? D3DTEXF_POINT :
                      ((state[D3DSAMP_MINFILTER] >= D3DTEXF_LINEAR) ? D3DTEXF_LINEAR : D3DTEXF_POINT);
    const DWORD mip = isCube ? 0u :
                      (state[D3DSAMP_MIPFILTER] == D3DTEXF_NONE ? 0u :
                       (state[D3DSAMP_MIPFILTER] == D3DTEXF_LINEAR ? 2u : 1u));
    _Static_assert(D3DTADDRESS_WRAP == 1 && D3DTADDRESS_MIRROR == 2 && D3DTADDRESS_CLAMP == 3 &&
                   D3DTEXF_NONE == 0 && D3DTEXF_POINT == 1 && D3DTEXF_LINEAR == 2, "sampler index");
    const DWORD index = (u - 1) + 3 * (v - 1) + 9 * (w - 1) + 27 * (mag - 1) + 54 * (min - 1) + 108 * mip;
    if (index >= TexSamplers) return D3DERR_INVALIDCALL; // no device yet
    if (!tex.samplers[index]) {
        UINT64 sampler = 0;
        const UINT mipFilter = mip == 0u ? D3DTEXF_NONE : (mip == 2u ? D3DTEXF_LINEAR : D3DTEXF_POINT);
        const HRESULT hr = TxSampler(&sampler, u, v, w, mag, min, mipFilter);
        if (FAILED(hr)) return hr;
        tex.samplers[index] = sampler;
    }
    *out = tex.samplers[index];
    return S_OK;
}

static BOOL texReadsSrgb(UINT stage) { return tex.states[stage][D3DSAMP_SRGBTEXTURE] != 0; }

// The surface that a draw would sample, NULL if nothing is bound, or why it cannot. This and
// texFindSampled have no side effects: TexValidate relies on that.
// Programs.fs calls this for each face of a cube texture.
HRESULT texFindSubresource(UINT stage, UINT face, UINT mip, struct TexSurface **out)
{
    *out = NULL;
    if (stage >= TexStages) return D3DERR_INVALIDCALL;
    struct TexResource *r = tex.textures[stage];
    if (!r) return S_OK;
    struct TexSurface *s = texAt(r, face, mip);
    // Neither half-written data nor any level of a current target's texture can be sampled.
    if (!s || texIsBeingWritten(s) || (tex.color && tex.color->parent == r) ||
        (tex.second && tex.second->parent == r)) return D3DERR_INVALIDCALL;
    // The renderer would refuse such a view, and close the connection.
    if (texReadsSrgb(stage) && texIsHdr(r->format)) return D3DERR_NOTAVAILABLE;
    *out = s;
    return S_OK;
}

void TexDiagBound(uint64_t samplerMask)
{
    for (UINT st = 0; st < 16; ++st) {
        if (!((samplerMask >> st) & 1ULL)) continue;
        struct TexResource *r = tex.textures[st];
        if (!r) {
            DbgPrint("[D3D9]     s%u: NULL\n", st);
            continue;
        }
        struct TexSurface *s0 = &r->surfaces[0];
        uint32_t px0 = 0, pxMid = 0;
        if (s0->data && s0->bytes >= 4) {
            px0 = *(const uint32_t *)s0->data;
            SIZE_T mid = ((SIZE_T)s0->bytes / 2u) & ~(SIZE_T)3u;
            if (mid + 4 <= (SIZE_T)s0->bytes) pxMid = *(const uint32_t *)(s0->data + mid);
        }
        const DWORD *ss = tex.states[st];
        DbgPrint("[D3D9]     s%u%s: type=%u fmt=0x%x %ux%u lv=%u use=0x%x pool=%u view=%llu stale=%d data=%p px0=%08x mid=%08x filt=%u/%u/%u addr=%u/%u/%u srgb=%u\n",
                 st, ((samplerMask >> (32 + st)) & 1ULL) ? "(CUBE)" : "",
                 (unsigned)r->type, (unsigned)r->format, s0->width, s0->height, r->levels,
                 (unsigned)r->usage, (unsigned)r->pool, (unsigned long long)s0->view,
                 (int)s0->stale, (void *)s0->data, px0, pxMid,
                 (unsigned)ss[D3DSAMP_MAGFILTER], (unsigned)ss[D3DSAMP_MINFILTER], (unsigned)ss[D3DSAMP_MIPFILTER],
                 (unsigned)ss[D3DSAMP_ADDRESSU], (unsigned)ss[D3DSAMP_ADDRESSV], (unsigned)ss[D3DSAMP_ADDRESSW],
                 (unsigned)ss[D3DSAMP_SRGBTEXTURE]);
    }
}

// The same for the subresource that the bindings select.
static HRESULT texFindSampled(UINT stage, struct TexSurface **out)
{
    *out = NULL;
    if (stage >= TexStages) return D3DERR_INVALIDCALL;
    const struct TexResource *r = tex.textures[stage];
    if (!r) return S_OK;
    if (r->type != D3DRTYPE_TEXTURE) return D3DERR_NOTAVAILABLE;
    // MIPFILTER is always D3DTEXF_NONE, with which Direct3D ignores MAXMIPLEVEL. Only
    // the LOD of a managed texture selects a level; texSetLod has clamped it.
    return texFindSubresource(stage, 0, r->lod, out);
}

// Make a surface from texFindSubresource or texFindSampled ready. The outputs are already 0.
static HRESULT texPrepareSurface(UINT stage, struct TexSurface *s, UINT64 *view, UINT64 *sampler)
{
    const struct TexResource *r = s->parent;
    const BOOL srgb = texReadsSrgb(stage);
    UINT64 handle = 0;
    HRESULT hr = texSampler(stage, &handle);
    if (SUCCEEDED(hr)) hr = texRefresh(s);
    if (SUCCEEDED(hr)) hr = texUse(s);
    if (SUCCEEDED(hr) && srgb && !s->srgbView)
        hr = TxSrgbView(s->texture, (r->usage & D3DUSAGE_RENDERTARGET) != 0, &s->srgbView);
    if (FAILED(hr)) return hr;
    *view = srgb ? s->srgbView : s->view;
    *sampler = handle;
    return S_OK;
}

HRESULT TexPrepareSubresource(UINT stage, UINT face, UINT mip, UINT64 *view, UINT64 *sampler)
{
    if (!view || !sampler) return D3DERR_INVALIDCALL;
    *view = *sampler = 0;
    struct TexSurface *s;
    const HRESULT hr = texFindSubresource(stage, face, mip, &s);
    return FAILED(hr) || !s ? hr : texPrepareSurface(stage, s, view, sampler);
}

HRESULT TexPrepare(UINT stage, UINT64 *view, UINT64 *sampler)
{
    if (!view || !sampler) return D3DERR_INVALIDCALL;
    *view = *sampler = 0;
    struct TexSurface *s;
    const HRESULT hr = texFindSampled(stage, &s);
    return FAILED(hr) || !s ? hr : texPrepareSurface(stage, s, view, sampler);
}

#ifdef D3D9_ENGINE
BOOL TexFixedBound(void)
{
    return tex.textures[0] != NULL;
}

HRESULT TexValidate(UINT samplerMask)
{
    if (samplerMask >> TexStages) return D3DERR_INVALIDCALL;
    if (!texTargetsAgree()) return D3DERR_CONFLICTINGRENDERSTATE;
    for (UINT mask = samplerMask; mask; mask &= mask - 1) {
        struct TexSurface *s;
        const HRESULT hr = texFindSampled((UINT)__builtin_ctz(mask), &s);
        // A draw reports an unsupported type or format as unavailable, and a conflicting use as invalid.
        if (FAILED(hr)) return hr == D3DERR_NOTAVAILABLE ? D3DERR_WRONGTEXTUREFORMAT : D3DERR_CONFLICTINGRENDERSTATE;
    }
    return S_OK;
}

UINT TexDrawBudget(UINT samplerMask, UINT attachments)
{
    enum { MaxResources = 512, MaxBytes = 64 << 20, Page = 4096 }; // limits of Gpu/1
    if (samplerMask >> TexStages || attachments >= MaxResources) return 0;
    const struct TexResource *seen[TexStages]; // NULL is the shared black texture
    UINT count = 0, available = MaxBytes;
    for (UINT mask = samplerMask; mask; mask &= mask - 1) {
        const struct TexResource *r = tex.textures[__builtin_ctz(mask)];
        UINT i = 0;
        while (i < count && seen[i] != r) ++i;
        if (i < count) continue;
        seen[count++] = r;
        if (attachments + 1 + count > MaxResources) return 0; // 1 for the shared buffer
        if (r && (r->usage & D3DUSAGE_RENDERTARGET)) continue; // lives in the renderer
        // The level that TexPrepare selects. Sides are at most TexMaxSide, so this cannot overflow.
        const struct TexSurface *s = r ? &r->surfaces[r->lod] : NULL;
        if (s && s->texture && !s->stale) continue; // already resident on GPU; zero upload bytes
        const UINT bytes = s ? (s->width * s->height * 4 + Page - 1) & ~(UINT)(Page - 1) : Page;
        if (bytes >= available) return 0; // leaves nothing for the buffer
        available -= bytes;
    }
    return available;
}
#endif

// --- device lifetime -------------------------------------------------------------------------------

// Drop every device reference. Resources that only the device kept alive go too.
static void texUnbindAll(void)
{
    for (UINT stage = 0; stage < TexStages; ++stage) texBindTexture(stage, NULL);
    texBindSurface(&tex.color, NULL);
    texBindSurface(&tex.second, NULL);
    texBindSurface(&tex.depth, NULL);
    struct TexResource *color = tex.implicitColor, *depth = tex.implicitDepth;
    tex.implicitColor = tex.implicitDepth = NULL;
    texUnbind(color);
    texUnbind(depth);
}

HRESULT TexReset(IDirect3DDevice9 *device, UINT width, UINT height, D3DFORMAT color, D3DFORMAT depth)
{
    if (!device || !texSizeValid(width, height)) return D3DERR_INVALIDCALL;
    if (!texIsBackBuffer(color) || (depth != D3DFMT_UNKNOWN && !texIsDepthTarget(depth))) return D3DERR_NOTAVAILABLE;
    for (const struct TexResource *r = tex.all; r; r = r->next)
        if (r->pool == D3DPOOL_DEFAULT && r->refs) return D3DERR_INVALIDCALL;

    struct TexResource *newColor = NULL, *newDepth = NULL;
    HRESULT hr = texCreate(D3DRTYPE_SURFACE, width, height, 1, color, D3DUSAGE_RENDERTARGET, D3DPOOL_DEFAULT,
                           TRUE, &newColor);
    if (FAILED(hr)) return hr;
    if (depth != D3DFMT_UNKNOWN) {
        hr = texCreate(D3DRTYPE_SURFACE, width, height, 1, depth, D3DUSAGE_DEPTHSTENCIL, D3DPOOL_DEFAULT,
                       TRUE, &newDepth);
        if (FAILED(hr)) {
            texDestroy(newColor);
            return hr;
        }
    }

    texUnbindAll();
    tex.device = device;
    newColor->bound = 1;
    tex.implicitColor = newColor;
    texBindSurface(&tex.color, &newColor->surfaces[0]);
    if (newDepth) {
        newDepth->bound = 1;
        tex.implicitDepth = newDepth;
        texBindSurface(&tex.depth, &newDepth->surfaces[0]);
    }
    for (UINT stage = 0; stage < TexStages; ++stage) {
        DWORD *state = tex.states[stage];
        state[D3DSAMP_ADDRESSU] = state[D3DSAMP_ADDRESSV] = state[D3DSAMP_ADDRESSW] = D3DTADDRESS_WRAP;
        state[D3DSAMP_BORDERCOLOR] = 0;
        state[D3DSAMP_MAGFILTER] = state[D3DSAMP_MINFILTER] = D3DTEXF_POINT;
        state[D3DSAMP_MIPFILTER] = D3DTEXF_NONE;
        state[D3DSAMP_MIPMAPLODBIAS] = 0;
        state[D3DSAMP_MAXMIPLEVEL] = 0;
        state[D3DSAMP_MAXANISOTROPY] = 1;
        state[D3DSAMP_SRGBTEXTURE] = 0;
        state[D3DSAMP_ELEMENTINDEX] = 0;
        state[D3DSAMP_DMAPOFFSET] = 0;
    }
    return S_OK;
}

// Nothing here changes a device reference, so this cannot re-enter itself, and a
// second call finds nothing to do.
void TexShutdown(void)
{
    texUnbindAll();
    TexFrameDone();
    for (UINT i = 0; i < TexSamplers; ++i) {
        const UINT64 sampler = tex.samplers[i];
        tex.samplers[i] = 0;
        if (sampler) TxDestroy(0, 0, 0, sampler);
    }
    tex.device = NULL;
}

#undef TEX_BASE
#undef TEX_BASE_SLOTS
#undef TEX_TARGET

#include "texture-upload.inc"

#undef TEX_PTR
