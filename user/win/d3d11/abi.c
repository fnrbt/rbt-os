// Win64 COM boundary of d3d11.dll: vtables, argument thunks and static data.
// Behaviour lives in the F# modules; see D3d11.fs for the Core* functions.
#define CONST_VTABLE
#define COBJMACROS
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <dxgi1_2.h>
#include <d3d11_1.h>
#include <d3d10.h>
#include <stddef.h>
#include <stdint.h>
#include "../d3d9/rbt_gpu_direct.h"

int _fltused;
#ifdef D3D11_DESKTOP
BOOL WINAPI RbtSubmitGpu(HWND, const uint32_t *, UINT);
static inline void d3d11DebugStr(const char *s, uint32_t len) {
    register uint64_t r10 __asm__("r10") = 1;
    register const char *rdx __asm__("rdx") = s;
    register uint64_t r8 __asm__("r8") = len;
    int32_t st;
    __asm__ volatile("syscall"
                     : "=a"(st), "+r"(r10), "+r"(rdx), "+r"(r8)
                     : "a"(0x71000001u)
                     : "rcx", "r11", "r9", "memory", "cc");
    (void)st;
}
static void d3d11Log(const char *tag, uint64_t a, uint64_t b, uint64_t c) {
    char buf[160];
    uint32_t n = 0;
    const char *p = "[D3D11] ";
    while (*p && n < 140) buf[n++] = *p++;
    while (tag && *tag && n < 100) buf[n++] = *tag++;
    const uint64_t vals[3] = {a, b, c};
    static const char hex[] = "0123456789abcdef";
    for (int k = 0; k < 3 && n < 140; ++k) {
        buf[n++] = ' '; buf[n++] = '0'; buf[n++] = 'x';
        uint64_t v = vals[k];
        int started = 0;
        for (int s = 60; s >= 0; s -= 4) {
            int d = (int)((v >> s) & 0xf);
            if (d || started || s == 0) { buf[n++] = hex[d]; started = 1; }
        }
    }
    buf[n++] = '\n';
    d3d11DebugStr(buf, n);
}
static void d3d11LogGuid(const char *tag, const GUID *g, HRESULT hr) {
    if (!g) { d3d11Log(tag, 0, 0, (uint64_t)(uint32_t)hr); return; }
    uint64_t hi = ((uint64_t)g->Data1 << 32) | ((uint64_t)g->Data2 << 16) | (uint64_t)g->Data3;
    uint64_t lo = 0;
    for (int i = 0; i < 8; ++i) lo = (lo << 8) | g->Data4[i];
    d3d11Log(tag, hi, lo, (uint64_t)(uint32_t)hr);
}
static HWND d3d11TopWindow(HWND hwnd) {
    if (!hwnd) return hwnd;
    HWND top = GetAncestor(hwnd, GA_ROOT);
    return top ? top : hwnd;
}
#else
__declspec(dllimport) BOOL WINAPI RbtSubmitGpu(HWND, const uint32_t *, UINT);
#define d3d11Log(tag, a, b, c) ((void)0)
#define d3d11LogGuid(tag, g, hr) ((void)0)
#define d3d11TopWindow(hwnd) (hwnd)
#endif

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
    uint32_t extra, extra2;
    const void *multithread;
    uint32_t unused[2];
};
_Static_assert(offsetof(struct Object, kind) == 16 && offsetof(struct Object, gpu) == 32 &&
               offsetof(struct Object, size) == 48 && offsetof(struct Object, link) == 56 &&
               offsetof(struct Object, desc) == 64 && offsetof(struct Object, extra) == 136 &&
               offsetof(struct Object, extra2) == 140 && offsetof(struct Object, multithread) == 144 &&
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
    struct { uint64_t gpu, key[3]; uint32_t topology, state_hash, stride[16]; uint64_t bgl; } pipelines[32];
    // D3D11.1 + DXGI 1.2 state block
    uint32_t max_frame_latency;
    int32_t gpu_thread_priority;
    uint32_t mt_protected, mt_depth;
    uint64_t query_clock;
    uint64_t context_state;
    uint32_t chain_scaling, chain_alpha, chain_stereo, chain_rotation;
    uint32_t chain_bg_color[4];
    uint32_t chain_dirty_count, chain_present_flags;
    int32_t chain_dirty_rect[4];
    struct { uint64_t buffer; uint32_t first, count; } cbuf[3][14];
    // ANGLE / D3D11.1 pipeline state & resource bindings
    uint64_t blend_state, depth_state, raster_state, depth_target;
    uint64_t draw_count, present_count;
    uint64_t srv[2][16];
    uint64_t sampler[2][16];
    uint64_t pad_align;
    struct Object objects[512];
    BYTE stream[65536], payload[65536], frame[65536], arena[65536];
} state;
#define AT(field, offset) _Static_assert(offsetof(struct State, field) == offset, "D3dMemory.fs " #field)
AT(adapter, 8); AT(factory, 16); AT(device, 24); AT(context, 32); AT(chain, 40); AT(pass, 48);
AT(removed, 56); AT(next_pipeline, 76); AT(flags, 80); AT(level, 84); AT(topology, 92);
AT(vertex_shader, 96); AT(pixel_shader, 104); AT(layout, 112); AT(target, 120); AT(index_buffer, 128);
AT(index_format, 136); AT(viewports, 144); AT(sample_mask, 152); AT(vtables, 160); AT(interfaces, 168);
AT(blend, 176); AT(vertex, 192); AT(viewport, 704); AT(scissor, 1088); AT(grant_bytes, 1344);
AT(pipelines, 2368); AT(max_frame_latency, 5952); AT(gpu_thread_priority, 5956);
AT(mt_protected, 5960); AT(mt_depth, 5964); AT(query_clock, 5968); AT(context_state, 5976);
AT(chain_scaling, 5984); AT(chain_alpha, 5988); AT(chain_stereo, 5992); AT(chain_rotation, 5996);
AT(chain_bg_color, 6000); AT(chain_dirty_count, 6016); AT(chain_present_flags, 6020);
AT(chain_dirty_rect, 6024); AT(cbuf, 6040);
AT(blend_state, 6712); AT(depth_state, 6720); AT(raster_state, 6728); AT(depth_target, 6736);
AT(draw_count, 6744); AT(present_count, 6752); AT(srv, 6760); AT(sampler, 7016);
AT(objects, 7280); AT(stream, 89200); AT(payload, 154736); AT(frame, 220272); AT(arena, 285808);
#undef AT

_Static_assert(sizeof(DXGI_SWAP_CHAIN_DESC1) == 48 && sizeof(DXGI_PRESENT_PARAMETERS) == 32 &&
               sizeof(D3D11_TEXTURE2D_DESC) == 44 && sizeof(D3D11_QUERY_DESC) == 8 &&
               sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT) == 16 &&
               sizeof(D3D11_FEATURE_DATA_D3D11_OPTIONS) == 56 &&
               sizeof(D3D11_FEATURE_DATA_D3D11_OPTIONS1) == 16 &&
               sizeof(D3D11_DEPTH_STENCIL_DESC) == 52 &&
               sizeof(D3D11_RASTERIZER_DESC) == 40 &&
               sizeof(D3D11_SAMPLER_DESC) == 52,
               "D3D11.1 / DXGI 1.2 struct sizes");

enum {
    Device = 1, Context, Chain, Texture, View, Buffer, Layout, VertexShader, PixelShader,
    Query, ContextState, MultithreadSlot, Srv, Dsv, BlendState, DepthState, RasterState, SamplerState
};
enum { StageVS = 0, StagePS = 1, StageCS = 2 };

#define S ((int64_t)(uintptr_t)&state)
#define P(pointer) ((int64_t)(uintptr_t)(pointer))
#define U(value) ((int64_t)(UINT)(value))
#define FIELD(name) ((int64_t)offsetof(struct State, name))
#define ANY(function) ((void *)(function))

enum Status {
    NotFound = (int)0x887A0002, Unavailable = (int)0x887A0022, NotSupported = (int)0x887A0004
};

// --- F# ---------------------------------------------------------------------

int CoreCreateDevice(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t,
                     int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreCreateSwapChain(int64_t, int64_t, int64_t, int64_t);
int CoreCreateSwapChainForHwnd(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreQuery(int64_t, int64_t, int64_t, int64_t);
int CoreAddRef(int64_t, int64_t);
int CoreRelease(int64_t, int64_t);
void CoreGive(int64_t, int64_t, int64_t);
void CoreZero(int64_t, int64_t);
int CoreCreateBuffer(int64_t, int64_t, int64_t, int64_t);
int CoreCreateTexture2D(int64_t, int64_t, int64_t, int64_t);
int CoreCreateView(int64_t, int64_t, int64_t, int64_t);
int CoreCreateSrv(int64_t, int64_t, int64_t, int64_t);
int CoreCreateDsv(int64_t, int64_t, int64_t, int64_t);
int CoreCreateBlendState(int64_t, int64_t, int64_t, int64_t);
int CoreCreateDepthState(int64_t, int64_t, int64_t);
int CoreCreateRasterState(int64_t, int64_t, int64_t, int64_t);
int CoreCreateSamplerState(int64_t, int64_t, int64_t);
int CoreCreateLayout(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreCreateShader(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreCreateQuery(int64_t, int64_t, int64_t);
int CoreCreateContextState(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreFormatSupport(int64_t, int64_t);
int CoreMultisampleLevels(int64_t, int64_t, int64_t);
int CoreFeatureSupport(int64_t, int64_t, int64_t);
void CoreDescribe(int64_t, int64_t);
int CoreQueryDataSize(int64_t);
int CoreSetMaxFrameLatency(int64_t, int64_t);
int CoreGetMaxFrameLatency(int64_t, int64_t);
int CoreSetGpuPriority(int64_t, int64_t);
int CoreGetGpuPriority(int64_t, int64_t);
void CoreMtEnter(int64_t);
void CoreMtLeave(int64_t);
int CoreMtSetProtected(int64_t, int64_t);
int CoreMtGetProtected(int64_t);
void CoreUnsupported(int64_t);
void CoreSetObject(int64_t, int64_t, int64_t, int64_t);
void CoreSetVertexBuffers(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreGetVertexBuffers(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreSetIndexBuffer(int64_t, int64_t, int64_t, int64_t);
void CoreGetIndexBuffer(int64_t, int64_t, int64_t, int64_t);
void CoreSetConstantBuffers(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreGetConstantBuffers(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreSetShaderResources(int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreGetShaderResources(int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreSetSamplers(int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreGetSamplers(int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreSetTopology(int64_t, int64_t);
void CoreSetTargets(int64_t, int64_t, int64_t, int64_t);
void CoreGetTargets(int64_t, int64_t, int64_t, int64_t);
void CoreSetBlend(int64_t, int64_t, int64_t, int64_t);
void CoreGetBlend(int64_t, int64_t, int64_t, int64_t);
void CoreSetDepthState(int64_t, int64_t, int64_t);
void CoreGetDepthState(int64_t, int64_t, int64_t);
void CoreSetRasterState(int64_t, int64_t);
void CoreGetRasterState(int64_t, int64_t);
void CoreSetViewports(int64_t, int64_t, int64_t);
void CoreGetViewports(int64_t, int64_t, int64_t);
void CoreSetScissors(int64_t, int64_t, int64_t);
void CoreGetScissors(int64_t, int64_t, int64_t);
int CoreMap(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreUnmap(int64_t, int64_t, int64_t);
void CoreUpdate(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreCopySubresourceRegion(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreCopyResource(int64_t, int64_t, int64_t);
void CoreDiscardView(int64_t, int64_t, int64_t, int64_t);
void CoreDiscardResource(int64_t, int64_t);
void CoreClearView(int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreSwapContextState(int64_t, int64_t, int64_t);
void CoreBeginQuery(int64_t, int64_t);
void CoreEndQuery(int64_t, int64_t);
int CoreGetData(int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreClearTarget(int64_t, int64_t, int64_t);
void CoreClearDepthStencil(int64_t, int64_t, int64_t, int64_t, int64_t);
void CoreClearState(int64_t);
void CoreDraw(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CorePresent(int64_t, int64_t, int64_t, int64_t);
int CorePresent1(int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreGetBuffer(int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreResize(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int CoreGetChainDesc1(int64_t, int64_t, int64_t);
int CoreGetChainHwnd(int64_t, int64_t);
int CoreSetBgColor(int64_t, int64_t);
int CoreGetBgColor(int64_t, int64_t);
int CoreSetRotation(int64_t, int64_t);
int CoreGetRotation(int64_t, int64_t);

// Imported by F# as win64:RbtD3d11*.
int64_t RbtD3d11IsWindow(int64_t window) { return IsWindow((HWND)(uintptr_t)window) != 0; }
int64_t RbtD3d11WindowSize(int64_t window) {
#ifdef D3D11_DESKTOP
    RECT rc = {0, 0, 0, 0};
    if (window && GetClientRect((HWND)(uintptr_t)window, &rc)) {
        int32_t w = rc.right - rc.left;
        int32_t h = rc.bottom - rc.top;
        if (w > 0 && h > 0) return (int64_t)(uint32_t)w | ((int64_t)(uint32_t)h << 32);
    }
    return 0;
#else
    (void)window;
    return 0;
#endif
}
int64_t RbtD3d11Alloc(int64_t bytes) {
#ifdef D3D11_DESKTOP
    if (bytes <= 0) return 0;
    return (int64_t)(uintptr_t)VirtualAlloc(NULL, (SIZE_T)bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
#else
    (void)bytes;
    return 0;
#endif
}
void RbtD3d11Free(int64_t ptr) {
#ifdef D3D11_DESKTOP
    if (ptr) VirtualFree((LPVOID)(uintptr_t)ptr, 0, MEM_RELEASE);
#else
    (void)ptr;
#endif
}
int64_t RbtD3d11Submit(int64_t window, int64_t frame, int64_t bytes)
{
    struct RbtDirectGpuDesc *desc = rbtGpuDirectValid(g_rbtDirectGpu);
    if (desc && frame && bytes >= 28) {
        const uint32_t *hdr = (const uint32_t *)(uintptr_t)frame;
        return rbtGpuDirectSubmitBatch(desc, hdr, (uint32_t)bytes, hdr[3]) != 0;
    }
    HWND top = d3d11TopWindow((HWND)(uintptr_t)window);
    BOOL ok = RbtSubmitGpu(top, (const uint32_t *)(uintptr_t)frame, (UINT)bytes);
    if (state.present_count < 16 || (state.present_count & 31) == 0)
        d3d11Log("Submit", (uint64_t)(uintptr_t)top, state.draw_count, (uint64_t)ok);
    return ok != 0;
}
int64_t RbtD3d11SubmitPresent1(int64_t window, int64_t frame, int64_t bytes,
                               int64_t surface, int64_t extentWH, int64_t dirtyFlags)
{
    struct RbtDirectGpuDesc *desc = rbtGpuDirectValid(g_rbtDirectGpu);
    if (desc && frame && bytes >= 28) {
        const uint32_t *hdr = (const uint32_t *)(uintptr_t)frame;
        const uint32_t w = (uint32_t)(extentWH & 0xffffffffu);
        const uint32_t h = (uint32_t)((uint64_t)extentWH >> 32);
        const uint32_t pflags = (uint32_t)(dirtyFlags & 0xffffffffu);
        const uint32_t dirtyCount = (uint32_t)((uint64_t)dirtyFlags >> 32);
        if (!rbtGpuDirectSubmitBatch(desc, hdr, (uint32_t)bytes, 0)) return 0;
        if (desc->vtbl.ring_present) {
            const uint32_t ringFlags = RBT_GPU_FLAG_PRESENT | (dirtyCount ? (1u << 4) : 0u) | (pflags & 0x200u);
            if (dirtyCount > 0 && desc->vtbl.ring_emit_cmd) {
                const uint64_t dirtyLT = ((uint64_t)(uint32_t)state.chain_dirty_rect[0])
                                       | (((uint64_t)(uint32_t)state.chain_dirty_rect[1]) << 32);
                const uint64_t dirtyRB = ((uint64_t)(uint32_t)state.chain_dirty_rect[2])
                                       | (((uint64_t)(uint32_t)state.chain_dirty_rect[3]) << 32);
                (void)rbtGpuDirectEmitCmd(desc, RBT_GPU_CMD_PRESENT, ringFlags,
                                          (uint64_t)surface, dirtyLT, dirtyRB, dirtyCount);
            }
            int ok = rbtGpuDirectPresent(desc, (uint64_t)surface, w, h, ringFlags) != 0;
            if (state.present_count < 16 || (state.present_count & 31) == 0)
                d3d11Log("Present1-direct", (uint64_t)surface, state.draw_count, (uint64_t)ok);
            return ok;
        }
        int ok = rbtGpuDirectSubmitBatch(desc, hdr, (uint32_t)bytes, (uint32_t)surface) != 0;
        if (state.present_count < 16 || (state.present_count & 31) == 0)
            d3d11Log("Present1-direct", (uint64_t)surface, state.draw_count, (uint64_t)ok);
        return ok;
    }
    HWND top = d3d11TopWindow((HWND)(uintptr_t)window);
    BOOL ok = RbtSubmitGpu(top, (const uint32_t *)(uintptr_t)frame, (UINT)bytes);
    if (state.present_count < 16 || (state.present_count & 31) == 0)
        d3d11Log("Present1", (uint64_t)(uintptr_t)top, state.draw_count, (uint64_t)ok);
    return ok != 0;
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
int64_t RbtD3d11DmaUploadTex(int64_t gpuHandle, int64_t cpuPtr, int64_t xy, int64_t wh, int64_t pitchFmt)
{
    struct RbtDirectGpuDesc *desc = rbtGpuDirectValid(g_rbtDirectGpu);
    if (!desc || !gpuHandle || !cpuPtr) return 0;
    const uint64_t gpuVa = rbtGpuDirectDmaGpuVa(desc, (const void *)(uintptr_t)cpuPtr);
    if (!gpuVa) return 0;
    const uint32_t x = (uint32_t)(xy & 0xffffffffu);
    const uint32_t y = (uint32_t)((uint64_t)xy >> 32);
    const uint32_t w = (uint32_t)(wh & 0xffffffffu);
    const uint32_t h = (uint32_t)((uint64_t)wh >> 32);
    const uint32_t pitch = (uint32_t)(pitchFmt & 0xffffffffu);
    const uint32_t fmt = (uint32_t)((uint64_t)pitchFmt >> 32);
    return rbtGpuDirectEmitDmaTex(desc, (uint64_t)gpuHandle, gpuVa, x, y, w, h, pitch, fmt) != 0;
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

static HRESULT WINAPI query(void *self, REFIID iid, void **out) {
    HRESULT hr = CoreQuery(S, P(self), P(iid), P(out));
    if (hr != S_OK) d3d11LogGuid("QI-miss", iid, hr);
    return hr;
}
static ULONG WINAPI addRef(void *self) { return (ULONG)CoreAddRef(S, P(self)); }
static ULONG WINAPI release(void *self) { return (ULONG)CoreRelease(S, P(self)); }
static void WINAPI getDevice(void *, ID3D11Device **out) { CoreGive(S, P(state.device), P(out)); }

static HRESULT WINAPI notImplemented(void) {
    d3d11Log("E_NOTIMPL", (uint64_t)(uintptr_t)__builtin_return_address(0), 0, 0);
    return E_NOTIMPL;
}
static HRESULT WINAPI setPrivateDataOk(void *, REFGUID, UINT, const void *) { return S_OK; }
static HRESULT WINAPI setPrivateDataIfOk(void *, REFGUID, const IUnknown *) { return S_OK; }
static HRESULT WINAPI getPrivateData(void *, REFGUID, UINT *size, void *)
{
    CoreZero(P(size), sizeof *size);
    return NotFound;
}
#define PRIVATE_DATA \
    .GetPrivateData = ANY(getPrivateData), .SetPrivateData = ANY(setPrivateDataOk), \
    .SetPrivateDataInterface = ANY(setPrivateDataIfOk)
#define UNKNOWN .QueryInterface = ANY(query), .AddRef = ANY(addRef), .Release = ANY(release)
#define CHILD UNKNOWN, .GetDevice = ANY(getDevice), PRIVATE_DATA

static void WINAPI setPriority(void *self, UINT value) { ((struct Object *)self)->extra = value; }
static UINT WINAPI getPriority(void *self) { return ((struct Object *)self)->extra; }
static void WINAPI bufferType(void *, D3D11_RESOURCE_DIMENSION *out) { *out = D3D11_RESOURCE_DIMENSION_BUFFER; }
static void WINAPI textureType(void *, D3D11_RESOURCE_DIMENSION *out) { *out = D3D11_RESOURCE_DIMENSION_TEXTURE2D; }
static void WINAPI describe(void *self, void *out) { CoreDescribe(P(self), P(out)); }
static UINT WINAPI queryDataSize(ID3D11Query *self) { return (UINT)CoreQueryDataSize(P(self)); }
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
static const ID3D11ShaderResourceViewVtbl srvMethods = {
    CHILD, .GetResource = ANY(viewResource), .GetDesc = ANY(describe),
};
static const ID3D11DepthStencilViewVtbl dsvMethods = {
    CHILD, .GetResource = ANY(viewResource), .GetDesc = ANY(describe),
};
static const ID3D11BlendState1Vtbl blendStateMethods = {
    CHILD, .GetDesc = ANY(describe), .GetDesc1 = ANY(describe),
};
static const ID3D11DepthStencilStateVtbl depthStateMethods = {
    CHILD, .GetDesc = ANY(describe),
};
static const ID3D11RasterizerState1Vtbl rasterStateMethods = {
    CHILD, .GetDesc = ANY(describe), .GetDesc1 = ANY(describe),
};
static const ID3D11SamplerStateVtbl samplerStateMethods = {
    CHILD, .GetDesc = ANY(describe),
};
static const ID3D11InputLayoutVtbl layoutMethods = {CHILD};
static const ID3D11VertexShaderVtbl vertexShaderMethods = {CHILD};
static const ID3D11PixelShaderVtbl pixelShaderMethods = {CHILD};
static const ID3D11QueryVtbl queryMethods = {
    CHILD, .GetDataSize = queryDataSize, .GetDesc = ANY(describe),
};
static const ID3DDeviceContextStateVtbl contextStateMethods = {CHILD};

// --- ID3D10Multithread (shared sub-interface on Device and Context) ---------

#define MT_OBJ(self) (P(self) - (int64_t)offsetof(struct Object, multithread))
static HRESULT WINAPI mtQuery(ID3D10Multithread *self, REFIID iid, void **out)
{
    return CoreQuery(S, MT_OBJ(self), P(iid), P(out));
}
static ULONG WINAPI mtAddRef(ID3D10Multithread *self) { return (ULONG)CoreAddRef(S, MT_OBJ(self)); }
static ULONG WINAPI mtRelease(ID3D10Multithread *self) { return (ULONG)CoreRelease(S, MT_OBJ(self)); }
static void WINAPI mtEnter(ID3D10Multithread *) { CoreMtEnter(S); }
static void WINAPI mtLeave(ID3D10Multithread *) { CoreMtLeave(S); }
static BOOL WINAPI mtSetProtected(ID3D10Multithread *, BOOL enable)
{
    return CoreMtSetProtected(S, enable != 0) != 0;
}
static BOOL WINAPI mtGetProtected(ID3D10Multithread *) { return CoreMtGetProtected(S) != 0; }

static const ID3D10MultithreadVtbl multithreadMethods = {
    .QueryInterface = mtQuery, .AddRef = mtAddRef, .Release = mtRelease,
    .Enter = mtEnter, .Leave = mtLeave,
    .SetMultithreadProtected = mtSetProtected, .GetMultithreadProtected = mtGetProtected,
};

// --- ID3D11Device1 ----------------------------------------------------------

static HRESULT WINAPI createBuffer(ID3D11Device1 *, const D3D11_BUFFER_DESC *desc,
                                   const D3D11_SUBRESOURCE_DATA *data, ID3D11Buffer **out)
{
    HRESULT hr = CoreCreateBuffer(S, P(desc), P(data), P(out));
    if (hr != S_OK && desc) d3d11Log("CreateBuf-fail", desc->ByteWidth, ((uint64_t)desc->Usage << 32) | desc->BindFlags, (uint32_t)hr);
    return hr;
}

static HRESULT WINAPI createTexture2D(ID3D11Device1 *, const D3D11_TEXTURE2D_DESC *desc,
                                      const D3D11_SUBRESOURCE_DATA *data, ID3D11Texture2D **out)
{
    HRESULT hr = CoreCreateTexture2D(S, P(desc), P(data), P(out));
    if (hr != S_OK && desc) d3d11Log("CreateTex2D-fail", ((uint64_t)desc->Width << 32) | desc->Height, ((uint64_t)desc->Format << 32) | desc->BindFlags, (uint32_t)hr);
    return hr;
}

static HRESULT WINAPI createView(ID3D11Device1 *, ID3D11Resource *resource,
                                 const D3D11_RENDER_TARGET_VIEW_DESC *desc, ID3D11RenderTargetView **out)
{
    HRESULT hr = CoreCreateView(S, P(resource), P(desc), P(out));
    if (hr != S_OK) d3d11Log("CreateRTV-fail", desc ? desc->Format : 0, desc ? desc->ViewDimension : 0, (uint32_t)hr);
    return hr;
}

static HRESULT WINAPI createSrv(ID3D11Device1 *, ID3D11Resource *resource,
                                const D3D11_SHADER_RESOURCE_VIEW_DESC *desc, ID3D11ShaderResourceView **out)
{
    HRESULT hr = CoreCreateSrv(S, P(resource), P(desc), P(out));
    if (hr != S_OK) d3d11Log("CreateSRV-fail", desc ? desc->Format : 0, desc ? desc->ViewDimension : 0, (uint32_t)hr);
    return hr;
}

static HRESULT WINAPI createDsv(ID3D11Device1 *, ID3D11Resource *resource,
                                const D3D11_DEPTH_STENCIL_VIEW_DESC *desc, ID3D11DepthStencilView **out)
{
    HRESULT hr = CoreCreateDsv(S, P(resource), P(desc), P(out));
    if (hr != S_OK) d3d11Log("CreateDSV-fail", desc ? desc->Format : 0, desc ? desc->ViewDimension : 0, (uint32_t)hr);
    return hr;
}

static HRESULT WINAPI createBlendState(ID3D11Device1 *, const D3D11_BLEND_DESC *desc, ID3D11BlendState **out)
{
    return CoreCreateBlendState(S, P(desc), 0, P(out));
}

static HRESULT WINAPI createBlendState1(ID3D11Device1 *, const D3D11_BLEND_DESC1 *desc, ID3D11BlendState1 **out)
{
    return CoreCreateBlendState(S, P(desc), 1, P(out));
}

static HRESULT WINAPI createDepthState(ID3D11Device1 *, const D3D11_DEPTH_STENCIL_DESC *desc, ID3D11DepthStencilState **out)
{
    return CoreCreateDepthState(S, P(desc), P(out));
}

static HRESULT WINAPI createRasterState(ID3D11Device1 *, const D3D11_RASTERIZER_DESC *desc, ID3D11RasterizerState **out)
{
    return CoreCreateRasterState(S, P(desc), 0, P(out));
}

static HRESULT WINAPI createRasterState1(ID3D11Device1 *, const D3D11_RASTERIZER_DESC1 *desc, ID3D11RasterizerState1 **out)
{
    return CoreCreateRasterState(S, P(desc), 1, P(out));
}

static HRESULT WINAPI createSamplerState(ID3D11Device1 *, const D3D11_SAMPLER_DESC *desc, ID3D11SamplerState **out)
{
    return CoreCreateSamplerState(S, P(desc), P(out));
}

static HRESULT WINAPI createLayout(ID3D11Device1 *, const D3D11_INPUT_ELEMENT_DESC *elements, UINT count,
                                   const void *code, SIZE_T length, ID3D11InputLayout **out)
{
    HRESULT hr = CoreCreateLayout(S, P(elements), U(count), P(code), (int64_t)length, P(out));
    if (hr != S_OK) d3d11Log("CreateLayout-fail", count, (uint64_t)length, (uint32_t)hr);
    return hr;
}

static HRESULT WINAPI createVertexShader(ID3D11Device1 *, const void *code, SIZE_T length,
                                         ID3D11ClassLinkage *linkage, ID3D11VertexShader **out)
{
    HRESULT hr = CoreCreateShader(S, VertexShader, P(code), (int64_t)length, P(linkage), P(out));
    if (hr != S_OK) d3d11Log("CreateVS-fail", (uint64_t)length, 0, (uint32_t)hr);
    return hr;
}

static HRESULT WINAPI createPixelShader(ID3D11Device1 *, const void *code, SIZE_T length,
                                        ID3D11ClassLinkage *linkage, ID3D11PixelShader **out)
{
    HRESULT hr = CoreCreateShader(S, PixelShader, P(code), (int64_t)length, P(linkage), P(out));
    if (hr != S_OK) d3d11Log("CreatePS-fail", (uint64_t)length, 0, (uint32_t)hr);
    return hr;
}

static HRESULT WINAPI createQuery(ID3D11Device1 *, const D3D11_QUERY_DESC *desc, ID3D11Query **out)
{
    return CoreCreateQuery(S, P(desc), P(out));
}

static HRESULT WINAPI formatSupport(ID3D11Device1 *, DXGI_FORMAT format, UINT *out)
{
    return CoreFormatSupport(U(format), P(out));
}

static HRESULT WINAPI multisampleLevels(ID3D11Device1 *, DXGI_FORMAT format, UINT count, UINT *out)
{
    return CoreMultisampleLevels(U(format), U(count), P(out));
}

static void WINAPI counterInfo(ID3D11Device1 *, D3D11_COUNTER_INFO *out) { CoreZero(P(out), sizeof *out); }

static HRESULT WINAPI featureSupport(ID3D11Device1 *, D3D11_FEATURE feature, void *data, UINT size)
{
    return CoreFeatureSupport(U(feature), P(data), U(size));
}

static D3D_FEATURE_LEVEL WINAPI featureLevel(ID3D11Device1 *) { return (D3D_FEATURE_LEVEL)state.level; }
static UINT WINAPI creationFlags(ID3D11Device1 *) { return state.flags; }
static HRESULT WINAPI removedReason(ID3D11Device1 *) { return (HRESULT)state.removed; }
static void WINAPI getContext(ID3D11Device1 *, ID3D11DeviceContext **out) { CoreGive(S, P(state.context), P(out)); }
static void WINAPI getContext1(ID3D11Device1 *, ID3D11DeviceContext1 **out) { CoreGive(S, P(state.context), P(out)); }
static HRESULT WINAPI setExceptionMode(ID3D11Device1 *, UINT flags) { return flags ? E_NOTIMPL : S_OK; }
static UINT WINAPI getExceptionMode(ID3D11Device1 *) { return 0; }
static HRESULT WINAPI createContextState(ID3D11Device1 *, UINT flags, const D3D_FEATURE_LEVEL *levels,
                                         UINT count, UINT sdk, REFIID emulated,
                                         D3D_FEATURE_LEVEL *chosen, ID3DDeviceContextState **out)
{
    return CoreCreateContextState(S, U(flags), P(levels), U(count), U(sdk), P(emulated), P(chosen), P(out));
}

static const ID3D11Device1Vtbl deviceMethods = {
    UNKNOWN, PRIVATE_DATA,
    .CreateBuffer = createBuffer, .CreateTexture2D = createTexture2D,
    .CreateRenderTargetView = createView,
    .CreateShaderResourceView = createSrv,
    .CreateDepthStencilView = createDsv,
    .CreateInputLayout = createLayout,
    .CreateVertexShader = createVertexShader, .CreatePixelShader = createPixelShader,
    .CreateBlendState = createBlendState,
    .CreateDepthStencilState = createDepthState,
    .CreateRasterizerState = createRasterState,
    .CreateSamplerState = createSamplerState,
    .CreateQuery = createQuery,
    .CheckFormatSupport = formatSupport, .CheckMultisampleQualityLevels = multisampleLevels,
    .CheckCounterInfo = counterInfo, .CheckFeatureSupport = featureSupport,
    .GetFeatureLevel = featureLevel, .GetCreationFlags = creationFlags,
    .GetDeviceRemovedReason = removedReason, .GetImmediateContext = getContext,
    .SetExceptionMode = setExceptionMode, .GetExceptionMode = getExceptionMode,
    .CreateTexture1D = ANY(notImplemented), .CreateTexture3D = ANY(notImplemented),
    .CreateUnorderedAccessView = ANY(notImplemented),
    .CreateGeometryShader = ANY(notImplemented),
    .CreateGeometryShaderWithStreamOutput = ANY(notImplemented), .CreateHullShader = ANY(notImplemented),
    .CreateDomainShader = ANY(notImplemented), .CreateComputeShader = ANY(notImplemented),
    .CreateClassLinkage = ANY(notImplemented),
    .CreatePredicate = ANY(notImplemented),
    .CreateCounter = ANY(notImplemented), .CreateDeferredContext = ANY(notImplemented),
    .OpenSharedResource = ANY(notImplemented), .CheckCounter = ANY(notImplemented),
    // ID3D11Device1
    .GetImmediateContext1 = getContext1,
    .CreateDeferredContext1 = ANY(notImplemented),
    .CreateBlendState1 = createBlendState1,
    .CreateRasterizerState1 = createRasterState1,
    .CreateDeviceContextState = createContextState,
    .OpenSharedResource1 = ANY(notImplemented),
    .OpenSharedResourceByName = ANY(notImplemented),
};

// --- IDXGIDevice2, the device's DXGI interface ------------------------------

#define DEVICE(self) (P(self) - (int64_t)offsetof(struct Object, dxgi))
static HRESULT WINAPI dxgiQuery(IDXGIDevice2 *self, REFIID iid, void **out)
{
    return CoreQuery(S, DEVICE(self), P(iid), P(out));
}
static ULONG WINAPI dxgiAddRef(IDXGIDevice2 *self) { return (ULONG)CoreAddRef(S, DEVICE(self)); }
static ULONG WINAPI dxgiRelease(IDXGIDevice2 *self) { return (ULONG)CoreRelease(S, DEVICE(self)); }

static HRESULT queryParent(void *object, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    return object ? IUnknown_QueryInterface((IUnknown *)object, iid, out) : NotFound;
}
static HRESULT WINAPI dxgiParent(IDXGIDevice2 *, REFIID iid, void **out) { return queryParent(state.adapter, iid, out); }
static HRESULT WINAPI dxgiAdapter(IDXGIDevice2 *, IDXGIAdapter **out)
{
    return queryParent(state.adapter, &IID_IDXGIAdapter, (void **)out);
}
static HRESULT WINAPI dxgiSetPriority(IDXGIDevice2 *, INT priority) { return CoreSetGpuPriority(S, priority); }
static HRESULT WINAPI dxgiGetPriority(IDXGIDevice2 *, INT *out) { return CoreGetGpuPriority(S, P(out)); }
static HRESULT WINAPI dxgiSetMaxLatency(IDXGIDevice2 *, UINT maxLatency)
{
    return CoreSetMaxFrameLatency(S, U(maxLatency));
}
static HRESULT WINAPI dxgiGetMaxLatency(IDXGIDevice2 *, UINT *out) { return CoreGetMaxFrameLatency(S, P(out)); }
static HRESULT WINAPI dxgiOfferResources(IDXGIDevice2 *, UINT count, IDXGIResource *const *resources,
                                         DXGI_OFFER_RESOURCE_PRIORITY)
{
    return (count && !resources) ? E_INVALIDARG : S_OK;
}
static HRESULT WINAPI dxgiReclaimResources(IDXGIDevice2 *, UINT count, IDXGIResource *const *resources, BOOL *discarded)
{
    if (count && !resources) return E_INVALIDARG;
    if (discarded) CoreZero(P(discarded), U(count) * sizeof(BOOL));
    return S_OK;
}
static HRESULT WINAPI dxgiEnqueueSetEvent(IDXGIDevice2 *, HANDLE event) { return event ? S_OK : E_INVALIDARG; }

static const IDXGIDevice2Vtbl dxgiMethods = {
    .QueryInterface = dxgiQuery, .AddRef = dxgiAddRef, .Release = dxgiRelease, PRIVATE_DATA,
    .GetParent = dxgiParent, .GetAdapter = dxgiAdapter, .CreateSurface = ANY(notImplemented),
    .QueryResourceResidency = ANY(notImplemented),
    .SetGPUThreadPriority = dxgiSetPriority, .GetGPUThreadPriority = dxgiGetPriority,
    .SetMaximumFrameLatency = dxgiSetMaxLatency, .GetMaximumFrameLatency = dxgiGetMaxLatency,
    .OfferResources = dxgiOfferResources, .ReclaimResources = dxgiReclaimResources,
    .EnqueueSetEvent = dxgiEnqueueSetEvent,
};

// --- IDXGIResource (sub-interface on Texture2D & Buffer at Object.dxgi) -----

static HRESULT WINAPI resDxgiDevice(IDXGIResource *, REFIID iid, void **out)
{
    return CoreQuery(S, P(state.device), P(iid), P(out));
}
static HRESULT WINAPI resSharedHandle(IDXGIResource *self, HANDLE *out)
{
    if (!out) return E_POINTER;
    *out = (HANDLE)(uintptr_t)DEVICE(self);
    return S_OK;
}
static HRESULT WINAPI resGetUsage(IDXGIResource *self, DXGI_USAGE *out)
{
    if (!out) return E_POINTER;
    const struct Object *o = (const struct Object *)(uintptr_t)DEVICE(self);
    DXGI_USAGE u = 0;
    if (o->kind == Texture) {
        const uint32_t bind = o->desc[8]; // OTexBind (offset 96 - 64 = 32 = desc[8])
        if (bind & 0x20u) u |= DXGI_USAGE_RENDER_TARGET_OUTPUT;
        if (bind & 0x08u) u |= DXGI_USAGE_SHADER_INPUT;
        if (o->desc[17] & 1u) u |= DXGI_USAGE_BACK_BUFFER; // OTexFlags (offset 132 - 64 = 68 = desc[17])
    } else if (o->kind == Buffer) {
        const uint32_t bind = o->desc[2];
        if (bind & 0x08u) u |= DXGI_USAGE_SHADER_INPUT;
    }
    *out = u;
    return S_OK;
}
static HRESULT WINAPI resSetPriority(IDXGIResource *self, UINT prio)
{
    ((struct Object *)(uintptr_t)DEVICE(self))->extra = prio;
    return S_OK;
}
static HRESULT WINAPI resGetPriority(IDXGIResource *self, UINT *out)
{
    if (!out) return E_POINTER;
    *out = ((const struct Object *)(uintptr_t)DEVICE(self))->extra;
    return S_OK;
}
static const IDXGIResourceVtbl dxgiResourceMethods = {
    .QueryInterface = ANY(dxgiQuery), .AddRef = ANY(dxgiAddRef), .Release = ANY(dxgiRelease), PRIVATE_DATA,
    .GetParent = resDxgiDevice, .GetDevice = resDxgiDevice,
    .GetSharedHandle = resSharedHandle, .GetUsage = resGetUsage,
    .SetEvictionPriority = resSetPriority, .GetEvictionPriority = resGetPriority,
};

// --- IDXGISwapChain1 --------------------------------------------------------

static HRESULT WINAPI chainParent(IDXGISwapChain1 *, REFIID iid, void **out) { return queryParent(state.factory, iid, out); }
static HRESULT WINAPI chainDevice(IDXGISwapChain1 *, REFIID iid, void **out)
{
    return CoreQuery(S, P(state.device), P(iid), P(out));
}
static HRESULT WINAPI present(IDXGISwapChain1 *self, UINT interval, UINT flags)
{
    return CorePresent(S, P(self), U(interval), U(flags));
}
static HRESULT WINAPI getBuffer(IDXGISwapChain1 *self, UINT index, REFIID iid, void **out)
{
    return CoreGetBuffer(S, P(self), U(index), P(iid), P(out));
}
static HRESULT WINAPI setFullscreen(IDXGISwapChain1 *, BOOL fullscreen, IDXGIOutput *)
{
    return fullscreen ? Unavailable : S_OK;
}
static HRESULT WINAPI getFullscreen(IDXGISwapChain1 *, BOOL *fullscreen, IDXGIOutput **output)
{
    CoreZero(P(fullscreen), sizeof *fullscreen);
    CoreZero(P(output), sizeof *output);
    return S_OK;
}
static HRESULT WINAPI chainDesc(IDXGISwapChain1 *self, DXGI_SWAP_CHAIN_DESC *out)
{
    if (!out) return E_INVALIDARG;
    CoreDescribe(P(self), P(out));
    return S_OK;
}
static HRESULT WINAPI resizeBuffers(IDXGISwapChain1 *self, UINT count, UINT width, UINT height,
                                    DXGI_FORMAT format, UINT flags)
{
    return CoreResize(S, P(self), U(count), U(width), U(height), U(format), U(flags));
}
static HRESULT WINAPI unavailable(void) { return Unavailable; }
static HRESULT WINAPI notSupported(void) { return NotSupported; }
static HRESULT WINAPI presentCount(IDXGISwapChain1 *self, UINT *out)
{
    if (!out) return E_INVALIDARG;
    *out = ((struct Object *)self)->extra;
    return S_OK;
}
static HRESULT WINAPI chainDesc1(IDXGISwapChain1 *self, DXGI_SWAP_CHAIN_DESC1 *out)
{
    return CoreGetChainDesc1(S, P(self), P(out));
}
static HRESULT WINAPI chainFullscreenDesc(IDXGISwapChain1 *, DXGI_SWAP_CHAIN_FULLSCREEN_DESC *out)
{
    if (!out) return (HRESULT)0x887A0001;
    CoreZero(P(out), sizeof *out);
    out->RefreshRate.Numerator = 60;
    out->RefreshRate.Denominator = 1;
    out->Windowed = TRUE;
    return S_OK;
}
static HRESULT WINAPI chainHwnd(IDXGISwapChain1 *self, HWND *out) { return CoreGetChainHwnd(P(self), P(out)); }
static HRESULT WINAPI chainCoreWindow(IDXGISwapChain1 *, REFIID, void **out)
{
    if (out) *out = NULL;
    return (HRESULT)0x887A0001;
}
static HRESULT WINAPI present1(IDXGISwapChain1 *self, UINT interval, UINT flags,
                               const DXGI_PRESENT_PARAMETERS *params)
{
    return CorePresent1(S, P(self), U(interval), U(flags), P(params));
}
static BOOL WINAPI isTempMono(IDXGISwapChain1 *) { return FALSE; }
static HRESULT WINAPI restrictOutput(IDXGISwapChain1 *, IDXGIOutput **out)
{
    if (out) *out = NULL;
    return NotFound;
}
static HRESULT WINAPI setBgColor(IDXGISwapChain1 *, const DXGI_RGBA *color) { return CoreSetBgColor(S, P(color)); }
static HRESULT WINAPI getBgColor(IDXGISwapChain1 *, DXGI_RGBA *out) { return CoreGetBgColor(S, P(out)); }
static HRESULT WINAPI setRotation(IDXGISwapChain1 *, DXGI_MODE_ROTATION rot) { return CoreSetRotation(S, U(rot)); }
static HRESULT WINAPI getRotation(IDXGISwapChain1 *, DXGI_MODE_ROTATION *out) { return CoreGetRotation(S, P(out)); }

static const IDXGISwapChain1Vtbl chainMethods = {
    UNKNOWN, PRIVATE_DATA, .GetParent = chainParent, .GetDevice = chainDevice,
    .Present = present, .GetBuffer = getBuffer, .SetFullscreenState = setFullscreen,
    .GetFullscreenState = getFullscreen, .GetDesc = chainDesc, .ResizeBuffers = resizeBuffers,
    .ResizeTarget = ANY(unavailable), .GetContainingOutput = ANY(notSupported),
    .GetFrameStatistics = ANY(notSupported), .GetLastPresentCount = presentCount,
    .GetDesc1 = chainDesc1, .GetFullscreenDesc = chainFullscreenDesc,
    .GetHwnd = chainHwnd, .GetCoreWindow = chainCoreWindow,
    .Present1 = present1, .IsTemporaryMonoSupported = isTempMono,
    .GetRestrictToOutput = restrictOutput, .SetBackgroundColor = setBgColor,
    .GetBackgroundColor = getBgColor, .SetRotation = setRotation, .GetRotation = getRotation,
};

// --- ID3D11DeviceContext1 ---------------------------------------------------

static void WINAPI setVertexShader(ID3D11DeviceContext1 *, ID3D11VertexShader *shader, ID3D11ClassInstance *const *, UINT)
{
    CoreSetObject(S, FIELD(vertex_shader), VertexShader, P(shader));
}
static void WINAPI setPixelShader(ID3D11DeviceContext1 *, ID3D11PixelShader *shader, ID3D11ClassInstance *const *, UINT)
{
    CoreSetObject(S, FIELD(pixel_shader), PixelShader, P(shader));
}
static void WINAPI setLayout(ID3D11DeviceContext1 *, ID3D11InputLayout *layout)
{
    CoreSetObject(S, FIELD(layout), Layout, P(layout));
}
static void WINAPI getVertexShader(ID3D11DeviceContext1 *, ID3D11VertexShader **out, ID3D11ClassInstance **, UINT *count)
{
    CoreGive(S, (int64_t)state.vertex_shader, P(out));
    CoreZero(P(count), sizeof *count);
}
static void WINAPI getPixelShader(ID3D11DeviceContext1 *, ID3D11PixelShader **out, ID3D11ClassInstance **, UINT *count)
{
    CoreGive(S, (int64_t)state.pixel_shader, P(out));
    CoreZero(P(count), sizeof *count);
}
static void WINAPI getLayout(ID3D11DeviceContext1 *, ID3D11InputLayout **out)
{
    CoreGive(S, (int64_t)state.layout, P(out));
}

static void WINAPI vsSetCB(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer *const *bufs)
{
    CoreSetConstantBuffers(S, StageVS, U(start), U(count), P(bufs), 0, 0);
}
static void WINAPI psSetCB(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer *const *bufs)
{
    CoreSetConstantBuffers(S, StagePS, U(start), U(count), P(bufs), 0, 0);
}
static void WINAPI csSetCB(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer *const *bufs)
{
    CoreSetConstantBuffers(S, StageCS, U(start), U(count), P(bufs), 0, 0);
}
static void WINAPI vsGetCB(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer **bufs)
{
    CoreGetConstantBuffers(S, StageVS, U(start), U(count), P(bufs), 0, 0);
}
static void WINAPI psGetCB(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer **bufs)
{
    CoreGetConstantBuffers(S, StagePS, U(start), U(count), P(bufs), 0, 0);
}
static void WINAPI csGetCB(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer **bufs)
{
    CoreGetConstantBuffers(S, StageCS, U(start), U(count), P(bufs), 0, 0);
}
static void WINAPI vsSetCB1(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer *const *bufs,
                            const UINT *first, const UINT *num)
{
    CoreSetConstantBuffers(S, StageVS, U(start), U(count), P(bufs), P(first), P(num));
}
static void WINAPI psSetCB1(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer *const *bufs,
                            const UINT *first, const UINT *num)
{
    CoreSetConstantBuffers(S, StagePS, U(start), U(count), P(bufs), P(first), P(num));
}
static void WINAPI csSetCB1(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer *const *bufs,
                            const UINT *first, const UINT *num)
{
    CoreSetConstantBuffers(S, StageCS, U(start), U(count), P(bufs), P(first), P(num));
}
static void WINAPI vsGetCB1(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer **bufs,
                            UINT *first, UINT *num)
{
    CoreGetConstantBuffers(S, StageVS, U(start), U(count), P(bufs), P(first), P(num));
}
static void WINAPI psGetCB1(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer **bufs,
                            UINT *first, UINT *num)
{
    CoreGetConstantBuffers(S, StagePS, U(start), U(count), P(bufs), P(first), P(num));
}
static void WINAPI csGetCB1(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer **bufs,
                            UINT *first, UINT *num)
{
    CoreGetConstantBuffers(S, StageCS, U(start), U(count), P(bufs), P(first), P(num));
}

static void WINAPI vsSetSRV(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11ShaderResourceView *const *views)
{
    CoreSetShaderResources(S, StageVS, U(start), U(count), P(views));
}
static void WINAPI psSetSRV(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11ShaderResourceView *const *views)
{
    CoreSetShaderResources(S, StagePS, U(start), U(count), P(views));
}
static void WINAPI vsGetSRV(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11ShaderResourceView **views)
{
    CoreGetShaderResources(S, StageVS, U(start), U(count), P(views));
}
static void WINAPI psGetSRV(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11ShaderResourceView **views)
{
    CoreGetShaderResources(S, StagePS, U(start), U(count), P(views));
}
static void WINAPI vsSetSamplers(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11SamplerState *const *samplers)
{
    CoreSetSamplers(S, StageVS, U(start), U(count), P(samplers));
}
static void WINAPI psSetSamplers(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11SamplerState *const *samplers)
{
    CoreSetSamplers(S, StagePS, U(start), U(count), P(samplers));
}
static void WINAPI vsGetSamplers(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11SamplerState **samplers)
{
    CoreGetSamplers(S, StageVS, U(start), U(count), P(samplers));
}
static void WINAPI psGetSamplers(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11SamplerState **samplers)
{
    CoreGetSamplers(S, StagePS, U(start), U(count), P(samplers));
}

static void WINAPI setVertexBuffers(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer *const *buffers,
                                    const UINT *strides, const UINT *offsets)
{
    CoreSetVertexBuffers(S, U(start), U(count), P(buffers), P(strides), P(offsets));
}
static void WINAPI getVertexBuffers(ID3D11DeviceContext1 *, UINT start, UINT count, ID3D11Buffer **buffers,
                                    UINT *strides, UINT *offsets)
{
    CoreGetVertexBuffers(S, U(start), U(count), P(buffers), P(strides), P(offsets));
}
static void WINAPI setIndexBuffer(ID3D11DeviceContext1 *, ID3D11Buffer *buffer, DXGI_FORMAT format, UINT offset)
{
    CoreSetIndexBuffer(S, P(buffer), U(format), U(offset));
}
static void WINAPI getIndexBuffer(ID3D11DeviceContext1 *, ID3D11Buffer **buffer, DXGI_FORMAT *format, UINT *offset)
{
    CoreGetIndexBuffer(S, P(buffer), P(format), P(offset));
}
static void WINAPI setTopology(ID3D11DeviceContext1 *, D3D11_PRIMITIVE_TOPOLOGY topology) { CoreSetTopology(S, U(topology)); }
static void WINAPI getTopology(ID3D11DeviceContext1 *, D3D11_PRIMITIVE_TOPOLOGY *out)
{
    *out = (D3D11_PRIMITIVE_TOPOLOGY)state.topology;
}

static void WINAPI setTargets(ID3D11DeviceContext1 *, UINT count, ID3D11RenderTargetView *const *views,
                              ID3D11DepthStencilView *depth)
{
    CoreSetTargets(S, U(count), P(views), P(depth));
}
static void WINAPI setTargetsAndUavs(ID3D11DeviceContext1 *, UINT count, ID3D11RenderTargetView *const *views,
                                     ID3D11DepthStencilView *depth, UINT, UINT,
                                     ID3D11UnorderedAccessView *const *, const UINT *)
{
    CoreSetTargets(S, U(count), P(views), P(depth));
}
static void WINAPI getTargets(ID3D11DeviceContext1 *, UINT count, ID3D11RenderTargetView **views,
                              ID3D11DepthStencilView **depth)
{
    CoreGetTargets(S, U(count), P(views), P(depth));
}
static void WINAPI getTargetsAndUavs(ID3D11DeviceContext1 *, UINT count, ID3D11RenderTargetView **views,
                                     ID3D11DepthStencilView **depth, UINT, UINT uavs,
                                     ID3D11UnorderedAccessView **out)
{
    CoreGetTargets(S, U(count), P(views), P(depth));
    CoreZero(P(out), U(uavs) * 8);
}

static void WINAPI setBlend(ID3D11DeviceContext1 *, ID3D11BlendState *blend, const FLOAT *factor, UINT mask)
{
    CoreSetBlend(S, P(blend), P(factor), U(mask));
}
static void WINAPI getBlend(ID3D11DeviceContext1 *, ID3D11BlendState **blend, FLOAT *factor, UINT *mask)
{
    CoreGetBlend(S, P(blend), P(factor), P(mask));
}
static void WINAPI setDepthState(ID3D11DeviceContext1 *, ID3D11DepthStencilState *depth, UINT reference)
{
    CoreSetDepthState(S, P(depth), U(reference));
}
static void WINAPI getDepthState(ID3D11DeviceContext1 *, ID3D11DepthStencilState **depth, UINT *reference)
{
    CoreGetDepthState(S, P(depth), P(reference));
}
static void WINAPI setRasterState(ID3D11DeviceContext1 *, ID3D11RasterizerState *rs)
{
    CoreSetRasterState(S, P(rs));
}
static void WINAPI getRasterState(ID3D11DeviceContext1 *, ID3D11RasterizerState **rs)
{
    CoreGetRasterState(S, P(rs));
}
static void WINAPI setViewports(ID3D11DeviceContext1 *, UINT count, const D3D11_VIEWPORT *viewports)
{
    CoreSetViewports(S, U(count), P(viewports));
}
static void WINAPI getViewports(ID3D11DeviceContext1 *, UINT *count, D3D11_VIEWPORT *out)
{
    CoreGetViewports(S, P(count), P(out));
}
static void WINAPI setScissors(ID3D11DeviceContext1 *, UINT count, const D3D11_RECT *rects)
{
    CoreSetScissors(S, U(count), P(rects));
}
static void WINAPI getScissors(ID3D11DeviceContext1 *, UINT *count, D3D11_RECT *out)
{
    CoreGetScissors(S, P(count), P(out));
}

static HRESULT WINAPI map(ID3D11DeviceContext1 *, ID3D11Resource *resource, UINT subresource, D3D11_MAP type,
                          UINT flags, D3D11_MAPPED_SUBRESOURCE *out)
{
    return CoreMap(S, P(resource), U(subresource), U(type), U(flags), P(out));
}
static void WINAPI unmap(ID3D11DeviceContext1 *, ID3D11Resource *resource, UINT subresource)
{
    CoreUnmap(S, P(resource), U(subresource));
}
static void WINAPI update(ID3D11DeviceContext1 *, ID3D11Resource *resource, UINT subresource, const D3D11_BOX *box,
                          const void *source, UINT rowPitch, UINT depthPitch)
{
    CoreUpdate(S, P(resource), U(subresource), P(box), P(source), U(rowPitch), U(depthPitch));
}
static void WINAPI update1(ID3D11DeviceContext1 *, ID3D11Resource *resource, UINT subresource, const D3D11_BOX *box,
                           const void *source, UINT rowPitch, UINT depthPitch, UINT)
{
    CoreUpdate(S, P(resource), U(subresource), P(box), P(source), U(rowPitch), U(depthPitch));
}
static void WINAPI copySubresourceRegion(ID3D11DeviceContext1 *, ID3D11Resource *dst, UINT dstSub,
                                         UINT dstX, UINT dstY, UINT dstZ,
                                         ID3D11Resource *src, UINT srcSub, const D3D11_BOX *srcBox)
{
    CoreCopySubresourceRegion(S, P(dst), U(dstSub), U(dstX), U(dstY), U(dstZ), P(src), U(srcSub), P(srcBox));
}
static void WINAPI copySubresourceRegion1(ID3D11DeviceContext1 *, ID3D11Resource *dst, UINT dstSub,
                                          UINT dstX, UINT dstY, UINT dstZ,
                                          ID3D11Resource *src, UINT srcSub, const D3D11_BOX *srcBox, UINT)
{
    CoreCopySubresourceRegion(S, P(dst), U(dstSub), U(dstX), U(dstY), U(dstZ), P(src), U(srcSub), P(srcBox));
}
static void WINAPI copyResource(ID3D11DeviceContext1 *, ID3D11Resource *dst, ID3D11Resource *src)
{
    CoreCopyResource(S, P(dst), P(src));
}
static void WINAPI discardView(ID3D11DeviceContext1 *, ID3D11View *view) { CoreDiscardView(S, P(view), 0, 0); }
static void WINAPI discardView1(ID3D11DeviceContext1 *, ID3D11View *view, const D3D11_RECT *rects, UINT num)
{
    CoreDiscardView(S, P(view), P(rects), U(num));
}
static void WINAPI discardResource(ID3D11DeviceContext1 *, ID3D11Resource *res) { CoreDiscardResource(S, P(res)); }
static void WINAPI clearView(ID3D11DeviceContext1 *, ID3D11View *view, const FLOAT color[4],
                             const D3D11_RECT *rects, UINT num)
{
    CoreClearView(S, P(view), P(color), P(rects), U(num));
}
static void WINAPI swapContextState(ID3D11DeviceContext1 *, ID3DDeviceContextState *next,
                                    ID3DDeviceContextState **prev)
{
    CoreSwapContextState(S, P(next), P(prev));
}
static void WINAPI beginQuery(ID3D11DeviceContext1 *, ID3D11Asynchronous *async) { CoreBeginQuery(S, P(async)); }
static void WINAPI endQuery(ID3D11DeviceContext1 *, ID3D11Asynchronous *async) { CoreEndQuery(S, P(async)); }
static HRESULT WINAPI getData(ID3D11DeviceContext1 *, ID3D11Asynchronous *async, void *data, UINT size, UINT flags)
{
    return CoreGetData(S, P(async), P(data), U(size), U(flags));
}
static void WINAPI clearTarget(ID3D11DeviceContext1 *, ID3D11RenderTargetView *view, const FLOAT *color)
{
    CoreClearTarget(S, P(view), P(color));
}
static void WINAPI clearDepthStencil(ID3D11DeviceContext1 *, ID3D11DepthStencilView *dsv, UINT flags,
                                     FLOAT depth, UINT8 stencil)
{
    union { FLOAT f; uint32_t u; } d = { .f = depth };
    CoreClearDepthStencil(S, P(dsv), U(flags), U(d.u), U(stencil));
}

static void WINAPI draw(ID3D11DeviceContext1 *, UINT count, UINT first)
{
    CoreDraw(S, 0, U(count), 1, U(first), 0, 0);
}
static void WINAPI drawIndexed(ID3D11DeviceContext1 *, UINT count, UINT first, INT base)
{
    CoreDraw(S, 1, U(count), 1, U(first), base, 0);
}
static void WINAPI drawInstanced(ID3D11DeviceContext1 *, UINT count, UINT instances, UINT first, UINT firstInstance)
{
    CoreDraw(S, 0, U(count), U(instances), U(first), 0, U(firstInstance));
}
static void WINAPI drawIndexedInstanced(ID3D11DeviceContext1 *, UINT count, UINT instances, UINT first, INT base,
                                        UINT firstInstance)
{
    CoreDraw(S, 1, U(count), U(instances), U(first), base, U(firstInstance));
}

static void WINAPI clearState(ID3D11DeviceContext1 *) { CoreClearState(S); }
static void WINAPI flush(ID3D11DeviceContext1 *) {}
static D3D11_DEVICE_CONTEXT_TYPE WINAPI contextType(ID3D11DeviceContext1 *) { return D3D11_DEVICE_CONTEXT_IMMEDIATE; }
static UINT WINAPI contextFlags(ID3D11DeviceContext1 *) { return 0; }

static void WINAPI bindNothing(void) {}
static void WINAPI getNothing(ID3D11DeviceContext1 *, UINT, UINT count, void **out) { CoreZero(P(out), U(count) * 8); }
static void WINAPI getNothing1(ID3D11DeviceContext1 *, UINT, UINT count, void **out, UINT *first, UINT *num)
{
    CoreZero(P(out), U(count) * 8);
    CoreZero(P(first), U(count) * 4);
    CoreZero(P(num), U(count) * 4);
}
static void WINAPI getNoTargets(ID3D11DeviceContext1 *, UINT count, void **out) { CoreZero(P(out), U(count) * 8); }
static void WINAPI getNoShader(ID3D11DeviceContext1 *, void **out, ID3D11ClassInstance **, UINT *count)
{
    CoreZero(P(out), 8);
    CoreZero(P(count), sizeof *count);
}
static void WINAPI getNoPredicate(ID3D11DeviceContext1 *, ID3D11Predicate **out, BOOL *value)
{
    CoreZero(P(out), 8);
    CoreZero(P(value), sizeof *value);
}
static FLOAT WINAPI getMinLod(ID3D11DeviceContext1 *, ID3D11Resource *) { return 0.f; }
static void WINAPI unsupported(void) {
    d3d11Log("UNSUPPORTED", (uint64_t)(uintptr_t)__builtin_return_address(0), 0, 0);
    CoreUnsupported(S);
}

#define SET_NO_SRV_SAMPLER(stage) \
    .stage##SetShaderResources = ANY(bindNothing), .stage##SetSamplers = ANY(bindNothing), \
    .stage##GetShaderResources = ANY(getNothing), .stage##GetSamplers = ANY(getNothing)
#define NO_STAGE(stage) \
    SET_NO_SRV_SAMPLER(stage), .stage##SetConstantBuffers = ANY(bindNothing), \
    .stage##GetConstantBuffers = ANY(getNothing), \
    .stage##SetShader = ANY(bindNothing), .stage##GetShader = ANY(getNoShader)

static const ID3D11DeviceContext1Vtbl contextMethods = {
    CHILD,
    .VSSetShaderResources = vsSetSRV, .VSGetShaderResources = vsGetSRV,
    .VSSetSamplers = vsSetSamplers, .VSGetSamplers = vsGetSamplers,
    .VSSetConstantBuffers = vsSetCB, .VSGetConstantBuffers = vsGetCB,
    .VSSetShader = setVertexShader, .VSGetShader = getVertexShader,
    .PSSetShaderResources = psSetSRV, .PSGetShaderResources = psGetSRV,
    .PSSetSamplers = psSetSamplers, .PSGetSamplers = psGetSamplers,
    .PSSetConstantBuffers = psSetCB, .PSGetConstantBuffers = psGetCB,
    .PSSetShader = setPixelShader, .PSGetShader = getPixelShader,
    NO_STAGE(GS), NO_STAGE(HS), NO_STAGE(DS),
    SET_NO_SRV_SAMPLER(CS), .CSSetConstantBuffers = csSetCB, .CSGetConstantBuffers = csGetCB,
    .CSSetShader = ANY(bindNothing), .CSGetShader = ANY(getNoShader),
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
    .RSSetState = setRasterState, .RSGetState = getRasterState,
    .RSSetViewports = setViewports, .RSGetViewports = getViewports,
    .RSSetScissorRects = setScissors, .RSGetScissorRects = getScissors,
    .SOSetTargets = ANY(bindNothing), .SOGetTargets = ANY(getNoTargets),
    .SetPredication = ANY(bindNothing), .GetPredication = getNoPredicate,
    .Map = map, .Unmap = unmap, .UpdateSubresource = update,
    .CopySubresourceRegion = copySubresourceRegion, .CopyResource = copyResource,
    .ClearRenderTargetView = clearTarget,
    .ClearDepthStencilView = clearDepthStencil,
    .Draw = draw, .DrawIndexed = drawIndexed, .DrawInstanced = drawInstanced,
    .DrawIndexedInstanced = drawIndexedInstanced,
    .Begin = beginQuery, .End = endQuery, .GetData = getData,
    .ClearState = clearState, .Flush = flush, .GetType = contextType, .GetContextFlags = contextFlags,
    .GetResourceMinLOD = getMinLod,
    .GenerateMips = ANY(bindNothing),
    .SetResourceMinLOD = ANY(bindNothing),
    .ResolveSubresource = ANY(bindNothing),
    .DrawAuto = ANY(unsupported), .DrawIndexedInstancedIndirect = ANY(unsupported),
    .DrawInstancedIndirect = ANY(unsupported), .Dispatch = ANY(unsupported),
    .DispatchIndirect = ANY(unsupported), .CopyStructureCount = ANY(unsupported),
    .ClearUnorderedAccessViewUint = ANY(unsupported), .ClearUnorderedAccessViewFloat = ANY(unsupported),
    .ExecuteCommandList = ANY(unsupported), .FinishCommandList = ANY(notImplemented),
    // ID3D11DeviceContext1
    .CopySubresourceRegion1 = copySubresourceRegion1,
    .UpdateSubresource1 = update1,
    .DiscardResource = discardResource,
    .DiscardView = discardView,
    .VSSetConstantBuffers1 = vsSetCB1,
    .HSSetConstantBuffers1 = ANY(bindNothing),
    .DSSetConstantBuffers1 = ANY(bindNothing),
    .GSSetConstantBuffers1 = ANY(bindNothing),
    .PSSetConstantBuffers1 = psSetCB1,
    .CSSetConstantBuffers1 = csSetCB1,
    .VSGetConstantBuffers1 = vsGetCB1,
    .HSGetConstantBuffers1 = ANY(getNothing1),
    .DSGetConstantBuffers1 = ANY(getNothing1),
    .GSGetConstantBuffers1 = ANY(getNothing1),
    .PSGetConstantBuffers1 = psGetCB1,
    .CSGetConstantBuffers1 = csGetCB1,
    .SwapDeviceContextState = swapContextState,
    .ClearView = clearView,
    .DiscardView1 = discardView1,
};

// --- identity tables --------------------------------------------------------

// Indexed by object kind; slot 0 is IDXGIDevice2, slot 12 is ID3D10Multithread.
static const void *const vtables[] = {
    &dxgiMethods, &deviceMethods, &contextMethods, &chainMethods, &textureMethods,
    &viewMethods, &bufferMethods, &layoutMethods, &vertexShaderMethods, &pixelShaderMethods,
    &queryMethods, &contextStateMethods, &multithreadMethods,
    &srvMethods, &dsvMethods, &blendStateMethods, &depthStateMethods, &rasterStateMethods, &samplerStateMethods,
    &dxgiResourceMethods,
};

struct Interface { const IID *iid; uint32_t kinds, offset; };
_Static_assert(sizeof(struct Interface) == 16, "D3dObjects.fs interface layout");
#define K(kind) (1u << (kind))
#define RESOURCES (K(Texture) | K(Buffer))
#define VIEWS (K(View) | K(Srv) | K(Dsv))
#define STATES (K(BlendState) | K(DepthState) | K(RasterState) | K(SamplerState))
#define CHILDREN (RESOURCES | VIEWS | STATES | K(Context) | K(Layout) | K(VertexShader) | K(PixelShader) | K(Query) | K(ContextState))
#define DXGI offsetof(struct Object, dxgi)
#define MT offsetof(struct Object, multithread)
static const struct Interface interfaces[] = {
    {&IID_IUnknown, K(Device) | K(Chain) | CHILDREN, 0},
    {&IID_ID3D11Device, K(Device), 0},
    {&IID_ID3D11Device1, K(Device), 0},
    {&IID_IDXGIObject, K(Device), DXGI},
    {&IID_IDXGIDevice, K(Device), DXGI},
    {&IID_IDXGIDevice1, K(Device), DXGI},
    {&IID_IDXGIDevice2, K(Device), DXGI},
    {&IID_ID3D10Multithread, K(Device) | K(Context), MT},
    {&IID_ID3D11DeviceChild, CHILDREN, 0},
    {&IID_ID3D11DeviceContext, K(Context), 0},
    {&IID_ID3D11DeviceContext1, K(Context), 0},
    {&IID_ID3D11Resource, RESOURCES, 0},
    {&IID_IDXGIObject, RESOURCES, DXGI},
    {&IID_IDXGIDeviceSubObject, RESOURCES, DXGI},
    {&IID_IDXGIResource, RESOURCES, DXGI},
    {&IID_ID3D11Texture2D, K(Texture), 0},
    {&IID_ID3D11Buffer, K(Buffer), 0},
    {&IID_ID3D11View, VIEWS, 0},
    {&IID_ID3D11RenderTargetView, K(View), 0},
    {&IID_ID3D11ShaderResourceView, K(Srv), 0},
    {&IID_ID3D11DepthStencilView, K(Dsv), 0},
    {&IID_ID3D11BlendState, K(BlendState), 0},
    {&IID_ID3D11BlendState1, K(BlendState), 0},
    {&IID_ID3D11DepthStencilState, K(DepthState), 0},
    {&IID_ID3D11RasterizerState, K(RasterState), 0},
    {&IID_ID3D11RasterizerState1, K(RasterState), 0},
    {&IID_ID3D11SamplerState, K(SamplerState), 0},
    {&IID_ID3D11InputLayout, K(Layout), 0},
    {&IID_ID3D11VertexShader, K(VertexShader), 0},
    {&IID_ID3D11PixelShader, K(PixelShader), 0},
    {&IID_ID3D11Asynchronous, K(Query), 0},
    {&IID_ID3D11Query, K(Query), 0},
    {&IID_ID3DDeviceContextState, K(ContextState), 0},
    {&IID_IDXGIObject, K(Chain), 0},
    {&IID_IDXGIDeviceSubObject, K(Chain), 0},
    {&IID_IDXGISwapChain, K(Chain), 0},
    {&IID_IDXGISwapChain1, K(Chain), 0},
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
    HRESULT hr = CoreCreateDevice(S, P(vtables), P(interfaces), P(adapter), U(driver), P(software), U(flags),
                                  P(levels), U(levelCount), U(sdk), 0, 0, P(device), P(level), P(context));
    d3d11Log("CreateDevice", ((uint64_t)driver << 32) | flags, levelCount, (uint32_t)hr);
    return hr;
}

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

HRESULT WINAPI RbtD3D11CreateSwapChainHwnd(
    IUnknown *device, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1 *desc,
    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC *fsDesc, IDXGIOutput *restrictOut, IDXGISwapChain1 **out)
{
    HRESULT hr = CoreCreateSwapChainForHwnd(S, P(device), P(hwnd), P(desc), P(fsDesc), P(restrictOut), P(out));
    d3d11Log("CreateSCHwnd", (uint64_t)(uintptr_t)hwnd, desc ? (((uint64_t)desc->Width << 32) | desc->Height) : 0, (uint32_t)hr);
    return hr;
}
