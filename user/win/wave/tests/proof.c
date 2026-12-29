/* An ordinary Win64 waveOut client. It queues a stereo pattern in one go, then
 * checks completion order, pacing and position. capture.py recognizes the same
 * pattern in the recorded DMA output, so keep the constants there in step.
 *
 * Exit status: 0, or the failed stage << 16 | the MMRESULT, if there is one. */
#include <windows.h>
#include <mmsystem.h>

enum {
    RATE = 48000,
    BLOCK = 1024,
    TONE = 14 * BLOCK,
    GAP = 5 * BLOCK,
    SEGMENTS = 4,
    BUFFERS = 2 * SEGMENTS - 1, /* One per tone and one per gap. */
    FRAMES = SEGMENTS * TONE + (SEGMENTS - 1) * GAP, /* 1.515 s */
    AMPLITUDE = 12000,
};

enum stage {
    OPEN = 1,
    PREPARE,
    PREPARED_FLAG,
    WRITE,
    WRITE_BLOCKED,   /* Queueing took a good part of the playing time. */
    DONE_ORDER,      /* A buffer finished before its predecessor. */
    DONE_TIMEOUT,
    DONE_EARLY,      /* All buffers finished faster than they can play. */
    DONE_FLAGS,
    HEADER_CHANGED,
    POSITION,
    POSITION_FORMAT,
    POSITION_RANGE,  /* It went backwards or beyond the submitted frames. */
    POSITION_FINAL,
    DATA_CHANGED,
    UNPREPARE,
    UNPREPARED_FLAG,
    CLOSE,
};

/* Frames per half period, left and right. All eight tones differ, so neither
 * swapped channels nor reordered buffers can pass for the original. */
static const BYTE half_period[SEGMENTS][2] = {{64, 24}, {40, 80}, {96, 30}, {20, 48}};

static short pcm[FRAMES][2]; /* The gaps stay zero. */
static WAVEHDR headers[BUFFERS];
static DWORD last_position;

static DECLSPEC_NORETURN void fail(enum stage stage, MMRESULT result)
{
    ExitProcess((DWORD)stage << 16 | (result & 0xffff));
}

static void check(enum stage stage, MMRESULT result)
{
    if (result != MMSYSERR_NOERROR) fail(stage, result);
}

/* WINMM updates the flags on another thread. */
static DWORD flags_of(int i)
{
    return *(volatile DWORD *)&headers[i].dwFlags;
}

static short sample(int frame, int channel)
{
    int segment = frame / (TONE + GAP);
    int n = frame % (TONE + GAP);
    if (n >= TONE) return 0;
    return n / half_period[segment][channel] & 1 ? -AMPLITUDE : AMPLITUDE;
}

static DWORD position(HWAVEOUT wave)
{
    MMTIME time;
    time.wType = TIME_SAMPLES;
    time.u.sample = 0;
    check(POSITION, waveOutGetPosition(wave, &time, sizeof(time)));
    /* A driver may answer in another format, which it then reports. */
    if (time.wType != TIME_SAMPLES) fail(POSITION_FORMAT, 0);
    if (time.u.sample < last_position || time.u.sample > FRAMES) fail(POSITION_RANGE, 0);
    last_position = time.u.sample;
    return last_position;
}

/* Scan from the end: if a buffer is done, all earlier ones already are. */
static BOOL all_done(void)
{
    BOOL later = FALSE, all = TRUE;
    for (int i = BUFFERS - 1; i >= 0; --i) {
        BOOL done = (flags_of(i) & WHDR_DONE) != 0;
        if (later && !done) fail(DONE_ORDER, 0);
        later |= done;
        all &= done;
    }
    return all;
}

void WINAPI ProofMain(void)
{
    WAVEFORMATEX format;
    HWAVEOUT wave = NULL;
    DWORD start, waited;
    int frame = 0;

    for (int n = 0; n < FRAMES; ++n)
        for (int channel = 0; channel < 2; ++channel)
            pcm[n][channel] = sample(n, channel);

    format.wFormatTag = WAVE_FORMAT_PCM;
    format.nChannels = 2;
    format.nSamplesPerSec = RATE;
    format.wBitsPerSample = 16;
    format.nBlockAlign = sizeof(pcm[0]);
    format.nAvgBytesPerSec = RATE * sizeof(pcm[0]);
    format.cbSize = 0;
    check(OPEN, waveOutOpen(&wave, WAVE_MAPPER, &format, 0, 0, CALLBACK_NULL));

    for (int i = 0; i < BUFFERS; ++i) {
        int frames = i & 1 ? GAP : TONE;
        headers[i].lpData = (LPSTR)pcm[frame];
        headers[i].dwBufferLength = frames * sizeof(pcm[0]);
        frame += frames;
        check(PREPARE, waveOutPrepareHeader(wave, &headers[i], sizeof(headers[i])));
        if (!(flags_of(i) & WHDR_PREPARED)) fail(PREPARED_FLAG, 0);
    }

    start = GetTickCount();
    for (int i = 0; i < BUFFERS; ++i)
        check(WRITE, waveOutWrite(wave, &headers[i], sizeof(headers[i])));
    if (GetTickCount() - start > 500) fail(WRITE_BLOCKED, 0);

    while (!all_done()) {
        position(wave);
        if (GetTickCount() - start > 10000) fail(DONE_TIMEOUT, 0);
        Sleep(10);
    }
    /* Buffers may complete ahead of the DAC by the depth of the DMA ring. */
    if (GetTickCount() - start < 1000) fail(DONE_EARLY, 0);

    waited = GetTickCount();
    while (position(wave) != FRAMES) {
        if (GetTickCount() - waited > 1000) fail(POSITION_FINAL, 0);
        Sleep(10);
    }

    frame = 0;
    for (int i = 0; i < BUFFERS; ++i) {
        int frames = i & 1 ? GAP : TONE;
        if ((flags_of(i) & (WHDR_DONE | WHDR_PREPARED | WHDR_INQUEUE)) != (WHDR_DONE | WHDR_PREPARED))
            fail(DONE_FLAGS, 0);
        if (headers[i].lpData != (LPSTR)pcm[frame] || headers[i].dwBufferLength != frames * sizeof(pcm[0]))
            fail(HEADER_CHANGED, 0);
        frame += frames;
    }
    for (int n = 0; n < FRAMES; ++n)
        for (int channel = 0; channel < 2; ++channel)
            if (pcm[n][channel] != sample(n, channel)) fail(DATA_CHANGED, 0);

    for (int i = 0; i < BUFFERS; ++i) {
        check(UNPREPARE, waveOutUnprepareHeader(wave, &headers[i], sizeof(headers[i])));
        if (flags_of(i) & WHDR_PREPARED) fail(UNPREPARED_FLAG, 0);
    }
    check(CLOSE, waveOutClose(wave));
    Sleep(500); /* Let the last DMA reach the recording. */
    ExitProcess(0);
}
