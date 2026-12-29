// The parts of Windows beside KERNEL32 that the native tests need: ADVAPI32's registry, in memory,
// and what OLE32 makes of it.
#pragma once
#include "../../dsound/tests/bridge.h"

extern struct System {
    const WCHAR *modulePath; // What GetModuleFileNameW gives.
    int failIn;              // Let the nth registry write from now fail, if positive.
    int openKeys;
    int writes;              // Attempts to create, set or delete anything,
    int persistentWrites;    // and those to create or set something that is not volatile.
} windows;

void registry_reset(BOOL isVolatile); // Only HKLM\SOFTWARE\Classes\CLSID
// The class as ../../../../harness/nt-host/engine/registry.c publishes it before any program runs: volatile
// keys, no owner, and nothing in the class's own key. It does not count as a write.
#define TRUSTED_SERVER L"C:\\ReactOS\\System32\\xaudio2_7.dll"
void registry_publish_trusted(void);
BOOL registry_is_trusted(void);       // Is it there, exactly so, with nothing else but the four keys?
int registry_keys(void);              // How many keys there are, with these four
BOOL registry_volatile(const WCHAR *path);
BOOL text_is(const WCHAR *a, const WCHAR *b);
