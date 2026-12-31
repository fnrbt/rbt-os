#include "user32.h"
#include "win32k.h"
#include "win_protocol.h"

#if !defined(APP_DESKTOP) && !defined(APP_D3D9)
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
#ifdef APP_D3D9
    HINSTANCE module;
    BOOL visible;   // A host surface exists exactly while the window is shown.
    BOOL hostPaint; // Its initial WM_PAINT has not been polled yet.
    BOOL capsLock;
    UINT reserved;  // Command bytes the host has mapped beyond the view.
    UINT classStyle, held; // held: MK_* buttons and modifiers.
    POINT cursor;
    MSG character;  // Posted by TranslateMessage; empty when message is 0.
    uint32_t lastMsgSeq; // Last observed win32_msg_seq on confirmed empty poll.
    BOOL msgSeqSynced;   // TRUE after an empty poll while win32_pending == 0.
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
void AppClipboardPaste(UINT units);
#else
enum { ClassAtom = 1 };

static BOOL isClass(LPCWSTR name)
{
    if (!session.wnd.lpfnWndProc) return FALSE;
    if (IS_INTRESOURCE(name)) return (UINT_PTR)name == ClassAtom;
    for (unsigned i = 0; name[i] == session.name[i]; ++i)
        if (!name[i]) return TRUE;
    return FALSE;
}
#endif

#ifdef APP_D3D9
// The host desktop is a fixed 320x200 and a window's client area always fills
// it, whatever extent the application asks for.
static BOOL openHost(void)
{
    const uint64_t opened = request(WinOpen, NULL, WinWidth, WinHeight, 0, 0, 0);
    if ((uint32_t)opened != 1 || !(opened >> 32)) return FALSE;
    session.grant = (uint32_t)(opened >> 32);
    session.visible = session.hostPaint = TRUE;
    session.msgSeqSynced = FALSE;
    return TRUE;
}

static void forgetHost(void)
{
    session.grant = session.reserved = 0;
    session.visible = session.hostPaint = session.dirty = FALSE;
    session.held = 0;
    session.msgSeqSynced = FALSE;
}

static BOOL closeHost(void)
{
    if (request(WinDestroy, session.window, 0, 0, 0, 0, 0) != 1) return FALSE;
    forgetHost();
    return TRUE;
}

// The host retired this session. No window can exist without it, so end the
// message loop rather than let a PeekMessage loop spin forever.
static void loseHost(void)
{
    forgetHost();
    session.window = NULL;
    NtUserxPostQuitMessage(ERROR_INVALID_WINDOW_HANDLE);
}
#endif

ATOM WINAPI RegisterClassExW(const WNDCLASSEXW *cls)
{
#ifdef APP_DESKTOP
    return AppRegisterClass(cls);
#else
#ifdef APP_D3D9
    if (!cls || cls->cbSize != sizeof(*cls) || IS_INTRESOURCE(cls->lpszClassName)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return 0;
    }
#endif
    if (!cls || !cls->lpfnWndProc || !cls->lpszClassName || !cls->lpszClassName[0] ||
        cls->cbClsExtra || cls->cbWndExtra || session.wnd.lpfnWndProc) return 0;
    for (unsigned i = 0; i < 64; ++i) {
        if (!(session.name[i] = cls->lpszClassName[i])) {
            session.wnd.lpfnWndProc = cls->lpfnWndProc;
#ifdef APP_D3D9
            session.module = cls->hInstance;
            session.classStyle = cls->style;
#endif
            return ClassAtom;
        }
    }
    return 0;
#endif
}

#ifdef APP_D3D9
BOOL WINAPI UnregisterClassW(LPCWSTR name, HINSTANCE module)
{
    // NULL names the executable, the only module that registers classes here.
    if (!isClass(name) || (module && session.module && module != session.module)) {
        SetLastError(ERROR_CLASS_DOES_NOT_EXIST);
        return FALSE;
    }
    if (session.window) {
        SetLastError(ERROR_CLASS_HAS_WINDOWS);
        return FALSE;
    }
    session.wnd.lpfnWndProc = NULL;
    return TRUE;
}
#endif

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
    if (ex || parent || menu || param || session.window || !isClass(cls)) return NULL;
#endif
#ifdef APP_D3D9
    (void)width; (void)height;
    if ((style & WS_VISIBLE) && !openHost()) return NULL;
    session.window = (HWND)1;
#else
#ifndef APP_DESKTOP
    if (!(style & WS_VISIBLE)) return NULL;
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
#ifdef APP_D3D9
    if (session.character.message) {
        *msg = session.character;
        session.character.message = 0;
        return TRUE;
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
        // Only the host's own reply is an approved paste. A WM_PASTE that the
        // app posts comes from the queue above.
        if (msg->message == WM_PASTE) {
            AppClipboardPaste((UINT)msg->wParam);
            goto again;
        }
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
#ifdef APP_D3D9
        if (msg->message == WM_PAINT) session.hostPaint = FALSE;
#endif
        if (msg->message == WM_LBUTTONDOWN) msg->wParam = MK_LBUTTON;
#endif
        return TRUE;
    }
}

#ifdef APP_D3D9
static void hold(UINT flag, BOOL down)
{
    session.held = down ? session.held | flag : session.held & ~flag;
}

// WinPoll packs lParam in bits 63:32, wParam in 31:16 and the message in 15:0.
static void decodeMessage(MSG *msg, uint64_t response)
{
    msg->message = LOWORD(response);
    msg->wParam = HIWORD(response);
    msg->lParam = (LPARAM)(response >> 32);
    if (!(session.classStyle & CS_DBLCLKS)) {
        if (msg->message == WM_LBUTTONDBLCLK) msg->message = WM_LBUTTONDOWN;
        if (msg->message == WM_RBUTTONDBLCLK) msg->message = WM_RBUTTONDOWN;
    }
    const BOOL down = msg->message == WM_KEYDOWN || msg->message == WM_SYSKEYDOWN;
    switch (msg->message) {
    case WM_PAINT: session.hostPaint = FALSE; break;
    case WM_KILLFOCUS: session.held = 0; break;
    case WM_KEYDOWN: case WM_KEYUP: case WM_SYSKEYDOWN: case WM_SYSKEYUP:
        if (msg->wParam == VK_SHIFT) hold(MK_SHIFT, down);
        if (msg->wParam == VK_CONTROL) hold(MK_CONTROL, down);
        // lParam bit 30 marks an autorepeat, which does not toggle.
        if (msg->wParam == VK_CAPITAL && down && !(msg->lParam & 0x40000000))
            session.capsLock = !session.capsLock;
        break;
    case WM_LBUTTONDOWN: case WM_LBUTTONDBLCLK: hold(MK_LBUTTON, TRUE); break;
    case WM_LBUTTONUP: hold(MK_LBUTTON, FALSE); break;
    case WM_RBUTTONDOWN: case WM_RBUTTONDBLCLK: hold(MK_RBUTTON, TRUE); break;
    case WM_RBUTTONUP: hold(MK_RBUTTON, FALSE); break;
    }
    if (msg->message >= WM_MOUSEFIRST && msg->message <= WM_MOUSELAST) {
        msg->wParam = session.held;
        session.cursor = (POINT){(short)LOWORD(msg->lParam), (short)HIWORD(msg->lParam)};
    }
}

// Never blocks. There is no queue to search or leave a message in, so message
// filters and PM_NOREMOVE fail instead of being ignored.
BOOL WINAPI PeekMessageW(LPMSG msg, HWND window, UINT first, UINT last, UINT remove)
{
    if (!msg || window || first || last || (remove & ~PM_NOYIELD) != PM_REMOVE) {
        SetLastError(msg ? ERROR_NOT_SUPPORTED : ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    if (session.character.message) {
        *msg = session.character;
        session.character.message = 0;
        return TRUE;
    }
    int64_t response = 0;
    if (!session.quitting && session.visible) {
        /* Zero-syscall empty-poll fast-path: check atomic win32_msg_seq & win32_pending
         * on the kernel-mapped RO status page before touching the host/CSR. */
        const volatile RbtProcStatusPage *st =
            (const volatile RbtProcStatusPage *)(uintptr_t)RBT_PROC_STATUS_PAGE_VA;
        int skip_poll = 0;
        if (st->magic == RBT_STATUS_MAGIC && (st->flags & RBT_STATUS_FLAG_WIN32_SEQ)) {
            uint32_t seq = __atomic_load_n(&st->win32_msg_seq, __ATOMIC_ACQUIRE);
            uint32_t pending = __atomic_load_n(&st->win32_pending, __ATOMIC_ACQUIRE);
            if (session.msgSeqSynced && pending == 0U && seq == session.lastMsgSeq) {
                skip_poll = 1;
            }
        }
        if (!skip_poll) {
            response = request(WinPoll, session.window, 0, 0, 0, 0, 0);
            if (response == -1) {
                loseHost();
            } else if (response == 0 && st->magic == RBT_STATUS_MAGIC &&
                       (st->flags & RBT_STATUS_FLAG_WIN32_SEQ)) {
                uint32_t seq = __atomic_load_n(&st->win32_msg_seq, __ATOMIC_ACQUIRE);
                uint32_t pending = __atomic_load_n(&st->win32_pending, __ATOMIC_ACQUIRE);
                if (pending == 0U) {
                    session.lastMsgSeq = seq;
                    session.msgSeqSynced = TRUE;
                } else {
                    session.msgSeqSynced = FALSE;
                }
            } else if (response != 0) {
                session.msgSeqSynced = FALSE;
            }
        }
    }
    if (session.quitting) {
        session.quitting = FALSE;
        *msg = (MSG){.message = WM_QUIT, .wParam = (uint32_t)session.exitCode, .pt = session.cursor};
        return TRUE;
    }
    // As on Windows, WM_PAINT is only generated once no input is waiting.
    if (!response && !(session.visible && session.dirty)) return FALSE;
    MSG next = {.hwnd = session.window, .message = WM_PAINT};
    if (response) decodeMessage(&next, (uint64_t)response);
    uint64_t now_ns = 0;
    if (rbt_win_clock_read_ns((const volatile RbtClockPage *)(uintptr_t)RBT_CLOCK_PAGE_VA, &now_ns, NULL)) {
        next.time = (DWORD)(now_ns / UINT64_C(1000000));
    } else {
        next.time = (DWORD)request(WinTicks, session.window, 0, 0, 0, 0, 0);
    }
    next.pt = session.cursor;
    *msg = next;
    return TRUE;
}

// US layout, matching the host's virtual keys. Zero means no character.
static WCHAR keyCharacter(UINT key)
{
    const BOOL shift = !!(session.held & MK_SHIFT);
    if (session.held & MK_CONTROL) {
        if (key >= 'A' && key <= 'Z') return (WCHAR)(key - 'A' + 1);
        return key == VK_RETURN ? '\n' : key == VK_BACK ? 0x7f : 0;
    }
    if (key >= 'A' && key <= 'Z') return (WCHAR)(shift != session.capsLock ? key : key + 32);
    if (key >= '0' && key <= '9') return (WCHAR)(shift ? (UINT)")!@#$%^&*("[key - '0'] : key);
    if (key >= VK_NUMPAD0 && key <= VK_NUMPAD9) return (WCHAR)('0' + key - VK_NUMPAD0);
    if (key >= VK_MULTIPLY && key <= VK_DIVIDE) return (WCHAR)"*+,-./"[key - VK_MULTIPLY];
    if (key >= VK_OEM_1 && key <= VK_OEM_3) return (WCHAR)(shift ? ":+<_>?~" : ";=,-./`")[key - VK_OEM_1];
    if (key >= VK_OEM_4 && key <= VK_OEM_7) return (WCHAR)(shift ? "{|}\"" : "[\\]'")[key - VK_OEM_4];
    switch (key) {
    case VK_SPACE: case VK_RETURN: case VK_BACK: case VK_TAB: case VK_ESCAPE: return (WCHAR)key;
    }
    return 0;
}

BOOL WINAPI TranslateMessage(const MSG *msg)
{
    if (!msg) return FALSE;
    switch (msg->message) {
    case WM_KEYDOWN: case WM_SYSKEYDOWN: {
        const WCHAR character = keyCharacter((UINT)msg->wParam);
        if (character) {
            session.character = *msg;
            session.character.message = msg->message == WM_KEYDOWN ? WM_CHAR : WM_SYSCHAR;
            session.character.wParam = character;
        }
        return TRUE;
    }
    // Key messages report success even when they produce no character.
    case WM_KEYUP: case WM_SYSKEYUP: return TRUE;
    default: return FALSE;
    }
}

BOOL WINAPI ShowWindow(HWND window, int command)
{
    if (!IsWindow(window)) {
        SetLastError(ERROR_INVALID_WINDOW_HANDLE);
        return FALSE;
    }
    // The result is the previous visibility, never a success code.
    const BOOL previous = session.visible;
    switch (command) {
    case SW_HIDE:
        if (previous && !closeHost()) SetLastError(ERROR_GEN_FAILURE);
        break;
    case SW_SHOWMINIMIZED: case SW_MINIMIZE: case SW_SHOWMINNOACTIVE: case SW_FORCEMINIMIZE:
        SetLastError(ERROR_NOT_SUPPORTED); // The host has no minimized state.
        break;
    case SW_SHOWNORMAL: case SW_SHOWMAXIMIZED: case SW_SHOWNOACTIVATE: case SW_SHOW:
    case SW_SHOWNA: case SW_RESTORE: case SW_SHOWDEFAULT:
        if (!previous && !openHost()) SetLastError(ERROR_GEN_FAILURE);
        break;
    default:
        SetLastError(ERROR_INVALID_PARAMETER);
    }
    return previous;
}

BOOL WINAPI UpdateWindow(HWND window)
{
    if (!IsWindow(window)) {
        SetLastError(ERROR_INVALID_WINDOW_HANDLE);
        return FALSE;
    }
    if (!session.visible || session.painting) return TRUE;
    if (session.hostPaint) {
        // The first poll of a new surface always yields its initial WM_PAINT.
        // Take it now so that it is not delivered a second time.
        if (request(WinPoll, window, 0, 0, 0, 0, 0) != WM_PAINT) {
            loseHost();
            return FALSE;
        }
        session.hostPaint = FALSE;
        session.dirty = TRUE;
    }
    if (session.dirty) session.wnd.lpfnWndProc(window, WM_PAINT, 0, 0);
    return TRUE;
}
#endif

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
#ifdef APP_D3D9
    if (!session.visible) return TRUE; // A hidden window has no update region.
#endif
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
#ifndef APP_D3D9
    session.brush = (HGDIOBJ)StockWhite;
#endif
    *paint = (PAINTSTRUCT){.hdc = (HDC)1, .rcPaint = {0, 0, WinWidth, WinHeight}};
#endif
    return paint->hdc;
}

#if !defined(APP_DESKTOP) && !defined(APP_D3D9)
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

#ifdef APP_D3D9
BOOL WINAPI IsWindow(HWND window)
{
    return window && window == session.window;
}

BOOL WINAPI RbtSubmitGpu(HWND window, const uint32_t *frame, UINT bytes)
{
    _Static_assert(WinGpuMaxBytes % 4096 == 0, "a page-rounded reservation stays within the limit");
    if (!IsWindow(window) || !session.visible || !frame || bytes < WinGpuMinBytes ||
        bytes > WinGpuMaxBytes || bytes % 4)
        return FALSE;
    // Only the view is mapped at open. Reserve whole pages, since the host maps
    // no less, so that small growth does not need another call.
    if (bytes > WinPixelBytes && bytes > session.reserved) {
        const UINT reserve = (bytes + 4095) & ~4095u;
        if (request(WinReserveGpu, window, session.grant, reserve, 0, 0, 0) != 1) return FALSE;
        session.reserved = reserve;
    }
    uint32_t *dst = (uint32_t *)WIN_PIXEL_BASE;
    for (UINT i = 0; i < bytes / 4; ++i) dst[i] = frame[i];
    return request(WinSubmitGpu, window, session.grant, bytes, 0, 0, 0) == 1;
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
#ifdef APP_D3D9
    // Only the swap chain submits frames. EndPaint just validates the update.
    return TRUE;
#else
    // A superseded frame (2) is consumed without display; WM_SIZE will
    // invalidate the new client. A failed present remains an error.
    return request(WinPresent, window, session.grant, 0, WinPixelBytes, WinStride, WinXrgb8888) > 0;
#endif
}

// Return a full BOOL for the public Win64 export aliased to this entry.
BOOL NTAPI NtUserDestroyWindow(HWND window)
{
#ifdef APP_D3D9
    if (!window || window != session.window || (session.visible && !closeHost())) return FALSE;
    session.dirty = session.painting = FALSE;
    session.character.message = 0;
#else
    if (!window || window != session.window || request(WinDestroy, window, 0, 0, 0, 0, 0) != 1)
        return FALSE;
#endif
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
#ifdef APP_D3D9
    if (message == WM_PAINT) {
        PAINTSTRUCT paint;
        if (NtUserBeginPaint(window, &paint)) NtUserEndPaint(window, &paint);
    }
#endif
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
