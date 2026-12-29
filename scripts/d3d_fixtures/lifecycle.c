// Direct3D 9 device lifetime and refused requests, written against the SDK headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It presents
// one 320x200 frame after a failed and then a successful Reset; lifecycle.json has
// the pixels. Expected values come from the documented API rules only.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

typedef struct { float x, y, z, rhw; D3DCOLOR color; } Vertex;
enum { VertexFormat = D3DFVF_XYZRHW | D3DFVF_DIFFUSE };

#define COUNT(a) (sizeof(a) / sizeof *(a))
#define RED   0xffe04020
#define BLUE  0xff4060f0
#define GREEN 0xff20c060
#define DECOY 0xffff00ff

// Direct3D 9 pixel centers have integer coordinates, so an edge at n + .5 passes
// midway between two columns or rows of centers.
static const Vertex vertices[] = {
    // x 31..110, y 21..60: 80 * 40 = 3200 pixels.
    {30.5f, 20.5f, .5f, 1.f, RED}, {110.5f, 20.5f, .5f, 1.f, RED}, {30.5f, 60.5f, .5f, 1.f, RED},
    {30.5f, 60.5f, .5f, 1.f, RED}, {110.5f, 20.5f, .5f, 1.f, RED}, {110.5f, 60.5f, .5f, 1.f, RED},
    // x 201..300, y 21..44: 100 * 24 = 2400 pixels.
    {200.5f, 20.5f, .5f, 1.f, BLUE}, {300.5f, 20.5f, .5f, 1.f, BLUE}, {200.5f, 44.5f, .5f, 1.f, BLUE},
    {200.5f, 44.5f, .5f, 1.f, BLUE}, {300.5f, 20.5f, .5f, 1.f, BLUE}, {300.5f, 44.5f, .5f, 1.f, BLUE},
    // Pixel (151 + i, 81 + j) is inside if 2i + 3j < 237.5, which no center equals.
    // The sum over j = 0..79 of floor((237 - 3j) / 2) + 1 is 4800 pixels.
    {150.5f, 80.5f, .5f, 1.f, GREEN}, {270.5f, 80.5f, .5f, 1.f, GREEN}, {150.5f, 160.5f, .5f, 1.f, GREEN},
    // Counterclockwise on screen: the default D3DCULL_CCW removes it, and the
    // D3DCULL_CW set before Reset would keep it and remove all the others.
    {30.5f, 100.5f, .5f, 1.f, DECOY}, {30.5f, 170.5f, .5f, 1.f, DECOY}, {110.5f, 100.5f, .5f, 1.f, DECOY}
};

// Documented defaults. D3DRS_ZENABLE's is TRUE because there is an automatic depth buffer.
static const struct { D3DRENDERSTATETYPE key; DWORD changed, initial; } states[] = {
    {D3DRS_ZENABLE, D3DZB_FALSE, D3DZB_TRUE},
    {D3DRS_ZWRITEENABLE, FALSE, TRUE},
    {D3DRS_ZFUNC, D3DCMP_NEVER, D3DCMP_LESSEQUAL},
    {D3DRS_CULLMODE, D3DCULL_CW, D3DCULL_CCW},
    {D3DRS_LIGHTING, FALSE, TRUE},
    {D3DRS_ALPHABLENDENABLE, TRUE, FALSE},
    {D3DRS_SRCBLEND, D3DBLEND_SRCALPHA, D3DBLEND_ONE},
    {D3DRS_DESTBLEND, D3DBLEND_INVSRCALPHA, D3DBLEND_ZERO}
};

// Reset and CreateDevice may write to their parameters, so every call gets new ones.
static D3DPRESENT_PARAMETERS parameters(HWND hwnd)
{
    return (D3DPRESENT_PARAMETERS){
        .BackBufferWidth = 320, .BackBufferHeight = 200, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE,
        .EnableAutoDepthStencil = TRUE, .AutoDepthStencilFormat = D3DFMT_D16
    };
}

static BOOL same(const Vertex *a, const Vertex *b)
{
    return a->x == b->x && a->y == b->y && a->z == b->z && a->rhw == b->rhw && a->color == b->color;
}

#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define HR(expected, call) CHECK((call) == (expected))
#define OK(call) HR(D3D_OK, call)
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)

int PipelineTest(HWND hwnd)
{
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DVertexBuffer9 *managed = NULL, *video = NULL, *bound = NULL;
    D3DPRESENT_PARAMETERS pp;
    D3DVIEWPORT9 viewport;
    D3DCAPS9 caps;
    DWORD value = 0;
    UINT offset = 1, stride = 0;
    void *data = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);

    // Adapters are numbered from zero, so the count itself is not an adapter.
    const UINT adapters = IDirect3D9_GetAdapterCount(d3d);
    CHECK(adapters > 0);
    HR(D3DERR_INVALIDCALL, IDirect3D9_CheckDeviceType(d3d, adapters, D3DDEVTYPE_HAL,
                                                     D3DFMT_X8R8G8B8, D3DFMT_X8R8G8B8, TRUE));
    HR(D3DERR_INVALIDCALL, IDirect3D9_GetDeviceCaps(d3d, adapters, D3DDEVTYPE_HAL, &caps));
    pp = parameters(hwnd);
    HR(D3DERR_INVALIDCALL, IDirect3D9_CreateDevice(d3d, adapters, D3DDEVTYPE_HAL, hwnd,
                                                  D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device));
    device = NULL;

    // Valid questions whose answer is no: a depth format is never a color target,
    // nor a color format a depth buffer.
    HR(D3DERR_NOTAVAILABLE, IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                                        D3DUSAGE_RENDERTARGET, D3DRTYPE_SURFACE, D3DFMT_D16));
    HR(D3DERR_NOTAVAILABLE, IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                                        D3DUSAGE_DEPTHSTENCIL, D3DRTYPE_SURFACE, D3DFMT_A8R8G8B8));
    // One past the last D3DMULTISAMPLE_TYPE is an invalid argument, not a missing feature.
    HR(D3DERR_INVALIDCALL, IDirect3D9_CheckDeviceMultiSampleType(
        d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, TRUE,
        (D3DMULTISAMPLE_TYPE)(D3DMULTISAMPLE_16_SAMPLES + 1), &value));

    pp = parameters(hwnd);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);
    OK(IDirect3DDevice9_TestCooperativeLevel(device));

    // Usage 0, since contents are read back later.
    OK(IDirect3DDevice9_CreateVertexBuffer(device, sizeof vertices, 0, VertexFormat,
                                           D3DPOOL_MANAGED, &managed, NULL));
    OK(IDirect3DVertexBuffer9_Lock(managed, 0, 0, &data, 0));
    CHECK(data);
    for (UINT i = 0; i < COUNT(vertices); ++i) ((Vertex *)data)[i] = vertices[i];
    OK(IDirect3DVertexBuffer9_Unlock(managed));

    // Direct3D 9 has at most 16 streams, 0..15. A refused call leaves stream 0 alone.
    OK(IDirect3DDevice9_SetStreamSource(device, 0, managed, 0, sizeof(Vertex)));
    HR(D3DERR_INVALIDCALL, IDirect3DDevice9_SetStreamSource(device, 16, managed, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_GetStreamSource(device, 0, &bound, &offset, &stride));
    CHECK(bound == managed && offset == 0 && stride == sizeof(Vertex));
    IDirect3DVertexBuffer9_Release(bound);
    bound = NULL;
    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));

    // Leave state behind that Reset must replace.
    const D3DVIEWPORT9 small = {40, 30, 100, 60, .25f, .75f};
    OK(IDirect3DDevice9_SetViewport(device, &small));
    for (UINT i = 0; i < COUNT(states); ++i) {
        OK(IDirect3DDevice9_SetRenderState(device, states[i].key, states[i].changed));
        OK(IDirect3DDevice9_GetRenderState(device, states[i].key, &value));
        CHECK(value == states[i].changed);
    }

    // An unbound but live default-pool buffer is enough to refuse Reset. The device
    // can then do nothing until a Reset succeeds.
    OK(IDirect3DDevice9_CreateVertexBuffer(device, sizeof(Vertex), D3DUSAGE_WRITEONLY, VertexFormat,
                                           D3DPOOL_DEFAULT, &video, NULL));
    pp = parameters(hwnd);
    HR(D3DERR_INVALIDCALL, IDirect3DDevice9_Reset(device, &pp));
    HR(D3DERR_DEVICENOTRESET, IDirect3DDevice9_TestCooperativeLevel(device));

    // The managed buffer stays alive.
    DROP(IDirect3DVertexBuffer9, video);
    pp = parameters(hwnd);
    OK(IDirect3DDevice9_Reset(device, &pp));
    OK(IDirect3DDevice9_TestCooperativeLevel(device));

    OK(IDirect3DDevice9_GetViewport(device, &viewport));
    CHECK(viewport.X == 0 && viewport.Y == 0 && viewport.Width == 320 && viewport.Height == 200);
    CHECK(viewport.MinZ == 0.f && viewport.MaxZ == 1.f);
    for (UINT i = 0; i < COUNT(states); ++i) {
        value = ~states[i].initial;
        OK(IDirect3DDevice9_GetRenderState(device, states[i].key, &value));
        // Only the failing state's line is reported, not its index.
        CHECK(value == states[i].initial);
    }

    data = NULL;
    OK(IDirect3DVertexBuffer9_Lock(managed, 0, 0, &data, D3DLOCK_READONLY));
    CHECK(data);
    BOOL intact = TRUE;
    for (UINT i = 0; i < COUNT(vertices); ++i) intact = intact && same((const Vertex *)data + i, vertices + i);
    OK(IDirect3DVertexBuffer9_Unlock(managed));
    CHECK(intact);

    // Set no render state: the picture depends on the defaults. Transformed vertices
    // are not lit, and without a texture the output is the diffuse color.
    OK(IDirect3DDevice9_SetFVF(device, VertexFormat));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, managed, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER, 0xff102030, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    OK(IDirect3DDevice9_DrawPrimitive(device, D3DPT_TRIANGLELIST, 0, COUNT(vertices) / 3));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    DROP(IDirect3DVertexBuffer9, managed);
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    if (bound) IDirect3DVertexBuffer9_Release(bound);
    if (video) IDirect3DVertexBuffer9_Release(video);
    if (managed) IDirect3DVertexBuffer9_Release(managed);
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}
