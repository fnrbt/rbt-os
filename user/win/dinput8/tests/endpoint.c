#define _USER32_   // Define these functions instead of importing them.
#define _KERNEL32_
#include "endpoint.h"

struct Endpoint endpoint;

enum { MaxHooks = 8 };
static struct Hook { int kind; HOOKPROC proc; DWORD thread; } hooks[MaxHooks];

HWND windowAt(int index) { return (HWND)(ULONG_PTR)(0x100 + index * 0x10); }

static int indexOf(HWND window)
{
    for (int i = 0; i < Windows; ++i)
        if (windowAt(i) == window) return i;
    return -1;
}

// Application code may run inside the call that checks this, so no lock may be held.
static void checkUnlocked(void) { if (endpoint.lockDepth) ++endpoint.violations; }

void resetEndpoint(void)
{
    endpoint.thread = MainThread;
    endpoint.foreground = endpoint.focus = windowAt(0);
    endpoint.capture = NULL;
    for (int i = 0; i < Windows; ++i) {
        endpoint.owners[i] = MainThread;
        endpoint.origins[i] = (POINT){100 * i, 50};
    }
    endpoint.owners[2] = OtherThread;
    endpoint.captures = endpoint.releases = endpoint.chained = endpoint.signals = endpoint.posts = 0;
    endpoint.postedTo = 0;
    endpoint.refuseHooks = FALSE;
    endpoint.ticks = 0;
    endpoint.cursor = (POINT){DesktopWidth / 2, DesktopHeight / 2};
    endpoint.motion = (POINT){0, 0};
    endpoint.opens = endpoint.polls = 0;
    endpoint.noMouse = endpoint.refuseGrant = endpoint.failPolls = endpoint.shortPolls = FALSE;
}

static void callHooks(int kind, WPARAM wParam, LPARAM lParam)
{
    checkUnlocked();
    // Newest first. The library ends each chain by calling CallNextHookEx, which only counts.
    for (int i = MaxHooks - 1; i >= 0; --i)
        if (hooks[i].proc && hooks[i].kind == kind && hooks[i].thread == endpoint.thread)
            hooks[i].proc(HC_ACTION, wParam, lParam);
}

void send(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
{
    CWPSTRUCT call = {.hwnd = window, .message = message, .wParam = wParam, .lParam = lParam};
    callHooks(WH_CALLWNDPROC, TRUE, (LPARAM)&call);
}

void retrieve(HWND window, UINT message, WPARAM wParam, LPARAM lParam, DWORD time, WPARAM removal)
{
    MSG entry = {.hwnd = window, .message = message, .wParam = wParam, .lParam = lParam, .time = time};
    callHooks(WH_GETMESSAGE, removal, (LPARAM)&entry);
}

static LONG bounded(LONG value, LONG size) { return value < 0 ? 0 : value >= size ? size - 1 : value; }

void moveMouse(LONG dx, LONG dy)
{
    endpoint.motion.x += dx;
    endpoint.motion.y += dy;
    const POINT old = endpoint.cursor;
    endpoint.cursor.x = bounded(old.x + dx, DesktopWidth);
    endpoint.cursor.y = bounded(old.y + dy, DesktopHeight);
    if (endpoint.foreground != windowAt(0) || (endpoint.cursor.x == old.x && endpoint.cursor.y == old.y)) return;
    const LONG x = endpoint.cursor.x - endpoint.origins[0].x, y = endpoint.cursor.y - endpoint.origins[0].y;
    retrieve(windowAt(0), WM_MOUSEMOVE, 0, MAKELPARAM(x, y), endpoint.ticks, PM_REMOVE);
}

void activate(HWND window)
{
    const HWND old = endpoint.focus;
    endpoint.foreground = endpoint.focus = window;
    if (old && old != window) send(old, WM_KILLFOCUS, (WPARAM)window, 0);
}

// --- USER32 ---------------------------------------------------------------------

BOOL WINAPI IsWindow(HWND window) { return indexOf(window) >= 0; }
HWND WINAPI GetForegroundWindow(void) { return endpoint.foreground; }

HWND WINAPI GetAncestor(HWND window, UINT flags)
{
    if (flags != GA_ROOT) ++endpoint.violations;
    return window == windowAt(Child) ? windowAt(0) : window;
}

DWORD WINAPI GetWindowThreadProcessId(HWND window, DWORD *process)
{
    if (process) *process = 1;
    const int index = indexOf(window);
    return index < 0 ? 0 : endpoint.owners[index];
}

// Focus and capture belong to the calling thread. Only MainThread has any here.
HWND WINAPI GetFocus(void) { return endpoint.thread == MainThread ? endpoint.focus : NULL; }
HWND WINAPI GetCapture(void) { return endpoint.thread == MainThread ? endpoint.capture : NULL; }

static HWND changeCapture(HWND window)
{
    const HWND old = endpoint.capture;
    endpoint.capture = window;
    if (old) send(old, WM_CAPTURECHANGED, 0, (LPARAM)window);
    return old;
}

HWND WINAPI SetCapture(HWND window)
{
    checkUnlocked();
    const int index = indexOf(window);
    if (index < 0 || endpoint.owners[index] != endpoint.thread) ++endpoint.violations;
    ++endpoint.captures;
    return changeCapture(window);
}

BOOL WINAPI ReleaseCapture(void)
{
    checkUnlocked();
    if (endpoint.thread != MainThread || !endpoint.capture) ++endpoint.violations;
    ++endpoint.releases;
    changeCapture(NULL);
    return TRUE;
}

HHOOK WINAPI SetWindowsHookExW(int kind, HOOKPROC proc, HINSTANCE module, DWORD thread)
{
    checkUnlocked();
    // Only hooks of the calling thread, and only these two kinds
    if ((kind != WH_GETMESSAGE && kind != WH_CALLWNDPROC) || module || thread != endpoint.thread) {
        ++endpoint.violations;
        return NULL;
    }
    if (endpoint.refuseHooks) return NULL;
    for (int i = 0; i < MaxHooks; ++i) {
        if (hooks[i].proc) continue;
        hooks[i] = (struct Hook){kind, proc, thread};
        ++endpoint.hooks;
        return (HHOOK)&hooks[i];
    }
    return NULL;
}

BOOL WINAPI UnhookWindowsHookEx(HHOOK handle)
{
    checkUnlocked();
    struct Hook *hook = (struct Hook *)handle;
    if (!hook || !hook->proc || hook->thread != endpoint.thread) {
        ++endpoint.violations;
        return FALSE;
    }
    hook->proc = NULL;
    --endpoint.hooks;
    return TRUE;
}

LRESULT WINAPI CallNextHookEx(HHOOK, int, WPARAM, LPARAM)
{
    checkUnlocked();
    ++endpoint.chained;
    return 0;
}

BOOL WINAPI PostThreadMessageW(DWORD thread, UINT message, WPARAM, LPARAM)
{
    if (message != WM_NULL) ++endpoint.violations;
    ++endpoint.posts;
    endpoint.postedTo = thread;
    return TRUE;
}

// --- KERNEL32 -------------------------------------------------------------------

DWORD WINAPI GetCurrentThreadId(void) { return endpoint.thread; }
void WINAPI InitializeCriticalSection(CRITICAL_SECTION *) { endpoint.lockDepth = 0; }
void WINAPI DeleteCriticalSection(CRITICAL_SECTION *) { checkUnlocked(); }
void WINAPI EnterCriticalSection(CRITICAL_SECTION *) { ++endpoint.lockDepth; }
void WINAPI LeaveCriticalSection(CRITICAL_SECTION *) { if (--endpoint.lockDepth < 0) ++endpoint.violations; }

BOOL WINAPI SetEvent(HANDLE event)
{
    if (!event) ++endpoint.violations;
    ++endpoint.signals;
    return TRUE;
}

DWORD WINAPI GetTickCount(void) { return endpoint.ticks; }

HANDLE WINAPI CreateFileW(LPCWSTR name, DWORD access, DWORD share, SECURITY_ATTRIBUTES *security, DWORD disposition,
                          DWORD flags, HANDLE template)
{
    static const WCHAR path[] = L"\\\\.\\RbtMouse";
    static ULONG_PTR last = 0x2000; // Handles are never reused, which exposes a use after close.
    int i = 0;
    while (path[i] && name[i] == path[i]) ++i;
    if (name[i] != path[i] || access != (GENERIC_READ | GENERIC_WRITE) || share != (FILE_SHARE_READ | FILE_SHARE_WRITE) ||
        security || disposition != OPEN_EXISTING || (flags & FILE_FLAG_OVERLAPPED) || template || endpoint.mouse) {
        ++endpoint.violations;
        return INVALID_HANDLE_VALUE;
    }
    if (endpoint.noMouse) return INVALID_HANDLE_VALUE;
    ++endpoint.opens;
    last += 4;
    endpoint.mouse = (HANDLE)last;
    return endpoint.mouse;
}

BOOL WINAPI DeviceIoControl(HANDLE handle, DWORD code, void *in, DWORD inSize, void *out, DWORD outSize, DWORD *bytes,
                            OVERLAPPED *overlapped)
{
    const BOOL noInput = !in && !inSize, noOutput = !out && !outSize;
    if (!handle || handle != endpoint.mouse || !bytes || overlapped) {
        ++endpoint.violations;
        return FALSE;
    }
    *bytes = 0;
    if (code == 0x222080 && in && inSize == 8 && noOutput) {
        const HWND window = *(const HWND *)in;
        if (GetFocus() != window || GetCapture() != window) ++endpoint.violations; // Asked too early
        if (endpoint.refuseGrant || window != endpoint.foreground || indexOf(window) < 0 ||
            GetAncestor(window, GA_ROOT) != window) return FALSE;
        endpoint.granted = window;
        return TRUE;
    }
    if (code == 0x222084 && noInput && out && outSize == 8) {
        ++endpoint.polls;
        if (endpoint.failPolls || !endpoint.granted || endpoint.granted != endpoint.foreground) return FALSE;
        LONG *motion = out;
        motion[0] = endpoint.motion.x;
        motion[1] = endpoint.motion.y;
        endpoint.motion.x = endpoint.motion.y = 0;
        *bytes = endpoint.shortPolls ? 4 : 8;
        return TRUE;
    }
    if (code == 0x222088 && noInput && noOutput) {
        endpoint.granted = NULL;
        return TRUE;
    }
    ++endpoint.violations;
    return FALSE;
}

BOOL WINAPI CloseHandle(HANDLE handle)
{
    // The grant has to be released first.
    if (!handle || handle != endpoint.mouse || endpoint.granted) {
        ++endpoint.violations;
        return FALSE;
    }
    endpoint.mouse = NULL;
    return TRUE;
}

// Blocks are never reused, and freed ones are overwritten, which exposes a use after free.
static _Alignas(16) BYTE heap[1 << 20];
static SIZE_T heapUsed;

HANDLE WINAPI GetProcessHeap(void) { return heap; }

void *WINAPI HeapAlloc(HANDLE, DWORD flags, SIZE_T size)
{
    const SIZE_T bytes = 16 + ((size + 15) & ~(SIZE_T)15);
    if (!(flags & HEAP_ZERO_MEMORY)) ++endpoint.violations;
    if (bytes > sizeof heap - heapUsed) return NULL;
    BYTE *block = heap + heapUsed;
    heapUsed += bytes;
    *(SIZE_T *)block = bytes - 16;
    ++endpoint.blocks;
    return block + 16;
}

BOOL WINAPI HeapFree(HANDLE, DWORD, void *memory)
{
    BYTE *at = memory;
    SIZE_T *size = (SIZE_T *)(at - 16);
    if (!*size) ++endpoint.violations; // Freed twice
    for (SIZE_T i = 0; i < *size; ++i) at[i] = 0xdd;
    *size = 0;
    --endpoint.blocks;
    return TRUE;
}
