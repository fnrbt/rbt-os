// A Win64 game on the built xinput1_3.dll, which it imports normally. A copy of that DLL stands
// for the game of a second launch. In each loaded copy, the code of ../../resources/transport.S is
// overwritten with a jump to the real provider in provider.dll. This file also plays the driver
// and the broker, so it does not prove those, nor the kernel's side of the system call.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <xinput.h>
#include <stdint.h>

int HostAttach(int device);
int HostDetach(int device);
int HostReport(int device, const BYTE *bytes, int length);
int HostGrant(int launch, int mask);
int HostRevoke(int launch);
int HostFocus(int launch);
int HostRequest(int launch, int op, void *frame);

enum { Garbage = 0x5a, OpEnable = 5 };
static enum { Working, Denied, Error, Nothing, Short, Long, Wide, Nonsense, Phantom } mode;
static unsigned calls, violations;
static DWORD lastOp, lastArgument;

static void say(const char *text)
{
    DWORD length = 0, written;
    while (text[length]) ++length;
    WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), text, length, &written, NULL);
}

static void fail(const char *condition, unsigned line)
{
    char digits[] = "game.c:0000: ";
    for (int i = 10; i > 6; --i, line /= 10) digits[i] = (char)('0' + line % 10);
    say("FAIL ");
    say(digits);
    say(condition);
    say("\n");
    ExitProcess(1);
}
#define CHECK(condition) do { if (!(condition)) fail(#condition, __LINE__); } while (0)

// --- the system call --------------------------------------------------------------

static int64_t answer(int launch, int64_t service, int64_t op, DWORD *frame, int64_t length)
{
    ++calls;
    if (service != 1 || op < 1 || op > OpEnable || !frame || length != 20 || frame[2] || frame[3] || frame[4] ||
        (op == OpEnable && (frame[0] || frame[1] > 1))) {
        ++violations;
        return -1;
    }
    lastOp = (DWORD)op;
    lastArgument = frame[1];
    // A denied request leaves the frame alone, so that index 0 looks like success there.
    if (mode == Denied) return -1;
    if (mode == Error) return -5;
    if (mode == Nothing) return 0;
    HostRequest(launch, (int)op, frame);
    if (mode == Nonsense) frame[0] = ERROR_ACCESS_DENIED;
    if (mode == Phantom) frame[0] = ERROR_EMPTY;
    return mode == Short ? 16 : mode == Long ? 24 : mode == Wide ? 0x100000014 : 20;
}

static int64_t WINAPI answerFirst(int64_t service, int64_t op, void *buffer, int64_t length)
{ return answer(1, service, op, buffer, length); }
static int64_t WINAPI answerSecond(int64_t service, int64_t op, void *buffer, int64_t length)
{ return answer(2, service, op, buffer, length); }

// Exactly one copy of transport.S must be there, and it must be the only SYSCALL.
static void redirect(HMODULE module, void *to)
{
    static const BYTE transport[] = {0x49, 0x89, 0xca, 0xb8, 0x04, 0x00, 0x00, 0x71, 0x0f, 0x05, 0xc3};
    enum { Jump = 12 }; // movabs to, %rax; jmp *%rax
    BYTE *base = (BYTE *)module, *found = NULL;
    const IMAGE_NT_HEADERS64 *nt = (void *)(base + ((IMAGE_DOS_HEADER *)base)->e_lfanew);
    const IMAGE_SECTION_HEADER *section = IMAGE_FIRST_SECTION(nt);
    unsigned copies = 0, syscalls = 0;
    for (unsigned i = 0; i < nt->FileHeader.NumberOfSections; ++i, ++section) {
        if (!(section->Characteristics & IMAGE_SCN_MEM_EXECUTE)) continue;
        BYTE *code = base + section->VirtualAddress;
        for (DWORD at = 0; at + 1 < section->Misc.VirtualSize; ++at) {
            unsigned same = 0;
            syscalls += code[at] == 0x0f && code[at + 1] == 0x05;
            while (same < sizeof transport && at + same < section->Misc.VirtualSize && code[at + same] == transport[same]) ++same;
            if (same == sizeof transport) found = code + at, ++copies;
        }
    }
    CHECK(copies == 1 && syscalls == 1);
    // The jump is one byte longer, which has to be padding.
    CHECK(found[sizeof transport] == 0x00 || found[sizeof transport] == 0xcc || found[sizeof transport] == 0x90);
    DWORD old;
    CHECK(VirtualProtect(found, Jump, PAGE_EXECUTE_READWRITE, &old));
    volatile BYTE *out = found;
    *out++ = 0x48, *out++ = 0xb8;
    for (int i = 0; i < 8; ++i) *out++ = (BYTE)((ULONG_PTR)to >> (8 * i));
    *out++ = 0xff, *out++ = 0xe0;
    CHECK(VirtualProtect(found, Jump, old, &old));
}

// --- the game ---------------------------------------------------------------------

static struct {
    DWORD (WINAPI *state)(DWORD, XINPUT_STATE *);
    DWORD (WINAPI *vibrate)(DWORD, XINPUT_VIBRATION *);
    DWORD (WINAPI *capabilities)(DWORD, DWORD, XINPUT_CAPABILITIES *);
    void (WINAPI *enable)(BOOL);
    DWORD (WINAPI *keystroke)(DWORD, DWORD, XINPUT_KEYSTROKE *);
} second;

static XINPUT_STATE now;
static XINPUT_KEYSTROKE key;
static XINPUT_CAPABILITIES caps;

static void spoil(void *memory, unsigned size) { for (volatile BYTE *at = memory; size--; ++at) *at = Garbage; }
static BOOL spoiled(const void *memory, unsigned size)
{
    for (const BYTE *at = memory; size--; ++at) if (*at != Garbage) return FALSE;
    return TRUE;
}

static void press(int device, WORD buttons, BYTE left, BYTE right, SHORT lx, SHORT ly, SHORT rx, SHORT ry)
{
    const WORD sticks[] = {(WORD)lx, (WORD)ly, (WORD)rx, (WORD)ry};
    BYTE bytes[20] = {0, 20, (BYTE)buttons, (BYTE)(buttons >> 8), left, right};
    for (int i = 0; i < 8; ++i) bytes[6 + i] = (BYTE)(sticks[i / 2] >> (i % 2 * 8));
    HostReport(device, bytes, sizeof bytes);
}

static BOOL next(DWORD index, WORD code, WORD flags, BYTE player)
{
    spoil(&key, sizeof key);
    return !XInputGetKeystroke(index, 0, &key) && key.VirtualKey == code && key.Flags == flags &&
           key.UserIndex == player && !key.Unicode && !key.HidCode;
}

static BOOL quiet(const XINPUT_GAMEPAD *pad)
{
    return !pad->wButtons && !pad->bLeftTrigger && !pad->bRightTrigger &&
           !pad->sThumbLX && !pad->sThumbLY && !pad->sThumbRX && !pad->sThumbRY;
}

// Whether every function reports that there is no controller, and writes nothing
static BOOL nothing(void)
{
    XINPUT_VIBRATION speeds = {0, 0};
    spoil(&now, sizeof now), spoil(&key, sizeof key), spoil(&caps, sizeof caps);
    for (DWORD i = 0; i < XUSER_MAX_COUNT; ++i)
        if (XInputGetState(i, &now) != ERROR_DEVICE_NOT_CONNECTED || XInputSetState(i, &speeds) != ERROR_DEVICE_NOT_CONNECTED ||
            XInputGetCapabilities(i, 0, &caps) != ERROR_DEVICE_NOT_CONNECTED ||
            XInputGetKeystroke(i, 0, &key) != ERROR_DEVICE_NOT_CONNECTED) return FALSE;
    return XInputGetKeystroke(XUSER_INDEX_ANY, 0, &key) == ERROR_DEVICE_NOT_CONNECTED &&
           spoiled(&now, sizeof now) && spoiled(&key, sizeof key) && spoiled(&caps, sizeof caps);
}

static void testArguments(void)
{
    XINPUT_VIBRATION speeds = {0, 0};
    const unsigned before = calls;
    CHECK(XInputGetState(4, &now) == ERROR_BAD_ARGUMENTS && XInputGetState(XUSER_INDEX_ANY, &now) == ERROR_BAD_ARGUMENTS);
    CHECK(XInputGetState(0xffffffff, &now) == ERROR_BAD_ARGUMENTS && XInputGetState(0, NULL) == ERROR_BAD_ARGUMENTS);
    CHECK(XInputSetState(4, &speeds) == ERROR_BAD_ARGUMENTS && XInputSetState(0, NULL) == ERROR_BAD_ARGUMENTS);
    CHECK(XInputGetCapabilities(0, 2, &caps) == ERROR_BAD_ARGUMENTS && XInputGetCapabilities(0, 0, NULL) == ERROR_BAD_ARGUMENTS);
    CHECK(XInputGetKeystroke(4, 0, &key) == ERROR_BAD_ARGUMENTS && XInputGetKeystroke(0, 0, NULL) == ERROR_BAD_ARGUMENTS);
    CHECK(calls == before);
}

static void testPad(void)
{
    XINPUT_VIBRATION speeds = {0xffff, 0xffff};
    CHECK(nothing()); // Nothing is granted or attached,
    HostGrant(1, 1);
    HostFocus(1);
    CHECK(nothing()); // then granted but not attached.
    CHECK(HostAttach(77) == 0);
    CHECK(!XInputGetState(0, &now) && now.dwPacketNumber == 0 && quiet(&now.Gamepad));
    CHECK(XInputGetState(1, &now) == ERROR_DEVICE_NOT_CONNECTED);
    CHECK(XInputGetKeystroke(0, 0, &key) == ERROR_EMPTY && XInputGetKeystroke(XUSER_INDEX_ANY, 0, &key) == ERROR_EMPTY);

    press(77, 0xf7ff, 1, 255, -32768, 32767, -1, 256);
    CHECK(!XInputGetState(0, &now) && now.dwPacketNumber == 1 && now.Gamepad.wButtons == 0xf3ff); // No Guide button
    CHECK(now.Gamepad.bLeftTrigger == 1 && now.Gamepad.bRightTrigger == 255);
    CHECK(now.Gamepad.sThumbLX == -32768 && now.Gamepad.sThumbLY == 32767);
    CHECK(now.Gamepad.sThumbRX == -1 && now.Gamepad.sThumbRY == 256);
    press(77, 0xf7ff, 1, 255, -32768, 32767, -1, 256);
    CHECK(!XInputGetState(0, &now) && now.dwPacketNumber == 1);

    for (DWORD flags = 0; flags <= XINPUT_FLAG_GAMEPAD; ++flags) {
        CHECK(!XInputGetCapabilities(0, flags, &caps) && caps.Type == XINPUT_DEVTYPE_GAMEPAD);
        CHECK(caps.SubType == XINPUT_DEVSUBTYPE_GAMEPAD && !caps.Flags && caps.Gamepad.wButtons == 0xf3ff);
        CHECK(caps.Gamepad.bRightTrigger == 255 && caps.Gamepad.sThumbRY == -1);
        CHECK(!caps.Vibration.wLeftMotorSpeed && !caps.Vibration.wRightMotorSpeed);
    }
    CHECK(XInputSetState(0, &speeds) == ERROR_NOT_SUPPORTED);
    speeds = (XINPUT_VIBRATION){0, 0};
    CHECK(XInputSetState(0, &speeds) == ERROR_NOT_SUPPORTED);

    HostDetach(77);
    CHECK(nothing());
}

static void testKeystrokes(void)
{
    CHECK(HostAttach(78) == 0);
    press(78, XINPUT_GAMEPAD_A, 0, 31, 0, 0, 0, -8690);
    CHECK(next(0, VK_PAD_A, XINPUT_KEYSTROKE_KEYDOWN, 0));
    CHECK(next(XUSER_INDEX_ANY, VK_PAD_RTRIGGER, XINPUT_KEYSTROKE_KEYDOWN, 0));
    CHECK(next(0, VK_PAD_RTHUMB_DOWN, XINPUT_KEYSTROKE_KEYDOWN, 0));
    press(78, 0, 0, 30, 0, 0, 0, -8689);
    CHECK(next(0, VK_PAD_A, XINPUT_KEYSTROKE_KEYUP, 0) && next(0, VK_PAD_RTRIGGER, XINPUT_KEYSTROKE_KEYUP, 0));
    CHECK(next(0, VK_PAD_RTHUMB_DOWN, XINPUT_KEYSTROKE_KEYUP, 0) && XInputGetKeystroke(0, 0, &key) == ERROR_EMPTY);
}

static void testEnable(void)
{
    press(78, XINPUT_GAMEPAD_B, 0, 0, 0, 0, 0, 0);
    CHECK(!XInputGetState(0, &now) && now.Gamepad.wButtons == XINPUT_GAMEPAD_B);
    const DWORD packet = now.dwPacketNumber;
    CHECK(next(0, VK_PAD_B, XINPUT_KEYSTROKE_KEYDOWN, 0));
    const unsigned before = calls;
    XInputEnable(FALSE);
    CHECK(calls == before + 1 && lastOp == OpEnable && lastArgument == 0); // At once
    CHECK(!XInputGetState(0, &now) && quiet(&now.Gamepad) && now.dwPacketNumber == packet + 1);
    CHECK(calls == before + 2); // One request each, and never another XInputEnable
    CHECK(next(0, VK_PAD_B, XINPUT_KEYSTROKE_KEYUP, 0) && XInputGetKeystroke(0, 0, &key) == ERROR_EMPTY);
    // A denied request is not remembered.
    mode = Denied;
    XInputEnable(TRUE);
    mode = Working;
    CHECK(!XInputGetState(0, &now) && quiet(&now.Gamepad));
    XInputEnable(0x100); // Any nonzero BOOL
    CHECK(lastOp == OpEnable && lastArgument == 1);
    CHECK(!XInputGetState(0, &now) && now.Gamepad.wButtons == XINPUT_GAMEPAD_B);
    CHECK(XInputGetKeystroke(0, 0, &key) == ERROR_EMPTY);
    press(78, 0, 0, 0, 0, 0, 0, 0);
}

static void testIsolation(void)
{
    XINPUT_STATE other;
    CHECK(second.state(0, &other) == ERROR_DEVICE_NOT_CONNECTED);
    HostGrant(2, 3);
    CHECK(HostAttach(79) == 1);
    CHECK(XInputGetState(1, &now) == ERROR_DEVICE_NOT_CONNECTED); // Launch 1 may only see player 0.
    CHECK(!XInputGetState(0, &now) && !second.state(0, &other) && !second.state(1, &other));
    const DWORD first = now.dwPacketNumber, packet = other.dwPacketNumber;

    press(79, XINPUT_GAMEPAD_X, 0, 0, 0, 0, 0, 0);
    CHECK(!second.state(1, &other) && quiet(&other.Gamepad) && other.dwPacketNumber == packet); // No focus
    CHECK(second.keystroke(XUSER_INDEX_ANY, 0, &key) == ERROR_EMPTY);
    CHECK(XInputGetKeystroke(XUSER_INDEX_ANY, 0, &key) == ERROR_EMPTY);
    press(79, 0, 0, 0, 0, 0, 0, 0);

    press(78, XINPUT_GAMEPAD_Y, 0, 0, 0, 0, 0, 0);
    HostFocus(2);
    CHECK(!XInputGetState(0, &now) && quiet(&now.Gamepad) && now.dwPacketNumber == first + 2);
    CHECK(XInputGetKeystroke(0, 0, &key) == ERROR_EMPTY); // Its unread KEYDOWN is gone.
    CHECK(!second.state(0, &other) && other.Gamepad.wButtons == XINPUT_GAMEPAD_Y);
    XInputEnable(FALSE); // The other launch does not notice.
    XInputEnable(TRUE);
    press(79, XINPUT_GAMEPAD_X, 0, 0, 0, 0, 0, 0);
    CHECK(!second.state(1, &other) && other.Gamepad.wButtons == XINPUT_GAMEPAD_X);
    CHECK(second.keystroke(0, 0, &key) == ERROR_EMPTY && !second.keystroke(XUSER_INDEX_ANY, 0, &key));
    CHECK(key.VirtualKey == VK_PAD_X && key.UserIndex == 1);
    CHECK(second.vibrate(1, &(XINPUT_VIBRATION){1, 1}) == ERROR_NOT_SUPPORTED && !second.capabilities(1, 1, &caps));

    HostRevoke(2);
    CHECK(second.state(0, &other) == ERROR_DEVICE_NOT_CONNECTED && second.state(1, &other) == ERROR_DEVICE_NOT_CONNECTED);
    CHECK(second.keystroke(XUSER_INDEX_ANY, 0, &key) == ERROR_DEVICE_NOT_CONNECTED);
    HostFocus(1);
    CHECK(!XInputGetState(0, &now) && now.Gamepad.wButtons == XINPUT_GAMEPAD_Y);
}

// A controller is attached throughout, so only the transport can be at fault.
static void testTransport(void)
{
    for (mode = Denied; mode <= Nonsense; ++mode) CHECK(nothing());
    mode = Phantom; // ERROR_EMPTY answers only a keystroke request.
    CHECK(XInputGetState(0, &now) == ERROR_DEVICE_NOT_CONNECTED && XInputGetKeystroke(0, 0, &key) == ERROR_EMPTY);
    mode = Working;
    CHECK(!XInputGetState(0, &now) && now.Gamepad.wButtons == XINPUT_GAMEPAD_Y);
}

void start(void)
{
    // The real system call, which neither Wine nor Linux knows
    testArguments();
    CHECK(nothing());
    XInputEnable(FALSE);
    XInputEnable(TRUE);

    const HMODULE copy = LoadLibraryA("second.dll");
    CHECK(copy);
    *(FARPROC *)&second.state = GetProcAddress(copy, (LPCSTR)2);
    *(FARPROC *)&second.vibrate = GetProcAddress(copy, (LPCSTR)3);
    *(FARPROC *)&second.capabilities = GetProcAddress(copy, (LPCSTR)4);
    *(FARPROC *)&second.enable = GetProcAddress(copy, (LPCSTR)5);
    *(FARPROC *)&second.keystroke = GetProcAddress(copy, (LPCSTR)8);
    CHECK(second.state && second.vibrate && second.capabilities && second.enable && second.keystroke);
    CHECK((void *)second.keystroke == (void *)GetProcAddress(copy, "XInputGetKeystroke"));
    CHECK((void *)second.state != (void *)XInputGetState);

    redirect(GetModuleHandleA("xinput1_3.dll"), (void *)answerFirst);
    redirect(copy, (void *)answerSecond);
    testPad();
    testKeystrokes();
    testEnable();
    testIsolation();
    testArguments();
    testTransport();
    CHECK(second.capabilities(0, 0, &caps) == ERROR_DEVICE_NOT_CONNECTED);
    second.enable(TRUE);
    HostGrant(2, 1);
    CHECK(!second.state(0, &now) && FreeLibrary(copy));
    CHECK(!XInputGetState(0, &now));
    CHECK(!violations);
    say("PASS: Win64 game on xinput1_3.dll and XInputProvider\n");
    ExitProcess(0);
}
