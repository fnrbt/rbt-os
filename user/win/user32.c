#include "user32.h"
#include "win32k.h"
#include "win_protocol.h"

#ifndef APP_DESKTOP
enum {
    // Encoded system-color values are not actual brush handles.
    StockWhite = COLOR_MENUBAR + 2, StockWindow, StockInfo, StockHighlight
};
static const COLORREF stockColors[] = {0xffffff, 0x7ac24d, 0x2743e9, 0xdf6932};
static const SERVERINFO serverInfo = {
    .ahbrSystem = {
        [COLOR_WINDOW] = (HBRUSH)StockWindow,
        [COLOR_BTNFACE] = (HBRUSH)StockWhite,
        [COLOR_INFOBK] = (HBRUSH)StockInfo,
        [COLOR_HIGHLIGHT] = (HBRUSH)StockHighlight,
    },
};
const SERVERINFO * const gpsi = &serverInfo;

static SURFOBJ dib = { .pvScan0 = (void *)WIN_PIXEL_BASE, .lDelta = WinStride };
#endif

// One thread per PE instance. Neither the callback nor the handle tables
// belong to the compositor or cross the port.
static struct {
    WND wnd;
#ifdef APP_DESKTOP
    WCHAR name[256];
#else
    WCHAR name[64];
#endif
    HWND window;
    uint32_t grant;
    HGDIOBJ brush;
    BOOL dirty, painting, quitting;
    int exitCode;
    volatile DWORD lastError;
#ifdef APP_DESKTOP
    UINT_PTR timer;
    TIMERPROC callback;
    uint64_t period, due;
    int width, height;
    BOOL capture, visible, compact;
    UINT held, classStyle;
    WORD menuId;
    LONG_PTR userData, style, exStyle;
    BYTE keys[256];
    MSG queue[64];
    unsigned head, count;
#endif
} session;

_Static_assert(sizeof(MSG) == 48 && sizeof(PAINTSTRUCT) == 72 && sizeof(WNDCLASSW) == 72,
               "Win64 window structure sizes");
_Static_assert(offsetof(MSG, wParam) == 16 && offsetof(MSG, pt) == 36 &&
               offsetof(PAINTSTRUCT, rcPaint) == 12 && offsetof(WNDCLASSW, lpfnWndProc) == 8,
               "Win64 window structure offsets");

extern int64_t WindowCall(const uint32_t *words);
static int64_t request(uint32_t op, HWND window, uint32_t a, uint32_t b,
                       uint32_t c, uint32_t d, uint32_t e)
{
    const uint32_t record[8] = {op, (uint32_t)(uintptr_t)window, a, b, c, d, e, 0};
    return WindowCall(record);
}

void WINAPI SetLastError(DWORD error)
{
    session.lastError = error;
}

#ifdef APP_DESKTOP
int WinWidth = 800, WinHeight = 600;
#include "apps/window.h"
#endif

ATOM WINAPI RegisterClassExW(const WNDCLASSEXW *cls)
{
#ifdef APP_DESKTOP
    return AppRegisterClass(cls);
#else
    if (!cls || !cls->lpfnWndProc || !cls->lpszClassName || !cls->lpszClassName[0] ||
        cls->cbClsExtra || cls->cbWndExtra || session.wnd.lpfnWndProc) return 0;
    for (unsigned i = 0; i < 64; ++i) {
        if (!(session.name[i] = cls->lpszClassName[i])) {
            session.wnd.lpfnWndProc = cls->lpfnWndProc;
            return 1;
        }
    }
    return 0;
#endif
}

HWND WINAPI CreateWindowExW(DWORD ex, LPCWSTR cls, LPCWSTR title, DWORD style,
                            int x, int y, int width, int height, HWND parent, HMENU menu,
                            HINSTANCE module, void *param)
{
    (void)title; (void)x; (void)y; (void)module;
#ifdef APP_DESKTOP
    if ((style & WS_CHILD) || ((style & WS_POPUP) && AppIsChild(parent)))
        return AppChildCreateEx(cls,title,style,ex,x,y,width,height,parent,menu,module,param);
    WNDCLASSEXW info;
    if (parent || session.window || !AppClassInfo(cls, &info)) return NULL;
    cls = info.lpszClassName;
    for (unsigned i = 0; (session.name[i] = cls[i]) != 0; ++i) {}
    session.wnd.lpfnWndProc = info.lpfnWndProc;
    session.classStyle = info.style;
    session.menuId = IS_INTRESOURCE(info.lpszMenuName) ? LOWORD(info.lpszMenuName) : 0;
    if (!menu && info.lpszMenuName && !(menu = LoadMenuW(module,info.lpszMenuName))) return NULL;
#else
    if (ex || parent || menu || param || !(style & WS_VISIBLE) ||
        !session.wnd.lpfnWndProc || !cls || session.window) return NULL;
    for (unsigned i = 0; ; ++i) {
        if (cls[i] != session.name[i]) return NULL;
        if (!cls[i]) break;
    }
#endif
#ifdef APP_DESKTOP
    int maxHeight = WinHeight - (menu ? 16 : 0);
    if (width == CW_USEDEFAULT || width > WinWidth) width = WinWidth;
    if (height == CW_USEDEFAULT || height > maxHeight) height = maxHeight;
    if (width < 1 || height < 1) return NULL;
    session.width = width;
    session.height = height;
    const uint64_t opened = request(WinOpen, NULL, WinWidth, WinHeight, !session.compact, 0, 0);
#else
    const uint64_t opened = request(WinOpen, NULL, width, height, 0, 0, 0);
#endif
    if ((uint32_t)opened != 1 || !(opened >> 32)) return NULL;
    session.grant = (uint32_t)(opened >> 32);
    session.window = (HWND)1;
#ifdef APP_DESKTOP
    session.style = style;
    session.exStyle = ex;
    session.visible = !!(style & WS_VISIBLE);
    if (menu) {
        if (!SetMenu(session.window, menu)) {
            DestroyWindow(session.window);
            return NULL;
        }
    }
    CREATESTRUCTW create = {.hInstance = module, .lpCreateParams = param, .hMenu = menu,
        .dwExStyle = ex, .x = x, .y = y, .cx = width, .cy = height,
        .style = (LONG)style, .lpszClass = cls, .lpszName = title};
    if (session.wnd.lpfnWndProc(session.window, WM_CREATE, 0, (LPARAM)&create) == -1) {
        DestroyWindow(session.window);
        return NULL;
    }
    if (session.window) SendMessageW(session.window, WM_SIZE, SIZE_RESTORED, MAKELPARAM(session.width,session.height));
#endif
    return session.window;
}

BOOL NTAPI NtUserGetMessage(PMSG msg, HWND window, UINT first, UINT last)
{
    if (!msg || window || first || last) return -1;
#ifdef APP_DESKTOP
again:
    if (session.count) {
        *msg = session.queue[session.head];
        session.head = (session.head + 1) % 64;
        --session.count;
        if (AppNotesInput(msg->message, msg->wParam, msg->lParam)) goto again;
        // Let the application run its accelerator and modeless-dialog filters
        // before DispatchMessageW delivers a posted child message.
        if (msg->hwnd && !IsWindow(msg->hwnd)) goto again;
        return msg->message != WM_QUIT;
    }
#endif
    __builtin_memset(msg, 0, sizeof(*msg));
    msg->hwnd = session.window;
    if (session.quitting) {
        msg->message = WM_QUIT;
        msg->wParam = (uint32_t)session.exitCode;
#ifdef APP_DESKTOP
        session.quitting = FALSE;
#endif
        return FALSE;
    }
    if (!session.window) return -1;
    if (session.dirty) { msg->message = WM_PAINT; return TRUE; }
    int64_t response;
    for (;;) {
        uint32_t timeout = UINT32_MAX;
#ifdef APP_DESKTOP
        if (session.timer) {
            uint64_t now = AppMillis();
            if (now >= session.due) {
                session.due = now + session.period;
                msg->message = WM_TIMER;
                msg->time = (DWORD)now;
                msg->wParam = session.timer;
                msg->lParam = (LPARAM)session.callback;
                return TRUE;
            }
            uint64_t remaining = session.due - now;
            timeout = remaining > INT32_MAX ? INT32_MAX : (uint32_t)remaining;
        }
#endif
        response = request(WinPoll, session.window, timeout, 0, 0, 0, 0);
        if (!response) continue;
        if (response == -1) return -1;
        msg->message = (UINT)response;
        msg->lParam = (uint32_t)((uint64_t)response >> 32);
#ifdef APP_DESKTOP
        msg->message = LOWORD(response);
        msg->wParam = HIWORD(response);
        if (msg->message == WM_SIZE) {
            WinWidth = LOWORD(msg->lParam);
            WinHeight = HIWORD(msg->lParam);
            session.width = WinWidth;
            session.height = max(1, WinHeight - (GetMenu(session.window) ? 16 : 0));
            msg->lParam = MAKELPARAM(session.width, session.height);
            AppInvalidate();
            return TRUE;
        }
        if (msg->message == WM_KILLFOCUS) {
            session.held = session.capture = 0;
            __builtin_memset(session.keys, 0, sizeof session.keys);
        }
        if (msg->message >= WM_KEYFIRST && msg->message <= WM_SYSKEYUP && msg->wParam < 256) {
            UINT vk = (UINT)msg->wParam;
            BOOL down = msg->message == WM_KEYDOWN || msg->message == WM_SYSKEYDOWN;
            if (down && !session.keys[vk] && vk == VK_CAPITAL) session.keys[vk] ^= 1;
            session.keys[vk] = (session.keys[vk] & 1) | (down ? 128 : 0);
        }
        if (msg->message >= WM_MOUSEFIRST && msg->message <= WM_MOUSELAST) {
            int x = (short)LOWORD(msg->lParam) - AppOriginX();
            int y = (short)HIWORD(msg->lParam) - AppOriginY();
            if (!(session.classStyle & CS_DBLCLKS)) {
                if (msg->message == WM_LBUTTONDBLCLK) msg->message = WM_LBUTTONDOWN;
                if (msg->message == WM_RBUTTONDBLCLK) msg->message = WM_RBUTTONDOWN;
            }
            switch (msg->message) {
            case WM_LBUTTONDBLCLK: case WM_LBUTTONDOWN: session.held |= MK_LBUTTON; break;
            case WM_RBUTTONDBLCLK: case WM_RBUTTONDOWN: session.held |= MK_RBUTTON; break;
            case WM_LBUTTONUP: session.held &= ~MK_LBUTTON; break;
            case WM_RBUTTONUP: session.held &= ~MK_RBUTTON; break;
            }
            msg->lParam = MAKELPARAM(x, y);
            msg->pt = (POINT){x, y};
            msg->wParam = session.held | (session.keys[VK_SHIFT] ? MK_SHIFT : 0)
                                       | (session.keys[VK_CONTROL] ? MK_CONTROL : 0);
            if (AppNotesInput(msg->message, msg->wParam, msg->lParam)) goto again;
            if (AppDialogInput(session.window, msg->message, msg->wParam, msg->lParam)) goto again;
            if (!session.capture && (x < 0 || y < 0 || x >= session.width || y >= session.height))
                continue;
        } else {
            if (AppNotesInput(msg->message, msg->wParam, msg->lParam) ||
                AppSystemMenuInput(session.window,msg->message,msg->wParam,msg->lParam) ||
                AppDialogInput(session.window,msg->message,msg->wParam,msg->lParam)) goto again;
        }
        if (AppChildInput(msg->message, msg->wParam, msg->lParam)) {
            if (msg->message == WM_KEYDOWN) TranslateMessage(msg);
            goto again;
        }
#else
        if (msg->message == WM_LBUTTONDOWN) msg->wParam = MK_LBUTTON;
#endif
        return TRUE;
    }
}

PWND ValidateHwnd(HWND hwnd)
{
    if (hwnd && hwnd == session.window) return &session.wnd;
#ifdef APP_DESKTOP
    static WND childDispatch = {.lpfnWndProc = SendMessageW};
    if (AppIsChild(hwnd)) return &childDispatch;
#endif
    SetLastError(ERROR_INVALID_WINDOW_HANDLE);
    return NULL;
}

LRESULT IntCallMessageProc(PWND wnd, HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam, BOOL ansi)
{
    // Only same-thread Unicode WNDPROCs are registered by this projection.
    if (ansi) return 0;
    return wnd->lpfnWndProc(hwnd, msg, wparam, lparam);
}

LRESULT NTAPI NtUserDispatchMessage(PMSG msg)
{
    PWND wnd = ValidateHwnd(msg->hwnd);
    if (!wnd || msg->message != WM_PAINT) return 0;
    return IntCallMessageProc(wnd, msg->hwnd, msg->message, msg->wParam, msg->lParam, FALSE);
}

BOOL NTAPI NtUserRedrawWindow(HWND window, const RECT *rect, HRGN region, UINT flags)
{
    if (!window || window != session.window || rect || region || flags != RDW_INVALIDATE)
        return FALSE;
    session.dirty = TRUE;
    return TRUE;
}

HDC NTAPI NtUserBeginPaint(HWND window, PAINTSTRUCT *paint)
{
    if (!window || window != session.window || !paint || session.painting) return NULL;
    session.painting = TRUE;
    session.dirty = FALSE;
#ifdef APP_DESKTOP
    AppGdiResetDisplay();
    *paint = (PAINTSTRUCT){.hdc = (HDC)1, .rcPaint = {0, 0, session.width, session.height}};
    AppFill(0, 0, WinWidth, WinHeight, 0x263342);
    AppFill(AppOriginX()-2, AppOriginY()-2, session.width+4, session.height+4, 0xe8e8e8);
    AppFill(AppOriginX(), AppOriginY(), session.width, session.height, 0xc0c0c0);
#else
    session.brush = (HGDIOBJ)StockWhite;
    *paint = (PAINTSTRUCT){.hdc = (HDC)1, .rcPaint = {0, 0, WinWidth, WinHeight}};
#endif
    return paint->hdc;
}

#ifndef APP_DESKTOP
HGDIOBJ WINAPI SelectObject(HDC dc, HGDIOBJ object)
{
    uintptr_t stock = (uintptr_t)object;
    if (!session.painting || dc != (HDC)1 ||
        stock - StockWhite >= sizeof(stockColors) / sizeof(*stockColors))
        return NULL;
    HGDIOBJ previous = session.brush;
    session.brush = object;
    return previous;
}

BOOL WINAPI PatBlt(HDC dc, int x, int y, int width, int height, DWORD rop)
{
    if (!session.painting || dc != (HDC)1 || rop != PATCOPY ||
        x < 0 || x >= WinWidth || y < 0 || y >= WinHeight ||
        width <= 0 || width > WinWidth - x || height <= 0 || height > WinHeight - y)
        return FALSE;
    const COLORREF color = stockColors[(uintptr_t)session.brush - StockWhite];
    const ULONG pixel = ((color & 0xff) << 16) | (color & 0xff00) | (color >> 16);
    RECTL rect = {x, y, x + width, y + height};
    return DIB_32BPP_ColorFill(&dib, &rect, pixel);
}
#endif

BOOL NTAPI NtUserEndPaint(HWND window, const PAINTSTRUCT *paint)
{
    if (!window || window != session.window || !session.painting || !paint || paint->hdc != (HDC)1)
        return FALSE;
#ifdef APP_DESKTOP
    AppChildPaint(paint->hdc);
    AppDialogOverlay(window, paint->hdc);
    AppNotesPaint(paint->hdc);
    AppGdiResetDisplay();
#endif
    session.painting = FALSE;
    // A superseded frame (2) is consumed without display; WM_SIZE will
    // invalidate the new client. A failed present remains an error.
    return request(WinPresent, window, session.grant, 0, WinPixelBytes, WinStride, WinXrgb8888) > 0;
}

// Return a full BOOL for the public Win64 export aliased to this entry.
BOOL NTAPI NtUserDestroyWindow(HWND window)
{
    if (!window || window != session.window || request(WinDestroy, window, 0, 0, 0, 0, 0) != 1)
        return FALSE;
#ifdef APP_DESKTOP
    // WM_DESTROY handlers still query placement and detach child subclasses.
    session.visible = FALSE;
    session.wnd.lpfnWndProc(window, WM_DESTROY, 0, 0);
    AppSystemMenuDetach(window);
    AppChildClear();
    AppDialogDetachMenu(window);
    session.timer = 0;
    session.capture = FALSE;
    session.held = 0;
    session.dirty = FALSE;
    session.userData = 0;
#endif
    session.window = NULL;
    session.grant = 0;
#ifndef APP_DESKTOP
    session.wnd.lpfnWndProc(window, WM_DESTROY, 0, 0);
#endif
    return TRUE;
}

LRESULT WINAPI DefWindowProcW(HWND window, UINT message, WPARAM w, LPARAM l)
{
    (void)w; (void)l;
    if (message == WM_CLOSE) NtUserDestroyWindow(window);
#ifdef APP_DESKTOP
    if (message == WM_NCCREATE) return TRUE;
    if (message == WM_SYSCOMMAND && (w & 0xfff0) == SC_CLOSE) return SendMessageW(window,WM_CLOSE,0,0);
    if (message == WM_PAINT) {
        PAINTSTRUCT paint;
        if (BeginPaint(window, &paint)) EndPaint(window, &paint);
    }
#endif
    return 0;
}

void NtUserxPostQuitMessage(int code)
{
    session.quitting = TRUE;
    session.exitCode = code;
}
