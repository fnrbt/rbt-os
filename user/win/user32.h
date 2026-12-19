#ifndef WIN_REACTOS_USER32_H
#define WIN_REACTOS_USER32_H

// USER32 is the implementation, not a PE import. The isolated image's GDI
// entry points are resolved at link time too.
#define _USER32_
#define _GDI32_
#define _KERNEL32_
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <undocuser.h>
#include <stddef.h>
#include <stdint.h>

#ifndef DSS_DEFAULT
#define DSS_DEFAULT 64
#endif

// Native x64 SEH syntax for the Windows-target Clang build.
#define _SEH2_TRY __try
#define _SEH2_EXCEPT(filter) __except(filter)
#define _SEH2_END
#define DECLSPEC_HOTPATCH
#define WINE_DEFAULT_DEBUG_CHANNEL(channel)
#define ERR(...) ((void)0)
#define WARN(...) ((void)0)

// View of ntuser.h's shared state. Only the fields used by the selected
// USER32 code are mapped, and this type never crosses the service boundary.
#define NUM_SYSCOLORS 31
#define WNDS_SERVERSIDEWINDOWPROC 0x00040000
typedef struct {
    HBRUSH ahbrSystem[NUM_SYSCOLORS];
    HBRUSH hbrGray;
} SERVERINFO;
typedef struct {
    DWORD state;
    WNDPROC lpfnWndProc;
} WND, *PWND;
extern const SERVERINFO * const gpsi;

// Declarations for the full drawing translation unit. The non-FillRect
// functions that need these services are not exported or linked into the PE.
extern USERAPIHOOK guah;
BOOL WINAPI LoadUserApiHook(void);
BOOL FASTCALL BeginIfHookedUserApiHook(void);
BOOL FASTCALL EndUserApiHook(void);
BOOL get_icon_size(HICON icon, SIZE *size);
BOOL NTAPI NtUserFlashWindowEx(PFLASHWINFO info);
BOOL NTAPI NtUserSystemParametersInfo(UINT action, UINT param, PVOID value, UINT flags);

// Existing Win32k and registration entry points used by the USER32 leaves.
PWND ValidateHwnd(HWND hwnd);
LRESULT IntCallMessageProc(PWND wnd, HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam, BOOL ansi);
LRESULT NTAPI NtUserDispatchMessage(PMSG msg);
BOOL NTAPI NtUserGetMessage(PMSG msg, HWND hwnd, UINT first, UINT last);
void NtUserxPostQuitMessage(int code);
BOOL NTAPI NtUserRedrawWindow(HWND hwnd, const RECT *rect, HRGN region, UINT flags);

#endif
