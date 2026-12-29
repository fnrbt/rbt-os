// route.c on RBT's own dsound and winmm objects, over the device of ../../wave/tests/host.
//
// The device is held and consumes one period per step, so every position that the client reads is
// compared with exactly what was consumed, and what was captured with the signal itself.
#include "bridge.h"
#include "route.h"

#define host (*bridge->host)
#define CHECK(condition) do { if (!(condition)) endpoint_fail(__LINE__, "in route-native.c: " #condition); } while (0)
// Wait for another thread. The bound only ends a test that has failed.
#define EVENTUALLY(condition) do { \
    int tries = 10000; \
    while (!(condition) && --tries) Sleep(1); \
    CHECK(tries); \
} while (0)

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID);     // dsound.dll's
BOOL WINAPI WaveDllMain(HINSTANCE, DWORD, LPVOID); // winmm.dll's

enum {
    FrameBytes = 4, PeriodBytes = 1024 * FrameBytes, QueueBytes = HostPeriods * PeriodBytes,
    // Of 32767, at 44100 Hz. Linear interpolation of 1 kHz at the signal's peak of 8000 is off by up
    // to 8000 / 8 * (2 pi 1000 / 44100) ^ 2 = 20.3, and there is rounding. At 48000 Hz nothing is.
    Tolerance = 24,
};

enum Contract endpoint_contract = Rbt;

HWND endpoint_window(void) { return (HWND)0x100; } // dsound.c only requires that there is one.
void endpoint_line(const char *text) { bridge->pass(text); }

void endpoint_fail(int line, const char *text)
{
    bridge->fail(line, text); // Ends the process.
    __builtin_trap();
}

void endpoint_arm(void)
{
    CHECK(host.depth == 0 && host.step == 0);
    host.bytes = 0;
    host.consumed = 0;
    host.submissions = 0;
    bridge->hold();
}

// Every signal is longer than the queue. Submitting it must not count as playing it.
void endpoint_started(void)
{
    EVENTUALLY(host.depth == HostPeriods && host.bytes == QueueBytes);
    CHECK(host.consumed == 0 && host.submissions == HostPeriods);
}

void endpoint_step(void)
{
    const unsigned consumed = host.consumed;
    CHECK(host.hold && host.step == 0);
    host.step = 1;
    EVENTUALLY(host.consumed != consumed);
    CHECK(host.step == 0);
}

void endpoint_position(const struct Route *route, DWORD frames)
{
    CHECK(frames == (DWORD)((uint64_t)(host.consumed / FrameBytes) * route->rate / RouteRate));
}

static int captured(DWORD frame, DWORD channel)
{
    const uint8_t *at = host.captured + frame * FrameBytes + channel * 2;
    return (int16_t)(at[0] | at[1] << 8);
}

void endpoint_finish(const struct Route *route, struct Line *report)
{
    // DirectSound submits whole periods, waveOut only what there is.
    const DWORD signal = RouteFrames * FrameBytes;
    const DWORD bytes = route->wave ? signal : (signal + PeriodBytes - 1) / PeriodBytes * PeriodBytes;
    CHECK(host.depth == 0 && host.bytes == bytes && host.consumed == bytes);

    const int tolerance = route->rate == RouteRate ? 0 : Tolerance;
    int worst = 0, peak = 0;
    for (DWORD i = 0; i < bytes / FrameBytes; ++i)
        for (DWORD channel = 0; channel < 2; ++channel) {
            const int got = captured(i, channel);
            const int expected = i < RouteFrames ? route_sample(RouteRate, i, route->channels == 1 ? 0 : channel) : 0;
            const int error = got < expected ? expected - got : got - expected;
            if (error > worst) worst = error;
            if (got > peak) peak = got;
            CHECK(error <= (i < RouteFrames ? tolerance : 0));
        }
    CHECK(peak > 7000);
    host.hold = false;

    put(report, ", captured with largest error ");
    put_number(report, (DWORD)worst);
}

static void check_released(void)
{
    EVENTUALLY(host.handles == 0 && host.modules == 0 && *bridge->blocks == 0);
    CHECK(host.violations == 0 && host.depth == 0);
}

int WINAPI TestMain(const struct Bridge *given)
{
    const HINSTANCE instance = (HINSTANCE)0x10000;
    bridge = given;
    CHECK(bridge->hostBytes == sizeof(struct Host));
    CHECK(WaveDllMain(instance, DLL_PROCESS_ATTACH, NULL));
    CHECK(DllMain(instance, DLL_PROCESS_ATTACH, NULL));

    host.granted = false;
    route_denied(NoDriver);
    check_released();
    host.granted = true;
    host.foreign = true; // Another process plays.
    route_denied(InUse);
    check_released();
    host.foreign = false;
    route_play();
    check_released();

    CHECK(DllMain(instance, DLL_PROCESS_DETACH, NULL));
    CHECK(WaveDllMain(instance, DLL_PROCESS_DETACH, NULL));
    bridge->pass("route: everything released");
    return 0;
}
