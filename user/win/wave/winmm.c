// winmm.dll: waveOut over \\.\RbtWave (harness/nt-host/engine/wave.h).
//
// Wave.fs is the signal path. This file is the Win32 side: one stream per process, the queue of
// application headers, and a worker thread that is the only user of the device after opening.
//
// A header is done when the device has consumed the last output frame derived from it, never
// because time has passed. If the device fails, the stream is lost: queued headers are not reported
// as played, calls return MMSYSERR_NODRIVER, and only waveOutReset gives the headers back.
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <mmsystem.h>

#ifndef WAVE_FORMAT_48S16
#define WAVE_FORMAT_48S16 0x00008000
#endif

enum {
    IoctlProbe = 0x222000, IoctlClaim = 0x222004, IoctlSubmit = 0x222008, IoctlPoll = 0x22200c,
    PeriodFrames = 1024, FrameBytes = 4,
    Periods = 4,    // The device queues this many, so it need not wait for us between periods.
    ClaimMs = 500,  // A previous owner's last periods may still be playing.
    LostMs = 2000,  // A period lasts 21 ms; an endpoint silent for this long is gone.
};

struct Core {
    int64_t pushed, center, phase, step;
    uint32_t ring[2048];
    int64_t taps[160][32];
};
_Static_assert(offsetof(struct Core, center) == 8 && offsetof(struct Core, phase) == 16 &&
               offsetof(struct Core, step) == 24 && offsetof(struct Core, ring) == 32 &&
               offsetof(struct Core, taps) == 8224, "Wave.fs core layout");
_Static_assert(sizeof(DWORD_PTR) == 8, "header end positions are 64-bit");

int64_t WINAPI RbtWaveFormat(int64_t tag, int64_t channels, int64_t rate, int64_t average, int64_t align, int64_t bits);
void WINAPI RbtWaveStart(struct Core *, int64_t rate);
void WINAPI RbtWaveRewind(struct Core *);
int64_t WINAPI RbtWavePush(struct Core *, const char *source, int64_t frames);
int64_t WINAPI RbtWaveRender(struct Core *, uint32_t *target, int64_t frames, int64_t flush, int64_t volume);

struct Callback {
    DWORD kind;
    DWORD_PTR target, instance;
};

enum State { StreamClosed, StreamOpening, StreamOpen, StreamClosing };

// The worker alone uses core, period, sent and file while the stream is open. The lock guards the
// rest, and is never held while calling the application or the device.
static struct Core core;
static uint32_t period[PeriodFrames]; // Scratch: the device copies it during SUBMIT.
// Periods the device has accepted but not reported consumed. It reports them in order.
static struct {
    struct {
        DWORD bytes;
        int64_t center; // Input frames played once this period has been consumed.
    } periods[Periods];
    DWORD first, count;
    DWORD since; // When the first of them became the one to wait for.
} sent;
static CRITICAL_SECTION lock;
static struct {
    enum State state;
    HWAVEOUT handle; // Differs between opens, and is never a device number.
    DWORD opens, threadId, rate;
    struct Callback callback;
    HANDLE file, thread, wake;
    HMODULE module;
    BOOL lost, paused, quit;
    // Headers in playing order, linked by lpNext. `reserved` is the header's end in input frames.
    WAVEHDR *queue, *tail;
    WAVEHDR *feed; // First header not fully copied into core, and the frames of it that are.
    DWORD fed;
    WAVEHDR *done, *doneTail; // Finished, but the application has not been told.
    uint64_t written, played; // Input frames since the last reset.
    DWORD resetWanted, resetFlushed, resetServed; // Tickets; they carry over between opens.
} wave = {.file = INVALID_HANDLE_VALUE};
static DWORD volume = 0xffffffff; // Kept between opens.

// --- device -----------------------------------------------------------------

static HANDLE open_device(void)
{
    return CreateFileW(L"\\\\.\\RbtWave", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                       NULL, OPEN_EXISTING, 0, NULL);
}

static BOOL command(HANDLE file, DWORD code)
{
    DWORD returned;
    return DeviceIoControl(file, code, NULL, 0, NULL, 0, &returned, NULL);
}

static BOOL probe(void)
{
    HANDLE file = open_device();
    if (file == INVALID_HANDLE_VALUE) return FALSE;
    BOOL granted = command(file, IoctlProbe);
    CloseHandle(file);
    return granted;
}

static BOOL claim(HANDLE file)
{
    DWORD start = GetTickCount();
    while (!command(file, IoctlClaim)) {
        if (GetLastError() != ERROR_BUSY || GetTickCount() - start > ClaimMs) return FALSE;
        Sleep(1);
    }
    return TRUE;
}

// The functions below are for the worker thread only, without the lock.

// The endpoint failed. Give up the claim and whatever is outstanding: it was not reported played.
static void lose(void)
{
    CloseHandle(wave.file);
    wave.file = INVALID_HANDLE_VALUE;
    sent.count = 0;
    EnterCriticalSection(&lock);
    wave.lost = TRUE;
    LeaveCriticalSection(&lock);
}

// Submit what fill() left in `period`. Needs a free entry in `sent`.
static void submit(DWORD bytes)
{
    DWORD returned;
    if (!DeviceIoControl(wave.file, IoctlSubmit, period, bytes, NULL, 0, &returned, NULL)) {
        lose();
        return;
    }
    if (!sent.count) sent.since = GetTickCount();
    DWORD entry = (sent.first + sent.count++) % Periods;
    sent.periods[entry].bytes = bytes;
    sent.periods[entry].center = core.center;
}

// Ask once about the first outstanding period. Returns FALSE if it is still playing; otherwise it
// has been retired, or the stream lost.
static BOOL poll(void)
{
    DWORD consumed = 0, returned = 0;
    BOOL answered = DeviceIoControl(wave.file, IoctlPoll, NULL, 0, &consumed, sizeof(consumed), &returned, NULL) &&
                    returned == sizeof(consumed);
    if (answered && !consumed && GetTickCount() - sent.since <= LostMs) return FALSE;
    if (!answered || consumed != sent.periods[sent.first].bytes) { // Zero here means it took too long.
        lose();
        return TRUE;
    }
    int64_t center = sent.periods[sent.first].center;
    sent.first = (sent.first + 1) % Periods;
    --sent.count;
    sent.since = GetTickCount();
    EnterCriticalSection(&lock);
    wave.played = (uint64_t)center;
    LeaveCriticalSection(&lock);
    return TRUE;
}

// Wait until nothing is outstanding. LostMs bounds the wait for each period.
static void drain(void)
{
    while (sent.count)
        if (!poll()) Sleep(1);
}

// --- worker -----------------------------------------------------------------

static void notify(const struct Callback *callback, HWAVEOUT handle, UINT message, DWORD_PTR header)
{
    if (callback->kind == CALLBACK_FUNCTION)
        ((LPDRVCALLBACK)callback->target)((HDRVR)handle, message, callback->instance, header, 0);
    else if (callback->kind == CALLBACK_EVENT)
        SetEvent((HANDLE)callback->target);
}

// WAVEHDR is declared packed, so its type promises no alignment for dwFlags, which atomic access
// needs. Returns NULL if this header's flags are misaligned; such a header is never admitted.
static DWORD *header_flags(const WAVEHDR *header)
{
    uintptr_t address = (uintptr_t)header + offsetof(WAVEHDR, dwFlags);
    return address % sizeof(DWORD) ? NULL : (DWORD *)address;
}

static void append_done(WAVEHDR *first, WAVEHDR *last)
{
    if (wave.doneTail) wave.doneTail->lpNext = first;
    else wave.done = first;
    wave.doneTail = last;
}

// Move the headers that have been played to the done list. Lock held.
static void collect(void)
{
    while (wave.queue && wave.queue->reserved <= wave.played) {
        WAVEHDR *header = wave.queue;
        wave.queue = header->lpNext;
        if (!wave.queue) wave.tail = NULL;
        if (wave.feed == header) { // Only an empty header can end before it was fed.
            wave.feed = header->lpNext;
            wave.fed = 0;
        }
        header->lpNext = NULL;
        append_done(header, header);
    }
}

// Return every header unplayed and restart at zero, not paused. Lock held, worker only, and nothing
// may be outstanding: a later completion would move the position of the restarted stream.
static void flush_queue(void)
{
    if (wave.queue) append_done(wave.queue, wave.tail);
    wave.queue = wave.tail = wave.feed = NULL;
    wave.fed = 0;
    wave.written = wave.played = 0;
    wave.paused = FALSE;
    RbtWaveRewind(&core);
}

// Fill the next period from the queue; returns its frames. Lock held.
static DWORD fill(void)
{
    while (wave.feed) {
        WAVEHDR *header = wave.feed;
        int64_t left = (int64_t)header->reserved - core.pushed;
        int64_t count = RbtWavePush(&core, header->lpData + (size_t)wave.fed * FrameBytes, left);
        wave.fed += (DWORD)count;
        if (count < left) break;
        wave.feed = header->lpNext;
        wave.fed = 0;
    }
    // Without more input, play all that does not need it first. That leaves the application until
    // everything outstanding has played to continue the stream before its last frames are filtered
    // against silence.
    int64_t frames = RbtWaveRender(&core, period, PeriodFrames, FALSE, volume);
    if (!frames && !wave.feed && !sent.count) frames = RbtWaveRender(&core, period, PeriodFrames, TRUE, volume);
    return (DWORD)frames;
}

static DWORD WINAPI worker(LPVOID unused)
{
    (void)unused;
    HMODULE module = wave.module;
    for (;;) {
        EnterCriticalSection(&lock);
        collect();
        BOOL resetting = wave.resetFlushed != wave.resetWanted;
        if (resetting && !sent.count) { // Until then, only drain.
            wave.resetFlushed = wave.resetWanted;
            flush_queue();
            resetting = FALSE;
        }
        WAVEHDR *header = wave.done;
        if (header) {
            wave.done = header->lpNext;
            if (!wave.done) wave.doneTail = NULL;
            header->lpNext = NULL;
            LeaveCriticalSection(&lock);
            // From this store on the header belongs to the application, which may be polling it.
            DWORD flags = (header->dwFlags & ~(DWORD)WHDR_INQUEUE) | WHDR_DONE;
            __atomic_store_n(header_flags(header), flags, __ATOMIC_RELEASE); // Aligned: waveOutWrite checked.
            // The callback may have reset the stream, so nothing is carried over from before it.
            notify(&wave.callback, wave.handle, WOM_DONE, (DWORD_PTR)header);
            continue;
        }
        wave.resetServed = wave.resetFlushed;
        BOOL quit = wave.quit; // Nothing is outstanding then: waveOutClose found the queue empty.
        BOOL ready = !quit && !resetting && !wave.lost && !wave.paused && sent.count < Periods;
        DWORD frames = ready ? fill() : 0;
        LeaveCriticalSection(&lock);

        if (quit) break;
        // Fill the device's queue first. While it plays, a new header or request ends the wait early.
        if (frames) submit(frames * FrameBytes);
        else if (!sent.count) WaitForSingleObject(wave.wake, INFINITE);
        else if (!poll()) WaitForSingleObject(wave.wake, 1);
    }
    // Balances waveOutOpen, so the DLL cannot be unloaded under this thread.
    FreeLibraryAndExitThread(module, 0);
    return 0;
}

// --- open and close ---------------------------------------------------------

static void set_state(enum State state)
{
    EnterCriticalSection(&lock);
    wave.state = state;
    LeaveCriticalSection(&lock);
}

// Lock held.
static BOOL is_open(HWAVEOUT handle)
{
    return wave.state == StreamOpen && handle == wave.handle;
}

// Lock held. The result common to calls that need a working stream.
static MMRESULT check_stream(HWAVEOUT handle)
{
    if (!is_open(handle)) return MMSYSERR_INVALHANDLE;
    return wave.lost ? MMSYSERR_NODRIVER : MMSYSERR_NOERROR;
}

static BOOL is_device_number(UINT_PTR id)
{
    return id == 0 || id == (UINT)-1 || id == (UINT_PTR)-1; // The last two are WAVE_MAPPER.
}

static BOOL present(void)
{
    EnterCriticalSection(&lock);
    BOOL working = wave.state == StreamOpen && !wave.lost;
    LeaveCriticalSection(&lock);
    return working || probe();
}

// Several calls take either an open handle or a device number.
static MMRESULT check_device(UINT_PTR id)
{
    EnterCriticalSection(&lock);
    BOOL open = is_open((HWAVEOUT)id);
    LeaveCriticalSection(&lock);
    if (open) return MMSYSERR_NOERROR;
    if (!is_device_number(id)) return MMSYSERR_BADDEVICEID;
    return present() ? MMSYSERR_NOERROR : MMSYSERR_NODRIVER;
}

// Called in StreamOpening, which excludes every other user of `wave`.
static MMRESULT start_stream(DWORD rate, const struct Callback *callback)
{
    MMRESULT result = MMSYSERR_NOMEM;
    HANDLE file = open_device();
    if (file == INVALID_HANDLE_VALUE) return MMSYSERR_NODRIVER;
    if (!claim(file)) {
        result = MMSYSERR_ALLOCATED;
        goto close_file;
    }
    RbtWaveStart(&core, rate);
    sent.first = sent.count = 0;
    flush_queue();
    wave.lost = wave.quit = FALSE;
    wave.rate = rate;
    wave.callback = *callback;
    wave.file = file;
    wave.handle = (HWAVEOUT)(UINT_PTR)(0x57410000u | (++wave.opens & 0xffff));
    wave.wake = CreateEventW(NULL, FALSE, FALSE, NULL);
    if (!wave.wake) goto close_file;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)worker, &wave.module))
        goto close_wake;
    wave.thread = CreateThread(NULL, 0, worker, NULL, 0, &wave.threadId);
    if (!wave.thread) goto free_module;
    SetThreadPriority(wave.thread, THREAD_PRIORITY_HIGHEST); // Best effort: shortens gaps between periods.
    return MMSYSERR_NOERROR;

free_module:
    FreeLibrary(wave.module);
close_wake:
    CloseHandle(wave.wake);
close_file:
    CloseHandle(file);
    wave.file = INVALID_HANDLE_VALUE;
    return result;
}

MMRESULT WINAPI waveOutOpen(LPHWAVEOUT out, UINT id, LPCWAVEFORMATEX format, DWORD_PTR target,
                            DWORD_PTR instance, DWORD flags)
{
    struct Callback callback = {flags & CALLBACK_TYPEMASK, target, instance};
    if (flags & ~(DWORD)(WAVE_FORMAT_QUERY | WAVE_ALLOWSYNC | WAVE_FORMAT_DIRECT | CALLBACK_TYPEMASK))
        return MMSYSERR_INVALFLAG;
    if (!is_device_number(id)) return MMSYSERR_BADDEVICEID;
    if (!format) return MMSYSERR_INVALPARAM;
    if (!RbtWaveFormat(format->wFormatTag, format->nChannels, format->nSamplesPerSec, format->nAvgBytesPerSec,
                       format->nBlockAlign, format->wBitsPerSample)) return WAVERR_BADFORMAT;
    if (flags & WAVE_FORMAT_QUERY) return present() ? MMSYSERR_NOERROR : MMSYSERR_NODRIVER;

    if (!out) return MMSYSERR_INVALPARAM;
    if (callback.kind == CALLBACK_FUNCTION || callback.kind == CALLBACK_EVENT) {
        if (!target) return MMSYSERR_INVALPARAM;
    } else if (callback.kind != CALLBACK_NULL) {
        return MMSYSERR_NOTSUPPORTED; // Window and thread messages.
    }

    EnterCriticalSection(&lock);
    BOOL available = wave.state == StreamClosed;
    if (available) wave.state = StreamOpening;
    LeaveCriticalSection(&lock);
    if (!available) return MMSYSERR_ALLOCATED;

    MMRESULT result = start_stream(format->nSamplesPerSec, &callback);
    if (result != MMSYSERR_NOERROR) {
        set_state(StreamClosed);
        return result;
    }
    HWAVEOUT handle = wave.handle;
    *out = handle;
    set_state(StreamOpen);
    notify(&callback, handle, WOM_OPEN, 0);
    return MMSYSERR_NOERROR;
}

MMRESULT WINAPI waveOutClose(HWAVEOUT handle)
{
    MMRESULT result = MMSYSERR_NOERROR;
    EnterCriticalSection(&lock);
    if (!is_open(handle)) result = MMSYSERR_INVALHANDLE;
    else if (GetCurrentThreadId() == wave.threadId) result = MMSYSERR_HANDLEBUSY; // From a callback.
    else if (wave.queue || wave.done || wave.resetServed != wave.resetWanted) result = WAVERR_STILLPLAYING;
    else {
        wave.state = StreamClosing;
        wave.quit = TRUE;
        SetEvent(wave.wake);
    }
    LeaveCriticalSection(&lock);
    if (result != MMSYSERR_NOERROR) return result;

    WaitForSingleObject(wave.thread, INFINITE); // Also waits for a WOM_DONE callback to return.
    CloseHandle(wave.thread);
    CloseHandle(wave.wake);
    if (wave.file != INVALID_HANDLE_VALUE) CloseHandle(wave.file); // Releases the claim.
    wave.file = INVALID_HANDLE_VALUE;
    struct Callback callback = wave.callback;
    set_state(StreamClosed);
    notify(&callback, handle, WOM_CLOSE, 0);
    return MMSYSERR_NOERROR;
}

// --- headers ----------------------------------------------------------------

static MMRESULT check_header(HWAVEOUT handle, const WAVEHDR *header, UINT bytes)
{
    EnterCriticalSection(&lock);
    BOOL open = is_open(handle);
    LeaveCriticalSection(&lock);
    if (!open) return MMSYSERR_INVALHANDLE;
    if (!header || bytes < sizeof(*header)) return MMSYSERR_INVALPARAM;
    const DWORD *shared = header_flags(header);
    if (!shared) return MMSYSERR_INVALPARAM;
    if (__atomic_load_n(shared, __ATOMIC_ACQUIRE) & WHDR_INQUEUE) return WAVERR_STILLPLAYING;
    return MMSYSERR_NOERROR;
}

MMRESULT WINAPI waveOutPrepareHeader(HWAVEOUT handle, LPWAVEHDR header, UINT bytes)
{
    MMRESULT result = check_header(handle, header, bytes);
    if (result != MMSYSERR_NOERROR) return result;
    header->lpNext = NULL;
    header->reserved = 0;
    header->dwFlags = (header->dwFlags & (WHDR_BEGINLOOP | WHDR_ENDLOOP)) | WHDR_PREPARED;
    return MMSYSERR_NOERROR;
}

MMRESULT WINAPI waveOutUnprepareHeader(HWAVEOUT handle, LPWAVEHDR header, UINT bytes)
{
    MMRESULT result = check_header(handle, header, bytes);
    if (result == MMSYSERR_NOERROR) header->dwFlags &= ~(DWORD)WHDR_PREPARED;
    return result;
}

MMRESULT WINAPI waveOutWrite(HWAVEOUT handle, LPWAVEHDR header, UINT bytes)
{
    if (!header || bytes < sizeof(*header)) return MMSYSERR_INVALPARAM;
    const DWORD *shared = header_flags(header);
    if (!shared) return MMSYSERR_INVALPARAM;
    EnterCriticalSection(&lock);
    MMRESULT result = check_stream(handle);
    if (result != MMSYSERR_NOERROR) goto unlock;
    // The worker clears WHDR_INQUEUE without the lock, so read the flags once.
    DWORD flags = __atomic_load_n(shared, __ATOMIC_ACQUIRE);
    if (!(flags & WHDR_PREPARED)) result = WAVERR_UNPREPARED;
    else if (flags & WHDR_INQUEUE) result = WAVERR_STILLPLAYING;
    else if (flags & (WHDR_BEGINLOOP | WHDR_ENDLOOP)) result = MMSYSERR_NOTSUPPORTED;
    else if (header->dwBufferLength % FrameBytes || (header->dwBufferLength && !header->lpData))
        result = MMSYSERR_INVALPARAM;
    if (result != MMSYSERR_NOERROR) goto unlock;

    wave.written += header->dwBufferLength / FrameBytes;
    header->reserved = wave.written;
    header->lpNext = NULL;
    header->dwFlags = (flags & ~(DWORD)WHDR_DONE) | WHDR_INQUEUE;
    if (wave.tail) wave.tail->lpNext = header;
    else wave.queue = header;
    wave.tail = header;
    if (!wave.feed) wave.feed = header; // wave.fed is already zero.
    SetEvent(wave.wake);
unlock:
    LeaveCriticalSection(&lock);
    return result;
}

// --- transport --------------------------------------------------------------

static MMRESULT set_paused(HWAVEOUT handle, BOOL paused)
{
    EnterCriticalSection(&lock);
    MMRESULT result = check_stream(handle);
    if (result == MMSYSERR_NOERROR) {
        wave.paused = paused;
        SetEvent(wave.wake);
    }
    LeaveCriticalSection(&lock);
    return result;
}

// Takes effect at the next period; those already submitted still play.
MMRESULT WINAPI waveOutPause(HWAVEOUT handle)
{
    return set_paused(handle, TRUE);
}

MMRESULT WINAPI waveOutRestart(HWAVEOUT handle)
{
    return set_paused(handle, FALSE);
}

// Returns once every header is back with the application and its callbacks have run. That includes
// waiting for the submitted periods, which poll() bounds. A callback is on the worker thread, so it
// drains them itself; the headers follow, in order, as soon as the callback returns.
MMRESULT WINAPI waveOutReset(HWAVEOUT handle)
{
    EnterCriticalSection(&lock);
    if (!is_open(handle)) {
        LeaveCriticalSection(&lock);
        return MMSYSERR_INVALHANDLE;
    }
    BOOL served = GetCurrentThreadId() == wave.threadId;
    DWORD ticket = 0;
    if (served) {
        LeaveCriticalSection(&lock);
        drain(); // Nothing can be submitted meanwhile: only this thread does that.
        EnterCriticalSection(&lock);
        flush_queue();
    } else {
        ticket = ++wave.resetWanted;
        SetEvent(wave.wake);
    }
    BOOL lost = wave.lost;
    LeaveCriticalSection(&lock);

    while (!served) {
        Sleep(1);
        EnterCriticalSection(&lock);
        served = (int32_t)(wave.resetServed - ticket) >= 0;
        lost = wave.lost;
        LeaveCriticalSection(&lock);
    }
    return lost ? MMSYSERR_NODRIVER : MMSYSERR_NOERROR;
}

// Counts input the device has consumed, so it advances one period at a time.
MMRESULT WINAPI waveOutGetPosition(HWAVEOUT handle, LPMMTIME time, UINT bytes)
{
    if (!time || bytes < sizeof(*time)) return MMSYSERR_INVALPARAM;
    EnterCriticalSection(&lock);
    MMRESULT result = check_stream(handle);
    uint64_t played = wave.played;
    DWORD rate = wave.rate;
    LeaveCriticalSection(&lock);
    if (result != MMSYSERR_NOERROR) return result;

    switch (time->wType) {
    case TIME_SAMPLES:
        time->u.sample = (DWORD)played;
        break;
    case TIME_MS:
        time->u.ms = (DWORD)(played * 1000 / rate);
        break;
    default: // As documented, report the format actually used.
        time->wType = TIME_BYTES;
        time->u.cb = (DWORD)(played * FrameBytes);
        break;
    }
    return MMSYSERR_NOERROR;
}

// --- device information -----------------------------------------------------

#define CAPS(name) { \
    .wMid = 0xffff, .wPid = 0xffff, /* Unmapped: no registered manufacturer or product. */ \
    .vDriverVersion = 0x0100, .szPname = name, \
    .dwFormats = WAVE_FORMAT_4S16 | WAVE_FORMAT_48S16, .wChannels = 2, \
    .dwSupport = WAVECAPS_VOLUME | WAVECAPS_LRVOLUME, \
}
static const WAVEOUTCAPSA capsA = CAPS("RBT Wave");
static const WAVEOUTCAPSW capsW = CAPS(L"RBT Wave");

static MMRESULT get_caps(UINT_PTR id, void *out, UINT bytes, const void *caps, UINT size)
{
    if (!out) return MMSYSERR_INVALPARAM;
    MMRESULT result = check_device(id);
    if (result != MMSYSERR_NOERROR) return result;
    if (bytes > size) bytes = size;
    for (UINT i = 0; i < bytes; ++i) ((char *)out)[i] = ((const char *)caps)[i];
    return MMSYSERR_NOERROR;
}

MMRESULT WINAPI waveOutGetDevCapsA(UINT_PTR id, LPWAVEOUTCAPSA out, UINT bytes)
{
    return get_caps(id, out, bytes, &capsA, sizeof(capsA));
}

MMRESULT WINAPI waveOutGetDevCapsW(UINT_PTR id, LPWAVEOUTCAPSW out, UINT bytes)
{
    return get_caps(id, out, bytes, &capsW, sizeof(capsW));
}

UINT WINAPI waveOutGetNumDevs(void)
{
    return present() ? 1 : 0;
}

MMRESULT WINAPI waveOutGetVolume(HWAVEOUT handle, LPDWORD out)
{
    if (!out) return MMSYSERR_INVALPARAM;
    MMRESULT result = check_device((UINT_PTR)handle);
    if (result != MMSYSERR_NOERROR) return result;
    EnterCriticalSection(&lock);
    *out = volume;
    LeaveCriticalSection(&lock);
    return MMSYSERR_NOERROR;
}

// Applies to this process only, from the next period on.
MMRESULT WINAPI waveOutSetVolume(HWAVEOUT handle, DWORD value)
{
    MMRESULT result = check_device((UINT_PTR)handle);
    if (result != MMSYSERR_NOERROR) return result;
    EnterCriticalSection(&lock);
    volume = value;
    LeaveCriticalSection(&lock);
    return MMSYSERR_NOERROR;
}

DWORD WINAPI timeGetTime(void)
{
    return GetTickCount();
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) {
        InitializeCriticalSection(&lock);
        DisableThreadLibraryCalls(instance);
    } else if (reason == DLL_PROCESS_DETACH && !terminating) {
        DeleteCriticalSection(&lock); // An open stream's worker would have kept the DLL loaded.
    }
    return TRUE;
}
