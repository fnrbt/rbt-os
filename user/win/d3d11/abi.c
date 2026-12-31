// Win64 COM boundary of d3d11.dll: vtables, argument thunks and static data.
// Behaviour lives in the F# modules; see D3d11.fs for the Core* functions.
#define CONST_VTABLE
#define COBJMACROS
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11.h>
#include <stddef.h>
#include <stdint.h>
#include "../d3d9/rbt_gpu_direct.h"

int _fltused;
__declspec(dllimport) BOOL WINAPI RbtSubmitGpu(HWND, const uint32_t *, UINT);

// Process-private direct GPU capability block bound by RBT-OS loader (NULL on legacy path).
struct RbtDirectGpuDesc *g_rbtDirectGpu = NULL;
__attribute__((used))
const struct RbtDirectGpuAnchor rbtDirectGpuAnchor = {
    RBT_DIRECT_GPU_ANCHOR_MAGIC,
    &g_rbtDirectGpu
};

// --- data layout, mirrored by D3dMemory.fs ----------------------------------

struct Object {
    const void *vtable, *dxgi;
    uint32_t kind, refs, binds, flags;
    uint64_t gpu, data;
    uint32_t size, dirty;
    uint64_t link;
    uint32_t desc[18];
    uint32_t extra, unused[5];
};
_Static_assert(offsetof(struct Object, kind) == 16 && offsetof(struct Object, gpu) == 32 &&
               offsetof(struct Object, size) == 48 && offsetof(struct Object, link) == 56 &&
               offsetof(struct Object, desc) == 64 && offsetof(struct Object, extra) == 136 &&
               sizeof(struct Object) == 160, "D3dMemory.fs object layout");

static _Alignas(16) struct State {
    uint64_t handle;
    IDXGIAdapter *adapter;
    IDXGIFactory *factory;
    struct Object *device, *context, *chain, *pass;
    uint32_t removed, commands, stream_bytes, payload_bytes, grants, next_pipeline;
    uint32_t flags, level, reserved, topology;
    uint64_t vertex_shader, pixel_shader, layout, target, index_buffer;
    uint32_t index_format, index_offset, viewports, scissors, sample_mask, stencil_ref;
    uint64_t vtables, interfaces;
    uint32_t blend[4];
    struct { uint64_t buffer; uint32_t stride, offset; } vertex[32];
    uint32_t viewport[16][6], scissor[16][4], grant_bytes[256];
    struct { uint64_t gpu, key[3]; uint32_t topology, unused, stride[16], pad[2]; } pipelines[32];
    struct Object objects[128];
    BYTE stream[32768], payload[32768], frame[32768], arena[196608];
} state;
#define AT(field, offset) _Static_assert(offsetof(struct State, field) == offset, "D3dMemory.fs " #field)
AT(adapter, 8); AT(factory, 16); AT(device, 24); AT(context, 32); AT(chain, 40); AT(pass, 48);
AT(removed, 56); AT(next_pipeline, 76); AT(flags, 80); AT(level, 84); AT(topology, 92);
AT(vertex_shader, 96); AT(pixel_shader, 104); AT(layout, 112); AT(target, 120); AT(index_buffer, 128);
AT(index_format, 136); AT(viewports, 144); AT(sample_mask, 152); AT(vtables, 160); AT(interfaces, 168);
AT(blend, 176); AT(vertex, 192); AT(viewport, 704); AT(scissor, 1088); AT(grant_bytes, 1344);
AT(pipelines, 2368); AT(objects, 5952); AT(stream, 26432); AT(payload, 59200); AT(frame, 91968);
AT(arena, 124736);
#undef AT

enum { Device = 1, Context, Chain, Texture, View, Buffer, Layout, VertexShader, PixelShader };

#define S ((int64_t)(uintptr_t)&state)
#define P(pointer) ((int64_t)(uintptr_t)(pointer))
#define U(value) ((int64_t)(UINT)(value))
#define FIELD(name) ((int64_t)offsetof(struct State, name))
// Win64 callers pass arguments in fixed registers and clean up the stack, so
// one function that ignores its arguments can fill slots of any signature.
#define ANY(function) ((void *)(function))

enum Status {
    NotFound = (int)0x887A0002, Unavailable = (int)0x887A0022, NotSupported = (int)0x887A0004
};

// --- F# ---------------------------------------------------------------------

int CoreCreateDevice(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t,
                     int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreCreateSwapChain(int64_t, int64_t, int64_t, int64_t);
int CoreQuery(int64_t, int64_t, int64_t, int64_t);
int CoreAddRef(int64_t, int64_t);
int CoreRelease(int64_t, int64_t);
void CoreGive(int64_t, int64_t, int64_t);
void CoreZero(int64_t, int64_t);
int CoreCreateBuffer(int64_t, int64_t, int64_t, int64_t);
int CoreCreateView(int64_t, int64_t, int64_t, int64_t);
int CoreCreateLayout(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreCreateShader(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreFormatSupport(int64_t, int64_t);
int CoreMultisampleLevels(int64_t, int64_t, int64_t);
int CoreFeatureSupport(int64_t, int64_t, int64_t);
void CoreDescribe(int64_t, int64_t);
void CoreUnsupported(int64_t);
void CoreSetObject(int64_t, int64_t, int64_t, int64_t);
void CoreSetVertexBuffers(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreGetVertexBuffers(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreSetIndexBuffer(int64_t, int64_t, int64_t, int64_t);
void CoreGetIndexBuffer(int64_t, int64_t, int64_t, int64_t);
void CoreSetTopology(int64_t, int64_t);
void CoreSetTargets(int64_t, int64_t, int64_t, int64_t);
void CoreGetTargets(int64_t, int64_t, int64_t, int64_t);
void CoreSetBlend(int64_t, int64_t, int64_t, int64_t);
void CoreGetBlend(int64_t, int64_t, int64_t, int64_t);
void CoreSetDepthState(int64_t, int64_t, int64_t);
void CoreGetDepthState(int64_t, int64_t, int64_t);
void CoreSetViewports(int64_t, int64_t, int64_t);
void CoreGetViewports(int64_t, int64_t, int64_t);
void CoreSetScissors(int64_t, int64_t, int64_t);
void CoreGetScissors(int64_t, int64_t, int64_t);
int CoreMap(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreUnmap(int64_t, int64_t, int64_t);
void CoreUpdate(int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreClearTarget(int64_t, int64_t, int64_t);
void CoreClearState(int64_t);
void CoreDraw(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CorePresent(int64_t, int64_t, int64_t, int64_t);
int CoreGetBuffer(int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreResize(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);

// Imported by F# as win64:RbtD3d11*.
int64_t RbtD3d11IsWindow(int64_t window) { return IsWindow((HWND)(uintptr_t)window) != 0; }
int64_t RbtD3d11Submit(int64_t window, int64_t frame, int64_t bytes)
{
    struct RbtDirectGpuDesc *desc = rbtGpuDirectValid(g_rbtDirectGpu);
    if (desc && frame && bytes >= 28) {
        const uint32_t *hdr = (const uint32_t *)(uintptr_t)frame;
        return rbtGpuDirectSubmitBatch(desc, hdr, (uint32_t)bytes, hdr[3]) != 0;
    }
    return RbtSubmitGpu((HWND)(uintptr_t)window, (const uint32_t *)(uintptr_t)frame, (UINT)bytes) != 0;
}
int64_t RbtD3d11DmaAlloc(int64_t bytes)
{
    return (int64_t)(uintptr_t)rbtGpuDirectDmaAlloc(g_rbtDirectGpu, (uint64_t)bytes, 64);
}
int64_t RbtD3d11DmaUploadBuf(int64_t gpuHandle, int64_t cpuPtr, int64_t bytes)
{
    struct RbtDirectGpuDesc *desc = rbtGpuDirectValid(g_rbtDirectGpu);
    if (!desc || !gpuHandle || !cpuPtr || bytes <= 0) return 0;
    const uint64_t gpuVa = rbtGpuDirectDmaGpuVa(desc, (const void *)(uintptr_t)cpuPtr);
    if (!gpuVa) return 0;
    return rbtGpuDirectEmitDmaBuf(desc, (uint64_t)gpuHandle, gpuVa, 0, (uint64_t)bytes) != 0;
}
int64_t RbtD3d11DirectCacheLookup(int64_t keyA, int64_t keyB, int64_t keyC)
{
    return (int64_t)rbtGpuDirectCacheLookup(g_rbtDirectGpu, (uint64_t)keyA, (uint64_t)keyB, (uint64_t)keyC);
}
void RbtD3d11DirectCacheInsert(int64_t keyA, int64_t keyB, int64_t keyC, int64_t slotPlusOne)
{
    (void)rbtGpuDirectCacheInsert(g_rbtDirectGpu, (uint64_t)keyA, (uint64_t)keyB, (uint64_t)keyC,
                                  (uint64_t)slotPlusOne);
}

// --- shared slots -----------------------------------------------------------

static HRESULT WINAPI query(void *self, REFIID iid, void **out) { return CoreQuery(S, P(self), P(iid), P(out)); }
static ULONG WINAPI addRef(void *self) { return (ULONG)CoreAddRef(S, P(self)); }
static ULONG WINAPI release(void *self) { return (ULONG)CoreRelease(S, P(self)); }
static void WINAPI getDevice(void *, ID3D11Device **out) { CoreGive(S, P(state.device), P(out)); }

static HRESULT WINAPI notImplemented(void) { return E_NOTIMPL; }
// There is no private data store: storing fails, so nothing is ever found.
static HRESULT WINAPI getPrivateData(void *, REFGUID, UINT *size, void *)
{
    CoreZero(P(size), sizeof *size);
    return NotFound;
}
#define PRIVATE_DATA \
    .GetPrivateData = ANY(getPrivateData), .SetPrivateData = ANY(notImplemented), \
    .SetPrivateDataInterface = ANY(notImplemented)
#define UNKNOWN .QueryInterface = ANY(query), .AddRef = ANY(addRef), .Release = ANY(release)
#define CHILD UNKNOWN, .GetDevice = ANY(getDevice), PRIVATE_DATA

static void WINAPI setPriority(void *self, UINT value) { ((struct Object *)self)->extra = value; }
static UINT WINAPI getPriority(void *self) { return ((struct Object *)self)->extra; }
static void WINAPI bufferType(void *, D3D11_RESOURCE_DIMENSION *out) { *out = D3D11_RESOURCE_DIMENSION_BUFFER; }
static void WINAPI textureType(void *, D3D11_RESOURCE_DIMENSION *out) { *out = D3D11_RESOURCE_DIMENSION_TEXTURE2D; }
static void WINAPI describe(void *self, void *out) { CoreDescribe(P(self), P(out)); }
static void WINAPI viewResource(void *self, ID3D11Resource **out)
{
    CoreGive(S, (int64_t)((struct Object *)self)->link, P(out));
}

static const ID3D11BufferVtbl bufferMethods = {
    CHILD, .GetType = ANY(bufferType), .SetEvictionPriority = ANY(setPriority),
    .GetEvictionPriority = ANY(getPriority), .GetDesc = ANY(describe),
};
static const ID3D11Texture2DVtbl textureMethods = {
    CHILD, .GetType = ANY(textureType), .SetEvictionPriority = ANY(setPriority),
    .GetEvictionPriority = ANY(getPriority), .GetDesc = ANY(describe),
};
static const ID3D11RenderTargetViewVtbl viewMethods = {
    CHILD, .GetResource = ANY(viewResource), .GetDesc = ANY(describe),
};
static const ID3D11InputLayoutVtbl layoutMethods = {CHILD};
static const ID3D11VertexShaderVtbl vertexShaderMethods = {CHILD};
static const ID3D11PixelShaderVtbl pixelShaderMethods = {CHILD};

// --- ID3D11Device -----------------------------------------------------------

static HRESULT WINAPI createBuffer(ID3D11Device *, const D3D11_BUFFER_DESC *desc,
                                   const D3D11_SUBRESOURCE_DATA *data, ID3D11Buffer **out)
{
    return CoreCreateBuffer(S, P(desc), P(data), P(out));
}

static HRESULT WINAPI createView(ID3D11Device *, ID3D11Resource *resource,
                                 const D3D11_RENDER_TARGET_VIEW_DESC *desc, ID3D11RenderTargetView **out)
{
    return CoreCreateView(S, P(resource), P(desc), P(out));
}

static HRESULT WINAPI createLayout(ID3D11Device *, const D3D11_INPUT_ELEMENT_DESC *elements, UINT count,
                                   const void *code, SIZE_T length, ID3D11InputLayout **out)
{
    return CoreCreateLayout(S, P(elements), U(count), P(code), (int64_t)length, P(out));
}

static HRESULT WINAPI createVertexShader(ID3D11Device *, const void *code, SIZE_T length,
                                         ID3D11ClassLinkage *linkage, ID3D11VertexShader **out)
{
    return CoreCreateShader(S, VertexShader, P(code), (int64_t)length, P(linkage), P(out));
}

static HRESULT WINAPI createPixelShader(ID3D11Device *, const void *code, SIZE_T length,
                                        ID3D11ClassLinkage *linkage, ID3D11PixelShader **out)
{
    return CoreCreateShader(S, PixelShader, P(code), (int64_t)length, P(linkage), P(out));
}

static HRESULT WINAPI formatSupport(ID3D11Device *, DXGI_FORMAT format, UINT *out)
{
    return CoreFormatSupport(U(format), P(out));
}

static HRESULT WINAPI multisampleLevels(ID3D11Device *, DXGI_FORMAT format, UINT count, UINT *out)
{
    return CoreMultisampleLevels(U(format), U(count), P(out));
}

static void WINAPI counterInfo(ID3D11Device *, D3D11_COUNTER_INFO *out) { CoreZero(P(out), sizeof *out); }

static HRESULT WINAPI featureSupport(ID3D11Device *, D3D11_FEATURE feature, void *data, UINT size)
{
    return CoreFeatureSupport(U(feature), P(data), U(size));
}

static D3D_FEATURE_LEVEL WINAPI featureLevel(ID3D11Device *) { return (D3D_FEATURE_LEVEL)state.level; }
static UINT WINAPI creationFlags(ID3D11Device *) { return state.flags; }
static HRESULT WINAPI removedReason(ID3D11Device *) { return (HRESULT)state.removed; }
static void WINAPI getContext(ID3D11Device *, ID3D11DeviceContext **out) { CoreGive(S, P(state.context), P(out)); }
// Raising structured exceptions is not supported; the default mode raises none.
static HRESULT WINAPI setExceptionMode(ID3D11Device *, UINT flags) { return flags ? E_NOTIMPL : S_OK; }
static UINT WINAPI getExceptionMode(ID3D11Device *) { return 0; }

static const ID3D11DeviceVtbl deviceMethods = {
    UNKNOWN, PRIVATE_DATA,
    .CreateBuffer = createBuffer, .CreateRenderTargetView = createView, .CreateInputLayout = createLayout,
    .CreateVertexShader = createVertexShader, .CreatePixelShader = createPixelShader,
    .CheckFormatSupport = formatSupport, .CheckMultisampleQualityLevels = multisampleLevels,
    .CheckCounterInfo = counterInfo, .CheckFeatureSupport = featureSupport,
    .GetFeatureLevel = featureLevel, .GetCreationFlags = creationFlags,
    .GetDeviceRemovedReason = removedReason, .GetImmediateContext = getContext,
    .SetExceptionMode = setExceptionMode, .GetExceptionMode = getExceptionMode,
    .CreateTexture1D = ANY(notImplemented), .CreateTexture2D = ANY(notImplemented),
    .CreateTexture3D = ANY(notImplemented), .CreateShaderResourceView = ANY(notImplemented),
    .CreateUnorderedAccessView = ANY(notImplemented), .CreateDepthStencilView = ANY(notImplemented),
    .CreateGeometryShader = ANY(notImplemented), .CreateGeometryShaderWithStreamOutput = ANY(notImplemented),
    .CreateHullShader = ANY(notImplemented), .CreateDomainShader = ANY(notImplemented),
    .CreateComputeShader = ANY(notImplemented), .CreateClassLinkage = ANY(notImplemented),
    .CreateBlendState = ANY(notImplemented), .CreateDepthStencilState = ANY(notImplemented),
    .CreateRasterizerState = ANY(notImplemented), .CreateSamplerState = ANY(notImplemented),
    .CreateQuery = ANY(notImplemented), .CreatePredicate = ANY(notImplemented),
    .CreateCounter = ANY(notImplemented), .CreateDeferredContext = ANY(notImplemented),
    .OpenSharedResource = ANY(notImplemented), .CheckCounter = ANY(notImplemented),
};

// --- IDXGIDevice, the device's second interface -----------------------------

#define DEVICE(self) (P(self) - (int64_t)offsetof(struct Object, dxgi))
static HRESULT WINAPI dxgiQuery(IDXGIDevice *self, REFIID iid, void **out)
{
    return CoreQuery(S, DEVICE(self), P(iid), P(out));
}
static ULONG WINAPI dxgiAddRef(IDXGIDevice *self) { return (ULONG)CoreAddRef(S, DEVICE(self)); }
static ULONG WINAPI dxgiRelease(IDXGIDevice *self) { return (ULONG)CoreRelease(S, DEVICE(self)); }

// Objects of dxgi.dll are called from here, never from F#: they may call back.
static HRESULT queryParent(void *object, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    return object ? IUnknown_QueryInterface((IUnknown *)object, iid, out) : NotFound;
}
static HRESULT WINAPI dxgiParent(IDXGIDevice *, REFIID iid, void **out) { return queryParent(state.adapter, iid, out); }
static HRESULT WINAPI dxgiAdapter(IDXGIDevice *, IDXGIAdapter **out)
{
    return queryParent(state.adapter, &IID_IDXGIAdapter, (void **)out);
}

static const IDXGIDeviceVtbl dxgiMethods = {
    .QueryInterface = dxgiQuery, .AddRef = dxgiAddRef, .Release = dxgiRelease, PRIVATE_DATA,
    .GetParent = dxgiParent, .GetAdapter = dxgiAdapter, .CreateSurface = ANY(notImplemented),
    .QueryResourceResidency = ANY(notImplemented), .SetGPUThreadPriority = ANY(notImplemented),
    .GetGPUThreadPriority = ANY(notImplemented),
};

// --- IDXGISwapChain ---------------------------------------------------------

static HRESULT WINAPI chainParent(IDXGISwapChain *, REFIID iid, void **out) { return queryParent(state.factory, iid, out); }
static HRESULT WINAPI chainDevice(IDXGISwapChain *, REFIID iid, void **out)
{
    return CoreQuery(S, P(state.device), P(iid), P(out));
}
static HRESULT WINAPI present(IDXGISwapChain *self, UINT interval, UINT flags)
{
    return CorePresent(S, P(self), U(interval), U(flags));
}
static HRESULT WINAPI getBuffer(IDXGISwapChain *self, UINT index, REFIID iid, void **out)
{
    return CoreGetBuffer(S, P(self), U(index), P(iid), P(out));
}
static HRESULT WINAPI setFullscreen(IDXGISwapChain *, BOOL fullscreen, IDXGIOutput *)
{
    return fullscreen ? Unavailable : S_OK;
}
static HRESULT WINAPI getFullscreen(IDXGISwapChain *, BOOL *fullscreen, IDXGIOutput **output)
{
    CoreZero(P(fullscreen), sizeof *fullscreen);
    CoreZero(P(output), sizeof *output);
    return S_OK;
}
static HRESULT WINAPI chainDesc(IDXGISwapChain *self, DXGI_SWAP_CHAIN_DESC *out)
{
    if (!out) return E_INVALIDARG;
    CoreDescribe(P(self), P(out));
    return S_OK;
}
static HRESULT WINAPI resizeBuffers(IDXGISwapChain *self, UINT count, UINT width, UINT height,
                                    DXGI_FORMAT format, UINT flags)
{
    return CoreResize(S, P(self), U(count), U(width), U(height), U(format), U(flags));
}
static HRESULT WINAPI unavailable(void) { return Unavailable; }
static HRESULT WINAPI notSupported(void) { return NotSupported; }
static HRESULT WINAPI presentCount(IDXGISwapChain *self, UINT *out)
{
    if (!out) return E_INVALIDARG;
    *out = ((struct Object *)self)->extra;
    return S_OK;
}

static const IDXGISwapChainVtbl chainMethods = {
    UNKNOWN, PRIVATE_DATA, .GetParent = chainParent, .GetDevice = chainDevice,
    .Present = present, .GetBuffer = getBuffer, .SetFullscreenState = setFullscreen,
    .GetFullscreenState = getFullscreen, .GetDesc = chainDesc, .ResizeBuffers = resizeBuffers,
    .ResizeTarget = ANY(unavailable), .GetContainingOutput = ANY(notSupported),
    .GetFrameStatistics = ANY(notSupported), .GetLastPresentCount = presentCount,
};

// --- ID3D11DeviceContext ----------------------------------------------------

static void WINAPI setVertexShader(ID3D11DeviceContext *, ID3D11VertexShader *shader, ID3D11ClassInstance *const *, UINT)
{
    CoreSetObject(S, FIELD(vertex_shader), VertexShader, P(shader));
}
static void WINAPI setPixelShader(ID3D11DeviceContext *, ID3D11PixelShader *shader, ID3D11ClassInstance *const *, UINT)
{
    CoreSetObject(S, FIELD(pixel_shader), PixelShader, P(shader));
}
static void WINAPI setLayout(ID3D11DeviceContext *, ID3D11InputLayout *layout)
{
    CoreSetObject(S, FIELD(layout), Layout, P(layout));
}
// No class instance can exist, so none is ever bound.
static void WINAPI getVertexShader(ID3D11DeviceContext *, ID3D11VertexShader **out, ID3D11ClassInstance **, UINT *count)
{
    CoreGive(S, (int64_t)state.vertex_shader, P(out));
    CoreZero(P(count), sizeof *count);
}
static void WINAPI getPixelShader(ID3D11DeviceContext *, ID3D11PixelShader **out, ID3D11ClassInstance **, UINT *count)
{
    CoreGive(S, (int64_t)state.pixel_shader, P(out));
    CoreZero(P(count), sizeof *count);
}
static void WINAPI getLayout(ID3D11DeviceContext *, ID3D11InputLayout **out)
{
    CoreGive(S, (int64_t)state.layout, P(out));
}

static void WINAPI setVertexBuffers(ID3D11DeviceContext *, UINT start, UINT count, ID3D11Buffer *const *buffers,
                                    const UINT *strides, const UINT *offsets)
{
    CoreSetVertexBuffers(S, U(start), U(count), P(buffers), P(strides), P(offsets));
}
static void WINAPI getVertexBuffers(ID3D11DeviceContext *, UINT start, UINT count, ID3D11Buffer **buffers,
                                    UINT *strides, UINT *offsets)
{
    CoreGetVertexBuffers(S, U(start), U(count), P(buffers), P(strides), P(offsets));
}
static void WINAPI setIndexBuffer(ID3D11DeviceContext *, ID3D11Buffer *buffer, DXGI_FORMAT format, UINT offset)
{
    CoreSetIndexBuffer(S, P(buffer), U(format), U(offset));
}
static void WINAPI getIndexBuffer(ID3D11DeviceContext *, ID3D11Buffer **buffer, DXGI_FORMAT *format, UINT *offset)
{
    CoreGetIndexBuffer(S, P(buffer), P(format), P(offset));
}
static void WINAPI setTopology(ID3D11DeviceContext *, D3D11_PRIMITIVE_TOPOLOGY topology) { CoreSetTopology(S, U(topology)); }
static void WINAPI getTopology(ID3D11DeviceContext *, D3D11_PRIMITIVE_TOPOLOGY *out)
{
    *out = (D3D11_PRIMITIVE_TOPOLOGY)state.topology;
}

static void WINAPI setTargets(ID3D11DeviceContext *, UINT count, ID3D11RenderTargetView *const *views,
                              ID3D11DepthStencilView *depth)
{
    CoreSetTargets(S, U(count), P(views), P(depth));
}
static void WINAPI setTargetsAndUavs(ID3D11DeviceContext *, UINT count, ID3D11RenderTargetView *const *views,
                                     ID3D11DepthStencilView *depth, UINT, UINT,
                                     ID3D11UnorderedAccessView *const *, const UINT *)
{
    CoreSetTargets(S, U(count), P(views), P(depth));
}
static void WINAPI getTargets(ID3D11DeviceContext *, UINT count, ID3D11RenderTargetView **views,
                              ID3D11DepthStencilView **depth)
{
    CoreGetTargets(S, U(count), P(views), P(depth));
}
static void WINAPI getTargetsAndUavs(ID3D11DeviceContext *, UINT count, ID3D11RenderTargetView **views,
                                     ID3D11DepthStencilView **depth, UINT, UINT uavs,
                                     ID3D11UnorderedAccessView **out)
{
    CoreGetTargets(S, U(count), P(views), P(depth));
    CoreZero(P(out), U(uavs) * 8);
}

static void WINAPI setBlend(ID3D11DeviceContext *, ID3D11BlendState *blend, const FLOAT *factor, UINT mask)
{
    CoreSetBlend(S, P(blend), P(factor), U(mask));
}
static void WINAPI getBlend(ID3D11DeviceContext *, ID3D11BlendState **blend, FLOAT *factor, UINT *mask)
{
    CoreGetBlend(S, P(blend), P(factor), P(mask));
}
static void WINAPI setDepthState(ID3D11DeviceContext *, ID3D11DepthStencilState *depth, UINT reference)
{
    CoreSetDepthState(S, P(depth), U(reference));
}
static void WINAPI getDepthState(ID3D11DeviceContext *, ID3D11DepthStencilState **depth, UINT *reference)
{
    CoreGetDepthState(S, P(depth), P(reference));
}
static void WINAPI setViewports(ID3D11DeviceContext *, UINT count, const D3D11_VIEWPORT *viewports)
{
    CoreSetViewports(S, U(count), P(viewports));
}
static void WINAPI getViewports(ID3D11DeviceContext *, UINT *count, D3D11_VIEWPORT *out)
{
    CoreGetViewports(S, P(count), P(out));
}
static void WINAPI setScissors(ID3D11DeviceContext *, UINT count, const D3D11_RECT *rects)
{
    CoreSetScissors(S, U(count), P(rects));
}
static void WINAPI getScissors(ID3D11DeviceContext *, UINT *count, D3D11_RECT *out)
{
    CoreGetScissors(S, P(count), P(out));
}

static HRESULT WINAPI map(ID3D11DeviceContext *, ID3D11Resource *resource, UINT subresource, D3D11_MAP type,
                          UINT flags, D3D11_MAPPED_SUBRESOURCE *out)
{
    return CoreMap(S, P(resource), U(subresource), U(type), U(flags), P(out));
}
static void WINAPI unmap(ID3D11DeviceContext *, ID3D11Resource *resource, UINT subresource)
{
    CoreUnmap(S, P(resource), U(subresource));
}
static void WINAPI update(ID3D11DeviceContext *, ID3D11Resource *resource, UINT subresource, const D3D11_BOX *box,
                          const void *source, UINT, UINT)
{
    CoreUpdate(S, P(resource), U(subresource), P(box), P(source));
}
static void WINAPI clearTarget(ID3D11DeviceContext *, ID3D11RenderTargetView *view, const FLOAT *color)
{
    CoreClearTarget(S, P(view), P(color));
}

static void WINAPI draw(ID3D11DeviceContext *, UINT count, UINT first)
{
    CoreDraw(S, 0, U(count), 1, U(first), 0, 0);
}
static void WINAPI drawIndexed(ID3D11DeviceContext *, UINT count, UINT first, INT base)
{
    CoreDraw(S, 1, U(count), 1, U(first), base, 0);
}
static void WINAPI drawInstanced(ID3D11DeviceContext *, UINT count, UINT instances, UINT first, UINT firstInstance)
{
    CoreDraw(S, 0, U(count), U(instances), U(first), 0, U(firstInstance));
}
static void WINAPI drawIndexedInstanced(ID3D11DeviceContext *, UINT count, UINT instances, UINT first, INT base,
                                        UINT firstInstance)
{
    CoreDraw(S, 1, U(count), U(instances), U(first), base, U(firstInstance));
}

static void WINAPI clearState(ID3D11DeviceContext *) { CoreClearState(S); }
// Work reaches the GPU at Present, and nothing here can observe it earlier.
static void WINAPI flush(ID3D11DeviceContext *) {}
static D3D11_DEVICE_CONTEXT_TYPE WINAPI contextType(ID3D11DeviceContext *) { return D3D11_DEVICE_CONTEXT_IMMEDIATE; }
static UINT WINAPI contextFlags(ID3D11DeviceContext *) { return 0; }

// Setters for objects whose creation always fails: the only value an
// application can hold is null, which is what is bound already.
static void WINAPI bindNothing(void) {}
static void WINAPI getNothing(ID3D11DeviceContext *, UINT, UINT count, void **out) { CoreZero(P(out), U(count) * 8); }
static void WINAPI getNoTargets(ID3D11DeviceContext *, UINT count, void **out) { CoreZero(P(out), U(count) * 8); }
static void WINAPI getNoState(ID3D11DeviceContext *, void **out) { CoreZero(P(out), 8); }
static void WINAPI getNoShader(ID3D11DeviceContext *, void **out, ID3D11ClassInstance **, UINT *count)
{
    CoreZero(P(out), 8);
    CoreZero(P(count), sizeof *count);
}
static void WINAPI getNoPredicate(ID3D11DeviceContext *, ID3D11Predicate **out, BOOL *value)
{
    CoreZero(P(out), 8);
    CoreZero(P(value), sizeof *value);
}
static FLOAT WINAPI getMinLod(ID3D11DeviceContext *, ID3D11Resource *) { return 0.f; }
// Work that cannot be done and cannot be refused: lose the device.
static void WINAPI unsupported(void) { CoreUnsupported(S); }

#define SET_NOTHING(stage) \
    .stage##SetShaderResources = ANY(bindNothing), .stage##SetSamplers = ANY(bindNothing), \
    .stage##SetConstantBuffers = ANY(bindNothing), .stage##GetShaderResources = ANY(getNothing), \
    .stage##GetSamplers = ANY(getNothing), .stage##GetConstantBuffers = ANY(getNothing)
#define NO_STAGE(stage) \
    SET_NOTHING(stage), .stage##SetShader = ANY(bindNothing), .stage##GetShader = ANY(getNoShader)

static const ID3D11DeviceContextVtbl contextMethods = {
    CHILD,
    SET_NOTHING(VS), .VSSetShader = setVertexShader, .VSGetShader = getVertexShader,
    SET_NOTHING(PS), .PSSetShader = setPixelShader, .PSGetShader = getPixelShader,
    NO_STAGE(GS), NO_STAGE(HS), NO_STAGE(DS), NO_STAGE(CS),
    .CSSetUnorderedAccessViews = ANY(bindNothing), .CSGetUnorderedAccessViews = ANY(getNothing),
    .IASetInputLayout = setLayout, .IAGetInputLayout = getLayout,
    .IASetVertexBuffers = setVertexBuffers, .IAGetVertexBuffers = getVertexBuffers,
    .IASetIndexBuffer = setIndexBuffer, .IAGetIndexBuffer = getIndexBuffer,
    .IASetPrimitiveTopology = setTopology, .IAGetPrimitiveTopology = getTopology,
    .OMSetRenderTargets = setTargets, .OMGetRenderTargets = getTargets,
    .OMSetRenderTargetsAndUnorderedAccessViews = setTargetsAndUavs,
    .OMGetRenderTargetsAndUnorderedAccessViews = getTargetsAndUavs,
    .OMSetBlendState = setBlend, .OMGetBlendState = getBlend,
    .OMSetDepthStencilState = setDepthState, .OMGetDepthStencilState = getDepthState,
    .RSSetState = ANY(bindNothing), .RSGetState = ANY(getNoState),
    .RSSetViewports = setViewports, .RSGetViewports = getViewports,
    .RSSetScissorRects = setScissors, .RSGetScissorRects = getScissors,
    .SOSetTargets = ANY(bindNothing), .SOGetTargets = ANY(getNoTargets),
    .SetPredication = ANY(bindNothing), .GetPredication = getNoPredicate,
    .Map = map, .Unmap = unmap, .UpdateSubresource = update, .ClearRenderTargetView = clearTarget,
    .Draw = draw, .DrawIndexed = drawIndexed, .DrawInstanced = drawInstanced,
    .DrawIndexedInstanced = drawIndexedInstanced,
    .ClearState = clearState, .Flush = flush, .GetType = contextType, .GetContextFlags = contextFlags,
    .GetResourceMinLOD = getMinLod,
    .DrawAuto = ANY(unsupported), .DrawIndexedInstancedIndirect = ANY(unsupported),
    .DrawInstancedIndirect = ANY(unsupported), .Dispatch = ANY(unsupported),
    .DispatchIndirect = ANY(unsupported), .CopySubresourceRegion = ANY(unsupported),
    .CopyResource = ANY(unsupported), .CopyStructureCount = ANY(unsupported),
    .ClearUnorderedAccessViewUint = ANY(unsupported), .ClearUnorderedAccessViewFloat = ANY(unsupported),
    .ClearDepthStencilView = ANY(unsupported), .GenerateMips = ANY(unsupported),
    .SetResourceMinLOD = ANY(unsupported), .ResolveSubresource = ANY(unsupported),
    .ExecuteCommandList = ANY(unsupported), .Begin = ANY(unsupported), .End = ANY(unsupported),
    .GetData = ANY(notImplemented), .FinishCommandList = ANY(notImplemented),
};

// --- identity tables --------------------------------------------------------

// Indexed by object kind; the first entry is the device's IDXGIDevice.
static const void *const vtables[] = {
    &dxgiMethods, &deviceMethods, &contextMethods, &chainMethods, &textureMethods,
    &viewMethods, &bufferMethods, &layoutMethods, &vertexShaderMethods, &pixelShaderMethods,
};

struct Interface { const IID *iid; uint32_t kinds, offset; };
_Static_assert(sizeof(struct Interface) == 16, "D3dObjects.fs interface layout");
#define K(kind) (1u << (kind))
#define RESOURCES (K(Texture) | K(Buffer))
#define CHILDREN (RESOURCES | K(Context) | K(View) | K(Layout) | K(VertexShader) | K(PixelShader))
#define DXGI offsetof(struct Object, dxgi)
static const struct Interface interfaces[] = {
    {&IID_IUnknown, K(Device) | K(Chain) | CHILDREN, 0},
    {&IID_ID3D11Device, K(Device), 0},
    {&IID_IDXGIObject, K(Device), DXGI},
    {&IID_IDXGIDevice, K(Device), DXGI},
    {&IID_ID3D11DeviceChild, CHILDREN, 0},
    {&IID_ID3D11DeviceContext, K(Context), 0},
    {&IID_ID3D11Resource, RESOURCES, 0},
    {&IID_ID3D11Texture2D, K(Texture), 0},
    {&IID_ID3D11Buffer, K(Buffer), 0},
    {&IID_ID3D11View, K(View), 0},
    {&IID_ID3D11RenderTargetView, K(View), 0},
    {&IID_ID3D11InputLayout, K(Layout), 0},
    {&IID_ID3D11VertexShader, K(VertexShader), 0},
    {&IID_ID3D11PixelShader, K(PixelShader), 0},
    {&IID_IDXGIObject, K(Chain), 0},
    {&IID_IDXGIDeviceSubObject, K(Chain), 0},
    {&IID_IDXGISwapChain, K(Chain), 0},
    {NULL, 0, 0},
};

// --- exports ----------------------------------------------------------------

HRESULT WINAPI D3D11CreateDeviceAndSwapChain(
    IDXGIAdapter *adapter, D3D_DRIVER_TYPE driver, HMODULE software, UINT flags,
    const D3D_FEATURE_LEVEL *levels, UINT levelCount, UINT sdk, const DXGI_SWAP_CHAIN_DESC *desc,
    IDXGISwapChain **chain, ID3D11Device **device, D3D_FEATURE_LEVEL *level, ID3D11DeviceContext **context)
{
    return CoreCreateDevice(S, P(vtables), P(interfaces), P(adapter), U(driver), P(software), U(flags),
                            P(levels), U(levelCount), U(sdk), P(desc), P(chain), P(device), P(level), P(context));
}

HRESULT WINAPI D3D11CreateDevice(
    IDXGIAdapter *adapter, D3D_DRIVER_TYPE driver, HMODULE software, UINT flags,
    const D3D_FEATURE_LEVEL *levels, UINT levelCount, UINT sdk,
    ID3D11Device **device, D3D_FEATURE_LEVEL *level, ID3D11DeviceContext **context)
{
    return CoreCreateDevice(S, P(vtables), P(interfaces), P(adapter), U(driver), P(software), U(flags),
                            P(levels), U(levelCount), U(sdk), 0, 0, P(device), P(level), P(context));
}

// Private contract with dxgi.dll, which imports this library. It registers its
// static adapter and factory (no references are taken) before returning a
// factory, and forwards IDXGIFactory::CreateSwapChain to the second function.
HRESULT WINAPI RbtD3D11RegisterDxgi(IDXGIAdapter *adapter, IDXGIFactory *factory)
{
    if (!adapter != !factory) return E_INVALIDARG;
    state.adapter = adapter;
    state.factory = factory;
    return S_OK;
}

HRESULT WINAPI RbtD3D11CreateSwapChain(IUnknown *device, const DXGI_SWAP_CHAIN_DESC *desc, IDXGISwapChain **out)
{
    return CoreCreateSwapChain(S, P(device), P(desc), P(out));
}
