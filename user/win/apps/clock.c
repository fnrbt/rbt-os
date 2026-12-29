#define WINUSERAPI
#define WINGDIAPI
#define WINBASEAPI
#define WINADVAPI
#define WINMMAPI
#include <windows.h>
#include <stdarg.h>
#include <string.h>

extern const unsigned char *AppResource(unsigned type, unsigned id, unsigned *len);
extern unsigned long long AppEpochMillis(void);
extern void AppFill(int x, int y, int w, int h, unsigned xrgb);
extern void AppInvalidate(void);
extern HWND WINAPI AppCreateDialog(DLGPROC bridge);

extern HINSTANCE AppModuleBase(void);
#define APP_MODULE AppModuleBase()
#define STOCK_ARROW ((HCURSOR)(ULONG_PTR)32512)

enum { ClassCapacity = 64, TextCapacity = 256, CloseX = 278, CloseY = 13, CloseW = 28, CloseH = 26 };

static struct {
    char name[ClassCapacity];
    HINSTANCE module;
    WNDPROC proc;
} dialogClass;

static struct {
    HWND window;
    WNDPROC proc;
    DLGPROC callback;
    INT_PTR result;
    DWORD style;
    BOOL closePressed;
    char title[TextCapacity];
} dialog;

// Printable ASCII rows from the compositor's lib/graphics/font.fs (one MSB-first byte per row).
static const unsigned char font[][16] = {
#include "clock-font.inc"
};
_Static_assert(sizeof(font) == (127 - 32) * 16, "clock font coverage");

static void text_at(int x, int y, const char *text, unsigned len, int scale, unsigned color)
{
    for (unsigned i = 0; i < len; ++i, x += 8 * scale) {
        unsigned c = (unsigned char)text[i];
        if (c < 32 || c >= 127) c = '?';
        for (int row = 0; row < 16; ++row) {
            unsigned bits = font[c - 32][row];
            int col = 0;
            while (bits) {
                while (!(bits & 128)) { bits <<= 1; ++col; }
                int first = col;
                do { bits = (bits << 1) & 255; ++col; } while (bits & 128);
                AppFill(x + first * scale, y + row * scale, (col - first) * scale, scale, color);
            }
        }
    }
}

static void centered(int y, const char *text, unsigned len, int scale, unsigned color)
{
    text_at((320 - (int)len * 8 * scale) / 2, y, text, len, scale, color);
}

static BOOL has_close(void)
{
    return (dialog.style & (WS_CAPTION | WS_SYSMENU)) == (WS_CAPTION | WS_SYSMENU);
}

static void paint_dialog(HWND window)
{
    PAINTSTRUCT paint;
    if (!BeginPaint(window, &paint)) return;

    AppFill(0, 0, 320, 200, 0x09121e);
    AppFill(8, 8, 304, 184, 0x42637f);
    AppFill(9, 9, 302, 182, 0x0e1d2d);
    if ((dialog.style & WS_CAPTION) == WS_CAPTION) {
        AppFill(9, 9, 302, 34, 0x203c57);
        AppFill(9, 42, 302, 1, 0x4e7796);
        AppFill(18, 20, 3, 12, 0x66dfd6);
        const char *label = dialogClass.name[0] ? dialogClass.name : "Dialog";
        unsigned len = (unsigned)strlen(label);
        text_at(29, 18, label, len > 30 ? 30 : len, 1, 0xe8f3ff);
        if (has_close()) {
            AppFill(CloseX, CloseY, CloseW, CloseH, dialog.closePressed ? 0x7f283e : 0x532e44);
            text_at(CloseX + 10, CloseY + 5, "X", 1, 1, 0xffd6da);
        }
    }
    AppFill(16, 52, 288, 130, 0x243e54);
    AppFill(17, 53, 286, 128, 0x132438);

    const char *caption = dialog.title;
    unsigned len = (unsigned)strlen(caption);
    // Lay out the genuine timer caption's date and time separately; don't reconstruct either.
    if (len == 19 && caption[4] == '-' && caption[7] == '-' && caption[10] == ' ' &&
        caption[13] == ':' && caption[16] == ':') {
        centered(65, caption, 10, 1, 0x9ec4dd);
        centered(96, caption + 11, 8, 3, 0xe8f3ff);
        AppFill(72, 163, 51, 1, 0x40647e);
        AppFill(197, 163, 51, 1, 0x40647e);
        centered(156, "UTC", 3, 1, 0x66dfd6);
    } else {
        for (unsigned i = 0, row = 0; i < len && row < 6; i += 34, ++row) {
            unsigned n = len - i;
            centered(62 + (int)row * 18, caption + i, n > 34 ? 34 : n, 1, 0xe8f3ff);
        }
    }
    EndPaint(window, &paint);
}

static BOOL set_caption(const char *title)
{
    if (!title) title = "";
    unsigned n = 0;
    BOOL changed = FALSE;
    for (; n < sizeof(dialog.title) && title[n]; ++n)
        changed |= dialog.title[n] != title[n];
    if (n == sizeof(dialog.title)) {
        SetLastError(ERROR_INSUFFICIENT_BUFFER);
        return FALSE;
    }
    if (changed || dialog.title[n]) {
        memcpy(dialog.title, title, n + 1);
        AppInvalidate();
    }
    return TRUE;
}

static BOOL close_hit(LPARAM lparam)
{
    int x = (SHORT)LOWORD(lparam), y = (SHORT)HIWORD(lparam);
    return x >= CloseX && x < CloseX + CloseW && y >= CloseY && y < CloseY + CloseH;
}

LRESULT WINAPI DefDlgProcA(HWND window, UINT msg, WPARAM w, LPARAM l)
{
    if (!window || window != dialog.window) return 0;
    INT_PTR handled = dialog.callback(window, msg, w, l);
    if (handled) return handled;
    switch (msg) {
    case WM_SETTEXT:
        return set_caption((LPCSTR)l);
    case WM_PAINT:
        paint_dialog(window);
        return 1;
    case WM_CLOSE:
        return EndDialog(window, IDCANCEL);
    case WM_LBUTTONDOWN:
        if (has_close() && close_hit(l)) {
            dialog.closePressed = TRUE;
            AppInvalidate();
            return 1;
        }
        break;
    case WM_LBUTTONUP:
    case WM_KILLFOCUS:
        if (dialog.closePressed) {
            dialog.closePressed = FALSE;
            if (msg == WM_LBUTTONUP && close_hit(l)) return DefDlgProcA(window, WM_CLOSE, 0, 0);
            AppInvalidate();
            return 1;
        }
        break;
    }
    return 0;
}

static INT_PTR CALLBACK dialog_bridge(HWND window, UINT msg, WPARAM w, LPARAM l)
{
    if (window != dialog.window) return FALSE;
    LRESULT handled = dialog.proc(window, msg, w, l);
    if (msg == WM_DESTROY) dialog.window = NULL;
    return handled;
}

BOOL WINAPI SetWindowTextA(HWND window, LPCSTR title)
{
    if (!window || window != dialog.window) {
        SetLastError(ERROR_INVALID_WINDOW_HANDLE);
        return FALSE;
    }
    return dialog.proc(window, WM_SETTEXT, 0, (LPARAM)title) != 0;
}

BOOL AppEndDialogA(HWND window, INT_PTR result)
{
    if (!window || window != dialog.window) {
        SetLastError(ERROR_INVALID_WINDOW_HANDLE);
        return FALSE;
    }
    if (!DestroyWindow(window)) return FALSE;
    dialog.result = result;
    return TRUE;
}

ATOM WINAPI RegisterClassA(const WNDCLASSA *cls)
{
    if (!cls || !cls->lpfnWndProc || !cls->lpszClassName || IS_INTRESOURCE(cls->lpszClassName) ||
        !cls->lpszClassName[0]) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return 0;
    }
    if (dialogClass.name[0]) {
        SetLastError(ERROR_CLASS_ALREADY_EXISTS);
        return 0;
    }
    if (cls->style || cls->cbClsExtra || cls->cbWndExtra != DLGWINDOWEXTRA || cls->lpszMenuName ||
        cls->hIcon || (cls->hCursor && cls->hCursor != STOCK_ARROW) ||
        (cls->hbrBackground && cls->hbrBackground != (HBRUSH)(ULONG_PTR)(COLOR_WINDOW + 1))) {
        SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
        return 0;
    }
    unsigned n = 0;
    while (n < ClassCapacity && (unsigned char)cls->lpszClassName[n] < 128 && cls->lpszClassName[n]) ++n;
    if (n == ClassCapacity || cls->lpszClassName[n]) {
        SetLastError(ERROR_INVALID_NAME);
        return 0;
    }
    memcpy(dialogClass.name, cls->lpszClassName, n + 1);
    dialogClass.module = cls->hInstance;
    dialogClass.proc = cls->lpfnWndProc;
    return 0xc000;
}

HCURSOR WINAPI LoadCursorW(HINSTANCE module, LPCWSTR name)
{
    // The compositor owns the pointer; its default arrow is the only stock cursor projected.
    if (!module && (ULONG_PTR)name == (ULONG_PTR)STOCK_ARROW) return STOCK_ARROW;
    SetLastError(ERROR_RESOURCE_NAME_NOT_FOUND);
    return NULL;
}

HCURSOR WINAPI LoadCursorA(HINSTANCE module, LPCSTR name)
{
    return LoadCursorW(module, (LPCWSTR)name);
}

static WORD word_at(const unsigned char *p)
{
    return (WORD)(p[0] | ((unsigned)p[1] << 8));
}

struct TemplateName {
    const unsigned char *text;
    unsigned len;
    WORD ordinal;
    BOOL numeric;
};

static BOOL template_name(const unsigned char **next, const unsigned char *end, struct TemplateName *name)
{
    const unsigned char *p = *next;
    if (end - p < 2) return FALSE;
    *name = (struct TemplateName){.text = p};
    if (word_at(p) == 0xffff) {
        if (end - p < 4) return FALSE;
        name->numeric = TRUE;
        name->ordinal = word_at(p + 2);
        *next = p + 4;
        return TRUE;
    }
    while (end - p >= 2) {
        if (!word_at(p)) {
            *next = p + 2;
            return TRUE;
        }
        ++name->len;
        p += 2;
    }
    return FALSE;
}

static unsigned lower_ascii(unsigned c)
{
    return c >= 'A' && c <= 'Z' ? c + ('a' - 'A') : c;
}

static BOOL class_matches(struct TemplateName name, HINSTANCE module)
{
    if (!dialogClass.proc || name.len != strlen(dialogClass.name) ||
        dialogClass.module != module) return FALSE;
    for (unsigned i = 0; i < name.len; ++i) {
        if (lower_ascii(word_at(name.text + i * 2)) != lower_ascii((unsigned char)dialogClass.name[i]))
            return FALSE;
    }
    return TRUE;
}

static DWORD read_dialog(const unsigned char *data, unsigned len, HINSTANCE module)
{
    if (len < 18) return ERROR_INVALID_DATA;
    if (word_at(data + 2) == 0xffff) return ERROR_CALL_NOT_IMPLEMENTED; // extended template
    DWORD style = (DWORD)word_at(data) | ((DWORD)word_at(data + 2) << 16);
    if (word_at(data + 8) || (style & WS_CHILD)) return ERROR_CALL_NOT_IMPLEMENTED;

    const unsigned char *p = data + 18, *end = data + len;
    struct TemplateName menu, cls, title;
    if (!template_name(&p, end, &menu) || !template_name(&p, end, &cls) ||
        !template_name(&p, end, &title) || title.numeric) return ERROR_INVALID_DATA;
    if (menu.numeric || menu.len) return ERROR_CALL_NOT_IMPLEMENTED;
    if (style & DS_SETFONT) {
        struct TemplateName face;
        if (end - p < 2) return ERROR_INVALID_DATA;
        p += 2; // point size; the projection uses its own bitmap font
        if (!template_name(&p, end, &face) || face.numeric) return ERROR_INVALID_DATA;
    }

    if ((cls.numeric && cls.ordinal == 0x8002) || (!cls.numeric && !cls.len))
        dialog.proc = DefDlgProcA;
    else if (!cls.numeric && class_matches(cls, module))
        dialog.proc = dialogClass.proc;
    else
        return ERROR_CANNOT_FIND_WND_CLASS;

    if (title.len >= TextCapacity) return ERROR_INSUFFICIENT_BUFFER;
    for (unsigned i = 0; i < title.len; ++i) {
        WORD c = word_at(title.text + i * 2);
        if (c >= 128) return ERROR_NO_UNICODE_TRANSLATION;
        dialog.title[i] = (char)c;
    }
    dialog.title[title.len] = '\0';
    dialog.style = style;
    return ERROR_SUCCESS;
}

INT_PTR WINAPI DialogBoxParamA(HINSTANCE module, LPCSTR id, HWND parent, DLGPROC callback, LPARAM init)
{
    DWORD error;
    if (!callback || !id) error = ERROR_INVALID_PARAMETER;
    else if (dialog.window || parent || !IS_INTRESOURCE(id) || (module && module != APP_MODULE))
        error = ERROR_CALL_NOT_IMPLEMENTED;
    else {
        unsigned len;
        const unsigned char *data = AppResource(5, (unsigned)(ULONG_PTR)id, &len); // RT_DIALOG
        error = data ? read_dialog(data, len, module ? module : APP_MODULE) : ERROR_RESOURCE_NAME_NOT_FOUND;
    }
    if (error) {
        SetLastError(error);
        return -1;
    }

    dialog.callback = callback;
    dialog.result = 0;
    dialog.closePressed = FALSE;
    dialog.window = AppCreateDialog(dialog_bridge);
    if (!dialog.window) return -1;
    dialog_bridge(dialog.window, WM_INITDIALOG, 0, init);
    while (dialog.window) {
        MSG msg;
        BOOL got = GetMessageW(&msg, NULL, 0, 0);
        if (got <= 0) {
            DestroyWindow(dialog.window);
            return got < 0 ? -1 : dialog.result;
        }
        DispatchMessageW(&msg);
    }
    return dialog.result;
}

VOID WINAPI GetLocalTime(LPSYSTEMTIME time)
{
    // The guest's local zone is UTC. Convert Unix time to a Gregorian civil date.
    unsigned long long millis = AppEpochMillis();
    unsigned long long seconds = millis / 1000;
    unsigned long long days = seconds / 86400;
    unsigned tod = (unsigned)(seconds % 86400);
    // Count days from March 1, then decompose the 400-year leap cycle.
    unsigned long long march = days + 719468;
    unsigned era = (unsigned)(march / 146097), day = (unsigned)(march % 146097);
    unsigned year = (day - day / 1460 + day / 36524 - day / 146096) / 365;
    unsigned doy = day - (365 * year + year / 4 - year / 100);
    unsigned month = (5 * doy + 2) / 153; // March=0 through February=11
    *time = (SYSTEMTIME){
        .wYear = (WORD)(era * 400 + year + (month >= 10)),
        .wMonth = (WORD)(month < 10 ? month + 3 : month - 9),
        .wDayOfWeek = (WORD)((days + 4) % 7),
        .wDay = (WORD)(doy - (153 * month + 2) / 5 + 1),
        .wHour = (WORD)(tod / 3600),
        .wMinute = (WORD)(tod / 60 % 60),
        .wSecond = (WORD)(tod % 60),
        .wMilliseconds = (WORD)(millis % 1000),
    };
}

// Freestanding ANSI subset of wsprintf: decimal, hex, narrow char/string and '%'.
static unsigned format_width(LPCSTR *format)
{
    unsigned size = 0;
    while (**format >= '0' && **format <= '9') {
        if (size < 1024) size = size * 10 + (unsigned)(**format - '0');
        ++*format;
    }
    return size;
}

int WINAPIV wsprintfA(LPSTR out, LPCSTR format, ...)
{
    const unsigned limit = 1023;
    unsigned used = 0;
    va_list ap;
    va_start(ap, format);
    while (*format) {
        char code = *format++;
        if (code != '%' || *format == '%') {
            if (used == limit) goto fail;
            out[used++] = code;
            if (code == '%') ++format;
            continue;
        }
        BOOL left = FALSE, padZero = FALSE, alternate = FALSE;
        for (; *format == '-' || *format == '0' || *format == '#'; ++format) {
            left |= *format == '-';
            padZero |= *format == '0';
            alternate |= *format == '#';
        }
        unsigned width = format_width(&format);
        BOOL precise = *format == '.';
        unsigned precision = 0;
        if (precise) {
            ++format;
            precision = format_width(&format);
        }
        char size = 0;
        if (*format == 'h' || *format == 'l') size = *format++;
        code = *format++;

        char digits[10], prefix[2];
        const char *text = digits + sizeof(digits);
        unsigned len = 0, prefixLen = 0, zeros = 0;
        switch (code) {
        case 's':
            if (size == 'l') goto fail;
            text = va_arg(ap, const char *);
            if (!text) text = "(null)";
            while (len <= limit && (!precise || len < precision) && text[len]) ++len;
            break;
        case 'c':
            if (size == 'l') goto fail;
            digits[0] = (char)va_arg(ap, int);
            text = digits;
            len = 1;
            break;
        case 'd': case 'i': case 'u': case 'x': case 'X': {
            BOOL sign = code == 'd' || code == 'i';
            unsigned value;
            if (sign) {
                LONG v = size == 'l' ? va_arg(ap, LONG) : va_arg(ap, int);
                if (size == 'h') v = (SHORT)v;
                value = (unsigned)v;
                if (v < 0) { prefix[prefixLen++] = '-'; value = 0u - value; }
            } else {
                value = size == 'l' ? va_arg(ap, ULONG) : va_arg(ap, unsigned);
                if (size == 'h') value = (WORD)value;
            }
            unsigned base = (code == 'x' || code == 'X') ? 16 : 10;
            if (alternate && base == 16) { prefix[prefixLen++] = '0'; prefix[prefixLen++] = code; }
            const char *alphabet = code == 'X' ? "0123456789ABCDEF" : "0123456789abcdef";
            do {
                digits[sizeof(digits) - 1 - len++] = alphabet[value % base];
                value /= base;
            } while (value);
            text -= len;
            if (precise && len < precision) zeros = precision - len;
            if (!precise && !left && padZero && len + prefixLen < width) zeros = width - len - prefixLen;
            break;
        }
        default:
            goto fail;
        }
        unsigned content = len + prefixLen + zeros;
        unsigned spaces = width > content ? width - content : 0;
        if (content + spaces > limit - used) goto fail;
        if (!left) for (unsigned i = 0; i < spaces; ++i) out[used++] = ' ';
        for (unsigned i = 0; i < prefixLen; ++i) out[used++] = prefix[i];
        for (unsigned i = 0; i < zeros; ++i) out[used++] = '0';
        for (unsigned i = 0; i < len; ++i) out[used++] = text[i];
        if (left) for (unsigned i = 0; i < spaces; ++i) out[used++] = ' ';
    }
    va_end(ap);
    out[used] = '\0';
    return (int)used;
fail:
    va_end(ap);
    out[used] = '\0';
    return -1;
}
