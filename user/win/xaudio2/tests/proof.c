/* An ordinary Win64 XAudio 2.7 client. It gets the engine from COM, plays a stereo pattern from a
 * queue of four buffers, and checks callbacks, pacing and state.
 * ../../wave/tests/capture.py --check recognizes the pattern in the recorded DMA output; keep the
 * constants in step with it and with ../../wave/tests/proof.c.
 *
 * The class must be registered already, for the guest that this runs in. If it is not, the client fails
 * at CREATE with REGDB_E_CLASSNOTREG: it neither loads the DLL itself nor writes to the registry.
 *
 * Exit status: 0, or the failed stage << 16 | the low word of the HRESULT or Win32 error. */
#define INITGUID
#include <windows.h>
#include <objbase.h>
#include "client.h"

enum {
    RATE = 48000,
    BLOCK = 1024,
    TONE = 14 * BLOCK,
    GAP = 5 * BLOCK,
    SEGMENTS = 4,
    FRAMES = SEGMENTS * TONE + (SEGMENTS - 1) * GAP, /* 1.515 s */
    AMPLITUDE = 12000,
    LEAD = 500,       /* Milliseconds a mixer may run ahead of the DAC. */
    MIN_ADVANCES = 4, /* Distinct values of SamplesPlayed to be seen. */
};

enum stage {
    CO_INITIALIZE = 1,
    CREATE,
    INITIALIZE,
    DEVICE_COUNT,
    NO_DEVICE,
    MASTERING_VOICE,
    BAD_FORMAT_ACCEPTED,
    SOURCE_VOICE,
    CREATE_EVENT,
    SUBMIT,
    BAD_BUFFER_ACCEPTED,
    QUEUED,              /* Not four buffers queued, the first of them current */
    START,
    START_BLOCKED,       /* Start took a good part of the playing time. */
    CALLBACK_ORDER,
    CALLBACK_EARLY,      /* A buffer ended long before its time. */
    STREAM_TIMEOUT,
    PROGRESS,            /* SamplesPlayed went back, ran ahead, or hardly moved. */
    FINAL_STATE,
    LATE_CALLBACK,       /* After DestroyVoice */
    RELEASE,
};

/* Frames per half period, left and right. All eight tones differ, so neither
 * swapped channels nor reordered data can pass for the original. */
static const BYTE half_period[SEGMENTS][2] = {{64, 24}, {40, 80}, {96, 30}, {20, 48}};

/* Static, so that they start out zero without a call to memset. */
static short pcm[FRAMES][2];
static HANDLE finished;
static DWORD start;            /* Tick count just before Start. */
static LONG started, ended;    /* Buffers, on the audio thread */
static LONG callbacks;
static DWORD callback_failure; /* A stage, for the main thread to report */

static DECLSPEC_NORETURN void fail(enum stage stage, DWORD result)
{
    ExitProcess((DWORD)stage << 16 | (result & 0xffff));
}

static void check(enum stage stage, HRESULT result)
{
    if (result != S_OK) fail(stage, (DWORD)result);
}

/* The last frame of each segment, gap included */
static int segment_end(int segment) { return segment == SEGMENTS - 1 ? FRAMES : (segment + 1) * (TONE + GAP); }

static void WINAPI on_pass_start(IXAudio2VoiceCallback *self, UINT32 bytes) { (void)self, (void)bytes, ++callbacks; }
static void WINAPI on_pass_end(IXAudio2VoiceCallback *self) { (void)self, ++callbacks; }
static void WINAPI on_buffer_start(IXAudio2VoiceCallback *self, void *context)
{
    (void)self, ++callbacks;
    if ((LONG)(LONG_PTR)context != ++started || ended != started - 1) callback_failure = CALLBACK_ORDER;
}
static void WINAPI on_buffer_end(IXAudio2VoiceCallback *self, void *context)
{
    (void)self, ++callbacks;
    if ((LONG)(LONG_PTR)context != ++ended || ended != started) callback_failure = CALLBACK_ORDER;
    else if (GetTickCount() - start + LEAD < (DWORD)segment_end(ended - 1) / (RATE / 1000)) callback_failure = CALLBACK_EARLY;
}
static void WINAPI on_stream_end(IXAudio2VoiceCallback *self)
{
    (void)self, ++callbacks;
    if (ended != SEGMENTS) callback_failure = CALLBACK_ORDER;
    SetEvent(finished);
}
static void WINAPI on_loop_end(IXAudio2VoiceCallback *self, void *context)
{
    (void)self, (void)context;
    callback_failure = CALLBACK_ORDER;
}
static void WINAPI on_error(IXAudio2VoiceCallback *self, void *context, HRESULT error)
{
    (void)self, (void)context, (void)error;
    callback_failure = CALLBACK_ORDER;
}
static const IXAudio2VoiceCallbackVtbl callback_methods = {
    on_pass_start, on_pass_end, on_stream_end, on_buffer_start, on_buffer_end, on_loop_end, on_error,
};
static IXAudio2VoiceCallback callback = {(IXAudio2VoiceCallbackVtbl *)&callback_methods};

void WINAPI ProofMain(void)
{
    Audio *audio = NULL;
    Mastering *master = NULL;
    Source *voice = NULL;
    XAUDIO2_VOICE_STATE state;
    UINT32 count = 0;
    UINT64 last = 0;
    DWORD advances = 0;
    LONG seen;
    HRESULT result;

    result = CoInitializeEx(NULL, COINIT_MULTITHREADED);
    if (FAILED(result)) fail(CO_INITIALIZE, (DWORD)result);
    check(CREATE, CoCreateInstance(&CLSID_Audio, NULL, CLSCTX_INPROC_SERVER, &IID_Audio, (void **)&audio));

    check(INITIALIZE, CALL(audio, Initialize, 0, XAUDIO2_DEFAULT_PROCESSOR));
    check(DEVICE_COUNT, CALL(audio, GetDeviceCount, &count));
    if (!count) fail(NO_DEVICE, 0);
    check(MASTERING_VOICE, CALL(audio, CreateMasteringVoice, &master, 0, 0, 0, 0, NULL));

    WAVEFORMATEX format = {WAVE_FORMAT_PCM, 2, RATE, RATE * 4, 3, 16, 0};
    if (SUCCEEDED(CALL(audio, CreateSourceVoice, &voice, &format, 0, 2.0f, &callback, NULL, NULL)))
        fail(BAD_FORMAT_ACCEPTED, 0);
    format.nBlockAlign = 4;
    check(SOURCE_VOICE, CALL(audio, CreateSourceVoice, &voice, &format, 0, 2.0f, &callback, NULL, NULL));

    for (int n = 0; n < FRAMES; ++n)
        for (int channel = 0; channel < 2; ++channel) {
            const int segment = n / (TONE + GAP), at = n % (TONE + GAP);
            pcm[n][channel] = at >= TONE ? 0 : at / half_period[segment][channel] & 1 ? -AMPLITUDE : AMPLITUDE;
        }
    finished = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (!finished) fail(CREATE_EVENT, GetLastError());
    for (int i = 0; i < SEGMENTS; ++i) {
        const int first = i * (TONE + GAP);
        XAUDIO2_BUFFER buffer = {
            .Flags = i == SEGMENTS - 1 ? XAUDIO2_END_OF_STREAM : 0, .AudioBytes = (UINT32)(segment_end(i) - first) * 4,
            .pAudioData = (const BYTE *)pcm[first], .pContext = (void *)(LONG_PTR)(i + 1),
        };
        check(SUBMIT, CALL(voice, SubmitSourceBuffer, &buffer, NULL));
        buffer.AudioBytes = 3;
        if (SUCCEEDED(CALL(voice, SubmitSourceBuffer, &buffer, NULL))) fail(BAD_BUFFER_ACCEPTED, 0);
    }
    CALL(voice, GetState, &state);
    if (state.BuffersQueued != SEGMENTS || state.pCurrentBufferContext != (void *)1 || state.SamplesPlayed)
        fail(QUEUED, state.BuffersQueued);

    start = GetTickCount();
    check(START, CALL(voice, Start, 0, XAUDIO2_COMMIT_NOW));
    if (GetTickCount() - start > 500) fail(START_BLOCKED, 0);
    while (WaitForSingleObject(finished, 10) == WAIT_TIMEOUT) {
        if (callback_failure) fail(callback_failure, 0);
        if (GetTickCount() - start > 10000) fail(STREAM_TIMEOUT, 0);
        CALL(voice, GetState, &state);
        if (state.SamplesPlayed > last) ++advances;
        /* It returns to 0 with the end of the stream. */
        else if (state.SamplesPlayed < last && state.SamplesPlayed) fail(PROGRESS, 1);
        last = state.SamplesPlayed;
        if (last > (UINT64)(GetTickCount() - start + LEAD) * (RATE / 1000)) fail(PROGRESS, 2);
    }
    if (callback_failure) fail(callback_failure, 0);
    if (advances < MIN_ADVANCES) fail(PROGRESS, 3);
    CALL(voice, GetState, &state);
    if (state.BuffersQueued || state.pCurrentBufferContext || state.SamplesPlayed || ended != SEGMENTS) fail(FINAL_STATE, 0);

    CALL(voice, DestroyVoice);
    seen = callbacks;
    /* Mixing runs ahead of the DAC. Let the last DMA reach the recording first. */
    Sleep(500);
    if (callbacks != seen) fail(LATE_CALLBACK, 0);
    CALL(master, DestroyVoice);
    if (CALL(audio, Release)) fail(RELEASE, 0);
    CloseHandle(finished);

    CoUninitialize();
    ExitProcess(0);
}
