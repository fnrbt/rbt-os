// ANGLE-exact D3D11.1 + DXGI 1.2 feature surface, dynamic/staging resource,
// constant-buffer offset slicing, query fence, and zero-copy Present1 test suite.
#define COBJMACROS
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <dxgi1_2.h>
#include <dxgi1_3.h>
#include <d3d11_1.h>
#include <d3d10.h>
#include "../../d3d9/rbt_gpu_direct.h"
#include "shaders.inc"

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { int line_ = (call); if (line_) return line_; } while (0)

int _fltused;

void *memset(void *to, int value, size_t count)
{
    for (size_t i = 0; i < count; ++i) ((unsigned char *)to)[i] = (unsigned char)value;
    return to;
}

void *memcpy(void *to, const void *from, size_t count)
{
    for (size_t i = 0; i < count; ++i) ((unsigned char *)to)[i] = ((const unsigned char *)from)[i];
    return to;
}

typedef struct { float position[4], color[4]; } Vertex;

// --- In-memory DirectGpuContext receiver (0 syscalls, seccomp-clean) --------

static struct {
    uint32_t batchCount;
    uint32_t lastBatchBytes;
    uint32_t lastBatchMagic;
    uint32_t lastBatchRgcsMagic;
    uint32_t lastBatchCommands;
    uint32_t emitCmdCount;
    uint32_t lastCmdOp;
    uint32_t lastCmdFlags;
    uint64_t lastCmdArg0, lastCmdArg1, lastCmdArg2, lastCmdArg3;
    uint32_t presentCount;
    uint64_t lastPresentSurface;
    uint32_t lastPresentW, lastPresentH, lastPresentFlags;
    uint64_t doorbell;
} gpuLog;

static int64_t handleSubmitBatch(int64_t descPtr, int64_t cmdPtr, int64_t cmdBytes, int64_t flags)
{
    struct RbtDirectGpuDesc *d = (struct RbtDirectGpuDesc *)(uintptr_t)descPtr;
    const uint32_t *hdr = (const uint32_t *)(uintptr_t)cmdPtr;
    (void)flags;
    gpuLog.batchCount++;
    gpuLog.lastBatchBytes = (uint32_t)cmdBytes;
    gpuLog.lastBatchMagic = hdr[0];
    const uint32_t grants = hdr[2];
    const uint32_t rgcsOff = 4 + grants;
    gpuLog.lastBatchRgcsMagic = hdr[rgcsOff];
    gpuLog.lastBatchCommands = hdr[rgcsOff + 2];
    d->submitted_cmds++;
    d->last_fence++;
    d->completed_fence = d->last_fence;
    return (int64_t)d->last_fence;
}

static int64_t handleEmitCmd(int64_t descPtr, int64_t opFlags, int64_t a0, int64_t a1, int64_t a2, int64_t a3)
{
    struct RbtDirectGpuDesc *d = (struct RbtDirectGpuDesc *)(uintptr_t)descPtr;
    gpuLog.emitCmdCount++;
    gpuLog.lastCmdOp = (uint32_t)(opFlags & 0xffffffffu);
    gpuLog.lastCmdFlags = (uint32_t)((uint64_t)opFlags >> 32);
    gpuLog.lastCmdArg0 = (uint64_t)a0;
    gpuLog.lastCmdArg1 = (uint64_t)a1;
    gpuLog.lastCmdArg2 = (uint64_t)a2;
    gpuLog.lastCmdArg3 = (uint64_t)a3;
    d->submitted_cmds++;
    return 1;
}

static int64_t handlePresent(int64_t descPtr, int64_t surface, int64_t w, int64_t h, int64_t flags)
{
    struct RbtDirectGpuDesc *d = (struct RbtDirectGpuDesc *)(uintptr_t)descPtr;
    gpuLog.presentCount++;
    gpuLog.lastPresentSurface = (uint64_t)surface;
    gpuLog.lastPresentW = (uint32_t)w;
    gpuLog.lastPresentH = (uint32_t)h;
    gpuLog.lastPresentFlags = (uint32_t)flags;
    d->present_seq++;
    d->present_surface = (uint64_t)surface;
    d->doorbell_count++;
    *(volatile uint64_t *)(uintptr_t)d->doorbell_va = d->present_seq;
    d->last_fence++;
    d->completed_fence = d->last_fence;
    return (int64_t)d->last_fence;
}

// Trampolines bridging rbtc stack-arg ABI ([rsp+8]=arg0, [rsp+16]=arg1, ...) to MS-x64 C handlers.
__attribute__((naked)) static void rboSubmitBatchStub(void)
{
    __asm__ volatile(
        "mov 8(%%rsp), %%rcx\n\t"
        "mov 16(%%rsp), %%rdx\n\t"
        "mov 24(%%rsp), %%r8\n\t"
        "mov 32(%%rsp), %%r9\n\t"
        "sub $40, %%rsp\n\t"
        "call %P0\n\t"
        "add $40, %%rsp\n\t"
        "ret\n\t"
        : : "i"(handleSubmitBatch));
}

__attribute__((naked)) static void rboEmitCmdStub(void)
{
    __asm__ volatile(
        "mov 8(%%rsp), %%rcx\n\t"
        "mov 16(%%rsp), %%rdx\n\t"
        "mov 24(%%rsp), %%r8\n\t"
        "mov 32(%%rsp), %%r9\n\t"
        "mov 48(%%rsp), %%r11\n\t"
        "mov 40(%%rsp), %%r10\n\t"
        "sub $56, %%rsp\n\t"
        "mov %%r10, 32(%%rsp)\n\t"
        "mov %%r11, 40(%%rsp)\n\t"
        "call %P0\n\t"
        "add $56, %%rsp\n\t"
        "ret\n\t"
        : : "i"(handleEmitCmd));
}

__attribute__((naked)) static void rboPresentStub(void)
{
    __asm__ volatile(
        "mov 8(%%rsp), %%rcx\n\t"
        "mov 16(%%rsp), %%rdx\n\t"
        "mov 24(%%rsp), %%r8\n\t"
        "mov 32(%%rsp), %%r9\n\t"
        "mov 40(%%rsp), %%r10\n\t"
        "sub $56, %%rsp\n\t"
        "mov %%r10, 32(%%rsp)\n\t"
        "call %P0\n\t"
        "add $56, %%rsp\n\t"
        "ret\n\t"
        : : "i"(handlePresent));
}

static struct RbtDirectGpuDesc mockGpuDesc;

// Locate d3d11.dll's RbtDirectGpuAnchor inside its mapped PE sections (starting at RVA 0x1000).
static struct RbtDirectGpuDesc **findDirectGpuSlot(void)
{
    const uintptr_t start = UINT64_C(0x8000e01000);
    const uintptr_t limit = UINT64_C(0x8000e30000);
    for (uintptr_t p = start; p < limit; p += 8) {
        if (*(const uint64_t *)p == RBT_DIRECT_GPU_ANCHOR_MAGIC) {
            const struct RbtDirectGpuAnchor *a = (const struct RbtDirectGpuAnchor *)p;
            const uintptr_t slot = (uintptr_t)a->slot;
            if (slot >= start && slot < UINT64_C(0x8000e80000)) return a->slot;
        }
    }
    return NULL;
}

static int bindMockDirectGpu(struct RbtDirectGpuDesc ***slotOut)
{
    struct RbtDirectGpuDesc **slot = findDirectGpuSlot();
    CHECK(slot != NULL);
    memset(&gpuLog, 0, sizeof gpuLog);
    memset(&mockGpuDesc, 0, sizeof mockGpuDesc);
    mockGpuDesc.magic = RBT_DIRECT_GPU_MAGIC;
    mockGpuDesc.version = RBT_DIRECT_GPU_VERSION;
    mockGpuDesc.flags = RBT_GPU_CAP_RING_ACTIVE | RBT_GPU_CAP_MMIO_DOORBELL | RBT_GPU_CAP_PRESENT_SURFACE;
    mockGpuDesc.doorbell_va = (uint64_t)(uintptr_t)&gpuLog.doorbell;
    mockGpuDesc.vtbl.ring_submit_batch = (RbtGpuSysVAddr)(uintptr_t)rboSubmitBatchStub;
    mockGpuDesc.vtbl.ring_emit_cmd = (RbtGpuSysVAddr)(uintptr_t)rboEmitCmdStub;
    mockGpuDesc.vtbl.ring_present = (RbtGpuSysVAddr)(uintptr_t)rboPresentStub;
    *slot = &mockGpuDesc;
    *slotOut = slot;
    return 0;
}

// --- 1. DXGI 1.2 Factory2 + Adapter1/2 --------------------------------------

static int test_dxgi12_factory_adapter(IDXGIFactory2 **factoryOut, IDXGIAdapter1 **adapterOut)
{
    // Invalid flags must fail.
    void *bad = (void *)1;
    CHECK(CreateDXGIFactory2(0x100, &IID_IDXGIFactory2, &bad) == DXGI_ERROR_INVALID_CALL && !bad);

    IDXGIFactory2 *factory2 = NULL;
    CHECK(CreateDXGIFactory2(0, &IID_IDXGIFactory2, (void **)&factory2) == S_OK && factory2);

    // QI for all Factory IIDs + IDXGIObject.
    IDXGIFactory *f0 = NULL;
    IDXGIFactory1 *f1 = NULL;
    IDXGIObject *obj = NULL;
    CHECK(IDXGIFactory2_QueryInterface(factory2, &IID_IDXGIFactory, (void **)&f0) == S_OK && f0);
    CHECK(IDXGIFactory2_QueryInterface(factory2, &IID_IDXGIFactory1, (void **)&f1) == S_OK && f1);
    CHECK(IDXGIFactory2_QueryInterface(factory2, &IID_IDXGIObject, (void **)&obj) == S_OK && obj);
    IDXGIObject_Release(obj);
    IDXGIFactory1_Release(f1);
    IDXGIFactory_Release(f0);

    CHECK(IDXGIFactory2_IsWindowedStereoEnabled(factory2) == FALSE);

    LUID luid = {0, 0};
    CHECK(IDXGIFactory2_GetSharedResourceAdapterLuid(factory2, (HANDLE)(uintptr_t)1, &luid) == S_OK);
    CHECK(luid.LowPart == 1 && luid.HighPart == 0);
    CHECK(IDXGIFactory2_GetSharedResourceAdapterLuid(factory2, NULL, &luid) == DXGI_ERROR_INVALID_CALL);

    IDXGIAdapter1 *adapter1 = NULL;
    CHECK(IDXGIFactory2_EnumAdapters1(factory2, 0, &adapter1) == S_OK && adapter1);

    DXGI_ADAPTER_DESC1 desc1;
    memset(&desc1, 0, sizeof desc1);
    CHECK(IDXGIAdapter1_GetDesc1(adapter1, &desc1) == S_OK);
    CHECK(desc1.Description[0] != 0);
    CHECK(desc1.VendorId == 0x1AB7u && desc1.DeviceId == 0x1100u);
    CHECK(desc1.DedicatedVideoMemory == 512u * 1024u * 1024u);
    CHECK(desc1.SharedSystemMemory == 1024u * 1024u * 1024u);
    CHECK(desc1.AdapterLuid.LowPart == 1 && desc1.AdapterLuid.HighPart == 0);
    CHECK(desc1.Flags == 0);

    IDXGIAdapter2 *adapter2 = NULL;
    CHECK(IDXGIAdapter1_QueryInterface(adapter1, &IID_IDXGIAdapter2, (void **)&adapter2) == S_OK && adapter2);
    DXGI_ADAPTER_DESC2 desc2;
    memset(&desc2, 0, sizeof desc2);
    CHECK(IDXGIAdapter2_GetDesc2(adapter2, &desc2) == S_OK);
    CHECK(desc2.VendorId == desc1.VendorId && desc2.DeviceId == desc1.DeviceId);
    CHECK(desc2.DedicatedVideoMemory == desc1.DedicatedVideoMemory);
    CHECK(desc2.GraphicsPreemptionGranularity == DXGI_GRAPHICS_PREEMPTION_PRIMITIVE_BOUNDARY);
    CHECK(desc2.ComputePreemptionGranularity == DXGI_COMPUTE_PREEMPTION_DISPATCH_BOUNDARY);
    IDXGIAdapter2_Release(adapter2);

    *factoryOut = factory2;
    *adapterOut = adapter1;
    return 0;
}

// --- 2. Device1, Context1, Multithread, IDXGIDevice1/2 ----------------------

static int test_device1_multithread_dxgi2(IDXGIAdapter1 *adapter1,
                                          ID3D11Device **deviceOut,
                                          ID3D11Device1 **device1Out,
                                          ID3D11DeviceContext **ctxOut,
                                          ID3D11DeviceContext1 **ctx1Out)
{
    static const D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    ID3D11Device *device = NULL;
    ID3D11DeviceContext *ctx = NULL;
    D3D_FEATURE_LEVEL level = 0;
    CHECK(D3D11CreateDevice((IDXGIAdapter *)adapter1, D3D_DRIVER_TYPE_UNKNOWN, NULL,
                            D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 2, D3D11_SDK_VERSION,
                            &device, &level, &ctx) == S_OK);
    CHECK(device && ctx && level == D3D_FEATURE_LEVEL_11_1);

    // ID3D11Device1 & GetImmediateContext1
    ID3D11Device1 *device1 = NULL;
    CHECK(ID3D11Device_QueryInterface(device, &IID_ID3D11Device1, (void **)&device1) == S_OK && device1);
    ID3D11DeviceContext1 *ctx1 = NULL;
    ID3D11Device1_GetImmediateContext1(device1, &ctx1);
    CHECK(ctx1 != NULL);
    ID3D11DeviceContext1 *ctx1Qi = NULL;
    CHECK(ID3D11DeviceContext_QueryInterface(ctx, &IID_ID3D11DeviceContext1, (void **)&ctx1Qi) == S_OK && ctx1Qi == ctx1);
    ID3D11DeviceContext1_Release(ctx1Qi);

    // ID3D10Multithread on BOTH Device and Context + COM identity + shared protection state
    ID3D10Multithread *mtDev = NULL, *mtCtx = NULL;
    CHECK(ID3D11Device_QueryInterface(device, &IID_ID3D10Multithread, (void **)&mtDev) == S_OK && mtDev);
    CHECK(ID3D11DeviceContext_QueryInterface(ctx, &IID_ID3D10Multithread, (void **)&mtCtx) == S_OK && mtCtx);
    IUnknown *uDev = NULL, *uMtDev = NULL, *uCtx = NULL, *uMtCtx = NULL;
    CHECK(ID3D11Device_QueryInterface(device, &IID_IUnknown, (void **)&uDev) == S_OK);
    CHECK(ID3D10Multithread_QueryInterface(mtDev, &IID_IUnknown, (void **)&uMtDev) == S_OK && uMtDev == uDev);
    CHECK(ID3D11DeviceContext_QueryInterface(ctx, &IID_IUnknown, (void **)&uCtx) == S_OK);
    CHECK(ID3D10Multithread_QueryInterface(mtCtx, &IID_IUnknown, (void **)&uMtCtx) == S_OK && uMtCtx == uCtx);
    IUnknown_Release(uDev); IUnknown_Release(uMtDev);
    IUnknown_Release(uCtx); IUnknown_Release(uMtCtx);

    CHECK(ID3D10Multithread_GetMultithreadProtected(mtDev) == TRUE);
    CHECK(ID3D10Multithread_SetMultithreadProtected(mtDev, FALSE) == TRUE);
    CHECK(ID3D10Multithread_GetMultithreadProtected(mtCtx) == FALSE);
    CHECK(ID3D10Multithread_SetMultithreadProtected(mtCtx, TRUE) == FALSE);
    CHECK(ID3D10Multithread_GetMultithreadProtected(mtDev) == TRUE);
    ID3D10Multithread_Enter(mtDev);
    ID3D10Multithread_Leave(mtDev);
    ID3D10Multithread_Release(mtCtx);
    ID3D10Multithread_Release(mtDev);

    // IDXGIDevice / IDXGIDevice1 / IDXGIDevice2
    IDXGIDevice *dxgi0 = NULL;
    IDXGIDevice1 *dxgi1 = NULL;
    IDXGIDevice2 *dxgi2 = NULL;
    CHECK(ID3D11Device_QueryInterface(device, &IID_IDXGIDevice, (void **)&dxgi0) == S_OK && dxgi0);
    CHECK(ID3D11Device_QueryInterface(device, &IID_IDXGIDevice1, (void **)&dxgi1) == S_OK && dxgi1);
    CHECK(ID3D11Device_QueryInterface(device, &IID_IDXGIDevice2, (void **)&dxgi2) == S_OK && dxgi2);

    IDXGIAdapter *gotAdapter = NULL;
    CHECK(IDXGIDevice2_GetAdapter(dxgi2, &gotAdapter) == S_OK && gotAdapter == (IDXGIAdapter *)adapter1);
    IDXGIAdapter_Release(gotAdapter);

    UINT latency = 0;
    CHECK(IDXGIDevice2_GetMaximumFrameLatency(dxgi2, &latency) == S_OK && latency == 3);
    CHECK(IDXGIDevice2_SetMaximumFrameLatency(dxgi2, 1) == S_OK);
    CHECK(IDXGIDevice1_GetMaximumFrameLatency(dxgi1, &latency) == S_OK && latency == 1);
    CHECK(IDXGIDevice2_SetMaximumFrameLatency(dxgi2, 0) == S_OK);
    CHECK(IDXGIDevice2_GetMaximumFrameLatency(dxgi2, &latency) == S_OK && latency == 3);
    CHECK(IDXGIDevice2_SetMaximumFrameLatency(dxgi2, 17) == E_INVALIDARG);

    INT prio = 99;
    CHECK(IDXGIDevice2_SetGPUThreadPriority(dxgi2, 2) == S_OK);
    CHECK(IDXGIDevice2_GetGPUThreadPriority(dxgi2, &prio) == S_OK && prio == 2);
    CHECK(IDXGIDevice2_SetGPUThreadPriority(dxgi2, 8) == E_INVALIDARG);

    CHECK(IDXGIDevice2_EnqueueSetEvent(dxgi2, (HANDLE)(uintptr_t)1) == S_OK);
    CHECK(IDXGIDevice2_EnqueueSetEvent(dxgi2, NULL) == E_INVALIDARG);

    IDXGIDevice2_Release(dxgi2);
    IDXGIDevice1_Release(dxgi1);
    IDXGIDevice_Release(dxgi0);

    *deviceOut = device;
    *device1Out = device1;
    *ctxOut = ctx;
    *ctx1Out = ctx1;
    return 0;
}

// --- 3. CheckFormatSupport & CheckFeatureSupport ----------------------------

static int test_format_and_feature_support(ID3D11Device *device)
{
    UINT sup = 0;
    const UINT colorMask = D3D11_FORMAT_SUPPORT_TEXTURE2D | D3D11_FORMAT_SUPPORT_RENDER_TARGET
                         | D3D11_FORMAT_SUPPORT_SHADER_SAMPLE | D3D11_FORMAT_SUPPORT_BLENDABLE
                         | D3D11_FORMAT_SUPPORT_DISPLAY | D3D11_FORMAT_SUPPORT_MIP;

    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_B8G8R8A8_UNORM, &sup) == S_OK);
    CHECK((sup & colorMask) == colorMask);
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R8G8B8A8_UNORM, &sup) == S_OK);
    CHECK((sup & colorMask) == colorMask);
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R8G8B8A8_UNORM_SRGB, &sup) == S_OK);
    CHECK((sup & colorMask) == colorMask);

    const UINT r8Mask = D3D11_FORMAT_SUPPORT_TEXTURE2D | D3D11_FORMAT_SUPPORT_RENDER_TARGET
                      | D3D11_FORMAT_SUPPORT_SHADER_SAMPLE | D3D11_FORMAT_SUPPORT_BLENDABLE | D3D11_FORMAT_SUPPORT_MIP;
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R8_UNORM, &sup) == S_OK && (sup & r8Mask) == r8Mask);
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R8G8_UNORM, &sup) == S_OK && (sup & r8Mask) == r8Mask);

    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_D24_UNORM_S8_UINT, &sup) == S_OK);
    CHECK((sup & (D3D11_FORMAT_SUPPORT_TEXTURE2D | D3D11_FORMAT_SUPPORT_DEPTH_STENCIL | D3D11_FORMAT_SUPPORT_MIP))
          == (D3D11_FORMAT_SUPPORT_TEXTURE2D | D3D11_FORMAT_SUPPORT_DEPTH_STENCIL | D3D11_FORMAT_SUPPORT_MIP));
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R24G8_TYPELESS, &sup) == S_OK);
    CHECK((sup & (D3D11_FORMAT_SUPPORT_TEXTURE2D | D3D11_FORMAT_SUPPORT_MIP))
          == (D3D11_FORMAT_SUPPORT_TEXTURE2D | D3D11_FORMAT_SUPPORT_MIP));

    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R32_FLOAT, &sup) == S_OK);
    CHECK((sup & (D3D11_FORMAT_SUPPORT_BUFFER | D3D11_FORMAT_SUPPORT_IA_VERTEX_BUFFER | r8Mask))
          == (D3D11_FORMAT_SUPPORT_BUFFER | D3D11_FORMAT_SUPPORT_IA_VERTEX_BUFFER | r8Mask));
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R16G16B16A16_FLOAT, &sup) == S_OK);
    CHECK((sup & colorMask) == colorMask);

    const UINT idxMask = D3D11_FORMAT_SUPPORT_BUFFER | D3D11_FORMAT_SUPPORT_IA_INDEX_BUFFER;
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R16_UINT, &sup) == S_OK && (sup & idxMask) == idxMask);
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_R32_UINT, &sup) == S_OK && (sup & idxMask) == idxMask);

    const UINT bcMask = D3D11_FORMAT_SUPPORT_TEXTURE2D | D3D11_FORMAT_SUPPORT_SHADER_SAMPLE | D3D11_FORMAT_SUPPORT_MIP;
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_BC1_UNORM, &sup) == S_OK && (sup & bcMask) == bcMask);
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_BC2_UNORM, &sup) == S_OK && (sup & bcMask) == bcMask);
    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_BC3_UNORM, &sup) == S_OK && (sup & bcMask) == bcMask);

    CHECK(ID3D11Device_CheckFormatSupport(device, DXGI_FORMAT_UNKNOWN, &sup) == E_FAIL && sup == 0);

    // CheckFeatureSupport
    D3D11_FEATURE_DATA_THREADING threading = {0};
    CHECK(ID3D11Device_CheckFeatureSupport(device, D3D11_FEATURE_THREADING, &threading, sizeof threading) == S_OK);
    CHECK(threading.DriverConcurrentCreates == TRUE && threading.DriverCommandLists == FALSE);

    D3D11_FEATURE_DATA_D3D10_X_HARDWARE_OPTIONS hw10x = {0};
    CHECK(ID3D11Device_CheckFeatureSupport(device, D3D11_FEATURE_D3D10_X_HARDWARE_OPTIONS, &hw10x, sizeof hw10x) == S_OK);
    CHECK(hw10x.ComputeShaders_Plus_RawAndStructuredBuffers_Via_Shader_4_x == TRUE);

    D3D11_FEATURE_DATA_D3D11_OPTIONS opts = {0};
    CHECK(ID3D11Device_CheckFeatureSupport(device, D3D11_FEATURE_D3D11_OPTIONS, &opts, sizeof opts) == S_OK);
    CHECK(opts.ConstantBufferOffsetting == TRUE && opts.ConstantBufferPartialUpdate == TRUE);
    CHECK(opts.DiscardAPIsSeenByDriver == TRUE && opts.ClearView == TRUE && opts.CopyWithOverlap == TRUE);
    CHECK(opts.MapNoOverwriteOnDynamicConstantBuffer == TRUE);

    D3D11_FEATURE_DATA_D3D11_OPTIONS1 opts1 = {0};
    CHECK(ID3D11Device_CheckFeatureSupport(device, D3D11_FEATURE_D3D11_OPTIONS1, &opts1, sizeof opts1) == S_OK);

    D3D11_FEATURE_DATA_FORMAT_SUPPORT fs = {.InFormat = DXGI_FORMAT_B8G8R8A8_UNORM};
    CHECK(ID3D11Device_CheckFeatureSupport(device, D3D11_FEATURE_FORMAT_SUPPORT, &fs, sizeof fs) == S_OK);
    CHECK((fs.OutFormatSupport & colorMask) == colorMask);

    D3D11_FEATURE_DATA_FORMAT_SUPPORT2 fs2 = {.InFormat = DXGI_FORMAT_B8G8R8A8_UNORM, .OutFormatSupport2 = 0xff};
    CHECK(ID3D11Device_CheckFeatureSupport(device, D3D11_FEATURE_FORMAT_SUPPORT2, &fs2, sizeof fs2) == S_OK);
    CHECK(fs2.OutFormatSupport2 == 0);
    return 0;
}

// --- 4. Dynamic Map/Unmap, Skia UpdateSubresource(BOX), CopySubresourceRegion ---

static int test_dynamic_and_skia_uploads(ID3D11Device *device, ID3D11DeviceContext1 *ctx1)
{
    // Dynamic VBO with WRITE_DISCARD + WRITE_NO_OVERWRITE
    const D3D11_BUFFER_DESC vboDesc = {
        .ByteWidth = 256, .Usage = D3D11_USAGE_DYNAMIC,
        .BindFlags = D3D11_BIND_VERTEX_BUFFER, .CPUAccessFlags = D3D11_CPU_ACCESS_WRITE
    };
    ID3D11Buffer *vbo = NULL;
    CHECK(ID3D11Device_CreateBuffer(device, &vboDesc, NULL, &vbo) == S_OK && vbo);

    D3D11_MAPPED_SUBRESOURCE mapped = {0};
    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)vbo, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped) == S_OK);
    CHECK(mapped.pData != NULL && mapped.RowPitch == 256);
    ((uint32_t *)mapped.pData)[0] = 0x11223344u;
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)vbo, 0);

    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)vbo, 0, D3D11_MAP_WRITE_NO_OVERWRITE, 0, &mapped) == S_OK);
    CHECK(((uint32_t *)mapped.pData)[0] == 0x11223344u);
    ((uint32_t *)mapped.pData)[1] = 0x55667788u;
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)vbo, 0);

    // Staging buffer readback & overlap-safe self CopySubresourceRegion
    const D3D11_BUFFER_DESC stgBufDesc = {
        .ByteWidth = 256, .Usage = D3D11_USAGE_STAGING,
        .CPUAccessFlags = D3D11_CPU_ACCESS_READ | D3D11_CPU_ACCESS_WRITE
    };
    ID3D11Buffer *stgBuf = NULL;
    CHECK(ID3D11Device_CreateBuffer(device, &stgBufDesc, NULL, &stgBuf) == S_OK && stgBuf);
    ID3D11DeviceContext1_CopyResource(ctx1, (ID3D11Resource *)stgBuf, (ID3D11Resource *)vbo);
    // Overlapping copy inside stgBuf: bytes [0..8) -> offset 4
    const D3D11_BOX bufBox = {0, 0, 0, 8, 1, 1};
    ID3D11DeviceContext1_CopySubresourceRegion(ctx1, (ID3D11Resource *)stgBuf, 0, 4, 0, 0,
                                               (ID3D11Resource *)stgBuf, 0, &bufBox);
    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)stgBuf, 0, D3D11_MAP_READ, 0, &mapped) == S_OK);
    CHECK(((const uint32_t *)mapped.pData)[0] == 0x11223344u);
    CHECK(((const uint32_t *)mapped.pData)[1] == 0x11223344u);
    CHECK(((const uint32_t *)mapped.pData)[2] == 0x55667788u);
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)stgBuf, 0);
    CHECK(ID3D11Buffer_Release(stgBuf) == 0);
    CHECK(ID3D11Buffer_Release(vbo) == 0);

    // Skia 2D tile atlas: Default texture + partial D3D11_BOX UpdateSubresource + Staging CopyResource/CopySubresourceRegion
    const D3D11_TEXTURE2D_DESC texDesc = {
        .Width = 16, .Height = 16, .MipLevels = 1, .ArraySize = 1,
        .Format = DXGI_FORMAT_R8G8B8A8_UNORM, .SampleDesc = {1, 0},
        .Usage = D3D11_USAGE_DEFAULT, .BindFlags = D3D11_BIND_SHADER_RESOURCE
    };
    const D3D11_TEXTURE2D_DESC stgDesc = {
        .Width = 16, .Height = 16, .MipLevels = 1, .ArraySize = 1,
        .Format = DXGI_FORMAT_R8G8B8A8_UNORM, .SampleDesc = {1, 0},
        .Usage = D3D11_USAGE_STAGING, .CPUAccessFlags = D3D11_CPU_ACCESS_READ | D3D11_CPU_ACCESS_WRITE
    };
    ID3D11Texture2D *atlas = NULL, *staging = NULL;
    CHECK(ID3D11Device_CreateTexture2D(device, &texDesc, NULL, &atlas) == S_OK && atlas);
    CHECK(ID3D11Device_CreateTexture2D(device, &stgDesc, NULL, &staging) == S_OK && staging);

    // Upload a 4x3 Skia glyph tile into box [3..7, 2..5) with padded source pitch (8 pixels = 32 bytes)
    uint32_t tileSrc[3 * 8];
    memset(tileSrc, 0, sizeof tileSrc);
    for (uint32_t y = 0; y < 3; ++y)
        for (uint32_t x = 0; x < 4; ++x)
            tileSrc[y * 8 + x] = 0xFF000000u | ((y + 1u) << 8) | (x + 1u);
    const D3D11_BOX tileBox = {3, 2, 0, 7, 5, 1};
    ID3D11DeviceContext1_UpdateSubresource(ctx1, (ID3D11Resource *)atlas, 0, &tileBox, tileSrc, 8 * 4, 0);

    // CopyResource default -> staging and verify exact pixels!
    ID3D11DeviceContext1_CopyResource(ctx1, (ID3D11Resource *)staging, (ID3D11Resource *)atlas);
    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)staging, 0, D3D11_MAP_READ, 0, &mapped) == S_OK);
    CHECK(mapped.RowPitch == 16 * 4);
    const uint32_t *px = (const uint32_t *)mapped.pData;
    for (uint32_t y = 0; y < 16; ++y) {
        for (uint32_t x = 0; x < 16; ++x) {
            uint32_t expect = (x >= 3 && x < 7 && y >= 2 && y < 5)
                ? (0xFF000000u | (((y - 2u) + 1u) << 8) | ((x - 3u) + 1u))
                : 0u;
            CHECK(px[y * 16 + x] == expect);
        }
    }
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)staging, 0);

    // Write 2x2 marker into staging via MAP_WRITE, blit via CopySubresourceRegion to atlas (10, 11), read back!
    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)staging, 0, D3D11_MAP_WRITE, 0, &mapped) == S_OK);
    uint32_t *wpx = (uint32_t *)mapped.pData;
    wpx[0 * 16 + 0] = 0xCAFEBABEu;
    wpx[0 * 16 + 1] = 0xDEADBEEFu;
    wpx[1 * 16 + 0] = 0x12345678u;
    wpx[1 * 16 + 1] = 0x9ABCDEF0u;
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)staging, 0);

    const D3D11_BOX src2x2 = {0, 0, 0, 2, 2, 1};
    ID3D11DeviceContext1_CopySubresourceRegion1(ctx1, (ID3D11Resource *)atlas, 0, 10, 11, 0,
                                                (ID3D11Resource *)staging, 0, &src2x2, 0);
    ID3D11DeviceContext1_CopyResource(ctx1, (ID3D11Resource *)staging, (ID3D11Resource *)atlas);
    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)staging, 0, D3D11_MAP_READ, 0, &mapped) == S_OK);
    px = (const uint32_t *)mapped.pData;
    CHECK(px[11 * 16 + 10] == 0xCAFEBABEu && px[11 * 16 + 11] == 0xDEADBEEFu);
    CHECK(px[12 * 16 + 10] == 0x12345678u && px[12 * 16 + 11] == 0x9ABCDEF0u);
    CHECK(px[2 * 16 + 3] == 0xFF000101u); // Earlier Skia tile intact!
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)staging, 0);

    // Dynamic 2D texture Map(WRITE_DISCARD) + Unmap + CopyResource readback
    const D3D11_TEXTURE2D_DESC dynTexDesc = {
        .Width = 16, .Height = 16, .MipLevels = 1, .ArraySize = 1,
        .Format = DXGI_FORMAT_R8G8B8A8_UNORM, .SampleDesc = {1, 0},
        .Usage = D3D11_USAGE_DYNAMIC, .BindFlags = D3D11_BIND_SHADER_RESOURCE,
        .CPUAccessFlags = D3D11_CPU_ACCESS_WRITE
    };
    ID3D11Texture2D *dynTex = NULL;
    CHECK(ID3D11Device_CreateTexture2D(device, &dynTexDesc, NULL, &dynTex) == S_OK && dynTex);
    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)dynTex, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped) == S_OK);
    ((uint32_t *)mapped.pData)[5 * 16 + 7] = 0xA1B2C3D4u;
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)dynTex, 0);
    ID3D11DeviceContext1_CopyResource(ctx1, (ID3D11Resource *)staging, (ID3D11Resource *)dynTex);
    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)staging, 0, D3D11_MAP_READ, 0, &mapped) == S_OK);
    CHECK(((const uint32_t *)mapped.pData)[5 * 16 + 7] == 0xA1B2C3D4u);
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)staging, 0);
    CHECK(ID3D11Texture2D_Release(dynTex) == 0);

    CHECK(ID3D11Texture2D_Release(staging) == 0);
    CHECK(ID3D11Texture2D_Release(atlas) == 0);
    return 0;
}

// --- 5. D3D11.1 ConstantBuffers1, Discard*, ClearView, ContextState, Query --

static int test_d3d11_1_cbuf_queries_and_state(ID3D11Device1 *device1, ID3D11DeviceContext1 *ctx1,
                                               ID3D11RenderTargetView *rtv, ID3D11Texture2D *back)
{
    // Dynamic Constant Buffer (512 bytes = 32 float4 constants)
    const D3D11_BUFFER_DESC cbDesc = {
        .ByteWidth = 512, .Usage = D3D11_USAGE_DYNAMIC,
        .BindFlags = D3D11_BIND_CONSTANT_BUFFER, .CPUAccessFlags = D3D11_CPU_ACCESS_WRITE
    };
    ID3D11Buffer *cb = NULL;
    CHECK(ID3D11Device1_CreateBuffer(device1, &cbDesc, NULL, &cb) == S_OK && cb);
    D3D11_MAPPED_SUBRESOURCE mapped = {0};
    CHECK(ID3D11DeviceContext1_Map(ctx1, (ID3D11Resource *)cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped) == S_OK);
    memset(mapped.pData, 0x33, 512);
    ID3D11DeviceContext1_Unmap(ctx1, (ID3D11Resource *)cb, 0);

    // Non-zero FirstConstant offset slicing on VS, PS, and CS!
    const UINT vsFirst = 16, vsNum = 16;
    const UINT psFirst = 16, psNum = 16;
    const UINT csFirst = 16, csNum = 16;
    ID3D11DeviceContext1_VSSetConstantBuffers1(ctx1, 0, 1, &cb, &vsFirst, &vsNum);
    ID3D11DeviceContext1_PSSetConstantBuffers1(ctx1, 1, 1, &cb, &psFirst, &psNum);
    ID3D11DeviceContext1_CSSetConstantBuffers1(ctx1, 2, 1, &cb, &csFirst, &csNum);

    ID3D11Buffer *gotCb = NULL;
    UINT gotFirst = 0, gotNum = 0;
    ID3D11DeviceContext1_VSGetConstantBuffers1(ctx1, 0, 1, &gotCb, &gotFirst, &gotNum);
    CHECK(gotCb == cb && gotFirst == 16 && gotNum == 16);
    ID3D11Buffer_Release(gotCb); gotCb = NULL; gotFirst = 0; gotNum = 0;

    ID3D11DeviceContext1_PSGetConstantBuffers1(ctx1, 1, 1, &gotCb, &gotFirst, &gotNum);
    CHECK(gotCb == cb && gotFirst == 16 && gotNum == 16);
    ID3D11Buffer_Release(gotCb); gotCb = NULL; gotFirst = 0; gotNum = 0;

    ID3D11DeviceContext1_CSGetConstantBuffers1(ctx1, 2, 1, &gotCb, &gotFirst, &gotNum);
    CHECK(gotCb == cb && gotFirst == 16 && gotNum == 16);
    ID3D11Buffer_Release(gotCb);

    // Unbind CS CB and release CB (VS/PS remain bound until ClearState)
    ID3D11Buffer *nullCb = NULL;
    ID3D11DeviceContext1_CSSetConstantBuffers1(ctx1, 2, 1, &nullCb, NULL, NULL);
    ID3D11DeviceContext1_VSSetConstantBuffers(ctx1, 0, 1, &nullCb);
    ID3D11DeviceContext1_PSSetConstantBuffers(ctx1, 1, 1, &nullCb);
    CHECK(ID3D11Buffer_Release(cb) == 0);

    // ClearView, DiscardView, DiscardView1, DiscardResource
    static const FLOAT clr[4] = {0.2f, 0.4f, 0.6f, 1.0f};
    const D3D11_RECT rect = {0, 0, 160, 100};
    ID3D11DeviceContext1_ClearView(ctx1, (ID3D11View *)rtv, clr, &rect, 1);
    ID3D11DeviceContext1_DiscardView(ctx1, (ID3D11View *)rtv);
    ID3D11DeviceContext1_DiscardView1(ctx1, (ID3D11View *)rtv, &rect, 1);
    ID3D11DeviceContext1_DiscardResource(ctx1, (ID3D11Resource *)back);
    CHECK(ID3D11Device1_GetDeviceRemovedReason(device1) == S_OK);

    // CreateDeviceContextState & SwapDeviceContextState
    static const D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_1;
    D3D_FEATURE_LEVEL chosen = 0;
    ID3DDeviceContextState *stA = NULL, *stB = NULL, *prev = NULL;
    CHECK(ID3D11Device1_CreateDeviceContextState(device1, 0, &fl, 1, D3D11_SDK_VERSION,
                                                 &IID_ID3D11Device1, &chosen, &stA) == S_OK && stA && chosen == fl);
    CHECK(ID3D11Device1_CreateDeviceContextState(device1, 0, &fl, 1, D3D11_SDK_VERSION,
                                                 &IID_ID3D11Device1, &chosen, &stB) == S_OK && stB);
    ID3D11DeviceContext1_SwapDeviceContextState(ctx1, stA, &prev);
    CHECK(prev == NULL);
    ID3D11DeviceContext1_SwapDeviceContextState(ctx1, stB, &prev);
    CHECK(prev == stA);
    ID3DDeviceContextState_Release(prev); prev = NULL;
    ID3D11DeviceContext1_SwapDeviceContextState(ctx1, NULL, &prev);
    CHECK(prev == stB);
    ID3DDeviceContextState_Release(prev);
    CHECK(ID3DDeviceContextState_Release(stA) == 0);
    CHECK(ID3DDeviceContextState_Release(stB) == 0);

    // Real ID3D11Query: EVENT fence + TIMESTAMP + TIMESTAMP_DISJOINT
    const D3D11_QUERY_DESC evDesc = {.Query = D3D11_QUERY_EVENT};
    ID3D11Query *evQuery = NULL;
    CHECK(ID3D11Device1_CreateQuery(device1, &evDesc, &evQuery) == S_OK && evQuery);
    CHECK(ID3D11Query_GetDataSize(evQuery) == sizeof(BOOL));
    D3D11_QUERY_DESC gotDesc = {.Query = 99};
    ID3D11Query_GetDesc(evQuery, &gotDesc);
    CHECK(gotDesc.Query == D3D11_QUERY_EVENT);
    BOOL done = FALSE;
    // Before End(), GetData returns S_FALSE
    CHECK(ID3D11DeviceContext1_GetData(ctx1, (ID3D11Asynchronous *)evQuery, &done, sizeof done, 0) == S_FALSE);
    ID3D11DeviceContext1_End(ctx1, (ID3D11Asynchronous *)evQuery);
    CHECK(ID3D11DeviceContext1_GetData(ctx1, (ID3D11Asynchronous *)evQuery, &done, sizeof done, 0) == S_OK && done == TRUE);
    CHECK(ID3D11Query_Release(evQuery) == 0);

    const D3D11_QUERY_DESC tsDesc = {.Query = D3D11_QUERY_TIMESTAMP};
    const D3D11_QUERY_DESC disDesc = {.Query = D3D11_QUERY_TIMESTAMP_DISJOINT};
    ID3D11Query *ts1 = NULL, *ts2 = NULL, *dis = NULL;
    CHECK(ID3D11Device1_CreateQuery(device1, &tsDesc, &ts1) == S_OK && ts1);
    CHECK(ID3D11Device1_CreateQuery(device1, &tsDesc, &ts2) == S_OK && ts2);
    CHECK(ID3D11Device1_CreateQuery(device1, &disDesc, &dis) == S_OK && dis);
    CHECK(ID3D11Query_GetDataSize(ts1) == sizeof(UINT64));
    CHECK(ID3D11Query_GetDataSize(dis) == sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT));

    ID3D11DeviceContext1_Begin(ctx1, (ID3D11Asynchronous *)dis);
    ID3D11DeviceContext1_End(ctx1, (ID3D11Asynchronous *)ts1);
    ID3D11DeviceContext1_End(ctx1, (ID3D11Asynchronous *)ts2);
    ID3D11DeviceContext1_End(ctx1, (ID3D11Asynchronous *)dis);

    UINT64 t1 = 0, t2 = 0;
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT disData = {0, TRUE};
    CHECK(ID3D11DeviceContext1_GetData(ctx1, (ID3D11Asynchronous *)ts1, &t1, sizeof t1, 0) == S_OK && t1 > 0);
    CHECK(ID3D11DeviceContext1_GetData(ctx1, (ID3D11Asynchronous *)ts2, &t2, sizeof t2, 0) == S_OK && t2 > t1);
    CHECK(ID3D11DeviceContext1_GetData(ctx1, (ID3D11Asynchronous *)dis, &disData, sizeof disData, 0) == S_OK);
    CHECK(disData.Frequency == 1000000000ULL && disData.Disjoint == FALSE);

    CHECK(ID3D11Query_Release(dis) == 0);
    CHECK(ID3D11Query_Release(ts2) == 0);
    CHECK(ID3D11Query_Release(ts1) == 0);
    return 0;
}

// --- 6. SwapChain1 Flip-Model + Draw + Zero-Copy Present1 (Dirty Rects) -----

static int test_swapchain1_and_present1(IDXGIFactory2 *factory2, ID3D11Device *device,
                                        ID3D11Device1 *device1, ID3D11DeviceContext1 *ctx1, HWND window)
{
    DXGI_SWAP_CHAIN_DESC1 scDesc = {
        .Width = 320, .Height = 200, .Format = DXGI_FORMAT_B8G8R8A8_UNORM,
        .Stereo = FALSE, .SampleDesc = {1, 0},
        .BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT, .BufferCount = 2,
        .Scaling = DXGI_SCALING_NONE, .SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD,
        .AlphaMode = DXGI_ALPHA_MODE_IGNORE, .Flags = 0
    };
    IDXGISwapChain1 *chain1 = NULL;
    CHECK(IDXGIFactory2_CreateSwapChainForHwnd(factory2, (IUnknown *)device, window, &scDesc,
                                               NULL, NULL, &chain1) == S_OK && chain1);

    // QI for IDXGISwapChain, IDXGIDeviceSubObject, IDXGIObject
    IDXGISwapChain *chain0 = NULL;
    IDXGIDeviceSubObject *sub = NULL;
    CHECK(IDXGISwapChain1_QueryInterface(chain1, &IID_IDXGISwapChain, (void **)&chain0) == S_OK && chain0);
    CHECK(IDXGISwapChain1_QueryInterface(chain1, &IID_IDXGIDeviceSubObject, (void **)&sub) == S_OK && sub);
    IDXGIDeviceSubObject_Release(sub);
    IDXGISwapChain_Release(chain0);

    DXGI_SWAP_CHAIN_DESC1 gotDesc1 = {0};
    CHECK(IDXGISwapChain1_GetDesc1(chain1, &gotDesc1) == S_OK);
    CHECK(gotDesc1.Width == 320 && gotDesc1.Height == 200 && gotDesc1.Format == DXGI_FORMAT_B8G8R8A8_UNORM);
    CHECK(gotDesc1.BufferCount == 2 && gotDesc1.Scaling == DXGI_SCALING_NONE);
    CHECK(gotDesc1.SwapEffect == DXGI_SWAP_EFFECT_FLIP_DISCARD && gotDesc1.AlphaMode == DXGI_ALPHA_MODE_IGNORE);

    HWND gotHwnd = NULL;
    CHECK(IDXGISwapChain1_GetHwnd(chain1, &gotHwnd) == S_OK && gotHwnd == window);

    const DXGI_RGBA bg = {0.125f, 0.25f, 0.5f, 1.0f};
    DXGI_RGBA gotBg = {0};
    CHECK(IDXGISwapChain1_SetBackgroundColor(chain1, &bg) == S_OK);
    CHECK(IDXGISwapChain1_GetBackgroundColor(chain1, &gotBg) == S_OK);
    CHECK(gotBg.r == bg.r && gotBg.g == bg.g && gotBg.b == bg.b && gotBg.a == bg.a);

    DXGI_MODE_ROTATION rot = DXGI_MODE_ROTATION_UNSPECIFIED;
    CHECK(IDXGISwapChain1_SetRotation(chain1, DXGI_MODE_ROTATION_IDENTITY) == S_OK);
    CHECK(IDXGISwapChain1_GetRotation(chain1, &rot) == S_OK && rot == DXGI_MODE_ROTATION_IDENTITY);

    ID3D11Texture2D *back = NULL;
    ID3D11RenderTargetView *rtv = NULL;
    CHECK(IDXGISwapChain1_GetBuffer(chain1, 0, &IID_ID3D11Texture2D, (void **)&back) == S_OK && back);
    CHECK(ID3D11Device_CreateRenderTargetView(device, (ID3D11Resource *)back, NULL, &rtv) == S_OK && rtv);

    // Run D3D11.1 CB1 + Discard + ClearView + ContextState + Query suite against this RTV
    RUN(test_d3d11_1_cbuf_queries_and_state(device1, ctx1, rtv, back));

    // Set up a real triangle draw with FXC shaders
    static const Vertex verts[3] = {
        {{0.f, .5f, .5f, 1.f}, {1.f, 0.f, 0.f, 1.f}},
        {{.5f, -.5f, .5f, 1.f}, {0.f, 1.f, 0.f, 1.f}},
        {{-.5f, -.5f, .5f, 1.f}, {0.f, 0.f, 1.f, 1.f}},
    };
    static const UINT16 idxs[3] = {0, 1, 2};
    static const D3D11_INPUT_ELEMENT_DESC elems[] = {
        {"SV_POSITION", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(Vertex, position), D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"COLOR", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(Vertex, color), D3D11_INPUT_PER_VERTEX_DATA, 0},
    };
    const D3D11_BUFFER_DESC vbD = {.ByteWidth = sizeof verts, .Usage = D3D11_USAGE_IMMUTABLE, .BindFlags = D3D11_BIND_VERTEX_BUFFER};
    const D3D11_BUFFER_DESC ibD = {.ByteWidth = sizeof idxs, .Usage = D3D11_USAGE_IMMUTABLE, .BindFlags = D3D11_BIND_INDEX_BUFFER};
    const D3D11_SUBRESOURCE_DATA vbI = {.pSysMem = verts};
    const D3D11_SUBRESOURCE_DATA ibI = {.pSysMem = idxs};
    ID3D11Buffer *vb = NULL, *ib = NULL;
    ID3D11VertexShader *vs = NULL;
    ID3D11PixelShader *ps = NULL;
    ID3D11InputLayout *il = NULL;
    CHECK(ID3D11Device_CreateBuffer(device, &vbD, &vbI, &vb) == S_OK && vb);
    CHECK(ID3D11Device_CreateBuffer(device, &ibD, &ibI, &ib) == S_OK && ib);
    CHECK(ID3D11Device_CreateVertexShader(device, colorVertex, sizeof colorVertex, NULL, &vs) == S_OK && vs);
    CHECK(ID3D11Device_CreatePixelShader(device, colorPixel, sizeof colorPixel, NULL, &ps) == S_OK && ps);
    CHECK(ID3D11Device_CreateInputLayout(device, elems, 2, colorVertex, sizeof colorVertex, &il) == S_OK && il);

    static const FLOAT clearCol[4] = {0.f, 0.f, 0.25f, 1.f};
    const D3D11_VIEWPORT vp = {0.f, 0.f, 320.f, 200.f, 0.f, 1.f};
    const UINT stride = sizeof(Vertex), offset = 0;
    ID3D11DeviceContext1_OMSetRenderTargets(ctx1, 1, &rtv, NULL);
    ID3D11DeviceContext1_ClearRenderTargetView(ctx1, rtv, clearCol);
    ID3D11DeviceContext1_RSSetViewports(ctx1, 1, &vp);
    ID3D11DeviceContext1_IASetInputLayout(ctx1, il);
    ID3D11DeviceContext1_IASetVertexBuffers(ctx1, 0, 1, &vb, &stride, &offset);
    ID3D11DeviceContext1_IASetIndexBuffer(ctx1, ib, DXGI_FORMAT_R16_UINT, 0);
    ID3D11DeviceContext1_IASetPrimitiveTopology(ctx1, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ID3D11DeviceContext1_VSSetShader(ctx1, vs, NULL, 0);
    ID3D11DeviceContext1_PSSetShader(ctx1, ps, NULL, 0);
    ID3D11DeviceContext1_DrawIndexed(ctx1, 3, 0, 0);

    // Bind in-memory zero-copy DirectGpuContext to verify Present1 without syscalls!
    struct RbtDirectGpuDesc **gpuSlot = NULL;
    RUN(bindMockDirectGpu(&gpuSlot));

    // Null parameters must fail with DXGI_ERROR_INVALID_CALL
    CHECK(IDXGISwapChain1_Present1(chain1, 0, 0, NULL) == DXGI_ERROR_INVALID_CALL);

    // DXGI_PRESENT_TEST validates without submitting
    RECT dirty[2] = {{10, 20, 100, 80}, {50, 40, 200, 150}};
    DXGI_PRESENT_PARAMETERS pp = {.DirtyRectsCount = 2, .pDirtyRects = dirty};
    CHECK(IDXGISwapChain1_Present1(chain1, 0, DXGI_PRESENT_TEST, &pp) == S_OK);
    CHECK(gpuLog.presentCount == 0 && gpuLog.batchCount == 0);

    // Real zero-copy Present1 with 2 dirty rects -> union rect (10, 20, 200, 150)
    CHECK(IDXGISwapChain1_Present1(chain1, 0, 0, &pp) == S_OK);
    UINT pCount = 0;
    CHECK(IDXGISwapChain1_GetLastPresentCount(chain1, &pCount) == S_OK && pCount == 1);
    CHECK(gpuLog.batchCount == 1);
    CHECK(gpuLog.lastBatchMagic == 0x31444e52u); // "RND1"
    CHECK(gpuLog.lastBatchRgcsMagic == 0x53434752u); // "RGCS"
    CHECK(gpuLog.lastBatchCommands >= 10); // CreateTexture/View/Bufs/Shaders/Pipeline/Pass/Draw/Submit
    CHECK(gpuLog.emitCmdCount == 1 && gpuLog.lastCmdOp == RBT_GPU_CMD_PRESENT);
    CHECK(gpuLog.lastCmdArg1 == (10ULL | (20ULL << 32)));   // Dirty union LT = (10, 20)
    CHECK(gpuLog.lastCmdArg2 == (200ULL | (150ULL << 32))); // Dirty union RB = (200, 150)
    CHECK(gpuLog.lastCmdArg3 == 2ULL);                      // 2 dirty rects
    CHECK(gpuLog.presentCount == 1);
    CHECK(gpuLog.lastPresentSurface != 0 && gpuLog.lastPresentW == 320 && gpuLog.lastPresentH == 200);
    CHECK((gpuLog.lastPresentFlags & (RBT_GPU_FLAG_PRESENT | (1u << 4))) == (RBT_GPU_FLAG_PRESENT | (1u << 4)));
    CHECK(gpuLog.doorbell == 1 && mockGpuDesc.present_seq == 1);

    // Flip-model Present1 must unbind the back buffer RTV!
    ID3D11RenderTargetView *boundRtv = rtv;
    ID3D11DeviceContext1_OMGetRenderTargets(ctx1, 1, &boundRtv, NULL);
    CHECK(boundRtv == NULL);

    // Second Present1 with scroll rect + scroll offset
    RECT scrollR = {0, 0, 320, 200};
    POINT scrollOff = {0, -16};
    DXGI_PRESENT_PARAMETERS ppScroll = {.pScrollRect = &scrollR, .pScrollOffset = &scrollOff};
    CHECK(IDXGISwapChain1_Present1(chain1, 1, 0, &ppScroll) == S_OK);
    CHECK(IDXGISwapChain1_GetLastPresentCount(chain1, &pCount) == S_OK && pCount == 2);
    CHECK(gpuLog.presentCount == 2 && gpuLog.doorbell == 2);
    CHECK(gpuLog.lastCmdArg1 == 0ULL && gpuLog.lastCmdArg2 == (320ULL | (200ULL << 32)));

    // Unbind mock GPU slot cleanly
    *gpuSlot = NULL;

    ID3D11DeviceContext1_ClearState(ctx1);
    CHECK(ID3D11InputLayout_Release(il) == 0);
    CHECK(ID3D11PixelShader_Release(ps) == 0);
    CHECK(ID3D11VertexShader_Release(vs) == 0);
    CHECK(ID3D11Buffer_Release(ib) == 0);
    CHECK(ID3D11Buffer_Release(vb) == 0);
    CHECK(ID3D11RenderTargetView_Release(rtv) == 0);
    CHECK(ID3D11Texture2D_Release(back) == 0);
    CHECK(IDXGISwapChain1_Release(chain1) == 0);

    // Also verify FLIP_SEQUENTIAL swap chain creation & ResizeBuffers
    scDesc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
    scDesc.Width = 0;
    scDesc.Height = 0;
    chain1 = NULL;
    CHECK(IDXGIFactory2_CreateSwapChainForHwnd(factory2, (IUnknown *)device, window, &scDesc,
                                               NULL, NULL, &chain1) == S_OK && chain1);
    memset(&gotDesc1, 0, sizeof gotDesc1);
    CHECK(IDXGISwapChain1_GetDesc1(chain1, &gotDesc1) == S_OK);
    CHECK(gotDesc1.Width == 320 && gotDesc1.Height == 200 && gotDesc1.SwapEffect == DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL);
    CHECK(IDXGISwapChain1_ResizeBuffers(chain1, 3, 320, 200, DXGI_FORMAT_R8G8B8A8_UNORM, 0) == S_OK);
    CHECK(IDXGISwapChain1_GetDesc1(chain1, &gotDesc1) == S_OK);
    CHECK(gotDesc1.BufferCount == 3 && gotDesc1.Format == DXGI_FORMAT_R8G8B8A8_UNORM);
    CHECK(IDXGISwapChain1_Release(chain1) == 0);
    return 0;
}

int WINAPI TestMain(unsigned argument)
{
    (void)argument;
    const WNDCLASSW cls = {.lpfnWndProc = DefWindowProcW, .lpszClassName = L"AngleD3D11Test"};
    CHECK(RegisterClassW(&cls));
    HWND window = CreateWindowExW(0, cls.lpszClassName, L"", WS_OVERLAPPEDWINDOW,
                                  CW_USEDEFAULT, CW_USEDEFAULT, 320, 200, NULL, NULL, NULL, NULL);
    CHECK(window != NULL);

    IDXGIFactory2 *factory2 = NULL;
    IDXGIAdapter1 *adapter1 = NULL;
    RUN(test_dxgi12_factory_adapter(&factory2, &adapter1));

    ID3D11Device *device = NULL;
    ID3D11Device1 *device1 = NULL;
    ID3D11DeviceContext *ctx = NULL;
    ID3D11DeviceContext1 *ctx1 = NULL;
    RUN(test_device1_multithread_dxgi2(adapter1, &device, &device1, &ctx, &ctx1));
    RUN(test_format_and_feature_support(device));
    RUN(test_dynamic_and_skia_uploads(device, ctx1));
    RUN(test_swapchain1_and_present1(factory2, device, device1, ctx1, window));

    ID3D11DeviceContext1_Release(ctx1);
    ID3D11DeviceContext_Release(ctx);
    ID3D11Device1_Release(device1);
    CHECK(ID3D11Device_Release(device) == 0);
    IDXGIAdapter1_Release(adapter1);
    CHECK(IDXGIFactory2_Release(factory2) == 0);
    CHECK(DestroyWindow(window));
    return 0;
}
