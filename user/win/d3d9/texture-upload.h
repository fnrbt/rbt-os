// Renderer textures and samplers for textures.c, sent as Render/1 batches of their own.
// Include after windows.h and d3d9.h.
#ifndef TEXTURE_UPLOAD_H
#define TEXTURE_UPLOAD_H

// Create a single-level 2D texture of at most 4096x4096 and a view of it, and upload `data`
// if it is not null. Render targets and depth textures take no data. A16B16G16R16F targets
// are RGBA16Float, all others BGRA8Unorm. On failure both handles are zero.
HRESULT TxUpload(UINT64 *texture, UINT64 *view, UINT width, UINT height, D3DFORMAT format,
                 const void *data, UINT pitch, DWORD usage);

// Create a second view of a color texture from TxUpload, which decodes sRGB when sampled.
// colorTarget tells whether the texture was created with D3DUSAGE_RENDERTARGET. It must not
// be an A16B16G16R16F one, which has no sRGB form. On failure the view is zero.
HRESULT TxSrgbView(UINT64 texture, BOOL colorTarget, UINT64 *view);

// D3DTADDRESS_WRAP, MIRROR or CLAMP; D3DTEXF_POINT or LINEAR, and also NONE for mip.
HRESULT TxSampler(UINT64 *sampler, DWORD u, DWORD v, DWORD w, DWORD mag, DWORD min, DWORD mip);

// Zero handles are ignored. Views are destroyed before their texture.
void TxDestroy(UINT64 texture, UINT64 view, UINT64 srgbView, UINT64 sampler);

#ifdef D3D9_ENGINE
// Copy raw BGRA8 pixels from or to a rectangle of a BGRA8Unorm target. The rectangle must be
// inside the target, with extents of 1 to 4096, and pitch at least width * 4. After a failure
// some of the rows may have been copied.
HRESULT TxReadPixels(UINT64 texture, UINT x, UINT y, UINT width, UINT height, void *data, UINT pitch);
HRESULT TxWritePixels(UINT64 texture, UINT x, UINT y, UINT width, UINT height, const void *data, UINT pitch);

// Copy all of a target to a different one of the same size and format.
HRESULT TxCopyTarget(UINT64 src, UINT64 dst, UINT width, UINT height);
#endif

#endif
