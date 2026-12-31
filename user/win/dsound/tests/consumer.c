// A DirectSound application, built from the public SDK header alone. Expected samples are computed
// here and share nothing with Dsound.fs.
//
// host.hold stops consumption, not submission, so a looping voice then fills the device's queue of
// four periods. Each test changes state while they are held, then lets the device run. Up to four
// periods are already mixed by then, so a change is audible only after a delay; it is found in the
// capture, or skipped, but never timed. The capture is what was submitted: host.bytes. Cursors
// follow what was consumed: host.consumed.
#define INITGUID
#include "bridge.h"
#include <mmsystem.h>
#include <mmreg.h>
#include <dsound.h>

#define host (*bridge->host)

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID);     // dsound.dll's
BOOL WINAPI WaveDllMain(HINSTANCE, DWORD, LPVOID); // winmm.dll's
void WINAPI RbtDsQueryStats(int64_t *publishCopies, int64_t *zeroCopyCommits, int64_t *doorbells);

#define CALL(object, method, ...) (object)->lpVtbl->method((object), ##__VA_ARGS__)
#define CHECK(condition) do { if (!(condition)) bridge->fail(__LINE__, #condition); } while (0)
#define OK(call) CHECK((call) == DS_OK)
// Wait for another thread. Bounded by real time, whatever host.skew is.
#define EVENTUALLY(condition) do { \
    int tries = 10000; \
    while (!(condition) && --tries) Sleep(1); \
    CHECK(tries); \
} while (0)

enum {
    Rate = 48000, FrameBytes = 4, Period = 1024, PeriodBytes = Period * FrameBytes,
    Periods = 4, QueueBytes = Periods * PeriodBytes,
    Startup = Periods * Period, // The most that can be mixed before a change
    PrimaryBytes = 8192 * FrameBytes,
    DataBytes = 65536,
    States = DSBSTATUS_PLAYING | DSBSTATUS_LOOPING | DSBSTATUS_BUFFERLOST,
};

static const HINSTANCE instance = (HINSTANCE)0x10000;
static const HWND window = (HWND)0x100;
static BYTE data[DataBytes];
static IDirectSound8 *current; // The device opened last, for quiet()

// The runner's table, except that its heap can be made to fail. Only the test's own thread allocates.
static struct Bridge hooked;
static LPVOID (BRIDGE_ABI *runner_alloc)(HANDLE heap, DWORD flags, SIZE_T bytes);
static int allowance = -1; // Allocations that still succeed, or -1 for all
static int allocations;    // Attempted so far

static LPVOID BRIDGE_ABI hooked_alloc(HANDLE heap, DWORD flags, SIZE_T bytes)
{
    CHECK(bridge->lockDepth() == 0); // The mixer never waits for the heap.
    ++allocations;
    if (!allowance) return NULL;
    if (allowance > 0) --allowance;
    return runner_alloc(heap, flags, bytes);
}

// --- objects ----------------------------------------------------------------

static WAVEFORMATEX pcm(WORD channels, DWORD rate, WORD bits)
{
    const WORD align = (WORD)(channels * bits / 8);
    return (WAVEFORMATEX){WAVE_FORMAT_PCM, channels, rate, rate * align, align, bits, 0};
}

static WAVEFORMATEX ieee(WORD channels, DWORD rate)
{
    WAVEFORMATEX format = pcm(channels, rate, 32);
    format.wFormatTag = WAVE_FORMAT_IEEE_FLOAT;
    return format;
}

// The equivalent extensible format
static WAVEFORMATEXTENSIBLE extend(WAVEFORMATEX plain)
{
    WAVEFORMATEXTENSIBLE format = {
        .Format = plain, .Samples.wValidBitsPerSample = plain.wBitsPerSample,
        .dwChannelMask = plain.nChannels == 1 ? 4 : 3, // Front center, or front left and right
        .SubFormat = {plain.wFormatTag, 0, 0x10, {0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71}}, // KSDATAFORMAT_SUBTYPE_*
    };
    format.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
    format.Format.cbSize = 22;
    return format;
}

static IDirectSound8 *open_guid(const GUID *guid)
{
    IDirectSound8 *device = NULL;
    OK(DirectSoundCreate8(guid, &device, NULL));
    CHECK(device);
    OK(CALL(device, SetCooperativeLevel, window, DSSCL_PRIORITY));
    current = device;
    return device;
}

static IDirectSound8 *open_device(void) { return open_guid(NULL); }

// `format` is any structure that starts as a WAVEFORMATEX does.
static HRESULT try_format(IDirectSound8 *device, const void *format, DWORD bytes, DWORD flags, IDirectSoundBuffer **out)
{
    const DSBUFFERDESC description = {
        .dwSize = sizeof(description), .dwFlags = flags | DSBCAPS_GLOBALFOCUS | DSBCAPS_GETCURRENTPOSITION2,
        .dwBufferBytes = bytes, .lpwfxFormat = (WAVEFORMATEX *)format,
    };
    return CALL(device, CreateSoundBuffer, &description, out, NULL);
}

static HRESULT try_create(IDirectSound8 *device, WAVEFORMATEX format, DWORD bytes, DWORD flags, IDirectSoundBuffer **out)
{
    return try_format(device, &format, bytes, flags, out);
}

// Returns the bytes written before the region wrapped, or all of them if it did not.
static DWORD write_flags(IDirectSoundBuffer *buffer, DWORD offset, const BYTE *source, DWORD bytes, DWORD flags)
{
    void *first = NULL, *second = NULL;
    DWORD firstBytes = 0, secondBytes = 0;
    OK(CALL(buffer, Lock, offset, bytes, &first, &firstBytes, &second, &secondBytes, flags));
    CHECK(first && firstBytes + secondBytes == bytes && !second == !secondBytes);
    for (DWORD i = 0; i < firstBytes; ++i) ((BYTE *)first)[i] = source[i];
    for (DWORD i = 0; i < secondBytes; ++i) ((BYTE *)second)[i] = source[firstBytes + i];
    OK(CALL(buffer, Unlock, first, firstBytes, second, secondBytes));
    return firstBytes;
}

static void write(IDirectSoundBuffer *buffer, DWORD offset, const BYTE *source, DWORD bytes)
{
    write_flags(buffer, offset, source, bytes, 0);
}

// A secondary buffer with the first `bytes` of `data`
static IDirectSoundBuffer *create_format(IDirectSound8 *device, const void *format, DWORD bytes, DWORD flags)
{
    IDirectSoundBuffer *buffer = NULL;
    OK(try_format(device, format, bytes, flags, &buffer));
    CHECK(buffer);
    write(buffer, 0, data, bytes);
    return buffer;
}

static IDirectSoundBuffer *create(IDirectSound8 *device, WAVEFORMATEX format, DWORD bytes, DWORD flags)
{
    return create_format(device, &format, bytes, flags);
}

static void put16(DWORD index, int value)
{
    data[index * 2] = (BYTE)value;
    data[index * 2 + 1] = (BYTE)(value >> 8);
}

static void put_float(DWORD index, float value)
{
    const uint32_t bits = __builtin_bit_cast(uint32_t, value);
    put16(index * 2, (int)(bits & 0xffff));
    put16(index * 2 + 1, (int)(bits >> 16));
}

// Fills `data`, too.
static IDirectSoundBuffer *constant(IDirectSound8 *device, DWORD frames, int left, int right, DWORD flags)
{
    for (DWORD i = 0; i < frames; ++i) {
        put16(i * 2, left);
        put16(i * 2 + 1, right);
    }
    return create(device, pcm(2, Rate, 16), frames * FrameBytes, flags);
}

static DWORD status(IDirectSoundBuffer *buffer)
{
    DWORD value = 0;
    OK(CALL(buffer, GetStatus, &value));
    return value & States;
}

static DWORD play_cursor(IDirectSoundBuffer *buffer)
{
    DWORD play = 0;
    OK(CALL(buffer, GetCurrentPosition, &play, NULL));
    return play;
}

static DWORD write_cursor(IDirectSoundBuffer *buffer)
{
    DWORD cursor = 0;
    OK(CALL(buffer, GetCurrentPosition, NULL, &cursor));
    return cursor;
}

// --- device -----------------------------------------------------------------

// Is no period left anywhere between the mixer and the device? The primary buffer's cursors are
// apart by the periods mixed but not known to be consumed, which are fewer than it holds. If there
// are none and nothing plays, nothing more can be submitted.
static BOOL quiet(void)
{
    const DSBUFFERDESC description = {.dwSize = sizeof(description), .dwFlags = DSBCAPS_PRIMARYBUFFER};
    IDirectSoundBuffer *primary = NULL;
    DWORD play = 0, cursor = 0;
    OK(CALL(current, CreateSoundBuffer, &description, &primary, NULL));
    OK(CALL(primary, GetCurrentPosition, &play, &cursor));
    CALL(primary, Release); // The test may have it, too.
    return play == cursor && host.depth == 0;
}

// Nothing may be playing, or only one-shots.
static void drain(void)
{
    host.hold = false;
    EVENTUALLY(quiet());
}

// On return, host.consumed no longer changes. Setting host.hold alone does not ensure that: a poll
// may have seen the device running just before.
static void hold(void) { bridge->hold(); }

// Nothing may be playing. The next periods submitted stay at the device.
static void new_capture(void)
{
    drain();
    CHECK(host.depth == 0); // Otherwise these would be counted as consumed later.
    host.bytes = 0;
    host.consumed = 0;
    host.submissions = 0;
    hold();
}

// Held, and with a looping voice, the device's queue fills up.
static void await_full(void)
{
    CHECK(host.hold);
    EVENTUALLY(host.depth == Periods && host.bytes - host.consumed == QueueBytes);
}

static DWORD captured_frames(void) { return host.bytes / FrameBytes; }

static int captured(DWORD frame, int channel)
{
    const uint8_t *at = host.captured + frame * FrameBytes + channel * 2;
    return (int16_t)(at[0] | at[1] << 8);
}

// Let the device be given at least `frames` more, then hold again. All but the last four periods
// submitted have been consumed by then.
static void advance(DWORD frames)
{
    const DWORD target = captured_frames() + frames;
    host.hold = false;
    EVENTUALLY(captured_frames() >= target);
    hold();
}

// Returns with four periods at the device, or for a one-shot, which may be shorter, at least one.
static void start(IDirectSoundBuffer *buffer, DWORD flags)
{
    new_capture();
    OK(CALL(buffer, Play, 0, 0, flags));
    if (flags & DSBPLAY_LOOPING) {
        await_full();
        EVENTUALLY(host.submissions == Periods);
    } else EVENTUALLY(host.submissions >= 1 && host.depth >= 1);
    CHECK(host.consumed == 0);
}

// The first captured frame that differs from this one. Exactly `Startup` frames may precede it.
static DWORD find_change(int left, int right)
{
    const DWORD end = captured_frames(); // Older captures are beyond.
    DWORD at = 0;
    while (at < end && at <= Startup && captured(at, 0) == left && captured(at, 1) == right) ++at;
    CHECK(at < end && at <= Startup);
    return at;
}

// Everything audible is constant once earlier changes have taken effect.
static void check_settled(int left, int right, int tolerance)
{
    const DWORD from = captured_frames() + Startup;
    advance(2 * Startup);
    for (DWORD i = from; i < from + Startup; ++i) {
        const int l = captured(i, 0) - left, r = captured(i, 1) - right;
        CHECK(l >= -tolerance && l <= tolerance);
        CHECK(r >= -tolerance && r <= tolerance);
    }
}

static void stop(IDirectSoundBuffer *buffer)
{
    host.hold = false;
    OK(CALL(buffer, Stop));
    CHECK(!(status(buffer) & DSBSTATUS_PLAYING));
}

#define RELEASE(object) do { \
    host.hold = false; \
    CHECK(CALL(object, Release) == 0); \
} while (0)

static void check_released(void)
{
    EVENTUALLY(host.handles == 0 && host.modules == 0 && *bridge->blocks == 0);
    CHECK(host.violations == 0);
}

// Run `entry` with periods still at the device. It may return at once or wait for them, so give it
// time for the former before the device goes on.
static void run_pending(LPTHREAD_START_ROUTINE entry, IDirectSoundBuffer *buffer)
{
    CHECK(host.hold);
    HANDLE thread = CreateThread(NULL, 0, entry, buffer, 0, NULL);
    CHECK(thread);
    WaitForSingleObject(thread, 200);
    host.hold = false;
    CHECK(WaitForSingleObject(thread, 10000) == WAIT_OBJECT_0);
    CloseHandle(thread);
}

static DWORD WINAPI stop_thread(LPVOID buffer)
{
    OK(CALL((IDirectSoundBuffer *)buffer, Stop));
    return 0;
}

static DWORD WINAPI release_thread(LPVOID buffer)
{
    CHECK(CALL((IDirectSoundBuffer *)buffer, Release) == 0);
    return 0;
}

// --- creation and requests --------------------------------------------------

static void test_create(void)
{
    void *none = &none;
    IDirectSound *legacy = NULL;
    OK(DirectSoundCreate(NULL, &legacy, NULL));
    CHECK(legacy);
    OK(CALL(legacy, SetCooperativeLevel, window, DSSCL_NORMAL));
    CHECK(CALL(legacy, Release) == 0);
    OK(DirectSoundCreate(&DSDEVID_DefaultPlayback, &legacy, NULL));
    CHECK(CALL(legacy, Release) == 0);
    OK(DirectSoundCreate(&DSDEVID_DefaultVoicePlayback, &legacy, NULL));
    CHECK(CALL(legacy, Release) == 0);
    check_released();

    IDirectSound8 *device = NULL;
    CHECK(DirectSoundCreate8(NULL, NULL, NULL) == DSERR_INVALIDPARAM);
    CHECK(DirectSoundCreate8(&GUID_All_Objects, &device, NULL) == DSERR_NODRIVER && !device);
    device = open_device();
    CHECK(DirectSoundCreate8(NULL, (IDirectSound8 **)&none, (IUnknown *)device) == DSERR_NOAGGREGATION);

    IUnknown *first = NULL, *second = NULL;
    IDirectSound *base = NULL;
    OK(CALL(device, QueryInterface, &IID_IUnknown, (void **)&first));
    OK(CALL(device, QueryInterface, &IID_IDirectSound, (void **)&base));
    OK(CALL(base, QueryInterface, &IID_IUnknown, (void **)&second));
    CHECK(first == second);
    none = &none;
    CHECK(CALL(device, QueryInterface, &IID_IDirectSoundCapture, &none) == E_NOINTERFACE && !none);
    CALL(first, Release);
    CALL(second, Release);
    CALL(base, Release);

    DSCAPS caps = {.dwSize = sizeof(caps)};
    OK(CALL(device, GetCaps, &caps));
    CHECK(caps.dwPrimaryBuffers == 1);
    caps.dwSize = 4;
    CHECK(CALL(device, GetCaps, &caps) == DSERR_INVALIDPARAM);
    CHECK(CALL(device, SetCooperativeLevel, window, 99) == DSERR_INVALIDPARAM);
    RELEASE(device);
}

// Ask the object directly and through its IUnknown. What it gives must be the same COM object.
static void check_interface(void *object, const IID *iid, BOOL supported)
{
    IUnknown *identity = NULL;
    OK(CALL((IUnknown *)object, QueryInterface, &IID_IUnknown, (void **)&identity));
    CHECK(identity);
    IUnknown *const sources[] = {object, identity};
    for (int i = 0; i < 2; ++i) {
        void *out = &out;
        const HRESULT result = CALL(sources[i], QueryInterface, iid, &out);
        if (!supported) {
            CHECK(result == E_NOINTERFACE && !out);
            continue;
        }
        OK(result);
        CHECK(out);
        IUnknown *same = NULL;
        OK(CALL((IUnknown *)out, QueryInterface, &IID_IUnknown, (void **)&same));
        CHECK(same == identity);
        CALL(same, Release);
        CALL((IUnknown *)out, Release);
    }
    CALL(identity, Release);
}

// The function that created the device decides which interfaces it and its buffers have, not the
// pointer used (Microsoft's IDirectSound8 page, ee418035, Remarks).
static void test_interfaces(void)
{
    WAVEFORMATEX format = pcm(2, Rate, 16);
    const DSBUFFERDESC description = {
        .dwSize = sizeof(description), .dwFlags = DSBCAPS_CTRLPOSITIONNOTIFY,
        .dwBufferBytes = 4096, .lpwfxFormat = &format,
    };
    for (int round = 0; round < 3; ++round) { // Older, newer, older: no device affects the next one.
        const BOOL newer = round == 1;
        IDirectSound *device = NULL;
        if (newer) {
            IDirectSound8 *created = open_device();
            OK(CALL(created, QueryInterface, &IID_IDirectSound, (void **)&device));
            CALL(created, Release);
        } else {
            OK(DirectSoundCreate(NULL, &device, NULL));
            OK(CALL(device, SetCooperativeLevel, window, DSSCL_PRIORITY));
        }
        check_interface(device, &IID_IUnknown, TRUE);
        check_interface(device, &IID_IDirectSound, TRUE);
        check_interface(device, &IID_IDirectSound8, newer);

        IDirectSoundBuffer *made[2] = {NULL, NULL};
        OK(CALL(device, CreateSoundBuffer, &description, &made[0], NULL));
        OK(CALL(device, DuplicateSoundBuffer, made[0], &made[1]));
        for (int i = 0; i < 2; ++i) {
            check_interface(made[i], &IID_IUnknown, TRUE);
            check_interface(made[i], &IID_IDirectSoundBuffer, TRUE);
            check_interface(made[i], &IID_IDirectSoundNotify, TRUE);
            check_interface(made[i], &IID_IDirectSoundBuffer8, newer);
            RELEASE(made[i]);
        }
        RELEASE(device);
        check_released();
    }
}

static void test_primary(void)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *primary = NULL;
    WAVEFORMATEX format = pcm(2, 44100, 16), actual = {0};
    DSBUFFERDESC description = {.dwSize = sizeof(description), .dwFlags = DSBCAPS_PRIMARYBUFFER, .dwBufferBytes = 4096};
    CHECK(CALL(device, CreateSoundBuffer, &description, &primary, NULL) == DSERR_INVALIDPARAM && !primary);
    description.dwBufferBytes = 0;
    description.lpwfxFormat = &format;
    CHECK(CALL(device, CreateSoundBuffer, &description, &primary, NULL) == DSERR_INVALIDPARAM && !primary);
    description.lpwfxFormat = NULL;
    OK(CALL(device, CreateSoundBuffer, &description, &primary, NULL));

    // The format belongs to whoever has priority.
    OK(CALL(device, SetCooperativeLevel, window, DSSCL_NORMAL));
    CHECK(CALL(primary, SetFormat, &format) == DSERR_PRIOLEVELNEEDED);
    OK(CALL(device, SetCooperativeLevel, window, DSSCL_PRIORITY));
    OK(CALL(primary, SetFormat, &format)); // Chooses the closest format that the device has: its only one.
    DWORD bytes = 0;
    OK(CALL(primary, GetFormat, NULL, 0, &bytes));
    CHECK(bytes == sizeof(WAVEFORMATEX));
    OK(CALL(primary, GetFormat, &actual, sizeof(actual), NULL));
    CHECK(actual.wFormatTag == WAVE_FORMAT_PCM && actual.nChannels == 2 && actual.nSamplesPerSec == Rate);
    CHECK(actual.wBitsPerSample == 16 && actual.nBlockAlign == 4 && actual.nAvgBytesPerSec == 192000);

    void *at = NULL;
    CHECK(CALL(primary, Lock, 0, 4, &at, &bytes, NULL, NULL, 0) == DSERR_PRIOLEVELNEEDED);
    CHECK(CALL(primary, Play, 0, 0, 0) == DSERR_INVALIDPARAM); // Only looping
    RELEASE(primary);
    RELEASE(device);
}

static void test_requests(void)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = NULL;
    const WAVEFORMATEX good = pcm(2, Rate, 16);
    CHECK(try_create(device, good, 2, 0, &buffer) == DSERR_INVALIDPARAM && !buffer);
#define BAD(field, value) do { \
    WAVEFORMATEX bad = good; \
    bad.field = value; \
    CHECK(FAILED(try_create(device, bad, 4096, 0, &buffer)) && !buffer); \
} while (0)
    BAD(wFormatTag, 0x55); // MP3
    BAD(nChannels, 0);
    BAD(nChannels, 3);
    BAD(nSamplesPerSec, 0);
    BAD(nBlockAlign, 3);
    BAD(wBitsPerSample, 12);
    DSBUFFERDESC description = {.dwSize = 12, .dwBufferBytes = 4096, .lpwfxFormat = (WAVEFORMATEX *)&good};
    CHECK(CALL(device, CreateSoundBuffer, &description, &buffer, NULL) == DSERR_INVALIDPARAM && !buffer);
    description.dwSize = sizeof(description);
    description.lpwfxFormat = NULL;
    CHECK(CALL(device, CreateSoundBuffer, &description, &buffer, NULL) == DSERR_INVALIDPARAM && !buffer);

    // The description of DirectX 6 and before, without guid3DAlgorithm. No optional controls.
    DSBUFFERDESC1 old = {.dwSize = sizeof(old), .dwBufferBytes = 4096, .lpwfxFormat = (WAVEFORMATEX *)&good};
    OK(CALL(device, CreateSoundBuffer, (const DSBUFFERDESC *)&old, &buffer, NULL));
    DSBCAPS caps = {.dwSize = sizeof(caps)};
    OK(CALL(buffer, GetCaps, &caps));
    CHECK(caps.dwBufferBytes == 4096 && !(caps.dwFlags & DSBCAPS_PRIMARYBUFFER));
    CHECK(CALL(buffer, SetVolume, -100) == DSERR_CONTROLUNAVAIL);
    CHECK(CALL(buffer, SetPan, 100) == DSERR_CONTROLUNAVAIL);
    CHECK(CALL(buffer, SetFrequency, 22050) == DSERR_CONTROLUNAVAIL);
    void *none = &none;
    CHECK(CALL(buffer, QueryInterface, &IID_IDirectSoundNotify, &none) == E_NOINTERFACE && !none);
    IDirectSoundBuffer8 *newer = NULL;
    OK(CALL(buffer, QueryInterface, &IID_IDirectSoundBuffer8, (void **)&newer));
    CALL(newer, Release);
    RELEASE(buffer);

    buffer = constant(device, 1024, 0, 0, DSBCAPS_CTRLDEFAULT);
    LONG level = 1;
    DWORD frequency = 0;
    CHECK(CALL(buffer, SetVolume, 1) == DSERR_INVALIDPARAM && CALL(buffer, SetVolume, -10001) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, SetPan, 10001) == DSERR_INVALIDPARAM && CALL(buffer, SetPan, -10001) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, SetFrequency, 99) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, SetFrequency, 200001) == DSERR_INVALIDPARAM);
    OK(CALL(buffer, SetVolume, -1234));
    OK(CALL(buffer, GetVolume, &level));
    CHECK(level == -1234);
    OK(CALL(buffer, SetPan, 567));
    OK(CALL(buffer, GetPan, &level));
    CHECK(level == 567);
    OK(CALL(buffer, SetFrequency, 22050));
    OK(CALL(buffer, GetFrequency, &frequency));
    CHECK(frequency == 22050);
    OK(CALL(buffer, SetFrequency, DSBFREQUENCY_ORIGINAL));
    OK(CALL(buffer, GetFrequency, &frequency));
    CHECK(frequency == Rate);

    void *at = NULL;
    DWORD bytes = 0;
    CHECK(CALL(buffer, Lock, 4096, 4, &at, &bytes, NULL, NULL, 0) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, Lock, 0, 4100, &at, &bytes, NULL, NULL, 0) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, Lock, 4096, 0, &at, &bytes, NULL, NULL, 0) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, Lock, 0, 4, &at, &bytes, NULL, NULL, 4) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, Lock, 0, 4, NULL, &bytes, NULL, NULL, 0) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, SetCurrentPosition, 4096) == DSERR_INVALIDPARAM);
    CHECK(status(buffer) == 0);
    RELEASE(buffer);
    RELEASE(device);
}

// GetFormat returns exactly these bytes, or as many as fit.
static void check_format(IDirectSoundBuffer *buffer, const void *expected, DWORD size)
{
    BYTE got[48];
    DWORD bytes = 0;
    OK(CALL(buffer, GetFormat, NULL, 0, &bytes));
    CHECK(bytes == size);
    for (DWORD room = size - 1; room <= sizeof(got); room += sizeof(got) - size + 1) {
        const DWORD count = room < size ? room : size;
        for (DWORD i = 0; i < sizeof(got); ++i) got[i] = 0xa5;
        OK(CALL(buffer, GetFormat, (WAVEFORMATEX *)got, room, &bytes));
        CHECK(bytes == count);
        for (DWORD i = 0; i < sizeof(got); ++i) CHECK(got[i] == (i < count ? ((const BYTE *)expected)[i] : 0xa5));
    }
}

static void check_accepted(IDirectSound8 *device, const void *format, const void *expected, DWORD size)
{
    IDirectSoundBuffer *buffer = NULL, *copy = NULL;
    OK(try_format(device, format, 4096, 0, &buffer));
    check_format(buffer, expected, size);
    OK(CALL(device, DuplicateSoundBuffer, buffer, &copy));
    RELEASE(buffer);
    check_format(copy, expected, size);
    RELEASE(copy);
}

static void test_format_rules(void)
{
    IDirectSound8 *device = open_device();
    for (WORD bits = 8; bits <= 32; bits *= 2)
        for (WORD channels = 1; channels <= 2; ++channels) {
            const WAVEFORMATEX plain = bits == 32 ? ieee(channels, Rate) : pcm(channels, Rate, bits);
            WAVEFORMATEXTENSIBLE wide = extend(plain);
            check_accepted(device, &plain, &plain, sizeof(plain));
            check_accepted(device, &wide, &wide, sizeof(wide));
            wide.dwChannelMask = 0; // Unspecified
            check_accepted(device, &wide, &wide, sizeof(wide));
        }
    const WAVEFORMATEX reported = pcm(2, Rate, 16);
    WAVEFORMATEX old = reported;
    old.cbSize = 0xffff; // What follows a PCMWAVEFORMAT is not part of it.
    check_accepted(device, &old, &reported, sizeof(reported));

    IDirectSoundBuffer *buffer = NULL;
#define REFUSED(format, ...) do { \
    __typeof__(format) bad = format; \
    __VA_ARGS__; \
    CHECK(try_format(device, &bad, 4096, 0, &buffer) == DSERR_BADFORMAT && !buffer); \
} while (0)
    WAVEFORMATEX plain = ieee(2, Rate);
    REFUSED(plain, bad.wFormatTag = WAVE_FORMAT_PCM); // 32-bit integers
    REFUSED(plain, bad.wFormatTag = WAVE_FORMAT_EXTENSIBLE); // Without the extension
    REFUSED(plain, bad.cbSize = 2);
    REFUSED(plain, bad.nChannels = 1);
    REFUSED(plain, bad.nBlockAlign = 4);
    REFUSED(plain, bad.nAvgBytesPerSec -= 1);
    REFUSED(plain, bad.nSamplesPerSec = 99, bad.nAvgBytesPerSec = 99 * 8);
    REFUSED(plain, bad.wBitsPerSample = 16, bad.nBlockAlign = 4, bad.nAvgBytesPerSec = Rate * 4);
    REFUSED(plain, bad.wBitsPerSample = 64, bad.nBlockAlign = 16, bad.nAvgBytesPerSec = Rate * 16);
    WAVEFORMATEXTENSIBLE wide = extend(plain);
    REFUSED(wide, bad.Format.cbSize = 0);
    REFUSED(wide, bad.Format.cbSize = 21);
    REFUSED(wide, bad.Format.cbSize = 24);
    REFUSED(wide, bad.Format.nBlockAlign = 4);
    REFUSED(wide, bad.Format.nAvgBytesPerSec += 1);
    REFUSED(wide, bad.Samples.wValidBitsPerSample = 0);
    REFUSED(wide, bad.Samples.wValidBitsPerSample = 24);
    REFUSED(wide, bad.Samples.wValidBitsPerSample = 33);
    REFUSED(wide, bad.dwChannelMask = 1); // Fewer speakers than channels,
    REFUSED(wide, bad.dwChannelMask = 7); // more,
    REFUSED(wide, bad.dwChannelMask = 0x30); // and others: back left and right
    REFUSED(wide, bad.SubFormat.Data1 = WAVE_FORMAT_PCM);
    REFUSED(wide, bad.SubFormat.Data1 = WAVE_FORMAT_ADPCM);
    REFUSED(wide, bad.SubFormat.Data1 |= 0x10000);
    REFUSED(wide, bad.SubFormat.Data2 = 1);
    REFUSED(wide, bad.SubFormat.Data3 = 0);
    REFUSED(wide, bad.SubFormat.Data4[7] ^= 1);
    wide = extend(pcm(1, Rate, 16));
    REFUSED(wide, bad.Samples.wValidBitsPerSample = 12);
    REFUSED(wide, bad.dwChannelMask = 3);
    REFUSED(wide, bad.SubFormat.Data1 = WAVE_FORMAT_IEEE_FLOAT);
#undef REFUSED
    CHECK(try_format(device, &plain, 4100, 0, &buffer) == DSERR_INVALIDPARAM && !buffer); // Half a frame
    RELEASE(device);
}

static HRESULT try_play(void)
{
    IDirectSound8 *device = NULL;
    IDirectSoundBuffer *buffer = NULL;
    HRESULT result = DirectSoundCreate8(NULL, &device, NULL);
    if (FAILED(result)) {
        CHECK(!device);
        return result;
    }
    result = CALL(device, SetCooperativeLevel, window, DSSCL_PRIORITY);
    if (SUCCEEDED(result)) result = try_create(device, pcm(2, Rate, 16), 400, 0, &buffer);
    if (SUCCEEDED(result)) result = CALL(buffer, Play, 0, 0, 0);
    if (buffer) CHECK(CALL(buffer, Release) == 0);
    CHECK(CALL(device, Release) == 0);
    return result;
}

// Whichever call opens the device must report that it cannot.
static void test_denied(void)
{
    host.hold = false;
    host.granted = false;
    CHECK(try_play() == DSERR_NODRIVER);
    check_released();
    host.granted = true;
    host.foreign = true;
    CHECK(try_play() == DSERR_ALLOCATED);
    check_released();
    host.foreign = false;
    OK(try_play());
}

// --- samples ----------------------------------------------------------------

static int noise(DWORD index)
{
    const uint32_t bits = (index + 1) * 2654435761u;
    return (int)(bits >> 16) % 20001 - 10000;
}

// The value that sample `index` contributes at full volume
static int sample(DWORD index, WORD bits) { return bits == 8 ? noise(index) / 79 * 256 : noise(index); }

// 32 bits are float.
static void fill(DWORD first, DWORD samples, WORD bits)
{
    for (DWORD i = 0; i < samples; ++i) {
        if (bits == 32) put_float(i, (float)noise(first + i) / 32768);
        else if (bits == 16) put16(i, noise(first + i));
        else data[i] = (BYTE)(noise(first + i) / 79 + 128);
    }
}

// Every format, added to another voice, for exactly its length
static void test_formats(void)
{
    enum { Frames = 1500 };
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *background = constant(device, 777, 100, -200, 0); // Loops within a period.
    for (WORD bits = 8; bits <= 32; bits *= 2) {
        for (int kind = 0; kind < 4; ++kind) { // Mono and stereo, plain and extensible
            const WORD channels = (WORD)(1 + kind % 2);
            const WAVEFORMATEX plain = bits == 32 ? ieee(channels, Rate) : pcm(channels, Rate, bits);
            const WAVEFORMATEXTENSIBLE wide = extend(plain);
            fill(0, Frames * channels, bits);
            IDirectSoundBuffer *voice = create_format(device, kind < 2 ? (const void *)&plain : &wide,
                                                      Frames * channels * bits / 8, 0);
            start(background, DSBPLAY_LOOPING);
            OK(CALL(voice, Play, 0, 0, 0));
            advance(Startup + Frames + 500);
            const DWORD at = find_change(100, -200);
            for (DWORD i = 0; i < Frames; ++i) {
                const DWORD index = i * channels;
                CHECK(captured(at + i, 0) == 100 + sample(index, bits));
                CHECK(captured(at + i, 1) == -200 + sample(index + channels - 1, bits));
            }
            for (DWORD i = Frames; i < Frames + 500; ++i)
                CHECK(captured(at + i, 0) == 100 && captured(at + i, 1) == -200);
            host.hold = false; // Its end may be submitted but not consumed.
            EVENTUALLY(status(voice) == 0);
            stop(background);
            RELEASE(voice);
        }
    }
    RELEASE(background);
    RELEASE(device);
}

// Mono `source` at `rate`, against linear interpolation
static void check_resampled(IDirectSoundBuffer *voice, const int *source, DWORD frames, DWORD rate, BOOL looping)
{
    const DWORD once = (DWORD)((uint64_t)(frames - 1) * Rate / rate), count = looping ? once * 3 : once;
    start(voice, looping ? DSBPLAY_LOOPING : 0);
    if (!looping) host.hold = false;
    else advance(Startup + count);
    EVENTUALLY(captured_frames() >= count + Startup || (!looping && status(voice) == 0));
    const DWORD at = find_change(0, 0);
    CHECK(at + count <= captured_frames());
    for (DWORD i = 0; i < count; ++i) {
        const uint64_t position = (uint64_t)i * rate;
        const DWORD index = (DWORD)(position / Rate);
        const double fraction = (double)(position % Rate) / Rate;
        const double expected = source[index % frames] * (1 - fraction) + source[(index + 1) % frames] * fraction;
        const double error = captured(at + i, 0) - expected;
        CHECK(error >= -1 && error <= 1);
        CHECK(captured(at + i, 1) == captured(at + i, 0));
    }
    stop(voice);
    OK(CALL(voice, SetCurrentPosition, 0));
}

static void test_resampling(void)
{
    enum { Frames = 600 };
    static int source[Frames];
    IDirectSound8 *device = open_device();
    for (DWORD i = 0; i < Frames; ++i) put16(i, source[i] = noise(i));
    IDirectSoundBuffer *half = create(device, pcm(1, 24000, 16), Frames * 2, 0);
    check_resampled(half, source, Frames, 24000, FALSE);
    check_resampled(half, source, Frames, 24000, TRUE); // Also between the last frame and the first
    RELEASE(half);
    IDirectSoundBuffer *slowed = create(device, pcm(1, Rate, 16), Frames * 2, DSBCAPS_CTRLFREQUENCY);
    OK(CALL(slowed, SetFrequency, 24000));
    check_resampled(slowed, source, Frames, 24000, FALSE);
    RELEASE(slowed);
    fill(0, Frames, 32);
    IDirectSoundBuffer *real = create(device, ieee(1, Rate), Frames * 4, DSBCAPS_CTRLFREQUENCY);
    OK(CALL(real, SetFrequency, 24000));
    check_resampled(real, source, Frames, 24000, FALSE);
    check_resampled(real, source, Frames, 24000, TRUE);
    RELEASE(real);

    // Gentle slopes, so that a small error in the ratio is no large error in the value
    for (DWORD i = 0; i < Frames; ++i) put16(i, source[i] = 1000 + 16 * (int)(i & 32 ? 32 - (i & 31) : i & 31));
    IDirectSoundBuffer *music = create(device, pcm(1, 44100, 16), Frames * 2, 0);
    check_resampled(music, source, Frames, 44100, FALSE);
    RELEASE(music);
    RELEASE(device);
}

static void test_mixing(void)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *first = constant(device, 1024, 30000, -30000, 0);
    IDirectSoundBuffer *second = constant(device, 500, 30000, -30000, 0);
    IDirectSoundBuffer *opposite = constant(device, 333, -30000, 30000, 0);
    start(first, DSBPLAY_LOOPING);
    check_settled(30000, -30000, 0);
    OK(CALL(second, Play, 0, 0, DSBPLAY_LOOPING));
    check_settled(32767, -32768, 0);
    OK(CALL(opposite, Play, 0, 0, DSBPLAY_LOOPING)); // Only the sum of all voices is clipped.
    check_settled(30000, -30000, 0);
    stop(second);
    stop(first);
    stop(opposite);
    RELEASE(first);
    RELEASE(second);
    RELEASE(opposite);

    static const struct { LONG volume, pan; int left, right; } levels[] = {
        {0, 0, 20000, -20000},
        {-600, 0, 10024, -10024},    // 10 ^ (-600 / 2000)
        {0, 1000, 6325, -20000},     // Right attenuates the left channel only,
        {0, -2000, 20000, -2000},    // and left the right one.
        {-600, 1000, 3170, -10024},
        {-600, DSBPAN_RIGHT, 0, -10024},
        {DSBVOLUME_MIN, 0, 0, 0},
        {0, 0, 20000, -20000},
    };
    IDirectSoundBuffer *voice = constant(device, 1024, 20000, -20000, DSBCAPS_CTRLVOLUME | DSBCAPS_CTRLPAN);
    start(voice, DSBPLAY_LOOPING);
    for (unsigned i = 0; i < sizeof(levels) / sizeof(*levels); ++i) {
        OK(CALL(voice, SetVolume, levels[i].volume));
        OK(CALL(voice, SetPan, levels[i].pan));
        check_settled(levels[i].left, levels[i].right, levels[i].volume || levels[i].pan ? 1 : 0);
    }
    stop(voice);
    RELEASE(voice);
    RELEASE(device);
}

static IDirectSoundBuffer *constant_float(IDirectSound8 *device, float left, float right)
{
    enum { Frames = 1024 };
    for (DWORD i = 0; i < Frames; ++i) {
        put_float(i * 2, left);
        put_float(i * 2 + 1, right);
    }
    return create(device, ieee(2, Rate), Frames * 8, DSBCAPS_CTRLVOLUME | DSBCAPS_CTRLPAN);
}

// Float samples are rounded and clipped only once, after the controls and the mix.
static void test_float(void)
{
    static const struct { float value; int expected; } edges[] = {
        {1.0f, 32767}, {-1.0f, -32768}, {32767.0f / 32768, 32767}, {0.5f, 16384}, {-0.25f, -8192},
        {1.0f / 32768, 1}, {-1.0f / 32768, -1}, {0.6f / 32768, 1}, {-0.6f / 32768, -1}, {0.4f / 32768, 0},
        {-0.4f / 32768, 0}, {1.5f, 32767}, {-8.0f, -32768}, {0x1.fffffep127f, 32767}, {-0x1.fffffep127f, -32768},
        {__builtin_nanf(""), 0}, {__builtin_inff(), 0}, {-__builtin_inff(), 0}, {0x1p-149f, 0}, {-0.0f, 0}, {0.25f, 8192},
    };
    enum { Count = sizeof(edges) / sizeof(*edges) };
    IDirectSound8 *device = open_device();
    for (DWORD i = 0; i < Count; ++i) put_float(i, edges[i].value);
    IDirectSoundBuffer *voice = create(device, ieee(1, Rate), Count * 4, 0), *copy = NULL;
    start(voice, 0);
    host.hold = false;
    EVENTUALLY(status(voice) == 0);
    drain();
    const DWORD at = find_change(0, 0);
    CHECK(at + Count < captured_frames());
    for (DWORD i = 0; i < Count; ++i)
        CHECK(captured(at + i, 0) == edges[i].expected && captured(at + i, 1) == edges[i].expected);
    CHECK(captured(at + Count, 0) == 0 && captured(at + Count, 1) == 0);
    RELEASE(voice);

    // Overrange samples are attenuated, not clipped first. A duplicate has its own controls.
    voice = constant_float(device, 4, -4);
    OK(CALL(voice, SetVolume, -2000));
    OK(CALL(device, DuplicateSoundBuffer, voice, &copy));
    OK(CALL(voice, SetVolume, DSBVOLUME_MIN));
    start(copy, DSBPLAY_LOOPING);
    OK(CALL(voice, Play, 0, 0, DSBPLAY_LOOPING));
    check_settled(13107, -13107, 1);
    OK(CALL(copy, SetPan, 1000));
    check_settled(4145, -13107, 1);
    OK(CALL(copy, SetPan, 0));
    OK(CALL(copy, SetVolume, 0));
    check_settled(32767, -32768, 0);
    stop(voice);
    stop(copy);
    RELEASE(voice);
    RELEASE(copy);

    // Only the sum with a PCM voice is in range.
    voice = constant_float(device, 1.5f, -1.5f);
    IDirectSoundBuffer *opposite = constant(device, 333, -30000, 30000, 0);
    start(voice, DSBPLAY_LOOPING);
    OK(CALL(opposite, Play, 0, 0, DSBPLAY_LOOPING));
    check_settled(19152, -19152, 0);
    stop(voice);
    stop(opposite);
    RELEASE(voice);
    RELEASE(opposite);

    // Sums of the largest samples saturate instead of wrapping.
    voice = constant_float(device, 0x1.fffffep127f, -0x1.fffffep127f);
    OK(CALL(device, DuplicateSoundBuffer, voice, &copy));
    start(voice, DSBPLAY_LOOPING);
    OK(CALL(copy, Play, 0, 0, DSBPLAY_LOOPING));
    check_settled(32767, -32768, 0);
    stop(voice);
    stop(copy);
    RELEASE(voice);
    RELEASE(copy);

    // Four quarters of a 16-bit step, each of which alone rounds to nothing
    IDirectSoundBuffer *quarters[4] = {constant_float(device, 0.25f / 32768, -0.25f / 32768)};
    for (int i = 1; i < 4; ++i) OK(CALL(device, DuplicateSoundBuffer, quarters[0], &quarters[i]));
    start(quarters[0], DSBPLAY_LOOPING);
    check_settled(0, 0, 0);
    for (int i = 1; i < 4; ++i) OK(CALL(quarters[i], Play, 0, 0, DSBPLAY_LOOPING));
    check_settled(1, -1, 0);
    for (int i = 0; i < 4; ++i) stop(quarters[i]);
    for (int i = 0; i < 4; ++i) RELEASE(quarters[i]);
    RELEASE(device);
}

// Played explicitly, the primary buffer runs over silence. Its gains apply to every voice.
static void test_primary_play(void)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *primary = NULL;
    const DSBUFFERDESC description = {
        .dwSize = sizeof(description), .dwFlags = DSBCAPS_PRIMARYBUFFER | DSBCAPS_CTRLVOLUME | DSBCAPS_CTRLPAN,
    };
    OK(CALL(device, CreateSoundBuffer, &description, &primary, NULL));
    DSBCAPS caps = {.dwSize = sizeof(caps)};
    OK(CALL(primary, GetCaps, &caps));
    CHECK(caps.dwBufferBytes == PrimaryBytes); // More than four periods, so its cursors stay apart.
    CHECK(status(primary) == 0 && play_cursor(primary) == 0);

    // Only consumption moves the cursor, not time or submission.
    start(primary, DSBPLAY_LOOPING);
    host.skew += 1000;
    Sleep(20);
    CHECK(status(primary) == (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING));
    CHECK(play_cursor(primary) == 0 && write_cursor(primary) == QueueBytes);
    CHECK(host.submissions == Periods && host.consumed == 0);
    advance(6 * Period);
    EVENTUALLY(play_cursor(primary) == host.consumed % PrimaryBytes);
    await_full();
    CHECK(play_cursor(primary) == host.consumed % PrimaryBytes);
    CHECK(write_cursor(primary) == host.bytes % PrimaryBytes);
    stop(primary);
    drain();
    CHECK(host.consumed == host.bytes && play_cursor(primary) == host.consumed % PrimaryBytes);
    for (DWORD i = 0; i < captured_frames(); ++i) CHECK(captured(i, 0) == 0 && captured(i, 1) == 0);

    IDirectSoundBuffer *voice = constant(device, 1024, 20000, -20000, 0);
    start(voice, DSBPLAY_LOOPING);
    check_settled(20000, -20000, 0);
    OK(CALL(primary, SetVolume, -600));
    check_settled(10024, -10024, 1);
    OK(CALL(primary, SetPan, 1000));
    check_settled(3170, -10024, 1);
    stop(voice);
    RELEASE(voice);
    RELEASE(primary);
    RELEASE(device);
}

// --- locks, cursors and transport -------------------------------------------

// Duplicates share samples, but neither their locks nor their transport.
static void test_duplicate(void)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *original = constant(device, 1024, 1000, -1000, 0), *copy = NULL;
    OK(CALL(device, DuplicateSoundBuffer, original, &copy));
    CHECK(copy && copy != original);
    start(copy, DSBPLAY_LOOPING);
    CHECK(status(original) == 0);
    check_settled(1000, -1000, 0);

    void *at = NULL, *other = NULL;
    DWORD bytes = 0, otherBytes = 0;
    OK(CALL(original, Lock, 0, 0, &at, &bytes, NULL, NULL, DSBLOCK_ENTIREBUFFER));
    CHECK(at && bytes == 1024 * FrameBytes);
    for (DWORD i = 0; i < bytes / 2; ++i) ((int16_t *)at)[i] = i & 1 ? 600 : 500;
    CHECK(CALL(copy, Unlock, at, bytes, NULL, 0) == DSERR_INVALIDCALL); // Not its lock
    CHECK(CALL(original, Unlock, (BYTE *)at + 4, bytes - 4, NULL, 0) == DSERR_INVALIDPARAM);
    CHECK(CALL(original, Unlock, at, bytes + 4, NULL, 0) == DSERR_INVALIDPARAM);
    OK(CALL(copy, Lock, 0, 4, &other, &otherBytes, NULL, NULL, 0));
    CHECK(other == at && otherBytes == 4 && *(int16_t *)other == 500); // Direct shared PCM ring, zero staging
    OK(CALL(copy, Unlock, other, otherBytes, NULL, 0));
    CHECK(CALL(copy, Unlock, other, otherBytes, NULL, 0) == DSERR_INVALIDCALL);
    OK(CALL(original, Unlock, at, bytes, NULL, 0));
    check_settled(500, 600, 0);

    RELEASE(original);
    hold();
    check_settled(500, 600, 0);
    for (DWORD i = 0; i < 2048; ++i) put16(i, i & 1 ? 800 : 700);
    write(copy, 0, data, 1024 * FrameBytes);
    check_settled(700, 800, 0);
    stop(copy);
    RELEASE(copy);
    RELEASE(device);
}

enum { PartFrames = 256, PartBytes = PartFrames * FrameBytes, Parts = 4 };

static BYTE *lock_region(IDirectSoundBuffer *buffer, DWORD offset, DWORD bytes)
{
    void *at = NULL;
    DWORD got = ~0u;
    OK(CALL(buffer, Lock, offset, bytes, &at, &got, NULL, NULL, 0));
    CHECK(at && got == bytes);
    return at;
}

static HRESULT unlock(IDirectSoundBuffer *buffer, BYTE *at, DWORD bytes)
{
    return CALL(buffer, Unlock, at, bytes, NULL, 0);
}

static void set_parts(BYTE *at, int parts, int value)
{
    for (int i = 0; i < parts * PartFrames * 2; ++i) ((int16_t *)at)[i] = (int16_t)value;
}

// Play a stopped buffer once, from its start, which must not be silent. Returns where it was captured.
static DWORD play_once(IDirectSoundBuffer *buffer)
{
    start(buffer, 0);
    host.hold = false;
    EVENTUALLY(status(buffer) == 0);
    drain();
    const DWORD at = find_change(0, 0);
    CHECK(at + Parts * PartFrames <= captured_frames());
    return at;
}

// What is published, in each quarter of the buffer
static void check_parts(IDirectSoundBuffer *buffer, int a, int b, int c, int d)
{
    const DWORD at = play_once(buffer);
    for (DWORD i = 0; i < Parts * PartFrames; ++i) {
        const DWORD part = i / PartFrames;
        const int expected = part == 0 ? a : part == 1 ? b : part == 2 ? c : d;
        CHECK(captured(at + i, 0) == expected && captured(at + i, 1) == expected);
    }
}

// Locks may overlap. All point directly into the shared zero-copy PCM ring (no staging buffer,
// no marks bitmap allocation, and 0 publish copies on Unlock).
static void test_locks(void)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = constant(device, Parts * PartFrames, 100, 100, 0), *copy = NULL;
    OK(CALL(device, DuplicateSoundBuffer, buffer, &copy));
    const int blocks = *bridge->blocks;

    // Nested in one buffer: only the spare Region is allocated (no marks bitmap!)
    BYTE *const all = lock_region(buffer, 0, Parts * PartBytes);
    CHECK(*bridge->blocks == blocks); // A single lock does not use the heap.
    BYTE *inner = lock_region(buffer, PartBytes, 2 * PartBytes);
    CHECK(inner == all + PartBytes);
    CHECK(*bridge->blocks == blocks + 1); // Only the second Region, no marks bitmap.
    set_parts(all + PartBytes, 1, 200);
    CHECK(*(int16_t *)inner == 200);
    set_parts(inner, 2, 300);
    CHECK(*(int16_t *)(all + PartBytes) == 300);
    set_parts(all, 1, 900);
    OK(unlock(buffer, inner, 2 * PartBytes));
    CHECK(*bridge->blocks == blocks);
    OK(unlock(buffer, all, 0));
    check_parts(buffer, 900, 300, 300, 100); // Direct ring writes are immediately audible (0 copies)

    // Partly overlapping, through duplicates: 0 heap allocations (each uses its own inline Region)
    BYTE *first = lock_region(buffer, 0, 2 * PartBytes), *second = lock_region(copy, PartBytes, 2 * PartBytes);
    CHECK(*bridge->blocks == blocks); // Each has room for one lock, no bitmap allocated.
    CHECK(second == first + PartBytes);
    set_parts(first, 2, 400);
    CHECK(*(int16_t *)second == 400);
    set_parts(second + PartBytes, 1, 500);
    OK(unlock(buffer, first, 2 * PartBytes));
    CHECK(unlock(buffer, second, 2 * PartBytes) == DSERR_INVALIDCALL); // The copy's lock
    OK(unlock(copy, second, 2 * PartBytes));
    check_parts(buffer, 400, 400, 500, 100);

    // Disjoint
    first = lock_region(buffer, 0, PartBytes);
    second = lock_region(buffer, 3 * PartBytes, PartBytes);
    CHECK(second == first + 3 * PartBytes);
    set_parts(first, 1, 600);
    set_parts(second, 1, 700);
    OK(unlock(buffer, first, PartBytes));
    OK(unlock(buffer, second, PartBytes));
    check_parts(buffer, 600, 400, 500, 700);

    // The lengths tell locks at one offset apart, and errors end none of them.
    first = lock_region(buffer, 0, PartBytes);
    CHECK(lock_region(buffer, 0, PartBytes) == first && lock_region(buffer, 0, 2 * PartBytes) == first);
    CHECK(unlock(buffer, first + 2, PartBytes) == DSERR_INVALIDPARAM);
    CHECK(unlock(buffer, first, 2 * PartBytes + 1) == DSERR_INVALIDPARAM);
    CHECK(unlock(buffer, NULL, 0) == DSERR_INVALIDPARAM);
    CHECK(CALL(buffer, Unlock, first, PartBytes, first, 4) == DSERR_INVALIDPARAM); // Did not wrap
    CHECK(CALL(buffer, Unlock, first, PartBytes, first + 4, 4) == DSERR_INVALIDPARAM);
    CHECK(unlock(copy, first, PartBytes) == DSERR_INVALIDCALL);
    OK(unlock(buffer, first, PartBytes));
    OK(unlock(buffer, first, PartBytes));
    OK(unlock(buffer, first, 2 * PartBytes)); // Needs the longest.
    CHECK(unlock(buffer, first, PartBytes) == DSERR_INVALIDCALL);
    CHECK(*bridge->blocks == blocks);

    // Empty
    first = lock_region(buffer, PartBytes, 0);
    CHECK(first == all + PartBytes && lock_region(buffer, PartBytes, PartBytes) == first);
    CHECK(lock_region(buffer, PartBytes, 0) == first);
    OK(unlock(buffer, first, 0));
    OK(unlock(buffer, first, 0));
    set_parts(first, 1, 450);
    OK(unlock(buffer, first, PartBytes)); // Neither of those ended this one.
    CHECK(unlock(buffer, first, 0) == DSERR_INVALIDCALL);
    CHECK(lock_region(buffer, Parts * PartBytes - 1, 0) == all + Parts * PartBytes - 1);
    OK(unlock(buffer, all + Parts * PartBytes - 1, 0));
    check_parts(buffer, 600, 450, 500, 700);

    // Wrapped, with a lock inside the second part
    void *head = NULL, *tail = NULL;
    DWORD headBytes = 0, tailBytes = 0;
    OK(CALL(buffer, Lock, 3 * PartBytes, 2 * PartBytes, &head, &headBytes, &tail, &tailBytes, 0));
    CHECK(head == all + 3 * PartBytes && headBytes == PartBytes && tail == all && tailBytes == PartBytes);
    inner = lock_region(copy, 0, PartBytes);
    set_parts(head, 1, 750);
    set_parts(tail, 1, 650);
    OK(CALL(buffer, Unlock, head, headBytes, tail, tailBytes));
    OK(unlock(copy, inner, 0));
    check_parts(buffer, 650, 450, 500, 750);

    // Single samples, at odd offsets
    enum { From = PartFrames * 2 + 1, Count = 7 };
    inner = lock_region(buffer, From * 2, Count * 2);
    for (int i = 0; i < Count; ++i) ((int16_t *)inner)[i] = 1234;
    OK(unlock(buffer, inner, Count * 2));
    const DWORD at = play_once(buffer);
    for (int i = From - 1; i <= From + Count; ++i)
        CHECK(captured(at + (DWORD)i / 2, i & 1) == (i >= From && i < From + Count ? 1234 : 450));
    inner = lock_region(buffer, PartBytes, PartBytes);
    set_parts(inner, 1, 450);
    OK(unlock(buffer, inner, PartBytes));

    // Release abandons the copy's locks cleanly without affecting the remaining duplicate.
    lock_region(copy, 0, Parts * PartBytes);
    lock_region(copy, 0, Parts * PartBytes);
    lock_region(copy, 2 * PartBytes, PartBytes);
    first = lock_region(buffer, 2 * PartBytes, PartBytes);
    second = lock_region(buffer, 0, PartBytes);
    set_parts(first, 1, 800);
    OK(unlock(buffer, first, PartBytes));
    RELEASE(copy);
    check_parts(buffer, 650, 450, 800, 750);
    set_parts(second, 1, 660);
    OK(unlock(buffer, second, PartBytes)); // Unaffected by that Release
    check_parts(buffer, 660, 450, 800, 750);

    // The last reference frees whatever is still locked.
    lock_region(buffer, 0, PartBytes);
    lock_region(buffer, 0, 2 * PartBytes);
    RELEASE(buffer);

    // Before anything is written, a lock shows silence.
    OK(try_create(device, pcm(1, Rate, 8), 400, 0, &buffer));
    first = lock_region(buffer, 0, 400);
    for (int i = 0; i < 400; ++i) CHECK(first[i] == 0x80);
    OK(unlock(buffer, first, 400));
    RELEASE(buffer);
    RELEASE(device);
}

// A Lock that fails gives nothing and leaves no heap block behind.
static void refuse_lock(IDirectSoundBuffer *buffer, DWORD offset, DWORD bytes, HRESULT expected)
{
    const int blocks = *bridge->blocks;
    void *at = data;
    DWORD got = ~0u;
    CHECK(CALL(buffer, Lock, offset, bytes, &at, &got, NULL, NULL, 0) == expected);
    CHECK(!at && !got && *bridge->blocks == blocks);
}

// Zero-copy shared PCM ring needs NO marks bitmap on the heap. Only a second simultaneous lock on
// the same buffer allocates a Region node.
static void test_lock_heap(void)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = constant(device, Parts * PartFrames, 100, 100, 0), *copy = NULL;
    OK(CALL(device, DuplicateSoundBuffer, buffer, &copy));
    const int blocks = *bridge->blocks;
    int before = allocations;

    // Neither sequential locks, empty locks, nor one lock per duplicate allocate from the heap.
    BYTE *first = lock_region(copy, 0, PartBytes);
    OK(unlock(copy, first, PartBytes));
    BYTE *empty = lock_region(copy, PartBytes, 0);
    first = lock_region(buffer, 0, 2 * PartBytes);
    OK(unlock(copy, empty, 0));
    empty = lock_region(copy, PartBytes, 0);
    OK(unlock(copy, empty, 0));
    refuse_lock(copy, Parts * PartBytes, 4, DSERR_INVALIDPARAM);
    refuse_lock(copy, 0, Parts * PartBytes + 4, DSERR_INVALIDPARAM);
    CHECK(allocations == before && *bridge->blocks == blocks);

    // Concurrent lock on duplicate also allocates 0 heap blocks (no marks bitmap!)
    allowance = 0;
    BYTE *second = lock_region(copy, PartBytes, 2 * PartBytes);
    CHECK(second == first + PartBytes && allocations == before && *bridge->blocks == blocks);

    // A second simultaneous lock on the SAME buffer needs a spare Region; OOM fails cleanly.
    refuse_lock(buffer, PartBytes, 2 * PartBytes, DSERR_OUTOFMEMORY);
    allowance = 1;
    BYTE *nested = lock_region(buffer, PartBytes, PartBytes);
    CHECK(nested == first + PartBytes && allowance == 0 && *bridge->blocks == blocks + 1);
    OK(unlock(buffer, nested, PartBytes));
    CHECK(*bridge->blocks == blocks);

    allowance = -1;
    set_parts(first, 2, 200);
    set_parts(second + PartBytes, 1, 300);
    OK(unlock(buffer, first, 2 * PartBytes));
    OK(unlock(copy, second, 2 * PartBytes));
    check_parts(buffer, 200, 200, 300, 100);

    RELEASE(buffer);
    CHECK(*bridge->blocks == blocks - 1);
    first = lock_region(copy, 0, 2 * PartBytes);
    second = lock_region(copy, PartBytes, PartBytes);
    CHECK(*bridge->blocks == blocks); // Only the spare Region
    set_parts(first, 2, 500);
    OK(unlock(copy, first, 2 * PartBytes));
    check_parts(copy, 500, 500, 300, 100);
    RELEASE(copy);
    CHECK(*bridge->blocks == blocks - 3); // Both buffers and the shared ring storage
    RELEASE(device);
}

// Explicit zero-copy verification: 0 staging->Samples publish copies, direct ring pointers,
// monotonic SPSC cursor + doorbell increments on Unlock().
static void test_zero_copy_ring(void)
{
    int64_t publishBefore = -1, commitsBefore = -1, doorbellsBefore = -1;
    RbtDsQueryStats(&publishBefore, &commitsBefore, &doorbellsBefore);
    CHECK(publishBefore == 0);

    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = constant(device, Parts * PartFrames, 123, -123, 0);
    IDirectSoundBuffer *dup = NULL;
    OK(CALL(device, DuplicateSoundBuffer, buffer, &dup));

    void *p1 = NULL, *p2 = NULL;
    DWORD b1 = 0, b2 = 0;
    OK(CALL(buffer, Lock, 0, Parts * PartBytes, &p1, &b1, NULL, NULL, 0));
    OK(CALL(dup, Lock, 0, Parts * PartBytes, &p2, &b2, NULL, NULL, 0));
    CHECK(p1 != NULL && p1 == p2 && b1 == Parts * PartBytes && b2 == Parts * PartBytes);
    set_parts((BYTE *)p1, Parts, 777);
    OK(CALL(buffer, Unlock, p1, b1, NULL, 0));
    OK(CALL(dup, Unlock, p2, 0, NULL, 0)); // 0 bytes reported -> no extra doorbell

    int64_t publishAfter = -1, commitsAfter = -1, doorbellsAfter = -1;
    RbtDsQueryStats(&publishAfter, &commitsAfter, &doorbellsAfter);
    CHECK(publishAfter == 0); // Strict 0 publish staging copies!
    CHECK(commitsAfter == commitsBefore + 2); // constant() write + p1 unlock
    CHECK(doorbellsAfter == doorbellsBefore + 2);

    check_parts(buffer, 777, 777, 777, 777);

    RbtDsQueryStats(&publishAfter, &commitsAfter, &doorbellsAfter);
    CHECK(publishAfter == 0);

    RELEASE(dup);
    RELEASE(buffer);
    RELEASE(device);
}

enum { RingFrames = 8192, RingBytes = RingFrames * FrameBytes };

// Lock at the write cursor and compare with the ring's contents there. FALSE if the cursor moved.
static BOOL lock_at_cursor(IDirectSoundBuffer *buffer)
{
    void *at = NULL;
    DWORD bytes = 0;
    const DWORD before = write_cursor(buffer);
    OK(CALL(buffer, Lock, 12345, FrameBytes, &at, &bytes, NULL, NULL, DSBLOCK_FROMWRITECURSOR));
    CHECK(at && bytes == FrameBytes);
    const int left = *(const int16_t *)at;
    OK(CALL(buffer, Unlock, at, bytes, NULL, 0));
    if (write_cursor(buffer) != before) return FALSE;
    CHECK(left == noise(before / 2));
    return TRUE;
}

static void test_streaming(void)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *ring = NULL;
    OK(try_create(device, pcm(2, Rate, 16), RingBytes, 0, &ring));

    // Fill the ring with one lock that starts in its last quarter and wraps.
    void *first = NULL, *second = NULL;
    DWORD firstBytes = 0, secondBytes = 0;
    const DWORD offset = RingBytes / 4 * 3;
    OK(CALL(ring, Lock, offset, RingBytes, &first, &firstBytes, &second, &secondBytes, 0));
    CHECK(first && second && firstBytes == RingBytes / 4 && secondBytes == offset);
    for (DWORD i = 0; i < firstBytes / 2; ++i) ((int16_t *)first)[i] = (int16_t)noise(offset / 2 + i);
    for (DWORD i = 0; i < secondBytes / 2; ++i) ((int16_t *)second)[i] = (int16_t)noise(i);
    OK(CALL(ring, Unlock, first, firstBytes, second, secondBytes));
    OK(CALL(ring, Lock, 0, 0, &first, &firstBytes, &second, &secondBytes, DSBLOCK_ENTIREBUFFER));
    CHECK(first && firstBytes == RingBytes && !second && !secondBytes);
    for (DWORD i = 0; i < RingFrames * 2; ++i) CHECK(((const int16_t *)first)[i] == noise(i));
    OK(CALL(ring, Unlock, first, firstBytes, NULL, 0));
    OK(CALL(ring, Lock, offset, RingBytes / 2, &first, &firstBytes, NULL, NULL, 0));
    CHECK(firstBytes == RingBytes / 4); // Without a second pointer, only up to the end
    OK(CALL(ring, Unlock, first, firstBytes, NULL, 0));

    // While the first half of the ring, exactly four periods, is at the device, replace the second.
    _Static_assert(RingFrames / 2 == Startup, "nothing from the second half may be mixed yet");
    start(ring, DSBPLAY_LOOPING);
    CHECK(play_cursor(ring) == 0 && write_cursor(ring) == RingBytes / 2);
    EVENTUALLY(lock_at_cursor(ring));
    fill(100000, RingFrames, 16);
    write(ring, RingBytes / 2, data, RingBytes / 2);
    advance(Startup + 2 * RingFrames);
    const DWORD at = find_change(0, 0);
    for (DWORD i = 0; i < 2 * RingFrames; ++i) {
        const DWORD frame = i % RingFrames, half = RingFrames / 2;
        const DWORD index = frame < half ? frame * 2 : 100000 + (frame - half) * 2;
        CHECK(captured(at + i, 0) == noise(index) && captured(at + i, 1) == noise(index + 1));
    }
    stop(ring);
    RELEASE(ring);
    RELEASE(device);
}

// A held device is given four periods and no more. None of them moves a cursor until consumed.
static void test_pipeline(void)
{
    enum { Frames = 16384, Bytes = Frames * FrameBytes };
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = constant(device, Frames, 1000, -1000, 0);
    new_capture();
    OK(CALL(buffer, Play, 0, 0, DSBPLAY_LOOPING));
    int tries = 10000;
    while (host.depth < Periods && --tries) {
        CHECK(play_cursor(buffer) == 0); // Whatever has been submitted
        Sleep(1);
    }
    CHECK(tries);
    await_full();
    Sleep(20);
    CHECK(host.depth == Periods && host.submissions == Periods && host.bytes == QueueBytes);
    CHECK(host.consumed == 0 && play_cursor(buffer) == 0);

    // The same after some consumption: the queue is refilled, but the cursor stays.
    for (int i = 0; i < 3; ++i) {
        advance(3 * Period);
        const unsigned consumed = host.consumed;
        CHECK(consumed);
        EVENTUALLY(play_cursor(buffer) == consumed % Bytes);
        await_full();
        const unsigned bytes = host.bytes;
        Sleep(20);
        CHECK(host.depth == Periods && host.bytes == bytes && bytes == consumed + QueueBytes);
        CHECK(host.consumed == consumed && play_cursor(buffer) == consumed % Bytes);
    }
    stop(buffer);
    drain();
    CHECK(host.consumed == host.bytes);
    RELEASE(buffer);
    RELEASE(device);
}

static void test_position(void)
{
    enum { Frames = 16384, Bytes = Frames * FrameBytes, Short = 100, Seek = 1000 };
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = constant(device, Frames, 1000, 1000, 0);
    CHECK(play_cursor(buffer) == 0 && status(buffer) == 0);
    start(buffer, DSBPLAY_LOOPING);

    // Neither real nor apparent time plays anything.
    host.skew += 1000;
    Sleep(20);
    CHECK(status(buffer) == (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING));
    CHECK(play_cursor(buffer) == 0 && host.submissions == Periods && host.consumed == 0);
    CHECK(write_cursor(buffer) == QueueBytes);

    // All but the periods at the device has been played.
    advance(6 * Period);
    const DWORD silence = find_change(0, 0) * FrameBytes;
    EVENTUALLY(play_cursor(buffer) == (host.consumed - silence) % Bytes);
    stop(buffer);
    drain();
    const DWORD stopped = play_cursor(buffer);
    const unsigned submissions = host.submissions;
    Sleep(20);
    CHECK(host.submissions == submissions); // Nothing plays, so nothing is submitted.
    CHECK(play_cursor(buffer) == stopped && stopped % FrameBytes == 0);
    RELEASE(buffer);

    // A one-shot is playing until its last frame has been consumed.
    buffer = constant(device, Short, 1000, 1000, 0);
    start(buffer, 0);
    Sleep(20);
    CHECK(status(buffer) == DSBSTATUS_PLAYING && play_cursor(buffer) == 0);
    CHECK(host.submissions == 1 && host.depth == 1); // It fits in one period, and nothing follows.
    host.hold = false;
    EVENTUALLY(status(buffer) == 0);
    CHECK(play_cursor(buffer) == 0);
    drain();
    const DWORD at = find_change(0, 0);
    CHECK(at + Short <= captured_frames());
    for (DWORD i = at; i < captured_frames(); ++i) CHECK(captured(i, 0) == (i < at + Short ? 1000 : 0));
    RELEASE(buffer);

    // A seek rounds down to a whole frame, and playing starts there.
    fill(0, 2 * Seek * 2, 16);
    buffer = create(device, pcm(2, Rate, 16), 2 * Seek * FrameBytes, 0);
    OK(CALL(buffer, SetCurrentPosition, Seek * FrameBytes + 1));
    CHECK(play_cursor(buffer) == Seek * FrameBytes && write_cursor(buffer) == Seek * FrameBytes);
    start(buffer, 0);
    host.hold = false;
    EVENTUALLY(status(buffer) == 0);
    drain();
    const DWORD from = find_change(0, 0);
    CHECK(from + Seek <= captured_frames());
    for (DWORD i = 0; i < Seek; ++i)
        CHECK(captured(from + i, 0) == noise((Seek + i) * 2) && captured(from + i, 1) == noise((Seek + i) * 2 + 1));
    RELEASE(buffer);
    RELEASE(device);
}

// --- notifications ----------------------------------------------------------

static void set_notifications(IDirectSoundNotify *notify, DWORD offset, HANDLE reached, HANDLE stopped)
{
    const DSBPOSITIONNOTIFY positions[] = {{offset, reached}, {(DWORD)DSBPN_OFFSETSTOP, stopped}};
    OK(CALL(notify, SetNotificationPositions, 2, positions));
}

static void test_notify(void)
{
    enum { Frames = 4096 };
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = constant(device, Frames, 1000, 1000, DSBCAPS_CTRLPOSITIONNOTIFY);
    IDirectSoundNotify *notify = NULL;
    OK(CALL(buffer, QueryInterface, &IID_IDirectSoundNotify, (void **)&notify));
    HANDLE reached = CreateEventW(NULL, FALSE, FALSE, NULL), stopped = CreateEventW(NULL, FALSE, FALSE, NULL);
    const DSBPOSITIONNOTIFY outside = {Frames * FrameBytes, reached};
    CHECK(CALL(notify, SetNotificationPositions, 1, &outside) == DSERR_INVALIDPARAM);
    CHECK(CALL(notify, SetNotificationPositions, 1, NULL) == DSERR_INVALIDPARAM);

    // Signaled when the device has played that far, not when it was mixed or submitted
    set_notifications(notify, 1000 * FrameBytes, reached, stopped);
    _Static_assert(Frames == Startup, "all of the buffer fits in the device's queue");
    start(buffer, 0);
    await_full();
    CHECK(WaitForSingleObject(reached, 20) == WAIT_TIMEOUT && WaitForSingleObject(stopped, 0) == WAIT_TIMEOUT);
    host.hold = false;
    CHECK(WaitForSingleObject(reached, 10000) == WAIT_OBJECT_0);
    CHECK(WaitForSingleObject(stopped, 10000) == WAIT_OBJECT_0);
    CHECK(WaitForSingleObject(reached, 0) == WAIT_TIMEOUT); // Once
    EVENTUALLY(status(buffer) == 0);

    // Once in every loop, and Stop counts as stopping.
    start(buffer, DSBPLAY_LOOPING);
    host.hold = false;
    for (int i = 0; i < 3; ++i) CHECK(WaitForSingleObject(reached, 10000) == WAIT_OBJECT_0);
    CHECK(WaitForSingleObject(stopped, 0) == WAIT_TIMEOUT);
    stop(buffer);
    CHECK(WaitForSingleObject(stopped, 10000) == WAIT_OBJECT_0);
    drain();
    WaitForSingleObject(reached, 0);

    // Stopping disowns the periods at the device, so a position in the last of them is not reached.
    OK(CALL(buffer, SetCurrentPosition, 0));
    set_notifications(notify, 4000 * FrameBytes, reached, stopped);
    start(buffer, DSBPLAY_LOOPING);
    run_pending(stop_thread, buffer);
    CHECK(WaitForSingleObject(stopped, 10000) == WAIT_OBJECT_0);
    drain();
    CHECK(WaitForSingleObject(reached, 0) == WAIT_TIMEOUT);

    // Without positions, nothing is signaled.
    OK(CALL(notify, SetNotificationPositions, 0, NULL));
    start(buffer, 0);
    host.hold = false;
    EVENTUALLY(status(buffer) == 0);
    drain();
    CHECK(WaitForSingleObject(reached, 0) == WAIT_TIMEOUT &&WaitForSingleObject(stopped, 0) == WAIT_TIMEOUT);
    CALL(notify, Release);
    RELEASE(buffer);
    RELEASE(device);
    CloseHandle(reached);
    CloseHandle(stopped);
}

// Let a held one-shot end.
static void finish(IDirectSoundBuffer *buffer)
{
    host.hold = false;
    EVENTUALLY(status(buffer) == 0);
    drain();
}

static BOOL signaled(HANDLE event) { return WaitForSingleObject(event, 0) == WAIT_OBJECT_0; } // And resets it.

// Positions may be replaced and cleared while playing.
static void test_notify_playing(void)
{
    enum { Frames = 4096 };
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = constant(device, Frames, 1000, 1000, DSBCAPS_CTRLPOSITIONNOTIFY), *copy = NULL;
    IDirectSoundNotify *notify = NULL, *copyNotify = NULL;
    OK(CALL(buffer, QueryInterface, &IID_IDirectSoundNotify, (void **)&notify));
    HANDLE reached = CreateEventW(NULL, FALSE, FALSE, NULL), stopped = CreateEventW(NULL, FALSE, FALSE, NULL);
    HANDLE newReached = CreateEventW(NULL, FALSE, FALSE, NULL), newStopped = CreateEventW(NULL, FALSE, FALSE, NULL);
    const int blocks = *bridge->blocks;

    // A refused request changes nothing.
    set_notifications(notify, 1000 * FrameBytes, reached, stopped);
    start(buffer, 0);
    const DSBPOSITIONNOTIFY outside[] = {{0, newReached}, {Frames * FrameBytes, newReached}};
    CHECK(CALL(notify, SetNotificationPositions, 2, outside) == DSERR_INVALIDPARAM);
    CHECK(CALL(notify, SetNotificationPositions, 1, NULL) == DSERR_INVALIDPARAM);
    finish(buffer);
    CHECK(signaled(reached) && signaled(stopped) && !signaled(newReached));

    // The new positions count at once, and the old ones no longer.
    start(buffer, 0);
    set_notifications(notify, 3000 * FrameBytes, newReached, newStopped);
    CHECK(*bridge->blocks == blocks + 1); // The old array is gone.
    finish(buffer);
    CHECK(signaled(newReached) && signaled(newStopped));
    CHECK(!signaled(reached) && !signaled(stopped));

    start(buffer, 0);
    OK(CALL(notify, SetNotificationPositions, 0, NULL));
    CHECK(*bridge->blocks == blocks);
    finish(buffer);
    CHECK(!signaled(newReached) && !signaled(newStopped));

    // The same for Stop
    set_notifications(notify, 1000 * FrameBytes, reached, stopped);
    start(buffer, DSBPLAY_LOOPING);
    set_notifications(notify, 1000 * FrameBytes, newReached, newStopped);
    OK(CALL(buffer, Stop));
    CHECK(signaled(newStopped) && !signaled(stopped));
    drain();
    OK(CALL(buffer, SetCurrentPosition, 0));

    // A duplicate starts without positions, and its own are independent.
    set_notifications(notify, 1000 * FrameBytes, reached, stopped);
    OK(CALL(device, DuplicateSoundBuffer, buffer, &copy));
    OK(CALL(copy, QueryInterface, &IID_IDirectSoundNotify, (void **)&copyNotify));
    start(copy, 0);
    finish(copy);
    CHECK(!signaled(reached) && !signaled(stopped));
    set_notifications(copyNotify, 1000 * FrameBytes, newReached, newStopped);
    start(buffer, DSBPLAY_LOOPING);
    OK(CALL(copy, Play, 0, 0, DSBPLAY_LOOPING));
    stop(copy);
    CHECK(signaled(newStopped) && !signaled(stopped));
    CHECK(status(buffer) == (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING));
    stop(buffer);
    CHECK(signaled(stopped) && !signaled(newStopped));

    CALL(copyNotify, Release);
    RELEASE(copy);
    CALL(notify, Release);
    RELEASE(buffer);
    RELEASE(device);
    CloseHandle(reached);
    CloseHandle(stopped);
    CloseHandle(newReached);
    CloseHandle(newStopped);
}

// --- enumeration ------------------------------------------------------------

struct Seen {
    int limit;   // The callback returns FALSE at this call.
    BOOL create; // Create a device from within the callback.
    int count;
    GUID guid;
};

static BOOL same_guid(const GUID *a, const GUID *b)
{
    for (unsigned i = 0; i < sizeof(*a); ++i)
        if (((const BYTE *)a)[i] != ((const BYTE *)b)[i]) return FALSE;
    return TRUE;
}

static BOOL same_text(const WCHAR *a, const WCHAR *b)
{
    for (; *a && *a == *b; ++a) ++b;
    return *a == *b;
}

static BOOL CALLBACK see_wide(GUID *guid, const WCHAR *description, const WCHAR *module, void *context)
{
    struct Seen *seen = context;
    CHECK(bridge->lockDepth() == 0);
    CHECK(seen->count < seen->limit && seen->count < 2 && description && module);
    if (seen->count == 0) {
        CHECK(!guid && same_text(description, L"Primary Sound Driver") && same_text(module, L""));
    } else {
        CHECK(guid && same_text(description, L"RBT Wave") && same_text(module, L"winmm.dll"));
        seen->guid = *guid;
    }
    if (seen->create) {
        IDirectSound8 *device = NULL;
        OK(DirectSoundCreate8(guid, &device, NULL));
        CHECK(CALL(device, Release) == 0);
    }
    if (guid) *guid = GUID_All_Objects; // Must not affect later enumerations.
    return ++seen->count < seen->limit;
}

enum { TextMax = 64 };

static void widen(WCHAR *out, const char *text)
{
    CHECK(text);
    for (int i = 0;; ++i) {
        CHECK(i < TextMax);
        out[i] = (BYTE)text[i];
        if (!text[i]) return;
    }
}

static BOOL CALLBACK see_narrow(GUID *guid, const char *description, const char *module, void *context)
{
    WCHAR wideDescription[TextMax], wideModule[TextMax];
    widen(wideDescription, description);
    widen(wideModule, module);
    return see_wide(guid, wideDescription, wideModule, context);
}

// Both forms must agree. Returns the actual device's GUID, or zeros if it was not reached.
static GUID enumerate(int limit, BOOL create_inside, int expected)
{
    struct Seen narrow = {.limit = limit, .create = create_inside}, wide = {.limit = limit, .create = create_inside};
    OK(DirectSoundEnumerateA(see_narrow, &narrow));
    OK(DirectSoundEnumerateW(see_wide, &wide));
    CHECK(narrow.count == expected && wide.count == expected && same_guid(&narrow.guid, &wide.guid));
    return wide.guid;
}

static void test_enumerate(void)
{
    enum { Frames = 3000 };
    static const GUID none = {0};
    CHECK(DirectSoundEnumerateA(NULL, NULL) == DSERR_INVALIDPARAM);
    CHECK(DirectSoundEnumerateW(NULL, NULL) == DSERR_INVALIDPARAM);
    const GUID guid = enumerate(3, FALSE, 2);
    CHECK(!same_guid(&guid, &none) && !same_guid(&guid, &GUID_All_Objects));
    CHECK(!same_guid(&guid, &DSDEVID_DefaultPlayback) && !same_guid(&guid, &DSDEVID_DefaultVoicePlayback));
    enumerate(1, FALSE, 1); // Stopped at the default device
    enumerate(2, FALSE, 2); // Stopped at the last one, which is no error either
    enumerate(3, TRUE, 2);
    check_released();

    // Without a device there is nothing to report, and a GUID from before does not open.
    IDirectSound *legacy = NULL;
    IDirectSound8 *device = NULL;
    host.granted = false;
    enumerate(3, FALSE, 0);
    CHECK(DirectSoundCreate(&guid, &legacy, NULL) == DSERR_NODRIVER && !legacy);
    CHECK(DirectSoundCreate8(&guid, &device, NULL) == DSERR_NODRIVER && !device);
    host.granted = true;

    // A device that another process uses is still present.
    host.foreign = true;
    GUID again = enumerate(3, FALSE, 2);
    CHECK(same_guid(&again, &guid));
    CHECK(DirectSoundCreate8(&guid, &device, NULL) == DSERR_ALLOCATED && !device);
    host.foreign = false;
    check_released();

    OK(DirectSoundCreate(&guid, &legacy, NULL));
    OK(CALL(legacy, SetCooperativeLevel, window, DSSCL_NORMAL));
    CHECK(CALL(legacy, Release) == 0);

    // The device that the GUID opens can be enumerated while open, and plays.
    device = open_guid(&guid);
    again = enumerate(3, FALSE, 2);
    CHECK(same_guid(&again, &guid));
    fill(0, Frames * 2, 16);
    IDirectSoundBuffer *buffer = create(device, pcm(2, Rate, 16), Frames * FrameBytes, 0);
    start(buffer, 0);
    host.hold = false;
    EVENTUALLY(status(buffer) == 0);
    drain();
    const DWORD at = find_change(0, 0);
    CHECK(at + Frames <= captured_frames());
    for (DWORD i = 0; i < Frames; ++i)
        CHECK(captured(at + i, 0) == noise(i * 2) && captured(at + i, 1) == noise(i * 2 + 1));
    RELEASE(buffer);
    RELEASE(device);
}

// --- lifetime and loss ------------------------------------------------------

static void test_lifetime(void)
{
    // A buffer keeps what it needs of its device, and goes with periods still pending.
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *buffer = constant(device, 1024, 1000, -1000, 0);
    start(buffer, DSBPLAY_LOOPING);
    CALL(device, Release);
    check_settled(1000, -1000, 0);
    CHECK(CALL(buffer, AddRef) == 2 && CALL(buffer, Release) == 1);
    run_pending(release_thread, buffer);
    check_released();

    // Releasing one playing buffer leaves the other alone.
    device = open_device();
    buffer = constant(device, 1024, 1000, -1000, 0);
    IDirectSoundBuffer *other = constant(device, 1024, 200, 300, 0);
    start(buffer, DSBPLAY_LOOPING);
    OK(CALL(other, Play, 0, 0, DSBPLAY_LOOPING));
    check_settled(1200, -700, 0);
    run_pending(release_thread, buffer);
    hold();
    check_settled(200, 300, 0);
    run_pending(release_thread, other);
    RELEASE(device);
}

static void check_loss(atomic_bool *fault)
{
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *first = constant(device, 1024, 1000, -1000, 0);
    IDirectSoundBuffer *second = constant(device, 1024, 200, 300, 0);
    start(first, DSBPLAY_LOOPING);
    OK(CALL(second, Play, 0, 0, DSBPLAY_LOOPING));
    *fault = true;
    host.hold = false;
    EVENTUALLY(status(first) == DSBSTATUS_BUFFERLOST);
    EVENTUALLY(status(second) == DSBSTATUS_BUFFERLOST);
    void *at = NULL;
    DWORD bytes = 0;
    CHECK(CALL(first, Lock, 0, 4096, &at, &bytes, NULL, NULL, 0) == DSERR_BUFFERLOST);
    CHECK(CALL(first, Play, 0, 0, 0) == DSERR_BUFFERLOST);

    // Restoring fails until the device is back, and does not resume playing.
    host.granted = false;
    *fault = false;
    CHECK(FAILED(CALL(first, Restore)) && status(first) == DSBSTATUS_BUFFERLOST);
    host.granted = true;
    OK(CALL(first, Restore));
    OK(CALL(second, Restore));
    CHECK(status(first) == 0 && status(second) == 0);
    for (DWORD i = 0; i < 2048; ++i) put16(i, i & 1 ? 600 : 500); // The contents may be gone.
    write(first, 0, data, 4096);
    start(first, DSBPLAY_LOOPING);
    check_settled(500, 600, 0);
    stop(first);
    RELEASE(first);
    RELEASE(second);
    RELEASE(device);
    check_released();
}

static void test_loss(void)
{
    check_loss(&host.failSubmit);
    check_loss(&host.failPoll);
}

// --- together with winmm ----------------------------------------------------

// What audio middleware might do that can play through either library. No actual one is modeled.

enum {
    StreamFrames = 13 * Period / 2, StreamBytes = StreamFrames * FrameBytes,
    StreamStop = 18 * Period, // Frames played before the stream is stopped
};
_Static_assert(StreamFrames % Period != 0, "the ring wraps within a period");
_Static_assert(StreamFrames >= Startup + Period, "feeding a period keeps all that is queued in the ring");
_Static_assert(StreamStop > 2 * StreamFrames && StreamStop % StreamFrames != 0, "stops off the start, after two wraps");

// Frame n of a stream is noise(2 * n) and noise(2 * n + 1). Those from `frame` on were captured at `at`.
static void check_frames(DWORD at, DWORD frame, DWORD frames)
{
    CHECK(at + frames <= captured_frames());
    for (DWORD i = 0; i < frames; ++i) {
        CHECK(captured(at + i, 0) == noise((frame + i) * 2));
        CHECK(captured(at + i, 1) == noise((frame + i) * 2 + 1));
    }
}

// Held, and with a full queue: let one period be consumed, and wait for the one that replaces it.
static void step_period(void)
{
    const unsigned submissions = host.submissions;
    host.step = 1;
    EVENTUALLY(host.submissions == submissions + 1); // The queue is still full before the step.
    await_full();
}

// Continue a held ring, whose capture began at frame `from`, until `until` has been played. Each
// period is written just before the step that mixes it, and every frame submitted is checked once.
// Returns how many of the locks wrapped.
static int stream(IDirectSoundBuffer *ring, DWORD from, DWORD until)
{
    int wrapped = 0;
    check_frames(0, from, Startup);
    for (DWORD played = from;; played += Period) {
        const DWORD next = played + Startup, offset = next % StreamFrames * FrameBytes;
        CHECK(status(ring) == (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING));
        CHECK(play_cursor(ring) == played % StreamFrames * FrameBytes && write_cursor(ring) == offset);
        CHECK(host.consumed == (played - from) * FrameBytes && captured_frames() == next - from);
        if (played == until) return wrapped;

        const DWORD room = StreamBytes - offset;
        fill(next * 2, Period * 2, 16);
        const DWORD first = write_flags(ring, 0, data, PeriodBytes, DSBLOCK_FROMWRITECURSOR);
        CHECK(first == (room < PeriodBytes ? room : PeriodBytes));
        wrapped += first < PeriodBytes;
        step_period();
        check_frames(next - from, next, Period);
    }
}

static MMRESULT open_wave(HWAVEOUT *wave, HANDLE event)
{
    const WAVEFORMATEX format = pcm(2, Rate, 16);
    *wave = NULL;
    return waveOutOpen(wave, WAVE_MAPPER, &format, (DWORD_PTR)event, 0, event ? CALLBACK_EVENT : CALLBACK_NULL);
}

static DWORD wave_position(HWAVEOUT wave)
{
    MMTIME time = {.wType = TIME_SAMPLES};
    CHECK(waveOutGetPosition(wave, &time, sizeof(time)) == MMSYSERR_NOERROR && time.wType == TIME_SAMPLES);
    return time.u.sample;
}

// While something plays: the output is still listed, and there is neither an input nor a CD player.
static void check_other_devices(void)
{
    const WAVEFORMATEX format = pcm(2, Rate, 16);
    HWAVEIN input = NULL;
    WAVEINCAPSA caps;
    MCI_OPEN_PARMSA disc = {.lpstrDeviceType = "cdaudio"};
    CHECK(waveOutGetNumDevs() == 1 && waveInGetNumDevs() == 0);
    CHECK(waveInGetDevCapsA(0, &caps, sizeof(caps)) == MMSYSERR_BADDEVICEID);
    CHECK(waveInOpen(&input, WAVE_MAPPER, &format, 0, 0, CALLBACK_NULL) == MMSYSERR_NODRIVER && !input);
    CHECK(mciSendCommandA(0, MCI_OPEN, MCI_OPEN_TYPE, (DWORD_PTR)&disc) == MCIERR_DEVICE_NOT_INSTALLED);
}

static void check_sound_stream(const GUID *guid)
{
    IDirectSound8 *device = open_guid(guid);
    DSCAPS caps = {.dwSize = sizeof(caps)};
    OK(CALL(device, GetCaps, &caps));
    CHECK((caps.dwFlags & DSCAPS_PRIMARYSTEREO) && (caps.dwFlags & DSCAPS_PRIMARY16BIT)); // As waveOut's caps
    IDirectSoundBuffer *ring = NULL;
    OK(try_create(device, pcm(2, Rate, 16), StreamBytes, 0, &ring));
    fill(0, Startup * 2, 16);
    write(ring, 0, data, QueueBytes);
    start(ring, DSBPLAY_LOOPING);

    HWAVEOUT wave;
    CHECK(open_wave(&wave, NULL) == MMSYSERR_ALLOCATED && !wave);
    check_other_devices();
    CHECK(stream(ring, 0, StreamStop) == 2); // At frames 6 * Period and 19 * Period

    // Stop while held, unlike stop(), so that nothing more is mixed. What is queued still plays, but
    // no longer moves the cursor.
    const DWORD stopped = StreamStop % StreamFrames * FrameBytes;
    OK(CALL(ring, Stop));
    CHECK(status(ring) == 0 && play_cursor(ring) == stopped);
    drain();
    CHECK(captured_frames() == StreamStop + Startup && host.consumed == host.bytes);
    CHECK(play_cursor(ring) == stopped && write_cursor(ring) == stopped);

    // It resumes at the cursor, so the disowned periods, which are still in the ring, play again.
    start(ring, DSBPLAY_LOOPING);
    stream(ring, StreamStop, StreamStop + 4 * Period);
    stop(ring);
    RELEASE(ring);
    RELEASE(device);
    check_released();
}

static void check_wave_stream(void)
{
    enum { Frames = 5 * Period + 500, First = 200000 };
    static _Alignas(16) WAVEHDR header; // winmm accesses its flags atomically.
    // Not new_capture(), which needs a DirectSound device.
    CHECK(host.depth == 0);
    host.bytes = 0;
    host.consumed = 0;
    host.submissions = 0;
    hold();

    HANDLE event = CreateEventW(NULL, FALSE, FALSE, NULL);
    HWAVEOUT wave;
    CHECK(open_wave(&wave, event) == MMSYSERR_NOERROR && wave);
    CHECK(WaitForSingleObject(event, 0) == WAIT_OBJECT_0); // WOM_OPEN
    fill(First * 2, Frames * 2, 16);
    header = (WAVEHDR){.lpData = (LPSTR)data, .dwBufferLength = Frames * FrameBytes};
    CHECK(waveOutPrepareHeader(wave, &header, sizeof(header)) == MMSYSERR_NOERROR);
    CHECK(waveOutWrite(wave, &header, sizeof(header)) == MMSYSERR_NOERROR);
    await_full();

    IDirectSound *legacy = NULL;
    IDirectSound8 *device = NULL;
    CHECK(DirectSoundCreate(NULL, &legacy, NULL) == DSERR_ALLOCATED && !legacy);
    CHECK(DirectSoundCreate8(NULL, &device, NULL) == DSERR_ALLOCATED && !device);
    check_other_devices();
    CHECK(wave_position(wave) == 0);
    step_period();
    CHECK(wave_position(wave) == Period);
    CHECK(WaitForSingleObject(event, 0) == WAIT_TIMEOUT); // The header is not done.

    host.hold = false;
    CHECK(WaitForSingleObject(event, 10000) == WAIT_OBJECT_0); // WOM_DONE
    CHECK((header.dwFlags & (WHDR_DONE | WHDR_INQUEUE)) == WHDR_DONE);
    CHECK(wave_position(wave) == Frames);
    CHECK(captured_frames() == Frames && host.consumed == host.bytes && host.depth == 0);
    check_frames(0, First, Frames);

    CHECK(waveOutReset(wave) == MMSYSERR_NOERROR && wave_position(wave) == 0);
    CHECK(waveOutUnprepareHeader(wave, &header, sizeof(header)) == MMSYSERR_NOERROR);
    CHECK(!(header.dwFlags & WHDR_PREPARED));
    CHECK(waveOutClose(wave) == MMSYSERR_NOERROR);
    CloseHandle(event);
    check_released();
}

static void test_middleware(void)
{
    HWAVEOUT wave;
    WAVEOUTCAPSA caps;
    host.granted = false;
    enumerate(3, FALSE, 0);
    CHECK(waveOutGetNumDevs() == 0);
    CHECK(waveOutGetDevCapsA(0, &caps, sizeof(caps)) == MMSYSERR_NODRIVER);
    CHECK(open_wave(&wave, NULL) == MMSYSERR_NODRIVER && !wave);
    check_released();

    // Both libraries list the same device: enumerate() requires this name, too.
    host.granted = true;
    const GUID guid = enumerate(3, FALSE, 2);
    WCHAR name[TextMax];
    CHECK(waveOutGetNumDevs() == 1);
    CHECK(waveOutGetDevCapsA(0, &caps, sizeof(caps)) == MMSYSERR_NOERROR);
    widen(name, caps.szPname);
    CHECK(same_text(name, L"RBT Wave") && caps.wChannels == 2);
    const WAVEFORMATEX format = pcm(2, Rate, 16);
    CHECK(waveOutOpen(NULL, WAVE_MAPPER, &format, 0, 0, WAVE_FORMAT_QUERY) == MMSYSERR_NOERROR);

    check_sound_stream(&guid);
    check_wave_stream();
    OK(try_play()); // And back to DirectSound.
}

// --- write cursor -----------------------------------------------------------

// Where a lock at the write cursor starts. Nothing is written.
static DWORD locked_offset(IDirectSoundBuffer *buffer)
{
    BYTE *const base = lock_region(buffer, 0, 0);
    OK(unlock(buffer, base, 0));
    void *at = NULL;
    DWORD bytes = 0;
    OK(CALL(buffer, Lock, 0, FrameBytes, &at, &bytes, NULL, NULL, DSBLOCK_FROMWRITECURSOR));
    CHECK(at && bytes == FrameBytes);
    OK(unlock(buffer, at, 0));
    return (DWORD)((BYTE *)at - base);
}

// Both in frames, and held. GetCurrentPosition and Lock must agree.
static void check_cursors(IDirectSoundBuffer *buffer, DWORD play, DWORD cursor)
{
    CHECK(play_cursor(buffer) == play * FrameBytes);
    CHECK(write_cursor(buffer) == cursor * FrameBytes);
    CHECK(locked_offset(buffer) == cursor * FrameBytes);
}

static void seek(IDirectSoundBuffer *buffer, DWORD frame)
{
    OK(CALL(buffer, SetCurrentPosition, frame * FrameBytes));
}

// A buffer shorter than the queue or the lead. Join at `from`, then have one period mixed.
static void check_short(IDirectSound8 *device, DWORD frames, DWORD from, DWORD flags, DWORD joined, DWORD mixed)
{
    IDirectSoundBuffer *voice = constant(device, frames, 0, 0, 0);
    seek(voice, from);
    OK(CALL(voice, Play, 0, 0, flags));
    check_cursors(voice, from, joined);
    step_period();
    check_cursors(voice, from, mixed);
    OK(CALL(voice, Stop)); // Unlike stop() and RELEASE(), these leave the device held.
    CHECK(CALL(voice, Release) == 0);
}

// The write cursor leads by 10 ms, or by what the voice itself has queued. Another voice, which is
// silent, keeps the queue full throughout.
static void test_write_cursor(void)
{
    enum { Lead = Rate / 100, Steps = 6, Seek = 2000, Late = RingFrames - 100 };
    static const int16_t mark[2] = {12345, -23456};
    IDirectSound8 *device = open_device();
    IDirectSoundBuffer *silence = constant(device, RingFrames, 0, 0, 0);
    IDirectSoundBuffer *voice = constant(device, RingFrames, 0, 0, DSBCAPS_CTRLFREQUENCY);
    start(silence, DSBPLAY_LOOPING);
    check_cursors(voice, 0, 0); // Stopped
    OK(CALL(voice, Play, 0, 0, DSBPLAY_LOOPING));
    check_cursors(voice, 0, Lead);
    check_cursors(silence, 0, Startup);

    // What is written there is heard right after the queue and the lead, and leaves the queue alone.
    write_flags(voice, 0, (const BYTE *)mark, FrameBytes, DSBLOCK_FROMWRITECURSOR);
    CHECK(captured_frames() == Startup && host.consumed == 0);
    for (DWORD i = 0; i < Startup; ++i) CHECK(captured(i, 0) == 0 && captured(i, 1) == 0);
    for (DWORD i = 1; i <= Steps; ++i) {
        step_period();
        CHECK(host.consumed == i * PeriodBytes && captured_frames() == Startup + i * Period);
        // The first four periods consumed are from before the voice joined.
        check_cursors(voice, i > Periods ? (i - Periods) * Period : 0, i * Period);
    }
    _Static_assert(Steps * Period < Lead + RingFrames, "the mark is mixed once");
    for (DWORD i = 0; i < captured_frames(); ++i) {
        const BOOL marked = i == Startup + Lead;
        CHECK(captured(i, 0) == (marked ? mark[0] : 0) && captured(i, 1) == (marked ? mark[1] : 0));
    }

    // A seek disowns what the voice has queued, but not what the other one has.
    seek(voice, Seek);
    check_cursors(voice, Seek, Seek + Lead);
    check_cursors(silence, Steps * Period, (Steps * Period + Startup) % RingFrames);
    for (DWORD i = 1; i <= Periods + 1; ++i) {
        step_period();
        check_cursors(voice, i > Periods ? Seek + Period : Seek, Seek + i * Period);
    }
    seek(voice, Late);
    check_cursors(voice, Late, Late + Lead - RingFrames);

    // The lead follows the current rate, rounded down.
    OK(CALL(voice, SetFrequency, 22099));
    check_cursors(voice, Late, Late + 220 - RingFrames);
    seek(voice, 0);
    check_cursors(voice, 0, 220);
    step_period();
    check_cursors(voice, 0, Period * 22099 / Rate);

    // A lower rate shortens the lead, but what is queued stays behind the cursor.
    OK(CALL(voice, SetFrequency, DSBFREQUENCY_ORIGINAL));
    seek(voice, 0);
    step_period();
    step_period();
    check_cursors(voice, 0, 2 * Period);
    OK(CALL(voice, SetFrequency, DSBFREQUENCY_MIN));
    check_cursors(voice, 0, 2 * Period);
    step_period();
    check_cursors(voice, 0, 2 * Period + Period * DSBFREQUENCY_MIN / Rate);
    seek(voice, 0);
    check_cursors(voice, 0, 1);

    check_short(device, 128, 0, DSBPLAY_LOOPING, Lead % 128, Period % 128);
    check_short(device, 128, 100, DSBPLAY_LOOPING, (100 + Lead) % 128, (100 + Period) % 128);
    check_short(device, Lead, 0, DSBPLAY_LOOPING, 0, Period % Lead);
    // A one-shot's last 50 frames: once they are mixed, the wrapped lead of 30 must not point into them.
    check_short(device, 150, 100, 0, 130, 0);

    stop(voice);
    stop(silence);
    RELEASE(voice);
    RELEASE(silence);
    RELEASE(device);
}

int WINAPI TestMain(const struct Bridge *given)
{
    bridge = given;
    CHECK(bridge->hostBytes == sizeof(struct Host));
    for (SIZE_T i = 0; i < sizeof(hooked); ++i) ((BYTE *)&hooked)[i] = ((const BYTE *)given)[i]; // No memcpy here
    runner_alloc = given->HeapAlloc;
    hooked.HeapAlloc = hooked_alloc;
    bridge = &hooked;
    CHECK(WaveDllMain(instance, DLL_PROCESS_ATTACH, NULL));
    CHECK(DllMain(instance, DLL_PROCESS_ATTACH, NULL));
#define RUN(test) (test(), check_released(), bridge->pass(#test))
    RUN(test_create);
    RUN(test_primary);
    RUN(test_requests);
    RUN(test_format_rules);
    RUN(test_denied);
    RUN(test_formats);
    RUN(test_resampling);
    RUN(test_mixing);
    RUN(test_float);
    RUN(test_primary_play);
    RUN(test_duplicate);
    RUN(test_locks);
    RUN(test_lock_heap);
    RUN(test_zero_copy_ring);
    RUN(test_streaming);
    RUN(test_pipeline);
    RUN(test_position);
    RUN(test_write_cursor);
    RUN(test_notify);
    RUN(test_notify_playing);
    RUN(test_enumerate);
    RUN(test_lifetime);
    RUN(test_loss);
    RUN(test_middleware);
    RUN(test_interfaces);
    CHECK(DllMain(instance, DLL_PROCESS_DETACH, NULL));
    CHECK(WaveDllMain(instance, DLL_PROCESS_DETACH, NULL));
    return 0;
}
