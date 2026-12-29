// Untextured fixed-function consumer, written against the SDK's Direct3D 9 headers: vertices
// that the device transforms, between pretransformed ones, all with the alpha test on.
//
// PipelineTest returns 0, or the line of the first check that failed. It presents once,
// 320x200 X8R8G8B8, and does not read pixels back; fixed-transform.json describes the frame.
//
// Direct3D 9 puts pixel centers at integers. Every edge is a quarter past one, so a quad from
// l + .25 to r + .25 covers exactly the pixels l + 1 .. r. With centers at halves it would
// cover l .. r - 1 instead. The viewport is 256x128 at (32, 36), and all matrix elements and
// coordinates are dyadic, so no edge depends on rounding. Its center is (160, 100).
//
//   draw                     edges x            edges y            pixels
//   Rhw, first               36.25 ..  56.25    40.25 ..  64.25    20 * 24 =  480
//   turned, view, ortho      64.25 ..  96.25    52.25 .. 100.25    32 * 48 = 1536
//   moved, view, ortho      128.25 .. 192.25    52.25 ..  76.25    64 * 24 = 1536
//   turned, tilted, deep    224.25 .. 256.25   110.25 .. 150.25    32 * 40 = 1280
//   Rhw, last                64.25 .. 112.25   120.25 .. 136.25    48 * 16 =  768
//
// The total is 5600. Each quad is drawn again in magenta, with an alpha that the test rejects,
// so magenta anywhere means that the test did not apply. Draws write only RGB: alpha stays
// 255 from the clear.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

typedef struct { float x, y, z, rhw; D3DCOLOR color; } ScreenVertex;
typedef struct { float x, y, z; D3DCOLOR color; } ModelVertex;

enum {
    Width = 320, Height = 200,
    ScreenFvf = D3DFVF_XYZRHW | D3DFVF_DIFFUSE, ModelFvf = D3DFVF_XYZ | D3DFVF_DIFFUSE,
    RgbOnly = D3DCOLORWRITEENABLE_RED | D3DCOLORWRITEENABLE_GREEN | D3DCOLORWRITEENABLE_BLUE
};
static const D3DCOLOR rejected = 0x40ff00ff; // The others have alpha 0xc0; the reference is 0x80.

// Vectors are rows: position * world * view * projection. No two factors of a draw commute.
// The model is x 1 .. 5, y 1 .. 3, z .5.

// (2 - y, x - 3): x -1 .. 1, y -2 .. 2
static const D3DMATRIX turned = {{{
    0.f, 1.f, 0.f, 0.f,
    -1.f, 0.f, 0.f, 0.f,
    0.f, 0.f, 1.f, 0.f,
    2.f, -3.f, 0.f, 1.f
}}};
// (x + 2, y - 1): x 3 .. 7, y 0 .. 2
static const D3DMATRIX moved = {{{
    1.f, 0.f, 0.f, 0.f,
    0.f, 1.f, 0.f, 0.f,
    0.f, 0.f, 1.f, 0.f,
    2.f, -1.f, 0.f, 1.f
}}};
// (16 x - 79.75, 12 y + 23.75). View space is in pixels from the center, with y up.
static const D3DMATRIX view = {{{
    16.f, 0.f, 0.f, 0.f,
    0.f, 12.f, 0.f, 0.f,
    0.f, 0.f, 1.f, 0.f,
    -79.75f, 23.75f, 0.f, 1.f
}}};
// (8 y + 80.25, -20 x - 30.25, z + 3.5)
static const D3DMATRIX tilted = {{{
    0.f, -20.f, 0.f, 0.f,
    8.f, 0.f, 0.f, 0.f,
    0.f, 0.f, 1.f, 0.f,
    80.25f, -30.25f, 3.5f, 1.f
}}};
static const D3DMATRIX ortho = {{{
    1.f / 128.f, 0.f, 0.f, 0.f,
    0.f, 1.f / 64.f, 0.f, 0.f,
    0.f, 0.f, 1.f, 0.f,
    0.f, 0.f, 0.f, 1.f
}}};
// Perspective from z 3 to 6. At z 4, w is 4, depth .5, and the scale that of ortho.
static const D3DMATRIX deep = {{{
    1.f / 32.f, 0.f, 0.f, 0.f,
    0.f, 1.f / 16.f, 0.f, 0.f,
    0.f, 0.f, 2.f, 1.f,
    0.f, 0.f, -6.f, 0.f
}}};

static BOOL setState(IDirect3DDevice9 *device, D3DRENDERSTATETYPE state, DWORD value)
{
    DWORD got = ~value;
    return SUCCEEDED(IDirect3DDevice9_SetRenderState(device, state, value)) &&
           SUCCEEDED(IDirect3DDevice9_GetRenderState(device, state, &got)) && got == value;
}

// Quads are strips that run clockwise on screen, which D3DCULL_CCW keeps.
static HRESULT drawScreen(IDirect3DDevice9 *device, float left, float top, float right, float bottom, D3DCOLOR color)
{
    ScreenVertex quad[4];
    for (int i = 0; i < 4; ++i)
        quad[i] = (ScreenVertex){i & 1 ? right : left, i & 2 ? bottom : top, .5f, 1.f, color};
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, quad, sizeof quad[0]);
}

static HRESULT drawModel(IDirect3DDevice9 *device, D3DCOLOR color)
{
    ModelVertex quad[4];
    for (int i = 0; i < 4; ++i)
        quad[i] = (ModelVertex){i & 1 ? 5.f : 1.f, i & 2 ? 1.f : 3.f, .5f, color};
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, quad, sizeof quad[0]);
}

#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)
#define STAGE(state, value) OK(IDirect3DDevice9_SetTextureStageState(device, 0, state, value))
#define TRANSFORM(state, matrix) OK(IDirect3DDevice9_SetTransform(device, state, &(matrix)))

int PipelineTest(HWND hwnd)
{
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);

    CHECK(setState(device, D3DRS_LIGHTING, FALSE));
    CHECK(setState(device, D3DRS_CULLMODE, D3DCULL_CCW));
    CHECK(setState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    CHECK(setState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    CHECK(setState(device, D3DRS_COLORWRITEENABLE, RgbOnly)); // Does not affect Clear.
    CHECK(setState(device, D3DRS_ALPHATESTENABLE, TRUE));
    CHECK(setState(device, D3DRS_ALPHAFUNC, D3DCMP_GREATER));
    CHECK(setState(device, D3DRS_ALPHAREF, 0x80));
    STAGE(D3DTSS_COLOROP, D3DTOP_SELECTARG1);
    STAGE(D3DTSS_COLORARG1, D3DTA_DIFFUSE);
    STAGE(D3DTSS_ALPHAOP, D3DTOP_SELECTARG1);
    STAGE(D3DTSS_ALPHAARG1, D3DTA_DIFFUSE);

    // Clear all of the target, before the viewport limits it.
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff102030, 1.f, 0));
    const D3DVIEWPORT9 viewport = {32, 36, 256, 128, 0.f, 1.f};
    OK(IDirect3DDevice9_SetViewport(device, &viewport));
    OK(IDirect3DDevice9_BeginScene(device));

    OK(IDirect3DDevice9_SetFVF(device, ScreenFvf));
    OK(drawScreen(device, 36.25f, 40.25f, 56.25f, 64.25f, 0xc0e04020));
    OK(drawScreen(device, 36.25f, 40.25f, 56.25f, 64.25f, rejected));

    OK(IDirect3DDevice9_SetFVF(device, ModelFvf));
    TRANSFORM(D3DTS_WORLD, turned);
    TRANSFORM(D3DTS_VIEW, view);
    TRANSFORM(D3DTS_PROJECTION, ortho);
    OK(drawModel(device, 0xc020c060));
    OK(drawModel(device, rejected));

    // The same vertices, with another world matrix alone
    TRANSFORM(D3DTS_WORLD, moved);
    OK(drawModel(device, 0xc04080ff));
    OK(drawModel(device, rejected));

    // The first world matrix again, with another view and a w other than 1
    TRANSFORM(D3DTS_WORLD, turned);
    TRANSFORM(D3DTS_VIEW, tilted);
    TRANSFORM(D3DTS_PROJECTION, deep);
    OK(drawModel(device, 0xc0f0c040));
    OK(drawModel(device, rejected));

    // Pretransformed vertices ignore the matrices, which are still set.
    OK(IDirect3DDevice9_SetFVF(device, ScreenFvf));
    OK(drawScreen(device, 64.25f, 120.25f, 112.25f, 136.25f, 0xc0a060e0));
    OK(drawScreen(device, 64.25f, 120.25f, 112.25f, 136.25f, rejected));

    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}
