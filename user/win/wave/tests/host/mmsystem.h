// The part of the multimedia API that winmm.c and timer.c implement, with the Win64 layout.
#pragma once
#include "windows.h"

typedef UINT MMRESULT;
typedef struct HWAVEOUT__ *HWAVEOUT, **LPHWAVEOUT;
typedef struct HDRVR__ *HDRVR;
typedef void (*LPDRVCALLBACK)(HDRVR, UINT, DWORD_PTR, DWORD_PTR, DWORD_PTR);

#pragma pack(push, 1)
typedef struct {
    WORD wFormatTag, nChannels;
    DWORD nSamplesPerSec, nAvgBytesPerSec;
    WORD nBlockAlign, wBitsPerSample, cbSize;
} WAVEFORMATEX;
typedef const WAVEFORMATEX *LPCWAVEFORMATEX;

typedef struct wavehdr_tag {
    char *lpData;
    DWORD dwBufferLength, dwBytesRecorded;
    DWORD_PTR dwUser;
    DWORD dwFlags, dwLoops;
    struct wavehdr_tag *lpNext;
    DWORD_PTR reserved;
} WAVEHDR, *LPWAVEHDR;

typedef struct {
    UINT wType;
    union {
        DWORD ms, sample, cb, ticks;
        BYTE smpte[8];
    } u;
} MMTIME, *LPMMTIME;

#define WAVEOUTCAPS_FIELDS(character) \
    WORD wMid, wPid; \
    UINT vDriverVersion; \
    character szPname[32]; \
    DWORD dwFormats; \
    WORD wChannels, wReserved1; \
    DWORD dwSupport;
typedef struct { WAVEOUTCAPS_FIELDS(char) } WAVEOUTCAPSA, *LPWAVEOUTCAPSA;
typedef struct { WAVEOUTCAPS_FIELDS(WCHAR) } WAVEOUTCAPSW, *LPWAVEOUTCAPSW;
#pragma pack(pop)

_Static_assert(sizeof(WAVEFORMATEX) == 18 && sizeof(WAVEHDR) == 48 && sizeof(MMTIME) == 12 &&
               sizeof(WAVEOUTCAPSA) == 52 && sizeof(WAVEOUTCAPSW) == 84, "Win64 ABI");

enum {
    MMSYSERR_NOERROR = 0, MMSYSERR_BADDEVICEID = 2, MMSYSERR_ALLOCATED = 4, MMSYSERR_INVALHANDLE = 5,
    MMSYSERR_NODRIVER = 6, MMSYSERR_NOMEM = 7, MMSYSERR_NOTSUPPORTED = 8, MMSYSERR_INVALFLAG = 10,
    MMSYSERR_INVALPARAM = 11, MMSYSERR_HANDLEBUSY = 12,
    WAVERR_BADFORMAT = 32, WAVERR_STILLPLAYING = 33, WAVERR_UNPREPARED = 34,
    WAVE_FORMAT_QUERY = 1, WAVE_ALLOWSYNC = 2, WAVE_MAPPED = 4, WAVE_FORMAT_DIRECT = 8,
    CALLBACK_TYPEMASK = 0x70000, CALLBACK_NULL = 0, CALLBACK_WINDOW = 0x10000,
    CALLBACK_FUNCTION = 0x30000, CALLBACK_EVENT = 0x50000,
    WOM_OPEN = 0x3bb, WOM_CLOSE = 0x3bc, WOM_DONE = 0x3bd,
    WHDR_DONE = 1, WHDR_PREPARED = 2, WHDR_BEGINLOOP = 4, WHDR_ENDLOOP = 8, WHDR_INQUEUE = 16,
    TIME_MS = 1, TIME_SAMPLES = 2, TIME_BYTES = 4, TIME_SMPTE = 8,
    WAVE_FORMAT_PCM = 1, WAVE_FORMAT_4S16 = 0x800,
    WAVECAPS_VOLUME = 4, WAVECAPS_LRVOLUME = 8,
};
#define WAVE_FORMAT_48S16 0x00008000
#define WAVE_MAPPER ((UINT)-1)

typedef struct {
    UINT wPeriodMin, wPeriodMax;
} TIMECAPS, *LPTIMECAPS;
typedef void (*LPTIMECALLBACK)(UINT, UINT, DWORD_PTR, DWORD_PTR, DWORD_PTR);
enum {
    TIMERR_NOERROR = 0, TIMERR_NOCANDO = 97,
    TIME_ONESHOT = 0, TIME_PERIODIC = 1, TIME_CALLBACK_FUNCTION = 0, TIME_CALLBACK_EVENT_SET = 0x10,
    TIME_CALLBACK_EVENT_PULSE = 0x20, TIME_KILL_SYNCHRONOUS = 0x100,
};

MMRESULT timeBeginPeriod(UINT);
MMRESULT timeEndPeriod(UINT);
MMRESULT timeGetDevCaps(LPTIMECAPS, UINT);
DWORD timeGetTime(void);
MMRESULT timeKillEvent(UINT);
MMRESULT timeSetEvent(UINT, UINT, LPTIMECALLBACK, DWORD_PTR, UINT);
UINT waveOutGetNumDevs(void);
MMRESULT waveOutGetDevCapsA(UINT_PTR, LPWAVEOUTCAPSA, UINT);
MMRESULT waveOutGetDevCapsW(UINT_PTR, LPWAVEOUTCAPSW, UINT);
MMRESULT waveOutOpen(LPHWAVEOUT, UINT, LPCWAVEFORMATEX, DWORD_PTR, DWORD_PTR, DWORD);
MMRESULT waveOutClose(HWAVEOUT);
MMRESULT waveOutPrepareHeader(HWAVEOUT, LPWAVEHDR, UINT);
MMRESULT waveOutUnprepareHeader(HWAVEOUT, LPWAVEHDR, UINT);
MMRESULT waveOutWrite(HWAVEOUT, LPWAVEHDR, UINT);
MMRESULT waveOutGetPosition(HWAVEOUT, LPMMTIME, UINT);
MMRESULT waveOutReset(HWAVEOUT);
MMRESULT waveOutPause(HWAVEOUT);
MMRESULT waveOutRestart(HWAVEOUT);
MMRESULT waveOutGetVolume(HWAVEOUT, LPDWORD);
MMRESULT waveOutSetVolume(HWAVEOUT, DWORD);
