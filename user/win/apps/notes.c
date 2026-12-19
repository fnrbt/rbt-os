#define WINUSERAPI
#define WINGDIAPI
#define WINBASEAPI
#define WINADVAPI
#define WINMMAPI
#define _GDI32_
#define _SHELL32_
#define _COMCTL32_
#define _COMDLG32_
#include <windows.h>
#include <commctrl.h>
#include <commdlg.h>
#include <cderr.h>
#include <shellapi.h>
#include <shlobj.h>
#include <stdint.h>
#include <string.h>

#include "dib.h"
#include "../win_protocol.h"

extern const unsigned char *AppResource(unsigned type, unsigned id, unsigned *size);
extern HINSTANCE AppModuleBase(void);
extern HWND AppWindow(void);
extern void AppInvalidate(void);
extern BOOL AppFileCanSave(void);
BOOL AppNotesInput(UINT msg, WPARAM wp, LPARAM lp);

static unsigned read_word(const BYTE *p) { return p[0] | (unsigned)p[1] << 8; }

// Resource accelerator records have four WORDs, regardless of PE architecture.
// The table handle belongs to a live slot, not to the read-only resource.
static struct {
    const BYTE *data;
    HACCEL handle;
} accelerators[8];
static UINT_PTR next_accelerator;

HACCEL WINAPI LoadAcceleratorsW(HINSTANCE module, LPCWSTR name)
{
    if ((module && module != AppModuleBase()) || !name || !IS_INTRESOURCE(name)) {
        SetLastError(ERROR_RESOURCE_NAME_NOT_FOUND);
        return NULL;
    }
    unsigned size;
    const BYTE *p = AppResource(9, LOWORD(name), &size);
    if (!p) {
        SetLastError(ERROR_RESOURCE_NAME_NOT_FOUND);
        return NULL;
    }
    if (size < 8 || size % 8) {
        SetLastError(ERROR_INVALID_DATA);
        return NULL;
    }
    for (unsigned i = 0; i < size; i += 8) {
        unsigned flags = read_word(p + i);
        if ((flags & ~(0x80 | FVIRTKEY | FNOINVERT | FSHIFT | FCONTROL | FALT)) ||
            !!(flags & 0x80) != (i + 8 == size)) {
            SetLastError(ERROR_INVALID_DATA);
            return NULL;
        }
    }
    for (unsigned i = 0; i < ARRAYSIZE(accelerators); ++i) {
        if (!accelerators[i].handle && next_accelerator < UINTPTR_MAX) {
            accelerators[i].data = p;
            return accelerators[i].handle = (HACCEL)++next_accelerator;
        }
    }
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return NULL;
}

BOOL WINAPI DestroyAcceleratorTable(HACCEL table)
{
    if (table) for (unsigned i = 0; i < ARRAYSIZE(accelerators); ++i) {
        if (accelerators[i].handle != table) continue;
        accelerators[i].handle = NULL;
        return TRUE;
    }
    SetLastError(ERROR_INVALID_ACCEL_HANDLE);
    return FALSE;
}

int WINAPI TranslateAcceleratorW(HWND window, HACCEL table, LPMSG msg)
{
    if (!table || !msg || !window || window != AppWindow() ||
        (msg->hwnd != window && GetParent(msg->hwnd) != window)) return 0;
    BOOL key = msg->message == WM_KEYDOWN || msg->message == WM_SYSKEYDOWN;
    if (!key && msg->message != WM_CHAR && msg->message != WM_SYSCHAR) return 0;
    const BYTE *p = NULL;
    for (unsigned i = 0; i < ARRAYSIZE(accelerators); ++i)
        if (accelerators[i].handle == table) p = accelerators[i].data;
    if (!p) return 0;
    BYTE keys[256];
    if (!GetKeyboardState(keys)) return 0;
    unsigned modifiers = ((keys[VK_SHIFT] | keys[VK_LSHIFT] | keys[VK_RSHIFT]) & 128 ? FSHIFT : 0) |
                         ((keys[VK_CONTROL] | keys[VK_LCONTROL] | keys[VK_RCONTROL]) & 128 ? FCONTROL : 0) |
                         ((keys[VK_MENU] | keys[VK_LMENU] | keys[VK_RMENU]) & 128 ? FALT : 0);
    WORD character = (WORD)msg->wParam;
    for (unsigned flags = 0; !(flags & 0x80); p += 8) {
        flags = read_word(p);
        if (read_word(p + 2) != (flags & FVIRTKEY ? msg->wParam : character)) continue;
        if (flags & FVIRTKEY) {
            if (!key || (flags & (FSHIFT | FCONTROL | FALT)) != modifiers) continue;
        } else if (key || (flags & FALT) != (modifiers & FALT)) continue;
        SendMessageW(window, WM_COMMAND, MAKEWPARAM(read_word(p + 4), 1), 0);
        return 1;
    }
    return 0;
}

HWND WINAPI CreateStatusWindowW(LONG style, LPCWSTR text, HWND owner, UINT id)
{
    return CreateWindowExW(0, STATUSCLASSNAMEW, text, (DWORD)style | WS_CHILD,
                           0, 0, 0, 0, owner, (HMENU)(UINT_PTR)id, NULL, NULL);
}

BOOL WINAPI InflateRect(LPRECT rect, int dx, int dy)
{
    if (!rect) return FALSE;
    rect->left = (LONG)((ULONG)rect->left - (ULONG)dx);
    rect->top = (LONG)((ULONG)rect->top - (ULONG)dy);
    rect->right = (LONG)((ULONG)rect->right + (ULONG)dx);
    rect->bottom = (LONG)((ULONG)rect->bottom + (ULONG)dy);
    return TRUE;
}

BOOL WINAPI SetProcessDefaultLayout(DWORD layout)
{
    if (!layout) return TRUE; // All windows in this profile use left-to-right layout.
    SetLastError(layout == LAYOUT_RTL ? ERROR_NOT_SUPPORTED : ERROR_INVALID_PARAMETER);
    return FALSE;
}

static RECT restore_rect;
static HWND restore_window;

BOOL WINAPI GetWindowPlacement(HWND window, WINDOWPLACEMENT *placement)
{
    if (!placement || placement->length != sizeof(*placement)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    RECT bounds;
    if (!GetWindowRect(window, &bounds)) return FALSE;
    DWORD style = (DWORD)GetWindowLongPtrW(window, GWL_STYLE);
    DWORD show = style & WS_MINIMIZE ? SW_SHOWMINIMIZED :
                 style & WS_MAXIMIZE ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL;
    *placement = (WINDOWPLACEMENT){.length = sizeof(*placement),
        .flags = show == SW_SHOWMAXIMIZED ? WPF_RESTORETOMAXIMIZED : 0, .showCmd = show,
        .ptMinPosition = {-1,-1}, .ptMaxPosition = {-1,-1},
        .rcNormalPosition = show != SW_SHOWNORMAL && restore_window == window ? restore_rect : bounds};
    return TRUE;
}

BOOL WINAPI SetWindowPlacement(HWND window, const WINDOWPLACEMENT *placement)
{
    if (!placement || placement->length != sizeof(*placement) || placement->showCmd > SW_MAX) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    if (!window || window != AppWindow()) {
        SetLastError(ERROR_INVALID_WINDOW_HANDLE);
        return FALSE;
    }
    RECT rc = placement->rcNormalPosition;
    int64_t width = (int64_t)rc.right - rc.left, height = (int64_t)rc.bottom - rc.top;
    if (width <= 0 || height <= 0) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    DWORD show = placement->showCmd;
    if (show == SW_HIDE || show == SW_MINIMIZE || show == SW_SHOWMINNOACTIVE ||
        show == SW_SHOWMINIMIZED || show == SW_FORCEMINIMIZE) {
        // The surface grant exposes no hide or minimize operation.
        SetLastError(ERROR_NOT_SUPPORTED);
        return FALSE;
    }
    BOOL maximize = show == SW_SHOWMAXIMIZED;
    // The menu is outside the client viewport in the desktop projection.
    int max_height = WinHeight - (GetMenu(window) ? 16 : 0);
    if (!MoveWindow(window, maximize ? 0 : rc.left, maximize ? 0 : rc.top,
                    maximize || width > WinWidth ? WinWidth : (int)width,
                    maximize || height > max_height ? max_height : (int)height, FALSE)) return FALSE;
    ShowWindow(window, show == SW_SHOWDEFAULT ? SW_SHOWNORMAL : (int)show);
    DWORD style = (DWORD)GetWindowLongPtrW(window, GWL_STYLE) & ~(WS_MINIMIZE | WS_MAXIMIZE);
    SetWindowLongPtrW(window, GWL_STYLE, style | (maximize ? WS_MAXIMIZE : 0));
    restore_window = maximize ? window : NULL;
    restore_rect = rc;
    return TRUE;
}

HCURSOR WINAPI SetCursor(HCURSOR cursor)
{
    // The compositor owns the pointer and exposes only its default arrow.
    if (cursor == (HCURSOR)IDC_ARROW) return cursor;
    SetLastError(ERROR_NOT_SUPPORTED);
    return NULL;
}

BOOL WINAPI WinHelpW(HWND owner, LPCWSTR file, UINT command, ULONG_PTR data)
{
    (void)owner; (void)file; (void)command; (void)data;
    SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return FALSE;
}

// Registration is in the only message namespace this process can address.
// Equal UTF-16 names return the same registered atom; no app pointer escapes.
static WCHAR message_names[16][256];
static unsigned message_count;

UINT WINAPI RegisterWindowMessageW(LPCWSTR name)
{
    if (!name || !*name) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return 0;
    }
    unsigned n = 0;
    while (n < ARRAYSIZE(message_names[0]) && name[n]) ++n;
    if (n == ARRAYSIZE(message_names[0])) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return 0;
    }
    for (unsigned i = 0; i < message_count; ++i)
        if (!memcmp(name, message_names[i], (n + 1) * sizeof(WCHAR))) return 0xc000 + i;
    if (message_count == ARRAYSIZE(message_names)) {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return 0;
    }
    memcpy(message_names[message_count], name, (n + 1) * sizeof(WCHAR));
    return 0xc000 + message_count++;
}

static LPCWSTR file_title(LPCWSTR path)
{
    if (!path || !*path) return NULL;
    LPCWSTR title = path;
    for (LPCWSTR p = path; *p; ++p) {
        WCHAR ch = *p;
        if (ch == L'*' || ch == L'?' || ch == L'[' || ch == L']') return NULL;
        if (ch == L'\\' || ch == L'/' || ch == L':') title = p + 1;
    }
    return *title ? title : NULL;
}

short WINAPI GetFileTitleW(LPCWSTR path, LPWSTR title, WORD capacity)
{
    LPCWSTR name = file_title(path);
    if (!name || !title) return -1;
    int needed = lstrlenW(name) + 1;
    if (needed > capacity) return needed <= INT16_MAX ? (short)needed : -1;
    memmove(title, name, (size_t)needed * sizeof(WCHAR));
    return 0;
}

static DWORD common_error;
DWORD WINAPI CommDlgExtendedError(void) { return common_error; }

BOOL WINAPI PrintDlgW(LPPRINTDLGW print)
{
    common_error = print && print->lStructSize == sizeof(*print) ? PDERR_NODEVICES : CDERR_STRUCTSIZE;
    return FALSE;
}

BOOL WINAPI PageSetupDlgW(LPPAGESETUPDLGW setup)
{
    common_error = setup && setup->lStructSize == sizeof(*setup) ? PDERR_NODEVICES : CDERR_STRUCTSIZE;
    return FALSE;
}

// There are no printer DCs. The one supported screen mapping is MM_TEXT.
int WINAPI SetMapMode(HDC dc, int mode)
{
    RECT rect;
    if (!AppGdiBounds(dc, &rect)) SetLastError(ERROR_INVALID_HANDLE);
    else if (mode != MM_TEXT) SetLastError(ERROR_NOT_SUPPORTED);
    else return MM_TEXT;
    return 0;
}

static int print_denied(void)
{
    SetLastError(ERROR_INVALID_HANDLE);
    return SP_ERROR;
}
int WINAPI AbortDoc(HDC dc) { (void)dc; return print_denied(); }
int WINAPI EndDoc(HDC dc) { (void)dc; return print_denied(); }
int WINAPI EndPage(HDC dc) { (void)dc; return print_denied(); }
int WINAPI StartPage(HDC dc) { (void)dc; return print_denied(); }
int WINAPI StartDocW(HDC dc, const DOCINFOW *info) { (void)dc; (void)info; return print_denied(); }

void WINAPI DragAcceptFiles(HWND owner, BOOL accept)
{
    (void)owner;
    if (accept) SetLastError(ERROR_ACCESS_DENIED);
}
void WINAPI DragFinish(HDROP drop) { (void)drop; SetLastError(ERROR_INVALID_HANDLE); }
UINT WINAPI DragQueryFileW(HDROP drop, UINT index, LPWSTR file, UINT size)
{
    (void)drop; (void)index; (void)file; (void)size;
    SetLastError(ERROR_INVALID_HANDLE);
    return 0;
}
void WINAPI SHAddToRecentDocs(UINT flags, LPCVOID item)
{
    (void)flags; (void)item;
    SetLastError(ERROR_ACCESS_DENIED);
}
HINSTANCE WINAPI ShellExecuteW(HWND owner, LPCWSTR operation, LPCWSTR target,
                               LPCWSTR arguments, LPCWSTR directory, INT show)
{
    (void)owner; (void)operation; (void)target; (void)arguments; (void)directory; (void)show;
    SetLastError(ERROR_ACCESS_DENIED);
    return (HINSTANCE)(UINT_PTR)SE_ERR_ACCESSDENIED;
}

// Owned common dialogs use the same granted display and input queue as the
// owner. A modal call takes input until a real choice; a modeless search keeps
// its own focus and sends the registered FINDREPLACE notification.
enum FieldKind { Label, Button, Input, Choice };
enum { MaxFields = 12, EditSize = MAX_PATH, FaceCount = 16 };
struct Field {
    enum FieldKind kind;
    RECT rect;
    LPCWSTR label;
    int id;
    LPWSTR text;
    unsigned capacity, length, caret, first;
    const LPCWSTR *options;
    unsigned count, option;
    BOOL selectAll, disabled;
};
struct Panel {
    HWND savedFocus;
    LPCWSTR title, message;
    int width, height, cancel, defaultId, result;
    unsigned icon, count, focus, pressed;
    struct Field fields[MaxFields];
    BOOL done;
};

static struct Panel *modal;
static struct {
    struct Panel panel;
    LPFINDREPLACEW info;
    HWND handle;
    WNDPROC original;
    WCHAR query[EditSize], replacement[EditSize];
} search;

static struct Field *add_field(struct Panel *p, enum FieldKind kind, int x, int y,
                               int w, int h, LPCWSTR label, int id)
{
    struct Field *f = &p->fields[p->count++];
    *f = (struct Field){.kind = kind, .rect = {x,y,x+w,y+h}, .label = label, .id = id};
    return f;
}

static void add_input(struct Panel *p, int x, int y, int w, LPWSTR text, unsigned capacity)
{
    struct Field *f = add_field(p, Input, x, y, w, 19, NULL, 0);
    f->text = text;
    f->capacity = capacity;
    f->length = f->caret = lstrlenW(text);
    f->selectAll = TRUE;
}

static void add_choice(struct Panel *p, int x, int y, int w, const LPCWSTR *labels,
                       unsigned count, unsigned selection, BOOL disabled)
{
    struct Field *f = add_field(p, Choice, x, y, w, 19, NULL, 0);
    f->options = labels;
    f->count = count;
    f->option = selection;
    f->disabled = disabled;
}

static RECT panel_rect(const struct Panel *p)
{
    RECT rc = {0};
    GetClientRect(AppWindow(), &rc);
    int x = (rc.right - p->width) / 2, y = (rc.bottom - p->height) / 2;
    if (modal != p && search.handle) y += (rc.bottom - p->height) / 4;
    return (RECT){x, y, x + p->width, y + p->height};
}

static void paint_box(HDC dc, RECT r, COLORREF color)
{
    AppGdiFill(dc, r.left, r.top, r.right - r.left, r.bottom - r.top, color);
}

static void paint_text(HDC dc, LPCWSTR text, RECT r, UINT flags, COLORREF color)
{
    COLORREF previous = SetTextColor(dc, color);
    DrawTextW(dc, text, -1, &r, DT_NOPREFIX | flags);
    SetTextColor(dc, previous);
}

static unsigned input_end(struct Field *f, HDC dc, RECT bounds)
{
    SIZE cell = {.cx = 8};
    GetTextExtentPoint32W(dc, L"M", 1, &cell);
    unsigned cells = max(1, (bounds.right - bounds.left - 8) / max(1, cell.cx));
    if (f->length < cells) f->first = 0;
    else if (f->caret < f->first) f->first = f->caret;
    if (f->caret >= f->first + cells) f->first = f->caret - cells + 1;
    return min(f->length, f->first + cells);
}

static void paint_panel(struct Panel *p, HDC dc, BOOL focused)
{
    RECT r = panel_rect(p);
    paint_box(dc, r, RGB(64,64,64));
    InflateRect(&r, -1, -1);
    paint_box(dc, r, RGB(240,240,240));
    RECT title = {r.left, r.top, r.right, r.top + 18};
    paint_box(dc, title, RGB(24,68,117));
    title.left += 5;
    title.right -= 5;
    paint_text(dc, p->title, title, DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS, RGB(255,255,255));
    if (p->message) {
        RECT body = {r.left + 10,r.top + 24,r.right - 10,r.bottom - 30};
        if (p->icon) {
            RECT badge = {body.left, body.top, body.left + 17, body.top + 17};
            BOOL stop = p->icon == MB_ICONERROR, warn = p->icon == MB_ICONWARNING;
            paint_box(dc, badge, stop ? RGB(156,31,31) : warn ? RGB(213,150,21) : RGB(24,68,117));
            LPCWSTR mark = stop ? L"\u00d7" : warn ? L"!" : p->icon == MB_ICONQUESTION ? L"?" : L"i";
            paint_text(dc, mark, badge, DT_CENTER | DT_VCENTER | DT_SINGLELINE, RGB(255,255,255));
            body.left += 23;
        }
        paint_text(dc, p->message, body, DT_WORDBREAK, 0);
    }
    for (unsigned i = 0; i < p->count; ++i) {
        struct Field *f = &p->fields[i];
        RECT area = f->rect;
        area.left += r.left - 1;
        area.right += r.left - 1;
        area.top += r.top - 1;
        area.bottom += r.top - 1;
        BOOL active = focused && i == p->focus && !f->disabled;
        if (f->kind == Label) {
            paint_text(dc, f->label, area, DT_SINGLELINE | DT_VCENTER, 0);
            continue;
        }
        paint_box(dc, area, active ? RGB(24,68,117) : RGB(96,96,96));
        InflateRect(&area, -1, -1);
        paint_box(dc, area, f->kind == Input ? RGB(255,255,255) :
                  active ? RGB(196,214,235) : RGB(231,231,231));
        if (f->kind == Input) {
            unsigned end = input_end(f, dc, area);
            area.left += 3;
            area.right -= 3;
            RECT text = area;
            COLORREF ink = 0;
            if (active && f->selectAll && f->length) {
                paint_box(dc, area, RGB(24,68,117));
                ink = RGB(255,255,255);
            }
            COLORREF old = SetTextColor(dc, ink);
            DrawTextW(dc, f->text + f->first, end - f->first, &text,
                      DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX);
            SetTextColor(dc, old);
            if (active && !f->selectAll) {
                SIZE before;
                if (GetTextExtentPoint32W(dc, f->text + f->first, f->caret - f->first, &before)) {
                    int x = min(area.left + before.cx, area.right - 1);
                    paint_box(dc, (RECT){x,area.top+2,x+1,area.bottom-2}, 0);
                }
            }
        } else {
            COLORREF ink = f->disabled ? RGB(110,110,110) : 0;
            if (f->kind == Choice && !f->disabled) {
                RECT next = {area.right - 11, area.top, area.right, area.bottom};
                paint_text(dc, L">", next, DT_CENTER | DT_SINGLELINE | DT_VCENTER, ink);
                area.right -= 11;
            }
            paint_text(dc, f->kind == Choice ? f->options[f->option] : f->label, area,
                       DT_CENTER | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS, ink);
        }
    }
}

void AppNotesPaint(HDC root)
{
    struct Panel *top = modal;
    if (!top && !search.handle) return;
    HDC dc = AppGdiOverlayDC(root);
    if (!dc) return;
    HGDIOBJ old_font = SelectObject(dc, GetStockObject(DEFAULT_GUI_FONT));
    int old_mode = SetBkMode(dc, TRANSPARENT);
    if (search.handle) paint_panel(&search.panel, dc, !top && GetFocus() == search.handle);
    if (top) paint_panel(top, dc, TRUE);
    SetBkMode(dc, old_mode);
    if (old_font) SelectObject(dc, old_font);
}

static void select_id(struct Panel *p, int id)
{
    for (unsigned i = 0; i < p->count; ++i)
        if (p->fields[i].kind == Button && p->fields[i].id == id) p->focus = i;
}

static int run_panel(struct Panel *p)
{
    struct Panel *previous = modal;
    p->savedFocus = GetFocus();
    modal = p;
    ReleaseCapture();
    AppInvalidate();
    while (!p->done && AppWindow()) {
        MSG msg;
        int got = GetMessageW(&msg, NULL, 0, 0);
        if (got <= 0) {
            if (!got) PostQuitMessage((int)msg.wParam);
            break;
        }
        if (!p->done && !AppNotesInput(msg.message, msg.wParam, msg.lParam)) DispatchMessageW(&msg);
    }
    modal = previous;
    if (p->savedFocus && IsWindow(p->savedFocus)) SetFocus(p->savedFocus);
    AppInvalidate();
    return p->result;
}

static BOOL valid_owner(HWND owner)
{
    return AppWindow() && (!owner || IsWindow(owner));
}

int WINAPI MessageBoxW(HWND owner, LPCWSTR text, LPCWSTR caption, UINT type)
{
    static const LPCWSTR buttons[] = {
        [IDOK] = L"OK", [IDCANCEL] = L"Cancel", [IDABORT] = L"Abort", [IDRETRY] = L"Retry",
        [IDIGNORE] = L"Ignore", [IDYES] = L"Yes", [IDNO] = L"No", [IDTRYAGAIN] = L"Try Again",
        [IDCONTINUE] = L"Continue",
    };
    static const BYTE sets[][3] = {
        {IDOK}, {IDOK,IDCANCEL}, {IDABORT,IDRETRY,IDIGNORE}, {IDYES,IDNO,IDCANCEL},
        {IDYES,IDNO}, {IDRETRY,IDCANCEL}, {IDCANCEL,IDTRYAGAIN,IDCONTINUE},
    };
    unsigned group = type & MB_TYPEMASK;
    if (!valid_owner(owner) || group >= ARRAYSIZE(sets) ||
        (type & ~(MB_TYPEMASK | MB_ICONMASK | MB_DEFMASK | MB_SETFOREGROUND))) {
        SetLastError(!valid_owner(owner) ? ERROR_INVALID_WINDOW_HANDLE : ERROR_INVALID_PARAMETER);
        return 0;
    }
    struct Panel p = {.title = caption ? caption : L"Error", .message = text,
                      .width = 280, .height = 120, .icon = type & MB_ICONMASK, .pressed = MaxFields};
    unsigned count = sets[group][2] ? 3 : sets[group][1] ? 2 : 1;
    for (unsigned i = 0; i < count; ++i) {
        int id = sets[group][i];
        add_field(&p, Button, (p.width - (int)(count * 60 + (count - 1) * 8)) / 2 + (int)i * 68,
                  90, 60, 20, buttons[id], id);
        if (id == IDCANCEL || count == 1) p.cancel = id;
    }
    p.focus = min((type & MB_DEFMASK) >> 8, count - 1);
    p.defaultId = sets[group][p.focus];
    return run_panel(&p);
}

static unsigned previous_character(const struct Field *f, unsigned i)
{
    if (i && f->text[--i] >= 0xdc00 && f->text[i] <= 0xdfff && i &&
        f->text[i - 1] >= 0xd800 && f->text[i - 1] <= 0xdbff) --i;
    return i;
}

static unsigned next_character(const struct Field *f, unsigned i)
{
    if (i < f->length && f->text[i++] >= 0xd800 && f->text[i - 1] <= 0xdbff &&
        i < f->length && f->text[i] >= 0xdc00 && f->text[i] <= 0xdfff) ++i;
    return i;
}

static void edit_text(struct Field *f, unsigned begin, unsigned end, LPCWSTR text, unsigned added)
{
    if (f->length - (end - begin) + added >= f->capacity) return;
    memmove(f->text + begin + added, f->text + end, (f->length - end + 1) * sizeof(WCHAR));
    if (added) memcpy(f->text + begin, text, added * sizeof(WCHAR));
    f->length += added - (end - begin);
    f->caret = begin + added;
    f->selectAll = FALSE;
}

static void choose(struct Panel *p, int id);

BOOL AppNotesInput(UINT msg, WPARAM wp, LPARAM lp)
{
    struct Panel *p = modal ? modal : search.handle ? &search.panel : NULL;
    if (!p) return FALSE;
    BOOL modeless = p == &search.panel;
    if (msg == WM_CLOSE && !modeless) {
        if (p->cancel) choose(p, p->cancel);
        return TRUE;
    }
    if (msg >= WM_MOUSEFIRST && msg <= WM_MOUSELAST) {
        POINT point = {(SHORT)LOWORD(lp),(SHORT)HIWORD(lp)};
        RECT r = panel_rect(p);
        BOOL inside = PtInRect(&r, point);
        if (!inside && modeless && p->pressed == MaxFields) {
            if (msg == WM_LBUTTONDOWN && GetFocus() == search.handle && IsWindow(p->savedFocus))
                SetFocus(p->savedFocus);
            return FALSE;
        }
        if (msg != WM_LBUTTONDOWN && msg != WM_LBUTTONUP) return TRUE;
        if (modeless && GetFocus() != search.handle && inside) {
            p->savedFocus = GetFocus();
            SetFocus(search.handle);
        }
        point.x -= r.left;
        point.y -= r.top;
        unsigned index = MaxFields;
        for (unsigned i = 0; i < p->count; ++i)
            if (p->fields[i].kind != Label && !p->fields[i].disabled && PtInRect(&p->fields[i].rect, point))
                index = i;
        if (msg == WM_LBUTTONDOWN) {
            p->pressed = index;
            if (index < p->count) p->focus = index;
            AppInvalidate();
        } else {
            unsigned pressed = p->pressed;
            p->pressed = MaxFields;
            if (index < p->count && index == pressed) {
                struct Field *f = &p->fields[index];
                if (f->kind == Button) choose(p, f->id);
                else if (f->kind == Choice) f->option = (f->option + 1) % f->count;
                else { f->caret = f->length; f->selectAll = FALSE; }
            }
            AppInvalidate();
        }
        return TRUE;
    }
    if (modeless && GetFocus() != search.handle) return FALSE;
    if (msg == WM_KEYUP || msg == WM_SYSKEYUP) return TRUE;
    if (msg != WM_KEYDOWN && msg != WM_SYSKEYDOWN && msg != WM_CHAR && msg != WM_SYSCHAR) return FALSE;
    struct Field *f = &p->fields[p->focus];
    if (msg == WM_CHAR || msg == WM_SYSCHAR) {
        if (f->kind == Input && wp >= 32 && wp != 127 && wp <= 0xffff) {
            WCHAR ch = (WCHAR)wp;
            edit_text(f, f->selectAll ? 0 : f->caret, f->selectAll ? f->length : f->caret, &ch, 1);
            AppInvalidate();
        }
        return TRUE;
    }
    switch (wp) {
    case VK_ESCAPE:
        if (p->cancel) choose(p, p->cancel);
        return TRUE;
    case VK_RETURN:
        choose(p, f->kind == Button ? f->id : p->defaultId);
        return TRUE;
    case VK_TAB: {
        int step = GetAsyncKeyState(VK_SHIFT) < 0 ? -1 : 1;
        do p->focus = (p->focus + p->count + step) % p->count;
        while (p->fields[p->focus].kind == Label || p->fields[p->focus].disabled);
        break;
    }
    default:
        if (f->kind == Button) {
            if (wp == VK_SPACE) choose(p, f->id);
            else if (wp == VK_LEFT || wp == VK_RIGHT) {
                unsigned i = p->focus;
                do i = (i + p->count + (wp == VK_LEFT ? -1 : 1)) % p->count;
                while (p->fields[i].kind != Button || p->fields[i].disabled);
                p->focus = i;
            }
            return AppInvalidate(), TRUE;
        }
        if (f->kind == Choice) {
            if (wp == VK_LEFT || wp == VK_UP || wp == VK_RIGHT || wp == VK_DOWN || wp == VK_SPACE)
                f->option = (f->option + f->count + (wp == VK_LEFT || wp == VK_UP ? -1 : 1)) % f->count;
            break;
        }
        BOOL control = GetAsyncKeyState(VK_CONTROL) < 0;
        if (control && wp == 'A') f->selectAll = TRUE;
        else if (wp == VK_BACK || wp == VK_DELETE) {
            unsigned lo = f->selectAll ? 0 : wp == VK_BACK ? previous_character(f, f->caret) : f->caret;
            unsigned hi = f->selectAll ? f->length : wp == VK_DELETE ? next_character(f, f->caret) : f->caret;
            edit_text(f, lo, hi, NULL, 0);
        } else if (wp == VK_LEFT || wp == VK_RIGHT || wp == VK_HOME || wp == VK_END) {
            if (wp == VK_HOME || (f->selectAll && wp == VK_LEFT)) f->caret = 0;
            else if (wp == VK_END || (f->selectAll && wp == VK_RIGHT)) f->caret = f->length;
            else if (wp == VK_LEFT) f->caret = previous_character(f, f->caret);
            else f->caret = next_character(f, f->caret);
            f->selectAll = FALSE;
        } else if (!control && msg == WM_KEYDOWN) {
            MSG key = {.hwnd = AppWindow(), .message = msg, .wParam = wp, .lParam = lp};
            TranslateMessage(&key);
        }
        break;
    }
    AppInvalidate();
    return TRUE;
}

static void copy_text(LPWSTR out, unsigned capacity, LPCWSTR text)
{
    if (!capacity) return;
    unsigned n = 0;
    while (n + 1 < capacity && text[n]) ++n;
    memmove(out, text, n * sizeof(WCHAR));
    out[n] = 0;
}

INT WINAPI ShellAboutW(HWND owner, LPCWSTR app, LPCWSTR extra, HICON icon)
{
    (void)icon;
    WCHAR title[80] = L"About ";
    copy_text(title + 6, ARRAYSIZE(title) - 6, app ? app : L"");
    return MessageBoxW(owner, extra ? extra : app, title, MB_OK | MB_ICONINFORMATION) == IDOK;
}

static BOOL text_equal(LPCWSTR a, LPCWSTR b)
{
    while (*a && *a == *b) { ++a; ++b; }
    return *a == *b;
}

static void search_action(int id)
{
    enum { Direction = 1, MatchCase = 2, WholeWord = 3 };
    static const DWORD actions[] = {0, FR_FINDNEXT, FR_DIALOGTERM, FR_REPLACE, FR_REPLACEALL};
    LPFINDREPLACEW info = search.info;
    struct Panel *p = &search.panel;
    if (!info || id <= 0 || id >= (int)ARRAYSIZE(actions) || (id != IDCANCEL && !*search.query)) return;
    copy_text(info->lpstrFindWhat, info->wFindWhatLen, search.query);
    if (info->lpstrReplaceWith) copy_text(info->lpstrReplaceWith, info->wReplaceWithLen, search.replacement);
    info->Flags &= ~(FR_DOWN | FR_MATCHCASE | FR_WHOLEWORD | FR_FINDNEXT | FR_REPLACE | FR_REPLACEALL | FR_DIALOGTERM);
    for (unsigned i = 0; i < p->count; ++i) {
        struct Field *f = &p->fields[i];
        if (f->kind != Choice || !f->option) continue;
        info->Flags |= f->id == Direction ? FR_DOWN : f->id == MatchCase ? FR_MATCHCASE : FR_WHOLEWORD;
    }
    info->Flags |= actions[id];
    HWND handle = search.handle;
    SendMessageW(info->hwndOwner, RegisterWindowMessageW(FINDMSGSTRINGW), 0, (LPARAM)info);
    if (id == IDCANCEL && search.handle == handle) DestroyWindow(handle);
}

static void choose(struct Panel *p, int id)
{
    if (p == &search.panel) search_action(id);
    else {
        p->result = id;
        p->done = TRUE;
        AppInvalidate(); // Wake a GetMessage loop that intercepted this key.
    }
}

static LRESULT CALLBACK search_proc(HWND window, UINT msg, WPARAM wp, LPARAM lp)
{
    WNDPROC proc = search.original;
    if (msg == WM_CLOSE) { search_action(IDCANCEL); return 0; }
    if (msg == WM_SETFOCUS || msg == WM_KILLFOCUS) AppInvalidate();
    if (msg == WM_DESTROY) {
        search.handle = NULL;
        search.info = NULL;
        if (!GetFocus() && IsWindow(search.panel.savedFocus)) SetFocus(search.panel.savedFocus);
        AppInvalidate();
    }
    return CallWindowProcW(proc, window, msg, wp, lp);
}

static HWND show_search(LPFINDREPLACEW info, BOOL replace)
{
    enum { Direction = 1, MatchCase = 2, WholeWord = 3 };
    static const LPCWSTR direction[] = {L"Direction: Up", L"Direction: Down"};
    static const LPCWSTR matches[] = {L"Match case: No", L"Match case: Yes"};
    static const LPCWSTR whole[] = {L"Whole word: No", L"Whole word: Yes"};
    common_error = 0;
    if (!info || info->lStructSize != sizeof(*info)) { common_error = CDERR_STRUCTSIZE; return NULL; }
    if (!info->hwndOwner || !valid_owner(info->hwndOwner)) { common_error = CDERR_DIALOGFAILURE; return NULL; }
    if (!info->lpstrFindWhat || !info->wFindWhatLen ||
        (replace && (!info->lpstrReplaceWith || !info->wReplaceWithLen))) {
        common_error = FRERR_BUFFERLENGTHZERO;
        return NULL;
    }
    if (info->Flags & (FR_ENABLEHOOK | FR_ENABLETEMPLATE | FR_ENABLETEMPLATEHANDLE | FR_SHOWHELP) || search.handle) {
        common_error = CDERR_DIALOGFAILURE;
        return NULL;
    }
    search.panel = (struct Panel){.savedFocus = GetFocus(),
        .title = replace ? L"Replace" : L"Find", .width = 296, .height = replace ? 137 : 111,
        .defaultId = IDOK, .cancel = IDCANCEL, .focus = 1, .pressed = MaxFields};
    struct Panel *p = &search.panel;
    unsigned query_cap = min(info->wFindWhatLen, EditSize);
    copy_text(search.query, query_cap, info->lpstrFindWhat);
    add_field(p, Label, 8, 25, 66, 19, L"Find what:", 0);
    add_input(p, 76, 25, 212, search.query, query_cap);
    int y = 50;
    if (replace) {
        unsigned replace_cap = min(info->wReplaceWithLen, EditSize);
        copy_text(search.replacement, replace_cap, info->lpstrReplaceWith);
        add_field(p, Label, 8, y, 66, 19, L"Replace:", 0);
        add_input(p, 76, y, 212, search.replacement, replace_cap);
        y += 26;
    } else search.replacement[0] = 0;
    if (!(info->Flags & FR_HIDEUPDOWN)) {
        add_choice(p, 8, y, 91, direction, 2, !!(info->Flags & FR_DOWN), !!(info->Flags & FR_NOUPDOWN));
        p->fields[p->count - 1].id = Direction;
    }
    if (!(info->Flags & FR_HIDEMATCHCASE)) {
        add_choice(p, 102, y, 91, matches, 2, !!(info->Flags & FR_MATCHCASE), !!(info->Flags & FR_NOMATCHCASE));
        p->fields[p->count - 1].id = MatchCase;
    }
    if (!(info->Flags & FR_HIDEWHOLEWORD)) {
        add_choice(p, 196, y, 92, whole, 2, !!(info->Flags & FR_WHOLEWORD), !!(info->Flags & FR_NOWHOLEWORD));
        p->fields[p->count - 1].id = WholeWord;
    }
    y += 27;
    add_field(p, Button, 8, y, 68, 21, L"Find Next", IDOK);
    if (replace) {
        add_field(p, Button, 78, y, 68, 21, L"Replace", 3);
        add_field(p, Button, 148, y, 74, 21, L"Replace All", 4);
    }
    add_field(p, Button, 224, y, 64, 21, L"Close", IDCANCEL);
    if (!RegisterWindowMessageW(FINDMSGSTRINGW)) { common_error = CDERR_REGISTERMSGFAIL; return NULL; }
    HWND handle = CreateWindowExW(0, L"Static", NULL, WS_CHILD, 0, 0, 0, 0,
                                  AppWindow(), NULL, NULL, NULL);
    if (!handle) { common_error = CDERR_DIALOGFAILURE; return NULL; }
    search.original = (WNDPROC)SetWindowLongPtrW(handle, GWLP_WNDPROC, (LONG_PTR)search_proc);
    search.info = info;
    search.handle = handle;
    SetFocus(handle);
    AppInvalidate();
    return handle;
}

HWND WINAPI FindTextW(LPFINDREPLACEW info) { return show_search(info, FALSE); }
HWND WINAPI ReplaceTextW(LPFINDREPLACEW info) { return show_search(info, TRUE); }

struct FontList {
    unsigned count;
    WCHAR names[FaceCount][LF_FACESIZE];
    LPCWSTR choices[FaceCount];
};

static int CALLBACK font_family(const LOGFONTW *log, const TEXTMETRICW *metrics, DWORD type, LPARAM param)
{
    (void)metrics; (void)type;
    struct FontList *list = (struct FontList *)param;
    if (!*log->lfFaceName || log->lfFaceName[0] == L'@') return 1;
    for (unsigned i = 0; i < list->count; ++i)
        if (text_equal(log->lfFaceName, list->choices[i])) return 1;
    unsigned i = list->count++;
    copy_text(list->names[i], LF_FACESIZE, log->lfFaceName);
    list->choices[i] = list->names[i];
    return list->count < FaceCount;
}

static void size_string(WCHAR text[4], unsigned size)
{
    unsigned i = 0;
    if (size >= 100) text[i++] = L'0' + size / 100;
    if (size >= 10) text[i++] = L'0' + size / 10 % 10;
    text[i++] = L'0' + size % 10;
    text[i] = 0;
}

BOOL WINAPI ChooseFontW(LPCHOOSEFONTW font)
{
    static const LPCWSTR styles[] = {L"Regular", L"Bold", L"Italic", L"Bold Italic"};
    common_error = 0;
    if (!font || font->lStructSize != sizeof(*font)) { common_error = CDERR_STRUCTSIZE; return FALSE; }
    if (!font->lpLogFont || !valid_owner(font->hwndOwner) ||
        (font->Flags & ~(CF_SCREENFONTS | CF_INITTOLOGFONTSTRUCT | CF_NOVERTFONTS | CF_LIMITSIZE))) {
        common_error = CDERR_INITIALIZATION;
        return FALSE;
    }
    HDC dc = GetDC(AppWindow());
    struct FontList list = {0};
    LOGFONTW filter = {.lfCharSet = DEFAULT_CHARSET};
    int dpi = dc ? GetDeviceCaps(dc, LOGPIXELSY) : 0;
    if (dc) {
        EnumFontFamiliesExW(dc, &filter, font_family, (LPARAM)&list, 0);
        ReleaseDC(AppWindow(), dc);
    }
    if (!list.count || dpi <= 0) { common_error = CFERR_NOFONTS; return FALSE; }
    LOGFONTW chosen = (font->Flags & CF_INITTOLOGFONTSTRUCT) ? *font->lpLogFont : (LOGFONTW){0};
    unsigned face = 0, style = (chosen.lfWeight >= FW_BOLD) | (!!chosen.lfItalic << 1);
    for (unsigned i = 0; i < list.count; ++i)
        if (text_equal(list.choices[i], chosen.lfFaceName)) face = i;
    int minimum = font->Flags & CF_LIMITSIZE ? max(1, font->nSizeMin) : 1;
    int maximum = font->Flags & CF_LIMITSIZE ? min(999, font->nSizeMax) : 999;
    if (minimum > maximum) { common_error = CFERR_MAXLESSTHANMIN; return FALSE; }
    int64_t height = chosen.lfHeight;
    int points = height ? (int)min(999, ((height < 0 ? -height : height) * 72 + dpi / 2) / dpi) : 10;
    WCHAR size[4];
    size_string(size, max(minimum, min(maximum, points)));
    struct Panel p = {.title = L"Font", .width = 254, .height = 128,
                      .focus = 1, .defaultId = IDOK, .cancel = IDCANCEL, .pressed = MaxFields};
    add_field(&p, Label, 8, 25, 40, 19, L"Font:", 0);
    add_choice(&p, 52, 25, 193, list.choices, list.count, face, FALSE);
    add_field(&p, Label, 8, 49, 40, 19, L"Style:", 0);
    add_choice(&p, 52, 49, 193, styles, 4, style, FALSE);
    add_field(&p, Label, 8, 73, 40, 19, L"Size:", 0);
    add_input(&p, 52, 73, 45, size, ARRAYSIZE(size));
    add_field(&p, Button, 114, 98, 60, 20, L"OK", IDOK);
    add_field(&p, Button, 184, 98, 60, 20, L"Cancel", IDCANCEL);
    for (;;) {
        if (run_panel(&p) != IDOK) return FALSE;
        points = 0;
        for (const WCHAR *ch = size; *ch; ++ch) {
            if (*ch < L'0' || *ch > L'9') { points = 0; break; }
            points = points * 10 + *ch - L'0';
        }
        if (points >= minimum && points <= maximum) break;
        MessageBoxW(font->hwndOwner, L"Enter a font size in the allowed range.", L"Font", MB_OK);
        p.done = FALSE;
        p.result = 0;
        p.focus = 5;
        p.fields[5].selectAll = TRUE;
    }
    copy_text(chosen.lfFaceName, LF_FACESIZE, list.choices[p.fields[1].option]);
    style = p.fields[3].option;
    chosen.lfWeight = style & 1 ? FW_BOLD : FW_NORMAL;
    chosen.lfItalic = !!(style & 2);
    chosen.lfHeight = -max(1, (points * dpi + 36) / 72);
    *font->lpLogFont = chosen;
    font->iPointSize = points * 10;
    font->nFontType = SCREEN_FONTTYPE | (chosen.lfItalic ? ITALIC_FONTTYPE : 0) |
                      (chosen.lfWeight >= FW_BOLD ? BOLD_FONTTYPE : 0);
    return TRUE;
}

// Notepad supplies an Explorer-style extension to its Save As dialog. Keep
// the stock template's two actual ComboBoxes as the hook's controls; only the
// picker and their on-screen layout are adapted to the flat file namespace.
enum { EncodingTemplate = 0x204, EncodingControl = 0x205, EolControl = 0x206 };
struct FileOption {
    HWND control;
    WCHAR text[8][32];
    LPCWSTR choices[8];
};

static BOOL add_file_option(struct Panel *p, struct FileOption *option, int y, LPCWSTR label)
{
    LRESULT count = SendMessageW(option->control, CB_GETCOUNT, 0, 0);
    if (count <= 0 || count > (LRESULT)ARRAYSIZE(option->choices)) return FALSE;
    for (unsigned i = 0; i < (unsigned)count; ++i) {
        LRESULT length = SendMessageW(option->control, CB_GETLBTEXTLEN, i, 0);
        if (length < 0 || length >= (LRESULT)ARRAYSIZE(option->text[i]) ||
            SendMessageW(option->control, CB_GETLBTEXT, i, (LPARAM)option->text[i]) != length)
            return FALSE;
        option->choices[i] = option->text[i];
    }
    LRESULT selected = SendMessageW(option->control, CB_GETCURSEL, 0, 0);
    add_field(p, Label, 11, y, 72, 19, label, 0);
    add_choice(p, 85, y, 176, option->choices, (unsigned)count,
               selected >= 0 && selected < count ? (unsigned)selected : 0, FALSE);
    return TRUE;
}

static BOOL file_dialog(LPOPENFILENAMEW ofn, BOOL save)
{
    static const WCHAR path[] = L"session.dat";
    common_error = 0;
    if (!ofn || ofn->lStructSize != sizeof(*ofn)) { common_error = CDERR_STRUCTSIZE; return FALSE; }
    if (!valid_owner(ofn->hwndOwner) || !ofn->lpstrFile || !ofn->nMaxFile ||
        (ofn->Flags & (OFN_ALLOWMULTISELECT | OFN_ENABLETEMPLATEHANDLE))) {
        common_error = CDERR_INITIALIZATION;
        return FALSE;
    }
    DWORD custom = ofn->Flags & (OFN_ENABLEHOOK | OFN_ENABLETEMPLATE);
    if (custom) {
        unsigned size;
        if (!save || custom != (OFN_ENABLEHOOK | OFN_ENABLETEMPLATE) || !(ofn->Flags & OFN_EXPLORER) ||
            !ofn->lpfnHook || (ofn->hInstance && ofn->hInstance != AppModuleBase()) ||
            ofn->lpTemplateName != MAKEINTRESOURCEW(EncodingTemplate) ||
            !AppResource(5, EncodingTemplate, &size)) {
            common_error = CDERR_NOTEMPLATE;
            return FALSE;
        }
    }

    BOOL exists = GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES;
    BOOL available = save && AppFileCanSave();
    if (!save && exists) {
        HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                  NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (file != INVALID_HANDLE_VALUE) {
            CloseHandle(file);
            available = TRUE;
        }
    }
    struct Panel p = {.title = ofn->lpstrTitle ? ofn->lpstrTitle : save ? L"Save As" : L"Open",
        .message = available ? L"File: session.dat" : save ? L"No writable file was granted." : L"No readable file is available.",
        .width = 280, .height = 120, .cancel = IDCANCEL, .defaultId = available ? IDOK : IDCANCEL,
        .pressed = MaxFields};
    struct FileOption encoding, eol;
    HWND extension = NULL;
    BOOL success = FALSE;
    if (available && custom) {
        extension = CreateWindowExW(0, L"Static", NULL, WS_CHILD, 0, 0, 0, 0, AppWindow(), NULL, NULL, NULL);
        if (!extension) goto init_failed;
        encoding.control = CreateWindowExW(0, L"ComboBox", NULL, WS_CHILD | CBS_DROPDOWNLIST,
                                    0, 0, 0, 0, extension, (HMENU)(UINT_PTR)EncodingControl, NULL, NULL);
        eol.control = CreateWindowExW(0, L"ComboBox", NULL, WS_CHILD | CBS_DROPDOWNLIST,
                                    0, 0, 0, 0, extension, (HMENU)(UINT_PTR)EolControl, NULL, NULL);
        if (!encoding.control || !eol.control) goto init_failed;
        ofn->lpfnHook(extension, WM_INITDIALOG, 0, (LPARAM)ofn);
        if (!add_file_option(&p, &encoding, 44, L"Encoding:") ||
            !add_file_option(&p, &eol, 67, L"Line ends:")) goto init_failed;
    }
    add_field(&p, Button, 103, 90, 73, 20, save ? L"Save" : L"Open", IDOK)->disabled = !available;
    add_field(&p, Button, 185, 90, 73, 20, L"Cancel", IDCANCEL);
    select_id(&p, p.defaultId);
    if (run_panel(&p) != IDOK) goto done;
    if (save && exists && (ofn->Flags & OFN_OVERWRITEPROMPT) &&
        MessageBoxW(ofn->hwndOwner, L"Replace session.dat?", p.title, MB_YESNO | MB_DEFBUTTON2) != IDYES)
        goto done;
    if (ofn->nMaxFile < ARRAYSIZE(path)) {
        ofn->lpstrFile[0] = ARRAYSIZE(path);
        common_error = FNERR_BUFFERTOOSMALL;
        goto done;
    }
    memcpy(ofn->lpstrFile, path, sizeof(path));
    copy_text(ofn->lpstrFileTitle, ofn->lpstrFileTitle ? ofn->nMaxFileTitle : 0, path);
    ofn->nFileOffset = 0;
    ofn->nFileExtension = 8;
    if (extension) {
        SendMessageW(encoding.control, CB_SETCURSEL, p.fields[1].option, 0);
        SendMessageW(eol.control, CB_SETCURSEL, p.fields[3].option, 0);
        OFNOTIFYW notice = {.hdr = {.hwndFrom = AppWindow(), .code = CDN_FILEOK}, .lpOFN = ofn,
                            .pszFile = ofn->lpstrFile};
        if (ofn->lpfnHook(extension, WM_NOTIFY, 0, (LPARAM)&notice)) goto done;
    }
    success = TRUE;
    goto done;
init_failed:
    common_error = CDERR_DIALOGFAILURE;
done:
    if (extension) DestroyWindow(extension);
    return success;
}

BOOL WINAPI GetOpenFileNameW(LPOPENFILENAMEW info) { return file_dialog(info, FALSE); }
BOOL WINAPI GetSaveFileNameW(LPOPENFILENAMEW info) { return file_dialog(info, TRUE); }
