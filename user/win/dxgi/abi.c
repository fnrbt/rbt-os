// COM data layout for dxgi.dll: vtables, interface lists and static objects.
// Every method is implemented in Dxgi.fs, which mirrors the offsets below.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <dxgi.h>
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
_Static_assert(offsetof(DXGI_ADAPTER_DESC1, AdapterLuid) == 296 &&
               offsetof(DXGI_ADAPTER_DESC1, Flags) == 304 &&
               sizeof(DXGI_ADAPTER_DESC) == 304 && sizeof(DXGI_ADAPTER_DESC1) == 312,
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

// Methods shared by all three interfaces; self is always the object address.
HRESULT WINAPI DxgiQueryInterface(void *, REFIID, void **);
ULONG WINAPI DxgiAddRef(void *);
ULONG WINAPI DxgiRelease(void *);
HRESULT WINAPI DxgiSetPrivateData(void *, REFGUID, UINT, const void *);
HRESULT WINAPI DxgiSetPrivateDataInterface(void *, REFGUID, const IUnknown *);
HRESULT WINAPI DxgiGetPrivateData(void *, REFGUID, UINT *, void *);
HRESULT WINAPI DxgiGetParent(void *, REFIID, void **);
HRESULT WINAPI DxgiEnumChild(void *, UINT, void **);

HRESULT WINAPI DxgiMakeWindowAssociation(IDXGIFactory1 *, HWND, UINT);
HRESULT WINAPI DxgiGetWindowAssociation(IDXGIFactory1 *, HWND *);
HRESULT WINAPI DxgiCreateSwapChain(IDXGIFactory1 *, IUnknown *, DXGI_SWAP_CHAIN_DESC *, IDXGISwapChain **);
HRESULT WINAPI DxgiCreateSoftwareAdapter(IDXGIFactory1 *, HMODULE, IDXGIAdapter **);
BOOL WINAPI DxgiIsCurrent(IDXGIFactory1 *);

HRESULT WINAPI DxgiAdapterGetDesc(IDXGIAdapter1 *, DXGI_ADAPTER_DESC *);
HRESULT WINAPI DxgiAdapterGetDesc1(IDXGIAdapter1 *, DXGI_ADAPTER_DESC1 *);
HRESULT WINAPI DxgiCheckInterfaceSupport(IDXGIAdapter1 *, REFGUID, LARGE_INTEGER *);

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
    .QueryInterface = (void *)DxgiQueryInterface, .AddRef = (void *)DxgiAddRef, \
    .Release = (void *)DxgiRelease, .SetPrivateData = (void *)DxgiSetPrivateData, \
    .SetPrivateDataInterface = (void *)DxgiSetPrivateDataInterface, \
    .GetPrivateData = (void *)DxgiGetPrivateData, .GetParent = (void *)DxgiGetParent

static const IDXGIFactory1Vtbl factoryMethods = {
    OBJECT_METHODS,
    .EnumAdapters = (void *)DxgiEnumChild,
    .MakeWindowAssociation = DxgiMakeWindowAssociation,
    .GetWindowAssociation = DxgiGetWindowAssociation,
    .CreateSwapChain = DxgiCreateSwapChain,
    .CreateSoftwareAdapter = DxgiCreateSoftwareAdapter,
    .EnumAdapters1 = (void *)DxgiEnumChild,
    .IsCurrent = DxgiIsCurrent,
};

static const IDXGIAdapter1Vtbl adapterMethods = {
    OBJECT_METHODS,
    .EnumOutputs = (void *)DxgiEnumChild,
    .GetDesc = DxgiAdapterGetDesc,
    .CheckInterfaceSupport = DxgiCheckInterfaceSupport,
    .GetDesc1 = DxgiAdapterGetDesc1,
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
    &IID_IUnknown, &IID_IDXGIObject, &IID_IDXGIFactory, &IID_IDXGIFactory1, NULL
};
static const GUID *const adapterInterfaces[] = {
    &IID_IUnknown, &IID_IDXGIObject, &IID_IDXGIAdapter, &IID_IDXGIAdapter1, NULL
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

HRESULT WINAPI CreateDXGIFactory(REFIID iid, void **out)
{
    return DxgiCreateFactory(&objects[Factory], iid, out);
}

HRESULT WINAPI CreateDXGIFactory1(REFIID iid, void **out)
{
    return DxgiCreateFactory(&objects[Factory], iid, out);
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
