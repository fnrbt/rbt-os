#define WINUSERAPI
#define WINGDIAPI
#define WINADVAPI
#define WINMMAPI
#define _GDI32_
// Global memory and code-page conversion use kernel32; last error belongs to
// the projected USER32 session, not to the kernel32 binding.
#define SetLastError KernelSetLastError
#define GetLastError KernelGetLastError
#include <windows.h>
#undef SetLastError
#undef GetLastError
#include "../win_protocol.h"

extern void WINAPI SetLastError(DWORD error);
extern DWORD WINAPI GetLastError(void);
extern HWND AppWindow(void);
extern int64_t WindowCall(const uint32_t *words);

enum {
    AnsiText, WideText, TextFormats,
    ExcludeHint = TextFormats, HistoryHint, CloudHint, IgnoreHint, Formats,
    // Registered IDs start at 0xc000; stay clear of RegisterWindowMessageW's.
    RegisteredFormats = 0xc000, HintFormats = 0xc100,
    MaxTextBytes = 65536, MaxTransferUnits = MaxTextBytes / 2 - 1
};

static const char hint_names[Formats - TextFormats][48] = {
    "ExcludeClipboardContentFromMonitorProcessing",
    "CanIncludeInClipboardHistory",
    "CanUploadToCloudClipboard",
    "Clipboard Viewer Ignore",
};

typedef struct {
    HGLOBAL memory;
    int units;
    BOOL synthesized;
} Item;

typedef struct Clipboard {
    BOOL open;
    HWND window;
    unsigned dirty;  // Text formats written since OpenClipboard, by bit.
    BOOL sensitive;  // Holds for the current contents until EmptyClipboard.
    Item item[Formats];
    const struct Clipboard *saved; // The app's own, while a host paste runs.
} Clipboard;

// Writable USER32 pages are private to the single-thread app launch. No
// clipboard contents, owner or memory handle are shared with other launches.
// Only text the app has just written is offered to the host, and only text the
// host has approved comes back; reads never leave this process.
static Clipboard clipboard;

static BOOL clipboard_error(DWORD error)
{
    SetLastError(error);
    return FALSE;
}

static void wipe(volatile void *data, SIZE_T bytes)
{
    volatile BYTE *p = data;
    for (SIZE_T i = 0; i < bytes; ++i) p[i] = 0;
}

static BOOL discard(Item *item)
{
    if (item->memory && GlobalFree(item->memory)) return clipboard_error(ERROR_INVALID_HANDLE);
    *item = (Item){0};
    return TRUE;
}

static void erase(Item *item)
{
    void *data = item->memory ? GlobalLock(item->memory) : NULL;
    if (data) {
        wipe(data, GlobalSize(item->memory));
        GlobalUnlock(item->memory);
    }
    discard(item);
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

static int convert(int format, const void *src, int src_units, void *dest, int dest_units)
{
    if (format == WideText)
        return MultiByteToWideChar(CP_ACP, 0, src, src_units, dest, dest_units);
    return WideCharToMultiByte(CP_ACP, 0, src, src_units, dest, dest_units, NULL, NULL);
}

static HGLOBAL synthesize(int format, const Item *source, Item *dest)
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
    *dest = (Item){result, units, TRUE};
    return result;
}

static BOOL round_trips(const Item *ansi, const Item *wide)
{
    Item back = {0};
    if (!synthesize(WideText, ansi, &back)) return FALSE;
    const WCHAR *a = GlobalLock(back.memory), *b = GlobalLock(wide->memory);
    BOOL same = a && b && back.units == wide->units;
    for (int i = 0; same && i < back.units; ++i) same = a[i] == b[i];
    if (a) GlobalUnlock(back.memory);
    if (b) GlobalUnlock(wide->memory);
    erase(&back);
    return same;
}

// Text crosses the host boundary as UTF-16 without NULs or lone surrogates.
static BOOL transferable(const WCHAR *text, UINT units)
{
    if (!units || units > MaxTransferUnits) return FALSE;
    for (UINT i = 0; i < units; ++i) {
        // The top six bits identify high (0xd800) and low (0xdc00) surrogates.
        const UINT kind = text[i] & 0xfc00u;
        if (!text[i] || kind == 0xdc00) return FALSE;
        if (kind == 0xd800 && (++i == units || (text[i] & 0xfc00u) != 0xdc00)) return FALSE;
    }
    return TRUE;
}

// The host decides what becomes of an offer. The app sees neither a refusal
// nor a changed last error.
static void offer(int format)
{
    const uint32_t window = (uint32_t)(uintptr_t)AppWindow();
    if (!window) return;
    const DWORD error = GetLastError();
    // The app may have changed the memory since SetClipboardData measured it.
    Item source = clipboard.item[format], converted = {0};
    source.units = text_units(source.memory, format);
    if (source.units && format == AnsiText) {
        if (synthesize(WideText, &source, &converted)) converted.units = text_units(converted.memory, WideText);
        source = converted;
    }
    const WCHAR *text = source.units ? GlobalLock(source.memory) : NULL;
    if (text) {
        const UINT units = (UINT)source.units - 1;
        const uint32_t map[8] = {WinClipboardMap, window};
        // The transfer pages exist only once the host has answered 1.
        if (transferable(text, units) && WindowCall(map) == 1) {
            volatile WCHAR *mailbox = (volatile WCHAR *)WIN_CLIPBOARD_BASE;
            const uint32_t bytes = units * sizeof(WCHAR);
            const uint32_t record[8] = {WinClipboardOffer, window, bytes, clipboard.sensitive ? 1 : 0};
            for (UINT i = 0; i < units; ++i) mailbox[i] = text[i];
            WindowCall(record);
            wipe(mailbox, bytes);
        }
        GlobalUnlock(source.memory);
    }
    erase(&converted);
    SetLastError(error);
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
    const unsigned dirty = clipboard.dirty;
    clipboard.open = FALSE;
    clipboard.window = NULL;
    clipboard.dirty = 0;
    // Text written in this session only: an older wide text may still be here.
    if (dirty && !clipboard.saved) offer(dirty & (1u << WideText) ? WideText : AnsiText);
    return TRUE;
}

BOOL WINAPI EmptyClipboard(void)
{
    if (!clipboard.open) return clipboard_error(ERROR_CLIPBOARD_NOT_OPEN);
    clipboard.dirty = 0;
    for (int i = 0; i < Formats; ++i)
        if (!discard(&clipboard.item[i])) return FALSE;
    clipboard.sensitive = FALSE;
    return TRUE;
}

static UINT register_format(const void *name, BOOL wide)
{
    if (!name) return clipboard_error(ERROR_INVALID_PARAMETER);
    for (UINT i = 0; i < ARRAYSIZE(hint_names); ++i) {
        for (UINT j = 0;; ++j) {
            UINT c = wide ? ((const WCHAR *)name)[j] : ((const BYTE *)name)[j];
            UINT expected = (BYTE)hint_names[i][j];
            if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
            if (expected >= 'A' && expected <= 'Z') expected += 'a' - 'A';
            if (c != expected) break;
            if (!c) return HintFormats + i;
        }
    }
    return clipboard_error(ERROR_NOT_SUPPORTED);
}

UINT WINAPI RegisterClipboardFormatW(LPCWSTR name) { return register_format(name, TRUE); }
UINT WINAPI RegisterClipboardFormatA(LPCSTR name) { return register_format(name, FALSE); }

static int format_index(UINT format)
{
    if (format == CF_TEXT) return AnsiText;
    if (format == CF_UNICODETEXT) return WideText;
    if (format >= HintFormats && format < HintFormats + ARRAYSIZE(hint_names))
        return (int)(format - HintFormats) + TextFormats;
    return -1;
}

// Only an explicit DWORD 1 for history or cloud leaves contents unrestricted.
static BOOL hint_allows(int index, HGLOBAL memory)
{
    if ((index != HistoryHint && index != CloudHint) || !memory || GlobalSize(memory) < sizeof(DWORD))
        return FALSE;
    const DWORD *value = GlobalLock(memory);
    if (!value) return FALSE;
    BOOL allows = *value == 1;
    GlobalUnlock(memory);
    return allows;
}

// Two owners of one handle would free it twice.
static BOOL owned_elsewhere(HGLOBAL memory, int index)
{
    for (int i = 0; i < Formats; ++i) {
        if (i != index && clipboard.item[i].memory == memory) return TRUE;
        if (clipboard.saved && clipboard.saved->item[i].memory == memory) return TRUE;
    }
    return FALSE;
}

HANDLE WINAPI SetClipboardData(UINT format, HANDLE data)
{
    if (!clipboard.open) {
        SetLastError(ERROR_CLIPBOARD_NOT_OPEN);
        return NULL;
    }
    int index = format_index(format);
    if (index < 0) {
        // This may be a hint we do not know. Zero is a failed registration.
        if (!format || format >= RegisteredFormats) clipboard.sensitive = TRUE;
        SetLastError(ERROR_NOT_SUPPORTED);
        return NULL;
    }
    // A restriction counts even if its data is then rejected.
    if (index >= TextFormats && !hint_allows(index, data)) clipboard.sensitive = TRUE;
    if (!data || owned_elsewhere(data, index)) {
        SetLastError(ERROR_INVALID_HANDLE);
        return NULL;
    }
    int units = index < TextFormats ? text_units(data, index) : GlobalSize(data) != 0;
    if (!units) {
        SetLastError(ERROR_INVALID_DATA);
        return NULL;
    }
    Item *dest = &clipboard.item[index];
    if (index < TextFormats) {
        Item *other = &clipboard.item[1 - index];
        if (other->synthesized && !discard(other)) return NULL;
    }
    if (data != dest->memory && !discard(dest)) return NULL;
    // Ownership transfers only on success; getters return borrowed handles.
    *dest = (Item){data, units, FALSE};
    if (index < TextFormats) clipboard.dirty |= 1u << index;
    return data;
}

HANDLE WINAPI GetClipboardData(UINT format)
{
    if (!clipboard.open) {
        SetLastError(ERROR_CLIPBOARD_NOT_OPEN);
        return NULL;
    }
    int index = format_index(format);
    if (index < 0) return NULL;
    Item *dest = &clipboard.item[index];
    if (index >= TextFormats) return dest->memory;
    const Item *other = &clipboard.item[1 - index];
    if (dest->memory || !other->memory) return dest->memory;
    HGLOBAL result = synthesize(index, other, dest);
    // A host paste is exact: refuse ANSI rather than substitute characters.
    if (result && clipboard.saved && index == AnsiText && !round_trips(dest, other)) {
        erase(dest);
        SetLastError(ERROR_NO_UNICODE_TRANSLATION);
        return NULL;
    }
    return result;
}

BOOL WINAPI IsClipboardFormatAvailable(UINT format)
{
    int index = format_index(format);
    if (index >= TextFormats) return clipboard.item[index].memory != NULL;
    return index >= 0 && (clipboard.item[AnsiText].memory || clipboard.item[WideText].memory);
}

// Called only for a WM_PASTE that WinPoll itself returned, so the host has
// mapped the mailbox and written the approved text. The text replaces the
// app's clipboard just while its WM_PASTE handler runs.
void AppClipboardPaste(UINT units)
{
    volatile WCHAR *mailbox = (volatile WCHAR *)WIN_CLIPBOARD_BASE;
    const BOOL sized = units && units <= MaxTransferUnits;
    const SIZE_T bytes = sized ? units * sizeof(WCHAR) : MaxTextBytes;
    const DWORD error = GetLastError();
    Item text = {0};
    // A handler may run a message loop. Drop a paste that arrives inside
    // another one, or while the app has its clipboard open.
    if (sized && AppWindow() && !clipboard.open && !clipboard.saved)
        text = (Item){GlobalAlloc(GMEM_MOVEABLE, bytes + sizeof(WCHAR)), (int)units + 1, FALSE};
    WCHAR *copy = text.memory ? GlobalLock(text.memory) : NULL;
    if (copy) {
        for (UINT i = 0; i < units; ++i) copy[i] = mailbox[i];
        copy[units] = 0;
    }
    wipe(mailbox, bytes);
    const BOOL ready = copy && transferable(copy, units);
    if (copy) GlobalUnlock(text.memory);
    if (ready) {
        const Clipboard saved = clipboard;
        clipboard = (Clipboard){.item[WideText] = text, .saved = &saved};
        HWND target = GetFocus();
        SendMessageW(target ? target : AppWindow(), WM_PASTE, 0, 0);
        for (int i = 0; i < Formats; ++i) erase(&clipboard.item[i]);
        clipboard = saved;
    } else {
        erase(&text);
    }
    SetLastError(error);
}
