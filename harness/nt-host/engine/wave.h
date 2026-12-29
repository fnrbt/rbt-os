#pragma once

/* METHOD_BUFFERED, FILE_ANY_ACCESS. Lengths not listed must be zero.
 * PROBE:  succeeds only while the audio grant is available.
 * CLAIM:  makes this file the exclusive owner, required by the next two.
 *         STATUS_DEVICE_BUSY while a previous owner's audio is unfinished.
 * SUBMIT: input is 4..4096 bytes of whole S16LE stereo 48 kHz frames.
 *         STATUS_DEVICE_BUSY while four submissions are outstanding.
 * POLL:   output is one DWORD. Consumes the oldest completed period and
 *         reports its byte count, once per poll, or 0 while there is none. */
#define IOCTL_RBT_WAVE_PROBE  0x222000u
#define IOCTL_RBT_WAVE_CLAIM  0x222004u
#define IOCTL_RBT_WAVE_SUBMIT 0x222008u
#define IOCTL_RBT_WAVE_POLL   0x22200cu

/* Publish \\.\RbtWave if this instance has the audio grant. Audio is
 * optional: absence and failure leave the desktop without the device. */
VOID NTAPI RbtStartWave(VOID);
