// A synthetic client that can play through DirectSound or waveOut, from the public SDK headers alone.
// route.sh links one object of this file into a Win64 PE for Wine and into the native test image.
//
// It models no actual program: the order of its attempts and its formats are only what these tests
// need. The tables have the exact results of both endpoints, RBT's DLLs and the pinned Wine, and any
// other result fails on either. Where the two are known to differ, Wine's run prints a line
// "KNOWN name: ..."; route.sh requires exactly the names it lists.
#include "route.h"
#include <stddef.h>
#include <stdint.h>
#include <mmsystem.h>
#include <mmreg.h>
#include <dsound.h>

#ifndef WAVE_FORMAT_48S16
#define WAVE_FORMAT_48S16 0x00008000
#endif

#define CALL(object, method, ...) (object)->lpVtbl->method((object), ##__VA_ARGS__)
#define REQUIRE(condition, value) do { if (!(condition)) broken(__LINE__, #condition, (DWORD)(value)); } while (0)

enum { BoundMs = 10000, MaxAttempts = 3, MaxFrameBytes = 8 };

enum Backend { None, Sound, Wave };

struct Shape {
    WORD tag, channels, bits;
    BOOL extensible;
    DWORD rate;
};

struct Attempt {
    enum Backend backend;
    struct Shape shape;
    DWORD flags;             // DSBCAPS_*
    DWORD result[Contracts]; // An HRESULT or MMRESULT
    const char *known;       // Names the difference, if the results differ.
    // After DirectSound refused: of opening the next attempt before the DirectSound device is released.
    DWORD early[Contracts];
};

struct Case {
    const char *name;
    BOOL denied;  // DirectSound must refuse the device itself, not the buffer.
    UINT devices; // If denied: waveOutGetNumDevs
    struct Attempt attempts[MaxAttempts]; // Up to the first None
};

#define PCM(count, width, hertz) {.tag = WAVE_FORMAT_PCM, .channels = count, .bits = width, .rate = hertz}
#define FLOAT(count, hertz) {.tag = WAVE_FORMAT_IEEE_FLOAT, .channels = count, .bits = 32, .rate = hertz}
#define RESULTS(rbt, wine) {[Rbt] = (DWORD)(rbt), [Wine] = (DWORD)(wine)}
// No call returns this. It stands where an endpoint has already opened something, or never runs.
#define UNREACHED 0xffffffffu

// Without .result, both endpoints must open it.
static const struct Case cases[] = {
    {.name = "sound-s16-48000", .attempts = {{.backend = Sound, .shape = PCM(2, 16, 48000)}}},
    {.name = "sound-s16-44100", .attempts = {{.backend = Sound, .shape = PCM(2, 16, 44100)}}},
    {.name = "sound-s16-mono", .attempts = {{.backend = Sound, .shape = PCM(1, 16, 48000)}}},
    {.name = "sound-float", .attempts = {{.backend = Sound, .shape = FLOAT(2, 48000)}}},
    {.name = "sound-s16-extensible", .attempts = {
        {.backend = Sound, .shape = {WAVE_FORMAT_PCM, 2, 16, TRUE, 48000}}}},
    {.name = "sound-float-extensible", .attempts = {
        {.backend = Sound, .shape = {WAVE_FORMAT_IEEE_FLOAT, 2, 32, TRUE, 48000}}}},
    {.name = "wave-s16-48000", .attempts = {{.backend = Wave, .shape = PCM(2, 16, 48000)}}},
    {.name = "wave-s16-44100", .attempts = {{.backend = Wave, .shape = PCM(2, 16, 44100)}}},
    // DirectSound refuses a feature, or a format. waveOut is tried after its device is released.
    {.name = "fallback-feature", .attempts = {
        {.backend = Sound, .shape = PCM(2, 16, 48000), .flags = DSBCAPS_LOCHARDWARE,
         .result = RESULTS(DSERR_UNSUPPORTED, DSERR_UNSUPPORTED),
         .early = RESULTS(MMSYSERR_ALLOCATED, MMSYSERR_NOERROR)},
        {.backend = Wave, .shape = PCM(2, 16, 48000)}}},
    // Wine plays 24-bit buffers, so there these two never get to waveOut.
    {.name = "fallback-format", .attempts = {
        {.backend = Sound, .shape = PCM(2, 24, 48000), .result = RESULTS(DSERR_BADFORMAT, DS_OK),
         .known = "sound-24-bit", .early = RESULTS(MMSYSERR_ALLOCATED, UNREACHED)},
        {.backend = Wave, .shape = PCM(2, 16, 44100), .result = RESULTS(MMSYSERR_NOERROR, UNREACHED)}}},
    {.name = "unsupported-format", .attempts = {
        {.backend = Sound, .shape = PCM(2, 24, 48000), .result = RESULTS(DSERR_BADFORMAT, DS_OK),
         .known = "sound-24-bit", .early = RESULTS(WAVERR_BADFORMAT, UNREACHED)},
        {.backend = Wave, .shape = PCM(2, 24, 48000), .result = RESULTS(WAVERR_BADFORMAT, UNREACHED)}}},
};

static const struct Case denials[] = {
    [NoDriver] = {.name = "no-driver", .denied = TRUE, .devices = 0, .attempts = {
        {.backend = Sound, .shape = PCM(2, 16, 48000), .result = RESULTS(DSERR_NODRIVER, DSERR_NODRIVER)},
        {.backend = Wave, .shape = PCM(2, 16, 48000), .result = RESULTS(MMSYSERR_NODRIVER, MMSYSERR_BADDEVICEID),
         .known = "wave-no-driver"}}},
    [InUse] = {.name = "in-use", .denied = TRUE, .devices = 1, .attempts = {
        {.backend = Sound, .shape = PCM(2, 16, 48000), .result = RESULTS(DSERR_ALLOCATED, UNREACHED)},
        {.backend = Wave, .shape = PCM(2, 16, 48000), .result = RESULTS(MMSYSERR_ALLOCATED, UNREACHED)}}},
};

static struct {
    IDirectSound8 *device;
    IDirectSoundBuffer *buffer;
    HWAVEOUT wave;
} active;
static BYTE wave_data[RouteFrames * MaxFrameBytes];
static _Alignas(16) WAVEHDR header; // The device's thread changes its flags.
static struct Line report;          // One line per case, printed at its end or with its failure.

// --- reporting ------------------------------------------------------------------

static __attribute__((noreturn)) void broken(int at, const char *condition, DWORD value)
{
    struct Line line;
    line_start(&line, condition);
    put(&line, " is false, value ");
    put_hex(&line, value);
    put(&line, ", in ");
    put(&line, report.text);
    endpoint_fail(at, line.text);
}

static void put_result(const char *what, DWORD result)
{
    put(&report, what);
    put_hex(&report, result);
}

// Only this endpoint's own result will do.
static void expect(int at, const char *known, const DWORD wanted[Contracts], DWORD got)
{
    const DWORD own = wanted[endpoint_contract], rbt = wanted[Rbt];
    struct Line line;
    if (got != own) {
        line_start(&line, "expected ");
        put_hex(&line, own);
        put(&line, ", not the last result in ");
        put(&line, report.text);
        endpoint_fail(at, line.text);
    }
    if (own == rbt) return;
    REQUIRE(known, got);
    line_start(&line, "KNOWN ");
    put(&line, known);
    put(&line, ": ");
    put_hex(&line, got);
    put(&line, " where RBT gives ");
    put_hex(&line, rbt);
    put(&line, ", in ");
    put(&line, report.text);
    endpoint_line(line.text);
}

// --- signal ---------------------------------------------------------------------

// sin(2 pi x) for x >= 0
static double sine(double x)
{
    x -= (double)(int64_t)x;
    if (x > 0.75) x -= 1;
    else if (x > 0.25) x = 0.5 - x;
    const double angle = x * 6.283185307179586, square = angle * angle;
    double term = angle, total = angle;
    for (int n = 2; n < 18; n += 2) {
        term *= -square / (n * (n + 1));
        total += term;
    }
    return total;
}

// A different sweep in each channel, so lost, repeated, reordered or swapped sound is recognizable. It
// is defined in time, not in frames, so it is known at the output rate whatever rate it was played at.
// It stays below 1 kHz and fades in and out, so any decent resampler reproduces it closely.
int route_sample(DWORD rate, DWORD frame, DWORD channel)
{
    const double seconds = (double)frame / rate, part = seconds * RouteRate / RouteFrames;
    const double low = channel ? 500 : 300, high = channel ? 1000 : 900;
    const double fade = 4 * part * (1 - part);
    const double value = 8000 * fade * fade * sine(seconds * (low + (high - low) * part / 2));
    return (int)(value + (value < 0 ? -0.5 : 0.5));
}

static DWORD frame_bytes(const struct Shape *shape) { return (DWORD)shape->channels * shape->bits / 8; }
static DWORD frame_count(const struct Shape *shape) { return RouteFrames * shape->rate / RouteRate; }

static void fill(BYTE *at, const struct Shape *shape)
{
    const DWORD frames = frame_count(shape);
    for (DWORD frame = 0; frame < frames; ++frame)
        for (DWORD channel = 0; channel < shape->channels; ++channel) {
            const int value = route_sample(shape->rate, frame, channel);
            const uint32_t bits = shape->tag == WAVE_FORMAT_IEEE_FLOAT
                                      ? __builtin_bit_cast(uint32_t, (float)value / 32768)
                                      : (uint32_t)value << (shape->bits - 16);
            for (DWORD shift = 0; shift < shape->bits; shift += 8) *at++ = (BYTE)(bits >> shift);
        }
}

// --- negotiation ----------------------------------------------------------------

static WAVEFORMATEXTENSIBLE describe(const struct Shape *shape)
{
    const WORD align = (WORD)frame_bytes(shape);
    WAVEFORMATEXTENSIBLE format = {
        .Format = {shape->tag, shape->channels, shape->rate, shape->rate * align, align, shape->bits, 0},
    };
    if (shape->extensible) {
        format.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
        format.Format.cbSize = 22;
        format.Samples.wValidBitsPerSample = shape->bits;
        format.dwChannelMask = shape->channels == 1 ? 4 : 3; // Front center, or front left and right
        format.SubFormat = (GUID){shape->tag, 0, 0x10, {0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71}}; // KSDATAFORMAT_SUBTYPE_*
    }
    return format;
}

// If this fails after the device was created, that stays open until close_sound().
static DWORD open_sound(const struct Attempt *attempt)
{
    HRESULT hr = DirectSoundCreate8(NULL, &active.device, NULL);
    REQUIRE(FAILED(hr) == !active.device, hr);
    if (FAILED(hr)) return (DWORD)hr;
    hr = CALL(active.device, SetCooperativeLevel, endpoint_window(), DSSCL_PRIORITY);
    REQUIRE(hr == DS_OK, hr);
    WAVEFORMATEXTENSIBLE format = describe(&attempt->shape);
    const DSBUFFERDESC description = {
        .dwSize = sizeof(description),
        .dwFlags = attempt->flags | DSBCAPS_GLOBALFOCUS | DSBCAPS_GETCURRENTPOSITION2,
        .dwBufferBytes = frame_count(&attempt->shape) * frame_bytes(&attempt->shape),
        .lpwfxFormat = &format.Format,
    };
    hr = CALL(active.device, CreateSoundBuffer, &description, &active.buffer, NULL);
    REQUIRE(FAILED(hr) == !active.buffer, hr);
    return (DWORD)hr;
}

static void close_sound(void)
{
    if (active.buffer) {
        const ULONG refs = CALL(active.buffer, Release);
        REQUIRE(refs == 0, refs);
    }
    if (active.device) {
        const ULONG refs = CALL(active.device, Release);
        REQUIRE(refs == 0, refs);
    }
    active.buffer = NULL;
    active.device = NULL;
}

static DWORD open_wave(const struct Attempt *attempt)
{
    const WAVEFORMATEXTENSIBLE format = describe(&attempt->shape);
    active.wave = NULL;
    const MMRESULT query = waveOutOpen(NULL, WAVE_MAPPER, &format.Format, 0, 0, WAVE_FORMAT_QUERY);
    const MMRESULT result = waveOutOpen(&active.wave, WAVE_MAPPER, &format.Format, 0, 0, CALLBACK_NULL);
    // A query tells everything but whether the device is in use.
    REQUIRE(query == (result == MMSYSERR_ALLOCATED ? MMSYSERR_NOERROR : result), query);
    REQUIRE((result == MMSYSERR_NOERROR) == (active.wave != NULL), result);
    return result;
}

static void close_wave(void)
{
    const MMRESULT result = waveOutClose(active.wave);
    REQUIRE(result == MMSYSERR_NOERROR, result);
    active.wave = NULL;
}

// Returns the first attempt that opens, which is then active, or NULL.
static const struct Attempt *negotiate(const struct Case *test)
{
    line_start(&report, test->name);
    put(&report, ":");
    for (const struct Attempt *attempt = test->attempts; attempt->backend; ++attempt) {
        const BOOL sound = attempt->backend == Sound;
        const DWORD result = sound ? open_sound(attempt) : open_wave(attempt);
        put_result(sound ? " DirectSound " : " waveOut ", result);
        expect(__LINE__, attempt->known, attempt->result, result);
        if (sound ? SUCCEEDED((HRESULT)result) : result == MMSYSERR_NOERROR) return attempt;
        if (!sound) continue;

        // Which call refused? And is releasing the DirectSound device what lets waveOut open?
        REQUIRE((active.device == NULL) == test->denied, result);
        if (active.device) {
            const DWORD early = open_wave(attempt + 1);
            put_result(" early waveOut ", early);
            expect(__LINE__, "early-wave-open", attempt->early, early);
            if (early == MMSYSERR_NOERROR) close_wave();
        }
        close_sound();
    }
    return NULL;
}

// --- position -------------------------------------------------------------------

// The played frames that a waveOut position can stand for: several if it is in milliseconds.
struct Position {
    uint64_t first, last;
    DWORD raw;
};

// waveOutGetPosition may answer in another unit than the requested one, and says so in wType. Of these
// three, RBT must give each as requested, and Wine must always give bytes for milliseconds.
static void check_type(UINT wanted, UINT got, DWORD raw)
{
    static BOOL reported;
    const UINT own = endpoint_contract == Wine && wanted == TIME_MS ? TIME_BYTES : wanted;
    REQUIRE(got == own, got);
    if (got == wanted || reported) return;
    reported = TRUE;
    struct Line line;
    line_start(&line, "KNOWN position-type: TIME_MS ");
    put_hex(&line, wanted);
    put(&line, " -> TIME_BYTES ");
    put_hex(&line, got);
    put(&line, ", raw value (varies) ");
    put_number(&line, raw);
    put(&line, ", in ");
    put(&line, report.text);
    endpoint_line(line.text);
}

static struct Position wave_position(const struct Route *route, UINT type)
{
    MMTIME time = {.wType = type, .u = {.sample = 0xffffffff}}; // Out of range, if left as it is
    const MMRESULT result = waveOutGetPosition(active.wave, &time, sizeof(time));
    REQUIRE(result == MMSYSERR_NOERROR, result);
    const DWORD raw = time.u.sample; // Every unit used here is a DWORD at this place.
    check_type(type, time.wType, raw);

    struct Position position = {raw, raw, raw};
    if (time.wType == TIME_BYTES) {
        REQUIRE(raw % route->align == 0, raw);
        position.first = position.last = raw / route->align;
    } else if (time.wType == TIME_MS) {
        // Only from RBT, which rounds down.
        position.first = ((uint64_t)raw * route->rate + 999) / 1000;
        position.last = (((uint64_t)raw + 1) * route->rate + 999) / 1000 - 1;
    } else REQUIRE(time.wType == TIME_SAMPLES, time.wType);
    return position;
}

static DWORD wave_flags(void)
{
    // WAVEHDR is declared packed, but this one is aligned.
    return *(const volatile DWORD *)((uintptr_t)&header + offsetof(WAVEHDR, dwFlags));
}

struct Seen {
    DWORD frames; // Played. A DirectSound buffer that has ended is back at 0.
    BOOL done;
};

static struct Seen observe(const struct Route *route)
{
    struct Seen seen;
    if (route->wave) {
        // Flags first: a header that is done has been played completely. The stream may go on between
        // the other calls, so what they give is only known to be between two counts of samples.
        seen.done = (wave_flags() & WHDR_DONE) != 0;
        const struct Position before = wave_position(route, TIME_SAMPLES);
        const struct Position bytes = wave_position(route, TIME_BYTES), ms = wave_position(route, TIME_MS);
        const struct Position after = wave_position(route, TIME_SAMPLES);
        REQUIRE(before.first == before.last && after.first == after.last, before.raw); // To the frame
        REQUIRE(before.first <= after.first && after.first <= route->frames, after.raw);
        REQUIRE(bytes.last >= before.first && bytes.first <= after.first, bytes.raw);
        REQUIRE(ms.last >= before.first && ms.first <= after.first, ms.raw);
        seen.frames = (DWORD)before.first;
    } else {
        // Status last: if the buffer still plays then, the position was not that of its end.
        DWORD play = 0, write = 0, status = 0;
        HRESULT hr = CALL(active.buffer, GetCurrentPosition, &play, &write);
        REQUIRE(hr == DS_OK, hr);
        hr = CALL(active.buffer, GetStatus, &status);
        REQUIRE(hr == DS_OK, hr);
        REQUIRE(!(status & (DSBSTATUS_BUFFERLOST | DSBSTATUS_LOOPING)), status);
        REQUIRE(play % route->align == 0 && play / route->align < route->frames, play);
        REQUIRE(write % route->align == 0 && write / route->align < route->frames, write);
        seen.done = !(status & DSBSTATUS_PLAYING);
        seen.frames = play / route->align;
    }
    return seen;
}

// --- playing --------------------------------------------------------------------

static void start(const struct Route *route, const struct Shape *shape)
{
    const DWORD bytes = route->frames * route->align;
    if (route->wave) {
        fill(wave_data, shape);
        header = (WAVEHDR){.lpData = (LPSTR)wave_data, .dwBufferLength = bytes};
        MMRESULT result = waveOutPrepareHeader(active.wave, &header, sizeof(header));
        REQUIRE(result == MMSYSERR_NOERROR, result);
        endpoint_arm();
        result = waveOutWrite(active.wave, &header, sizeof(header));
        REQUIRE(result == MMSYSERR_NOERROR, result);
    } else {
        void *first = NULL, *second = NULL;
        DWORD got = 0, rest = 0;
        HRESULT hr = CALL(active.buffer, Lock, 0, bytes, &first, &got, &second, &rest, 0);
        REQUIRE(hr == DS_OK, hr);
        REQUIRE(first && got == bytes && !rest, got);
        fill(first, shape);
        hr = CALL(active.buffer, Unlock, first, got, second, rest);
        REQUIRE(hr == DS_OK, hr);
        endpoint_arm();
        hr = CALL(active.buffer, Play, 0, 0, 0);
        REQUIRE(hr == DS_OK, hr);
    }
    endpoint_started();
}

// Follow what start() began to its end.
static void finish(const struct Route *route)
{
    // Time only bounds the wait. What is reported follows from positions and completion.
    const DWORD begun = GetTickCount();
    struct Seen seen = observe(route);
    REQUIRE(!seen.done, seen.frames);
    endpoint_position(route, seen.frames);
    DWORD last = seen.frames, advances = last != 0;
    while (!seen.done) {
        if (last < route->frames) endpoint_step(); // Otherwise only the completion is still to come.
        for (;;) {
            seen = observe(route);
            if (seen.done || seen.frames != last) break;
            REQUIRE(GetTickCount() - begun < BoundMs, last);
            Sleep(1);
        }
        REQUIRE(GetTickCount() - begun < BoundMs, last);
        if (seen.frames == last || (seen.done && !route->wave)) continue;
        endpoint_position(route, seen.frames);
        REQUIRE(seen.frames > last, seen.frames);
        ++advances;
        last = seen.frames;
    }
    REQUIRE(advances, last);

    // A one-shot buffer rewinds, but waveOut counts on. Give its count time to catch up with the header.
    const DWORD end = route->wave ? route->frames : 0;
    for (int tries = 1000; seen.frames != end && --tries; Sleep(1)) seen = observe(route);
    REQUIRE(seen.frames == end && seen.done, seen.frames);
    if (route->wave) {
        const DWORD flags = wave_flags() & (WHDR_DONE | WHDR_PREPARED | WHDR_INQUEUE);
        REQUIRE(flags == (WHDR_DONE | WHDR_PREPARED), flags);
    }
    put(&report, "; played ");
    put_number(&report, route->frames);
    put(&report, " frames, ");
    put_number(&report, advances);
    put(&report, " advances to ");
    put_number(&report, last);
    endpoint_finish(route, &report);
}

// After everything has played: every count is zero again, and the header stays the client's.
static void reset_wave(const struct Route *route)
{
    MMRESULT result = waveOutReset(active.wave);
    REQUIRE(result == MMSYSERR_NOERROR, result);
    const DWORD flags = wave_flags();
    REQUIRE((flags & (WHDR_PREPARED | WHDR_INQUEUE)) == WHDR_PREPARED, flags);
    static const UINT types[] = {TIME_SAMPLES, TIME_BYTES, TIME_MS};
    for (unsigned i = 0; i < sizeof(types) / sizeof(*types); ++i) {
        const DWORD raw = wave_position(route, types[i]).raw;
        REQUIRE(raw == 0, raw);
    }
    result = waveOutUnprepareHeader(active.wave, &header, sizeof(header));
    REQUIRE(result == MMSYSERR_NOERROR, result);
    put(&report, ", reset to 0");
}

static void play(const struct Attempt *attempt)
{
    const struct Shape *shape = &attempt->shape;
    const struct Route route = {
        .wave = attempt->backend == Wave, .rate = shape->rate, .channels = shape->channels,
        .frames = frame_count(shape), .align = frame_bytes(shape),
    };
    if (route.wave) {
        // Again after the reset: the same stream must count from zero to the same end.
        for (int pass = 0; pass < 2; ++pass) {
            start(&route, shape);
            finish(&route);
            reset_wave(&route);
        }
        close_wave();
    } else {
        start(&route, shape);
        finish(&route);
        close_sound();
    }
}

// Every device that is enumerated describes itself. Device 0 is the default.
static void enumerate(void)
{
    line_start(&report, "capabilities: devices ");
    const UINT count = waveOutGetNumDevs();
    put_number(&report, count);
    REQUIRE(endpoint_contract == Rbt ? count == 1 : count >= 1, count);
    for (UINT id = 0; id < count; ++id) {
        WAVEOUTCAPSA caps = {0};
        const MMRESULT result = waveOutGetDevCapsA(id, &caps, sizeof(caps));
        REQUIRE(result == MMSYSERR_NOERROR, result);
        if (id) continue;
        const DWORD needed = WAVE_FORMAT_4S16 | WAVE_FORMAT_48S16; // 16-bit stereo at 44100 and 48000 Hz
        REQUIRE((caps.dwFormats & needed) == needed, caps.dwFormats);
        REQUIRE(caps.wChannels >= 2, caps.wChannels);
        put_result(", formats of the first ", caps.dwFormats);
    }
    endpoint_line(report.text);
}

void route_play(void)
{
    enumerate();
    for (unsigned i = 0; i < sizeof(cases) / sizeof(*cases); ++i) {
        const struct Attempt *chosen = negotiate(&cases[i]);
        if (chosen) play(chosen);
        else put(&report, "; no route");
        endpoint_line(report.text);
    }
}

void route_denied(enum Denial denial)
{
    const struct Case *test = &denials[denial];
    REQUIRE(!negotiate(test), 0);
    const UINT count = waveOutGetNumDevs();
    REQUIRE(count == test->devices, count);
    put(&report, "; no route, devices ");
    put_number(&report, count);
    endpoint_line(report.text);
}
