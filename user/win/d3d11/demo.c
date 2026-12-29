// Compact Win64 entry point; the renderer sees only Direct3D 11 interfaces.
#define COBJMACROS
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <windows.h>
#include <d3d11.h>
#include "d3d11-shaders.inc" // Unmodified FXC blobs: colorVertex, colorPixel.

int _fltused;

enum {
    Width = 320, Height = 200,
    Steps = 72,       // Five degrees each.
    Burst = Steps / 3 // Frames per animation: a third of a turn.
};

typedef struct { float position[4], color[4]; } Vertex;

static IDXGISwapChain *chain;
static ID3D11Device *device;
static ID3D11DeviceContext *context;
static ID3D11RenderTargetView *target;
static ID3D11VertexShader *vertexShader;
static ID3D11PixelShader *pixelShader;
static ID3D11InputLayout *layout;
static ID3D11Buffer *buffer;
static Vertex triangles[Steps][3];
static float background[4];
static unsigned step, pending;

// Every orientation lives in one immutable buffer. A frame selects its triangle.
static void build_triangles(void)
{
    static const float corner[3][2] = {{0.f,1.f}, {.8660254f,-.5f}, {-.8660254f,-.5f}}; // Clockwise.
    static const float tint[3][3] = {{1.f,.35f,.3f}, {.3f,.95f,.55f}, {.35f,.5f,1.f}};
    float c = 1.f, s = 0.f;
    for (int i = 0; i < Steps; ++i) {
        for (int j = 0; j < 3; ++j) {
            float x = corner[j][0], y = corner[j][1];
            triangles[i][j] = (Vertex){
                {.8f*Height/Width*(c*x + s*y), .8f*(c*y - s*x), .5f, 1.f},
                {tint[j][0], tint[j][1], tint[j][2], 1.f}};
        }
        float next = .99619470f*c - .08715574f*s;
        s = .99619470f*s + .08715574f*c;
        c = next;
    }
}

static HRESULT create_device(HWND window)
{
    const DXGI_SWAP_CHAIN_DESC desc = {
        .BufferDesc = {.Width = Width, .Height = Height, .Format = DXGI_FORMAT_B8G8R8A8_UNORM},
        .SampleDesc = {.Count = 1}, .BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT, .BufferCount = 1,
        .OutputWindow = window, .Windowed = TRUE, .SwapEffect = DXGI_SWAP_EFFECT_DISCARD};
    const D3D_FEATURE_LEVEL wanted = D3D_FEATURE_LEVEL_11_0; // The shaders are vs_5_0 and ps_5_0.
    HRESULT hr = D3D11CreateDeviceAndSwapChain(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, &wanted, 1,
                                               D3D11_SDK_VERSION, &desc, &chain, &device, NULL, &context);
    if (FAILED(hr)) return hr;

    ID3D11Texture2D *back;
    hr = IDXGISwapChain_GetBuffer(chain, 0, &IID_ID3D11Texture2D, (void **)&back);
    if (FAILED(hr)) return hr;
    hr = ID3D11Device_CreateRenderTargetView(device, (ID3D11Resource *)back, NULL, &target);
    ID3D11Texture2D_Release(back);
    if (FAILED(hr)) return hr;

    hr = ID3D11Device_CreateVertexShader(device, colorVertex, sizeof colorVertex, NULL, &vertexShader);
    if (FAILED(hr)) return hr;
    hr = ID3D11Device_CreatePixelShader(device, colorPixel, sizeof colorPixel, NULL, &pixelShader);
    if (FAILED(hr)) return hr;
    // Names must match the shader's ISGN chunk, which declares SV_POSITION.
    static const D3D11_INPUT_ELEMENT_DESC elements[] = {
        {"SV_POSITION", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(Vertex, position),
         D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"COLOR", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(Vertex, color),
         D3D11_INPUT_PER_VERTEX_DATA, 0},
    };
    hr = ID3D11Device_CreateInputLayout(device, elements, 2, colorVertex, sizeof colorVertex, &layout);
    if (FAILED(hr)) return hr;

    build_triangles();
    const D3D11_BUFFER_DESC memory = {.ByteWidth = sizeof triangles, .Usage = D3D11_USAGE_IMMUTABLE,
                                      .BindFlags = D3D11_BIND_VERTEX_BUFFER};
    const D3D11_SUBRESOURCE_DATA initial = {.pSysMem = triangles};
    return ID3D11Device_CreateBuffer(device, &memory, &initial, &buffer);
}

static void release_device(void)
{
    if (context) ID3D11DeviceContext_ClearState(context);
    if (buffer) ID3D11Buffer_Release(buffer);
    if (layout) ID3D11InputLayout_Release(layout);
    if (pixelShader) ID3D11PixelShader_Release(pixelShader);
    if (vertexShader) ID3D11VertexShader_Release(vertexShader);
    if (target) ID3D11RenderTargetView_Release(target);
    if (context) ID3D11DeviceContext_Release(context);
    if (chain) IDXGISwapChain_Release(chain);
    if (device) ID3D11Device_Release(device);
}

static HRESULT render(void)
{
    const UINT stride = sizeof(Vertex), offset = 0;
    const D3D11_VIEWPORT viewport = {0.f, 0.f, Width, Height, 0.f, 1.f};
    ID3D11DeviceContext_OMSetRenderTargets(context, 1, &target, NULL);
    ID3D11DeviceContext_RSSetViewports(context, 1, &viewport);
    ID3D11DeviceContext_ClearRenderTargetView(context, target, background);
    ID3D11DeviceContext_IASetInputLayout(context, layout);
    ID3D11DeviceContext_IASetVertexBuffers(context, 0, 1, &buffer, &stride, &offset);
    ID3D11DeviceContext_IASetPrimitiveTopology(context, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ID3D11DeviceContext_VSSetShader(context, vertexShader, NULL, 0);
    ID3D11DeviceContext_PSSetShader(context, pixelShader, NULL, 0);
    ID3D11DeviceContext_Draw(context, 3, 3 * step);
    return IDXGISwapChain_Present(chain, 0, 0);
}

static LRESULT CALLBACK window_proc(HWND window, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg) {
    case WM_PAINT: {
        PAINTSTRUCT paint;
        if (!BeginPaint(window, &paint)) { PostQuitMessage(20); return 0; }
        HRESULT hr = render();
        if (!EndPaint(window, &paint) || FAILED(hr)) { PostQuitMessage(21); return 0; }
        // USER32 here returns a pending paint before polling for input, so an
        // endless animation could never be closed. Run in finite bursts.
        if (pending) {
            --pending;
            step = (step + 1) % Steps;
            if (!InvalidateRect(window, NULL, FALSE)) PostQuitMessage(22);
        }
        return 0;
    }
    case WM_LBUTTONDOWN:
        pending = Burst;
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
    static const BYTE fill[2][3] = {{16,28,48}, {33,25,46}};
    for (int i = 0; i < 3; ++i) background[i] = fill[role][i] / 255.f;
    background[3] = 1.f;
    step = role * (Steps / 6);
    pending = Burst;
    WNDCLASSW wc = {.lpfnWndProc = window_proc, .lpszClassName = L"D3D11Triangle"};
    if (!RegisterClassW(&wc)) return 11;
    HWND window = CreateWindowExW(0, wc.lpszClassName, L"Direct3D 11", WS_OVERLAPPEDWINDOW | WS_VISIBLE,
                                  CW_USEDEFAULT, CW_USEDEFAULT, Width, Height, NULL, NULL, NULL, NULL);
    if (!window) return 12;
    int result = 14;
    if (SUCCEEDED(create_device(window))) {
        result = 15;
        if (InvalidateRect(window, NULL, FALSE)) {
            MSG msg;
            BOOL status;
            while ((status = GetMessageW(&msg, NULL, 0, 0)) > 0) DispatchMessageW(&msg);
            result = status < 0 ? 16 : (int)msg.wParam;
        }
    }
    release_device();
    return result;
}
