#define WINUSERAPI
#define WINGDIAPI
#define WINBASEAPI
#define WINCOMMCTRLAPI
#define _GDI32_
#include <windows.h>
#include <commctrl.h>
#include <stdint.h>
#include <string.h>
#include "../win_protocol.h"
#include "dib.h"

extern HWND AppWindow(void);
extern BOOL AppRootClassInUse(LPCWSTR name);
extern BOOL AppChildClassInUse(LPCWSTR name);
extern BOOL AppWindowUpdatePending(HWND hwnd);
extern BOOL AppChildScroll(HWND hwnd, int bar, int *min, int *max, int *pos, BOOL write);

/* Registered classes and their owned strings live in the caller's private GUI
 * instance. The root and child window constructors consult the same table. */
enum { ClassCount = 32, ClassNameUnits = 256, FirstClassAtom = 0xc000 };
static struct AppClass {
    WNDCLASSEXW info;
    WCHAR name[ClassNameUnits], menu[ClassNameUnits];
    ATOM atom;
} classes[ClassCount];
static unsigned next_class_atom = FirstClassAtom;

static unsigned ascii_upper(unsigned c)
{
    return c >= 'a' && c <= 'z' ? c - ('a' - 'A') : c;
}

static BOOL same_name(LPCWSTR a, LPCWSTR b)
{
    while (ascii_upper(*a) == ascii_upper(*b)) {
        if (!*a) return TRUE;
        ++a;
        ++b;
    }
    return FALSE;
}

static unsigned string_units(LPCWSTR name, unsigned capacity)
{
    unsigned units = 0;
    while (units < capacity && name[units]) ++units;
    return units;
}

static struct AppClass *class_lookup(LPCWSTR name)
{
    if (!name) return NULL;
    for (unsigned i = 0; i < ARRAYSIZE(classes); ++i) {
        struct AppClass *c = &classes[i];
        if (c->atom && (IS_INTRESOURCE(name) ? c->atom == (UINT_PTR)name : same_name(c->name, name)))
            return c;
    }
    return NULL;
}

ATOM AppRegisterClass(const WNDCLASSEXW *info)
{
    if (!info || info->cbSize != sizeof(*info) || !info->lpfnWndProc ||
        IS_INTRESOURCE(info->lpszClassName) || !*info->lpszClassName ||
        info->cbClsExtra < 0 || info->cbWndExtra < 0) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return 0;
    }
    BOOL string_menu = !IS_INTRESOURCE(info->lpszMenuName);
    unsigned name_len = string_units(info->lpszClassName, ClassNameUnits);
    unsigned menu_len = string_menu ? string_units(info->lpszMenuName, ClassNameUnits) : 0;
    if (name_len == ClassNameUnits || menu_len == ClassNameUnits) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return 0;
    }
    if (info->cbClsExtra || info->cbWndExtra > (int)sizeof(LONG_PTR)) {
        SetLastError(ERROR_NOT_SUPPORTED);
        return 0;
    }
    if (class_lookup(info->lpszClassName)) {
        SetLastError(ERROR_CLASS_ALREADY_EXISTS);
        return 0;
    }
    for (unsigned i = 0; i < ARRAYSIZE(classes) && next_class_atom <= UINT16_MAX; ++i) {
        struct AppClass *c = &classes[i];
        if (c->atom) continue;
        c->info = *info;
        memcpy(c->name, info->lpszClassName, (name_len + 1) * sizeof(WCHAR));
        c->info.lpszClassName = c->name;
        if (string_menu) {
            memcpy(c->menu, info->lpszMenuName, (menu_len + 1) * sizeof(WCHAR));
            c->info.lpszMenuName = c->menu;
        }
        if (!c->info.hInstance) c->info.hInstance = GetModuleHandleW(NULL);
        return c->atom = (ATOM)next_class_atom++;
    }
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return 0;
}

BOOL AppClassInfo(LPCWSTR name, WNDCLASSEXW *info)
{
    struct AppClass *c = class_lookup(name);
    if (!c) {
        SetLastError(ERROR_CANNOT_FIND_WND_CLASS);
        return FALSE;
    }
    *info = c->info;
    return TRUE;
}

ATOM WINAPI RegisterClassW(const WNDCLASSW *info)
{
    if (!info) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return 0;
    }
    const WNDCLASSEXW extended = {
        .cbSize = sizeof(extended), .style = info->style, .lpfnWndProc = info->lpfnWndProc,
        .cbClsExtra = info->cbClsExtra, .cbWndExtra = info->cbWndExtra, .hInstance = info->hInstance,
        .hIcon = info->hIcon, .hCursor = info->hCursor, .hbrBackground = info->hbrBackground,
        .lpszMenuName = info->lpszMenuName, .lpszClassName = info->lpszClassName,
    };
    return AppRegisterClass(&extended);
}

BOOL WINAPI UnregisterClassW(LPCWSTR name, HINSTANCE instance)
{
    struct AppClass *c = class_lookup(name);
    if (!instance) instance = GetModuleHandleW(NULL);
    if (!c || c->info.hInstance != instance) {
        SetLastError(ERROR_CLASS_DOES_NOT_EXIST);
        return FALSE;
    }
    if (AppRootClassInUse(c->name) || AppChildClassInUse(c->name)) {
        SetLastError(ERROR_CLASS_HAS_WINDOWS);
        return FALSE;
    }
    c->atom = 0;
    return TRUE;
}

BOOL WINAPI InitCommonControlsEx(const INITCOMMONCONTROLSEX *request)
{
    if (!request || request->dwSize != sizeof(*request) || (request->dwICC & ~0xffffu)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    InitCommonControls();
    if (!request->dwICC) return TRUE;
    /* Built-in classes (including the status bar) are already available, but
     * none of COMCTL32's optional class groups is available in its entirety. */
    SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

/* GDI uses a single fixed-pitch raster face. Enumeration and glyph mapping
 * describe that face, not the logical names an application may request. */
static const WCHAR raster_face[] = L"Lucida Console";

static int logical_dpi(HDC dc) { (void)dc; return 96; }
int WINAPI GetDeviceCaps(HDC dc, int index)
{
    RECT clip;
    if (!AppGdiBounds(dc, &clip)) { SetLastError(ERROR_INVALID_HANDLE); return 0; }
    switch (index) {
    case TECHNOLOGY: return DT_RASDISPLAY;
    case HORZRES: case DESKTOPHORZRES: return WinWidth;
    case VERTRES: case DESKTOPVERTRES: return WinHeight;
    case BITSPIXEL: return 32;
    case PLANES: return 1;
    case COLORRES: return 24;
    case NUMCOLORS: return -1;
    case LOGPIXELSX: case LOGPIXELSY: return logical_dpi(dc);
    case RASTERCAPS: return RC_BITBLT;
    case TEXTCAPS: return TC_RA_ABLE;
    case CLIPCAPS: return CP_RECTANGLE;
    default: return 0;
    }
}

int WINAPI EnumFontFamiliesExW(HDC dc, LPLOGFONTW filter, FONTENUMPROCW callback, LPARAM param, DWORD flags)
{
    TEXTMETRICW selected;
    if (!callback || flags || (filter && filter->lfPitchAndFamily)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return 0;
    }
    if (!GetTextMetricsW(dc, &selected)) {
        SetLastError(ERROR_INVALID_HANDLE);
        return 0;
    }
    if (filter &&
        ((filter->lfCharSet != DEFAULT_CHARSET && filter->lfCharSet != selected.tmCharSet) ||
         (filter->lfFaceName[0] &&
          (string_units(filter->lfFaceName, LF_FACESIZE) == LF_FACESIZE ||
           !same_name(filter->lfFaceName, raster_face))))) return 1;

    /* Enumerate the native size independently of the caller's selected font. */
    LOGFONTW font;
    if (!AppGdiObjectFont(GetStockObject(SYSTEM_FIXED_FONT), &font)) return 0;
    ENUMLOGFONTEXW info = {.elfLogFont = font};
    info.elfLogFont.lfCharSet = selected.tmCharSet;
    info.elfLogFont.lfPitchAndFamily = FIXED_PITCH | FF_MODERN;
    info.elfLogFont.lfOutPrecision = OUT_RASTER_PRECIS;
    memcpy(info.elfLogFont.lfFaceName, raster_face, sizeof(raster_face));
    memcpy(info.elfFullName, raster_face, sizeof(raster_face));
    memcpy(info.elfStyle, L"Regular", sizeof(L"Regular"));
    memcpy(info.elfScript, L"Western", sizeof(L"Western"));
    NEWTEXTMETRICEXW metric = {.ntmTm = {
        .tmHeight = font.lfHeight, .tmAscent = font.lfHeight * 3 / 4, .tmDescent = font.lfHeight / 4,
        .tmAveCharWidth = font.lfWidth, .tmMaxCharWidth = font.lfWidth, .tmWeight = font.lfWeight,
        .tmDigitizedAspectX = logical_dpi(dc), .tmDigitizedAspectY = logical_dpi(dc),
        .tmFirstChar = selected.tmFirstChar, .tmLastChar = selected.tmLastChar,
        .tmDefaultChar = selected.tmDefaultChar, .tmBreakChar = selected.tmBreakChar,
        .tmPitchAndFamily = FF_MODERN, .tmCharSet = selected.tmCharSet,
    }};
    return callback(&info.elfLogFont, (const TEXTMETRICW *)&metric, RASTER_FONTTYPE, param);
}

DWORD WINAPI GetGlyphIndicesW(HDC dc, LPCWSTR text, int count, LPWORD indices, DWORD flags)
{
    TEXTMETRICW metric;
    if (count < 0 || (count && (!text || !indices)) || (flags & ~GGI_MARK_NONEXISTING_GLYPHS)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return GDI_ERROR;
    }
    if (!GetTextMetricsW(dc, &metric)) {
        SetLastError(ERROR_INVALID_HANDLE);
        return GDI_ERROR;
    }
    const WORD missing = flags ? 0xffff : (WORD)AppGlyphIndex(metric.tmDefaultChar);
    for (int i = 0; i < count; ++i) {
        unsigned index = AppGlyphIndex(text[i]);
        indices[i] = index ? (WORD)index : missing;
    }
    return (DWORD)count;
}

int WINAPI GetObjectW(HGDIOBJ object, int bytes, LPVOID buffer)
{
    LOGFONTW font;
    if (!AppGdiObjectFont(object, &font)) return 0;
    if (!buffer) return sizeof(font);
    if (bytes <= 0) return 0;
    if (bytes > (int)sizeof(font)) bytes = sizeof(font);
    memcpy(buffer, &font, (unsigned)bytes);
    return bytes;
}

/* English labels from the Basic Latin block of ReactOS getuname's en-US strings. */
static const WCHAR *const basic_latin_names[128] = {
    L"Null", L"Start of Heading", L"Start of Text", L"End of Text",
    L"End of Transmission", L"Enquiry", L"Acknowledge", L"Bell",
    L"Backspace", L"Horizontal Tabulation", L"New Line (Nl)", L"Vertical Tabulation",
    L"Form Feed", L"Carriage Return", L"Shift Out", L"Shift In", L"Data Link Escape",
    L"Device Control One", L"Device Control Two", L"Device Control Three", L"Device Control Four",
    L"Negative Acknowledge", L"Synchronous Idle", L"End of Transmission Block", L"Cancel",
    L"End of Medium", L"Substitute", L"Escape", L"File Separator", L"Group Separator",
    L"Record Separator", L"Unit Separator", L"Space", L"Exclamation Mark", L"Quotation Mark",
    L"Number Sign", L"Dollar Sign", L"Percent Sign", L"Ampersand", L"Apostrophe",
    L"Left Parenthesis", L"Right Parenthesis", L"Asterisk", L"Plus Sign", L"Comma", L"Hyphen-Minus",
    L"Full Stop", L"Solidus", L"Digit Zero", L"Digit One", L"Digit Two", L"Digit Three", L"Digit Four",
    L"Digit Five", L"Digit Six", L"Digit Seven", L"Digit Eight", L"Digit Nine", L"Colon", L"Semicolon",
    L"Less-Than Sign", L"Equals Sign", L"Greater-Than Sign", L"Question Mark", L"Commercial At",
    [L'['] = L"Left Square Bracket", L"Reverse Solidus", L"Right Square Bracket", L"Circumflex Accent",
    L"Low Line", L"Grave Accent", [L'{'] = L"Left Curly Bracket", L"Vertical Line",
    L"Right Curly Bracket", L"Tilde", L"Delete",
};

int WINAPI GetUName(WORD ch, LPWSTR name)
{
    if (!name) { SetLastError(ERROR_INVALID_PARAMETER); return 0; }
    LPCWSTR label;
    WCHAR letter = 0;
    if (ch >= 'A' && ch <= 'Z') { label = L"Latin Capital Letter "; letter = ch; }
    else if (ch >= 'a' && ch <= 'z') { label = L"Latin Small Letter "; letter = (WCHAR)ascii_upper(ch); }
    else label = ch < ARRAYSIZE(basic_latin_names) ? basic_latin_names[ch] : L"Undefined";
    while (*label) *name++ = *label++;
    if (letter) *name++ = letter;
    *name = 0;
    return 0;
}

SHORT WINAPI GetKeyState(int key)
{
    BYTE state[256];
    if ((unsigned)key >= ARRAYSIZE(state) || !GetKeyboardState(state)) return 0;
    return (SHORT)(((unsigned)(state[key] & 0x80) << 8) | (state[key] & 1));
}

int WINAPI MapWindowPoints(HWND from, HWND to, LPPOINT points, UINT count)
{
    RECT source = {0}, dest = {0};
    if ((from && !GetWindowRect(from, &source)) || (to && !GetWindowRect(to, &dest))) return 0;
    if (count && !points) { SetLastError(ERROR_INVALID_PARAMETER); return 0; }
    LONG x = source.left - dest.left, y = source.top - dest.top;
    for (UINT i = 0; i < count; ++i) {
        points[i].x = (LONG)((DWORD)points[i].x + (DWORD)x);
        points[i].y = (LONG)((DWORD)points[i].y + (DWORD)y);
    }
    return MAKELONG(x, y);
}

BOOL WINAPI GetUpdateRect(HWND window, LPRECT rect, BOOL erase)
{
    RECT client;
    if (!GetClientRect(window, &client)) return FALSE;
    BOOL pending = AppWindowUpdatePending(window) && client.right > client.left && client.bottom > client.top;
    if (rect) *rect = pending ? client : (RECT){0};
    if (pending && erase) {
        HDC dc = GetDC(window);
        if (dc) {
            SendMessageW(window, WM_ERASEBKGND, (WPARAM)dc, 0);
            ReleaseDC(window, dc);
        }
    }
    return pending;
}

BOOL WINAPI DrawFocusRect(HDC dc, const RECT *rect)
{
    RECT clip, area;
    if (!rect || !AppGdiBounds(dc, &clip)) return FALSE;
    if (!IntersectRect(&area, rect, &clip)) return TRUE;
    for (LONG y = area.top; y < area.bottom; ++y) {
        if (y == rect->top || y == rect->bottom - 1) {
            LONG x = area.left + (LONG)(((DWORD)area.left ^ (DWORD)y ^ (DWORD)rect->left ^ (DWORD)rect->top) & 1);
            for (; x < area.right; x += 2) if (!AppGdiXorPixel(dc, x, y)) return FALSE;
        } else {
            unsigned phase = ((DWORD)y ^ (DWORD)rect->top) & 1;
            if (!phase && rect->left >= area.left && !AppGdiXorPixel(dc, rect->left, y)) return FALSE;
            LONG right = rect->right - 1;
            if (phase == (((DWORD)right ^ (DWORD)rect->left) & 1) && right != rect->left &&
                right < area.right && !AppGdiXorPixel(dc, right, y)) return FALSE;
        }
    }
    return TRUE;
}

/* This display projection scrolls pixels, not other windows. Report the
 * newly uncovered client rectangle(s), then let the window repaint them. */
int WINAPI ScrollWindowEx(HWND window, int dx, int dy, const RECT *scroll, const RECT *clip,
                          HRGN region, LPRECT update, UINT flags)
{
    if (region || (flags & ~(SW_INVALIDATE | SW_ERASE))) {
        SetLastError(ERROR_NOT_SUPPORTED);
        return ERROR;
    }
    RECT client, visible, source;
    if (!GetClientRect(window, &client)) return ERROR;
    if (update) *update = (RECT){0};
    if (!dx && !dy) return NULLREGION;
    HDC dc = GetDC(window);
    if (!dc) return ERROR;
    BOOL valid = AppGdiBounds(dc, &visible);
    if (valid && IntersectRect(&visible, &visible, &client) &&
        (!clip || IntersectRect(&visible, &visible, clip)) &&
        IntersectRect(&source, &visible, scroll ? scroll : &client)) {
        /* Keep arithmetic wide even if a displacement moves everything
         * completely outside the small client. */
        int64_t l = (int64_t)source.left + dx, r = (int64_t)source.right + dx;
        int64_t t = (int64_t)source.top + dy, b = (int64_t)source.bottom + dy;
        if (l < visible.left) l = visible.left;
        if (r > visible.right) r = visible.right;
        if (t < visible.top) t = visible.top;
        if (b > visible.bottom) b = visible.bottom;
        RECT covered = {0};
        if (l < r && t < b) {
            const RECT dest = {(LONG)l, (LONG)t, (LONG)r, (LONG)b};
            valid = BitBlt(dc, dest.left, dest.top, dest.right - dest.left, dest.bottom - dest.top,
                           dc, (int)(l - dx), (int)(t - dy), SRCCOPY);
            IntersectRect(&covered, &source, &dest);
        }
        ReleaseDC(window, dc);
        if (!valid) return ERROR;
        RECT exposed = source;
        int type = SIMPLEREGION;
        if (covered.left < covered.right) {
            BOOL horizontal = covered.left != source.left || covered.right != source.right;
            BOOL vertical = covered.top != source.top || covered.bottom != source.bottom;
            if (horizontal && vertical) type = COMPLEXREGION;
            else if (horizontal) {
                if (covered.left != source.left) exposed.right = covered.left;
                else exposed.left = covered.right;
            } else {
                if (covered.top != source.top) exposed.bottom = covered.top;
                else exposed.top = covered.bottom;
            }
        }
        if (update) *update = exposed;
        if (flags & (SW_INVALIDATE | SW_ERASE)) InvalidateRect(window, &exposed, !!(flags & SW_ERASE));
        return type;
    }
    ReleaseDC(window, dc);
    return valid ? NULLREGION : ERROR;
}

static BOOL scroll_state(HWND window, int bar, int *min, int *max, int *pos, BOOL write)
{
    if (!IsWindow(window)) { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return FALSE; }
    if (bar != SB_HORZ && bar != SB_VERT && bar != SB_CTL) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    if (AppChildScroll(window, bar, min, max, pos, write)) return TRUE;
    SetLastError(ERROR_NO_SCROLLBARS);
    return FALSE;
}

BOOL WINAPI SetScrollRange(HWND window, int bar, int min, int max, BOOL redraw)
{
    if (min > max || (int64_t)max - min > INT32_MAX) {
        SetLastError(ERROR_INVALID_SCROLLBAR_RANGE);
        return FALSE;
    }
    int pos;
    if (!scroll_state(window, bar, NULL, NULL, &pos, FALSE)) return FALSE;
    pos = pos < min ? min : pos > max ? max : pos;
    if (!scroll_state(window, bar, &min, &max, &pos, TRUE)) return FALSE;
    if (redraw) InvalidateRect(window, NULL, FALSE);
    return TRUE;
}

int WINAPI SetScrollPos(HWND window, int bar, int pos, BOOL redraw)
{
    int min, max, previous;
    if (!scroll_state(window, bar, &min, &max, &previous, FALSE)) return 0;
    pos = pos < min ? min : pos > max ? max : pos;
    if (!scroll_state(window, bar, NULL, NULL, &pos, TRUE)) return 0;
    if (redraw && previous != pos) InvalidateRect(window, NULL, FALSE);
    return previous;
}

static HMENU system_menu;

void AppSystemMenuDetach(HWND window)
{
    if (window == AppWindow() && system_menu) {
        DestroyMenu(system_menu);
        system_menu = NULL;
    }
}

HMENU WINAPI GetSystemMenu(HWND window, BOOL revert)
{
    if (!window || window != AppWindow()) { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return NULL; }
    if (revert) { AppSystemMenuDetach(window); return NULL; }
    if (!(GetWindowLongPtrW(window, GWL_STYLE) & WS_SYSMENU)) return NULL;
    if (!system_menu) {
        HMENU menu = CreatePopupMenu();
        if (!menu) return NULL;
        if (!AppendMenuW(menu, MF_STRING, SC_CLOSE, L"&Close")) {
            DestroyMenu(menu);
            return NULL;
        }
        system_menu = menu;
    }
    return system_menu;
}

BOOL AppSystemMenuInput(HWND window, UINT message, WPARAM key, LPARAM state)
{
    if (key != VK_SPACE || (message != WM_SYSKEYDOWN && message != WM_KEYDOWN) ||
        (!((UINT_PTR)state & (1u << 29)) && GetKeyState(VK_MENU) >= 0)) return FALSE;
    HMENU menu = GetSystemMenu(window, FALSE);
    RECT rect;
    if (!menu || !GetWindowRect(window, &rect)) return FALSE;
    UINT command = (UINT)TrackPopupMenu(menu, TPM_RETURNCMD, rect.left, rect.top, 0, window, NULL);
    if (command && window == AppWindow()) SendMessageW(window, WM_SYSCOMMAND, command, 0);
    return TRUE;
}

BOOL WINAPI DestroyIcon(HICON icon)
{
    /* No icon objects are issued by this graphics profile. */
    (void)icon;
    SetLastError(ERROR_INVALID_CURSOR_HANDLE);
    return FALSE;
}
