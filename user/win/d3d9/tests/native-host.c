// The system DLLs of the native pipeline test: memory, one window on one
// monitor, and the entry point. Requests outside what is implemented here fail, as they would in Windows.
#define _KERNEL32_
#define _USER32_
#include <windows.h>
#include <stdint.h>

int _fltused;
int PipelineTest(HWND);

enum { Granule = 65536, Granules = 512 }; // 32 MiB, in blocks aligned to a page.
static _Alignas(4096) BYTE arena[Granules][Granule];
static UINT owned[Granules]; // Length in granules, at the first one of each allocation.

// By default as pipeline.c's guest window, which Reset does not resize. It fills the
// one monitor. build-client.sh sets these from D3D9_NATIVE_WIDTH and D3D9_NATIVE_HEIGHT.
#ifndef NATIVE_WIDTH
#define NATIVE_WIDTH 320
#endif
#ifndef NATIVE_HEIGHT
#define NATIVE_HEIGHT 200
#endif
enum { WindowWidth = NATIVE_WIDTH, WindowHeight = NATIVE_HEIGHT };
#define WINDOW ((HWND)(uintptr_t)0x10001)
#define MONITOR ((HMONITOR)(uintptr_t)0x10003)

void *memset(void *to, int value, size_t size)
{
    void *at = to;
    __asm__ volatile("rep stosb" : "+D"(at), "+c"(size) : "a"(value) : "memory");
    return to;
}

void *memmove(void *to, const void *from, size_t size)
{
    BYTE *out = to;
    const BYTE *in = from;
    if ((uintptr_t)to - (uintptr_t)from >= size)
        __asm__ volatile("rep movsb" : "+D"(out), "+S"(in), "+c"(size) : : "memory");
    else
        while (size--) out[size] = in[size];
    return to;
}

void *memcpy(void *restrict to, const void *restrict from, size_t size) { return memmove(to, from, size); }

int memcmp(const void *a, const void *b, size_t size)
{
    const BYTE *x = a, *y = b;
    for (size_t i = 0; i < size; ++i)
        if (x[i] != y[i]) return x[i] - y[i];
    return 0;
}

LPVOID WINAPI VirtualAlloc(LPVOID address, SIZE_T size, DWORD type, DWORD protect)
{
    if (address || !size || size > sizeof arena || !(type & MEM_COMMIT) || type & ~(MEM_COMMIT | MEM_RESERVE) ||
        protect != PAGE_READWRITE) return NULL;
    const UINT count = (UINT)((size + Granule - 1) / Granule);
    for (UINT first = 0, end = 0; end < Granules;) {
        if (owned[end]) {
            end += owned[end];
            first = end;
        } else if (++end - first == count) {
            owned[first] = count;
            return memset(arena[first], 0, (size_t)count * Granule);
        }
    }
    return NULL;
}

BOOL WINAPI VirtualFree(LPVOID address, SIZE_T size, DWORD type)
{
    const uintptr_t offset = (uintptr_t)address - (uintptr_t)arena;
    if (size || type != MEM_RELEASE || offset >= sizeof arena || offset % Granule) return FALSE;
    const size_t first = offset / Granule;
    if (!owned[first]) return FALSE;
    memset(arena[first], 0xdd, (size_t)owned[first] * Granule); // Expose any use after free.
    owned[first] = 0;
    return TRUE;
}

BOOL WINAPI IsWindow(HWND window) { return window == WINDOW; }

BOOL WINAPI GetClientRect(HWND window, LPRECT rect)
{
    if (window != WINDOW || !rect) return FALSE;
    *rect = (RECT){0, 0, WindowWidth, WindowHeight};
    return TRUE;
}

int WINAPI GetSystemMetrics(int index)
{
    switch (index) {
    case SM_CXSCREEN: return WindowWidth;
    case SM_CYSCREEN: return WindowHeight;
    case SM_CMONITORS: return 1;
    default: return 0;
    }
}

HMONITOR WINAPI MonitorFromPoint(POINT point, DWORD flags)
{
    const BOOL inside = point.x >= 0 && point.x < WindowWidth && point.y >= 0 && point.y < WindowHeight;
    return inside || flags == MONITOR_DEFAULTTOPRIMARY || flags == MONITOR_DEFAULTTONEAREST ? MONITOR : NULL;
}

// Called by native-run.c. Zero, or the line of the check that failed.
int PipelineMain(void) { return PipelineTest(WINDOW); }
