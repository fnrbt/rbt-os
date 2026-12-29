// Calls the real texture methods of textures.c through their vtables. The device
// here only supplies what d3d9.c otherwise would: handles, references and submission.
// texture-host.c loads this image, and texture-replay.fsx renders its trace.
//
// The trace is little endian. A record is one of
//   a UINT byte count and a Render/1 envelope;
//   a UINT zero, UINT64 view, UINT64 sampler, the UINT AARRGGBB it must sample and the
//     UINT first of ProbeHandles consecutive handles reserved for the replay's draw;
//   a UINT_MAX, UINT64 color view to clear, a UINT64 handle reserved for the replay's
//     command buffer and the UINT AARRGGBB to clear to.
//
// TestMain returns 0, the failing line here, or 10000 plus that of texture-formats.c.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d9.h>
#include <limits.h>
#include <stdint.h>
#include "../textures.h"

extern int TextureFormats(void); // texture-formats.c

// The same layout as in texture-host.c.
struct Callbacks {
    void *(WINAPI *alloc)(void *, SIZE_T, DWORD, DWORD);
    BOOL (WINAPI *release)(void *, SIZE_T, DWORD);
    BOOL (WINAPI *write)(const void *, UINT);
};
_Static_assert(sizeof(struct Callbacks) == 24, "callbacks");

int _fltused;
// textures.c calls through these import slots, so the image needs no import table.
void *(WINAPI *importAlloc)(void *, SIZE_T, DWORD, DWORD) __asm__("__imp_VirtualAlloc");
BOOL (WINAPI *importFree)(void *, SIZE_T, DWORD) __asm__("__imp_VirtualFree");

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define CALL(object, method, ...) ((object)->lpVtbl->method((object) __VA_OPT__(,) __VA_ARGS__))
#define BASE(texture) ((IDirect3DBaseTexture9 *)(texture))

static const struct Callbacks *host;
static UINT64 lastHandle;
static UINT sends; // Envelopes from textures.c.
static ULONG deviceRefs = 1;
static BOOL badCall; // An empty, unaligned or oversized envelope, or one reference too few.

enum { MaxEnvelope = 4 << 20 }; // The transport takes no more at once.

UINT64 D3d9NextHandle(void) { return ++lastHandle; }

HRESULT D3d9Send(const UINT *data, UINT bytes)
{
    if (!data || !bytes || (bytes & 3) || bytes > MaxEnvelope) {
        badCall = TRUE;
        return E_FAIL;
    }
    ++sends;
    return host->write(&bytes, sizeof bytes) && host->write(data, bytes) ? S_OK : E_FAIL;
}

ULONG D3d9DeviceRef(BOOL add)
{
    if (add) return ++deviceRefs;
    if (!deviceRefs) {
        badCall = TRUE;
        return 0;
    }
    return --deviceRefs;
}

static UINT viewportWidth, viewportHeight;

void D3d9TargetChanged(UINT width, UINT height)
{
    viewportWidth = width;
    viewportHeight = height;
}

static BOOL pure;
BOOL D3d9Pure(void) { return pure; }

// Stands in for a state block: keeps the last change made while recording.
static BOOL recording;
static struct { DWORD stage; D3DSAMPLERSTATETYPE key; DWORD value; UINT count; } recorded;

BOOL D3d9RecordSampler(DWORD stage, D3DSAMPLERSTATETYPE key, DWORD value)
{
    if (!recording) return FALSE;
    recorded.stage = stage;
    recorded.key = key;
    recorded.value = value;
    ++recorded.count;
    return TRUE;
}

static HRESULT WINAPI deviceQuery(IDirect3DDevice9 *, REFIID, void **out)
{
    *out = NULL;
    return E_NOINTERFACE;
}
static ULONG WINAPI deviceAddRef(IDirect3DDevice9 *) { return D3d9DeviceRef(TRUE); }
static ULONG WINAPI deviceRelease(IDirect3DDevice9 *) { return D3d9DeviceRef(FALSE); }

static const IDirect3DDevice9Vtbl methods = {
    .QueryInterface = deviceQuery, .AddRef = deviceAddRef, .Release = deviceRelease,
    .SetTexture = TexDeviceSetTexture, .GetTexture = TexDeviceGetTexture,
    .CreateTexture = TexDeviceCreateTexture, .CreateCubeTexture = TexDeviceCreateCubeTexture,
    .GetBackBuffer = TexDeviceGetBackBuffer, .CreateRenderTarget = TexDeviceCreateRenderTarget,
    .CreateDepthStencilSurface = TexDeviceCreateDepthStencilSurface,
    .CreateOffscreenPlainSurface = TexDeviceCreateOffscreenPlainSurface,
    .SetRenderTarget = TexDeviceSetRenderTarget, .GetRenderTarget = TexDeviceGetRenderTarget,
    .SetDepthStencilSurface = TexDeviceSetDepthStencilSurface,
    .GetDepthStencilSurface = TexDeviceGetDepthStencilSurface,
    .UpdateTexture = TexDeviceUpdateTexture, .UpdateSurface = TexDeviceUpdateSurface,
    .SetSamplerState = TexDeviceSetSamplerState, .GetSamplerState = TexDeviceGetSamplerState,
    .EvictManagedResources = TexDeviceEvictManagedResources,
};
static IDirect3DDevice9 device = {&methods};

// --- trace and texels -----------------------------------------------------------

enum { Red, Green, Blue, Yellow, Cyan, Magenta, Colors };
static const USHORT color565[Colors] = {0xf800, 0x07e0, 0x001f, 0xffe0, 0x07ff, 0xf81f};
static const UINT color8888[Colors] = {0xffff0000, 0xff00ff00, 0xff0000ff, 0xffffff00, 0xff00ffff, 0xffff00ff};

enum { ProbeHandles = 9 }; // As many as probe in texture-replay.fsx creates.

// Have the replay check that these handles sample exactly this AARRGGBB, alpha included.
static BOOL expectArgb(UINT64 view, UINT64 sampler, UINT argb)
{
    // Handles must increase over a session, so the probe's come from the same counter.
    const UINT64 firstProbeId = D3d9NextHandle();
    UINT64 last = firstProbeId;
    for (UINT i = 1; i < ProbeHandles; ++i) last = D3d9NextHandle();
    const UINT words[7] = {0, (UINT)view, (UINT)(view >> 32), (UINT)sampler, (UINT)(sampler >> 32),
                           argb, (UINT)firstProbeId};
    return view && sampler && last <= 0xffffffffu && host->write(words, sizeof words);
}

static BOOL expect(UINT64 view, UINT64 sampler, UINT color) { return expectArgb(view, sampler, color8888[color]); }

// Have the replay clear a render target to this AARRGGBB.
static BOOL clearTarget(UINT64 view, UINT argb)
{
    const UINT64 commandBuffer = D3d9NextHandle();
    const UINT words[6] = {UINT_MAX, (UINT)view, (UINT)(view >> 32),
                           (UINT)commandBuffer, (UINT)(commandBuffer >> 32), argb};
    return view && host->write(words, sizeof words);
}

static UINT blockBytes(D3DFORMAT format) { return format == D3DFMT_DXT1 ? 8 : 16; }

// One opaque block of a single color: every index selects the first endpoint.
static void putBlock(BYTE *at, D3DFORMAT format, UINT color)
{
    UINT64 *words = (UINT64 *)at;
    if (format != D3DFMT_DXT1) *words++ = format == D3DFMT_DXT3 ? ~0ull : 0xffull;
    *words = color565[color];
}

static void putBlocks(const D3DLOCKED_RECT *locked, D3DFORMAT format, UINT extent, UINT color)
{
    const UINT blocks = (extent + 3) / 4;
    for (UINT y = 0; y < blocks; ++y)
        for (UINT x = 0; x < blocks; ++x)
            putBlock((BYTE *)locked->pBits + y * (UINT)locked->Pitch + x * blockBytes(format), format, color);
}

// Fill all four levels of the 8x8 DXT1 texture, checking each pitch.
static int fillManaged(IDirect3DTexture9 *texture, UINT color)
{
    static const INT pitches[4] = {16, 8, 8, 8};
    for (UINT level = 0; level < 4; ++level) {
        D3DLOCKED_RECT locked = {0};
        CHECK(CALL(texture, LockRect, level, &locked, NULL, 0) == S_OK && locked.pBits);
        CHECK(locked.Pitch == pitches[level]);
        putBlocks(&locked, D3DFMT_DXT1, 8u >> level, color);
        CHECK(CALL(texture, UnlockRect, level) == S_OK);
    }
    return 0;
}

// --- tests ----------------------------------------------------------------------

static int testLocks(IDirect3DTexture9 *texture)
{
    D3DSURFACE_DESC desc = {0};
    CHECK(CALL(texture, GetLevelCount) == 4);
    CHECK(CALL(texture, GetLevelDesc, 1, &desc) == S_OK);
    CHECK(desc.Width == 4 && desc.Height == 4 && desc.Format == D3DFMT_DXT1 && desc.Pool == D3DPOOL_MANAGED);
    CHECK(CALL(texture, GetLevelDesc, 4, &desc) == D3DERR_INVALIDCALL);

    D3DLOCKED_RECT locked = {0}, second = {0};
    CHECK(CALL(texture, LockRect, 4, &locked, NULL, 0) == D3DERR_INVALIDCALL);
    static const RECT invalid[] = {
        {2, 0, 8, 8}, {0, 2, 8, 8}, {0, 0, 6, 8}, {0, 0, 8, 6}, // Split blocks.
        {4, 4, 4, 8}, {8, 0, 4, 8}, {0, 0, 12, 8}, {-4, 0, 4, 4} // Empty, reversed or outside.
    };
    for (UINT i = 0; i < sizeof invalid / sizeof *invalid; ++i)
        CHECK(CALL(texture, LockRect, 0, &locked, &invalid[i], 0) == D3DERR_INVALIDCALL);

    CHECK(CALL(texture, LockRect, 0, &locked, NULL, 0) == S_OK);
    CHECK(CALL(texture, LockRect, 0, &second, NULL, 0) == D3DERR_INVALIDCALL);
    CHECK(CALL(texture, UnlockRect, 0) == S_OK);

    // An aligned rectangle addresses exactly the last block.
    RUN(fillManaged(texture, Red));
    const RECT corner = {4, 4, 8, 8};
    CHECK(CALL(texture, LockRect, 0, &locked, &corner, 0) == S_OK && locked.Pitch == 16);
    putBlock(locked.pBits, D3DFMT_DXT1, Green);
    CHECK(CALL(texture, UnlockRect, 0) == S_OK);
    CHECK(CALL(texture, LockRect, 0, &locked, NULL, D3DLOCK_READONLY) == S_OK && locked.Pitch == 16);
    const UINT64 *blocks = locked.pBits;
    CHECK(blocks[0] == color565[Red] && blocks[1] == color565[Red]);
    CHECK(blocks[2] == color565[Red] && blocks[3] == color565[Green]);
    CHECK(CALL(texture, UnlockRect, 0) == S_OK);
    return 0;
}

// A surface keeps its texture alive after the texture's own last reference is gone.
static int testLifetime(IDirect3DTexture9 **texture)
{
    IDirect3DSurface9 *surface = NULL;
    IDirect3DTexture9 *container = NULL;
    IDirect3DDevice9 *owner = NULL;
    const ULONG refs = deviceRefs;
    CHECK(refs > 1);
    CHECK(CALL(*texture, GetSurfaceLevel, 0, &surface) == S_OK && surface);
    CALL(*texture, Release);
    CHECK(CALL(surface, GetContainer, &IID_IDirect3DTexture9, (void **)&container) == S_OK);
    CHECK(container == *texture);
    CHECK(CALL(container, GetDevice, &owner) == S_OK && owner == &device);
    CALL(owner, Release);
    CALL(surface, Release);
    CHECK(CALL(container, GetLevelCount) == 4 && deviceRefs == refs);
    *texture = container;
    return 0;
}

static int testPendingUpdate(IDirect3DTexture9 *texture)
{
    IDirect3DBaseTexture9 *bound = NULL;
    UINT64 oldView = 0, oldSampler = 0, newView = 0, newSampler = 0;
    RUN(fillManaged(texture, Red));
    CHECK(CALL(&device, SetTexture, 0, BASE(texture)) == S_OK);
    CHECK(CALL(&device, GetTexture, 0, &bound) == S_OK && bound == BASE(texture));
    CALL(bound, Release);
    CHECK(TexPrepare(0, &oldView, &oldSampler) == S_OK);
    CHECK(expect(oldView, oldSampler, Red));

    // Draws of this frame may still sample the old view, so it must not change.
    RUN(fillManaged(texture, Green));
    CHECK(TexPrepare(0, &newView, &newSampler) == S_OK && newView != oldView);
    CHECK(expect(oldView, oldSampler, Red));
    CHECK(expect(newView, newSampler, Green));
    TexFrameDone();
    CHECK(TexPrepare(0, &newView, &newSampler) == S_OK);
    CHECK(expect(newView, newSampler, Green));
    return 0;
}

static int testSampler(void)
{
    UINT64 view = 0, point = 0, linear = 0;
    DWORD value = 0;
    CHECK(CALL(&device, GetSamplerState, 0, D3DSAMP_MAGFILTER, &value) == S_OK && value == D3DTEXF_POINT);
    CHECK(CALL(&device, GetSamplerState, 0, D3DSAMP_ADDRESSU, &value) == S_OK && value == D3DTADDRESS_WRAP);
    CHECK(TexPrepare(0, &view, &point) == S_OK);
    CHECK(CALL(&device, SetSamplerState, 0, D3DSAMP_MAGFILTER, D3DTEXF_LINEAR) == S_OK);
    CHECK(CALL(&device, SetSamplerState, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP) == S_OK);
    CHECK(CALL(&device, GetSamplerState, 0, D3DSAMP_MAGFILTER, &value) == S_OK && value == D3DTEXF_LINEAR);
    CHECK(CALL(&device, GetSamplerState, 0, D3DSAMP_ADDRESSU, &value) == S_OK && value == D3DTADDRESS_CLAMP);
    CHECK(TexPrepare(0, &view, &linear) == S_OK && linear != point);
    CHECK(expect(view, linear, Green));
    return 0;
}

// A pure device sets and samples as usual, and returns its COM interfaces, but cannot
// be asked for its sampler states. The caller holds the texture's only reference.
static int testPure(IDirect3DTexture9 *texture)
{
    const DWORD sentinel = 0xa5c35a96;
    IDirect3DBaseTexture9 *bound = NULL;
    UINT64 view = 0, sampler = 0;
    DWORD value = sentinel;
    const ULONG refs = deviceRefs;
    pure = TRUE;
    CHECK(CALL(&device, SetTexture, 3, BASE(texture)) == S_OK);
    CHECK(CALL(&device, SetSamplerState, 3, D3DSAMP_MAGFILTER, D3DTEXF_LINEAR) == S_OK);
    CHECK(CALL(&device, GetTexture, 3, &bound) == S_OK && bound == BASE(texture));
    CHECK(CALL(bound, Release) == 1); // GetTexture added a reference.
    bound = NULL;
    CHECK(CALL(&device, GetSamplerState, 3, D3DSAMP_MAGFILTER, &value) == D3DERR_INVALIDCALL && value == sentinel);
    // The device itself can still read it.
    CHECK(TexReadSampler(3, D3DSAMP_MAGFILTER, &value) == S_OK && value == D3DTEXF_LINEAR);
    CHECK(TexPrepare(3, &view, &sampler) == S_OK);
    CHECK(expect(view, sampler, Green));

    // What was set while pure is there afterwards.
    pure = FALSE;
    CHECK(CALL(&device, GetTexture, 3, &bound) == S_OK && bound == BASE(texture));
    CALL(bound, Release);
    CHECK(CALL(&device, GetSamplerState, 3, D3DSAMP_MAGFILTER, &value) == S_OK && value == D3DTEXF_LINEAR);
    CHECK(CALL(&device, SetTexture, 3, NULL) == S_OK);
    CHECK(deviceRefs == refs);
    TexFrameDone();
    return 0;
}

// A recorded change is validated first, and only takes effect when it is applied.
static int testRecording(void)
{
    const DWORD sentinel = 0xa5c35a96;
    DWORD value = sentinel;
    CHECK(TexReadSampler(5, D3DSAMP_ADDRESSV, NULL) == D3DERR_INVALIDCALL);
    CHECK(TexReadSampler(16, D3DSAMP_ADDRESSV, &value) == D3DERR_INVALIDCALL && value == sentinel);
    CHECK(TexReadSampler(5, (D3DSAMPLERSTATETYPE)0, &value) == D3DERR_INVALIDCALL && value == sentinel);
    CHECK(TexReadSampler(5, (D3DSAMPLERSTATETYPE)(D3DSAMP_DMAPOFFSET + 1), &value) == D3DERR_INVALIDCALL &&
          value == sentinel);

    CHECK(!recorded.count);
    recording = TRUE;
    CHECK(CALL(&device, SetSamplerState, 16, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, SetSamplerState, 5, (D3DSAMPLERSTATETYPE)0, 0) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, SetSamplerState, 5, D3DSAMP_ADDRESSV, 0) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, SetSamplerState, 5, D3DSAMP_ADDRESSV, D3DTADDRESS_BORDER) == D3DERR_NOTAVAILABLE);
    CHECK(!recorded.count);

    CHECK(CALL(&device, SetSamplerState, 5, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP) == S_OK);
    CHECK(recorded.count == 1 && recorded.stage == 5 && recorded.key == D3DSAMP_ADDRESSV &&
          recorded.value == D3DTADDRESS_CLAMP);
    CHECK(TexReadSampler(5, D3DSAMP_ADDRESSV, &value) == S_OK && value == D3DTADDRESS_WRAP);
    recording = FALSE;
    CHECK(CALL(&device, GetSamplerState, 5, D3DSAMP_ADDRESSV, &value) == S_OK && value == D3DTADDRESS_WRAP);

    CHECK(CALL(&device, SetSamplerState, recorded.stage, recorded.key, recorded.value) == S_OK);
    CHECK(recorded.count == 1);
    CHECK(TexReadSampler(5, D3DSAMP_ADDRESSV, &value) == S_OK && value == D3DTADDRESS_CLAMP);
    return 0;
}

// Color varies with both face and level, so mixing up either one shows.
static int testCube(D3DFORMAT format)
{
    IDirect3DCubeTexture9 *cube = NULL;
    CHECK(CALL(&device, CreateCubeTexture, 8, 0, 0, format, D3DPOOL_MANAGED, &cube, NULL) == S_OK && cube);
    CHECK(CALL(cube, GetLevelCount) == 4);
    for (UINT face = 0; face < 6; ++face) {
        for (UINT level = 0; level < 4; ++level) {
            D3DLOCKED_RECT locked = {0};
            CHECK(CALL(cube, LockRect, (D3DCUBEMAP_FACES)face, level, &locked, NULL, 0) == S_OK && locked.pBits);
            CHECK(locked.Pitch == (level ? 16 : 32));
            putBlocks(&locked, format, 8u >> level, (face + level) % Colors);
            CHECK(CALL(cube, UnlockRect, (D3DCUBEMAP_FACES)face, level) == S_OK);
        }
    }
    CHECK(CALL(&device, SetTexture, 2, BASE(cube)) == S_OK);
    for (UINT face = 0; face < 6; ++face) {
        const UINT level = face % 4;
        UINT64 view = 0, sampler = 0;
        CHECK(TexPrepareSubresource(2, face, level, &view, &sampler) == S_OK);
        CHECK(expect(view, sampler, (face + level) % Colors));
    }
    CHECK(CALL(&device, SetTexture, 2, NULL) == S_OK);
    CHECK(CALL(cube, Release) == 0);
    TexFrameDone();
    return 0;
}

// One mebibyte of texels, which needs more than one upload.
static int testUpdateTexture(void)
{
    enum { Extent = 512 };
    IDirect3DTexture9 *source = NULL, *target = NULL;
    D3DLOCKED_RECT locked = {0};
    CHECK(CALL(&device, CreateTexture, Extent, Extent, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM, &source, NULL) == S_OK);
    CHECK(CALL(&device, CreateTexture, Extent, Extent, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &target, NULL) == S_OK);
    CHECK(CALL(target, LockRect, 0, &locked, NULL, 0) == D3DERR_INVALIDCALL); // Not dynamic.
    CHECK(CALL(source, LockRect, 0, &locked, NULL, 0) == S_OK && locked.Pitch == Extent * 4);
    for (UINT y = 0; y < Extent; ++y) {
        UINT *row = (UINT *)((BYTE *)locked.pBits + y * (UINT)locked.Pitch);
        for (UINT x = 0; x < Extent; ++x) row[x] = color8888[Blue];
    }
    CHECK(CALL(source, UnlockRect, 0) == S_OK);

    UINT64 view = 0, sampler = 0;
    CHECK(CALL(&device, UpdateTexture, BASE(target), BASE(source)) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, UpdateTexture, BASE(source), BASE(target)) == S_OK);
    CHECK(CALL(source, Release) == 0);
    CHECK(CALL(&device, SetTexture, 1, BASE(target)) == S_OK);
    CHECK(TexPrepare(1, &view, &sampler) == S_OK);
    CHECK(expect(view, sampler, Blue));
    CHECK(CALL(&device, SetTexture, 1, NULL) == S_OK);
    CHECK(CALL(target, Release) == 0);
    TexFrameDone();
    return 0;
}

// Copy a rectangle to another position, leaving everything around it alone.
static int testUpdateSurface(void)
{
    enum { Extent = 8 };
    const UINT sentinel = 0xffa5c35a;
    const RECT from = {2, 1, 5, 3};
    const POINT to = {4, 5};
    IDirect3DSurface9 *source = NULL, *target = NULL;
    D3DLOCKED_RECT locked = {0};
    CHECK(CALL(&device, CreateOffscreenPlainSurface, Extent, Extent, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM,
               &source, NULL) == S_OK && source);
    CHECK(CALL(&device, CreateOffscreenPlainSurface, Extent, Extent, D3DFMT_X8R8G8B8, D3DPOOL_DEFAULT,
               &target, NULL) == S_OK && target);

    // Every source texel is distinct.
    CHECK(CALL(source, LockRect, &locked, NULL, 0) == S_OK && locked.pBits);
    for (UINT y = 0; y < Extent; ++y) {
        UINT *row = (UINT *)((BYTE *)locked.pBits + y * (UINT)locked.Pitch);
        for (UINT x = 0; x < Extent; ++x) row[x] = 0xff000000 | y << 8 | x;
    }
    CHECK(CALL(source, UnlockRect) == S_OK);
    CHECK(CALL(target, LockRect, &locked, NULL, 0) == S_OK && locked.pBits);
    for (UINT y = 0; y < Extent; ++y) {
        UINT *row = (UINT *)((BYTE *)locked.pBits + y * (UINT)locked.Pitch);
        for (UINT x = 0; x < Extent; ++x) row[x] = sentinel;
    }
    CHECK(CALL(target, UnlockRect) == S_OK);

    CHECK(CALL(&device, UpdateSurface, source, &from, target, &to) == S_OK);
    CHECK(CALL(target, LockRect, &locked, NULL, D3DLOCK_READONLY) == S_OK && locked.pBits);
    for (UINT y = 0; y < Extent; ++y) {
        const UINT *row = (const UINT *)((const BYTE *)locked.pBits + y * (UINT)locked.Pitch);
        for (UINT x = 0; x < Extent; ++x) {
            const BOOL copied = x >= 4 && x < 7 && y >= 5 && y < 7;
            CHECK(row[x] == (copied ? 0xff000000 | (y - 4) << 8 | (x - 2) : sentinel));
        }
    }
    CHECK(CALL(target, UnlockRect) == S_OK);
    CHECK(CALL(source, Release) == 0);
    CHECK(CALL(target, Release) == 0);
    return 0;
}

// Discarding applies to a whole level, so it cannot be combined with a rectangle.
static int testDynamicDiscard(void)
{
    const RECT part = {0, 0, 4, 4};
    IDirect3DTexture9 *texture = NULL;
    D3DLOCKED_RECT locked = {0};
    CHECK(CALL(&device, CreateTexture, 8, 8, 1, D3DUSAGE_DYNAMIC, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT,
               &texture, NULL) == S_OK && texture);
    CHECK(CALL(texture, LockRect, 0, &locked, &part, D3DLOCK_DISCARD) == D3DERR_INVALIDCALL && !locked.pBits);
    CHECK(CALL(texture, LockRect, 0, &locked, NULL, D3DLOCK_DISCARD) == S_OK && locked.pBits);
    CHECK(CALL(texture, UnlockRect, 0) == S_OK);
    CHECK(CALL(texture, Release) == 0);
    return 0;
}

static int checkBackBuffer(UINT width, UINT height)
{
    IDirect3DSurface9 *back = NULL;
    D3DSURFACE_DESC desc = {0};
    CHECK(CALL(&device, GetRenderTarget, 0, &back) == S_OK && back);
    CHECK(CALL(back, GetDesc, &desc) == S_OK);
    CHECK(desc.Width == width && desc.Height == height && desc.Format == D3DFMT_X8R8G8B8);
    CALL(back, Release);
    return 0;
}

static int testTargets(IDirect3DTexture9 *managed)
{
    IDirect3DSurface9 *back = NULL, *surface = NULL, *plain = NULL, *current = NULL, *depth = NULL;
    IDirect3DTexture9 *texture = NULL;
    D3DSURFACE_DESC desc = {0};
    UINT64 colorView = 0, depthView = 0, view = 0, sampler = 0;
    UINT width = 0, height = 0;
    RUN(checkBackBuffer(320, 200));
    CHECK(CALL(&device, GetRenderTarget, 0, &back) == S_OK && back);
    CHECK(CALL(&device, CreateTexture, 64, 64, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT,
               &texture, NULL) == S_OK);
    CHECK(CALL(texture, GetSurfaceLevel, 0, &surface) == S_OK);
    CHECK(CALL(surface, GetDesc, &desc) == S_OK && (desc.Usage & D3DUSAGE_RENDERTARGET));
    CHECK(CALL(&device, SetRenderTarget, 0, surface) == S_OK);
    CHECK(viewportWidth == 64 && viewportHeight == 64);

    // Neither failure may disturb the current target.
    CHECK(CALL(managed, GetSurfaceLevel, 0, &plain) == S_OK);
    CHECK(CALL(&device, SetRenderTarget, 0, plain) == D3DERR_INVALIDCALL);
    CHECK(viewportWidth == 64 && viewportHeight == 64);
    CHECK(CALL(&device, SetRenderTarget, 0, NULL) == D3DERR_INVALIDCALL);
    CHECK(viewportWidth == 64 && viewportHeight == 64);
    CALL(plain, Release);
    CHECK(CALL(&device, GetRenderTarget, 0, &current) == S_OK && current == surface);
    CALL(current, Release);

    // Both targets must have the same size, so even a larger depth surface fails.
    CHECK(CALL(&device, CreateDepthStencilSurface, 128, 128, D3DFMT_D16, D3DMULTISAMPLE_NONE, 0, FALSE,
               &depth, NULL) == S_OK && depth);
    CHECK(CALL(&device, SetDepthStencilSurface, depth) == S_OK);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, SetDepthStencilSurface, NULL) == S_OK);
    CHECK(CALL(depth, Release) == 0);

    // The device was reset without depth.
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK);
    CHECK(width == 64 && height == 64 && colorView && depthView == UINT64_MAX);
    CHECK(clearTarget(colorView, color8888[Magenta]));

    // The current target cannot be sampled.
    CHECK(CALL(&device, SetTexture, 1, BASE(texture)) == S_OK);
    CHECK(TexPrepare(1, &view, &sampler) == D3DERR_INVALIDCALL && !view && !sampler);
    CHECK(CALL(&device, SetTexture, 1, NULL) == S_OK);

    CHECK(CALL(&device, SetRenderTarget, 0, back) == S_OK);
    CHECK(viewportWidth == 320 && viewportHeight == 200);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK);
    CHECK(width == 320 && height == 200 && !colorView && depthView == UINT64_MAX);

    // Once it is no longer the target, it can, and shows what was rendered.
    CHECK(CALL(&device, SetTexture, 1, BASE(texture)) == S_OK);
    CHECK(TexPrepare(1, &view, &sampler) == S_OK);
    CHECK(expect(view, sampler, Magenta));
    CHECK(CALL(&device, SetTexture, 1, NULL) == S_OK);

    CALL(back, Release);
    CALL(surface, Release);
    CHECK(CALL(texture, Release) == 0);
    TexFrameDone();
    return 0;
}

// Fill one level of a 4x4 A8R8G8B8 texture.
static int fillSolid(IDirect3DTexture9 *texture, UINT level, UINT argb)
{
    const UINT extent = 4u >> level;
    D3DLOCKED_RECT locked = {0};
    CHECK(CALL(texture, LockRect, level, &locked, NULL, 0) == S_OK && locked.pBits);
    CHECK(locked.Pitch == (INT)(extent * 4));
    // Volatile, so that the compiler does not turn the loop into a memset call.
    volatile UINT *texels = locked.pBits;
    for (UINT i = 0; i < extent * extent; ++i) texels[i] = argb;
    CHECK(CALL(texture, UnlockRect, level) == S_OK);
    return 0;
}

// SRGBTEXTURE decodes color but not alpha, for its own stage only. The texture's LOD
// selects the level for every stage; MAXMIPLEVEL is stored, but does not.
static int testSrgb(void)
{
    enum { Decoded = 6, Raw = 7 }; // Stages.
    IDirect3DTexture9 *texture = NULL;
    UINT64 srgbView = 0, srgbSampler = 0, rawView = 0, rawSampler = 0;
    UINT64 newSrgbView = 0, newSrgbSampler = 0, newRawView = 0, newRawSampler = 0;
    UINT64 view = 0, sampler = 0;
    DWORD value = 0;
    CHECK(TexFormat(D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, D3DUSAGE_QUERY_SRGBREAD));
    CHECK(TexFormat(D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, D3DUSAGE_RENDERTARGET | D3DUSAGE_QUERY_SRGBREAD));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, D3DUSAGE_QUERY_SRGBWRITE));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, D3DUSAGE_RENDERTARGET | D3DUSAGE_QUERY_SRGBWRITE));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8, D3DUSAGE_QUERY_SRGBREAD | D3DUSAGE_QUERY_SRGBWRITE));

    CHECK(CALL(&device, CreateTexture, 4, 4, 2, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &texture, NULL) == S_OK && texture);
    CHECK(CALL(texture, GetLevelCount) == 2);
    RUN(fillSolid(texture, 0, 0x80808080));
    RUN(fillSolid(texture, 1, 0xff4080ff));
    CHECK(CALL(&device, SetTexture, Decoded, BASE(texture)) == S_OK);
    CHECK(CALL(&device, SetTexture, Raw, BASE(texture)) == S_OK);
    CHECK(CALL(&device, SetSamplerState, Decoded, D3DSAMP_SRGBTEXTURE, TRUE) == S_OK);
    CHECK(CALL(&device, GetSamplerState, Decoded, D3DSAMP_SRGBTEXTURE, &value) == S_OK && value == TRUE);
    CHECK(CALL(&device, GetSamplerState, Raw, D3DSAMP_SRGBTEXTURE, &value) == S_OK && value == FALSE);

    // Both stages sample the same level in the same frame.
    CHECK(TexPrepare(Decoded, &srgbView, &srgbSampler) == S_OK);
    CHECK(TexPrepare(Raw, &rawView, &rawSampler) == S_OK && rawView != srgbView);
    CHECK(expectArgb(srgbView, srgbSampler, 0x80373737));
    CHECK(expectArgb(rawView, rawSampler, 0x80808080));

    // Toggle one stage.
    CHECK(CALL(&device, SetSamplerState, Decoded, D3DSAMP_SRGBTEXTURE, FALSE) == S_OK);
    CHECK(TexPrepare(Decoded, &view, &sampler) == S_OK);
    CHECK(expectArgb(view, sampler, 0x80808080));
    CHECK(CALL(&device, SetSamplerState, Decoded, D3DSAMP_SRGBTEXTURE, TRUE) == S_OK);
    CHECK(TexPrepare(Decoded, &view, &sampler) == S_OK);
    CHECK(expectArgb(view, sampler, 0x80373737));

    // There is no filtering between levels, and without it MAXMIPLEVEL is ignored.
    CHECK(CALL(&device, SetSamplerState, Decoded, D3DSAMP_MIPFILTER, D3DTEXF_NONE) == S_OK);
    CHECK(CALL(&device, SetSamplerState, Decoded, D3DSAMP_MIPFILTER, D3DTEXF_POINT) == D3DERR_NOTAVAILABLE);
    CHECK(CALL(&device, SetSamplerState, Decoded, D3DSAMP_MIPFILTER, D3DTEXF_LINEAR) == D3DERR_NOTAVAILABLE);
    CHECK(CALL(&device, GetSamplerState, Decoded, D3DSAMP_MIPFILTER, &value) == S_OK && value == D3DTEXF_NONE);
    for (UINT stage = Decoded; stage <= Raw; ++stage) {
        CHECK(CALL(&device, SetSamplerState, stage, D3DSAMP_MAXMIPLEVEL, 1) == S_OK);
        CHECK(CALL(&device, GetSamplerState, stage, D3DSAMP_MAXMIPLEVEL, &value) == S_OK && value == 1);
    }
    CHECK(TexPrepare(Decoded, &view, &sampler) == S_OK);
    CHECK(expectArgb(view, sampler, 0x80373737));
    CHECK(TexPrepare(Raw, &view, &sampler) == S_OK);
    CHECK(expectArgb(view, sampler, 0x80808080));
    for (UINT stage = Decoded; stage <= Raw; ++stage)
        CHECK(CALL(&device, SetSamplerState, stage, D3DSAMP_MAXMIPLEVEL, 0) == S_OK);

    // The LOD belongs to the texture, so it selects the level for both stages.
    CHECK(CALL(texture, SetLOD, 1) == 0); // Returns the previous LOD.
    CHECK(CALL(texture, GetLOD) == 1);
    CHECK(TexPrepare(Decoded, &view, &sampler) == S_OK);
    CHECK(expectArgb(view, sampler, 0xff0d37ff));
    CHECK(TexPrepare(Raw, &view, &sampler) == S_OK);
    CHECK(expectArgb(view, sampler, 0xff4080ff));
    CHECK(CALL(texture, SetLOD, 0) == 1);
    CHECK(CALL(texture, GetLOD) == 0);
    CHECK(TexPrepare(Decoded, &view, &sampler) == S_OK);
    CHECK(expectArgb(view, sampler, 0x80373737));
    CHECK(TexPrepare(Raw, &view, &sampler) == S_OK);
    CHECK(expectArgb(view, sampler, 0x80808080));

    // New texels need new views of both kinds. All four last until the frame is done,
    // even without the texture.
    RUN(fillSolid(texture, 0, 0x40ff8040));
    CHECK(TexPrepare(Decoded, &newSrgbView, &newSrgbSampler) == S_OK);
    CHECK(TexPrepare(Raw, &newRawView, &newRawSampler) == S_OK && newRawView != newSrgbView);
    CHECK(newSrgbView != srgbView && newRawView != rawView);
    CHECK(expectArgb(newSrgbView, newSrgbSampler, 0x40ff370d));
    CHECK(CALL(&device, SetSamplerState, Decoded, D3DSAMP_SRGBTEXTURE, FALSE) == S_OK);
    CHECK(CALL(&device, SetTexture, Decoded, NULL) == S_OK);
    CHECK(CALL(&device, SetTexture, Raw, NULL) == S_OK);
    CHECK(CALL(texture, Release) == 0);
    CHECK(expectArgb(srgbView, srgbSampler, 0x80373737));
    CHECK(expectArgb(rawView, rawSampler, 0x80808080));
    CHECK(expectArgb(newSrgbView, newSrgbSampler, 0x40ff370d));
    CHECK(expectArgb(newRawView, newRawSampler, 0x40ff8040));
    TexFrameDone();
    return 0;
}

// A former render target can be decoded when sampled, but is always written as is.
static int testTargetSrgb(void)
{
    enum { Stage = 6 };
    // What is cleared, and what that decodes to.
    static const UINT colors[2][2] = {{0x80808080, 0x80373737}, {0xff4080ff, 0xff0d37ff}};
    IDirect3DSurface9 *back = NULL, *surface = NULL;
    IDirect3DTexture9 *texture = NULL;
    CHECK(CALL(&device, GetRenderTarget, 0, &back) == S_OK && back);
    CHECK(CALL(&device, CreateTexture, 4, 4, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT,
               &texture, NULL) == S_OK && texture);
    CHECK(CALL(texture, GetSurfaceLevel, 0, &surface) == S_OK && surface);

    // The second round renders after an sRGB view was used, with SRGBTEXTURE still set.
    for (UINT i = 0; i < 2; ++i) {
        UINT64 colorView = 0, depthView = 0, view = 0, sampler = 0, srgbView = 0;
        UINT width = 0, height = 0;
        CHECK(CALL(&device, SetTexture, Stage, NULL) == S_OK);
        CHECK(CALL(&device, SetRenderTarget, 0, surface) == S_OK);
        CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK && width == 4 && height == 4);
        CHECK(clearTarget(colorView, colors[i][0]));
        CHECK(CALL(&device, SetRenderTarget, 0, back) == S_OK);

        CHECK(CALL(&device, SetTexture, Stage, BASE(texture)) == S_OK);
        CHECK(CALL(&device, SetSamplerState, Stage, D3DSAMP_SRGBTEXTURE, FALSE) == S_OK);
        CHECK(TexPrepare(Stage, &view, &sampler) == S_OK);
        CHECK(expectArgb(view, sampler, colors[i][0]));
        CHECK(CALL(&device, SetSamplerState, Stage, D3DSAMP_SRGBTEXTURE, TRUE) == S_OK);
        CHECK(TexPrepare(Stage, &srgbView, &sampler) == S_OK && srgbView != view && srgbView != colorView);
        CHECK(expectArgb(srgbView, sampler, colors[i][1]));
    }

    CHECK(CALL(&device, SetSamplerState, Stage, D3DSAMP_SRGBTEXTURE, FALSE) == S_OK);
    CHECK(CALL(&device, SetTexture, Stage, NULL) == S_OK);
    CALL(back, Release);
    CALL(surface, Release);
    CHECK(CALL(texture, Release) == 0);
    TexFrameDone();
    return 0;
}

// Reset fails while a default pool resource exists. It keeps managed texels, but
// neither bindings nor sampler states.
static int testReset(IDirect3DTexture9 *managed)
{
    IDirect3DTexture9 *blocker = NULL;
    IDirect3DBaseTexture9 *bound = NULL;
    UINT64 view = 0, sampler = 0;
    DWORD value = 0;
    CHECK(CALL(&device, CreateTexture, 4, 4, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &blocker, NULL) == S_OK);
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == D3DERR_INVALIDCALL);
    CHECK(CALL(blocker, Release) == 0);
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == S_OK);
    RUN(checkBackBuffer(640, 480));
    CHECK(CALL(&device, GetTexture, 0, &bound) == S_OK && !bound);
    CHECK(CALL(&device, GetSamplerState, 0, D3DSAMP_MAGFILTER, &value) == S_OK && value == D3DTEXF_POINT);
    CHECK(CALL(&device, SetTexture, 0, BASE(managed)) == S_OK);
    CHECK(TexPrepare(0, &view, &sampler) == S_OK);
    CHECK(expect(view, sampler, Green));
    TexFrameDone();
    return 0;
}

// The bound depth surface is a D24S8 one of this size.
static int checkDepth24S8(UINT width, UINT height)
{
    IDirect3DSurface9 *depth = NULL;
    D3DSURFACE_DESC desc = {0};
    D3DFORMAT format = D3DFMT_UNKNOWN;
    CHECK(TexDepthFormat(&format) == S_OK && format == D3DFMT_D24S8);
    CHECK(CALL(&device, GetDepthStencilSurface, &depth) == S_OK && depth);
    CHECK(CALL(depth, GetDesc, &desc) == S_OK);
    CHECK(desc.Format == D3DFMT_D24S8 && desc.Usage == D3DUSAGE_DEPTHSTENCIL && desc.Pool == D3DPOOL_DEFAULT);
    CHECK(desc.Width == width && desc.Height == height);
    CALL(depth, Release);
    return 0;
}

static int checkNoDepth(void)
{
    D3DFORMAT format = D3DFMT_D16;
    CHECK(TexDepthFormat(&format) == S_OK && format == D3DFMT_UNKNOWN);
    return 0;
}

// D24S8 is advertised, and works as an explicit and as an implicit depth surface.
static int testDepth24S8(void)
{
    IDirect3DSurface9 *depth = NULL, *current = NULL;
    UINT64 colorView = 0, depthView = 0, sameView = 0;
    UINT width = 0, height = 0;
    const ULONG refs = deviceRefs;
    CHECK(TexFormat(D3DRTYPE_SURFACE, D3DFMT_D24X8, D3DUSAGE_DEPTHSTENCIL));
    CHECK(TexFormat(D3DRTYPE_SURFACE, D3DFMT_D24S8, D3DUSAGE_DEPTHSTENCIL));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, D3DFMT_D24S8, D3DUSAGE_DEPTHSTENCIL));
    CHECK(TexDepthFormat(NULL) == D3DERR_INVALIDCALL);

    // Explicit: a renderer texture of its own.
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == S_OK);
    RUN(checkNoDepth());
    CHECK(CALL(&device, CreateDepthStencilSurface, 640, 480, D3DFMT_D24S8, D3DMULTISAMPLE_NONE, 0, FALSE,
               &depth, NULL) == S_OK && depth);
    CHECK(CALL(&device, SetDepthStencilSurface, depth) == S_OK);
    CHECK(CALL(&device, GetDepthStencilSurface, &current) == S_OK && current == depth);
    CALL(current, Release);
    RUN(checkDepth24S8(640, 480));
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK);
    CHECK(width == 640 && height == 480 && !colorView && depthView && depthView != UINT64_MAX);

    // The application's reference blocks Reset. Without it, the binding keeps the surface.
    CHECK(TexReset(&device, 320, 200, D3DFMT_X8R8G8B8, D3DFMT_D24S8) == D3DERR_INVALIDCALL);
    CHECK(CALL(depth, Release) == 0 && deviceRefs == refs);
    RUN(checkDepth24S8(640, 480));
    CHECK(TexTargets(&colorView, &sameView, &width, &height) == S_OK && sameView == depthView);
    CHECK(CALL(&device, SetDepthStencilSurface, NULL) == S_OK);
    CHECK(CALL(&device, GetDepthStencilSurface, &current) == D3DERR_NOTFOUND && !current);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK && depthView == UINT64_MAX);
    RUN(checkNoDepth());
    TexFrameDone();

    // Implicit: the device's own depth target, which is view 0.
    CHECK(TexReset(&device, 320, 200, D3DFMT_X8R8G8B8, D3DFMT_D24S8) == S_OK);
    RUN(checkBackBuffer(320, 200));
    RUN(checkDepth24S8(320, 200));
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK);
    CHECK(width == 320 && height == 200 && !colorView && !depthView);
    CHECK(CALL(&device, GetDepthStencilSurface, &depth) == S_OK && depth);
    CHECK(CALL(&device, SetDepthStencilSurface, NULL) == S_OK);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK && depthView == UINT64_MAX);
    CHECK(CALL(&device, SetDepthStencilSurface, depth) == S_OK);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK && !depthView);
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == D3DERR_INVALIDCALL);
    CHECK(CALL(depth, Release) == 0 && deviceRefs == refs);
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == S_OK);
    CHECK(CALL(&device, GetDepthStencilSurface, &current) == D3DERR_NOTFOUND && !current);
    return 0;
}

// A16B16G16R16F is only a render target of at most 64 MiB. Everything else fails before
// the renderer hears of it.
static int testHdrRejected(void)
{
    enum { Wide = 4096, High = 2049 }; // One row more than 64 MiB.
    static const struct { DWORD usage; D3DPOOL pool; HRESULT result; } invalid[] = {
        {0, D3DPOOL_DEFAULT, D3DERR_NOTAVAILABLE},
        {0, D3DPOOL_MANAGED, D3DERR_NOTAVAILABLE},
        {0, D3DPOOL_SYSTEMMEM, D3DERR_NOTAVAILABLE},
        {D3DUSAGE_DYNAMIC, D3DPOOL_DEFAULT, D3DERR_NOTAVAILABLE},
        {D3DUSAGE_RENDERTARGET | D3DUSAGE_DYNAMIC, D3DPOOL_DEFAULT, D3DERR_INVALIDCALL},
        {D3DUSAGE_RENDERTARGET, D3DPOOL_MANAGED, D3DERR_INVALIDCALL}
    };
    const D3DFORMAT format = D3DFMT_A16B16G16R16F;
    IDirect3DTexture9 *texture = NULL;
    IDirect3DSurface9 *surface = NULL;
    const UINT64 handle = lastHandle;
    const UINT sent = sends;
    const ULONG refs = deviceRefs;

    CHECK(TexFormat(D3DRTYPE_SURFACE, format, D3DUSAGE_RENDERTARGET));
    CHECK(!TexFormat(D3DRTYPE_SURFACE, format, 0));
    CHECK(TexFormat(D3DRTYPE_TEXTURE, format, D3DUSAGE_RENDERTARGET));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, format, 0));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, format, D3DUSAGE_DYNAMIC));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, format, D3DUSAGE_QUERY_SRGBREAD));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, format, D3DUSAGE_RENDERTARGET | D3DUSAGE_QUERY_SRGBREAD));
    CHECK(!TexFormat(D3DRTYPE_TEXTURE, format, D3DUSAGE_RENDERTARGET | D3DUSAGE_QUERY_SRGBWRITE));

    for (UINT i = 0; i < sizeof invalid / sizeof *invalid; ++i)
        CHECK(CALL(&device, CreateTexture, 4, 4, 1, invalid[i].usage, format, invalid[i].pool,
                   &texture, NULL) == invalid[i].result && !texture);
    CHECK(CALL(&device, CreateOffscreenPlainSurface, 4, 4, format, D3DPOOL_DEFAULT,
               &surface, NULL) == D3DERR_NOTAVAILABLE && !surface);
    CHECK(CALL(&device, CreateRenderTarget, 4, 4, format, D3DMULTISAMPLE_NONE, 0, TRUE, // Lockable.
               &surface, NULL) == D3DERR_NOTAVAILABLE && !surface);

    CHECK(CALL(&device, CreateTexture, Wide, High, 1, D3DUSAGE_RENDERTARGET, format, D3DPOOL_DEFAULT,
               &texture, NULL) == D3DERR_OUTOFVIDEOMEMORY && !texture);
    CHECK(CALL(&device, CreateRenderTarget, Wide, High, format, D3DMULTISAMPLE_NONE, 0, FALSE,
               &surface, NULL) == D3DERR_OUTOFVIDEOMEMORY && !surface);
    CHECK(lastHandle == handle && sends == sent && deviceRefs == refs);
    return 0;
}

// There is no sRGB view to sample, so preparing one fails without asking for it.
static int testHdrSrgb(void)
{
    enum { Stage = 6 };
    IDirect3DTexture9 *texture = NULL;
    UINT64 view = 0, sampler = 0;
    CHECK(CALL(&device, CreateTexture, 4, 4, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A16B16G16R16F, D3DPOOL_DEFAULT,
               &texture, NULL) == S_OK && texture);
    CHECK(CALL(&device, SetTexture, Stage, BASE(texture)) == S_OK);
    CHECK(CALL(&device, SetSamplerState, Stage, D3DSAMP_SRGBTEXTURE, TRUE) == S_OK);
    const UINT64 handle = lastHandle;
    const UINT sent = sends;
    CHECK(TexPrepare(Stage, &view, &sampler) == D3DERR_NOTAVAILABLE && !view && !sampler);
    CHECK(lastHandle == handle && sends == sent);
    CHECK(CALL(&device, SetSamplerState, Stage, D3DSAMP_SRGBTEXTURE, FALSE) == S_OK);
    CHECK(TexPrepare(Stage, &view, &sampler) == S_OK && view && sampler);
    CHECK(CALL(&device, SetTexture, Stage, NULL) == S_OK);
    CHECK(CALL(texture, Release) == 0);
    TexFrameDone();
    return 0;
}

static int checkColorFormat(D3DFORMAT expected)
{
    D3DFORMAT format = D3DFMT_UNKNOWN;
    CHECK(TexColorFormat(&format) == S_OK && format == expected);
    return 0;
}

// A standalone target: the binding outlives the application's reference, and the
// renderer's texture outlives the binding until the frame is done.
static int testHdrSurface(void)
{
    IDirect3DSurface9 *back = NULL, *surface = NULL, *current = NULL;
    D3DSURFACE_DESC desc = {0};
    D3DLOCKED_RECT locked = {0};
    UINT64 colorView = 0, sameView = 0, depthView = 0;
    UINT width = 0, height = 0;
    const ULONG refs = deviceRefs;
    CHECK(TexColorFormat(NULL) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, GetRenderTarget, 0, &back) == S_OK && back);
    CHECK(CALL(&device, CreateRenderTarget, 16, 8, D3DFMT_A16B16G16R16F, D3DMULTISAMPLE_NONE, 0, FALSE,
               &surface, NULL) == S_OK && surface);
    CHECK(CALL(surface, GetDesc, &desc) == S_OK);
    CHECK(desc.Format == D3DFMT_A16B16G16R16F && desc.Usage == D3DUSAGE_RENDERTARGET &&
          desc.Pool == D3DPOOL_DEFAULT && desc.Width == 16 && desc.Height == 8);
    CHECK(CALL(surface, LockRect, &locked, NULL, D3DLOCK_READONLY) == D3DERR_INVALIDCALL && !locked.pBits);
    RUN(checkColorFormat(D3DFMT_X8R8G8B8)); // Not bound yet.

    CHECK(CALL(&device, SetRenderTarget, 0, surface) == S_OK);
    CHECK(viewportWidth == 16 && viewportHeight == 8);
    RUN(checkColorFormat(D3DFMT_A16B16G16R16F));
    CHECK(CALL(&device, GetRenderTarget, 0, &current) == S_OK && current == surface);
    CALL(current, Release);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK);
    CHECK(width == 16 && height == 8 && colorView && depthView == UINT64_MAX);

    CHECK(CALL(surface, Release) == 0);
    RUN(checkColorFormat(D3DFMT_A16B16G16R16F));
    CHECK(TexTargets(&sameView, &depthView, &width, &height) == S_OK && sameView == colorView);

    // Restoring the back buffer drops the last reference. The queued frame may still
    // use the view, so it can be cleared until that is done.
    const UINT sent = sends;
    CHECK(CALL(&device, SetRenderTarget, 0, back) == S_OK);
    CHECK(viewportWidth == 640 && viewportHeight == 480);
    RUN(checkColorFormat(D3DFMT_X8R8G8B8));
    CHECK(TexTargets(&sameView, &depthView, &width, &height) == S_OK && !sameView);
    CHECK(width == 640 && height == 480);
    CHECK(sends == sent && clearTarget(colorView, color8888[Cyan]));
    TexFrameDone();
    CHECK(sends == sent + 1); // Destroyed.
    CALL(back, Release);
    CHECK(deviceRefs == refs);

    // Reset fails while the application holds a target, but drops one that is only bound.
    CHECK(CALL(&device, CreateRenderTarget, 4, 4, D3DFMT_A16B16G16R16F, D3DMULTISAMPLE_NONE, 0, FALSE,
               &surface, NULL) == S_OK && surface);
    CHECK(CALL(&device, SetRenderTarget, 0, surface) == S_OK);
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == D3DERR_INVALIDCALL);
    RUN(checkColorFormat(D3DFMT_A16B16G16R16F));
    CHECK(CALL(surface, Release) == 0);
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == S_OK);
    RUN(checkBackBuffer(640, 480));
    RUN(checkColorFormat(D3DFMT_X8R8G8B8));
    CHECK(deviceRefs == refs);
    return 0;
}

// What is bound as render target 1, with the reference that asking for it adds dropped.
static int checkSecondSurface(IDirect3DSurface9 *expected)
{
    IDirect3DSurface9 *current = NULL;
    const HRESULT hr = CALL(&device, GetRenderTarget, 1, &current);
    CHECK(hr == (expected ? S_OK : D3DERR_NOTFOUND) && current == expected);
    if (current) CALL(current, Release);
    return 0;
}

// Any target can be bound as target 1, but only one that matches target 0 can be used.
static int testSecondTarget(void)
{
    enum { Stage = 3 };
    static const struct { UINT width, height; D3DFORMAT format; } mismatched[] = {
        {8, 8, D3DFMT_A8R8G8B8}, {16, 16, D3DFMT_A8R8G8B8},
        {16, 8, D3DFMT_X8R8G8B8}, {16, 8, D3DFMT_A16B16G16R16F}
    };
    IDirect3DSurface9 *back = NULL, *first = NULL, *second = NULL, *other = NULL;
    IDirect3DTexture9 *textures[2] = {NULL};
    UINT64 colorView = 0, secondView = 0, sameView = 0, depthView = 0, view = 0, sampler = 0;
    UINT width = 0, height = 0;
    const ULONG refs = deviceRefs;
    CHECK(CALL(&device, GetRenderTarget, 0, &back) == S_OK && back);
    CHECK(TexSecondTarget(NULL) == D3DERR_INVALIDCALL);
    CHECK(TexSecondTarget(&secondView) == S_OK && secondView == UINT64_MAX);
    RUN(checkSecondSurface(NULL));
    for (UINT i = 0; i < 2; ++i)
        CHECK(CALL(&device, CreateTexture, 16, 8, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT,
                   &textures[i], NULL) == S_OK && textures[i]);
    CHECK(CALL(textures[0], GetSurfaceLevel, 0, &first) == S_OK);
    CHECK(CALL(textures[1], GetSurfaceLevel, 0, &second) == S_OK);

    // There are two targets, and only the second can be empty.
    CHECK(CALL(&device, SetRenderTarget, 2, second) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, SetRenderTarget, 2, NULL) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, GetRenderTarget, 2, &other) == D3DERR_INVALIDCALL && !other);
    CHECK(CALL(&device, SetRenderTarget, 1, NULL) == S_OK);
    CHECK(CALL(&device, SetRenderTarget, 0, NULL) == D3DERR_INVALIDCALL);

    // Binding target 1 first leaves the viewport alone, but nothing can be drawn yet.
    CHECK(CALL(&device, SetRenderTarget, 0, back) == S_OK); // Reset does not report its size.
    CHECK(viewportWidth == 640 && viewportHeight == 480);
    CHECK(CALL(&device, SetRenderTarget, 1, second) == S_OK);
    CHECK(viewportWidth == 640 && viewportHeight == 480);
    RUN(checkSecondSurface(second));
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == D3DERR_INVALIDCALL);
    CHECK(CALL(&device, SetRenderTarget, 0, first) == S_OK);
    CHECK(viewportWidth == 16 && viewportHeight == 8);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK && width == 16 && height == 8);
    CHECK(TexSecondTarget(&secondView) == S_OK);
    CHECK(colorView && secondView && secondView != UINT64_MAX && secondView != colorView);
    CHECK(clearTarget(colorView, color8888[Magenta]) && clearTarget(secondView, color8888[Cyan]));

    // A surface that cannot be a target fails, and leaves target 1 bound.
    CHECK(CALL(&device, CreateOffscreenPlainSurface, 16, 8, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &other, NULL) == S_OK);
    CHECK(CALL(&device, SetRenderTarget, 1, other) == D3DERR_INVALIDCALL);
    CHECK(CALL(other, Release) == 0);
    other = NULL;
    RUN(checkSecondSurface(second));

    // Neither target can be sampled.
    for (UINT i = 0; i < 2; ++i) {
        CHECK(CALL(&device, SetTexture, Stage, BASE(textures[i])) == S_OK);
        CHECK(TexPrepare(Stage, &view, &sampler) == D3DERR_INVALIDCALL && !view && !sampler);
    }

    // One surface as both targets, then other sizes and formats.
    CHECK(CALL(&device, SetRenderTarget, 1, first) == S_OK);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == D3DERR_INVALIDCALL);
    for (UINT i = 0; i < sizeof mismatched / sizeof *mismatched; ++i) {
        CHECK(CALL(&device, CreateRenderTarget, mismatched[i].width, mismatched[i].height, mismatched[i].format,
                   D3DMULTISAMPLE_NONE, 0, FALSE, &other, NULL) == S_OK && other);
        CHECK(CALL(&device, SetRenderTarget, 1, other) == S_OK);
        CHECK(viewportWidth == 16 && viewportHeight == 8);
        CHECK(TexTargets(&colorView, &depthView, &width, &height) == D3DERR_INVALIDCALL);
        CHECK(CALL(&device, SetRenderTarget, 1, NULL) == S_OK);
        CHECK(CALL(other, Release) == 0);
        other = NULL;
        CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK);
    }

    // The second texture is still at the stage. It is no longer a target, and shows its clear.
    CHECK(TexPrepare(Stage, &view, &sampler) == S_OK);
    CHECK(expect(view, sampler, Cyan));
    CHECK(CALL(&device, SetTexture, Stage, NULL) == S_OK);
    TexFrameDone();

    // The binding alone keeps a target, and its handles outlive the binding until the frame is done.
    CHECK(CALL(&device, SetRenderTarget, 1, second) == S_OK);
    CALL(second, Release);
    CHECK(CALL(textures[1], Release) == 0);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK);
    CHECK(TexSecondTarget(&sameView) == S_OK && sameView == secondView);
    const UINT sent = sends;
    CHECK(CALL(&device, SetRenderTarget, 1, NULL) == S_OK && sends == sent);
    RUN(checkSecondSurface(NULL));
    TexFrameDone();
    CHECK(sends == sent + 1); // Destroyed.

    // Reset fails while the application holds target 1, but drops one that is only bound.
    CHECK(CALL(&device, SetRenderTarget, 0, back) == S_OK);
    CALL(back, Release);
    CALL(first, Release);
    CHECK(CALL(textures[0], Release) == 0);
    CHECK(CALL(&device, CreateRenderTarget, 640, 480, D3DFMT_X8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE,
               &second, NULL) == S_OK && second);
    CHECK(CALL(&device, SetRenderTarget, 1, second) == S_OK);
    CHECK(TexTargets(&colorView, &depthView, &width, &height) == S_OK && !colorView); // Matches the back buffer.
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == D3DERR_INVALIDCALL);
    RUN(checkSecondSurface(second));
    CHECK(CALL(second, Release) == 0);
    CHECK(TexReset(&device, 640, 480, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == S_OK);
    RUN(checkSecondSurface(NULL));
    CHECK(TexSecondTarget(&secondView) == S_OK && secondView == UINT64_MAX);
    CHECK(deviceRefs == refs);
    TexFrameDone();
    return 0;
}

int WINAPI TestMain(const struct Callbacks *callbacks)
{
    host = callbacks;
    importAlloc = callbacks->alloc;
    importFree = callbacks->release;

    const int formatsLine = TextureFormats();
    if (formatsLine) return 10000 + formatsLine;

    IDirect3DTexture9 *texture = NULL;
    CHECK(TexReset(&device, 320, 200, D3DFMT_X8R8G8B8, D3DFMT_UNKNOWN) == S_OK);
    CHECK(CALL(&device, CreateTexture, 8, 8, 0, 0, D3DFMT_DXT1, D3DPOOL_MANAGED, &texture, NULL) == S_OK && texture);
    RUN(testLocks(texture));
    RUN(testLifetime(&texture));
    RUN(testPendingUpdate(texture));
    RUN(testSampler());
    RUN(testPure(texture));
    RUN(testRecording());
    RUN(testCube(D3DFMT_DXT3));
    RUN(testCube(D3DFMT_DXT5));
    RUN(testUpdateTexture());
    RUN(testUpdateSurface());
    RUN(testDynamicDiscard());
    RUN(testTargets(texture));
    RUN(testSrgb());
    RUN(testTargetSrgb());
    RUN(testReset(texture));
    RUN(testDepth24S8());
    RUN(testHdrRejected());
    RUN(testHdrSrgb());
    RUN(testHdrSurface());
    RUN(testSecondTarget());

    CHECK(CALL(&device, SetTexture, 0, NULL) == S_OK);
    CHECK(CALL(texture, Release) == 0);
    TexShutdown();
    CHECK(deviceRefs == 1);
    CHECK(!badCall);
    return 0;
}
