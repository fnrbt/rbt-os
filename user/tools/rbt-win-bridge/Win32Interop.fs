module Rbt.WinBridge.Win32Interop

// ============================================================================
// 100% Pure-F# Win32 / D3D11 / DXGI / Media Foundation P/Invoke Declarations
// (user/tools/rbt-win-bridge/Win32Interop.fs).
//
// Every single declaration below matches BOTH:
//   1. Native Windows 10/11 system DLLs (`user32.dll`, `d3d11.dll`, `dxgi.dll`,
//      `mfplat.dll`), AND
//   2. RBT-OS's own pure-F# NT compatibility environment (`rbt_nt.dll` exports
//      in `UserExports.fs`, `D3d11.fs`, `Dxgi.fs`, and `NtMfPlat.fs`) so
//      `rbt-win-bridge` is 100% dogfoodable on RBT-OS itself with ZERO C!
// ============================================================================

open System
open System.Runtime.InteropServices

// ---- Win32 Window & Input Constants ----------------------------------------

[<Literal>]
let WS_POPUP = 0x80000000u

[<Literal>]
let WS_VISIBLE = 0x10000000u

[<Literal>]
let WS_CLIPSIBLINGS = 0x04000000u

[<Literal>]
let WS_CLIPCHILDREN = 0x02000000u

[<Literal>]
let WS_EX_APPWINDOW = 0x00040000u

[<Literal>]
let WS_EX_NOACTIVATE = 0x08000000u

[<Literal>]
let SW_HIDE = 0

[<Literal>]
let SW_SHOW = 5

[<Literal>]
let SW_SHOWNOACTIVATE = 4

[<Literal>]
let SWP_NOZORDER = 0x0004u

[<Literal>]
let SWP_NOACTIVATE = 0x0010u

[<Literal>]
let PM_REMOVE = 0x0001u

[<Literal>]
let SM_CXSCREEN = 0

[<Literal>]
let SM_CYSCREEN = 1

[<Literal>]
let CF_UNICODETEXT = 13u

[<Literal>]
let WM_CLOSE = 0x0010u

[<Literal>]
let WM_QUIT = 0x0012u

// ---- D3D11 / DXGI Constants ------------------------------------------------

[<Literal>]
let D3D_DRIVER_TYPE_HARDWARE = 1

[<Literal>]
let D3D11_SDK_VERSION = 7u

[<Literal>]
let D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20u

[<Literal>]
let D3D11_CREATE_DEVICE_VIDEO_SUPPORT = 0x800u

[<Literal>]
let DXGI_FORMAT_B8G8R8A8_UNORM = 87u

[<Literal>]
let DXGI_FORMAT_NV12 = 103u

[<Literal>]
let DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20u

[<Literal>]
let DXGI_SWAP_EFFECT_FLIP_DISCARD = 4u

// ---- Media Foundation (`mfplat.dll` / `NtMfPlat.fs`) Constants & GUIDs -----

[<Literal>]
let MF_VERSION = 0x00020070u

[<Literal>]
let MFSTARTUP_LITE = 0x1u

[<Literal>]
let MFT_ENUM_FLAG_SYNCMFT = 0x00000001u

[<Literal>]
let MFT_ENUM_FLAG_ASYNCMFT = 0x00000002u

[<Literal>]
let MFT_ENUM_FLAG_HARDWARE = 0x00000004u

[<Literal>]
let MFT_ENUM_FLAG_LOCALMFT = 0x00000010u

[<Literal>]
let MFT_ENUM_FLAG_ALL = 0x0000003Fu

[<Literal>]
let S_OK = 0

let MFT_CATEGORY_VIDEO_DECODER = Guid("d6c02d4b-6833-45b4-971a-05a4b04bab91")
let MFMediaType_Video          = Guid("73646976-0000-0010-8000-00aa00389b71")
let MFVideoFormat_H264         = Guid("34363248-0000-0010-8000-00aa00389b71")
let MFVideoFormat_HEVC         = Guid("43564548-0000-0010-8000-00aa00389b71")
let MFVideoFormat_VP90         = Guid("30395056-0000-0010-8000-00aa00389b71")
let MFVideoFormat_AV01         = Guid("31305641-0000-0010-8000-00aa00389b71")
let MFVideoFormat_NV12         = Guid("3231564e-0000-0010-8000-00aa00389b71")
let MFVideoFormat_ARGB32       = Guid("00000015-0000-0010-8000-00aa00389b71")
let IID_IMFTransform           = Guid("bf94c121-5b05-4e6f-8000-ba598961414d")
let IID_IDXGIFactory1          = Guid("770aae78-f26f-4dba-a829-253c83d1b387")

// ---- Interop Structs -------------------------------------------------------

[<Struct; StructLayout(LayoutKind.Sequential)>]
type POINT =
    val mutable X: int
    val mutable Y: int

[<Struct; StructLayout(LayoutKind.Sequential)>]
type RECT =
    val mutable Left: int
    val mutable Top: int
    val mutable Right: int
    val mutable Bottom: int

[<Struct; StructLayout(LayoutKind.Sequential)>]
type MSG =
    val mutable Hwnd: nativeint
    val mutable Message: uint32
    val mutable WParam: unativeint
    val mutable LParam: nativeint
    val mutable Time: uint32
    val mutable Pt: POINT

[<Struct; StructLayout(LayoutKind.Sequential)>]
type WNDCLASSEXW =
    val mutable CbSize: uint32
    val mutable Style: uint32
    val mutable LpfnWndProc: nativeint
    val mutable CbClsExtra: int
    val mutable CbWndExtra: int
    val mutable HInstance: nativeint
    val mutable HIcon: nativeint
    val mutable HCursor: nativeint
    val mutable HbrBackground: nativeint
    val mutable LpszMenuName: nativeint
    val mutable LpszClassName: nativeint
    val mutable HIconSm: nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type DXGI_RATIONAL =
    val mutable Numerator: uint32
    val mutable Denominator: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type DXGI_MODE_DESC =
    val mutable Width: uint32
    val mutable Height: uint32
    val mutable RefreshRate: DXGI_RATIONAL
    val mutable Format: uint32
    val mutable ScanlineOrdering: uint32
    val mutable Scaling: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type DXGI_SAMPLE_DESC =
    val mutable Count: uint32
    val mutable Quality: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type DXGI_SWAP_CHAIN_DESC =
    val mutable BufferDesc: DXGI_MODE_DESC
    val mutable SampleDesc: DXGI_SAMPLE_DESC
    val mutable BufferUsage: uint32
    val mutable BufferCount: uint32
    val mutable OutputWindow: nativeint
    val mutable Windowed: int
    val mutable SwapEffect: uint32
    val mutable Flags: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type MFT_REGISTER_TYPE_INFO =
    val mutable GuidMajorType: Guid
    val mutable GuidSubtype: Guid

// ---- user32.dll P/Invokes (100% matched in RBT-OS rbt_nt.dll UserExports.fs)

module User32 =
    [<DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern uint16 RegisterClassExW(WNDCLASSEXW& lpwcx)

    [<DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern nativeint CreateWindowExW(
        uint32 dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint32 dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nativeint hWndParent,
        nativeint hMenu,
        nativeint hInstance,
        nativeint lpParam)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int DestroyWindow(nativeint hWnd)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int ShowWindow(nativeint hWnd, int nCmdShow)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int MoveWindow(nativeint hWnd, int x, int y, int nWidth, int nHeight, int bRepaint)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int SetWindowPos(nativeint hWnd, nativeint hWndInsertAfter, int x, int y, int cx, int cy, uint32 uFlags)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int GetWindowRect(nativeint hWnd, RECT& lpRect)

    [<DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern int SetWindowTextW(nativeint hWnd, string lpString)

    [<DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern int PeekMessageW(MSG& lpMsg, nativeint hWnd, uint32 wMsgFilterMin, uint32 wMsgFilterMax, uint32 wRemoveMsg)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int TranslateMessage(MSG& lpMsg)

    [<DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern nativeint DispatchMessageW(MSG& lpMsg)

    [<DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern nativeint DefWindowProcW(nativeint hWnd, uint32 msg, unativeint wParam, nativeint lParam)

    [<DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern int PostMessageW(nativeint hWnd, uint32 msg, unativeint wParam, nativeint lParam)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern void PostQuitMessage(int nExitCode)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int SetForegroundWindow(nativeint hWnd)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int GetCursorPos(POINT& lpPoint)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int SetCursorPos(int x, int y)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int ClipCursor(nativeint lpRect)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int ShowCursor(int bShow)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int GetSystemMetrics(int nIndex)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int OpenClipboard(nativeint hWndNewOwner)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int EmptyClipboard()

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern nativeint SetClipboardData(uint32 uFormat, nativeint hMem)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern nativeint GetClipboardData(uint32 uFormat)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int CloseClipboard()

// ---- d3d11.dll P/Invokes (100% matched in RBT-OS D3d11.fs) -----------------

module D3d11 =
    [<DllImport("d3d11.dll", ExactSpelling = true)>]
    extern int D3D11CreateDevice(
        nativeint pAdapter,
        int driverType,
        nativeint software,
        uint32 flags,
        nativeint pFeatureLevels,
        uint32 featureLevels,
        uint32 sdkVersion,
        nativeint& ppDevice,
        uint32& pFeatureLevel,
        nativeint& ppImmediateContext)

    [<DllImport("d3d11.dll", ExactSpelling = true)>]
    extern int D3D11CreateDeviceAndSwapChain(
        nativeint pAdapter,
        int driverType,
        nativeint software,
        uint32 flags,
        nativeint pFeatureLevels,
        uint32 featureLevels,
        uint32 sdkVersion,
        DXGI_SWAP_CHAIN_DESC& pSwapChainDesc,
        nativeint& ppSwapChain,
        nativeint& ppDevice,
        uint32& pFeatureLevel,
        nativeint& ppImmediateContext)

// ---- dxgi.dll P/Invokes (100% matched in RBT-OS Dxgi.fs) -------------------

module Dxgi =
    [<DllImport("dxgi.dll", ExactSpelling = true)>]
    extern int CreateDXGIFactory1(Guid& riid, nativeint& ppFactory)

    [<DllImport("dxgi.dll", ExactSpelling = true)>]
    extern int CreateDXGIFactory2(uint32 flags, Guid& riid, nativeint& ppFactory)

// ---- mfplat.dll P/Invokes (100% matched in RBT-OS NtMfPlat.fs) -------------

module MfPlat =
    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFStartup(uint32 version, uint32 dwFlags)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFShutdown()

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCreateAttributes(nativeint& ppMFAttributes, uint32 cInitialSize)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCreateMediaType(nativeint& ppMFType)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCreateSample(nativeint& ppIMFSample)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCreateMemoryBuffer(uint32 cbMaxLength, nativeint& ppBuffer)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCreateAlignedMemoryBuffer(uint32 cbMaxLength, uint32 cbAligment, nativeint& ppBuffer)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCreate2DMediaBuffer(uint32 dwWidth, uint32 dwHeight, uint32 dwFourCC, int fBottomUp, nativeint& ppBuffer)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCreateDXGISurfaceBuffer(Guid& riid, nativeint punkSurface, uint32 uSubresourceIndex, int fBottomUpWhenLinear, nativeint& ppBuffer)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCreateDXGIDeviceManager(uint32& resetToken, nativeint& ppDeviceManager)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFTEnumEx(
        Guid guidCategory,
        uint32 flags,
        MFT_REGISTER_TYPE_INFO& pInputType,
        MFT_REGISTER_TYPE_INFO& pOutputType,
        nativeint& pppMFTActivate,
        uint32& pnumMFTActivate)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFGetStrideForBitmapInfoHeader(uint32 format, uint32 dwWidth, int& plStride)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFCalculateImageSize(Guid& guidSubtype, uint32 unWidth, uint32 unHeight, uint32& pcbImageSize)

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFLockPlatform()

    [<DllImport("mfplat.dll", ExactSpelling = true)>]
    extern int MFUnlockPlatform()
