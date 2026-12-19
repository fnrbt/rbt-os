#define UNICODE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>

enum { WholeDigits = 6, FractionDigits = 3 };
enum { Back = 256, Clear, Swap, Close };
enum { Background, Card, KeyFace, CommandFace, Accent, BrushCount };

static struct {
    HBRUSH brushes[BrushCount];
    WCHAR input[WholeDigits + 1 + FractionDigits];
    int length, point;
    BOOL fromKm;
    DWORD pid, started, edited;
} app = {.input = L"0", .length = 1, .point = -1};

static const COLORREF palette[BrushCount] = {
    RGB(34, 53, 76), RGB(18, 32, 49), RGB(47, 69, 94), RGB(51, 89, 106), RGB(100, 221, 203),
};

static const struct Key {
    RECT bounds;
    int action;
    const WCHAR *label;
    int chars;
} keys[] = {
#define KEY(x, y, w, action, label) \
    {{x, y, (x)+(w), (y)+20}, action, L##label, sizeof(L##label)/sizeof(WCHAR)-1}
    KEY(12, 85, 60, L'7', "7"), KEY(76, 85, 60, L'8', "8"), KEY(140, 85, 60, L'9', "9"),
    KEY(204, 85, 104, Swap, "Swap units"),
    KEY(12, 108, 60, L'4', "4"), KEY(76, 108, 60, L'5', "5"), KEY(140, 108, 60, L'6', "6"),
    KEY(204, 108, 104, Back, "Back"),
    KEY(12, 131, 60, L'1', "1"), KEY(76, 131, 60, L'2', "2"), KEY(140, 131, 60, L'3', "3"),
    KEY(204, 131, 104, Clear, "Clear"),
    KEY(12, 154, 124, L'0', "0"), KEY(140, 154, 60, L'.', "."),
    KEY(204, 154, 104, Close, "Close"),
#undef KEY
};

static void fill(HDC dc, int left, int top, int right, int bottom, int brush)
{
    const RECT bounds = {left, top, right, bottom};
    FillRect(dc, &bounds, app.brushes[brush]);
}

static WCHAR *decimal(WCHAR *out, DWORD value)
{
    WCHAR reverse[10];
    int count = 0;
    do {
        reverse[count++] = L'0' + value % 10;
        value /= 10;
    } while (value);
    while (count) *out++ = reverse[--count];
    return out;
}

static uint32_t converted(void)
{
    uint64_t amount = 0;
    for (int i = 0; i < app.length; ++i)
        if (i != app.point) amount = amount * 10 + (app.input[i] - L'0');
    int fraction = app.point < 0 ? 0 : app.length - app.point - 1;
    for (; fraction < FractionDigits; ++fraction) amount *= 10;

    // amount and the result are in thousandths of their respective units.
    // 1 mile is exactly 1.609344 km; round to the nearest displayed thousandth.
    return app.fromKm ? (amount * 1000000 + 804672) / 1609344
                      : (amount * 1609344 + 500000) / 1000000;
}

#define DRAW_TEXT(dc, x, y, literal) TextOutW(dc, x, y, L##literal, sizeof(L##literal)/sizeof(WCHAR)-1)

static void paint(HWND window)
{
    PAINTSTRUCT ps;
    HDC dc = BeginPaint(window, &ps);
    if (!dc) return;
    RECT client;
    if (GetClientRect(window, &client)) fill(dc, 0, 0, client.right, client.bottom, Background);
    fill(dc, 12, 34, 156, 79, Card);
    fill(dc, 164, 34, 308, 79, Card);
    fill(dc, 12, 77, 156, 79, Accent);
    MoveToEx(dc, 12, 27, NULL);
    LineTo(dc, 308, 27);

    SetBkMode(dc, TRANSPARENT);
    SetTextColor(dc, RGB(237, 247, 253));
    DRAW_TEXT(dc, 12, 5, "Distance converter");
    WCHAR pid[10];
    int digits = decimal(pid, app.pid) - pid;
    DRAW_TEXT(dc, 196, 5, "PID");
    TextOutW(dc, 228, 5, pid, digits);

    SetTextColor(dc, RGB(165, 204, 222));
    DRAW_TEXT(dc, app.fromKm ? 172 : 20, 38, "Miles (mi)");
    DRAW_TEXT(dc, app.fromKm ? 20 : 172, 38, "Kilometers (km)");
    TextOutW(dc, 20, 57, app.input, app.length);

    SetTextColor(dc, RGB(139, 238, 219));
    uint32_t result = converted();
    WCHAR output[11];
    WCHAR *end = decimal(output, result / 1000);
    *end++ = L'.';
    *end++ = L'0' + (result / 100) % 10;
    *end++ = L'0' + (result / 10) % 10;
    *end++ = L'0' + result % 10;
    TextOutW(dc, 172, 57, output, end - output);

    SetTextColor(dc, RGB(237, 247, 253));
    for (unsigned i = 0; i < sizeof(keys)/sizeof(keys[0]); ++i) {
        const struct Key *key = &keys[i];
        FillRect(dc, &key->bounds, app.brushes[key->action < 256 ? KeyFace : CommandFace]);
        TextOutW(dc, key->bounds.left + 8, key->bounds.top + 2, key->label, key->chars);
    }

    SetTextColor(dc, RGB(165, 204, 222));
    DRAW_TEXT(dc, 12, 179, "Tab swaps");
    DRAW_TEXT(dc, 140, 179, "Last edit: +");
    WCHAR elapsed[9];
    end = decimal(elapsed, app.edited / 1000);
    *end++ = L's';
    TextOutW(dc, 236, 179, elapsed, end - elapsed);
    if (!EndPaint(window, &ps)) PostQuitMessage(4);
}

#undef DRAW_TEXT

static BOOL edit_amount(int action)
{
    switch (action) {
    case Swap:
        app.fromKm = !app.fromKm;
        return TRUE;
    case Clear:
        if (app.length == 1 && app.input[0] == L'0') return FALSE;
        app.input[0] = L'0';
        app.length = 1;
        app.point = -1;
        return TRUE;
    case Back:
        if (app.length == 1) return edit_amount(Clear);
        if (--app.length == app.point) app.point = -1;
        return TRUE;
    case L'.':
        if (app.point >= 0) return FALSE;
        app.point = app.length;
        break;
    default: // A digit from the keypad or keyboard.
        if (app.point < 0) {
            if (app.length == WholeDigits) return FALSE;
            if (app.length == 1 && app.input[0] == L'0') {
                if (action == L'0') return FALSE;
                app.length = 0;
            }
        } else if (app.length - app.point - 1 == FractionDigits) {
            return FALSE;
        }
        break;
    }
    app.input[app.length++] = (WCHAR)action;
    return TRUE;
}

static LRESULT activate(HWND window, int action)
{
    if (action == Close) return DefWindowProcW(window, WM_CLOSE, 0, 0);
    if (edit_amount(action)) {
        app.edited = GetTickCount() - app.started;
        InvalidateRect(window, NULL, FALSE);
    }
    return 0;
}

static LRESULT CALLBACK distance_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    switch (message) {
    case WM_PAINT:
        paint(window);
        return 0;
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    case WM_KEYDOWN:
        if (wparam >= '0' && wparam <= '9') return activate(window, (int)wparam);
        if (wparam >= VK_NUMPAD0 && wparam <= VK_NUMPAD9)
            return activate(window, L'0' + (int)(wparam - VK_NUMPAD0));
        switch (wparam) {
        case VK_OEM_PERIOD:
        case VK_DECIMAL: return activate(window, L'.');
        case VK_BACK: return activate(window, Back);
        case VK_DELETE: return activate(window, Clear);
        case VK_TAB: return activate(window, Swap);
        case VK_ESCAPE: return activate(window, Close);
        }
        break;
    case WM_LBUTTONDOWN: {
        const int x = (SHORT)LOWORD(lparam), y = (SHORT)HIWORD(lparam);
        for (unsigned i = 0; i < sizeof(keys)/sizeof(keys[0]); ++i) {
            const RECT *bounds = &keys[i].bounds;
            if (x >= bounds->left && x < bounds->right && y >= bounds->top && y < bounds->bottom)
                return activate(window, keys[i].action);
        }
        break;
    }
    }
    return DefWindowProcW(window, message, wparam, lparam);
}

extern IMAGE_DOS_HEADER __ImageBase;
static const WCHAR class_name[] = L"DistanceConverter";
static WNDCLASSEXW window_class = {
    .cbSize = sizeof(window_class),
    .lpfnWndProc = distance_proc,
    .lpszClassName = class_name,
};

void WINAPI DistanceMain(void)
{
    HMODULE instance = GetModuleHandleW(NULL);
    if (instance != (HMODULE)&__ImageBase) ExitProcess(1);
    app.pid = GetCurrentProcessId();
    app.started = GetTickCount();
    for (int i = 0; i < BrushCount; ++i) {
        app.brushes[i] = CreateSolidBrush(palette[i]);
        if (!app.brushes[i]) ExitProcess(2);
    }

    window_class.hInstance = instance;
    if (!RegisterClassExW(&window_class)) ExitProcess(3);
    HWND window = CreateWindowExW(0, class_name, L"Distance converter", WS_POPUP | WS_VISIBLE,
                                 40, 40, CW_USEDEFAULT, CW_USEDEFAULT, NULL, NULL, instance, NULL);
    if (!window || !InvalidateRect(window, NULL, FALSE)) ExitProcess(3);

    MSG message;
    BOOL pending;
    while ((pending = GetMessageW(&message, NULL, 0, 0)) > 0) {
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
    for (int i = 0; i < BrushCount; ++i) DeleteObject(app.brushes[i]);
    ExitProcess(pending < 0 ? 4 : (UINT)message.wParam);
}
