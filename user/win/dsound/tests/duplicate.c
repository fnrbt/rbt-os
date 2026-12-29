// DuplicateSoundBuffer as Wine 9 does it, checked through the public API alone. duplicate.sh runs the
// same executable against Wine's built-in dsound.dll and against ours: duplicate.exe builtin|local.
// Everything played is silent and muted. Waits are bounded, and nothing depends on how far ahead of
// the play cursor an implementation mixes.
#include <windows.h>
#include <mmsystem.h>
#include <dsound.h>
#include <stdio.h>
#include <string.h>

#define CALL(object, method, ...) (object)->lpVtbl->method((object), ##__VA_ARGS__)
#define CHECK(condition) do { if (!(condition)) fail(__LINE__, #condition); } while (0)
#define OK(call) do { \
    const HRESULT result_ = (call); \
    if (result_ != DS_OK) { printf("HRESULT %08lx\n", (unsigned long)result_); fail(__LINE__, #call); } \
} while (0)

enum {
    Rate = 48000, FrameBytes = 4, Bytes = 192000,
    Mark = 4096,           // A notification position shortly after the start
    NearEnd = Bytes - 9600, // From here, Mark is reached only by wrapping.
    Parked = 4000,         // The stopped original's cursor
    Timeout = 10000, Grace = 100,
};

static void fail(int line, const char *what)
{
    printf("duplicate.c:%d: failed: %s\n", line, what);
    fflush(stdout);
    ExitProcess(1);
}

static void check_module(BOOL builtin)
{
    WCHAR expected[MAX_PATH + 16], actual[MAX_PATH];
    if (builtin) CHECK(GetSystemDirectoryW(expected, MAX_PATH));
    else {
        CHECK(GetModuleFileNameW(NULL, expected, MAX_PATH));
        WCHAR *slash = wcsrchr(expected, L'\\');
        CHECK(slash);
        *slash = 0;
    }
    lstrcatW(expected, L"\\dsound.dll");
    CHECK(GetModuleFileNameW(GetModuleHandleW(L"dsound.dll"), actual, MAX_PATH));
    printf("dsound.dll: %ls\n", actual);
    CHECK(lstrcmpiW(actual, expected) == 0);
}

// --- buffers ----------------------------------------------------------------

struct Region { BYTE *first, *second; DWORD firstBytes, secondBytes; };

static struct Region lock(IDirectSoundBuffer *buffer, DWORD offset, DWORD bytes)
{
    struct Region r = {(BYTE *)&r, (BYTE *)&r, 1, 1};
    OK(CALL(buffer, Lock, offset, bytes, (void **)&r.first, &r.firstBytes, (void **)&r.second, &r.secondBytes, 0));
    CHECK(r.first && r.firstBytes + r.secondBytes == bytes && !r.second == !r.secondBytes);
    return r;
}

static void unlock(IDirectSoundBuffer *buffer, struct Region r)
{
    OK(CALL(buffer, Unlock, r.first, r.firstBytes, r.second, r.secondBytes));
}

static void check_controls(IDirectSoundBuffer *buffer, LONG volume, LONG pan, DWORD frequency)
{
    LONG actualVolume = 1, actualPan = 0;
    DWORD actualFrequency = 0;
    OK(CALL(buffer, GetVolume, &actualVolume));
    OK(CALL(buffer, GetPan, &actualPan));
    OK(CALL(buffer, GetFrequency, &actualFrequency));
    CHECK(actualVolume == volume && actualPan == pan && actualFrequency == frequency);
}

static DWORD status(IDirectSoundBuffer *buffer)
{
    DWORD value = 0;
    OK(CALL(buffer, GetStatus, &value));
    return value & (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING);
}

static DWORD cursor(IDirectSoundBuffer *buffer)
{
    DWORD play = ~0u;
    OK(CALL(buffer, GetCurrentPosition, &play, NULL));
    return play;
}

static void loop(IDirectSoundBuffer *buffer)
{
    OK(CALL(buffer, Play, 0, 0, DSBPLAY_LOOPING));
    CHECK(status(buffer) == (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING));
}

static void stop(IDirectSoundBuffer *buffer)
{
    OK(CALL(buffer, Stop));
    CHECK(status(buffer) == 0);
}

// --- notifications ----------------------------------------------------------

static IDirectSoundNotify *notifier(IDirectSoundBuffer *buffer)
{
    IDirectSoundNotify *notify = NULL;
    OK(CALL(buffer, QueryInterface, &IID_IDirectSoundNotify, (void **)&notify));
    CHECK(notify);
    return notify;
}

static void notify_at(IDirectSoundNotify *notify, HANDLE reached, HANDLE stopped)
{
    const DSBPOSITIONNOTIFY positions[] = {{Mark, reached}, {(DWORD)DSBPN_OFFSETSTOP, stopped}};
    OK(CALL(notify, SetNotificationPositions, 2, positions));
}

static HANDLE event(void)
{
    HANDLE handle = CreateEventW(NULL, FALSE, FALSE, NULL); // Resets when waited for.
    CHECK(handle);
    return handle;
}

#define SIGNALED(event) CHECK(WaitForSingleObject(event, Timeout) == WAIT_OBJECT_0)
#define SILENT(event) CHECK(WaitForSingleObject(event, Grace) == WAIT_TIMEOUT)

// --- tests ------------------------------------------------------------------

// Both voices use the same memory directly, and no lock excludes another.
static void test_locks(IDirectSoundBuffer *original, IDirectSoundBuffer *copy)
{
    const struct Region all = lock(original, 0, Bytes), same = lock(copy, 0, Bytes);
    const struct Region nested = lock(original, 64, 128);
    BYTE *const base = all.first;
    CHECK(all.firstBytes == Bytes && same.first == base && nested.first == base + 64);
    base[64] = 0x5a;
    CHECK(same.first[64] == 0x5a && nested.first[0] == 0x5a);
    same.first[65] = 0xa5;
    CHECK(base[65] == 0xa5 && nested.first[1] == 0xa5);

    const struct Region wrapped = lock(copy, Bytes - 32, 96);
    CHECK(wrapped.first == base + Bytes - 32 && wrapped.firstBytes == 32);
    CHECK(wrapped.second == base && wrapped.secondBytes == 64);
    wrapped.first[31] = 0x12;
    wrapped.second[0] = 0x34;
    CHECK(base[Bytes - 1] == 0x12 && base[0] == 0x34);

    const struct Region empty = lock(copy, 128, 0); // Valid, and points to the offset.
    CHECK(empty.first == base + 128);

    memset(base, 0, Bytes);
    unlock(original, all); // Not in reverse order
    unlock(copy, empty);
    unlock(copy, wrapped);
    unlock(original, nested);
    unlock(copy, same);
}

int main(int argc, char **argv)
{
    CHECK(argc == 2 && (!strcmp(argv[1], "builtin") || !strcmp(argv[1], "local")));
    check_module(!strcmp(argv[1], "builtin"));

    IDirectSound8 *device = NULL;
    IDirectSoundBuffer *original = NULL, *copy = NULL;
    WAVEFORMATEX format = {WAVE_FORMAT_PCM, 2, Rate, Rate * FrameBytes, FrameBytes, 16, 0};
    const DSBUFFERDESC description = {
        .dwSize = sizeof(description),
        .dwFlags = DSBCAPS_LOCSOFTWARE | DSBCAPS_GLOBALFOCUS | DSBCAPS_GETCURRENTPOSITION2 | DSBCAPS_CTRLVOLUME |
                   DSBCAPS_CTRLPAN | DSBCAPS_CTRLFREQUENCY | DSBCAPS_CTRLPOSITIONNOTIFY,
        .dwBufferBytes = Bytes, .lpwfxFormat = &format,
    };
    OK(DirectSoundCreate8(NULL, &device, NULL));
    OK(CALL(device, SetCooperativeLevel, GetDesktopWindow(), DSSCL_NORMAL));
    OK(CALL(device, CreateSoundBuffer, &description, &original, NULL));

    // A duplicate starts with the original's controls, but not its cursor. Later changes are its own.
    HANDLE reached = event(), stopped = event(), copyReached = event(), copyStopped = event(), replacement = event();
    IDirectSoundNotify *notify = notifier(original);
    notify_at(notify, reached, stopped);
    OK(CALL(original, SetVolume, -1234));
    OK(CALL(original, SetPan, 567));
    OK(CALL(original, SetFrequency, 44100));
    OK(CALL(original, SetCurrentPosition, Parked));
    OK(CALL(device, DuplicateSoundBuffer, original, &copy));
    CHECK(copy && copy != original);
    check_controls(copy, -1234, 567, 44100);
    CHECK(cursor(copy) == 0 && cursor(original) == Parked && status(copy) == 0);
    OK(CALL(copy, SetVolume, DSBVOLUME_MIN));
    OK(CALL(copy, SetPan, -321));
    OK(CALL(copy, SetFrequency, Rate));
    check_controls(copy, DSBVOLUME_MIN, -321, Rate);
    check_controls(original, -1234, 567, 44100);
    OK(CALL(original, SetVolume, DSBVOLUME_MIN));

    test_locks(original, copy); // Leaves silence.

    // The original's notifications were not inherited.
    loop(copy);
    CHECK(status(original) == 0);
    stop(copy);
    SILENT(stopped);

    // The copy's own position is reached by wrapping. The original stays where it was.
    IDirectSoundNotify *copyNotify = notifier(copy);
    notify_at(copyNotify, copyReached, copyStopped);
    OK(CALL(copy, SetCurrentPosition, NearEnd));
    loop(copy);
    SIGNALED(copyReached);
    CHECK(status(copy) == (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING));
    CHECK(status(original) == 0 && cursor(original) == Parked);
    SILENT(reached);

    // Stopping one voice neither stops nor signals the other.
    loop(original);
    stop(copy);
    SIGNALED(copyStopped);
    CHECK(status(original) == (DSBSTATUS_PLAYING | DSBSTATUS_LOOPING));
    SILENT(stopped);

    // Notifications can be replaced and cleared while playing. The old ones are then never signaled.
    notify_at(notify, reached, replacement);
    stop(original);
    SIGNALED(replacement);
    SILENT(stopped);
    loop(original);
    OK(CALL(notify, SetNotificationPositions, 0, NULL));
    stop(original);
    SILENT(replacement);
    SILENT(stopped);
    SILENT(copyStopped);

    // The samples outlive the original, and the copy still plays, here to its end.
    struct Region region = lock(original, 64, 4);
    BYTE *const shared = region.first;
    shared[0] = 0x5a;
    unlock(original, region);
    CALL(notify, Release);
    CALL(original, Release);
    region = lock(copy, 64, 4);
    CHECK(region.first == shared && shared[0] == 0x5a);
    shared[0] = 0;
    unlock(copy, region);
    OK(CALL(copy, SetCurrentPosition, NearEnd));
    OK(CALL(copy, Play, 0, 0, 0));
    SIGNALED(copyStopped);
    CHECK(status(copy) == 0);

    CALL(copyNotify, Release);
    CALL(copy, Release);
    CALL(device, Release);
    const HANDLE events[] = {reached, stopped, copyReached, copyStopped, replacement};
    for (unsigned i = 0; i < sizeof(events) / sizeof(*events); ++i) CloseHandle(events[i]);
    printf("duplicate: %s passed\n", argv[1]);
    return 0;
}
