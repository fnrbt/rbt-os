// DXGI 1.1 enumeration, mode queries, interface identity and lifetimes.
#include "test.h"

static int factory_interfaces(IDXGIFactory1 *factory)
{
    IUnknown *unknown = NULL;
    CHECK(IDXGIFactory1_QueryInterface(factory, &IID_IUnknown, (void **)&unknown) == S_OK);
    CHECK(unknown == (IUnknown *)factory);
    IUnknown_Release(unknown);

    void *wrong = factory;
    CHECK(IDXGIFactory1_QueryInterface(factory, &IID_IDXGIOutput, &wrong) == E_NOINTERFACE && !wrong);
    wrong = factory;
    CHECK(CreateDXGIFactory1(&IID_IDXGIOutput, &wrong) == E_NOINTERFACE && !wrong);
    CHECK(FAILED(CreateDXGIFactory1(&IID_IDXGIFactory1, NULL)));
    CHECK(IDXGIFactory1_IsCurrent(factory));
    return 0;
}

static int output_modes(IDXGIOutput *output)
{
    static DXGI_OUTPUT_DESC desc;
    CHECK(IDXGIOutput_GetDesc(output, &desc) == S_OK);
    CHECK(desc.AttachedToDesktop && desc.DeviceName[0]);
    const UINT width = (UINT)(desc.DesktopCoordinates.right - desc.DesktopCoordinates.left);
    const UINT height = (UINT)(desc.DesktopCoordinates.bottom - desc.DesktopCoordinates.top);
    CHECK(width && height);

    const DXGI_FORMAT format = DXGI_FORMAT_B8G8R8A8_UNORM;
    static DXGI_MODE_DESC modes[8];
    UINT count = 0;
    CHECK(FAILED(IDXGIOutput_GetDisplayModeList(output, format, 0, NULL, NULL)));
    CHECK(IDXGIOutput_GetDisplayModeList(output, format, 0, &count, NULL) == S_OK);
    CHECK(count && count <= ARRAYSIZE(modes));
    UINT none = 0;
    CHECK(IDXGIOutput_GetDisplayModeList(output, format, 0, &none, modes) == DXGI_ERROR_MORE_DATA);
    CHECK(IDXGIOutput_GetDisplayModeList(output, format, 0, &count, modes) == S_OK && count);
    BOOL desktop = FALSE;
    for (UINT i = 0; i < count; ++i) {
        CHECK(modes[i].Format == format);
        desktop |= modes[i].Width == width && modes[i].Height == height;
    }
    CHECK(desktop);

    DXGI_MODE_DESC closest;
    CHECK(IDXGIOutput_FindClosestMatchingMode(output, &modes[0], &closest, NULL) == S_OK);
    CHECK(closest.Width == modes[0].Width && closest.Height == modes[0].Height && closest.Format == format);
    // An unknown format is only valid with a device to take it from.
    const DXGI_MODE_DESC unknown = {.Width = width, .Height = height};
    CHECK(IDXGIOutput_FindClosestMatchingMode(output, &unknown, &closest, NULL) == DXGI_ERROR_INVALID_CALL);
    return 0;
}

int WINAPI TestMain(unsigned argument)
{
    (void)argument;
    IDXGIFactory1 *factory = NULL, *parent = NULL;
    CHECK(CreateDXGIFactory1(&IID_IDXGIFactory1, (void **)&factory) == S_OK && factory);
    RUN(factory_interfaces(factory));

    IDXGIAdapter1 *adapter = NULL, *noAdapter = NULL;
    CHECK(IDXGIFactory1_EnumAdapters1(factory, 0, &adapter) == S_OK && adapter);
    CHECK(IDXGIFactory1_EnumAdapters1(factory, 1000, &noAdapter) == DXGI_ERROR_NOT_FOUND && !noAdapter);
    static DXGI_ADAPTER_DESC1 desc;
    CHECK(IDXGIAdapter1_GetDesc1(adapter, &desc) == S_OK && desc.Description[0]);
    CHECK(FAILED(IDXGIAdapter1_GetDesc1(adapter, NULL)));

    IDXGIOutput *output = NULL, *noOutput = NULL;
    CHECK(IDXGIAdapter1_EnumOutputs(adapter, 0, &output) == S_OK && output);
    CHECK(IDXGIAdapter1_EnumOutputs(adapter, 1000, &noOutput) == DXGI_ERROR_NOT_FOUND && !noOutput);
    RUN(output_modes(output));

    // A child keeps its parents alive after the application drops them.
    IDXGIFactory1_Release(factory);
    IDXGIAdapter1_Release(adapter);
    IDXGIAdapter1 *owner = NULL;
    CHECK(IDXGIOutput_GetParent(output, &IID_IDXGIAdapter1, (void **)&owner) == S_OK && owner == adapter);
    CHECK(IDXGIAdapter1_GetParent(owner, &IID_IDXGIFactory1, (void **)&parent) == S_OK && parent == factory);
    IDXGIFactory1_Release(parent);
    IDXGIAdapter1_Release(owner);
    CHECK(IDXGIOutput_Release(output) == 0);

    // Nothing above may leak a reference into the next factory.
    CHECK(CreateDXGIFactory1(&IID_IDXGIFactory1, (void **)&factory) == S_OK);
    CHECK(IDXGIFactory1_Release(factory) == 0);
    return 0;
}
