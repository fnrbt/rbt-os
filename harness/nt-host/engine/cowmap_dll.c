/* The DLL that cowmap_probe.c carries as bytes, writes to W: and loads there. It
 * imports nothing. Its export gives the right answer only if the loader mapped
 * the code, relocated the pointer, kept .data writable and ran DllMain. */
#include <windows.h>

static const ULONG64 key = COWMAP_KEY;
static const ULONG64 *volatile relocated = &key;
static volatile ULONG attached;

__declspec(dllexport) ULONG64 WINAPI CowMapExport(ULONG64 challenge)
{
    return attached == 1 ? challenge ^ *relocated : 0;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    (void)instance;
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) ++attached;
    return TRUE;
}
