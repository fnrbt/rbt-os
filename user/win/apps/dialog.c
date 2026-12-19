#define WINUSERAPI
#define WINGDIAPI
#define WINBASEAPI
#define WINADVAPI
#define WINMMAPI
#define _GDI32_
#include <windows.h>
#include <stdint.h>
#include <string.h>

#include "dib.h"
#include "../win_protocol.h"

extern const unsigned char *AppResource(unsigned type, unsigned id, unsigned *length);
extern HWND AppWindow(void);
extern HINSTANCE AppModuleBase(void);
extern int AppOriginX(void), AppOriginY(void);
extern void AppFill(int x, int y, int width, int height, unsigned color);
extern void AppInvalidate(void);
extern HWND AppCreateDialogW(WNDPROC proc, LPCWSTR title, DWORD style,
                             int width, int height, HINSTANCE module);
extern BOOL AppEndDialogA(HWND window, INT_PTR result);
extern HWND AppChildCreateEx(LPCWSTR cls, LPCWSTR text, DWORD style, DWORD ex, int x, int y,
                             int width, int height, HWND parent, HMENU id, HINSTANCE module,
                             void *param);

#define AppModule AppModuleBase()
enum {
    CaptionHeight = 18, MenuHeight = 16, MenuGlyphWidth = 8, ScaleOne = 1024,
    MaxDialogs = 8, MaxControls = 128, MaxTitle = 256, MaxIndirectBytes = 65536,
    MenuCapacity = 4, MenuEntries = 64, MenuDepth = 8, MenuTextCapacity = 512,
    MenuEnd = 0x80, MenuPopup = 0x10,
};

typedef struct {
    const unsigned char *data;
    unsigned left, offset;
} Reader;

typedef struct {
    LPCWSTR text;
    unsigned length, ordinal;
    BOOL numeric;
} ResourceName;

typedef struct {
    ResourceName menu, cls, title, face;
    DWORD style, exStyle;
    unsigned count, point, weight, italic, charset;
    int x, y, width, height;
    BOOL extended;
} DialogTemplate;

typedef struct {
    ResourceName cls, title;
    DWORD style, exStyle, id;
    int x, y, width, height;
    unsigned extra;
} ItemTemplate;

typedef struct {
    LPCWSTR text;                     // resource text or this menu's own text
    unsigned id, flags, parent;
} MenuEntry;

typedef struct {
    unsigned count, textUsed;
    BOOL live;
    WCHAR text[MenuTextCapacity];
    MenuEntry item[MenuEntries + 1];  // index zero is the menu bar
} Menu;

// Private to this PE instance. Dialogs and menus belong to its window tree;
// no pointer is sent to the compositor.
typedef struct {
    HWND window, parent;
    DLGPROC callback;                 // non-null while this slot is reserved
    HFONT font;
    HWND item[MaxControls];
    unsigned count, defaultId;
    int baseX, baseY, scaleX, scaleY, width, caption;
    DWORD style;
    BOOL modal, ending, closePressed;
    INT_PTR result;
    WCHAR title[MaxTitle];
} Dialog;

static Dialog dialogs[MaxDialogs];
static BOOL shiftDown;

static Dialog *find_dialog(HWND window)
{
    if (window)
        for (unsigned i = 0; i < MaxDialogs; ++i)
            if (dialogs[i].window == window) return &dialogs[i];
    return NULL;
}

static Dialog *free_dialog(void)
{
    for (unsigned i = 0; i < MaxDialogs; ++i)
        if (!dialogs[i].callback) return &dialogs[i];
    return NULL;
}

static BOOL descendant(HWND parent, HWND child)
{
    for (; child; child = GetParent(child))
        if (child == parent) return TRUE;
    return FALSE;
}

static struct {
    Menu menus[MenuCapacity];
    HWND owner;
    Menu *attached, *popup;
    HWND popupOwner;
    unsigned open, selected, pressed, popupCommand, popupFlags;
    int popupX, popupY;
    BOOL captured, tracking;
} menus;

static const unsigned char *take(Reader *r, unsigned n)
{
    if (n > r->left) return NULL;
    const unsigned char *data = r->data;
    r->data += n;
    r->left -= n;
    r->offset += n;
    return data;
}

static unsigned word(const unsigned char *p)
{
    return p[0] | (unsigned)p[1] << 8;
}

static DWORD dword(const unsigned char *p)
{
    return word(p) | (DWORD)word(p + 2) << 16;
}

static BOOL read_name(Reader *r, ResourceName *name, BOOL allowOrdinal)
{
    const unsigned char *p = take(r, 2);
    if (!p) return FALSE;
    *name = (ResourceName){.text = (LPCWSTR)p};
    if (allowOrdinal && word(p) == 0xffff) {
        p = take(r, 2);
        if (!p) return FALSE;
        name->text = NULL;
        name->ordinal = word(p);
        name->numeric = TRUE;
        return TRUE;
    }
    while (word(p)) {
        ++name->length;
        if (!(p = take(r, 2))) return FALSE;
    }
    return TRUE;
}

static BOOL read_dialog(Reader *r, DialogTemplate *tpl)
{
    const unsigned char *p = r->data;
    BOOL extended = r->left >= 4 && word(p + 2) == 0xffff;
    if (!(p = take(r, extended ? 26 : 18)) || (extended && word(p) != 1))
        return FALSE;
    unsigned countOffset = extended ? 16 : 8;
    *tpl = (DialogTemplate){
        .extended = extended, .style = dword(p + (extended ? 12 : 0)),
        .exStyle = dword(p + (extended ? 8 : 4)), .count = word(p + countOffset),
        .x = (SHORT)word(p + countOffset + 2), .y = (SHORT)word(p + countOffset + 4),
        .width = (SHORT)word(p + countOffset + 6),
        .height = (SHORT)word(p + countOffset + 8), .point = 8,
        .weight = FW_NORMAL, .charset = DEFAULT_CHARSET,
    };
    if (tpl->count > MaxControls || tpl->width <= 0 || tpl->height <= 0 ||
        !read_name(r, &tpl->menu, TRUE) || !read_name(r, &tpl->cls, TRUE) ||
        !read_name(r, &tpl->title, FALSE) || tpl->title.length >= MaxTitle) return FALSE;
    if (tpl->style & DS_SETFONT) {
        p = take(r, extended ? 6 : 2);
        if (!p || !read_name(r, &tpl->face, FALSE)) return FALSE;
        tpl->point = word(p);
        if (extended) {
            tpl->weight = word(p + 2);
            tpl->italic = p[4] != 0;
            tpl->charset = p[5];
        }
    }
    return TRUE;
}

static BOOL read_item(Reader *r, BOOL extended, ItemTemplate *item)
{
    if (!take(r, (0u - r->offset) & 3)) return FALSE;
    const unsigned char *p = take(r, extended ? 24 : 18);
    if (!p) return FALSE;
    unsigned xy = extended ? 12 : 8;
    *item = (ItemTemplate){
        .style = dword(p + (extended ? 8 : 0)), .exStyle = dword(p + 4),
        .x = (SHORT)word(p + xy), .y = (SHORT)word(p + xy + 2),
        .width = (SHORT)word(p + xy + 4), .height = (SHORT)word(p + xy + 6),
        .id = extended ? dword(p + 20) : word(p + 16),
    };
    if (!extended && item->id == 0xffff) item->id = UINT32_MAX;
    if (!read_name(r, &item->cls, TRUE) || !read_name(r, &item->title, TRUE) ||
        !(p = take(r, 2))) return FALSE;
    item->extra = word(p);
    if (!extended && item->extra) {
        if (item->extra < 2) return FALSE;
        item->extra -= 2;              // standard size includes its own WORD
    }
    return take(r, item->extra) != NULL;
}

static BOOL dialog_class(const ResourceName *cls)
{
    static const WCHAR standard[] = L"#32770";
    if (cls->numeric) return cls->ordinal == 32770;
    if (!cls->length) return TRUE;
    if (cls->length != sizeof(standard) / sizeof(standard[0]) - 1) return FALSE;
    for (unsigned i = 0; i < cls->length; ++i)
        if (cls->text[i] != standard[i]) return FALSE;
    return TRUE;
}

static LPCWSTR child_class(const ResourceName *cls)
{
    static const LPCWSTR classes[] = {L"Button", L"Edit", L"Static", L"ListBox", L"ScrollBar", L"ComboBox"};
    if (!cls->numeric) return cls->length ? cls->text : NULL;
    unsigned index = cls->ordinal - 0x80;
    return index < sizeof(classes) / sizeof(*classes) ? classes[index] : NULL;
}

static BOOL own_module(HINSTANCE module)
{
    return !module || module == AppModule;
}

static int min_int(int a, int b) { return a < b ? a : b; }
static int max_int(int a, int b) { return a > b ? a : b; }

static LONG scale_unit(LONG value, int base, int factor, int scale)
{
    int64_t product = (int64_t)value * base * scale;
    int divisor = factor * ScaleOne;
    product = product < 0 ? (product - divisor / 2) / divisor : (product + divisor / 2) / divisor;
    return product > INT32_MAX ? INT32_MAX : product < INT32_MIN ? INT32_MIN : (LONG)product;
}

static LONG dx(const Dialog *d, LONG x) { return scale_unit(x, d->baseX, 4, d->scaleX); }
static LONG dy(const Dialog *d, LONG y) { return scale_unit(y, d->baseY, 8, d->scaleY); }

BOOL WINAPI MapDialogRect(HWND window, LPRECT rect)
{
    const Dialog *d = find_dialog(window);
    if (!d || !rect) {
        SetLastError(rect ? ERROR_INVALID_WINDOW_HANDLE : ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    *rect = (RECT){dx(d, rect->left), dy(d, rect->top), dx(d, rect->right), dy(d, rect->bottom)};
    return TRUE;
}

static BOOL read_menu_level(Reader *r, Menu *menu, unsigned parent, unsigned depth)
{
    if (depth == MenuDepth) return FALSE;
    for (;;) {
        const unsigned char *p = take(r, 2);
        if (!p || menu->count == MenuEntries) return FALSE;
        unsigned flags = word(p), id = 0;
        if (!(flags & MenuPopup)) {
            if (!(p = take(r, 2))) return FALSE;
            id = word(p);
        }
        ResourceName title;
        if (!read_name(r, &title, FALSE)) return FALSE;
        unsigned i = ++menu->count;
        menu->item[i] = (MenuEntry){.text = title.text, .id = id, .flags = flags, .parent = parent};
        if ((flags & MenuPopup) && !read_menu_level(r, menu, i, depth + 1)) return FALSE;
        if (flags & MenuEnd) return TRUE;
    }
}

static HMENU menu_handle(Menu *menu, unsigned index)
{
    return (HMENU)&menu->item[index];
}

static Menu *find_menu(HMENU handle, unsigned *index)
{
    // Match only issued handles; never dereference an application's HMENU.
    for (unsigned n = 0; n < MenuCapacity; ++n) {
        Menu *menu = &menus.menus[n];
        if (!menu->live) continue;
        for (unsigned i = 0; i <= menu->count; ++i) {
            if (handle != menu_handle(menu, i)) continue;
            if (i && !(menu->item[i].flags & MenuPopup)) return NULL;
            *index = i;
            return menu;
        }
    }
    return NULL;
}

static Menu *free_menu(void)
{
    for (unsigned n = 0; n < MenuCapacity; ++n) {
        Menu *menu = &menus.menus[n];
        if (!menu->live) {
            menu->count = menu->textUsed = 0;
            return menu;
        }
    }
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return NULL;
}

HMENU WINAPI CreatePopupMenu(void)
{
    Menu *menu = free_menu();
    if (!menu) return NULL;
    menu->live = TRUE;
    return menu_handle(menu, 0);
}

BOOL WINAPI AppendMenuW(HMENU handle, UINT flags, UINT_PTR id, LPCWSTR text)
{
    unsigned parent;
    Menu *menu = find_menu(handle, &parent);
    if (!menu) {
        SetLastError(ERROR_INVALID_MENU_HANDLE);
        return FALSE;
    }
    if (flags & ~(MF_SEPARATOR | MF_DISABLED | MF_GRAYED | MF_CHECKED) || id > UINT16_MAX ||
        (!(flags & MF_SEPARATOR) && (!text || IS_INTRESOURCE(text)))) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    if (flags & MF_SEPARATOR) text = L"";
    unsigned length = 0, room = MenuTextCapacity - menu->textUsed;
    while (length < room && text[length]) ++length;
    if (menu->count == MenuEntries || length == room) {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return FALSE;
    }
    WCHAR *stored = menu->text + menu->textUsed;
    memcpy(stored, text, (length + 1) * sizeof(WCHAR));
    menu->textUsed += length + 1;
    menu->item[++menu->count] = (MenuEntry){.text = stored, .id = (unsigned)id,
                                           .flags = flags, .parent = parent};
    if (menu == menus.attached) AppInvalidate();
    return TRUE;
}

HMENU WINAPI LoadMenuW(HINSTANCE module, LPCWSTR name)
{
    if (!name || !own_module(module) || !IS_INTRESOURCE(name)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return NULL;
    }
    unsigned length;
    const unsigned char *data = AppResource(4, (unsigned)(ULONG_PTR)name, &length); // RT_MENU
    if (!data) {
        SetLastError(ERROR_RESOURCE_NAME_NOT_FOUND);
        return NULL;
    }
    Menu *menu = free_menu();
    if (!menu) return NULL;
    Reader r = {.data = data, .left = length};
    const unsigned char *header = take(&r, 4);
    if (!header || word(header) || !take(&r, word(header + 2)) || (r.offset & 1) ||
        !read_menu_level(&r, menu, 0, 0)) {
        SetLastError(ERROR_INVALID_DATA);
        return NULL;
    }
    menu->live = TRUE;
    return menu_handle(menu, 0);
}

static void close_menu(BOOL notify)
{
    BOOL tracking = menus.tracking;
    HWND window = tracking ? menus.popupOwner : menus.owner;
    BOOL wasOpen = tracking || menus.open != 0;
    menus.tracking = FALSE;
    menus.open = menus.selected = menus.pressed = 0;
    if (menus.captured) {
        menus.captured = FALSE;
        ReleaseCapture();
    }
    if (wasOpen) {
        AppInvalidate();
        if (notify && window == AppWindow())
            SendMessageW(window, WM_EXITMENULOOP, tracking, 0);
    }
}

HMENU WINAPI GetMenu(HWND window)
{
    return window && window == menus.owner ? menu_handle(menus.attached, 0) : NULL;
}

BOOL WINAPI SetMenu(HWND window, HMENU handle)
{
    if (!window || window != AppWindow()) {
        SetLastError(ERROR_INVALID_WINDOW_HANDLE);
        return FALSE;
    }
    unsigned index;
    Menu *menu = handle ? find_menu(handle, &index) : NULL;
    if (handle && (!menu || index)) {
        SetLastError(ERROR_INVALID_MENU_HANDLE);
        return FALSE;
    }
    close_menu(FALSE);
    menus.owner = menu ? window : NULL;
    menus.attached = menu;
    AppInvalidate();
    return TRUE;
}

BOOL WINAPI DestroyMenu(HMENU handle)
{
    unsigned index;
    Menu *menu = find_menu(handle, &index);
    if (!menu || index) {
        SetLastError(ERROR_INVALID_MENU_HANDLE);
        return FALSE;
    }
    if (menu == menus.popup && menus.tracking) close_menu(FALSE);
    if (menu == menus.attached) {
        if (!menus.tracking) close_menu(FALSE);
        menus.owner = NULL;
        menus.attached = NULL;
        AppInvalidate();
    }
    menu->live = FALSE;
    return TRUE;
}

void AppDialogDetachMenu(HWND window)
{
    if (menus.tracking && window == menus.popupOwner) close_menu(FALSE);
    HMENU menu = GetMenu(window);
    if (menu) DestroyMenu(menu);
}

static unsigned menu_child(const Menu *menu, unsigned parent, unsigned position)
{
    for (unsigned i = parent + 1; i <= menu->count; ++i)
        if (menu->item[i].parent == parent && !position--) return i;
    return 0;
}

HMENU WINAPI GetSubMenu(HMENU handle, int position)
{
    unsigned parent;
    Menu *menu = find_menu(handle, &parent);
    if (!menu || position < 0) return NULL;
    unsigned child = menu_child(menu, parent, (unsigned)position);
    return child && (menu->item[child].flags & MenuPopup) ? menu_handle(menu, child) : NULL;
}

static unsigned menu_find(const Menu *menu, unsigned parent, UINT id, UINT flags)
{
    if (flags & MF_BYPOSITION) return menu_child(menu, parent, id);
    for (unsigned i = parent + 1; i <= menu->count; ++i) {
        const MenuEntry *item = &menu->item[i];
        if ((item->flags & (MenuPopup | MF_SEPARATOR)) || item->id != id) continue;
        for (unsigned p = item->parent;; p = menu->item[p].parent) {
            if (p == parent) return i;
            if (!p) break;
        }
    }
    return 0;
}

static UINT set_menu_flags(HMENU handle, UINT id, UINT flags, UINT mask)
{
    unsigned parent;
    Menu *menu = find_menu(handle, &parent);
    unsigned i = menu ? menu_find(menu, parent, id, flags) : 0;
    if (!i) return (UINT)-1;
    unsigned previous = menu->item[i].flags & mask;
    menu->item[i].flags = (menu->item[i].flags & ~mask) | (flags & mask);
    if (menu == menus.attached && previous != (flags & mask)) AppInvalidate();
    return previous;
}

DWORD WINAPI CheckMenuItem(HMENU handle, UINT id, UINT flags)
{
    return set_menu_flags(handle, id, flags, MF_CHECKED);
}

BOOL WINAPI EnableMenuItem(HMENU handle, UINT id, UINT flags)
{
    return (BOOL)set_menu_flags(handle, id, flags, MF_DISABLED | MF_GRAYED);
}

BOOL WINAPI CheckMenuRadioItem(HMENU handle, UINT first, UINT last, UINT check, UINT flags)
{
    unsigned parent;
    Menu *menu = find_menu(handle, &parent);
    unsigned selected = menu ? menu_find(menu, parent, check, flags) : 0;
    if (!selected || check < first || check > last) return FALSE;
    unsigned position = 0;
    parent = menu->item[selected].parent;
    for (unsigned i = parent + 1; i <= menu->count; ++i) {
        MenuEntry *item = &menu->item[i];
        if (item->parent != parent) continue;
        unsigned value = flags & MF_BYPOSITION ? position : item->id;
        ++position;
        if (!(item->flags & (MenuPopup | MF_SEPARATOR)) && value >= first && value <= last) {
            item->flags &= ~MF_CHECKED;
            if (i == selected) item->flags |= MF_CHECKED;
        }
    }
    if (menu == menus.attached) AppInvalidate();
    return TRUE;
}

static void fill_client(const RECT *r, unsigned xrgb)
{
    AppFill(AppOriginX() + r->left, AppOriginY() + r->top,
            r->right - r->left, r->bottom - r->top, xrgb);
}

static BOOL inside(const RECT *r, int x, int y)
{
    return x >= r->left && x < r->right && y >= r->top && y < r->bottom;
}

static RECT menu_bar(HWND window)
{
    const Dialog *d = find_dialog(window);
    if (d)
        return (RECT){0, d->caption, d->width, d->caption + MenuHeight};
    // Reserve the margin outside the client, not any of the application's
    // drawing area. Coordinates are still relative to that client's origin.
    int x = -AppOriginX(), y = -min_int(MenuHeight, AppOriginY());
    return (RECT){x, y, x + WinWidth, 0};
}

static int label_width(LPCWSTR text)
{
    int chars = 0;
    while (*text) {
        WCHAR ch = *text++;
        if (ch == L'&' && *text) ++text;
        chars += ch == L'\t' ? 3 : 1;
        if (chars > WinWidth / MenuGlyphWidth) break;
    }
    return chars * MenuGlyphWidth;
}

static RECT bar_rect(HWND window, const Menu *menu, unsigned entry)
{
    RECT bar = menu_bar(window);
    int left = bar.left + 2;
    for (unsigned i = 1; i <= menu->count; ++i) {
        if (menu->item[i].parent) continue;
        int right = min_int(bar.right, left + label_width(menu->item[i].text) + 14);
        if (i == entry) return (RECT){left, bar.top, right, bar.bottom};
        left = right;
    }
    return (RECT){0};
}

static unsigned bar_entry(const Menu *menu, unsigned entry)
{
    while (menu->item[entry].parent) entry = menu->item[entry].parent;
    return entry;
}

enum { SeparatorHeight = 5 };

static int row_height(const MenuEntry *entry, int itemHeight)
{
    return entry->flags & MF_SEPARATOR ? SeparatorHeight : itemHeight;
}

static RECT popup_rect(HWND window, const Menu *menu, unsigned parent, int *itemHeight)
{
    RECT anchor = bar_rect(window, menu, bar_entry(menu, parent));
    int left = -AppOriginX(), top = -AppOriginY();
    int x = menus.tracking ? menus.popupX : anchor.left;
    int y = menus.tracking ? menus.popupY : anchor.bottom;
    int width = 0, rows = 0, separators = 0;
    for (unsigned i = parent + 1; i <= menu->count; ++i) {
        const MenuEntry *entry = &menu->item[i];
        if (entry->parent != parent) continue;
        if (entry->flags & MF_SEPARATOR) ++separators;
        else {
            ++rows;
            width = max_int(width, label_width(entry->text) + 28);
        }
    }
    int height = 2 + separators * SeparatorHeight;
    int room = WinHeight - height - (menus.tracking ? 0 : y - top);
    *itemHeight = rows ? max_int(8, min_int(MenuHeight, room / rows)) : MenuHeight;
    height += rows * *itemHeight;
    width = max_int(28, min_int(WinWidth, width));
    if (menus.tracking) {
        if (menus.popupFlags & TPM_RIGHTALIGN) x -= width;
        else if (menus.popupFlags & TPM_CENTERALIGN) x -= width / 2;
        if (menus.popupFlags & TPM_BOTTOMALIGN) y -= height;
        else if (menus.popupFlags & TPM_VCENTERALIGN) y -= height / 2;
        y = max_int(top, min_int(y, top + WinHeight - height));
    }
    x = max_int(left, min_int(x, left + WinWidth - width));
    return (RECT){x, y, x + width, y + height};
}

static void draw_label(HDC dc, LPCWSTR text, RECT r, COLORREF color, UINT extra)
{
    COLORREF previous = SetTextColor(dc, color);
    int mode = SetBkMode(dc, TRANSPARENT);
    DrawTextW(dc, text, -1, &r, DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS | extra);
    SetBkMode(dc, mode);
    SetTextColor(dc, previous);
}

void AppDialogOverlay(HWND window, HDC dc)
{
    BOOL tracking = menus.tracking && window == menus.popupOwner;
    if (!window || (window != menus.owner && !tracking)) return;
    dc = AppGdiOverlayDC(dc);
    if (!dc) return;
    Menu *menu = menus.attached;
    if (window == menus.owner) {
        RECT bar = menu_bar(window);
        fill_client(&bar, 0xdedede);
        unsigned active = !menus.tracking && menus.open ? bar_entry(menu, menus.open) : 0;
        for (unsigned i = 1; i <= menu->count; ++i) {
            const MenuEntry *entry = &menu->item[i];
            if (entry->parent) continue;
            RECT r = bar_rect(window, menu, i);
            if (i == active) fill_client(&r, 0x174782);
            r.left += 7;
            draw_label(dc, entry->text, r, i == active ? RGB(255, 255, 255) : RGB(24, 24, 24), 0);
        }
    }
    if (tracking) menu = menus.popup;
    else if (window != menus.owner || !menus.open) return;
    int itemHeight;
    RECT popup = popup_rect(window, menu, menus.open, &itemHeight);
    fill_client(&popup, 0x444444);
    RECT row = {popup.left + 1, popup.top + 1, popup.right - 1, popup.top + 1};
    for (unsigned i = menus.open + 1; i <= menu->count; ++i) {
        const MenuEntry *entry = &menu->item[i];
        if (entry->parent != menus.open) continue;
        row.bottom = row.top + row_height(entry, itemHeight);
        BOOL separator = (entry->flags & MF_SEPARATOR) != 0;
        BOOL activeRow = i == menus.selected && !separator && !(entry->flags & (MF_DISABLED | MF_GRAYED));
        fill_client(&row, activeRow ? 0x174782 : 0xf4f4f4);
        if (separator) {
            RECT line = {row.left + 4, row.top + 2, row.right - 4, row.top + 3};
            fill_client(&line, 0xaaaaaa);
        } else {
            COLORREF color = activeRow ? RGB(255, 255, 255) :
                (entry->flags & (MF_DISABLED | MF_GRAYED)) ? RGB(130, 130, 130) : RGB(24, 24, 24);
            RECT label = {row.left + 17, row.top, row.right - 8, row.bottom};
            if (entry->flags & MF_CHECKED) {
                RECT check = {row.left + 4, row.top, label.left, row.bottom};
                draw_label(dc, L"*", check, color, DT_NOPREFIX);
            }
            draw_label(dc, entry->text, label, color, DT_EXPANDTABS);
            if (entry->flags & MenuPopup) {
                RECT arrow = {row.right - 7, row.top, row.right, row.bottom};
                draw_label(dc, L">", arrow, color, DT_NOPREFIX);
            }
        }
        row.top = row.bottom;
    }
}

static unsigned popup_hit(HWND window, const Menu *menu, unsigned parent, int x, int y)
{
    int itemHeight;
    RECT r = popup_rect(window, menu, parent, &itemHeight);
    if (!inside(&r, x, y)) return 0;
    int top = r.top + 1;
    for (unsigned i = parent + 1; i <= menu->count; ++i) {
        if (menu->item[i].parent != parent) continue;
        top += row_height(&menu->item[i], itemHeight);
        if (y < top) return i;
    }
    return 0;
}

static void choose_menu_entry(HWND window, const Menu *menu, unsigned row)
{
    const MenuEntry *entry = &menu->item[row];
    if (entry->flags & (MF_GRAYED | MF_DISABLED | MF_SEPARATOR)) return;
    if (entry->flags & MenuPopup) {
        menus.open = row;
        menus.selected = 0;
        AppInvalidate();
    } else {
        unsigned id = entry->id;
        if (menus.tracking) {
            menus.popupCommand = id;
            close_menu(!(menus.popupFlags & TPM_NONOTIFY));
        } else {
            close_menu(TRUE);
            if (AppWindow() == window) SendMessageW(window, WM_COMMAND, MAKEWPARAM(id, 0), 0);
        }
    }
}

static unsigned next_menu_entry(const Menu *menu, unsigned parent, unsigned current, BOOL previous)
{
    unsigned first = 0, last = 0, before = 0;
    for (unsigned i = parent + 1; i <= menu->count; ++i) {
        const MenuEntry *entry = &menu->item[i];
        if (entry->parent != parent || (entry->flags & (MF_GRAYED | MF_DISABLED | MF_SEPARATOR))) continue;
        if (!first) first = i;
        if (!previous && i > current) return i;
        if (i < current) before = i;
        last = i;
    }
    return previous ? (before ? before : last) : first;
}

BOOL AppDialogInput(HWND window, UINT message, WPARAM wp, LPARAM lp)
{
    if (!window) return FALSE;
    if (message == WM_KILLFOCUS) shiftDown = FALSE;
    if (wp == VK_SHIFT || wp == VK_LSHIFT || wp == VK_RSHIFT) {
        if (message == WM_KEYDOWN) shiftDown = TRUE;
        else if (message == WM_KEYUP) shiftDown = FALSE;
    }
    Dialog *d = find_dialog(window);
    if (d && d->closePressed && message == WM_LBUTTONUP) {
        SendMessageW(window, message, wp, lp);
        return TRUE;
    }
    BOOL tracking = menus.tracking && window == menus.popupOwner;
    if (!tracking && window != menus.owner) return FALSE;
    BOOL open = tracking || menus.open;
    BOOL notify = !tracking || !(menus.popupFlags & TPM_NONOTIFY);
    Menu *menu = tracking ? menus.popup : menus.attached;
    if (message == WM_KILLFOCUS) {
        close_menu(notify);
        return FALSE;
    }
    if (open && (message == WM_KEYDOWN || message == WM_SYSKEYDOWN)) {
        switch (wp) {
        case VK_ESCAPE:
            close_menu(notify);
            return TRUE;
        case VK_DOWN:
        case VK_UP:
            menus.selected = next_menu_entry(menu, menus.open, menus.selected, wp == VK_UP);
            AppInvalidate();
            return TRUE;
        case VK_RETURN:
            if (menus.selected) choose_menu_entry(window, menu, menus.selected);
            return TRUE;
        }
    }
    if (tracking && (menus.popupFlags & TPM_RIGHTBUTTON)) {
        if (message == WM_RBUTTONDOWN) message = WM_LBUTTONDOWN;
        else if (message == WM_RBUTTONUP) message = WM_LBUTTONUP;
    }
    if (message != WM_LBUTTONDOWN && message != WM_LBUTTONUP && message != WM_MOUSEMOVE) return FALSE;
    int x = (SHORT)LOWORD(lp), y = (SHORT)HIWORD(lp);
    unsigned bar = 0;
    RECT barBounds = menu_bar(window);
    if (!tracking && inside(&barBounds, x, y)) {
        for (unsigned i = 1; i <= menu->count; ++i) {
            if (menu->item[i].parent) continue;
            RECT r = bar_rect(window, menu, i);
            if (inside(&r, x, y)) { bar = i; break; }
        }
    }
    if (bar && message == WM_LBUTTONDOWN) {
        BOOL first = menus.open == 0;
        unsigned flags = menu->item[bar].flags;
        if (flags & (MF_GRAYED | MF_DISABLED | MF_SEPARATOR)) return TRUE;
        if (!first && bar == menus.open) { close_menu(TRUE); return TRUE; }
        if (!(flags & MenuPopup)) {
            unsigned id = menu->item[bar].id;
            close_menu(TRUE);
            if (AppWindow() == window) SendMessageW(window, WM_COMMAND, MAKEWPARAM(id, 0), 0);
            return TRUE;
        }
        menus.open = bar;
        menus.selected = menus.pressed = 0;
        if (first) {
            SetCapture(window);
            menus.captured = TRUE;
            SendMessageW(window, WM_ENTERMENULOOP, FALSE, 0);
        }
        AppInvalidate();
        return TRUE;
    }
    if (!open) return bar != 0;
    if (bar && message == WM_MOUSEMOVE && (menu->item[bar].flags & MenuPopup) &&
        !(menu->item[bar].flags & (MF_GRAYED | MF_DISABLED))) {
        if (bar != bar_entry(menu, menus.open)) {
            menus.open = bar;
            menus.selected = menus.pressed = 0;
            AppInvalidate();
        }
        return TRUE;
    }
    unsigned row = popup_hit(window, menu, menus.open, x, y);
    if (menus.selected != row) {
        menus.selected = row;
        AppInvalidate();
    }
    if (message == WM_LBUTTONDOWN) {
        if (!row) close_menu(notify);
        else menus.pressed = row;
    } else if (message == WM_LBUTTONUP && menus.pressed) {
        unsigned pressed = menus.pressed;
        menus.pressed = 0;
        if (!row || row != pressed) close_menu(notify);
        else choose_menu_entry(window, menu, row);
    }
    return TRUE;
}

BOOL WINAPI TrackPopupMenu(HMENU handle, UINT flags, int x, int y, int reserved,
                           HWND window, const RECT *exclude)
{
    unsigned index;
    Menu *menu = find_menu(handle, &index);
    if (!menu || !menu_child(menu, index, 0) || !window || window != AppWindow() ||
        menus.popup || reserved || exclude) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    close_menu(TRUE);
    menus.popup = menu;
    menus.popupOwner = window;
    menus.popupFlags = flags;
    menus.popupX = min_int(WinWidth, max_int(0, x)) - AppOriginX();
    menus.popupY = min_int(WinHeight, max_int(0, y)) - AppOriginY();
    menus.popupCommand = 0;
    menus.open = index;
    menus.tracking = menus.captured = TRUE;
    SetCapture(window);
    AppInvalidate();
    if (!(flags & TPM_NONOTIFY)) SendMessageW(window, WM_ENTERMENULOOP, TRUE, 0);
    BOOL success = TRUE;
    while (menus.tracking && AppWindow() == window) {
        MSG message;
        BOOL got = GetMessageW(&message, NULL, 0, 0);
        if (got <= 0) {
            if (!got) PostQuitMessage((int)message.wParam);
            success = FALSE;
            break;
        }
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
    if (menus.tracking) close_menu(!(flags & TPM_NONOTIFY));
    unsigned command = menus.popupCommand;
    menus.popup = NULL;
    menus.popupOwner = NULL;
    if (!success) return FALSE;
    if (flags & TPM_RETURNCMD) return (BOOL)command;
    if (!(flags & TPM_NONOTIFY) && command && AppWindow() == window)
        SendMessageW(window, WM_COMMAND, MAKEWPARAM(command, 0), 0);
    return TRUE;
}

static HWND next_tab(const Dialog *d, HWND from, BOOL previous)
{
    unsigned n = d->count, start = n;
    for (unsigned i = 0; i < n; ++i)
        if (d->item[i] == from) { start = i; break; }
    for (unsigned step = 1; step <= n; ++step) {
        unsigned i = previous ? (start + n - step) % n : (start + step - (start == n)) % n;
        HWND item = d->item[i];
        LONG_PTR style = GetWindowLongPtrW(item, GWL_STYLE);
        if ((style & (WS_VISIBLE | WS_TABSTOP | WS_DISABLED)) == (WS_VISIBLE | WS_TABSTOP)) return item;
    }
    return NULL;
}

HWND WINAPI GetNextDlgTabItem(HWND window, HWND control, BOOL previous)
{
    const Dialog *d = find_dialog(window);
    if (!d || (control && GetParent(control) != window)) return NULL;
    return next_tab(d, control, previous);
}

static BOOL close_box(const Dialog *d)
{
    return !d->parent && (d->style & (WS_CAPTION | WS_SYSMENU)) == (WS_CAPTION | WS_SYSMENU);
}

static RECT close_rect(const Dialog *d)
{
    return (RECT){d->width - CaptionHeight + 2, 2, d->width - 2, CaptionHeight - 2};
}

static void paint_dialog(const Dialog *d, HWND window)
{
    PAINTSTRUCT paint;
    HDC dc = BeginPaint(window, &paint);
    if (!dc) return;
    if (d->caption) {
        RECT header = {0, 0, d->width, d->caption};
        fill_client(&header, 0x174782);
        header.left += 5;
        header.right -= 5;
        if (close_box(d)) {
            RECT close = close_rect(d);
            fill_client(&close, d->closePressed ? 0xa33a40 : 0x763743);
            draw_label(dc, L"X", close, RGB(255, 255, 255), DT_CENTER | DT_NOPREFIX);
            header.right = close.left - 2;
        }
        draw_label(dc, d->title, header, RGB(255, 255, 255), DT_NOPREFIX);
    }
    EndPaint(window, &paint);
}

static BOOL set_title(Dialog *d, LPCWSTR title)
{
    unsigned n = 0;
    if (!title) title = L"";
    while (n < MaxTitle && title[n]) ++n;
    if (n == MaxTitle) {
        SetLastError(ERROR_INSUFFICIENT_BUFFER);
        return FALSE;
    }
    memcpy(d->title, title, (n + 1) * sizeof(WCHAR));
    AppInvalidate();
    return TRUE;
}

BOOL WINAPI EndDialog(HWND window, INT_PTR result)
{
    Dialog *d = find_dialog(window);
    if (!d) return AppEndDialogA(window, result);
    if (!d->modal) {
        SetLastError(ERROR_INVALID_WINDOW_HANDLE);
        return FALSE;
    }
    if (!d->ending) {
        d->result = result;
        d->ending = TRUE;
        ShowWindow(window, SW_HIDE);
    }
    return TRUE;
}

LRESULT WINAPI DefDlgProcW(HWND window, UINT message, WPARAM wp, LPARAM lp)
{
    Dialog *d = find_dialog(window);
    if (!d) return 0;
    INT_PTR handled = d->callback(window, message, wp, lp);
    if (message == WM_DESTROY) {
        if (!d->parent) {
            AppDialogDetachMenu(window);
            shiftDown = FALSE;
        }
        d->window = NULL;
        if (d->font) {
            DeleteObject(d->font);
            d->font = NULL;
        }
        if (!d->modal) d->callback = NULL;
        return handled;
    }
    if (handled || d->window != window) return handled;
    switch (message) {
    case WM_PAINT:
        if (d->parent) return 0;
        paint_dialog(d, window);
        return TRUE;
    case WM_GETFONT:
        return (LRESULT)d->font;
    case WM_SETTEXT:
        return set_title(d, (LPCWSTR)lp);
    case WM_GETTEXTLENGTH:
        return lstrlenW(d->title);
    case WM_GETTEXT: {
        if (!wp || !lp) return 0;
        unsigned n = (unsigned)lstrlenW(d->title);
        if (wp <= n) n = (unsigned)wp - 1;
        LPWSTR dest = (LPWSTR)lp;
        memcpy(dest, d->title, n * sizeof(WCHAR));
        dest[n] = 0;
        return n;
    }
    case WM_CLOSE:
        if (!d->modal) return DestroyWindow(window);
        return SendMessageW(window, WM_COMMAND, MAKEWPARAM(IDCANCEL, BN_CLICKED),
                            (LPARAM)GetDlgItem(window, IDCANCEL));
    case WM_COMMAND:
        if (d->modal && HIWORD(wp) == BN_CLICKED && (LOWORD(wp) == IDOK || LOWORD(wp) == IDCANCEL))
            return EndDialog(window, LOWORD(wp));
        break;
    case DM_GETDEFID:
        return d->defaultId ? MAKELRESULT(d->defaultId, DC_HASDEFID) : 0;
    case DM_SETDEFID:
        d->defaultId = LOWORD(wp);
        return TRUE;
    case WM_NEXTDLGCTL: {
        HWND focus = lp ? (HWND)wp : next_tab(d, GetFocus(), wp != 0);
        if (focus && GetParent(focus) == window) SetFocus(focus);
        return 0;
    }
    case WM_LBUTTONDOWN: {
        RECT close = close_rect(d);
        if (close_box(d) && inside(&close, (SHORT)LOWORD(lp), (SHORT)HIWORD(lp))) {
            d->closePressed = TRUE;
            SetCapture(window);
            AppInvalidate();
            return TRUE;
        }
        break;
    }
    case WM_KILLFOCUS:
        shiftDown = FALSE;
        // fall through: deactivate a pending close-box click
    case WM_LBUTTONUP:
        if (d->closePressed) {
            RECT close = close_rect(d);
            d->closePressed = FALSE;
            ReleaseCapture();
            AppInvalidate();
            if (message == WM_LBUTTONUP && inside(&close, (SHORT)LOWORD(lp), (SHORT)HIWORD(lp)))
                SendMessageW(window, WM_CLOSE, 0, 0);
            return TRUE;
        }
        break;
    }
    return 0;
}

BOOL WINAPI IsDialogMessageW(HWND window, LPMSG message)
{
    const Dialog *d = find_dialog(window);
    if (!d || !message) return FALSE;
    UINT type = message->message;
    if (type != WM_KEYDOWN && type != WM_SYSKEYDOWN && type != WM_CHAR) return FALSE;
    HWND focus = GetFocus();
    BOOL ownsFocus = focus && descendant(window, focus);
    if (!descendant(window, message->hwnd) &&
        !(d->parent && message->hwnd == AppWindow() && ownsFocus)) return FALSE;
    LRESULT code = ownsFocus && focus != window ?
        SendMessageW(focus, WM_GETDLGCODE, message->wParam, (LPARAM)message) : 0;
    if (type == WM_CHAR) {
        if (!(code & (DLGC_WANTCHARS | DLGC_WANTMESSAGE))) return FALSE;
        SendMessageW(focus, type, message->wParam, message->lParam);
        return TRUE;
    }
    if (code & DLGC_WANTMESSAGE) return FALSE;
    switch (message->wParam) {
    case VK_TAB:
        if (code & DLGC_WANTTAB) return FALSE;
        SendMessageW(window, WM_NEXTDLGCTL, shiftDown, FALSE);
        return TRUE;
    case VK_ESCAPE:
        SendMessageW(window, WM_COMMAND, MAKEWPARAM(IDCANCEL, BN_CLICKED), (LPARAM)GetDlgItem(window, IDCANCEL));
        return TRUE;
    case VK_RETURN: {
        unsigned id = code & (DLGC_DEFPUSHBUTTON | DLGC_UNDEFPUSHBUTTON) ?
                      (unsigned)GetDlgCtrlID(focus) : d->defaultId;
        if (!id) id = IDOK;
        HWND button = GetDlgItem(window, id);
        if (!button || IsWindowEnabled(button))
            SendMessageW(window, WM_COMMAND, MAKEWPARAM(id, BN_CLICKED), (LPARAM)button);
        return TRUE;
    }
    case VK_LEFT:
    case VK_RIGHT:
    case VK_UP:
    case VK_DOWN:
        if (code & DLGC_WANTARROWS) {
            SendMessageW(focus, type, message->wParam, message->lParam);
            return TRUE;
        }
        break;
    }
    return FALSE;
}

static void dialog_scale(Dialog *d, const DialogTemplate *tpl, int chrome)
{
    int width = max_int(1, WinWidth);
    int height = max_int(1, WinHeight - chrome);
    int sx = min_int(ScaleOne, (int)((int64_t)width * 4 * ScaleOne / (tpl->width * d->baseX)));
    int sy = min_int(ScaleOne, (int)((int64_t)height * 8 * ScaleOne / (tpl->height * d->baseY)));
    // Keep native units unless the template itself exceeds the surface.
    d->scaleX = d->scaleY = max_int(1, min_int(sx, sy));
}

static HFONT child_font(const Dialog *d, const DialogTemplate *tpl)
{
    LOGFONTW font = {
        .lfHeight = -max_int(1, dy(d, 8)),
        .lfWidth = max_int(1, dx(d, 4)),
        .lfWeight = (LONG)tpl->weight,
        .lfItalic = (BYTE)tpl->italic,
        .lfCharSet = (BYTE)tpl->charset,
    };
    unsigned n = (unsigned)min_int((int)tpl->face.length, LF_FACESIZE - 1);
    memcpy(font.lfFaceName, tpl->face.text, n * sizeof(WCHAR));
    return CreateFontIndirectW(&font);
}

static HWND create_dialog(HINSTANCE module, const void *data, unsigned length, HWND owner,
                          DLGPROC callback, LPARAM param, BOOL modal, Dialog **modalState)
{
    DWORD error = ERROR_INVALID_PARAMETER;
    if (!data || ((uintptr_t)data & 3) || !callback) goto fail;
    error = ERROR_CALL_NOT_IMPLEMENTED;
    if (!own_module(module)) goto fail;
    if (!module) module = AppModule;
    Reader r = {.data = data, .left = length};
    DialogTemplate tpl;
    error = ERROR_INVALID_DATA;
    if (!read_dialog(&r, &tpl)) goto fail;
    BOOL childDialog = (tpl.style & WS_CHILD) != 0;
    if (!dialog_class(&tpl.cls) || (!tpl.menu.numeric && tpl.menu.length) ||
        (childDialog ? (modal || !owner || !AppWindow() || !descendant(AppWindow(), owner) ||
                         tpl.menu.numeric) : (owner || AppWindow()))) {
        error = ERROR_CALL_NOT_IMPLEMENTED;
        goto fail;
    }
    // Validate the complete template before opening the surface. The indirect
    // APIs have no length parameter: their caller supplies readable storage.
    Reader items = r;
    for (unsigned i = 0; i < tpl.count; ++i) {
        ItemTemplate item;
        if (!read_item(&r, tpl.extended, &item) || item.width < 0 || item.height < 0) goto fail;
        if (item.extra || item.title.numeric || !child_class(&item.cls)) {
            error = ERROR_CALL_NOT_IMPLEMENTED;
            goto fail;
        }
    }
    Dialog *d = free_dialog();
    if (!d) {
        error = ERROR_NOT_ENOUGH_MEMORY;
        goto fail;
    }
    HMENU menu = tpl.menu.numeric ? LoadMenuW(module, MAKEINTRESOURCEW(tpl.menu.ordinal)) : NULL;
    if (tpl.menu.numeric && !menu) return NULL;
    d->callback = callback;
    d->parent = owner;
    d->font = NULL;
    d->count = 0;
    d->defaultId = 0;
    d->modal = modal;
    d->ending = d->closePressed = FALSE;
    d->result = 0;
    d->style = tpl.style;
    d->caption = !childDialog && (tpl.style & WS_CAPTION) == WS_CAPTION ? CaptionHeight : 0;
    // The installed fixed-pitch GUI face has an 8 by 16 native cell.
    int point = min_int(72, max_int(1, (int)tpl.point));
    d->baseX = max_int(1, (8 * point + 4) / 8);
    d->baseY = max_int(1, (16 * point + 4) / 8);
    int offset = d->caption + (menu ? MenuHeight : 0);
    dialog_scale(d, &tpl, offset);
    d->width = max_int(1, dx(d, tpl.width));
    int height = offset + max_int(1, dy(d, tpl.height));
    memcpy(d->title, tpl.title.text, (tpl.title.length + 1) * sizeof(WCHAR));
    DWORD style = tpl.style & ~WS_VISIBLE;
    HWND window = childDialog ?
        AppChildCreateEx(MAKEINTRESOURCEW(32770), d->title, style, tpl.exStyle, dx(d, tpl.x),
                         dy(d, tpl.y), d->width, height, owner, NULL, module, NULL) :
        AppCreateDialogW(DefDlgProcW, d->title, style, d->width, height, module);
    if (!window) {
        if (menu) DestroyMenu(menu);
        d->callback = NULL;
        return NULL;
    }
    d->window = window;
    if (childDialog) {
        SetLastError(ERROR_SUCCESS);
        if (!SetWindowLongPtrW(window, GWLP_WNDPROC, (LONG_PTR)DefDlgProcW) && GetLastError())
            goto fail_window;
    }
    if (tpl.style & DS_SETFONT) {
        d->font = child_font(d, &tpl);
        if (!d->font) {
            SetLastError(ERROR_NOT_ENOUGH_MEMORY);
            goto fail_window;
        }
    }
    if (menu && !SetMenu(window, menu)) {
        DestroyMenu(menu);
        goto fail_window;
    }
    for (unsigned i = 0; i < tpl.count; ++i) {
        ItemTemplate item;
        if (!read_item(&items, tpl.extended, &item)) goto fail_window;
        LPCWSTR cls = child_class(&item.cls);
        int x = dx(d, item.x), y = dy(d, item.y);
        HWND child = AppChildCreateEx(cls, item.title.text, item.style | WS_CHILD, item.exStyle,
                                     x, y + offset, max_int(1, dx(d, item.x + item.width) - x),
                                     max_int(1, dy(d, item.y + item.height) - y), window,
                                     (HMENU)(INT_PTR)(LONG)item.id, module, NULL);
        if (!child) goto fail_window;
        d->item[d->count++] = child;
        if (d->font) SendMessageW(child, WM_SETFONT, (WPARAM)d->font, FALSE);
        if ((item.style & BS_TYPEMASK) == BS_DEFPUSHBUTTON &&
            (SendMessageW(child, WM_GETDLGCODE, 0, 0) & DLGC_DEFPUSHBUTTON))
            d->defaultId = item.id;
    }
    HWND focus = next_tab(d, NULL, FALSE);
    BOOL setFocus = callback(window, WM_INITDIALOG, (WPARAM)focus, param) != 0;
    if (d->window != window) {
        if (modal) d->callback = NULL;
        return NULL;
    }
    if (!d->ending) {
        if (modal || (tpl.style & WS_VISIBLE)) {
            ShowWindow(window, SW_SHOW);
            if (setFocus && focus) SetFocus(focus);
        }
    }
    if (modalState) *modalState = d;
    return window;

fail_window:
    error = GetLastError();
    // WM_INITDIALOG never ran, so do not notify an uninitialized procedure.
    AppDialogDetachMenu(window);
    d->window = NULL;
    DestroyWindow(window);
    if (d->font) {
        DeleteObject(d->font);
        d->font = NULL;
    }
    d->callback = NULL;
fail:
    SetLastError(error);
    return NULL;
}

static const void *dialog_resource(HINSTANCE module, LPCWSTR name, unsigned *length)
{
    if (!name || !IS_INTRESOURCE(name) || !own_module(module)) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return NULL;
    }
    const void *data = AppResource(5, (unsigned)(ULONG_PTR)name, length); // RT_DIALOG
    if (!data) SetLastError(ERROR_RESOURCE_NAME_NOT_FOUND);
    return data;
}

HWND WINAPI CreateDialogParamW(HINSTANCE module, LPCWSTR name, HWND owner,
                               DLGPROC callback, LPARAM param)
{
    unsigned length;
    const void *data = dialog_resource(module, name, &length);
    return data ? create_dialog(module, data, length, owner, callback, param, FALSE, NULL) : NULL;
}

HWND WINAPI CreateDialogIndirectParamW(HINSTANCE module, LPCDLGTEMPLATEW data, HWND owner,
                                       DLGPROC callback, LPARAM param)
{
    return create_dialog(module, data, MaxIndirectBytes, owner, callback, param, FALSE, NULL);
}

static INT_PTR run_modal(HINSTANCE module, const void *data, unsigned length, HWND owner,
                         DLGPROC callback, LPARAM param)
{
    Dialog *d;
    HWND window = create_dialog(module, data, length, owner, callback, param, TRUE, &d);
    if (!window) return -1;
    INT_PTR result = 0;
    while (d->window == window && !d->ending) {
        MSG message;
        BOOL got = GetMessageW(&message, NULL, 0, 0);
        if (got <= 0) {
            if (!got) PostQuitMessage((int)message.wParam);
            result = -1;
            break;
        }
        if (!IsDialogMessageW(window, &message)) {
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
    }
    if (d->ending) result = d->result;
    if (d->window == window && !DestroyWindow(window)) return -1;
    d->callback = NULL;
    return result;
}

INT_PTR WINAPI DialogBoxParamW(HINSTANCE module, LPCWSTR name, HWND owner,
                               DLGPROC callback, LPARAM param)
{
    unsigned length;
    const void *data = dialog_resource(module, name, &length);
    return data ? run_modal(module, data, length, owner, callback, param) : -1;
}

INT_PTR WINAPI DialogBoxIndirectParamW(HINSTANCE module, LPCDLGTEMPLATEW data, HWND owner,
                                       DLGPROC callback, LPARAM param)
{
    return run_modal(module, data, MaxIndirectBytes, owner, callback, param);
}
