/* Session zero's first Win32 client. USER owns the desktop, nonclient
 * frames, controls and rendering. The only boot rendezvous is an NT event. */
#define WIN32_NO_STATUS
#include <windows.h>
#define NTOS_MODE_USER
#include <ndk/exfuncs.h>
#include <ndk/rtlfuncs.h>

BOOL WINAPI RegisterLogonProcess(DWORD, BOOL);
ULONG __cdecl DbgPrint(const char *, ...);

static DECLSPEC_NORETURN void fail(const char *step)
{
    DWORD error = GetLastError();
    DbgPrint("Desktop: %s failed: %lu\n", step, error);
    ExitProcess(error ? error : ERROR_GEN_FAILURE);
}

static void launch(PCWSTR image, PWSTR command, PCWSTR directory)
{
    STARTUPINFOW start = {0};
    PROCESS_INFORMATION child;
    start.cb = sizeof(start);
    start.lpDesktop = L"WinSta0\\Default";
    if (!CreateProcessW(image, command, NULL, NULL, FALSE, 0, NULL, directory, &start, &child)) {
        DbgPrint("Desktop: %S launch failed: %lu status %08lx\n", image, GetLastError(), RtlGetLastNtStatus());
        return;
    }
    DbgPrint("Desktop: %S launched pid %lu\n", image, child.dwProcessId);
    CloseHandle(child.hThread);
    CloseHandle(child.hProcess);
}

static LRESULT CALLBACK EditorWindow(HWND window, UINT msg, WPARAM wp, LPARAM lp)
{
    HWND edit = GetDlgItem(window, 1);
    switch (msg) {
    case WM_SIZE:
        if (edit) MoveWindow(edit, 0, 0, LOWORD(lp), HIWORD(lp), TRUE);
        return 0;
    case WM_SETFOCUS:
        if (edit) SetFocus(edit);
        return 0;
    }
    return DefWindowProcW(window, msg, wp, lp);
}

void WINAPI DesktopMain(void)
{
    DbgPrint("Desktop: Win32 client started\n");
    if (!RegisterLogonProcess(GetCurrentProcessId(), TRUE)) fail("RegisterLogonProcess");
    HWINSTA station = CreateWindowStationW(L"WinSta0", 0, MAXIMUM_ALLOWED, NULL);
    if (!station) fail("CreateWindowStation");
    DbgPrint("Desktop: station created\n");
    if (!SetProcessWindowStation(station)) fail("SetProcessWindowStation");
    HDESK desktop = CreateDesktopW(L"Default", NULL, NULL, 0, MAXIMUM_ALLOWED, NULL);
    if (!desktop) fail("CreateDesktop");
    if (!SetThreadDesktop(desktop)) fail("SetThreadDesktop");
    if (!SwitchDesktop(desktop)) fail("SwitchDesktop");
    DbgPrint("Desktop: WinSta0\\Default active\n");
    if (!LoadKeyboardLayoutW(L"00000409", KLF_ACTIVATE | KLF_SETFORPROCESS))
        fail("LoadKeyboardLayout");
    HINSTANCE instance = GetModuleHandleW(NULL);
    WNDCLASSW cls = {0};
    cls.lpfnWndProc = EditorWindow;
    cls.hInstance = instance;
    cls.hCursor = LoadCursorW(NULL, MAKEINTRESOURCEW(32512));
    cls.lpszClassName = L"SessionEditor";
    if (!RegisterClassW(&cls)) fail("RegisterClass");
    HWND frame = CreateWindowExW(0, cls.lpszClassName, L"ReactOS Editor",
                                 WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
                                 40, 48, 690, 410, NULL, NULL, instance, NULL);
    if (!frame) fail("CreateWindowEx");
    RECT client;
    GetClientRect(frame, &client);
    HWND editor = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", L"",
                                  WS_CHILD | WS_VISIBLE | WS_VSCROLL |
                                  ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN,
                                  0, 0, client.right, client.bottom, frame, (HMENU)1, instance, NULL);
    if (!editor) fail("CreateWindowEx EDIT");
    HFONT font = CreateFontW(-26, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                             OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, DEFAULT_QUALITY,
                             DEFAULT_PITCH, L"Tahoma");
    if (!font) fail("CreateFont");
    SendMessageW(editor, WM_SETFONT, (WPARAM)font, FALSE);
    ShowWindow(frame, SW_SHOWNORMAL);
    SetFocus(editor);
    UpdateWindow(frame);
    UpdateWindow(editor);
    DbgPrint("Desktop: EDIT shown\n");

    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attrs;
    HANDLE ready;
    RtlInitUnicodeString(&name, L"\\RbtDesktopReady");
    InitializeObjectAttributes(&attrs, &name, 0, NULL, NULL);
    if (NtOpenEvent(&ready, EVENT_MODIFY_STATE, &attrs) < 0 || !SetEvent(ready))
        fail("RbtDesktopReady");
    CloseHandle(ready);
    MSG msg;
    BOOL result;
    while ((result = GetMessageW(&msg, NULL, 0, 0)) > 0) {
        if (msg.message == WM_KEYDOWN && msg.wParam >= VK_F4 && msg.wParam <= VK_F9) {
            static const PCWSTR apps[] = {
                L"C:\\ReactOS\\System32\\clipbrd.exe",
                L"C:\\ReactOS\\System32\\winmine.exe",
                L"C:\\ReactOS\\System32\\calc.exe",
                L"C:\\ReactOS\\System32\\notepad.exe",
                L"C:\\ReactOS\\System32\\fifteen.exe",
                L"C:\\ReactOS\\System32\\notepad.exe",
            };
            if (!(msg.lParam & (1L << 30))) {
                WCHAR notes[] = L"notepad.exe D:\\notes.txt";
                launch(apps[msg.wParam - VK_F4], msg.wParam == VK_F9 ? notes : NULL,
                       msg.wParam == VK_F5 || msg.wParam == VK_F6 ? L"C:\\ReactOS\\System32" : L"D:\\");
            }
            continue;
        }
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
        if (msg.hwnd == editor && (msg.message == WM_LBUTTONDOWN || msg.message == WM_LBUTTONDBLCLK))
            DbgPrint("Desktop: editor click\n");
    }
    if (result < 0) fail("GetMessage");
    ExitProcess((UINT)msg.wParam);
}
