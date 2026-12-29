// animate.exe builtin|custom: play AVIs through the local comctl32.dll, which reads them with winmm.dll.
// Needs AVI resource 101 in this program, and synthetic.avi in the current directory. expected() gives the pixels.
// This program must not import winmm.dll: comctl32 loads it.
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#include <commctrl.h>
#define PSAPI_VERSION 2 // EnumProcessModules is in kernel32.
#include <psapi.h>

#define CHECK(condition) do { \
    if (!(condition)) { \
        DWORD error_ = GetLastError(); \
        fprintf(stderr, "animate.c:%d: %s (last error %lu)\n", __LINE__, #condition, error_); \
        exit(1); \
    } \
} while (0)
#define COUNT(array) (sizeof(array) / sizeof((array)[0]))

enum { Width = 5, Height = 3, Frames = 3 };
enum { CanvasWidth = 8, CanvasHeight = 5, Untouched = 0xa5a5a5 }; // Larger than a frame, to catch overdraw.
enum Kind { Resource, File };

static const WCHAR file_name[] = L"synthetic.avi", missing_name[] = L"missing.avi";
static const char *const kind_names[] = {"resource", "file"};

static HWND control;
static HDC canvas;
static DWORD *pixels;

// --- modules ----------------------------------------------------------------

static void check_imports(void)
{
    const BYTE *base = (const BYTE *)GetModuleHandleW(NULL);
    const IMAGE_NT_HEADERS *nt = (const IMAGE_NT_HEADERS *)(base + ((const IMAGE_DOS_HEADER *)base)->e_lfanew);
    DWORD offset = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress;
    CHECK(offset);
    const IMAGE_IMPORT_DESCRIPTOR *import = (const IMAGE_IMPORT_DESCRIPTOR *)(base + offset);
    for (; import->Name; ++import) CHECK(_stricmp((const char *)(base + import->Name), "winmm.dll"));
}

// Check that exactly one module has this name, and that it is next to this program or in the system directory.
static HMODULE check_module(const WCHAR *name, BOOL local)
{
    WCHAR expected[MAX_PATH], actual[MAX_PATH];
    DWORD length;
    if (local) {
        length = GetModuleFileNameW(NULL, expected, MAX_PATH);
        CHECK(length && length < MAX_PATH);
        while (length && expected[length - 1] != '\\') --length;
        CHECK(length);
        --length;
    } else {
        length = GetSystemDirectoryW(expected, MAX_PATH);
    }
    CHECK(length && length + 1 + (DWORD)lstrlenW(name) < MAX_PATH);
    expected[length] = '\\';
    lstrcpyW(expected + length + 1, name);

    HMODULE modules[512], found = NULL;
    DWORD bytes;
    CHECK(EnumProcessModules(GetCurrentProcess(), modules, sizeof(modules), &bytes) && bytes <= sizeof(modules));
    for (DWORD i = 0; i < bytes / sizeof(modules[0]); ++i) {
        length = GetModuleFileNameW(modules[i], actual, MAX_PATH);
        CHECK(length && length < MAX_PATH);
        const WCHAR *base = wcsrchr(actual, '\\');
        if (lstrcmpiW(base ? base + 1 : actual, name)) continue;
        printf("%ls: %ls\n", name, actual);
        if (found || lstrcmpiW(actual, expected)) {
            fprintf(stderr, "animate.c: expected only %ls\n", expected);
            exit(1);
        }
        found = modules[i];
    }
    if (!found) {
        fprintf(stderr, "animate.c: %ls is not loaded\n", name);
        exit(1);
    }
    return found;
}

static void check_class(HMODULE comctl32)
{
    ULONG_PTR procedure = GetClassLongPtrW(control, GCLP_WNDPROC);
    MEMORY_BASIC_INFORMATION memory;
    CHECK(procedure && VirtualQuery((const void *)procedure, &memory, sizeof(memory)) == sizeof(memory));
    CHECK(memory.AllocationBase == (void *)comctl32);
    CHECK((ULONG_PTR)GetWindowLongPtrW(control, GWLP_WNDPROC) == procedure); // Not subclassed.
}

// --- pixels -----------------------------------------------------------------

static void make_canvas(void)
{
    BITMAPINFO info = {.bmiHeader = {
        .biSize = sizeof(BITMAPINFOHEADER), .biWidth = CanvasWidth, .biHeight = -CanvasHeight,
        .biPlanes = 1, .biBitCount = 32, .biCompression = BI_RGB,
    }};
    void *bits = NULL;
    CHECK((canvas = CreateCompatibleDC(NULL)));
    HBITMAP bitmap = CreateDIBSection(canvas, &info, DIB_RGB_COLORS, &bits, NULL, 0);
    CHECK(bitmap && bits && SelectObject(canvas, bitmap));
    pixels = bits;
}

static DWORD expected(enum Kind kind, int frame, int x, int y)
{
    int k = kind == File;
    int red = 17 + 43 * frame + 11 * x + 3 * y;
    int green = 31 + 53 * k + 9 * y + 7 * frame;
    int blue = 201 - 23 * frame - 13 * x - 17 * k;
    return (DWORD)(red << 16 | green << 8 | blue);
}

static void print_client(void)
{
    GdiFlush();
    memset(pixels, Untouched & 0xff, CanvasWidth * CanvasHeight * sizeof(*pixels));
    SendMessageW(control, WM_PRINTCLIENT, (WPARAM)canvas, PRF_CLIENT);
    GdiFlush();
}

// The control must paint this frame, or nothing if `frame` is negative.
static void check_pixels(int line, enum Kind kind, int frame)
{
    print_client();
    for (int y = 0; y < CanvasHeight; ++y) {
        for (int x = 0; x < CanvasWidth; ++x) {
            BOOL inside = frame >= 0 && x < Width && y < Height;
            DWORD want = inside ? expected(kind, frame, x, y) : Untouched;
            DWORD got = pixels[y * CanvasWidth + x] & 0xffffff;
            if (got == want) continue;
            fprintf(stderr, "animate.c:%d: ", line);
            if (frame >= 0) fprintf(stderr, "%s frame %d", kind_names[kind], frame);
            else fprintf(stderr, "nothing open");
            fprintf(stderr, ", pixel (%d,%d): got RGB %06lx, expected %06lx\n", x, y, got, want);
            exit(1);
        }
    }
}
#define CHECK_PIXELS(kind, frame) check_pixels(__LINE__, kind, frame)

// --- control ----------------------------------------------------------------

static void create_control(void)
{
    control = CreateWindowExW(0, ANIMATE_CLASSW, NULL, WS_CHILD, 0, 0, Width, Height, HWND_MESSAGE, NULL,
                              GetModuleHandleW(NULL), NULL);
    CHECK(control);
    // The control keeps its frame in a bitmap compatible with this DC, so a shallow one would lose colors.
    HDC dc = GetDC(control);
    CHECK(dc && GetDeviceCaps(dc, BITSPIXEL) * GetDeviceCaps(dc, PLANES) >= 24);
    ReleaseDC(control, dc);
}

static BOOL open_name(const WCHAR *name)
{
    return SendMessageW(control, ACM_OPENW, (WPARAM)GetModuleHandleW(NULL), (LPARAM)name) != 0;
}

static BOOL open_kind(enum Kind kind)
{
    return open_name(kind == File ? file_name : MAKEINTRESOURCEW(101));
}

// from == to shows one frame before returning. Other valid ranges would play in the background, so are not used.
static BOOL play(int from, int to)
{
    return SendMessageW(control, ACM_PLAY, 1, MAKELPARAM(from, to)) != 0;
}

static void check_frames(enum Kind kind)
{
    static const int order[] = {2, 0, 1, 0, 2, 1, 1};
    for (size_t i = 0; i < COUNT(order); ++i) {
        CHECK(play(order[i], order[i]));
        CHECK_PIXELS(kind, order[i]);
    }
}

// Refused ranges must leave the last frame, 1, in place.
static void check_ranges(enum Kind kind)
{
    static const struct { int from, to; } bad[] = {
        {Frames, Frames}, {0, Frames}, {Frames, Frames + 1}, {1, 0x7fff}, {0x7fff, 0x7fff}, {2, 1}, {Frames, 0},
    };
    for (size_t i = 0; i < COUNT(bad); ++i) {
        CHECK(!play(bad[i].from, bad[i].to));
        CHECK_PIXELS(kind, 1);
    }
    CHECK(play(Frames - 1, Frames - 1));
    CHECK_PIXELS(kind, Frames - 1);
}

static void check_nothing_open(void)
{
    for (int frame = 0; frame < Frames; ++frame) CHECK(!play(frame, frame));
    CHECK_PIXELS(Resource, -1);
}

static void close_control(void)
{
    open_name(NULL); // The result is not specified.
    check_nothing_open();
}

// --- sharing ----------------------------------------------------------------

static HANDLE open_file(DWORD access, DWORD share)
{
    return CreateFileW(file_name, access, share, NULL, OPEN_EXISTING, 0, NULL);
}

static void check_writer(BOOL allowed)
{
    SetLastError(ERROR_SUCCESS);
    HANDLE file = open_file(GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE);
    if (allowed) {
        CHECK(file != INVALID_HANDLE_VALUE);
        CloseHandle(file);
    } else {
        CHECK(file == INVALID_HANDLE_VALUE && GetLastError() == ERROR_SHARING_VIOLATION);
    }
}

// --- scenarios --------------------------------------------------------------

static void check_kind(enum Kind kind)
{
    for (int pass = 0; pass < 2; ++pass) { // The second pass reopens.
        CHECK(open_kind(kind));
        check_writer(kind != File);
        check_frames(kind);
        check_ranges(kind);
        close_control();
        check_writer(TRUE);
    }
    printf("PASS %s\n", kind_names[kind]);
}

// Each open replaces the last without an explicit close.
static void check_switches(void)
{
    for (int i = 0; i < 16; ++i) {
        enum Kind kind = i % 2 ? File : Resource;
        CHECK(open_kind(kind));
        check_writer(kind != File);
        check_frames(kind);
    }
    CHECK(open_kind(File)); // Replace a file with itself.
    check_writer(FALSE);
    check_frames(File);
    close_control();
    check_writer(TRUE);
    puts("PASS switches");
}

// A failed open must leave nothing open, whatever was open before.
static void check_failures(void)
{
    CHECK(GetFileAttributesW(missing_name) == INVALID_FILE_ATTRIBUTES);
    for (int i = 0; i < 2; ++i) {
        enum Kind before = i ? File : Resource;
        CHECK(open_kind(before));
        check_frames(before);
        CHECK(!open_name(missing_name));
        check_nothing_open();
        check_writer(TRUE);
    }

    CHECK(open_kind(Resource));
    check_frames(Resource);
    HANDLE exclusive = open_file(GENERIC_READ, 0);
    CHECK(exclusive != INVALID_HANDLE_VALUE);
    CHECK(!open_kind(File));
    check_nothing_open();
    CHECK(open_kind(Resource)); // Does not need the file.
    check_frames(Resource);
    CloseHandle(exclusive);
    CHECK(open_kind(File));
    check_frames(File);
    close_control();
    puts("PASS failures");
}

static void check_destroy(void)
{
    CHECK(open_kind(File));
    check_frames(File);
    check_writer(FALSE);
    CHECK(DestroyWindow(control));
    check_writer(TRUE);
    create_control();
    check_nothing_open();
    CHECK(open_kind(File));
    check_frames(File);
    CHECK(DestroyWindow(control));
    check_writer(TRUE);
    puts("PASS destroy");
}

int main(int count, char **arguments)
{
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    setvbuf(stdout, NULL, _IONBF, 0);
    CHECK(count == 2 && (!strcmp(arguments[1], "builtin") || !strcmp(arguments[1], "custom")));
    BOOL custom = !strcmp(arguments[1], "custom");
    CHECK(FindResourceW(NULL, MAKEINTRESOURCEW(101), L"AVI"));
    CHECK(GetFileAttributesW(file_name) != INVALID_FILE_ATTRIBUTES);
    check_imports();
    CHECK(!GetModuleHandleW(L"winmm.dll"));

    const INITCOMMONCONTROLSEX init = {sizeof(init), ICC_ANIMATE_CLASS};
    CHECK(InitCommonControlsEx(&init));
    make_canvas();
    create_control();
    check_class(check_module(L"comctl32.dll", TRUE));
    check_nothing_open();

    // Creating the control may already have loaded winmm.dll, through msvfw32.dll. Opening an AVI must have.
    CHECK(open_kind(Resource));
    check_module(L"winmm.dll", custom);
    close_control();
    puts("PASS modules");

    check_kind(Resource);
    check_kind(File);
    check_switches();
    check_failures();
    check_destroy();

    // Nothing loaded since may have brought in another copy.
    check_module(L"comctl32.dll", TRUE);
    check_module(L"winmm.dll", custom);
    return 0;
}
