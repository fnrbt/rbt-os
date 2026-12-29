// Support for Microsoft's unmodified, MIT-licensed Tutorial 05.
// -DGUEST: only an entry point; D3DX comes from D3DX9_43.dll.
// -DGUEST -DGUEST_TRACE: also DbgPrint wrappers around the sample's window and texture calls.
// -DGUEST -DGUEST_KEY_ADVANCE: also one frame at 0 ms, then on Space one at 1000 ms,
// then on Space a clean exit.
// -DGUEST -DGUEST_KEY_ADVANCE -DGUEST_FIXED_CLIENT: instead one frame at 1000 ms in a
// 320x200 client area, then on Space a clean exit.
// Host: an embedded banana.bmp for user/win/d3dx9, the sample's other imports,
// and RunSample, which renders once per time in HOST_TIMES (comma-separated ms).
#include <windows.h>

#ifdef GUEST

#ifdef GUEST_TRACE

// textures.sh redirects a copy of the sample's calls to these wrappers. Each
// passes arguments, result and last error through unchanged around its logging.
#include <d3dx9.h>

extern "C" ULONG __cdecl DbgPrint(const char *format, ...);

// A class or window name may be null; a class may also be an atom.
static const WCHAR *Printable(const WCHAR *name)
{
    if (!name)
        return L"(null)";
    return IS_INTRESOURCE(name) ? L"(atom)" : name;
}

static void LogCurrentDirectory()
{
    WCHAR directory[MAX_PATH];
    DWORD length = GetCurrentDirectoryW(MAX_PATH, directory);
    DWORD error = GetLastError();
    if (length && length < MAX_PATH)
        DbgPrint("RBT-TUT current directory \"%ws\"\n", directory);
    else
        DbgPrint("RBT-TUT GetCurrentDirectoryW failed length=%lu error=%08lx\n", length, error);
}

static void LogFullPath(const WCHAR *path)
{
    if (!path)
        return;
    WCHAR full[MAX_PATH];
    DWORD length = GetFullPathNameW(path, MAX_PATH, full, NULL);
    DWORD error = GetLastError();
    if (length && length < MAX_PATH)
        DbgPrint("RBT-TUT texture full path \"%ws\"\n", full);
    else
        DbgPrint("RBT-TUT GetFullPathNameW failed length=%lu error=%08lx\n", length, error);
}

extern "C" HRESULT WINAPI TraceTextureW(IDirect3DDevice9 *device, const WCHAR *path,
                                        IDirect3DTexture9 **texture)
{
    DWORD error = GetLastError();
    DbgPrint("RBT-TUT before D3DXCreateTextureFromFileW path=\"%ws\" error=%08lx\n",
             path ? path : L"(null)", error);
    LogFullPath(path);
    SetLastError(error);
    HRESULT result = D3DXCreateTextureFromFileW(device, path, texture);
    error = GetLastError();
    DbgPrint("RBT-TUT after D3DXCreateTextureFromFileW path=\"%ws\" hr=%08lx error=%08lx\n",
             path ? path : L"(null)", result, error);
    SetLastError(error);
    return result;
}

static ATOM WINAPI TraceRegisterClassExW(const WNDCLASSEXW *description)
{
    const WCHAR *name = Printable(description ? description->lpszClassName : NULL);
    DWORD error = GetLastError();
    DbgPrint("RBT-TUT before RegisterClassExW class=\"%ws\" error=%08lx\n", name, error);
    SetLastError(error);
    ATOM result = RegisterClassExW(description);
    error = GetLastError();
    DbgPrint("RBT-TUT after RegisterClassExW class=\"%ws\" atom=%08lx error=%08lx\n",
             name, (ULONG)result, error);
    SetLastError(error);
    return result;
}

static HWND WINAPI TraceCreateWindowExW(DWORD extended, LPCWSTR class_name, LPCWSTR name,
                                        DWORD style, int x, int y, int width, int height,
                                        HWND parent, HMENU menu, HINSTANCE instance,
                                        LPVOID parameter)
{
    DWORD error = GetLastError();
    DbgPrint("RBT-TUT before CreateWindowExW class=\"%ws\" name=\"%ws\" width=%d height=%d "
             "error=%08lx\n",
             Printable(class_name), Printable(name), width, height, error);
    SetLastError(error);
    HWND window = CreateWindowExW(extended, class_name, name, style, x, y, width, height,
                                  parent, menu, instance, parameter);
    error = GetLastError();
    DbgPrint("RBT-TUT after CreateWindowExW hwnd=%p error=%08lx\n", window, error);
    SetLastError(error);
    return window;
}

static BOOL WINAPI TraceShowWindow(HWND window, int command)
{
    DWORD error = GetLastError();
    DbgPrint("RBT-TUT before ShowWindow hwnd=%p command=%d error=%08lx\n",
             window, command, error);
    SetLastError(error);
    BOOL result = ShowWindow(window, command);
    error = GetLastError();
    DbgPrint("RBT-TUT after ShowWindow hwnd=%p result=%d error=%08lx\n", window, result, error);
    SetLastError(error);
    return result;
}

// The sample calls these through dllimport pointers, so define the pointers.
extern "C" {
ATOM(WINAPI *__imp_TraceRegisterClassExW)(const WNDCLASSEXW *) = TraceRegisterClassExW;
HWND(WINAPI *__imp_TraceCreateWindowExW)(DWORD, LPCWSTR, LPCWSTR, DWORD, int, int, int, int,
                                         HWND, HMENU, HINSTANCE, LPVOID) = TraceCreateWindowExW;
BOOL(WINAPI *__imp_TraceShowWindow)(HWND, int) = TraceShowWindow;
}

#endif

#ifdef GUEST_KEY_ADVANCE

// textures.sh redirects a copy of the sample's calls to these wrappers. The
// sample peeks and renders on one thread, so this state needs no synchronization.
static const DWORD POSE_TIMEOUT_MS = 120000;
static const UINT POSE_TIMEOUT_EXIT = 124;
#ifdef GUEST_FIXED_CLIENT
// Start at the last pose, so the first Space closes the window.
static DWORD poseTime = 1000;
#else
static DWORD poseTime = 0;
#endif
static DWORD waitStart = 0;
static bool waiting = false;

// Render calls this once per frame, so each frame starts a wait for Space.
static DWORD WINAPI PoseTimeGetTime()
{
    waitStart = GetTickCount();
    waiting = true;
    return poseTime;
}

// The sample renders whenever this returns FALSE, so while waiting it returns
// only real messages. Those reach the sample unchanged, including each Space.
static BOOL WINAPI PosePeekMessageW(LPMSG message, HWND window, UINT first, UINT last, UINT remove)
{
    for (;;) {
        // Checked before every peek, so a busy queue cannot defer the timeout.
        // Unsigned subtraction stays correct when the tick count wraps.
        if (waiting && GetTickCount() - waitStart >= POSE_TIMEOUT_MS)
            ExitProcess(POSE_TIMEOUT_EXIT);
        BOOL result = PeekMessageW(message, window, first, last, remove);
        if (!waiting)
            return result;
        if (!result) {
            Sleep(1);
            continue;
        }
        // Bit 30 of a WM_KEYDOWN lParam is set if the key was already down.
        if ((remove & PM_REMOVE) && message->message == WM_KEYDOWN &&
            message->wParam == VK_SPACE && !(message->lParam & (1L << 30))) {
            if (poseTime == 0) {
                // Allow exactly one more frame.
                poseTime = 1000;
                waiting = false;
            } else {
                // Exit through the sample's own cleanup. Still waiting, so no
                // frame is rendered before WM_QUIT.
                PostMessageW(message->hwnd, WM_CLOSE, 0, 0);
            }
        }
        return result;
    }
}

#ifdef GUEST_FIXED_CLIENT

static const int CLIENT_WIDTH = 320;
static const int CLIENT_HEIGHT = 200;
static const UINT CLIENT_SIZE_EXIT = 125;

// Creates the window as the sample asked, then corrects its outer size by the measured
// client size. The sample calls InitD3D only after this returns, so its back buffer
// takes the corrected size. AdjustWindowRect is not reliable in the guest.
static HWND WINAPI PoseCreateWindowExW(DWORD extended, LPCWSTR class_name, LPCWSTR name,
                                       DWORD style, int x, int y, int width, int height,
                                       HWND parent, HMENU menu, HINSTANCE instance,
                                       LPVOID parameter)
{
    HWND window = CreateWindowExW(extended, class_name, name, style, x, y, width, height,
                                  parent, menu, instance, parameter);
    RECT client;
    if (!window || !GetClientRect(window, &client))
        ExitProcess(CLIENT_SIZE_EXIT);
    if (!SetWindowPos(window, NULL, 0, 0,
                      width + CLIENT_WIDTH - (client.right - client.left),
                      height + CLIENT_HEIGHT - (client.bottom - client.top),
                      SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE))
        ExitProcess(CLIENT_SIZE_EXIT);
    if (!GetClientRect(window, &client) || client.right - client.left != CLIENT_WIDTH ||
        client.bottom - client.top != CLIENT_HEIGHT)
        ExitProcess(CLIENT_SIZE_EXIT);
    return window;
}

#endif

// The sample calls these through dllimport pointers, so define the pointers.
extern "C" {
DWORD(WINAPI *__imp_PoseTimeGetTime)() = PoseTimeGetTime;
BOOL(WINAPI *__imp_PosePeekMessageW)(LPMSG, HWND, UINT, UINT, UINT) = PosePeekMessageW;
#ifdef GUEST_FIXED_CLIENT
HWND(WINAPI *__imp_PoseCreateWindowExW)(DWORD, LPCWSTR, LPCWSTR, DWORD, int, int, int, int,
                                        HWND, HMENU, HINSTANCE, LPVOID) = PoseCreateWindowExW;
#endif
}

#endif

// There is no CRT startup, so call the sample's own wWinMain.
extern "C" void TexturesEntry()
{
    WCHAR arguments[] = {0};
#ifdef GUEST_TRACE
    DWORD error = GetLastError();
    DbgPrint("RBT-TUT TexturesEntry before wWinMain\n");
    LogCurrentDirectory();
    SetLastError(error);
    int result = wWinMain(GetModuleHandleW(NULL), NULL, arguments, SW_SHOWDEFAULT);
    error = GetLastError();
    DbgPrint("RBT-TUT TexturesEntry after wWinMain result=%08lx error=%08lx\n",
             (ULONG)result, error);
    SetLastError(error);
    ExitProcess(result);
#else
    ExitProcess(wWinMain(GetModuleHandleW(NULL), NULL, arguments, SW_SHOWDEFAULT));
#endif
}

#else

#include <d3dx9.h>

asm(".section .rdata,\"dr\"\n"
    ".globl banana_bmp\n"
    ".globl banana_bmp_end\n"
    "banana_bmp:\n"
    ".incbin \"" BANANA_BMP "\"\n"
    "banana_bmp_end:\n"
    ".text\n");
extern "C" const BYTE banana_bmp[], banana_bmp_end[];

static void SinCos(float angle, float *sine, float *cosine)
{
    long double s, c;
    asm("fsincos" : "=t"(c), "=u"(s) : "0"((long double)angle));
    *sine = (float)s;
    *cosine = (float)c;
}

static bool IsBanana(const WCHAR *path)
{
    const WCHAR *name = path;
    for (; *path; path++)
        if (*path == L'\\' || *path == L'/')
            name = path + 1;
    const WCHAR *expected = L"banana.bmp";
    while (*name && *name == *expected)
        name++, expected++;
    return *name == *expected;
}

static HRESULT textureResult = S_OK;

// Replaces only the disk read; textures.sh renames the real FromFileW.
extern "C" HRESULT WINAPI D3DXCreateTextureFromFileW(IDirect3DDevice9 *device, const WCHAR *path,
                                                    IDirect3DTexture9 **out)
{
    if (!path || !out)
        return textureResult = D3DERR_INVALIDCALL;
    *out = NULL;
    if (!IsBanana(path))
        return textureResult = HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
    return textureResult = D3DXCreateTextureFromFileInMemory(
               device, banana_bmp, (UINT)((UINT_PTR)banana_bmp_end - (UINT_PTR)banana_bmp), out);
}

// Defined by the unmodified sample.
HRESULT InitD3D(HWND window);
HRESULT InitGeometry();
VOID Render();
VOID Cleanup();

extern "C" void Failure(const char *phase, HRESULT result);

// A fixed clock makes each rotation, and so each frame, reproducible.
static const DWORD times[] = {HOST_TIMES};
static DWORD currentTime = 0;

static DWORD WINAPI TexturesTime()
{
    return currentTime;
}

// Zero on success. Render returns nothing, so it has no result to report.
extern "C" int RunSample(HWND window)
{
    const char *phase = "InitD3D";
    HRESULT hr = InitD3D(window);
    if (SUCCEEDED(hr)) {
        phase = "InitGeometry";
        hr = InitGeometry();
    }
    if (SUCCEEDED(hr)) {
        for (DWORD time : times) {
            currentTime = time;
            Render();
        }
    } else {
        Failure(phase, hr);
    }
    Cleanup();
    return FAILED(hr) ? 1 : 0;
}

// The sample calls this only when its texture failed to load.
static int WINAPI TexturesMessageBox(HWND, LPCWSTR, LPCWSTR, UINT)
{
    Failure("D3DXCreateTextureFromFileW", textureResult);
    return IDOK;
}

// The sample calls both through dllimport pointers, so define the pointers.
extern "C" {
DWORD(WINAPI *__imp_timeGetTime)() = TexturesTime;
int(WINAPI *__imp_MessageBoxW)(HWND, LPCWSTR, LPCWSTR, UINT) = TexturesMessageBox;
}

extern "C" float __cdecl sinf(float angle)
{
    float s, c;
    SinCos(angle, &s, &c);
    return s;
}

extern "C" float __cdecl cosf(float angle)
{
    float s, c;
    SinCos(angle, &s, &c);
    return c;
}

#endif
