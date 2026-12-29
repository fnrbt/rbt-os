// An application looking for recording and MCI devices, of which there are none, whatever the state of
// playback. It builds in two ways:
// - as a Win64 console program, from the SDK's headers and winmm.lib alone, to run on the built DLL;
// - natively by check.sh, where the simulated device also shows that playback is not disturbed.
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef __linux__
#include "host.h"
#endif
#include <windows.h>
#include <mmsystem.h>

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "absent.c:%d: %s\n", __LINE__, #condition); \
        exit(1); \
    } \
} while (0)
#define COUNT(array) (sizeof(array) / sizeof((array)[0]))

_Static_assert(sizeof(void *) == 8 && sizeof(WAVEHDR) == 48 && sizeof(WAVEINCAPSA) == 48 &&
               sizeof(MCI_OPEN_PARMSA) == 36 && sizeof(MCI_SYSINFO_PARMSA) == 28, "Win64 ABI");

enum { Canary = 0xa5 };

static const WAVEFORMATEX stereo = {WAVE_FORMAT_PCM, 2, 48000, 192000, 4, 16, 0};
static const WAVEFORMATEX mono = {WAVE_FORMAT_PCM, 1, 8000, 8000, 1, 8, 0}; // Playback has no such format.

static int is_canary(const void *data, size_t bytes)
{
    for (size_t i = 0; i < bytes; ++i)
        if (((const unsigned char *)data)[i] != Canary) return 0;
    return 1;
}

// --- waveIn -----------------------------------------------------------------

static volatile int callbacks;

static void WINAPI input_callback(HWAVEIN stream, UINT message, DWORD_PTR instance, DWORD_PTR first, DWORD_PTR second)
{
    (void)stream, (void)message, (void)instance, (void)first, (void)second;
    ++callbacks;
}

static MMRESULT open_input(UINT id, const WAVEFORMATEX *format, DWORD_PTR target, DWORD flags)
{
    HWAVEIN stream;
    memset(&stream, Canary, sizeof(stream));
    MMRESULT result = waveInOpen(&stream, id, format, target, 0, flags);
    CHECK(is_canary(&stream, sizeof(stream)));
    return result;
}

static void check_input_devices(HWAVEOUT playback)
{
    CHECK(waveInGetNumDevs() == 0);
    WAVEINCAPSA caps;
    memset(&caps, Canary, sizeof(caps));
    // The third would be zero if it were truncated.
    const UINT_PTR invalid[] = {0, 1, (UINT_PTR)1 << 32, 0xfffffffe, (UINT_PTR)playback};
    for (size_t i = 0; i < COUNT(invalid); ++i)
        CHECK(waveInGetDevCapsA(invalid[i], &caps, sizeof(caps)) == MMSYSERR_BADDEVICEID);
    CHECK(waveInGetDevCapsA(WAVE_MAPPER, &caps, sizeof(caps)) == MMSYSERR_NODRIVER);
    CHECK(waveInGetDevCapsA((UINT_PTR)-1, &caps, sizeof(caps)) == MMSYSERR_NODRIVER);
    CHECK(waveInGetDevCapsA(WAVE_MAPPER, NULL, sizeof(caps)) == MMSYSERR_INVALPARAM);
    CHECK(is_canary(&caps, sizeof(caps)));
}

static void check_input_open(void)
{
    HANDLE event = CreateEventW(NULL, FALSE, FALSE, NULL);
    CHECK(event);
    const DWORD_PTR function = (DWORD_PTR)input_callback;

    CHECK(open_input(WAVE_MAPPER, &stereo, 0, CALLBACK_NULL) == MMSYSERR_NODRIVER);
    CHECK(open_input(WAVE_MAPPER, &mono, 0, CALLBACK_NULL) == MMSYSERR_NODRIVER);
    CHECK(open_input(WAVE_MAPPER, &stereo, function, CALLBACK_FUNCTION) == MMSYSERR_NODRIVER);
    CHECK(open_input(WAVE_MAPPER, &stereo, (DWORD_PTR)event, CALLBACK_EVENT) == MMSYSERR_NODRIVER);
    CHECK(open_input(WAVE_MAPPER, &stereo, 0, WAVE_FORMAT_DIRECT | WAVE_ALLOWSYNC) == MMSYSERR_NODRIVER);
    CHECK(open_input(0, &stereo, function, CALLBACK_FUNCTION) == MMSYSERR_BADDEVICEID);
    CHECK(open_input(1, &stereo, 0, CALLBACK_NULL) == MMSYSERR_BADDEVICEID);

    CHECK(open_input(WAVE_MAPPER, &stereo, 0, WAVE_FORMAT_QUERY) == MMSYSERR_NODRIVER);
    CHECK(waveInOpen(NULL, WAVE_MAPPER, &stereo, 0, 0, WAVE_FORMAT_QUERY) == MMSYSERR_NODRIVER);
    CHECK(waveInOpen(NULL, 0, &stereo, 0, 0, WAVE_FORMAT_QUERY) == MMSYSERR_BADDEVICEID);
    CHECK(open_input(WAVE_MAPPER, NULL, 0, WAVE_FORMAT_QUERY) == MMSYSERR_INVALPARAM);

    CHECK(open_input(WAVE_MAPPER, NULL, 0, CALLBACK_NULL) == MMSYSERR_INVALPARAM);
    CHECK(waveInOpen(NULL, WAVE_MAPPER, &stereo, 0, 0, CALLBACK_NULL) == MMSYSERR_INVALPARAM);
    CHECK(open_input(WAVE_MAPPER, &stereo, 0, CALLBACK_FUNCTION) == MMSYSERR_INVALPARAM);
    CHECK(open_input(WAVE_MAPPER, &stereo, 0, CALLBACK_EVENT) == MMSYSERR_INVALPARAM);
    CHECK(open_input(WAVE_MAPPER, &stereo, 0, 0x80000000) == MMSYSERR_INVALFLAG);

    const DWORD mapped[] = {
        WAVE_MAPPED, WAVE_MAPPED_DEFAULT_COMMUNICATION_DEVICE, WAVE_MAPPED | WAVE_MAPPED_DEFAULT_COMMUNICATION_DEVICE,
    };
    for (size_t i = 0; i < COUNT(mapped); ++i) {
        const DWORD kinds[] = {mapped[i], mapped[i] | WAVE_FORMAT_QUERY};
        for (size_t j = 0; j < COUNT(kinds); ++j) {
            CHECK(open_input(0, &stereo, 0, kinds[j]) == MMSYSERR_BADDEVICEID);
            CHECK(open_input(1, &stereo, 0, kinds[j]) == MMSYSERR_BADDEVICEID);
            CHECK(open_input(WAVE_MAPPER, &stereo, 0, kinds[j]) == MMSYSERR_NODRIVER);
        }
    }

    // Message modes are valid, and a query does not need them. A missing device comes first.
    const DWORD messages[] = {CALLBACK_WINDOW, CALLBACK_THREAD};
    for (size_t i = 0; i < COUNT(messages); ++i) {
        CHECK(open_input(WAVE_MAPPER, &stereo, 1, messages[i]) == MMSYSERR_NOTSUPPORTED);
        CHECK(open_input(WAVE_MAPPER, &stereo, 1, messages[i] | WAVE_FORMAT_QUERY) == MMSYSERR_NODRIVER);
        CHECK(open_input(0, &stereo, 1, messages[i]) == MMSYSERR_BADDEVICEID);
    }
    const DWORD reserved[] = {0x40000, 0x60000, 0x70000};
    for (size_t i = 0; i < COUNT(reserved); ++i) {
        CHECK(open_input(WAVE_MAPPER, &stereo, 1, reserved[i]) == MMSYSERR_INVALFLAG);
        CHECK(open_input(WAVE_MAPPER, &stereo, 1, reserved[i] | WAVE_FORMAT_QUERY) == MMSYSERR_INVALFLAG);
        CHECK(open_input(0, &stereo, 1, reserved[i]) == MMSYSERR_INVALFLAG);
    }

    CHECK(callbacks == 0 && WaitForSingleObject(event, 0) == WAIT_TIMEOUT);
    CloseHandle(event);
}

static void check_input_handles(HWAVEOUT playback)
{
    MMRESULT (WINAPI *const calls[])(HWAVEIN) = {waveInStart, waveInReset, waveInClose};
    MMRESULT (WINAPI *const headerCalls[])(HWAVEIN, LPWAVEHDR, UINT) = {
        waveInPrepareHeader, waveInAddBuffer, waveInUnprepareHeader,
    };
    const HWAVEIN handles[] = {NULL, (HWAVEIN)(UINT_PTR)1, (HWAVEIN)(UINT_PTR)-1, (HWAVEIN)playback};
    const DWORD states[] = {0, WHDR_PREPARED, WHDR_PREPARED | WHDR_INQUEUE, WHDR_PREPARED | WHDR_DONE};
    char data[64];
    memset(data, Canary, sizeof(data));

    for (size_t i = 0; i < COUNT(handles); ++i) {
        for (size_t j = 0; j < COUNT(calls); ++j) CHECK(calls[j](handles[i]) == MMSYSERR_INVALHANDLE);
        for (size_t j = 0; j < COUNT(headerCalls); ++j) {
            CHECK(headerCalls[j](handles[i], NULL, sizeof(WAVEHDR)) == MMSYSERR_INVALPARAM);
            for (size_t k = 0; k < COUNT(states); ++k) {
                WAVEHDR header, before;
                memset(&header, Canary, sizeof(header));
                header.lpData = data;
                header.dwBufferLength = sizeof(data);
                header.dwFlags = states[k];
                before = header;
                CHECK(headerCalls[j](handles[i], &header, sizeof(header) - 1) == MMSYSERR_INVALPARAM);
                CHECK(headerCalls[j](handles[i], &header, sizeof(header)) == MMSYSERR_INVALHANDLE);
                CHECK(!memcmp(&header, &before, sizeof(header)));
            }
        }
    }
    CHECK(is_canary(data, sizeof(data)));
}

// --- MCI --------------------------------------------------------------------

static MCIERROR open_mci(DWORD flags, LPCSTR type, LPCSTR element, LPCSTR alias)
{
    MCI_OPEN_PARMSA parameters, before;
    memset(&parameters, Canary, sizeof(parameters)); // Includes the device ID.
    parameters.lpstrDeviceType = type;
    parameters.lpstrElementName = element;
    parameters.lpstrAlias = alias;
    before = parameters;
    MCIERROR result = mciSendCommandA(0, MCI_OPEN, flags, (DWORD_PTR)&parameters);
    CHECK(!memcmp(&parameters, &before, sizeof(parameters)));
    return result;
}

static LPCSTR type_number(DWORD number)
{
    return (LPCSTR)(DWORD_PTR)number;
}

static void check_mci_open(void)
{
    const DWORD number = MCI_OPEN_TYPE | MCI_OPEN_TYPE_ID;
    CHECK(mciSendCommandA(0, MCI_OPEN, MCI_OPEN_TYPE, 0) == MCIERR_NULL_PARAMETER_BLOCK);

    for (DWORD type = MCI_DEVTYPE_FIRST; type <= MCI_DEVTYPE_LAST; ++type)
        CHECK(open_mci(number, type_number(type), NULL, NULL) == MCIERR_DEVICE_NOT_INSTALLED);
    CHECK(open_mci(number | MCI_OPEN_SHAREABLE | MCI_WAIT, type_number(MCI_DEVTYPE_CD_AUDIO | 1 << 16), NULL, NULL) ==
          MCIERR_DEVICE_NOT_INSTALLED); // The second such device.
    CHECK(open_mci(number | MCI_OPEN_ELEMENT, type_number(MCI_DEVTYPE_CD_AUDIO), "D:", NULL) ==
          MCIERR_DEVICE_NOT_INSTALLED);
    CHECK(open_mci(number, type_number(MCI_DEVTYPE_FIRST_USER), NULL, NULL) == MCIERR_DEVICE_NOT_INSTALLED);
    CHECK(open_mci(number, type_number(0), NULL, NULL) == MCIERR_BAD_INTEGER);
    CHECK(open_mci(number, type_number(MCI_DEVTYPE_FIRST - 1), NULL, NULL) == MCIERR_BAD_INTEGER);
    CHECK(open_mci(number, type_number(MCI_DEVTYPE_LAST + 1), NULL, NULL) == MCIERR_BAD_INTEGER);

    CHECK(open_mci(MCI_OPEN_TYPE, "cdaudio", NULL, NULL) == MCIERR_DEVICE_NOT_INSTALLED);
    CHECK(open_mci(MCI_OPEN_TYPE | MCI_NOTIFY, "cdaudio", NULL, NULL) == MCIERR_DEVICE_NOT_INSTALLED);
    CHECK(open_mci(MCI_OPEN_TYPE | MCI_OPEN_ELEMENT | MCI_OPEN_ALIAS, "waveaudio", "a.wav", "a") ==
          MCIERR_DEVICE_NOT_INSTALLED);
    CHECK(open_mci(MCI_OPEN_TYPE | MCI_OPEN_ELEMENT | MCI_OPEN_ELEMENT_ID, "waveaudio", type_number(1), NULL) ==
          MCIERR_DEVICE_NOT_INSTALLED);
    CHECK(open_mci(MCI_OPEN_TYPE | 0x10000, "waveaudio", NULL, NULL) == MCIERR_DEVICE_NOT_INSTALLED);
    CHECK(open_mci(MCI_OPEN_TYPE, "", NULL, NULL) == MCIERR_INVALID_DEVICE_NAME);
    CHECK(open_mci(MCI_OPEN_TYPE, NULL, NULL, NULL) == MCIERR_NULL_PARAMETER_BLOCK);
    CHECK(open_mci(MCI_OPEN_TYPE | MCI_OPEN_ELEMENT, "waveaudio", NULL, NULL) == MCIERR_NULL_PARAMETER_BLOCK);
    CHECK(open_mci(MCI_OPEN_TYPE | MCI_OPEN_ALIAS, "waveaudio", NULL, NULL) == MCIERR_NULL_PARAMETER_BLOCK);

    CHECK(open_mci(MCI_OPEN_ELEMENT, NULL, "a.wav", NULL) == MCIERR_EXTENSION_NOT_FOUND);
    CHECK(open_mci(MCI_OPEN_ELEMENT, NULL, "", NULL) == MCIERR_FILENAME_REQUIRED);
    CHECK(open_mci(MCI_OPEN_ELEMENT, NULL, NULL, NULL) == MCIERR_NULL_PARAMETER_BLOCK);

    CHECK(open_mci(0, "cdaudio", "a.wav", NULL) == MCIERR_MISSING_DEVICE_NAME);
    CHECK(open_mci(MCI_OPEN_ELEMENT | MCI_OPEN_ELEMENT_ID, NULL, type_number(1), NULL) == MCIERR_MISSING_DEVICE_NAME);
    CHECK(open_mci(MCI_OPEN_TYPE_ID, type_number(MCI_DEVTYPE_CD_AUDIO), NULL, NULL) == MCIERR_MISSING_PARAMETER);
    CHECK(open_mci(MCI_OPEN_TYPE | MCI_OPEN_ELEMENT_ID, "cdaudio", type_number(1), NULL) == MCIERR_MISSING_PARAMETER);
    CHECK(open_mci(MCI_OPEN_TYPE | MCI_FROM, "cdaudio", NULL, NULL) == MCIERR_UNRECOGNIZED_KEYWORD);
}

// Ask with a misaligned buffer said to be of this size. Only success may change it, and only to a
// binary zero.
static MCIERROR query(MCIDEVICEID device, DWORD flags, UINT type, DWORD bytes)
{
    unsigned char buffer[16];
    memset(buffer, Canary, sizeof(buffer));
    MCI_SYSINFO_PARMSA parameters, before;
    memset(&parameters, 0, sizeof(parameters));
    parameters.lpstrReturn = (LPSTR)buffer + 1;
    parameters.dwRetSize = bytes;
    parameters.dwNumber = 1;
    parameters.wDeviceType = type;
    before = parameters;
    MCIERROR result = mciSendCommandA(device, MCI_SYSINFO, flags, (DWORD_PTR)&parameters);
    CHECK(!memcmp(&parameters, &before, sizeof(parameters)));
    if (!result) {
        CHECK(!buffer[1] && !buffer[2] && !buffer[3] && !buffer[4]);
        memset(buffer + 1, Canary, sizeof(DWORD));
    }
    CHECK(is_canary(buffer, sizeof(buffer)));
    return result;
}

static void check_mci_inventory(void)
{
    const DWORD kinds[] = {0, MCI_SYSINFO_OPEN}; // Installed, or open.
    const DWORD size = sizeof(DWORD);
    for (size_t i = 0; i < COUNT(kinds); ++i) {
        const DWORD quantity = MCI_SYSINFO_QUANTITY | kinds[i], name = MCI_SYSINFO_NAME | kinds[i];
        CHECK(query(MCI_ALL_DEVICE_ID, quantity, 0, size) == 0);
        CHECK(query(MCI_ALL_DEVICE_ID, quantity | MCI_WAIT, 0, size + 5) == 0);
        for (UINT type = MCI_DEVTYPE_FIRST; type <= MCI_DEVTYPE_LAST; ++type)
            CHECK(query(0, quantity, type, size) == 0);
        CHECK(query(MCI_ALL_DEVICE_ID, quantity, 0, size - 1) == MCIERR_PARAM_OVERFLOW);
        CHECK(query(MCI_ALL_DEVICE_ID, quantity | MCI_NOTIFY, 0, size) == MCIERR_UNSUPPORTED_FUNCTION);
        CHECK(query(MCI_ALL_DEVICE_ID, name, 0, 15) == MCIERR_OUTOFRANGE);
        CHECK(query(0, name, MCI_DEVTYPE_CD_AUDIO, 15) == MCIERR_OUTOFRANGE);
    }
    CHECK(query(0, MCI_SYSINFO_INSTALLNAME, 0, 15) == MCIERR_INVALID_DEVICE_NAME);
    CHECK(query(1, MCI_SYSINFO_INSTALLNAME, 0, 15) == MCIERR_INVALID_DEVICE_NAME);
    CHECK(query(MCI_ALL_DEVICE_ID, MCI_SYSINFO_INSTALLNAME, 0, 15) == MCIERR_CANNOT_USE_ALL);
    CHECK(query(1, MCI_SYSINFO_INSTALLNAME | MCI_SYSINFO_OPEN, 0, 15) == MCIERR_FLAGS_NOT_COMPATIBLE);
    CHECK(query(0, MCI_SYSINFO_QUANTITY | MCI_SYSINFO_NAME, 0, 15) == MCIERR_FLAGS_NOT_COMPATIBLE);
    CHECK(query(0, 0, 0, 15) == MCIERR_MISSING_PARAMETER);
    CHECK(query(0, MCI_SYSINFO_OPEN, 0, 15) == MCIERR_MISSING_PARAMETER);
    CHECK(query(0, MCI_SYSINFO_QUANTITY | 0x1000, 0, 15) == MCIERR_UNRECOGNIZED_KEYWORD);

    CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, MCI_SYSINFO, MCI_SYSINFO_QUANTITY, 0) == MCIERR_NULL_PARAMETER_BLOCK);
    MCI_SYSINFO_PARMSA parameters;
    memset(&parameters, 0, sizeof(parameters));
    parameters.dwRetSize = size;
    parameters.dwNumber = 1;
    const DWORD queries[] = {
        MCI_SYSINFO_QUANTITY, MCI_SYSINFO_QUANTITY | MCI_SYSINFO_OPEN,
        MCI_SYSINFO_NAME, MCI_SYSINFO_NAME | MCI_SYSINFO_OPEN, MCI_SYSINFO_INSTALLNAME,
    };
    for (size_t i = 0; i < COUNT(queries); ++i) {
        CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, MCI_SYSINFO, queries[i], (DWORD_PTR)&parameters) ==
              MCIERR_PARAM_OVERFLOW);
        CHECK(mciSendCommandA(1, MCI_SYSINFO, queries[i], (DWORD_PTR)&parameters) == MCIERR_PARAM_OVERFLOW);
    }
}

static void check_mci_devices(void)
{
    const UINT messages[] = {MCI_PLAY, MCI_STOP, MCI_SET, MCI_STATUS};
    const MCIDEVICEID devices[] = {0, 1, 0xfffe};
    for (size_t i = 0; i < COUNT(messages); ++i) {
        for (size_t j = 0; j < COUNT(devices); ++j)
            CHECK(mciSendCommandA(devices[j], messages[i], 0, 0) == MCIERR_INVALID_DEVICE_ID);
        CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, messages[i], 0, 0) == MCIERR_CANNOT_USE_ALL);
    }
    CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, DRV_MCI_FIRST - 1, 0, 0) == MCIERR_UNRECOGNIZED_COMMAND);
    CHECK(mciSendCommandA(1, MCI_LAST + 1, 0, 0) == MCIERR_UNRECOGNIZED_COMMAND);

    // Closing all succeeds as often as it is asked, and a failed open leaves nothing to close.
    MCI_GENERIC_PARMS generic = {0};
    for (int i = 0; i < 2; ++i) {
        CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, MCI_CLOSE, 0, 0) == 0);
        CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, MCI_CLOSE, MCI_WAIT, (DWORD_PTR)&generic) == 0);
        CHECK(open_mci(MCI_OPEN_TYPE, "cdaudio", NULL, NULL) == MCIERR_DEVICE_NOT_INSTALLED);
        CHECK(query(MCI_ALL_DEVICE_ID, MCI_SYSINFO_QUANTITY | MCI_SYSINFO_OPEN, 0, sizeof(DWORD)) == 0);
        CHECK(mciSendCommandA(1, MCI_PLAY, MCI_NOTIFY, (DWORD_PTR)&generic) == MCIERR_INVALID_DEVICE_ID);
        CHECK(mciSendCommandA(1, MCI_CLOSE, 0, 0) == MCIERR_INVALID_DEVICE_ID);
    }
    CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, MCI_CLOSE, MCI_NOTIFY, 0) == MCIERR_NULL_PARAMETER_BLOCK);
    CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, MCI_CLOSE, MCI_NOTIFY, (DWORD_PTR)&generic) == MCIERR_UNSUPPORTED_FUNCTION);
    CHECK(mciSendCommandA(MCI_ALL_DEVICE_ID, MCI_CLOSE, MCI_FROM, 0) == MCIERR_UNRECOGNIZED_KEYWORD);
}

// --- with and without playback ----------------------------------------------

// `playback` is an open waveOut stream, or NULL.
static void check_absent(HWAVEOUT playback)
{
    check_input_devices(playback);
    check_input_open();
    check_input_handles(playback);
    check_mci_open();
    check_mci_inventory();
    check_mci_devices();
}

static HWAVEOUT open_playback(void)
{
    HWAVEOUT stream = NULL;
    return waveOutOpen(&stream, WAVE_MAPPER, &stereo, 0, 0, CALLBACK_NULL) == MMSYSERR_NOERROR ? stream : NULL;
}

#ifdef __linux__

static void check_active_playback(void)
{
    static int16_t samples[256][2];
    for (int i = 0; i < 256; ++i) samples[i][0] = (int16_t)(i * 100), samples[i][1] = (int16_t)(i * -50);
    host_hold();
    HWAVEOUT playback = open_playback();
    CHECK(playback);
    _Alignas(DWORD_PTR) WAVEHDR header = {.lpData = (char *)samples, .dwBufferLength = sizeof(samples)};
    CHECK(waveOutPrepareHeader(playback, &header, sizeof(header)) == MMSYSERR_NOERROR);
    CHECK(waveOutWrite(playback, &header, sizeof(header)) == MMSYSERR_NOERROR);
    int tries = 10000;
    while (host.depth != 1 && --tries) Sleep(1);
    CHECK(tries);

    int handles = host.handles, modules = host.modules;
    check_absent(playback);
    CHECK(host.handles == handles && host.modules == modules);
    CHECK(host.submissions == 1 && host.depth == 1 && host.consumed == 0);
    CHECK((header.dwFlags & (WHDR_INQUEUE | WHDR_DONE)) == WHDR_INQUEUE);

    host.hold = false; // The stream still works. Reset waits for what was submitted.
    CHECK(waveOutReset(playback) == MMSYSERR_NOERROR);
    CHECK((header.dwFlags & (WHDR_INQUEUE | WHDR_DONE)) == WHDR_DONE);
    CHECK(host.consumed == sizeof(samples) && !memcmp(host.captured, samples, sizeof(samples)));
    CHECK(waveOutClose(playback) == MMSYSERR_NOERROR);
}

static void check_untouched(void)
{
    CHECK(host.handles == 0 && host.modules == 0 && host.violations == 0);
}

int main(void)
{
    CHECK(DllMain(NULL, DLL_PROCESS_ATTACH, NULL));
    host.granted = false;
    CHECK(waveOutGetNumDevs() == 0 && !open_playback());
    check_absent(NULL);
    check_untouched();
    puts("PASS playback denied");

    host.granted = true;
    CHECK(waveOutGetNumDevs() == 1);
    check_absent(NULL);
    check_untouched();
    CHECK(host.submissions == 0);
    puts("PASS playback granted");

    check_active_playback();
    check_untouched();
    puts("PASS playback active");
    CHECK(DllMain(NULL, DLL_PROCESS_DETACH, NULL));
}

#else

int main(void)
{
    check_absent(NULL);
    puts("PASS without a playback stream");
    HWAVEOUT playback = open_playback();
    if (playback) {
        check_absent(playback);
        CHECK(waveOutClose(playback) == MMSYSERR_NOERROR);
        puts("PASS with a playback stream");
    } else {
        puts("SKIP with a playback stream: there is no playback device");
    }
    return 0;
}

#endif
