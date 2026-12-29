// Managed texture LOD selection with mip filtering off, and default raw texture reads,
// written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It does not
// read pixels back; levels.json lists the expected contents of its one Present.
//
// Five 80x64 regions, left to right, on a 0x102030 clear:
//   top     one texture at MAXMIPLEVEL 1, LOD 0 (level 0); then at MAXMIPLEVEL 0,
//           LOD 1 (level 1); LOD 2 (level 2)
//   bottom  LOD 0 again (level 0); an 80bcff texel; nothing (clear control)
// With D3DTEXF_NONE, MAXMIPLEVEL is stored but does not affect sampling; SetLOD does.
//
// All reads and writes use the default state, with no gamma conversion. The midtone
// channels must arrive unchanged: a conversion in either direction would move them.
//
// sRGB read and point mip filtering are checked only for agreement between the
// advertised capability and the sampler state. Neither is enabled for a draw, and no
// decode is claimed; mip.c covers rendering with point mip filtering.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

typedef struct { float x, y, z, w, u, v; } Vertex;

static const DWORD vertexCode[] = {
    0xfffe0300,                                                 // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,                         // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,                         // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,                         // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,                         // dcl_texcoord o1
    0x04000004, 0xe00f0000, 0x90e40000, 0xa0e40000, 0xa0e40001, // mad o0, v0, c0, c1
    0x02000001, 0xe00f0001, 0x90e40001,                         // mov o1, v1
    0x0000ffff
};
static const DWORD pixelCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800, // texld r0, v0, s0
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff
};

static const D3DVERTEXELEMENT9 elements[] = {
    {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
    {0, 16, D3DDECLTYPE_FLOAT2, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
    D3DDECL_END()
};

static const Vertex corners[4] = {
    {-1.f, 1.f, .5f, 1.f, 0.f, 0.f}, {1.f, 1.f, .5f, 1.f, 1.f, 0.f},
    {-1.f, -1.f, .5f, 1.f, 0.f, 1.f}, {1.f, -1.f, .5f, 1.f, 1.f, 1.f}
};
// Clockwise on screen, which D3DCULL_CCW keeps.
static const WORD quad[6] = {0, 1, 2, 2, 1, 3};

static const D3DCOLOR levelColors[3] = {0xff6090c8, 0xffb04878, 0xff40a068};
static const D3DCOLOR encodedColor = 0xff80bcff;

// A managed texture whose level i is filled with colors[i].
static HRESULT makeTexture(IDirect3DDevice9 *device, UINT size, UINT levels, const D3DCOLOR *colors,
                           IDirect3DTexture9 **texture)
{
    HRESULT hr = IDirect3DDevice9_CreateTexture(device, size, size, levels, 0, D3DFMT_A8R8G8B8,
                                                D3DPOOL_MANAGED, texture, NULL);
    if (FAILED(hr)) return hr;
    if (IDirect3DTexture9_GetLevelCount(*texture) != levels) return E_FAIL;
    for (UINT level = 0; level < levels; ++level) {
        const int side = (int)(size >> level);
        D3DLOCKED_RECT locked = {0};
        hr = IDirect3DTexture9_LockRect(*texture, level, &locked, NULL, 0);
        if (FAILED(hr)) return hr;
        if (!locked.pBits || locked.Pitch < side * 4) return E_FAIL;
        for (int y = 0; y < side; ++y) {
            DWORD *row = (DWORD *)((BYTE *)locked.pBits + y * locked.Pitch);
            for (int x = 0; x < side; ++x) row[x] = colors[level];
        }
        hr = IDirect3DTexture9_UnlockRect(*texture, level);
        if (FAILED(hr)) return hr;
    }
    return D3D_OK;
}

// Cover the 80x64 pixels whose first is (left, top). Pixel centers are at integer
// coordinates, so edges a quarter pixel up and left of integers miss all of them.
static HRESULT drawRegion(IDirect3DDevice9 *device, IDirect3DTexture9 *texture, int left, int top)
{
    const float offset[4] = {((float)left + 39.75f) / 160.f - 1.f, 1.f - ((float)top + 31.75f) / 100.f, 0.f, 0.f};
    HRESULT hr = IDirect3DDevice9_SetVertexShaderConstantF(device, 1, offset, 1);
    if (SUCCEEDED(hr)) hr = IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture);
    if (SUCCEEDED(hr)) hr = IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, 0, 4, 0, 2);
    return hr;
}

static BOOL samplerStateIs(IDirect3DDevice9 *device, D3DSAMPLERSTATETYPE type, DWORD expected)
{
    DWORD value = 0xdeadbeef;
    return SUCCEEDED(IDirect3DDevice9_GetSamplerState(device, 0, type, &value)) && value == expected;
}

static BOOL setMaxMipLevel(IDirect3DDevice9 *device, DWORD level)
{
    return SUCCEEDED(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAXMIPLEVEL, level))
        && samplerStateIs(device, D3DSAMP_MAXMIPLEVEL, level);
}

// SetLOD returns the previous LOD, not an HRESULT.
static BOOL changeLod(IDirect3DTexture9 *texture, DWORD previous, DWORD lod)
{
    return IDirect3DTexture9_SetLOD(texture, lod) == previous && IDirect3DTexture9_GetLOD(texture) == lod;
}

// Setting an optional state must succeed iff advertised, and otherwise change nothing.
// Leaves the default in place.
static BOOL optionalStateConsistent(IDirect3DDevice9 *device, D3DSAMPLERSTATETYPE type, DWORD initial,
                                    DWORD enabled, BOOL advertised)
{
    if (!samplerStateIs(device, type, initial)) return FALSE;
    const HRESULT hr = IDirect3DDevice9_SetSamplerState(device, 0, type, enabled);
    if (!advertised) return hr == D3DERR_NOTAVAILABLE && samplerStateIs(device, type, initial);
    return hr == D3D_OK && samplerStateIs(device, type, enabled)
        && SUCCEEDED(IDirect3DDevice9_SetSamplerState(device, 0, type, initial))
        && samplerStateIs(device, type, initial);
}

#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))

int PipelineTest(HWND hwnd)
{
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DTexture9 *chain = NULL, *encoded = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexBuffer9 *vertices = NULL;
    IDirect3DIndexBuffer9 *indices = NULL;
    IDirect3DVertexShader9 *vertexShader = NULL;
    IDirect3DPixelShader9 *pixelShader = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = 320, .BackBufferHeight = 200, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);

    DWORD state = 0xdeadbeef;
    OK(IDirect3DDevice9_GetRenderState(device, D3DRS_SRGBWRITEENABLE, &state));
    CHECK(state == FALSE);

    const HRESULT srgbRead = IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                                          D3DUSAGE_QUERY_SRGBREAD, D3DRTYPE_TEXTURE,
                                                          D3DFMT_A8R8G8B8);
    CHECK(srgbRead == D3D_OK || srgbRead == D3DERR_NOTAVAILABLE);
    CHECK(optionalStateConsistent(device, D3DSAMP_SRGBTEXTURE, FALSE, TRUE, srgbRead == D3D_OK));

    D3DCAPS9 caps = {0};
    OK(IDirect3DDevice9_GetDeviceCaps(device, &caps));
    CHECK(optionalStateConsistent(device, D3DSAMP_MIPFILTER, D3DTEXF_NONE, D3DTEXF_POINT,
                                  (caps.TextureFilterCaps & D3DPTFILTERCAPS_MIPFPOINT) != 0));

    // At 256 texels across, level 0 is minified enough that mip filtering would leave it.
    OK(makeTexture(device, 256, 3, levelColors, &chain));
    OK(makeTexture(device, 4, 1, &encodedColor, &encoded));

    void *data = NULL;
    OK(IDirect3DDevice9_CreateVertexBuffer(device, sizeof corners, D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY, 0,
                                           D3DPOOL_DEFAULT, &vertices, NULL));
    OK(IDirect3DVertexBuffer9_Lock(vertices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    for (int i = 0; i < 4; ++i) ((Vertex *)data)[i] = corners[i];
    OK(IDirect3DVertexBuffer9_Unlock(vertices));

    data = NULL;
    OK(IDirect3DDevice9_CreateIndexBuffer(device, sizeof quad, D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY,
                                          D3DFMT_INDEX16, D3DPOOL_DEFAULT, &indices, NULL));
    OK(IDirect3DIndexBuffer9_Lock(indices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    for (int i = 0; i < 6; ++i) ((WORD *)data)[i] = quad[i];
    OK(IDirect3DIndexBuffer9_Unlock(indices));

    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixelShader));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, indices));
    OK(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    OK(IDirect3DDevice9_SetPixelShader(device, pixelShader));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_CCW));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));

    // 80x64 of 320x200.
    static const float scale[4] = {.25f, .32f, 1.f, 1.f};
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, scale, 1));

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff102030, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    // Each draw must keep the sampler state and LOD it was issued with.
    CHECK(IDirect3DTexture9_GetLOD(chain) == 0);
    CHECK(setMaxMipLevel(device, 1));
    OK(drawRegion(device, chain, 20, 20));
    CHECK(setMaxMipLevel(device, 0));
    CHECK(changeLod(chain, 0, 1));
    OK(drawRegion(device, chain, 120, 20));
    CHECK(changeLod(chain, 1, 2));
    OK(drawRegion(device, chain, 220, 20));
    CHECK(changeLod(chain, 2, 0));
    OK(drawRegion(device, chain, 20, 116));
    OK(drawRegion(device, encoded, 120, 116));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

done:
    if (pixelShader) IDirect3DPixelShader9_Release(pixelShader);
    if (vertexShader) IDirect3DVertexShader9_Release(vertexShader);
    if (declaration) IDirect3DVertexDeclaration9_Release(declaration);
    if (indices) IDirect3DIndexBuffer9_Release(indices);
    if (vertices) IDirect3DVertexBuffer9_Release(vertices);
    if (encoded) IDirect3DTexture9_Release(encoded);
    if (chain) IDirect3DTexture9_Release(chain);
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}
