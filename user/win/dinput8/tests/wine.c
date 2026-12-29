/* Regression oracle for Wine's own dinput8; consumer.c covers our implementation.
 * It injects input, so run it only in a private prefix on a private Xvfb:
 *   x86_64-w64-mingw32-gcc -Wall -Wextra -Werror -O2 wine.c -o wine.exe -ldinput8 -ldxguid -luser32
 *   export WINEPREFIX="$(mktemp -d)" WINEDEBUG=-all WINEDLLOVERRIDES=dinput8=b
 *   xvfb-run -a sh -c 'wineboot -i && timeout -k 5 35 wine ./wine.exe --allow-test-input'
 * Exit: 0 pass, 1 first failed check, 2 refused; the external timeout bounds hangs. */
#define COBJMACROS
#define WIN32_LEAN_AND_MEAN
#define DIRECTINPUT_VERSION 0x0800
#include <windows.h>
#include <dinput.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define TAG0 ((UINT_PTR)0x123456789abcdef0ull)
#define TAG1 ((UINT_PTR)0xfedcba9876543210ull)
#define NOTAG (~(UINT_PTR)0)
#define OFS(field) ((DWORD)offsetof(DIMOUSESTATE2, field))
#define NAME (mouse ? "mouse" : "keyboard")
/* T records the scenario line, so failures inside helpers name their caller. */
#define T(...) do { line = __LINE__; __VA_ARGS__; } while (0)
#define DOWN(i, tag) { objects[mouse][i], 0x80, tag, 0 }
#define UP(i, tag) { objects[mouse][i], 0, tag, 0 }
#define READ(cap, flags, hr, ...) do { const Event want[] = { __VA_ARGS__ }; \
    T(read_data(cap, flags, hr, want, ARRAYSIZE(want))); } while (0)

typedef struct { DWORD ofs, data; UINT_PTR tag; int paired; } Event; /* paired: same input as previous */
static IDirectInputDevice8A *dev;
static HWND win_a, win_b, front;
static UINT awaited;
static int mouse, line, arrived, have_last;
static unsigned held, checks;
static DWORD last_time, last_seq;
static const DWORD objects[2][2] = { { DIK_A, DIK_B }, { OFS(rgbButtons), OFS(rgbButtons) + 1 } };

static INPUT button(int i, int down)
{
    INPUT in;
    memset(&in, 0, sizeof(in));
    in.type = mouse ? INPUT_MOUSE : INPUT_KEYBOARD;
    if (mouse) in.mi.dwFlags = (i ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN) << !down; /* UP follows DOWN */
    else {
        in.ki.wScan = (WORD)objects[0][i];
        in.ki.dwFlags = KEYEVENTF_SCANCODE | (down ? 0 : KEYEVENTF_KEYUP);
    }
    return in;
}
static void expect(const char *what, DWORD got, DWORD want)
{
    int i;
    checks++;
    if (got == want) return;
    printf("FAIL %s line %d: %s: got %08lx, want %08lx\n", NAME, line, what, got, want);
    for (i = 0; i < 2; i++) if (held & (1u << i)) {
        INPUT in = button(i, 0);
        SendInput(1, &in, sizeof(in));
    }
    exit(1);
}
static LRESULT CALLBACK proc(HWND w, UINT m, WPARAM wp, LPARAM lp)
{
    if (m == awaited) arrived = 1;
    return DefWindowProcA(w, m, wp, lp);
}
static void pump(DWORD ms)
{
    DWORD start = GetTickCount(), gone;
    MSG m;
    while ((gone = GetTickCount() - start) < ms) {
        MsgWaitForMultipleObjects(0, NULL, FALSE, ms - gone, QS_ALLINPUT);
        while (GetTickCount() - start < ms && PeekMessageA(&m, NULL, 0, 0, PM_REMOVE)) DispatchMessageA(&m);
    }
}
static void focus(HWND w)
{
    int i;
    SetForegroundWindow(front = w);
    for (i = 0; i < 100 && GetForegroundWindow() != w; i++) pump(20);
    pump(50);
    expect("own window is foreground", GetForegroundWindow() == w, 1);
}
/* Inject only into our foreground window, then wait for the message to reach it. */
static void inject(INPUT in, UINT message)
{
    int i;
    expect("own foreground before injection", front && GetForegroundWindow() == front, 1);
    awaited = message;
    arrived = 0;
    expect("SendInput", SendInput(1, &in, sizeof(in)), 1);
    for (i = 0; i < 100 && !arrived; i++) pump(10);
    pump(10);
    expect("window received input", arrived, 1);
}
static void put(int i, int down)
{
    static const UINT messages[3][2] = { { WM_LBUTTONUP, WM_LBUTTONDOWN }, { WM_RBUTTONUP, WM_RBUTTONDOWN },
                                         { WM_KEYUP, WM_KEYDOWN } };
    if (down) held |= 1u << i;
    inject(button(i, down), messages[mouse ? i : 2][down]);
    if (!down) held &= ~(1u << i);
}
static void tap(int i) { put(i, 1); put(i, 0); }
static void motion(LONG x, LONG y, int wheel)
{
    INPUT in;
    memset(&in, 0, sizeof(in));
    in.type = INPUT_MOUSE;
    in.mi.dx = x;
    in.mi.dy = y;
    in.mi.mouseData = (DWORD)wheel;
    in.mi.dwFlags = wheel ? MOUSEEVENTF_WHEEL : MOUSEEVENTF_MOVE;
    inject(in, wheel ? WM_MOUSEWHEEL : WM_MOUSEMOVE);
}

static HRESULT null_read(DWORD *n, DWORD flags)
{
    *n = INFINITE;
    return IDirectInputDevice8_GetDeviceData(dev, sizeof(DIDEVICEOBJECTDATA), NULL, n, flags);
}
/* dinput receives input on its own thread: poll a NULL peek until it catches up. */
static void pending(HRESULT want, DWORD count)
{
    HRESULT hr;
    DWORD n;
    int i;
    for (i = 0; ((hr = null_read(&n, DIGDD_PEEK)) != want || n != count) && i < 100; i++) pump(10);
    expect("NULL peek", hr, want);
    expect("NULL peek count", n, count);
}
static void flush(DWORD count)
{
    DWORD n;
    expect("NULL flush", null_read(&n, 0), DI_OK);
    expect("NULL flush count", n, count);
}
static void read_data(DWORD cap, DWORD flags, HRESULT want_hr, const Event *want, DWORD count)
{
    DWORD n = cap, i, time = last_time, seq = last_seq;
    int have = have_last;
    DIDEVICEOBJECTDATA e[8];
    HRESULT hr = IDirectInputDevice8_GetDeviceData(dev, sizeof(*e), e, &n, flags);
    expect("GetDeviceData", hr, want_hr);
    if (FAILED(hr)) return;
    expect("event count", n, count);
    for (i = 0; i < n; i++, have = 1) {
        LONG dt = (LONG)(e[i].dwTimeStamp - time), ds = (LONG)(e[i].dwSequence - seq);
        expect("event offset", e[i].dwOfs, want[i].ofs);
        expect("event data", e[i].dwData, want[i].data);
        expect("event tag matches", e[i].uAppData == want[i].tag, 1);
        expect("event time/sequence order", want[i].paired ? !dt && !ds : !have || (dt >= 0 && ds > 0), 1);
        time = e[i].dwTimeStamp;
        seq = e[i].dwSequence;
    }
    if (!(flags & DIGDD_PEEK)) { last_time = time; last_seq = seq; have_last = have; }
}
static void read_none(DWORD cap, HRESULT want) { read_data(cap, 0, want, NULL, 0); }

static void state(HRESULT want_hr, unsigned down, LONG x, LONG y, LONG z)
{
    union { BYTE b[256]; DIMOUSESTATE2 m; } got, want;
    DWORD size = mouse ? sizeof(got.m) : sizeof(got.b);
    int i;
    memset(&got, 0x5a, sizeof(got));
    memset(&want, 0, sizeof(want));
    if (mouse) { want.m.lX = x; want.m.lY = y; want.m.lZ = z; }
    for (i = 0; i < 2; i++) if (down & (1u << i)) want.b[objects[mouse][i]] = 0x80;
    expect("GetDeviceState", IDirectInputDevice8_GetDeviceState(dev, size, &got), want_hr);
    if (SUCCEEDED(want_hr)) expect("state matches", !memcmp(&got, &want, size), 1);
}
/* Wait out focus-loss detection; the first and all later failures are NOTACQUIRED. */
static void not_acquired(void)
{
    HRESULT hr;
    int i;
    for (i = 0; SUCCEEDED(hr = IDirectInputDevice8_Poll(dev)) && i < 100; i++) pump(10);
    expect("first Poll failure", hr, DIERR_NOTACQUIRED);
    for (i = 0; i < 2; i++) {
        state(DIERR_NOTACQUIRED, 0, 0, 0, 0);
        read_none(8, DIERR_NOTACQUIRED);
        expect("Poll", IDirectInputDevice8_Poll(dev), DIERR_NOTACQUIRED);
    }
}
static void set(const GUID *prop, DWORD value, HRESULT want)
{
    DIPROPDWORD p = { { sizeof(p), sizeof(p.diph), 0, DIPH_DEVICE }, value };
    expect("SetProperty", IDirectInputDevice8_SetProperty(dev, prop, &p.diph), want);
}
static void tag_is(int i, UINT_PTR tag)
{
    DIPROPPOINTER p = { { sizeof(p), sizeof(p.diph), objects[mouse][i], DIPH_BYOFFSET }, 0 };
    expect("get APPDATA", IDirectInputDevice8_GetProperty(dev, DIPROP_APPDATA, &p.diph), DI_OK);
    expect("APPDATA matches", p.uData == tag, 1);
}
static void set_tag(int i, UINT_PTR tag)
{
    DIPROPPOINTER p = { { sizeof(p), sizeof(p.diph), objects[mouse][i], DIPH_BYOFFSET }, tag };
    expect("set APPDATA", IDirectInputDevice8_SetProperty(dev, DIPROP_APPDATA, &p.diph), DI_OK);
    tag_is(i, tag);
}
static void coop(DWORD flags)
{
    expect("SetCooperativeLevel", IDirectInputDevice8_SetCooperativeLevel(dev, win_a, flags), DI_OK);
}
static void acquire(HRESULT want) { expect("Acquire", IDirectInputDevice8_Acquire(dev), want); }
static void unacquire(void) { expect("Unacquire", IDirectInputDevice8_Unacquire(dev), DI_OK); }

static void run(IDirectInput8A *di, int is_mouse)
{
    mouse = is_mouse;
    checks = have_last = 0;
    T(focus(win_a));
    T(expect("CreateDevice", IDirectInput8_CreateDevice(di, mouse ? &GUID_SysMouse : &GUID_SysKeyboard,
                                                        &dev, NULL), DI_OK));
    T(expect("SetDataFormat", IDirectInputDevice8_SetDataFormat(dev, mouse ? &c_dfDIMouse2 : &c_dfDIKeyboard),
             DI_OK));
    T(coop(DISCL_BACKGROUND | DISCL_NONEXCLUSIVE));
    T(coop(DISCL_FOREGROUND | DISCL_NONEXCLUSIVE));

    /* The AXISMODE getter is not pinned: Microsoft documents it, Wine lacks it. */
    T(read_none(8, DIERR_NOTBUFFERED); acquire(DI_OK); read_none(8, DIERR_NOTBUFFERED));
    T(set(DIPROP_AXISMODE, DIPROPAXISMODE_REL, DIERR_ACQUIRED); unacquire());
    T(set(DIPROP_AXISMODE, DIPROPAXISMODE_REL, DI_OK));
    T(set(DIPROP_AXISMODE, 2, DIERR_INVALIDPARAM));
    T(set(DIPROP_BUFFERSIZE, 4, DI_OK));

    /* Size 4 holds three events; each keeps the tag current when it was queued. */
    T(tag_is(0, NOTAG); set_tag(0, TAG0); acquire(DI_OK));
    T(put(0, 1); pending(DI_OK, 1); set_tag(0, TAG1));
    T(put(0, 0); put(1, 1); pending(DI_OK, 3); state(DI_OK, 2, 0, 0, 0));
    READ(2, DIGDD_PEEK, DI_OK, DOWN(0, TAG0), UP(0, TAG1));
    READ(1, 0, DI_OK, DOWN(0, TAG0));
    READ(8, 0, DI_OK, UP(0, TAG1), DOWN(1, NOTAG));
    T(read_none(8, DI_OK));
    T(put(1, 0); pending(DI_OK, 1); state(DI_OK, 0, 0, 0, 0); flush(1); read_none(8, DI_OK));

    /* The fourth event overflows, the oldest three survive; any non-peek read clears it. */
    T(tap(0); tap(1); pending(DI_BUFFEROVERFLOW, 3));
    READ(2, DIGDD_PEEK, DI_BUFFEROVERFLOW, DOWN(0, TAG1), UP(0, TAG1));
    READ(1, 0, DI_BUFFEROVERFLOW, DOWN(0, TAG1));
    READ(8, 0, DI_OK, UP(0, TAG1), DOWN(1, NOTAG));
    T(tap(0); tap(1); pending(DI_BUFFEROVERFLOW, 3));
    T(read_none(0, DI_BUFFEROVERFLOW); read_none(0, DI_OK); flush(3); read_none(8, DI_OK));

    if (mouse) {
        T(motion(3, -2, 0); motion(0, 0, WHEEL_DELTA); pending(DI_OK, 3));
        READ(8, 0, DI_OK, { OFS(lX), 3, NOTAG, 0 }, { OFS(lY), (DWORD)-2, NOTAG, 1 },
             { OFS(lZ), WHEEL_DELTA, NOTAG, 0 });
        T(state(DI_OK, 0, 3, -2, WHEEL_DELTA); state(DI_OK, 0, 0, 0, 0));
    }

    /* Size 1 holds nothing. */
    T(unacquire(); set(DIPROP_BUFFERSIZE, 1, DI_OK); acquire(DI_OK));
    T(put(0, 1); pending(DI_BUFFEROVERFLOW, 0); read_none(8, DI_BUFFEROVERFLOW); read_none(8, DI_OK));
    T(put(0, 0); pending(DI_BUFFEROVERFLOW, 0); unacquire(); set(DIPROP_BUFFERSIZE, 4, DI_OK));

    /* Unacquire keeps unread events, misses the release, and resets state. */
    T(acquire(DI_OK); put(0, 1); pending(DI_OK, 1); unacquire(); not_acquired());
    T(put(0, 0); acquire(DI_OK); state(DI_OK, 0, 0, 0, 0));
    READ(8, 0, DI_OK, DOWN(0, TAG1));

    /* So does focus loss. No button-down while B is foreground: it would click A. */
    T(put(0, 1); pending(DI_OK, 1); focus(win_b); not_acquired());
    T(acquire(DIERR_OTHERAPPHASPRIO); not_acquired(); put(0, 0));
    if (mouse) T(motion(0, 0, WHEEL_DELTA));
    else T(tap(1));
    T(focus(win_a); not_acquired(); acquire(DI_OK); state(DI_OK, 0, 0, 0, 0));
    READ(8, 0, DI_OK, DOWN(0, TAG1));
    T(tap(0); pending(DI_OK, 2));
    READ(8, 0, DI_OK, DOWN(0, TAG1), UP(0, TAG1));
    T(unacquire());
    IDirectInputDevice8_Release(dev);
    printf("PASS %s: %u checks\n", NAME, checks);
}

int main(int argc, char **argv)
{
    HMODULE ntdll = GetModuleHandleA("ntdll.dll");
    IDirectInput8A *di = NULL;
    WNDCLASSA wc;
    if (argc != 2 || strcmp(argv[1], "--allow-test-input") || !ntdll || !GetProcAddress(ntdll, "wine_get_version")) {
        fprintf(stderr, "refused: injects input; needs private Wine/Xvfb and --allow-test-input\n");
        return 2;
    }
    memset(&wc, 0, sizeof(wc));
    wc.lpfnWndProc = proc;
    wc.hInstance = GetModuleHandleA(NULL);
    wc.lpszClassName = "dinput8-oracle";
    T(expect("RegisterClass", RegisterClassA(&wc) != 0, 1));
    win_a = CreateWindowExA(0, wc.lpszClassName, "A", WS_POPUP | WS_VISIBLE, 0, 0, 200, 200,
                            NULL, NULL, wc.hInstance, NULL);
    win_b = CreateWindowExA(0, wc.lpszClassName, "B", WS_POPUP | WS_VISIBLE, 220, 0, 200, 200,
                            NULL, NULL, wc.hInstance, NULL);
    T(expect("CreateWindow", win_a && win_b, 1));
    T(focus(win_a); expect("SetCursorPos", SetCursorPos(100, 100) != 0, 1); pump(100));
    T(expect("DirectInput8Create", DirectInput8Create(wc.hInstance, DIRECTINPUT_VERSION, &IID_IDirectInput8A,
                                                      (void **)&di, NULL), DI_OK));
    run(di, 0);
    run(di, 1);
    IDirectInput8_Release(di);
    DestroyWindow(win_b);
    DestroyWindow(win_a);
    return 0;
}
