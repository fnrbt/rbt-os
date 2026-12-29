// Guest probe of xinput1_3.dll for a launch without a controller: either no per-launch NT resource
// service grant, or no physical pad. Prints one marker through DbgPrint and exits with 0 only if
// all is well.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <xinput.h>

__declspec(dllimport) ULONG __cdecl DbgPrint(const char *format, ...);

enum {
    Disconnected = ERROR_DEVICE_NOT_CONNECTED, // 1167
    Invalid = ERROR_BAD_ARGUMENTS,             // 160, for a bad player index or a null pointer
};

static _Noreturn void fail(int line, const char *what, DWORD player, DWORD got, DWORD want)
{
    DbgPrint("[XINPUT] disconnected FAIL probe.c:%d: %s player=%lu got=%lu want=%lu\n", line, what, player, got, want);
    ExitProcess(1);
}

#define EXPECT(call, player, want) do { \
    const DWORD got_ = (call); \
    if (got_ != (DWORD)(want)) fail(__LINE__, #call, (player), got_, (want)); \
} while (0)

struct Api {
    __typeof__(&XInputGetState) getState;
    __typeof__(&XInputSetState) setState;
    __typeof__(&XInputGetCapabilities) getCapabilities;
    __typeof__(&XInputEnable) enable;
    __typeof__(&XInputGetKeystroke) getKeystroke;
};

// The export must be the same function by ordinal and by name.
static FARPROC resolve(HMODULE dll, WORD ordinal, const char *name)
{
    const FARPROC byOrdinal = GetProcAddress(dll, MAKEINTRESOURCEA(ordinal));
    const FARPROC byName = GetProcAddress(dll, name);
    if (!byOrdinal || byOrdinal != byName) {
        DbgPrint("[XINPUT] disconnected FAIL %s: @%u=%p name=%p\n", name, (unsigned)ordinal,
                 (void *)byOrdinal, (void *)byName);
        ExitProcess(1);
    }
    return byOrdinal;
}

static void checkDisconnected(const struct Api *api)
{
    for (DWORD player = 0; player < XUSER_MAX_COUNT; player++) {
        XINPUT_STATE state = {0};
        XINPUT_CAPABILITIES capabilities = {0};
        XINPUT_VIBRATION off = {0}, on = {0xffff, 0xffff};
        XINPUT_KEYSTROKE keystroke = {0};
        EXPECT(api->getState(player, &state), player, Disconnected);
        EXPECT(api->getCapabilities(player, 0, &capabilities), player, Disconnected);
        EXPECT(api->getCapabilities(player, XINPUT_FLAG_GAMEPAD, &capabilities), player, Disconnected);
        EXPECT(api->setState(player, &on), player, Disconnected);
        EXPECT(api->setState(player, &off), player, Disconnected);
        EXPECT(api->getKeystroke(player, 0, &keystroke), player, Disconnected);
    }
}

// One bad argument at a time. XUSER_INDEX_ANY is left out: XInputGetKeystroke accepts it.
static void checkInvalid(const struct Api *api)
{
    static const DWORD players[] = {XUSER_MAX_COUNT, XUSER_MAX_COUNT + 1, 0x100, 0x80000000, 0xffffffff};
    for (unsigned i = 0; i < ARRAYSIZE(players); i++) {
        const DWORD player = players[i];
        XINPUT_STATE state = {0};
        XINPUT_CAPABILITIES capabilities = {0};
        XINPUT_VIBRATION off = {0};
        XINPUT_KEYSTROKE keystroke = {0};
        EXPECT(api->getState(player, &state), player, Invalid);
        EXPECT(api->getCapabilities(player, XINPUT_FLAG_GAMEPAD, &capabilities), player, Invalid);
        EXPECT(api->setState(player, &off), player, Invalid);
        EXPECT(api->getKeystroke(player, 0, &keystroke), player, Invalid);
    }
    for (DWORD player = 0; player < XUSER_MAX_COUNT; player++) {
        EXPECT(api->getState(player, NULL), player, Invalid);
        EXPECT(api->getCapabilities(player, XINPUT_FLAG_GAMEPAD, NULL), player, Invalid);
        EXPECT(api->setState(player, NULL), player, Invalid);
        EXPECT(api->getKeystroke(player, 0, NULL), player, Invalid);
    }
}

static void check(const struct Api *api)
{
    checkDisconnected(api);
    checkInvalid(api);
    static const BOOL toggles[] = {FALSE, TRUE, FALSE, FALSE, TRUE, TRUE};
    for (unsigned i = 0; i < ARRAYSIZE(toggles); i++) {
        api->enable(toggles[i]);
        checkDisconnected(api);
    }
    checkInvalid(api);
}

_Noreturn void WINAPI ProbeMain(void)
{
    const struct Api named = {XInputGetState, XInputSetState, XInputGetCapabilities, XInputEnable, XInputGetKeystroke};
    check(&named);

    const HMODULE dll = GetModuleHandleW(L"xinput1_3.dll");
    if (!dll) {
        DbgPrint("[XINPUT] disconnected FAIL xinput1_3.dll is not loaded under that name\n");
        ExitProcess(1);
    }
#define RESOLVE(ordinal, name) ((__typeof__(&name))(void *)resolve(dll, ordinal, #name))
    const struct Api ordinals = {
        .getState = RESOLVE(2, XInputGetState),
        .setState = RESOLVE(3, XInputSetState),
        .getCapabilities = RESOLVE(4, XInputGetCapabilities),
        .enable = RESOLVE(5, XInputEnable),
        .getKeystroke = RESOLVE(8, XInputGetKeystroke),
    };
    check(&ordinals);

    DbgPrint("[XINPUT] disconnected PASS\n");
    ExitProcess(0);
}
