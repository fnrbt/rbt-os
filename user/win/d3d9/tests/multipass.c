// Render to texture, sample it with blending, then Reset: a Shader Model 3 consumer
// written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It does not read
// pixels back; multipass.json lists the exact contents, alpha included, of its two
// 320x200 A8R8G8B8 presents. Build it with scripts/d3d_diff/capture.sh.
//
// The managed DXT1 texture has two levels. Each quadrant of a level has one color, which
// RGB565 expands to exactly (top left, top right, bottom left, bottom right):
//   level 0  ff2800 00ff5a 5a69ff ffd700
//   level 1  00aaff ff55a5 a5ff00 8c285a
//
// MIPFILTER is NONE throughout, which makes D3DSAMP_MAXMIPLEVEL irrelevant: the draws marked
// (*) set it to 1 and must still sample level 0. The texture's own SetLOD does apply.
//
// Present 1
//   Pass 1, a 128x128 texture cleared to 00ff00ff (alpha 0), with its own D24S8:
//     front  x 32..95,  y 32..94,  z .25,  level 0, alpha .6
//     behind x 16..111, y 16..110, z .75,  level 0 (*), blue / 3: partly hidden by front
//     hole   x 48..79,  y 48..78,  z .125, level 0 (*), alpha 0: covers part of front
//   Pass 2, the back buffer cleared to 80001400:
//     cover x 128..191, y 84..146, z .25, level 0 (*), alpha .6 but not blended
//     pass 1's texture at (40,36), z .5, blended, scissored to x 64..143, y 60..139:
//       hidden behind cover; the hole shows the clear color
//     plain x 224..287, y 24..86, level 0, without scissor
// Present 2, after Reset, cleared to ff302010, with default render and sampler states:
//     x 192..287, y 52..146, level 0
//     x 32..159,  y 36..162, level 0 (*), alpha .6 but not blended
//     x 256..287, y 160..190, level 1, by SetLOD(1) with MAXMIPLEVEL back at 0
//
// Blending is exact however it is rounded: in each color channel, source and destination
// are multiples of 5, and no source is below its destination. Alpha is blended like color:
// .6 * 153 + .4 * 128 = 143.
//
// Nothing here can show the stencil values: they are only cleared, as part of D24S8.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

enum { Width = 320, Height = 200, TargetSide = 128, TextureSide = 16, TextureLevels = 2 };

typedef struct { float x, y, z, w, u, v; } Vertex;

static const DWORD vertexCode[] = {
    0xfffe0300,                                                 // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,                         // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,                         // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,                         // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,                         // dcl_texcoord o1
    0x04000004, 0xe00f0000, 0x90e40000, 0xa0e40000, 0xa0e40001, // mad o0, v0, c0, c1
    0x03000005, 0xe00f0001, 0x90e40001, 0xa0e40002,             // mul o1, v1, c2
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
    {-1.f, 1.f, 0.f, 1.f, 0.f, 0.f}, {1.f, 1.f, 0.f, 1.f, 1.f, 0.f},
    {-1.f, -1.f, 0.f, 1.f, 0.f, 1.f}, {1.f, -1.f, 0.f, 1.f, 1.f, 1.f}
};
// Clockwise on screen, which D3DCULL_CCW keeps.
static const WORD quadIndices[6] = {0, 1, 2, 2, 1, 3};

// RGB565, by level and quadrant.
static const WORD blockColors[TextureLevels][4] = {
    {0xf940, 0x07eb, 0x5b5f, 0xfea0},
    {0x055f, 0xfab4, 0xa7e0, 0x894b}
};

static const float opaque[4] = {1.f, 1.f, 1.f, 1.f};
static const float translucent[4] = {1.f, 1.f, 1.f, .6f};
static const float invisible[4] = {1.f, 1.f, 1.f, 0.f};
static const float dimBlue[4] = {1.f, 1.f, 1.f / 3.f, 1.f};

// Changed before Reset, which must restore the documented defaults. That of ZENABLE is
// TRUE because there is an automatic depth buffer.
static const struct { D3DRENDERSTATETYPE key; DWORD changed, initial; } renderStates[] = {
    {D3DRS_ZENABLE, D3DZB_FALSE, D3DZB_TRUE},
    {D3DRS_ZWRITEENABLE, FALSE, TRUE},
    {D3DRS_ZFUNC, D3DCMP_NEVER, D3DCMP_LESSEQUAL},
    {D3DRS_CULLMODE, D3DCULL_CW, D3DCULL_CCW},
    {D3DRS_ALPHABLENDENABLE, TRUE, FALSE},
    {D3DRS_SRCBLEND, D3DBLEND_SRCALPHA, D3DBLEND_ONE},
    {D3DRS_DESTBLEND, D3DBLEND_INVSRCALPHA, D3DBLEND_ZERO},
    {D3DRS_SCISSORTESTENABLE, TRUE, FALSE}
};
static const struct { D3DSAMPLERSTATETYPE key; DWORD changed, initial; } samplerStates[] = {
    {D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP, D3DTADDRESS_WRAP},
    {D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP, D3DTADDRESS_WRAP},
    {D3DSAMP_MAGFILTER, D3DTEXF_LINEAR, D3DTEXF_POINT},
    {D3DSAMP_MINFILTER, D3DTEXF_LINEAR, D3DTEXF_POINT},
    {D3DSAMP_MAXMIPLEVEL, 1, 0}
};

#define COUNT(array) (sizeof(array) / sizeof *(array))
#define TRY(call) do { const HRESULT status = (call); if (FAILED(status)) return status; } while (0)
#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)
#define FREE(type, object) do { if (object) type##_Release(object); } while (0)

// Reset and CreateDevice may write to their parameters, so every call gets new ones.
static D3DPRESENT_PARAMETERS parameters(HWND hwnd)
{
    return (D3DPRESENT_PARAMETERS){
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_A8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE,
        .EnableAutoDepthStencil = TRUE, .AutoDepthStencilFormat = D3DFMT_D24S8
    };
}

// Fill both levels with 4x4 blocks that select only their first endpoint.
static HRESULT fillTexture(IDirect3DTexture9 *texture)
{
    for (UINT level = 0; level < TextureLevels; ++level) {
        const int blocks = (TextureSide >> level) / 4;
        D3DLOCKED_RECT locked = {0};
        TRY(IDirect3DTexture9_LockRect(texture, level, &locked, NULL, 0));
        const BOOL valid = locked.pBits && locked.Pitch >= blocks * 8;
        for (int y = 0; valid && y < blocks; ++y) {
            WORD *row = (WORD *)((BYTE *)locked.pBits + y * locked.Pitch);
            for (int x = 0; x < blocks; ++x) {
                const int quadrant = (y >= blocks / 2) * 2 + (x >= blocks / 2);
                row[x * 4] = blockColors[level][quadrant]; // Above the other endpoint: opaque mode
                row[x * 4 + 1] = row[x * 4 + 2] = row[x * 4 + 3] = 0;
            }
        }
        TRY(IDirect3DTexture9_UnlockRect(texture, level));
        if (!valid) return E_FAIL;
    }
    return D3D_OK;
}

static HRESULT createGeometry(IDirect3DDevice9 *device, IDirect3DVertexBuffer9 **vertices,
                              IDirect3DIndexBuffer9 **indices)
{
    void *data = NULL;
    TRY(IDirect3DDevice9_CreateVertexBuffer(device, sizeof corners, D3DUSAGE_WRITEONLY, 0, D3DPOOL_DEFAULT,
                                            vertices, NULL));
    TRY(IDirect3DVertexBuffer9_Lock(*vertices, 0, 0, &data, 0));
    if (!data) return E_POINTER;
    for (UINT i = 0; i < COUNT(corners); ++i) ((Vertex *)data)[i] = corners[i];
    TRY(IDirect3DVertexBuffer9_Unlock(*vertices));

    data = NULL;
    TRY(IDirect3DDevice9_CreateIndexBuffer(device, sizeof quadIndices, D3DUSAGE_WRITEONLY, D3DFMT_INDEX16,
                                           D3DPOOL_DEFAULT, indices, NULL));
    TRY(IDirect3DIndexBuffer9_Lock(*indices, 0, 0, &data, 0));
    if (!data) return E_POINTER;
    for (UINT i = 0; i < COUNT(quadIndices); ++i) ((WORD *)data)[i] = quadIndices[i];
    return IDirect3DIndexBuffer9_Unlock(*indices);
}

static HRESULT bindPipeline(IDirect3DDevice9 *device, IDirect3DVertexDeclaration9 *declaration,
                            IDirect3DVertexBuffer9 *vertices, IDirect3DIndexBuffer9 *indices,
                            IDirect3DVertexShader9 *vertexShader, IDirect3DPixelShader9 *pixelShader)
{
    TRY(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    TRY(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    TRY(IDirect3DDevice9_SetIndices(device, indices));
    TRY(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    return IDirect3DDevice9_SetPixelShader(device, pixelShader);
}

// Unbind what the application created, so that its releases are the last ones.
static HRESULT unbindPipeline(IDirect3DDevice9 *device)
{
    TRY(IDirect3DDevice9_SetTexture(device, 0, NULL));
    TRY(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    TRY(IDirect3DDevice9_SetIndices(device, NULL));
    TRY(IDirect3DDevice9_SetVertexShader(device, NULL));
    return IDirect3DDevice9_SetPixelShader(device, NULL);
}

static BOOL viewportIs(IDirect3DDevice9 *device, DWORD width, DWORD height)
{
    D3DVIEWPORT9 view = {0};
    return SUCCEEDED(IDirect3DDevice9_GetViewport(device, &view)) && view.X == 0 && view.Y == 0 &&
           view.Width == width && view.Height == height && view.MinZ == 0.f && view.MaxZ == 1.f;
}

static BOOL scissorIs(IDirect3DDevice9 *device, LONG width, LONG height)
{
    RECT rect = {-1, -1, -1, -1};
    return SUCCEEDED(IDirect3DDevice9_GetScissorRect(device, &rect)) && rect.left == 0 && rect.top == 0 &&
           rect.right == width && rect.bottom == height;
}

typedef struct { int left, top, side; float depth; } Quad;

// Draw all but the last row of a square of `side` (even) pixels, over which the texture is
// stretched. Direct3D 9 pixel centers are at integers, so the edges are at n - .5, as far
// from centers as possible. The dropped row makes the height odd, so that no center lies on
// the diagonal that the triangles share.
static HRESULT draw(IDirect3DDevice9 *device, const D3DVIEWPORT9 *view, const Quad *quad, const float *tint)
{
    const float width = (float)view->Width, height = (float)view->Height;
    const float columns = (float)quad->side, rows = columns - 1.f;
    const float left = (float)quad->left - .5f, top = (float)quad->top - .5f;
    const float constants[3][4] = {
        {columns / width, rows / height, 0.f, 1.f},
        {(2.f * left + columns) / width - 1.f, 1.f - (2.f * top + rows) / height, quad->depth, 0.f},
        {1.f, rows / columns, 1.f, 1.f}
    };
    TRY(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, constants[0], 3));
    TRY(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, tint, 1));
    return IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, 0, 4, 0, 2);
}

int PipelineTest(HWND hwnd)
{
    static const D3DVIEWPORT9 targetView = {0, 0, TargetSide, TargetSide, 0.f, 1.f};
    static const D3DVIEWPORT9 backView = {0, 0, Width, Height, 0.f, 1.f};
    static const DWORD clearAll = D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER | D3DCLEAR_STENCIL;
    int result = 0;
    DWORD value = 0;
    D3DPRESENT_PARAMETERS pp;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DTexture9 *texture = NULL, *target = NULL;
    IDirect3DSurface9 *targetColor = NULL, *targetDepth = NULL, *backColor = NULL, *backDepth = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexBuffer9 *vertices = NULL;
    IDirect3DIndexBuffer9 *indices = NULL;
    IDirect3DVertexShader9 *vertexShader = NULL;
    IDirect3DPixelShader9 *pixelShader = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    OK(IDirect3D9_CheckDeviceType(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, D3DFMT_A8R8G8B8, TRUE));
    OK(IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, D3DUSAGE_DEPTHSTENCIL,
                                    D3DRTYPE_SURFACE, D3DFMT_D24S8));
    OK(IDirect3D9_CheckDepthStencilMatch(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, D3DFMT_A8R8G8B8,
                                         D3DFMT_D24S8));
    OK(IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, D3DUSAGE_RENDERTARGET,
                                    D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8));
    OK(IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, 0, D3DRTYPE_TEXTURE,
                                    D3DFMT_DXT1));
    pp = parameters(hwnd);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_HARDWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);

    // Managed or poolless objects: these outlive Reset.
    OK(IDirect3DDevice9_CreateTexture(device, TextureSide, TextureSide, TextureLevels, 0, D3DFMT_DXT1,
                                      D3DPOOL_MANAGED, &texture, NULL));
    CHECK(IDirect3DTexture9_GetLevelCount(texture) == TextureLevels);
    OK(fillTexture(texture));
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixelShader));

    // Default pool: all of these must go before Reset.
    OK(createGeometry(device, &vertices, &indices));
    OK(IDirect3DDevice9_CreateTexture(device, TargetSide, TargetSide, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8,
                                      D3DPOOL_DEFAULT, &target, NULL));
    OK(IDirect3DTexture9_GetSurfaceLevel(target, 0, &targetColor));
    OK(IDirect3DDevice9_CreateDepthStencilSurface(device, TargetSide, TargetSide, D3DFMT_D24S8, D3DMULTISAMPLE_NONE,
                                                  0, FALSE, &targetDepth, NULL));
    OK(IDirect3DDevice9_GetRenderTarget(device, 0, &backColor));
    OK(IDirect3DDevice9_GetDepthStencilSurface(device, &backDepth));

    OK(bindPipeline(device, declaration, vertices, indices, vertexShader, pixelShader));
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
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, FALSE));
    OK(IDirect3DDevice9_BeginScene(device));

    // Pass 1. Setting a target also sets the viewport and scissor rectangle to all of it.
    // The Windows headers define near and far as macros.
    static const Quad front = {32, 32, 64, .25f}, behind = {16, 16, 96, .75f}, hole = {48, 48, 32, .125f};
    OK(IDirect3DDevice9_SetRenderTarget(device, 0, targetColor));
    OK(IDirect3DDevice9_SetDepthStencilSurface(device, targetDepth));
    CHECK(viewportIs(device, TargetSide, TargetSide));
    CHECK(scissorIs(device, TargetSide, TargetSide));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, clearAll, 0x00ff00ff, 1.f, 0x5a));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAXMIPLEVEL, 0));
    OK(draw(device, &targetView, &front, translucent));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAXMIPLEVEL, 1));
    OK(draw(device, &targetView, &behind, dimBlue));
    OK(draw(device, &targetView, &hole, invisible));

    // Pass 2. The target must be replaced before its texture is bound.
    static const Quad cover = {128, 84, 64, .25f}, whole = {40, 36, TargetSide, .5f}, plain = {224, 24, 64, .5f};
    static const RECT scissor = {64, 60, 144, 140};
    OK(IDirect3DDevice9_SetRenderTarget(device, 0, backColor));
    OK(IDirect3DDevice9_SetDepthStencilSurface(device, backDepth));
    CHECK(viewportIs(device, Width, Height));
    CHECK(scissorIs(device, Width, Height));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, clearAll, 0x80001400, 1.f, 0xa5));
    OK(draw(device, &backView, &cover, translucent));

    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)target));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAXMIPLEVEL, 0));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SRCBLEND, D3DBLEND_SRCALPHA));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_DESTBLEND, D3DBLEND_INVSRCALPHA));
    OK(IDirect3DDevice9_SetScissorRect(device, &scissor));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, TRUE));
    OK(draw(device, &backView, &whole, opaque)); // The texture's own alpha decides.

    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, FALSE));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(draw(device, &backView, &plain, opaque));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    // Leave state behind that would spoil present 2, and that Reset must replace.
    static const RECT speck = {0, 0, 8, 8};
    static const D3DVIEWPORT9 corner = {16, 8, 32, 24, .25f, .75f};
    OK(IDirect3DDevice9_SetScissorRect(device, &speck));
    OK(IDirect3DDevice9_SetViewport(device, &corner));
    for (UINT i = 0; i < COUNT(renderStates); ++i) {
        OK(IDirect3DDevice9_SetRenderState(device, renderStates[i].key, renderStates[i].changed));
        value = ~renderStates[i].changed;
        OK(IDirect3DDevice9_GetRenderState(device, renderStates[i].key, &value));
        CHECK(value == renderStates[i].changed);
    }
    for (UINT i = 0; i < COUNT(samplerStates); ++i) {
        OK(IDirect3DDevice9_SetSamplerState(device, 0, samplerStates[i].key, samplerStates[i].changed));
        value = ~samplerStates[i].changed;
        OK(IDirect3DDevice9_GetSamplerState(device, 0, samplerStates[i].key, &value));
        CHECK(value == samplerStates[i].changed);
    }

    // Reset requires that no default-pool resource remains, implicit surfaces included.
    OK(unbindPipeline(device));
    IDirect3DSurface9_Release(backDepth); // The device still holds these two.
    backDepth = NULL;
    IDirect3DSurface9_Release(backColor);
    backColor = NULL;
    IDirect3DSurface9_Release(targetColor); // Shares its count with the texture.
    targetColor = NULL;
    DROP(IDirect3DTexture9, target);
    DROP(IDirect3DSurface9, targetDepth);
    DROP(IDirect3DIndexBuffer9, indices);
    DROP(IDirect3DVertexBuffer9, vertices);

    pp = parameters(hwnd);
    OK(IDirect3DDevice9_Reset(device, &pp));
    OK(IDirect3DDevice9_TestCooperativeLevel(device));
    CHECK(viewportIs(device, Width, Height));
    CHECK(scissorIs(device, Width, Height));
    for (UINT i = 0; i < COUNT(renderStates); ++i) {
        value = ~renderStates[i].initial;
        OK(IDirect3DDevice9_GetRenderState(device, renderStates[i].key, &value));
        CHECK(value == renderStates[i].initial);
    }
    for (UINT i = 0; i < COUNT(samplerStates); ++i) {
        value = ~samplerStates[i].initial;
        OK(IDirect3DDevice9_GetSamplerState(device, 0, samplerStates[i].key, &value));
        CHECK(value == samplerStates[i].initial);
    }

    // Set no render state, and no sampler state before the first draw: the picture depends
    // on the defaults. The texture has not been written since before present 1.
    static const Quad first = {192, 52, 96, .5f}, second = {32, 36, 128, .5f}, third = {256, 160, 32, .5f};
    OK(createGeometry(device, &vertices, &indices));
    OK(bindPipeline(device, declaration, vertices, indices, vertexShader, pixelShader));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, clearAll, 0xff302010, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    OK(draw(device, &backView, &first, opaque));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAXMIPLEVEL, 1));
    OK(draw(device, &backView, &second, translucent));

    // Only the managed texture's LOD, which was 0 until now, can select level 1 here.
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAXMIPLEVEL, 0));
    CHECK(IDirect3DTexture9_SetLOD(texture, 1) == 0);
    CHECK(IDirect3DTexture9_GetLOD(texture) == 1);
    OK(draw(device, &backView, &third, opaque));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    OK(unbindPipeline(device));
    DROP(IDirect3DIndexBuffer9, indices);
    DROP(IDirect3DVertexBuffer9, vertices);
    DROP(IDirect3DPixelShader9, pixelShader);
    DROP(IDirect3DVertexShader9, vertexShader);
    DROP(IDirect3DTexture9, texture);
    // Still bound to the device, so its count is not checked.
    IDirect3DVertexDeclaration9_Release(declaration);
    declaration = NULL;
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    FREE(IDirect3DSurface9, backDepth);
    FREE(IDirect3DSurface9, backColor);
    FREE(IDirect3DSurface9, targetDepth);
    FREE(IDirect3DSurface9, targetColor);
    FREE(IDirect3DTexture9, target);
    FREE(IDirect3DTexture9, texture);
    FREE(IDirect3DPixelShader9, pixelShader);
    FREE(IDirect3DVertexShader9, vertexShader);
    FREE(IDirect3DVertexDeclaration9, declaration);
    FREE(IDirect3DIndexBuffer9, indices);
    FREE(IDirect3DVertexBuffer9, vertices);
    FREE(IDirect3DDevice9, device);
    FREE(IDirect3D9, d3d);
    return result;
}
