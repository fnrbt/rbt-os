// Compact Win64 entry point; the renderer sees only Direct3D 9 interfaces.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int _fltused;
static IDirect3DDevice9 *device;
static unsigned angle;
static D3DCOLOR background;

typedef struct { float x, y, z, rhw; D3DCOLOR color; } Vertex;

static HRESULT render(void)
{
    // Pitch and yaw in view space, then project into the 320x200 viewport.
    static const float sine[] = { .34202014f, .76604444f, .98480775f, .93969262f,
                                  .64278761f, .17364818f, -.34202014f, -.76604444f,
                                  -.98480775f, -.93969262f, -.64278761f, -.17364818f };
    float s = sine[angle], c = sine[(angle+3)%12];
    Vertex corners[8];
    for (int i = 0; i < 8; ++i) {
        float x = i & 1 ? 1 : -1, y = i & 2 ? 1 : -1, z = i & 4 ? 1 : -1;
        float t = c*z - s*x;
        float rhw = 1.f / (5.f + .4f*y + .91651514f*t);
        corners[i] = (Vertex){160.f + 208.f*(c*x + s*z)*rhw,
                              100.f + 208.f*(.91651514f*y - .4f*t)*rhw,
                              1.f - 2.f*rhw, rhw, 0};
    }
    // Front faces are submitted before some of the hidden faces: the depth
    // buffer, not a painter's sort, determines which triangles are visible.
    static const BYTE face[6][4] = {{0,1,3,2},{1,5,7,3},{0,4,5,1},
                                     {4,0,2,6},{5,4,6,7},{2,3,7,6}};
    static const DWORD tint[6][2] = {
        {0xff45e6dc,0xff1471c6}, {0xff987aff,0xff4939aa}, {0xffa1ffed,0xff55baff},
        {0xffff965a,0xffcd365b}, {0xffffdf78,0xfff46950}, {0xffef7fcd,0xff773bb5}
    };
    static const BYTE index[6] = {0,1,2,0,2,3};
    Vertex triangles[36];
    for (int f = 0; f < 6; ++f) {
        for (int j = 0; j < 6; ++j) {
            int k = index[j];
            triangles[6*f+j] = corners[face[f][k]];
            triangles[6*f+j].color = tint[f][k >= 2];
        }
    }
    HRESULT hr = IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER,
                                         background, 1.f, 0);
    if (FAILED(hr)) return hr;
    hr = IDirect3DDevice9_BeginScene(device);
    if (FAILED(hr)) return hr;
    hr = IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 12, triangles, sizeof(Vertex));
    HRESULT end = IDirect3DDevice9_EndScene(device);
    if (FAILED(hr)) return hr;
    if (FAILED(end)) return end;
    return IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL);
}

static LRESULT CALLBACK window_proc(HWND window, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg) {
    case WM_PAINT: {
        PAINTSTRUCT paint;
        if (!BeginPaint(window, &paint)) { PostQuitMessage(20); return 0; }
        HRESULT hr = render();
        if (!EndPaint(window, &paint) || FAILED(hr)) PostQuitMessage(21);
        return 0;
    }
    case WM_LBUTTONDOWN:
        angle = (angle + 1) % 12;
        if (!InvalidateRect(window, NULL, FALSE)) PostQuitMessage(22);
        return 0;
    case WM_CLOSE:
        if (!DestroyWindow(window)) PostQuitMessage(23);
        return 0;
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    default:
        return DefWindowProcW(window, msg, wp, lp);
    }
}

int WINAPI ClientMain(unsigned role)
{
    if (role > 1) return 10;
    angle = 4 * role;
    background = role ? 0xff21192e : 0xff101c30;
    WNDCLASSW wc = {.lpfnWndProc = window_proc, .lpszClassName = L"D3D9Cube"};
    if (!RegisterClassW(&wc)) return 11;
    HWND window = CreateWindowExW(0, wc.lpszClassName, L"Direct3D 9", WS_OVERLAPPEDWINDOW | WS_VISIBLE,
                                  CW_USEDEFAULT, CW_USEDEFAULT, 320, 200, NULL, NULL, NULL, NULL);
    if (!window) return 12;
    IDirect3D9 *d3d = Direct3DCreate9(D3D_SDK_VERSION);
    if (!d3d) return 13;
    D3DPRESENT_PARAMETERS pp = {.BackBufferWidth=320, .BackBufferHeight=200,
        .BackBufferFormat=D3DFMT_X8R8G8B8, .BackBufferCount=1, .SwapEffect=D3DSWAPEFFECT_DISCARD,
        .hDeviceWindow=window, .Windowed=TRUE, .EnableAutoDepthStencil=TRUE,
        .AutoDepthStencilFormat=D3DFMT_D32F_LOCKABLE};
    HRESULT hr = IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window,
                                         D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device);
    IDirect3D9_Release(d3d);
    if (FAILED(hr)) return 14;
    int result = 15;
    if (SUCCEEDED(IDirect3DDevice9_SetFVF(device, D3DFVF_XYZRHW | D3DFVF_DIFFUSE)) &&
        SUCCEEDED(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE)) &&
        InvalidateRect(window, NULL, FALSE)) {
        MSG msg;
        BOOL status;
        while ((status = GetMessageW(&msg, NULL, 0, 0)) > 0) DispatchMessageW(&msg);
        result = status < 0 ? 16 : (int)msg.wParam;
    }
    IDirect3DDevice9_Release(device);
    return result;
}
