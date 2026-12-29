// Exports of xinput1_3.dll. Each one lends Xinput.fs, which implements the API, a stack frame for
// one request to the launch's controller service and its reply. Nothing outlives a call.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <xinput.h>
#include <stddef.h>
#include <stdint.h>

typedef DWORD Frame[5];
_Static_assert(sizeof(Frame) == 20, "wire");
_Static_assert(sizeof(XINPUT_STATE) == 16 && sizeof(XINPUT_CAPABILITIES) == 20 && sizeof(XINPUT_KEYSTROKE) == 8 &&
               offsetof(XINPUT_CAPABILITIES, Vibration) == 16 && sizeof(XINPUT_VIBRATION) == 4, "Xinput.fs layout");

#define P(pointer) ((int64_t)(intptr_t)(pointer))
DWORD WINAPI XinputState(int64_t index, int64_t out, int64_t frame);
DWORD WINAPI XinputCapabilities(int64_t index, int64_t flags, int64_t out, int64_t frame);
DWORD WINAPI XinputVibrate(int64_t index, int64_t speeds, int64_t frame);
DWORD WINAPI XinputKeystroke(int64_t index, int64_t out, int64_t frame);
DWORD WINAPI XinputEnable(int64_t enable, int64_t frame);

DWORD WINAPI XInputGetState(DWORD index, XINPUT_STATE *state)
{
    Frame frame;
    return XinputState(index, P(state), P(frame));
}

DWORD WINAPI XInputGetCapabilities(DWORD index, DWORD flags, XINPUT_CAPABILITIES *capabilities)
{
    Frame frame;
    return XinputCapabilities(index, flags, P(capabilities), P(frame));
}

DWORD WINAPI XInputSetState(DWORD index, XINPUT_VIBRATION *vibration)
{
    Frame frame;
    return XinputVibrate(index, P(vibration), P(frame));
}

DWORD WINAPI XInputGetKeystroke(DWORD index, DWORD, XINPUT_KEYSTROKE *keystroke)
{
    Frame frame;
    return XinputKeystroke(index, P(keystroke), P(frame));
}

void WINAPI XInputEnable(BOOL enable)
{
    Frame frame;
    XinputEnable(!!enable, P(frame));
}
