// Textures, surfaces, render targets and samplers of the full-runtime device.
// Include after windows.h and d3d9.h.
#pragma once

// --- sampler stages -----------------------------------------------------------

// Direct3D numbers the pixel samplers 0 to 15 and the vertex samplers 257 to 260
// (D3DVERTEXTEXTURESAMPLER0 to 3). Compact stages are 0 to 15 and 16 to 19. The IDirect3DDevice9
// methods, D3d9RecordSampler and TexReadSampler take Direct3D's numbers; TexPrepare,
// TexPrepareSubresource, TexDrawBudget and TexValidate take compact ones.
enum { TexPixelStages = 16, TexVertexStages = 4, TexStages = TexPixelStages + TexVertexStages };

// The compact stage, or TexStages if there is none.
static inline UINT TexCompactStage(DWORD stage)
{
    if (stage < TexPixelStages) return (UINT)stage;
    const DWORD vertex = stage - (DWORD)D3DVERTEXTEXTURESAMPLER0; // wraps around below it
    return vertex < TexVertexStages ? TexPixelStages + (UINT)vertex : TexStages;
}

// The inverse, for a valid compact stage.
static inline DWORD TexPublicStage(UINT stage)
{
    return stage < TexPixelStages ? stage : (DWORD)D3DVERTEXTEXTURESAMPLER0 + (stage - TexPixelStages);
}

// --- provided by the device ---------------------------------------------------

UINT64 D3d9NextHandle(void);
HRESULT D3d9Send(const UINT *data, UINT byteCount);
#ifdef D3D9_ENGINE
// Submit an envelope that reads back outputBytes bytes, and wait for them.
HRESULT D3d9Read(const UINT *data, UINT byteCount, void *output, UINT outputBytes);
// Submit an envelope without output, in order, and do not wait for it. data is copied before this
// returns. A rejected envelope loses the device; a later failure is reported by the next
// synchronous operation. Like D3d9Send, this does not flush.
HRESULT D3d9SendDraw(const UINT *data, UINT byteCount);
// Submit the draws that the engine has queued. Call this before D3d9NextHandle, since the
// renderer must see their handles before any newer ones, and before anything that queued draws
// must precede: D3d9Send and D3d9Read do not flush. Fails if the device is lost, which a failed
// flush makes it.
HRESULT D3d9FlushDraws(void);
// Report a failure that cannot be returned: the device is lost until it is reset.
void D3d9Lose(void);
#endif
// Called when a resource gains its first external reference (TRUE) or loses its
// last (FALSE). Dropping the last device reference may call TexShutdown.
ULONG D3d9DeviceRef(BOOL add);
// Called after a successful SetRenderTarget(0) with the size of the bound surface, to
// reset the viewport. Not called by TexReset or TexShutdown.
void D3d9TargetChanged(UINT width, UINT height);
// Whether the device was created with D3DCREATE_PUREDEVICE. GetSamplerState then
// fails; GetTexture, which returns a COM interface, setters and draws are unaffected.
BOOL D3d9Pure(void);
// Called by SetSamplerState with a valid change. TRUE means that a state block being
// recorded took it, so it is not applied; FALSE means to apply it. stage is Direct3D's number.
BOOL D3d9RecordSampler(DWORD stage, D3DSAMPLERSTATETYPE key, DWORD value);

// --- called by the device -------------------------------------------------------

// Create the implicit surfaces, for a new device as well as for Reset. depth is
// D3DFMT_UNKNOWN for none. Fails without side effects while the application holds
// an implicit surface or anything else in D3DPOOL_DEFAULT.
// D3DFMT_D24S8 has real stencil storage, which can be cleared. Stencil testing is not
// supported, so the device must reject it.
HRESULT TexReset(IDirect3DDevice9 *device, UINT width, UINT height, D3DFORMAT color, D3DFORMAT depth);
void TexShutdown(void);

// Current targets. View 0 is the device's own target; depth UINT64_MAX is none.
// The size is that of both targets: RGCS requires exact equality, so a depth
// surface that is larger or smaller than the color target is D3DERR_INVALIDCALL.
// So is a render target 1 that is target 0 itself or differs from it in size or format:
// SetRenderTarget accepts these, since applications change the targets one by one.
HRESULT TexTargets(UINT64 *colorView, UINT64 *depthView, UINT *width, UINT *height);
// Render target 1, after TexTargets has succeeded. UINT64_MAX is none.
HRESULT TexSecondTarget(UINT64 *view);
// Format of the bound depth surface, implicit or not; D3DFMT_UNKNOWN if there is none.
HRESULT TexDepthFormat(D3DFORMAT *format);
// Format of the bound color target, implicit or not; D3DFMT_UNKNOWN if there is none.
HRESULT TexColorFormat(D3DFORMAT *format);

// GetSamplerState for the device's own use, such as state blocks: works when pure too.
HRESULT TexReadSampler(DWORD stage, D3DSAMPLERSTATETYPE key, DWORD *out);

// What a draw samples at a compact stage, uploading it first if it changed. Both outputs
// are 0 if nothing is bound. The handles stay valid until TexFrameDone, and for draws that the
// engine has queued by then until it flushes them. An upload flushes earlier draws. Returns
// D3DERR_OUTOFVIDEOMEMORY when a frame uses too many: finish it and try again.
HRESULT TexPrepare(UINT stage, UINT64 *view, UINT64 *sampler);
HRESULT TexPrepareSubresource(UINT stage, UINT face, UINT mip, UINT64 *view, UINT64 *sampler);
#ifdef D3D9_ENGINE
// Bytes that Gpu/1 leaves for the one buffer that holds the vertices, indices and uniforms of a
// run of compatible draws, or 0 if the run cannot fit. Always a multiple of the 4096-byte page.
// Call this before the draw, after TexPrepare has succeeded for every stage in samplerMask (bit n
// is compact stage n; bits from 20 up give 0), with the bindings and LODs unchanged since.
// attachments counts the active color and depth targets.
//
// Gpu/1 allows 16 resources: the attachments, the buffer and each distinct texture, whatever its
// views and however many pixel and vertex stages share it. It also allows 64 MiB of page-rounded uploads. Each texture is assumed to need its
// selected level as RGBA8, even if already uploaded; render targets need no upload. Unbound
// stages share one 1x1 black texture, of one page. This has no side effects.
UINT TexDrawBudget(UINT samplerMask, UINT attachments);

// Whether compact stage 0, which the fixed-function pipeline samples, has a texture of any type.
// This takes no reference.
BOOL TexFixedBound(void);
// For ValidateDevice: whether TexTargets, and TexPrepare for every stage in samplerMask (as for
// TexDrawBudget), would accept the current bindings and states. This has no side effects, so it
// cannot predict failures of uploads or allocations. Stages that are not in the mask are ignored,
// and unbound ones are valid. Checks the targets first, then the stages in ascending order:
//   D3DERR_CONFLICTINGRENDERSTATE  the targets do not agree, or a sampled texture is a current
//                                  color target or has its selected level locked for writing
//   D3DERR_WRONGTEXTUREFORMAT      a sampled texture is a cube, or HDR and read as sRGB
//   D3DERR_INVALIDCALL             the mask has bits from 20 up
HRESULT TexValidate(UINT samplerMask);
#endif

// The current operation has taken its handles (or failed): destroy what only it still used,
// after flushing the engine's queued draws. Failures lose the device.
void TexFrameDone(void);

// For CheckDeviceFormat. Reports D3DFMT_D24S8 as a depth-stencil surface: stencil can be
// cleared, but not tested. D3DFMT_A16B16G16R16F is only a render target: a surface, or a 2D
// texture that can be blended and filtered, but has neither CPU data nor sRGB reads.
BOOL TexFormat(D3DRESOURCETYPE type, D3DFORMAT format, DWORD usage);

// --- IDirect3DDevice9 methods ---------------------------------------------------

HRESULT WINAPI TexDeviceCreateTexture(IDirect3DDevice9 *, UINT width, UINT height, UINT levels, DWORD usage,
                                      D3DFORMAT format, D3DPOOL pool, IDirect3DTexture9 **out, HANDLE *shared);
HRESULT WINAPI TexDeviceCreateCubeTexture(IDirect3DDevice9 *, UINT edge, UINT levels, DWORD usage,
                                          D3DFORMAT format, D3DPOOL pool, IDirect3DCubeTexture9 **out, HANDLE *shared);
HRESULT WINAPI TexDeviceGetBackBuffer(IDirect3DDevice9 *, UINT chain, UINT index, D3DBACKBUFFER_TYPE type,
                                      IDirect3DSurface9 **out);
HRESULT WINAPI TexDeviceCreateRenderTarget(IDirect3DDevice9 *, UINT width, UINT height, D3DFORMAT format,
                                           D3DMULTISAMPLE_TYPE samples, DWORD quality, BOOL lockable,
                                           IDirect3DSurface9 **out, HANDLE *shared);
HRESULT WINAPI TexDeviceCreateDepthStencilSurface(IDirect3DDevice9 *, UINT width, UINT height, D3DFORMAT format,
                                                  D3DMULTISAMPLE_TYPE samples, DWORD quality, BOOL discard,
                                                  IDirect3DSurface9 **out, HANDLE *shared);
HRESULT WINAPI TexDeviceCreateOffscreenPlainSurface(IDirect3DDevice9 *, UINT width, UINT height, D3DFORMAT format,
                                                    D3DPOOL pool, IDirect3DSurface9 **out, HANDLE *shared);
HRESULT WINAPI TexDeviceSetRenderTarget(IDirect3DDevice9 *, DWORD index, IDirect3DSurface9 *surface);
HRESULT WINAPI TexDeviceGetRenderTarget(IDirect3DDevice9 *, DWORD index, IDirect3DSurface9 **out);
HRESULT WINAPI TexDeviceSetDepthStencilSurface(IDirect3DDevice9 *, IDirect3DSurface9 *surface);
HRESULT WINAPI TexDeviceGetDepthStencilSurface(IDirect3DDevice9 *, IDirect3DSurface9 **out);
HRESULT WINAPI TexDeviceUpdateTexture(IDirect3DDevice9 *, IDirect3DBaseTexture9 *src, IDirect3DBaseTexture9 *dst);
HRESULT WINAPI TexDeviceUpdateSurface(IDirect3DDevice9 *, IDirect3DSurface9 *src, const RECT *rect,
                                      IDirect3DSurface9 *dst, const POINT *point);
#ifdef D3D9_ENGINE
// A8R8G8B8 and X8R8G8B8 only; other formats that the API allows are D3DERR_NOTAVAILABLE.
// Filtering clamps to the source rectangle.
HRESULT WINAPI TexDeviceGetRenderTargetData(IDirect3DDevice9 *, IDirect3DSurface9 *src, IDirect3DSurface9 *dst);
HRESULT WINAPI TexDeviceStretchRect(IDirect3DDevice9 *, IDirect3DSurface9 *src, const RECT *srcRect,
                                    IDirect3DSurface9 *dst, const RECT *dstRect, D3DTEXTUREFILTERTYPE filter);
HRESULT WINAPI TexDeviceColorFill(IDirect3DDevice9 *, IDirect3DSurface9 *surface, const RECT *rect, D3DCOLOR color);
#endif
HRESULT WINAPI TexDeviceSetTexture(IDirect3DDevice9 *, DWORD stage, IDirect3DBaseTexture9 *texture);
HRESULT WINAPI TexDeviceGetTexture(IDirect3DDevice9 *, DWORD stage, IDirect3DBaseTexture9 **out);
HRESULT WINAPI TexDeviceSetSamplerState(IDirect3DDevice9 *, DWORD stage, D3DSAMPLERSTATETYPE type, DWORD value);
HRESULT WINAPI TexDeviceGetSamplerState(IDirect3DDevice9 *, DWORD stage, D3DSAMPLERSTATETYPE type, DWORD *out);
HRESULT WINAPI TexDeviceEvictManagedResources(IDirect3DDevice9 *);
