// rbtshell.dll: the Win64 signatures of ShellExecuteW and ShellExecuteExW around RbtShell.fs.
// This is not a SHELL32: it opens granted targets and has no other function.
#define _SHELL32_ // Define these functions instead of importing them.
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <shellapi.h>

enum { MaxTarget = 1024, Opened = 33 }; // Any HINSTANCE above 32 means success.
_Static_assert(sizeof(SHELLEXECUTEINFOW) == 112 && offsetof(SHELLEXECUTEINFOW, lpVerb) == 16 &&
               offsetof(SHELLEXECUTEINFOW, hInstApp) == 56 && offsetof(SHELLEXECUTEINFOW, hProcess) == 104,
               "Win64 SHELLEXECUTEINFOW layout");
_Static_assert(SEE_MASK_FLAG_NO_UI == 0x400, "RbtShell.fs mask");

// RbtShell.fs. Returns 1 if the target was opened, otherwise 0.
int64_t WINAPI RbtShellRequest(LPCWSTR verb, LPCWSTR file, LPCWSTR parameters, LPCWSTR directory, int64_t mask,
                               uint8_t buffer[MaxTarget]);

static HINSTANCE request(LPCWSTR verb, LPCWSTR file, LPCWSTR parameters, LPCWSTR directory, ULONG mask)
{
    uint8_t buffer[MaxTarget];
    if (RbtShellRequest(verb, file, parameters, directory, mask, buffer) == 1) return (HINSTANCE)Opened;
    SetLastError(ERROR_ACCESS_DENIED);
    return (HINSTANCE)SE_ERR_ACCESSDENIED;
}

// The owner window and show command only matter for UI and processes, and there are none here.
HINSTANCE WINAPI ShellExecuteW(HWND, LPCWSTR verb, LPCWSTR file, LPCWSTR parameters, LPCWSTR directory, INT)
{
    return request(verb, file, parameters, directory, SEE_MASK_DEFAULT);
}

// Fields that only a refused mask bit enables may hold garbage, and are ignored.
WINBOOL WINAPI ShellExecuteExW(SHELLEXECUTEINFOW *info)
{
    if (!info || info->cbSize != sizeof *info) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    info->hProcess = NULL;
    info->hInstApp = request(info->lpVerb, info->lpFile, info->lpParameters, info->lpDirectory, info->fMask);
    return info->hInstApp == (HINSTANCE)Opened;
}

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID) { return TRUE; }
