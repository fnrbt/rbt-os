// Shader Model 3 pipeline consumer, written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It does not
// read pixels back. Whoever captures the presented frames should see:
//
// Present 1, 320x200 (X8R8G8B8, x and y in pixels):
//   outside x 40..279, y 25..174       0x102030  clear
//   far quad's visible border, sampled at
//     (60,60) 0x330000   (260,60) 0x006600   (60,140) 0x000099   (260,140) 0x336699
//   near quad x 80..239, y 50..149, sampled at
//     (120,75) 0xff0000  (200,75) 0x009900   (120,125) 0x0000cc  (200,125) 0xff99cc
// The far quad is drawn last, so its colors inside the near quad mean that the
// depth test failed.
//
// Present 2, 256x144 after Reset: 0x336699 everywhere.
//
// With PIPELINE_KEY_ADVANCE, each frame stays up until a new press of Space. The
// test fails if none arrives within KeyTimeoutMs.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#ifndef PIPELINE_NATIVE
#include "guest.h" // The entry point and the key handshake
#endif

int PipelineTest(HWND hwnd);

#ifdef PIPELINE_NATIVE
#define PIPELINE_WAIT() ((void)0)
#else
#define PIPELINE_WAIT() Sleep(1)
#endif

enum { QueryAttempts = 5000 };

typedef struct { float x, y, z, w, u, v; } Vertex;

// Opcodes carry their operand count in bits 24-27.
static const DWORD vertexCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x03000005, 0xe00f0000, 0x90e40000, 0xa0e40000, // mul o0, v0, c0
    0x02000001, 0xe00f0001, 0x90e40001,             // mov o1, v1
    0x0000ffff
};
static const DWORD pixelCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800, // texld r0, v0, s0
    0x03000005, 0x800f0800, 0x80e40000, 0xa0e40000, // mul oC0, r0, c0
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

// Vertex c0 scales the quad: near has depth .25, far is larger and has depth .75.
static const float nearScale[4] = {.5f, .5f, .5f, 1.f};
static const float farScale[4] = {.75f, .75f, 1.5f, 1.f};
static const float nearTint[4] = {1.f, .6f, .8f, 1.f};
static const float farTint[4] = {.2f, .4f, .6f, 1.f};

static BOOL same(const float *a, const float *b)
{
    for (int i = 0; i < 4; ++i)
        if (a[i] != b[i]) return FALSE;
    return TRUE;
}

#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)

#if defined(PIPELINE_KEY_ADVANCE) && !defined(PIPELINE_NATIVE)
#define BEFORE_PRESENT() CHECK(drainMessages())
#define AFTER_PRESENT(hwnd) CHECK(awaitSpace(hwnd))
#else
#define BEFORE_PRESENT() ((void)0)
#define AFTER_PRESENT(hwnd) ((void)0)
#endif

int PipelineTest(HWND hwnd)
{
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DTexture9 *texture = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexBuffer9 *vertices = NULL;
    IDirect3DIndexBuffer9 *indices = NULL;
    IDirect3DVertexShader9 *vertexShader = NULL;
    IDirect3DPixelShader9 *pixelShader = NULL;
    IDirect3DQuery9 *query = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = 320, .BackBufferHeight = 200, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE,
        .EnableAutoDepthStencil = TRUE, .AutoDepthStencilFormat = D3DFMT_D16
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);

    // Red, green, blue and white quadrants of 2x2 texels.
    OK(IDirect3DDevice9_CreateTexture(device, 4, 4, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &texture, NULL));
    D3DLOCKED_RECT locked;
    OK(IDirect3DTexture9_LockRect(texture, 0, &locked, NULL, 0));
    CHECK(locked.pBits && locked.Pitch >= 16);
    for (int y = 0; y < 4; ++y) {
        DWORD *row = (DWORD *)((BYTE *)locked.pBits + y * locked.Pitch);
        for (int x = 0; x < 4; ++x)
            row[x] = y < 2 ? (x < 2 ? 0xffff0000 : 0xff00ff00) : (x < 2 ? 0xff0000ff : 0xffffffff);
    }
    OK(IDirect3DTexture9_UnlockRect(texture, 0));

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
    OK(IDirect3DDevice9_CreateQuery(device, D3DQUERYTYPE_EVENT, &query));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, indices));
    OK(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    OK(IDirect3DDevice9_SetPixelShader(device, pixelShader));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZWRITEENABLE, TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZFUNC, D3DCMP_LESSEQUAL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_CCW));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));

    // The two stages have separate constant registers.
    float constant[4] = {0};
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, nearScale, 1));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, nearTint, 1));
    OK(IDirect3DDevice9_GetVertexShaderConstantF(device, 0, constant, 1));
    CHECK(same(constant, nearScale));
    OK(IDirect3DDevice9_GetPixelShaderConstantF(device, 0, constant, 1));
    CHECK(same(constant, nearTint));

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER, 0xff102030, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    OK(IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, 0, 4, 0, 2));
    // Each draw must keep the constants it was issued with.
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, farScale, 1));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, farTint, 1));
    OK(IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, 0, 4, 0, 2));
    OK(IDirect3DDevice9_EndScene(device));

    OK(IDirect3DQuery9_Issue(query, D3DISSUE_END));
    BOOL finished = FALSE;
    HRESULT hr = S_FALSE;
    for (int i = 0; i < QueryAttempts; ++i) {
        hr = IDirect3DQuery9_GetData(query, &finished, sizeof finished, D3DGETDATA_FLUSH);
        if (hr != S_FALSE) break;
        PIPELINE_WAIT();
    }
    CHECK(hr == S_OK);
    CHECK(finished);
    BEFORE_PRESENT();
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    AFTER_PRESENT(hwnd);

    // Reset requires that no default-pool resource remains.
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    OK(IDirect3DDevice9_SetIndices(device, NULL));
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    DROP(IDirect3DQuery9, query);
    DROP(IDirect3DPixelShader9, pixelShader);
    DROP(IDirect3DVertexShader9, vertexShader);
    DROP(IDirect3DIndexBuffer9, indices);
    DROP(IDirect3DVertexBuffer9, vertices);
    DROP(IDirect3DTexture9, texture);
    // Still bound to the device, so its count is not checked.
    IDirect3DVertexDeclaration9_Release(declaration);
    declaration = NULL;

    pp.BackBufferWidth = 256;
    pp.BackBufferHeight = 144;
#ifndef PIPELINE_NATIVE
    // The guest host requires the back buffer to be exactly the client area's size.
    CHECK(SetWindowPos(hwnd, NULL, 0, 0, 256, 144, SWP_NOMOVE | SWP_NOZORDER));
#endif
    OK(IDirect3DDevice9_Reset(device, &pp));
    D3DVIEWPORT9 viewport;
    OK(IDirect3DDevice9_GetViewport(device, &viewport));
    CHECK(viewport.X == 0 && viewport.Y == 0 && viewport.Width == 256 && viewport.Height == 144);
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER, 0xff336699, 1.f, 0));
    BEFORE_PRESENT();
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    AFTER_PRESENT(hwnd);

    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    if (query) IDirect3DQuery9_Release(query);
    if (pixelShader) IDirect3DPixelShader9_Release(pixelShader);
    if (vertexShader) IDirect3DVertexShader9_Release(vertexShader);
    if (declaration) IDirect3DVertexDeclaration9_Release(declaration);
    if (indices) IDirect3DIndexBuffer9_Release(indices);
    if (vertices) IDirect3DVertexBuffer9_Release(vertices);
    if (texture) IDirect3DTexture9_Release(texture);
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}
