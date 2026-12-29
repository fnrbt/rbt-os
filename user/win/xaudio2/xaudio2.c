// xaudio2_7.dll: XAudio2 2.7 source voices over winmm's waveOut.
//
// Xaudio2.fs has the formats, the buffer queue, the resampler and the mixer. This file has the COM
// objects and, for as long as there is a mastering voice, one worker thread that feeds its stream.
//
// The worker mixes passes of 21 ms, up to four ahead of the device, and makes every callback. As in
// Windows, a buffer has ended when it has been mixed, not when it has been heard. While no voice is
// started and no engine callback is registered, nothing is mixed or sent.
//
// Callbacks may call anything. What they destroy goes away as soon as they return; other threads
// that destroy something wait for a callback in progress. After either, there are no more callbacks.
//
// If the stream fails, voices stop, OnCriticalError reports XAUDIO2_E_DEVICE_INVALIDATED, and so do
// later calls until the mastering voice is destroyed and created again.
//
// Limits, all reported as errors: one stream per process, which is winmm's limit; stereo output at
// 44.1 or 48 kHz; mono or stereo sources, PCM or float; no submix voices, effects, filters or
// deferred operation sets.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <mmsystem.h>
#include <mmreg.h>
#include <olectl.h>
#include "xaudio2_7.h"

enum {
    // winmm.dll queues four submissions on the device, of up to 1024 frames each, and submits a lone
    // header as it is. So a pass has to fill a submission: shorter ones use up the queue with less
    // audio in it, and the device, which takes 1024 frames at a time, runs dry. 85 ms, as in dsound.dll.
    Periods = 4, MaxFrames = 1024,
    Frames44 = 940, // At 44.1 kHz: 1023.1 frames for the device. One more would not fit.
    PollMs = 100, // waveOut reports a failure only when asked.
    MaxCallbacks = 16,
    PathChars = 512, // Larger frames would need stack probes, which come from a CRT.
};
static const HRESULT DeviceInUse = (HRESULT)0x8889000a;       // AUDCLNT_E_DEVICE_IN_USE
static const HRESULT UnsupportedFormat = (HRESULT)0x88890008; // AUDCLNT_E_UNSUPPORTED_FORMAT

// --- Xaudio2.fs -----------------------------------------------------------------

struct Entry { int64_t data, context, playBegin, playEnd, loopBegin, loopEnd, loops, flags; };
struct Core {
    int64_t channels, kind, align, rate, outputRate, stepWhole, stepFraction;
    int64_t playing, filled, position, fraction, played, streamEnded, connected;
    double gains[4];
    float volume, channelVolumes[2], matrix[4]; // By source channel, then output channel
    int64_t count;
    struct Entry queue[XAUDIO2_MAX_QUEUED_BUFFERS];
};
_Static_assert(offsetof(struct Core, outputRate) == 32 && offsetof(struct Core, playing) == 56 &&
               offsetof(struct Core, played) == 88 && offsetof(struct Core, connected) == 104 &&
               offsetof(struct Core, gains) == 112 && offsetof(struct Core, volume) == 144 &&
               offsetof(struct Core, matrix) == 156 && offsetof(struct Core, count) == 176 &&
               offsetof(struct Core, queue) == 184 && sizeof(struct Entry) == 64, "Xaudio2.fs layouts");
_Static_assert(offsetof(XAUDIO2_BUFFER, pContext) == 36 && offsetof(WAVEFORMATEXTENSIBLE, SubFormat) == 24,
               "structures Xaudio2.fs reads");

enum Event { Idle, BufferStart, BufferEnd, LoopEnd, StreamEnd, PassStart, PassEnd, DeviceLost };

int64_t WINAPI RbtXaFormat(const WAVEFORMATEX *, struct Core *);
int64_t WINAPI RbtXaLevels(const float *, int64_t count);
void WINAPI RbtXaGain(struct Core *);
int64_t WINAPI RbtXaRatio(const float *);
void WINAPI RbtXaPace(struct Core *, const float *ratio);
int64_t WINAPI RbtXaSubmit(struct Core *, const XAUDIO2_BUFFER *);
void WINAPI RbtXaFlush(struct Core *);
void WINAPI RbtXaDiscontinuity(struct Core *);
void WINAPI RbtXaExitLoop(struct Core *);
void *WINAPI RbtXaCurrent(const struct Core *);
int64_t WINAPI RbtXaPending(const struct Core *);
int64_t WINAPI RbtXaBegin(struct Core *, int64_t frames);
int64_t WINAPI RbtXaNext(struct Core *, double *target, int64_t frames, void **context);
void WINAPI RbtXaFinish(const double *source, int16_t *target, int64_t frames, const float *levels);

// --- objects --------------------------------------------------------------------

struct Source {
    const IXAudio27SourceVoiceVtbl *methods;
    struct Engine *engine;
    struct Source *next;
    IXAudio2VoiceCallback *callback;
    UINT32 flags;
    float ratio, maxRatio;
    BOOL pinned; // The worker is using it, and frees it if it dies meanwhile.
    BOOL dead;
    struct Core core;
};

struct Master {
    const IXAudio2VoiceVtbl *methods;
    struct Engine *engine;
    float levels[3]; // Volume and channel volumes
};

// A closing stream still has a thread to join; its worker needs no more of the engine by then.
enum State { StreamNone, StreamOpening, StreamOpen, StreamClosing };

struct Engine {
    const IXAudio27Vtbl *methods;
    LONG refs;
    // `lock` guards everything here, and is never held while calling waveOut or the application.
    // The worker holds `dispatch` during a callback, and takes `lock` inside it.
    CRITICAL_SECTION lock, dispatch;
    BOOL initialized, started;
    IXAudio2EngineCallback *callbacks[MaxCallbacks];
    struct Source *sources;
    struct Source *cursor; // The next one that the worker will visit
    struct Master master;

    enum State state;
    BOOL quit, lost, closed;
    BOOL orphan; // Released for the last time in a callback, so the worker frees the engine.
    DWORD workerId, rate, frames;
    DWORD queued, glitches;
    HANDLE thread, wake;
    HWAVEOUT wave;
    HMODULE module;
    // The worker's own while it runs
    WAVEHDR *headers;
    double mix[MaxFrames * 2];
    int16_t pcm[Periods][MaxFrames * 2];
    _Alignas(16) BYTE headerStorage[Periods * sizeof(WAVEHDR)];
};

static HINSTANCE instance;
static LONG objects; // Engines, class factory references and server locks

static void *allocate(size_t size) { return HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, size); }
static void release(void *memory) { if (memory) HeapFree(GetProcessHeap(), 0, memory); }

static void copy(void *target, const void *source, size_t size)
{
    BYTE *to = target;
    for (const BYTE *from = source; size; --size) *to++ = *from++;
}

static void clear(void *at, size_t size)
{
    for (BYTE *to = at; size; --size) *to++ = 0;
}

static BOOL same(const GUID *a, const GUID *b)
{
    const BYTE *x = (const BYTE *)a, *y = (const BYTE *)b;
    for (size_t i = 0; i < sizeof *a; ++i)
        if (x[i] != y[i]) return FALSE;
    return TRUE;
}

static void lock(struct Engine *engine) { EnterCriticalSection(&engine->lock); }
static void unlock(struct Engine *engine) { LeaveCriticalSection(&engine->lock); }

// Returns when no callback is running that began before. In a callback, that is at once.
static void pass_callbacks(struct Engine *engine)
{
    EnterCriticalSection(&engine->dispatch);
    LeaveCriticalSection(&engine->dispatch);
}

// Lock held.
static BOOL on_worker(const struct Engine *engine) { return engine->workerId == GetCurrentThreadId(); }

static void wake(struct Engine *engine)
{
    if (engine->wake) SetEvent(engine->wake);
}

// Only without a worker, or from one that is about to exit.
static void free_engine(struct Engine *engine)
{
    while (engine->sources) {
        struct Source *source = engine->sources;
        engine->sources = source->next;
        release(source);
    }
    if (engine->thread) CloseHandle(engine->thread);
    if (engine->wake && engine->closed) CloseHandle(engine->wake); // Otherwise winmm may still signal it.
    DeleteCriticalSection(&engine->dispatch);
    DeleteCriticalSection(&engine->lock);
    release(engine);
    __atomic_fetch_sub(&objects, 1, __ATOMIC_ACQ_REL);
}

// --- worker: callbacks ----------------------------------------------------------

static void tell_engine(struct Engine *engine, enum Event event)
{
    for (DWORD i = 0; i < MaxCallbacks; ++i) {
        EnterCriticalSection(&engine->dispatch);
        lock(engine);
        IXAudio2EngineCallback *callback = engine->quit ? NULL : engine->callbacks[i];
        unlock(engine);
        if (callback) {
            if (event == PassStart) callback->lpVtbl->OnProcessingPassStart(callback);
            else if (event == PassEnd) callback->lpVtbl->OnProcessingPassEnd(callback);
            else callback->lpVtbl->OnCriticalError(callback, XAUDIO2_E_DEVICE_INVALIDATED);
        }
        LeaveCriticalSection(&engine->dispatch);
    }
}

static void tell_source(struct Source *source, enum Event event, UINT32 bytes, void *context)
{
    struct Engine *engine = source->engine;
    IXAudio2VoiceCallback *callback = source->callback;
    if (!callback) return;
    EnterCriticalSection(&engine->dispatch);
    lock(engine);
    const BOOL wanted = !source->dead && !engine->quit;
    unlock(engine);
    if (wanted) {
        const IXAudio2VoiceCallbackVtbl *methods = callback->lpVtbl;
        switch (event) {
        case PassStart: methods->OnVoiceProcessingPassStart(callback, bytes); break;
        case PassEnd: methods->OnVoiceProcessingPassEnd(callback); break;
        case BufferStart: methods->OnBufferStart(callback, context); break;
        case BufferEnd: methods->OnBufferEnd(callback, context); break;
        case LoopEnd: methods->OnLoopEnd(callback, context); break;
        case StreamEnd: methods->OnStreamEnd(callback); break;
        default: break;
        }
    }
    LeaveCriticalSection(&engine->dispatch);
}

// --- worker: passes -------------------------------------------------------------

// Run a pinned voice through a pass, or without `frames`, just report what a flush dropped.
static void process(struct Source *source, DWORD frames)
{
    struct Engine *engine = source->engine;
    BOOL playing = FALSE;
    if (frames) {
        lock(engine);
        playing = source->core.playing != 0;
        const UINT32 bytes = (UINT32)RbtXaBegin(&source->core, frames);
        unlock(engine);
        if (playing) tell_source(source, PassStart, bytes, NULL);
    }
    for (;;) {
        void *context = NULL;
        lock(engine);
        const enum Event event = source->dead || engine->quit
                                     ? Idle : (enum Event)RbtXaNext(&source->core, engine->mix, frames, &context);
        unlock(engine);
        if (event == Idle) break;
        tell_source(source, event, 0, context);
    }
    if (playing) tell_source(source, PassEnd, 0, NULL);
}

static void process_all(struct Engine *engine, DWORD frames)
{
    lock(engine);
    engine->cursor = engine->sources; // DestroyVoice moves it on; voices created meanwhile come before it.
    while (engine->cursor && !engine->quit) {
        struct Source *source = engine->cursor;
        engine->cursor = source->next;
        if (!(frames && source->core.playing) && !RbtXaPending(&source->core)) continue;
        source->pinned = TRUE;
        unlock(engine);
        process(source, frames);
        lock(engine);
        source->pinned = FALSE;
        if (source->dead) release(source);
    }
    engine->cursor = NULL;
    unlock(engine);
}

// Mix one period. FALSE if there is nothing to send.
static BOOL render(struct Engine *engine, DWORD period)
{
    lock(engine);
    BOOL wanted = FALSE;
    for (const struct Source *source = engine->sources; source; source = source->next)
        if (source->core.playing) wanted = TRUE;
    for (DWORD i = 0; i < MaxCallbacks; ++i)
        if (engine->callbacks[i]) wanted = TRUE;
    if (!engine->started || engine->quit) wanted = FALSE;
    unlock(engine);
    if (!wanted) return FALSE;

    tell_engine(engine, PassStart);
    clear(engine->mix, sizeof engine->mix);
    process_all(engine, engine->frames);
    lock(engine);
    RbtXaFinish(engine->mix, engine->pcm[period], engine->frames, engine->master.levels);
    unlock(engine);
    tell_engine(engine, PassEnd);
    return TRUE; // Also if told to quit: then this is the last one, and its start has been reported.
}

// WAVEHDR is declared packed, but these are aligned: an array of 48-byte structs at 16.
static BOOL is_done(const WAVEHDR *header)
{
    const DWORD *flags = (const DWORD *)((uintptr_t)header + offsetof(WAVEHDR, dwFlags));
    return (__atomic_load_n(flags, __ATOMIC_ACQUIRE) & WHDR_DONE) != 0;
}
_Static_assert(sizeof(WAVEHDR) == 48 && offsetof(WAVEHDR, dwFlags) % 4 == 0, "WAVEHDR layout");

// Take back the periods that were played, and return how many of the `next` written ones were not.
static DWORD collect(struct Engine *engine, DWORD next)
{
    DWORD queued = engine->queued; // Only the worker writes it.
    while (queued && is_done(&engine->headers[(next - queued) % Periods])) --queued;
    lock(engine);
    engine->queued = queued;
    unlock(engine);
    return queued;
}

static BOOL stream_failed(HWAVEOUT wave)
{
    MMTIME time = {.wType = TIME_SAMPLES};
    return waveOutGetPosition(wave, &time, sizeof time) != MMSYSERR_NOERROR;
}

static void fail(struct Engine *engine)
{
    lock(engine);
    engine->lost = TRUE;
    engine->queued = 0;
    for (struct Source *source = engine->sources; source; source = source->next) source->core.playing = 0;
    unlock(engine);
    tell_engine(engine, DeviceLost);
}

static DWORD WINAPI worker(LPVOID argument)
{
    struct Engine *engine = argument;
    lock(engine); // open_stream holds it until the engine is complete.
    engine->workerId = GetCurrentThreadId();
    unlock(engine);
    const HWAVEOUT wave = engine->wave;
    const HMODULE module = engine->module;

    DWORD next = 0; // Periods written so far
    BOOL lost = FALSE, streaming = FALSE;
    for (;;) {
        lock(engine);
        const BOOL quit = engine->quit, started = engine->started;
        unlock(engine);
        if (quit) break;
        if (lost) { // Nothing more to do until the mastering voice goes.
            WaitForSingleObject(engine->wake, INFINITE);
            continue;
        }
        if (started) process_all(engine, 0);
        DWORD queued = collect(engine, next);
        if (queued) lost = stream_failed(wave);
        while (!lost && queued < Periods) {
            const DWORD period = next % Periods;
            if (!render(engine, period)) {
                streaming = FALSE;
                break;
            }
            queued = collect(engine, next);
            lock(engine);
            if (streaming && !queued) ++engine->glitches;
            unlock(engine);
            streaming = TRUE;
            lost = waveOutWrite(wave, &engine->headers[period], sizeof(WAVEHDR)) != MMSYSERR_NOERROR;
            if (lost) break;
            ++next;
            lock(engine);
            engine->queued = ++queued;
            unlock(engine);
        }
        if (lost) fail(engine);
        else WaitForSingleObject(engine->wake, queued ? PollMs : INFINITE);
    }

    // What has been mixed has been reported as played, so let the device finish it.
    while (!lost && collect(engine, next)) {
        lost = stream_failed(wave);
        if (!lost) WaitForSingleObject(engine->wake, PollMs);
    }
    waveOutReset(wave); // Returns the headers that a failed stream still holds.
    for (DWORD i = 0; i < Periods; ++i) waveOutUnprepareHeader(wave, &engine->headers[i], sizeof(WAVEHDR));
    const BOOL closed = waveOutClose(wave) == MMSYSERR_NOERROR;
    lock(engine);
    engine->closed = closed;
    engine->queued = 0;
    engine->workerId = 0; // The system may give it to another thread.
    unlock(engine);
    if (engine->orphan) free_engine(engine);
    FreeLibraryAndExitThread(module, 0);
    return 0;
}

// --- stream ---------------------------------------------------------------------

static HRESULT translate(MMRESULT result)
{
    switch (result) {
    case MMSYSERR_ALLOCATED: return DeviceInUse;
    case MMSYSERR_NODRIVER:
    case MMSYSERR_BADDEVICEID: return XAUDIO2_E_DEVICE_INVALIDATED;
    case MMSYSERR_NOMEM: return E_OUTOFMEMORY;
    case WAVERR_BADFORMAT: return UnsupportedFormat;
    default: return E_FAIL;
    }
}

// In StreamOpening, and without a worker.
static HRESULT open_stream(struct Engine *engine, DWORD rate)
{
    const WAVEFORMATEX format = {WAVE_FORMAT_PCM, 2, rate, rate * 4, 4, 16, 0};
    HRESULT hr = E_FAIL;
    const HANDLE event = CreateEventW(NULL, FALSE, FALSE, NULL);
    if (!event) return E_OUTOFMEMORY;
    const MMRESULT opened = waveOutOpen(&engine->wave, WAVE_MAPPER, &format, (DWORD_PTR)event, 0, CALLBACK_EVENT);
    if (opened != MMSYSERR_NOERROR) {
        hr = translate(opened);
        goto close_event;
    }
    engine->rate = rate;
    engine->frames = rate == 48000 ? MaxFrames : Frames44;
    engine->headers = (WAVEHDR *)engine->headerStorage;
    DWORD prepared = 0;
    for (; prepared < Periods; ++prepared) {
        WAVEHDR *header = &engine->headers[prepared];
        *header = (WAVEHDR){.lpData = (LPSTR)engine->pcm[prepared], .dwBufferLength = engine->frames * 4};
        if (waveOutPrepareHeader(engine->wave, header, sizeof *header) != MMSYSERR_NOERROR) goto close_wave;
    }
    // The worker's own reference to this DLL, which it gives up as it exits.
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)worker, &engine->module)) goto close_wave;

    lock(engine);
    engine->wake = event;
    engine->quit = engine->lost = engine->closed = FALSE;
    engine->queued = engine->glitches = 0;
    const HANDLE thread = CreateThread(NULL, 0, worker, engine, 0, NULL);
    if (thread) {
        engine->thread = thread;
        engine->state = StreamOpen;
        // Voices without an output can outlive a mastering voice.
        for (struct Source *source = engine->sources; source; source = source->next) {
            source->core.outputRate = rate;
            RbtXaPace(&source->core, &source->ratio);
        }
    } else engine->wake = NULL;
    unlock(engine);
    if (thread) return S_OK;

    hr = E_OUTOFMEMORY;
    FreeLibrary(engine->module);
close_wave:
    while (prepared) {
        --prepared;
        waveOutUnprepareHeader(engine->wave, &engine->headers[prepared], sizeof(WAVEHDR));
    }
    waveOutClose(engine->wave);
close_event:
    CloseHandle(event);
    return hr;
}

// Lock held, in StreamOpen.
static void close_stream(struct Engine *engine)
{
    engine->state = StreamClosing;
    engine->quit = TRUE;
    wake(engine);
}

// Wait for a closing stream. Never on its worker.
static void join_worker(struct Engine *engine)
{
    WaitForSingleObject(engine->thread, INFINITE);
    lock(engine);
    const HANDLE thread = engine->thread, event = engine->wake;
    engine->thread = engine->wake = NULL;
    unlock(engine);
    CloseHandle(thread);
    if (engine->closed) CloseHandle(event);
}

// --- argument checks ------------------------------------------------------------

// Nothing can be deferred: an operation set other than XAUDIO2_COMMIT_NOW is refused.
#define COMMIT_NOW_ONLY(set) do { if ((set) != XAUDIO2_COMMIT_NOW) return E_NOTIMPL; } while (0)

static HRESULT check_effects(const XAUDIO2_EFFECT_CHAIN *chain)
{
    if (!chain) return S_OK;
    return chain->EffectCount && chain->pEffectDescriptors ? E_NOTIMPL : E_INVALIDARG;
}

// Lock held.
static HRESULT check_stream(const struct Engine *engine)
{
    if (engine->state != StreamOpen) return XAUDIO2_E_INVALID_CALL;
    return engine->lost ? XAUDIO2_E_DEVICE_INVALIDATED : S_OK;
}

// Lock held. Without a list, voices send to the mastering voice.
static HRESULT check_sends(struct Engine *engine, const XAUDIO2_VOICE_SENDS *sends, BOOL *connected)
{
    *connected = !sends || sends->SendCount;
    if (!*connected) return S_OK;
    if (sends) {
        if (sends->SendCount != 1 || !sends->pSends || sends->pSends->pOutputVoice != (IXAudio2Voice *)&engine->master ||
            (sends->pSends->Flags & ~(UINT32)XAUDIO2_SEND_USEFILTER)) return E_INVALIDARG;
        if (sends->pSends->Flags) return E_NOTIMPL;
    }
    return check_stream(engine);
}

// --- methods common to both kinds of voice --------------------------------------

// No voice has an effect, so no index is valid.
static HRESULT WINAPI toggleEffect(IXAudio2Voice *, UINT32, UINT32) { return XAUDIO2_E_INVALID_CALL; }
static void WINAPI getEffectState(IXAudio2Voice *, UINT32, BOOL *out) { if (out) *out = FALSE; }
static HRESULT WINAPI setEffectParameters(IXAudio2Voice *, UINT32, const void *, UINT32, UINT32)
{
    return XAUDIO2_E_INVALID_CALL;
}
static HRESULT WINAPI getEffectParameters(IXAudio2Voice *, UINT32, void *, UINT32) { return XAUDIO2_E_INVALID_CALL; }
static HRESULT WINAPI setEffectChain(IXAudio2Voice *, const XAUDIO2_EFFECT_CHAIN *chain) { return check_effects(chain); }

// XAUDIO2_VOICE_USEFILTER is never granted. The parameters reported are the default, which passes everything.
static HRESULT WINAPI setFilter(IXAudio2Voice *, const XAUDIO2_FILTER_PARAMETERS *, UINT32) { return XAUDIO2_E_INVALID_CALL; }
static void WINAPI getFilter(IXAudio2Voice *, XAUDIO2_FILTER_PARAMETERS *out)
{
    if (out) *out = (XAUDIO2_FILTER_PARAMETERS){LowPassFilter, 1.0f, 1.0f};
}
static HRESULT WINAPI setOutputFilter(IXAudio2Voice *, IXAudio2Voice *, const XAUDIO2_FILTER_PARAMETERS *, UINT32)
{
    return XAUDIO2_E_INVALID_CALL;
}
static void WINAPI getOutputFilter(IXAudio2Voice *self, IXAudio2Voice *, XAUDIO2_FILTER_PARAMETERS *out)
{
    getFilter(self, out);
}

// --- IXAudio2SourceVoice --------------------------------------------------------

// The casts below give these methods the right `this` type; the ABI is the same.
static struct Source *sourceOf(IXAudio2Voice *self) { return (struct Source *)self; }

static void WINAPI sourceDetails(IXAudio2Voice *self, XAUDIO2_VOICE_DETAILS *out)
{
    const struct Source *source = sourceOf(self);
    XAUDIO27_VOICE_DETAILS *details = (XAUDIO27_VOICE_DETAILS *)out;
    if (!details) return;
    lock(source->engine);
    *details = (XAUDIO27_VOICE_DETAILS){source->flags, (UINT32)source->core.channels, (UINT32)source->core.rate};
    unlock(source->engine);
}

static HRESULT WINAPI sourceSends(IXAudio2Voice *self, const XAUDIO2_VOICE_SENDS *sends)
{
    struct Source *source = sourceOf(self);
    BOOL connected;
    lock(source->engine);
    const HRESULT hr = check_sends(source->engine, sends, &connected);
    if (SUCCEEDED(hr)) {
        source->core.connected = connected;
        RbtXaGain(&source->core);
    }
    unlock(source->engine);
    return hr;
}

static HRESULT WINAPI sourceSetVolume(IXAudio2Voice *self, float volume, UINT32 set)
{
    struct Source *source = sourceOf(self);
    COMMIT_NOW_ONLY(set);
    if (!RbtXaLevels(&volume, 1)) return E_INVALIDARG;
    lock(source->engine);
    source->core.volume = volume;
    RbtXaGain(&source->core);
    unlock(source->engine);
    return S_OK;
}

static void WINAPI sourceGetVolume(IXAudio2Voice *self, float *out)
{
    if (!out) return;
    lock(sourceOf(self)->engine);
    *out = sourceOf(self)->core.volume;
    unlock(sourceOf(self)->engine);
}

static HRESULT WINAPI sourceSetChannels(IXAudio2Voice *self, UINT32 channels, const float *volumes, UINT32 set)
{
    struct Source *source = sourceOf(self);
    COMMIT_NOW_ONLY(set);
    if (!volumes || channels != source->core.channels || !RbtXaLevels(volumes, channels)) return E_INVALIDARG;
    lock(source->engine);
    copy(source->core.channelVolumes, volumes, channels * sizeof *volumes);
    RbtXaGain(&source->core);
    unlock(source->engine);
    return S_OK;
}

static void WINAPI sourceGetChannels(IXAudio2Voice *self, UINT32 channels, float *out)
{
    struct Source *source = sourceOf(self);
    if (!out || channels != source->core.channels) return;
    lock(source->engine);
    copy(out, source->core.channelVolumes, channels * sizeof *out);
    unlock(source->engine);
}

static BOOL is_matrix(const struct Source *source, const IXAudio2Voice *to, UINT32 from, UINT32 outputs, const float *levels)
{
    return levels && (!to || to == (const IXAudio2Voice *)&source->engine->master) && from == source->core.channels &&
           outputs == 2;
}

// The API's order is by output channel, then source channel.
static HRESULT WINAPI sourceSetMatrix(IXAudio2Voice *self, IXAudio2Voice *to, UINT32 from, UINT32 outputs,
                                      const float *levels, UINT32 set)
{
    struct Source *source = sourceOf(self);
    COMMIT_NOW_ONLY(set);
    if (!is_matrix(source, to, from, outputs, levels) || !RbtXaLevels(levels, from * 2)) return E_INVALIDARG;
    HRESULT hr = S_OK;
    lock(source->engine);
    if (!source->core.connected) hr = XAUDIO2_E_INVALID_CALL;
    else {
        for (UINT32 i = 0; i < from * 2; ++i) source->core.matrix[i % from * 2 + i / from] = levels[i];
        RbtXaGain(&source->core);
    }
    unlock(source->engine);
    return hr;
}

static void WINAPI sourceGetMatrix(IXAudio2Voice *self, IXAudio2Voice *to, UINT32 from, UINT32 outputs, float *out)
{
    struct Source *source = sourceOf(self);
    if (!is_matrix(source, to, from, outputs, out)) return;
    lock(source->engine);
    for (UINT32 i = 0; i < from * 2; ++i) out[i] = source->core.matrix[i % from * 2 + i / from];
    unlock(source->engine);
}

static void WINAPI sourceDestroy(IXAudio2Voice *self)
{
    struct Source *source = sourceOf(self);
    struct Engine *engine = source->engine;
    lock(engine);
    struct Source **link = &engine->sources;
    while (*link && *link != source) link = &(*link)->next;
    const BOOL found = *link != NULL;
    BOOL pinned = FALSE;
    if (found) {
        *link = source->next;
        if (engine->cursor == source) engine->cursor = source->next;
        source->dead = TRUE; // From here on its audio data is not read either.
        pinned = source->pinned;
    }
    unlock(engine);
    pass_callbacks(engine);
    if (found && !pinned) release(source);
}

static HRESULT WINAPI sourceStart(IXAudio27SourceVoice *self, UINT32 flags, UINT32 set)
{
    struct Source *source = (struct Source *)self;
    if (flags) return E_INVALIDARG;
    COMMIT_NOW_ONLY(set);
    lock(source->engine);
    const HRESULT hr = check_stream(source->engine);
    if (SUCCEEDED(hr)) {
        source->core.playing = 1;
        wake(source->engine);
    }
    unlock(source->engine);
    return hr;
}

// No voice has effects, so there are no tails for XAUDIO2_PLAY_TAILS to play.
static HRESULT WINAPI sourceStop(IXAudio27SourceVoice *self, UINT32 flags, UINT32 set)
{
    struct Source *source = (struct Source *)self;
    if (flags & ~(UINT32)XAUDIO2_PLAY_TAILS) return E_INVALIDARG;
    COMMIT_NOW_ONLY(set);
    lock(source->engine);
    source->core.playing = 0;
    unlock(source->engine);
    return S_OK;
}

static HRESULT WINAPI sourceSubmit(IXAudio27SourceVoice *self, const XAUDIO2_BUFFER *buffer, const XAUDIO2_BUFFER_WMA *wma)
{
    struct Source *source = (struct Source *)self;
    if (!buffer || wma) return E_INVALIDARG; // There are no xWMA voices.
    HRESULT hr = S_OK;
    lock(source->engine);
    if (source->engine->lost) hr = XAUDIO2_E_DEVICE_INVALIDATED;
    else {
        const int64_t result = RbtXaSubmit(&source->core, buffer);
        if (result) hr = result == 1 ? E_INVALIDARG : XAUDIO2_E_INVALID_CALL;
    }
    unlock(source->engine);
    return hr;
}

static HRESULT WINAPI sourceFlush(IXAudio27SourceVoice *self)
{
    struct Source *source = (struct Source *)self;
    lock(source->engine);
    const HRESULT hr = source->engine->lost ? XAUDIO2_E_DEVICE_INVALIDATED : S_OK;
    if (SUCCEEDED(hr)) {
        RbtXaFlush(&source->core);
        wake(source->engine);
    }
    unlock(source->engine);
    return hr;
}

static HRESULT WINAPI sourceDiscontinuity(IXAudio27SourceVoice *self)
{
    struct Source *source = (struct Source *)self;
    lock(source->engine);
    RbtXaDiscontinuity(&source->core);
    unlock(source->engine);
    return S_OK;
}

static HRESULT WINAPI sourceExitLoop(IXAudio27SourceVoice *self, UINT32 set)
{
    struct Source *source = (struct Source *)self;
    COMMIT_NOW_ONLY(set);
    lock(source->engine);
    RbtXaExitLoop(&source->core);
    unlock(source->engine);
    return S_OK;
}

// 2.7 has no flags; see xaudio2_7.h.
static void WINAPI sourceState(IXAudio27SourceVoice *self, XAUDIO2_VOICE_STATE *out)
{
    const struct Source *source = (const struct Source *)self;
    if (!out) return;
    lock(source->engine);
    *out = (XAUDIO2_VOICE_STATE){RbtXaCurrent(&source->core), (UINT32)source->core.count, (UINT64)source->core.played};
    unlock(source->engine);
}

// Beyond the voice's maximum, the ratio is that maximum.
static HRESULT WINAPI sourceSetRatio(IXAudio27SourceVoice *self, float ratio, UINT32 set)
{
    struct Source *source = (struct Source *)self;
    COMMIT_NOW_ONLY(set);
    if (source->flags & (XAUDIO2_VOICE_NOPITCH | XAUDIO2_VOICE_NOSRC)) return XAUDIO2_E_INVALID_CALL;
    if (!RbtXaRatio(&ratio)) return E_INVALIDARG;
    lock(source->engine);
    source->ratio = ratio > source->maxRatio ? source->maxRatio : ratio;
    RbtXaPace(&source->core, &source->ratio);
    unlock(source->engine);
    return S_OK;
}

static void WINAPI sourceGetRatio(IXAudio27SourceVoice *self, float *out)
{
    const struct Source *source = (const struct Source *)self;
    if (!out) return;
    lock(source->engine);
    *out = source->ratio;
    unlock(source->engine);
}

static HRESULT WINAPI sourceSetRate(IXAudio27SourceVoice *self, UINT32 rate)
{
    struct Source *source = (struct Source *)self;
    if (source->flags & XAUDIO2_VOICE_NOSRC) return XAUDIO2_E_INVALID_CALL;
    if (rate < XAUDIO2_MIN_SAMPLE_RATE || rate > XAUDIO2_MAX_SAMPLE_RATE) return E_INVALIDARG;
    lock(source->engine);
    const BOOL busy = source->core.count != 0;
    if (!busy) {
        source->core.rate = rate;
        RbtXaPace(&source->core, &source->ratio);
    }
    unlock(source->engine);
    return busy ? XAUDIO2_E_INVALID_CALL : S_OK;
}

// The common methods only differ in the static type of `this`.
#define SAME(name, method) .name = (typeof(((IXAudio27SourceVoiceVtbl *)0)->name))(void (*)(void))method
static const IXAudio27SourceVoiceVtbl sourceMethods = {
    SAME(GetVoiceDetails, sourceDetails), SAME(SetOutputVoices, sourceSends), SAME(SetEffectChain, setEffectChain),
    SAME(EnableEffect, toggleEffect), SAME(DisableEffect, toggleEffect), SAME(GetEffectState, getEffectState),
    SAME(SetEffectParameters, setEffectParameters), SAME(GetEffectParameters, getEffectParameters),
    SAME(SetFilterParameters, setFilter), SAME(GetFilterParameters, getFilter),
    SAME(SetOutputFilterParameters, setOutputFilter), SAME(GetOutputFilterParameters, getOutputFilter),
    SAME(SetVolume, sourceSetVolume), SAME(GetVolume, sourceGetVolume), SAME(SetChannelVolumes, sourceSetChannels),
    SAME(GetChannelVolumes, sourceGetChannels), SAME(SetOutputMatrix, sourceSetMatrix),
    SAME(GetOutputMatrix, sourceGetMatrix), SAME(DestroyVoice, sourceDestroy),
    .Start = sourceStart, .Stop = sourceStop, .SubmitSourceBuffer = sourceSubmit, .FlushSourceBuffers = sourceFlush,
    .Discontinuity = sourceDiscontinuity, .ExitLoop = sourceExitLoop, .GetState = sourceState,
    .SetFrequencyRatio = sourceSetRatio, .GetFrequencyRatio = sourceGetRatio, .SetSourceSampleRate = sourceSetRate,
};
#undef SAME

// --- IXAudio2MasteringVoice -----------------------------------------------------

static struct Master *masterOf(IXAudio2Voice *self) { return (struct Master *)self; }

static void WINAPI masterDetails(IXAudio2Voice *self, XAUDIO2_VOICE_DETAILS *out)
{
    XAUDIO27_VOICE_DETAILS *details = (XAUDIO27_VOICE_DETAILS *)out;
    if (details) *details = (XAUDIO27_VOICE_DETAILS){0, 2, masterOf(self)->engine->rate};
}

// It has no outputs that are voices.
static HRESULT WINAPI masterSends(IXAudio2Voice *, const XAUDIO2_VOICE_SENDS *) { return XAUDIO2_E_INVALID_CALL; }
static HRESULT WINAPI masterSetMatrix(IXAudio2Voice *, IXAudio2Voice *, UINT32, UINT32, const float *, UINT32)
{
    return XAUDIO2_E_INVALID_CALL;
}
static void WINAPI masterGetMatrix(IXAudio2Voice *, IXAudio2Voice *, UINT32, UINT32, float *) {}

static HRESULT set_master_levels(struct Master *master, DWORD first, UINT32 count, const float *levels)
{
    if (!RbtXaLevels(levels, count)) return E_INVALIDARG;
    lock(master->engine);
    copy(master->levels + first, levels, count * sizeof *levels);
    unlock(master->engine);
    return S_OK;
}

static HRESULT WINAPI masterSetVolume(IXAudio2Voice *self, float volume, UINT32 set)
{
    COMMIT_NOW_ONLY(set);
    return set_master_levels(masterOf(self), 0, 1, &volume);
}

static HRESULT WINAPI masterSetChannels(IXAudio2Voice *self, UINT32 channels, const float *volumes, UINT32 set)
{
    COMMIT_NOW_ONLY(set);
    return channels == 2 && volumes ? set_master_levels(masterOf(self), 1, 2, volumes) : E_INVALIDARG;
}

static void get_master_levels(struct Master *master, DWORD first, UINT32 count, float *out)
{
    lock(master->engine);
    copy(out, master->levels + first, count * sizeof *out);
    unlock(master->engine);
}

static void WINAPI masterGetVolume(IXAudio2Voice *self, float *out)
{
    if (out) get_master_levels(masterOf(self), 0, 1, out);
}

static void WINAPI masterGetChannels(IXAudio2Voice *self, UINT32 channels, float *out)
{
    if (out && channels == 2) get_master_levels(masterOf(self), 1, 2, out);
}

// As documented, this has no effect while a voice still sends to it.
static void WINAPI masterDestroy(IXAudio2Voice *self)
{
    struct Engine *engine = masterOf(self)->engine;
    lock(engine);
    BOOL closing = engine->state == StreamOpen;
    for (const struct Source *source = engine->sources; source; source = source->next)
        if (source->core.connected) closing = FALSE;
    if (closing) close_stream(engine);
    const BOOL join = closing && !on_worker(engine); // Otherwise the next to open or free the engine does.
    if (join) engine->state = StreamOpening; // Nobody else may join.
    unlock(engine);
    if (!join) return;
    join_worker(engine);
    lock(engine);
    engine->state = StreamNone;
    unlock(engine);
}

static const IXAudio2VoiceVtbl masterMethods = {
    .GetVoiceDetails = masterDetails, .SetOutputVoices = masterSends, .SetEffectChain = setEffectChain,
    .EnableEffect = toggleEffect, .DisableEffect = toggleEffect, .GetEffectState = getEffectState,
    .SetEffectParameters = setEffectParameters, .GetEffectParameters = getEffectParameters,
    .SetFilterParameters = setFilter, .GetFilterParameters = getFilter,
    .SetOutputFilterParameters = setOutputFilter, .GetOutputFilterParameters = getOutputFilter,
    .SetVolume = masterSetVolume, .GetVolume = masterGetVolume, .SetChannelVolumes = masterSetChannels,
    .GetChannelVolumes = masterGetChannels, .SetOutputMatrix = masterSetMatrix, .GetOutputMatrix = masterGetMatrix,
    .DestroyVoice = masterDestroy,
};

// --- IXAudio2 -------------------------------------------------------------------

static struct Engine *engineOf(IXAudio27 *self) { return (struct Engine *)self; }

static ULONG WINAPI engineAddRef(IXAudio27 *self)
{
    return (ULONG)__atomic_add_fetch(&engineOf(self)->refs, 1, __ATOMIC_RELAXED);
}

// The last release destroys all voices.
static ULONG WINAPI engineRelease(IXAudio27 *self)
{
    struct Engine *engine = engineOf(self);
    const LONG refs = __atomic_sub_fetch(&engine->refs, 1, __ATOMIC_ACQ_REL);
    if (refs) return (ULONG)refs;
    lock(engine);
    if (engine->state == StreamOpen) close_stream(engine);
    const BOOL closing = engine->state == StreamClosing;
    const BOOL orphan = on_worker(engine);
    if (orphan) engine->orphan = TRUE;
    unlock(engine);
    if (orphan) return 0;
    if (closing) join_worker(engine);
    free_engine(engine);
    return 0;
}

static HRESULT WINAPI engineQuery(IXAudio27 *self, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!iid) return E_POINTER;
    if (!same(iid, &IID_IUnknown) && !same(iid, &IID_IXAudio27)) return E_NOINTERFACE;
    *out = self;
    engineAddRef(self);
    return S_OK;
}

static BOOL is_initialized(struct Engine *engine)
{
    lock(engine);
    const BOOL initialized = engine->initialized;
    unlock(engine);
    return initialized;
}

static HRESULT WINAPI getDeviceCount(IXAudio27 *self, UINT32 *out)
{
    if (!out) return E_INVALIDARG;
    if (!is_initialized(engineOf(self))) return XAUDIO2_E_INVALID_CALL;
    *out = waveOutGetNumDevs();
    return S_OK;
}

static HRESULT WINAPI getDeviceDetails(IXAudio27 *self, UINT32 index, XAUDIO27_DEVICE_DETAILS *out)
{
    if (!out) return E_INVALIDARG;
    if (!is_initialized(engineOf(self))) return XAUDIO2_E_INVALID_CALL;
    WAVEOUTCAPSW caps;
    if (index >= waveOutGetNumDevs()) return E_INVALIDARG;
    if (waveOutGetDevCapsW(index, &caps, sizeof caps) != MMSYSERR_NOERROR) return XAUDIO2_E_DEVICE_INVALIDATED;
    clear(out, sizeof *out);
    static const WCHAR id[] = L"waveOut:0"; // winmm has at most one device.
    copy(out->DeviceID, id, sizeof id);
    copy(out->DisplayName, caps.szPname, sizeof caps.szPname);
    out->Role = GlobalDefaultDevice;
    out->OutputFormat = (WAVEFORMATEXTENSIBLE){
        .Format = {WAVE_FORMAT_EXTENSIBLE, 2, 48000, 192000, 4, 16, sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX)},
        .Samples.wValidBitsPerSample = 16,
        .dwChannelMask = SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT,
        .SubFormat = {WAVE_FORMAT_PCM, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}},
    };
    return S_OK;
}

// Any processors will do: the worker runs where the system puts it.
static HRESULT WINAPI engineInitialize(IXAudio27 *self, UINT32 flags, XAUDIO2_PROCESSOR processors)
{
    struct Engine *engine = engineOf(self);
    if (flags || !processors) return E_INVALIDARG;
    lock(engine);
    const BOOL again = engine->initialized;
    if (!again) engine->initialized = engine->started = TRUE;
    unlock(engine);
    return again ? XAUDIO2_E_INVALID_CALL : S_OK;
}

static HRESULT WINAPI registerCallbacks(IXAudio27 *self, IXAudio2EngineCallback *callback)
{
    struct Engine *engine = engineOf(self);
    if (!callback) return E_INVALIDARG;
    HRESULT hr = E_OUTOFMEMORY;
    lock(engine);
    if (!engine->initialized) hr = XAUDIO2_E_INVALID_CALL;
    for (DWORD i = 0; i < MaxCallbacks && hr == E_OUTOFMEMORY; ++i)
        if (!engine->callbacks[i]) {
            engine->callbacks[i] = callback;
            wake(engine);
            hr = S_OK;
        }
    unlock(engine);
    return hr;
}

static void WINAPI unregisterCallbacks(IXAudio27 *self, IXAudio2EngineCallback *callback)
{
    struct Engine *engine = engineOf(self);
    lock(engine);
    for (DWORD i = 0; i < MaxCallbacks; ++i)
        if (callback && engine->callbacks[i] == callback) {
            engine->callbacks[i] = NULL;
            break;
        }
    unlock(engine);
    pass_callbacks(engine);
}

static HRESULT WINAPI createSource(IXAudio27 *self, IXAudio27SourceVoice **out, const WAVEFORMATEX *format, UINT32 flags,
                                   float maxRatio, IXAudio2VoiceCallback *callback, const XAUDIO2_VOICE_SENDS *sends,
                                   const XAUDIO2_EFFECT_CHAIN *effects)
{
    struct Engine *engine = engineOf(self);
    if (!out) return E_INVALIDARG;
    *out = NULL;
    const UINT32 known = XAUDIO2_VOICE_NOPITCH | XAUDIO2_VOICE_NOSRC | XAUDIO2_VOICE_USEFILTER | XAUDIO2_VOICE_MUSIC;
    if (!format || (flags & ~known) || !RbtXaRatio(&maxRatio)) return E_INVALIDARG;
    HRESULT hr = check_effects(effects);
    if (FAILED(hr)) return hr;
    if (flags & XAUDIO2_VOICE_USEFILTER) return E_NOTIMPL;

    struct Source *source = allocate(sizeof *source);
    if (!source) return E_OUTOFMEMORY;
    struct Core *core = &source->core;
    const int64_t checked = RbtXaFormat(format, core);
    if (checked) {
        release(source);
        return checked == 1 ? E_INVALIDARG : UnsupportedFormat;
    }
    source->methods = &sourceMethods;
    source->engine = engine;
    source->callback = callback;
    source->flags = flags;
    source->ratio = 1.0f;
    source->maxRatio = maxRatio;
    core->volume = core->channelVolumes[0] = core->channelVolumes[1] = 1.0f;
    core->matrix[0] = core->matrix[3] = 1.0f;
    if (core->channels == 1) core->matrix[1] = 1.0f;

    lock(engine);
    BOOL connected;
    hr = check_stream(engine);
    if (SUCCEEDED(hr)) hr = check_sends(engine, sends, &connected);
    if (SUCCEEDED(hr) && (flags & XAUDIO2_VOICE_NOSRC) && core->rate != engine->rate) hr = E_INVALIDARG;
    if (SUCCEEDED(hr)) {
        core->connected = connected;
        core->outputRate = engine->rate;
        RbtXaGain(core);
        RbtXaPace(core, &source->ratio);
        source->next = engine->sources;
        engine->sources = source;
    }
    unlock(engine);
    if (FAILED(hr)) release(source);
    else *out = (IXAudio27SourceVoice *)source;
    return hr;
}

static HRESULT WINAPI createSubmix(IXAudio27 *, IXAudio2SubmixVoice **out, UINT32, UINT32, UINT32, UINT32,
                                   const XAUDIO2_VOICE_SENDS *, const XAUDIO2_EFFECT_CHAIN *)
{
    if (!out) return E_INVALIDARG;
    *out = NULL;
    return E_NOTIMPL;
}

static HRESULT WINAPI createMaster(IXAudio27 *self, IXAudio2MasteringVoice **out, UINT32 channels, UINT32 rate,
                                   UINT32 flags, UINT32 device, const XAUDIO2_EFFECT_CHAIN *effects)
{
    struct Engine *engine = engineOf(self);
    if (!out) return E_INVALIDARG;
    *out = NULL;
    if (channels == XAUDIO2_DEFAULT_CHANNELS) channels = 2;
    if (rate == XAUDIO2_DEFAULT_SAMPLERATE) rate = 48000;
    if (flags || device || channels > XAUDIO2_MAX_AUDIO_CHANNELS || rate < XAUDIO2_MIN_SAMPLE_RATE ||
        rate > XAUDIO2_MAX_SAMPLE_RATE) return E_INVALIDARG;
    HRESULT hr = check_effects(effects);
    if (FAILED(hr)) return hr;
    if (channels != 2 || (rate != 48000 && rate != 44100)) return UnsupportedFormat;

    lock(engine);
    // One destroyed in a callback is still closing, which that callback cannot wait for.
    const BOOL closing = engine->state == StreamClosing;
    const BOOL available = engine->initialized && (engine->state == StreamNone || (closing && !on_worker(engine)));
    if (available) engine->state = StreamOpening;
    unlock(engine);
    if (!available) return XAUDIO2_E_INVALID_CALL;

    if (closing) join_worker(engine);
    engine->master = (struct Master){&masterMethods, engine, {1.0f, 1.0f, 1.0f}};
    hr = open_stream(engine, rate);
    if (FAILED(hr)) {
        lock(engine);
        engine->state = StreamNone;
        unlock(engine);
    } else *out = (IXAudio2MasteringVoice *)&engine->master;
    return hr;
}

static HRESULT WINAPI startEngine(IXAudio27 *self)
{
    struct Engine *engine = engineOf(self);
    HRESULT hr = S_OK;
    lock(engine);
    if (!engine->initialized) hr = XAUDIO2_E_INVALID_CALL;
    else if (engine->lost) hr = XAUDIO2_E_DEVICE_INVALIDATED;
    else {
        engine->started = TRUE;
        wake(engine);
    }
    unlock(engine);
    return hr;
}

// Returns without waiting for the pass in progress, whose remaining callbacks are still made.
static void WINAPI stopEngine(IXAudio27 *self)
{
    struct Engine *engine = engineOf(self);
    lock(engine);
    engine->started = FALSE;
    unlock(engine);
}

// Nothing is ever deferred, so XAUDIO2_COMMIT_ALL has nothing to do and there are no sets.
static HRESULT WINAPI commitChanges(IXAudio27 *, UINT32 set)
{
    COMMIT_NOW_ONLY(set);
    return S_OK;
}

// Cycles and memory are not measured, and stay 0.
static void WINAPI getPerformance(IXAudio27 *self, XAUDIO2_PERFORMANCE_DATA *out)
{
    struct Engine *engine = engineOf(self);
    if (!out) return;
    clear(out, sizeof *out);
    lock(engine);
    out->CurrentLatencyInSamples = engine->queued * engine->frames;
    out->GlitchesSinceEngineStarted = engine->glitches;
    for (const struct Source *source = engine->sources; source; source = source->next) {
        ++out->TotalSourceVoiceCount;
        if (source->core.playing) ++out->ActiveSourceVoiceCount;
    }
    unlock(engine);
}

// There is no debug output to configure.
static void WINAPI setDebug(IXAudio27 *, const XAUDIO2_DEBUG_CONFIGURATION *, void *) {}

static const IXAudio27Vtbl engineMethods = {
    .QueryInterface = engineQuery, .AddRef = engineAddRef, .Release = engineRelease,
    .GetDeviceCount = getDeviceCount, .GetDeviceDetails = getDeviceDetails, .Initialize = engineInitialize,
    .RegisterForCallbacks = registerCallbacks, .UnregisterForCallbacks = unregisterCallbacks,
    .CreateSourceVoice = createSource, .CreateSubmixVoice = createSubmix, .CreateMasteringVoice = createMaster,
    .StartEngine = startEngine, .StopEngine = stopEngine, .CommitChanges = commitChanges,
    .GetPerformanceData = getPerformance, .SetDebugConfiguration = setDebug,
};

// --- class factory --------------------------------------------------------------

static ULONG WINAPI factoryAddRef(IClassFactory *)
{
    __atomic_fetch_add(&objects, 1, __ATOMIC_ACQ_REL);
    return 2; // It is static.
}

static ULONG WINAPI factoryRelease(IClassFactory *)
{
    __atomic_fetch_sub(&objects, 1, __ATOMIC_ACQ_REL);
    return 1;
}

static HRESULT WINAPI factoryQuery(IClassFactory *self, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!iid) return E_POINTER;
    if (!same(iid, &IID_IUnknown) && !same(iid, &IID_IClassFactory)) return E_NOINTERFACE;
    *out = self;
    factoryAddRef(self);
    return S_OK;
}

static HRESULT WINAPI factoryCreate(IClassFactory *, IUnknown *outer, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (outer) return CLASS_E_NOAGGREGATION;
    struct Engine *engine = allocate(sizeof *engine);
    if (!engine) return E_OUTOFMEMORY;
    engine->methods = &engineMethods;
    engine->refs = 1;
    InitializeCriticalSection(&engine->lock);
    InitializeCriticalSection(&engine->dispatch);
    __atomic_fetch_add(&objects, 1, __ATOMIC_ACQ_REL);
    const HRESULT hr = engineQuery((IXAudio27 *)engine, iid, out);
    engineRelease((IXAudio27 *)engine);
    return hr;
}

static HRESULT WINAPI factoryLock(IClassFactory *, BOOL locked)
{
    __atomic_fetch_add(&objects, locked ? 1 : -1, __ATOMIC_ACQ_REL);
    return S_OK;
}

static const IClassFactoryVtbl factoryMethods = {
    .QueryInterface = factoryQuery, .AddRef = factoryAddRef, .Release = factoryRelease,
    .CreateInstance = factoryCreate, .LockServer = factoryLock,
};
static IClassFactory factory = {&factoryMethods};

// --- registration ---------------------------------------------------------------

// Only by request, and only for a class that nobody else has registered: a key we did not create is
// neither changed nor deleted. That includes the guest's trusted registration of this very file, which
// has no owner. Ours names this file twice, as the server and as its owner.
//
// Our keys are always volatile, so none outlives the boot. Nothing is written to a key that exists, as
// that key might be persistent.
#define CLASS_KEY L"SOFTWARE\\Classes\\CLSID\\{5A508685-A254-4FBA-9B82-9A24B00306AF}"
static const WCHAR classKey[] = CLASS_KEY, serverKey[] = CLASS_KEY L"\\InprocServer32";
static const WCHAR ownerValue[] = L"RbtOwner";

static BOOL module_path(WCHAR path[PathChars])
{
    const DWORD length = GetModuleFileNameW(instance, path, PathChars);
    return length && length < PathChars;
}

static DWORD bytes_of(const WCHAR *text)
{
    DWORD length = 0;
    while (text[length]) ++length;
    return (length + 1) * (DWORD)sizeof *text;
}

static WCHAR lower(WCHAR c) { return c >= L'A' && c <= L'Z' ? c + (L'a' - L'A') : c; }

// Is this value the path? ERROR_FILE_NOT_FOUND if there is no such value, ERROR_INVALID_DATA if it differs
static LSTATUS check_path(HKEY key, const WCHAR *name, const WCHAR *path)
{
    WCHAR found[PathChars];
    DWORD type, bytes = sizeof found;
    const LSTATUS status = RegQueryValueExW(key, name, NULL, &type, (BYTE *)found, &bytes);
    if (status != ERROR_SUCCESS) return status == ERROR_MORE_DATA ? ERROR_INVALID_DATA : status;
    if (type != REG_SZ || bytes != bytes_of(path)) return ERROR_INVALID_DATA;
    for (DWORD i = 0; i < bytes / sizeof *path; ++i)
        if (lower(found[i]) != lower(path[i])) return ERROR_INVALID_DATA;
    return ERROR_SUCCESS;
}

// A registration of ours that was interrupted may lack the server.
static LSTATUS check_owner(HKEY key, const WCHAR *path)
{
    LSTATUS status = check_path(key, ownerValue, path);
    if (status != ERROR_SUCCESS) return status == ERROR_FILE_NOT_FOUND ? ERROR_INVALID_DATA : status;
    HKEY server;
    status = RegOpenKeyExW(HKEY_LOCAL_MACHINE, serverKey, 0, KEY_QUERY_VALUE, &server);
    if (status == ERROR_SUCCESS) {
        status = check_path(server, NULL, path);
        RegCloseKey(server);
    }
    return status == ERROR_FILE_NOT_FOUND ? ERROR_SUCCESS : status;
}

// Is there all that DllRegisterServer writes to the server's key?
static BOOL is_complete(const WCHAR *path)
{
    HKEY server;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, serverKey, 0, KEY_QUERY_VALUE, &server) != ERROR_SUCCESS) return FALSE;
    const BOOL complete = check_path(server, L"ThreadingModel", L"Both") == ERROR_SUCCESS &&
                          check_path(server, NULL, path) == ERROR_SUCCESS;
    RegCloseKey(server);
    return complete;
}

// ERROR_ALREADY_EXISTS if somebody else has created the key
static LSTATUS create_key(const WCHAR *path, HKEY *key)
{
    DWORD disposition;
    const LSTATUS status = RegCreateKeyExW(HKEY_LOCAL_MACHINE, path, 0, NULL, REG_OPTION_VOLATILE, KEY_SET_VALUE, NULL,
                                           key, &disposition);
    if (status != ERROR_SUCCESS || disposition == REG_CREATED_NEW_KEY) return status;
    RegCloseKey(*key);
    return ERROR_ALREADY_EXISTS;
}

static LSTATUS set_text(HKEY key, const WCHAR *name, const WCHAR *text)
{
    return RegSetValueExW(key, name, 0, REG_SZ, (const BYTE *)text, bytes_of(text));
}

static LSTATUS delete_class(void)
{
    const LSTATUS status = RegDeleteKeyW(HKEY_LOCAL_MACHINE, serverKey);
    if (status != ERROR_SUCCESS && status != ERROR_FILE_NOT_FOUND) return status;
    return RegDeleteKeyW(HKEY_LOCAL_MACHINE, classKey);
}

static HRESULT registration_result(LSTATUS status)
{
    return status == ERROR_INVALID_DATA || status == ERROR_ALREADY_EXISTS ? SELFREG_E_CLASS : HRESULT_FROM_WIN32((DWORD)status);
}

HRESULT WINAPI DllRegisterServer(void)
{
    WCHAR path[PathChars];
    if (!module_path(path)) return E_UNEXPECTED;
    HKEY key, server;
    LSTATUS status = RegOpenKeyExW(HKEY_LOCAL_MACHINE, classKey, 0, KEY_QUERY_VALUE, &key);
    if (status == ERROR_SUCCESS) {
        status = check_owner(key, path);
        RegCloseKey(key);
        if (status != ERROR_SUCCESS) return registration_result(status);
        if (is_complete(path)) return S_OK;
        status = delete_class(); // Ours, but interrupted
    }
    if (status != ERROR_SUCCESS && status != ERROR_FILE_NOT_FOUND) return registration_result(status);

    status = create_key(classKey, &key);
    if (status != ERROR_SUCCESS) return registration_result(status);
    status = set_text(key, ownerValue, path);
    if (status == ERROR_SUCCESS) status = set_text(key, NULL, L"XAudio2");
    RegCloseKey(key);
    BOOL created = FALSE;
    if (status == ERROR_SUCCESS) {
        status = create_key(serverKey, &server);
        created = status == ERROR_SUCCESS;
    }
    if (created) {
        status = set_text(server, L"ThreadingModel", L"Both");
        if (status == ERROR_SUCCESS) status = set_text(server, NULL, path);
        RegCloseKey(server);
    }
    if (status != ERROR_SUCCESS) {
        if (created) RegDeleteKeyW(HKEY_LOCAL_MACHINE, serverKey);
        RegDeleteKeyW(HKEY_LOCAL_MACHINE, classKey); // Fails if somebody has added a subkey.
    }
    return registration_result(status);
}

HRESULT WINAPI DllUnregisterServer(void)
{
    WCHAR path[PathChars];
    if (!module_path(path)) return E_UNEXPECTED;
    HKEY key;
    LSTATUS status = RegOpenKeyExW(HKEY_LOCAL_MACHINE, classKey, 0, KEY_QUERY_VALUE, &key);
    if (status == ERROR_FILE_NOT_FOUND) return S_OK;
    if (status != ERROR_SUCCESS) return registration_result(status);
    status = check_owner(key, path);
    RegCloseKey(key);
    if (status == ERROR_SUCCESS) status = delete_class();
    return registration_result(status);
}

// --- exports --------------------------------------------------------------------

// The class IDs of the debug DLL and of the volume meter and reverb effects are not served.
HRESULT WINAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!clsid) return E_POINTER;
    return same(clsid, &CLSID_XAudio27) ? factoryQuery(&factory, iid, out) : CLASS_E_CLASSNOTAVAILABLE;
}

HRESULT WINAPI DllCanUnloadNow(void)
{
    return __atomic_load_n(&objects, __ATOMIC_ACQUIRE) ? S_FALSE : S_OK;
}

BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) instance = module;
    return TRUE;
}
