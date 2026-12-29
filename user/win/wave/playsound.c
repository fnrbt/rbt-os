// winmm.dll: PlaySoundW, a client of waveOut in winmm.c like any application.
//
// A sound is read, checked and converted into memory of its own before it touches the player, so a
// request that cannot be played leaves the current sound alone. It then waits for the sound it replaces
// to close its stream, since a process has only one, and opens its own. If the application has a stream
// open, that fails, and so does the call: nothing here uses a wave handle that it did not open.
//
// There is no alias database. SND_ALIAS and other sources besides files and memory fail; their names are
// never tried as files. Neither is a name without a source flag, because it could be an alias.
//
// This is a separate file, with its own lock and entry point, because other tests link winmm.c alone.
#define WIN32_LEAN_AND_MEAN
#define _WINMM_ // This is WINMM itself: the SDK must not declare waveOut as imported.
#include <stdint.h>
#include <windows.h>
#include <mmsystem.h>

enum {
    MaxImage = 32 << 20, // Bytes of a RIFF image, in a file or in memory.
    MaxPcm = 128 << 20,  // Bytes after conversion.
    MaxPath = 260,       // Including the terminator.
    FrameBytes = 4,      // Always converted to 16-bit stereo.
    MinRate = 4000, MaxRate = 48000,
    CheckMs = 100,       // How often to look for a lost device, which signals nothing.
    TagRiff = 0x46464952, TagWave = 0x45564157, TagFormat = 0x20746d66, TagData = 0x61746164,
};

BOOL WINAPI WinmmMain(HINSTANCE, DWORD, LPVOID); // timer.c

struct Sound {
    void *memory;    // The allocation that holds the samples: converted ones, or a whole file.
    const BYTE *pcm; // The samples in it, aligned to a frame.
    DWORD bytes, rate;
    BOOL loop;
    HANDLE wake;    // Signaled by waveOut for each header, and by cancellation.
    HMODULE module; // Keeps the DLL loaded for the thread of an asynchronous sound.
    HWAVEOUT wave;
    _Alignas(8) WAVEHDR headers[2]; // A loop alternates between them, so that one is always queued.
    DWORD ticket;
    BOOL cancelled; // Guarded by the lock.
};

// The lock is never held while calling waveOut, reading a file or waiting.
static CRITICAL_SECTION lock;
static struct {
    struct Sound *current; // From before its stream is opened until after it is closed.
    DWORD newest;          // Ticket of the latest request, which supersedes all before it.
    DWORD waiting;         // Requests waiting for the current sound to end.
} player;

// --- RIFF -------------------------------------------------------------------

struct Pcm {
    const BYTE *data;
    DWORD bytes, rate, channels, bits, align;
};

static DWORD read16(const BYTE *at)
{
    return at[0] | (DWORD)at[1] << 8;
}

static DWORD read32(const BYTE *at)
{
    return read16(at) | read16(at + 2) << 16;
}

static BOOL parse_format(const BYTE *chunk, DWORD bytes, struct Pcm *pcm)
{
    if (bytes < 16) return FALSE;
    DWORD tag = read16(chunk);
    pcm->channels = read16(chunk + 2);
    pcm->rate = read32(chunk + 4);
    DWORD average = read32(chunk + 8);
    pcm->align = read16(chunk + 12);
    pcm->bits = read16(chunk + 14);
    DWORD extra = 0; // Bytes declared to follow the 18 of a WAVEFORMATEX. Plain PCM may end before this field.
    if (bytes > 16) {
        if (bytes < 18) return FALSE;
        extra = read16(chunk + 16);
        if (extra > bytes - 18) return FALSE;
    }
    if (tag == 0xfffe) { // WAVE_FORMAT_EXTENSIBLE: all bits valid, and the subformat's GUID is PCM's.
        if (extra < 22 || read16(chunk + 18) != pcm->bits) return FALSE;
        DWORD speakers = read32(chunk + 20); // None given, front center, or front left and right.
        if (speakers && speakers != (pcm->channels == 1 ? 0x4u : 0x3u)) return FALSE;
        if (read32(chunk + 24) != 0x00000001 || read32(chunk + 28) != 0x00100000 ||
            read32(chunk + 32) != 0xaa000080 || read32(chunk + 36) != 0x719b3800) return FALSE;
    } else if (tag != WAVE_FORMAT_PCM) {
        return FALSE;
    }
    return (pcm->channels == 1 || pcm->channels == 2) && (pcm->bits == 8 || pcm->bits == 16) &&
           pcm->rate >= MinRate && pcm->rate <= MaxRate &&
           pcm->align == pcm->channels * pcm->bits / 8 && average == pcm->rate * pcm->align;
}

// Find the samples in an image of at most MaxImage bytes. Every size is read once and must fit in what
// contains it. Chunks after the samples are not looked at.
static BOOL parse(const BYTE *image, DWORD bytes, struct Pcm *pcm)
{
    if (bytes < 12 || read32(image) != TagRiff || read32(image + 8) != TagWave) return FALSE;
    DWORD body = read32(image + 4);
    if (body < 4 || body > bytes - 8) return FALSE;

    BOOL formatted = FALSE;
    DWORD at = 12, end = body + 8;
    while (end - at >= 8) {
        DWORD tag = read32(image + at), length = read32(image + at + 4);
        at += 8;
        if (length > end - at) return FALSE;
        if (tag == TagFormat) {
            if (formatted || !parse_format(image + at, length, pcm)) return FALSE;
            formatted = TRUE;
        } else if (tag == TagData) {
            if (!formatted || !length || length % pcm->align) return FALSE;
            pcm->data = image + at;
            pcm->bytes = length;
            return TRUE;
        }
        at += length;
        if (length % 2 && at < end) ++at; // Some writers omit the padding of the last chunk.
    }
    return FALSE;
}

// --- conversion -------------------------------------------------------------

static int32_t sample(const struct Pcm *pcm, DWORD frame, DWORD channel)
{
    const BYTE *at = pcm->data + (size_t)frame * pcm->align;
    if (pcm->channels == 2) at += channel * (pcm->bits / 8);
    return pcm->bits == 8 ? (at[0] - 128) * 256 : (int16_t)read16(at);
}

// Set the samples of the sound. Rates waveOut does not take are raised by linear interpolation. `owned` is
// the heap block containing the input, or NULL if that is the caller's. If its samples can be played in
// place, the sound takes the block over as sound->memory; otherwise it gets a new one.
static BOOL convert(struct Sound *sound, const struct Pcm *pcm, void *owned)
{
    DWORD rate = 44100 % pcm->rate ? 48000 : 44100;
    DWORD frames = pcm->bytes / pcm->align;
    uint64_t once = ((uint64_t)frames * rate + pcm->rate - 1) / pcm->rate;
    uint64_t total = once;
    // Repeat a short loop up to a quarter second, or its headers would run out between wakeups.
    if (sound->loop && once < rate / 4) total *= (rate / 4 + once - 1) / once;
    if (total > MaxPcm / FrameBytes) return FALSE;

    sound->bytes = (DWORD)total * FrameBytes;
    sound->rate = rate;
    const BOOL exact = pcm->rate == rate;
    if (owned && exact && total == once && pcm->channels == 2 && pcm->bits == 16 &&
        (uintptr_t)pcm->data % FrameBytes == 0) {
        sound->memory = owned;
        sound->pcm = pcm->data;
        return TRUE;
    }

    uint32_t *out = HeapAlloc(GetProcessHeap(), 0, (SIZE_T)total * FrameBytes);
    if (!out) return FALSE;
    if (exact) {
        for (DWORD i = 0; i < frames; ++i)
            out[i] = (uint16_t)sample(pcm, i, 0) | (uint32_t)(uint16_t)sample(pcm, i, 1) << 16;
    } else for (uint64_t i = 0; i < once; ++i) {
        uint64_t position = i * pcm->rate;
        DWORD frame = (DWORD)(position / rate), next = frame + 1;
        int64_t fraction = (int64_t)(position % rate);
        if (next == frames) next = sound->loop ? 0 : frame;
        uint32_t both = 0;
        for (DWORD channel = 0; channel < 2; ++channel) {
            int32_t from = sample(pcm, frame, channel);
            int32_t value = from + (int32_t)((sample(pcm, next, channel) - from) * fraction / (int64_t)rate);
            both |= (uint32_t)(uint16_t)value << (channel * 16);
        }
        out[i] = both;
    }
    for (uint64_t i = once; i < total; ++i) out[i] = out[i - once];
    sound->memory = out;
    sound->pcm = (const BYTE *)out;
    return TRUE;
}

// --- sources ----------------------------------------------------------------

static BOOL load_memory(struct Sound *sound, const BYTE *image)
{
    struct Pcm pcm;
    if (read32(image) != TagRiff) return FALSE;
    DWORD body = read32(image + 4); // The caller vouches that this much is readable.
    return body <= MaxImage - 8 && parse(image, body + 8, &pcm) && convert(sound, &pcm, NULL);
}

static BOOL is_slash(WCHAR c)
{
    return c == '\\' || c == '/';
}

// Whether Win32 would open a device for this path component, whatever its directory and extension.
static BOOL is_device_name(LPCWSTR name, DWORD length)
{
    static const char devices[][8] = {"CON", "PRN", "AUX", "NUL", "COM#", "LPT#", "CONIN$", "CONOUT$"};
    DWORD base = 0;
    while (base < length && name[base] != '.') ++base;
    while (base && name[base - 1] == ' ') --base;
    for (DWORD device = 0; device < sizeof(devices) / sizeof(*devices); ++device) {
        const char *expected = devices[device];
        DWORD i = 0;
        for (; i < base && expected[i]; ++i) {
            WCHAR c = name[i];
            if (c >= 'a' && c <= 'z') c = (WCHAR)(c - 'a' + 'A');
            // Win32 also takes superscript 1, 2 and 3 for port numbers.
            BOOL digit = (c >= '0' && c <= '9') || c == 0xb9 || c == 0xb2 || c == 0xb3;
            if (expected[i] == '#' ? !digit : c != (WCHAR)expected[i]) break;
        }
        if (i == base && !expected[i]) return TRUE;
    }
    return FALSE;
}

// Accept only a path to a file on a drive: no UNC or device namespace, stream, wildcard or DOS device.
static BOOL is_file_path(LPCWSTR path)
{
    DWORD length = 0;
    while (length < MaxPath && path[length]) ++length;
    if (!length || length == MaxPath) return FALSE;
    if (is_slash(path[0]) && is_slash(path[1])) return FALSE;

    BOOL letter = (path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z');
    DWORD start = letter && path[1] == ':' ? 2 : 0;
    while (start < length) {
        DWORD end = start;
        for (; end < length && !is_slash(path[end]); ++end) {
            WCHAR c = path[end];
            if (c < ' ' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                return FALSE;
        }
        if (is_device_name(path + start, end - start)) return FALSE;
        start = end + 1;
    }
    return TRUE;
}

static BOOL read_all(HANDLE file, BYTE *target, DWORD bytes)
{
    while (bytes) {
        DWORD count = 0;
        if (!ReadFile(file, target, bytes, &count, NULL) || !count || count > bytes) return FALSE;
        target += count;
        bytes -= count;
    }
    return TRUE;
}

static BOOL load_file(struct Sound *sound, LPCWSTR path)
{
    if (!is_file_path(path)) return FALSE;
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (file == INVALID_HANDLE_VALUE) return FALSE;

    BOOL loaded = FALSE;
    DWORD high = 0, bytes = GetFileSize(file, &high); // Failure returns more than MaxImage.
    if (!high && bytes >= 12 && bytes <= MaxImage) {
        BYTE *image = HeapAlloc(GetProcessHeap(), 0, bytes);
        if (image) {
            struct Pcm pcm;
            loaded = read_all(file, image, bytes) && parse(image, bytes, &pcm) &&
                     convert(sound, &pcm, image);
            if (sound->memory != image) HeapFree(GetProcessHeap(), 0, image);
        }
    }
    CloseHandle(file);
    return loaded;
}

// --- player -----------------------------------------------------------------

static void destroy(struct Sound *sound)
{
    if (sound->wake) CloseHandle(sound->wake);
    if (sound->module) FreeLibrary(sound->module); // Not the last reference: our caller has one.
    if (sound->memory) HeapFree(GetProcessHeap(), 0, sound->memory);
    HeapFree(GetProcessHeap(), 0, sound);
}

// Lock held.
static void cancel(struct Sound *sound)
{
    sound->cancelled = TRUE;
    SetEvent(sound->wake);
}

// End the current sound and wait until its stream is closed. Then make `sound` current, unless a later
// request came meanwhile. With NULL, only stop: this supersedes the requests still waiting, too.
// Returns whether this request was the latest. With `yield`, it instead gives way to any other sound.
static BOOL take_over(struct Sound *sound, BOOL yield)
{
    EnterCriticalSection(&lock);
    if (yield && (player.current || player.waiting)) {
        LeaveCriticalSection(&lock);
        return FALSE;
    }
    DWORD ticket = ++player.newest;
    if (player.current) cancel(player.current);
    ++player.waiting;
    // A current sound with a later ticket is not ours to wait for.
    while (player.current && (int32_t)(player.current->ticket - ticket) < 0) {
        LeaveCriticalSection(&lock);
        Sleep(1);
        EnterCriticalSection(&lock);
    }
    --player.waiting;
    BOOL latest = player.newest == ticket; // If so, there is no current sound.
    if (latest && sound) {
        sound->ticket = ticket;
        player.current = sound;
    }
    LeaveCriticalSection(&lock);
    return latest;
}

// The functions below are for the owner of the current sound: its caller, or once started, its thread.

// Let the next request proceed, and free the sound. Its stream is closed.
static void leave(struct Sound *sound)
{
    EnterCriticalSection(&lock);
    player.current = NULL; // From here on, nobody else can cancel it.
    LeaveCriticalSection(&lock);
    destroy(sound);
}

static BOOL queue(struct Sound *sound, WAVEHDR *header)
{
    return waveOutPrepareHeader(sound->wave, header, sizeof(*header)) == MMSYSERR_NOERROR &&
           waveOutWrite(sound->wave, header, sizeof(*header)) == MMSYSERR_NOERROR;
}

static BOOL start(struct Sound *sound)
{
    const WAVEFORMATEX format = {
        .wFormatTag = WAVE_FORMAT_PCM, .nChannels = 2, .nSamplesPerSec = sound->rate,
        .nAvgBytesPerSec = sound->rate * FrameBytes, .nBlockAlign = FrameBytes, .wBitsPerSample = 16,
    };
    if (waveOutOpen(&sound->wave, WAVE_MAPPER, &format, (DWORD_PTR)sound->wake, 0, CALLBACK_EVENT) !=
        MMSYSERR_NOERROR) return FALSE;
    for (int i = 0; i < (sound->loop ? 2 : 1); ++i) {
        sound->headers[i].lpData = (char *)sound->pcm;
        sound->headers[i].dwBufferLength = sound->bytes;
        if (!queue(sound, &sound->headers[i])) {
            waveOutReset(sound->wave);
            waveOutClose(sound->wave);
            return FALSE;
        }
    }
    return TRUE;
}

// Returns whether the device has consumed the whole sound. A loop only ends early.
static BOOL await_end(struct Sound *sound)
{
    int oldest = 0;
    for (;;) {
        EnterCriticalSection(&lock);
        BOOL cancelled = sound->cancelled;
        LeaveCriticalSection(&lock);
        if (cancelled) return FALSE;

        // This fails while the header is queued. It leaves the queue only by being played: nothing has
        // reset the stream yet, and a lost one keeps its headers.
        WAVEHDR *header = &sound->headers[oldest];
        if (waveOutUnprepareHeader(sound->wave, header, sizeof(*header)) == MMSYSERR_NOERROR) {
            if (!sound->loop) return TRUE;
            if (!queue(sound, header)) return FALSE;
            oldest ^= 1;
            continue;
        }
        MMTIME position = {.wType = TIME_SAMPLES};
        if (waveOutGetPosition(sound->wave, &position, sizeof(position)) != MMSYSERR_NOERROR) return FALSE;
        // It fails only if the application closed a handle that is not its own. Do not spin then.
        if (WaitForSingleObject(sound->wake, CheckMs) == WAIT_FAILED) Sleep(1);
    }
}

// Play a started sound to its end, close its stream and free it.
static BOOL finish(struct Sound *sound)
{
    BOOL played = await_end(sound);
    if (!played) waveOutReset(sound->wave); // Gives the headers back even if the device is lost.
    waveOutClose(sound->wave);              // Not before this returns may the event and samples go.
    leave(sound);
    return played;
}

static DWORD WINAPI play_thread(LPVOID argument)
{
    struct Sound *sound = argument;
    HMODULE module = sound->module;
    sound->module = NULL;
    finish(sound);
    FreeLibraryAndExitThread(module, 0);
    return 0;
}

// --- entries ----------------------------------------------------------------

// Create a sound that needs nothing more but the device.
static struct Sound *load(LPCWSTR name, DWORD source, DWORD flags)
{
    struct Sound *sound = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(*sound));
    if (!sound) return NULL;
    sound->loop = !!(flags & SND_LOOP);
    BOOL loaded = source == SND_MEMORY ? load_memory(sound, (const BYTE *)name) : load_file(sound, name);
    if (!loaded) goto fail;
    sound->wake = CreateEventW(NULL, FALSE, FALSE, NULL);
    if (!sound->wake) goto fail;
    if ((flags & SND_ASYNC) &&
        !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)play_thread, &sound->module)) {
        sound->module = NULL;
        goto fail;
    }
    return sound;

fail:
    destroy(sound);
    return NULL;
}

// Without SND_ASYNC, returns TRUE once the device has consumed the whole sound, and FALSE if another
// request ended it before. With it, returns TRUE once the device is open and the sound is queued.
// SND_NODEFAULT makes no difference, as no default sound is configured. The module is only for
// resources. Must not be called from DllMain, which would keep the player's threads from ending.
BOOL WINAPI PlaySoundW(LPCWSTR name, HMODULE resources, DWORD flags)
{
    (void)resources;
    const DWORD options = SND_ASYNC | SND_NODEFAULT | SND_LOOP | SND_NOSTOP | SND_NOWAIT;
    const BOOL yield = !!(flags & SND_NOSTOP);
    if (!name) {
        if (yield) return take_over(NULL, TRUE);
        take_over(NULL, FALSE);
        return TRUE; // What was playing has ended, even if a later request has begun another.
    }

    DWORD source = flags & ~options;
    if (source != SND_FILENAME && source != SND_MEMORY) return FALSE;
    if ((flags & SND_LOOP) && !(flags & SND_ASYNC)) return FALSE;
    if (IS_INTRESOURCE(name)) return FALSE; // An integer, not a pointer.
    if (yield) { // Do not load in vain. take_over decides, as this may change meanwhile.
        EnterCriticalSection(&lock);
        BOOL busy = player.current || player.waiting;
        LeaveCriticalSection(&lock);
        if (busy) return FALSE;
    }
    struct Sound *sound = load(name, source, flags);
    if (!sound) return FALSE;
    if (!take_over(sound, yield)) {
        destroy(sound);
        return FALSE;
    }
    if (!start(sound)) {
        leave(sound);
        return FALSE;
    }
    if (!(flags & SND_ASYNC)) return finish(sound);

    HANDLE thread = CreateThread(NULL, 0, play_thread, sound, 0, NULL);
    if (thread) {
        CloseHandle(thread); // Nobody joins it; its module reference keeps this code loaded.
        return TRUE;
    }
    EnterCriticalSection(&lock);
    cancel(sound);
    LeaveCriticalSection(&lock);
    finish(sound);
    return FALSE;
}

// The DLL's entry point.
BOOL WINAPI PlaySoundMain(HINSTANCE instance, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) InitializeCriticalSection(&lock);
    BOOL result = WinmmMain(instance, reason, terminating);
    // An asynchronous sound would have kept the DLL loaded, so there is none to wait for here.
    if (reason == DLL_PROCESS_DETACH && !terminating) DeleteCriticalSection(&lock);
    return result;
}
