// Controls and observations of the \\.\RbtWave device in playsound_device.c, which playsound.sh links
// only into rbt_winmm_sink.dll.
#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <mmsystem.h>

enum { DevicePeriods = 4, DeviceCapture = 16 << 20 };

struct PlaySoundDevice {
    // Set by the test, at any time.
    volatile DWORD denied;                // The device does not exist.
    volatile DWORD hold;                  // Nothing is consumed.
    volatile DWORD failSubmit, failPoll;  // Those requests fail.
    // Set by the device. The test resets the first three while no file is open.
    volatile DWORD submissions, bytes;    // Accepted, and captured.
    volatile DWORD consumed;              // Bytes reported consumed to the file that submitted them.
    volatile DWORD depth;                 // Periods outstanding.
    volatile DWORD open;                  // Device files not closed yet, as of the last RbtPlaySoundDevice.
    volatile DWORD violations;            // Requests outside harness/nt-host/engine/wave.h.
    BYTE captured[DeviceCapture];
};

// Updates `open` and returns the one device. What was captured before the call can then be read.
struct PlaySoundDevice *WINAPI RbtPlaySoundDevice(void);
