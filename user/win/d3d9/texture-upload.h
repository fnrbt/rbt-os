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

#endif
