// route.c as a Win64 program without a CRT, for Wine:
//   route.exe null     Wine's own DLLs over a null device
//   route.exe absent   Wine's own DLLs without any audio driver, where nothing may open
//   route.exe rbt      RBT's built DLLs beside the program, without \\.\RbtWave: nothing may open
//
// It sees what the API reports, not the sound: the null device discards that.
// Exit status: 0, 1 for a failed check, 2 for a wrong argument, or 3 if stdout cannot be written.
#include "route.h"

#define CHECK(condition) do { if (!(condition)) endpoint_fail(__LINE__, "in route-pe.c: " #condition); } while (0)

enum Contract endpoint_contract = Wine;

static void write(const char *text)
{
    DWORD bytes = 0, written;
    while (text[bytes]) ++bytes;
    if (!WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), text, bytes, &written, NULL) || written != bytes) ExitProcess(3);
}

void endpoint_line(const char *text)
{
    write(text);
    write("\n");
}

void endpoint_fail(int line, const char *text)
{
    struct Line place;
    line_start(&place, "FAIL route.c:");
    put_number(&place, (DWORD)line);
    put(&place, ": ");
    write(place.text);
    endpoint_line(text);
    ExitProcess(1);
}

// Looked up, so that the program imports nothing but the two audio DLLs and KERNEL32.
HWND endpoint_window(void)
{
    static HWND window;
    if (window) return window;
    const HMODULE user = LoadLibraryW(L"user32.dll"); // Stays loaded.
    HWND (WINAPI *desktop)(void) = user ? (HWND (WINAPI *)(void))(void *)GetProcAddress(user, "GetDesktopWindow") : NULL;
    window = desktop ? desktop() : NULL;
    if (!window) endpoint_fail(__LINE__, "in route-pe.c: no desktop window");
    return window;
}

// The device runs by itself.
void endpoint_arm(void) {}
void endpoint_started(void) {}
void endpoint_step(void) {}
void endpoint_position(const struct Route *, DWORD) {}
void endpoint_finish(const struct Route *, struct Line *) {}

static BOOL ends_with(const WCHAR *text, const WCHAR *end)
{
    int length = 0, count = 0;
    while (text[length]) ++length;
    while (end[count]) ++count;
    while (length && (text[length - 1] == ' ' || text[length - 1] == '"')) --length;
    if (count > length) return FALSE;
    for (int i = 0; i < count; ++i)
        if (text[length - count + i] != end[i]) return FALSE;
    return TRUE;
}

// Wine marks its own DLLs after the DOS header.
static BOOL is_marked(HMODULE module)
{
    static const char mark[] = "Wine builtin DLL";
    const char *at = (const char *)module + sizeof(IMAGE_DOS_HEADER);
    for (unsigned i = 0; i < sizeof(mark); ++i)
        if (at[i] != mark[i]) return FALSE;
    return TRUE;
}

// Is the DLL that was loaded for our imports Wine's, in the system directory, or the one beside us?
static void check_module(const WCHAR *name, const char *label, BOOL builtin)
{
    static WCHAR expected[MAX_PATH + 16], actual[MAX_PATH];
    DWORD used = builtin ? GetSystemDirectoryW(expected, MAX_PATH) : GetModuleFileNameW(NULL, expected, MAX_PATH);
    CHECK(used && used < MAX_PATH);
    if (builtin) expected[used++] = '\\';
    else while (used && expected[used - 1] != '\\') --used;
    CHECK(used);
    for (DWORD i = 0; (expected[used + i] = name[i]) != 0; ++i) {}

    const HMODULE module = GetModuleHandleW(name);
    CHECK(module);
    used = GetModuleFileNameW(module, actual, MAX_PATH);
    CHECK(used && used < MAX_PATH);
    CHECK(!lstrcmpiW(actual, expected));
    CHECK(is_marked(module) == builtin);
    struct Line line;
    line_start(&line, "mapped ");
    put(&line, label);
    put(&line, builtin ? ": Wine built-in, from the system directory" : ": native, from beside the program");
    endpoint_line(line.text);
}

static void check_no_device(void)
{
    const HANDLE file = CreateFileW(L"\\\\.\\RbtWave", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                                    OPEN_EXISTING, 0, NULL);
    const DWORD error = GetLastError();
    CHECK(file == INVALID_HANDLE_VALUE);
    struct Line line;
    line_start(&line, "no RbtWave device: error ");
    put_number(&line, error);
    endpoint_line(line.text);
}

void WINAPI RouteMain(void)
{
    const WCHAR *command = GetCommandLineW();
    const BOOL null = ends_with(command, L" null"), rbt = ends_with(command, L" rbt");
    if (!null && !rbt && !ends_with(command, L" absent")) ExitProcess(2);
    if (rbt) endpoint_contract = Rbt;
    check_module(L"dsound.dll", "dsound.dll", !rbt);
    check_module(L"winmm.dll", "winmm.dll", !rbt);
    if (rbt) check_no_device();
    if (null) route_play();
    else route_denied(NoDriver);
    ExitProcess(0);
}
