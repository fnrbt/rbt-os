// A waveOut application. Expected samples are computed here from the definition of the filter in
// double precision, sharing nothing with Wave.fs.
#include <math.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "host.h"
#include <windows.h>
#include <mmsystem.h>

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "consumer.c:%d: %s\n", __LINE__, #condition); \
        exit(1); \
    } \
} while (0)
#define OK(call) CHECK((call) == MMSYSERR_NOERROR)
// Wait for another thread. Bounded by real time, whatever host.skew is.
#define EVENTUALLY(condition) do { \
    int tries = 10000; \
    while (!(condition) && --tries) Sleep(1); \
    CHECK(tries); \
} while (0)

enum { MaxFrames = 20000, MaxHeaders = 512, Header = sizeof(WAVEHDR) };

// WAVEHDR is declared packed, so its type promises no alignment, but winmm accesses dwFlags
// atomically. Every header here is therefore declared with this alignment, which array elements keep.
#define ALIGNED_HEADER _Alignas(DWORD_PTR) WAVEHDR
_Static_assert(sizeof(WAVEHDR) % _Alignof(DWORD_PTR) == 0 &&
               offsetof(WAVEHDR, dwFlags) % _Alignof(DWORD) == 0, "aligned header flags");

static int16_t input[MaxFrames][2];
static ALIGNED_HEADER headers[MaxHeaders];

static WAVEFORMATEX pcm(DWORD rate)
{
    return (WAVEFORMATEX){WAVE_FORMAT_PCM, 2, rate, rate * 4, 4, 16, 0};
}

static HWAVEOUT open_stream(DWORD rate, DWORD_PTR target, DWORD_PTR instance, DWORD kind)
{
    WAVEFORMATEX format = pcm(rate);
    HWAVEOUT stream = NULL;
    OK(waveOutOpen(&stream, WAVE_MAPPER, &format, target, instance, kind));
    CHECK(stream);
    return stream;
}

static void write_header(HWAVEOUT stream, WAVEHDR *header, void *data, DWORD bytes)
{
    *header = (WAVEHDR){.lpData = data, .dwBufferLength = bytes};
    OK(waveOutPrepareHeader(stream, header, Header));
    OK(waveOutWrite(stream, header, Header));
}

static DWORD flags_of(WAVEHDR *header)
{
    uintptr_t address = (uintptr_t)header + offsetof(WAVEHDR, dwFlags);
    CHECK(address % _Alignof(DWORD) == 0);
    return __atomic_load_n((const DWORD *)address, __ATOMIC_ACQUIRE);
}

static bool is_done(WAVEHDR *header)
{
    return (flags_of(header) & (WHDR_DONE | WHDR_INQUEUE)) == WHDR_DONE;
}

static DWORD position(HWAVEOUT stream, UINT type)
{
    MMTIME time = {.wType = type};
    OK(waveOutGetPosition(stream, &time, sizeof(time)));
    CHECK(time.wType == type);
    return time.u.sample;
}

static void new_capture(void)
{
    host.bytes = 0;
    host.consumed = 0;
    host.submissions = 0;
}

static void check_released(void)
{
    CHECK(host.handles == 0 && host.modules == 0 && host.violations == 0);
}

// --- samples ----------------------------------------------------------------

static void make_noise(int frames, int amplitude)
{
    uint32_t state = 12345;
    for (int i = 0; i < frames; ++i)
        for (int channel = 0; channel < 2; ++channel) {
            state = state * 1664525 + 1013904223;
            input[i][channel] = (int16_t)((int)(state >> 16) % (2 * amplitude + 1) - amplitude);
        }
}

static double reference(int frames, long long output, int channel)
{
    double time = (double)(output * 147) / 160, sum = 0, weights = 0;
    int center = (int)(output * 147 / 160);
    for (int i = center - 15; i <= center + 16; ++i) {
        double x = i - time;
        double sinc = fabs(x) < 1e-12 ? 1 : sin(M_PI * x) / (M_PI * x);
        double weight = sinc * (0.42 + 0.5 * cos(M_PI * x / 16) + 0.08 * cos(M_PI * x / 8));
        weights += weight;
        if (i >= 0 && i < frames) sum += weight * input[i][channel];
    }
    return sum / weights;
}

static int check_output(DWORD rate, int frames, DWORD volume)
{
    int expected = rate == 48000 ? frames : (frames * 160 + 146) / 147, clipped = 0;
    CHECK(host.bytes == (unsigned)expected * 4);
    for (int i = 0; i < expected; ++i)
        for (int channel = 0; channel < 2; ++channel) {
            int16_t actual;
            memcpy(&actual, host.captured + i * 4 + channel * 2, 2);
            double value = rate == 48000 ? input[i][channel] : reference(frames, i, channel);
            value *= (channel ? volume >> 16 : volume & 0xffff) / 65535.0;
            if (value > 32767 || value < -32768) ++clipped;
            value = fmin(32767, fmax(-32768, value));
            if (fabs(actual - value) > (rate == 48000 && volume == 0xffffffff ? 0 : 1)) {
                fprintf(stderr, "rate %u volume %08x frame %d channel %d: %d, expected %f\n",
                        rate, volume, i, channel, actual, value);
                exit(1);
            }
        }
    return clipped;
}

// Play `frames` of input as one buffer, or split into irregular ones.
static void play(DWORD rate, int frames, bool split, DWORD volume)
{
    static const int sizes[] = {1, 7, 333, 0, 1024, 15, 16, 17, 2, 700};
    HANDLE event = CreateEventW(NULL, FALSE, FALSE, NULL);
    HWAVEOUT stream = open_stream(rate, (DWORD_PTR)event, 0, CALLBACK_EVENT);
    CHECK(WaitForSingleObject(event, 0) == WAIT_OBJECT_0); // WOM_OPEN
    new_capture();
    OK(waveOutSetVolume(stream, volume));
    OK(waveOutPause(stream));
    int count = 0;
    for (int at = 0; at < frames; ++count) {
        int size = split ? sizes[count % 10] : frames;
        if (size > frames - at) size = frames - at;
        CHECK(count < MaxHeaders);
        write_header(stream, &headers[count], input[at], (DWORD)size * 4);
        at += size;
    }
    OK(waveOutRestart(stream));
    while (!is_done(&headers[count - 1])) CHECK(WaitForSingleObject(event, 10000) == WAIT_OBJECT_0);
    CHECK(host.depth == 0 && host.consumed == host.bytes);
    CHECK(position(stream, TIME_SAMPLES) == (DWORD)frames);
    CHECK(position(stream, TIME_BYTES) == (DWORD)frames * 4);
    CHECK(position(stream, TIME_MS) == (DWORD)((uint64_t)frames * 1000 / rate));
    for (int i = 0; i < count; ++i) {
        CHECK(is_done(&headers[i]));
        OK(waveOutUnprepareHeader(stream, &headers[i], Header));
    }
    OK(waveOutSetVolume(stream, 0xffffffff));
    OK(waveOutClose(stream));
    CHECK(WaitForSingleObject(event, 0) == WAIT_OBJECT_0); // WOM_CLOSE
    CloseHandle(event);
    check_released();
}

static void test_samples(void)
{
    static uint8_t whole[HostCaptureBytes];
    make_noise(MaxFrames, 32767);
    input[0][0] = 32767, input[0][1] = -32768;
    play(48000, 5000, false, 0xffffffff);
    check_output(48000, 5000, 0xffffffff);
    play(48000, 5000, true, 0x40008000); // Right quarter, left half.
    check_output(48000, 5000, 0x40008000);
    play(48000, 100, false, 0x0000ffff); // Right silent.
    check_output(48000, 100, 0x0000ffff);

    // Full-scale noise overshoots between samples and must clip, not wrap.
    play(44100, MaxFrames, false, 0xffffffff);
    CHECK(check_output(44100, MaxFrames, 0xffffffff) > 0);
    unsigned bytes = host.bytes;
    memcpy(whole, host.captured, bytes);
    play(44100, MaxFrames, true, 0xffffffff);
    CHECK(host.bytes == bytes && !memcmp(whole, host.captured, bytes));
    play(44100, 3000, true, 0x7fff2000);
    check_output(44100, 3000, 0x7fff2000);

    for (int frames = 1; frames <= 40; ++frames) {
        play(44100, frames, false, 0xffffffff);
        check_output(44100, frames, 0xffffffff);
    }
    for (int i = 0; i < 2000; ++i) input[i][0] = 12345, input[i][1] = -23456;
    play(44100, 2000, false, 0xffffffff);
    for (unsigned i = 40; i < 2000; ++i) { // A constant stays exactly constant.
        int16_t frame[2];
        memcpy(frame, host.captured + i * 4, 4);
        CHECK(frame[0] == 12345 && frame[1] == -23456);
    }
}

// --- parameters and device ownership ----------------------------------------

static MMRESULT try_open(const WAVEFORMATEX *format, UINT id, DWORD_PTR target, DWORD flags)
{
    HWAVEOUT stream = NULL;
    MMRESULT result = waveOutOpen(&stream, id, format, target, 0, flags);
    if (result == MMSYSERR_NOERROR && !(flags & WAVE_FORMAT_QUERY)) OK(waveOutClose(stream));
    return result;
}

static void test_parameters(void)
{
    WAVEFORMATEX good = pcm(44100), bad;
    OK(try_open(&good, 0, 0, WAVE_FORMAT_QUERY));
    OK(waveOutOpen(NULL, 0, &good, 0, 0, WAVE_FORMAT_QUERY));
    CHECK(try_open(&good, 1, 0, 0) == MMSYSERR_BADDEVICEID);
    CHECK(try_open(NULL, 0, 0, 0) == MMSYSERR_INVALPARAM);
    CHECK(waveOutOpen(NULL, 0, &good, 0, 0, 0) == MMSYSERR_INVALPARAM);
    CHECK(try_open(&good, 0, 1, CALLBACK_WINDOW) == MMSYSERR_NOTSUPPORTED);
    CHECK(try_open(&good, 0, 0, CALLBACK_FUNCTION) == MMSYSERR_INVALPARAM);
    CHECK(try_open(&good, 0, 0, CALLBACK_EVENT) == MMSYSERR_INVALPARAM);
    CHECK(try_open(&good, 0, 0, WAVE_MAPPED) == MMSYSERR_INVALFLAG);
#define BAD(field, value) do { \
    bad = good; \
    bad.field = value; \
    CHECK(try_open(&bad, 0, 0, WAVE_FORMAT_QUERY) == WAVERR_BADFORMAT); \
} while (0)
    BAD(wFormatTag, 3);
    BAD(nChannels, 1);
    BAD(nSamplesPerSec, 22050);
    BAD(nAvgBytesPerSec, 1);
    BAD(nBlockAlign, 2);
    BAD(wBitsPerSample, 8);

    WAVEOUTCAPSA narrow;
    WAVEOUTCAPSW wide;
    CHECK(waveOutGetNumDevs() == 1);
    OK(waveOutGetDevCapsA(0, &narrow, sizeof(narrow)));
    OK(waveOutGetDevCapsW(WAVE_MAPPER, &wide, sizeof(wide)));
    CHECK(!strcmp(narrow.szPname, "RBT Wave") && !memcmp(wide.szPname, L"RBT Wave", sizeof(L"RBT Wave")));
    CHECK(narrow.dwFormats == 0x8800 && wide.wChannels == 2 && wide.dwSupport == 12);
    CHECK(waveOutGetDevCapsA(1, &narrow, sizeof(narrow)) == MMSYSERR_BADDEVICEID);

    HWAVEOUT stream = open_stream(48000, 0, 0, CALLBACK_NULL);
    ALIGNED_HEADER header = {.lpData = (char *)input, .dwBufferLength = 400};
    CHECK(waveOutWrite(stream, &header, Header) == WAVERR_UNPREPARED);
    CHECK(waveOutPrepareHeader(stream, &header, Header - 1) == MMSYSERR_INVALPARAM);
    OK(waveOutPrepareHeader(stream, &header, Header));
    header.dwBufferLength = 398;
    CHECK(waveOutWrite(stream, &header, Header) == MMSYSERR_INVALPARAM);
    header.dwBufferLength = 400;
    header.dwFlags |= WHDR_BEGINLOOP | WHDR_ENDLOOP;
    header.dwLoops = 2;
    CHECK(waveOutWrite(stream, &header, Header) == MMSYSERR_NOTSUPPORTED);
    CHECK(!(header.dwFlags & (WHDR_INQUEUE | WHDR_DONE)));
    MMTIME time = {.wType = TIME_SMPTE};
    OK(waveOutGetPosition(stream, &time, sizeof(time)));
    CHECK(time.wType == TIME_BYTES && time.u.cb == 0);
    OK(waveOutClose(stream));
    CHECK(waveOutClose(stream) == MMSYSERR_INVALHANDLE);
    CHECK(waveOutWrite(stream, &header, Header) == MMSYSERR_INVALHANDLE);
    HWAVEOUT next = open_stream(48000, 0, 0, CALLBACK_NULL);
    CHECK(waveOutReset(stream) == MMSYSERR_INVALHANDLE); // Stale.
    OK(waveOutClose(next));
    check_released();
}

static void test_isolation(void)
{
    WAVEFORMATEX format = pcm(48000);
    DWORD volume;
    host.granted = false;
    CHECK(waveOutGetNumDevs() == 0);
    CHECK(try_open(&format, 0, 0, WAVE_FORMAT_QUERY) == MMSYSERR_NODRIVER);
    CHECK(try_open(&format, 0, 0, 0) == MMSYSERR_NODRIVER);
    CHECK(waveOutGetVolume(NULL, &volume) == MMSYSERR_NODRIVER);
    host.granted = true;

    host.foreign = true;
    CHECK(try_open(&format, 0, 0, 0) == MMSYSERR_ALLOCATED);
    host.foreign = false;
    host.busyClaims = 5; // The previous owner's last period is still playing.
    OK(try_open(&format, 0, 0, 0));
    CHECK(host.busyClaims == 0);

    HWAVEOUT stream = open_stream(48000, 0, 0, CALLBACK_NULL);
    CHECK(try_open(&format, 0, 0, 0) == MMSYSERR_ALLOCATED);
    OK(try_open(&format, 0, 0, WAVE_FORMAT_QUERY));
    OK(waveOutClose(stream));
    check_released();

    // A lost stream leaves its periods at the device. The next owner is kept out until they have
    // been retired, and sees none of their completions.
    make_noise(8000, 20000);
    host.hold = true;
    stream = open_stream(48000, 0, 0, CALLBACK_NULL);
    write_header(stream, &headers[0], input, 5000 * 4);
    EVENTUALLY(host.depth == HostPeriods);
    host.skew += 5000;
    MMTIME time = {.wType = TIME_SAMPLES};
    EVENTUALLY(waveOutGetPosition(stream, &time, sizeof(time)) == MMSYSERR_NODRIVER);
    CHECK(waveOutReset(stream) == MMSYSERR_NODRIVER);
    OK(waveOutClose(stream));
    CHECK(try_open(&format, 0, 0, 0) == MMSYSERR_ALLOCATED && host.depth == HostPeriods);
    host.hold = false;
    play(48000, 100, false, 0xffffffff);
    check_output(48000, 100, 0xffffffff);
}

// --- queue, reset and time --------------------------------------------------

static DWORD reset_thread(LPVOID stream)
{
    OK(waveOutReset(stream));
    return 0;
}

static void test_backpressure(void)
{
    DWORD before = GetTickCount(), now = timeGetTime();
    CHECK(now - before < 1000);
    make_noise(8000, 20000);
    new_capture();
    host.hold = true;
    HWAVEOUT stream = open_stream(48000, 0, 0, CALLBACK_NULL);
    OK(waveOutPause(stream)); // So that the first period sees the whole queue.
    for (int i = 0; i < 8; ++i) write_header(stream, &headers[i], input[i * 1000], 4000);
    OK(waveOutRestart(stream));
    EVENTUALLY(host.depth == 4);

    // The device is given four periods. Neither real nor apparent time completes anything.
    host.skew += 1000;
    Sleep(50);
    CHECK(host.submissions == 4 && host.depth == 4 && host.bytes == 4 * 4096 && host.consumed == 0);
    CHECK(position(stream, TIME_SAMPLES) == 0);
    for (int i = 0; i < 8; ++i) CHECK((flags_of(&headers[i]) & (WHDR_INQUEUE | WHDR_DONE)) == WHDR_INQUEUE);
    CHECK(waveOutWrite(stream, &headers[7], Header) == WAVERR_STILLPLAYING);
    CHECK(waveOutUnprepareHeader(stream, &headers[0], Header) == WAVERR_STILLPLAYING);
    CHECK(waveOutClose(stream) == WAVERR_STILLPLAYING);

    // Each completion moves the position by that period alone, returns the headers that end in it,
    // and makes room for one more.
    for (int i = 1; i <= 2; ++i) {
        host.step = 1;
        EVENTUALLY(host.submissions == 4u + i);
        Sleep(20);
        CHECK(host.submissions == 4u + i && host.depth == 4 && host.consumed == i * 4096u);
        CHECK(position(stream, TIME_SAMPLES) == i * 1024u);
        for (int j = 0; j < 8; ++j) CHECK(is_done(&headers[j]) == (j < i));
    }

    // Pause submits nothing more, but what the device has accepted still plays.
    OK(waveOutPause(stream));
    host.step = 1;
    EVENTUALLY(position(stream, TIME_SAMPLES) == 3 * 1024);
    Sleep(20);
    CHECK(host.submissions == 6 && host.depth == 3);
    host.step = 3;
    EVENTUALLY(is_done(&headers[5]));
    Sleep(20);
    CHECK(host.submissions == 6 && host.depth == 0 && host.consumed == 6 * 4096);
    CHECK(position(stream, TIME_SAMPLES) == 6 * 1024 && !is_done(&headers[6]));
    OK(waveOutRestart(stream));
    EVENTUALLY(host.depth == 2);
    CHECK(host.submissions == 8 && host.bytes == 32000 && !memcmp(host.captured, input, 32000));

    // New headers are submitted while others are outstanding, until the device's queue is full.
    write_header(stream, &headers[0], input, 400);
    EVENTUALLY(host.submissions == 9);
    write_header(stream, &headers[1], input, 400);
    EVENTUALLY(host.submissions == 10);
    for (int i = 2; i < 6; ++i) write_header(stream, &headers[i], input, 400);
    Sleep(20);
    CHECK(host.submissions == 10 && host.depth == 4 && host.bytes == 32800);
    CHECK(position(stream, TIME_SAMPLES) == 6 * 1024);

    // Reset waits for every submitted period, then returns everything without submitting more.
    HANDLE thread = CreateThread(NULL, 0, reset_thread, stream, 0, NULL);
    CHECK(WaitForSingleObject(thread, 50) == WAIT_TIMEOUT);
    host.step = 1;
    EVENTUALLY(host.depth == 3);
    CHECK(WaitForSingleObject(thread, 50) == WAIT_TIMEOUT);
    CHECK(host.submissions == 10 && host.depth == 3);
    host.hold = false;
    CHECK(WaitForSingleObject(thread, 10000) == WAIT_OBJECT_0);
    CloseHandle(thread);
    CHECK(host.submissions == 10 && host.depth == 0 && host.consumed == host.bytes);
    CHECK(position(stream, TIME_SAMPLES) == 0);
    for (int i = 0; i < 8; ++i) CHECK(is_done(&headers[i]));

    // Pause holds back new periods. Reset ends it, and the stream restarts from zero.
    new_capture();
    OK(waveOutPause(stream));
    write_header(stream, &headers[0], input, 400);
    Sleep(20);
    CHECK(host.submissions == 0);
    OK(waveOutReset(stream));
    CHECK(is_done(&headers[0]) && host.submissions == 0);
    write_header(stream, &headers[0], input, 400);
    EVENTUALLY(is_done(&headers[0]));
    CHECK(host.bytes == 400 && !memcmp(host.captured, input, 400));
    CHECK(position(stream, TIME_SAMPLES) == 100);
    OK(waveOutClose(stream));
    check_released();
}

// --- failures ---------------------------------------------------------------

static void check_lost(atomic_bool *fault, unsigned skew, unsigned submissions)
{
    HWAVEOUT stream = open_stream(44100, 0, 0, CALLBACK_NULL);
    new_capture();
    *fault = true;
    OK(waveOutPause(stream)); // Or the stream may be lost before the second header.
    write_header(stream, &headers[0], input, 8000);
    write_header(stream, &headers[1], input, 8000);
    OK(waveOutRestart(stream));
    if (skew) {
        EVENTUALLY(host.submissions == submissions);
        host.skew += skew;
    }
    MMTIME time = {.wType = TIME_SAMPLES};
    EVENTUALLY(waveOutGetPosition(stream, &time, sizeof(time)) == MMSYSERR_NODRIVER);
    CHECK(!(flags_of(&headers[0]) & WHDR_DONE) && !(flags_of(&headers[1]) & WHDR_DONE));
    ALIGNED_HEADER extra = {.lpData = (char *)input, .dwBufferLength = 4};
    OK(waveOutPrepareHeader(stream, &extra, Header));
    CHECK(waveOutWrite(stream, &extra, Header) == MMSYSERR_NODRIVER);
    CHECK(waveOutRestart(stream) == MMSYSERR_NODRIVER);
    CHECK(waveOutReset(stream) == MMSYSERR_NODRIVER);
    CHECK(is_done(&headers[0]) && is_done(&headers[1]));
    CHECK(host.submissions == submissions);
    OK(waveOutUnprepareHeader(stream, &headers[0], Header));
    *fault = false;
    OK(waveOutClose(stream));
    check_released();
}

// Fail with periods outstanding, after the first has been consumed. Without a fault, the endpoint
// just stops answering.
static void check_lost_later(atomic_bool *fault)
{
    HWAVEOUT stream = open_stream(48000, 0, 0, CALLBACK_NULL);
    new_capture();
    host.hold = true; // Not before the claim, which retires what a lost stream left.
    OK(waveOutPause(stream));
    for (int i = 0; i < 6; ++i) write_header(stream, &headers[i], input[i * 1024], 4096);
    OK(waveOutRestart(stream));
    EVENTUALLY(host.depth == 4);
    if (!fault) host.skew += 1500;
    if (fault == &host.failSubmit) *fault = true; // Hits the refill.
    host.step = 1;
    EVENTUALLY(is_done(&headers[0]));
    if (!fault) {
        // Each period has the whole timeout from when its predecessor was consumed.
        host.skew += 1500;
        Sleep(20);
        CHECK(position(stream, TIME_SAMPLES) == 1024);
        host.skew += 1500;
    } else if (!*fault) {
        CHECK(position(stream, TIME_SAMPLES) == 1024);
        *fault = true;
    }
    MMTIME time = {.wType = TIME_SAMPLES};
    EVENTUALLY(waveOutGetPosition(stream, &time, sizeof(time)) == MMSYSERR_NODRIVER);
    for (int i = 1; i < 6; ++i) CHECK((flags_of(&headers[i]) & (WHDR_INQUEUE | WHDR_DONE)) == WHDR_INQUEUE);
    unsigned submissions = host.submissions;
    CHECK(waveOutReset(stream) == MMSYSERR_NODRIVER);
    for (int i = 0; i < 6; ++i) CHECK(is_done(&headers[i]));
    CHECK(host.submissions == submissions && host.consumed == 4096);
    if (fault) *fault = false;
    host.hold = false;
    OK(waveOutClose(stream));
    check_released();
}

static DWORD lost_reset_thread(LPVOID stream)
{
    CHECK(waveOutReset(stream) == MMSYSERR_NODRIVER);
    return 0;
}

// The endpoint fails while a reset waits for it. The reset still returns every header.
static void check_lost_reset(void)
{
    HWAVEOUT stream = open_stream(48000, 0, 0, CALLBACK_NULL);
    new_capture();
    host.hold = true;
    OK(waveOutPause(stream));
    for (int i = 0; i < 6; ++i) write_header(stream, &headers[i], input[i * 1024], 4096);
    OK(waveOutRestart(stream));
    EVENTUALLY(host.depth == 4);
    HANDLE thread = CreateThread(NULL, 0, lost_reset_thread, stream, 0, NULL);
    CHECK(WaitForSingleObject(thread, 50) == WAIT_TIMEOUT);
    host.skew += 5000;
    CHECK(WaitForSingleObject(thread, 10000) == WAIT_OBJECT_0);
    CloseHandle(thread);
    for (int i = 0; i < 6; ++i) CHECK(is_done(&headers[i]));
    CHECK(host.submissions == 4 && host.consumed == 0);
    host.hold = false;
    OK(waveOutClose(stream));
    check_released();
}

static void test_failures(void)
{
    check_lost(&host.failSubmit, 0, 0);
    check_lost(&host.failPoll, 0, 4); // The device's queue is filled before the first poll.
    check_lost(&host.shortCount, 0, 4);
    check_lost(&host.hold, 5000, 4); // An endpoint that never answers.
    check_lost_later(&host.failSubmit);
    check_lost_later(&host.failPoll);
    check_lost_later(NULL);
    check_lost_reset();
    play(48000, 100, false, 0xffffffff); // A new stream works.
}

// --- callbacks --------------------------------------------------------------

struct Log {
    HWAVEOUT stream;
    atomic_int opened, done, closed;
    int refills;
    bool inside;           // A WOM_DONE callback is running.
    bool reset;            // Reset from the next WOM_DONE,
    MMRESULT resetResult;  // which returns this.
    DWORD_PTR rewrite;     // If not zero, then write that header again under this number.
    atomic_bool resetting;
    bool close; // Try to close from WOM_DONE. Only while no other thread is closing.
};

static void callback(HDRVR handle, UINT message, DWORD_PTR instance, DWORD_PTR parameter, DWORD_PTR unused)
{
    struct Log *log = (struct Log *)instance;
    CHECK(host_lock_depth() == 0 && unused == 0);
    if (message == WOM_OPEN) {
        CHECK(!log->opened++);
    } else if (message == WOM_CLOSE) {
        CHECK(!log->closed++);
    } else {
        WAVEHDR *header = (WAVEHDR *)parameter;
        CHECK(message == WOM_DONE && log->opened == 1 && !log->closed && (HWAVEOUT)handle == log->stream);
        CHECK(is_done(header) && header->dwUser == (DWORD_PTR)log->done); // In order.
        CHECK(!log->inside); // Not from within a reset.
        log->inside = true;
        if (log->close) CHECK(waveOutClose(log->stream) == MMSYSERR_HANDLEBUSY);
        if (log->reset) {
            unsigned submissions = host.submissions;
            log->reset = false;
            log->resetting = true;
            CHECK(waveOutReset(log->stream) == log->resetResult);
            log->resetting = false;
            CHECK(host.submissions == submissions);
            if (log->resetResult == MMSYSERR_NOERROR) {
                CHECK(host.depth == 0 && host.consumed == host.bytes);
                CHECK(position(log->stream, TIME_SAMPLES) == 0);
            }
            if (log->rewrite) {
                header->dwUser = log->rewrite;
                OK(waveOutWrite(log->stream, header, Header));
            }
        } else if (log->refills) {
            --log->refills;
            header->dwUser += 2;
            OK(waveOutWrite(log->stream, header, Header));
        }
        log->inside = false;
        ++log->done;
    }
}

static void write_numbered(struct Log *log, int count)
{
    OK(waveOutPause(log->stream));
    for (int i = 0; i < count; ++i) {
        headers[i] = (WAVEHDR){.lpData = (char *)input[i * 500], .dwBufferLength = 2000, .dwUser = (DWORD_PTR)i};
        OK(waveOutPrepareHeader(log->stream, &headers[i], Header));
        OK(waveOutWrite(log->stream, &headers[i], Header));
    }
    OK(waveOutRestart(log->stream));
}

// The first callback resets with three periods at the device and more headers queued. The endpoint
// then either plays those periods, after which the callback writes one more header, or fails.
static void check_callback_reset(bool lose)
{
    struct Log log = {
        .reset = true, .resetResult = lose ? MMSYSERR_NODRIVER : MMSYSERR_NOERROR, .rewrite = lose ? 0 : 10,
    };
    make_noise(8000, 20000);
    log.stream = open_stream(48000, (DWORD_PTR)callback, (DWORD_PTR)&log, CALLBACK_FUNCTION);
    new_capture();
    host.hold = true;
    write_numbered(&log, 10);
    EVENTUALLY(host.depth == 4);
    CHECK(log.done == 0 && !log.resetting);
    host.step = 1; // Ends the first two headers.
    EVENTUALLY(log.resetting);
    Sleep(20);
    CHECK(log.resetting && log.done == 0 && host.depth == 3 && host.submissions == 4);
    for (int i = 1; i < 10; ++i) CHECK(!is_done(&headers[i]));
    if (lose) host.skew += 5000;
    else host.hold = false;

    EVENTUALLY(log.done == (lose ? 10 : 11));
    if (lose) {
        MMTIME time = {.wType = TIME_SAMPLES};
        CHECK(waveOutGetPosition(log.stream, &time, sizeof(time)) == MMSYSERR_NODRIVER);
        CHECK(host.submissions == 4 && host.consumed == 4096);
    } else { // Only the new header has been played since.
        CHECK(position(log.stream, TIME_SAMPLES) == 500);
        CHECK(host.submissions == 5 && host.bytes == 4 * 4096 + 2000 && host.consumed == host.bytes);
        CHECK(!memcmp(host.captured + 4 * 4096, input, 2000));
    }
    for (int i = 0; i < 10; ++i) CHECK(is_done(&headers[i]));
    host.hold = false;
    OK(waveOutClose(log.stream));
    CHECK(log.closed == 1);
    check_released();
}

static void test_callbacks(void)
{
    struct Log log = {.refills = 10, .close = true};
    log.stream = open_stream(44100, (DWORD_PTR)callback, (DWORD_PTR)&log, CALLBACK_FUNCTION);
    CHECK(log.opened == 1);
    write_numbered(&log, 2);
    EVENTUALLY(log.done == 12);
    CHECK(position(log.stream, TIME_SAMPLES) == 6000);
    OK(waveOutReset(log.stream));
    OK(waveOutClose(log.stream));
    CHECK(log.closed == 1 && log.done == 12);

    log = (struct Log){.reset = true, .close = true}; // The first callback resets the rest.
    log.stream = open_stream(44100, (DWORD_PTR)callback, (DWORD_PTR)&log, CALLBACK_FUNCTION);
    write_numbered(&log, 6);
    EVENTUALLY(log.done == 6);
    CHECK(position(log.stream, TIME_SAMPLES) == 0);
    OK(waveOutClose(log.stream));
    CHECK(log.closed == 1);
    check_released();

    check_callback_reset(false);
    check_callback_reset(true);
}

// --- races ------------------------------------------------------------------

static atomic_bool stop;

static DWORD writer_thread(LPVOID argument)
{
    HWAVEOUT stream = argument;
    static ALIGNED_HEADER own[4];
    for (int i = 0; i < 4; ++i) write_header(stream, &own[i], input, 1000);
    for (int i = 0; !stop; ++i) {
        WAVEHDR *header = &own[i % 4];
        if (is_done(header)) OK(waveOutWrite(stream, header, Header));
        position(stream, TIME_SAMPLES);
        if (i % 7 == 0) OK(waveOutPause(stream));
        OK(waveOutRestart(stream));
        Sleep(0); // The host's mutex is unfair; let the worker in.
    }
    return 0;
}

static void test_races(void)
{
    new_capture();
    HWAVEOUT stream = open_stream(44100, 0, 0, CALLBACK_NULL);
    HANDLE thread = CreateThread(NULL, 0, writer_thread, stream, 0, NULL);
    for (int i = 0; i < 200; ++i) {
        OK(waveOutReset(stream));
        new_capture(); // The writer's wakes also hasten the polls, so this could outgrow the capture.
    }
    stop = true;
    CHECK(WaitForSingleObject(thread, 10000) == WAIT_OBJECT_0);
    CloseHandle(thread);
    OK(waveOutReset(stream));
    OK(waveOutClose(stream));
    check_released();

    // Close as soon as the last header is seen done, while the worker may still be reporting it.
    for (int i = 0; i < 200; ++i) {
        struct Log log = {0};
        new_capture();
        log.stream = open_stream(48000, (DWORD_PTR)callback, (DWORD_PTR)&log, CALLBACK_FUNCTION);
        write_header(log.stream, &headers[0], input, 40);
        while (!is_done(&headers[0])) sched_yield();
        OK(waveOutClose(log.stream));
        CHECK(log.done == 1 && log.closed == 1);
        check_released();
    }
}

int main(void)
{
    CHECK(DllMain(NULL, DLL_PROCESS_ATTACH, NULL));
#define RUN(test) (test(), puts("PASS " #test))
    RUN(test_parameters);
    RUN(test_isolation);
    RUN(test_samples);
    RUN(test_backpressure);
    RUN(test_failures);
    RUN(test_callbacks);
    RUN(test_races);
    CHECK(DllMain(NULL, DLL_PROCESS_DETACH, NULL));
}
