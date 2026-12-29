// Fixed-function rasterization consumer, written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It does not
// read pixels back. Whoever captures its only Present, 320x200 X8R8G8B8, should see
// exactly these colors. They follow from the documented Direct3D 9 rules:
//   - Pixel (x,y) is sampled at the point (x,y), not (x+.5,y+.5). Box edges are at
//     N+.25, so box(l,t,r,b) covers exactly pixels l+1..r, t+1..b.
//   - D3DCULL_CCW keeps triangles that are clockwise on screen; D3DCULL_CW the others.
//   - Without a texture, stage 0 passes on diffuse color and alpha. Nothing encodes sRGB.
//
// Clear        (5,5) (310,190) 0x102030
// Depth        LESSEQUAL; near z=.25 is drawn first, far z=.75 last, so near stays
//              (35,27) 0xc04020 near   (15,27) (65,27) 0x2040c0 far   (75,27) 0x102030
// Clipping     box larger than the target; viewport is pixels 90..149, 10..49
//              (90,30) (149,30) (120,10) (120,49) 0x40a0e0
//              (89,30) (150,30) (120,9) (120,50) 0x102030
// Culling      two probes per box, one in each of its triangles
//              CULL_CCW: clockwise (170,20) (185,40) 0xe08020, counter (205,20) (220,40) 0x102030
//              CULL_CW:  clockwise (240,20) (255,40) 0x102030, counter (275,20) (290,40) 0x20c060
// Half pixel   box 20.25..60.25, 70.25..100.25 covers 21..60, 71..100. Centers at
//              halves would give 20..59, 70..99, which (20,85) (60,85) (40,70) (40,100) detect
//              (21,85) (60,85) (40,71) (40,100) 0xf0a050
//              (20,85) (61,85) (40,70) (40,101) 0x102030
// Blending     source (241,122,198), alpha 0x99/255 = .6, over clear (16,32,48):
//              .6*241+.4*16 = 151, .6*122+.4*32 = 86, .6*198+.4*48 = 138, all exact
//              (90,78) (110,92) 0x97568a; also (99,86) (102,84), which lie on either
//              side of the shared diagonal: each pixel must be blended just once
// Linear color opaque although alpha is 0x40, since blending was restored to off
//              (155,85) 0x4080c0   (195,85) 0x7f3f1f
// DISCARD      each draw keeps the vertices it was issued with
//              (32,135) 0xd03050   (67,135) 0x30d070   (102,135) 0x5070f0
// NOOVERWRITE  appending keeps the vertices already in the buffer
//              (152,135) 0xe0c010   (187,135) 0x10b0d0   (222,135) 0xa020e0
// UP draw      (262,135) 0x90f030
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

typedef struct { float x, y, z, rhw; D3DCOLOR color; } Vertex;

enum { Fvf = D3DFVF_XYZRHW | D3DFVF_DIFFUSE, BoxVertices = 6, BufferBoxes = 3 };
enum { BoxBytes = BoxVertices * sizeof(Vertex) };
typedef enum { Clockwise, Counterclockwise } Winding;

static void makeBox(Vertex *out, int l, int t, int r, int b, float z, D3DCOLOR color, Winding winding)
{
    // Bit 0 selects the right edge, bit 1 the bottom one.
    static const BYTE corners[2][BoxVertices] = {{0, 1, 2, 2, 1, 3}, {0, 2, 1, 2, 3, 1}};
    for (int i = 0; i < BoxVertices; ++i) {
        const int corner = corners[winding][i];
        out[i].x = (float)(corner & 1 ? r : l) + .25f;
        out[i].y = (float)(corner & 2 ? b : t) + .25f;
        out[i].z = z;
        out[i].rhw = 1.f;
        out[i].color = color;
    }
}

static HRESULT drawBox(IDirect3DDevice9 *device, int l, int t, int r, int b, float z, D3DCOLOR color,
                       Winding winding)
{
    Vertex vertices[BoxVertices];
    makeBox(vertices, l, t, r, b, z, color, winding);
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 2, vertices, sizeof(Vertex));
}

// Write one box of the bottom row to a slot of the buffer. DISCARD locks all of it.
static HRESULT loadBox(IDirect3DVertexBuffer9 *buffer, UINT slot, DWORD flags, int left, D3DCOLOR color)
{
    void *data = NULL;
    const BOOL discard = flags == D3DLOCK_DISCARD;
    const HRESULT hr = IDirect3DVertexBuffer9_Lock(buffer, discard ? 0 : slot * BoxBytes,
                                                   discard ? 0 : BoxBytes, &data, flags);
    if (FAILED(hr)) return hr;
    if (!data) return E_POINTER;
    makeBox((Vertex *)data + (discard ? slot * BoxVertices : 0), left, 120, left + 25, 150, .5f, color, Clockwise);
    return IDirect3DVertexBuffer9_Unlock(buffer);
}

static BOOL stateIs(IDirect3DDevice9 *device, D3DRENDERSTATETYPE state, DWORD expected)
{
    DWORD value = ~expected;
    return SUCCEEDED(IDirect3DDevice9_GetRenderState(device, state, &value)) && value == expected;
}

static BOOL setState(IDirect3DDevice9 *device, D3DRENDERSTATETYPE state, DWORD value)
{
    return SUCCEEDED(IDirect3DDevice9_SetRenderState(device, state, value)) && stateIs(device, state, value);
}

static BOOL setViewport(IDirect3DDevice9 *device, const D3DVIEWPORT9 *set)
{
    D3DVIEWPORT9 got = {0};
    return SUCCEEDED(IDirect3DDevice9_SetViewport(device, set)) &&
           SUCCEEDED(IDirect3DDevice9_GetViewport(device, &got)) &&
           got.X == set->X && got.Y == set->Y && got.Width == set->Width && got.Height == set->Height &&
           got.MinZ == set->MinZ && got.MaxZ == set->MaxZ;
}

#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)

int PipelineTest(HWND hwnd)
{
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DVertexBuffer9 *vertices = NULL;
    IDirect3DVertexBuffer9 *bound = NULL;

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
    OK(IDirect3DDevice9_CreateVertexBuffer(device, BufferBoxes * BoxBytes, D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY,
                                           Fvf, D3DPOOL_DEFAULT, &vertices, NULL));

    // Documented defaults that the regions below rely on and restore.
    CHECK(stateIs(device, D3DRS_CULLMODE, D3DCULL_CCW));
    CHECK(stateIs(device, D3DRS_ALPHABLENDENABLE, FALSE));
    CHECK(stateIs(device, D3DRS_SRCBLEND, D3DBLEND_ONE));
    CHECK(stateIs(device, D3DRS_DESTBLEND, D3DBLEND_ZERO));
    CHECK(stateIs(device, D3DRS_SRGBWRITEENABLE, FALSE));
    CHECK(setState(device, D3DRS_LIGHTING, FALSE));
    CHECK(setState(device, D3DRS_ZENABLE, D3DZB_TRUE));
    CHECK(setState(device, D3DRS_ZWRITEENABLE, TRUE));
    CHECK(setState(device, D3DRS_ZFUNC, D3DCMP_LESSEQUAL));
    OK(IDirect3DDevice9_SetFVF(device, Fvf));
    DWORD fvf = 0;
    OK(IDirect3DDevice9_GetFVF(device, &fvf));
    CHECK(fvf == Fvf);

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER, 0xff102030, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));

    // Clipping. Transformed positions are relative to the target, not to the viewport.
    D3DVIEWPORT9 whole;
    OK(IDirect3DDevice9_GetViewport(device, &whole));
    CHECK(whole.X == 0 && whole.Y == 0 && whole.Width == 320 && whole.Height == 200);
    CHECK(whole.MinZ == 0.f && whole.MaxZ == 1.f);
    const D3DVIEWPORT9 part = {.X = 90, .Y = 10, .Width = 60, .Height = 40, .MinZ = 0.f, .MaxZ = 1.f};
    CHECK(setViewport(device, &part));
    OK(drawBox(device, -200, -100, 500, 300, .5f, 0xff40a0e0, Clockwise));
    CHECK(setViewport(device, &whole));

    // Depth
    OK(drawBox(device, 20, 15, 50, 40, .25f, 0xffc04020, Clockwise));
    OK(drawBox(device, 10, 10, 70, 50, .75f, 0xff2040c0, Clockwise));

    // Culling. The magenta boxes must not appear.
    DWORD cull = 0;
    OK(IDirect3DDevice9_GetRenderState(device, D3DRS_CULLMODE, &cull));
    OK(drawBox(device, 165, 10, 190, 50, .5f, 0xffe08020, Clockwise));
    OK(drawBox(device, 200, 10, 225, 50, .5f, 0xffff00ff, Counterclockwise));
    CHECK(setState(device, D3DRS_CULLMODE, D3DCULL_CW));
    OK(drawBox(device, 235, 10, 260, 50, .5f, 0xffff00ff, Clockwise));
    OK(drawBox(device, 270, 10, 295, 50, .5f, 0xff20c060, Counterclockwise));
    CHECK(setState(device, D3DRS_CULLMODE, cull));

    // Half pixel
    OK(drawBox(device, 20, 70, 60, 100, .5f, 0xfff0a050, Clockwise));

    // Blending. No pixel center lies on this box's diagonal.
    DWORD blend = 0, source = 0, destination = 0;
    OK(IDirect3DDevice9_GetRenderState(device, D3DRS_ALPHABLENDENABLE, &blend));
    OK(IDirect3DDevice9_GetRenderState(device, D3DRS_SRCBLEND, &source));
    OK(IDirect3DDevice9_GetRenderState(device, D3DRS_DESTBLEND, &destination));
    CHECK(setState(device, D3DRS_ALPHABLENDENABLE, TRUE));
    CHECK(setState(device, D3DRS_SRCBLEND, D3DBLEND_SRCALPHA));
    CHECK(setState(device, D3DRS_DESTBLEND, D3DBLEND_INVSRCALPHA));
    OK(drawBox(device, 80, 70, 120, 100, .5f, 0x99f17ac6, Clockwise));
    CHECK(setState(device, D3DRS_ALPHABLENDENABLE, blend));
    CHECK(setState(device, D3DRS_SRCBLEND, source));
    CHECK(setState(device, D3DRS_DESTBLEND, destination));

    // Linear color
    OK(drawBox(device, 140, 70, 170, 100, .5f, 0x404080c0, Clockwise));
    OK(drawBox(device, 180, 70, 210, 100, .5f, 0x407f3f1f, Clockwise));

    // DISCARD: all three boxes use the same slot within one frame.
    OK(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    static const D3DCOLOR discarded[3] = {0xffd03050, 0xff30d070, 0xff5070f0};
    for (int i = 0; i < 3; ++i) {
        OK(loadBox(vertices, 0, D3DLOCK_DISCARD, 20 + 35 * i, discarded[i]));
        OK(IDirect3DDevice9_DrawPrimitive(device, D3DPT_TRIANGLELIST, 0, 2));
    }

    // NOOVERWRITE: slot 1 is written before slot 0 is drawn, slot 2 after.
    OK(loadBox(vertices, 0, D3DLOCK_DISCARD, 140, 0xffe0c010));
    OK(loadBox(vertices, 1, D3DLOCK_NOOVERWRITE, 175, 0xff10b0d0));
    OK(IDirect3DDevice9_DrawPrimitive(device, D3DPT_TRIANGLELIST, 0, 2));
    OK(loadBox(vertices, 2, D3DLOCK_NOOVERWRITE, 210, 0xffa020e0));
    OK(IDirect3DDevice9_DrawPrimitive(device, D3DPT_TRIANGLELIST, BoxVertices, 4));

    // A UP draw leaves stream 0 unbound.
    UINT offset = 1, stride = 0;
    OK(IDirect3DDevice9_GetStreamSource(device, 0, &bound, &offset, &stride));
    CHECK(bound == vertices && offset == 0 && stride == sizeof(Vertex));
    IDirect3DVertexBuffer9_Release(bound);
    bound = NULL;
    OK(drawBox(device, 250, 120, 275, 150, .5f, 0xff90f030, Clockwise));
    OK(IDirect3DDevice9_GetStreamSource(device, 0, &bound, &offset, &stride));
    CHECK(!bound);

    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    DROP(IDirect3DVertexBuffer9, vertices);
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    if (bound) IDirect3DVertexBuffer9_Release(bound);
    if (vertices) IDirect3DVertexBuffer9_Release(vertices);
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}

#ifndef PIPELINE_NATIVE
int _fltused;

static int run(void)
{
    const HINSTANCE instance = GetModuleHandleW(NULL);
    const WNDCLASSW wc = {.lpfnWndProc = DefWindowProcW, .hInstance = instance, .lpszClassName = L"D3D9Raster"};
    if (!RegisterClassW(&wc)) return __LINE__;
    // Without a frame, the client area is exactly the back buffer's size.
    const HWND window = CreateWindowExW(0, wc.lpszClassName, L"Direct3D 9 raster", WS_POPUP | WS_VISIBLE,
                                        0, 0, 320, 200, NULL, NULL, instance, NULL);
    if (!window) return __LINE__;
    const int result = PipelineTest(window);
    if (!DestroyWindow(window) && !result) return __LINE__;
    return result;
}

// The process exit code is PipelineTest's result.
void WINAPI PipelineMain(void)
{
    ExitProcess((UINT)run());
}
#endif
