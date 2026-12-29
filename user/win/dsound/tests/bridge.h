// What the Linux runner gives the Win64 image: KERNEL32 as a table of functions, the controls of
// the simulated device, and reporting. Both sides include this, each with its own <windows.h>.
#pragma once
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#define BRIDGE_ABI WINAPI
#else
#include <windows.h> // ../../wave/tests/host/windows.h
#define BRIDGE_ABI __attribute__((ms_abi))
typedef size_t SIZE_T;
typedef void *LPSECURITY_ATTRIBUTES, *LPOVERLAPPED;
typedef CRITICAL_SECTION *LPCRITICAL_SECTION;
#endif
#include "../../wave/tests/host/host.h"

_Static_assert(sizeof(CRITICAL_SECTION) == 40 && _Alignof(CRITICAL_SECTION) == 8,
               "a pthread mutex must fit the image's critical sections exactly");
_Static_assert(sizeof(DWORD) == 4 && sizeof(BOOL) == 4 && sizeof(WCHAR) == 2 && sizeof(SIZE_T) == 8, "Win64 types");

// X(result, name, parameters, arguments): implemented by ../../wave/tests/host/kernel32.c
#define KERNEL32_FORWARDED(X) \
    X(BOOL, CloseHandle, (HANDLE handle), (handle)) \
    X(HANDLE, CreateEventW, (LPSECURITY_ATTRIBUTES security, BOOL manual, BOOL signaled, LPCWSTR name), \
      (security, manual, signaled, name)) \
    X(HANDLE, CreateFileW, (LPCWSTR path, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES security, \
      DWORD disposition, DWORD flags, HANDLE model), (path, access, share, security, disposition, flags, model)) \
    X(void, DeleteCriticalSection, (LPCRITICAL_SECTION section), (section)) \
    X(BOOL, DeviceIoControl, (HANDLE file, DWORD code, LPVOID in, DWORD inBytes, LPVOID out, DWORD outBytes, \
      LPDWORD returned, LPOVERLAPPED overlapped), (file, code, in, inBytes, out, outBytes, returned, overlapped)) \
    X(BOOL, DisableThreadLibraryCalls, (HMODULE module), (module)) \
    X(void, EnterCriticalSection, (LPCRITICAL_SECTION section), (section)) \
    X(BOOL, FreeLibrary, (HMODULE module), (module)) \
    X(void, FreeLibraryAndExitThread, (HMODULE module, DWORD code), (module, code)) \
    X(DWORD, GetCurrentThreadId, (void), ()) \
    X(DWORD, GetLastError, (void), ()) \
    X(BOOL, GetModuleHandleExW, (DWORD flags, LPCWSTR address, HMODULE *module), (flags, address, module)) \
    X(DWORD, GetTickCount, (void), ()) \
    X(void, InitializeCriticalSection, (LPCRITICAL_SECTION section), (section)) \
    X(void, LeaveCriticalSection, (LPCRITICAL_SECTION section), (section)) \
    X(BOOL, SetEvent, (HANDLE event), (event)) \
    X(BOOL, SetThreadPriority, (HANDLE thread, int priority), (thread, priority)) \
    X(void, Sleep, (DWORD milliseconds), (milliseconds)) \
    X(DWORD, WaitForSingleObject, (HANDLE handle, DWORD milliseconds), (handle, milliseconds))

// Implemented by runner.c: a thread entry needs the other calling convention, and wave has no heap.
#define KERNEL32_IMPORTS(X) \
    KERNEL32_FORWARDED(X) \
    X(HANDLE, CreateThread, (LPSECURITY_ATTRIBUTES security, SIZE_T stack, LPTHREAD_START_ROUTINE entry, \
      LPVOID argument, DWORD flags, LPDWORD id), (security, stack, entry, argument, flags, id)) \
    X(HANDLE, GetProcessHeap, (void), ()) \
    X(LPVOID, HeapAlloc, (HANDLE heap, DWORD flags, SIZE_T bytes), (heap, flags, bytes)) \
    X(BOOL, HeapFree, (HANDLE heap, DWORD flags, LPVOID memory), (heap, flags, memory))

struct Bridge {
    SIZE_T hostBytes;    // sizeof(struct Host), which both sides must agree on
    struct Host *host;
    atomic_int *blocks;  // Heap blocks in use
    void (BRIDGE_ABI *fail)(int line, const char *text); // Reports a failed check and ends the process.
    void (BRIDGE_ABI *pass)(const char *text);
    void (BRIDGE_ABI *hold)(void); // host_hold
    int (BRIDGE_ABI *lockDepth)(void); // host_lock_depth
#define X(result, name, parameters, arguments) result (BRIDGE_ABI *name) parameters;
    KERNEL32_IMPORTS(X)
#undef X
};

#ifdef _WIN32
extern const struct Bridge *bridge; // Set by TestMain.
#endif
