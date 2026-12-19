#define WINUSERAPI
#define WINGDIAPI
#define WINBASEAPI
#define WINADVAPI
#define WINMMAPI
#define _CRTIMP
#define _SHELL32_
#include <windows.h>
#include <stdarg.h>
#include <stdlib.h>
#include <time.h>

#include "../win_protocol.h"

extern unsigned long long AppEpochMillis(void);

LPWSTR WINAPI lstrcpynW(LPWSTR dest, LPCWSTR src, int count)
{
    if (count > 0) {
        int i = 0;
        while (i < count - 1 && src[i]) {
            dest[i] = src[i];
            ++i;
        }
        dest[i] = 0;
    }
    return dest;
}

int WINAPI lstrlenW(LPCWSTR string)
{
    int n = 0;
    if (string) while (string[n]) ++n;
    return n;
}

extern int __cdecl _vsnwprintf(WCHAR *, size_t, const WCHAR *, va_list);
int WINAPIV wsprintfW(LPWSTR dest, LPCWSTR format, ...)
{
    const unsigned limit = 1024 / sizeof(WCHAR);
    va_list args;
    va_start(args, format);
    int n = _vsnwprintf(dest, limit, format, args);
    va_end(args);
    if (n < 0 || (unsigned)n >= limit) {
        dest[limit-1] = 0;
        SetLastError(ERROR_INSUFFICIENT_BUFFER);
        return -1;
    }
    return n;
}

// The DLL's writable state is private to each PE process. Use the same
// 15-bit generator as the Windows CRT without linking the CRT.
static unsigned rand_state = 1;

void __cdecl srand(unsigned seed)
{
    rand_state = seed;
}

int __cdecl rand(void)
{
    rand_state = 214013u * rand_state + 2531011u;
    return (int)((rand_state >> 16) & 0x7fffu);
}

// MinGW's x64 time() declaration binds to this COFF symbol.
__time64_t __cdecl _time64(__time64_t *result)
{
    __time64_t seconds = (__time64_t)(AppEpochMillis() / 1000);
    if (result) *result = seconds;
    return seconds;
}

BOOL WINAPI SetRect(LPRECT rect, int left, int top, int right, int bottom)
{
    if (!rect) return FALSE;
    *rect = (RECT){left, top, right, bottom};
    return TRUE;
}

BOOL WINAPI PtInRect(LPCRECT rect, POINT point)
{
    return rect && point.x >= rect->left && point.x < rect->right &&
           point.y >= rect->top && point.y < rect->bottom;
}

BOOL WINAPI IntersectRect(LPRECT dest, LPCRECT a, LPCRECT b)
{
    if (!dest || !a || !b) return FALSE;
    RECT intersection = {
        a->left > b->left ? a->left : b->left,
        a->top > b->top ? a->top : b->top,
        a->right < b->right ? a->right : b->right,
        a->bottom < b->bottom ? a->bottom : b->bottom,
    };
    BOOL overlaps = intersection.left < intersection.right &&
                    intersection.top < intersection.bottom;
    *dest = overlaps ? intersection : (RECT){0};
    return overlaps;
}

#define PRIMARY_MONITOR ((HMONITOR)(ULONG_PTR)1)

HMONITOR WINAPI MonitorFromRect(LPCRECT rect, DWORD flags)
{
    RECT intersection, work_area = {0, 0, WinWidth, WinHeight};
    if (flags == MONITOR_DEFAULTTOPRIMARY || flags == MONITOR_DEFAULTTONEAREST ||
        IntersectRect(&intersection, rect, &work_area))
        return PRIMARY_MONITOR;
    return NULL;
}

BOOL WINAPI GetMonitorInfoW(HMONITOR monitor, LPMONITORINFO info)
{
    if (monitor != PRIMARY_MONITOR) {
        SetLastError(ERROR_INVALID_MONITOR_HANDLE);
        return FALSE;
    }
    if (!info || (info->cbSize != sizeof(MONITORINFO) && info->cbSize != sizeof(MONITORINFOEXW))) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    info->rcMonitor = info->rcWork = (RECT){0, 0, WinWidth, WinHeight};
    info->dwFlags = MONITORINFOF_PRIMARY;
    if (info->cbSize == sizeof(MONITORINFOEXW))
        lstrcpynW(((MONITORINFOEXW *)info)->szDevice, L"\\\\.\\DISPLAY1", CCHDEVICENAME);
    return TRUE;
}

int WINAPI GetSystemMetrics(int index)
{
    switch (index) {
    case SM_CXSCREEN:
    case SM_CXFULLSCREEN:
    case SM_CXVIRTUALSCREEN:
        return WinWidth;
    case SM_CYSCREEN:
    case SM_CYFULLSCREEN:
    case SM_CYVIRTUALSCREEN:
        return WinHeight;
    case SM_CMONITORS:
        return 1;
    case SM_CXICON:
    case SM_CYICON:
        return 32;
    case SM_CXSMICON:
    case SM_CYSMICON:
        return 16;
    default:
        return 0;
    }
}

BOOL WINAPI AdjustWindowRect(LPRECT rect, DWORD style, BOOL menu)
{
    (void)style; (void)menu;
    if (!rect) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    // The compositor owns decorations outside the pixel grant. There is
    // no Win32 menu or nonclient area inside the projected window extent.
    return TRUE;
}
