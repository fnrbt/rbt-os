// winmm.dll: waveIn, on a system without recording devices.
//
// \\.\RbtWave only plays, whether or not it is granted, so nothing here looks at it: there are no
// input devices, no device behind the mapper, and hence no valid HWAVEIN. Arguments are checked in the
// order of winmm.c. No call that fails writes to its arguments or keeps them.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <mmsystem.h>

// The mapper is a valid device number with nothing to map to. Every other number is out of range.
static MMRESULT missing_device(UINT_PTR id)
{
    BOOL mapper = id == WAVE_MAPPER || id == (UINT_PTR)-1;
    return mapper ? MMSYSERR_NODRIVER : MMSYSERR_BADDEVICEID;
}

UINT WINAPI waveInGetNumDevs(void)
{
    return 0;
}

// Also takes an open handle in place of a number, but there are none.
MMRESULT WINAPI waveInGetDevCapsA(UINT_PTR id, LPWAVEINCAPSA out, UINT bytes)
{
    (void)bytes;
    return out ? missing_device(id) : MMSYSERR_INVALPARAM;
}

MMRESULT WINAPI waveInOpen(LPHWAVEIN out, UINT id, LPCWAVEFORMATEX format, DWORD_PTR target,
                           DWORD_PTR instance, DWORD flags)
{
    // The WAVE_MAPPED flags choose how a device is reached, which makes no difference without one.
    const DWORD known = WAVE_FORMAT_QUERY | WAVE_ALLOWSYNC | WAVE_MAPPED | WAVE_FORMAT_DIRECT |
                        WAVE_MAPPED_DEFAULT_COMMUNICATION_DEVICE | CALLBACK_TYPEMASK;
    const DWORD kind = flags & CALLBACK_TYPEMASK;
    (void)instance;
    if (flags & ~known) return MMSYSERR_INVALFLAG;
    if (kind != CALLBACK_NULL && kind != CALLBACK_WINDOW && kind != CALLBACK_THREAD &&
        kind != CALLBACK_FUNCTION && kind != CALLBACK_EVENT) return MMSYSERR_INVALFLAG; // Reserved.
    MMRESULT missing = missing_device(id);
    if (missing == MMSYSERR_BADDEVICEID) return missing;
    if (!format) return MMSYSERR_INVALPARAM;
    if (!(flags & WAVE_FORMAT_QUERY)) {
        if (!out) return MMSYSERR_INVALPARAM;
        if (kind == CALLBACK_FUNCTION || kind == CALLBACK_EVENT) {
            if (!target) return MMSYSERR_INVALPARAM;
        } else if (kind != CALLBACK_NULL) {
            return MMSYSERR_NOTSUPPORTED; // Window and thread messages, as in waveOutOpen.
        }
    }
    return missing; // Not WAVERR_BADFORMAT: no device has judged the format.
}

// --- handles ----------------------------------------------------------------

static MMRESULT check_header(const WAVEHDR *header, UINT bytes)
{
    if (!header || bytes < sizeof(*header)) return MMSYSERR_INVALPARAM;
    return MMSYSERR_INVALHANDLE; // The header's state would only have a meaning for an open stream.
}

MMRESULT WINAPI waveInPrepareHeader(HWAVEIN handle, LPWAVEHDR header, UINT bytes)
{
    (void)handle;
    return check_header(header, bytes);
}

MMRESULT WINAPI waveInUnprepareHeader(HWAVEIN handle, LPWAVEHDR header, UINT bytes)
{
    (void)handle;
    return check_header(header, bytes);
}

MMRESULT WINAPI waveInAddBuffer(HWAVEIN handle, LPWAVEHDR header, UINT bytes)
{
    (void)handle;
    return check_header(header, bytes);
}

MMRESULT WINAPI waveInStart(HWAVEIN handle)
{
    (void)handle;
    return MMSYSERR_INVALHANDLE;
}

MMRESULT WINAPI waveInReset(HWAVEIN handle)
{
    (void)handle;
    return MMSYSERR_INVALHANDLE;
}

MMRESULT WINAPI waveInClose(HWAVEIN handle)
{
    (void)handle;
    return MMSYSERR_INVALHANDLE;
}
