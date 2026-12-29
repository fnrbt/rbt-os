// The entry point of a test image, and the KERNEL32 functions of ../../kernel32.def on host.c. A
// function missing here fails the link. With GUEST, the program under test is ../guest/guest.c.
#include "consumer.h"

const struct Host *host;
extern IMAGE_DOS_HEADER __ImageBase;
BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID);

int64_t WINAPI RbtResourceCall(int64_t service, int64_t op, void *buffer, int64_t length)
{
    return host->resource(service, op, buffer, length);
}

LPVOID WINAPI HeapAlloc(HANDLE heap, DWORD flags, SIZE_T size)
{
    CHECK(heap == GetProcessHeap() && flags == HEAP_ZERO_MEMORY);
    return host->alloc(size);
}
BOOL WINAPI HeapFree(HANDLE heap, DWORD flags, LPVOID at)
{
    CHECK(heap == GetProcessHeap() && !flags);
    return host->free(at);
}
HANDLE WINAPI GetProcessHeap(void) { return (HANDLE)0x4850; }
void WINAPI SetLastError(DWORD error) { host->setError(error); }
DWORD WINAPI GetLastError(void) { return host->getError(); }
void WINAPI ExitProcess(UINT code)
{
    host->exit(code);
    __builtin_unreachable();
}
BOOL WINAPI DisableThreadLibraryCalls(HMODULE module) { return module == (HMODULE)&__ImageBase; }
void WINAPI InitializeCriticalSection(LPCRITICAL_SECTION s) { host->section(SectionCreate, (void **)s); }
void WINAPI EnterCriticalSection(LPCRITICAL_SECTION s) { host->section(SectionEnter, (void **)s); }
void WINAPI LeaveCriticalSection(LPCRITICAL_SECTION s) { host->section(SectionLeave, (void **)s); }
void WINAPI DeleteCriticalSection(LPCRITICAL_SECTION s) { host->section(SectionDelete, (void **)s); }

#if GUEST
void WINAPI GuestMain(void);
static void run(void) { GuestMain(); }
#endif

void WINAPI TestMain(const struct Host *given)
{
    host = given;
    CHECK(DllMain((HINSTANCE)&__ImageBase, DLL_PROCESS_ATTACH, NULL));
    run();
    CHECK(host->allocations() == 0); // run left nothing behind,
    CHECK(CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, 0, NULL));
    CHECK(host->allocations() == 1);
    CHECK(DllMain((HINSTANCE)&__ImageBase, DLL_PROCESS_DETACH, NULL));
    CHECK(host->allocations() == 0); // and unloading frees what a user forgot.
}
