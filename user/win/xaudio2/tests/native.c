// Run proof.c outside a guest: the few functions it needs beyond bridge.c and system.c, a device
// that takes real time, and its recording on file descriptor 3.
//
// NativeMain runs it with the class published as the guest does it, and MissingMain without. Neither run
// may write to the registry.
#define _KERNEL32_
#define _OLE32_
#include "system.h"
#include <objbase.h>

#define host (*bridge->host)

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID);
BOOL WINAPI WaveDllMain(HINSTANCE, DWORD, LPVOID);
void WINAPI ProofMain(void);

static atomic_bool done;
static HANDLE pacer;
static BOOL published;

// The device finishes a period, of 21 ms, when the audio up to its end would have been heard.
static DWORD WINAPI pace_device(LPVOID unused)
{
    (void)unused;
    DWORD start = GetTickCount();
    while (!done) {
        if (!host.bytes) start = GetTickCount();
        host.hold = host.consumed / 192 + 21 > GetTickCount() - start;
        Sleep(1);
    }
    host.hold = false;
    return 0;
}

static int64_t linux_call(int64_t number, int64_t a, int64_t b, int64_t c)
{
    int64_t result;
    __asm__ volatile("syscall" : "=a"(result) : "a"(number), "D"(a), "S"(b), "d"(c) : "rcx", "r11", "memory");
    return result;
}

void WINAPI ExitProcess(UINT status)
{
    if (!published) {
        if (status != (2u << 16 | (REGDB_E_CLASSNOTREG & 0xffff))) // CREATE
            bridge->fail((int)(status >> 16), "not CREATE's REGDB_E_CLASSNOTREG, without a registration");
        if (host.handles || host.modules || host.violations || host.bytes || *bridge->blocks || windows.openKeys ||
            windows.writes || registry_keys() != 4)
            bridge->fail(__LINE__, "proof.c did something without a registration");
        bridge->pass("proof.c exits with REGDB_E_CLASSNOTREG if nothing has registered the class");
        for (;;) linux_call(231, 0, 0, 0);
    }
    if (status) bridge->fail((int)(status >> 16), "the stage of proof.c with this number");
    done = true;
    WaitForSingleObject(pacer, INFINITE);
    CloseHandle(pacer);
    if (host.handles || host.modules || host.violations || *bridge->blocks || windows.openKeys)
        bridge->fail(__LINE__, "proof.c left something behind");
    if (windows.writes || !registry_is_trusted()) bridge->fail(__LINE__, "proof.c changed the registry");
    for (DWORD at = 0; at < host.bytes;) {
        const int64_t written = linux_call(1, 3, (int64_t)(uintptr_t)(host.captured + at), host.bytes - at);
        if (written <= 0) bridge->fail(__LINE__, "cannot write the recording to descriptor 3");
        at += (DWORD)written;
    }
    bridge->pass("proof.c exits with status 0");
    for (;;) linux_call(231, 0, 0, 0);
}

HRESULT WINAPI CoInitializeEx(LPVOID reserved, DWORD model) { return (void)reserved, (void)model, S_OK; }
void WINAPI CoUninitialize(void) {}

int WINAPI NativeMain(const struct Bridge *given)
{
    bridge = given;
    registry_reset(FALSE); // As with a disk for the hive: only the class is volatile.
    registry_publish_trusted();
    published = TRUE;
    WaveDllMain((HINSTANCE)0x10000, DLL_PROCESS_ATTACH, NULL);
    DllMain((HINSTANCE)0x10000, DLL_PROCESS_ATTACH, NULL);
    pacer = CreateThread(NULL, 0, pace_device, NULL, 0, NULL);
    ProofMain();
    return 1;
}

int WINAPI MissingMain(const struct Bridge *given)
{
    bridge = given;
    registry_reset(FALSE);
    WaveDllMain((HINSTANCE)0x10000, DLL_PROCESS_ATTACH, NULL);
    DllMain((HINSTANCE)0x10000, DLL_PROCESS_ATTACH, NULL);
    ProofMain();
    return 1;
}
