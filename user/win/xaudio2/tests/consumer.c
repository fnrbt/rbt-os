// An XAudio 2.7 application. Expected samples are computed here and share nothing with Xaudio2.fs.
//
// While no voice is started nothing is sent, so a capture begins with the first pass after Start, and
// samples can be compared by position. While host.hold is set, the device finishes nothing.
#define INITGUID
#include "system.h"
#include <mmsystem.h>
#include <mmreg.h>
#include <objbase.h>
#include <olectl.h>
#include "client.h"

#define host (*bridge->host)

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID);     // xaudio2_7.dll's
BOOL WINAPI WaveDllMain(HINSTANCE, DWORD, LPVOID); // winmm.dll's
HRESULT WINAPI DllGetClassObject(REFCLSID, REFIID, void **);
HRESULT WINAPI DllCanUnloadNow(void);
HRESULT WINAPI DllRegisterServer(void);
HRESULT WINAPI DllUnregisterServer(void);

#define CHECK(condition) do { if (!(condition)) bridge->fail(__LINE__, #condition); } while (0)
#define OK(call) CHECK((call) == S_OK)
#define INVALID(call) CHECK((call) == E_INVALIDARG)
#define REFUSED(call) CHECK((call) == XAUDIO2_E_INVALID_CALL)
#define MISSING(call) CHECK((call) == E_NOTIMPL)
// Wait for another thread. Bounded by real time, whatever host.skew is.
#define EVENTUALLY(condition) do { \
    int tries = 10000; \
    while (!(condition) && --tries) Sleep(1); \
    CHECK(tries); \
} while (0)
#define COUNT(array) (sizeof(array) / sizeof *(array))

enum { Rate = 48000, Quantum = 1024, Passes = 4, Ahead = Passes * Quantum };
static const HINSTANCE instance = (HINSTANCE)0x10000;
static const HRESULT InUse = (HRESULT)0x8889000a, Unsupported = (HRESULT)0x88890008;
static const GUID PcmSubtype = {1, 0, 0x10, {0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71}}; // KSDATAFORMAT_SUBTYPE_PCM
static int16_t pcm[65536];

static int noise(DWORD index)
{
    const uint32_t bits = (index + 1) * 2654435761u;
    return (int)(bits >> 16) % 20001 - 10000;
}

// --- callbacks --------------------------------------------------------------

enum Kind { PassStart = 1, PassEnd, StreamEnd, BufferStart, BufferEnd, LoopEnd, VoiceError };
struct Listener {
    const IXAudio2VoiceCallbackVtbl *methods;
    struct { int kind; void *context; } events[4096]; // Without the pass events
    atomic_int count, passes, passEnds;
    atomic_uint required; // What the last pass was short of
    void (*hook)(struct Listener *, enum Kind, void *context);
    void *target, *other;
    atomic_int state;
};

static void record(IXAudio2VoiceCallback *self, enum Kind kind, void *context)
{
    struct Listener *listener = (struct Listener *)self;
    if (kind != PassStart && kind != PassEnd) {
        const int at = listener->count;
        CHECK(at < (int)COUNT(listener->events));
        listener->events[at].kind = kind;
        listener->events[at].context = context;
        listener->count = at + 1;
    }
    if (listener->hook) listener->hook(listener, kind, context);
}

static void WINAPI onPassStart(IXAudio2VoiceCallback *self, UINT32 bytes)
{
    ((struct Listener *)self)->required = bytes;
    ++((struct Listener *)self)->passes;
    record(self, PassStart, NULL);
}
static void WINAPI onPassEnd(IXAudio2VoiceCallback *self)
{
    ++((struct Listener *)self)->passEnds;
    record(self, PassEnd, NULL);
}
static void WINAPI onStreamEnd(IXAudio2VoiceCallback *self) { record(self, StreamEnd, NULL); }
static void WINAPI onBufferStart(IXAudio2VoiceCallback *self, void *context) { record(self, BufferStart, context); }
static void WINAPI onBufferEnd(IXAudio2VoiceCallback *self, void *context) { record(self, BufferEnd, context); }
static void WINAPI onLoopEnd(IXAudio2VoiceCallback *self, void *context) { record(self, LoopEnd, context); }
static void WINAPI onVoiceError(IXAudio2VoiceCallback *self, void *context, HRESULT) { record(self, VoiceError, context); }
static const IXAudio2VoiceCallbackVtbl listenerMethods = {
    onPassStart, onPassEnd, onStreamEnd, onBufferStart, onBufferEnd, onLoopEnd, onVoiceError,
};
static struct Listener listeners[2];

static IXAudio2VoiceCallback *listen(int index)
{
    struct Listener *listener = &listeners[index];
    listener->methods = &listenerMethods;
    listener->count = listener->passes = listener->passEnds = listener->state = 0;
    listener->hook = NULL;
    return (IXAudio2VoiceCallback *)listener;
}

static void check_events(int index, const int (*expected)[2], int count)
{
    struct Listener *listener = &listeners[index];
    EVENTUALLY(listener->count >= count);
    CHECK(listener->count == count);
    for (int i = 0; i < count; ++i) {
        CHECK(listener->events[i].kind == expected[i][0]);
        CHECK(listener->events[i].context == (void *)(ULONG_PTR)expected[i][1]);
    }
}

struct Watcher {
    const IXAudio2EngineCallbackVtbl *methods;
    atomic_int starts, ends, errors;
    HRESULT error;
    Audio *leave; // Unregister in OnProcessingPassStart
};
static void WINAPI onStart(IXAudio2EngineCallback *self)
{
    struct Watcher *watcher = (struct Watcher *)self;
    ++watcher->starts;
    if (watcher->leave) CALL(watcher->leave, UnregisterForCallbacks, self);
}
static void WINAPI onEnd(IXAudio2EngineCallback *self) { ++((struct Watcher *)self)->ends; }
static void WINAPI onError(IXAudio2EngineCallback *self, HRESULT error)
{
    ((struct Watcher *)self)->error = error;
    ++((struct Watcher *)self)->errors;
}
static const IXAudio2EngineCallbackVtbl watcherMethods = {onStart, onEnd, onError};

// --- objects ----------------------------------------------------------------

static Audio *create_audio(void)
{
    IClassFactory *factory = NULL;
    Audio *audio = NULL;
    OK(DllGetClassObject(&CLSID_Audio, &IID_IClassFactory, (void **)&factory));
    OK(CALL(factory, CreateInstance, NULL, &IID_Audio, (void **)&audio));
    CALL(factory, Release);
    CHECK(audio);
    return audio;
}

static Mastering *master;
static Audio *open_audio(void)
{
    Audio *audio = create_audio();
    OK(CALL(audio, Initialize, 0, XAUDIO2_DEFAULT_PROCESSOR));
    OK(CALL(audio, CreateMasteringVoice, &master, 0, 0, 0, 0, NULL));
    return audio;
}

static WAVEFORMATEX format_of(WORD tag, WORD channels, DWORD rate, WORD bits)
{
    const WORD align = (WORD)(channels * bits / 8);
    return (WAVEFORMATEX){tag, channels, rate, rate * align, align, bits, 0};
}

static Source *voice_of(Audio *audio, WAVEFORMATEX format, IXAudio2VoiceCallback *callback)
{
    Source *voice = NULL;
    OK(CALL(audio, CreateSourceVoice, &voice, &format, 0, 2.0f, callback, NULL, NULL));
    CHECK(voice);
    return voice;
}

static Source *stereo(Audio *audio, IXAudio2VoiceCallback *callback) { return voice_of(audio, format_of(1, 2, Rate, 16), callback); }

static HRESULT submit(Source *voice, const void *data, UINT32 bytes, int context, UINT32 flags)
{
    const XAUDIO2_BUFFER buffer = {
        .Flags = flags, .AudioBytes = bytes, .pAudioData = data, .pContext = (void *)(ULONG_PTR)context,
    };
    return CALL(voice, SubmitSourceBuffer, &buffer, NULL);
}

static XAUDIO2_VOICE_STATE state_of(Source *voice)
{
    // With room after it, which 2.7 must leave alone.
    struct { XAUDIO2_VOICE_STATE state; UINT32 guard; } out = {.guard = 0x12345678};
    CALL(voice, GetState, &out.state);
    CHECK(out.guard == 0x12345678);
    return out.state;
}

static void fill_constant(DWORD first, DWORD frames, int left, int right)
{
    for (DWORD i = first; i < first + frames; ++i) pcm[i * 2] = (int16_t)left, pcm[i * 2 + 1] = (int16_t)right;
}

// --- device -----------------------------------------------------------------

static BOOL quiet(void)
{
    const unsigned before = host.submissions;
    Sleep(20);
    return host.depth == 0 && host.submissions == before;
}

// Nothing may be playing.
static void new_capture(void)
{
    host.hold = false;
    EVENTUALLY(quiet());
    host.bytes = host.consumed = 0;
    host.submissions = 0;
}

static DWORD captured_frames(void) { return host.bytes / 4; }
static int captured(DWORD frame, int channel)
{
    const uint8_t *at = host.captured + frame * 4 + channel * 2;
    return (int16_t)(at[0] | at[1] << 8);
}

// Play what is queued to its end, and stop.
static void play_out(Source *voice)
{
    new_capture();
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(state_of(voice).BuffersQueued == 0);
    OK(CALL(voice, Stop, 0, 0));
    EVENTUALLY(quiet());
}

static void check_silent_from(DWORD frame)
{
    for (; frame < captured_frames(); ++frame) CHECK(!captured(frame, 0) && !captured(frame, 1));
}

static void check_released(void)
{
    EVENTUALLY(host.handles == 0 && host.modules == 0 && *bridge->blocks == 0);
    CHECK(host.violations == 0 && windows.openKeys == 0);
    OK(DllCanUnloadNow());
}

static void close_audio(Audio *audio)
{
    host.hold = false;
    CHECK(CALL(audio, Release) == 0);
    check_released(); // At once: Release on an application thread leaves nothing behind.
}

// --- COM and arguments ------------------------------------------------------

static void test_com(void)
{
    void *none = &none;
    IClassFactory *factory = NULL;
    CHECK(DllGetClassObject(&IID_Audio, &IID_IClassFactory, &none) == CLASS_E_CLASSNOTAVAILABLE && !none);
    none = &none;
    CHECK(DllGetClassObject(&CLSID_Audio, &IID_Audio, &none) == E_NOINTERFACE && !none);
    CHECK(DllGetClassObject(&CLSID_Audio, &IID_IClassFactory, NULL) == E_POINTER);
    OK(DllCanUnloadNow());
    OK(DllGetClassObject(&CLSID_Audio, &IID_IClassFactory, (void **)&factory));
    CHECK(DllCanUnloadNow() == S_FALSE);
    none = &none;
    CHECK(CALL(factory, CreateInstance, (IUnknown *)factory, &IID_IUnknown, &none) == CLASS_E_NOAGGREGATION && !none);
    none = &none;
    CHECK(CALL(factory, CreateInstance, NULL, &IID_IClassFactory, &none) == E_NOINTERFACE && !none);
    // That of 2.8 has other methods and must not be given out.
    none = &none;
    CHECK(CALL(factory, CreateInstance, NULL, &IID_IXAudio2, &none) == E_NOINTERFACE && !none);
    CHECK(*bridge->blocks == 0);
    OK(CALL(factory, LockServer, TRUE));
    CALL(factory, Release);
    CHECK(DllCanUnloadNow() == S_FALSE);
    OK(CALL(factory, LockServer, FALSE));
    OK(DllCanUnloadNow());

    Audio *audio = create_audio();
    CHECK(DllCanUnloadNow() == S_FALSE);
    IUnknown *first = NULL, *second = NULL;
    OK(CALL(audio, QueryInterface, &IID_IUnknown, (void **)&first));
    OK(CALL(first, QueryInterface, &IID_IUnknown, (void **)&second));
    CHECK(first == second && CALL(audio, AddRef) == 4);
    CALL(audio, Release), CALL(audio, Release), CALL(audio, Release);

    // Nothing works before Initialize, which works once.
    UINT32 count = 77;
    Mastering *voice = (Mastering *)&none;
    struct Watcher watcher = {.methods = &watcherMethods};
    REFUSED(CALL(audio, GetDeviceCount, &count));
    REFUSED(CALL(audio, CreateMasteringVoice, &voice, 0, 0, 0, 0, NULL));
    CHECK(!voice);
    REFUSED(CALL(audio, RegisterForCallbacks, (IXAudio2EngineCallback *)&watcher));
    REFUSED(CALL(audio, StartEngine));
    INVALID(CALL(audio, Initialize, 0, 0));
    INVALID(CALL(audio, Initialize, 0x100, XAUDIO2_DEFAULT_PROCESSOR));
    OK(CALL(audio, Initialize, 0, XAUDIO2_DEFAULT_PROCESSOR));
    REFUSED(CALL(audio, Initialize, 0, XAUDIO2_DEFAULT_PROCESSOR));
    OK(CALL(audio, GetDeviceCount, &count));
    CHECK(count == 1);
    static struct DeviceDetails details;
    INVALID(CALL(audio, GetDeviceDetails, 1, &details));
    OK(CALL(audio, GetDeviceDetails, 0, &details));
    CHECK(details.id[0] && text_is(details.name, L"RBT Wave") && details.role == 0xf);
    CHECK(details.format.Format.wFormatTag == WAVE_FORMAT_EXTENSIBLE && details.format.Format.nChannels == 2 &&
          details.format.Format.nSamplesPerSec == Rate && details.format.dwChannelMask == 3 &&
          details.format.Format.cbSize == 22);
    close_audio(audio);
}

static void test_mastering(void)
{
    Audio *audio = create_audio(), *rival = create_audio();
    OK(CALL(audio, Initialize, 0, 1));
    OK(CALL(rival, Initialize, 0, 1));
    Mastering *voice = NULL;
    Source *source = (Source *)&source;
    const WAVEFORMATEX format = format_of(1, 2, Rate, 16);
    REFUSED(CALL(audio, CreateSourceVoice, &source, &format, 0, 2.0f, NULL, NULL, NULL)); // It has nowhere to send.
    CHECK(!source);
    INVALID(CALL(audio, CreateMasteringVoice, NULL, 0, 0, 0, 0, NULL));
    INVALID(CALL(audio, CreateMasteringVoice, &voice, 65, 0, 0, 0, NULL));
    INVALID(CALL(audio, CreateMasteringVoice, &voice, 2, 999, 0, 0, NULL));
    INVALID(CALL(audio, CreateMasteringVoice, &voice, 2, 0, 1, 0, NULL));
    INVALID(CALL(audio, CreateMasteringVoice, &voice, 2, 0, 0, 1, NULL)); // Device 1
    CHECK(CALL(audio, CreateMasteringVoice, &voice, 6, 0, 0, 0, NULL) == Unsupported);
    CHECK(CALL(audio, CreateMasteringVoice, &voice, 2, 96000, 0, 0, NULL) == Unsupported);

    host.granted = false;
    UINT32 count = 77;
    OK(CALL(audio, GetDeviceCount, &count));
    CHECK(count == 0);
    CHECK(CALL(audio, CreateMasteringVoice, &voice, 0, 0, 0, 0, NULL) == XAUDIO2_E_DEVICE_INVALIDATED && !voice);
    host.granted = true;
    host.foreign = true;
    CHECK(CALL(audio, CreateMasteringVoice, &voice, 0, 0, 0, 0, NULL) == InUse && !voice);
    host.foreign = false;
    CHECK(host.handles == 0 && host.modules == 0);

    OK(CALL(audio, CreateMasteringVoice, &voice, 2, 44100, 0, 0, NULL));
    struct { struct VoiceDetails details; UINT32 guard; } out = {.guard = 0x12345678};
    CALL(voice, GetVoiceDetails, (XAUDIO2_VOICE_DETAILS *)&out);
    CHECK(out.details.flags == 0 && out.details.channels == 2 && out.details.rate == 44100 && out.guard == 0x12345678);
    REFUSED(CALL(audio, CreateMasteringVoice, &voice, 0, 0, 0, 0, NULL)); // One per engine,
    CHECK(!voice);
    CHECK(CALL(rival, CreateMasteringVoice, &voice, 0, 0, 0, 0, NULL) == InUse && !voice); // and per process.
    CHECK(CALL(audio, Release) == 0);
    OK(CALL(rival, CreateMasteringVoice, &voice, 0, 0, 0, 0, NULL));

    // It stays while a voice sends to it, and can be replaced.
    OK(CALL(rival, CreateSourceVoice, &source, &format, 0, 2.0f, NULL, NULL, NULL));
    CALL(voice, DestroyVoice);
    Mastering *again = NULL;
    REFUSED(CALL(rival, CreateMasteringVoice, &again, 0, 0, 0, 0, NULL));
    CALL(source, DestroyVoice);
    CALL(voice, DestroyVoice);
    CHECK(host.handles == 0 && host.modules == 0);
    OK(CALL(rival, CreateMasteringVoice, &again, 0, 0, 0, 0, NULL));
    close_audio(rival);
}

static void test_formats(void)
{
    Audio *audio = open_audio();
    Source *voice = NULL;
    const WAVEFORMATEX good = format_of(1, 2, Rate, 16);
#define TRY(format) CALL(audio, CreateSourceVoice, &voice, (const WAVEFORMATEX *)(format), 0, 2.0f, NULL, NULL, NULL)
#define BAD(field, value, code) do { \
    WAVEFORMATEX bad = good; \
    bad.field = value; \
    voice = (Source *)&voice; \
    CHECK(TRY(&bad) == (code) && !voice); \
} while (0)
    BAD(wFormatTag, 0, E_INVALIDARG);
    BAD(wFormatTag, WAVE_FORMAT_ADPCM, Unsupported);
    BAD(wFormatTag, WAVE_FORMAT_EXTENSIBLE, E_INVALIDARG); // Without the extension
    BAD(nChannels, 0, E_INVALIDARG);
    BAD(nChannels, 1, E_INVALIDARG); // The block size no longer fits.
    BAD(nChannels, 65, E_INVALIDARG);
    BAD(nSamplesPerSec, 0, E_INVALIDARG);
    BAD(nSamplesPerSec, 200001, E_INVALIDARG);
    BAD(nAvgBytesPerSec, 1, E_INVALIDARG);
    BAD(nBlockAlign, 0, E_INVALIDARG);
    BAD(nBlockAlign, 3, E_INVALIDARG);
    BAD(wBitsPerSample, 0, E_INVALIDARG);
    BAD(wBitsPerSample, 12, E_INVALIDARG);
#undef BAD
    WAVEFORMATEX format = format_of(1, 2, 999, 16);
    INVALID(TRY(&format));
    format = format_of(1, 2, Rate, 20);
    INVALID(TRY(&format));
    format = format_of(1, 6, Rate, 16);
    CHECK(TRY(&format) == Unsupported);
    format = format_of(3, 2, Rate, 16);
    INVALID(TRY(&format));
    format = format_of(3, 2, Rate, 64);
    CHECK(TRY(&format) == Unsupported);
    WAVEFORMATEXTENSIBLE wide = {.Format = good, .Samples.wValidBitsPerSample = 16, .SubFormat = PcmSubtype};
    wide.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
    wide.Format.cbSize = 21;
    INVALID(TRY(&wide));
    wide.Format.cbSize = 22;
    wide.Samples.wValidBitsPerSample = 17;
    INVALID(TRY(&wide));
    wide.Samples.wValidBitsPerSample = 16;
    wide.SubFormat.Data4[7] ^= 1;
    CHECK(TRY(&wide) == Unsupported);

    INVALID(TRY(NULL));
    INVALID(CALL(audio, CreateSourceVoice, NULL, &good, 0, 2.0f, NULL, NULL, NULL));
    INVALID(CALL(audio, CreateSourceVoice, &voice, &good, 0x1000, 2.0f, NULL, NULL, NULL));
    INVALID(CALL(audio, CreateSourceVoice, &voice, &good, 0, 0.0f, NULL, NULL, NULL));
    INVALID(CALL(audio, CreateSourceVoice, &voice, &good, 0, 1025.0f, NULL, NULL, NULL));
    INVALID(CALL(audio, CreateSourceVoice, &voice, &good, 0, __builtin_nanf(""), NULL, NULL, NULL));
    format = format_of(1, 2, 44100, 16);
    INVALID(CALL(audio, CreateSourceVoice, &voice, &format, XAUDIO2_VOICE_NOSRC, 2.0f, NULL, NULL, NULL));
    CHECK(!voice);
    OK(CALL(audio, CreateSourceVoice, &voice, &good, XAUDIO2_VOICE_NOSRC, 2.0f, NULL, NULL, NULL));
    REFUSED(CALL(voice, SetFrequencyRatio, 1.0f, 0));
    REFUSED(CALL(voice, SetSourceSampleRate, 44100));
    struct { struct VoiceDetails details; UINT32 guard; } out = {.guard = 0x12345678};
    CALL(voice, GetVoiceDetails, (struct VoiceDetails *)&out);
    CHECK(out.details.flags == XAUDIO2_VOICE_NOSRC && out.details.channels == 2 && out.details.rate == Rate &&
          out.guard == 0x12345678);
    close_audio(audio);
}

static void test_unsupported(void)
{
    Audio *audio = open_audio();
    const WAVEFORMATEX format = format_of(1, 2, Rate, 16);
    Source *voice = NULL;
    IXAudio2SubmixVoice *submix = (IXAudio2SubmixVoice *)&submix;
    MISSING(CALL(audio, CreateSubmixVoice, &submix, 2, Rate, 0, 0, NULL, NULL));
    CHECK(!submix);
    XAUDIO2_EFFECT_DESCRIPTOR effect = {(IUnknown *)audio, TRUE, 2};
    const XAUDIO2_EFFECT_CHAIN chain = {1, &effect};
    MISSING(CALL(audio, CreateSourceVoice, &voice, &format, 0, 2.0f, NULL, NULL, &chain));
    MISSING(CALL(audio, CreateSourceVoice, &voice, &format, XAUDIO2_VOICE_USEFILTER, 2.0f, NULL, NULL, NULL));
    XAUDIO2_SEND_DESCRIPTOR sends[2] = {{XAUDIO2_SEND_USEFILTER, (IXAudio2Voice *)master}, {0, (IXAudio2Voice *)master}};
    XAUDIO2_VOICE_SENDS list = {1, sends};
    MISSING(CALL(audio, CreateSourceVoice, &voice, &format, 0, 2.0f, NULL, &list, NULL));
    list.SendCount = 2;
    INVALID(CALL(audio, CreateSourceVoice, &voice, &format, 0, 2.0f, NULL, &list, NULL));
    list.SendCount = 1;
    sends[0] = (XAUDIO2_SEND_DESCRIPTOR){0, (IXAudio2Voice *)audio};
    INVALID(CALL(audio, CreateSourceVoice, &voice, &format, 0, 2.0f, NULL, &list, NULL));
    CHECK(!voice);
    sends[0].pOutputVoice = (IXAudio2Voice *)master;
    OK(CALL(audio, CreateSourceVoice, &voice, &format, 0, 2.0f, NULL, &list, NULL));

    // Nothing is deferred, and what was refused has not happened.
    float value = 0;
    MISSING(CALL(voice, SetVolume, 0.5f, 1));
    CALL(voice, GetVolume, &value);
    CHECK(value == 1.0f);
    MISSING(CALL(voice, Start, 0, 1));
    MISSING(CALL(voice, Stop, 0, 1));
    MISSING(CALL(voice, ExitLoop, 1));
    MISSING(CALL(voice, SetFrequencyRatio, 1.5f, 1));
    CALL(voice, GetFrequencyRatio, &value);
    CHECK(value == 1.0f);
    MISSING(CALL(master, SetVolume, 0.5f, 1));
    MISSING(CALL(audio, CommitChanges, 1));
    OK(CALL(audio, CommitChanges, XAUDIO2_COMMIT_ALL));
    XAUDIO2_PERFORMANCE_DATA data;
    CALL(audio, GetPerformanceData, &data);
    CHECK(data.TotalSourceVoiceCount == 1 && data.ActiveSourceVoiceCount == 0 && data.CurrentLatencyInSamples == 0);

    MISSING(CALL(voice, SetEffectChain, &chain));
    OK(CALL(voice, SetEffectChain, NULL));
    REFUSED(CALL(voice, EnableEffect, 0, 0));
    REFUSED(CALL(voice, DisableEffect, 0, 0));
    REFUSED(CALL(voice, SetEffectParameters, 0, &value, 4, 0));
    REFUSED(CALL(voice, GetEffectParameters, 0, &value, 4));
    BOOL enabled = TRUE;
    CALL(voice, GetEffectState, 0, &enabled);
    CHECK(!enabled);
    XAUDIO2_FILTER_PARAMETERS filter = {HighPassFilter, 0.5f, 1.0f};
    REFUSED(CALL(voice, SetFilterParameters, &filter, 0));
    REFUSED(CALL(voice, SetOutputFilterParameters, (IXAudio2Voice *)master, &filter, 0));
    CALL(voice, GetFilterParameters, &filter);
    CHECK(filter.Type == LowPassFilter && filter.Frequency == 1.0f);

    INVALID(CALL(voice, Start, 1, 0));
    INVALID(CALL(voice, Stop, 1, 0));
    OK(CALL(voice, Stop, XAUDIO2_PLAY_TAILS, 0));
    const float levels[4] = {1, 0, 0, __builtin_inff()};
    INVALID(CALL(voice, SetVolume, __builtin_nanf(""), 0));
    INVALID(CALL(voice, SetVolume, 16777218.0f, 0));
    INVALID(CALL(voice, SetChannelVolumes, 1, levels, 0));
    INVALID(CALL(voice, SetOutputMatrix, NULL, 1, 2, levels, 0));
    INVALID(CALL(voice, SetOutputMatrix, NULL, 2, 2, levels, 0));
    INVALID(CALL(voice, SetFrequencyRatio, 0.0f, 0));
    REFUSED(CALL(master, SetOutputVoices, NULL));
    REFUSED(CALL(master, SetOutputMatrix, NULL, 2, 2, levels, 0));
    INVALID(CALL(master, SetChannelVolumes, 1, levels, 0));
    close_audio(audio); // With the voice
}

static void test_submit(void)
{
    Audio *audio = open_audio();
    Source *voice = stereo(audio, NULL);
    const XAUDIO2_BUFFER good = {.AudioBytes = 400, .pAudioData = (const BYTE *)pcm}; // 100 frames
#define BAD(...) do { \
    XAUDIO2_BUFFER bad = good; \
    __VA_ARGS__; \
    INVALID(CALL(voice, SubmitSourceBuffer, &bad, NULL)); \
} while (0)
    BAD(bad.Flags = 1);
    BAD(bad.AudioBytes = 0);
    BAD(bad.AudioBytes = 399);
    BAD(bad.AudioBytes = 0x80000004);
    BAD(bad.pAudioData = NULL);
    BAD(bad.PlayBegin = 100);
    BAD(bad.PlayLength = 101);
    BAD(bad.PlayBegin = 1, bad.PlayLength = 0xffffffff);
    BAD(bad.LoopBegin = 1);
    BAD(bad.LoopLength = 1);
    BAD(bad.LoopCount = 256);
    BAD(bad.LoopCount = 1, bad.LoopBegin = 100);
    BAD(bad.LoopCount = 1, bad.LoopBegin = 50, bad.LoopLength = 51);
    BAD(bad.LoopCount = 1, bad.PlayBegin = 50, bad.LoopLength = 50); // The loop ends before play begins.
    BAD(bad.LoopCount = 1, bad.PlayLength = 50, bad.LoopLength = 51);
#undef BAD
    INVALID(CALL(voice, SubmitSourceBuffer, NULL, NULL));
    const XAUDIO2_BUFFER_WMA wma = {0};
    INVALID(CALL(voice, SubmitSourceBuffer, &good, &wma));
    CHECK(state_of(voice).BuffersQueued == 0);
    for (int i = 0; i < 64; ++i) OK(submit(voice, pcm, 400, 100 + i, 0));
    REFUSED(submit(voice, pcm, 400, 1, 0));
    const XAUDIO2_VOICE_STATE state = state_of(voice);
    CHECK(state.BuffersQueued == 64 && state.pCurrentBufferContext == (void *)100 && state.SamplesPlayed == 0);
    REFUSED(CALL(voice, SetSourceSampleRate, 44100));
    CHECK(host.submissions == 0 || quiet()); // Nothing plays before Start.
    CALL(voice, DestroyVoice);
    close_audio(audio);
}

// --- samples ----------------------------------------------------------------

// Every format is exact at the output rate, including the ends of its range.
static void test_pcm(void)
{
    enum { Frames = 1500 };
    static BYTE data[Frames * 8];
    static const struct { WORD tag, bits; } kinds[] = {{1, 8}, {1, 16}, {1, 24}, {1, 32}, {3, 32}};
    Audio *audio = open_audio();
    for (unsigned k = 0; k < COUNT(kinds); ++k)
        for (WORD channels = 1; channels <= 2; ++channels)
            for (int extensible = 0; extensible < 2; ++extensible) {
                const WORD bits = kinds[k].bits, bytes = bits / 8;
#define VALUE(i) ((i) == 5 ? -32768 : (i) == 6 ? (bits == 8 ? 32512 : 32767) : bits == 8 ? noise(i) / 79 * 256 : noise(i))
                for (DWORD i = 0; i < Frames * (DWORD)channels; ++i) {
                    const int value = VALUE(i);
                    uint32_t raw = (uint32_t)value << 16;
                    if (kinds[k].tag == 3) {
                        const float real = (float)value / 32768.0f;
                        raw = __builtin_bit_cast(uint32_t, real);
                    }
                    if (bits == 8) data[i] = (BYTE)(value / 256 + 128);
                    else for (int b = 0; b < bytes; ++b) data[i * bytes + b] = (BYTE)(raw >> (32 - bits + b * 8));
                }
                WAVEFORMATEXTENSIBLE format = {.Format = format_of(kinds[k].tag, channels, Rate, bits),
                                               .Samples.wValidBitsPerSample = bits, .SubFormat = PcmSubtype};
                if (extensible) {
                    format.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
                    format.Format.cbSize = 22;
                    format.SubFormat.Data1 = kinds[k].tag;
                }
                Source *voice = NULL;
                OK(TRY(&format));
                OK(submit(voice, data, Frames * channels * bytes, 0, 0));
                play_out(voice);
                CHECK(captured_frames() >= Frames && captured_frames() % Quantum == 0);
                for (DWORD i = 0; i < Frames; ++i) {
                    CHECK(captured(i, 0) == VALUE(i * channels));
                    CHECK(captured(i, 1) == VALUE(i * channels + channels - 1));
                }
                check_silent_from(Frames);
                CALL(voice, DestroyVoice);
            }
    close_audio(audio);
}

// Buffers follow one another without a gap, with their play and loop regions, and in callback order.
static void test_queue(void)
{
    enum { Total = 3000 };
    Audio *audio = open_audio();
    Source *voice = stereo(audio, listen(0));
    for (DWORD i = 0; i < Total * 2; ++i) pcm[i] = (int16_t)noise(i);
    const struct { UINT32 first, frames, play, length, loop, loopLength, loops; } parts[] = {
        {0, 1000, 0, 0, 0, 0, 0},
        {1000, 7, 0, 0, 0, 0, 0},      // Several in one pass
        {1007, 1, 0, 0, 0, 0, 0},
        {1008, 900, 100, 700, 0, 0, 0},
        {1908, 500, 50, 400, 20, 330, 2}, // The loop starts before the play region, and ends within it.
        {2408, 200, 0, 0, 0, 0, 1},
    };
    static DWORD expected[8192];
    static int events[32][2];
    DWORD count = 0;
    int happened = 0;
#define EXPECT(kind, context) (events[happened][0] = (kind), events[happened++][1] = (context))
    for (unsigned p = 0; p < COUNT(parts); ++p) {
        const UINT32 end = parts[p].length ? parts[p].play + parts[p].length : parts[p].frames;
        const UINT32 loopEnd = parts[p].loopLength ? parts[p].loop + parts[p].loopLength : end;
        const BOOL last = p == COUNT(parts) - 1;
        const XAUDIO2_BUFFER buffer = {
            last ? XAUDIO2_END_OF_STREAM : 0, parts[p].frames * 4, (const BYTE *)(pcm + parts[p].first * 2),
            parts[p].play, parts[p].length, parts[p].loop, parts[p].loopLength, parts[p].loops, (void *)(ULONG_PTR)(p + 1),
        };
        OK(CALL(voice, SubmitSourceBuffer, &buffer, NULL));
        EXPECT(BufferStart, (int)p + 1);
        UINT32 at = parts[p].play;
        for (UINT32 round = 0; round < parts[p].loops; ++round) {
            for (; at < loopEnd; ++at) expected[count++] = parts[p].first + at;
            at = parts[p].loop;
            EXPECT(LoopEnd, (int)p + 1);
        }
        for (; at < end; ++at) expected[count++] = parts[p].first + at;
        EXPECT(BufferEnd, (int)p + 1);
        if (last) EXPECT(StreamEnd, 0);
    }
    play_out(voice);
    check_events(0, events, happened);
    for (DWORD i = 0; i < count; ++i)
        CHECK(captured(i, 0) == noise(expected[i] * 2) && captured(i, 1) == noise(expected[i] * 2 + 1));
    check_silent_from(count);
    CHECK(listeners[0].passes == listeners[0].passEnds && listeners[0].passes * Quantum >= (int)count);
    CHECK(state_of(voice).SamplesPlayed == 0); // The stream has ended.

    // Without the flag, samples accumulate, also over an idle time.
    for (int i = 0; i < 2; ++i) {
        OK(submit(voice, pcm, 4000, 0, 0));
        play_out(voice);
        CHECK(state_of(voice).SamplesPlayed == 1000u * (unsigned)(i + 1) && !state_of(voice).pCurrentBufferContext);
    }
    listen(0);
    OK(submit(voice, pcm, 4000, 9, 0));
    OK(CALL(voice, Discontinuity));
    play_out(voice);
    check_events(0, (const int[][2]){{BufferStart, 9}, {BufferEnd, 9}, {StreamEnd, 0}}, 3);
    close_audio(audio);
}

// Mono at `rate` times `ratio`, in two buffers, against linear interpolation across them
static void check_resampled(Audio *audio, DWORD rate, float ratio)
{
    enum { Frames = 1800, First = 700 };
    Source *voice = voice_of(audio, format_of(1, 1, rate, 16), NULL);
    // Gentle slopes, so that a small error in the ratio is no large error in the value
    for (DWORD i = 0; i < Frames; ++i) pcm[i] = (int16_t)(1000 + 16 * (int)(i & 32 ? 32 - (i & 31) : i & 31));
    if (ratio != 1.0f) OK(CALL(voice, SetFrequencyRatio, ratio, 0));
    OK(submit(voice, pcm, First * 2, 0, 0));
    OK(submit(voice, pcm + First, (Frames - First) * 2, 0, 0));
    play_out(voice);
    const double step = (double)rate * ratio / Rate;
    DWORD count = 0;
    for (; count * step < Frames - 1; ++count) {
        const DWORD index = (DWORD)(count * step);
        const double fraction = count * step - index;
        const double error = captured(count, 0) - (pcm[index] * (1 - fraction) + pcm[index + 1] * fraction);
        CHECK(error >= -0.6 && error <= 0.6 && captured(count, 1) == captured(count, 0));
    }
    check_silent_from((DWORD)(Frames / step) + 2);
    CHECK(state_of(voice).SamplesPlayed == Frames);
    CALL(voice, DestroyVoice);
}

static void test_resampling(void)
{
    Audio *audio = open_audio();
    check_resampled(audio, 24000, 1.0f);
    check_resampled(audio, 44100, 1.0f);
    check_resampled(audio, 11025, 1.0f);
    check_resampled(audio, 96000, 1.0f);
    check_resampled(audio, Rate, 0.75f);
    check_resampled(audio, 22050, 1.3f);
    Source *voice = stereo(audio, NULL);
    float ratio = 0;
    OK(CALL(voice, SetFrequencyRatio, 5.0f, 0)); // Its maximum is 2.
    CALL(voice, GetFrequencyRatio, &ratio);
    CHECK(ratio == 2.0f);
    OK(CALL(voice, SetSourceSampleRate, 24000)); // Twice half the rate
    fill_constant(0, 1, 0, 0);
    for (DWORD i = 0; i < 2000; ++i) pcm[i] = (int16_t)noise(i);
    OK(submit(voice, pcm, 4000, 0, 0));
    play_out(voice);
    for (DWORD i = 0; i < 1000; ++i) CHECK(captured(i, 0) == noise(i * 2) && captured(i, 1) == noise(i * 2 + 1));
    close_audio(audio);

    // At 44.1 kHz winmm resamples, which keeps a constant. The rate itself shows in the length. All of
    // it is queued before the device goes on, so that winmm cannot run dry in between.
    enum { Frames = Passes * 940, Heard = Frames * 160 / 147 };
    audio = create_audio();
    OK(CALL(audio, Initialize, 0, 1));
    OK(CALL(audio, CreateMasteringVoice, &master, 2, 44100, 0, 0, NULL));
    voice = voice_of(audio, format_of(1, 2, 44100, 16), NULL);
    fill_constant(0, Frames, 5000, -5000);
    OK(submit(voice, pcm, Frames * 4, 0, 0));
    new_capture();
    host.hold = true;
    OK(CALL(voice, Start, 0, 0));
    XAUDIO2_PERFORMANCE_DATA data;
    EVENTUALLY((CALL(audio, GetPerformanceData, &data), data.CurrentLatencyInSamples == Frames));
    // Each pass fills a submission, but for what the filter holds back and the rounding.
    EVENTUALLY(host.depth == HostPeriods);
    CHECK(captured_frames() >= Heard - 32);
    OK(CALL(voice, Stop, 0, 0));
    host.hold = false;
    EVENTUALLY(captured_frames() >= Heard);
    EVENTUALLY(quiet());
    DWORD loud = 0;
    for (DWORD i = 0; i < captured_frames(); ++i) loud += captured(i, 0) > 2500 && captured(i, 1) < -2500;
    CHECK(loud >= Heard - 2 && loud <= Heard + 2);
    for (DWORD i = 50; i < Heard - 50; ++i) CHECK(captured(i, 0) == 5000 && captured(i, 1) == -5000);
    close_audio(audio);
}

// Start the voices together, so in the same pass, and expect a constant.
static void check_level(Audio *audio, Source *const *voices, int count, int left, int right)
{
    CALL(audio, StopEngine);
    for (int i = 0; i < count; ++i) {
        OK(submit(voices[i], pcm + i * 2000, 2000, 0, 0)); // 500 frames
        OK(CALL(voices[i], Start, 0, 0));
    }
    new_capture();
    OK(CALL(audio, StartEngine));
    for (int i = 0; i < count; ++i) EVENTUALLY(state_of(voices[i]).BuffersQueued == 0);
    for (int i = 0; i < count; ++i) OK(CALL(voices[i], Stop, 0, 0));
    EVENTUALLY(quiet());
    for (DWORD i = 0; i < 500; ++i) CHECK(captured(i, 0) == left && captured(i, 1) == right);
    check_silent_from(500);
}

static void test_volume(void)
{
    Audio *audio = open_audio();
    Source *voices[3];
    for (int i = 0; i < 3; ++i) {
        voices[i] = stereo(audio, NULL);
        fill_constant((DWORD)i * 1000, 1000, i < 2 ? 30000 : -30000, i < 2 ? -30000 : 30000);
    }
    check_level(audio, voices, 1, 30000, -30000);
    check_level(audio, voices, 2, 32767, -32768);
    check_level(audio, voices, 3, 30000, -30000); // Only the sum is clipped.

    fill_constant(0, 1000, 1000, 3000);
    Source *voice = voices[0];
    float value = 0, pair[2] = {0}, matrix[4] = {0};
    OK(CALL(voice, SetVolume, 0.5f, 0));
    CALL(voice, GetVolume, &value);
    CHECK(value == 0.5f);
    check_level(audio, voices, 1, 500, 1500);
    OK(CALL(voice, SetVolume, -2.0f, 0)); // Inverted
    check_level(audio, voices, 1, -2000, -6000);
    OK(CALL(voice, SetVolume, 1.0f, 0));
    OK(CALL(voice, SetChannelVolumes, 2, ((const float[]){0.25f, 3.0f}), 0));
    CALL(voice, GetChannelVolumes, 2, pair);
    CHECK(pair[0] == 0.25f && pair[1] == 3.0f);
    check_level(audio, voices, 1, 250, 9000);
    OK(CALL(voice, SetChannelVolumes, 2, ((const float[]){1.0f, 1.0f}), 0));

    // By output channel, then source channel: left = 1 L + 0.5 R, right = 0.25 L + 0 R
    const float given[4] = {1.0f, 0.5f, 0.25f, 0.0f};
    CALL(voice, GetOutputMatrix, NULL, 2, 2, matrix);
    CHECK(matrix[0] == 1 && matrix[1] == 0 && matrix[2] == 0 && matrix[3] == 1);
    OK(CALL(voice, SetOutputMatrix, (IXAudio2Voice *)master, 2, 2, given, 0));
    CALL(voice, GetOutputMatrix, (IXAudio2Voice *)master, 2, 2, matrix);
    for (int i = 0; i < 4; ++i) CHECK(matrix[i] == given[i]);
    check_level(audio, voices, 1, 2500, 250);
    OK(CALL(master, SetVolume, 2.0f, 0));
    OK(CALL(master, SetChannelVolumes, 2, ((const float[]){0.5f, 2.0f}), 0));
    CALL(master, GetVolume, &value);
    CALL(master, GetChannelVolumes, 2, pair);
    CHECK(value == 2.0f && pair[0] == 0.5f && pair[1] == 2.0f);
    check_level(audio, voices, 1, 2500, 1000);

    // Without an output, a voice still consumes its buffers.
    const XAUDIO2_VOICE_SENDS nowhere = {0};
    OK(CALL(voice, SetOutputVoices, &nowhere));
    REFUSED(CALL(voice, SetOutputMatrix, NULL, 2, 2, given, 0));
    check_level(audio, voices, 1, 0, 0);
    OK(CALL(voice, SetOutputVoices, NULL));
    check_level(audio, voices, 1, 2500, 1000);
    close_audio(audio);
}

// --- transport --------------------------------------------------------------

static void test_transport(void)
{
    Audio *audio = open_audio();
    Source *voice = stereo(audio, listen(0));
    for (DWORD i = 0; i < 40000; ++i) pcm[i] = (int16_t)noise(i);

    // Only so many passes are mixed ahead. Stop keeps the position, and Start goes on from there.
    OK(submit(voice, pcm, 5000 * 4, 1, 0));
    new_capture();
    host.hold = true;
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(state_of(voice).SamplesPlayed == Ahead);
    XAUDIO2_PERFORMANCE_DATA data;
    EVENTUALLY((CALL(audio, GetPerformanceData, &data), data.CurrentLatencyInSamples == Ahead));
    CHECK(data.ActiveSourceVoiceCount == 1 && data.TotalSourceVoiceCount == 1);
    Sleep(20);
    CHECK(state_of(voice).SamplesPlayed == Ahead); // Paced by the device
    // All of it is on the device, whose queue is short: smaller submissions would hold less, and it would run dry.
    CHECK(host.depth == HostPeriods && captured_frames() == Ahead);
    OK(CALL(voice, Stop, 0, 0));
    host.hold = false;
    EVENTUALLY(captured_frames() >= Ahead);
    EVENTUALLY(quiet());
    CHECK(captured_frames() == Ahead && state_of(voice).BuffersQueued == 1);
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(state_of(voice).BuffersQueued == 0);
    OK(CALL(voice, Stop, 0, 0));
    EVENTUALLY(quiet());
    for (DWORD i = 0; i < 5000; ++i) CHECK(captured(i, 0) == noise(i * 2) && captured(i, 1) == noise(i * 2 + 1));
    check_silent_from(5000);
    check_events(0, (const int[][2]){{BufferStart, 1}, {BufferEnd, 1}}, 2);

    // Flushing a stopped voice drops everything. The ends of what it dropped are still reported, once,
    // and never those of buffers submitted afterwards.
    listen(0);
    CALL(audio, StopEngine);
    for (int i = 2; i <= 4; ++i) OK(submit(voice, pcm, 4000, i, 0));
    OK(CALL(voice, FlushSourceBuffers));
    OK(submit(voice, pcm + 2000, 4000, 5, 0));
    XAUDIO2_VOICE_STATE state = state_of(voice);
    CHECK(state.BuffersQueued == 4 && state.pCurrentBufferContext == (void *)5);
    OK(CALL(audio, StartEngine));
    check_events(0, (const int[][2]){{BufferEnd, 2}, {BufferEnd, 3}, {BufferEnd, 4}}, 3);
    CHECK(state_of(voice).BuffersQueued == 1);
    play_out(voice);
    for (DWORD i = 0; i < 1000; ++i) CHECK(captured(i, 0) == noise(2000 + i * 2));
    check_silent_from(1000);
    check_events(0, (const int[][2]){{BufferEnd, 2}, {BufferEnd, 3}, {BufferEnd, 4}, {BufferStart, 5}, {BufferEnd, 5}}, 5);

    // A started voice finishes the buffer it is in; what comes after the flush follows that at once.
    listen(0);
    new_capture();
    host.hold = true;
    OK(submit(voice, pcm, 5000 * 4, 6, 0));
    OK(submit(voice, pcm, 4000, 7, 0));
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listeners[0].passEnds == Passes);
    OK(CALL(voice, FlushSourceBuffers));
    OK(submit(voice, pcm + 20000, 4000, 8, 0));
    check_events(0, (const int[][2]){{BufferStart, 6}, {BufferEnd, 7}}, 2); // Without waiting for the device
    host.hold = false;
    EVENTUALLY(state_of(voice).BuffersQueued == 0);
    OK(CALL(voice, Stop, 0, 0));
    EVENTUALLY(quiet());
    for (DWORD i = 0; i < 6000; ++i) CHECK(captured(i, 0) == noise((i < 5000 ? i : 10000 + i - 5000) * 2));
    check_silent_from(6000);

    // Once stopped, the same buffer can be flushed as well, and the next one starts at its beginning.
    listen(0);
    new_capture();
    host.hold = true;
    OK(submit(voice, pcm, 5000 * 4, 9, 0));
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listeners[0].passEnds == Passes);
    OK(CALL(voice, Stop, 0, 0));
    OK(CALL(voice, FlushSourceBuffers));
    host.hold = false;
    EVENTUALLY(state_of(voice).BuffersQueued == 0);
    OK(submit(voice, pcm + 20000, 4000, 10, 0));
    play_out(voice);
    for (DWORD i = 0; i < 1000; ++i) CHECK(captured(i, 0) == noise(20000 + i * 2));
    check_events(0, (const int[][2]){{BufferStart, 9}, {BufferEnd, 9}, {BufferStart, 10}, {BufferEnd, 10}}, 4);

    // An endless loop ends with its round after ExitLoop, and the rest of the buffer follows.
    listen(0);
    new_capture();
    const XAUDIO2_BUFFER loop = {.AudioBytes = 3000 * 4, .pAudioData = (const BYTE *)pcm, .LoopBegin = 500,
                                 .LoopLength = 700, .LoopCount = XAUDIO2_LOOP_INFINITE, .pContext = (void *)11};
    OK(CALL(voice, SubmitSourceBuffer, &loop, NULL));
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listeners[0].count >= 6);
    OK(CALL(voice, ExitLoop, 0));
    EVENTUALLY(state_of(voice).BuffersQueued == 0);
    OK(CALL(voice, Stop, 0, 0));
    EVENTUALLY(quiet());
    const DWORD rounds = (DWORD)listeners[0].count - 2; // Between the buffer's start and end
    for (DWORD i = 0; i < 3000 + rounds * 700; ++i) {
        const DWORD back = i < 1200 ? 0 : (i - 500) / 700;
        const DWORD frame = i - (back < rounds ? back : rounds) * 700;
        CHECK(captured(i, 0) == noise(frame * 2) && captured(i, 1) == noise(frame * 2 + 1));
    }
    check_silent_from(3000 + rounds * 700);
    close_audio(audio);
}

static void test_engine_callbacks(void)
{
    Audio *audio = open_audio();
    struct Watcher watcher = {.methods = &watcherMethods}, leaving = {.methods = &watcherMethods, .leave = audio};
    IXAudio2EngineCallback *callback = (IXAudio2EngineCallback *)&watcher;
    INVALID(CALL(audio, RegisterForCallbacks, NULL));
    OK(CALL(audio, RegisterForCallbacks, callback)); // Passes now run without any voice.
    EVENTUALLY(watcher.ends >= 5);
    OK(CALL(audio, RegisterForCallbacks, (IXAudio2EngineCallback *)&leaving));
    EVENTUALLY(leaving.starts == 1);
    // Registered during a pass, it may have seen the end of that one.
    const int before = watcher.starts, ends = leaving.ends;
    EVENTUALLY(watcher.starts > before + 5);
    CHECK(leaving.starts == 1 && leaving.ends == ends && ends <= 1);
    CALL(audio, StopEngine);
    EVENTUALLY(quiet());
    CHECK(watcher.starts == watcher.ends);
    OK(CALL(audio, StartEngine));
    EVENTUALLY(!quiet());
    CALL(audio, UnregisterForCallbacks, callback);
    const int after = watcher.starts + watcher.ends;
    EVENTUALLY(quiet());
    CHECK(after == watcher.starts + watcher.ends && !watcher.errors);
    close_audio(audio);
}

// --- callback reentry -------------------------------------------------------

static DWORD WINAPI query_thread(LPVOID voice)
{
    state_of(voice);
    return 0;
}

// Submit the next buffer only when the last has ended, from its callback: there must be no gap.
static void chain_hook(struct Listener *listener, enum Kind kind, void *context)
{
    if (kind == BufferStart && !listener->state++) {
        // No lock may be held here: another thread can use the voice meanwhile.
        HANDLE thread = CreateThread(NULL, 0, query_thread, listener->target, 0, NULL);
        CHECK(WaitForSingleObject(thread, 5000) == WAIT_OBJECT_0);
        CloseHandle(thread);
    }
    if (kind != BufferEnd) return;
    const int next = (int)(ULONG_PTR)context + 1;
    if (next <= 20) OK(submit(listener->target, pcm + (next - 1) * 2 * 333, 333 * 4, next, next == 20 ? XAUDIO2_END_OF_STREAM : 0));
}

// What a pass is short of is asked for before it is mixed.
static void feed_hook(struct Listener *listener, enum Kind kind, void *context)
{
    (void)context;
    if (kind != PassStart || listener->state >= 10) return;
    CHECK(listener->required == Quantum * 4);
    OK(submit(listener->target, pcm + listener->state++ * Quantum * 2, Quantum * 4, 0, 0));
}

// Stop, flush and replace the voice's queue in the middle of a pass.
static void replace_hook(struct Listener *listener, enum Kind kind, void *context)
{
    if (kind != BufferEnd || context != (void *)1) return;
    OK(CALL((Source *)listener->target, Stop, 0, 0));
    OK(CALL((Source *)listener->target, FlushSourceBuffers));
    OK(submit(listener->target, pcm + 10000, 400, 4, 0));
    OK(CALL((Source *)listener->target, Start, 0, 0));
}

static void test_reentry(void)
{
    Audio *audio = open_audio();
    for (DWORD i = 0; i < 20 * Quantum; ++i) pcm[i] = (int16_t)noise(i);
    struct Listener *listener = &listeners[0];
    Source *voice = stereo(audio, listen(0));
    listener->hook = chain_hook;
    listener->target = voice;
    OK(submit(voice, pcm, 333 * 4, 1, 0));
    new_capture();
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listener->count == 41);
    CHECK(listener->events[40].kind == StreamEnd);
    OK(CALL(voice, Stop, 0, 0));
    EVENTUALLY(quiet());
    for (DWORD i = 0; i < 20 * 333; ++i) CHECK(captured(i, 0) == noise(i * 2) && captured(i, 1) == noise(i * 2 + 1));
    check_silent_from(20 * 333);

    listen(0);
    listener->hook = feed_hook;
    new_capture();
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listener->count == 20);
    OK(CALL(voice, Stop, 0, 0));
    EVENTUALLY(quiet());
    for (DWORD i = 0; i < 10 * Quantum; ++i) CHECK(captured(i, 0) == noise(i * 2));
    check_silent_from(10 * Quantum);

    listen(0);
    listener->hook = replace_hook;
    for (int i = 1; i <= 3; ++i) OK(submit(voice, pcm + i * 200, 400, i, 0));
    play_out(voice);
    check_events(0, (const int[][2]){{BufferStart, 1}, {BufferEnd, 1}, {BufferEnd, 2}, {BufferEnd, 3}, {BufferStart, 4}, {BufferEnd, 4}}, 6);
    for (DWORD i = 0; i < 200; ++i) CHECK(captured(i, 0) == noise((i < 100 ? 200 : 10000 - 200) + i * 2));
    check_silent_from(200);
    close_audio(audio);
}

// --- lifetime ---------------------------------------------------------------

// Destroy the voice itself, and one that the pass has yet to reach or has just passed.
static void destroy_hook(struct Listener *listener, enum Kind kind, void *context)
{
    if (kind != BufferEnd || context != (void *)1) return;
    if (listener->other) CALL((Source *)listener->other, DestroyVoice);
    CALL((Source *)listener->target, DestroyVoice);
    listener->state = 1;
}

static void release_hook(struct Listener *listener, enum Kind kind, void *context)
{
    if (kind != BufferStart || context != (void *)1) return;
    CHECK(CALL((Audio *)listener->target, Release) == 0);
    listener->state = 1;
}

// The mastering voice can go in a callback too, but not be replaced there.
static void master_hook(struct Listener *listener, enum Kind kind, void *context)
{
    if (kind != BufferEnd || context != (void *)1) return;
    CALL((Source *)listener->other, DestroyVoice);
    CALL(master, DestroyVoice);
    Mastering *again = NULL;
    REFUSED(CALL((Audio *)listener->target, CreateMasteringVoice, &again, 0, 0, 0, 0, NULL));
    listener->state = 1;
}

static void slow_hook(struct Listener *listener, enum Kind kind, void *context)
{
    (void)context;
    if (kind != BufferStart) return;
    listener->state = 1;
    Sleep(100);
    listener->state = 2;
}

static DWORD WINAPI resume_thread(LPVOID unused)
{
    (void)unused;
    Sleep(100);
    host.hold = false;
    return 0;
}

static void test_lifetime(void)
{
    struct Listener *listener = &listeners[0];
    fill_constant(0, 2 * Quantum, 100, 200);
    for (int order = 0; order < 2; ++order) {
        Audio *audio = open_audio();
        Source *first = order ? NULL : stereo(audio, listen(1)), *voice = stereo(audio, listen(0));
        if (order) first = stereo(audio, listen(1));
        OK(submit(first, pcm, 2 * Quantum * 4, 7, 0)); // Longer than a pass
        OK(submit(voice, pcm, 400, 1, 0));
        OK(submit(voice, pcm, 400, 2, 0));
        listener->hook = destroy_hook;
        listener->target = voice;
        listener->other = first;
        const int blocks = *bridge->blocks;
        CALL(audio, StopEngine);
        OK(CALL(first, Start, 0, 0));
        OK(CALL(voice, Start, 0, 0));
        OK(CALL(audio, StartEngine));
        EVENTUALLY(listener->state && *bridge->blocks == blocks - 2);
        EVENTUALLY(quiet());
        CHECK(listener->count == 2); // Not the second buffer, and no end of the stream
        CHECK(listener->passes == listener->passEnds + 1); // Nor the end of this pass
        CHECK(listeners[1].count == order); // Reached first only if created last
        close_audio(audio);
    }

    // The last reference goes in a callback: no more callbacks, and nothing leaks.
    Audio *audio = open_audio();
    Source *voice = stereo(audio, listen(0));
    listener->hook = release_hook;
    listener->target = audio;
    OK(submit(voice, pcm, 400, 1, XAUDIO2_END_OF_STREAM));
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listener->state);
    check_released();
    CHECK(listener->count == 1 && listener->passEnds == 0);

    audio = open_audio();
    voice = stereo(audio, listen(0));
    listener->hook = master_hook;
    listener->target = audio;
    listener->other = voice;
    OK(submit(voice, pcm, 400, 1, XAUDIO2_END_OF_STREAM));
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listener->state);
    OK(CALL(audio, CreateMasteringVoice, &master, 0, 0, 0, 0, NULL)); // Waits for the old one to close.
    CHECK(listener->count == 2);
    voice = stereo(audio, NULL);
    OK(submit(voice, pcm, 4000, 0, 0));
    play_out(voice);
    for (DWORD i = 0; i < 1000; ++i) CHECK(captured(i, 0) == 100 && captured(i, 1) == 200);

    // Another thread waits for the callback in progress, and there is none afterwards. What was mixed is heard.
    for (int whole = 0; whole < 2; ++whole) {
        voice = stereo(audio, listen(0));
        listener->hook = slow_hook;
        OK(submit(voice, pcm, 4000, 1, 0));
        OK(CALL(voice, Start, 0, 0));
        EVENTUALLY(listener->state);
        if (whole) CHECK(CALL(audio, Release) == 0);
        else CALL(voice, DestroyVoice);
        CHECK(listener->state == 2);
        const int count = listener->count, ends = listener->passEnds;
        Sleep(50);
        CHECK(listener->count == count && listener->passEnds == ends);
    }
    check_released();

    // Destroying a voice right after its last callback does not cut off its end, most of which is
    // still queued.
    enum { Frames = Ahead - 40 };
    fill_constant(0, Frames, 100, 200);
    audio = open_audio();
    new_capture();
    host.hold = true;
    voice = stereo(audio, listen(0));
    OK(submit(voice, pcm, Frames * 4, 1, XAUDIO2_END_OF_STREAM));
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listener->passEnds == Passes);
    CHECK(listener->count == 3 && host.consumed == 0);
    HANDLE thread = CreateThread(NULL, 0, resume_thread, NULL, 0, NULL);
    CALL(voice, DestroyVoice);
    CALL(master, DestroyVoice); // Waits for the device, too.
    CHECK(WaitForSingleObject(thread, 5000) == WAIT_OBJECT_0);
    CloseHandle(thread);
    CHECK(host.consumed >= Frames * 4 && host.handles == 0 && host.modules == 0);
    for (DWORD i = 0; i < Frames; ++i) CHECK(captured(i, 0) == 100 && captured(i, 1) == 200);
    close_audio(audio);
}

static atomic_bool racing;
static DWORD WINAPI race_thread(LPVOID audio)
{
    unsigned seed = (unsigned)GetCurrentThreadId() * 7919;
    while (racing) {
        Source *voice = stereo(audio, (IXAudio2VoiceCallback *)&listeners[1]);
        for (int i = 0; i < 4; ++i) OK(submit(voice, pcm, 400 * (1 + (seed >> i) % 7), i, 0));
        OK(CALL(voice, Start, 0, 0));
        seed = seed * 1103515245 + 12345;
        if (seed & 0x10000) Sleep(seed >> 17 & 3);
        if (seed & 0x20000) OK(CALL(voice, FlushSourceBuffers));
        if (seed & 0x40000) OK(CALL(voice, Stop, 0, 0));
        OK(CALL(voice, SetVolume, 0.01f, 0));
        CALL(voice, DestroyVoice);
    }
    return 0;
}

static void drop_hook(struct Listener *listener, enum Kind kind, void *context)
{
    (void)kind, (void)context;
    listener->count = 0;
}

// Voices come and go on several threads under a running mixer. Freed blocks are inaccessible.
static void test_race(void)
{
    Audio *audio = open_audio();
    listen(1);
    listeners[1].hook = drop_hook;
    new_capture();
    racing = true;
    HANDLE threads[4];
    for (int i = 0; i < 4; ++i) threads[i] = CreateThread(NULL, 0, race_thread, audio, 0, NULL);
    // Far faster than real time, but in all no more periods than the capture has room for.
    enum { Rounds = 40, Steps = HostCaptureBytes / 4096 / Rounds - 1 };
    bridge->hold();
    for (int i = 0; i < Rounds; ++i) {
        host.step = Steps;
        Sleep(25);
    }
    racing = false;
    for (int i = 0; i < 4; ++i) {
        CHECK(WaitForSingleObject(threads[i], 10000) == WAIT_OBJECT_0);
        CloseHandle(threads[i]);
    }
    CHECK(listeners[1].passes > 20);
    close_audio(audio);
}

static void check_loss(atomic_bool *fault)
{
    Audio *audio = open_audio();
    struct Watcher watcher = {.methods = &watcherMethods};
    OK(CALL(audio, RegisterForCallbacks, (IXAudio2EngineCallback *)&watcher));
    fill_constant(0, 1000, 100, 200);
    Source *voice = stereo(audio, listen(0));
    const XAUDIO2_BUFFER loop = {.AudioBytes = 4000, .pAudioData = (const BYTE *)pcm, .LoopCount = 255};
    OK(CALL(voice, SubmitSourceBuffer, &loop, NULL));
    OK(CALL(voice, Start, 0, 0));
    EVENTUALLY(listeners[0].passes > 5);
    *fault = true;
    EVENTUALLY(watcher.errors);
    CHECK(watcher.error == XAUDIO2_E_DEVICE_INVALIDATED);
    const int passes = listeners[0].passes;
    CHECK(submit(voice, pcm, 4000, 0, 0) == XAUDIO2_E_DEVICE_INVALIDATED);
    CHECK(CALL(voice, Start, 0, 0) == XAUDIO2_E_DEVICE_INVALIDATED);
    CHECK(CALL(audio, StartEngine) == XAUDIO2_E_DEVICE_INVALIDATED);
    Sleep(50);
    CHECK(watcher.errors == 1 && listeners[0].passes == passes);
    *fault = false;
    CALL(voice, DestroyVoice);
    CALL(master, DestroyVoice);
    CALL(audio, UnregisterForCallbacks, (IXAudio2EngineCallback *)&watcher);
    OK(CALL(audio, CreateMasteringVoice, &master, 0, 0, 0, 0, NULL));
    voice = stereo(audio, NULL);
    OK(submit(voice, pcm, 4000, 0, 0));
    play_out(voice);
    for (DWORD i = 0; i < 1000; ++i) CHECK(captured(i, 0) == 100 && captured(i, 1) == 200);
    close_audio(audio);
}

static void test_loss(void)
{
    check_loss(&host.failSubmit);
    check_loss(&host.failPoll);
}

// --- registration -----------------------------------------------------------

#define CLASS L"SOFTWARE\\Classes\\CLSID\\{5a508685-a254-4fba-9b82-9a24b00306af}"

static void set_value(const WCHAR *path, const WCHAR *name, const WCHAR *text)
{
    HKEY key;
    DWORD disposition, bytes = 2;
    while (text[bytes / 2 - 1]) bytes += 2;
    LSTATUS status = RegCreateKeyExW(HKEY_LOCAL_MACHINE, path, 0, NULL, 0, KEY_WRITE, NULL, &key, &disposition);
    if (status == ERROR_CHILD_MUST_BE_VOLATILE)
        status = RegCreateKeyExW(HKEY_LOCAL_MACHINE, path, 0, NULL, REG_OPTION_VOLATILE, KEY_WRITE, NULL, &key, &disposition);
    OK(status);
    OK(RegSetValueExW(key, name, 0, REG_SZ, (const BYTE *)text, bytes));
    RegCloseKey(key);
}

static BOOL value_is(const WCHAR *path, const WCHAR *name, const WCHAR *text)
{
    HKEY key;
    WCHAR found[256];
    DWORD bytes = sizeof found, type = 0;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, path, 0, KEY_READ, &key)) return FALSE;
    const LSTATUS status = RegQueryValueExW(key, name, NULL, &type, (BYTE *)found, &bytes);
    RegCloseKey(key);
    return !status && type == REG_SZ && text_is(found, text);
}

static HRESULT try_com(void)
{
    Audio *audio = NULL;
    const HRESULT hr = CoCreateInstance(&CLSID_Audio, NULL, CLSCTX_INPROC_SERVER, &IID_Audio, (void **)&audio);
    CHECK(SUCCEEDED(hr) == (audio != NULL));
    if (audio) CHECK(CALL(audio, Release) == 0);
    return hr;
}

static void test_registration(void)
{
    static const WCHAR server[] = CLASS L"\\InprocServer32", foreign[] = L"C:\\DirectX\\xaudio2_7.dll";
    enum { Base = 4 };
    registry_reset(FALSE);
    CHECK(try_com() == REGDB_E_CLASSNOTREG); // Loading the DLL registers nothing.
    OK(DllUnregisterServer());
    CHECK(windows.writes == 0);
    for (int i = 0; i < 2; ++i) { // Again changes nothing.
        OK(DllRegisterServer());
        CHECK(registry_keys() == Base + 2 && registry_volatile(CLASS) && registry_volatile(server));
        CHECK(windows.writes == 6 && windows.persistentWrites == 0);
        CHECK(value_is(server, NULL, windows.modulePath) && value_is(server, L"ThreadingModel", L"Both"));
        OK(try_com());
    }

    // The same class registered by another copy, which neither call may touch.
    const WCHAR *own = windows.modulePath;
    windows.modulePath = L"D:\\copy\\xaudio2_7.dll";
    CHECK(DllRegisterServer() == SELFREG_E_CLASS && DllUnregisterServer() == SELFREG_E_CLASS);
    windows.modulePath = own;
    CHECK(value_is(server, NULL, own));
    // Another product took ours over.
    set_value(server, NULL, foreign);
    CHECK(DllRegisterServer() == SELFREG_E_CLASS && DllUnregisterServer() == SELFREG_E_CLASS);
    CHECK(value_is(server, NULL, foreign) && registry_keys() == Base + 2);
    set_value(server, NULL, own);
    // Somebody's subkey stays.
    set_value(CLASS L"\\Extra", NULL, L"x");
    CHECK(FAILED(DllUnregisterServer()) && value_is(CLASS L"\\Extra", NULL, L"x"));
    OK(RegDeleteKeyW(HKEY_LOCAL_MACHINE, CLASS L"\\Extra"));
    OK(DllUnregisterServer()); // Also completes an interrupted one
    CHECK(registry_keys() == Base && try_com() == REGDB_E_CLASSNOTREG);

    // Registered by another product all along, even with this very path
    for (int i = 0; i < 2; ++i) {
        registry_reset(FALSE);
        set_value(CLASS, NULL, L"XAudio2");
        set_value(server, NULL, i ? own : foreign);
        CHECK(DllRegisterServer() == SELFREG_E_CLASS && DllUnregisterServer() == SELFREG_E_CLASS);
        CHECK(value_is(server, NULL, i ? own : foreign) && value_is(CLASS, NULL, L"XAudio2") && registry_keys() == Base + 2);
    }

    // The guest's own registration, of this very file
    registry_reset(FALSE);
    registry_publish_trusted();
    OK(try_com());
    CHECK(DllRegisterServer() == SELFREG_E_CLASS && DllUnregisterServer() == SELFREG_E_CLASS);
    CHECK(windows.writes == 0 && registry_is_trusted());
    OK(try_com());

    // Ours, but persistent: if complete, it stays as it is, and otherwise a volatile one replaces it.
    registry_reset(FALSE);
    set_value(CLASS, L"RbtOwner", own);
    set_value(server, L"ThreadingModel", L"Both");
    set_value(server, NULL, own);
    windows.writes = windows.persistentWrites = 0;
    OK(DllRegisterServer());
    CHECK(windows.writes == 0);
    OK(DllUnregisterServer());
    CHECK(registry_keys() == Base);
    for (int i = 0; i < 2; ++i) {
        set_value(CLASS, L"RbtOwner", own);
        if (i) set_value(server, L"ThreadingModel", L"Both");
        windows.persistentWrites = 0;
        OK(DllRegisterServer());
        CHECK(windows.persistentWrites == 0 && registry_volatile(CLASS) && registry_volatile(server));
        OK(try_com());
        OK(DllUnregisterServer());
    }

    // Whichever write fails, nothing remains.
    registry_reset(FALSE);
    int failures = 0;
    for (int at = 1;; ++at) {
        windows.failIn = at;
        const HRESULT hr = DllRegisterServer();
        windows.failIn = 0;
        if (hr == S_OK) break;
        CHECK(hr == HRESULT_FROM_WIN32(ERROR_NO_SYSTEM_RESOURCES) && registry_keys() == Base);
        ++failures;
    }
    CHECK(failures == 6);
    OK(DllUnregisterServer());

    // A guest without a disk for its registry
    registry_reset(TRUE);
    OK(DllRegisterServer());
    CHECK(registry_volatile(CLASS) && registry_volatile(server));
    OK(try_com());
    OK(DllUnregisterServer());
    CHECK(registry_keys() == Base);
}

int WINAPI TestMain(const struct Bridge *given)
{
    bridge = given;
    CHECK(bridge->hostBytes == sizeof(struct Host));
    CHECK(WaveDllMain(instance, DLL_PROCESS_ATTACH, NULL));
    CHECK(DllMain(instance, DLL_PROCESS_ATTACH, NULL));
#define RUN(test) (test(), check_released(), bridge->pass(#test))
    RUN(test_registration);
    RUN(test_com);
    RUN(test_mastering);
    RUN(test_formats);
    RUN(test_unsupported);
    RUN(test_submit);
    RUN(test_pcm);
    RUN(test_queue);
    RUN(test_resampling);
    RUN(test_volume);
    RUN(test_transport);
    RUN(test_engine_callbacks);
    RUN(test_reentry);
    RUN(test_lifetime);
    RUN(test_race);
    RUN(test_loss);
    CHECK(DllMain(instance, DLL_PROCESS_DETACH, NULL));
    CHECK(WaveDllMain(instance, DLL_PROCESS_DETACH, NULL));
    return 0;
}
