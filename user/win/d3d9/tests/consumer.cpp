// Calls the functions of Microsoft's unmodified Vertices.cpp on a hidden window.
// Its own wWinMain is linked but not run, since that would show the window.
// Imports must stay within the sample's own, so there is no DestroyWindow here.
#define CINTERFACE // Expose lpVtbl, which the tracer below needs.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d9.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define CALL(object, method, ...) (object)->lpVtbl->method((object), ##__VA_ARGS__)

// Defined by Vertices.cpp.
extern LPDIRECT3D9 g_pD3D;
extern LPDIRECT3DDEVICE9 g_pd3dDevice;
extern LPDIRECT3DVERTEXBUFFER9 g_pVB;
HRESULT InitD3D(HWND);
HRESULT InitVB();
VOID Render();
VOID Cleanup();
LRESULT WINAPI MsgProc(HWND, UINT, WPARAM, LPARAM);

namespace {

struct Vertex { float x, y, z, rhw; DWORD color; };
const Vertex expected[3] = {
    {150.f, 50.f, .5f, 1.f, 0xffff0000},
    {250.f, 250.f, .5f, 1.f, 0xff00ff00},
    {50.f, 250.f, .5f, 1.f, 0xff00ffff},
};
const DWORD Format = D3DFVF_XYZRHW | D3DFVF_DIFFUSE;

// Render returns nothing and ignores most results. Trace its calls: each one is
// forwarded to d3d9.dll's own method and the result is recorded unchanged.
enum Step { Clear, Begin, Source, Fvf, Draw, End, Present, Steps };
Step steps[Steps];
HRESULT results[Steps];
unsigned calls;
bool oneTriangle;
decltype(IDirect3DDevice9::lpVtbl) real;
IDirect3DDevice9Vtbl traced;

HRESULT record(Step step, HRESULT hr)
{
    if (calls < Steps) {
        steps[calls] = step;
        results[calls] = hr;
    }
    ++calls;
    return hr;
}

HRESULT WINAPI clear(IDirect3DDevice9 *self, DWORD count, const D3DRECT *rects, DWORD flags,
                     D3DCOLOR color, float z, DWORD stencil)
{
    return record(Clear, real->Clear(self, count, rects, flags, color, z, stencil));
}

HRESULT WINAPI beginScene(IDirect3DDevice9 *self) { return record(Begin, real->BeginScene(self)); }
HRESULT WINAPI endScene(IDirect3DDevice9 *self) { return record(End, real->EndScene(self)); }
HRESULT WINAPI setFVF(IDirect3DDevice9 *self, DWORD fvf) { return record(Fvf, real->SetFVF(self, fvf)); }

HRESULT WINAPI setStreamSource(IDirect3DDevice9 *self, UINT stream, IDirect3DVertexBuffer9 *buffer,
                               UINT offset, UINT stride)
{
    return record(Source, real->SetStreamSource(self, stream, buffer, offset, stride));
}

HRESULT WINAPI drawPrimitive(IDirect3DDevice9 *self, D3DPRIMITIVETYPE type, UINT start, UINT count)
{
    oneTriangle = type == D3DPT_TRIANGLELIST && start == 0 && count == 1;
    return record(Draw, real->DrawPrimitive(self, type, start, count));
}

HRESULT WINAPI present(IDirect3DDevice9 *self, const RECT *from, const RECT *to, HWND window, const RGNDATA *dirty)
{
    return record(Present, real->Present(self, from, to, window, dirty));
}

void renderTraced()
{
    real = g_pd3dDevice->lpVtbl;
    // A structure copy this large would call memcpy, which this image lacks.
    static_assert(sizeof traced % sizeof(void *) == 0, "a table of methods");
    for (unsigned i = 0; i < sizeof traced / sizeof(void *); ++i)
        reinterpret_cast<void **>(&traced)[i] = reinterpret_cast<void *const *>(real)[i];
    traced.Clear = clear;
    traced.BeginScene = beginScene;
    traced.SetStreamSource = setStreamSource;
    traced.SetFVF = setFVF;
    traced.DrawPrimitive = drawPrimitive;
    traced.EndScene = endScene;
    traced.Present = present;
    g_pd3dDevice->lpVtbl = &traced;
    Render();
    g_pd3dDevice->lpVtbl = real;
}

} // namespace

extern "C" int WINAPI TestMain(unsigned)
{
    WNDCLASSEXW wc = {};
    wc.cbSize = sizeof wc;
    wc.style = CS_CLASSDC;
    wc.lpfnWndProc = MsgProc;
    wc.hInstance = GetModuleHandleW(NULL);
    wc.lpszClassName = L"Hidden Vertices";
    CHECK(wc.hInstance);
    CHECK(RegisterClassExW(&wc));
    HWND window = CreateWindowExW(0, wc.lpszClassName, L"Vertices", WS_OVERLAPPEDWINDOW, 100, 100, 300, 300,
                                  NULL, NULL, wc.hInstance, NULL);
    CHECK(window);

    CHECK(InitD3D(window) == S_OK && g_pD3D && g_pd3dDevice);
    CHECK(CALL(g_pd3dDevice, TestCooperativeLevel) == S_OK); // USER32's IsWindow accepts the hidden window.
    D3DDEVICE_CREATION_PARAMETERS creation = {};
    CHECK(CALL(g_pd3dDevice, GetCreationParameters, &creation) == S_OK && creation.hFocusWindow == window);

    CHECK(InitVB() == S_OK && g_pVB);
    D3DVERTEXBUFFER_DESC desc = {};
    CHECK(CALL(g_pVB, GetDesc, &desc) == S_OK);
    CHECK(desc.Type == D3DRTYPE_VERTEXBUFFER && desc.Size == sizeof expected && desc.FVF == Format);
    void *data = NULL;
    CHECK(CALL(g_pVB, Lock, 0, 0, &data, D3DLOCK_READONLY) == S_OK && data);
    const Vertex *actual = static_cast<const Vertex *>(data);
    for (int i = 0; i < 3; ++i) {
        CHECK(actual[i].x == expected[i].x && actual[i].y == expected[i].y && actual[i].z == expected[i].z);
        CHECK(actual[i].rhw == expected[i].rhw && actual[i].color == expected[i].color);
    }
    CHECK(CALL(g_pVB, Unlock) == S_OK);

    renderTraced();
    CHECK(calls == Steps && oneTriangle);
    for (unsigned i = 0; i < Steps; ++i) CHECK(steps[i] == static_cast<Step>(i));
    for (unsigned i = 0; i < Present; ++i) CHECK(results[i] == S_OK);
    CHECK(FAILED(results[Present])); // A hidden window has no surface, so nothing was rendered.

    IDirect3DVertexBuffer9 *bound = NULL;
    UINT offset = 1, stride = 0;
    DWORD fvf = 0;
    CHECK(CALL(g_pd3dDevice, GetStreamSource, 0, &bound, &offset, &stride) == S_OK);
    CHECK(bound == g_pVB && offset == 0 && stride == sizeof(Vertex));
    CHECK(CALL(g_pd3dDevice, GetFVF, &fvf) == S_OK && fvf == Format);

    // Cleanup must drop exactly the sample's references. Ours on the buffer is
    // then the last one, and keeps both the buffer and its device alive.
    Cleanup();
    IDirect3DDevice9 *owner = NULL;
    CHECK(CALL(bound, GetDevice, &owner) == S_OK && owner == g_pd3dDevice);
    CALL(owner, Release);
    CHECK(CALL(bound, Release) == 0);
    IDirect3D9 *fresh = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(fresh && CALL(fresh, Release) == 0);

    // Cleanup leaves its pointers dangling and MsgProc calls it again on
    // WM_DESTROY. The sample itself only ever takes that second path.
    g_pVB = NULL;
    g_pd3dDevice = NULL;
    g_pD3D = NULL;
    DefWindowProcW(window, WM_CLOSE, 0, 0); // Destroys the window.
    MSG msg = {};
    CHECK(PeekMessageW(&msg, NULL, 0, 0, PM_REMOVE) && msg.message == WM_QUIT && msg.wParam == 0);
    CHECK(UnregisterClassW(wc.lpszClassName, wc.hInstance));
    return 0;
}
