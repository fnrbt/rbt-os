#define WINUSERAPI
#define WINGDIAPI
#define WINADVAPI
#define WINMMAPI
#define _GDI32_
// Global memory and code-page conversion use kernel32; last error belongs to
// the projected USER32 session, not to the kernel32 binding.
#define SetLastError KernelSetLastError
#include <windows.h>
#undef SetLastError

extern void WINAPI SetLastError(DWORD error);
extern HWND AppWindow(void);

enum { AnsiText, WideText, TextFormats, MaxTextBytes = 65536 };

typedef struct {
    HGLOBAL memory;
    int units;
    BOOL synthesized;
} Text;

// Writable USER32 pages are private to the single-thread app launch. No
// clipboard contents, owner or memory handle are shared with other launches.
static struct {
    BOOL open;
    HWND window;
    Text text[TextFormats];
} clipboard;

static BOOL clipboard_error(DWORD error)
{
    SetLastError(error);
    return FALSE;
}

BOOL WINAPI OpenClipboard(HWND window)
{
    if (window && window != AppWindow()) return clipboard_error(ERROR_INVALID_WINDOW_HANDLE);
    if (clipboard.open && window != clipboard.window) return clipboard_error(ERROR_ACCESS_DENIED);
    clipboard.open = TRUE;
    clipboard.window = window;
    return TRUE;
}

BOOL WINAPI CloseClipboard(void)
{
    if (!clipboard.open) return clipboard_error(ERROR_CLIPBOARD_NOT_OPEN);
    clipboard.open = FALSE;
    clipboard.window = NULL;
    return TRUE;
}

static BOOL discard(Text *text)
{
    if (text->memory && GlobalFree(text->memory)) return clipboard_error(ERROR_INVALID_HANDLE);
    *text = (Text){0};
    return TRUE;
}

BOOL WINAPI EmptyClipboard(void)
{
    if (!clipboard.open) return clipboard_error(ERROR_CLIPBOARD_NOT_OPEN);
    return discard(&clipboard.text[AnsiText]) && discard(&clipboard.text[WideText]);
}

static int text_format(UINT format)
{
    if (format == CF_TEXT) return AnsiText;
    if (format == CF_UNICODETEXT) return WideText;
    return -1;
}

static int text_units(HGLOBAL memory, int format)
{
    SIZE_T bytes = GlobalSize(memory);
    if (!bytes || bytes > MaxTextBytes) return 0;
    const void *data = GlobalLock(memory);
    if (!data) return 0;
    int units = 0;
    if (format == WideText) {
        const WCHAR *wide = data;
        for (SIZE_T i = 0; i < bytes / sizeof(*wide); ++i) {
            if (!wide[i]) { units = (int)i + 1; break; }
        }
    } else {
        const char *ansi = data;
        for (SIZE_T i = 0; i < bytes; ++i) {
            if (!ansi[i]) { units = (int)i + 1; break; }
        }
    }
    GlobalUnlock(memory);
    return units;
}

HANDLE WINAPI SetClipboardData(UINT format, HANDLE data)
{
    if (!clipboard.open) {
        SetLastError(ERROR_CLIPBOARD_NOT_OPEN);
        return NULL;
    }
    int index = text_format(format);
    if (index < 0) {
        SetLastError(ERROR_NOT_SUPPORTED);
        return NULL;
    }
    Text *dest = &clipboard.text[index], *other = &clipboard.text[1 - index];
    if (!data || data == other->memory) {
        SetLastError(ERROR_INVALID_HANDLE);
        return NULL;
    }
    int units = text_units(data, index);
    if (!units) {
        SetLastError(ERROR_INVALID_DATA);
        return NULL;
    }
    if (other->synthesized && !discard(other)) return NULL;
    if (data != dest->memory && !discard(dest)) return NULL;
    // Ownership transfers only on success; getters return borrowed handles.
    *dest = (Text){data, units, FALSE};
    return data;
}

static int convert(int format, const void *src, int src_units, void *dest, int dest_units)
{
    if (format == WideText)
        return MultiByteToWideChar(CP_ACP, 0, src, src_units, dest, dest_units);
    return WideCharToMultiByte(CP_ACP, 0, src, src_units, dest, dest_units, NULL, NULL);
}

static HGLOBAL synthesize(int format, const Text *source, Text *dest)
{
    const void *input = GlobalLock(source->memory);
    if (!input) {
        SetLastError(ERROR_INVALID_HANDLE);
        return NULL;
    }
    int units = convert(format, input, source->units, NULL, 0);
    SIZE_T bytes = (SIZE_T)units * (format == WideText ? sizeof(WCHAR) : 1);
    if (!units || bytes > MaxTextBytes) {
        GlobalUnlock(source->memory);
        SetLastError(units ? ERROR_NOT_ENOUGH_MEMORY : ERROR_NO_UNICODE_TRANSLATION);
        return NULL;
    }
    HGLOBAL result = GlobalAlloc(GMEM_MOVEABLE, bytes);
    if (!result) {
        GlobalUnlock(source->memory);
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return NULL;
    }
    void *output = GlobalLock(result);
    int written = output ? convert(format, input, source->units, output, units) : 0;
    if (output) GlobalUnlock(result);
    GlobalUnlock(source->memory);
    if (written != units) {
        GlobalFree(result);
        SetLastError(output ? ERROR_NO_UNICODE_TRANSLATION : ERROR_INVALID_HANDLE);
        return NULL;
    }
    *dest = (Text){result, units, TRUE};
    return result;
}

HANDLE WINAPI GetClipboardData(UINT format)
{
    if (!clipboard.open) {
        SetLastError(ERROR_CLIPBOARD_NOT_OPEN);
        return NULL;
    }
    int index = text_format(format);
    if (index < 0) return NULL;
    Text *dest = &clipboard.text[index];
    const Text *other = &clipboard.text[1 - index];
    if (dest->memory || !other->memory) return dest->memory;
    return synthesize(index, other, dest);
}

BOOL WINAPI IsClipboardFormatAvailable(UINT format)
{
    return text_format(format) >= 0 && (clipboard.text[AnsiText].memory || clipboard.text[WideText].memory);
}
