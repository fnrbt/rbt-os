// A PlaySoundW application, run by playsound.sh as
//   playsound.exe builtin   Wine's own winmm.dll
//   playsound.exe native    rbt_winmm.dll: a copy of the built DLL, on a system without \\.\RbtWave
//   playsound.exe sink      rbt_winmm_sink.dll: the same sources over playsound_device.c
//
// All share the checks in test_common, whose results do not depend on an audio device. Wine's own DLL
// must also play synchronously, over the muted endpoint that playsound.sh provides: without one, the
// test fails. Only the sink shows what is played: a 48 kHz sound must arrive byte for byte.
//
// Every wait is for a condition, and is bounded. The only fixed time is Grace, for which something
// must *not* happen: a slow machine cannot make a correct DLL fail there.
#include <stddef.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>
#include "playsound.h"

enum {
    Patience = 20000, Grace = 50,
    LongBytes = 80000, ShortBytes = 13332, LoopBytes = 6000, // Whole frames, but no whole periods.
    MaxImage = LongBytes + 256,
    File = SND_FILENAME | SND_NODEFAULT, Memory = SND_MEMORY | SND_NODEFAULT,
    ShellAlias = SND_ALIAS | SND_APPLICATION | SND_NOSTOP | SND_NODEFAULT | SND_ASYNC, // As shell32 calls it.
};
_Static_assert(ShellAlias == 0x10093 && (File | SND_ASYNC) == 0x20003, "flags that applications pass");

static void fail(int line, const char *what)
{
    printf("playsound.c:%d: failed: %s\n", line, what);
    fflush(stdout);
    TerminateProcess(GetCurrentProcess(), 1); // Whatever the DLL's threads are doing.
}

#define CHECK(condition) do { if (!(condition)) fail(__LINE__, #condition); } while (0)
#define EVENTUALLY(condition) do { \
    const ULONGLONG start_ = GetTickCount64(); \
    while (!(condition)) { \
        if (GetTickCount64() - start_ > Patience) fail(__LINE__, "timeout: " #condition); \
        Sleep(1); \
    } \
} while (0)

// --- the DLL ----------------------------------------------------------------

// The types are the SDK's. playsound.sh exports the same names from the sink.
#define FUNCTIONS(X) \
    X(PlaySoundW) X(timeGetTime) X(timeKillEvent) X(timeSetEvent) X(waveOutClose) X(waveOutGetNumDevs) \
    X(waveOutOpen) X(waveOutPrepareHeader) X(waveOutUnprepareHeader) X(waveOutWrite)
#define MEMBER(name) __typeof__(&name) name;
static struct { FUNCTIONS(MEMBER) } api;

static HMODULE load(const WCHAR *name, BOOL builtin)
{
    WCHAR expected[MAX_PATH + 32], actual[MAX_PATH];
    if (builtin) CHECK(GetSystemDirectoryW(expected, MAX_PATH));
    else {
        CHECK(GetModuleFileNameW(NULL, expected, MAX_PATH));
        WCHAR *slash = wcsrchr(expected, L'\\');
        CHECK(slash);
        *slash = 0;
    }
    lstrcatW(expected, L"\\");
    lstrcatW(expected, name);
    CHECK(!GetModuleHandleW(L"winmm.dll") && !GetModuleHandleW(name));
    const HMODULE module = LoadLibraryW(expected);
    if (!module) printf("%ls: error %lu\n", expected, (unsigned long)GetLastError());
    CHECK(module);
    CHECK(GetModuleFileNameW(module, actual, MAX_PATH));
    CHECK(!lstrcmpiW(actual, expected));
    // Wine marks its own DLLs after the DOS header.
    static const char mark[] = "Wine builtin DLL";
    const BOOL marked = !memcmp((const char *)module + sizeof(IMAGE_DOS_HEADER), mark, sizeof(mark));
    CHECK(marked == builtin);
    CHECK(builtin || !GetModuleHandleW(L"winmm.dll")); // Ours does not pass calls on to Wine's.
    printf("mapped %ls (%s)\n", actual, marked ? "Wine built-in" : "native");
#define RESOLVE(name) \
    api.name = (__typeof__(api.name))(void (*)(void))GetProcAddress(module, #name); \
    CHECK(api.name);
    FUNCTIONS(RESOLVE)
    return module;
}

// PlaySoundW on its own thread, so that a call that never returns is reported.
struct Call {
    const void *sound;
    DWORD flags;
    BOOL result;
    HANDLE thread;
};

static DWORD WINAPI call_thread(LPVOID argument)
{
    struct Call *call = argument;
    call->result = api.PlaySoundW(call->sound, NULL, call->flags);
    return 0;
}

static void begin(struct Call *call, const void *sound, DWORD flags)
{
    *call = (struct Call){.sound = sound, .flags = flags};
    call->thread = CreateThread(NULL, 0, call_thread, call, 0, NULL);
    CHECK(call->thread);
}

static BOOL finish(struct Call *call)
{
    CHECK(WaitForSingleObject(call->thread, Patience) == WAIT_OBJECT_0);
    CloseHandle(call->thread);
    return call->result;
}

static BOOL play(const void *sound, DWORD flags)
{
    struct Call call;
    begin(&call, sound, flags);
    return finish(&call);
}

static BOOL stop(void) { return play(NULL, 0); }

// --- sounds -----------------------------------------------------------------

struct Image {
    DWORD size;
    BYTE bytes[MaxImage];
};

static BYTE longPcm[LongBytes], shortPcm[ShortBytes], loopPcm[LoopBytes];
static struct Image image; // Scratch
static WCHAR first[MAX_PATH], second[MAX_PATH], missing[MAX_PATH];

static void make_noise(BYTE *pcm, DWORD bytes, DWORD state)
{
    for (DWORD i = 0; i < bytes; ++i) {
        state = state * 1664525 + 1013904223;
        pcm[i] = (BYTE)(state >> 24);
    }
}

static void put(const void *data, DWORD bytes)
{
    CHECK(image.size + bytes <= MaxImage);
    memcpy(image.bytes + image.size, data, bytes);
    image.size += bytes;
}

static void put_chunk(const char *id, const void *data, DWORD bytes)
{
    put(id, 4);
    put(&bytes, 4);
    put(data, bytes);
    if (bytes % 2) put("", 1);
}

// 48 kHz stereo. The plain form has the canonical 44-byte header, which other tests patch by offset.
static void make_image(const BYTE *pcm, DWORD bytes, BOOL odd)
{
    const WAVEFORMATEX format = {WAVE_FORMAT_PCM, 2, 48000, 192000, 4, 16, 0};
    image.size = 0;
    put("RIFF\0\0\0\0WAVE", 12);
    if (odd) put_chunk("LIST", "abc", 3);
    put_chunk("fmt ", &format, odd ? 18 : 16);
    if (odd) put_chunk("junk", "data\4", 5);
    put_chunk("data", pcm, bytes);
    if (odd) put_chunk("note", "x", 1);
    const DWORD size = image.size - 8;
    memcpy(image.bytes + 4, &size, 4);
}

// Any format, given as the bytes of its chunk.
static void make_wave(const void *format, DWORD formatBytes, const BYTE *pcm, DWORD bytes)
{
    image.size = 0;
    put("RIFF\0\0\0\0WAVE", 12);
    put_chunk("fmt ", format, formatBytes);
    put_chunk("data", pcm, bytes);
    const DWORD size = image.size - 8;
    memcpy(image.bytes + 4, &size, 4);
}

static const WCHAR *save(const WCHAR *path, DWORD bytes)
{
    DWORD written;
    const HANDLE file = CreateFileW(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    CHECK(file != INVALID_HANDLE_VALUE);
    CHECK(WriteFile(file, image.bytes, bytes, &written, NULL) && written == bytes);
    CloseHandle(file);
    return path;
}

// A copy of the image that ends where memory does: reading past it crashes.
static const void *map_image(void)
{
    SYSTEM_INFO info;
    DWORD old;
    GetSystemInfo(&info);
    const DWORD page = info.dwPageSize, span = (image.size + page - 1) / page * page;
    BYTE *base = VirtualAlloc(NULL, span + page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    CHECK(base && VirtualProtect(base + span, page, PAGE_NOACCESS, &old));
    return memcpy(base + span - image.size, image.bytes, image.size);
}

// From here on, any use of the sound crashes.
static void unmap_image(const void *sound)
{
    MEMORY_BASIC_INFORMATION info;
    CHECK(VirtualQuery(sound, &info, sizeof(info)));
    CHECK(VirtualFree(info.AllocationBase, 0, MEM_RELEASE));
}

// --- with or without a device -----------------------------------------------

// Malformed sounds are only passed as files here: Wine does not know where a sound in memory ends.
static void test_common(void)
{
    CHECK(stop() && stop());
    CHECK(!play(missing, File | SND_SYNC));
    CHECK(!play(L"RbtNoSuchAlias", SND_ALIAS | SND_NODEFAULT | SND_SYNC));

    image.size = 0;
    put("This is text, not a RIFF file.", 30);
    CHECK(!play(save(first, image.size), File | SND_SYNC));
    CHECK(DeleteFileW(first)); // It has been closed.
    make_image(shortPcm, ShortBytes, FALSE);
    CHECK(!play(save(first, 36), File | SND_SYNC)); // Without a data chunk
    CHECK(DeleteFileW(first));
    CHECK(stop());
}

// Wine's own DLL over the muted ALSA endpoint that playsound.sh must provide. This is the reference for
// synchronous playback, so a missing endpoint is a failure. The actual results are reported first.
static void test_builtin_sync(void)
{
    const WAVEFORMATEX format = {WAVE_FORMAT_PCM, 2, 48000, 192000, 4, 16, 0};
    HWAVEOUT stream = NULL;
    const UINT devices = api.waveOutGetNumDevs();
    const MMRESULT opened = api.waveOutOpen(&stream, WAVE_MAPPER, &format, 0, 0, CALLBACK_NULL);
    if (opened == MMSYSERR_NOERROR) CHECK(api.waveOutClose(stream) == MMSYSERR_NOERROR);

    make_image(shortPcm, ShortBytes, FALSE);
    const BOOL file = play(save(first, image.size), File | SND_SYNC);
    const BOOL memory = play(image.bytes, Memory | SND_SYNC);
    CHECK(DeleteFileW(first));
    printf("builtin: %u devices, waveOutOpen %u, synchronous PlaySoundW: file %d, memory %d\n",
           devices, opened, file, memory);
    if (!devices || opened != MMSYSERR_NOERROR) fail(__LINE__, "builtin: no usable audio endpoint");
    CHECK(file);
    CHECK(memory);
    printf("PASS builtin: test_builtin_sync\n");
}

// Without the device nothing can be played, and a synchronous call must say so.
static void test_ungranted(void)
{
    CHECK(CreateFileW(L"\\\\.\\RbtWave", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                      OPEN_EXISTING, 0, NULL) == INVALID_HANDLE_VALUE);
    CHECK(api.waveOutGetNumDevs() == 0);
    make_image(shortPcm, ShortBytes, FALSE);
    CHECK(!play(save(first, image.size), File | SND_SYNC));
    CHECK(!play(first, SND_ALIAS | SND_NODEFAULT | SND_SYNC));
    CHECK(DeleteFileW(first));
    const void *sound = map_image();
    CHECK(!play(sound, Memory | SND_SYNC));
    unmap_image(sound);
    CHECK(stop());
}

static void test_timers(void)
{
    const DWORD before = GetTickCount();
    CHECK(api.timeGetTime() - before < Patience);
    const HANDLE event = CreateEventW(NULL, FALSE, FALSE, NULL);
    CHECK(event);
    const UINT timer = api.timeSetEvent(1, 0, (LPTIMECALLBACK)event, 0, TIME_PERIODIC | TIME_CALLBACK_EVENT_SET);
    CHECK(timer);
    for (int i = 0; i < 3; ++i) CHECK(WaitForSingleObject(event, Patience) == WAIT_OBJECT_0);
    CHECK(api.timeKillEvent(timer) == TIMERR_NOERROR);
    CHECK(api.timeKillEvent(timer) != TIMERR_NOERROR);
    CloseHandle(event);
}

// --- the sink ---------------------------------------------------------------

static __typeof__(&RbtPlaySoundDevice) observe;
static struct PlaySoundDevice *device;

// Playback has ended and released the device, without anybody asking for it.
static void settle(void)
{
    EVENTUALLY(!observe()->open);
    CHECK(!device->violations);
}

static void new_capture(void)
{
    settle();
    device->submissions = device->bytes = device->consumed = 0;
}

// The first `bytes` captured are `pcm`, over and over.
static void check_repeats(DWORD bytes, const BYTE *pcm, DWORD size)
{
    observe();
    for (DWORD i = 0; i < bytes; ++i)
        if (device->captured[i] != pcm[i % size]) {
            printf("byte %lu of %lu: %02x, expected %02x\n", (unsigned long)i, (unsigned long)bytes,
                   device->captured[i], pcm[i % size]);
            CHECK(!"captured samples");
        }
}

static BOOL played(DWORD bytes) { return device->bytes == bytes && device->consumed == bytes; }

static void check_exact(const BYTE *pcm, DWORD bytes)
{
    CHECK(played(bytes));
    check_repeats(bytes, pcm, bytes);
}

static void check_works(void)
{
    new_capture();
    make_image(shortPcm, ShortBytes, FALSE);
    CHECK(play(save(first, image.size), File | SND_SYNC));
    check_exact(shortPcm, ShortBytes);
    CHECK(DeleteFileW(first));
}

// Start a loop from memory and wait until the held device has some of it.
static const void *start_held_loop(void)
{
    new_capture();
    make_image(loopPcm, LoopBytes, FALSE);
    const void *sound = map_image();
    device->hold = 1;
    CHECK(play(sound, Memory | SND_ASYNC | SND_LOOP));
    EVENTUALLY(device->depth);
    return sound;
}

static void test_exact(void)
{
    for (int odd = 0; odd < 2; ++odd) {
        // Synchronous calls return after the last period has been consumed.
        new_capture();
        make_image(longPcm, LongBytes, odd);
        CHECK(play(save(first, image.size), File | SND_SYNC));
        check_exact(longPcm, LongBytes);
        CHECK(DeleteFileW(first));

        new_capture();
        const void *sound = map_image();
        CHECK(play(sound, Memory | SND_SYNC));
        check_exact(longPcm, LongBytes);
        unmap_image(sound);

        // The name belongs to the caller again once an asynchronous call returns.
        new_capture();
        WCHAR name[MAX_PATH];
        lstrcpyW(name, save(first, image.size));
        CHECK(play(name, File | SND_ASYNC));
        wmemset(name, L'?', MAX_PATH);
        EVENTUALLY(played(LongBytes));
        check_exact(longPcm, LongBytes);
        EVENTUALLY(DeleteFileW(first));

        new_capture();
        sound = map_image();
        CHECK(play(sound, Memory | SND_ASYNC));
        EVENTUALLY(played(LongBytes));
        settle();
        check_exact(longPcm, LongBytes);
        CHECK(stop());
        unmap_image(sound);
    }
}

static void test_unicode_name(void)
{
    WCHAR path[MAX_PATH];
    CHECK(GetFullPathNameW(L"\x97f3-\x00e9.wav", MAX_PATH, path, NULL));
    new_capture();
    make_image(shortPcm, ShortBytes, FALSE);
    CHECK(play(save(path, image.size), File | SND_ASYNC));
    EVENTUALLY(played(ShortBytes));
    settle();
    check_exact(shortPcm, ShortBytes);
    CHECK(DeleteFileW(path));
}

// 8-bit mono becomes 16-bit stereo. The expected bytes are worked out by hand: (sample - 128) * 256 on
// both channels, and at 24 kHz the midpoint after each frame, where the last one is held.
static void test_converted(void)
{
    static const BYTE same[] = {0x00, 0x80, 0xff, 0x81}, half[] = {0x80, 0x00, 0xff};
    static const BYTE sameOut[] = {
        0x00, 0x80, 0x00, 0x80,  0x00, 0x00, 0x00, 0x00,  0x00, 0x7f, 0x00, 0x7f,  0x00, 0x01, 0x00, 0x01,
    };
    static const BYTE halfOut[] = {
        0x00, 0x00, 0x00, 0x00,  0x00, 0xc0, 0x00, 0xc0, // 0, -16384
        0x00, 0x80, 0x00, 0x80,  0x80, 0xff, 0x80, 0xff, // -32768, -128
        0x00, 0x7f, 0x00, 0x7f,  0x00, 0x7f, 0x00, 0x7f, // 32512, 32512
    };
    const WAVEFORMATEX full = {WAVE_FORMAT_PCM, 1, 48000, 48000, 1, 8, 0};
    const WAVEFORMATEX low = {WAVE_FORMAT_PCM, 1, 24000, 24000, 1, 8, 0};

    new_capture();
    make_wave(&full, 16, same, sizeof(same));
    CHECK(play(save(first, image.size), File | SND_SYNC));
    check_exact(sameOut, sizeof(sameOut));

    new_capture();
    make_wave(&low, 16, half, sizeof(half));
    CHECK(play(save(first, image.size), File | SND_SYNC));
    check_exact(halfOut, sizeof(halfOut));
    CHECK(DeleteFileW(first));
}

static void test_sync_waits(void)
{
    struct Call call;
    new_capture();
    make_image(shortPcm, ShortBytes, FALSE);
    device->hold = 1;
    begin(&call, save(first, image.size), File | SND_SYNC);
    EVENTUALLY(device->depth);
    CHECK(WaitForSingleObject(call.thread, Grace) == WAIT_TIMEOUT && !device->consumed);
    device->hold = 0;
    CHECK(finish(&call));
    check_exact(shortPcm, ShortBytes);
    CHECK(DeleteFileW(first));
}

static void check_rejected(const char *what, const void *sound, DWORD flags)
{
    new_capture();
    const BOOL result = play(sound, flags | SND_SYNC);
    settle();
    if (result || device->submissions) {
        printf("%s: returned %d, %lu bytes played\n", what, result, (unsigned long)device->bytes);
        CHECK(!"rejected in silence");
    }
}

static void test_rejected(void)
{
    static const struct {
        const char *name;
        DWORD keep;             // Bytes of the file, or 0 for all
        DWORD at, width, value; // What to overwrite
    } cases[] = {
        {"cut in the RIFF header", 11, 0, 0, 0},
        {"cut in the format", 30, 0, 0, 0},
        {"no data chunk", 36, 0, 0, 0},
        {"cut in the data header", 42, 0, 0, 0},
        {"RIFX", 0, 3, 1, 'X'},
        {"not WAVE", 0, 11, 1, 'X'},
        {"no format chunk", 0, 15, 1, '_'},
        {"format chunk of 8 bytes", 0, 16, 4, 8},
        {"no channels", 0, 22, 2, 0},
        {"wrong block size", 0, 32, 2, 3},
    };
    for (unsigned i = 0; i < sizeof(cases) / sizeof(*cases); ++i) {
        make_image(shortPcm, ShortBytes, FALSE);
        memcpy(image.bytes + cases[i].at, &cases[i].value, cases[i].width);
        check_rejected(cases[i].name, save(first, cases[i].keep ? cases[i].keep : image.size), File);
        CHECK(DeleteFileW(first));
    }
    check_rejected("empty file", save(first, 0), File);

    // Nothing else is played instead: no default sound, and no file in place of an alias.
    make_image(shortPcm, ShortBytes, FALSE);
    save(first, image.size);
    check_rejected("missing file", missing, SND_FILENAME);
    check_rejected("file as an alias", first, SND_ALIAS | SND_NODEFAULT);
    check_rejected("system alias", L"SystemDefault", SND_ALIAS);
    check_rejected("system alias number", (const void *)(ULONG_PTR)SND_ALIAS_SYSTEMDEFAULT, SND_ALIAS_ID);
    CHECK(stop()); // So that SND_NOSTOP finds nothing playing, which would be another reason to refuse.
    check_rejected("file as shell32's alias", first, ShellAlias);
    check_rejected("synchronous loop", first, File | SND_LOOP);
    CHECK(DeleteFileW(first));
}

static void test_extensible(void)
{
    static const BYTE valid[40] = {
        0xfe, 0xff, 2, 0, 0x80, 0xbb, 0, 0, 0x00, 0xee, 2, 0, 4, 0, 16, 0, // 48 kHz stereo, 16 bits
        22, 0, 16, 0, 3, 0, 0, 0,                                         // cbSize, valid bits, speakers
        1, 0, 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71, // KSDATAFORMAT_SUBTYPE_PCM
    };
    static const struct {
        const char *name;
        DWORD at;
        BYTE value;
    } cases[] = {
        {"extensible with cbSize 0", 16, 0},
        {"extensible with cbSize past its chunk", 16, 24},
        {"extensible stereo on one speaker", 20, 4},
    };
    // The unmodified format plays, so each case is refused for its one change.
    new_capture();
    make_wave(valid, sizeof(valid), shortPcm, ShortBytes);
    CHECK(play(save(first, image.size), File | SND_SYNC));
    check_exact(shortPcm, ShortBytes);
    for (unsigned i = 0; i < sizeof(cases) / sizeof(*cases); ++i) {
        BYTE format[sizeof(valid)];
        memcpy(format, valid, sizeof(valid));
        format[cases[i].at] = cases[i].value;
        make_wave(format, sizeof(format), shortPcm, ShortBytes);
        check_rejected(cases[i].name, save(first, image.size), File);
    }
    CHECK(DeleteFileW(first));
}

// A data chunk that claims more than there is must be refused. Wine plays such a sound as far as it
// goes, but ours never plays part of one.
static void test_cut(void)
{
    make_image(shortPcm, ShortBytes, FALSE);
    check_rejected("file cut in the data", save(first, image.size - 1000), File);
    CHECK(DeleteFileW(first));

    const DWORD claimed = 0x7ffffff0; // The RIFF chunk still has the right size.
    memcpy(image.bytes + 40, &claimed, 4);
    const void *sound = map_image();
    check_rejected("data larger than its RIFF chunk", sound, Memory);
    unmap_image(sound);
}

static void test_loop(void)
{
    new_capture();
    make_image(loopPcm, LoopBytes, FALSE);
    const void *sound = map_image();
    CHECK(play(sound, Memory | SND_ASYNC | SND_LOOP));
    EVENTUALLY(device->bytes > 3 * LoopBytes);
    CHECK(stop());
    unmap_image(sound); // It is not used after the stop.
    settle();
    check_repeats(device->bytes, loopPcm, LoopBytes);
}

static BOOL ends_with_short(void)
{
    const DWORD bytes = observe()->bytes;
    return bytes >= ShortBytes && !memcmp(device->captured + bytes - ShortBytes, shortPcm, ShortBytes);
}

static void test_replace(void)
{
    const void *loop = start_held_loop();
    make_image(shortPcm, ShortBytes, FALSE);
    save(second, image.size);

    CHECK(!play(second, File | SND_ASYNC | SND_NOSTOP));
    CHECK(observe()->open == 1); // The loop goes on.

    // Without SND_NOSTOP, the new sound follows whatever the device had accepted of the loop.
    struct Call call;
    begin(&call, second, File | SND_ASYNC);
    device->hold = 0;
    CHECK(finish(&call));
    unmap_image(loop);
    EVENTUALLY(ends_with_short());
    settle();
    CHECK(device->bytes > ShortBytes && device->consumed == device->bytes);
    check_repeats(device->bytes - ShortBytes, loopPcm, LoopBytes);

    // Once a sound has ended, SND_NOSTOP has nothing to protect.
    new_capture();
    EVENTUALLY(play(second, File | SND_ASYNC | SND_NOSTOP));
    EVENTUALLY(played(ShortBytes));
    settle();
    check_exact(shortPcm, ShortBytes);
    EVENTUALLY(DeleteFileW(second));
}

static void test_cancel_held(void)
{
    struct Call call;
    const void *sound = start_held_loop();
    begin(&call, NULL, 0);
    WaitForSingleObject(call.thread, Grace); // Lets the stop meet a busy device. It need not wait for it.
    device->hold = 0;
    CHECK(finish(&call));
    unmap_image(sound);
    settle();
    check_repeats(device->bytes, loopPcm, LoopBytes);
    check_works();

    // An endpoint that never answers does not block the stop forever.
    sound = start_held_loop();
    stop();
    unmap_image(sound);
    settle();
    CHECK(!device->consumed);
    device->hold = 0;
    check_works();
}

// winmm.c returns the headers of a lost stream only after a reset, so waiting for them alone hangs.
static void test_failures(void)
{
    volatile DWORD *const faults[] = {&device->denied, &device->failSubmit, &device->failPoll};
    for (int i = 0; i < 3; ++i) {
        new_capture();
        make_image(longPcm, LongBytes, FALSE);
        save(first, image.size);
        *faults[i] = 1;
        CHECK(!play(first, File | SND_SYNC));
        settle();
        *faults[i] = 0;
        CHECK(!device->consumed);
        CHECK(DeleteFileW(first));
        check_works();
    }
}

// The process has one stream. If the application has it, PlaySoundW fails and leaves it alone.
static void test_unrelated(void)
{
    const WAVEFORMATEX format = {WAVE_FORMAT_PCM, 2, 48000, 192000, 4, 16, 0};
    static _Alignas(8) WAVEHDR header;
    // WAVEHDR is packed, so the member's address cannot be taken as such.
    const volatile DWORD *const flags = (const volatile DWORD *)((const char *)&header + offsetof(WAVEHDR, dwFlags));
    HWAVEOUT stream = NULL;
    new_capture();
    make_image(shortPcm, ShortBytes, FALSE);
    save(first, image.size);
    CHECK(api.waveOutOpen(&stream, WAVE_MAPPER, &format, 0, 0, CALLBACK_NULL) == MMSYSERR_NOERROR);
    header.lpData = (LPSTR)longPcm;
    header.dwBufferLength = LongBytes;
    CHECK(api.waveOutPrepareHeader(stream, &header, sizeof(header)) == MMSYSERR_NOERROR);
    device->hold = 1;
    CHECK(api.waveOutWrite(stream, &header, sizeof(header)) == MMSYSERR_NOERROR);
    EVENTUALLY(device->depth == DevicePeriods);

    CHECK(!play(first, File | SND_SYNC));
    CHECK(stop());
    CHECK((*flags & (WHDR_INQUEUE | WHDR_DONE)) == WHDR_INQUEUE && observe()->open == 1);
    device->hold = 0;
    EVENTUALLY((*flags & (WHDR_INQUEUE | WHDR_DONE)) == WHDR_DONE);
    check_exact(longPcm, LongBytes);
    CHECK(api.waveOutUnprepareHeader(stream, &header, sizeof(header)) == MMSYSERR_NOERROR);
    CHECK(api.waveOutClose(stream) == MMSYSERR_NOERROR);
    CHECK(DeleteFileW(first));
    check_works();
}

// ----------------------------------------------------------------------------

int main(int argc, char **argv)
{
    const char *mode = argc == 2 ? argv[1] : "";
    const BOOL builtin = !strcmp(mode, "builtin"), native = !strcmp(mode, "native"), sink = !strcmp(mode, "sink");
    setvbuf(stdout, NULL, _IONBF, 0);
    CHECK(builtin || native || sink);
    make_noise(longPcm, LongBytes, 1);
    make_noise(shortPcm, ShortBytes, 2);
    make_noise(loopPcm, LoopBytes, 3);
    CHECK(GetFullPathNameW(L"first.wav", MAX_PATH, first, NULL) && GetFullPathNameW(L"second.wav", MAX_PATH, second, NULL));
    CHECK(GetFullPathNameW(L"missing.wav", MAX_PATH, missing, NULL));

    const HMODULE module = load(builtin ? L"winmm.dll" : native ? L"rbt_winmm.dll" : L"rbt_winmm_sink.dll", builtin);
#define RUN(test) (test(), printf("PASS %s: " #test "\n", mode))
    if (sink) {
        observe = (__typeof__(observe))(void (*)(void))GetProcAddress(module, "RbtPlaySoundDevice");
        CHECK(observe);
        device = observe();
    }
    RUN(test_common);
    if (builtin) test_builtin_sync(); // Prints its own PASS, after the actual results.
    if (native) {
        RUN(test_ungranted);
        RUN(test_timers);
    }
    if (sink) {
        RUN(test_exact);
        RUN(test_unicode_name);
        RUN(test_converted);
        RUN(test_sync_waits);
        RUN(test_rejected);
        RUN(test_extensible);
        RUN(test_cut);
        RUN(test_loop);
        RUN(test_replace);
        RUN(test_cancel_held);
        RUN(test_failures);
        RUN(test_unrelated);
        settle();
    }
    printf("playsound: %s passed\n", mode);
    return 0;
}
