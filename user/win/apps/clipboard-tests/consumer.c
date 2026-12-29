// An SDK application that copies and pastes. The user's side is the plan in integration.fsx: each
// pollHost() runs its next step, in this order, and the application cannot influence what it does.
// Each test returns the line of its first failed check, or 0.
#include <windows.h>
#include <stdint.h>
#include "../../win_protocol.h"

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(test) do { const int line = (test); if (line) return line; } while (0)

// clipboard.c
void AppClipboardPaste(UINT units);

// endpoint.c
HWND AppWindow(void);
int64_t WindowCall(const uint32_t *words);
unsigned TestCalls(void); // How often WindowCall ran
BOOL TestLive(HGLOBAL handle);
BOOL TestClean(void);

LRESULT CALLBACK TestWindowProc(HWND, UINT, WPARAM, LPARAM);

// integration.fsx has the same texts. `foreign` is another application's.
static const WCHAR own[] = {'O', 'w', 'n', '\t', 0x20ac, 0xd83d, 0xde00, '\r', '\n', 'e', 'n', 'd', 0};
static const WCHAR foreign[] = {'A', 1, '\t', '\r', '\n', 0xe9, 0x20ac, 0xd83d, 0xde00, 0x7f, 'Z', 0};
static const WCHAR secret[] = L"one-time secret";
static const char plain[] = "Plain ASCII\r\n";

// As NtUserGetMessage does: only the host's own reply is an approved paste.
static UINT pollHost(void)
{
    const uint32_t words[8] = {WinPoll, (uint32_t)(uintptr_t)AppWindow()};
    const int64_t reply = WindowCall(words);
    if (LOWORD(reply) == WM_PASTE) AppClipboardPaste(HIWORD(reply));
    return LOWORD(reply);
}

static HGLOBAL block(const void *data, SIZE_T bytes)
{
    const HGLOBAL memory = GlobalAlloc(GMEM_MOVEABLE, bytes);
    BYTE *dest = memory ? GlobalLock(memory) : NULL;
    if (!dest) return NULL;
    for (SIZE_T i = 0; i < bytes; ++i) dest[i] = ((const BYTE *)data)[i];
    GlobalUnlock(memory);
    return memory;
}

// Returns the handle, which the clipboard owns by then. A hint comes after the text.
static HGLOBAL copy(UINT format, const void *text, SIZE_T bytes, UINT hint, DWORD value)
{
    const HGLOBAL memory = block(text, bytes);
    if (!memory || !OpenClipboard(AppWindow()) || !EmptyClipboard()) return NULL;
    if (SetClipboardData(format, memory) != memory) return NULL;
    if (hint) {
        const HGLOBAL data = block(&value, sizeof value);
        if (!data || SetClipboardData(hint, data) != data) return NULL;
    }
    return CloseClipboard() ? memory : NULL;
}

static HGLOBAL copyOwn(void) { return copy(CF_UNICODETEXT, own, sizeof own, 0, 0); }

static BOOL holds(const WCHAR *text, SIZE_T bytes)
{
    if (!IsClipboardFormatAvailable(CF_UNICODETEXT) || !OpenClipboard(AppWindow())) return FALSE;
    const HGLOBAL memory = GetClipboardData(CF_UNICODETEXT);
    const WCHAR *data = memory && GlobalSize(memory) >= bytes ? GlobalLock(memory) : NULL;
    BOOL same = data != NULL;
    for (SIZE_T i = 0; same && i < bytes / sizeof *text; ++i) same = data[i] == text[i];
    if (data) GlobalUnlock(memory);
    return CloseClipboard() && same;
}

// --- copying --------------------------------------------------------------------------

// The host has no transfer page for the first copy, and another application has the focus during
// the second. The application cannot tell, and its own clipboard works.
static int testUngranted(void)
{
    for (int i = 0; i < 2; ++i) {
        SetLastError(12345);
        CHECK(copyOwn());
        CHECK(GetLastError() == 12345);
        const unsigned calls = TestCalls();
        CHECK(holds(own, sizeof own));
        CHECK(TestCalls() == calls); // Queries and reads stay inside the process.
        CHECK(pollHost() == 0);
    }
    return 0;
}

static int testCopy(void)
{
    const HGLOBAL memory = copyOwn();
    CHECK(memory);
    WCHAR *text = GlobalLock(memory); // Changing it now must not change what the host took.
    CHECK(text);
    text[0] = 'X';
    CHECK(!GlobalUnlock(memory));
    CHECK(pollHost() == 0);

    CHECK(copy(CF_TEXT, plain, sizeof plain, 0, 0));
    CHECK(pollHost() == 0);

    // Text with a lone surrogate is only for the application itself.
    static const WCHAR lone[][4] = {{'x', 0xd800, 'y', 0}, {'x', 0xdc00, 'y', 0}, {'x', 'y', 0xd800, 0}};
    for (unsigned i = 0; i < ARRAYSIZE(lone); ++i) {
        CHECK(copy(CF_UNICODETEXT, lone[i], sizeof lone[i], 0, 0));
        CHECK(holds(lone[i], sizeof lone[i]));
    }
    CHECK(pollHost() == 0);
    return 0;
}

static int testHints(void)
{
    // The last round allows the history explicitly, so that copy is an ordinary one.
    for (int i = 0; i < 5; ++i) {
        const UINT hint =
            i == 0 ? RegisterClipboardFormatA("ExcludeClipboardContentFromMonitorProcessing") :
            i == 1 ? RegisterClipboardFormatW(L"ExcludeClipboardContentFromMonitorProcessing") :
            i == 2 ? RegisterClipboardFormatA("CanIncludeInClipboardHistory") :
                     RegisterClipboardFormatW(L"CanIncludeInClipboardHistory");
        CHECK(hint);
        CHECK(copy(CF_UNICODETEXT, secret, sizeof secret, hint, i == 4));
        CHECK(pollHost() == 0);
    }
    return 0;
}

// --- pasting --------------------------------------------------------------------------

static int pastes, pasteLine;
static BOOL replace; // Copy something while handling WM_PASTE.
static HGLOBAL borrowed;

static int handlePaste(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    ++pastes;
    CHECK(window == GetFocus() && message == WM_PASTE && !wparam && !lparam);
    CHECK(OpenClipboard(AppWindow()));
    borrowed = GetClipboardData(CF_UNICODETEXT);
    CHECK(CloseClipboard() && TestLive(borrowed));
    CHECK(holds(foreign, sizeof foreign));
    if (replace) CHECK(copy(CF_UNICODETEXT, secret, sizeof secret, 0, 0));
    return 0;
}

LRESULT CALLBACK TestWindowProc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    const int line = handlePaste(window, message, wparam, lparam);
    if (!pasteLine) pasteLine = line;
    return 0;
}

// The host approves this paste. Afterwards only the application's own text is left.
static int testApproved(void)
{
    const int before = pastes;
    const unsigned calls = TestCalls();
    SetLastError(12345);
    CHECK(pollHost() == WM_PASTE);
    RUN(pasteLine);
    CHECK(pastes == before + 1);
    CHECK(GetLastError() == 12345);
    CHECK(!TestLive(borrowed));
    const volatile WCHAR *page = (const volatile WCHAR *)WIN_CLIPBOARD_BASE;
    for (unsigned i = 0; i < ARRAYSIZE(foreign); ++i) CHECK(!page[i]);
    CHECK(holds(own, sizeof own));
    CHECK(TestCalls() == calls + 1); // The poll. Nothing was offered back.
    return 0;
}

static int testPaste(void)
{
    CHECK(copyOwn());
    RUN(testApproved());

    // The user cancels this one, and the application's own text does not take its place.
    const int before = pastes;
    CHECK(pollHost() == 0);
    CHECK(pastes == before);
    CHECK(holds(own, sizeof own));

    replace = TRUE;
    RUN(testApproved());
    CHECK(pollHost() == 0);
    return 0;
}

int WINAPI TestMain(unsigned unused)
{
    (void)unused;
    RUN(testUngranted());
    RUN(testCopy());
    RUN(testHints());
    RUN(testPaste());
    CHECK(OpenClipboard(AppWindow()) && EmptyClipboard() && CloseClipboard());
    CHECK(TestClean());
    return 0;
}
