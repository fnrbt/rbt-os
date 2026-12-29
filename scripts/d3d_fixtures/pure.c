// Pure device consumer, written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It does not
// read pixels back. Whoever captures its only Present, 320x200 X8R8G8B8, should see:
//   near z=.25, drawn first   pixels  40..179,  30..119   0xe06020
//   far  z=.75, drawn second  pixels 120..279,  70..169   0x2080e0, except where near is
//   clear                     everywhere else             0x102030
// Pixel (x,y) is sampled at the point (x,y). Box edges are at N-.5, midway between
// samples, so box(l,t,r,b) covers exactly pixels l..r-1, t..b-1.
// Coverage is 140*90 + 160*100 - 60*50 = 25600 pixels.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

typedef struct { float x, y, z, rhw; D3DCOLOR color; } Vertex;

static HRESULT drawBox(IDirect3DDevice9 *device, int l, int t, int r, int b, float z, D3DCOLOR color)
{
    // Bit 0 selects the right edge, bit 1 the bottom one.
    static const BYTE corners[6] = {0, 1, 2, 2, 1, 3};
    Vertex vertices[6];
    for (int i = 0; i < 6; ++i) {
        vertices[i].x = (float)(corners[i] & 1 ? r : l) - .5f;
        vertices[i].y = (float)(corners[i] & 2 ? b : t) - .5f;
        vertices[i].z = z;
        vertices[i].rhw = 1.f;
        vertices[i].color = color;
    }
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 2, vertices, sizeof(Vertex));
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

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);

    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = 320, .BackBufferHeight = 200, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE,
        .EnableAutoDepthStencil = TRUE, .AutoDepthStencilFormat = D3DFMT_D24S8,
        .Flags = D3DPRESENTFLAG_DISCARD_DEPTHSTENCIL
    };
    // A pure device requires hardware vertex processing.
    CHECK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                                  D3DCREATE_SOFTWARE_VERTEXPROCESSING | D3DCREATE_PUREDEVICE,
                                  &pp, &device) == D3DERR_INVALIDCALL);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_PUREDEVICE, &pp, &device));
    CHECK(device);

    static const struct { D3DRENDERSTATETYPE state; DWORD value; } states[] = {
        {D3DRS_LIGHTING, FALSE}, {D3DRS_CULLMODE, D3DCULL_NONE},
        {D3DRS_ZENABLE, D3DZB_TRUE}, {D3DRS_ZWRITEENABLE, TRUE}, {D3DRS_ZFUNC, D3DCMP_LESS},
        {D3DRS_STENCILENABLE, FALSE}, {D3DRS_ALPHATESTENABLE, FALSE}, {D3DRS_ALPHABLENDENABLE, FALSE}
    };
    for (UINT i = 0; i < sizeof states / sizeof *states; ++i)
        OK(IDirect3DDevice9_SetRenderState(device, states[i].state, states[i].value));
    OK(IDirect3DDevice9_SetFVF(device, D3DFVF_XYZRHW | D3DFVF_DIFFUSE));
    // A pure device does not support reading back state that a state block can hold.
    DWORD value = 0;
    CHECK(IDirect3DDevice9_GetRenderState(device, D3DRS_ZFUNC, &value) == D3DERR_INVALIDCALL);

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER | D3DCLEAR_STENCIL,
                              0xff102030, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    OK(drawBox(device, 40, 30, 180, 120, .25f, 0xffe06020));
    OK(drawBox(device, 120, 70, 280, 170, .75f, 0xff2080e0));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    // Caps come last so that a failure in device creation, state readback or drawing is
    // reported as itself, not hidden behind a caps mismatch.
    D3DCAPS9 caps = {0};
    OK(IDirect3D9_GetDeviceCaps(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, &caps));
    CHECK(caps.DevCaps & D3DDEVCAPS_PUREDEVICE);
    // The target accepts pure hardware vertex processing but has no fixed-function lighting.
    // This bit promises both transform and lighting in hardware, so it must stay clear until
    // lighting exists.
    CHECK(!(caps.DevCaps & D3DDEVCAPS_HWTRANSFORMANDLIGHT));

    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}
