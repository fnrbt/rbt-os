#define WINUSERAPI
#define WINGDIAPI
#define WINADVAPI
#define WINMMAPI
#define _GDI32_
#define _COMCTL32_
#define SetLastError KernelSetLastError
#include <windows.h>
#undef SetLastError
#include <commctrl.h>
#include <richedit.h>
#include <limits.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
#include "upstream/controls.h"

extern HWND AppWindow(void);
extern void AppClientBounds(RECT *);
extern int AppOriginX(void), AppOriginY(void);
extern void AppFill(int x, int y, int width, int height, unsigned color);
extern void AppInvalidate(void);
extern void WINAPI SetLastError(DWORD);
extern BOOL AppClassInfo(LPCWSTR, WNDCLASSEXW *);
extern HDC AppGdiChildDC(HDC, const RECT *, const RECT *);
extern BOOL AppGdiReleaseChildDC(HDC);
extern BOOL AppGdiObjectFont(HGDIOBJ, LOGFONTW *);

/* These controls belong to the single USER32 session in this private PE
 * instance. HWNDs carry a slot and a generation, never an app address. */
enum { ChildSlots = 128, TextCapacity = 256, CellWidth = 8, CellHeight = 16,
       ScrollWidth = 12, StatusHeight = 16, StatusParts = 16, EditLimit = 0x7ffffffe };
enum ChildKind { Button, Edit, Static, Combo, Status, RichEdit, Dialog, Custom };

struct EditLine { unsigned start, end, next, columns, widest; };
struct EditState {
    HLOCAL storage;
    unsigned capacity, top, preferred, row_height;
    unsigned line_count, line_capacity, layout_from;
    struct EditLine *lines;
    unsigned undo_at, undo_inserted, undo_length, undo_capacity;
    WCHAR *undo;
    BOOL undo_valid, undo_typing, position_caret, wrap_end;
    DWORD event_mask;
    CHARFORMATW format;
    HFONT rich_font;
};
struct ComboItem { LONG_PTR data; WCHAR text[]; };
struct ComboState {
    struct ComboItem **items;
    unsigned count, capacity, first;
    int selected, pending, popup_height, row_height;
    BOOL open;
};
struct StatusPart { int right; WORD type; WCHAR *text; };
struct StatusState {
    unsigned count;
    BOOL simple;
    struct StatusPart parts[StatusParts], simple_part;
};
struct ChildScroll { int min, max, pos; };
struct Child {
    HWND hwnd, parent;
    struct Child *prev, *next;
    WNDPROC proc;
    LONG_PTR id, userdata, extra;
    DWORD style, exstyle;
    UINT class_style, extra_size;
    LPCWSTR class_name;
    struct ChildScroll vscroll, hscroll;
    RECT rect;
    HFONT font;
    unsigned len, anchor, caret, first, limit, cell;
    UINT check;
    enum ChildKind kind;
    BOOL pushed, focused, modified, clicking, key_pressed, destroying;
    LPWSTR text;
    union {
        struct EditState *edit;
        struct ComboState *combo;
        struct StatusState *status;
        void *state;
    };
    WCHAR small_text[TextCapacity];
};

static struct {
    struct Child slots[ChildSlots], *head, *tail, *capture;
    HWND focus;
    int scroll_grab, scroll_bar;
    BOOL scrolling;
    UINT_PTR generation;
    HFONT font;
    BOOL focused, suspended, shift, control, clearing, painting;
} children;

static const WCHAR *const class_names[] = {
    L"Button", L"Edit", L"Static", L"ComboBox", STATUSCLASSNAMEW, L"RichEdit20W", L"#32770",
};

static BOOL is_edit(const struct Child *c) { return c->kind == Edit || c->kind == RichEdit; }
static BOOL multiline(const struct Child *c) { return c->style & ES_MULTILINE; }

static void *allocate(size_t n) { return HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, n); }
static void *resize(void *p, size_t n)
{
    return p ? HeapReAlloc(GetProcessHeap(), 0, p, n) : allocate(n);
}
static void dispose(void *p) { if (p) HeapFree(GetProcessHeap(), 0, p); }

static struct Child *child(HWND hwnd)
{
    UINT_PTR slot = ((UINT_PTR)hwnd & 0xff) - 1;
    if (slot >= ChildSlots || !hwnd || children.slots[slot].hwnd != hwnd) return NULL;
    return &children.slots[slot];
}

static BOOL class_is(LPCWSTR name, LPCWSTR expected)
{
    while (*expected) {
        WCHAR c = *name++;
        if (c >= L'A' && c <= L'Z') c += L'a' - L'A';
        WCHAR e = *expected++;
        if (e >= L'A' && e <= L'Z') e += L'a' - L'A';
        if (c != e) return FALSE;
    }
    return !*name;
}

static unsigned min_u(unsigned a, unsigned b) { return a < b ? a : b; }
static unsigned max_u(unsigned a, unsigned b) { return a > b ? a : b; }

static unsigned text_length(LPCWSTR text, unsigned capacity)
{
    unsigned n = 0;
    if (text) while (n < capacity && text[n]) ++n;
    return n;
}

static LRESULT CALLBACK control_proc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
BOOL AppChildDestroy(HWND hwnd);
static void size_status(struct Child *c);
static RECT clipped(RECT r, const RECT *clip);
static BOOL contains(const struct Child *c, HWND ancestor, BOOL owned);

void WINAPI InitCommonControls(void)
{
    if (!children.font) {
        LOGFONTW font = {.lfHeight = -CellHeight, .lfWidth = CellWidth, .lfWeight = FW_NORMAL};
        children.font = CreateFontIndirectW(&font);
    }
}

static BOOL geometry(int x, int y, int width, int height)
{
    return x >= INT16_MIN && x <= INT16_MAX && y >= INT16_MIN && y <= INT16_MAX &&
           width >= 0 && width <= INT16_MAX && height >= 0 && height <= INT16_MAX;
}

static unsigned atom_kind(UINT_PTR atom)
{
    switch (atom) {
    case 0x80: return Button;
    case 0x81: return Edit;
    case 0x82: return Static;
    case 0x85: return Combo;
    case 32770: return Dialog;
    default: return Custom;
    }
}

static BOOL edit_reserve(struct Child *c, unsigned needed)
{
    struct EditState *e = c->edit;
    if (!multiline(c)) return needed <= TextCapacity;
    if (needed <= e->capacity) return TRUE;
    unsigned capacity = max_u(needed, e->capacity ? min_u(EditLimit + 1u, e->capacity * 2u) : 64);
    if (capacity > EditLimit + 1u) return FALSE;
    if (e->storage) LocalUnlock(e->storage);
    HLOCAL h = e->storage ? LocalReAlloc(e->storage, capacity * sizeof(WCHAR), LMEM_MOVEABLE) :
                            LocalAlloc(LMEM_MOVEABLE, capacity * sizeof(WCHAR));
    if (!h) {
        if (e->storage) c->text = LocalLock(e->storage);
        return FALSE;
    }
    e->storage = h;
    c->text = LocalLock(h);
    e->capacity = capacity;
    return c->text != NULL;
}

static void free_child_state(struct Child *c)
{
    if (!c->state) return;
    if (is_edit(c)) {
        if (c->edit->storage) {
            LocalUnlock(c->edit->storage);
            LocalFree(c->edit->storage);
        }
        if (c->edit->rich_font) DeleteObject(c->edit->rich_font);
        dispose(c->edit->lines);
        dispose(c->edit->undo);
    } else if (c->kind == Combo) {
        for (unsigned i = 0; i < c->combo->count; ++i) dispose(c->combo->items[i]);
        dispose(c->combo->items);
    } else if (c->kind == Status) {
        for (unsigned i = 0; i < c->status->count; ++i) dispose(c->status->parts[i].text);
        dispose(c->status->simple_part.text);
    }
    dispose(c->state);
}

HWND AppChildCreateEx(LPCWSTR cls, LPCWSTR text, DWORD style, DWORD ex,
                      int x, int y, int width, int height, HWND parent, HMENU id,
                      HINSTANCE module, void *param)
{
    struct Child *container = child(parent);
    BOOL popup = !!(style & WS_POPUP);
    if (x == CW_USEDEFAULT) x = 0;
    if (y == CW_USEDEFAULT) y = 0;
    if (width == CW_USEDEFAULT) width = 0;
    if (height == CW_USEDEFAULT) height = 0;
    if (!parent || (parent != AppWindow() && (!container || container->destroying)) ||
        children.clearing || !(style & (WS_CHILD | WS_POPUP)) ||
        !cls || !geometry(x, y, width, height)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return NULL;
    }
    unsigned kind = Custom;
    WNDCLASSEXW cls_info;
    if (IS_INTRESOURCE(cls)) kind = atom_kind((UINT_PTR)cls);
    else for (unsigned i = 0; i < ARRAYSIZE(class_names); ++i)
        if (class_is(cls, class_names[i])) { kind = i; break; }
    if (kind == Custom && (!AppClassInfo(cls, &cls_info) ||
                           (unsigned)cls_info.cbWndExtra > sizeof(LONG_PTR))) {
        SetLastError(ERROR_CANNOT_FIND_WND_CLASS);
        return NULL;
    }
    if (text && IS_INTRESOURCE(text)) {
        if (kind != Static && kind != Custom) return NULL;
        if (kind == Static) text = NULL;
    }
    if (popup) {
        /* An owned popup starts in screen coordinates, not owner coordinates. */
        x -= AppOriginX();
        y -= AppOriginY();
    }
    unsigned capacity = (kind == Edit || kind == RichEdit) && (style & ES_MULTILINE) ?
                        EditLimit + 1u : TextCapacity;
    unsigned len = IS_INTRESOURCE(text) ? 0 : text_length(text, capacity);
    unsigned i = 0;
    while (i < ChildSlots && children.slots[i].hwnd) ++i;
    if (i == ChildSlots || len == capacity || children.generation == (UINTPTR_MAX >> 8)) {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return NULL;
    }
    struct Child *c = &children.slots[i];
    memset(c, 0, offsetof(struct Child, small_text));
    HWND hwnd = (HWND)((++children.generation << 8) | (i + 1));
    c->parent = parent;
    c->prev = children.tail;
    c->proc = kind == Custom ? cls_info.lpfnWndProc : control_proc;
    c->class_name = kind == Custom ? cls_info.lpszClassName : class_names[kind];
    if (kind == Custom) {
        c->extra_size = (UINT)cls_info.cbWndExtra;
        c->class_style = cls_info.style;
    }
    c->id = (LONG_PTR)id;
    c->style = style;
    c->exstyle = ex;
    c->rect = (RECT){x, y, x + width, y + height};
    c->kind = (enum ChildKind)kind;
    c->text = c->small_text;
    c->len = len;
    c->limit = capacity - 1;
    c->cell = CellWidth;
    if (is_edit(c)) {
        c->edit = allocate(sizeof(*c->edit));
        if (!c->edit || !edit_reserve(c, len + 1)) goto out_of_memory;
        c->edit->row_height = CellHeight;
        c->edit->preferred = UINT_MAX;
        c->edit->layout_from = 0;
        c->edit->format.cbSize = sizeof(CHARFORMATW);
        c->edit->format.dwMask = CFM_FACE | CFM_SIZE;
        c->edit->format.yHeight = 240;
        if (kind == RichEdit) c->edit->event_mask = ENM_NONE;
    } else if (kind == Combo) {
        c->combo = allocate(sizeof(*c->combo));
        if (!c->combo) goto out_of_memory;
        c->combo->selected = c->combo->pending = CB_ERR;
        c->combo->popup_height = height;
        c->combo->row_height = CellHeight;
        if ((style & 3) != CBS_SIMPLE) c->rect.bottom = y + CellHeight + 3;
    } else if (kind == Status) {
        c->status = allocate(sizeof(*c->status));
        if (!c->status) goto out_of_memory;
        c->status->count = 1;
        c->status->parts[0].right = -1;
        c->status->simple_part.right = -1;
    }
    if (len) memcpy(c->text, text, len * sizeof *text);
    c->text[len] = 0;
    c->hwnd = hwnd;
    if (children.tail) children.tail->next = c;
    else children.head = c;
    children.tail = c;
    if (kind == Status) {
        size_status(c);
        if (len) SendMessageW(hwnd, WM_SETTEXT, 0, (LPARAM)text);
    }
    if (kind == Custom) {
        CREATESTRUCTW create = {.lpCreateParams = param, .hInstance = module, .hMenu = id,
            .hwndParent = parent, .cy = height, .cx = width, .y = y, .x = x,
            .style = (LONG)style, .lpszName = text, .lpszClass = cls, .dwExStyle = ex};
        if (!c->proc(hwnd, WM_NCCREATE, 0, (LPARAM)&create) || !child(hwnd) ||
            c->proc(hwnd, WM_CREATE, 0, (LPARAM)&create) == -1) {
            if (child(hwnd)) AppChildDestroy(hwnd);
            return NULL;
        }
        if (!child(hwnd)) return NULL;
        SendMessageW(hwnd, WM_MOVE, 0, MAKELPARAM(x, y));
        if (!child(hwnd)) return NULL;
        RECT client;
        GetClientRect(hwnd, &client);
        SendMessageW(hwnd, WM_SIZE, SIZE_RESTORED, MAKELPARAM(client.right, client.bottom));
        if (!child(hwnd)) return NULL;
    }
    if (style & WS_VISIBLE) AppInvalidate();
    return hwnd;

out_of_memory:
    free_child_state(c);
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return NULL;
}

HWND AppChildCreate(LPCWSTR cls, LPCWSTR text, DWORD style,
                    int x, int y, int width, int height, HWND parent, HMENU id)
{
    return AppChildCreateEx(cls, text, style, 0, x, y, width, height, parent, id, NULL, NULL);
}

/* ReactOS controls/button.c: BUTTON_NOTIFY_PARENT and WM_GETDLGCODE. */
static void command(const struct Child *c, UINT code)
{
    SendMessageW(c->parent, WM_COMMAND, MAKEWPARAM(c->id, code), (LPARAM)c->hwnd);
}

static UINT button_type(const struct Child *c) { return c->style & BS_TYPEMASK; }
static BOOL radio(UINT type) { return type == BS_RADIOBUTTON || type == BS_AUTORADIOBUTTON; }

static void pushed(struct Child *c, BOOL state)
{
    if (state == c->pushed) return;
    c->pushed = state;
    AppInvalidate();
}

static void cancel_capture(struct Child *c)
{
    if (children.capture != c) return;
    children.capture = NULL;
    children.scrolling = FALSE;
    if (c->kind == Button) pushed(c, FALSE);
    else if (is_edit(c)) c->clicking = FALSE;
    ReleaseCapture();
}

static void capture(struct Child *c)
{
    if (children.capture && children.capture != c) cancel_capture(children.capture);
    SetCapture(AppWindow());
    children.capture = c;
}

static void focus_message(HWND w, UINT msg, HWND other)
{
    if (w && (w == AppWindow() || child(w))) SendMessageW(w, msg, (WPARAM)other, 0);
}

HWND WINAPI GetFocus(void)
{
    if (children.suspended) return NULL;
    return children.focused ? children.focus : AppWindow();
}

HWND WINAPI SetFocus(HWND hwnd)
{
    struct Child *c = child(hwnd);
    if (hwnd && hwnd != AppWindow() && (!c || c->destroying || !IsWindowEnabled(hwnd))) {
        SetLastError(c ? ERROR_INVALID_PARAMETER : ERROR_INVALID_WINDOW_HANDLE);
        return NULL;
    }
    HWND old = GetFocus();
    if (old == hwnd && !children.suspended) return old;
    children.focus = hwnd;
    children.focused = TRUE;
    if (!children.suspended) {
        focus_message(old, WM_KILLFOCUS, hwnd);
        if (GetFocus() == hwnd) focus_message(hwnd, WM_SETFOCUS, old);
    }
    return old;
}

BOOL AppChildDestroy(HWND hwnd)
{
    struct Child *c = child(hwnd);
    if (!c || c->destroying) return FALSE;
    c->destroying = TRUE;
    if (children.focus == hwnd) SetFocus(NULL);
    cancel_capture(c);
    c->proc(hwnd, WM_DESTROY, 0, 0);
    for (struct Child *s = children.head; s;) {
        if (s->parent == hwnd && !s->destroying) {
            AppChildDestroy(s->hwnd);
            s = children.head;
        } else s = s->next;
    }
    c->proc(hwnd, WM_NCDESTROY, 0, 0);
    free_child_state(c);
    if (c->prev) c->prev->next = c->next;
    else children.head = c->next;
    if (c->next) c->next->prev = c->prev;
    else children.tail = c->prev;
    c->hwnd = NULL;
    AppInvalidate();
    return TRUE;
}

static void delete_default_font(void)
{
    if (children.font) DeleteObject(children.font);
    children.font = NULL;
}

void AppChildClear(void)
{
    if (children.clearing) return;
    children.clearing = TRUE;
    for (struct Child *c = children.head; c;) {
        if (!c->destroying) {
            AppChildDestroy(c->hwnd);
            c = children.head;
        } else c = c->next;
    }
    if (!children.painting) delete_default_font();
    children.focus = NULL;
    children.focused = children.suspended = children.shift = children.control = FALSE;
    children.clearing = FALSE;
}

BOOL AppIsChild(HWND hwnd) { return child(hwnd) != NULL; }

BOOL AppChildMove(HWND hwnd, int x, int y, int width, int height, BOOL repaint)
{
    struct Child *c = child(hwnd);
    if (!c) return FALSE;
    if (!geometry(x, y, width, height)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    RECT old = c->rect;
    int left = (c->style & WS_POPUP) ? x - AppOriginX() : x;
    int top = (c->style & WS_POPUP) ? y - AppOriginY() : y;
    c->rect = (RECT){left, top, left + width, top + height};
    if (is_edit(c) && (old.right - old.left != width || old.bottom - old.top != height)) {
        c->edit->layout_from = 0;
        c->edit->position_caret = TRUE;
    }
    if (old.left != left || old.top != top) SendMessageW(hwnd, WM_MOVE, 0, MAKELPARAM(x, y));
    if (child(hwnd) && (old.right - old.left != width || old.bottom - old.top != height)) {
        RECT client;
        GetClientRect(hwnd, &client);
        SendMessageW(hwnd, WM_SIZE, SIZE_RESTORED, MAKELPARAM(client.right, client.bottom));
    }
    if (repaint) AppInvalidate();
    return TRUE;
}

BOOL AppChildMessage(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp, LRESULT *result)
{
    struct Child *c = child(hwnd);
    if (!c) return FALSE;
    *result = c->proc(hwnd, msg, wp, lp);
    return TRUE;
}

BOOL AppChildShow(HWND hwnd, int show, BOOL *previous)
{
    struct Child *c = child(hwnd);
    if (!c) return FALSE;
    BOOL visible = show != SW_HIDE;
    *previous = !!(c->style & WS_VISIBLE);
    if (visible == *previous) return TRUE;
    if (visible) c->style |= WS_VISIBLE;
    else {
        c->style &= ~WS_VISIBLE;
        cancel_capture(c);
    }
    AppInvalidate();
    SendMessageW(hwnd, WM_SHOWWINDOW, visible, 0);
    return TRUE;
}

BOOL AppChildLong(HWND hwnd, int index, LONG_PTR value, LONG_PTR *previous, BOOL write)
{
    struct Child *c = child(hwnd);
    if (!c) return FALSE;
    switch (index) {
    case 0:
        if (c->extra_size != sizeof(c->extra)) goto invalid;
        *previous = c->extra;
        if (write) c->extra = value;
        break;
    case GWL_STYLE:
        *previous = (LONG)c->style;
        if (write) {
            c->style = (DWORD)value;
            if (is_edit(c)) {
                /* EDIT's multiline bit is fixed at creation. */
                c->style = (c->style & ~ES_MULTILINE) | ((DWORD)*previous & ES_MULTILINE);
                c->edit->layout_from = 0;
                c->edit->position_caret = TRUE;
            }
            AppInvalidate();
        }
        break;
    case GWL_EXSTYLE:
        *previous = (LONG)c->exstyle;
        if (write) {
            c->exstyle = (DWORD)value;
            if (is_edit(c)) {
                c->edit->layout_from = 0;
                c->edit->position_caret = TRUE;
            }
            AppInvalidate();
        }
        break;
    case GWLP_ID:
        *previous = c->id;
        if (write) c->id = value;
        break;
    case GWLP_USERDATA:
        *previous = c->userdata;
        if (write) c->userdata = value;
        break;
    case GWLP_WNDPROC:
        *previous = (LONG_PTR)c->proc;
        if (write) {
            if (value) c->proc = (WNDPROC)value;
            else { SetLastError(ERROR_INVALID_PARAMETER); *previous = 0; }
        }
        break;
    default:
    invalid:
        SetLastError(ERROR_INVALID_INDEX);
        *previous = 0;
    }
    return TRUE;
}

static BOOL has_vscroll(const struct Child *c)
{
    return (c->kind == Custom || (is_edit(c) && multiline(c))) && (c->style & WS_VSCROLL);
}

static BOOL has_hscroll(const struct Child *c)
{
    return (c->kind == Custom || (is_edit(c) && multiline(c))) && (c->style & WS_HSCROLL);
}

static RECT client_geometry(const struct Child *c, RECT outer)
{
    if (has_vscroll(c)) outer.right -= min_u(ScrollWidth, outer.right - outer.left);
    if (has_hscroll(c)) outer.bottom -= min_u(ScrollWidth, outer.bottom - outer.top);
    return outer;
}

static RECT root_geometry(const struct Child *c)
{
    RECT r = c->rect;
    for (; !(c->style & WS_POPUP);) {
        c = child(c->parent);
        if (!c) break;
        r.left += c->rect.left;
        r.right += c->rect.left;
        r.top += c->rect.top;
        r.bottom += c->rect.top;
    }
    return r;
}

static BOOL contains(const struct Child *c, HWND ancestor, BOOL owned)
{
    while (c && (owned || !(c->style & WS_POPUP))) {
        if (c->parent == ancestor) return TRUE;
        c = child(c->parent);
    }
    return FALSE;
}

static BOOL visible_child(const struct Child *c)
{
    for (;;) {
        if (!(c->style & WS_VISIBLE)) return FALSE;
        if (c->style & WS_POPUP) return TRUE;
        c = child(c->parent);
        if (!c) return TRUE;
    }
}

static RECT parent_clip(const struct Child *c)
{
    RECT clip;
    AppClientBounds(&clip);
    while (!(c->style & WS_POPUP) && (c = child(c->parent))) {
        RECT client = client_geometry(c, root_geometry(c));
        clip = clipped(clip, &client);
    }
    return clip;
}

BOOL AppChildBounds(HWND hwnd, RECT *bounds)
{
    struct Child *c = child(hwnd);
    if (!c || !bounds) return FALSE;
    *bounds = client_geometry(c, root_geometry(c));
    return TRUE;
}

BOOL AppChildRect(HWND hwnd, RECT *bounds, RECT *clip)
{
    struct Child *c = child(hwnd);
    if (!c || !bounds || !clip) return FALSE;
    *bounds = client_geometry(c, root_geometry(c));
    RECT parents = parent_clip(c);
    *clip = visible_child(c) ? clipped(*bounds, &parents) : (RECT){0};
    return TRUE;
}

BOOL AppChildClassInUse(LPCWSTR name)
{
    for (const struct Child *c = children.head; c; c = c->next)
        if (c->kind == Custom && class_is(name, c->class_name)) return TRUE;
    return FALSE;
}

BOOL AppChildScroll(HWND hwnd, int bar, int *min, int *max, int *pos, BOOL write)
{
    struct Child *c = child(hwnd);
    if (!c || (bar != SB_HORZ && bar != SB_VERT)) return FALSE;
    struct ChildScroll *s = bar == SB_VERT ? &c->vscroll : &c->hscroll;
    if (write) {
        if (min) s->min = *min;
        if (max) s->max = *max;
        if (s->max < s->min) s->max = s->min;
        if (pos) s->pos = *pos;
        if (s->pos < s->min) s->pos = s->min;
        if (s->pos > s->max) s->pos = s->max;
    } else {
        if (min) *min = s->min;
        if (max) *max = s->max;
        if (pos) *pos = s->pos;
    }
    return TRUE;
}

BOOL WINAPI GetClientRect(HWND hwnd, LPRECT rect)
{
    if (!rect) { SetLastError(ERROR_INVALID_PARAMETER); return FALSE; }
    const struct Child *c = child(hwnd);
    if (c) *rect = client_geometry(c, (RECT){0, 0, c->rect.right - c->rect.left, c->rect.bottom - c->rect.top});
    else if (hwnd && hwnd == AppWindow()) AppClientBounds(rect);
    else { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return FALSE; }
    return TRUE;
}

BOOL WINAPI GetWindowRect(HWND hwnd, LPRECT rect)
{
    if (!rect) { SetLastError(ERROR_INVALID_PARAMETER); return FALSE; }
    const struct Child *c = child(hwnd);
    if (c) *rect = root_geometry(c);
    else if (hwnd && hwnd == AppWindow()) AppClientBounds(rect);
    else { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return FALSE; }
    int x = AppOriginX(), y = AppOriginY();
    rect->left += x;
    rect->right += x;
    rect->top += y;
    rect->bottom += y;
    return TRUE;
}

BOOL WINAPI IsWindowEnabled(HWND hwnd)
{
    const struct Child *c = child(hwnd);
    if (!c) return hwnd && hwnd == AppWindow();
    for (; c; c = child(c->parent))
        if (c->style & WS_DISABLED) return FALSE;
    return TRUE;
}

BOOL WINAPI EnableWindow(HWND hwnd, BOOL enable)
{
    struct Child *c = child(hwnd);
    if (!c) { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return FALSE; }
    BOOL disabled = !!(c->style & WS_DISABLED);
    if (disabled != !enable) {
        if (enable) c->style &= ~WS_DISABLED;
        else {
            c->style |= WS_DISABLED;
            cancel_capture(c);
            if (children.focus == hwnd) SetFocus(NULL);
        }
        AppInvalidate();
        if (child(hwnd)) SendMessageW(hwnd, WM_ENABLE, !!enable, 0);
    }
    return disabled;
}

HWND WINAPI GetParent(HWND hwnd)
{
    struct Child *c = child(hwnd);
    return c ? c->parent : NULL;
}

int WINAPI GetDlgCtrlID(HWND hwnd)
{
    struct Child *c = child(hwnd);
    return c ? (int)c->id : 0;
}

HWND WINAPI GetDlgItem(HWND parent, int id)
{
    if (!parent || (parent != AppWindow() && !child(parent))) return NULL;
    for (struct Child *c = children.head; c; c = c->next)
        if (c->parent == parent && !(c->style & WS_POPUP) && c->id == id) return c->hwnd;
    return NULL;
}

BOOL WINAPI EnumChildWindows(HWND parent, WNDENUMPROC proc, LPARAM arg)
{
    if (!parent || (parent != AppWindow() && !child(parent)) || !proc) return FALSE;
    /* Snapshot handles before callbacks mutate the list. */
    HWND handles[ChildSlots];
    unsigned count = 0;
    for (struct Child *c = children.head; c; c = c->next)
        if (contains(c, parent, FALSE)) handles[count++] = c->hwnd;
    for (unsigned i = 0; i < count; ++i)
        if (child(handles[i]) && !proc(handles[i], arg)) return FALSE;
    return TRUE;
}

int WINAPI GetClassNameW(HWND hwnd, LPWSTR name, int capacity)
{
    struct Child *c = child(hwnd);
    if (!c || !name || capacity <= 0) {
        SetLastError(c ? ERROR_INVALID_PARAMETER : ERROR_INVALID_WINDOW_HANDLE);
        return 0;
    }
    LPCWSTR from = c->class_name;
    int i = 0;
    while (i < capacity - 1 && from[i]) { name[i] = from[i]; ++i; }
    name[i] = 0;
    return i;
}

LRESULT WINAPI CallWindowProcW(WNDPROC proc, HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    if (!proc) { SetLastError(ERROR_INVALID_PARAMETER); return 0; }
    return proc(hwnd, msg, wp, lp);
}

BOOL WINAPI SetWindowTextW(HWND hwnd, LPCWSTR text)
{
    return (BOOL)SendMessageW(hwnd, WM_SETTEXT, 0, (LPARAM)text);
}

int WINAPI GetWindowTextW(HWND hwnd, LPWSTR text, int capacity)
{
    if (!text || capacity <= 0) return 0;
    *text = 0;
    return (int)SendMessageW(hwnd, WM_GETTEXT, (WPARAM)capacity, (LPARAM)text);
}

int WINAPI GetWindowTextLengthW(HWND hwnd)
{
    return (int)SendMessageW(hwnd, WM_GETTEXTLENGTH, 0, 0);
}

/* ReactOS windows/dialog.c: SendDlgItemMessageW, Get/SetDlgItemTextW. */
LRESULT WINAPI SendDlgItemMessageW(HWND dlg, int item, UINT msg, WPARAM wp, LPARAM lp)
{
    HWND w = GetDlgItem(dlg, item);
    return w ? SendMessageW(w, msg, wp, lp) : 0;
}

UINT WINAPI GetDlgItemTextW(HWND dlg, int item, LPWSTR text, int capacity)
{
    HWND w = GetDlgItem(dlg, item);
    if (w) return GetWindowTextW(w, text, capacity);
    if (text && capacity > 0) *text = 0;
    return 0;
}

BOOL WINAPI SetDlgItemTextW(HWND dlg, int item, LPCWSTR text)
{
    HWND w = GetDlgItem(dlg, item);
    return w ? SetWindowTextW(w, text) : FALSE;
}

BOOL WINAPI SetDlgItemInt(HWND dlg, int item, UINT value, BOOL is_signed)
{
    WCHAR text[12], *p = text + ARRAYSIZE(text) - 1;
    BOOL negative = is_signed && (INT)value < 0;
    if (negative) value = 0u - value;
    *p = 0;
    do { *--p = L'0' + value % 10; value /= 10; } while (value);
    if (negative) *--p = L'-';
    return SetDlgItemTextW(dlg, item, p);
}

UINT WINAPI GetDlgItemInt(HWND dlg, int item, BOOL *translated, BOOL is_signed)
{
    WCHAR text[TextCapacity];
    if (translated) *translated = FALSE;
    if (!GetDlgItemTextW(dlg, item, text, ARRAYSIZE(text))) return 0;
    const WCHAR *p = text;
    while (*p == L' ' || (*p >= L'\t' && *p <= L'\r')) ++p;
    BOOL negative = *p == L'-';
    if (negative && !is_signed) return 0;
    if (negative || *p == L'+') ++p;
    if (*p < L'0' || *p > L'9') return 0;
    UINT limit = is_signed ? (UINT)INT32_MAX + negative : UINT32_MAX, n = 0;
    do {
        UINT digit = *p++ - L'0';
        if (n > limit / 10 || (n == limit / 10 && digit > limit % 10)) return 0;
        n = n * 10 + digit;
    } while (*p >= L'0' && *p <= L'9');
    if (translated) *translated = TRUE;
    return negative ? 0u - n : n;
}

BOOL WINAPI CheckDlgButton(HWND dlg, int item, UINT state)
{
    HWND w = GetDlgItem(dlg, item);
    if (!w) return FALSE;
    SendMessageW(w, BM_SETCHECK, state, 0);
    return TRUE;
}

UINT WINAPI IsDlgButtonChecked(HWND dlg, int item)
{
    return (UINT)SendDlgItemMessageW(dlg, item, BM_GETCHECK, 0, 0);
}

BOOL WINAPI CheckRadioButton(HWND dlg, int first, int last, int selected)
{
    if (!GetDlgItem(dlg, selected) || selected < first || selected > last) return FALSE;
    HWND handles[ChildSlots];
    unsigned count = 0;
    for (struct Child *c = children.head; c; c = c->next)
        if (c->parent == dlg && c->id >= first && c->id <= last) handles[count++] = c->hwnd;
    for (unsigned i = 0; i < count; ++i) {
        struct Child *c = child(handles[i]);
        if (c) SendMessageW(c->hwnd, BM_SETCHECK, c->id == selected, 0);
    }
    return TRUE;
}

static BOOL inside(const RECT *r, int x, int y)
{
    return x >= r->left && x < r->right && y >= r->top && y < r->bottom;
}

static BOOL inside_child(const struct Child *c, LPARAM point)
{
    int x = (short)LOWORD(point), y = (short)HIWORD(point);
    return x >= 0 && y >= 0 && x < c->rect.right - c->rect.left && y < c->rect.bottom - c->rect.top;
}

static BOOL accepts_pointer(const struct Child *c)
{
    return visible_child(c) && IsWindowEnabled(c->hwnd) &&
           (is_edit(c) || c->kind == Combo || c->kind == Custom ||
            (c->kind == Button && button_type(c) != BS_GROUPBOX) ||
            (c->kind == Static && (c->style & SS_NOTIFY)));
}

static void set_check(struct Child *c, WPARAM request)
{
    UINT state = RosButtonSetCheck(&c->style, button_type(c), request);
    if (c->check != state) { c->check = state; AppInvalidate(); }
}

static void activate(struct Child *c)
{
    switch (button_type(c)) {
    case BS_AUTOCHECKBOX: set_check(c, !c->check); break;
    case BS_AUTO3STATE: set_check(c, (c->check + 1) % 3); break;
    case BS_AUTORADIOBUTTON: {
        struct Child *start = c;
        for (struct Child *s = c; s && !(start->style & WS_GROUP); s = s->prev)
            if (s->parent == c->parent) start = s;
        for (struct Child *s = start; s; s = s->next) {
            if (s->parent != c->parent) continue;
            if (s != start && (s->style & WS_GROUP)) break;
            if (s->kind == Button && radio(button_type(s))) set_check(s, s == c);
        }
        break;
    }
    }
    command(c, BN_CLICKED);
}

static LRESULT button_message(struct Child *c, UINT msg, WPARAM wp, LPARAM lp)
{
    UINT type = button_type(c);
    HWND hwnd = c->hwnd;
    switch (msg) {
    case WM_GETDLGCODE: return RosButtonDialogCode(type);
    case BM_GETCHECK: return c->check;
    case BM_SETCHECK: set_check(c, wp); break;
    case BM_GETSTATE: return c->check | (c->pushed ? BST_PUSHED : 0) | (c->focused ? BST_FOCUS : 0);
    case BM_SETSTATE: pushed(c, !!wp); break;
    case BM_SETSTYLE:
        c->style = (c->style & ~BS_TYPEMASK) | ((DWORD)wp & BS_TYPEMASK);
        if (lp) AppInvalidate();
        break;
    case BM_CLICK:
        if ((c->style & WS_DISABLED) || type == BS_GROUPBOX || c->clicking) break;
        c->clicking = TRUE;
        SendMessageW(hwnd, WM_LBUTTONDOWN, MK_LBUTTON, 0);
        if (child(hwnd)) SendMessageW(hwnd, WM_LBUTTONUP, 0, 0);
        if (child(hwnd)) c->clicking = FALSE;
        break;
    case WM_LBUTTONDBLCLK:
        if ((c->style & BS_NOTIFY) || radio(type) || type == BS_OWNERDRAW || type == BS_USERBUTTON) {
            if (!(c->style & WS_DISABLED)) command(c, BN_DOUBLECLICKED);
            break;
        }
        __attribute__((fallthrough));
    case WM_LBUTTONDOWN:
        if ((c->style & WS_DISABLED) || type == BS_GROUPBOX) break;
        capture(c);
        SetFocus(hwnd);
        if (child(hwnd) && children.capture == c) pushed(c, TRUE);
        break;
    case WM_MOUSEMOVE:
        if (children.capture == c) pushed(c, inside_child(c, lp));
        break;
    case WM_LBUTTONUP:
        if (children.capture == c) {
            BOOL clicked = c->clicking || inside_child(c, lp);
            cancel_capture(c);
            if (clicked && child(hwnd)) activate(c);
        }
        break;
    case WM_KEYDOWN:
        if (wp == VK_SPACE && !(c->style & WS_DISABLED) && type != BS_GROUPBOX) {
            c->key_pressed = TRUE;
            pushed(c, TRUE);
        }
        break;
    case WM_KEYUP:
        if (wp == VK_SPACE && c->key_pressed) {
            c->key_pressed = FALSE;
            pushed(c, FALSE);
            activate(c);
        }
        break;
    case WM_CAPTURECHANGED:
    case WM_CANCELMODE: cancel_capture(c); break;
    case WM_SETFOCUS:
        c->focused = TRUE;
        AppInvalidate();
        if (c->style & BS_NOTIFY) command(c, BN_SETFOCUS);
        if (child(hwnd) && radio(type) && !c->check && children.capture != c) command(c, BN_CLICKED);
        break;
    case WM_KILLFOCUS:
        c->focused = FALSE;
        if (c->key_pressed) { c->key_pressed = FALSE; pushed(c, FALSE); }
        cancel_capture(c);
        AppInvalidate();
        if (c->style & BS_NOTIFY) command(c, BN_KILLFOCUS);
        break;
    }
    return 0;
}

static BOOL pair(WCHAR a, WCHAR b)
{
    return (a == L'\r' && b == L'\n') ||
           (a >= 0xd800 && a <= 0xdbff && b >= 0xdc00 && b <= 0xdfff);
}

static unsigned left_char(const struct Child *c, unsigned at)
{
    if (!at) return 0;
    --at;
    return at && pair(c->text[at - 1], c->text[at]) ? at - 1 : at;
}

static unsigned right_char(const struct Child *c, unsigned at)
{
    if (at >= c->len) return c->len;
    return at + (at + 1 < c->len && pair(c->text[at], c->text[at + 1]) ? 2 : 1);
}

static BOOL edit_border(const struct Child *c)
{
    return (c->style & WS_BORDER) || (c->exstyle & WS_EX_CLIENTEDGE);
}

static RECT edit_area(const struct Child *c)
{
    RECT r = client_geometry(c, (RECT){0, 0, c->rect.right - c->rect.left, c->rect.bottom - c->rect.top});
    unsigned border = edit_border(c);
    r.left += 2 + border;
    r.right -= 2 + border;
    r.top += border;
    r.bottom -= border;
    return r;
}

static unsigned edit_cols(const struct Child *c)
{
    RECT r = edit_area(c);
    return r.right > r.left ? max_u(1, (r.right - r.left) / c->cell) : 1;
}

static unsigned edit_rows(const struct Child *c)
{
    RECT r = edit_area(c);
    return multiline(c) && r.bottom > r.top ? max_u(1, (r.bottom - r.top) / c->edit->row_height) : 1;
}

static unsigned next_column(const struct Child *c, unsigned at, unsigned col)
{
    return col + (c->text[at] == L'\t' && !(c->style & ES_PASSWORD) ? 8u - col % 8u : 1u);
}

static struct EditLine edit_line(const struct Child *c, unsigned start)
{
    unsigned width = edit_cols(c);
    BOOL wrap = multiline(c) && !(c->style & (ES_AUTOHSCROLL | WS_HSCROLL));
    unsigned at = start, columns = 0, word = start, word_cols = 0;
    while (at < c->len) {
        WCHAR ch = c->text[at];
        unsigned next = right_char(c, at);
        if (multiline(c) && (ch == L'\r' || ch == L'\n'))
            return (struct EditLine){.start = start, .end = at, .next = next, .columns = columns};
        unsigned ncol = next_column(c, at, columns);
        if (wrap && at > start && ncol > width) {
            if (word > start && ch != L' ' && ch != L'\t')
                return (struct EditLine){.start = start, .end = word, .next = word, .columns = word_cols};
            return (struct EditLine){.start = start, .end = at, .next = at, .columns = columns};
        }
        if (ch == L' ' || ch == L'\t') { word = next; word_cols = ncol; }
        columns = ncol;
        at = next;
    }
    return (struct EditLine){.start = start, .end = at, .next = at, .columns = columns};
}

static unsigned line_number(const struct EditState *e, unsigned at);

static BOOL layout_edit(struct Child *c)
{
    struct EditState *e = c->edit;
    if (e->layout_from == UINT_MAX) return TRUE;
    unsigned at = 0, count = 0, widest = 0;
    if (e->line_count && e->layout_from) {
        unsigned row = line_number(e, e->layout_from);
        /* A change at a wrapped line can also move its first word to the previous line. */
        count = row ? row - 1 : 0;
        at = e->lines[count].start;
        if (count) widest = e->lines[count - 1].widest;
    }
    for (;;) {
        if (count == e->line_capacity) {
            unsigned capacity = count ? count * 2 : 16;
            void *lines = resize(e->lines, (size_t)capacity * sizeof(*e->lines));
            if (!lines) {
                e->line_count = e->layout_from = 0;
                SetLastError(ERROR_NOT_ENOUGH_MEMORY);
                return FALSE;
            }
            e->lines = lines;
            e->line_capacity = capacity;
        }
        struct EditLine line = edit_line(c, at);
        line.widest = widest = max_u(widest, line.columns);
        e->lines[count++] = line;
        if (line.end == c->len) break;
        at = line.next;
    }
    e->line_count = count;
    e->layout_from = UINT_MAX;
    return TRUE;
}

static unsigned line_number(const struct EditState *e, unsigned at)
{
    unsigned lo = 0, hi = e->line_count;
    while (hi - lo > 1) {
        unsigned mid = lo + (hi - lo) / 2;
        if (e->lines[mid].start > at) hi = mid;
        else lo = mid;
    }
    return lo;
}

static unsigned caret_row(const struct Child *c)
{
    const struct EditState *e = c->edit;
    unsigned row = line_number(e, c->caret);
    if (row && e->wrap_end && e->lines[row - 1].end == c->caret) --row;
    return row;
}

static unsigned line_column(const struct Child *c, const struct EditLine *line, unsigned at)
{
    unsigned col = 0;
    for (unsigned i = line->start, end = min_u(at, line->end); i < end; i = right_char(c, i))
        col = next_column(c, i, col);
    return col;
}

static unsigned line_index(const struct Child *c, const struct EditLine *line, unsigned col)
{
    unsigned i = line->start, x = 0;
    while (i < line->end) {
        unsigned next = next_column(c, i, x);
        if (col < x + (next - x + 1) / 2) break;
        i = right_char(c, i);
        x = next;
    }
    return i;
}

static unsigned end_top(const struct Child *c)
{
    unsigned rows = edit_rows(c);
    return c->edit->line_count > rows ? c->edit->line_count - rows : 0;
}

static unsigned edit_end_left(const struct Child *c)
{
    if (multiline(c) && !(c->style & (ES_AUTOHSCROLL | WS_HSCROLL))) return 0;
    const struct EditState *e = c->edit;
    unsigned cols = edit_cols(c), widest = e->lines[e->line_count - 1].widest;
    return widest >= cols ? widest - cols + 1 : 0;
}

static void edit_view(struct Child *c)
{
    if (!layout_edit(c)) return;
    struct EditState *e = c->edit;
    unsigned cols = edit_cols(c);
    e->top = min_u(e->top, end_top(c));
    unsigned row = caret_row(c), end_left = edit_end_left(c);
    const struct EditLine *line = &e->lines[row];
    c->first = min_u(c->first, end_left);
    if (e->position_caret) {
        unsigned rows = edit_rows(c), col = line_column(c, line, c->caret);
        if (row < e->top) e->top = row;
        else if (row - e->top >= rows) e->top = row - rows + 1;
        if (multiline(c) && !(c->style & (ES_AUTOHSCROLL | WS_HSCROLL))) c->first = 0;
        else if (col < c->first) c->first = col;
        else if (col - c->first >= cols) c->first = col - cols + 1;
        e->position_caret = FALSE;
    }
    c->vscroll = (struct ChildScroll){0, end_top(c), e->top};
    c->hscroll = (struct ChildScroll){0, end_left, c->first};
}

/* Offsets are UTF-16 code units as in USER32, not the display columns. */
static void select_text(struct Child *c, unsigned anchor, unsigned caret)
{
    if (anchor == (unsigned)-1) anchor = caret = c->caret;
    anchor = min_u(anchor, c->len);
    caret = min_u(caret, c->len);
    c->edit->wrap_end = FALSE;
    if (anchor != c->anchor || caret != c->caret) {
        c->anchor = anchor;
        c->caret = caret;
        c->edit->undo_typing = FALSE;
        AppInvalidate();
    }
}

static void edit_changed(struct Child *c)
{
    if (c->kind == RichEdit && !(c->edit->event_mask & ENM_CHANGE)) return;
    HWND hwnd = c->hwnd;
    command(c, EN_UPDATE);
    if (child(hwnd)) command(c, EN_CHANGE);
}

static void reset_edit(struct Child *c)
{
    struct EditState *e = c->edit;
    e->top = c->first = c->anchor = c->caret = 0;
    e->preferred = UINT_MAX;
    e->layout_from = 0;
    e->position_caret = e->wrap_end = e->undo_valid = e->undo_typing = c->modified = FALSE;
}

static void save_undo(struct Child *c, unsigned lo, unsigned removed, unsigned inserted, BOOL typing)
{
    struct EditState *e = c->edit;
    if (typing && e->undo_typing && e->undo_valid && !removed && e->undo_at + e->undo_inserted == lo) {
        e->undo_inserted += inserted;
        return;
    }
    e->undo_valid = FALSE;
    if (removed > e->undo_capacity) {
        void *undo = resize(e->undo, (size_t)removed * sizeof(*e->undo));
        if (!undo) return;
        e->undo = undo;
        e->undo_capacity = removed;
    }
    if (removed) memcpy(e->undo, c->text + lo, (size_t)removed * sizeof(*e->undo));
    e->undo_at = lo;
    e->undo_length = removed;
    e->undo_inserted = inserted;
    e->undo_valid = TRUE;
    e->undo_typing = typing && !removed;
}

static BOOL replace_range(struct Child *c, unsigned lo, unsigned hi, LPCWSTR source, unsigned n,
                          BOOL undoable, BOOL typing)
{
    unsigned keep = c->len - (hi - lo);
    if (!n && lo == hi) return FALSE;
    if (!edit_reserve(c, keep + n + 1)) {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        command(c, EN_ERRSPACE);
        return FALSE;
    }
    if (undoable) save_undo(c, lo, hi - lo, n, typing);
    else c->edit->undo_valid = c->edit->undo_typing = FALSE;
    if (lo + n != hi)
        memmove(c->text + lo + n, c->text + hi, (c->len + 1u - hi) * sizeof(*c->text));
    for (unsigned i = 0; i < n; ++i) {
        WCHAR w = source[i];
        if ((c->style & ES_UPPERCASE) && w >= L'a' && w <= L'z') w -= L'a' - L'A';
        if ((c->style & ES_LOWERCASE) && w >= L'A' && w <= L'Z') w += L'a' - L'A';
        c->text[lo + i] = w;
    }
    c->len = keep + n;
    c->anchor = c->caret = lo + n;
    c->modified = TRUE;
    c->edit->preferred = UINT_MAX;
    c->edit->layout_from = min_u(c->edit->layout_from, lo);
    c->edit->wrap_end = FALSE;
    c->edit->position_caret = TRUE;
    AppInvalidate();
    edit_changed(c);
    return TRUE;
}

static void replace_selection(struct Child *c, LPCWSTR source, unsigned n, BOOL undoable, BOOL typing)
{
    unsigned lo = min_u(c->anchor, c->caret), hi = max_u(c->anchor, c->caret);
    unsigned keep = c->len - (hi - lo);
    unsigned limit = c->limit - min_u(c->limit, keep);
    if (n > limit) {
        HWND hwnd = c->hwnd;
        command(c, EN_MAXTEXT);
        if (!child(hwnd)) return;
        lo = min_u(c->anchor, c->caret);
        hi = max_u(c->anchor, c->caret);
        keep = c->len - (hi - lo);
        n = min_u(n, c->limit - min_u(c->limit, keep));
        if (n && pair(source[n - 1], source[n])) --n;
        if (!n) return;
    }
    replace_range(c, lo, hi, source, n, undoable, typing);
}

static BOOL edit_undo(struct Child *c)
{
    struct EditState *e = c->edit;
    if (!e->undo_valid || (c->style & ES_READONLY)) return FALSE;
    unsigned at = e->undo_at, inserted = e->undo_inserted;
    unsigned n = e->undo_length;
    /* Keep the removed span detached until synchronous change callbacks finish. */
    WCHAR *old = e->undo;
    e->undo = NULL;
    e->undo_capacity = 0;
    BOOL ok = replace_range(c, at, at + inserted, old, n, TRUE, FALSE);
    dispose(old);
    return ok;
}

static unsigned edit_margin(const struct Child *c, const struct EditLine *line)
{
    RECT r = edit_area(c);
    if (r.right <= r.left || line->columns > (unsigned)(r.right - r.left) / c->cell || c->first) return 0;
    unsigned gap = r.right - r.left - line->columns * c->cell;
    if (c->style & ES_RIGHT) return gap;
    if (c->style & ES_CENTER) return gap / 2;
    return 0;
}

static unsigned edit_index(struct Child *c, int x, int y, BOOL *wrap_end)
{
    if (!layout_edit(c)) return c->caret;
    struct EditState *e = c->edit;
    RECT r = edit_area(c);
    int row = 0;
    if (multiline(c)) row = y < r.top ? -1 : (y - r.top) / (int)e->row_height;
    unsigned line_no = row < 0 ? (e->top ? e->top - 1 : 0) : min_u(e->line_count - 1, e->top + row);
    const struct EditLine *line = &e->lines[line_no];
    int rel = x - r.left - (int)edit_margin(c, line);
    unsigned col = c->first;
    if (rel >= 0) col += ((unsigned)rel + c->cell / 2) / c->cell;
    else if (col) --col;
    unsigned at = line_index(c, line, col);
    if (wrap_end) *wrap_end = at == line->end && line->end == line->next && at < c->len;
    return at;
}

static BOOL word_char(WCHAR ch)
{
    return (ch >= L'a' && ch <= L'z') || (ch >= L'A' && ch <= L'Z') ||
           (ch >= L'0' && ch <= L'9') || ch == L'_' || ch >= 0x80;
}

static unsigned edit_word(const struct Child *c, unsigned pos, BOOL right)
{
    if (right) {
        while (pos < c->len && word_char(c->text[pos])) pos = right_char(c, pos);
        while (pos < c->len && !word_char(c->text[pos])) pos = right_char(c, pos);
    } else {
        while (pos && !word_char(c->text[left_char(c, pos)])) pos = left_char(c, pos);
        while (pos && word_char(c->text[left_char(c, pos)])) pos = left_char(c, pos);
    }
    return pos;
}

static void edit_clear(struct Child *c)
{
    if (!(c->style & ES_READONLY)) replace_selection(c, NULL, 0, TRUE, FALSE);
}

static BOOL edit_copy(struct Child *c)
{
    unsigned lo = min_u(c->anchor, c->caret), hi = max_u(c->anchor, c->caret);
    if (lo == hi || (c->style & ES_PASSWORD) || hi - lo >= 32768 || !OpenClipboard(AppWindow())) return FALSE;
    HGLOBAL h = GlobalAlloc(GMEM_MOVEABLE, (hi - lo + 1u) * sizeof(WCHAR));
    LPWSTR text = h ? GlobalLock(h) : NULL;
    BOOL ok = FALSE;
    if (text) {
        memcpy(text, c->text + lo, (hi - lo) * sizeof(WCHAR));
        text[hi - lo] = 0;
        GlobalUnlock(h);
        ok = EmptyClipboard() && SetClipboardData(CF_UNICODETEXT, h) != NULL;
    }
    if (h && !ok) GlobalFree(h);
    CloseClipboard();
    return ok;
}

static void edit_paste(struct Child *c)
{
    if ((c->style & ES_READONLY) || !OpenClipboard(AppWindow())) return;
    HGLOBAL h = GetClipboardData(CF_UNICODETEXT);
    LPCWSTR text = h ? GlobalLock(h) : NULL;
    if (text) {
        unsigned n = text_length(text, (unsigned)(GlobalSize(h) / sizeof(WCHAR)));
        if (!multiline(c)) {
            unsigned stop = 0;
            while (stop < n && text[stop] != L'\r' && text[stop] != L'\n') ++stop;
            n = stop;
        }
        replace_selection(c, text, n, TRUE, FALSE);
        GlobalUnlock(h);
    }
    CloseClipboard();
}

static void edit_key(struct Child *c, WPARAM wp)
{
    struct EditState *e = c->edit;
    unsigned pos = c->caret;
    BOOL vertical = FALSE, wrap_end = FALSE;
    if (children.control) switch (wp) {
    case 'A': select_text(c, 0, c->len); e->position_caret = TRUE; return;
    case 'C': edit_copy(c); return;
    case 'X': if (!(c->style & ES_READONLY) && edit_copy(c)) edit_clear(c); return;
    case 'V': edit_paste(c); return;
    case 'Z': edit_undo(c); return;
    }
    switch (wp) {
    case VK_LEFT:
        pos = !children.shift && c->anchor != pos ? min_u(c->anchor, pos) :
              children.control ? edit_word(c, pos, FALSE) : left_char(c, pos);
        break;
    case VK_RIGHT:
        pos = !children.shift && c->anchor != pos ? max_u(c->anchor, pos) :
              children.control ? edit_word(c, pos, TRUE) : right_char(c, pos);
        break;
    case VK_HOME:
    case VK_END:
        if (children.control || !multiline(c)) pos = wp == VK_HOME ? 0 : c->len;
        else if (layout_edit(c)) {
            const struct EditLine *line = &e->lines[caret_row(c)];
            pos = wp == VK_HOME ? line->start : line->end;
            wrap_end = wp == VK_END && line->end == line->next && pos < c->len;
        }
        break;
    case VK_UP:
    case VK_DOWN:
    case VK_PRIOR:
    case VK_NEXT:
        if (!multiline(c) || !layout_edit(c)) return;
        unsigned row = caret_row(c), distance = wp == VK_PRIOR || wp == VK_NEXT ? edit_rows(c) : 1;
        if (e->preferred == UINT_MAX) e->preferred = line_column(c, &e->lines[row], pos);
        if (wp == VK_UP || wp == VK_PRIOR) row = row > distance ? row - distance : 0;
        else row = min_u(e->line_count - 1, row + distance);
        pos = line_index(c, &e->lines[row], e->preferred);
        wrap_end = pos == e->lines[row].end && e->lines[row].end == e->lines[row].next && pos < c->len;
        vertical = TRUE;
        break;
    case VK_DELETE:
        if (!(c->style & ES_READONLY)) {
            if (pos == c->anchor) c->anchor = children.control ? edit_word(c, pos, TRUE) : right_char(c, pos);
            edit_clear(c);
        }
        return;
    default: return;
    }
    select_text(c, children.shift ? c->anchor : pos, pos);
    e->wrap_end = wrap_end;
    if (!vertical) e->preferred = UINT_MAX;
    e->position_caret = TRUE;
    AppInvalidate();
}

static void edit_scroll(struct Child *c, BOOL vert, int delta)
{
    if (!layout_edit(c)) return;
    struct EditState *e = c->edit;
    e->position_caret = FALSE;
    unsigned previous = vert ? e->top : c->first;
    unsigned max = vert ? end_top(c) : edit_end_left(c);
    int64_t dest = (int64_t)previous + delta;
    unsigned next = dest < 0 ? 0 : dest > max ? max : (unsigned)dest;
    if (next == previous) return;
    if (vert) e->top = next;
    else c->first = next;
    AppInvalidate();
    command(c, vert ? EN_VSCROLL : EN_HSCROLL);
}

static void edit_scroll_message(struct Child *c, BOOL vert, WPARAM wp)
{
    unsigned amount = vert ? edit_rows(c) : edit_cols(c);
    unsigned at = vert ? c->edit->top : c->first;
    int delta;
    switch (LOWORD(wp)) {
    case SB_LINEUP: delta = -1; break;
    case SB_LINEDOWN: delta = 1; break;
    case SB_PAGEUP: delta = -(int)amount; break;
    case SB_PAGEDOWN: delta = amount; break;
    case SB_TOP: delta = INT_MIN; break;
    case SB_BOTTOM: delta = INT_MAX; break;
    case SB_THUMBTRACK: case SB_THUMBPOSITION: delta = HIWORD(wp) - (int)at; break;
    default: return;
    }
    edit_scroll(c, vert, delta);
}

static BOOL rich_format(struct Child *c, const CHARFORMATW *format)
{
    if (!format || format->cbSize < sizeof(CHARFORMATW)) return FALSE;
    struct EditState *e = c->edit;
    CHARFORMATW next = e->format;
    if (format->dwMask & CFM_FACE) {
        memcpy(next.szFaceName, format->szFaceName, sizeof(next.szFaceName));
        next.szFaceName[LF_FACESIZE - 1] = 0;
        next.bCharSet = format->bCharSet;
        next.bPitchAndFamily = format->bPitchAndFamily;
    }
    if (format->dwMask & CFM_SIZE) next.yHeight = format->yHeight;
    int height = next.yHeight / 15;
    if (height < 1) height = 1;
    LOGFONTW font = {.lfHeight = -height, .lfWeight = FW_NORMAL,
                     .lfCharSet = next.bCharSet, .lfPitchAndFamily = next.bPitchAndFamily};
    memcpy(font.lfFaceName, next.szFaceName, sizeof(font.lfFaceName));
    HFONT created = CreateFontIndirectW(&font);
    if (!created) return FALSE;
    if (e->rich_font) DeleteObject(e->rich_font);
    e->rich_font = created;
    e->format = next;
    c->font = created;
    e->layout_from = 0;
    e->position_caret = TRUE;
    AppInvalidate();
    return TRUE;
}

static LRESULT edit_message(struct Child *c, UINT msg, WPARAM wp, LPARAM lp)
{
    HWND hwnd = c->hwnd;
    struct EditState *e = c->edit;
    switch (msg) {
    case WM_GETDLGCODE:
        return DLGC_WANTCHARS | DLGC_WANTARROWS | DLGC_HASSETSEL |
               (multiline(c) && (c->style & ES_WANTRETURN) && lp &&
                ((const MSG *)lp)->wParam == VK_RETURN ? DLGC_WANTMESSAGE : 0);
    case EM_GETSEL: {
        unsigned lo = min_u(c->anchor, c->caret), hi = max_u(c->anchor, c->caret);
        if (wp) *(DWORD *)wp = lo;
        if (lp) *(DWORD *)lp = hi;
        return hi > 0xffff ? -1 : MAKELONG(lo, hi);
    }
    case EM_SETSEL: select_text(c, (unsigned)wp, (unsigned)lp); break;
    case EM_SETREADONLY:
        if (wp) c->style |= ES_READONLY;
        else c->style &= ~ES_READONLY;
        AppInvalidate();
        return TRUE;
    case EM_LIMITTEXT: {
        unsigned max = multiline(c) ? EditLimit : TextCapacity - 1;
        c->limit = wp && wp < max ? (unsigned)wp : max;
        break;
    }
    case EM_GETLIMITTEXT: return c->limit;
    case EM_GETMODIFY: return c->modified;
    case EM_SETMODIFY: c->modified = !!wp; break;
    case EM_GETLINECOUNT: return layout_edit(c) ? e->line_count : 0;
    case EM_GETFIRSTVISIBLELINE: edit_view(c); return multiline(c) ? e->top : c->first;
    case EM_LINEFROMCHAR:
        return layout_edit(c) ? line_number(e, (INT)wp < 0 ? min_u(c->caret, c->anchor) : min_u(wp, c->len)) : 0;
    case EM_LINEINDEX: {
        if (!layout_edit(c)) return -1;
        unsigned row = (INT)wp == -1 ? caret_row(c) : (unsigned)wp;
        return row < e->line_count ? (LRESULT)e->lines[row].start : -1;
    }
    case EM_LINELENGTH: {
        if (!layout_edit(c)) return 0;
        if ((INT)wp == -1) {
            unsigned lo = min_u(c->anchor, c->caret), hi = max_u(c->anchor, c->caret);
            const struct EditLine *first = &e->lines[line_number(e, lo)], *last = &e->lines[line_number(e, hi)];
            return min_u(lo, first->end) - first->start + last->end - min_u(hi, last->end);
        }
        const struct EditLine *line = &e->lines[line_number(e, min_u(wp, c->len))];
        return line->end - line->start;
    }
    case EM_GETLINE: {
        if (!lp || !layout_edit(c)) return 0;
        if (c->kind == Edit && !multiline(c)) wp = 0;
        if (wp >= e->line_count) return 0;
        const struct EditLine *line = &e->lines[wp];
        if (c->kind == Edit) return RosEditGetLine(c->text + line->start, line->end - line->start, (LPWSTR)lp);
        unsigned n = min_u(*(const WORD *)lp, line->end - line->start);
        if (n) memcpy((void *)lp, c->text + line->start, n * sizeof(WCHAR));
        return n;
    }
    case EM_GETRECT: if (lp) *(RECT *)lp = edit_area(c); break;
    case EM_CHARFROMPOS: {
        unsigned index = edit_index(c, (short)LOWORD(lp), (short)HIWORD(lp), NULL);
        return layout_edit(c) ? MAKELONG(index, line_number(e, index)) : -1;
    }
    case EM_POSFROMCHAR: {
        if (wp >= c->len || !layout_edit(c)) return -1;
        unsigned row = line_number(e, wp);
        const struct EditLine *line = &e->lines[row];
        RECT r = edit_area(c);
        int y = multiline(c) ? r.top + ((int)row - (int)e->top) * (int)e->row_height :
                                 r.top + (r.bottom - r.top - (int)e->row_height) / 2;
        int x = r.left + edit_margin(c, line) + ((int)line_column(c, line, wp) - (int)c->first) * (int)c->cell;
        return MAKELONG(x, y);
    }
    case EM_LINESCROLL:
        if (!multiline(c)) return FALSE;
        edit_scroll(c, TRUE, (INT)lp);
        if (child(hwnd) && (c->style & (ES_AUTOHSCROLL | WS_HSCROLL))) edit_scroll(c, FALSE, (INT)wp);
        return TRUE;
    case EM_SCROLL: edit_scroll_message(c, TRUE, wp); return TRUE;
    case EM_SCROLLCARET: e->position_caret = TRUE; edit_view(c); AppInvalidate(); break;
    case EM_REPLACESEL:
        if (!lp || !IS_INTRESOURCE(lp))
            replace_selection(c, (LPCWSTR)lp, text_length((LPCWSTR)lp, c->limit + 1u), !!wp, FALSE);
        break;
    case EM_GETHANDLE: return (LRESULT)e->storage;
    case EM_SETHANDLE: {
        if (!multiline(c) || !wp || (HLOCAL)wp == e->storage) break;
        SIZE_T capacity = LocalSize((HLOCAL)wp) / sizeof(WCHAR);
        if (!capacity || capacity > EditLimit + 1u) { SetLastError(ERROR_INVALID_HANDLE); break; }
        WCHAR *text = LocalLock((HLOCAL)wp);
        if (!text) { SetLastError(ERROR_INVALID_HANDLE); break; }
        unsigned len = text_length(text, (unsigned)capacity);
        if (len == capacity) {
            LocalUnlock((HLOCAL)wp);
            SetLastError(ERROR_INVALID_DATA);
            break;
        }
        LocalUnlock(e->storage); /* the caller owns and frees the previous handle */
        e->storage = (HLOCAL)wp;
        e->capacity = (unsigned)capacity;
        c->text = text;
        c->len = len;
        reset_edit(c);
        AppInvalidate();
        break;
    }
    case EM_CANUNDO: return e->undo_valid;
    case EM_EMPTYUNDOBUFFER: e->undo_valid = e->undo_typing = FALSE; break;
    case WM_UNDO: case EM_UNDO: return edit_undo(c);
    case WM_COPY: edit_copy(c); break;
    case WM_CUT: if (!(c->style & ES_READONLY) && edit_copy(c)) edit_clear(c); break;
    case WM_PASTE: edit_paste(c); break;
    case WM_CLEAR: edit_clear(c); break;
    case WM_VSCROLL: case WM_HSCROLL: if (multiline(c)) edit_scroll_message(c, msg == WM_VSCROLL, wp); break;
    case WM_MOUSEWHEEL: if (multiline(c)) edit_scroll(c, TRUE, -3 * (short)HIWORD(wp) / WHEEL_DELTA); break;
    case WM_SETFOCUS:
    case WM_KILLFOCUS:
        c->focused = msg == WM_SETFOCUS;
        if (!c->focused) cancel_capture(c);
        AppInvalidate();
        command(c, c->focused ? EN_SETFOCUS : EN_KILLFOCUS);
        break;
    case WM_LBUTTONDOWN:
    case WM_LBUTTONDBLCLK:
        if (c->style & WS_DISABLED) break;
        SetFocus(hwnd);
        if (child(hwnd) && GetFocus() == hwnd) {
            BOOL wrap_end = FALSE;
            unsigned at = edit_index(c, (short)LOWORD(lp), (short)HIWORD(lp), &wrap_end);
            capture(c);
            c->clicking = msg == WM_LBUTTONDBLCLK;
            if (c->clicking) {
                unsigned start = at, end = at;
                while (start && word_char(c->text[left_char(c, start)])) start = left_char(c, start);
                while (end < c->len && word_char(c->text[end])) end = right_char(c, end);
                select_text(c, start, end);
            } else {
                select_text(c, wp & MK_SHIFT ? c->anchor : at, at);
                e->wrap_end = wrap_end;
            }
            e->preferred = UINT_MAX;
            e->position_caret = TRUE;
        }
        break;
    case WM_MOUSEMOVE:
    case WM_LBUTTONUP:
        if (children.capture == c) {
            if (!c->clicking || msg == WM_MOUSEMOVE) {
                c->clicking = FALSE;
                edit_view(c);
                BOOL wrap_end = FALSE;
                unsigned at = edit_index(c, (short)LOWORD(lp), (short)HIWORD(lp), &wrap_end);
                select_text(c, c->anchor, at);
                e->wrap_end = wrap_end;
                e->position_caret = TRUE;
            }
            if (msg == WM_LBUTTONUP) cancel_capture(c);
        }
        break;
    case WM_CANCELMODE:
    case WM_CAPTURECHANGED: cancel_capture(c); break;
    case WM_KEYDOWN: if (!(c->style & WS_DISABLED)) edit_key(c, wp); break;
    case WM_CHAR: {
        if (c->style & (ES_READONLY | WS_DISABLED)) break;
        WCHAR ch = (WCHAR)wp;
        if (ch == VK_BACK) {
            if (c->caret == c->anchor) c->anchor = left_char(c, c->caret);
            edit_clear(c);
        } else if (multiline(c) && (ch == L'\r' || ch == L'\n')) {
            replace_selection(c, L"\r\n", 2, TRUE, FALSE);
        } else if ((multiline(c) && ch == L'\t') ||
                   (ch >= L' ' && ch != 127 && (!(c->style & ES_NUMBER) || (ch >= L'0' && ch <= L'9')))) {
            replace_selection(c, &ch, 1, TRUE, TRUE);
        }
        break;
    }
    case EM_GETEVENTMASK: if (c->kind == RichEdit) return e->event_mask; break;
    case EM_SETEVENTMASK:
        if (c->kind == RichEdit) {
            DWORD previous = e->event_mask;
            e->event_mask = (DWORD)lp;
            return previous;
        }
        break;
    case EM_GETCHARFORMAT:
        if (c->kind == RichEdit && lp && ((CHARFORMATW *)lp)->cbSize >= sizeof(CHARFORMATW)) {
            CHARFORMATW *out = (CHARFORMATW *)lp;
            UINT size = out->cbSize;
            *out = e->format;
            out->cbSize = size;
            return out->dwMask;
        }
        break;
    case EM_SETCHARFORMAT: if (c->kind == RichEdit) return rich_format(c, (const CHARFORMATW *)lp); break;
    }
    return 0;
}

static void size_status(struct Child *c)
{
    RECT parent;
    if (!GetClientRect(c->parent, &parent)) return;
    int height = min_u(StatusHeight, parent.bottom);
    int y = (c->style & CCS_TOP) == CCS_TOP && (c->style & CCS_BOTTOM) != CCS_BOTTOM ? 0 : parent.bottom - height;
    c->rect = (RECT){0, y, parent.right, y + height};
    AppInvalidate();
}

static struct StatusPart *status_part(struct StatusState *s, unsigned part)
{
    if (part == SB_SIMPLEID) return &s->simple_part;
    return part < s->count ? &s->parts[part] : NULL;
}

static BOOL status_text(struct StatusPart *part, LPCWSTR text, WORD type)
{
    if (!part || (type & SBT_OWNERDRAW) || (text && IS_INTRESOURCE(text))) return FALSE;
    unsigned len = text_length(text, TextCapacity);
    if (len == TextCapacity) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return FALSE; }
    // A sibling can set the status text from WM_PAINT. Reinvalidating the
    // shared surface for an unchanged part would starve input indefinitely.
    if (part->type == type) {
        if (!len && !part->text) return TRUE;
        if (len && part->text) {
            unsigned i = 0;
            while (i < len && part->text[i] == text[i]) ++i;
            if (i == len && !part->text[i]) return TRUE;
        }
    }
    WCHAR *next = NULL;
    if (len) {
        next = allocate((len + 1u) * sizeof(*next));
        if (!next) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return FALSE; }
        memcpy(next, text, (len + 1u) * sizeof(*next));
    }
    dispose(part->text);
    part->text = next;
    part->type = type;
    AppInvalidate();
    return TRUE;
}

static LRESULT status_message(struct Child *c, UINT msg, WPARAM wp, LPARAM lp)
{
    struct StatusState *s = c->status;
    switch (msg) {
    case WM_SIZE: size_status(c); break;
    case WM_GETDLGCODE: return DLGC_STATIC;
    case SB_SIMPLE: s->simple = !!wp; AppInvalidate(); return TRUE;
    case SB_ISSIMPLE: return s->simple;
    case SB_SETPARTS: {
        if (!wp || wp > StatusParts || !lp) return FALSE;
        for (unsigned i = wp; i < s->count; ++i) {
            dispose(s->parts[i].text);
            s->parts[i] = (struct StatusPart){0};
        }
        s->count = wp;
        for (unsigned i = 0; i < s->count; ++i) s->parts[i].right = ((const int *)lp)[i];
        AppInvalidate();
        return TRUE;
    }
    case SB_GETPARTS:
        if (lp) for (unsigned i = 0; i < s->count && i < wp; ++i)
            ((int *)lp)[i] = s->parts[i].right;
        return s->count;
    case SB_SETTEXTW:
        return status_text(status_part(s, LOBYTE(LOWORD(wp))), (LPCWSTR)lp, LOWORD(wp) & 0xff00);
    case SB_GETTEXTW:
    case SB_GETTEXTLENGTHW: {
        struct StatusPart *part = status_part(s, (unsigned)wp);
        if (!part) return 0;
        unsigned n = text_length(part->text, TextCapacity);
        if (msg == SB_GETTEXTW && lp) {
            if (n) memcpy((WCHAR *)lp, part->text, n * sizeof(WCHAR));
            ((WCHAR *)lp)[n] = 0;
        }
        return MAKELONG(n, part->type);
    }
    }
    return 0;
}

static int compare_text(LPCWSTR a, LPCWSTR b)
{
    for (;;) {
        WCHAR x = *a++, y = *b++;
        if (x >= L'A' && x <= L'Z') x += L'a' - L'A';
        if (y >= L'A' && y <= L'Z') y += L'a' - L'A';
        if (x != y || !x) return (int)x - (int)y;
    }
}

static LPCWSTR combo_text(const struct Child *c)
{
    return c->combo->selected >= 0 ? c->combo->items[c->combo->selected]->text : L"";
}

static int combo_insert(struct Child *c, WPARAM index, LPCWSTR text, BOOL sorted)
{
    struct ComboState *s = c->combo;
    if (!text || IS_INTRESOURCE(text)) return CB_ERR;
    unsigned n = text_length(text, TextCapacity);
    if (n == TextCapacity || s->count == INT_MAX) return CB_ERRSPACE;
    unsigned at = index < s->count ? (unsigned)index : s->count;
    if (sorted && (c->style & CBS_SORT)) {
        unsigned lo = 0, hi = s->count;
        while (lo < hi) {
            unsigned mid = lo + (hi - lo) / 2;
            if (compare_text(s->items[mid]->text, text) <= 0) lo = mid + 1;
            else hi = mid;
        }
        at = lo;
    }
    if (s->count == s->capacity) {
        unsigned capacity = s->capacity ? s->capacity * 2 : 8;
        void *p = resize(s->items, (size_t)capacity * sizeof(*s->items));
        if (!p) return CB_ERRSPACE;
        s->capacity = capacity;
        s->items = p;
    }
    struct ComboItem *item = allocate(sizeof(*item) + (n + 1u) * sizeof(WCHAR));
    if (!item) return CB_ERRSPACE;
    memcpy(item->text, text, (n + 1u) * sizeof(WCHAR));
    if (at < s->count) memmove(s->items + at + 1, s->items + at, (s->count - at) * sizeof(*s->items));
    s->items[at] = item;
    ++s->count;
    if (s->selected >= (int)at) ++s->selected;
    if (s->pending >= (int)at) ++s->pending;
    AppInvalidate();
    return at;
}

static void combo_font(struct Child *c, HFONT font)
{
    struct ComboState *s = c->combo;
    LOGFONTW log;
    if (!font || !AppGdiObjectFont(font, &log) || !log.lfHeight) return;
    int64_t height = log.lfHeight < 0 ? -(int64_t)log.lfHeight : log.lfHeight;
    s->row_height = (int)height;
    if ((c->style & 3) != CBS_SIMPLE) c->rect.bottom = c->rect.top + s->row_height + 3;
}

static RECT combo_popup(const struct Child *c)
{
    const struct ComboState *s = c->combo;
    RECT root;
    AppClientBounds(&root);
    RECT r = root_geometry(c);
    unsigned wanted = min_u(s->count, max_u(1, s->popup_height / s->row_height)) * s->row_height + 2;
    int below = r.bottom < root.bottom ? root.bottom - r.bottom : 0;
    int above = r.top > root.top ? r.top - root.top : 0;
    if ((unsigned)below >= wanted || below >= above) {
        r.top = r.bottom;
        r.bottom += min_u(wanted, below);
    } else {
        r.bottom = r.top;
        r.top -= min_u(wanted, above);
    }
    return r;
}

static void combo_show(struct Child *c, BOOL open)
{
    struct ComboState *s = c->combo;
    if (s->open == open) return;
    s->open = open;
    if (open) {
        s->pending = s->selected;
        s->first = s->selected >= 0 ? (unsigned)s->selected : 0;
    }
    AppInvalidate();
}

static void combo_select(struct Child *c, int at, BOOL notify)
{
    struct ComboState *s = c->combo;
    BOOL changed = at != s->selected;
    s->selected = at;
    s->pending = at;
    AppInvalidate();
    if (changed && notify) command(c, CBN_SELCHANGE);
}

static LRESULT combo_message(struct Child *c, UINT msg, WPARAM wp, LPARAM lp)
{
    struct ComboState *s = c->combo;
    HWND hwnd = c->hwnd;
    switch (msg) {
    case WM_GETDLGCODE: return DLGC_WANTARROWS | DLGC_WANTCHARS;
    case CB_ADDSTRING: return combo_insert(c, (WPARAM)-1, (LPCWSTR)lp, TRUE);
    case CB_INSERTSTRING: return combo_insert(c, wp, (LPCWSTR)lp, FALSE);
    case CB_DELETESTRING:
        if (wp >= s->count) return CB_ERR;
        dispose(s->items[wp]);
        --s->count;
        if (wp < s->count) memmove(s->items + wp, s->items + wp + 1, (s->count - wp) * sizeof(*s->items));
        if (s->selected == (int)wp) s->selected = CB_ERR;
        else if (s->selected > (int)wp) --s->selected;
        s->pending = s->selected;
        AppInvalidate();
        return s->count;
    case CB_RESETCONTENT:
        for (unsigned i = 0; i < s->count; ++i) dispose(s->items[i]);
        s->count = s->first = 0;
        s->selected = s->pending = CB_ERR;
        AppInvalidate();
        return 0;
    case CB_FINDSTRINGEXACT: {
        if (!lp || IS_INTRESOURCE(lp) || !s->count) return CB_ERR;
        unsigned i = wp < s->count ? ((unsigned)wp + 1) % s->count : 0;
        for (unsigned n = 0; n < s->count; ++n) {
            if (!compare_text(s->items[i]->text, (LPCWSTR)lp)) return i;
            if (++i == s->count) i = 0;
        }
        return CB_ERR;
    }
    case CB_GETCOUNT: return s->count;
    case CB_GETCURSEL: return s->selected;
    case CB_SETCURSEL:
        if (wp >= s->count && (INT)wp != -1) return CB_ERR;
        combo_select(c, (int)wp, FALSE);
        return s->selected;
    case CB_SETITEMDATA:
        if (wp >= s->count) return CB_ERR;
        s->items[wp]->data = lp;
        return 0;
    case CB_GETITEMDATA: return wp < s->count ? s->items[wp]->data : CB_ERR;
    case CB_GETLBTEXTLEN: return wp < s->count ? (LRESULT)text_length(s->items[wp]->text, TextCapacity) : CB_ERR;
    case CB_GETLBTEXT: {
        if (!lp || wp >= s->count) return CB_ERR;
        unsigned n = text_length(s->items[wp]->text, TextCapacity);
        memcpy((void *)lp, s->items[wp]->text, (n + 1u) * sizeof(WCHAR));
        return n;
    }
    case CB_SHOWDROPDOWN: combo_show(c, !!wp); return TRUE;
    case CB_GETDROPPEDSTATE: return s->open;
    case WM_SETFOCUS: c->focused = TRUE; AppInvalidate(); command(c, CBN_SETFOCUS); break;
    case WM_KILLFOCUS:
        c->focused = FALSE;
        combo_show(c, FALSE);
        AppInvalidate();
        command(c, CBN_KILLFOCUS);
        break;
    case WM_LBUTTONDOWN:
        if (!(c->style & WS_DISABLED)) {
            SetFocus(hwnd);
            if (child(hwnd) && GetFocus() == hwnd) combo_show(c, !s->open);
        }
        break;
    case WM_KEYDOWN: {
        int at = s->open ? s->pending : s->selected;
        switch (wp) {
        case VK_F4: combo_show(c, !s->open); return 0;
        case VK_ESCAPE: combo_show(c, FALSE); return 0;
        case VK_RETURN:
            if (s->open) {
                combo_show(c, FALSE);
                if (at >= 0) combo_select(c, at, TRUE);
            }
            return 0;
        case VK_HOME: at = 0; break;
        case VK_END: at = (int)s->count - 1; break;
        case VK_UP: if (at > 0) --at; break;
        case VK_DOWN: if (at < (int)s->count - 1) ++at; break;
        default: return 0;
        }
        if (at < 0 || (unsigned)at >= s->count) return 0;
        if (s->open) {
            s->pending = at;
            RECT r = combo_popup(c);
            unsigned rows = r.bottom - r.top > 2 ? max_u(1, (r.bottom - r.top - 2) / s->row_height) : 1;
            if ((unsigned)at < s->first) s->first = at;
            else if ((unsigned)at - s->first >= rows) s->first = at - rows + 1;
            AppInvalidate();
        } else combo_select(c, at, TRUE);
        break;
    }
    case WM_CHAR: {
        WCHAR ch = (WCHAR)wp;
        if (ch >= L'A' && ch <= L'Z') ch += L'a' - L'A';
        if (ch < L' ' || !s->count) break;
        unsigned at = s->selected < 0 ? 0 : ((unsigned)s->selected + 1) % s->count;
        for (unsigned n = 0; n < s->count; ++n) {
            WCHAR first = s->items[at]->text[0];
            if (first >= L'A' && first <= L'Z') first += L'a' - L'A';
            if (first == ch) {
                if (s->open) { s->pending = at; s->first = at; AppInvalidate(); }
                else combo_select(c, at, TRUE);
                break;
            }
            if (++at == s->count) at = 0;
        }
        break;
    }
    }
    return 0;
}

static LRESULT CALLBACK control_proc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    struct Child *c = child(hwnd);
    if (!c) return 0;
    switch (msg) {
    case WM_SETTEXT: {
        LPCWSTR from = (LPCWSTR)lp;
        if (from && IS_INTRESOURCE(from)) return FALSE;
        if (c->kind == Status) return status_text(status_part(c->status, c->status->simple ? SB_SIMPLEID : 0), from, 0);
        if (c->kind == Combo) return FALSE;
        unsigned capacity = is_edit(c) && multiline(c) ? EditLimit + 1u : TextCapacity;
        unsigned n = text_length(from, capacity);
        if (n == capacity || (is_edit(c) && !edit_reserve(c, n + 1))) {
            SetLastError(ERROR_NOT_ENOUGH_MEMORY);
            return FALSE;
        }
        if (n) memmove(c->text, from, n * sizeof *from);
        c->text[n] = 0;
        c->len = n;
        if (is_edit(c)) reset_edit(c);
        AppInvalidate();
        if (is_edit(c) && !multiline(c)) edit_changed(c);
        return TRUE;
    }
    case WM_GETTEXT: {
        if (!wp || !lp) return 0;
        LPCWSTR source = c->text;
        if (c->kind == Combo) source = combo_text(c);
        else if (c->kind == Status) source = status_part(c->status, c->status->simple ? SB_SIMPLEID : 0)->text;
        unsigned n = c->kind == Combo || c->kind == Status ? text_length(source, TextCapacity) : c->len;
        if (wp <= n) n = (unsigned)wp - 1;
        if (n) memmove((LPWSTR)lp, source, n * sizeof(WCHAR));
        ((LPWSTR)lp)[n] = 0;
        return n;
    }
    case WM_GETTEXTLENGTH:
        if (c->kind == Combo) return text_length(combo_text(c), TextCapacity);
        if (c->kind == Status) return text_length(status_part(c->status, c->status->simple ? SB_SIMPLEID : 0)->text, TextCapacity);
        return c->len;
    case WM_SETFONT:
        c->font = (HFONT)wp;
        if (is_edit(c)) {
            c->edit->layout_from = 0;
            c->edit->position_caret = TRUE;
        } else if (c->kind == Combo) combo_font(c, c->font);
        if (lp) AppInvalidate();
        return 0;
    case WM_GETFONT: return (LRESULT)c->font;
    case WM_CLOSE: AppChildDestroy(hwnd); return 0;
    }
    if (c->kind == Button) return button_message(c, msg, wp, lp);
    if (is_edit(c)) return edit_message(c, msg, wp, lp);
    if (c->kind == Combo) return combo_message(c, msg, wp, lp);
    if (c->kind == Status) return status_message(c, msg, wp, lp);
    if (msg == WM_GETDLGCODE) return DLGC_STATIC;
    if ((c->style & (SS_NOTIFY | WS_DISABLED)) == SS_NOTIFY) {
        if (msg == WM_LBUTTONDOWN) command(c, STN_CLICKED);
        if (msg == WM_LBUTTONDBLCLK) command(c, STN_DBLCLK);
    }
    return 0;
}

struct ScrollGeometry {
    RECT rect;
    int start, end, arrow, thumb, thumb_size;
};

static struct ScrollGeometry scroll_geometry(const struct Child *c, RECT r, BOOL vert)
{
    RECT client = client_geometry(c, r);
    RECT bar = vert ? (RECT){client.right, r.top, r.right, client.bottom} :
                      (RECT){r.left, client.bottom, client.right, r.bottom};
    int start = vert ? bar.top : bar.left, end = vert ? bar.bottom : bar.right;
    int arrow = min_u(ScrollWidth, (end - start) / 2);
    int track = end - start - 2 * arrow;
    const struct ChildScroll *s = vert ? &c->vscroll : &c->hscroll;
    int64_t range = (int64_t)s->max - s->min;
    int thumb_size = range ? min_u(track, ScrollWidth) : track;
    int thumb = start + arrow;
    if (range) thumb += ((int64_t)s->pos - s->min) * (track - thumb_size) / range;
    return (struct ScrollGeometry){bar, start, end, arrow, thumb, thumb_size};
}

static void scrollbar_input(struct Child *c, RECT r, BOOL vert, UINT msg, int at)
{
    struct ScrollGeometry g = scroll_geometry(c, r, vert);
    struct ChildScroll *s = vert ? &c->vscroll : &c->hscroll;
    UINT code;
    int pos = 0;
    if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONDBLCLK) {
        if (at < g.start + g.arrow) code = SB_LINEUP;
        else if (at >= g.end - g.arrow) code = SB_LINEDOWN;
        else if (at < g.thumb) code = SB_PAGEUP;
        else if (at >= g.thumb + g.thumb_size) code = SB_PAGEDOWN;
        else {
            if (s->max == s->min) return;
            capture(c);
            children.scrolling = TRUE;
            children.scroll_grab = at - g.thumb;
            children.scroll_bar = vert ? SB_VERT : SB_HORZ;
            return;
        }
    } else {
        if (msg == WM_LBUTTONUP) { cancel_capture(c); return; }
        if (msg != WM_MOUSEMOVE) return;
        int track = g.end - g.start - 2 * g.arrow - g.thumb_size;
        if (track <= 0) return;
        int pixel = at - children.scroll_grab - g.start - g.arrow;
        pixel = pixel < 0 ? 0 : pixel > track ? track : pixel;
        pos = s->min + ((int64_t)s->max - s->min) * pixel / track;
        code = SB_THUMBTRACK;
        if (is_edit(c)) {
            edit_scroll(c, vert, pos - (s->pos));
            return;
        }
    }
    SendMessageW(c->hwnd, vert ? WM_VSCROLL : WM_HSCROLL, MAKEWPARAM(code, pos), 0);
}

BOOL AppChildInput(UINT msg, WPARAM wp, LPARAM lp)
{
    if (msg == WM_KILLFOCUS && !children.suspended) {
        HWND old = GetFocus();
        children.suspended = TRUE;
        if (children.capture) cancel_capture(children.capture);
        children.shift = children.control = FALSE;
        if (child(old)) focus_message(old, msg, (HWND)wp);
    } else if (msg == WM_SETFOCUS && children.suspended) {
        children.suspended = FALSE;
        HWND w = GetFocus();
        if (child(w)) focus_message(w, msg, (HWND)wp);
    }
    if (msg == WM_CANCELMODE || msg == WM_CAPTURECHANGED) {
        if (children.capture) cancel_capture(children.capture);
        return FALSE;
    }
    if (msg == WM_KEYDOWN || msg == WM_KEYUP || msg == WM_CHAR) {
        if (msg != WM_CHAR) {
            if (wp == VK_SHIFT || wp == VK_LSHIFT || wp == VK_RSHIFT) children.shift = msg == WM_KEYDOWN;
            if (wp == VK_CONTROL || wp == VK_LCONTROL || wp == VK_RCONTROL) children.control = msg == WM_KEYDOWN;
        }
        struct Child *c = child(GetFocus());
        if (!c || !visible_child(c) || !IsWindowEnabled(c->hwnd)) return FALSE;
        BOOL handled = FALSE;
        if (is_edit(c)) {
            if (msg == WM_CHAR)
                handled = wp != VK_ESCAPE && (multiline(c) || (wp != L'\t' && wp != L'\r' && wp != L'\n'));
            else handled = wp == VK_DELETE || wp == VK_LEFT || wp == VK_RIGHT || wp == VK_HOME || wp == VK_END ||
                 (multiline(c) && (wp == VK_UP || wp == VK_DOWN || wp == VK_PRIOR || wp == VK_NEXT)) ||
                 (children.control && (wp == 'A' || wp == 'C' || wp == 'V' || wp == 'X' || wp == 'Z'));
        } else if (c->kind == Button) handled = wp == VK_SPACE;
        else if (c->kind == Custom || c->kind == Combo) handled = wp != VK_TAB;
        if (handled) SendMessageW(c->hwnd, msg, wp, lp);
        return handled;
    }
    if (msg != WM_MOUSEMOVE && msg != WM_LBUTTONDOWN && msg != WM_LBUTTONUP &&
        msg != WM_LBUTTONDBLCLK && msg != WM_MOUSEWHEEL) return FALSE;
    int x = (short)LOWORD(lp), y = (short)HIWORD(lp);
    struct Child *c = children.capture;
    if (!c) {
        struct Child *focus = child(GetFocus());
        if (focus && focus->kind == Combo && focus->combo->open) {
            RECT popup = combo_popup(focus);
            if (inside(&popup, x, y)) {
                struct ComboState *s = focus->combo;
                unsigned at = s->first + (y > popup.top ? (y - popup.top - 1) / s->row_height : 0);
                if (at < s->count && (msg == WM_MOUSEMOVE || msg == WM_LBUTTONDOWN)) {
                    if (msg == WM_MOUSEMOVE) { s->pending = at; AppInvalidate(); }
                    else {
                        combo_show(focus, FALSE);
                        combo_select(focus, at, TRUE);
                    }
                }
                return TRUE;
            }
            if (msg == WM_LBUTTONDOWN) {
                RECT box = root_geometry(focus);
                if (!inside(&box, x, y)) combo_show(focus, FALSE);
            }
        }
        for (c = children.tail; c; c = c->prev) {
            if (!accepts_pointer(c)) continue;
            RECT r = root_geometry(c), clip = parent_clip(c);
            r = clipped(r, &clip);
            if (inside(&r, x, y)) break;
        }
    }
    if (!c) return FALSE;
    RECT r = root_geometry(c);
    if (is_edit(c)) edit_view(c);
    if (children.scrolling) {
        BOOL vert = children.scroll_bar == SB_VERT;
        scrollbar_input(c, r, vert, msg, vert ? y : x);
        return TRUE;
    }
    RECT client = client_geometry(c, r);
    if (!children.capture && inside(&r, x, y) && !inside(&client, x, y) && msg != WM_MOUSEWHEEL) {
        BOOL vert = x >= client.right && y < client.bottom;
        if (vert || (x < client.right && y >= client.bottom))
            scrollbar_input(c, r, vert, msg, vert ? y : x);
        return TRUE;
    }
    if (msg == WM_MOUSEWHEEL && c->kind == Custom && has_vscroll(c)) {
        unsigned code = (short)HIWORD(wp) > 0 ? SB_LINEUP : SB_LINEDOWN;
        int delta = (short)HIWORD(wp);
        unsigned count = 3 * (delta < 0 ? -delta : delta) / WHEEL_DELTA;
        HWND hwnd = c->hwnd;
        while (count-- && child(hwnd)) SendMessageW(hwnd, WM_VSCROLL, code, 0);
        return TRUE;
    }
    if (children.shift) wp |= MK_SHIFT;
    if (msg == WM_LBUTTONDBLCLK && c->kind == Custom && !(c->class_style & CS_DBLCLKS)) msg = WM_LBUTTONDOWN;
    SendMessageW(c->hwnd, msg, wp, MAKELPARAM(x - r.left, y - r.top));
    return TRUE;
}

static RECT clipped(RECT r, const RECT *clip)
{
    if (r.left < clip->left) r.left = clip->left;
    if (r.top < clip->top) r.top = clip->top;
    if (r.right > clip->right) r.right = clip->right;
    if (r.bottom > clip->bottom) r.bottom = clip->bottom;
    return r;
}

static void fill(RECT r, const RECT *clip, unsigned color)
{
    r = clipped(r, clip);
    if (r.left < r.right && r.top < r.bottom)
        AppFill(AppOriginX() + r.left, AppOriginY() + r.top, r.right - r.left, r.bottom - r.top, color);
}

static RECT frame(RECT r, const RECT *clip, unsigned leading, unsigned trailing)
{
    fill((RECT){r.left, r.top, r.right, r.top + 1}, clip, leading);
    fill((RECT){r.left, r.top + 1, r.left + 1, r.bottom}, clip, leading);
    fill((RECT){r.right - 1, r.top + 1, r.right, r.bottom}, clip, trailing);
    fill((RECT){r.left + 1, r.bottom - 1, r.right, r.bottom}, clip, trailing);
    return (RECT){r.left + 1, r.top + 1, r.right - 1, r.bottom - 1};
}

static void label(HDC dc, const WCHAR *text, unsigned n, RECT r, UINT format)
{
    if (n && r.left < r.right && r.top < r.bottom)
        DrawTextW(dc, text, n, &r, DT_SINGLELINE | format);
}

static HDC control_paint_dc(const struct Child *c, HDC dc, RECT bounds, const RECT *clip)
{
    RECT visible = clipped(bounds, clip);
    if (visible.left >= visible.right || visible.top >= visible.bottom) return NULL;
    HDC local = AppGdiChildDC(dc, &bounds, &visible);
    if (local) {
        HFONT font = c->font ? c->font : children.font;
        if (font) SelectObject(local, font);
        SetBkMode(local, TRANSPARENT);
    }
    return local;
}

static void paint_button(struct Child *c, HDC dc, RECT r, const RECT *clip)
{
    UINT type = button_type(c);
    if (type == BS_GROUPBOX) {
        RECT box = r;
        box.top += CellHeight / 2;
        if (box.top < box.bottom) frame(box, clip, 0x808080, 0xffffff);
        if (c->len) {
            SIZE s;
            if (GetTextExtentPoint32W(dc, c->text, c->len, &s)) {
                RECT cap = {r.left + 4, r.top, r.left + 8 + s.cx, r.top + CellHeight};
                RECT space = clipped(r, clip);
                fill(cap, &space, 0xc0c0c0);
            }
            r.left += 6;
            label(dc, c->text, c->len, r, DT_TOP);
        }
        return;
    }
    if (type == BS_CHECKBOX || type == BS_AUTOCHECKBOX || type == BS_3STATE ||
        type == BS_AUTO3STATE || radio(type)) {
        int y = r.top + (r.bottom - r.top - 9) / 2;
        BOOL right = !!(c->style & BS_LEFTTEXT);
        int x = right ? r.right - 10 : r.left;
        RECT mark = {x, y, x+9, y+9};
        RECT space = clipped(r, clip);
        fill(frame(mark, &space, 0x555555, 0x808080), &space, c->pushed ? 0xd0d0d0 : 0xffffff);
        if (c->check) fill((RECT){x+2, y+2, x+7, y+7}, &space,
                           c->check == BST_INDETERMINATE ? 0x808080 : 0x202020);
        if (right) r.right -= 12;
        else r.left += 12;
        label(dc, c->text, c->len, r, DT_VCENTER | (right ? DT_RIGHT : DT_LEFT));
        return;
    }
    HDC local = control_paint_dc(c, dc, r, clip);
    if (!local) return;
    HWND hwnd = c->hwnd;
    SendMessageW(c->parent, WM_CTLCOLORBTN, (WPARAM)local, (LPARAM)hwnd);
    if (child(hwnd)) {
        RECT client = {0, 0, r.right - r.left, r.bottom - r.top};
        DWORD style = c->style;
        /* The unhandled owner-draw and legacy-button fallback is a push button. */
        if (button_type(c) != BS_DEFPUSHBUTTON) style &= ~BS_TYPEMASK;
        UINT state = (c->pushed ? BST_PUSHED : 0) | (c->focused ? BST_FOCUS : 0);
        RosButtonPaintPush(local, client, style, c->exstyle, state, c->text);
    }
    AppGdiReleaseChildDC(local);
}

static void paint_static(struct Child *c, HDC dc, RECT r, const RECT *clip)
{
    if ((c->exstyle & WS_EX_CLIENTEDGE) || (c->style & (WS_BORDER | SS_SUNKEN)))
        r = frame(r, clip, 0x808080, 0xffffff);
    HDC local = control_paint_dc(c, dc, r, clip);
    if (!local) return;
    HWND hwnd = c->hwnd;
    HBRUSH brush = (HBRUSH)SendMessageW(c->parent, WM_CTLCOLORSTATIC, (WPARAM)local, (LPARAM)hwnd);
    if (child(hwnd)) {
        RECT client = {0, 0, r.right - r.left, r.bottom - r.top};
        if (!brush) brush = GetSysColorBrush(COLOR_BTNFACE);
        RosStaticPaint(local, client, brush, c->style, c->exstyle, c->text);
    }
    AppGdiReleaseChildDC(local);
}

static void paint_scrollbar(const struct Child *c, RECT r, const RECT *clip, BOOL vert)
{
    struct ScrollGeometry g = scroll_geometry(c, r, vert);
    RECT first = g.rect, last = g.rect, thumb = g.rect;
    if (vert) {
        first.bottom = g.start + g.arrow;
        last.top = g.end - g.arrow;
        thumb.top = g.thumb;
        thumb.bottom = g.thumb + g.thumb_size;
    } else {
        first.right = g.start + g.arrow;
        last.left = g.end - g.arrow;
        thumb.left = g.thumb;
        thumb.right = g.thumb + g.thumb_size;
    }
    fill(g.rect, clip, 0xe0e0e0);
    fill(frame(first, clip, 0xffffff, 0x909090), clip, 0xc0c0c0);
    fill(frame(last, clip, 0xffffff, 0x909090), clip, 0xc0c0c0);
    const struct ChildScroll *s = vert ? &c->vscroll : &c->hscroll;
    if (s->max > s->min && g.thumb_size) fill(frame(thumb, clip, 0xffffff, 0x707070), clip, 0xc0c0c0);
    COLORREF ink = s->max > s->min ? 0x202020 : 0x909090;
    for (unsigned side = 0; side < 2; ++side) {
        RECT arrow = side ? last : first;
        RECT space = clipped(arrow, clip);
        int x = (arrow.left + arrow.right) / 2, y = (arrow.top + arrow.bottom) / 2;
        for (int i = 0; i < 3; ++i) {
            int off = side ? -i + 1 : i - 1;
            fill(vert ? (RECT){x - i, y + off, x + i + 1, y + off + 1} :
                        (RECT){x + off, y - i, x + off + 1, y + i + 1}, &space, ink);
        }
    }
}

static void paint_edit_line(struct Child *c, HDC dc, const struct EditLine *line, int64_t x, int y,
                            const RECT *clip, unsigned lo, unsigned hi)
{
    int right = clip->right;
    int64_t x0 = x;
    unsigned i = line->start, col = 0;
    while (i < line->end && x < right) {
        unsigned next = right_char(c, i), after = next_column(c, i, col);
        int step = (after - col) * c->cell;
        BOOL selected = i < hi && next > lo;
        BOOL tab = c->text[i] == L'\t' && !(c->style & ES_PASSWORD);
        if (x + step > clip->left) {
            unsigned from = i;
            while (!tab && !(c->style & ES_PASSWORD) && next < line->end &&
                   x + step < right && c->text[next] != L'\t') {
                unsigned end = right_char(c, next);
                if ((next < hi && end > lo) != selected) break;
                next = end;
                ++after;
                step += c->cell;
            }
            COLORREF old = 0;
            if (selected) {
                fill((RECT){x, y, x + step, y + (int)c->edit->row_height}, clip, 0x18599b);
                old = SetTextColor(dc, RGB(255, 255, 255));
            }
            if (!tab) {
                if (c->style & ES_PASSWORD) TextOutW(dc, (int)x, y, L"*", 1);
                else TextOutW(dc, (int)x, y, c->text + from, next - from);
            }
            if (selected) SetTextColor(dc, old);
        }
        x += step;
        i = next;
        col = after;
    }
    if (line->end < line->next && lo < line->next && hi > line->end && x < right) {
        /* A selected hard line break has a visible cell, but no glyph. */
        x = x0 + (int64_t)line->columns * c->cell;
        if (x >= clip->left - (int64_t)c->cell && x < right)
            fill((RECT){x, y, x + (int)c->cell, y + (int)c->edit->row_height}, clip, 0x18599b);
    }
}

static void paint_edit(struct Child *c, HDC root_dc, RECT outer, const RECT *clip)
{
    RECT root;
    AppClientBounds(&root);
    RECT local = edit_area(c);
    RECT area = {outer.left + local.left, outer.top + local.top,
                 outer.left + local.right, outer.top + local.bottom};
    RECT space = clipped(area, clip);
    if (space.left >= space.right || space.top >= space.bottom) return;
    HDC dc = AppGdiChildDC(root_dc, &root, &space);
    if (!dc) return;
    HFONT font = c->font ? c->font : children.font;
    if (font) SelectObject(dc, font);
    SetBkMode(dc, TRANSPARENT);
    SetTextColor(dc, c->style & WS_DISABLED ? RGB(110, 110, 110) : RGB(0, 0, 0));
    struct EditState *e = c->edit;
    TEXTMETRICW metric;
    if (GetTextMetricsW(dc, &metric) && metric.tmHeight > 0 && metric.tmAveCharWidth > 0) {
        if ((unsigned)metric.tmAveCharWidth != c->cell) {
            c->cell = metric.tmAveCharWidth;
            e->layout_from = 0;
            e->position_caret = TRUE;
        }
        if ((unsigned)metric.tmHeight != e->row_height) {
            e->row_height = metric.tmHeight;
            e->position_caret = TRUE;
        }
    }
    if (layout_edit(c)) {
        edit_view(c);
        unsigned lo = min_u(c->anchor, c->caret), hi = max_u(c->anchor, c->caret);
        if (!c->focused && !(c->style & ES_NOHIDESEL)) lo = hi = 0;
        unsigned caret_line = caret_row(c);
        int y = multiline(c) ? area.top : area.top + (area.bottom - area.top - (int)e->row_height) / 2;
        for (unsigned row = e->top; row < e->line_count && y < space.bottom; ++row, y += (int)e->row_height) {
            const struct EditLine *line = &e->lines[row];
            if (y + (int)e->row_height <= space.top) continue;
            int64_t x = area.left + (int)edit_margin(c, line) - (int64_t)c->first * c->cell;
            if (lo == hi) paint_edit_line(c, dc, line, x, y, &space, 0, 0);
            else paint_edit_line(c, dc, line, x, y, &space, lo, hi);
            if (c->focused && c->anchor == c->caret && row == caret_line) {
                int64_t cx = x + (int64_t)line_column(c, line, c->caret) * c->cell;
                if (cx >= area.right && cx - area.right < c->cell) cx = area.right - 1;
                if (cx >= space.left && cx < space.right)
                    fill((RECT){cx, y + 2, cx + 1, y + (int)e->row_height - 2}, &space, 0x101010);
            }
        }
    }
    AppGdiReleaseChildDC(dc);
}

static void paint_status(struct Child *c, HDC dc, RECT r, const RECT *clip)
{
    RECT visible = clipped(r, clip);
    fill(r, clip, 0xc0c0c0);
    fill((RECT){r.left, r.top, r.right, r.top + 1}, clip, 0xffffff);
    const struct StatusState *s = c->status;
    int left = r.left + 2;
    for (unsigned i = 0; i < (s->simple ? 1u : s->count); ++i) {
        const struct StatusPart *p = s->simple ? &s->simple_part : &s->parts[i];
        int right = p->right == -1 || p->right >= r.right - r.left ? r.right : r.left + p->right;
        if (right <= left) continue;
        RECT part = {left, r.top + 2, right - 2, r.bottom - 1};
        if (!(p->type & SBT_NOBORDERS)) part = frame(part, &visible, 0x909090, 0xe0e0e0);
        part.left += 2;
        label(dc, p->text, text_length(p->text, TextCapacity), clipped(part, &visible),
              DT_LEFT | DT_VCENTER | DT_NOPREFIX | DT_END_ELLIPSIS);
        left = right;
    }
}

static void paint_combo(struct Child *c, HDC dc, RECT r, const RECT *clip)
{
    r = frame(r, clip, c->focused ? 0x18599b : 0x808080, 0xffffff);
    fill(r, clip, c->style & WS_DISABLED ? 0xe0e0e0 : 0xffffff);
    RECT button = {r.right - 12, r.top, r.right, r.bottom};
    fill(frame(button, clip, 0xffffff, 0x808080), clip, 0xc0c0c0);
    int x = (button.left + button.right) / 2, y = (button.top + button.bottom) / 2;
    for (int j = 0; j < 3; ++j) fill((RECT){x - 2 + j, y - 1 + j, x + 3 - j, y + j}, clip, 0x202020);
    r.left += 2;
    r.right = button.left;
    LPCWSTR text = combo_text(c);
    label(dc, text, text_length(text, TextCapacity), clipped(r, clip),
          DT_LEFT | DT_VCENTER | DT_NOPREFIX | DT_END_ELLIPSIS);
}

static void paint_combo_popup(struct Child *c, HDC dc, const RECT *clip)
{
    struct ComboState *s = c->combo;
    RECT box = frame(combo_popup(c), clip, 0x404040, 0x404040);
    fill(box, clip, 0xffffff);
    HFONT font = c->font;
    HGDIOBJ prior = font ? SelectObject(dc, font) : NULL;
    int mode = SetBkMode(dc, TRANSPARENT);
    COLORREF color = SetTextColor(dc, 0);
    for (unsigned i = s->first; i < s->count && box.top < box.bottom; ++i) {
        RECT row = {box.left, box.top, box.right, box.top + s->row_height};
        row = clipped(row, &box);
        BOOL active = (int)i == s->pending;
        if (active) {
            fill(row, clip, 0x18599b);
            SetTextColor(dc, RGB(255, 255, 255));
        }
        row.left += 2;
        LPCWSTR text = s->items[i]->text;
        label(dc, text, text_length(text, TextCapacity), clipped(row, clip), DT_LEFT | DT_VCENTER | DT_NOPREFIX);
        if (active) SetTextColor(dc, 0);
        box.top += s->row_height;
    }
    if (prior) SelectObject(dc, prior);
    SetBkMode(dc, mode);
    SetTextColor(dc, color);
}

static void paint_control(struct Child *c, HDC dc, const RECT *clip)
{
    RECT outer = root_geometry(c), r = client_geometry(c, outer);
    RECT visible = clipped(outer, clip);
    if (visible.left >= visible.right || visible.top >= visible.bottom) return;
    HWND hwnd = c->hwnd;
    if (c->kind == Custom || c->kind == Dialog) {
        SendMessageW(hwnd, WM_PAINT, 0, 0);
        goto scrollbars;
    }
    HFONT font = c->font ? c->font : children.font;
    HGDIOBJ old_font = font ? SelectObject(dc, font) : NULL;
    BOOL disabled = !!(c->style & WS_DISABLED);
    COLORREF old_color = SetTextColor(dc, disabled ? RGB(110, 110, 110) : RGB(0, 0, 0));
    int old_mode = SetBkMode(dc, TRANSPARENT);
    if (c->kind == Button && button_type(c) == BS_OWNERDRAW) {
        DRAWITEMSTRUCT item = {.CtlType = ODT_BUTTON, .CtlID = (UINT)c->id, .itemAction = ODA_DRAWENTIRE,
            .itemState = (disabled ? ODS_DISABLED : 0) | (c->pushed ? ODS_SELECTED : 0) |
                         (c->focused ? ODS_FOCUS : 0), .hwndItem = hwnd, .hDC = dc, .rcItem = r};
        if (SendMessageW(c->parent, WM_DRAWITEM, item.CtlID, (LPARAM)&item) || !child(hwnd)) goto restore;
    }
    if (c->kind == Button) paint_button(c, dc, r, clip);
    else if (c->kind == Static) paint_static(c, dc, r, clip);
    else if (c->kind == Combo) paint_combo(c, dc, r, clip);
    else if (c->kind == Status) paint_status(c, dc, r, clip);
    else {
        BOOL border = (c->exstyle & WS_EX_CLIENTEDGE) || (c->style & WS_BORDER);
        UINT msg = !disabled && !(c->style & ES_READONLY) ? WM_CTLCOLOREDIT : WM_CTLCOLORSTATIC;
        HBRUSH brush = (HBRUSH)SendMessageW(c->parent, msg, (WPARAM)dc, (LPARAM)hwnd);
        if (!child(hwnd)) goto restore;
        if (border) r = frame(r, clip, 0x808080, 0xffffff);
        visible = clipped(r, clip);
        if (visible.left < visible.right && visible.top < visible.bottom) {
            if (brush) FillRect(dc, &visible, brush);
            else fill(visible, clip, disabled ? 0xdddddd : 0xffffff);
            paint_edit(c, dc, outer, clip);
        }
    }
restore:
    SetTextColor(dc, old_color);
    SetBkMode(dc, old_mode);
    if (old_font) SelectObject(dc, old_font);
scrollbars:
    if (!child(hwnd)) return;
    if (has_vscroll(c)) paint_scrollbar(c, outer, clip, TRUE);
    if (has_hscroll(c)) paint_scrollbar(c, outer, clip, FALSE);
    if (has_vscroll(c) && has_hscroll(c)) fill((RECT){outer.right - ScrollWidth, outer.bottom - ScrollWidth,
                                                    outer.right, outer.bottom}, &visible, 0xc0c0c0);
}

void AppChildPaint(HDC dc)
{
    RECT clip;
    if (!children.head || !dc || children.painting || !GetClientRect(AppWindow(), &clip)) return;
    children.painting = TRUE;
    if (!children.font) {
        const LOGFONTW font = {.lfWidth = CellWidth, .lfHeight = CellHeight};
        children.font = CreateFontIndirectW(&font);
    }
    UINT_PTR newest = (UINT_PTR)children.tail->hwnd;
    for (struct Child *c = children.head; c && (UINT_PTR)c->hwnd <= newest;) {
        UINT_PTR current = (UINT_PTR)c->hwnd;
        HWND next = c->next ? c->next->hwnd : NULL;
        if (visible_child(c)) {
            RECT parents = parent_clip(c);
            paint_control(c, dc, &parents);
        }
        if (!next) break;
        c = child(next);
        if (!c) {
            for (c = children.head; c && (UINT_PTR)c->hwnd <= current; c = c->next) {}
        }
    }
    struct Child *focus = child(GetFocus());
    if (focus && focus->kind == Combo && focus->combo->open && visible_child(focus)) paint_combo_popup(focus, dc, &clip);
    children.painting = FALSE;
    if (!children.head) delete_default_font();
}
