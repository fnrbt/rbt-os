/* Checks the private screen DCs that a desktop split gives an isolated program.
 *
 * A NULL window means the whole screen, which such a program may not have. It
 * gets a private memory DC instead, with the display's metrics. This fails on
 * stock Windows, where the same calls return a real display DC.
 *
 * Exits with 0, or with the code of the first failed check. No CRT:
 *
 * x86_64-w64-mingw32-gcc -std=c11 -O2 -Wall -Wextra -Werror -ffreestanding -fno-stack-protector -nostdlib -s -Wl,-e,DcProofEntry -Wl,--subsystem,windows:5.2 -Wl,--dynamicbase -Wl,--no-insert-timestamp -o dc_probe.exe dc_probe.c -lgdi32 -luser32 -lkernel32 -lntdll
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

__declspec(dllimport) ULONG __cdecl DbgPrint(const char *format, ...);

#define SCREEN_FLAGS (DCX_WINDOW | DCX_CACHE)
#define ROUNDS 64 /* With two DCs each, far more than the 16 slots. */

/* The first two are bases, to which check_dc adds a CHECK_DC_ code. */
enum {
    FAIL_GETDCEX = 10,
    FAIL_GETDC = 20,
    FAIL_NOT_DISTINCT = 30,
    FAIL_CLIP_CREATE,
    FAIL_CLIP_ACCEPTED,
    FAIL_CLIP_FLAG_ACCEPTED,
    FAIL_CLIP_CONSUMED,
    FAIL_LOCK_ACCEPTED,
    FAIL_DESKTOP_ACCEPTED,
    FAIL_DESKTOP_MISSING,
    FAIL_RELEASE_FIRST = 40,
    FAIL_DOUBLE_FIRST,
    FAIL_RELEASE_SECOND,
    FAIL_DOUBLE_SECOND,
    FAIL_ORDINARY_LIVE = 50, /* Bases for check_ordinary. */
    FAIL_ORDINARY_AFTER = 60,
    FAIL_ROUND_GETDCEX = 70,
    FAIL_ROUND_GETDC,
    FAIL_ROUND_TYPE,
    FAIL_ROUND_NOT_DISTINCT,
    FAIL_ROUND_LOCK_ACCEPTED,
    FAIL_ROUND_RELEASE_FIRST,
    FAIL_ROUND_RELEASE_SECOND,
    FAIL_DIALOG_PARENT = 80,
    FAIL_DIALOG_CHILD_FIRST,
    FAIL_DIALOG_CHILD_SECOND,
    FAIL_DIALOG_ITEM_FIRST,
    FAIL_DIALOG_ITEM_SECOND,
    FAIL_DIALOG_MISSING_FOUND,
    FAIL_DIALOG_TRUNCATED_ACCEPTED,
    FAIL_DIALOG_ENUMERATED,
    FAIL_DIALOG_DESTROY,
    FAIL_DIALOG_DESTROYED_ACCEPTED,
    FAIL_SFNT_CREATE = 90,
    FAIL_SFNT_SELECT,
    FAIL_SFNT_HEAD_QUERY,
    FAIL_SFNT_HEAD_READ,
    FAIL_SFNT_HEAD_OVERRUN,
    FAIL_SFNT_HEAD_VERSION,
    FAIL_SFNT_HEAD_MAGIC,
    FAIL_SFNT_PART_READ,
    FAIL_SFNT_PART_MAGIC,
    FAIL_SFNT_PART_OVERRUN,
    FAIL_SFNT_UNKNOWN_QUERY,
    FAIL_SFNT_UNKNOWN_READ,
    FAIL_SFNT_UNKNOWN_WRITTEN,
    FAIL_SFNT_RESTORE,
    FAIL_SFNT_DELETE,
    FAIL_SFNT_STALE_ACCEPTED,
    FAIL_ACCEL_CLASS = 110,
    FAIL_ACCEL_PARENT,
    FAIL_ACCEL_CHILD,
    FAIL_ACCEL_CREATE,
    FAIL_ACCEL_QUERY,
    FAIL_ACCEL_FULL_COUNT,
    FAIL_ACCEL_FULL_FIRST,
    FAIL_ACCEL_FULL_SECOND,
    FAIL_ACCEL_FULL_OVERRUN,
    FAIL_ACCEL_SHORT_COUNT,
    FAIL_ACCEL_SHORT_FIRST,
    FAIL_ACCEL_SHORT_OVERRUN,
    FAIL_ACCEL_EARLY_COMMAND,
    FAIL_ACCEL_TRANSLATE,
    FAIL_ACCEL_COMMAND_COUNT,
    FAIL_ACCEL_COMMAND_WINDOW,
    FAIL_ACCEL_COMMAND_SOURCE,
    FAIL_ACCEL_COMMAND_ID,
    FAIL_ACCEL_COMMAND_LPARAM,
    FAIL_ACCEL_DESKTOP_MISSING,
    FAIL_ACCEL_DESKTOP_ACCEPTED,
    FAIL_ACCEL_DESKTOP_COMMAND,
    FAIL_ACCEL_DESTROY,
    FAIL_ACCEL_STALE_COPIED,
    FAIL_ACCEL_STALE_WRITTEN,
    FAIL_ACCEL_STALE_TRANSLATED,
    FAIL_ACCEL_STALE_COMMAND,
    FAIL_ACCEL_CLEANUP,
    FAIL_CREATEDC = 140, /* Base for check_dc. */
    FAIL_CREATEDC_RELEASED = 150,
    FAIL_CREATEDC_DAMAGED,
    FAIL_CREATEDC_COMPATIBLE,
    FAIL_CREATEDC_COMPATIBLE_TYPE,
    FAIL_CREATEDC_BITMAP,
    FAIL_CREATEDC_SELECT,
    FAIL_CREATEDC_WHITE,
    FAIL_CREATEDC_BLACK,
    FAIL_CREATEDC_RESTORE,
    FAIL_CREATEDC_BITMAP_DELETE,
    FAIL_CREATEDC_COMPATIBLE_DELETE,
    FAIL_CREATEDC_DELETE,
    FAIL_CREATEDC_STALE,
    FAIL_CREATEDC_DRIVER_ACCEPTED,
    FAIL_CREATEDC_DEVICE_ACCEPTED,
    FAIL_CREATEDC_OUTPUT_ACCEPTED,
    FAIL_CREATEDC_COLOR_CREATE,
    FAIL_CREATEDC_COLOR_QUERY,
    FAIL_CREATEDC_COLOR_DEPTH,
    FAIL_CREATEDC_COLOR_DELETE,
    FAIL_ICON_LIBRARY = 170,
    FAIL_ICON_LOAD,
    FAIL_ICON_DC,
    FAIL_ICON_BITMAP,
    FAIL_ICON_SELECT,
    FAIL_ICON_CLEAR,
    FAIL_ICON_BACKGROUND,
    FAIL_ICON_DRAW,
    FAIL_ICON_BLANK,
    FAIL_ICON_RESTORE,
    FAIL_ICON_BITMAP_DELETE,
    FAIL_ICON_DC_DELETE
};
enum { ICON_SIZE = 16 };
#define PIXEL_WHITE RGB(255, 255, 255)
#define PIXEL_BLACK RGB(0, 0, 0)
enum {
    ACCEL_COUNT = 2,
    ACCEL_CAPACITY = 3,
    ACCEL_FIRST = 0x1106,
    ACCEL_SECOND = 0x2207,
    ACCEL_SENTINEL = 0xa5
};
/* GetFontData takes the tag's four bytes as a little-endian DWORD. */
enum {
    SFNT_HEAD = 0x64616568,    /* "head" */
    SFNT_UNKNOWN = 0x5a5a5a5a, /* "ZZZZ", not a table */
    SFNT_HEAD_SIZE = 54,
    SFNT_MAGIC_OFFSET = 12,
    SFNT_BUFFER = 64,
    SFNT_SENTINEL = 0xa5
};
enum { ITEM_FIRST = 101, ITEM_SECOND = 202, ITEM_MISSING = 303 };
enum {
    CHECK_DC_NULL,
    CHECK_DC_TYPE,
    CHECK_DC_SIZE,
    CHECK_DC_DEPTH,
    CHECK_DC_DPI,
    CHECK_DC_METRICS,
    CHECK_DC_DRAWTEXT,
    CHECK_DC_EXTENT
};
enum { ORDINARY_CREATE, ORDINARY_TYPE, ORDINARY_RELEASED, ORDINARY_DAMAGED, ORDINARY_DELETE };

static __attribute__((noreturn)) void fail(UINT code, const char *what, ULONG detail)
{
    DbgPrint("[DC-PROOF] FAIL %lu: %s (detail %lu)\n", (ULONG)code, what, detail);
    ExitProcess(code);
}

static void expect(BOOL ok, UINT code, const char *what)
{
    if (!ok) fail(code, what, GetLastError());
}

static void check_dc(HDC dc, UINT base)
{
    /* A stored pointer needs a DIR64 relocation. Volatile keeps the load. */
    static LPCWSTR volatile text = L"Private DC";
    TEXTMETRICW metrics;
    RECT rect;

    expect(dc != NULL, base + CHECK_DC_NULL, "no DC");
    DWORD type = GetObjectType(dc);
    if (type != OBJ_MEMDC) fail(base + CHECK_DC_TYPE, "not a memory DC", type);

    int width = GetDeviceCaps(dc, HORZRES), height = GetDeviceCaps(dc, VERTRES);
    int depth = GetDeviceCaps(dc, BITSPIXEL), planes = GetDeviceCaps(dc, PLANES);
    int dpiX = GetDeviceCaps(dc, LOGPIXELSX), dpiY = GetDeviceCaps(dc, LOGPIXELSY);
    expect(width > 0 && height > 0, base + CHECK_DC_SIZE, "no display size");
    expect(depth > 0 && planes > 0, base + CHECK_DC_DEPTH, "no color depth");
    expect(dpiX > 0 && dpiY > 0, base + CHECK_DC_DPI, "no display DPI");

    expect(GetTextMetricsW(dc, &metrics), base + CHECK_DC_METRICS, "GetTextMetricsW failed");
    expect(metrics.tmHeight > 0 && metrics.tmAscent > 0 && metrics.tmAveCharWidth > 0,
           base + CHECK_DC_METRICS, "empty text metrics");

    rect.left = rect.top = rect.right = rect.bottom = 0;
    int drawn = DrawTextW(dc, text, -1, &rect, DT_CALCRECT | DT_SINGLELINE | DT_NOPREFIX);
    expect(drawn > 0, base + CHECK_DC_DRAWTEXT, "DrawTextW failed");
    expect(rect.right > rect.left && rect.bottom > rect.top, base + CHECK_DC_EXTENT, "empty text rectangle");

    DbgPrint("[DC-PROOF] %p: %ldx%ld, %ld bpp, %ldx%ld DPI, font height %ld, text %ldx%ld\n", dc,
             (LONG)width, (LONG)height, (LONG)(depth * planes), (LONG)dpiX, (LONG)dpiY, metrics.tmHeight,
             rect.right - rect.left, rect.bottom - rect.top);
}

/* ReleaseDC must refuse a memory DC of the program's own and leave it intact. */
static void check_ordinary(UINT base)
{
    HDC dc = CreateCompatibleDC(NULL);
    expect(dc != NULL, base + ORDINARY_CREATE, "CreateCompatibleDC failed");
    expect(GetObjectType(dc) == OBJ_MEMDC, base + ORDINARY_TYPE, "ordinary DC is not a memory DC");
    expect(!ReleaseDC(NULL, dc), base + ORDINARY_RELEASED, "ReleaseDC took an ordinary memory DC");
    expect(GetObjectType(dc) == OBJ_MEMDC, base + ORDINARY_DAMAGED, "refused ReleaseDC damaged the DC");
    expect(DeleteDC(dc), base + ORDINARY_DELETE, "DeleteDC failed");
}

static void check_refusals(void)
{
    HRGN clip = CreateRectRgn(0, 0, 16, 16);
    expect(clip != NULL, FAIL_CLIP_CREATE, "CreateRectRgn failed");
    expect(!GetDCEx(NULL, clip, SCREEN_FLAGS), FAIL_CLIP_ACCEPTED, "GetDCEx took a clip region");
    expect(!GetDCEx(NULL, clip, SCREEN_FLAGS | DCX_INTERSECTRGN), FAIL_CLIP_FLAG_ACCEPTED,
           "GetDCEx took a clip region with DCX_INTERSECTRGN");
    /* The system owns the region only after a successful call. */
    expect(DeleteObject(clip), FAIL_CLIP_CONSUMED, "refused GetDCEx consumed the region");

    expect(!GetDCEx(NULL, NULL, SCREEN_FLAGS | DCX_LOCKWINDOWUPDATE), FAIL_LOCK_ACCEPTED,
           "GetDCEx took DCX_LOCKWINDOWUPDATE");

    /* Without a handle this would be the NULL request, which is allowed. */
    HWND desktop = GetDesktopWindow();
    expect(desktop != NULL, FAIL_DESKTOP_MISSING, "GetDesktopWindow returned NULL");
    expect(!GetDCEx(desktop, NULL, SCREEN_FLAGS), FAIL_DESKTOP_ACCEPTED, "GetDCEx took the desktop window");
}

/* A slot leaked by any of these calls runs the table out before the end. */
static void check_reuse(void)
{
    for (ULONG round = 0; round < ROUNDS; ++round) {
        HDC first = GetDCEx(NULL, NULL, SCREEN_FLAGS);
        if (!first) fail(FAIL_ROUND_GETDCEX, "GetDCEx failed in round", round);
        HDC second = GetDC(NULL);
        if (!second) fail(FAIL_ROUND_GETDC, "GetDC failed in round", round);
        if (first == second) fail(FAIL_ROUND_NOT_DISTINCT, "same DC twice in round", round);
        if (GetObjectType(first) != OBJ_MEMDC || GetObjectType(second) != OBJ_MEMDC)
            fail(FAIL_ROUND_TYPE, "not a memory DC in round", round);
        if (GetDCEx(NULL, NULL, SCREEN_FLAGS | DCX_LOCKWINDOWUPDATE))
            fail(FAIL_ROUND_LOCK_ACCEPTED, "GetDCEx took DCX_LOCKWINDOWUPDATE in round", round);
        if (!ReleaseDC(NULL, first)) fail(FAIL_ROUND_RELEASE_FIRST, "first ReleaseDC failed in round", round);
        if (!ReleaseDC(NULL, second)) fail(FAIL_ROUND_RELEASE_SECOND, "second ReleaseDC failed in round", round);
    }
}

static BOOL CALLBACK window_disclosed(HWND window, LPARAM flag)
{
    (void)window;
    *(volatile BOOL *)flag = TRUE;
    return FALSE;
}

/* GetDlgItem must work on the program's own windows, by full handle only, and
 * must not depend on, or bring with it, enumeration of the desktop. */
static void check_dialog_items(void)
{
    HINSTANCE instance = GetModuleHandleW(NULL);
    HWND parent = CreateWindowExW(0, L"STATIC", NULL, WS_POPUP, 0, 0, 64, 64, NULL, NULL, instance, NULL);
    expect(parent != NULL, FAIL_DIALOG_PARENT, "no hidden parent window");
    HWND first = CreateWindowExW(0, L"BUTTON", NULL, WS_CHILD, 0, 0, 16, 16, parent,
                                 (HMENU)(ULONG_PTR)ITEM_FIRST, instance, NULL);
    expect(first != NULL, FAIL_DIALOG_CHILD_FIRST, "no first child window");
    HWND second = CreateWindowExW(0, L"BUTTON", NULL, WS_CHILD, 16, 0, 16, 16, parent,
                                  (HMENU)(ULONG_PTR)ITEM_SECOND, instance, NULL);
    expect(second != NULL, FAIL_DIALOG_CHILD_SECOND, "no second child window");

    expect(GetDlgItem(parent, ITEM_FIRST) == first, FAIL_DIALOG_ITEM_FIRST, "GetDlgItem missed the first child");
    expect(GetDlgItem(parent, ITEM_SECOND) == second, FAIL_DIALOG_ITEM_SECOND, "GetDlgItem missed the second child");
    expect(!GetDlgItem(parent, ITEM_MISSING), FAIL_DIALOG_MISSING_FOUND, "GetDlgItem found a missing child");

    /* Without uniqueness bits the low word is the full handle. */
    HWND truncated = (HWND)((ULONG_PTR)parent & 0xffff);
    if (truncated != parent)
        expect(!GetDlgItem(truncated, ITEM_FIRST), FAIL_DIALOG_TRUNCATED_ACCEPTED,
               "GetDlgItem took a truncated parent");

    /* The hidden parent is live here, so there is a window to disclose. The
     * result of EnumWindows may be a refusal or an empty success. */
    volatile BOOL disclosed = FALSE;
    EnumWindows(window_disclosed, (LPARAM)&disclosed);
    expect(!disclosed, FAIL_DIALOG_ENUMERATED, "EnumWindows disclosed a window");

    expect(DestroyWindow(parent), FAIL_DIALOG_DESTROY, "DestroyWindow failed");
    expect(!GetDlgItem(parent, ITEM_FIRST), FAIL_DIALOG_DESTROYED_ACCEPTED, "GetDlgItem took a destroyed parent");

    DbgPrint("[DC-PROOF] GetDlgItem OK%s\n", truncated != parent ? "" : " (no uniqueness bits, truncation skipped)");
}

/* Volatile keeps the compiler from turning these loops into library calls. */
static void fill_sentinel(BYTE *buffer)
{
    volatile BYTE *bytes = buffer;
    for (DWORD i = 0; i < SFNT_BUFFER; ++i) bytes[i] = SFNT_SENTINEL;
}

static BOOL sentinel_from(const BYTE *buffer, DWORD start)
{
    const volatile BYTE *bytes = buffer;
    for (DWORD i = start; i < SFNT_BUFFER; ++i)
        if (bytes[i] != SFNT_SENTINEL) return FALSE;
    return TRUE;
}

static BOOL has_bytes(const BYTE *buffer, BYTE a, BYTE b, BYTE c, BYTE d)
{
    const volatile BYTE *bytes = buffer;
    return bytes[0] == a && bytes[1] == b && bytes[2] == c && bytes[3] == d;
}

/* GetFontData must return the raw tables of the font selected into the DC. */
static void check_sfnt(HDC dc)
{
    BYTE buffer[SFNT_BUFFER];
    HFONT font = CreateFontW(-16, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_TT_ONLY_PRECIS,
                             CLIP_DEFAULT_PRECIS, DEFAULT_QUALITY, DEFAULT_PITCH | FF_DONTCARE, L"Tahoma");
    expect(font != NULL, FAIL_SFNT_CREATE, "CreateFontW failed for Tahoma");
    HGDIOBJ previous = SelectObject(dc, font);
    expect(previous != NULL && previous != HGDI_ERROR, FAIL_SFNT_SELECT, "SelectObject failed for Tahoma");

    DWORD size = GetFontData(dc, SFNT_HEAD, 0, NULL, 0);
    if (size != SFNT_HEAD_SIZE) fail(FAIL_SFNT_HEAD_QUERY, "wrong head table size", size);

    fill_sentinel(buffer);
    size = GetFontData(dc, SFNT_HEAD, 0, buffer, SFNT_BUFFER);
    if (size != SFNT_HEAD_SIZE) fail(FAIL_SFNT_HEAD_READ, "wrong head table read", size);
    expect(sentinel_from(buffer, SFNT_HEAD_SIZE), FAIL_SFNT_HEAD_OVERRUN, "head read wrote past the table");
    expect(has_bytes(buffer, 0x00, 0x01, 0x00, 0x00), FAIL_SFNT_HEAD_VERSION, "wrong head version");
    expect(has_bytes(buffer + SFNT_MAGIC_OFFSET, 0x5f, 0x0f, 0x3c, 0xf5), FAIL_SFNT_HEAD_MAGIC, "wrong head magic");

    fill_sentinel(buffer);
    size = GetFontData(dc, SFNT_HEAD, SFNT_MAGIC_OFFSET, buffer, 4);
    if (size != 4) fail(FAIL_SFNT_PART_READ, "wrong partial head read", size);
    expect(has_bytes(buffer, 0x5f, 0x0f, 0x3c, 0xf5), FAIL_SFNT_PART_MAGIC, "wrong magic in partial head read");
    expect(sentinel_from(buffer, 4), FAIL_SFNT_PART_OVERRUN, "partial head read wrote past the request");

    size = GetFontData(dc, SFNT_UNKNOWN, 0, NULL, 0);
    if (size != GDI_ERROR) fail(FAIL_SFNT_UNKNOWN_QUERY, "unknown table has a size", size);
    fill_sentinel(buffer);
    size = GetFontData(dc, SFNT_UNKNOWN, 0, buffer, SFNT_BUFFER);
    if (size != GDI_ERROR) fail(FAIL_SFNT_UNKNOWN_READ, "unknown table was read", size);
    expect(sentinel_from(buffer, 0), FAIL_SFNT_UNKNOWN_WRITTEN, "refused read wrote to the buffer");

    expect(SelectObject(dc, previous) == font, FAIL_SFNT_RESTORE, "restoring the font failed");
    expect(DeleteObject(font), FAIL_SFNT_DELETE, "DeleteObject failed for Tahoma");
}

static volatile ULONG accel_commands;
static HWND volatile accel_window;
static volatile WPARAM accel_wparam;
static volatile LPARAM accel_lparam;

static LRESULT CALLBACK accel_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (message != WM_COMMAND) return DefWindowProcW(window, message, wparam, lparam);
    accel_window = window;
    accel_wparam = wparam;
    accel_lparam = lparam;
    ++accel_commands;
    return 0;
}

static void fill_accels(ACCEL *entries)
{
    volatile BYTE *bytes = (volatile BYTE *)entries;
    for (DWORD i = 0; i < ACCEL_CAPACITY * sizeof(ACCEL); ++i) bytes[i] = ACCEL_SENTINEL;
}

/* Bytewise, so that the padding of the unused entries counts too. */
static BOOL accels_untouched_from(const ACCEL *entries, DWORD entry)
{
    const volatile BYTE *bytes = (const volatile BYTE *)entries;
    for (DWORD i = entry * sizeof(ACCEL); i < ACCEL_CAPACITY * sizeof(ACCEL); ++i)
        if (bytes[i] != ACCEL_SENTINEL) return FALSE;
    return TRUE;
}

static BOOL accel_is(const ACCEL *entry, WORD key, WORD command)
{
    return entry->fVirt == FVIRTKEY && entry->key == key && entry->cmd == command;
}

/* An accelerator table must work on the program's own windows, and only there,
 * and must stop working when it is destroyed. */
static void check_accelerators(void)
{
    /* Static storage is already zero, which avoids a call to memset. */
    static WNDCLASSW window_class;
    static MSG message;
    ACCEL source[ACCEL_COUNT], copy[ACCEL_CAPACITY];
    HINSTANCE instance = GetModuleHandleW(NULL);

    window_class.lpfnWndProc = accel_proc;
    window_class.hInstance = instance;
    window_class.lpszClassName = L"RbtDcProofAccelerator";
    expect(RegisterClassW(&window_class) != 0, FAIL_ACCEL_CLASS, "RegisterClassW failed");
    HWND parent = CreateWindowExW(0, window_class.lpszClassName, NULL, WS_POPUP, 0, 0, 64, 64, NULL, NULL,
                                  instance, NULL);
    expect(parent != NULL, FAIL_ACCEL_PARENT, "no accelerator parent window");
    HWND child = CreateWindowExW(0, L"BUTTON", NULL, WS_CHILD, 0, 0, 16, 16, parent,
                                 (HMENU)(ULONG_PTR)ITEM_FIRST, instance, NULL);
    expect(child != NULL, FAIL_ACCEL_CHILD, "no accelerator child window");

    source[0].fVirt = FVIRTKEY;
    source[0].key = VK_F6;
    source[0].cmd = ACCEL_FIRST;
    source[1].fVirt = FVIRTKEY;
    source[1].key = VK_F7;
    source[1].cmd = ACCEL_SECOND;
    HACCEL table = CreateAcceleratorTableW(source, ACCEL_COUNT);
    expect(table != NULL, FAIL_ACCEL_CREATE, "CreateAcceleratorTableW failed");

    int count = CopyAcceleratorTableW(table, NULL, 0);
    if (count != ACCEL_COUNT) fail(FAIL_ACCEL_QUERY, "wrong accelerator count", (ULONG)count);

    fill_accels(copy);
    count = CopyAcceleratorTableW(table, copy, ACCEL_CAPACITY);
    if (count != ACCEL_COUNT) fail(FAIL_ACCEL_FULL_COUNT, "wrong full accelerator copy", (ULONG)count);
    expect(accel_is(&copy[0], VK_F6, ACCEL_FIRST), FAIL_ACCEL_FULL_FIRST, "wrong first accelerator");
    expect(accel_is(&copy[1], VK_F7, ACCEL_SECOND), FAIL_ACCEL_FULL_SECOND, "wrong second accelerator");
    expect(accels_untouched_from(copy, ACCEL_COUNT), FAIL_ACCEL_FULL_OVERRUN,
           "full accelerator copy wrote past the table");

    fill_accels(copy);
    count = CopyAcceleratorTableW(table, copy, 1);
    if (count != 1) fail(FAIL_ACCEL_SHORT_COUNT, "wrong short accelerator copy", (ULONG)count);
    expect(accel_is(&copy[0], VK_F6, ACCEL_FIRST), FAIL_ACCEL_SHORT_FIRST, "wrong accelerator in short copy");
    expect(accels_untouched_from(copy, 1), FAIL_ACCEL_SHORT_OVERRUN,
           "short accelerator copy wrote past the request");

    message.hwnd = child;
    message.message = WM_KEYDOWN;
    message.wParam = VK_F7;
    message.lParam = 1;
    if (accel_commands != 0) fail(FAIL_ACCEL_EARLY_COMMAND, "WM_COMMAND before translation", accel_commands);
    expect(TranslateAcceleratorW(parent, table, &message) != 0, FAIL_ACCEL_TRANSLATE,
           "TranslateAcceleratorW failed for the owned parent");
    /* No message loop runs here, so the command must have been sent directly. */
    if (accel_commands != 1) fail(FAIL_ACCEL_COMMAND_COUNT, "not exactly one WM_COMMAND", accel_commands);
    expect(accel_window == parent, FAIL_ACCEL_COMMAND_WINDOW, "WM_COMMAND went to the wrong window");
    WPARAM wparam = accel_wparam;
    if (HIWORD(wparam) != 1) fail(FAIL_ACCEL_COMMAND_SOURCE, "WM_COMMAND not from an accelerator", HIWORD(wparam));
    if (LOWORD(wparam) != ACCEL_SECOND) fail(FAIL_ACCEL_COMMAND_ID, "wrong accelerator command", LOWORD(wparam));
    expect(accel_lparam == 0, FAIL_ACCEL_COMMAND_LPARAM, "accelerator WM_COMMAND has an LPARAM");

    HWND desktop = GetDesktopWindow();
    expect(desktop != NULL, FAIL_ACCEL_DESKTOP_MISSING, "GetDesktopWindow returned NULL for accelerators");
    expect(!TranslateAcceleratorW(desktop, table, &message), FAIL_ACCEL_DESKTOP_ACCEPTED,
           "TranslateAcceleratorW took the desktop window");
    if (accel_commands != 1) fail(FAIL_ACCEL_DESKTOP_COMMAND, "refused desktop sent WM_COMMAND", accel_commands);

    expect(DestroyAcceleratorTable(table), FAIL_ACCEL_DESTROY, "DestroyAcceleratorTable failed");
    fill_accels(copy);
    count = CopyAcceleratorTableW(table, copy, ACCEL_CAPACITY);
    if (count != 0) fail(FAIL_ACCEL_STALE_COPIED, "destroyed accelerator table was copied", (ULONG)count);
    expect(accels_untouched_from(copy, 0), FAIL_ACCEL_STALE_WRITTEN,
           "refused accelerator copy wrote to the buffer");
    expect(!TranslateAcceleratorW(parent, table, &message), FAIL_ACCEL_STALE_TRANSLATED,
           "TranslateAcceleratorW took a destroyed table");
    if (accel_commands != 1) fail(FAIL_ACCEL_STALE_COMMAND, "destroyed table sent WM_COMMAND", accel_commands);

    /* This takes the child too. The class goes away with the process: the
     * split may not offer UnregisterClassW, and importing it would need it. */
    expect(DestroyWindow(parent), FAIL_ACCEL_CLEANUP, "DestroyWindow failed for the accelerator parent");
    DbgPrint("[DC-PROOF] ACCEL OK\n");
}

/* CreateDCW must give a private memory DC for the plain display request, and
 * nothing for any other driver, device or output. The program owns the result,
 * so it goes away with DeleteDC, not ReleaseDC. */
static void check_create_dc(void)
{
    DbgPrint("[DC-PROOF] CreateDCW start\n");
    HDC dc = CreateDCW(L"DISPLAY", NULL, NULL, NULL);
    check_dc(dc, FAIL_CREATEDC);
    expect(!ReleaseDC(NULL, dc), FAIL_CREATEDC_RELEASED, "ReleaseDC took a CreateDCW DC");
    expect(GetObjectType(dc) == OBJ_MEMDC, FAIL_CREATEDC_DAMAGED, "refused ReleaseDC damaged the CreateDCW DC");

    HDC memory = CreateCompatibleDC(dc);
    expect(memory != NULL, FAIL_CREATEDC_COMPATIBLE, "CreateCompatibleDC failed for the CreateDCW DC");
    expect(GetObjectType(memory) == OBJ_MEMDC, FAIL_CREATEDC_COMPATIBLE_TYPE, "compatible DC is not a memory DC");
    HBITMAP bitmap = CreateBitmap(ICON_SIZE, ICON_SIZE, 1, 32, NULL);
    expect(bitmap != NULL, FAIL_CREATEDC_BITMAP, "CreateBitmap failed for the compatible DC");
    HGDIOBJ previous = SelectObject(memory, bitmap);
    expect(previous != NULL && previous != HGDI_ERROR, FAIL_CREATEDC_SELECT,
           "SelectObject failed for the compatible DC");
    expect(PatBlt(memory, 0, 0, ICON_SIZE, ICON_SIZE, WHITENESS) && GetPixel(memory, 0, 0) == PIXEL_WHITE,
           FAIL_CREATEDC_WHITE, "compatible DC did not turn white");
    expect(PatBlt(memory, 0, 0, ICON_SIZE, ICON_SIZE, BLACKNESS) && GetPixel(memory, 0, 0) == PIXEL_BLACK,
           FAIL_CREATEDC_BLACK, "compatible DC did not turn black");
    expect(SelectObject(memory, previous) == bitmap, FAIL_CREATEDC_RESTORE,
           "restoring the compatible DC's bitmap failed");
    expect(DeleteObject(bitmap), FAIL_CREATEDC_BITMAP_DELETE, "DeleteObject failed for the compatible DC's bitmap");
    expect(DeleteDC(memory), FAIL_CREATEDC_COMPATIBLE_DELETE, "DeleteDC failed for the compatible DC");

    /* A bitmap made for the display DC must have the display's color depth, not
     * the single bit of a fresh memory DC. This draws nothing on the DC. */
    BITMAP info;
    HBITMAP color = CreateCompatibleBitmap(dc, ICON_SIZE, ICON_SIZE);
    expect(color != NULL, FAIL_CREATEDC_COLOR_CREATE, "CreateCompatibleBitmap failed for the CreateDCW DC");
    expect(GetObjectW(color, sizeof(info), &info) == (int)sizeof(info), FAIL_CREATEDC_COLOR_QUERY,
           "GetObjectW failed for the display-compatible bitmap");
    int depth = GetDeviceCaps(dc, BITSPIXEL);
    DbgPrint("[DC-PROOF] CreateDCW compatible bitmap: %lu bpp, display %ld bpp\n", (ULONG)info.bmBitsPixel,
             (LONG)depth);
    if (info.bmBitsPixel <= 1 || info.bmBitsPixel != depth)
        fail(FAIL_CREATEDC_COLOR_DEPTH, "display-compatible bitmap has the wrong depth", info.bmBitsPixel);
    expect(DeleteObject(color), FAIL_CREATEDC_COLOR_DELETE, "DeleteObject failed for the display-compatible bitmap");

    expect(DeleteDC(dc), FAIL_CREATEDC_DELETE, "DeleteDC failed for the CreateDCW DC");
    expect(GetObjectType(dc) == 0, FAIL_CREATEDC_STALE, "CreateDCW DC survived DeleteDC");

    expect(!CreateDCW(L"DISPLAYx", NULL, NULL, NULL), FAIL_CREATEDC_DRIVER_ACCEPTED,
           "CreateDCW took the driver DISPLAYx");
    expect(!CreateDCW(L"DISPLAY", L"\\\\.\\DISPLAY1", NULL, NULL), FAIL_CREATEDC_DEVICE_ACCEPTED,
           "CreateDCW took an explicit device");
    expect(!CreateDCW(L"DISPLAY", NULL, L"output", NULL), FAIL_CREATEDC_OUTPUT_ACCEPTED,
           "CreateDCW took an output");
    DbgPrint("[DC-PROOF] CreateDCW OK\n");
}

static void expect_icon(BOOL ok, UINT code, const char *name, const char *what)
{
    if (ok) return;
    DWORD error = GetLastError();
    DbgPrint("[DC-PROOF] icon %s failed\n", name);
    fail(code, what, error);
}

/* Pixels that were read successfully and are not white. */
static ULONG count_drawn(HDC dc)
{
    ULONG drawn = 0;
    for (int y = 0; y < ICON_SIZE; ++y)
        for (int x = 0; x < ICON_SIZE; ++x) {
            COLORREF pixel = GetPixel(dc, x, y);
            if (pixel != PIXEL_WHITE && pixel != CLR_INVALID) ++drawn;
        }
    return drawn;
}

static void check_icon(HMODULE module, const char *name)
{
    HICON icon = (HICON)LoadImageA(module, name, IMAGE_ICON, ICON_SIZE, ICON_SIZE, LR_SHARED);
    expect_icon(icon != NULL, FAIL_ICON_LOAD, name, "LoadImageA failed");

    HDC dc = CreateCompatibleDC(NULL);
    expect_icon(dc != NULL, FAIL_ICON_DC, name, "CreateCompatibleDC failed for the icon");
    HBITMAP bitmap = CreateBitmap(ICON_SIZE, ICON_SIZE, 1, 32, NULL);
    expect_icon(bitmap != NULL, FAIL_ICON_BITMAP, name, "CreateBitmap failed for the icon");
    HGDIOBJ previous = SelectObject(dc, bitmap);
    expect_icon(previous != NULL && previous != HGDI_ERROR, FAIL_ICON_SELECT, name,
                "SelectObject failed for the icon's bitmap");

    expect_icon(PatBlt(dc, 0, 0, ICON_SIZE, ICON_SIZE, WHITENESS), FAIL_ICON_CLEAR, name, "PatBlt failed");
    expect_icon(GetPixel(dc, 0, 0) == PIXEL_WHITE && count_drawn(dc) == 0, FAIL_ICON_BACKGROUND, name,
                "background is not white");
    expect_icon(DrawIconEx(dc, 0, 0, icon, ICON_SIZE, ICON_SIZE, 0, NULL, DI_NORMAL), FAIL_ICON_DRAW, name,
                "DrawIconEx failed");
    ULONG drawn = count_drawn(dc);
    expect_icon(drawn != 0, FAIL_ICON_BLANK, name, "DrawIconEx changed no pixel");

    expect_icon(SelectObject(dc, previous) == bitmap, FAIL_ICON_RESTORE, name, "restoring the bitmap failed");
    expect_icon(DeleteObject(bitmap), FAIL_ICON_BITMAP_DELETE, name, "DeleteObject failed for the icon's bitmap");
    expect_icon(DeleteDC(dc), FAIL_ICON_DC_DELETE, name, "DeleteDC failed for the icon's DC");
    /* The icon is shared, so it is not ours to destroy. */
    DbgPrint("[DC-PROOF] icon %s: %lu pixels\n", name, drawn);
}

/* The icons that the file dialogs load, by the same call as FD31_Init in
 * ReactOS comdlg32. The module stays loaded, since it backs the shared icons. */
static void check_icons(void)
{
    static const char *const names[] = { "FOLDER", "FOLDER2", "FLOPPY", "HDISK", "CDROM", "NETWORK" };

    DbgPrint("[DC-PROOF] icons start\n");
    HMODULE module = LoadLibraryW(L"comdlg32.dll");
    expect(module != NULL, FAIL_ICON_LIBRARY, "LoadLibraryW failed for comdlg32.dll");
    for (ULONG i = 0; i < sizeof(names) / sizeof(names[0]); ++i) check_icon(module, names[i]);
    DbgPrint("[DC-PROOF] ICON OK\n");
}

VOID WINAPI DcProofEntry(void)
{
    DbgPrint("[DC-PROOF] start\n");
    HDC first = GetDCEx(NULL, NULL, SCREEN_FLAGS);
    check_dc(first, FAIL_GETDCEX);
    HDC second = GetDC(NULL);
    check_dc(second, FAIL_GETDC);
    expect(first != second, FAIL_NOT_DISTINCT, "GetDCEx and GetDC returned the same DC");

    check_sfnt(first);
    check_refusals();
    check_ordinary(FAIL_ORDINARY_LIVE);

    expect(ReleaseDC(NULL, first), FAIL_RELEASE_FIRST, "ReleaseDC failed for GetDCEx");
    /* Before anything is allocated, which could reuse the handle. */
    DWORD stale = GetFontData(first, SFNT_HEAD, 0, NULL, 0);
    if (stale != GDI_ERROR) fail(FAIL_SFNT_STALE_ACCEPTED, "GetFontData took a released DC", stale);
    DbgPrint("[DC-PROOF] SFNT OK\n");
    expect(!ReleaseDC(NULL, first), FAIL_DOUBLE_FIRST, "second ReleaseDC succeeded for GetDCEx");
    /* Neither the release nor the refusals may have touched the other DC. */
    check_dc(second, FAIL_GETDC);
    expect(ReleaseDC(NULL, second), FAIL_RELEASE_SECOND, "ReleaseDC failed for GetDC");
    expect(!ReleaseDC(NULL, second), FAIL_DOUBLE_SECOND, "second ReleaseDC succeeded for GetDC");

    /* A new DC may reuse a released handle. A stale slot must not claim it. */
    check_ordinary(FAIL_ORDINARY_AFTER);
    check_reuse();
    check_dialog_items();
    check_accelerators();
    check_create_dc();
    check_icons();

    DbgPrint("[DC-PROOF] PASS: %lu rounds\n", (ULONG)ROUNDS);
    ExitProcess(0);
}
