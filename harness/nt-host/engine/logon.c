/* Session zero's first Win32 client. USER owns the desktop, nonclient
 * frames, controls and rendering. Boot rendezvous use named NT events. */
#define WIN32_NO_STATUS
#include <windows.h>
#define NTOS_MODE_USER
#include <ndk/exfuncs.h>
#include <ndk/obfuncs.h>
#include <ndk/rtlfuncs.h>

BOOL WINAPI RegisterLogonProcess(DWORD, BOOL);
ULONG __cdecl DbgPrint(const char *, ...);

/* RBT_NT_DOMAIN_PROOF is TEST ONLY: it replaces the one external program with
 * two that overlap under one executive. Only build.sh may define it. Nothing
 * in the boot volume can select it. */
#if defined(RBT_NT_DOMAIN_PROOF) && !defined(RBT_NT_EXTERNAL)
#error RBT_NT_DOMAIN_PROOF requires RBT_NT_EXTERNAL
#endif

#ifdef RBT_NT_EXTERNAL
/* Tells boot.c to end the instance. NULL in an instance that launches nothing,
 * and once a package's program has exited. */
static HANDLE application_failed;
#endif

static DECLSPEC_NORETURN void fail(const char *step)
{
    DWORD error = GetLastError();
    DbgPrint("Desktop: %s failed: %lu\n", step, error);
#ifdef RBT_NT_EXTERNAL
    if (application_failed) NtSetEvent(application_failed, NULL);
#endif
    ExitProcess(error ? error : ERROR_GEN_FAILURE);
}

#ifndef RBT_NT_DOMAIN_PROOF /* It launches with domain_start instead. */
/* Returns the process handle, which the caller closes, or NULL. flags is zero
 * or DETACHED_PROCESS, which starts a console program without any console. */
static HANDLE spawn(PCWSTR image, PWSTR command, PCWSTR directory, DWORD flags)
{
    STARTUPINFOW start = {0};
    PROCESS_INFORMATION child;
    start.cb = sizeof(start);
    start.lpDesktop = L"WinSta0\\Default";
    if (!CreateProcessW(image, command, NULL, NULL, FALSE, flags, NULL, directory, &start, &child)) {
        DbgPrint("Desktop: %S launch failed: %lu status %08lx\n", image, GetLastError(), RtlGetLastNtStatus());
        return NULL;
    }
    DbgPrint("Desktop: %S launched pid %lu\n", image, child.dwProcessId);
    CloseHandle(child.hThread);
    return child.hProcess;
}
#endif

#ifdef RBT_NT_EXTERNAL
static DECLSPEC_NORETURN void fail_event(const char *step, NTSTATUS status)
{
    DbgPrint("Desktop: %s status %08lx\n", step, status);
    SetLastError(RtlNtStatusToDosError(status));
    fail(step);
}

/* The handle is not inheritable. */
static NTSTATUS open_event(PCWSTR path, ACCESS_MASK access, HANDLE *event)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attrs;
    RtlInitUnicodeString(&name, path);
    InitializeObjectAttributes(&attrs, &name, 0, NULL, NULL);
    return NtOpenEvent(event, access, &attrs);
}

/* boot.c creates these events before starting the session, and only in the
 * instance that launches the external program. Returns NULL in the other one,
 * and otherwise opens all three. Call before signaling RbtDesktopReady: boot.c
 * may close its own handles after. */
static HANDLE open_pump(HANDLE *closed)
{
    HANDLE pump, failed;
    NTSTATUS status = open_event(L"\\RbtDesktopPumpReady", SYNCHRONIZE, &pump);
    if (status == STATUS_OBJECT_NAME_NOT_FOUND) return NULL;
    if (status) fail_event("RbtDesktopPumpReady", status);
    status = open_event(L"\\RbtApplicationFailed", EVENT_MODIFY_STATE, &failed);
    if (status) fail_event("RbtApplicationFailed", status);
    application_failed = failed;
    status = open_event(L"\\RbtApplicationClosed", EVENT_MODIFY_STATE, closed);
    if (status) fail_event("RbtApplicationClosed", status);
    return pump;
}

/* Wait for boot.c's connected pump and its first presentation. Boot ends the
 * whole instance if the display is not connected, so this needs no timeout.
 * Closes the handle, so the external program never coexists with it. */
static void wait_for_pump(HANDLE pump)
{
    NTSTATUS status = NtWaitForSingleObject(pump, FALSE, NULL);
    NtClose(pump);
    if (status) fail_event("RbtDesktopPumpReady", status); /* Anything but a satisfied wait. */
}

/* Win32k creates the display surface and paints the desktop on the first DC.
 * No window here asks for one, and boot.c checks the surface as soon as
 * RbtDesktopReady is signaled, so call this first. */
static void activate_display(void)
{
    HDC dc = GetDC(NULL);
    if (!dc) fail("GetDC");
    int width = GetDeviceCaps(dc, HORZRES), height = GetDeviceCaps(dc, VERTRES);
    int bits = GetDeviceCaps(dc, BITSPIXEL) * GetDeviceCaps(dc, PLANES);
    DbgPrint("Desktop: display %dx%d, %d bits\n", width, height, bits);
    if (width <= 0 || height <= 0 || bits != 32) {
        SetLastError(ERROR_INVALID_DATA); /* GetDeviceCaps sets no error. */
        fail("GetDeviceCaps");
    }
    if (!ReleaseDC(NULL, dc)) fail("ReleaseDC");
}

/* This file names the external program. native.py generates it in the read-only
 * boot volume and lets no other file take its name. */
#define SYSTEM_PATH L"C:\\ReactOS\\System32\\"
#define LAUNCH_PATH L"C:\\ReactOS\\System32\\rbtlaunch.bin"
#define LAUNCH_MAGIC 0x4c544252u /* "RBTL" */
#define LAUNCH_VERSION 2u
#define LAUNCH_PACKAGE 1u        /* Set for RBT_NT_PACKAGE, clear for RBT_NT_APP. */
#define LAUNCH_NONINTERACTIVE 2u /* Requested explicitly, for a console program only. */

/* Written by launch_record() in app.py. The strings follow in the order of
 * their lengths, which are in WCHARs and include each string's NUL. */
typedef struct {
    ULONG Magic, Version, Size;
    ULONG Flags; /* LAUNCH_PACKAGE and LAUNCH_NONINTERACTIVE. No other bit is valid. */
    ULONG Application, Command, Directory;
    WCHAR Strings[];
} LAUNCH_RECORD;
C_ASSERT(FIELD_OFFSET(LAUNCH_RECORD, Strings) == 28);
C_ASSERT(sizeof(LAUNCH_RECORD) == 28);

/* Longest strings, with the NUL. An RBT_FILE name has at most 47 characters. */
#define APPLICATION_MAX (sizeof(SYSTEM_PATH) / sizeof(WCHAR) + 47)
#define COMMAND_MAX 32767u /* CreateProcessW's limit. */
#define DIRECTORY_MAX (MAX_PATH - 1u) /* Leaves room for a trailing backslash. */
#define LAUNCH_SIZE_MAX (sizeof(LAUNCH_RECORD) + \
                         (APPLICATION_MAX + COMMAND_MAX + DIRECTORY_MAX) * sizeof(WCHAR))

/* Pointers into the record, which is never freed. */
typedef struct {
    PCWSTR Application;
    PWSTR Command; /* Writable, as CreateProcessW requires. */
    PCWSTR Directory;
    BOOL Package; /* The instance closes when the program exits. */
    BOOL Noninteractive; /* The program starts without a console. */
} LAUNCH;

static DECLSPEC_NORETURN void fail_launch(DWORD error)
{
    SetLastError(error);
    fail("launch record");
}

/* Its only NUL is the last of its length WCHARs. length is not zero. */
static BOOL launch_string(PCWSTR string, ULONG length)
{
    for (ULONG i = 0; i < length - 1; ++i)
        if (!string[i]) return FALSE;
    return !string[length - 1];
}

/* A drive, colon and backslash, then no character that Windows forbids. */
static BOOL launch_path(PCWSTR path)
{
    WCHAR drive = path[0] | 0x20;
    if (drive < L'a' || drive > L'z' || path[1] != L':' || path[2] != L'\\') return FALSE;
    for (path += 3; *path; ++path) {
        if (*path < L' ') return FALSE;
        switch (*path) {
        case L'/': case L':': case L'*': case L'?':
        case L'"': case L'<': case L'>': case L'|':
            return FALSE;
        }
    }
    return TRUE;
}

/* An ASCII *.exe directly in System32. length includes the NUL. */
static BOOL launch_application(PCWSTR path, ULONG length)
{
    static const WCHAR prefix[] = SYSTEM_PATH;
    const ULONG start = sizeof(prefix) / sizeof(WCHAR) - 1;
    if (length <= start + sizeof(".exe") || !launch_path(path)) return FALSE;
    for (ULONG i = 0; i < start; ++i)
        if (path[i] != prefix[i]) return FALSE;
    for (ULONG i = start; i < length - 1; ++i)
        if (path[i] == L'\\' || path[i] > L'~') return FALSE;
    PCWSTR suffix = path + length - sizeof(".exe");
    return suffix[0] == L'.' && (suffix[1] | 0x20) == L'e' &&
           (suffix[2] | 0x20) == L'x' && (suffix[3] | 0x20) == L'e';
}

/* The application in quotes, then nothing or a space and the arguments. */
static BOOL launch_command(PCWSTR command, PCWSTR application)
{
    if (*command++ != L'"') return FALSE;
    while (*application)
        if (*command++ != *application++) return FALSE;
    return command[0] == L'"' && (!command[1] || command[1] == L' ');
}

/* Read and check the whole record. There is no default program: any defect
 * ends this process. The file is closed before the program can start. */
static LAUNCH load_launch(PCWSTR path)
{
    LARGE_INTEGER size;
    DWORD length;
    HANDLE file = CreateFileW(path,GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (file == INVALID_HANDLE_VALUE) fail("launch record open");
    if (!GetFileSizeEx(file, &size)) fail("launch record size");
    if (size.QuadPart < (LONGLONG)sizeof(LAUNCH_RECORD) || size.QuadPart > (LONGLONG)LAUNCH_SIZE_MAX)
        fail_launch(ERROR_BAD_LENGTH);
    LAUNCH_RECORD *record = HeapAlloc(GetProcessHeap(), 0, size.LowPart);
    if (!record) fail_launch(ERROR_NOT_ENOUGH_MEMORY); /* HeapAlloc sets no error. */
    if (!ReadFile(file, record, size.LowPart, &length, NULL)) fail("launch record read");
    if (length != size.LowPart) fail_launch(ERROR_HANDLE_EOF);
    CloseHandle(file);

    if (record->Magic != LAUNCH_MAGIC || record->Version != LAUNCH_VERSION || record->Size != length ||
        (record->Flags & ~(LAUNCH_PACKAGE | LAUNCH_NONINTERACTIVE)))
        fail_launch(ERROR_BAD_FORMAT);
    /* Bound each length first, so that the sum cannot wrap. */
    if (!record->Application || record->Application > APPLICATION_MAX ||
        !record->Command || record->Command > COMMAND_MAX ||
        !record->Directory || record->Directory > DIRECTORY_MAX ||
        sizeof(*record) + (record->Application + record->Command + record->Directory) * sizeof(WCHAR) != length)
        fail_launch(ERROR_BAD_LENGTH);

    PWSTR application = record->Strings;
    PWSTR command = application + record->Application;
    PWSTR directory = command + record->Command;
    if (!launch_string(application, record->Application) || !launch_string(command, record->Command) ||
        !launch_string(directory, record->Directory))
        fail_launch(ERROR_INVALID_DATA);
    if (!launch_application(application, record->Application) || !launch_path(directory))
        fail_launch(ERROR_BAD_PATHNAME);
    if (!launch_command(command, application)) fail_launch(ERROR_INVALID_DATA);
    return (LAUNCH){application, command, directory, (record->Flags & LAUNCH_PACKAGE) != 0,
                    (record->Flags & LAUNCH_NONINTERACTIVE) != 0};
}

#ifdef RBT_NT_DOMAIN_PROOF
/* TEST ONLY. Each program must set the event in its standard output once, when
 * it is held, then wait for the one in its standard input and exit with zero.
 * Identities are the ones CreateProcessW returned, never a program's claim. */
#define PEER_PATH L"C:\\ReactOS\\System32\\rbtpeer.bin"
#define DOMAIN_STEP_MS 60000u /* For each wait. */
#define DOMAIN_HANDLE_MAX 0x10000u /* Far above any handle value here. */

typedef struct {
    LAUNCH Launch;
    HANDLE Process;
    HANDLE Ready;   /* Set by the program. A wait consumes it, so a second signal shows. */
    HANDLE Release; /* Set by this process. */
    DWORD Pid;
} DOMAIN_PEER;

static DECLSPEC_NORETURN void domain_fail(const char *step, DWORD error)
{
    SetLastError(error);
    fail(step);
}

/* Leave no handle inheritable. RTL opens the current directory with
 * OBJ_INHERIT, so a launch that inherits would pass on more than its events. */
static void domain_seal(void)
{
    DWORD count, flags;
    if (!GetProcessHandleCount(GetCurrentProcess(), &count)) fail("domain handle count");
    for (ULONG_PTR value = 4; count; value += 4) {
        HANDLE handle = (HANDLE)value;
        if (value >= DOMAIN_HANDLE_MAX) domain_fail("domain handle scan", ERROR_INVALID_HANDLE);
        if (!GetHandleInformation(handle, &flags)) continue; /* A free slot. */
        --count;
        if ((flags & HANDLE_FLAG_INHERIT) && !SetHandleInformation(handle, HANDLE_FLAG_INHERIT, 0))
            fail("domain handle seal");
    }
}

static HANDLE domain_event(void)
{
    HANDLE event;
    NTSTATUS status = NtCreateEvent(&event, SYNCHRONIZE | EVENT_MODIFY_STATE, NULL, SynchronizationEvent, FALSE);
    if (status) fail_event("domain event", status);
    return event;
}

/* An inheritable duplicate with only the given access. */
static HANDLE domain_grant(HANDLE event, DWORD access)
{
    HANDLE grant;
    if (!DuplicateHandle(GetCurrentProcess(), event, GetCurrentProcess(), &grant, access, TRUE, 0))
        fail("domain event grant");
    return grant;
}

/* The two grants are the only inheritable handles, and only during this call. */
static void domain_start(DOMAIN_PEER *peer)
{
    STARTUPINFOW start = {0};
    PROCESS_INFORMATION child;
    const LAUNCH *launch = &peer->Launch;
    peer->Ready = domain_event();
    peer->Release = domain_event();
    domain_seal();
    start.cb = sizeof(start);
    start.lpDesktop = L"WinSta0\\Default";
    start.dwFlags = STARTF_USESTDHANDLES;
    start.hStdInput = domain_grant(peer->Release, SYNCHRONIZE);
    start.hStdOutput = domain_grant(peer->Ready, EVENT_MODIFY_STATE);
    BOOL ok = CreateProcessW(launch->Application, launch->Command, NULL, NULL, TRUE, 0, NULL,
                             launch->Directory, &start, &child);
    DWORD error = GetLastError();
    BOOL closed = CloseHandle(start.hStdInput);
    closed = CloseHandle(start.hStdOutput) && closed;
    if (!ok) {
        DbgPrint("Desktop: %S launch failed: %lu status %08lx\n", launch->Application, error,
                 RtlGetLastNtStatus());
        domain_fail("domain program launch", error);
    }
    if (!closed) fail("domain grant close");
    DbgPrint("Desktop: %S launched pid %lu\n", launch->Application, child.dwProcessId);
    CloseHandle(child.hThread);
    peer->Process = child.hProcess;
    peer->Pid = child.dwProcessId;
}

/* Pump messages until the last handle is signaled. The others are guards, and
 * any of them ends the proof. A wait reports the lowest signaled index, so a
 * guard wins over a target signaled at the same time. */
static void domain_wait(const char *step, const HANDLE *handles, DWORD count)
{
    MSG msg;
    DWORD start = GetTickCount(), elapsed;
    while ((elapsed = GetTickCount() - start) < DOMAIN_STEP_MS) {
        DWORD wait = MsgWaitForMultipleObjects(count, handles, FALSE, DOMAIN_STEP_MS - elapsed, QS_ALLINPUT);
        if (wait == WAIT_TIMEOUT) break;
        if (wait == WAIT_OBJECT_0 + count - 1) return;
        if (wait < WAIT_OBJECT_0 + count - 1) {
            DbgPrint("Domain: %s: guard %lu signaled\n", step, wait - WAIT_OBJECT_0);
            domain_fail(step, ERROR_PROCESS_ABORTED);
        }
        if (wait != WAIT_OBJECT_0 + count) fail(step);
        /* Drain the queue, but not past the deadline. */
        while (GetTickCount() - start < DOMAIN_STEP_MS && PeekMessageW(&msg, NULL, 0, 0, PM_REMOVE)) {
            if (msg.message == WM_QUIT) domain_fail(step, ERROR_CANCELLED);
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
    domain_fail(step, ERROR_TIMEOUT);
}

/* Its ready signal has been consumed. It must still run, and not signal again. */
static void domain_held(const char *step, const DOMAIN_PEER *peer)
{
    if (WaitForSingleObject(peer->Process, 0) != WAIT_TIMEOUT ||
        WaitForSingleObject(peer->Ready, 0) != WAIT_TIMEOUT)
        domain_fail(step, ERROR_PROCESS_ABORTED);
}

/* The process has exited. Closes everything held for it. */
static void domain_retire(const char *step, DOMAIN_PEER *peer)
{
    DWORD status;
    if (!GetExitCodeProcess(peer->Process, &status)) fail("GetExitCodeProcess");
    DbgPrint("Desktop: %S exited status %08lx\n", peer->Launch.Application, status);
    if (status) domain_fail(step, ERROR_PROCESS_ABORTED);
    if (!CloseHandle(peer->Process) || !CloseHandle(peer->Ready) || !CloseHandle(peer->Release)) fail(step);
    peer->Process = peer->Ready = peer->Release = NULL;
}

/* Hold A, hold B beside it, retire A while B is held, then retire B. Returns
 * after signaling the same close event as a package that has exited. */
static void domain_proof(HANDLE closed)
{
    DOMAIN_PEER a = {0}, b = {0};
    UNICODE_STRING first, second;

    /* Check both records before anything runs. */
    a.Launch = load_launch(LAUNCH_PATH);
    b.Launch = load_launch(PEER_PATH);
    if (!a.Launch.Package || !b.Launch.Package || a.Launch.Noninteractive || b.Launch.Noninteractive)
        fail_launch(ERROR_BAD_FORMAT);
    RtlInitUnicodeString(&first, a.Launch.Application);
    RtlInitUnicodeString(&second, b.Launch.Application);
    if (RtlEqualUnicodeString(&first, &second, TRUE)) fail_launch(ERROR_DUP_NAME);

    domain_start(&a);
    domain_wait("domain A ready", (const HANDLE[]){a.Process, a.Ready}, 2);
    domain_held("domain A held", &a);
    DbgPrint("Domain: A held pid %lu\n", a.Pid);

    domain_start(&b);
    domain_wait("domain B ready", (const HANDLE[]){a.Process, a.Ready, b.Process, b.Ready}, 4);
    domain_held("domain A held beside B", &a);
    domain_held("domain B held beside A", &b);
    DbgPrint("Domain: both held A=%lu B=%lu\n", a.Pid, b.Pid);

    if (!SetEvent(a.Release)) fail("domain A release");
    domain_wait("domain A exit", (const HANDLE[]){b.Process, b.Ready, a.Ready, a.Process}, 4);
    domain_retire("domain A retire", &a);
    domain_held("domain B held after A", &b);
    DbgPrint("Domain: A retired pid %lu B live pid %lu\n", a.Pid, b.Pid);

    if (!SetEvent(b.Release)) fail("domain B release");
    domain_wait("domain B exit", (const HANDLE[]){b.Ready, b.Process}, 2);
    domain_retire("domain B retire", &b);
    DbgPrint("Domain: B retired pid %lu\n", b.Pid);

    if (!SetEvent(closed)) fail("RbtApplicationClosed");
    /* As in run_external, a later failure must not cancel the checkpoint. */
    CloseHandle(application_failed);
    application_failed = NULL;
    CloseHandle(closed);
}
#endif

/* Run the one external program, or none without a pump event. This thread
 * owns the desktop, so it keeps pumping messages in either case, and after
 * the program exits. When a package's program exits, boot.c saves the hives
 * and ends the instance; otherwise the desktop stays. */
static DECLSPEC_NORETURN void run_external(HANDLE pump, HANDLE closed)
{
    MSG msg;
    HANDLE child = NULL;
    LAUNCH launch = {0};
    if (pump) {
        wait_for_pump(pump);
#ifdef RBT_NT_DOMAIN_PROOF
        domain_proof(closed); /* No child is left, so only the last loop runs. */
#else
        launch = load_launch(LAUNCH_PATH);
        if (launch.Noninteractive)
            DbgPrint("Desktop: %S noninteractive, launching without a console\n", launch.Application);
        child = spawn(launch.Application, launch.Command, launch.Directory,
                      launch.Noninteractive ? DETACHED_PROCESS : 0);
        if (!child) fail("external program launch");
#endif
    } else {
        DbgPrint("Desktop: no external program in this instance\n");
    }
    while (child) {
        DWORD wait = MsgWaitForMultipleObjects(1, &child, FALSE, INFINITE, QS_ALLINPUT);
        if (wait == WAIT_OBJECT_0) {
            DWORD status;
            if (!GetExitCodeProcess(child, &status)) fail("GetExitCodeProcess");
            DbgPrint("Desktop: %S exited status %08lx\n", launch.Application, status);
            CloseHandle(child);
            child = NULL;
            if (launch.Package) {
                if (!SetEvent(closed)) fail("RbtApplicationClosed");
                /* A later failure here must not cancel the checkpoint. */
                CloseHandle(application_failed);
                application_failed = NULL;
            }
            CloseHandle(closed);
        } else if (wait == WAIT_OBJECT_0 + 1) {
            /* Drain the queue: the next wait only reports new input. */
            while (PeekMessageW(&msg, NULL, 0, 0, PM_REMOVE)) {
                if (msg.message == WM_QUIT) {
                    if (launch.Package) {
                        SetLastError(ERROR_CANCELLED);
                        fail("desktop message loop");
                    }
                    CloseHandle(child);
                    ExitProcess((UINT)msg.wParam);
                }
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        } else {
            fail("MsgWaitForMultipleObjects");
        }
    }
    BOOL result;
    while ((result = GetMessageW(&msg, NULL, 0, 0)) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    if (result < 0) fail("GetMessage");
    ExitProcess((UINT)msg.wParam);
}
#else
static void launch(PCWSTR image, PWSTR command, PCWSTR directory)
{
    HANDLE child = spawn(image, command, directory, 0);
    if (child) CloseHandle(child);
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
#endif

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
#ifndef RBT_NT_EXTERNAL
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
#endif

#ifdef RBT_NT_EXTERNAL
    activate_display();
    HANDLE closed = NULL;
    HANDLE pump = open_pump(&closed);
#endif
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attrs;
    HANDLE ready;
    RtlInitUnicodeString(&name, L"\\RbtDesktopReady");
    InitializeObjectAttributes(&attrs, &name, 0, NULL, NULL);
    if (NtOpenEvent(&ready, EVENT_MODIFY_STATE, &attrs) < 0 || !SetEvent(ready))
        fail("RbtDesktopReady");
    CloseHandle(ready);
#ifdef RBT_NT_EXTERNAL
    run_external(pump, closed);
#else
#ifdef RBT_CAPDLLS
    launch(L"C:\\ReactOS\\System32\\captest.exe", NULL, L"C:\\ReactOS\\System32");
#endif
    MSG msg;
    BOOL result;
    while ((result = GetMessageW(&msg, NULL, 0, 0)) > 0) {
        if (msg.message == WM_KEYDOWN && msg.wParam >= VK_F3 && msg.wParam <= VK_F9) {
            static const PCWSTR apps[] = {
                L"C:\\ReactOS\\System32\\regedit.exe",
                L"C:\\ReactOS\\System32\\clipbrd.exe",
                L"C:\\ReactOS\\System32\\winmine.exe",
                L"C:\\ReactOS\\System32\\calc.exe",
                L"C:\\ReactOS\\System32\\notepad.exe",
                L"C:\\ReactOS\\System32\\fifteen.exe",
                L"C:\\ReactOS\\System32\\notepad.exe",
            };
            if (!(msg.lParam & (1L << 30))) {
                WCHAR notes[] = L"notepad.exe D:\\notes.txt";
                launch(apps[msg.wParam - VK_F3], msg.wParam == VK_F9 ? notes : NULL,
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
#endif
}
