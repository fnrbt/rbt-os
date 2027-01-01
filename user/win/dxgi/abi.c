// COM data layout for dxgi.dll: vtables, interface lists and static objects.
// Every method is implemented in Dxgi.fs, which mirrors the offsets below.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <dxgi.h>
#include <dxgi1_2.h>
#include <dxgi1_3.h>
#include "../win_protocol.h"

enum { PrivateSlots = 8, PrivateBytes = 256 };

struct PrivateData {
    uint32_t kind, size; // Kind: 0 free, 1 bytes, 2 interface.
    GUID name;
    BYTE data[PrivateBytes];
};

struct Object {
    const void *methods;
    struct Object *parent, *child;
    const GUID *const *interfaces; // Null-terminated.
    struct PrivateData *privateData;
    const WCHAR *name;
    HWND window;
    uint64_t refs;
};

_Static_assert(offsetof(struct PrivateData, size) == 4 && offsetof(struct PrivateData, name) == 8 &&
               offsetof(struct PrivateData, data) == 24 && sizeof(struct PrivateData) == 280,
               "Dxgi.fs private data layout");
_Static_assert(offsetof(struct Object, parent) == 8 && offsetof(struct Object, child) == 16 &&
               offsetof(struct Object, interfaces) == 24 && offsetof(struct Object, privateData) == 32 &&
               offsetof(struct Object, name) == 40 && offsetof(struct Object, window) == 48 &&
               offsetof(struct Object, refs) == 56, "Dxgi.fs object layout");
_Static_assert(offsetof(DXGI_ADAPTER_DESC1, VendorId) == 256 &&
               offsetof(DXGI_ADAPTER_DESC1, DedicatedVideoMemory) == 272 &&
               offsetof(DXGI_ADAPTER_DESC1, SharedSystemMemory) == 288 &&
               offsetof(DXGI_ADAPTER_DESC1, AdapterLuid) == 296 &&
               offsetof(DXGI_ADAPTER_DESC1, Flags) == 304 &&
               offsetof(DXGI_ADAPTER_DESC2, GraphicsPreemptionGranularity) == 308 &&
               offsetof(DXGI_ADAPTER_DESC2, ComputePreemptionGranularity) == 312 &&
               sizeof(DXGI_ADAPTER_DESC) == 304 && sizeof(DXGI_ADAPTER_DESC1) == 312 &&
               sizeof(DXGI_ADAPTER_DESC2) == 320,
               "Dxgi.fs adapter description layout");
_Static_assert(offsetof(DXGI_OUTPUT_DESC, DesktopCoordinates) == 64 &&
               offsetof(DXGI_OUTPUT_DESC, AttachedToDesktop) == 80 &&
               offsetof(DXGI_OUTPUT_DESC, Rotation) == 84 && offsetof(DXGI_OUTPUT_DESC, Monitor) == 88 &&
               sizeof(DXGI_OUTPUT_DESC) == 96, "Dxgi.fs output description layout");
_Static_assert(offsetof(DXGI_MODE_DESC, RefreshRate) == 8 && offsetof(DXGI_MODE_DESC, Format) == 16 &&
               sizeof(DXGI_MODE_DESC) == 28 && DXGI_FORMAT_B8G8R8A8_UNORM == 87,
               "Dxgi.fs mode layout");
_Static_assert(offsetof(DXGI_GAMMA_CONTROL_CAPABILITIES, MaxConvertedValue) == 4 &&
               sizeof(DXGI_GAMMA_CONTROL_CAPABILITIES) == 4116, "Dxgi.fs gamma layout");
_Static_assert(offsetof(DXGI_SWAP_CHAIN_DESC, OutputWindow) == 48 && sizeof(DXGI_SWAP_CHAIN_DESC) == 72,
               "Dxgi.fs swap chain description layout");
_Static_assert(WinCompactWidth == 320 && WinCompactHeight == 200, "Dxgi.fs display mode");

#ifdef D3D11_DESKTOP
static inline void dxgiDebugStr(const char *s, uint32_t len) {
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
static void dxgiLog(const char *tag, uint64_t a, uint64_t b, uint64_t c) {
    char buf[160];
    uint32_t n = 0;
    const char *p = "[DXGI] ";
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
    dxgiDebugStr(buf, n);
}
static void dxgiLogGuid(const char *tag, const GUID *g, HRESULT hr) {
    if (!g) { dxgiLog(tag, 0, 0, (uint64_t)(uint32_t)hr); return; }
    uint64_t hi = ((uint64_t)g->Data1 << 32) | ((uint64_t)g->Data2 << 16) | (uint64_t)g->Data3;
    uint64_t lo = 0;
    for (int i = 0; i < 8; ++i) lo = (lo << 8) | g->Data4[i];
    dxgiLog(tag, hi, lo, (uint64_t)(uint32_t)hr);
}
#else
#define dxgiLog(tag, a, b, c) ((void)0)
#define dxgiLogGuid(tag, g, hr) ((void)0)
#endif

// Methods shared by all three interfaces; self is always the object address.
HRESULT WINAPI DxgiQueryInterface(void *, REFIID, void **);
ULONG WINAPI DxgiAddRef(void *);
ULONG WINAPI DxgiRelease(void *);
HRESULT WINAPI DxgiSetPrivateData(void *, REFGUID, UINT, const void *);
HRESULT WINAPI DxgiSetPrivateDataInterface(void *, REFGUID, const IUnknown *);
HRESULT WINAPI DxgiGetPrivateData(void *, REFGUID, UINT *, void *);
HRESULT WINAPI DxgiGetParent(void *, REFIID, void **);
HRESULT WINAPI DxgiEnumChild(void *, UINT, void **);

static HRESULT WINAPI trQueryInterface(void *self, REFIID iid, void **out) {
    HRESULT hr = DxgiQueryInterface(self, iid, out);
    if (hr != S_OK) dxgiLogGuid("QI-miss", iid, hr);
    return hr;
}
static HRESULT WINAPI trEnumChild(void *self, UINT idx, void **out) {
    HRESULT hr = DxgiEnumChild(self, idx, out);
    dxgiLog("EnumChild", (uint64_t)(uintptr_t)self, idx, (uint32_t)hr);
    return hr;
}

HRESULT WINAPI DxgiMakeWindowAssociation(IDXGIFactory2 *, HWND, UINT);
HRESULT WINAPI DxgiGetWindowAssociation(IDXGIFactory2 *, HWND *);
HRESULT WINAPI DxgiCreateSwapChain(IDXGIFactory2 *, IUnknown *, DXGI_SWAP_CHAIN_DESC *, IDXGISwapChain **);
HRESULT WINAPI DxgiCreateSoftwareAdapter(IDXGIFactory2 *, HMODULE, IDXGIAdapter **);
BOOL WINAPI DxgiIsCurrent(IDXGIFactory2 *);
BOOL WINAPI DxgiIsWindowedStereoEnabled(IDXGIFactory2 *);
HRESULT WINAPI DxgiCreateSwapChainForHwnd(IDXGIFactory2 *, IUnknown *, HWND, const DXGI_SWAP_CHAIN_DESC1 *,
                                          const DXGI_SWAP_CHAIN_FULLSCREEN_DESC *, IDXGIOutput *, IDXGISwapChain1 **);
HRESULT WINAPI DxgiCreateSwapChainForCoreWindow(IDXGIFactory2 *, IUnknown *, IUnknown *,
                                                const DXGI_SWAP_CHAIN_DESC1 *, IDXGIOutput *, IDXGISwapChain1 **);
HRESULT WINAPI DxgiGetSharedResourceAdapterLuid(IDXGIFactory2 *, HANDLE, LUID *);
HRESULT WINAPI DxgiRegisterStatusWindow(IDXGIFactory2 *, HWND, UINT, DWORD *);
HRESULT WINAPI DxgiRegisterStatusEvent(IDXGIFactory2 *, HANDLE, DWORD *);
void WINAPI DxgiUnregisterStatus(IDXGIFactory2 *, DWORD);
HRESULT WINAPI DxgiCreateSwapChainForComposition(IDXGIFactory2 *, IUnknown *, const DXGI_SWAP_CHAIN_DESC1 *,
                                                 IDXGIOutput *, IDXGISwapChain1 **);

HRESULT WINAPI DxgiAdapterGetDesc(IDXGIAdapter2 *, DXGI_ADAPTER_DESC *);
HRESULT WINAPI DxgiAdapterGetDesc1(IDXGIAdapter2 *, DXGI_ADAPTER_DESC1 *);
HRESULT WINAPI DxgiAdapterGetDesc2(IDXGIAdapter2 *, DXGI_ADAPTER_DESC2 *);
HRESULT WINAPI DxgiCheckInterfaceSupport(IDXGIAdapter2 *, REFGUID, LARGE_INTEGER *);

HRESULT WINAPI DxgiOutputGetDesc(IDXGIOutput *, DXGI_OUTPUT_DESC *);
HRESULT WINAPI DxgiGetDisplayModeList(IDXGIOutput *, DXGI_FORMAT, UINT, UINT *, DXGI_MODE_DESC *);
HRESULT WINAPI DxgiFindClosestMatchingMode(IDXGIOutput *, const DXGI_MODE_DESC *, DXGI_MODE_DESC *, IUnknown *);
HRESULT WINAPI DxgiWaitForVBlank(IDXGIOutput *);
HRESULT WINAPI DxgiTakeOwnership(IDXGIOutput *, IUnknown *, BOOL);
void WINAPI DxgiReleaseOwnership(IDXGIOutput *);
HRESULT WINAPI DxgiGetGammaCapabilities(IDXGIOutput *, DXGI_GAMMA_CONTROL_CAPABILITIES *);
HRESULT WINAPI DxgiSetGammaControl(IDXGIOutput *, const DXGI_GAMMA_CONTROL *);
HRESULT WINAPI DxgiGetGammaControl(IDXGIOutput *, DXGI_GAMMA_CONTROL *);
HRESULT WINAPI DxgiSetDisplaySurface(IDXGIOutput *, IDXGISurface *);
HRESULT WINAPI DxgiGetDisplaySurfaceData(IDXGIOutput *, IDXGISurface *);
HRESULT WINAPI DxgiGetFrameStatistics(IDXGIOutput *, DXGI_FRAME_STATISTICS *);

// One F# entry serves several nominal COM types, hence the casts.
#define OBJECT_METHODS \
    .QueryInterface = (void *)trQueryInterface, .AddRef = (void *)DxgiAddRef, \
    .Release = (void *)DxgiRelease, .SetPrivateData = (void *)DxgiSetPrivateData, \
    .SetPrivateDataInterface = (void *)DxgiSetPrivateDataInterface, \
    .GetPrivateData = (void *)DxgiGetPrivateData, .GetParent = (void *)DxgiGetParent

static const IDXGIFactory2Vtbl factoryMethods = {
    OBJECT_METHODS,
    .EnumAdapters = (void *)trEnumChild,
    .MakeWindowAssociation = DxgiMakeWindowAssociation,
    .GetWindowAssociation = DxgiGetWindowAssociation,
    .CreateSwapChain = DxgiCreateSwapChain,
    .CreateSoftwareAdapter = DxgiCreateSoftwareAdapter,
    .EnumAdapters1 = (void *)trEnumChild,
    .IsCurrent = DxgiIsCurrent,
    .IsWindowedStereoEnabled = DxgiIsWindowedStereoEnabled,
    .CreateSwapChainForHwnd = DxgiCreateSwapChainForHwnd,
    .CreateSwapChainForCoreWindow = DxgiCreateSwapChainForCoreWindow,
    .GetSharedResourceAdapterLuid = DxgiGetSharedResourceAdapterLuid,
    .RegisterStereoStatusWindow = DxgiRegisterStatusWindow,
    .RegisterStereoStatusEvent = DxgiRegisterStatusEvent,
    .UnregisterStereoStatus = DxgiUnregisterStatus,
    .RegisterOcclusionStatusWindow = DxgiRegisterStatusWindow,
    .RegisterOcclusionStatusEvent = DxgiRegisterStatusEvent,
    .UnregisterOcclusionStatus = DxgiUnregisterStatus,
    .CreateSwapChainForComposition = DxgiCreateSwapChainForComposition,
};

static const IDXGIAdapter2Vtbl adapterMethods = {
    OBJECT_METHODS,
    .EnumOutputs = (void *)trEnumChild,
    .GetDesc = DxgiAdapterGetDesc,
    .CheckInterfaceSupport = DxgiCheckInterfaceSupport,
    .GetDesc1 = DxgiAdapterGetDesc1,
    .GetDesc2 = DxgiAdapterGetDesc2,
};

static const IDXGIOutputVtbl outputMethods = {
    OBJECT_METHODS,
    .GetDesc = DxgiOutputGetDesc,
    .GetDisplayModeList = DxgiGetDisplayModeList,
    .FindClosestMatchingMode = DxgiFindClosestMatchingMode,
    .WaitForVBlank = DxgiWaitForVBlank,
    .TakeOwnership = DxgiTakeOwnership,
    .ReleaseOwnership = DxgiReleaseOwnership,
    .GetGammaControlCapabilities = DxgiGetGammaCapabilities,
    .SetGammaControl = DxgiSetGammaControl,
    .GetGammaControl = DxgiGetGammaControl,
    .SetDisplaySurface = DxgiSetDisplaySurface,
    .GetDisplaySurfaceData = DxgiGetDisplaySurfaceData,
    .GetFrameStatistics = DxgiGetFrameStatistics,
};

static const GUID *const factoryInterfaces[] = {
    &IID_IUnknown, &IID_IDXGIObject, &IID_IDXGIFactory, &IID_IDXGIFactory1, &IID_IDXGIFactory2, NULL
};
static const GUID *const adapterInterfaces[] = {
    &IID_IUnknown, &IID_IDXGIObject, &IID_IDXGIAdapter, &IID_IDXGIAdapter1, &IID_IDXGIAdapter2, NULL
};
static const GUID *const outputInterfaces[] = {
    &IID_IUnknown, &IID_IDXGIObject, &IID_IDXGIOutput, NULL
};

static struct PrivateData factoryData[PrivateSlots], adapterData[PrivateSlots], outputData[PrivateSlots];

enum { Factory, Adapter, Output, Objects };
static struct Object objects[Objects] = {
    [Factory] = {.methods = &factoryMethods, .child = &objects[Adapter],
                 .interfaces = factoryInterfaces, .privateData = factoryData},
    [Adapter] = {.methods = &adapterMethods, .parent = &objects[Factory], .child = &objects[Output],
                 .interfaces = adapterInterfaces, .privateData = adapterData, .name = L"RBT Render/1"},
    [Output] = {.methods = &outputMethods, .parent = &objects[Adapter],
                .interfaces = outputInterfaces, .privateData = outputData, .name = L"\\\\.\\DISPLAY1"},
};

// The exports only supply the static factory's address.
HRESULT WINAPI DxgiCreateFactory(struct Object *, REFIID, void **);
HRESULT WINAPI DxgiCreateFactory2(struct Object *, UINT, REFIID, void **);

HRESULT WINAPI CreateDXGIFactory(REFIID iid, void **out)
{
    HRESULT hr = DxgiCreateFactory(&objects[Factory], iid, out);
    dxgiLogGuid("CreateFactory", iid, hr);
    return hr;
}

HRESULT WINAPI CreateDXGIFactory1(REFIID iid, void **out)
{
    HRESULT hr = DxgiCreateFactory(&objects[Factory], iid, out);
    dxgiLogGuid("CreateFactory1", iid, hr);
    return hr;
}

HRESULT WINAPI CreateDXGIFactory2(UINT flags, REFIID iid, void **out)
{
    HRESULT hr = DxgiCreateFactory2(&objects[Factory], flags, iid, out);
    dxgiLogGuid("CreateFactory2", iid, hr);
    return hr;
}

// Virtual calls on caller-owned interfaces stored as private data.
int64_t WINAPI DxgiCallAddRef(int64_t object)
{
    IUnknown *unknown = (IUnknown *)object;
    return unknown->lpVtbl->AddRef(unknown);
}

int64_t WINAPI DxgiCallRelease(int64_t object)
{
    IUnknown *unknown = (IUnknown *)object;
    return unknown->lpVtbl->Release(unknown);
}
