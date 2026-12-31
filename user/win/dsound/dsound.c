// dsound.dll: DirectSound playback over winmm's waveOut.
//
// Dsound.fs is the mixer and all cursor arithmetic. This file has the COM objects, and one worker
// thread that feeds one 48 kHz stereo stream from four periods. While nothing plays, nothing is sent.
//
// Play cursors and notifications follow periods that waveOut returned as played, never time or
// submission, so they move in steps of 1024 output frames. Stop, SetCurrentPosition and Release
// disown a buffer's share of the submitted periods, but its sound in them, up to 86 ms, is still heard.
//
// If the stream fails, every buffer stops and is lost. Restore reopens the stream; the memory of a
// buffer survives. Limits: software mixing only, no 3D, effects, capture or primary buffer access,
// and buffers are heard regardless of focus, as if all had DSBCAPS_GLOBALFOCUS. Secondary buffers are
// mono or stereo: PCM of 8 or 16 bits, or 32-bit float, either of them plain or extensible.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <mmsystem.h>
#include <mmreg.h>
#include <dsound.h>

enum {
    Periods = 4, PeriodFrames = 1024, PeriodBytes = 4096, // Dsound.fs has Periods.
    // Nominal: the primary buffer has a cursor but no accessible memory. It is longer than all
    // periods together, so that its write cursor never wraps onto its play cursor.
    PrimaryFrames = 8192,
    PollMs = 100, // waveOut reports a failure only when asked.
};
_Static_assert(Periods == 4, "Dsound.fs Periods");
_Static_assert(PrimaryFrames > Periods * PeriodFrames, "primary cursors stay distinct");

struct Span { int64_t valid, advance, nextFrame, nextFraction, ended; };
struct Consumed { int64_t frame, fresh, advance, stopped; };
struct Voice {
    BYTE *data;
    int64_t frames, align, channels, bits, rate, left, right;
    int64_t play, playFraction, mix, mixFraction;
    int64_t looping, ended, fresh, playing;
    struct Span spans[Periods];
};
_Static_assert(offsetof(struct Voice, rate) == 40 && offsetof(struct Voice, play) == 64 &&
               offsetof(struct Voice, looping) == 96 && offsetof(struct Voice, playing) == 120 &&
               offsetof(struct Voice, spans) == 128 && sizeof(struct Span) == 40 &&
               offsetof(struct Consumed, stopped) == 24, "Dsound.fs layouts");
_Static_assert(offsetof(WAVEFORMATEXTENSIBLE, Samples) == 18 && offsetof(WAVEFORMATEXTENSIBLE, dwChannelMask) == 20 &&
               offsetof(WAVEFORMATEXTENSIBLE, SubFormat) == 24 && sizeof(WAVEFORMATEXTENSIBLE) == 40, "RbtDsFormat");

int64_t WINAPI RbtDsFormat(const WAVEFORMATEX *);
void WINAPI RbtDsGain(struct Voice *, int64_t volume, int64_t pan);
void WINAPI RbtDsHold(struct Voice *);
void WINAPI RbtDsSeek(struct Voice *, int64_t frame);
int64_t WINAPI RbtDsWriteCursor(const struct Voice *);
int64_t WINAPI RbtDsMix(struct Voice *, int64_t *target, int64_t frames, int64_t period);
void WINAPI RbtDsFinish(const int64_t *source, int16_t *target, int64_t frames, int64_t left, int64_t right);
int64_t WINAPI RbtDsConsume(struct Voice *, int64_t period, struct Consumed *);
int64_t WINAPI RbtDsCrossed(const struct Consumed *, int64_t offset, int64_t align, int64_t size);

// One outstanding Lock. The second part, if any, starts at 0.
struct Region {
    struct Region *next;
    int64_t offset, first, second;
    struct Buffer *owner; // NULL in a buffer's own region while that is unused
};

// Zero-copy SPSC shared PCM ring backing a DirectSound secondary buffer (shared by duplicates).
// Every Lock() hands out direct pointers into `data` (the shared PCM ring itself, 0 staging memory).
// Unlock() simply advances the atomic write cursor and increments the doorbell (0 bytes copied).
struct Storage {
    LONG refs;
    struct Region *regions;
    int64_t ringSize;
    int64_t ringWriteCursor;   // Atomic monotonic bytes committed by producer Unlock()
    int64_t ringReadCursor;    // Atomic monotonic bytes consumed by mixer/audio sink
    int64_t ringDoorbell;      // Incremented on Unlock() commits to wake sink
    int64_t ringPublishCopies; // Always 0: zero staging->data publish copies
    int64_t reserved;
    _Alignas(16) BYTE data[];
};
_Static_assert(offsetof(struct Region, offset) == 8 && offsetof(struct Region, first) == 16 &&
               offsetof(struct Region, second) == 24 && offsetof(struct Region, owner) == 32 &&
               offsetof(struct Storage, regions) == 8 && offsetof(struct Storage, ringSize) == 16 &&
               offsetof(struct Storage, ringWriteCursor) == 24 && offsetof(struct Storage, ringReadCursor) == 32 &&
               offsetof(struct Storage, ringDoorbell) == 40 && offsetof(struct Storage, ringPublishCopies) == 48 &&
               offsetof(struct Storage, data) == 64, "Dsound.fs lock layouts");

int64_t WINAPI RbtDsLock(int64_t size, int64_t offset, int64_t bytes, int64_t flags, int64_t cursor,
                         int64_t wraps, struct Region *);
struct Region *WINAPI RbtDsFind(struct Region *regions, const struct Buffer *owner, int64_t offset, int64_t first,
                                int64_t second);
int64_t WINAPI RbtDsSettle(struct Storage *, const struct Region *, int64_t first, int64_t second);
void WINAPI RbtDsConsumeRing(struct Storage *, int64_t bytes);
void WINAPI RbtDsRingStats(const struct Storage *, int64_t *out);
void WINAPI RbtDsCopy(void *target, const void *source, int64_t bytes);

typedef IDirectSound8 Sound;
typedef IDirectSoundBuffer8 Buf;

struct Notify { const IDirectSoundNotifyVtbl *methods; struct Buffer *owner; };

struct Buffer {
    const IDirectSoundBuffer8Vtbl *methods;
    struct Notify notify; // Shares `refs`, so it keeps the buffer alive.
    LONG refs;
    struct Buffer *next;
    struct Storage *storage; // NULL in the primary buffer, whose voice has only gains and flags.
    struct Region region; // For the first lock; more at the same time are on the heap.
    struct Voice voice;
    WAVEFORMATEXTENSIBLE format; // Only the first format_size() bytes are meaningful.
    DWORD flags, bytes;
    LONG volume, pan;
    BOOL lost;
    DSBPOSITIONNOTIFY *positions;
    DWORD positionCount;
};

// `control` serializes opening and closing the stream, and is taken before `lock`. `lock` guards
// everything else, and is never held while calling waveOut.
static CRITICAL_SECTION control, lock;
// `version8` says which export created the device. It is constant while the device lives, so it is read
// without the lock. Without it, neither the device nor its buffers expose their version 8 interfaces.
static struct { const IDirectSound8Vtbl *methods; LONG refs; BOOL live, version8; DWORD level; } device;
static struct Buffer *buffers; // Each holds a reference to the device.
static struct {
    HWAVEOUT wave;
    HANDLE thread, wake;
    HMODULE module;
    BOOL quit, lost, closed;
    DWORD outstanding; // Periods rendered and not yet consumed
    uint64_t consumed; // Output frames
} sink;
// Shared SPSC output PCM ring between mixer and audio sink (0 staging copies).
static struct {
    int64_t writeSeq;
    int64_t readSeq;
    int64_t doorbell;
    int64_t zeroCopyCommits;
    int64_t publishCopies;
    _Alignas(16) int16_t pcm[Periods][PeriodFrames * 2];
} pcmRing;
// The worker's own while it runs.
static _Alignas(16) WAVEHDR headers[Periods];
static int64_t accumulator[PeriodFrames * 2];

static const WAVEFORMATEX mixFormat = {WAVE_FORMAT_PCM, 2, 48000, 192000, 4, 16, 0};
_Static_assert(sizeof(pcmRing.pcm[0]) == PeriodBytes, "period size");

void WINAPI RbtDsQueryStats(int64_t *publishCopies, int64_t *zeroCopyCommits, int64_t *doorbells)
{
    EnterCriticalSection(&lock);
    if (publishCopies) *publishCopies = __atomic_load_n(&pcmRing.publishCopies, __ATOMIC_ACQUIRE);
    if (zeroCopyCommits) *zeroCopyCommits = __atomic_load_n(&pcmRing.zeroCopyCommits, __ATOMIC_ACQUIRE);
    if (doorbells) *doorbells = __atomic_load_n(&pcmRing.doorbell, __ATOMIC_ACQUIRE);
    LeaveCriticalSection(&lock);
}

static void *allocate(size_t size) { return HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, size); }
static void release(void *memory) { if (memory) HeapFree(GetProcessHeap(), 0, memory); }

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

// Of a format that RbtDsFormat accepted
static DWORD format_size(const WAVEFORMATEX *format)
{
    return format->wFormatTag == WAVE_FORMAT_EXTENSIBLE ? sizeof(WAVEFORMATEXTENSIBLE) : sizeof(WAVEFORMATEX);
}

// --- worker -------------------------------------------------------------------

// The functions down to `fail` need the lock.
static void wake(void)
{
    if (sink.wake) SetEvent(sink.wake);
}

static struct Buffer *find_primary(void)
{
    struct Buffer *buffer = buffers;
    while (buffer && buffer->storage) buffer = buffer->next;
    return buffer;
}

static void halt(struct Buffer *buffer)
{
    if (!buffer->voice.playing) return;
    buffer->voice.playing = 0;
    if (buffer->storage) RbtDsHold(&buffer->voice);
    for (DWORD i = 0; i < buffer->positionCount; ++i)
        if (buffer->positions[i].dwOffset == (DWORD)DSBPN_OFFSETSTOP) SetEvent(buffer->positions[i].hEventNotify);
}

static BOOL render(DWORD period)
{
    const struct Buffer *primary = find_primary();
    BOOL any = primary && primary->voice.playing; // Played explicitly, it runs even over silence.
    clear(accumulator, sizeof accumulator);
    for (struct Buffer *buffer = buffers; buffer; buffer = buffer->next)
        if (buffer->storage && RbtDsMix(&buffer->voice, accumulator, PeriodFrames, period)) any = TRUE;
    if (!any) return FALSE;
    RbtDsFinish(accumulator, pcmRing.pcm[period], PeriodFrames, primary ? primary->voice.left : 65536,
                primary ? primary->voice.right : 65536);
    __atomic_fetch_add(&pcmRing.writeSeq, 1, __ATOMIC_RELEASE);
    ++sink.outstanding;
    return TRUE;
}

static void consume(DWORD period)
{
    --sink.outstanding;
    sink.consumed += PeriodFrames;
    __atomic_fetch_add(&pcmRing.readSeq, 1, __ATOMIC_RELEASE);
    for (struct Buffer *buffer = buffers; buffer; buffer = buffer->next) {
        struct Consumed move;
        if (!buffer->storage || !RbtDsConsume(&buffer->voice, period, &move)) continue;
        RbtDsConsumeRing(buffer->storage, move.advance * buffer->voice.align);
        for (DWORD i = 0; i < buffer->positionCount; ++i) {
            const DSBPOSITIONNOTIFY *position = &buffer->positions[i];
            if (position->dwOffset == (DWORD)DSBPN_OFFSETSTOP
                    ? move.stopped
                    : RbtDsCrossed(&move, position->dwOffset, buffer->voice.align, buffer->bytes))
                SetEvent(position->hEventNotify);
        }
    }
}

static void fail(void)
{
    sink.lost = TRUE;
    sink.outstanding = 0;
    for (struct Buffer *buffer = buffers; buffer; buffer = buffer->next) {
        halt(buffer);
        buffer->lost = TRUE;
    }
}

// WAVEHDR is declared packed, but these are aligned: an array of 48-byte structs at 16.
static BOOL is_done(const WAVEHDR *header)
{
    const DWORD *flags = (const DWORD *)((uintptr_t)header + offsetof(WAVEHDR, dwFlags));
    return (__atomic_load_n(flags, __ATOMIC_ACQUIRE) & WHDR_DONE) != 0;
}
_Static_assert(sizeof(WAVEHDR) == 48 && offsetof(WAVEHDR, dwFlags) % 4 == 0, "WAVEHDR layout");

// Account for periods that were played. Until waveOutReset, WHDR_DONE means exactly that.
static void collect(DWORD next, DWORD *queued)
{
    while (*queued && is_done(&headers[(next - *queued) % Periods])) {
        EnterCriticalSection(&lock);
        consume((next - *queued) % Periods);
        LeaveCriticalSection(&lock);
        --*queued;
    }
}

static DWORD WINAPI worker(LPVOID unused)
{
    (void)unused;
    EnterCriticalSection(&lock); // start_sink holds it until `sink` is complete.
    const HMODULE module = sink.module;
    const HWAVEOUT wave = sink.wave;
    const HANDLE event = sink.wake;
    LeaveCriticalSection(&lock);

    DWORD next = 0, queued = 0; // Periods written so far, and how many of those are outstanding
    BOOL lost = FALSE;
    for (;;) {
        collect(next, &queued);
        if (queued) {
            MMTIME time = {.wType = TIME_SAMPLES};
            lost = waveOutGetPosition(wave, &time, sizeof time) != MMSYSERR_NOERROR;
        }
        // Checked even when every period is queued, so that the reset below is not delayed.
        EnterCriticalSection(&lock);
        BOOL quit = sink.quit;
        LeaveCriticalSection(&lock);
        while (!lost && !quit && queued < Periods) {
            const DWORD period = next % Periods;
            EnterCriticalSection(&lock);
            quit = sink.quit;
            const BOOL audible = !quit && render(period);
            LeaveCriticalSection(&lock);
            if (!audible) break;
            lost = waveOutWrite(wave, &headers[period], sizeof headers[period]) != MMSYSERR_NOERROR;
            if (!lost) {
                ++next;
                ++queued;
            }
        }
        if (lost || quit) break;
        // Signaled by a played period, Play, or a request to quit.
        WaitForSingleObject(event, queued ? PollMs : INFINITE);
    }

    if (lost) {
        collect(next, &queued); // What was played before the failure
        EnterCriticalSection(&lock);
        fail();
        LeaveCriticalSection(&lock);
    }
    waveOutReset(wave); // Also returns headers that a failed stream still holds.
    for (DWORD i = 0; i < Periods; ++i) waveOutUnprepareHeader(wave, &headers[i], sizeof headers[i]);
    sink.closed = waveOutClose(wave) == MMSYSERR_NOERROR; // Read after joining this thread.
    FreeLibraryAndExitThread(module, 0);
    return 0;
}

static HRESULT translate(MMRESULT result)
{
    switch (result) {
    case MMSYSERR_ALLOCATED: return DSERR_ALLOCATED;
    case MMSYSERR_NODRIVER:
    case MMSYSERR_BADDEVICEID: return DSERR_NODRIVER;
    case MMSYSERR_NOMEM: return DSERR_OUTOFMEMORY;
    case WAVERR_BADFORMAT: return DSERR_BADFORMAT;
    default: return DSERR_GENERIC;
    }
}

// Needs `control`, and no worker.
static HRESULT start_sink(void)
{
    HRESULT hr = DSERR_GENERIC;
    HWAVEOUT wave;
    HMODULE module;
    const HANDLE event = CreateEventW(NULL, FALSE, FALSE, NULL);
    if (!event) return DSERR_OUTOFMEMORY;
    const MMRESULT opened = waveOutOpen(&wave, WAVE_MAPPER, &mixFormat, (DWORD_PTR)event, 0, CALLBACK_EVENT);
    if (opened != MMSYSERR_NOERROR) {
        hr = translate(opened);
        goto close_event;
    }
    DWORD prepared = 0;
    for (; prepared < Periods; ++prepared) {
        headers[prepared] = (WAVEHDR){.lpData = (LPSTR)pcmRing.pcm[prepared], .dwBufferLength = PeriodBytes};
        if (waveOutPrepareHeader(wave, &headers[prepared], sizeof headers[prepared]) != MMSYSERR_NOERROR)
            goto close_wave;
    }
    // The worker's own reference to this DLL, which it gives up as it exits.
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)worker, &module)) goto close_wave;

    EnterCriticalSection(&lock);
    const HANDLE thread = CreateThread(NULL, 0, worker, NULL, 0, NULL);
    if (thread) {
        sink.wave = wave;
        sink.thread = thread;
        sink.wake = event;
        sink.module = module;
        sink.quit = sink.lost = sink.closed = FALSE;
        sink.outstanding = 0;
    }
    LeaveCriticalSection(&lock);
    if (thread) return DS_OK;

    hr = DSERR_OUTOFMEMORY;
    FreeLibrary(module);
close_wave:
    while (prepared) {
        --prepared;
        waveOutUnprepareHeader(wave, &headers[prepared], sizeof headers[prepared]);
    }
    waveOutClose(wave);
close_event:
    CloseHandle(event);
    return hr;
}

// Needs `control`. After a loss the worker has already ended by itself.
static void stop_sink(void)
{
    if (!sink.thread) return;
    EnterCriticalSection(&lock);
    sink.quit = TRUE;
    wake();
    LeaveCriticalSection(&lock);
    WaitForSingleObject(sink.thread, INFINITE);
    EnterCriticalSection(&lock);
    const HANDLE thread = sink.thread, event = sink.wake;
    sink.thread = sink.wake = NULL;
    LeaveCriticalSection(&lock);
    CloseHandle(thread);
    if (sink.closed) CloseHandle(event); // Otherwise winmm may still signal it.
}

// --- device references ----------------------------------------------------------

static ULONG WINAPI soundAddRef(Sound *)
{
    EnterCriticalSection(&lock);
    const LONG refs = ++device.refs;
    LeaveCriticalSection(&lock);
    return (ULONG)refs;
}

static ULONG WINAPI soundRelease(Sound *)
{
    EnterCriticalSection(&lock);
    const LONG refs = --device.refs;
    LeaveCriticalSection(&lock);
    if (!refs) {
        EnterCriticalSection(&control);
        stop_sink();
        device.live = FALSE;
        LeaveCriticalSection(&control);
    }
    return (ULONG)refs;
}

// --- IDirectSoundBuffer8 --------------------------------------------------------

static struct Buffer *bufferOf(Buf *self) { return (struct Buffer *)self; }

static ULONG WINAPI bufferAddRef(Buf *self)
{
    EnterCriticalSection(&lock);
    const LONG refs = ++bufferOf(self)->refs;
    LeaveCriticalSection(&lock);
    return (ULONG)refs;
}

// Lock held. Ends all locks of a buffer that is going away, and returns them.
static struct Region *abandon(struct Buffer *buffer)
{
    struct Storage *storage = buffer->storage;
    struct Region *dropped = NULL;
    for (struct Region **link = &storage->regions; *link;) {
        struct Region *region = *link;
        if (region->owner != buffer) {
            link = &region->next;
            continue;
        }
        *link = region->next;
        region->next = dropped;
        dropped = region;
    }
    return dropped;
}

static ULONG WINAPI bufferRelease(Buf *self)
{
    struct Buffer *buffer = bufferOf(self);
    struct Storage *unused = NULL;
    struct Region *dropped = NULL;
    EnterCriticalSection(&lock);
    const LONG refs = --buffer->refs;
    if (!refs) {
        struct Buffer **link = &buffers;
        while (*link != buffer) link = &(*link)->next;
        *link = buffer->next;
        struct Storage *storage = buffer->storage;
        if (storage) {
            dropped = abandon(buffer);
            if (!--storage->refs) unused = storage;
        }
    }
    LeaveCriticalSection(&lock);
    if (!refs) {
        while (dropped) {
            struct Region *region = dropped;
            dropped = region->next;
            if (region != &buffer->region) release(region);
        }
        release(unused);
        release(buffer->positions);
        release(buffer);
        soundRelease(NULL);
    }
    return (ULONG)refs;
}

static HRESULT WINAPI bufferQuery(Buf *self, REFIID iid, void **out)
{
    struct Buffer *buffer = bufferOf(self);
    if (!out) return E_POINTER;
    *out = NULL;
    if (!iid) return E_POINTER;
    if (same(iid, &IID_IUnknown) || same(iid, &IID_IDirectSoundBuffer) ||
        (device.version8 && buffer->storage && same(iid, &IID_IDirectSoundBuffer8))) *out = buffer;
    else if ((buffer->flags & DSBCAPS_CTRLPOSITIONNOTIFY) && same(iid, &IID_IDirectSoundNotify)) *out = &buffer->notify;
    else return E_NOINTERFACE;
    bufferAddRef(self);
    return S_OK;
}

static HRESULT WINAPI bufferCaps(Buf *self, DSBCAPS *caps)
{
    if (!caps || caps->dwSize < sizeof *caps) return DSERR_INVALIDPARAM;
    EnterCriticalSection(&lock);
    const DWORD flags = bufferOf(self)->flags;
    LeaveCriticalSection(&lock);
    caps->dwFlags = flags & DSBCAPS_LOCDEFER ? flags : flags | DSBCAPS_LOCSOFTWARE;
    caps->dwBufferBytes = bufferOf(self)->bytes;
    caps->dwUnlockTransferRate = 0;
    caps->dwPlayCpuOverhead = 0;
    return DS_OK;
}

// In a lost buffer, the last position that was really played.
static HRESULT WINAPI getPosition(Buf *self, DWORD *play, DWORD *write)
{
    const struct Buffer *buffer = bufferOf(self);
    if (!play && !write) return DSERR_INVALIDPARAM;
    EnterCriticalSection(&lock);
    DWORD playAt, writeAt;
    if (buffer->storage) {
        playAt = (DWORD)(buffer->voice.play * buffer->voice.align);
        writeAt = (DWORD)RbtDsWriteCursor(&buffer->voice);
    } else {
        playAt = (DWORD)(sink.consumed % PrimaryFrames) * mixFormat.nBlockAlign;
        writeAt = (playAt + sink.outstanding * PeriodBytes) % buffer->bytes;
    }
    LeaveCriticalSection(&lock);
    if (play) *play = playAt;
    if (write) *write = writeAt;
    return DS_OK;
}

static HRESULT WINAPI getFormat(Buf *self, WAVEFORMATEX *out, DWORD size, DWORD *written)
{
    if (!out && !written) return DSERR_INVALIDPARAM;
    DWORD count = format_size(&bufferOf(self)->format.Format);
    if (out) {
        if (size < count) count = size;
        RbtDsCopy(out, &bufferOf(self)->format, count);
    }
    if (written) *written = count;
    return DS_OK;
}

static HRESULT WINAPI getVolume(Buf *self, LONG *out)
{
    if (!out) return DSERR_INVALIDPARAM;
    EnterCriticalSection(&lock);
    const BOOL allowed = (bufferOf(self)->flags & DSBCAPS_CTRLVOLUME) != 0;
    if (allowed) *out = bufferOf(self)->volume;
    LeaveCriticalSection(&lock);
    return allowed ? DS_OK : DSERR_CONTROLUNAVAIL;
}

static HRESULT WINAPI getPan(Buf *self, LONG *out)
{
    if (!out) return DSERR_INVALIDPARAM;
    EnterCriticalSection(&lock);
    const BOOL allowed = (bufferOf(self)->flags & DSBCAPS_CTRLPAN) != 0;
    if (allowed) *out = bufferOf(self)->pan;
    LeaveCriticalSection(&lock);
    return allowed ? DS_OK : DSERR_CONTROLUNAVAIL;
}

static HRESULT WINAPI getFrequency(Buf *self, DWORD *out)
{
    if (!out) return DSERR_INVALIDPARAM;
    if (!(bufferOf(self)->flags & DSBCAPS_CTRLFREQUENCY)) return DSERR_CONTROLUNAVAIL;
    EnterCriticalSection(&lock);
    *out = (DWORD)bufferOf(self)->voice.rate;
    LeaveCriticalSection(&lock);
    return DS_OK;
}

static HRESULT WINAPI getStatus(Buf *self, DWORD *out)
{
    const struct Buffer *buffer = bufferOf(self);
    if (!out) return DSERR_INVALIDPARAM;
    DWORD status = 0;
    EnterCriticalSection(&lock);
    BOOL playing = buffer->voice.playing != 0, looping = buffer->voice.looping != 0;
    if (!buffer->storage) // The primary buffer also runs whenever a secondary buffer plays.
        for (const struct Buffer *other = buffers; other; other = other->next)
            if (other->voice.playing) playing = looping = TRUE;
    if (playing) {
        status = DSBSTATUS_PLAYING;
        if (looping) status |= DSBSTATUS_LOOPING;
        if (buffer->flags & DSBCAPS_LOCDEFER) status |= DSBSTATUS_LOCSOFTWARE;
    }
    if (buffer->lost) status |= DSBSTATUS_BUFFERLOST;
    LeaveCriticalSection(&lock);
    *out = status;
    return DS_OK;
}

static HRESULT WINAPI bufferInitialize(Buf *, IDirectSound *, const DSBUFFERDESC *) { return DSERR_ALREADYINITIALIZED; }

// Locks may overlap, repeat or be empty, in one buffer and among duplicates. Each needs its own Unlock.
// Zero-copy: Lock returns direct pointers into the shared SPSC PCM ring (`storage->data`), with no
// staging buffer and no marks bitmap allocation.
static HRESULT WINAPI lockBuffer(Buf *self, DWORD offset, DWORD bytes, void **first, DWORD *firstBytes,
                                 void **second, DWORD *secondBytes, DWORD flags)
{
    struct Buffer *buffer = bufferOf(self);
    struct Storage *storage = buffer->storage;
    if (first) *first = NULL;
    if (firstBytes) *firstBytes = 0;
    if (second) *second = NULL;
    if (secondBytes) *secondBytes = 0;
    if (!first || !firstBytes || (second && !secondBytes)) return DSERR_INVALIDPARAM;
    if (!storage) return DSERR_PRIOLEVELNEEDED; // DSSCL_WRITEPRIMARY is never granted.

    HRESULT hr;
    struct Region *region, *spare = NULL;
    EnterCriticalSection(&lock);
    for (;;) {
        region = buffer->region.owner ? spare : &buffer->region;
        if (region) {
            hr = DS_OK;
            if (buffer->lost) hr = DSERR_BUFFERLOST;
            else if (!RbtDsLock(buffer->bytes, offset, bytes, flags,
                                flags & DSBLOCK_FROMWRITECURSOR ? RbtDsWriteCursor(&buffer->voice) : 0,
                                second != NULL, region))
                hr = DSERR_INVALIDPARAM;
            break;
        }
        // Do not make the mixer wait for the heap. Anything may change meanwhile, so start over.
        LeaveCriticalSection(&lock);
        spare = allocate(sizeof *spare);
        if (!spare) return DSERR_OUTOFMEMORY;
        EnterCriticalSection(&lock);
    }
    if (hr == DS_OK) {
        region->owner = buffer;
        region->next = storage->regions;
        storage->regions = region;
        if (region == spare) spare = NULL;
        *first = storage->data + region->offset;
        *firstBytes = (DWORD)region->first;
        if (region->second) {
            *second = storage->data;
            *secondBytes = (DWORD)region->second;
        }
    }
    LeaveCriticalSection(&lock);
    release(spare);
    return hr;
}

// Lock held.
static BOOL has_region(const struct Buffer *buffer)
{
    const struct Region *region = buffer->storage->regions;
    while (region && region->owner != buffer) region = region->next;
    return region != NULL;
}

// Zero-copy commit: advances the atomic SPSC write cursor + optional doorbell (0 bytes copied).
// Commits even if the buffer was lost meanwhile: its memory was not.
static HRESULT WINAPI unlockBuffer(Buf *self, void *first, DWORD firstBytes, void *second, DWORD secondBytes)
{
    struct Buffer *buffer = bufferOf(self);
    struct Storage *storage = buffer->storage;
    if (!storage) return DSERR_PRIOLEVELNEEDED;
    HRESULT hr = DS_OK;
    struct Region *region = NULL, *unused = NULL;
    const int64_t offset = (int64_t)((uintptr_t)first - (uintptr_t)storage->data);
    EnterCriticalSection(&lock);
    if (!secondBytes || second == storage->data)
        region = RbtDsFind(storage->regions, buffer, offset, firstBytes, secondBytes);
    if (!region) hr = has_region(buffer) ? DSERR_INVALIDPARAM : DSERR_INVALIDCALL;
    else {
        struct Region **link = &storage->regions;
        while (*link != region) link = &(*link)->next;
        *link = region->next;
        const int64_t committed = RbtDsSettle(storage, region, firstBytes, secondBytes);
        __atomic_thread_fence(__ATOMIC_RELEASE);
        if (committed) {
            __atomic_fetch_add(&pcmRing.zeroCopyCommits, 1, __ATOMIC_RELEASE);
            __atomic_fetch_add(&pcmRing.doorbell, 1, __ATOMIC_RELEASE);
            // Optional doorbell: wake audio worker if any voice on this shared ring is playing.
            for (const struct Buffer *other = buffers; other; other = other->next) {
                if (other->storage == storage && other->voice.playing) {
                    wake();
                    break;
                }
            }
        }
        if (region == &buffer->region) region->owner = NULL;
        else unused = region;
    }
    LeaveCriticalSection(&lock);
    release(unused);
    return hr;
}

static HRESULT WINAPI playBuffer(Buf *self, DWORD reserved, DWORD priority, DWORD flags)
{
    struct Buffer *buffer = bufferOf(self);
    const BOOL deferred = (buffer->flags & DSBCAPS_LOCDEFER) != 0;
    const DWORD terminate = DSBPLAY_TERMINATEBY_TIME | DSBPLAY_TERMINATEBY_DISTANCE | DSBPLAY_TERMINATEBY_PRIORITY;
    if (reserved || (priority && !deferred) ||
        (flags & ~(DSBPLAY_LOOPING | DSBPLAY_LOCHARDWARE | DSBPLAY_LOCSOFTWARE | terminate)) ||
        (!deferred && (flags & ~(DWORD)DSBPLAY_LOOPING)) ||
        (!buffer->storage && !(flags & DSBPLAY_LOOPING))) return DSERR_INVALIDPARAM;
    if (flags & (DSBPLAY_LOCHARDWARE | terminate)) return DSERR_UNSUPPORTED;
    HRESULT hr = DS_OK;
    EnterCriticalSection(&lock);
    if (!device.level) hr = DSERR_PRIOLEVELNEEDED;
    else if (buffer->lost) hr = DSERR_BUFFERLOST;
    else {
        buffer->voice.looping = (flags & DSBPLAY_LOOPING) != 0;
        buffer->voice.playing = 1;
        wake();
    }
    LeaveCriticalSection(&lock);
    return hr;
}

static HRESULT WINAPI stopBuffer(Buf *self)
{
    EnterCriticalSection(&lock);
    halt(bufferOf(self));
    LeaveCriticalSection(&lock);
    return DS_OK;
}

static HRESULT WINAPI setPosition(Buf *self, DWORD position)
{
    struct Buffer *buffer = bufferOf(self);
    if (!buffer->storage) return DSERR_INVALIDCALL;
    if (position >= buffer->bytes) return DSERR_INVALIDPARAM;
    EnterCriticalSection(&lock);
    RbtDsSeek(&buffer->voice, position / buffer->format.Format.nBlockAlign);
    LeaveCriticalSection(&lock);
    return DS_OK;
}

// As documented, the primary buffer takes the closest format the device has. That is always
// mixFormat, which GetFormat reports.
static HRESULT WINAPI setFormat(Buf *self, const WAVEFORMATEX *format)
{
    if (bufferOf(self)->storage) return DSERR_INVALIDCALL;
    if (!format) return DSERR_INVALIDPARAM;
    EnterCriticalSection(&lock);
    const DWORD level = device.level;
    LeaveCriticalSection(&lock);
    if (level < DSSCL_PRIORITY) return DSERR_PRIOLEVELNEEDED;
    return RbtDsFormat(format) ? DS_OK : DSERR_BADFORMAT;
}

static HRESULT set_gain(struct Buffer *buffer, DWORD control_flag, LONG *field, LONG value)
{
    EnterCriticalSection(&lock);
    const BOOL allowed = (buffer->flags & control_flag) != 0;
    if (allowed) {
        *field = value;
        RbtDsGain(&buffer->voice, buffer->volume, buffer->pan);
    }
    LeaveCriticalSection(&lock);
    return allowed ? DS_OK : DSERR_CONTROLUNAVAIL;
}

static HRESULT WINAPI setVolume(Buf *self, LONG volume)
{
    if (volume < DSBVOLUME_MIN || volume > DSBVOLUME_MAX) return DSERR_INVALIDPARAM;
    return set_gain(bufferOf(self), DSBCAPS_CTRLVOLUME, &bufferOf(self)->volume, volume);
}

static HRESULT WINAPI setPan(Buf *self, LONG pan)
{
    if (pan < DSBPAN_LEFT || pan > DSBPAN_RIGHT) return DSERR_INVALIDPARAM;
    return set_gain(bufferOf(self), DSBCAPS_CTRLPAN, &bufferOf(self)->pan, pan);
}

static HRESULT WINAPI setFrequency(Buf *self, DWORD frequency)
{
    struct Buffer *buffer = bufferOf(self);
    if (!(buffer->flags & DSBCAPS_CTRLFREQUENCY)) return DSERR_CONTROLUNAVAIL;
    if (frequency == DSBFREQUENCY_ORIGINAL) frequency = buffer->format.Format.nSamplesPerSec;
    if (frequency < DSBFREQUENCY_MIN || frequency > DSBFREQUENCY_MAX) return DSERR_INVALIDPARAM;
    EnterCriticalSection(&lock);
    buffer->voice.rate = frequency;
    LeaveCriticalSection(&lock);
    return DS_OK;
}

// The first buffer restored after a loss reopens the stream. Playback does not resume by itself.
static HRESULT WINAPI restoreBuffer(Buf *self)
{
    struct Buffer *buffer = bufferOf(self);
    EnterCriticalSection(&control);
    EnterCriticalSection(&lock);
    const BOOL reopen = buffer->lost && sink.lost;
    LeaveCriticalSection(&lock);
    if (reopen) {
        stop_sink();
        start_sink(); // On failure sink.lost stays set.
    }
    EnterCriticalSection(&lock);
    if (buffer->lost) buffer->lost = sink.lost;
    const BOOL lost = buffer->lost;
    LeaveCriticalSection(&lock);
    LeaveCriticalSection(&control);
    return lost ? DSERR_BUFFERLOST : DS_OK;
}

// DSBCAPS_CTRLFX is never granted, so no buffer has effects.
static HRESULT WINAPI setFX(Buf *, DWORD, DSEFFECTDESC *, DWORD *) { return DSERR_CONTROLUNAVAIL; }
static HRESULT WINAPI acquireResources(Buf *, DWORD, DWORD, DWORD *) { return DSERR_UNSUPPORTED; }
static HRESULT WINAPI getObject(Buf *, REFGUID, DWORD, REFGUID, void **out)
{
    if (!out) return DSERR_INVALIDPARAM;
    *out = NULL;
    return DSERR_OBJECTNOTFOUND;
}

static const IDirectSoundBuffer8Vtbl bufferMethods = {
    .QueryInterface = bufferQuery, .AddRef = bufferAddRef, .Release = bufferRelease,
    .GetCaps = bufferCaps, .GetCurrentPosition = getPosition, .GetFormat = getFormat, .GetVolume = getVolume,
    .GetPan = getPan, .GetFrequency = getFrequency, .GetStatus = getStatus, .Initialize = bufferInitialize,
    .Lock = lockBuffer, .Play = playBuffer, .SetCurrentPosition = setPosition, .SetFormat = setFormat,
    .SetVolume = setVolume, .SetPan = setPan, .SetFrequency = setFrequency, .Stop = stopBuffer,
    .Unlock = unlockBuffer, .Restore = restoreBuffer, .SetFX = setFX, .AcquireResources = acquireResources,
    .GetObjectInPath = getObject,
};

// --- IDirectSoundNotify ---------------------------------------------------------

static struct Buffer *ownerOf(IDirectSoundNotify *self) { return ((struct Notify *)self)->owner; }

static HRESULT WINAPI notifyQuery(IDirectSoundNotify *self, REFIID iid, void **out)
{
    return bufferQuery((Buf *)ownerOf(self), iid, out);
}
static ULONG WINAPI notifyAddRef(IDirectSoundNotify *self) { return bufferAddRef((Buf *)ownerOf(self)); }
static ULONG WINAPI notifyRelease(IDirectSoundNotify *self) { return bufferRelease((Buf *)ownerOf(self)); }

// Replaces all earlier positions at once, even while playing: from then on only the new events are
// signaled. The events still belong to the application.
static HRESULT WINAPI setPositions(IDirectSoundNotify *self, DWORD count, const DSBPOSITIONNOTIFY *positions)
{
    struct Buffer *buffer = ownerOf(self);
    if (count > DSBNOTIFICATIONS_MAX || (count && !positions)) return DSERR_INVALIDPARAM;
    DSBPOSITIONNOTIFY *copy = NULL;
    if (count) {
        copy = allocate(count * sizeof *copy);
        if (!copy) return DSERR_OUTOFMEMORY;
        RbtDsCopy(copy, positions, (int64_t)count * (int64_t)sizeof *copy);
    }
    for (DWORD i = 0; i < count; ++i)
        if (!copy[i].hEventNotify ||
            (copy[i].dwOffset >= buffer->bytes && copy[i].dwOffset != (DWORD)DSBPN_OFFSETSTOP)) {
            release(copy);
            return DSERR_INVALIDPARAM;
        }
    EnterCriticalSection(&lock);
    DSBPOSITIONNOTIFY *old = buffer->positions;
    buffer->positions = copy;
    buffer->positionCount = count;
    LeaveCriticalSection(&lock);
    release(old);
    return DS_OK;
}

static const IDirectSoundNotifyVtbl notifyMethods = {
    .QueryInterface = notifyQuery, .AddRef = notifyAddRef, .Release = notifyRelease,
    .SetNotificationPositions = setPositions,
};

// --- IDirectSound8 --------------------------------------------------------------

static HRESULT WINAPI soundQuery(Sound *self, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!iid) return E_POINTER;
    if (!same(iid, &IID_IUnknown) && !same(iid, &IID_IDirectSound) &&
        !(device.version8 && same(iid, &IID_IDirectSound8))) return E_NOINTERFACE;
    *out = self;
    soundAddRef(self);
    return S_OK;
}

static struct Buffer *new_buffer(const WAVEFORMATEX *format, DWORD flags, DWORD bytes)
{
    struct Buffer *buffer = allocate(sizeof *buffer);
    if (!buffer) return NULL;
    buffer->methods = &bufferMethods;
    buffer->notify = (struct Notify){&notifyMethods, buffer};
    buffer->refs = 1;
    // PCM callers may pass a 16-byte PCMWAVEFORMAT, which has no cbSize. It is 0 then, and for float.
    RbtDsCopy(&buffer->format, format, format->wFormatTag == WAVE_FORMAT_EXTENSIBLE
                                           ? sizeof(WAVEFORMATEXTENSIBLE) : offsetof(WAVEFORMATEX, cbSize));
    buffer->flags = flags;
    buffer->bytes = bytes;
    RbtDsGain(&buffer->voice, 0, 0);
    return buffer;
}

// Lock held.
static void link_buffer(struct Buffer *buffer)
{
    buffer->lost = sink.lost;
    buffer->next = buffers;
    buffers = buffer;
    ++device.refs;
}

// There is one primary buffer; asking again gives another reference. Its flags never change, as they
// are read without the lock, so a later request cannot add any.
static HRESULT create_primary(const DSBUFFERDESC *desc, IDirectSoundBuffer **out)
{
    const DWORD known = DSBCAPS_PRIMARYBUFFER | DSBCAPS_LOCSOFTWARE | DSBCAPS_CTRLVOLUME | DSBCAPS_CTRLPAN |
                        DSBCAPS_STICKYFOCUS | DSBCAPS_GLOBALFOCUS | DSBCAPS_GETCURRENTPOSITION2;
    if ((desc->dwFlags & ~known) || desc->dwBufferBytes || desc->lpwfxFormat) return DSERR_INVALIDPARAM;
    struct Buffer *made = new_buffer(&mixFormat, desc->dwFlags, PrimaryFrames * mixFormat.nBlockAlign);
    if (!made) return DSERR_OUTOFMEMORY;
    HRESULT hr = DS_OK;
    EnterCriticalSection(&lock);
    struct Buffer *buffer = find_primary();
    if (!buffer) {
        buffer = made;
        made = NULL;
        link_buffer(buffer);
    } else if (desc->dwFlags & ~buffer->flags) hr = DSERR_CONTROLUNAVAIL;
    else ++buffer->refs;
    LeaveCriticalSection(&lock);
    release(made);
    if (hr == DS_OK) *out = (IDirectSoundBuffer *)buffer;
    return hr;
}

static HRESULT create_secondary(const DSBUFFERDESC *desc, IDirectSoundBuffer **out)
{
    const DWORD known = DSBCAPS_STATIC | DSBCAPS_LOCSOFTWARE | DSBCAPS_CTRLFREQUENCY | DSBCAPS_CTRLPAN |
                        DSBCAPS_CTRLVOLUME | DSBCAPS_CTRLPOSITIONNOTIFY | DSBCAPS_STICKYFOCUS |
                        DSBCAPS_GLOBALFOCUS | DSBCAPS_GETCURRENTPOSITION2 | DSBCAPS_LOCDEFER;
    const WAVEFORMATEX *format = desc->lpwfxFormat;
    const DWORD bytes = desc->dwBufferBytes;
    if ((desc->dwFlags & ~known) || !format || bytes < DSBSIZE_MIN || bytes > DSBSIZE_MAX ||
        ((desc->dwFlags & DSBCAPS_LOCDEFER) && (desc->dwFlags & DSBCAPS_LOCSOFTWARE))) return DSERR_INVALIDPARAM;
    if (!RbtDsFormat(format)) return DSERR_BADFORMAT;
    if (bytes % format->nBlockAlign) return DSERR_INVALIDPARAM;

    struct Buffer *buffer = new_buffer(format, desc->dwFlags, bytes);
    struct Storage *storage = buffer ? allocate(sizeof *storage + (size_t)bytes) : NULL;
    if (!storage) {
        release(buffer);
        return DSERR_OUTOFMEMORY;
    }
    storage->refs = 1;
    storage->ringSize = bytes;
    if (format->wBitsPerSample == 8) // Silence, directly in the shared PCM ring
        for (DWORD i = 0; i < bytes; ++i) storage->data[i] = 0x80;
    buffer->storage = storage;
    struct Voice *voice = &buffer->voice;
    voice->data = storage->data;
    voice->frames = bytes / format->nBlockAlign;
    voice->align = format->nBlockAlign;
    voice->channels = format->nChannels;
    voice->bits = format->wBitsPerSample;
    voice->rate = format->nSamplesPerSec;
    RbtDsSeek(voice, 0);
    EnterCriticalSection(&lock);
    link_buffer(buffer);
    LeaveCriticalSection(&lock);
    *out = (IDirectSoundBuffer *)buffer;
    return DS_OK;
}

static HRESULT WINAPI createBuffer(Sound *, const DSBUFFERDESC *desc, IDirectSoundBuffer **out, IUnknown *outer)
{
    if (!out) return DSERR_INVALIDPARAM;
    *out = NULL;
    if (outer) return DSERR_NOAGGREGATION;
    if (!desc || (desc->dwSize != sizeof(DSBUFFERDESC) && desc->dwSize != sizeof(DSBUFFERDESC1)) || desc->dwReserved)
        return DSERR_INVALIDPARAM;
    if (desc->dwFlags & (DSBCAPS_CTRL3D | DSBCAPS_CTRLFX)) return DSERR_CONTROLUNAVAIL;
    if (desc->dwFlags & DSBCAPS_LOCHARDWARE) return DSERR_UNSUPPORTED;
    static const GUID none = {0};
    if (desc->dwSize == sizeof(DSBUFFERDESC) && !same(&desc->guid3DAlgorithm, &none)) return DSERR_INVALIDPARAM;
    return desc->dwFlags & DSBCAPS_PRIMARYBUFFER ? create_primary(desc, out) : create_secondary(desc, out);
}

static HRESULT WINAPI duplicateBuffer(Sound *, IDirectSoundBuffer *original, IDirectSoundBuffer **out)
{
    if (!out) return DSERR_INVALIDPARAM;
    *out = NULL;
    if (!original) return DSERR_INVALIDPARAM;
    struct Buffer *copy = new_buffer(&mixFormat, 0, 0);
    if (!copy) return DSERR_OUTOFMEMORY;
    HRESULT hr = DS_OK;
    EnterCriticalSection(&lock);
    const struct Buffer *source = buffers;
    while (source && source != (const struct Buffer *)original) source = source->next;
    if (!source) hr = DSERR_INVALIDPARAM;
    else if (!source->storage) hr = DSERR_INVALIDCALL;
    else {
        copy->storage = source->storage;
        ++copy->storage->refs;
        copy->format = source->format;
        copy->flags = source->flags;
        copy->bytes = source->bytes;
        copy->volume = source->volume;
        copy->pan = source->pan;
        RbtDsCopy(&copy->voice, &source->voice, sizeof copy->voice);
        copy->voice.playing = copy->voice.looping = 0;
        RbtDsSeek(&copy->voice, 0);
        link_buffer(copy);
    }
    LeaveCriticalSection(&lock);
    if (hr != DS_OK) release(copy);
    else *out = (IDirectSoundBuffer *)copy;
    return hr;
}

static HRESULT WINAPI soundCaps(Sound *, DSCAPS *caps)
{
    if (!caps || caps->dwSize < sizeof *caps) return DSERR_INVALIDPARAM;
    const DWORD size = caps->dwSize;
    clear(caps, sizeof *caps); // No hardware buffers or memory
    caps->dwSize = size;
    caps->dwFlags = DSCAPS_PRIMARYSTEREO | DSCAPS_PRIMARY16BIT | DSCAPS_CONTINUOUSRATE | DSCAPS_EMULDRIVER |
                    DSCAPS_SECONDARYMONO | DSCAPS_SECONDARYSTEREO | DSCAPS_SECONDARY8BIT | DSCAPS_SECONDARY16BIT;
    caps->dwMinSecondarySampleRate = DSBFREQUENCY_MIN;
    caps->dwMaxSecondarySampleRate = DSBFREQUENCY_MAX;
    caps->dwPrimaryBuffers = 1;
    return DS_OK;
}

// As in DirectX 8 and later, DSSCL_EXCLUSIVE is the same as DSSCL_PRIORITY.
static HRESULT WINAPI setLevel(Sound *, HWND window, DWORD level)
{
    if (!window || level < DSSCL_NORMAL || level > DSSCL_WRITEPRIMARY) return DSERR_INVALIDPARAM;
    if (level == DSSCL_WRITEPRIMARY) return DSERR_UNSUPPORTED;
    EnterCriticalSection(&lock);
    device.level = level == DSSCL_EXCLUSIVE ? DSSCL_PRIORITY : level;
    LeaveCriticalSection(&lock);
    return DS_OK;
}

// There is no hardware memory to compact.
static HRESULT WINAPI compact(Sound *)
{
    EnterCriticalSection(&lock);
    const DWORD level = device.level;
    LeaveCriticalSection(&lock);
    return level < DSSCL_PRIORITY ? DSERR_PRIOLEVELNEEDED : DS_OK;
}

static HRESULT WINAPI getSpeakers(Sound *, DWORD *out)
{
    if (!out) return DSERR_INVALIDPARAM;
    *out = DSSPEAKER_STEREO;
    return DS_OK;
}

static HRESULT WINAPI setSpeakers(Sound *, DWORD config)
{
    return config == DSSPEAKER_STEREO ? DS_OK : DSERR_UNSUPPORTED;
}

static HRESULT WINAPI soundInitialize(Sound *, const GUID *) { return DSERR_ALREADYINITIALIZED; }

static HRESULT WINAPI verify(Sound *, DWORD *out)
{
    if (!out) return DSERR_INVALIDPARAM;
    *out = DS_UNCERTIFIED;
    return DS_OK;
}

static const IDirectSound8Vtbl soundMethods = {
    .QueryInterface = soundQuery, .AddRef = soundAddRef, .Release = soundRelease,
    .CreateSoundBuffer = createBuffer, .GetCaps = soundCaps, .DuplicateSoundBuffer = duplicateBuffer,
    .SetCooperativeLevel = setLevel, .Compact = compact, .GetSpeakerConfig = getSpeakers,
    .SetSpeakerConfig = setSpeakers, .Initialize = soundInitialize, .VerifyCertification = verify,
};

// --- exports --------------------------------------------------------------------

// winmm's only device, number 0, which is also what WAVE_MAPPER opens. Applications may store this
// GUID, so it must never change.
static const GUID waveDevice = {0x5c1f7e0a, 0x93b4, 0x4d62, {0xa8, 0x1e, 0x3f, 0x70, 0xc9, 0x52, 0xd6, 0x0b}};

// The default device, then the actual one; neither if winmm has none, which is no error. The
// callback gets a GUID that it may write to, and may itself create a device.
HRESULT WINAPI DirectSoundEnumerateA(LPDSENUMCALLBACKA callback, void *context)
{
    if (!callback) return DSERR_INVALIDPARAM;
    WAVEOUTCAPSA caps;
    if (waveOutGetDevCapsA(0, &caps, sizeof caps) != MMSYSERR_NOERROR) return DS_OK;
    GUID guid = waveDevice;
    if (callback(NULL, "Primary Sound Driver", "", context)) callback(&guid, caps.szPname, "winmm.dll", context);
    return DS_OK;
}

HRESULT WINAPI DirectSoundEnumerateW(LPDSENUMCALLBACKW callback, void *context)
{
    if (!callback) return DSERR_INVALIDPARAM;
    WAVEOUTCAPSW caps;
    if (waveOutGetDevCapsW(0, &caps, sizeof caps) != MMSYSERR_NOERROR) return DS_OK;
    WCHAR name[MAXPNAMELEN]; // Aligned, unlike a member of the packed WAVEOUTCAPSW.
    RbtDsCopy(name, caps.szPname, sizeof name);
    GUID guid = waveDevice;
    if (callback(NULL, L"Primary Sound Driver", L"", context)) callback(&guid, name, L"winmm.dll", context);
    return DS_OK;
}

// One device object per process. It has the stream open for as long as it lives.
static HRESULT create_device(const GUID *guid, Sound **out, IUnknown *outer, BOOL version8)
{
    if (!out) return DSERR_INVALIDPARAM;
    *out = NULL;
    if (outer) return DSERR_NOAGGREGATION;
    static const GUID none = {0}; // GUID_NULL also means the default device.
    if (guid && !same(guid, &none) && !same(guid, &DSDEVID_DefaultPlayback) &&
        !same(guid, &DSDEVID_DefaultVoicePlayback) && !same(guid, &waveDevice)) return DSERR_NODRIVER;
    EnterCriticalSection(&control);
    HRESULT hr = DSERR_ALLOCATED;
    if (!device.live) hr = start_sink();
    if (hr == DS_OK) {
        device.methods = &soundMethods;
        device.refs = 1;
        device.level = 0;
        device.version8 = version8;
        device.live = TRUE;
        sink.consumed = 0;
        *out = (Sound *)&device;
    }
    LeaveCriticalSection(&control);
    return hr;
}

HRESULT WINAPI DirectSoundCreate8(const GUID *guid, IDirectSound8 **out, IUnknown *outer)
{
    return create_device(guid, out, outer, TRUE);
}

// IDirectSound is a prefix of IDirectSound8.
HRESULT WINAPI DirectSoundCreate(const GUID *guid, IDirectSound **out, IUnknown *outer)
{
    return create_device(guid, (Sound **)out, outer, FALSE);
}

BOOL WINAPI DllMain(HINSTANCE, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) {
        InitializeCriticalSection(&control);
        InitializeCriticalSection(&lock);
    } else if (reason == DLL_PROCESS_DETACH && !terminating) {
        DeleteCriticalSection(&lock); // A worker would have kept the DLL loaded.
        DeleteCriticalSection(&control);
    }
    return TRUE;
}
