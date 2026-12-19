#include "win.h"
#include "win_protocol.h"

enum {
    BadRole = 10, RegisterFailed, CreateFailed, GetMessageFailed, PaintFailed,
    InvalidateFailed, DestroyFailed
};

// The loader maps the writable image data privately for each client.
static int color;

static LRESULT WINAPI window_proc(HWND hwnd, UINT message, WPARAM wparam, LPARAM lparam)
{
    switch (message) {
    case WM_PAINT: {
        PAINTSTRUCT paint;
        HDC dc = BeginPaint(hwnd, &paint);
        if (dc) {
            const RECT top = {17, 11, 76, 34};
            const RECT edge = {WinWidth - 11, WinHeight - 7, WinWidth, WinHeight};
            const HBRUSH marker = (HBRUSH)(uintptr_t)(COLOR_BTNFACE + 1);
            const int filled = FillRect(dc, &paint.rcPaint, (HBRUSH)(uintptr_t)(color + 1))
                && FillRect(dc, &top, marker) && FillRect(dc, &edge, marker);
            if (filled && EndPaint(hwnd, &paint))
                return 0;
        }
        PostQuitMessage(PaintFailed);
        return 0;
    }
    case WM_LBUTTONDOWN:
        color = COLOR_HIGHLIGHT;
        if (!InvalidateRect(hwnd, NULL, 0))
            PostQuitMessage(InvalidateFailed);
        return 0;
    case WM_CLOSE:
        if (!DestroyWindow(hwnd))
            PostQuitMessage(DestroyFailed);
        return 0;
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    default:
        return DefWindowProcW(hwnd, message, wparam, lparam);
    }
}

int WINAPI ClientMain(unsigned role)
{
    if (role > 1)
        return BadRole;
    color = role == 0 ? COLOR_INFOBK : COLOR_WINDOW;

    static const WCHAR class_name[] = L"RbtWinClient";
    const WNDCLASSW cls = { .lpfnWndProc = window_proc, .lpszClassName = class_name };
    if (!RegisterClassW(&cls))
        return RegisterFailed;
    HWND window = CreateWindowExW(0, class_name, L"Win32 Client", WS_OVERLAPPEDWINDOW | WS_VISIBLE,
        CW_USEDEFAULT, CW_USEDEFAULT, WinWidth, WinHeight, NULL, NULL, NULL, NULL);
    if (!window)
        return CreateFailed;

    MSG message;
    BOOL result;
    while ((result = GetMessageW(&message, NULL, 0, 0)) > 0) {
        DispatchMessageW(&message);
    }
    return result < 0 ? GetMessageFailed : (int)message.wParam;
}
