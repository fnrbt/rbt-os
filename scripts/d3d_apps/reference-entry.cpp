// Process entry for the independent WineD3D reference renderer (x86_64
// windows-gnu, C++17, no CRT startup). Contains no RBT code. Variants:
//   default              PipelineTest in a visible 320x200 popup
//   REFERENCE_TEXTURES   upstream textures sample, one Render per fixed time
//   REFERENCE_DEMO       RunSample in a visible 800x600 popup
//   REFERENCE_FULL_GUI   upstream GUI main, which owns its window and loop
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#if defined(REFERENCE_TEXTURES) + defined(REFERENCE_DEMO) + defined(REFERENCE_FULL_GUI) > 1
#error "select at most one REFERENCE_* variant"
#endif

extern "C" {
UINT ReferenceFrames(void);
void ReferenceFail(const char *what, HRESULT hr);
[[noreturn]] void ReferenceEntry();
}

[[noreturn]] static void Fail(const char *what, HRESULT hr) {
    ReferenceFail(what, hr);
    // Hosts may keep only the low 8 bits of an exit code; never let a failure
    // such as line 256 turn into success.
    const UINT code = static_cast<UINT>(hr);
    ExitProcess((code & 0xff) ? code : 1);
}

// Zero is success; anything else is the failing source line, reported as is.
[[noreturn]] static void Finish(const char *what, int result) {
    if (result != 0) Fail(what, static_cast<HRESULT>(result));
    if (ReferenceFrames() == 0) Fail("no frame was presented", __LINE__);
    ExitProcess(0);
}

#if !defined(REFERENCE_FULL_GUI)
static HWND MakeWindow(int width, int height, DWORD style) {
    static const WCHAR class_name[] = L"ReferenceWindow";
    static WNDCLASSW wc; // static: zeroed without needing memset

    const HINSTANCE instance = GetModuleHandleW(nullptr);
    wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = instance;
    wc.lpszClassName = class_name;
    if (!RegisterClassW(&wc)) Fail("RegisterClassW", __LINE__);

    // WS_POPUP has no frame, so the window size is the client size.
    const HWND window = CreateWindowExW(0, class_name, class_name, style, 0, 0,
                                        width, height, nullptr, nullptr,
                                        instance, nullptr);
    if (!window) Fail("CreateWindowExW", __LINE__);

    RECT client;
    if (!GetClientRect(window, &client)) Fail("GetClientRect", __LINE__);
    if (client.right != width || client.bottom != height)
        Fail("unexpected client size", __LINE__);
    return window;
}
#endif

#if defined(REFERENCE_TEXTURES)

#if !defined(REFERENCE_WIDTH) || !defined(REFERENCE_HEIGHT) || !defined(REFERENCE_TIMES)
#error "REFERENCE_TEXTURES needs REFERENCE_WIDTH, REFERENCE_HEIGHT and REFERENCE_TIMES"
#endif

// Upstream sample functions, with their original C++ linkage.
HRESULT InitD3D(HWND window);
HRESULT InitGeometry();
VOID Render();
VOID Cleanup();

static const DWORD times[] = {REFERENCE_TIMES};
static DWORD current_time = times[0];

static DWORD WINAPI CurrentTime(void) { return current_time; }

// The sample alone is built with timeGetTime renamed to ReferenceTimeGetTime.
// That declaration is dllimport, so its calls go through this import slot.
extern "C" {
DWORD(WINAPI *__imp_ReferenceTimeGetTime)(void) = CurrentTime;
}

extern "C" void ReferenceEntry() {
    const HWND window = MakeWindow(REFERENCE_WIDTH, REFERENCE_HEIGHT, WS_POPUP);

    HRESULT hr = InitD3D(window);
    if (FAILED(hr)) Fail("InitD3D", hr);
    hr = InitGeometry();
    if (FAILED(hr)) Fail("InitGeometry", hr);

    ShowWindow(window, SW_SHOWNORMAL);
    UpdateWindow(window);

    for (const DWORD time : times) {
        current_time = time;
        Render();
    }
    Cleanup();
    Finish("textures", 0);
}

#elif defined(REFERENCE_DEMO)

extern "C" {
int RunSample(HWND window);

// Diagnostic callback used by the sample.
void Failure(const char *what, HRESULT hr) { ReferenceFail(what, hr); }
}

extern "C" void ReferenceEntry() {
    const HWND window = MakeWindow(800, 600, WS_POPUP | WS_VISIBLE);
    Finish("RunSample", RunSample(window));
}

#elif defined(REFERENCE_FULL_GUI)

extern "C" int NuklearMain(void);

static bool IsDirect3DCreate9Ex(LPCSTR name) {
    // Values below 64K are export ordinals, not string pointers.
    if ((reinterpret_cast<ULONG_PTR>(name) >> 16) == 0) return false;
    const char *expected = "Direct3DCreate9Ex";
    while (*expected && *name == *expected) {
        ++name;
        ++expected;
    }
    return *name == *expected;
}

// The GUI probes for Direct3DCreate9Ex and falls back to Direct3DCreate9 when
// it is absent. The target implements only plain Direct3D 9, whereas WineD3D
// also offers 9Ex, which would send the reference down a different device
// creation and presentation path. Hiding this one optional export limits the
// oracle to the target's feature surface, so both run the same upstream path.
// Every other lookup is forwarded unchanged.
static FARPROC WINAPI LimitedGetProcAddress(HMODULE module, LPCSTR name) {
    if (IsDirect3DCreate9Ex(name)) {
        SetLastError(ERROR_PROC_NOT_FOUND);
        return nullptr;
    }
    return GetProcAddress(module, name);
}

extern "C" {
FARPROC(WINAPI *__imp_ReferenceGetProcAddress)(HMODULE, LPCSTR) = LimitedGetProcAddress;
}

extern "C" void ReferenceEntry() {
    // The Present hook captures the frame and exits the process, so returning
    // here normally means that nothing was presented.
    const int result = NuklearMain();
    if (ReferenceFrames() == 0)
        Fail("NuklearMain returned without Present", __LINE__);
    Finish("NuklearMain", result);
}

#else

extern "C" int PipelineTest(HWND window);

extern "C" void ReferenceEntry() {
    const HWND window = MakeWindow(320, 200, WS_POPUP | WS_VISIBLE);
    Finish("PipelineTest", PipelineTest(window));
}

#endif
