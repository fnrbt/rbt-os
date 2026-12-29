// The KERNEL32 functions of ../../kernel32.def, on the pthread objects of host.c. A
// function missing here fails the link.
#include "consumer.h"

BOOL threadCallsDisabled; // consumer.c delivers thread notifications unless this is set.

HANDLE WINAPI CreateEventW(LPSECURITY_ATTRIBUTES attributes, BOOL manual, BOOL signaled, LPCWSTR name)
{
    if (attributes || name) return NULL; // Not provided here, so do not pretend.
    return (HANDLE)host->createEvent(manual, signaled);
}

BOOL WINAPI SetEvent(HANDLE event) { return host->setEvent((INT64)event); }
BOOL WINAPI CloseHandle(HANDLE handle) { return host->closeHandle((INT64)handle); }
DWORD WINAPI WaitForSingleObject(HANDLE event, DWORD ms) { return host->wait((INT64)event, ms); }
DWORD WINAPI GetTickCount(void) { return (DWORD)host->control(Milliseconds, 0); }

void WINAPI InitializeCriticalSection(LPCRITICAL_SECTION s) { host->section(SectionCreate, (void **)s); }
void WINAPI EnterCriticalSection(LPCRITICAL_SECTION s) { host->section(SectionEnter, (void **)s); }
void WINAPI LeaveCriticalSection(LPCRITICAL_SECTION s) { host->section(SectionLeave, (void **)s); }
void WINAPI DeleteCriticalSection(LPCRITICAL_SECTION s) { host->section(SectionDelete, (void **)s); }

BOOL WINAPI DisableThreadLibraryCalls(HMODULE module)
{
    if (module != (HMODULE)&__ImageBase) return FALSE;
    threadCallsDisabled = TRUE;
    return TRUE;
}
