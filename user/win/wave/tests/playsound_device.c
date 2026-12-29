// The simulated \\.\RbtWave of rbt_winmm_sink.dll, after host/kernel32.c. playsound.sh compiles the
// production sources with CreateFileW and DeviceIoControl renamed to the two functions here. All else
// is Wine's: events, threads, sound files, and also the device's handles.
//
// A device handle is the write end of a pipe. The production code closes it with the real CloseHandle,
// which this file notices at the read end.
#include "playsound.h"

enum { Files = 8 };

static SRWLOCK lock = SRWLOCK_INIT; // Guards everything below.
static struct PlaySoundDevice device;
static struct { HANDLE file, peer; } files[Files];
static HANDLE owner;
static DWORD pending[DevicePeriods]; // Sizes of the device.depth outstanding periods, from `oldest`.
static DWORD oldest, polls;          // Polls of the oldest period so far.

// Forget closed files. Every entry does this first, before a handle's value can be used again here.
static void reap(void)
{
    DWORD open = 0;
    for (int i = 0; i < Files; ++i) {
        if (!files[i].file) continue;
        if (PeekNamedPipe(files[i].peer, NULL, 0, NULL, NULL, NULL)) {
            ++open;
            continue;
        }
        if (GetLastError() != ERROR_BROKEN_PIPE) ++device.violations;
        if (owner == files[i].file) owner = NULL; // As in wave.c, pending periods outlive their owner.
        CloseHandle(files[i].peer);
        files[i].file = files[i].peer = NULL;
    }
    device.open = open;
}

struct PlaySoundDevice *WINAPI RbtPlaySoundDevice(void)
{
    AcquireSRWLockExclusive(&lock);
    reap();
    ReleaseSRWLockExclusive(&lock);
    return &device;
}

// Returns an error code.
static DWORD open_file(HANDLE *file)
{
    reap();
    if (device.denied) return ERROR_FILE_NOT_FOUND;
    for (int i = 0; i < Files; ++i) {
        if (files[i].file) continue;
        HANDLE peer, end;
        if (!CreatePipe(&peer, &end, NULL, 0)) return GetLastError();
        files[i].peer = peer;
        files[i].file = *file = end;
        ++device.open;
        return ERROR_SUCCESS;
    }
    ++device.violations; // Files are being leaked.
    return ERROR_TOO_MANY_OPEN_FILES;
}

HANDLE WINAPI RbtTestCreateFileW(LPCWSTR path, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES security,
                                 DWORD disposition, DWORD flags, HANDLE template)
{
    if (lstrcmpW(path, L"\\\\.\\RbtWave"))
        return CreateFileW(path, access, share, security, disposition, flags, template);
    HANDLE file = INVALID_HANDLE_VALUE;
    AcquireSRWLockExclusive(&lock);
    if (access != (GENERIC_READ | GENERIC_WRITE) || share != (FILE_SHARE_READ | FILE_SHARE_WRITE) ||
        disposition != OPEN_EXISTING || flags) ++device.violations;
    DWORD error = open_file(&file);
    ReleaseSRWLockExclusive(&lock);
    if (error) SetLastError(error);
    return file;
}

static DWORD retire_oldest(void)
{
    DWORD bytes = pending[oldest];
    oldest = (oldest + 1) % DevicePeriods;
    polls = 0;
    --device.depth;
    return bytes;
}

// The first poll of each period finds it still playing.
static DWORD poll_device(void)
{
    if (!device.depth || device.hold || !polls++) return 0;
    return retire_oldest();
}

static BOOL is_device(HANDLE file)
{
    for (int i = 0; i < Files; ++i)
        if (file && files[i].file == file) return TRUE;
    return FALSE;
}

// Returns an error code.
static DWORD control(HANDLE file, DWORD code, const BYTE *in, DWORD inBytes, void *out, DWORD outBytes,
                     DWORD *returned)
{
    reap();
    if (!is_device(file)) goto violation;
    switch (code) {
    case 0x222000: // PROBE
        if (inBytes || outBytes) break;
        return device.denied ? ERROR_NOT_READY : ERROR_SUCCESS;
    case 0x222004: // CLAIM
        if (inBytes || outBytes) break;
        if (owner && owner != file) return ERROR_SHARING_VIOLATION;
        poll_device(); // Left by the previous owner, so not counted as consumed.
        if (device.depth) return ERROR_BUSY;
        owner = file;
        return ERROR_SUCCESS;
    case 0x222008: // SUBMIT
        if (owner != file || !in || outBytes || inBytes < 4 || inBytes > 4096 || inBytes % 4 ||
            device.depth == DevicePeriods || device.bytes + inBytes > DeviceCapture) break;
        if (device.failSubmit) return ERROR_IO_DEVICE;
        for (DWORD i = 0; i < inBytes; ++i) device.captured[device.bytes + i] = in[i];
        device.bytes += inBytes;
        pending[(oldest + device.depth) % DevicePeriods] = inBytes;
        ++device.submissions;
        ++device.depth;
        return ERROR_SUCCESS;
    case 0x22200c: // POLL
        if (owner != file || inBytes || !out || outBytes != sizeof(DWORD)) break;
        if (device.failPoll) {
            if (device.depth) retire_oldest(); // Failed, not consumed.
            return ERROR_IO_DEVICE;
        }
        DWORD bytes = poll_device();
        device.consumed += bytes;
        *(DWORD *)out = bytes;
        *returned = sizeof(bytes);
        return ERROR_SUCCESS;
    }
violation:
    ++device.violations;
    return ERROR_INVALID_PARAMETER;
}

BOOL WINAPI RbtTestDeviceIoControl(HANDLE file, DWORD code, LPVOID in, DWORD inBytes, LPVOID out, DWORD outBytes,
                                   LPDWORD returned, LPOVERLAPPED overlapped)
{
    DWORD error = ERROR_INVALID_PARAMETER;
    AcquireSRWLockExclusive(&lock);
    if (!returned || overlapped) ++device.violations;
    else {
        *returned = 0;
        error = control(file, code, in, inBytes, out, outBytes, returned);
    }
    ReleaseSRWLockExclusive(&lock);
    if (error) SetLastError(error);
    return !error;
}
