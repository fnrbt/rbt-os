/* An ordinary Win64 DirectSound 8 client. It enumerates the devices, opens the
 * first actual one by its GUID, and plays a stereo pattern once from a single
 * secondary buffer, then checks notifications, pacing and position.
 * ../../wave/tests/capture.py recognizes the pattern in the recorded DMA output;
 * keep the constants in step with it and with ../../wave/tests/proof.c.
 *
 * DirectSound requires a cooperative level, and so a window, before Play. The
 * client creates no window of its own: it sets DSSCL_NORMAL with the desktop
 * window, and the buffer has global focus so that it is heard regardless.
 *
 * Exit status: 0, or the failed stage << 16 | the low word of the HRESULT or
 * Win32 error, if there is one. */
#include <windows.h>
#include <mmsystem.h>
#include <initguid.h> /* Define the GUIDs of dsound.h here, without dxguid.lib. */
#include <dsound.h>

enum {
    RATE = 48000,
    BLOCK = 1024,
    TONE = 14 * BLOCK,
    GAP = 5 * BLOCK,
    SEGMENTS = 4,
    FRAMES = SEGMENTS * TONE + (SEGMENTS - 1) * GAP, /* 1.515 s */
    AMPLITUDE = 12000,
    FRAME_BYTES = 2 * sizeof(short),
    BYTES = FRAMES * FRAME_BYTES,
    EVENTS = SEGMENTS, /* The start of each tone but the first, then the stop. */
    STOPPED = EVENTS - 1,
    CAPS = DSBCAPS_GLOBALFOCUS | DSBCAPS_GETCURRENTPOSITION2 | DSBCAPS_CTRLVOLUME |
           DSBCAPS_CTRLPOSITIONNOTIFY,
    LEAD = 500,        /* Milliseconds a mixer may run ahead of the DAC. */
    MIN_ADVANCES = 4,  /* Distinct steps of the play cursor to be seen. */
};

enum stage {
    CREATE = 1,
    CREATE_BUFFER,
    BUFFER_CAPS,
    BUFFER_CAPS_VALUE,
    SET_VOLUME,
    GET_VOLUME,
    VOLUME_VALUE,
    LOCK,
    LOCK_RANGE,         /* Locking everything did not give one whole region. */
    UNLOCK,
    CREATE_EVENT,
    QUERY_NOTIFY,
    SET_NOTIFY,
    PLAY,
    PLAY_BLOCKED,       /* Play took a good part of the playing time. */
    STATUS,
    STATUS_PLAYING,     /* Not playing, or looping, right after Play. */
    EVENT_WAIT,
    EVENT_ORDER,        /* An event was set before its predecessor. */
    EVENT_EARLY,        /* An event was set long before its frame was due. */
    STOP_TIMEOUT,
    STATUS_STOPPED,     /* Still playing long after the stop event. */
    POSITION,
    POSITION_RANGE,     /* A cursor is outside the buffer or within a frame. */
    POSITION_BACKWARDS, /* Other than by rewinding to 0 once stopped. */
    POSITION_EARLY,     /* The play cursor is far ahead of real time. */
    POSITION_PROGRESS,  /* The play cursor hardly moved. */
    DATA_CHANGED,
    RELEASE_BUFFER,     /* References remain after the last Release. */
    RELEASE_DEVICE,
    CLOSE_EVENT,
    /* Both follow CREATE; they are last to keep the other stages' numbers. */
    DESKTOP_WINDOW,     /* GetDesktopWindow returned NULL. */
    COOPERATIVE_LEVEL,
    /* These precede CREATE, and are here for the same reason. */
    ENUMERATE,
    ENUMERATE_DEVICES,  /* Not the default device and then an actual one. */
    ENUMERATE_MISMATCH, /* The A and W forms differ in number or GUID. */
    CREATE_LEGACY,      /* DirectSoundCreate with the same GUID. */
    RELEASE_LEGACY,
};

struct devices {
    DWORD count;
    GUID guid; /* Of the first actual device. */
};

/* Frames per half period, left and right. All eight tones differ, so neither
 * swapped channels nor reordered data can pass for the original. */
static const BYTE half_period[SEGMENTS][2] = {{64, 24}, {40, 80}, {96, 30}, {20, 48}};

/* Static, so that they start out zero without a call to memset. */
static WAVEFORMATEX format;
static DSBUFFERDESC description;
static DSBCAPS caps;
static DSBPOSITIONNOTIFY notifications[EVENTS];
static struct devices narrow, wide;

static IDirectSoundBuffer *buffer;
static DWORD start; /* Tick count just before Play. */
static DWORD last_position, advances;

static DECLSPEC_NORETURN void fail(enum stage stage, DWORD result)
{
    ExitProcess((DWORD)stage << 16 | (result & 0xffff));
}

static void check(enum stage stage, HRESULT result)
{
    if (result != DS_OK) fail(stage, (DWORD)result);
}

static BOOL add_device(struct devices *devices, const GUID *guid, BOOL named)
{
    /* Only the default device, which comes first, has no GUID. */
    if (!named || !guid != !devices->count) fail(ENUMERATE_DEVICES, devices->count);
    if (devices->count == 1) devices->guid = *guid;
    ++devices->count;
    return TRUE;
}

static BOOL CALLBACK add_narrow(GUID *guid, const char *name, const char *module, void *context)
{
    return add_device(context, guid, name && *name && module);
}

static BOOL CALLBACK add_wide(GUID *guid, const WCHAR *name, const WCHAR *module, void *context)
{
    return add_device(context, guid, name && *name && module);
}

static void enumerate(void)
{
    check(ENUMERATE, DirectSoundEnumerateA(add_narrow, &narrow));
    check(ENUMERATE, DirectSoundEnumerateW(add_wide, &wide));
    if (wide.count < 2) fail(ENUMERATE_DEVICES, wide.count);
    if (narrow.count != wide.count) fail(ENUMERATE_MISMATCH, narrow.count);
    for (unsigned i = 0; i < sizeof(GUID); ++i)
        if (((const BYTE *)&narrow.guid)[i] != ((const BYTE *)&wide.guid)[i]) fail(ENUMERATE_MISMATCH, 0);
}

static short sample(int frame, int channel)
{
    int segment = frame / (TONE + GAP);
    int n = frame % (TONE + GAP);
    if (n >= TONE) return 0;
    return n / half_period[segment][channel] & 1 ? -AMPLITUDE : AMPLITUDE;
}

static short *lock(void)
{
    void *first = NULL, *second = NULL;
    DWORD first_bytes = 0, second_bytes = 0;
    check(LOCK, IDirectSoundBuffer_Lock(buffer, 0, BYTES, &first, &first_bytes, &second, &second_bytes, 0));
    if (!first || first_bytes != BYTES || second || second_bytes) fail(LOCK_RANGE, 0);
    return first;
}

static void unlock(short *pcm)
{
    check(UNLOCK, IDirectSoundBuffer_Unlock(buffer, pcm, BYTES, NULL, 0));
}

static DWORD status(void)
{
    DWORD flags = 0;
    check(STATUS, IDirectSoundBuffer_GetStatus(buffer, &flags));
    return flags;
}

static void check_position(void)
{
    DWORD play = BYTES, write = BYTES;
    check(POSITION, IDirectSoundBuffer_GetCurrentPosition(buffer, &play, &write));
    if (play >= BYTES || write >= BYTES || play % FRAME_BYTES || write % FRAME_BYTES) fail(POSITION_RANGE, 0);
    if (play < last_position) {
        /* The cursor returns to the start when the buffer runs out. */
        if (play || status() & DSBSTATUS_PLAYING) fail(POSITION_BACKWARDS, 0);
        return;
    }
    if (play / FRAME_BYTES > (GetTickCount() - start + LEAD) * (RATE / 1000)) fail(POSITION_EARLY, 0);
    if (play > last_position) ++advances;
    last_position = play;
}

/* Scan from the end: if an event is set, all earlier ones already are. */
static BOOL stop_signaled(void)
{
    BOOL later = FALSE, stopped = FALSE;
    for (int i = EVENTS - 1; i >= 0; --i) {
        DWORD result = WaitForSingleObject(notifications[i].hEventNotify, 0);
        BOOL set = result == WAIT_OBJECT_0;
        if (!set && result != WAIT_TIMEOUT) fail(EVENT_WAIT, result == WAIT_FAILED ? GetLastError() : result);
        if (later && !set) fail(EVENT_ORDER, 0);
        if (set) {
            DWORD frame = i == STOPPED ? FRAMES : notifications[i].dwOffset / FRAME_BYTES;
            if (GetTickCount() - start + LEAD < frame / (RATE / 1000)) fail(EVENT_EARLY, 0);
        }
        later |= set;
        if (i == STOPPED) stopped = set;
    }
    return stopped;
}

void WINAPI ProofMain(void)
{
    IDirectSound *legacy = NULL;
    IDirectSound8 *device = NULL;
    IDirectSoundNotify *notify = NULL;
    LONG volume = DSBVOLUME_MIN;
    DWORD waited, flags;
    short *pcm;
    HWND window;

    enumerate();
    check(CREATE_LEGACY, DirectSoundCreate(&wide.guid, &legacy, NULL));
    if (IDirectSound_Release(legacy)) fail(RELEASE_LEGACY, 0);
    check(CREATE, DirectSoundCreate8(&wide.guid, &device, NULL));
    window = GetDesktopWindow();
    if (!window) fail(DESKTOP_WINDOW, 0);
    check(COOPERATIVE_LEVEL, IDirectSound8_SetCooperativeLevel(device, window, DSSCL_NORMAL));

    format.wFormatTag = WAVE_FORMAT_PCM;
    format.nChannels = 2;
    format.nSamplesPerSec = RATE;
    format.wBitsPerSample = 16;
    format.nBlockAlign = FRAME_BYTES;
    format.nAvgBytesPerSec = RATE * FRAME_BYTES;
    description.dwSize = sizeof(description);
    description.dwFlags = CAPS;
    description.dwBufferBytes = BYTES;
    description.lpwfxFormat = &format;
    check(CREATE_BUFFER, IDirectSound8_CreateSoundBuffer(device, &description, &buffer, NULL));

    caps.dwSize = sizeof(caps);
    check(BUFFER_CAPS, IDirectSoundBuffer_GetCaps(buffer, &caps));
    /* The implementation adds the location it chose. */
    if ((caps.dwFlags & CAPS) != CAPS || caps.dwFlags & DSBCAPS_PRIMARYBUFFER || caps.dwBufferBytes != BYTES)
        fail(BUFFER_CAPS_VALUE, 0);

    check(SET_VOLUME, IDirectSoundBuffer_SetVolume(buffer, DSBVOLUME_MAX)); /* 0 dB */
    check(GET_VOLUME, IDirectSoundBuffer_GetVolume(buffer, &volume));
    if (volume != DSBVOLUME_MAX) fail(VOLUME_VALUE, 0);

    pcm = lock();
    for (int n = 0; n < FRAMES; ++n)
        for (int channel = 0; channel < 2; ++channel)
            pcm[2 * n + channel] = sample(n, channel);
    unlock(pcm);

    for (int i = 0; i < EVENTS; ++i) {
        /* Offsets must ascend, with the stop last. Manual reset keeps the order visible. */
        notifications[i].dwOffset = i == STOPPED ? (DWORD)DSBPN_OFFSETSTOP
                                                 : (DWORD)(i + 1) * (TONE + GAP) * FRAME_BYTES;
        notifications[i].hEventNotify = CreateEventW(NULL, TRUE, FALSE, NULL);
        if (!notifications[i].hEventNotify) fail(CREATE_EVENT, GetLastError());
    }
    check(QUERY_NOTIFY, IDirectSoundBuffer_QueryInterface(buffer, &IID_IDirectSoundNotify, (void **)&notify));
    check(SET_NOTIFY, IDirectSoundNotify_SetNotificationPositions(notify, EVENTS, notifications));

    start = GetTickCount();
    check(PLAY, IDirectSoundBuffer_Play(buffer, 0, 0, 0));
    flags = status();
    if (GetTickCount() - start > 500) fail(PLAY_BLOCKED, 0);
    if ((flags & (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING)) != DSBSTATUS_PLAYING) fail(STATUS_PLAYING, flags);

    while (!stop_signaled()) {
        check_position();
        if (GetTickCount() - start > 10000) fail(STOP_TIMEOUT, 0);
        Sleep(10);
    }

    waited = GetTickCount();
    while (status() & DSBSTATUS_PLAYING) {
        check_position();
        if (GetTickCount() - waited > 1000) fail(STATUS_STOPPED, 0);
        Sleep(10);
    }
    check_position();
    if (advances < MIN_ADVANCES || last_position < BYTES / 2) fail(POSITION_PROGRESS, 0);

    pcm = lock();
    for (int n = 0; n < FRAMES; ++n)
        for (int channel = 0; channel < 2; ++channel)
            if (pcm[2 * n + channel] != sample(n, channel)) fail(DATA_CHANGED, 0);
    unlock(pcm);

    /* The stop may precede the DAC, and releasing the device may cut off what is
     * still queued. Let the last DMA reach the recording first. */
    Sleep(500);

    /* Whether interfaces share one count is up to the implementation, so only
     * the last Release on each object has a known result. */
    IDirectSoundNotify_Release(notify);
    if (IDirectSoundBuffer_Release(buffer)) fail(RELEASE_BUFFER, 0);
    if (IDirectSound8_Release(device)) fail(RELEASE_DEVICE, 0);
    for (int i = 0; i < EVENTS; ++i)
        if (!CloseHandle(notifications[i].hEventNotify)) fail(CLOSE_EVENT, GetLastError());
    ExitProcess(0);
}
