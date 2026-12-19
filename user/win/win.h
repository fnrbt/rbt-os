#ifndef RBT_WIN_H
#define RBT_WIN_H

#include <stddef.h>
#include <stdint.h>

#define WINAPI __stdcall
#ifdef BUILD_USER32
#define WINUSERAPI
#else
#define WINUSERAPI __declspec(dllimport)
#endif

typedef int BOOL;
typedef uint16_t ATOM;
typedef uint32_t UINT, DWORD, COLORREF;
typedef int32_t LONG;
typedef wchar_t WCHAR;
typedef uintptr_t WPARAM;
typedef intptr_t LPARAM, LRESULT;
typedef struct HWND__ *HWND;
typedef struct HDC__ *HDC;
typedef struct HBRUSH__ *HBRUSH;
typedef struct HINSTANCE__ *HINSTANCE;
typedef struct HMENU__ *HMENU;
typedef struct HICON__ *HICON;
typedef struct HCURSOR__ *HCURSOR;

typedef LRESULT (WINAPI *WNDPROC)(HWND, UINT, WPARAM, LPARAM);

typedef struct {
    UINT style;
    WNDPROC lpfnWndProc;
    int cbClsExtra, cbWndExtra;
    HINSTANCE hInstance;
    HICON hIcon;
    HCURSOR hCursor;
    HBRUSH hbrBackground;
    const WCHAR *lpszMenuName, *lpszClassName;
} WNDCLASSW;

typedef struct { LONG x, y; } POINT;
typedef struct { LONG left, top, right, bottom; } RECT;

typedef struct {
    HWND hwnd;
    UINT message;
    WPARAM wParam;
    LPARAM lParam;
    DWORD time;
    POINT pt;
    DWORD lPrivate;
} MSG;

typedef struct {
    HDC hdc;
    BOOL fErase;
    RECT rcPaint;
    BOOL fRestore, fIncUpdate;
    uint8_t rgbReserved[32];
} PAINTSTRUCT;

enum {
    WM_DESTROY = 0x0002,
    WM_PAINT = 0x000f,
    WM_CLOSE = 0x0010,
    WM_QUIT = 0x0012,
    WM_LBUTTONDOWN = 0x0201,
    MK_LBUTTON = 0x0001,
    WS_VISIBLE = 0x10000000,
    WS_OVERLAPPEDWINDOW = 0x00cf0000
};
#define CW_USEDEFAULT INT32_MIN
enum { COLOR_WINDOW = 5, COLOR_HIGHLIGHT = 13, COLOR_BTNFACE = 15, COLOR_INFOBK = 24 };

WINUSERAPI ATOM WINAPI RegisterClassW(const WNDCLASSW *cls);
WINUSERAPI HWND WINAPI CreateWindowExW(DWORD ex_style, const WCHAR *class_name,
    const WCHAR *title, DWORD style, int x, int y, int width, int height, HWND parent,
    HMENU menu, HINSTANCE instance, void *param);
WINUSERAPI BOOL WINAPI GetMessageW(MSG *message, HWND hwnd, UINT min, UINT max);
WINUSERAPI LRESULT WINAPI DispatchMessageW(const MSG *message);
WINUSERAPI LRESULT WINAPI DefWindowProcW(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam);
WINUSERAPI HDC WINAPI BeginPaint(HWND hwnd, PAINTSTRUCT *paint);
WINUSERAPI BOOL WINAPI EndPaint(HWND hwnd, const PAINTSTRUCT *paint);
WINUSERAPI int WINAPI FillRect(HDC dc, const RECT *rect, HBRUSH brush);
WINUSERAPI BOOL WINAPI InvalidateRect(HWND hwnd, const RECT *rect, BOOL erase);
WINUSERAPI BOOL WINAPI DestroyWindow(HWND hwnd);
WINUSERAPI void WINAPI PostQuitMessage(int exit_code);

#endif
