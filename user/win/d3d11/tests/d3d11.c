// D3D11 device, buffer, shader and context binding contracts, and the vertex
// ranges of indexed draws to a hidden window's swap chain. Nothing is presented.
#include <limits.h>
#include "test.h"
#include "shaders.inc" // Unmodified FXC blobs: colorVertex, colorPixel.

typedef struct { float position[4], color[4]; } Vertex;

static const D3D_FEATURE_LEVEL wanted = D3D_FEATURE_LEVEL_11_0;
static ID3D11Device *device;
static ID3D11DeviceContext *context;
static ID3D11Buffer *buffer;
static ID3D11VertexShader *vertexShader;
static ID3D11PixelShader *pixelShader;
static ID3D11InputLayout *layout;

static HRESULT create(IDXGIAdapter *adapter, D3D_DRIVER_TYPE type, UINT sdk)
{
    D3D_FEATURE_LEVEL level = 0;
    HRESULT hr = D3D11CreateDevice(adapter, type, NULL, 0, &wanted, 1, sdk, &device, &level, &context);
    return hr == S_OK && level != wanted ? E_UNEXPECTED : hr;
}

static int devices(void)
{
    IDXGIFactory1 *factory = NULL;
    IDXGIAdapter *adapter = NULL;
    CHECK(CreateDXGIFactory1(&IID_IDXGIFactory1, (void **)&factory) == S_OK);
    CHECK(IDXGIFactory1_EnumAdapters(factory, 0, &adapter) == S_OK);

    CHECK(create(NULL, D3D_DRIVER_TYPE_HARDWARE, D3D11_SDK_VERSION - 1) == E_INVALIDARG && !device && !context);
    // An explicit adapter requires the unknown driver type, and the reverse.
    CHECK(create(NULL, D3D_DRIVER_TYPE_UNKNOWN, D3D11_SDK_VERSION) == E_INVALIDARG && !device && !context);
    CHECK(create(adapter, D3D_DRIVER_TYPE_HARDWARE, D3D11_SDK_VERSION) == E_INVALIDARG && !device && !context);

    CHECK(create(adapter, D3D_DRIVER_TYPE_UNKNOWN, D3D11_SDK_VERSION) == S_OK && device && context);
    ID3D11DeviceContext_Release(context);
    CHECK(ID3D11Device_Release(device) == 0);
    device = NULL;
    context = NULL;
    IDXGIAdapter_Release(adapter);
    IDXGIFactory1_Release(factory);

    CHECK(create(NULL, D3D_DRIVER_TYPE_HARDWARE, D3D11_SDK_VERSION) == S_OK && device && context);
    CHECK(ID3D11Device_GetFeatureLevel(device) == wanted);
    CHECK(ID3D11DeviceContext_GetType(context) == D3D11_DEVICE_CONTEXT_IMMEDIATE);
    ID3D11DeviceContext *immediate = NULL;
    ID3D11Device_GetImmediateContext(device, &immediate);
    CHECK(immediate == context);
    ID3D11DeviceContext_Release(immediate);
    ID3D11Device *owner = NULL;
    ID3D11DeviceContext_GetDevice(context, &owner);
    CHECK(owner == device);
    ID3D11Device_Release(owner);
    return 0;
}

static int buffers(void)
{
    static const Vertex vertices[3] = {
        {{0.f, .5f, .5f, 1.f}, {1.f, 0.f, 0.f, 1.f}},
        {{.5f, -.5f, .5f, 1.f}, {0.f, 1.f, 0.f, 1.f}},
        {{-.5f, -.5f, .5f, 1.f}, {0.f, 0.f, 1.f, 1.f}},
    };
    const D3D11_SUBRESOURCE_DATA initial = {.pSysMem = vertices};
    const D3D11_BUFFER_DESC desc = {.ByteWidth = sizeof vertices, .Usage = D3D11_USAGE_IMMUTABLE,
                                    .BindFlags = D3D11_BIND_VERTEX_BUFFER};
    ID3D11Buffer *none = NULL;
    CHECK(ID3D11Device_CreateBuffer(device, &desc, NULL, &none) == E_INVALIDARG && !none);
    D3D11_BUFFER_DESC bad = desc;
    bad.ByteWidth = 0;
    CHECK(ID3D11Device_CreateBuffer(device, &bad, &initial, &none) == E_INVALIDARG && !none);
    bad = desc;
    bad.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    CHECK(ID3D11Device_CreateBuffer(device, &bad, &initial, &none) == E_INVALIDARG && !none);
    CHECK(ID3D11Device_CreateBuffer(device, &desc, &initial, NULL) == S_FALSE); // Validation only.

    CHECK(ID3D11Device_CreateBuffer(device, &desc, &initial, &buffer) == S_OK && buffer);
    D3D11_BUFFER_DESC actual = {.ByteWidth = 1, .MiscFlags = 1, .StructureByteStride = 1};
    ID3D11Buffer_GetDesc(buffer, &actual);
    CHECK(actual.ByteWidth == desc.ByteWidth && actual.Usage == desc.Usage && actual.BindFlags == desc.BindFlags);
    CHECK(!actual.CPUAccessFlags && !actual.MiscFlags && !actual.StructureByteStride);
    D3D11_RESOURCE_DIMENSION dimension = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    ID3D11Buffer_GetType(buffer, &dimension);
    CHECK(dimension == D3D11_RESOURCE_DIMENSION_BUFFER);

    ID3D11Resource *resource = NULL;
    CHECK(ID3D11Buffer_QueryInterface(buffer, &IID_ID3D11Resource, (void **)&resource) == S_OK && resource);
    D3D11_MAPPED_SUBRESOURCE mapped;
    CHECK(ID3D11DeviceContext_Map(context, resource, 0, D3D11_MAP_READ, 0, &mapped) == E_INVALIDARG);
    ID3D11Resource_Release(resource);
    void *wrong = buffer;
    CHECK(ID3D11Buffer_QueryInterface(buffer, &IID_ID3D11Texture2D, &wrong) == E_NOINTERFACE && !wrong);
    ID3D11Device *owner = NULL;
    ID3D11Buffer_GetDevice(buffer, &owner);
    CHECK(owner == device);
    ID3D11Device_Release(owner);
    return 0;
}

static int shaders(void)
{
    ID3D11VertexShader *noVertex = NULL;
    ID3D11PixelShader *noPixel = NULL;
    // Wrong stage, truncated container, missing DXBC signature.
    CHECK(ID3D11Device_CreateVertexShader(device, colorPixel, sizeof colorPixel, NULL, &noVertex) == E_INVALIDARG);
    CHECK(ID3D11Device_CreatePixelShader(device, colorVertex, sizeof colorVertex, NULL, &noPixel) == E_INVALIDARG);
    CHECK(ID3D11Device_CreateVertexShader(device, colorVertex, sizeof colorVertex - 1, NULL, &noVertex) == E_INVALIDARG);
    CHECK(ID3D11Device_CreatePixelShader(device, colorPixel + 4, sizeof colorPixel - 4, NULL, &noPixel) == E_INVALIDARG);
    CHECK(!noVertex && !noPixel);

    CHECK(ID3D11Device_CreateVertexShader(device, colorVertex, sizeof colorVertex, NULL, &vertexShader) == S_OK);
    CHECK(ID3D11Device_CreatePixelShader(device, colorPixel, sizeof colorPixel, NULL, &pixelShader) == S_OK);
    CHECK(vertexShader && pixelShader);

    static const D3D11_INPUT_ELEMENT_DESC elements[] = {
        {"SV_POSITION", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(Vertex, position),
         D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"COLOR", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(Vertex, color),
         D3D11_INPUT_PER_VERTEX_DATA, 0},
    };
    // The shader also reads COLOR, so the first element alone is incomplete.
    CHECK(ID3D11Device_CreateInputLayout(device, elements, 1, colorVertex, sizeof colorVertex, &layout) == E_INVALIDARG);
    CHECK(!layout);
    CHECK(ID3D11Device_CreateInputLayout(device, elements, 2, colorVertex, sizeof colorVertex, &layout) == S_OK);
    CHECK(layout);
    return 0;
}

// Every getter must return exactly these objects; NULL means unbound.
static int bound(ID3D11Buffer *b, ID3D11VertexShader *vs, ID3D11PixelShader *ps, ID3D11InputLayout *il)
{
    ID3D11Buffer *gotBuffer = NULL;
    ID3D11VertexShader *gotVertex = NULL;
    ID3D11PixelShader *gotPixel = NULL;
    ID3D11InputLayout *gotLayout = NULL;
    UINT stride = 1, offset = 1;
    ID3D11DeviceContext_IAGetVertexBuffers(context, 0, 1, &gotBuffer, &stride, &offset);
    ID3D11DeviceContext_VSGetShader(context, &gotVertex, NULL, NULL);
    ID3D11DeviceContext_PSGetShader(context, &gotPixel, NULL, NULL);
    ID3D11DeviceContext_IAGetInputLayout(context, &gotLayout);
    CHECK(gotBuffer == b && gotVertex == vs && gotPixel == ps && gotLayout == il);
    CHECK(stride == (b ? sizeof(Vertex) : 0) && offset == (b ? sizeof(Vertex) : 0));
    if (gotBuffer) {
        D3D11_BUFFER_DESC desc = {0};
        ID3D11Buffer_GetDesc(gotBuffer, &desc);
        CHECK(desc.ByteWidth == 3 * sizeof(Vertex));
        ID3D11Buffer_Release(gotBuffer);
    }
    if (gotVertex) ID3D11VertexShader_Release(gotVertex);
    if (gotPixel) ID3D11PixelShader_Release(gotPixel);
    if (gotLayout) ID3D11InputLayout_Release(gotLayout);
    return 0;
}

static int bindings(void)
{
    RUN(bound(NULL, NULL, NULL, NULL));
    const UINT stride = sizeof(Vertex), offset = sizeof(Vertex);
    ID3D11DeviceContext_IASetVertexBuffers(context, 0, 1, &buffer, &stride, &offset);
    ID3D11DeviceContext_IASetInputLayout(context, layout);
    ID3D11DeviceContext_IASetPrimitiveTopology(context, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ID3D11DeviceContext_VSSetShader(context, vertexShader, NULL, 0);
    ID3D11DeviceContext_PSSetShader(context, pixelShader, NULL, 0);
    D3D11_PRIMITIVE_TOPOLOGY topology = D3D11_PRIMITIVE_TOPOLOGY_UNDEFINED;
    ID3D11DeviceContext_IAGetPrimitiveTopology(context, &topology);
    CHECK(topology == D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    RUN(bound(buffer, vertexShader, pixelShader, layout));

    // Bindings alone keep the objects alive. Repeat to catch a getter that forgets AddRef.
    ID3D11Buffer_Release(buffer);
    ID3D11VertexShader_Release(vertexShader);
    ID3D11PixelShader_Release(pixelShader);
    ID3D11InputLayout_Release(layout);
    RUN(bound(buffer, vertexShader, pixelShader, layout));
    RUN(bound(buffer, vertexShader, pixelShader, layout));

    ID3D11DeviceContext_ClearState(context);
    RUN(bound(NULL, NULL, NULL, NULL));
    ID3D11DeviceContext_IAGetPrimitiveTopology(context, &topology);
    CHECK(topology == D3D11_PRIMITIVE_TOPOLOGY_UNDEFINED);
    return 0;
}

enum {
    List = D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST, Strip = D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP,
    R16 = DXGI_FORMAT_R16_UINT, R32 = DXGI_FORMAT_R32_UINT
};

typedef struct {
    int topology, format;
    UINT count, first;
    INT base;
    UINT skipped;      // Indices before the bound index buffer offset.
    UINT vertexOffset; // In bytes.
    HRESULT reason;    // GetDeviceRemovedReason after the draw.
} IndexedDraw;

// One indexed draw on a new device with the three vertices of buffers().
static int indexed_draw(HWND window, const IndexedDraw *draw)
{
    static const UINT16 shorts[] = {0, 1, 2, 0xffff, 2, 1, 0, 3, 4, 5, 6};
    static const UINT32 longs[] = {0, 1, 2, 0xffffffff, 2, 1, 0, 3, 4, 5, 6};
    CHECK(create(NULL, D3D_DRIVER_TYPE_HARDWARE, D3D11_SDK_VERSION) == S_OK);
    RUN(buffers());
    RUN(shaders());

    IDXGIFactory1 *factory = NULL;
    IDXGISwapChain *chain = NULL;
    ID3D11Texture2D *back = NULL;
    ID3D11RenderTargetView *target = NULL;
    DXGI_SWAP_CHAIN_DESC chainDesc = {
        .BufferDesc = {.Width = 320, .Height = 200, .Format = DXGI_FORMAT_B8G8R8A8_UNORM},
        .SampleDesc = {.Count = 1}, .BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT, .BufferCount = 1,
        .OutputWindow = window, .Windowed = TRUE, .SwapEffect = DXGI_SWAP_EFFECT_DISCARD};
    CHECK(CreateDXGIFactory1(&IID_IDXGIFactory1, (void **)&factory) == S_OK);
    CHECK(IDXGIFactory1_CreateSwapChain(factory, (IUnknown *)device, &chainDesc, &chain) == S_OK && chain);
    CHECK(IDXGISwapChain_GetBuffer(chain, 0, &IID_ID3D11Texture2D, (void **)&back) == S_OK && back);
    CHECK(ID3D11Device_CreateRenderTargetView(device, (ID3D11Resource *)back, NULL, &target) == S_OK && target);
    ID3D11Texture2D_Release(back);

    const BOOL wide = draw->format == R32;
    ID3D11Buffer *indices = NULL;
    const D3D11_BUFFER_DESC desc = {.ByteWidth = wide ? sizeof longs : sizeof shorts,
                                    .Usage = D3D11_USAGE_IMMUTABLE, .BindFlags = D3D11_BIND_INDEX_BUFFER};
    const D3D11_SUBRESOURCE_DATA initial = {.pSysMem = wide ? (const void *)longs : shorts};
    CHECK(ID3D11Device_CreateBuffer(device, &desc, &initial, &indices) == S_OK && indices);

    static const FLOAT color[4] = {0.f, 0.f, 0.f, 1.f};
    const D3D11_VIEWPORT viewport = {0.f, 0.f, 320.f, 200.f, 0.f, 1.f};
    const UINT stride = sizeof(Vertex);
    ID3D11DeviceContext_OMSetRenderTargets(context, 1, &target, NULL);
    ID3D11DeviceContext_ClearRenderTargetView(context, target, color);
    ID3D11DeviceContext_RSSetViewports(context, 1, &viewport);
    ID3D11DeviceContext_IASetInputLayout(context, layout);
    ID3D11DeviceContext_IASetVertexBuffers(context, 0, 1, &buffer, &stride, &draw->vertexOffset);
    ID3D11DeviceContext_IASetIndexBuffer(context, indices, (DXGI_FORMAT)draw->format, draw->skipped * (wide ? 4 : 2));
    ID3D11DeviceContext_IASetPrimitiveTopology(context, (D3D11_PRIMITIVE_TOPOLOGY)draw->topology);
    ID3D11DeviceContext_VSSetShader(context, vertexShader, NULL, 0);
    ID3D11DeviceContext_PSSetShader(context, pixelShader, NULL, 0);
    CHECK(ID3D11Device_GetDeviceRemovedReason(device) == S_OK);
    ID3D11DeviceContext_DrawIndexed(context, draw->count, draw->first, draw->base);
    CHECK(ID3D11Device_GetDeviceRemovedReason(device) == draw->reason);

    ID3D11DeviceContext_ClearState(context);
    CHECK(ID3D11Buffer_Release(indices) == 0);
    CHECK(ID3D11Buffer_Release(buffer) == 0);
    CHECK(ID3D11InputLayout_Release(layout) == 0);
    CHECK(ID3D11PixelShader_Release(pixelShader) == 0);
    CHECK(ID3D11VertexShader_Release(vertexShader) == 0);
    CHECK(ID3D11RenderTargetView_Release(target) == 0);
    CHECK(IDXGISwapChain_Release(chain) == 0);
    CHECK(IDXGIFactory1_Release(factory) == 0);
    ID3D11DeviceContext_Release(context);
    CHECK(ID3D11Device_Release(device) == 0);
    return 0;
}

static int indexed_draws(void)
{
    static const IndexedDraw draws[] = {
        {List, R16, 3, 0, 0, 0, 0, S_OK},
        {List, R32, 3, 4, 0, 0, 0, S_OK},
        {List, R16, 3, 8, -4, 0, 0, S_OK}, // Indices 4, 5, 6 reach vertices 0, 1, 2.
        {List, R32, 3, 4, -4, 4, 0, S_OK}, // The same, through the buffer offset.
        {Strip, R16, 7, 0, 0, 0, 0, S_OK}, // Two strips with a cut between them.
        {Strip, R32, 7, 0, 0, 0, 0, S_OK},
        // Only the last vertex of each draw is out of range.
        {List, R16, 3, 5, 0, 0, 0, DXGI_ERROR_INVALID_CALL},
        {List, R32, 3, 1, 0, 4, 0, DXGI_ERROR_INVALID_CALL},
        {Strip, R16, 5, 3, 0, 0, 0, DXGI_ERROR_INVALID_CALL},
        {List, R16, 3, 0, 1, 0, 0, DXGI_ERROR_INVALID_CALL},
        {List, R16, 3, 0, 0, 0, sizeof(Vertex), DXGI_ERROR_INVALID_CALL},
        // Vertices below zero.
        {List, R16, 3, 4, -1, 0, 0, DXGI_ERROR_INVALID_CALL},
        {List, R32, 3, 0, INT_MIN, 0, 0, DXGI_ERROR_INVALID_CALL},
        // Lists have no cuts, and the sum does not wrap to vertex zero.
        {List, R16, 1, 3, 0, 0, 0, DXGI_ERROR_INVALID_CALL},
        {List, R32, 1, 3, 1, 0, 0, DXGI_ERROR_INVALID_CALL},
    };
    const WNDCLASSW class = {.lpfnWndProc = DefWindowProcW, .lpszClassName = L"D3D11Test"};
    CHECK(RegisterClassW(&class));
    // USER32 makes no system call for a window that is never shown.
    HWND window = CreateWindowExW(0, class.lpszClassName, L"", WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT,
                                  320, 200, NULL, NULL, NULL, NULL);
    CHECK(window);
    for (UINT i = 0; i < ARRAYSIZE(draws); ++i) RUN(indexed_draw(window, &draws[i]));
    CHECK(DestroyWindow(window));
    return 0;
}

int WINAPI TestMain(unsigned argument)
{
    (void)argument;
    RUN(devices());
    RUN(buffers());
    RUN(shaders());
    RUN(bindings());
    // Every child is gone, so the device's last public reference is ours.
    ID3D11DeviceContext_Release(context);
    CHECK(ID3D11Device_Release(device) == 0);
    RUN(indexed_draws());
    return 0;
}
