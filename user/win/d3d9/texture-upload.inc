// Texture and sampler batches for the renderer. Included at the end of textures.c, after
// textures.h has declared D3d9NextHandle and D3d9Send.
//
// With the engine, every operation starts with D3d9FlushDraws: draws that the application
// issued earlier must come first, and so must the handles that they create. No draw can be
// queued before the operation ends, so once is enough.
#include "texture-upload.h"

// Command templates encoded by the renderer's own codec at build time.
struct TxPatch { USHORT offset; BYTE argument, size; };
#include "texture-commands.inc"

// textures.fs: convert rows of the image at src to tightly packed RGBA8 at dst.
extern void TexConvert(int64_t format, int64_t src, int64_t pitch, int64_t width,
                       int64_t firstRow, int64_t rowCount, int64_t dst);

enum {
    TxMagic = 0x31444e52,
    TxMaxExtent = 4096,
    TxPayloadBytes = 262144,
    TxCommandBytes = 1024,
    // Four header words, then the length of the grant if there is one
    TxPlainStart = 16,
    TxGrantStart = 20
};
_Static_assert(sizeof TxHeaderBytes + sizeof TxCreateSampledBytes + sizeof TxCreateTargetBytes +
               sizeof TxCreateHdrTargetBytes + sizeof TxCreateDepthBytes + sizeof TxCreateDepthStencilBytes +
               sizeof TxCreateSrgbViewBytes + sizeof TxCreateTargetSrgbViewBytes +
               sizeof TxWriteTextureBytes + sizeof TxCreateStagingBytes +
               sizeof TxCopyRowsBytes + sizeof TxCreateSamplerBytes + sizeof TxDestroyStagingBytes +
               sizeof TxDestroyTextureBytes + 2 * sizeof TxDestroyViewBytes + sizeof TxDestroySamplerBytes
               <= TxCommandBytes, "every batch fits its command space");
_Static_assert(TxPayloadBytes / (TxMaxExtent * 4) >= 4, "a chunk holds a row of compressed blocks");
_Static_assert(sizeof TxAddressTags == 3 && D3DTADDRESS_WRAP == 1 && D3DTADDRESS_MIRROR == 2 &&
               D3DTADDRESS_CLAMP == 3, "address modes");
_Static_assert(sizeof TxFilterTags == 2 && D3DTEXF_NONE == 0 && D3DTEXF_POINT == 1 &&
               D3DTEXF_LINEAR == 2, "filters");

// The one batch being built: envelope header, commands, then the grant.
static _Alignas(16) UINT txEnvelope[(TxGrantStart + TxCommandBytes + TxPayloadBytes) / 4];
static UINT txStart, txEnd, txCommands;

static void txPatch(UINT at, const struct TxPatch *patches, UINT count, const UINT64 *args)
{
    BYTE *const bytes = (BYTE *)txEnvelope + at;
    for (UINT i = 0; i < count; i++)
        for (UINT b = 0; b < patches[i].size; b++)
            bytes[patches[i].offset + b] = (BYTE)(args[patches[i].argument] >> (8 * b));
}

static void txEmit(const BYTE *bytes, UINT size, const struct TxPatch *patches, UINT patchCount,
                   UINT commands, const UINT64 *args)
{
    // Volatile keeps the compiler from turning this into a call to memcpy.
    volatile BYTE *const out = (BYTE *)txEnvelope + txEnd;
    for (UINT i = 0; i < size; i++) out[i] = bytes[i];
    txPatch(txEnd, patches, patchCount, args);
    txEnd += size;
    txCommands += commands;
}
#define TX_COUNT(a) (sizeof(a) / sizeof *(a))
#define TX_EMIT(name, ...) \
    txEmit(name##Bytes, sizeof name##Bytes, name##Patches, TX_COUNT(name##Patches), name##Commands, \
           (const UINT64[]){__VA_ARGS__})

static void txBegin(BOOL grant)
{
    txStart = txEnd = grant ? TxGrantStart : TxPlainStart;
    txCommands = 0;
    TX_EMIT(TxHeader, 0);
}

// Convert rows into the grant, which follows the last command.
static void txConvert(D3DFORMAT format, const void *data, UINT pitch, UINT width, UINT first, UINT rows)
{
    TexConvert((int64_t)(UINT)format, (int64_t)(uintptr_t)data, pitch, width, first, rows,
               (int64_t)(uintptr_t)((BYTE *)txEnvelope + txEnd));
}

// Complete the envelope and return its size.
static UINT txFinish(UINT grantBytes)
{
    const UINT64 count = txCommands;
    txPatch(txStart, TxHeaderPatches, TX_COUNT(TxHeaderPatches), &count);
    txEnvelope[0] = TxMagic;
    txEnvelope[1] = txEnd - txStart;
    txEnvelope[2] = grantBytes != 0;
    txEnvelope[3] = 0; // Nothing to present
    if (grantBytes) txEnvelope[4] = grantBytes;
    UINT size = txEnd + grantBytes;
    while (size & 3) ((BYTE *)txEnvelope)[size++] = 0;
    return size;
}

static HRESULT txSend(UINT grantBytes)
{
    const UINT size = txFinish(grantBytes);
    return D3d9Send(txEnvelope, size);
}

// Destroy a staging buffer after copies that ended with hr, and return the first failure.
static HRESULT txDestroyStaging(UINT64 staging, HRESULT hr)
{
    txBegin(FALSE);
    TX_EMIT(TxDestroyStaging, staging);
    const HRESULT destroyed = txSend(0);
    return FAILED(hr) ? hr : destroyed;
}

// Upload through the staging buffer, then destroy it. The renderer finishes each copy
// before the next write to the buffer.
static HRESULT txCopyImage(UINT64 staging, UINT chunk, UINT64 texture, UINT width, UINT height,
                           D3DFORMAT format, const void *data, UINT pitch)
{
    const UINT rowBytes = width * 4;
    HRESULT hr = D3D_OK;
    for (UINT y = 0; y < height && SUCCEEDED(hr); y += chunk) {
        const UINT rows = height - y < chunk ? height - y : chunk;
        const UINT64 commandBuffer = D3d9NextHandle();
        txBegin(TRUE);
        TX_EMIT(TxCopyRows, staging, rowBytes, texture, 0, y, width, rows, commandBuffer);
        txConvert(format, data, pitch, width, y, rows);
        hr = txSend(rows * rowBytes);
    }
    return txDestroyStaging(staging, hr);
}

HRESULT TxUpload(UINT64 *texture, UINT64 *view, UINT width, UINT height, D3DFORMAT format,
                 const void *data, UINT pitch, DWORD usage)
{
    if (!texture || !view) return D3DERR_INVALIDCALL;
    *texture = 0;
    *view = 0;
    const DWORD attachment = usage & (D3DUSAGE_RENDERTARGET | D3DUSAGE_DEPTHSTENCIL);
    if (!width || !height || width > TxMaxExtent || height > TxMaxExtent ||
        attachment == (D3DUSAGE_RENDERTARGET | D3DUSAGE_DEPTHSTENCIL) ||
        (data && (attachment || !pitch))) return D3DERR_INVALIDCALL;

    const UINT rowBytes = width * 4;
    const UINT bytes = rowBytes * height;
    const BOOL direct = data && bytes <= TxPayloadBytes;
#ifdef D3D9_ENGINE
    const HRESULT flushed = D3d9FlushDraws();
    if (FAILED(flushed)) return flushed;
#endif
    // The renderer requires new handles to increase in the order of their commands.
    const UINT64 newTexture = D3d9NextHandle();
    const UINT64 newView = D3d9NextHandle();
    UINT64 staging = 0;
    UINT chunk = 0;
    txBegin(direct);
    if (attachment == D3DUSAGE_DEPTHSTENCIL && format == D3DFMT_D24S8)
        TX_EMIT(TxCreateDepthStencil, newTexture, newView, width, height);
    else if (attachment == D3DUSAGE_DEPTHSTENCIL) TX_EMIT(TxCreateDepth, newTexture, newView, width, height);
    else if (attachment && format == D3DFMT_A16B16G16R16F)
        TX_EMIT(TxCreateHdrTarget, newTexture, newView, width, height);
    else if (attachment) TX_EMIT(TxCreateTarget, newTexture, newView, width, height);
    else TX_EMIT(TxCreateSampled, newTexture, newView, width, height);
    if (direct) {
        TX_EMIT(TxWriteTexture, newTexture, rowBytes, width, height);
        txConvert(format, data, pitch, width, 0, height);
    } else if (data) {
        // Whole blocks of compressed formats, which are four rows high
        chunk = TxPayloadBytes / rowBytes & ~3u;
        staging = D3d9NextHandle();
        TX_EMIT(TxCreateStaging, staging, (UINT64)chunk * rowBytes);
    }
    HRESULT hr = txSend(direct ? bytes : 0);
    // The renderer may not have seen a failed batch, and destroying an unknown handle would
    // close the connection. So forget what this one created, as D3d9.fs does.
    if (FAILED(hr)) return hr;
    if (staging) {
        hr = txCopyImage(staging, chunk, newTexture, width, height, format, data, pitch);
        if (FAILED(hr)) {
            TxDestroy(newTexture, newView, 0, 0);
            return hr;
        }
    }
    *texture = newTexture;
    *view = newView;
    return D3D_OK;
}

#ifdef D3D9_ENGINE
// Update area of an existing sampled texture, without waiting. data points to the area's first
// pixel; whole means that the area is the entire texture. Returns S_FALSE, having done
// nothing, if the pixels do not fit one envelope.
static HRESULT txUpdate(UINT64 texture, const RECT *area, BOOL whole, D3DFORMAT format, const BYTE *data, UINT pitch)
{
    const UINT width = (UINT)(area->right - area->left), height = (UINT)(area->bottom - area->top);
    const UINT rowBytes = width * 4;
    const UINT bytes = rowBytes * height;
    if (bytes > TxPayloadBytes) return S_FALSE;
    const HRESULT flushed = D3d9FlushDraws();
    if (FAILED(flushed)) return flushed;
    txBegin(TRUE);
    if (whole) {
        TX_EMIT(TxWriteTexture, texture, rowBytes, width, height);
    } else {
        // In the order in which the commands create them
        const UINT64 staging = D3d9NextHandle();
        const UINT64 commandBuffer = D3d9NextHandle();
        TX_EMIT(TxCreateStaging, staging, bytes);
        TX_EMIT(TxCopyRows, staging, rowBytes, texture, (UINT)area->left, (UINT)area->top, width, height,
                commandBuffer);
        TX_EMIT(TxDestroyStaging, staging);
    }
    txConvert(format, data, pitch, width, 0, height);
    const UINT size = txFinish(bytes);
    return D3d9SendDraw(txEnvelope, size);
}
#endif

HRESULT TxSrgbView(UINT64 texture, BOOL colorTarget, UINT64 *view)
{
    if (!view) return D3DERR_INVALIDCALL;
    *view = 0;
    if (!texture) return D3DERR_INVALIDCALL;
#ifdef D3D9_ENGINE
    const HRESULT flushed = D3d9FlushDraws();
    if (FAILED(flushed)) return flushed;
#endif
    const UINT64 created = D3d9NextHandle();
    txBegin(FALSE);
    if (colorTarget) TX_EMIT(TxCreateTargetSrgbView, created, texture);
    else TX_EMIT(TxCreateSrgbView, created, texture);
    const HRESULT hr = txSend(0);
    if (FAILED(hr)) return hr;
    *view = created;
    return D3D_OK;
}

HRESULT TxSampler(UINT64 *sampler, DWORD u, DWORD v, DWORD w, DWORD mag, DWORD min, DWORD mip)
{
    if (!sampler) return D3DERR_INVALIDCALL;
    *sampler = 0;
    // Textures have one level, so without mipmapping any mip filter will do.
    if (mip == D3DTEXF_NONE) mip = D3DTEXF_POINT;
    // Zero wraps around and is rejected too.
    if (u - 1 >= sizeof TxAddressTags || v - 1 >= sizeof TxAddressTags || w - 1 >= sizeof TxAddressTags ||
        mag - 1 >= sizeof TxFilterTags || min - 1 >= sizeof TxFilterTags || mip - 1 >= sizeof TxFilterTags)
        return D3DERR_INVALIDCALL;
#ifdef D3D9_ENGINE
    const HRESULT flushed = D3d9FlushDraws();
    if (FAILED(flushed)) return flushed;
#endif
    const UINT64 created = D3d9NextHandle();
    txBegin(FALSE);
    TX_EMIT(TxCreateSampler, created, TxAddressTags[u - 1], TxAddressTags[v - 1], TxAddressTags[w - 1],
            TxFilterTags[mag - 1], TxFilterTags[min - 1], TxFilterTags[mip - 1]);
    const HRESULT hr = txSend(0);
    if (FAILED(hr)) return hr;
    *sampler = created;
    return D3D_OK;
}

void TxDestroy(UINT64 texture, UINT64 view, UINT64 srgbView, UINT64 sampler)
{
    if (!texture && !view && !srgbView && !sampler) return;
#ifdef D3D9_ENGINE
    // Queued draws may use these. If they fail, the device is lost and nothing uses them any
    // more, but they still exist.
    (void)D3d9FlushDraws();
#endif
    txBegin(FALSE);
    if (srgbView) TX_EMIT(TxDestroyView, srgbView);
    if (view) TX_EMIT(TxDestroyView, view);
    if (texture) TX_EMIT(TxDestroyTexture, texture);
    if (sampler) TX_EMIT(TxDestroySampler, sampler);
#ifdef D3D9_ENGINE
    if (FAILED(txSend(0))) D3d9Lose();
#else
    (void)txSend(0);
#endif
}

#ifdef D3D9_ENGINE
_Static_assert(sizeof TxHeaderBytes + sizeof TxReadRowsBytes <= TxCommandBytes &&
               sizeof TxHeaderBytes + sizeof TxCopyTextureBytes <= TxCommandBytes,
               "pixel batches fit their command space");

// Start to read or write pixels: flush, then create a staging buffer for as many rows as fit a
// chunk, at most height.
static HRESULT txCreateStaging(UINT rowBytes, UINT height, UINT64 *staging, UINT *chunk)
{
    const HRESULT flushed = D3d9FlushDraws();
    if (FAILED(flushed)) return flushed;
    const UINT most = TxPayloadBytes / rowBytes;
    *chunk = height < most ? height : most;
    *staging = D3d9NextHandle();
    txBegin(FALSE);
    TX_EMIT(TxCreateStaging, *staging, (UINT64)*chunk * rowBytes);
    return txSend(0);
}

HRESULT TxReadPixels(UINT64 texture, UINT x, UINT y, UINT width, UINT height, void *data, UINT pitch)
{
    // A batch without a grant leaves the payload space of the envelope to the answer.
    BYTE *const answer = (BYTE *)txEnvelope + TxGrantStart + TxCommandBytes;
    const UINT rowBytes = width * 4;
    UINT64 staging;
    UINT chunk;
    HRESULT hr = txCreateStaging(rowBytes, height, &staging, &chunk);
    if (FAILED(hr)) return hr;
    for (UINT row = 0; row < height && SUCCEEDED(hr); row += chunk) {
        const UINT rows = height - row < chunk ? height - row : chunk;
        const UINT bytes = rows * rowBytes;
        const UINT64 commandBuffer = D3d9NextHandle();
        txBegin(FALSE);
        TX_EMIT(TxReadRows, staging, rowBytes, texture, x, y + row, width, rows, commandBuffer, bytes);
        const UINT size = txFinish(0);
        hr = D3d9Read(txEnvelope, size, answer, bytes);
        if (SUCCEEDED(hr))
            TexCopyRows(TEX_PTR((BYTE *)data + (size_t)row * pitch), pitch, TEX_PTR(answer), rowBytes, rowBytes, rows);
    }
    return txDestroyStaging(staging, hr);
}

HRESULT TxWritePixels(UINT64 texture, UINT x, UINT y, UINT width, UINT height, const void *data, UINT pitch)
{
    const UINT rowBytes = width * 4;
    UINT64 staging;
    UINT chunk;
    HRESULT hr = txCreateStaging(rowBytes, height, &staging, &chunk);
    if (FAILED(hr)) return hr;
    for (UINT row = 0; row < height && SUCCEEDED(hr); row += chunk) {
        const UINT rows = height - row < chunk ? height - row : chunk;
        const UINT64 commandBuffer = D3d9NextHandle();
        txBegin(TRUE);
        TX_EMIT(TxCopyRows, staging, rowBytes, texture, x, y + row, width, rows, commandBuffer);
        TexCopyRows(TEX_PTR((BYTE *)txEnvelope + txEnd), rowBytes,
                    TEX_PTR((const BYTE *)data + (size_t)row * pitch), pitch, rowBytes, rows);
        hr = txSend(rows * rowBytes);
    }
    return txDestroyStaging(staging, hr);
}

HRESULT TxCopyTarget(UINT64 src, UINT64 dst, UINT width, UINT height)
{
    const HRESULT flushed = D3d9FlushDraws();
    if (FAILED(flushed)) return flushed;
    const UINT64 commandBuffer = D3d9NextHandle();
    txBegin(FALSE);
    TX_EMIT(TxCopyTexture, src, dst, width, height, commandBuffer);
    return txSend(0);
}
#endif

#undef TX_EMIT
#undef TX_COUNT
