// The part of KERNEL32 that winmm.c and timer.c use, implemented over pthreads by kernel32.c.
// Compile with -fshort-wchar. DWORD stays 32 bits, as on Win64.
#pragma once
#include <pthread.h>
#include <stddef.h>
#include <stdint.h>

#define WINAPI
typedef int32_t BOOL;
typedef uint8_t BYTE;
typedef uint16_t WORD;
typedef uint32_t DWORD, UINT, *LPDWORD;
typedef uintptr_t DWORD_PTR, UINT_PTR;
typedef wchar_t WCHAR;
typedef const WCHAR *LPCWSTR;
typedef char *LPSTR;
typedef const char *LPCSTR;
typedef void *HANDLE, *HMODULE, *HINSTANCE, *LPVOID;
typedef DWORD (*LPTHREAD_START_ROUTINE)(LPVOID);
typedef pthread_mutex_t CRITICAL_SECTION;
_Static_assert(sizeof(WCHAR) == 2, "compile with -fshort-wchar");

#define TRUE 1
#define FALSE 0
#define INVALID_HANDLE_VALUE ((HANDLE)(intptr_t)-1)
#define INFINITE 0xffffffffu
#define WAIT_FAILED 0xffffffffu
#define GENERIC_READ 0x80000000u
#define GENERIC_WRITE 0x40000000u
enum {
    FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3,
    ERROR_FILE_NOT_FOUND = 2, ERROR_ACCESS_DENIED = 5, ERROR_NOT_READY = 21, ERROR_SHARING_VIOLATION = 32,
    ERROR_INVALID_PARAMETER = 87, ERROR_BUSY = 170, ERROR_IO_DEVICE = 1117,
    WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 258,
    THREAD_PRIORITY_HIGHEST = 2, GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 4,
    DLL_PROCESS_DETACH = 0, DLL_PROCESS_ATTACH = 1,
};

BOOL CloseHandle(HANDLE);
HANDLE CreateEventW(void *security, BOOL manual, BOOL signaled, LPCWSTR name);
HANDLE CreateFileW(LPCWSTR, DWORD access, DWORD share, void *security, DWORD disposition, DWORD flags, HANDLE);
HANDLE CreateThread(void *security, size_t stack, LPTHREAD_START_ROUTINE, LPVOID, DWORD flags, DWORD *id);
void DeleteCriticalSection(CRITICAL_SECTION *);
BOOL DeviceIoControl(HANDLE, DWORD code, void *in, DWORD inBytes, void *out, DWORD outBytes, DWORD *returned, void *);
BOOL DisableThreadLibraryCalls(HMODULE);
void EnterCriticalSection(CRITICAL_SECTION *);
BOOL FreeLibrary(HMODULE);
void FreeLibraryAndExitThread(HMODULE, DWORD);
DWORD GetCurrentThreadId(void);
DWORD GetLastError(void);
BOOL GetModuleHandleExW(DWORD flags, LPCWSTR, HMODULE *);
DWORD GetTickCount(void);
void InitializeCriticalSection(CRITICAL_SECTION *);
void LeaveCriticalSection(CRITICAL_SECTION *);
BOOL PulseEvent(HANDLE);
BOOL SetEvent(HANDLE);
BOOL SetThreadPriority(HANDLE, int);
void Sleep(DWORD);
DWORD WaitForSingleObject(HANDLE, DWORD);
BOOL DllMain(HINSTANCE, DWORD, LPVOID);
