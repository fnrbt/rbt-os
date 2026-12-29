/* An ordinary Win64 ShellExecute client for the desktop guest. Its source names only the
 * public shell32 API. guest.sh links rbtshell.lib ahead of a stock shell32.lib, so that
 * ShellExecuteW and ShellExecuteExW come from rbtshell.dll and CommandLineToArgvW still
 * comes from the stock shell32.dll.
 *
 * guest.sh builds two programs from this file:
 *   shellguest.exe expects a shell service that grants only "open" on NOTES. It opens NOTES
 *   exactly once, with ShellExecuteW. Both functions must deny every other request.
 *   shelldeny.exe (SHELL_DENY) expects a boot without that service, where both functions
 *   must deny NOTES and HELP.
 *
 * Exit status: 0, or the failed stage << 16 | a detail. In the OPEN_ and DENY_ stages the
 * detail is the hInstApp result: above 32 the request was accepted, otherwise it failed with
 * that SE_ERR_ code. A denial must be SE_ERR_ACCESSDENIED, so that a broken call is not taken
 * for one. In the other stages the detail is the last error, or 0 if there is none. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>

#define NOTES L"rbt-app:notes"
#define BROWSER L"rbt-app:browser"
#define HELP L"https://example.org/help"
#define DOCUMENT L"C:\\Documents\\test.txt"

/* The numbers are the high half of the exit status. */
enum stage {
    STOCK_CALL = 1,        /* The stock CommandLineToArgvW failed. */
    STOCK_RESULT = 2,      /* It returned the wrong arguments. */
    STOCK_FREE = 3,
    OPEN_NOTES = 4,        /* shellguest.exe: the granted target did not open. */
    PROCESS_HANDLE = 5,    /* ShellExecuteExW returned a process handle. */
    DENIED_ERROR = 6,      /* It denied, but the last error is not ERROR_ACCESS_DENIED. */
    /* Not denied as required: by ShellExecuteW, then (_EX, always the next number) by
     * ShellExecuteExW. */
    DENY_NOTES = 16,       /* shelldeny.exe only. */
    DENY_NOTES_EX = 17,
    DENY_HELP = 18,
    DENY_HELP_EX = 19,
    DENY_BROWSER = 20,
    DENY_BROWSER_EX = 21,
    DENY_PRINT = 22,       /* The print verb on NOTES. */
    DENY_PRINT_EX = 23,
    DENY_DOCUMENT = 24,
    DENY_DOCUMENT_EX = 25,
};

static DECLSPEC_NORETURN void fail(enum stage stage, DWORD detail)
{
    ExitProcess((DWORD)stage << 16 | (detail & 0xffff));
}

static INT_PTR execute(LPCWSTR verb, LPCWSTR target)
{
    return (INT_PTR)ShellExecuteW(NULL, verb, target, NULL, NULL, SW_SHOWNORMAL);
}

/* Neither function may accept the request. */
static void denied(LPCWSTR verb, LPCWSTR target, enum stage stage)
{
    static SHELLEXECUTEINFOW info; /* Static: clearing a local could call memset. */
    INT_PTR result = execute(verb, target);
    BOOL opened;
    DWORD error;
    if (result != SE_ERR_ACCESSDENIED) fail(stage, (DWORD)result);

    info.cbSize = sizeof(info);
    info.lpVerb = verb;
    info.lpFile = target;
    info.nShow = SW_SHOWNORMAL;
    info.hInstApp = NULL;
    info.hProcess = NULL;
    opened = ShellExecuteExW(&info);
    error = GetLastError();
    if (info.hProcess) fail(PROCESS_HANDLE, 0);
    if (opened || (INT_PTR)info.hInstApp != SE_ERR_ACCESSDENIED)
        fail(stage + 1, (DWORD)(INT_PTR)info.hInstApp);
    if (error != ERROR_ACCESS_DENIED) fail(DENIED_ERROR, error);
}

static BOOL same(LPCWSTR a, LPCWSTR b)
{
    while (*a && *a == *b) ++a, ++b;
    return *a == *b;
}

static void stock(void)
{
    int count = 0;
    LPWSTR *arguments = CommandLineToArgvW(L"guest.exe \"two words\" last", &count);
    if (!arguments) fail(STOCK_CALL, GetLastError());
    if (count != 3 || !same(arguments[0], L"guest.exe") || !same(arguments[1], L"two words")
        || !same(arguments[2], L"last"))
        fail(STOCK_RESULT, 0);
    if (LocalFree(arguments)) fail(STOCK_FREE, GetLastError());
}

void WINAPI GuestMain(void)
{
    stock();
#if SHELL_DENY
    denied(L"open", NOTES, DENY_NOTES);
    denied(L"open", HELP, DENY_HELP);
#else
    INT_PTR result = execute(L"open", NOTES); /* The only request that may open anything. */
    if (result <= 32) fail(OPEN_NOTES, (DWORD)result);
    denied(L"open", BROWSER, DENY_BROWSER);
    denied(L"open", HELP, DENY_HELP);
    denied(L"print", NOTES, DENY_PRINT);
    denied(L"open", DOCUMENT, DENY_DOCUMENT);
#endif
    ExitProcess(0);
}
