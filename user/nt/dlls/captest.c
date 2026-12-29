/* Win64 consumer test for the capability client and file dialogs, launched by rbtlogon.
 * The kernel pregrants notes.txt (writable, "hello") and public.txt (read-only,
 * "read"), and answers this program's first file dialogs from a fixed sequence in
 * place of a chooser (decisions[] in rbtcap.c). Entry is CapMain, with no CRT. The last log line is either
 * "RBT captest PASS" or "RBT captest FAIL <step> <status>". */
#include <windows.h>
#include <commdlg.h>
#include <cderr.h>
#include <dlgs.h>
#include "client.h"

ULONG __cdecl DbgPrint(const char *format, ...);

#define DENIED ((LONGLONG)(LONG)0xC0000022) /* STATUS_ACCESS_DENIED */
#define NOTES L"P:\\notes.txt"
#define TITLE L"RBT captest"
#define TEMPLATE_CHILD 0x1234
#define WATCHDOG_MS 60000
#define SHARE (FILE_SHARE_READ | FILE_SHARE_WRITE)

static void fail(const char *step, LONGLONG status)
{
    DbgPrint("RBT captest FAIL %s %08lx\n", step, (ULONG)status);
    ExitProcess(1);
}

static void check(const char *step, BOOL ok, LONGLONG status)
{
    if (!ok)
        fail(step, status);
}

static BOOL same_w(const WCHAR *a, const WCHAR *b)
{
    while (*a && *a == *b)
        a++, b++;
    return *a == *b;
}

static BOOL same_a(const char *a, const char *b)
{
    while (*a && *a == *b)
        a++, b++;
    return *a == *b;
}

/* A dialog that never closes (for example, one showing an error box) must fail. */
static VOID CALLBACK watchdog(HWND window, UINT message, UINT_PTR id, DWORD time)
{
    (void)window, (void)message, (void)id, (void)time;
    fail("watchdog", WAIT_TIMEOUT);
}

/* ---- Files ---- */

static void check_denied(const char *step, const WCHAR *path, DWORD access)
{
    HANDLE file = CreateFileW(path, access, SHARE, NULL, OPEN_EXISTING, 0, NULL);
    DWORD error = GetLastError();
    check(step, file == INVALID_HANDLE_VALUE, 0);
    check(step, error == ERROR_ACCESS_DENIED, error);
}

/* The file must hold exactly these bytes. Closes the handle. */
static void check_contents(const char *step, HANDLE file, const char *text, DWORD length)
{
    char data[32];
    DWORD got = 0, i;
    check(step, file != INVALID_HANDLE_VALUE, GetLastError());
    check(step, ReadFile(file, data, sizeof(data), &got, NULL), GetLastError());
    check(step, got == length, got);
    for (i = 0; i < length; i++)
        check(step, data[i] == text[i], i);
    CloseHandle(file);
}

/* Write text at the start, then cut the file to keep bytes. Closes the handle. */
static void write_truncate(const char *step, HANDLE file, const char *text, DWORD length, DWORD keep)
{
    DWORD wrote = 0, size;
    check(step, file != INVALID_HANDLE_VALUE, GetLastError());
    check(step, WriteFile(file, text, length, &wrote, NULL), GetLastError());
    check(step, wrote == length, wrote);
    check(step, SetFilePointer(file, (LONG)keep, NULL, FILE_BEGIN) == keep, GetLastError());
    check(step, SetEndOfFile(file), GetLastError());
    size = GetFileSize(file, NULL);
    check(step, size == keep, size);
    check(step, CloseHandle(file), GetLastError());
}

/* ---- Dialog automation ---- */

static struct {
    const WCHAR *name; /* typed into edt1 */
    WORD button;       /* IDOK or IDCANCEL */
    BOOL nested, veto, template_child;
    LONG init, done, fileok;
} run;

static OPENFILENAMEW ofn_w;
static OPENFILENAMEA ofn_a;
static WCHAR path_w[MAX_PATH], title_w[64];
static char path_a[MAX_PATH], title_a[64];

static void press(HWND dialog, WORD button)
{
    check("post-command",
          PostMessageW(dialog, WM_COMMAND, MAKEWPARAM(button, BN_CLICKED),
                       (LPARAM)GetDlgItem(dialog, button)),
          GetLastError());
}

static void check_struct_size(const char *step)
{
    static OPENFILENAMEW bad;
    BOOL ok;
    DWORD error;
    bad.lStructSize = 1;
    ok = GetOpenFileNameW(&bad);
    error = CommDlgExtendedError();
    check(step, !ok && error == CDERR_STRUCTSIZE, error);
}

static void on_init_done(HWND child, const NMHDR *header)
{
    static WCHAR caption[64];
    HWND dialog = GetParent(child);
    LRESULT filters;

    run.done++;
    check("hook-parent", dialog && header->hwndFrom == dialog, 0);
    GetWindowTextW(dialog, caption, ARRAYSIZE(caption));
    check("dialog-title", same_w(caption, TITLE), GetLastError());
    filters = SendDlgItemMessageW(dialog, cmb1, CB_GETCOUNT, 0, 0);
    check("dialog-filters", filters == 2, filters);
    if (run.template_child)
        check("template-child", GetDlgItem(child, TEMPLATE_CHILD) != NULL, GetLastError());
    if (run.nested)
        check_struct_size("nested-struct-size");
    check("set-name", SetDlgItemTextW(dialog, edt1, run.name), GetLastError());
    press(dialog, run.button);
}

static UINT_PTR CALLBACK hook(HWND child, UINT message, WPARAM wparam, LPARAM lparam)
{
    (void)wparam;
    if (message == WM_INITDIALOG) {
        run.init++;
        check("hook-init-param", lparam != 0, 0);
    } else if (message == WM_NOTIFY) {
        const NMHDR *header = (const NMHDR *)lparam;
        if (header->code == CDN_INITDONE) {
            on_init_done(child, header);
        } else if (header->code == CDN_FILEOK) {
            run.fileok++;
            if (run.veto) {
                SetWindowLongPtrW(child, DWLP_MSGRESULT, 1);
                press(GetParent(child), IDCANCEL);
                return 1;
            }
        }
    }
    return 0;
}

static void prepare(const WCHAR *name, WORD button)
{
    SecureZeroMemory(&run, sizeof(run));
    SecureZeroMemory(&ofn_w, sizeof(ofn_w));
    SecureZeroMemory(&ofn_a, sizeof(ofn_a));
    SecureZeroMemory(path_w, sizeof(path_w));
    SecureZeroMemory(path_a, sizeof(path_a));
    SecureZeroMemory(title_w, sizeof(title_w));
    SecureZeroMemory(title_a, sizeof(title_a));
    run.name = name;
    run.button = button;

    ofn_w.lStructSize = sizeof(ofn_w);
    ofn_w.lpstrFilter = L"Text\0*.txt\0All\0*.*\0";
    ofn_w.nFilterIndex = 2;
    ofn_w.lpstrFile = path_w;
    ofn_w.nMaxFile = ARRAYSIZE(path_w);
    ofn_w.lpstrFileTitle = title_w;
    ofn_w.nMaxFileTitle = ARRAYSIZE(title_w);
    ofn_w.lpstrInitialDir = L"P:\\";
    ofn_w.lpstrTitle = TITLE;
    ofn_w.lpstrDefExt = L"txt";
    ofn_w.Flags = OFN_EXPLORER | OFN_ENABLEHOOK | OFN_NOCHANGEDIR;
    ofn_w.lpfnHook = hook;

    ofn_a.lStructSize = sizeof(ofn_a);
    ofn_a.lpstrFilter = "Text\0*.txt\0All\0*.*\0";
    ofn_a.nFilterIndex = 2;
    ofn_a.lpstrFile = path_a;
    ofn_a.nMaxFile = ARRAYSIZE(path_a);
    ofn_a.lpstrFileTitle = title_a;
    ofn_a.nMaxFileTitle = ARRAYSIZE(title_a);
    ofn_a.lpstrInitialDir = "P:\\";
    ofn_a.lpstrTitle = "RBT captest";
    ofn_a.lpstrDefExt = "txt";
    ofn_a.Flags = OFN_EXPLORER | OFN_ENABLEHOOK | OFN_NOCHANGEDIR;
    ofn_a.lpfnHook = hook;
}

static void check_hook_ran(const char *step)
{
    check(step, run.init == 1 && run.done == 1, (run.init << 16) | run.done);
}

/* The dialog must have run, returned FALSE and left exactly this extended error. */
static void check_refused(const char *step, BOOL ok, DWORD expected)
{
    DWORD error = CommDlgExtendedError();
    check(step, !ok && error == expected, error);
    check_hook_ran(step);
}

/* The dialog must have accepted "notes" and returned the completed path. */
static void check_notes_w(const char *step, BOOL ok)
{
    check(step, ok, CommDlgExtendedError());
    check_hook_ran(step);
    check(step, run.fileok == 1, run.fileok);
    check(step, same_w(path_w, NOTES) && same_w(title_w, L"notes.txt"), 0);
    check(step, ofn_w.nFileOffset == 3 && ofn_w.nFileExtension == 9,
          MAKELONG(ofn_w.nFileExtension, ofn_w.nFileOffset));
    check(step, ofn_w.nFilterIndex == 2, ofn_w.nFilterIndex);
}

static void check_notes_a(const char *step, BOOL ok)
{
    check(step, ok, CommDlgExtendedError());
    check_hook_ran(step);
    check(step, run.fileok == 1, run.fileok);
    check(step, same_a(path_a, "P:\\notes.txt") && same_a(title_a, "notes.txt"), 0);
    check(step, ofn_a.nFileOffset == 3 && ofn_a.nFileExtension == 9,
          MAKELONG(ofn_a.nFileExtension, ofn_a.nFileOffset));
    check(step, ofn_a.nFilterIndex == 2, ofn_a.nFilterIndex);
}

/* ---- Tests ---- */

static void test_capabilities(void)
{
    static WCHAR notes[] = L"notes.txt", public_name[] = L"public.txt", sibling[] = L"sibling.txt";
    static RBTCAP_CLIENT_INFO info;
    ULONGLONG first = ~0ULL, second = ~0ULL; /* UINT64_MAX: not yet written */
    LONGLONG status;

    status = RbtInfo(&info, sizeof(info));
    check("info", status == 0, status);
    check("info-owner", info.OwnerPid == GetCurrentProcessId(), (LONGLONG)info.OwnerPid);
    /* Zero is valid: the guest can start before the kernel's first clock tick. */
    status = RbtClock(&first);
    check("clock", status == 0 && first != ~0ULL, status);
    status = RbtClock(&second);
    check("clock-again", status == 0 && second != ~0ULL && second >= first, status);
    status = RbtLog("captest", 7);
    check("log-denied", status == DENIED, status);

    status = RbtPick(notes, ARRAYSIZE(notes) - 1, 0);
    check("pick-notes", status == 0, status);
    status = RbtPick(notes, ARRAYSIZE(notes) - 1, 1);
    check("pick-notes-save", status == 0, status);
    status = RbtPick(public_name, ARRAYSIZE(public_name) - 1, 0);
    check("pick-public", status == 0, status);
    status = RbtPick(public_name, ARRAYSIZE(public_name) - 1, 1);
    check("pick-public-save-denied", status == DENIED, status);
    status = RbtPick(sibling, ARRAYSIZE(sibling) - 1, 0);
    check("pick-sibling-denied", status == DENIED, status);
}

static void test_files(void)
{
    check_contents("read-notes",
                   CreateFileW(NOTES, GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL), "hello", 5);
    check_contents("read-public",
                   CreateFileW(L"P:\\public.txt", GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL),
                   "read", 4);
    check_denied("write-public-denied", L"P:\\public.txt", GENERIC_WRITE);
    check_denied("open-sibling-denied", L"P:\\sibling.txt", GENERIC_READ);
    check_denied("open-direct-sibling-denied", L"\\\\.\\RbtPowerbox\\sibling.txt", GENERIC_READ);
}

static void test_file_title(void)
{
    static WCHAR title[32];
    short result = GetFileTitleW(NOTES, title, ARRAYSIZE(title));
    check("file-title", result == 0 && same_w(title, L"notes.txt"), result);
    result = GetFileTitleW(NOTES, title, 2);
    check("file-title-size", result == 10, result); /* "notes.txt" and its NUL */
}

/* The aliases and contents are those of decisions[] in rbtcap.c. */
#define BROKER_OPEN L"rbt-3f9c51e7.dat"
#define BROKER_SAVE L"rbt-a82d06b4.dat"
#define BROKER_SAVE_MAX 64
#define SIBLING L"P:\\sibling.txt"
#define SIBLING_DIRECT L"\\\\.\\RbtPowerbox\\sibling.txt"

/* Ask without a hook. The caller's name must have no influence on the answer. */
static BOOL broker(const WCHAR *caller, BOOL save)
{
    volatile WCHAR *to = path_w; /* volatile: no CRT to supply a string copy */
    prepare(NULL, 0);
    ofn_w.Flags = OFN_EXPLORER | OFN_NOCHANGEDIR;
    ofn_w.lpfnHook = NULL;
    while ((*to++ = *caller++) != 0)
        ;
    return save ? GetSaveFileNameW(&ofn_w) : GetOpenFileNameW(&ofn_w);
}

static void check_broker_refused(const char *step, BOOL ok, DWORD expected, const WCHAR *caller)
{
    DWORD error = CommDlgExtendedError();
    check(step, !ok && error == expected, error);
    check(step, same_w(path_w, caller), 0);
    check_denied(step, L"P:\\" BROKER_SAVE, GENERIC_READ);
}

static void check_broker_chose(const char *step, BOOL ok, const WCHAR *path)
{
    check(step, ok, CommDlgExtendedError());
    check(step, same_w(path_w, path) && same_w(title_w, path + 3), 0);
    check(step, ofn_w.nFileOffset == 3, ofn_w.nFileOffset);
}

/* A hook cannot veto a chooser, so it is refused without running or using up an answer. */
static void check_broker_hook(const char *step, BOOL save)
{
    BOOL ok;
    DWORD error;
    prepare(L"notes", IDOK);
    ok = save ? GetSaveFileNameW(&ofn_w) : GetOpenFileNameW(&ofn_w);
    error = CommDlgExtendedError();
    check(step, !ok && error == CDERR_DIALOGFAILURE, error);
    check(step, !run.init && !run.done && !run.fileok, run.init);
}

/* Must precede every other dialog: those need the sequence to be used up. */
static void test_broker(void)
{
    HANDLE file;
    DWORD error;
    BOOL ok;

    check_denied("broker-open-before", L"P:\\" BROKER_OPEN, GENERIC_READ);
    check_denied("broker-save-before", L"P:\\" BROKER_SAVE, GENERIC_READ);

    check_broker_hook("broker-hook-open", FALSE);
    ok = broker(L"P:\\" BROKER_OPEN, FALSE);
    check_broker_refused("broker-cancel", ok, 0, L"P:\\" BROKER_OPEN);
    check_denied("broker-cancel-open", L"P:\\" BROKER_OPEN, GENERIC_READ);

    check_broker_hook("broker-hook-save", TRUE);
    ok = broker(L"P:\\" BROKER_SAVE, TRUE);
    check_broker_refused("broker-failure", ok, CDERR_DIALOGFAILURE, L"P:\\" BROKER_SAVE);
    check_denied("broker-failure-open", L"P:\\" BROKER_OPEN, GENERIC_READ);

    ok = broker(SIBLING, FALSE);
    check_broker_chose("broker-open", ok, L"P:\\" BROKER_OPEN);
    check_contents("broker-open-read",
                   CreateFileW(path_w, GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL),
                   "broker open", 11);
    check_denied("broker-open-write", path_w, GENERIC_WRITE);

    /* The next answer is for a save, so another open must neither get nor spend it. */
    ok = broker(L"P:\\" BROKER_SAVE, FALSE);
    check_broker_refused("broker-replay", ok, CDERR_DIALOGFAILURE, L"P:\\" BROKER_SAVE);

    ok = broker(SIBLING_DIRECT, TRUE);
    check_broker_chose("broker-save", ok, L"P:\\" BROKER_SAVE);
    check_contents("broker-save-empty",
                   CreateFileW(path_w, GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL), "", 0);
    write_truncate("broker-save-write",
                   CreateFileW(path_w, GENERIC_READ | GENERIC_WRITE, SHARE, NULL, OPEN_EXISTING, 0, NULL),
                   "broker saved", 12, 6);
    file = CreateFileW(path_w, GENERIC_READ | GENERIC_WRITE, SHARE, NULL, OPEN_EXISTING, 0, NULL);
    check("broker-save-bound", file != INVALID_HANDLE_VALUE, GetLastError());
    SetFilePointer(file, BROKER_SAVE_MAX + 1, NULL, FILE_BEGIN);
    ok = SetEndOfFile(file);
    error = GetLastError();
    check("broker-save-bound", !ok && error == ERROR_DISK_FULL, error);
    CloseHandle(file);
    check_contents("broker-save-read",
                   CreateFileW(path_w, GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL), "broker", 6);

    check_denied("broker-caller-name", SIBLING, GENERIC_READ);
    check_denied("broker-caller-direct", SIBLING_DIRECT, GENERIC_READ);
}

static void test_dialog_open(void)
{
    BOOL ok;

    prepare(L"notes", IDOK);
    ok = GetOpenFileNameW(&ofn_w);
    check_notes_w("open-w", ok);
    check_contents("open-w-read",
                   CreateFileW(path_w, GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL), "hello", 5);

    prepare(L"notes", IDOK);
    ok = GetOpenFileNameA(&ofn_a);
    check_notes_a("open-a", ok);
    check_contents("open-a-read",
                   CreateFileA(path_a, GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL), "hello", 5);
}

static void test_dialog_errors(void)
{
    BOOL ok;
    WORD needed;

    check_struct_size("struct-size");

    /* Follows a failure, so a stale extended error would show here. */
    prepare(L"notes.txt", IDCANCEL);
    ok = GetOpenFileNameW(&ofn_w);
    check_refused("cancel-w", ok, 0);
    prepare(L"notes.txt", IDCANCEL);
    ok = GetSaveFileNameA(&ofn_a);
    check_refused("cancel-a", ok, 0);

    /* The required size is "P:\notes.txt" and its NUL. */
    prepare(L"notes.txt", IDOK);
    ofn_w.nMaxFile = 3;
    ok = GetOpenFileNameW(&ofn_w);
    check_refused("small-w", ok, FNERR_BUFFERTOOSMALL);
    needed = (WORD)path_w[0];
    check("small-w-size", needed == 13, needed);
    prepare(L"notes.txt", IDOK);
    ofn_a.nMaxFile = 3;
    ok = GetOpenFileNameA(&ofn_a);
    check_refused("small-a", ok, FNERR_BUFFERTOOSMALL);
    needed = MAKEWORD((BYTE)path_a[0], (BYTE)path_a[1]);
    check("small-a-size", needed == 13, needed);

    prepare(L"sibling.txt", IDOK);
    ok = GetOpenFileNameW(&ofn_w);
    check_refused("open-sibling", ok, FNERR_INVALIDFILENAME);
    prepare(L"public.txt", IDOK);
    ok = GetSaveFileNameW(&ofn_w);
    check_refused("save-public", ok, FNERR_INVALIDFILENAME);

    /* A failing call made inside the hook must not disturb the outer dialog. */
    prepare(L"notes.txt", IDCANCEL);
    run.nested = TRUE;
    ok = GetOpenFileNameW(&ofn_w);
    check_refused("nested-cancel", ok, 0);
    prepare(L"notes", IDOK);
    run.nested = TRUE;
    ok = GetOpenFileNameW(&ofn_w);
    check_notes_w("nested-open", ok);

    prepare(L"notes.txt", IDOK);
    run.veto = TRUE;
    ok = GetOpenFileNameW(&ofn_w);
    check_refused("veto", ok, 0);
    check("veto-count", run.fileok == 1, run.fileok);
}

static void test_dialog_template(void)
{
    /* DLGTEMPLATE holding one static control, as little-endian words. */
    static const WORD words[] = {
        0x0400, 0x5400, 0, 0,             /* WS_CHILD|WS_VISIBLE|WS_CLIPSIBLINGS|DS_CONTROL */
        1, 0, 0, 100, 12, 0, 0, 0,        /* one item; x y cx cy; no menu, class or title */
        0x0000, 0x5000, 0, 0,             /* WS_CHILD|WS_VISIBLE */
        2, 2, 90, 8, TEMPLATE_CHILD,      /* x y cx cy id */
        0xFFFF, 0x0082, L'T', 0, 0,       /* static class; text; no creation data */
    };
    /* Fixed memory: the handle is also the pointer, for GlobalLock and LockResource. */
    volatile WORD *memory = (volatile WORD *)GlobalAlloc(GMEM_FIXED, sizeof(words));
    DWORD i;
    BOOL ok;

    check("template-alloc", memory != NULL, GetLastError());
    for (i = 0; i < ARRAYSIZE(words); i++)
        memory[i] = words[i];

    prepare(L"notes", IDOK);
    run.template_child = TRUE;
    ofn_w.Flags |= OFN_ENABLETEMPLATEHANDLE;
    ofn_w.hInstance = (HINSTANCE)memory;
    ok = GetOpenFileNameW(&ofn_w);
    check_notes_w("template", ok);
    GlobalFree((HGLOBAL)memory);
}

static void test_dialog_save(void)
{
    BOOL ok;

    prepare(L"notes", IDOK);
    ok = GetSaveFileNameW(&ofn_w);
    check_notes_w("save-w", ok);
    write_truncate("save-w-write",
                   CreateFileW(path_w, GENERIC_READ | GENERIC_WRITE, SHARE, NULL, OPEN_ALWAYS, 0, NULL),
                   "saved by captest", 16, 5);
    check_contents("save-w-read",
                   CreateFileW(path_w, GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL), "saved", 5);

    /* Also puts back the original contents. */
    prepare(L"notes", IDOK);
    ok = GetSaveFileNameA(&ofn_a);
    check_notes_a("save-a", ok);
    write_truncate("save-a-write",
                   CreateFileA(path_a, GENERIC_READ | GENERIC_WRITE, SHARE, NULL, OPEN_ALWAYS, 0, NULL),
                   "hello again", 11, 5);
    check_contents("save-a-read",
                   CreateFileA(path_a, GENERIC_READ, SHARE, NULL, OPEN_EXISTING, 0, NULL), "hello", 5);
}

VOID WINAPI CapMain(void)
{
    check("set-watchdog", SetTimer(NULL, 0, WATCHDOG_MS, watchdog) != 0, GetLastError());
    test_capabilities();
    test_files();
    test_file_title();
    test_broker();
    test_dialog_open();
    test_dialog_errors();
    test_dialog_template();
    test_dialog_save();
    DbgPrint("RBT captest PASS\n");
    ExitProcess(0);
}
