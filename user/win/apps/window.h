// Extended desktop profile of the single-thread USER32 projection. These
// callbacks and handles stay entirely inside this process's private mapping.
ATOM AppRegisterClass(const WNDCLASSEXW *);
BOOL AppClassInfo(LPCWSTR,WNDCLASSEXW *);
BOOL AppSystemMenuInput(HWND,UINT,WPARAM,LPARAM);
void AppSystemMenuDetach(HWND);
BOOL AppNotesInput(UINT,WPARAM,LPARAM);
void AppNotesPaint(HDC);
BOOL AppChildRect(HWND,RECT *,RECT *);
HDC AppGdiChildDC(HDC,const RECT *,const RECT *);
BOOL AppGdiReleaseChildDC(HDC);
HWND AppChildCreateEx(LPCWSTR,LPCWSTR,DWORD,DWORD,int,int,int,int,HWND,HMENU,HINSTANCE,void *);
BOOL AppChildShow(HWND,int,BOOL *);
BOOL AppChildDestroy(HWND);
BOOL AppIsChild(HWND);
BOOL AppChildMove(HWND,int,int,int,int,BOOL);
BOOL AppChildMessage(HWND,UINT,WPARAM,LPARAM,LRESULT *);
BOOL AppChildLong(HWND,int,LONG_PTR,LONG_PTR *,BOOL);
BOOL AppChildInput(UINT,WPARAM,LPARAM);
void AppChildPaint(HDC);
void AppChildClear(void);
void AppGdiResetDisplay(void);
BOOL AppDialogInput(HWND,UINT,WPARAM,LPARAM);
void AppDialogOverlay(HWND,HDC);
void AppDialogDetachMenu(HWND);
void AppClientBounds(RECT *r) { *r = (RECT){0,0,session.width,session.height}; }
DWORD WINAPI GetLastError(void) { return session.lastError; }
HWND AppWindow(void) { return session.window; }
BOOL AppRootClassInUse(LPCWSTR name) {
    if (!session.window) return FALSE;
    unsigned i = 0;
    while (session.name[i] == name[i]) if (!name[i++]) return TRUE;
    return FALSE;
}
BOOL AppWindowUpdatePending(HWND w) { return IsWindow(w) && (session.dirty || session.painting); }
BOOL WINAPI IsWindowVisible(HWND w) {
    if (!session.visible || !w) return FALSE;
    for (; w != session.window; w = GetParent(w))
        if (!AppIsChild(w) || !(GetWindowLongPtrW(w,GWL_STYLE) & WS_VISIBLE)) return FALSE;
    return TRUE;
}
int AppOriginX(void) { return (WinWidth - session.width) / 2; }
int AppOriginY(void) { return (WinHeight - session.height) / (session.menuId ? 1 : 2); }
void AppInvalidate(void) { session.dirty = TRUE; }
uint64_t AppMillis(void) {
    uint64_t ns = 0;
    if (rbt_win_clock_read_ns((const volatile RbtClockPage *)(uintptr_t)RBT_CLOCK_PAGE_VA, &ns, NULL)) {
        return ns / UINT64_C(1000000);
    }
    return request(WinTicks, session.window, 0, 0, 0, 0, 0);
}
uint64_t AppEpochMillis(void) {
    return *(const uint64_t *)UINT64_C(0x8000030040) + AppMillis();
}
DWORD WINAPI GetTickCount(void) { return (DWORD)AppMillis(); }
ULONGLONG WINAPI GetTickCount64(void) { return (ULONGLONG)AppMillis(); }

void AppFill(int x, int y, int w, int h, unsigned color) {
    if (w <= 0 || h <= 0 || x >= WinWidth || y >= WinHeight) return;
    int64_t right = (int64_t)x+w, bottom = (int64_t)y+h;
    if (right <= 0 || bottom <= 0) return;
    RECTL rect = {x < 0 ? 0 : x, y < 0 ? 0 : y,
                  right > WinWidth ? WinWidth : (LONG)right,
                  bottom > WinHeight ? WinHeight : (LONG)bottom};
    SURFOBJ surface = {.pvScan0 = (void *)WIN_PIXEL_BASE, .lDelta = WinStride};
    DIB_32BPP_ColorFill(&surface, &rect, color);
}

BOOL WINAPI DestroyWindow(HWND);
BOOL NTAPI NtUserDestroyWindow(HWND);
BOOL NTAPI NtUserEndPaint(HWND, const PAINTSTRUCT *);
HDC NTAPI NtUserBeginPaint(HWND, PAINTSTRUCT *);
BOOL WINAPI DestroyWindow(HWND w) { return AppChildDestroy(w) || NtUserDestroyWindow(w); }
HDC WINAPI BeginPaint(HWND w, PAINTSTRUCT *p) {
    if (!AppIsChild(w)) return NtUserBeginPaint(w,p);
    if (!p) return NULL;
    *p = (PAINTSTRUCT){0};
    if (!GetClientRect(w,&p->rcPaint)) return NULL;
    return p->hdc = GetDC(w);
}
BOOL WINAPI EndPaint(HWND w, const PAINTSTRUCT *p) {
    if (AppIsChild(w)) return p && ReleaseDC(w,p->hdc);
    return NtUserEndPaint(w,p);
}

void AppPresent(void) {
    if (session.visible && !session.painting && session.window &&
        request(WinPresent, session.window, session.grant, 0, WinPixelBytes, WinStride, WinXrgb8888) < 1)
        PostQuitMessage(1);
}

HDC WINAPI GetDC(HWND w) {
    if (w && w != session.window) {
        RECT bounds, clip;
        return AppChildRect(w,&bounds,&clip) ? AppGdiChildDC((HDC)1,&bounds,&clip) : NULL;
    }
    if (!session.painting) AppGdiResetDisplay();
    return (HDC)1;
}
int WINAPI ReleaseDC(HWND w, HDC dc) {
    if (w && w != session.window) {
        if (!AppIsChild(w) || !AppGdiReleaseChildDC(dc)) return 0;
    } else {
        if (dc != (HDC)1) return 0;
        if (!session.painting) AppGdiResetDisplay();
    }
    AppPresent();
    return 1;
}
HWND WINAPI SetCapture(HWND w) {
    if (!w || w != session.window) return NULL;
    HWND old = session.capture ? w : NULL;
    session.capture = TRUE;
    return old;
}
BOOL WINAPI ReleaseCapture(void) {
    BOOL was = session.capture;
    session.capture = FALSE;
    return was;
}
UINT_PTR WINAPI SetTimer(HWND w, UINT_PTR id, UINT period, TIMERPROC callback) {
    if (!w || w != session.window || !id || (session.timer && id != session.timer)) return 0;
    session.timer = id;
    session.period = period < USER_TIMER_MINIMUM ? USER_TIMER_MINIMUM : period;
    session.callback = callback;
    session.due = AppMillis() + session.period;
    return id;
}
BOOL WINAPI KillTimer(HWND w, UINT_PTR id) {
    if (!w || w != session.window || !id || id != session.timer) return FALSE;
    session.timer = 0;
    session.callback = NULL;
    return TRUE;
}
BOOL NTAPI NtUserValidateTimerCallback(LPARAM callback) {
    return session.timer && session.callback && (LPARAM)session.callback == callback;
}
HWND AppCreateDialog(DLGPROC callback) {
    static const WCHAR cls[] = L"Dialog";
    WNDCLASSEXW info = {.cbSize = sizeof info, .lpfnWndProc = (WNDPROC)callback, .lpszClassName = cls};
    if (!RegisterClassExW(&info)) return NULL;
    // This ANSI dialog adapter paints a compact, fixed-layout canvas.
    session.compact = TRUE;
    WinWidth = WinCompactWidth;
    WinHeight = WinCompactHeight;
    return CreateWindowExW(0, cls, NULL, WS_VISIBLE, 0, 0, WinWidth, WinHeight, NULL, NULL, NULL, NULL);
}
LRESULT WINAPI SendMessageW(HWND w, UINT msg, WPARAM wp, LPARAM lp) {
    LRESULT result;
    if (AppChildMessage(w,msg,wp,lp,&result)) return result;
    if (!w || w != session.window) { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return 0; }
    return session.wnd.lpfnWndProc(w, msg, wp, lp);
}
BOOL WINAPI ShowWindow(HWND w, int show) {
    BOOL was;
    if (AppChildShow(w,show,&was)) return was;
    if (!w || w != session.window) return FALSE;
    BOOL previous = session.visible;
    session.visible = show != SW_HIDE;
    if (session.visible) AppInvalidate();
    return previous;
}
BOOL WINAPI UpdateWindow(HWND w) {
    if (!w || w != session.window) return FALSE;
    if (session.visible && session.dirty && !session.painting) SendMessageW(w, WM_PAINT, 0, 0);
    return TRUE;
}
BOOL WINAPI RedrawWindow(HWND w, const RECT *r, HRGN region, UINT flags) {
    if (!w || w != session.window || region) return FALSE;
    // The compositor consumes complete snapshots. Coalesce damage into one
    // full-client paint even if only a subrectangle was invalidated.
    if ((flags & RDW_INVALIDATE) && (!r || (r->left < r->right && r->top < r->bottom))) AppInvalidate();
    return !(flags & RDW_UPDATENOW) || UpdateWindow(w);
}
BOOL WINAPI MoveWindow(HWND w, int x, int y, int width, int height, BOOL repaint) {
    if (w != session.window) return AppChildMove(w,x,y,width,height,repaint);
    if (!w || w != session.window || width <= 0 || width > WinWidth || height <= 0 || height > WinHeight) return FALSE;
    session.width = width;
    session.height = height;
    SendMessageW(w, WM_MOVE, 0, MAKELPARAM(x,y));
    SendMessageW(w, WM_SIZE, SIZE_RESTORED, MAKELPARAM(width,height));
    if (repaint) AppInvalidate();
    return !repaint || UpdateWindow(w);
}
#include "messages.h"
HICON WINAPI LoadIconW(HINSTANCE module, LPCWSTR name) {
    return (HICON)LoadImageW(module, name, IMAGE_ICON, 0, 0, LR_SHARED | LR_DEFAULTSIZE);
}
__declspec(noreturn) void WINAPI ExitProcess(UINT status) {
    __asm__ volatile("syscall" : : "a"(0x10062), "D"(status) : "rcx", "r11", "memory");
    __builtin_unreachable();
}
