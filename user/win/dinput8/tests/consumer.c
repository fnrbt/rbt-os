// An SDK consumer of the objects in dinput8.dll, on the synthetic endpoint.
// Each test returns the line of its first failed check, or 0.
#define INITGUID
#define DIRECTINPUT_VERSION 0x0800
#include "endpoint.h"
#include <dinput.h>

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID);

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define CALL(object, method, ...) (object)->lpVtbl->method((object), ##__VA_ARGS__)
#define FOREGROUND (DISCL_FOREGROUND | DISCL_NONEXCLUSIVE)
#define DOWN 0x80

static const HINSTANCE instance = (HINSTANCE)0x10000;
static IDirectInput8W *input;
static DIOBJECTDATAFORMAT objects[256];
static BYTE keys[256];

// c_dfDIMouse, c_dfDIMouse2 or c_dfDIKeyboard, by size
static DIDATAFORMAT format(DWORD size)
{
    const DWORD axes = size == 256 ? 0 : 3;
    const GUID *const guids[] = {&GUID_XAxis, &GUID_YAxis, &GUID_ZAxis};
    for (DWORD i = 0; i < size - axes * 3; ++i) {
        if (i < axes) objects[i] = (DIOBJECTDATAFORMAT){guids[i], i * 4, DIDFT_AXIS | DIDFT_ANYINSTANCE, 0};
        else if (axes) objects[i] = (DIOBJECTDATAFORMAT){NULL, i + 9, DIDFT_BUTTON | DIDFT_ANYINSTANCE, 0};
        else objects[i] = (DIOBJECTDATAFORMAT){&GUID_Key, i, DIDFT_OPTIONAL | DIDFT_BUTTON | i << 8, 0};
    }
    return (DIDATAFORMAT){sizeof(DIDATAFORMAT), sizeof *objects, DIDF_RELAXIS, size, size - axes * 3, objects};
}

static HRESULT setDword(IDirectInputDevice8W *device, REFGUID name, DWORD value)
{
    const DIPROPDWORD property = {{sizeof property, sizeof property.diph, 0, DIPH_DEVICE}, value};
    return CALL(device, SetProperty, name, &property.diph);
}

// As in Microsoft's DirectInput, a buffer of N holds N - 1 events.
static HRESULT setBuffer(IDirectInputDevice8W *device, DWORD events)
{
    return setDword(device, DIPROP_BUFFERSIZE, events);
}

static HRESULT setAppData(IDirectInputDevice8W *device, DWORD offset, UINT_PTR value)
{
    const DIPROPPOINTER property = {{sizeof property, sizeof property.diph, offset, DIPH_BYOFFSET}, value};
    return CALL(device, SetProperty, DIPROP_APPDATA, &property.diph);
}

static HRESULT getAppData(IDirectInputDevice8W *device, DWORD offset, UINT_PTR *value)
{
    DIPROPPOINTER property = {{sizeof property, sizeof property.diph, offset, DIPH_BYOFFSET}, 0};
    const HRESULT hr = CALL(device, GetProperty, DIPROP_APPDATA, &property.diph);
    *value = property.uData;
    return hr;
}

// A device on window 0, ready to acquire, or NULL
static IDirectInputDevice8W *open(DWORD size, DWORD events)
{
    IDirectInputDevice8W *device = NULL;
    const DIDATAFORMAT data = format(size);
    if (CALL(input, CreateDevice, size == 256 ? &GUID_SysKeyboard : &GUID_SysMouse, &device, NULL) != DI_OK ||
        CALL(device, SetDataFormat, &data) != DI_OK || setBuffer(device, events) != DI_OK ||
        CALL(device, SetCooperativeLevel, windowAt(0), FOREGROUND) != DI_OK) return NULL;
    return device;
}

static void removed(HWND window, UINT message, WPARAM wParam, LPARAM lParam, DWORD time)
{
    retrieve(window, message, wParam, lParam, time, PM_REMOVE);
}

static void mouse(UINT message, WPARAM wParam, int x, int y, DWORD time)
{
    removed(windowAt(0), message, wParam, MAKELPARAM(x, y), time);
}

static void key(UINT message, WPARAM virtualKey, unsigned scan, BOOL extended, DWORD time)
{
    removed(windowAt(0), message, virtualKey, (LPARAM)(1 | scan << 16 | (extended ? 1u << 24 : 0)), time);
}

static HRESULT keyState(IDirectInputDevice8W *device) { return CALL(device, GetDeviceState, sizeof keys, keys); }

// Consume the queue. Did it have no events, and no overflow?
static BOOL empty(IDirectInputDevice8W *device)
{
    DWORD count = INFINITE;
    return CALL(device, GetDeviceData, sizeof(DIDEVICEOBJECTDATA), NULL, &count, 0) == DI_OK && !count;
}

// Consume the queue. Did it have exactly this event?
static BOOL only(IDirectInputDevice8W *device, DWORD offset, DWORD data, DWORD time)
{
    DIDEVICEOBJECTDATA events[2];
    DWORD count = 2;
    return CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 1 &&
           events[0].dwOfs == offset && events[0].dwData == data && events[0].dwTimeStamp == time;
}

// --- creation and enumeration -----------------------------------------------------

static unsigned seen;

static BOOL CALLBACK countWide(const DIDEVICEINSTANCEW *device, void *stop)
{
    if (device->dwSize == sizeof *device && device->tszProductName[0] == (seen ? L'K' : L'M')) ++seen;
    return stop ? DIENUM_STOP : DIENUM_CONTINUE;
}

static BOOL CALLBACK countAnsi(const DIDEVICEINSTANCEA *device, void *)
{
    if (device->dwSize == sizeof *device && device->tszInstanceName[0] == 'K' && device->tszInstanceName[1] == 'e' &&
        device->guidInstance.Data1 == GUID_SysKeyboard.Data1) ++seen;
    return DIENUM_CONTINUE;
}

static int testObjects(void)
{
    void *none = &seen;
    CHECK(DirectInput8Create(instance, 0x0700, &IID_IDirectInput8W, &none, NULL) == DIERR_BETADIRECTINPUTVERSION && !none);
    CHECK(DirectInput8Create(instance, 0x0900, &IID_IDirectInput8W, &none, NULL) == DIERR_OLDDIRECTINPUTVERSION);
    CHECK(DirectInput8Create(NULL, 0x0800, &IID_IDirectInput8W, &none, NULL) == DIERR_INVALIDPARAM);
    CHECK(DirectInput8Create(instance, 0x0800, &IID_IDirectInput7W, &none, NULL) == DIERR_NOINTERFACE && !none);
    CHECK(endpoint.blocks == 1); // Only the factory in `input`

    seen = 0;
    CHECK(CALL(input, EnumDevices, DI8DEVCLASS_ALL, countWide, NULL, DIEDFL_ATTACHEDONLY) == DI_OK && seen == 2);
    seen = 0;
    CHECK(CALL(input, EnumDevices, DI8DEVCLASS_ALL, countWide, &seen, DIEDFL_ALLDEVICES) == DI_OK && seen == 1);
    CHECK(CALL(input, EnumDevices, DI8DEVCLASS_GAMECTRL, countWide, NULL, DIEDFL_ALLDEVICES) == DI_OK && seen == 1);

    IDirectInput8A *ansi = NULL;
    CHECK(CALL(input, QueryInterface, &IID_IDirectInput8A, (void **)&ansi) == S_OK);
    seen = 0;
    CHECK(CALL(ansi, EnumDevices, DI8DEVCLASS_KEYBOARD, countAnsi, NULL, DIEDFL_ATTACHEDONLY) == DI_OK && seen == 1);
    IDirectInputDevice8A *device = NULL;
    CHECK(CALL(ansi, CreateDevice, &GUID_Joystick, &device, NULL) == DIERR_DEVICENOTREG && !device);
    CHECK(CALL(ansi, CreateDevice, &GUID_SysMouse, &device, NULL) == DI_OK);
    CHECK(CALL(ansi, Release) == 1);

    static DIDEVICEINSTANCEA information;
    information.dwSize = sizeof information;
    CHECK(CALL(device, GetDeviceInfo, &information) == DI_OK && information.tszInstanceName[4] == 'e');
    DIDEVCAPS caps = {.dwSize = sizeof caps};
    CHECK(CALL(device, GetCapabilities, &caps) == DI_OK && caps.dwAxes == 3 && caps.dwButtons == 5);
    CHECK(GET_DIDEVICE_TYPE(caps.dwDevType) == DI8DEVTYPE_MOUSE);

    // Both faces are one object with one identity.
    IDirectInputDevice8W *wide = NULL;
    IUnknown *first = NULL, *second = NULL;
    CHECK(CALL(device, QueryInterface, &IID_IDirectInputDevice8W, (void **)&wide) == S_OK);
    CHECK(CALL(device, QueryInterface, &IID_IUnknown, (void **)&first) == S_OK);
    CHECK(CALL(wide, QueryInterface, &IID_IUnknown, (void **)&second) == S_OK && first == second);
    CHECK(CALL(wide, Release) == 3 && CALL(first, Release) == 2 && CALL(second, Release) == 1);
    CHECK(CALL(device, Release) == 0 && endpoint.blocks == 1);
    return 0;
}

static int testConfiguration(void)
{
    IDirectInputDevice8W *device = NULL;
    CHECK(CALL(input, CreateDevice, &GUID_SysMouse, &device, NULL) == DI_OK);
    CHECK(CALL(device, Acquire) == DIERR_INVALIDPARAM); // Neither format nor window
    DIDATAFORMAT data = format(256);
    CHECK(CALL(device, SetDataFormat, &data) == DIERR_INVALIDPARAM);
    data = format(sizeof(DIMOUSESTATE));
    data.dwFlags = DIDF_ABSAXIS;
    CHECK(CALL(device, SetDataFormat, &data) == DIERR_INVALIDPARAM);
    data = format(sizeof(DIMOUSESTATE));
    objects[1].dwOfs = 0;
    CHECK(CALL(device, SetDataFormat, &data) == DIERR_INVALIDPARAM);
    data = format(sizeof(DIMOUSESTATE));
    objects[2].pguid = &GUID_RzAxis;
    CHECK(CALL(device, SetDataFormat, &data) == DIERR_INVALIDPARAM);
    data = format(sizeof(DIMOUSESTATE));
    CHECK(CALL(device, SetDataFormat, &data) == DI_OK);

    CHECK(CALL(device, SetCooperativeLevel, windowAt(0), DISCL_FOREGROUND) == DIERR_INVALIDPARAM);
    CHECK(CALL(device, SetCooperativeLevel, windowAt(0), DISCL_BACKGROUND | DISCL_NONEXCLUSIVE) == DIERR_UNSUPPORTED);
    CHECK(CALL(device, SetCooperativeLevel, windowAt(0), DISCL_FOREGROUND | DISCL_EXCLUSIVE) == DIERR_UNSUPPORTED);
    CHECK(CALL(device, SetCooperativeLevel, NULL, FOREGROUND) == E_HANDLE);
    CHECK(CALL(device, SetCooperativeLevel, windowAt(2), FOREGROUND) == E_HANDLE); // Another thread's
    CHECK(CALL(device, SetCooperativeLevel, windowAt(Child), FOREGROUND) == E_HANDLE);
    CHECK(CALL(device, SetCooperativeLevel, windowAt(0), FOREGROUND) == DI_OK);

    DIPROPDWORD size = {{sizeof size, sizeof size.diph, 0, DIPH_DEVICE}, 1};
    CHECK(CALL(device, GetProperty, DIPROP_BUFFERSIZE, &size.diph) == DI_OK && size.dwData == 0);
    // Any size is accepted, and reported as requested.
    CHECK(setBuffer(device, 0xffffffff) == DI_OK);
    CHECK(CALL(device, GetProperty, DIPROP_BUFFERSIZE, &size.diph) == DI_OK && size.dwData == 0xffffffff);
    CHECK(setBuffer(device, 0) == DI_OK);
    CHECK(CALL(device, GetProperty, DIPROP_BUFFERSIZE, &size.diph) == DI_OK && size.dwData == 0);
    CHECK(setBuffer(device, 32) == DI_OK && setBuffer(device, 16) == DI_OK);
    CHECK(CALL(device, GetProperty, DIPROP_BUFFERSIZE, &size.diph) == DI_OK && size.dwData == 16);
    CHECK(setDword(device, DIPROP_AXISMODE, DIPROPAXISMODE_REL) == DI_OK);
    CHECK(setDword(device, DIPROP_AXISMODE, DIPROPAXISMODE_ABS) == DIERR_UNSUPPORTED);
    CHECK(setDword(device, DIPROP_AXISMODE, 2) == DIERR_INVALIDPARAM);
    CHECK(CALL(device, GetProperty, DIPROP_AXISMODE, &size.diph) == DI_OK && size.dwData == DIPROPAXISMODE_REL);
    CHECK(CALL(device, GetProperty, DIPROP_RANGE, &size.diph) == DIERR_UNSUPPORTED);
    CHECK(CALL(device, RunControlPanel, NULL, 0) == DIERR_UNSUPPORTED);

    DIMOUSESTATE state;
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DIERR_NOTACQUIRED);
    CHECK(CALL(device, Poll) == DIERR_NOTACQUIRED && CALL(device, Unacquire) == DI_NOEFFECT);
    CHECK(CALL(device, Acquire) == DI_OK && CALL(device, Acquire) == DI_NOEFFECT);
    CHECK(CALL(device, Poll) == DI_NOEFFECT);
    CHECK(CALL(device, GetDeviceState, sizeof(DIMOUSESTATE2), &state) == DIERR_INVALIDPARAM);
    CHECK(CALL(device, SetDataFormat, &data) == DIERR_ACQUIRED && setBuffer(device, 8) == DIERR_ACQUIRED);
    CHECK(setDword(device, DIPROP_AXISMODE, DIPROPAXISMODE_REL) == DIERR_ACQUIRED);
    CHECK(CALL(device, SetCooperativeLevel, windowAt(1), FOREGROUND) == DIERR_ACQUIRED);
    CHECK(CALL(device, Release) == 0); // Releasing also gives back hooks and capture.
    CHECK(!endpoint.hooks && !endpoint.capture && endpoint.blocks == 1);
    return 0;
}

// --- input ------------------------------------------------------------------------

static int testMouse(void)
{
    IDirectInputDevice8W *device = open(sizeof(DIMOUSESTATE2), 0);
    moveMouse(77, 88); // Before the acquisition
    CHECK(device && CALL(device, Acquire) == DI_OK && endpoint.capture == windowAt(0));
    CHECK(endpoint.mouse && endpoint.granted == windowAt(0));
    DIMOUSESTATE2 state;
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK && !state.lX && !state.lY);
    const unsigned polls = endpoint.polls;
    mouse(WM_MOUSEMOVE, 0, 500, 400, 1); // Positions are not motion.
    mouse(WM_MOUSEMOVE, 0, 510, 395, 2);
    moveMouse(10, -5);
    moveMouse(-513, -402);
    mouse(WM_MOUSEWHEEL, MAKEWPARAM(0, (WORD)-120), 0, 0, 4);
    mouse(WM_MOUSEWHEEL, MAKEWPARAM(0, (WORD)-120), 0, 0, 5);
    mouse(WM_RBUTTONDBLCLK, 0, 0, 0, 6);
    mouse(WM_XBUTTONDOWN, MAKEWPARAM(0, XBUTTON2), 0, 0, 7);
    CHECK(endpoint.polls == polls); // Only reads fetch motion.
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK);
    CHECK(state.lX == -503 && state.lY == -407 && state.lZ == -240);
    CHECK(!state.rgbButtons[0] && state.rgbButtons[1] == DOWN && !state.rgbButtons[3] && state.rgbButtons[4] == DOWN);
    mouse(WM_RBUTTONUP, 0, 0, 0, 8);
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK);
    CHECK(!state.lX && !state.lY && !state.lZ && !state.rgbButtons[1] && state.rgbButtons[4] == DOWN);

    // Moving the window under a still cursor changes client positions, but is no motion.
    endpoint.origins[0].x += 30;
    mouse(WM_MOUSEMOVE, 0, -33, -7, 9);
    moveMouse(1, 0);
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == 1 && !state.lY);

    // Poll fetches too, and the next read adds what came after it.
    moveMouse(3, 4);
    CHECK(CALL(device, Poll) == DI_NOEFFECT && !endpoint.motion.x && !endpoint.motion.y);
    moveMouse(2, -9);
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == 5 && state.lY == -5);

    // A new acquisition starts from nothing.
    moveMouse(20, 30);
    CHECK(CALL(device, Poll) == DI_NOEFFECT);
    moveMouse(40, 50);
    CHECK(CALL(device, Unacquire) == DI_OK && !endpoint.mouse);
    moveMouse(60, 70);
    CHECK(CALL(device, Acquire) == DI_OK && CALL(device, GetDeviceState, sizeof state, &state) == DI_OK);
    CHECK(!state.lX && !state.lY && !state.rgbButtons[4]);
    CHECK(CALL(device, Release) == 0 && !endpoint.mouse);
    return 0;
}

// Raw motion goes on where the cursor cannot, in both directions.
static int testEdges(void)
{
    enum { Moves = 3000 };
    IDirectInputDevice8W *device = open(sizeof(DIMOUSESTATE), 0);
    CHECK(device && CALL(device, Acquire) == DI_OK);
    DIMOUSESTATE state;
    LONG x = 0, y = 0;
    endpoint.cursor = (POINT){DesktopWidth - 1, 0};
    for (int i = 0; i < Moves; ++i) {
        moveMouse(7, -3);
        if (i % 10 != 9) continue;
        CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == 70 && state.lY == -30);
        x += state.lX;
        y += state.lY;
    }
    CHECK(x == 7 * Moves && y == -3 * Moves);
    CHECK(endpoint.cursor.x == DesktopWidth - 1 && endpoint.cursor.y == 0);

    endpoint.cursor = (POINT){0, DesktopHeight - 1};
    for (int i = 0; i < Moves; ++i) {
        moveMouse(-7, 3);
        CHECK(CALL(device, Poll) == DI_NOEFFECT);
    }
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK);
    CHECK(state.lX == -7 * Moves && state.lY == 3 * Moves);
    CHECK(endpoint.cursor.x == 0 && endpoint.cursor.y == DesktopHeight - 1);
    CHECK(!endpoint.chained); // There was not one message.
    CHECK(CALL(device, Release) == 0);
    return 0;
}

static int testKeyboard(void)
{
    static const struct { WPARAM key; BYTE scan, extended, code; } map[] = {
        {'A', 0x1e, 0, DIK_A}, {VK_RETURN, 0x1c, 0, DIK_RETURN}, {VK_RETURN, 0x1c, 1, DIK_NUMPADENTER},
        {VK_CONTROL, 0x1d, 0, DIK_LCONTROL}, {VK_CONTROL, 0x1d, 1, DIK_RCONTROL}, {VK_UP, 0x48, 1, DIK_UP},
        {VK_NUMPAD8, 0x48, 0, DIK_NUMPAD8}, {VK_SHIFT, 0x36, 0, DIK_RSHIFT}, {VK_NUMLOCK, 0x45, 1, DIK_NUMLOCK},
        {VK_PAUSE, 0x45, 0, DIK_PAUSE}, {VK_PAUSE, 0x1d, 0, DIK_PAUSE}, {VK_SNAPSHOT, 0x37, 1, DIK_SYSRQ},
        {VK_SNAPSHOT, 0x54, 0, DIK_SYSRQ}, {VK_LWIN, 0x5b, 1, DIK_LWIN},
    };
    IDirectInputDevice8W *device = open(256, 0);
    CHECK(device && CALL(device, Acquire) == DI_OK && !endpoint.capture); // A keyboard needs no capture.
    for (unsigned i = 0; i < sizeof map / sizeof *map; ++i) {
        key(WM_KEYDOWN, map[i].key, map[i].scan, map[i].extended, i);
        CHECK(keyState(device) == DI_OK);
        for (unsigned code = 0; code < 256; ++code) CHECK(keys[code] == (code == map[i].code ? DOWN : 0));
        key(WM_KEYUP, map[i].key, map[i].scan, map[i].extended, i);
        CHECK(keyState(device) == DI_OK && !keys[map[i].code]);
    }
    key(WM_SYSKEYDOWN, VK_MENU, 0x38, TRUE, 1);
    key(WM_KEYDOWN, VK_PACKET, 0, FALSE, 1); // No scan code
    CHECK(keyState(device) == DI_OK && keys[DIK_RMENU] == DOWN && !keys[0]);
    key(WM_SYSKEYUP, VK_MENU, 0x38, TRUE, 2);
    CHECK(keyState(device) == DI_OK && !keys[DIK_RMENU]);
    CHECK(CALL(device, Release) == 0);
    return 0;
}

static int testBuffer(void)
{
    IDirectInputDevice8W *device = open(sizeof(DIMOUSESTATE), 4);
    IDirectInputDevice8W *keyboard = open(256, 0);
    CHECK(device && keyboard && CALL(device, SetEventNotification, (HANDLE)1) == DI_OK);
    CHECK(CALL(device, SetEventNotification, (HANDLE)2) == DIERR_HANDLEEXISTS);
    DIDEVICEOBJECTDATA events[8];
    DWORD count = 8;
    // An unbuffered device says so even before it is acquired.
    CHECK(CALL(keyboard, GetDeviceData, sizeof *events, events, &count, 0) == (HRESULT)DIERR_NOTBUFFERED);
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DIERR_NOTACQUIRED);
    CHECK(CALL(device, Acquire) == DI_OK && CALL(keyboard, Acquire) == DI_OK && endpoint.hooks == 2);
    CHECK(CALL(keyboard, GetDeviceData, sizeof *events, events, &count, 0) == (HRESULT)DIERR_NOTBUFFERED);
    CHECK(CALL(device, GetDeviceData, sizeof(DIDEVICEOBJECTDATA_DX3), events, &count, 0) == DIERR_INVALIDPARAM);
    mouse(WM_MOUSEMOVE, 0, 10, 10, 1000);
    moveMouse(3, -2);
    CHECK(!endpoint.signals); // Nothing announces motion before a fetch.
    endpoint.ticks = 1010;
    CHECK(CALL(device, Poll) == DI_NOEFFECT && endpoint.signals == 1);
    key(WM_KEYDOWN, 'A', 0x1e, FALSE, 1015);
    mouse(WM_LBUTTONDOWN, 0, 13, 8, 1020);
    mouse(WM_XBUTTONDOWN, MAKEWPARAM(0, XBUTTON2), 13, 8, 1025); // Not in this format
    CHECK(endpoint.signals == 2);

    // Exactly three events fit. Peeking, with or without room for them, leaves them there.
    count = INFINITE;
    CHECK(CALL(device, GetDeviceData, sizeof *events, NULL, &count, DIGDD_PEEK) == DI_OK && count == 3);
    count = 4;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events + 4, &count, DIGDD_PEEK) == DI_OK && count == 3);
    CHECK(events[4].dwOfs == DIMOFS_X && events[5].dwOfs == DIMOFS_Y && events[6].dwOfs == DIMOFS_BUTTON0);
    count = 2;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 2);
    CHECK(events[0].dwSequence == events[4].dwSequence);
    CHECK(events[0].dwOfs == DIMOFS_X && events[0].dwData == 3 && events[0].dwTimeStamp == 1010);
    CHECK(events[1].dwOfs == DIMOFS_Y && (LONG)events[1].dwData == -2 && events[1].dwSequence == events[0].dwSequence);
    count = 8;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events + 2, &count, 0) == DI_OK && count == 1);
    CHECK(events[2].dwOfs == DIMOFS_BUTTON0 && events[2].dwData == DOWN && events[2].dwTimeStamp == 1020);
    CHECK(events[2].dwSequence == events[1].dwSequence + 2); // The key came between them.

    // Five events overflow the buffer, across the end of the ring. The oldest three survive.
    for (DWORD i = 0; i < 5; ++i) mouse(i & 1 ? WM_LBUTTONDOWN : WM_LBUTTONUP, 0, 13, 8, 2000 + i);
    count = INFINITE;
    CHECK(CALL(device, GetDeviceData, sizeof *events, NULL, &count, DIGDD_PEEK) == DI_BUFFEROVERFLOW && count == 3);
    count = 8;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, DIGDD_PEEK) == DI_BUFFEROVERFLOW && count == 3);
    for (DWORD i = 0; i < 3; ++i) CHECK(events[i].dwTimeStamp == 2000 + i && events[i].dwData == (i & 1 ? DOWN : 0));
    // Consuming only one event acknowledges the overflow, and makes room for one more.
    count = 1;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_BUFFEROVERFLOW && count == 1);
    CHECK(events[0].dwTimeStamp == 2000);
    mouse(WM_LBUTTONDOWN, 0, 13, 8, 2005);
    count = 8;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, DIGDD_PEEK) == DI_OK && count == 3);
    // The release is dropped. Consuming no events acknowledges that too.
    mouse(WM_LBUTTONUP, 0, 13, 8, 2006);
    count = 0;
    CHECK(CALL(device, GetDeviceData, sizeof *events, NULL, &count, 0) == DI_BUFFEROVERFLOW && count == 0);
    count = 8;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 3);
    CHECK(events[0].dwTimeStamp == 2001 && events[1].dwTimeStamp == 2002 && events[2].dwTimeStamp == 2005);
    CHECK(events[0].dwData == DOWN && !events[1].dwData && events[2].dwData == DOWN);
    // The two dropped events left a gap.
    CHECK(events[1].dwSequence == events[0].dwSequence + 1 && events[2].dwSequence == events[1].dwSequence + 3);
    count = 8;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 0);
    DIMOUSESTATE state; // Buffered reads leave the state alone, and it missed nothing.
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == 3 && !state.rgbButtons[0]);

    mouse(WM_LBUTTONDOWN, 0, 13, 8, 3000);
    count = INFINITE;
    CHECK(CALL(device, GetDeviceData, sizeof *events, NULL, &count, 0) == DI_OK && count == 1); // Flush
    count = 8;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 0);

    // GetDeviceData fetches motion itself. Here only one of the two axes still fits.
    for (DWORD i = 0; i < 2; ++i) mouse(i & 1 ? WM_LBUTTONDOWN : WM_LBUTTONUP, 0, 13, 8, 4000 + i);
    moveMouse(-6, 7);
    endpoint.ticks = 4010;
    count = 8;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_BUFFEROVERFLOW && count == 3);
    CHECK(events[1].dwTimeStamp == 4001 && events[2].dwSequence == events[1].dwSequence + 1);
    CHECK(events[2].dwOfs == DIMOFS_X && (LONG)events[2].dwData == -6 && events[2].dwTimeStamp == 4010);
    count = 8;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 0);
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == -6 && state.lY == 7);
    CHECK(CALL(device, Release) == 0 && endpoint.hooks == 2); // The keyboard still needs them.
    CHECK(CALL(keyboard, Release) == 0 && !endpoint.hooks);

    // A buffer of one is a buffer, but has no room for any event.
    keyboard = open(256, 1);
    CHECK(keyboard && CALL(keyboard, Acquire) == DI_OK);
    count = 8;
    CHECK(CALL(keyboard, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 0);
    for (DWORD i = 0; i < 2; ++i) {
        key(i ? WM_KEYUP : WM_KEYDOWN, 'A', 0x1e, FALSE, 5000 + i);
        count = INFINITE;
        CHECK(CALL(keyboard, GetDeviceData, sizeof *events, NULL, &count, DIGDD_PEEK) == DI_BUFFEROVERFLOW && !count);
        CHECK(keyState(keyboard) == DI_OK && keys[DIK_A] == (i ? 0 : DOWN)); // Does not acknowledge it
        count = 8;
        CHECK(CALL(keyboard, GetDeviceData, sizeof *events, events, &count, 0) == DI_BUFFEROVERFLOW && !count);
        count = 8;
        CHECK(CALL(keyboard, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && !count);
    }
    CHECK(CALL(keyboard, Release) == 0);
    return 0;
}

static int testAppData(void)
{
    static const UINT_PTR unset = (UINT_PTR)-1, high = 0x123456789abc0000;
    IDirectInputDevice8W *device = open(sizeof(DIMOUSESTATE), 8), *other = open(sizeof(DIMOUSESTATE2), 8);
    IDirectInputDevice8W *keyboard = open(256, 8);
    CHECK(device && other && keyboard);

    // Three axes of four bytes, then four buttons, or the five that the device has.
    UINT_PTR value = 0;
    for (DWORD offset = 0; offset <= sizeof(DIMOUSESTATE2); ++offset) {
        const BOOL axis = offset < DIMOFS_BUTTON0 && !(offset & 3), button = offset >= DIMOFS_BUTTON0;
        const BOOL present = axis || (button && offset <= DIMOFS_BUTTON3);
        const BOOL otherPresent = axis || (button && offset <= DIMOFS_BUTTON4);
        const HRESULT expected = present ? DI_OK : (HRESULT)DIERR_NOTFOUND;
        CHECK(getAppData(device, offset, &value) == expected && (!present || value == unset));
        CHECK(setAppData(device, offset, high + offset) == expected);
        CHECK(getAppData(device, offset, &value) == expected && (!present || value == high + offset));
        CHECK(getAppData(other, offset, &value) == (otherPresent ? DI_OK : (HRESULT)DIERR_NOTFOUND));
        CHECK(!otherPresent || value == unset);
    }
    // Only bytes with a DIK code are keys.
    static const DWORD present[] = {DIK_ESCAPE, DIK_A, DIK_OEM_102, DIK_MEDIASELECT}, absent[] = {0, 0x54, 0x55, 255, 256};
    for (unsigned i = 0; i < sizeof present / sizeof *present; ++i) {
        CHECK(getAppData(keyboard, present[i], &value) == DI_OK && value == unset);
        CHECK(setAppData(keyboard, present[i], unset) == DI_OK);
    }
    for (unsigned i = 0; i < sizeof absent / sizeof *absent; ++i) {
        CHECK(getAppData(keyboard, absent[i], &value) == (HRESULT)DIERR_NOTFOUND);
        CHECK(setAppData(keyboard, absent[i], high) == (HRESULT)DIERR_NOTFOUND);
    }
    DIPROPPOINTER property = {{sizeof(DIPROPDWORD), sizeof property.diph, DIMOFS_X, DIPH_BYOFFSET}, 0};
    CHECK(CALL(device, SetProperty, DIPROP_APPDATA, &property.diph) == DIERR_INVALIDPARAM);
    CHECK(CALL(device, GetProperty, DIPROP_APPDATA, &property.diph) == DIERR_INVALIDPARAM);

    // Events keep the value from when they happened, even if it changes before the read.
    CHECK(CALL(device, Acquire) == DI_OK && CALL(keyboard, Acquire) == DI_OK);
    mouse(WM_LBUTTONDOWN, 0, 0, 0, 0xffffffff);
    key(WM_KEYDOWN, 'A', 0x1e, FALSE, 0xffffffff);
    CHECK(setAppData(device, DIMOFS_BUTTON0, high + 100) == DI_OK && setAppData(keyboard, DIK_A, high + 200) == DI_OK);
    CHECK(getAppData(device, DIMOFS_BUTTON0, &value) == DI_OK && value == high + 100);
    endpoint.ticks = 5;
    moveMouse(4, -4);
    CHECK(CALL(device, Poll) == DI_NOEFFECT);
    mouse(WM_LBUTTONUP, 0, 0, 0, 5);
    key(WM_KEYUP, 'A', 0x1e, FALSE, 5);
    DIDEVICEOBJECTDATA events[6]; // Four of the mouse, then two of the keyboard
    DWORD count = 4;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 4);
    count = 2;
    CHECK(CALL(keyboard, GetDeviceData, sizeof *events, events + 4, &count, 0) == DI_OK && count == 2);
    CHECK(events[0].dwOfs == DIMOFS_BUTTON0 && events[0].uAppData == high + DIMOFS_BUTTON0);
    CHECK(events[1].dwOfs == DIMOFS_X && events[1].uAppData == high + DIMOFS_X);
    CHECK(events[2].dwOfs == DIMOFS_Y && events[2].uAppData == high + DIMOFS_Y);
    CHECK(events[3].dwOfs == DIMOFS_BUTTON0 && events[3].uAppData == high + 100);
    CHECK(events[4].dwOfs == DIK_A && events[4].uAppData == unset);
    CHECK(events[5].dwOfs == DIK_A && events[5].uAppData == high + 200);

    // Sequence numbers order the events of both devices where times are equal or wrap around.
    CHECK(events[0].dwTimeStamp == 0xffffffff && events[4].dwTimeStamp == 0xffffffff);
    CHECK(events[1].dwTimeStamp == 5 && events[2].dwTimeStamp == 5);
    CHECK(events[3].dwTimeStamp == 5 && events[5].dwTimeStamp == 5);
    const DWORD first = events[0].dwSequence;
    CHECK(events[4].dwSequence == first + 1 && events[1].dwSequence == first + 2 && events[2].dwSequence == first + 2);
    CHECK(events[3].dwSequence == first + 3 && events[5].dwSequence == first + 4);

    // The values outlive the acquisition.
    CHECK(empty(device) && CALL(device, Unacquire) == DI_OK);
    CHECK(getAppData(device, DIMOFS_BUTTON0, &value) == DI_OK && value == high + 100);
    CHECK(CALL(device, Acquire) == DI_OK);
    mouse(WM_LBUTTONDOWN, 0, 0, 0, 6);
    count = 1;
    CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_OK && count == 1);
    CHECK(events[0].uAppData == high + 100);
    CHECK(CALL(device, Release) == 0 && CALL(other, Release) == 0 && CALL(keyboard, Release) == 0);
    return 0;
}

// --- isolation and loss --------------------------------------------------------------

static int testIsolation(void)
{
    IDirectInputDevice8W *device = open(256, 0);
    CHECK(device);
    key(WM_KEYDOWN, 'A', 0x1e, FALSE, 1); // Before acquisition
    CHECK(CALL(device, Acquire) == DI_OK);
    removed(windowAt(1), WM_KEYDOWN, 'A', 0x1e0001, 2);
    removed(windowAt(Child), WM_KEYDOWN, 'A', 0x1e0001, 3);
    removed(NULL, WM_KEYDOWN, 'A', 0x1e0001, 4);
    retrieve(windowAt(0), WM_KEYDOWN, 'A', 0x1e0001, 5, PM_NOREMOVE);
    CHECK(keyState(device) == DI_OK && !keys[DIK_A]);
    CHECK(endpoint.chained == 4); // Other hooks still see every message.
    key(WM_KEYDOWN, 'A', 0x1e, FALSE, 6);
    CHECK(keyState(device) == DI_OK && keys[DIK_A] == DOWN);
    CHECK(CALL(device, Unacquire) == DI_OK && !endpoint.hooks);
    CHECK(keyState(device) == DIERR_NOTACQUIRED);

    endpoint.refuseHooks = TRUE;
    CHECK(CALL(device, Acquire) == DIERR_GENERIC && !endpoint.hooks && keyState(device) == DIERR_NOTACQUIRED);
    CHECK(CALL(device, Release) == 0);
    return 0;
}

// Five changes of the left button, which was up. It ends up down.
static void burst(DWORD time)
{
    for (DWORD i = 0; i < 5; ++i) mouse(i & 1 ? WM_LBUTTONUP : WM_LBUTTONDOWN, 0, 0, 0, time + i);
}

// Queued events and their overflow outlive an acquisition, but not a new configuration.
static int testRetention(void)
{
    IDirectInputDevice8W *device = open(sizeof(DIMOUSESTATE2), 4);
    CHECK(device && CALL(device, Acquire) == DI_OK);
    DIDEVICEOBJECTDATA events[4];
    DIMOUSESTATE2 state;
    for (DWORD lost = 0; lost < 2; ++lost) {
        const DWORD time = 100 * lost;
        burst(time);
        if (lost) {
            activate(windowAt(1));
            activate(windowAt(0));
        } else CHECK(CALL(device, Unacquire) == DI_OK);
        mouse(WM_RBUTTONDOWN, 0, 0, 0, time + 50); // Not acquired
        DWORD count = INFINITE;
        CHECK(CALL(device, GetDeviceData, sizeof *events, NULL, &count, 0) == DIERR_NOTACQUIRED);
        CHECK(CALL(device, Acquire) == DI_OK && CALL(device, GetDeviceState, sizeof state, &state) == DI_OK);
        CHECK(!state.rgbButtons[0] && !state.rgbButtons[1]);
        count = 4;
        CHECK(CALL(device, GetDeviceData, sizeof *events, events, &count, 0) == DI_BUFFEROVERFLOW && count == 3);
        for (DWORD i = 0; i < 3; ++i) {
            CHECK(events[i].dwOfs == DIMOFS_BUTTON0 && events[i].dwData == (i & 1 ? 0 : DOWN));
            CHECK(events[i].dwTimeStamp == time + i && events[i].dwSequence == events[0].dwSequence + i);
        }
        CHECK(empty(device));
    }

    for (int change = 0; change < 3; ++change) {
        burst(1000);
        CHECK(CALL(device, Unacquire) == DI_OK);
        if (change == 0) CHECK(setBuffer(device, 2) == DI_OK);
        else if (change == 1) {
            const DIDATAFORMAT data = format(sizeof(DIMOUSESTATE));
            CHECK(CALL(device, SetDataFormat, &data) == DI_OK);
        } else {
            CHECK(CALL(device, SetCooperativeLevel, windowAt(1), FOREGROUND) == DI_OK);
            activate(windowAt(1));
        }
        CHECK(CALL(device, Acquire) == DI_OK && empty(device));
    }
    CHECK(CALL(device, Release) == 0);
    return 0;
}

static int testFocus(void)
{
    IDirectInputDevice8W *keyboard = open(256, 8), *device = open(sizeof(DIMOUSESTATE), 8);
    CHECK(keyboard && device && CALL(keyboard, SetEventNotification, (HANDLE)1) == DI_OK);
    CHECK(CALL(keyboard, Acquire) == DI_OK && CALL(device, Acquire) == DI_OK);
    key(WM_KEYDOWN, 'A', 0x1e, FALSE, 1);
    mouse(WM_LBUTTONDOWN, 0, 0, 0, 2);
    CHECK(endpoint.signals == 1);

    // Losing the focus gives everything back at once, and wakes a waiting application.
    activate(windowAt(1));
    CHECK(!endpoint.hooks && !endpoint.capture && endpoint.releases == 1 && endpoint.signals == 2);
    CHECK(CALL(keyboard, Acquire) == DIERR_OTHERAPPHASPRIO && CALL(device, Acquire) == DIERR_OTHERAPPHASPRIO);
    key(WM_KEYDOWN, 'B', 0x30, FALSE, 3);
    mouse(WM_RBUTTONDOWN, 0, 0, 0, 4);
    // It unacquires, rather than being an input loss. Regaining the focus does not reacquire.
    for (int back = 0; back < 2; ++back) {
        if (back) activate(windowAt(0));
        DWORD count = INFINITE;
        CHECK(CALL(keyboard, GetDeviceData, sizeof(DIDEVICEOBJECTDATA), NULL, &count, 0) == DIERR_NOTACQUIRED);
        CHECK(keyState(keyboard) == DIERR_NOTACQUIRED && !endpoint.hooks);
        CHECK(CALL(device, Poll) == DIERR_NOTACQUIRED && CALL(device, Poll) == DIERR_NOTACQUIRED);
    }

    // What was held at the loss is not stuck, but its events are still there. Later ones are not.
    DIMOUSESTATE state;
    CHECK(CALL(keyboard, Acquire) == DI_OK && keyState(keyboard) == DI_OK && !keys[DIK_A] && !keys[DIK_B]);
    CHECK(CALL(device, Acquire) == DI_OK && CALL(device, GetDeviceState, sizeof state, &state) == DI_OK);
    CHECK(!state.rgbButtons[0] && !state.rgbButtons[1]);
    CHECK(only(keyboard, DIK_A, DOWN, 1) && only(device, DIMOFS_BUTTON0, DOWN, 2));

    // A loss without any message is noticed before a leftover message counts, and by reads.
    endpoint.foreground = windowAt(2);
    key(WM_KEYDOWN, 'A', 0x1e, FALSE, 5);
    CHECK(!endpoint.hooks && keyState(keyboard) == DIERR_NOTACQUIRED);
    endpoint.foreground = windowAt(0);
    CHECK(CALL(keyboard, Acquire) == DI_OK && empty(keyboard));
    endpoint.focus = windowAt(Child);
    CHECK(keyState(keyboard) == DIERR_NOTACQUIRED && !endpoint.hooks);
    endpoint.focus = windowAt(0);

    // Either message alone is a loss, even if the window has recovered by the next check.
    for (int i = 0; i < 2; ++i) {
        CHECK(CALL(keyboard, Acquire) == DI_OK);
        send(windowAt(0), i ? WM_ACTIVATE : WM_KILLFOCUS, WA_INACTIVE, 0);
        CHECK(!endpoint.hooks && keyState(keyboard) == DIERR_NOTACQUIRED);
    }
    CHECK(CALL(keyboard, Release) == 0 && CALL(device, Release) == 0);
    return 0;
}

// Acquire has to fail, and leave nothing behind.
static int refused(IDirectInputDevice8W *device, HRESULT expected)
{
    CHECK(CALL(device, Acquire) == expected);
    CHECK(!endpoint.mouse && !endpoint.granted && !endpoint.hooks && !endpoint.capture);
    CHECK(CALL(device, Poll) == DIERR_NOTACQUIRED);
    return 0;
}

// The acquisition ended. An input loss is reported once, and drops the queue; otherwise a new
// acquisition still has the `kept` events. Its state never has older input.
static int lostAndClean(IDirectInputDevice8W *device, HRESULT reason, DWORD kept)
{
    DIMOUSESTATE state;
    DWORD count = INFINITE;
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == reason);
    CHECK(!endpoint.mouse && !endpoint.granted && !endpoint.hooks && !endpoint.capture);
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DIERR_NOTACQUIRED);
    endpoint.failPolls = endpoint.shortPolls = FALSE;
    endpoint.foreground = endpoint.focus = windowAt(0);
    moveMouse(11, 12);
    CHECK(CALL(device, Acquire) == DI_OK);
    CHECK(CALL(device, GetDeviceData, sizeof(DIDEVICEOBJECTDATA), NULL, &count, 0) == DI_OK && count == kept);
    CHECK(CALL(device, GetDeviceState, sizeof state, &state) == DI_OK);
    CHECK(!state.lX && !state.lY && !state.lZ && !state.rgbButtons[0]);
    return 0;
}

static int testRawAccess(void)
{
    IDirectInputDevice8W *device = open(sizeof(DIMOUSESTATE), 8), *keyboard = open(256, 0);
    CHECK(device && keyboard);
    int line;

    // Unavailable, unauthorized, and failing after the grant
    endpoint.noMouse = TRUE;
    if ((line = refused(device, DIERR_UNSUPPORTED))) return line;
    CHECK(CALL(keyboard, Acquire) == DI_OK && CALL(keyboard, Unacquire) == DI_OK && !endpoint.opens);
    endpoint.noMouse = FALSE;
    endpoint.refuseGrant = TRUE;
    if ((line = refused(device, DIERR_UNSUPPORTED))) return line;
    endpoint.refuseGrant = FALSE;
    endpoint.failPolls = TRUE;
    if ((line = refused(device, DIERR_UNSUPPORTED))) return line;
    endpoint.failPolls = FALSE;
    CHECK(endpoint.opens == 2);
    // Nothing is opened for a window without the foreground, or without hooks.
    endpoint.foreground = windowAt(2);
    if ((line = refused(device, DIERR_OTHERAPPHASPRIO))) return line;
    endpoint.foreground = windowAt(0);
    endpoint.refuseHooks = TRUE;
    if ((line = refused(device, DIERR_GENERIC))) return line;
    endpoint.refuseHooks = FALSE;
    CHECK(endpoint.opens == 2 && CALL(device, Acquire) == DI_OK);

    // The compositor withdraws the grant, with motion both fetched and pending.
    for (int i = 0; i < 2; ++i) {
        moveMouse(5, 6);
        mouse(WM_LBUTTONDOWN, 0, 0, 0, 1);
        CHECK(CALL(device, Poll) == DI_NOEFFECT);
        moveMouse(7, 8);
        if (i) endpoint.shortPolls = TRUE;
        else endpoint.failPolls = TRUE;
        if ((line = lostAndClean(device, DIERR_INPUTLOST, 0))) return line;
    }

    // Another process takes the foreground, and gets the motion from then on.
    moveMouse(5, 6);
    CHECK(CALL(device, Poll) == DI_NOEFFECT);
    endpoint.foreground = windowAt(2);
    moveMouse(1000, 1000);
    if ((line = lostAndClean(device, DIERR_NOTACQUIRED, 2))) return line;

    // Losing the focus or the capture closes the mouse at once, without a read.
    mouse(WM_LBUTTONDOWN, 0, 0, 0, 2);
    activate(windowAt(1));
    CHECK(!endpoint.mouse);
    if ((line = lostAndClean(device, DIERR_NOTACQUIRED, 1))) return line;
    mouse(WM_LBUTTONDOWN, 0, 0, 0, 3);
    ReleaseCapture();
    CHECK(!endpoint.mouse);
    if ((line = lostAndClean(device, DIERR_INPUTLOST, 0))) return line;
    CHECK(CALL(device, Release) == 0 && CALL(keyboard, Release) == 0 && !endpoint.mouse);
    return 0;
}

// Two mice share the grant. Each gets the motion of its own acquisition.
static int testSharedMouse(void)
{
    IDirectInputDevice8W *first = open(sizeof(DIMOUSESTATE), 0), *second = open(sizeof(DIMOUSESTATE), 0);
    CHECK(first && second && CALL(first, Acquire) == DI_OK);
    moveMouse(1, 2);
    CHECK(CALL(second, Acquire) == DI_OK && endpoint.opens == 1);
    moveMouse(10, 20);
    DIMOUSESTATE state;
    CHECK(CALL(second, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == 10 && state.lY == 20);
    CHECK(CALL(first, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == 11 && state.lY == 22);

    CHECK(CALL(first, Unacquire) == DI_OK && endpoint.mouse);
    moveMouse(3, 4);
    CHECK(CALL(first, Acquire) == DI_OK && endpoint.opens == 1);
    CHECK(CALL(first, GetDeviceState, sizeof state, &state) == DI_OK && !state.lX && !state.lY);
    CHECK(CALL(second, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == 3 && state.lY == 4);

    // One failed poll loses both.
    endpoint.failPolls = TRUE;
    CHECK(CALL(first, Poll) == DIERR_INPUTLOST && CALL(second, Poll) == DIERR_INPUTLOST && !endpoint.mouse);
    CHECK(CALL(first, Release) == 0 && CALL(second, Release) == 0 && !endpoint.hooks && !endpoint.capture);
    return 0;
}

static int testCapture(void)
{
    IDirectInputDevice8W *first = open(sizeof(DIMOUSESTATE), 0), *second = open(sizeof(DIMOUSESTATE), 0);
    IDirectInputDevice8W *keyboard = open(256, 0);
    CHECK(first && second && keyboard && CALL(keyboard, Acquire) == DI_OK);

    // Another window's capture is not taken away.
    endpoint.capture = windowAt(1);
    CHECK(CALL(first, Acquire) == DIERR_OTHERAPPHASPRIO && endpoint.capture == windowAt(1));
    // The application's own capture is used, and stays.
    endpoint.capture = windowAt(0);
    CHECK(CALL(first, Acquire) == DI_OK && CALL(first, Unacquire) == DI_OK);
    CHECK(endpoint.capture == windowAt(0) && !endpoint.captures && !endpoint.releases);
    endpoint.capture = NULL;

    // Two mice share one capture until the last one ends.
    CHECK(CALL(first, Acquire) == DI_OK && CALL(second, Acquire) == DI_OK && endpoint.captures == 1);
    CHECK(CALL(first, Unacquire) == DI_OK && endpoint.capture == windowAt(0) && !endpoint.releases);
    CHECK(CALL(second, Unacquire) == DI_OK && !endpoint.capture && endpoint.releases == 1);

    // Losing the capture ends the mouse's acquisition, but not the keyboard's.
    CHECK(CALL(first, Acquire) == DI_OK);
    SetCapture(windowAt(0)); // No change
    CHECK(CALL(first, Poll) == DI_NOEFFECT);
    SetCapture(windowAt(1));
    CHECK(CALL(first, Poll) == DIERR_INPUTLOST && endpoint.capture == windowAt(1));
    CHECK(CALL(keyboard, Poll) == DI_NOEFFECT && endpoint.hooks == 2);
    ReleaseCapture();
    CHECK(CALL(first, Acquire) == DI_OK);
    ReleaseCapture();
    CHECK(CALL(first, Poll) == DIERR_INPUTLOST && CALL(first, Acquire) == DI_OK && endpoint.capture == windowAt(0));
    CHECK(CALL(first, Release) == 0 && CALL(second, Release) == 0 && CALL(keyboard, Release) == 0);
    CHECK(!endpoint.capture && !endpoint.hooks);
    return 0;
}

static int testThreads(void)
{
    IDirectInputDevice8W *device = open(256, 0), *extra = open(sizeof(DIMOUSESTATE), 4);
    CHECK(device && extra);
    endpoint.thread = OtherThread;
    CHECK(CALL(device, Acquire) == DIERR_OTHERAPPHASPRIO);
    endpoint.thread = MainThread;
    CHECK(CALL(device, Acquire) == DI_OK && CALL(extra, Acquire) == DI_OK);
    key(WM_KEYDOWN, 'A', 0x1e, FALSE, 1);
    moveMouse(5, -6);

    // Another thread may read, unacquire and release. The window's thread then cleans up.
    endpoint.thread = OtherThread;
    DIMOUSESTATE state;
    CHECK(keyState(device) == DI_OK && keys[DIK_A] == DOWN);
    CHECK(CALL(extra, GetDeviceState, sizeof state, &state) == DI_OK && state.lX == 5 && state.lY == -6);
    CHECK(CALL(device, Unacquire) == DI_OK && endpoint.posts == 1 && endpoint.postedTo == MainThread);
    CHECK(CALL(extra, Release) == 0 && endpoint.posts == 2 && endpoint.hooks == 2 && endpoint.capture == windowAt(0));
    CHECK(!endpoint.mouse); // This does not wait for the window's thread.
    endpoint.thread = MainThread;
    removed(NULL, WM_NULL, 0, 0, 2);
    CHECK(!endpoint.hooks && !endpoint.capture && endpoint.blocks == 2); // The factory and `device`

    // A thread that ends takes its hooks along, but not the device.
    extra = open(sizeof(DIMOUSESTATE), 0);
    CHECK(extra && CALL(device, Acquire) == DI_OK && CALL(extra, Acquire) == DI_OK && endpoint.mouse);
    CHECK(DllMain(instance, DLL_THREAD_DETACH, NULL) && !endpoint.mouse);
    CHECK(keyState(device) == DIERR_INPUTLOST && CALL(extra, Poll) == DIERR_INPUTLOST);
    CHECK(CALL(device, Release) == 0 && CALL(extra, Release) == 0);
    return 0;
}

int WINAPI TestMain(unsigned)
{
    static int (*const tests[])(void) = {
        testObjects, testConfiguration, testMouse, testEdges, testKeyboard, testBuffer, testAppData,
        testIsolation, testRetention, testFocus, testRawAccess, testSharedMouse, testCapture, testThreads,
    };
    CHECK(DllMain(instance, DLL_PROCESS_ATTACH, NULL));
    resetEndpoint();
    CHECK(DirectInput8Create(instance, DIRECTINPUT_VERSION, &IID_IDirectInput8W, (void **)&input, NULL) == DI_OK);
    for (unsigned i = 0; i < sizeof tests / sizeof *tests; ++i) {
        resetEndpoint();
        const int line = tests[i]();
        if (line) return line;
        CHECK(!endpoint.violations && !endpoint.lockDepth && !endpoint.mouse && endpoint.blocks == 1);
    }
    CHECK(CALL(input, Release) == 0 && !endpoint.blocks);
    CHECK(DllMain(instance, DLL_PROCESS_DETACH, NULL));

    // Unloading closes the mouse even if the application released nothing.
    CHECK(DllMain(instance, DLL_PROCESS_ATTACH, NULL));
    resetEndpoint();
    CHECK(DirectInput8Create(instance, DIRECTINPUT_VERSION, &IID_IDirectInput8W, (void **)&input, NULL) == DI_OK);
    IDirectInputDevice8W *device = open(sizeof(DIMOUSESTATE), 0);
    CHECK(device && CALL(device, Acquire) == DI_OK && endpoint.mouse);
    CHECK(DllMain(instance, DLL_PROCESS_DETACH, NULL) && !endpoint.mouse && !endpoint.violations);
    return 0;
}
