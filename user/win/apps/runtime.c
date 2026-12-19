#define _KERNEL32_
#define _CRTIMP
#include <windows.h>
#include <stdint.h>

__declspec(dllimport) void *NTAPI RtlAllocateHeap(void *,ULONG,SIZE_T);
__declspec(dllimport) BOOLEAN NTAPI RtlFreeHeap(void *,ULONG,void *);

HINSTANCE AppModuleBase(void) {
    BYTE *peb;
    __asm__("movq %%gs:0x60, %0" : "=r"(peb));
    return *(HINSTANCE *)(peb+0x10);
}
static void *process_heap(void) {
    BYTE *peb;
    __asm__("movq %%gs:0x60, %0" : "=r"(peb));
    return *(void **)(peb+0x30);
}
void *malloc(size_t size) { return RtlAllocateHeap(process_heap(),0,size); }
void free(void *p) { if (p) RtlFreeHeap(process_heap(),0,p); }

// RichEdit20W is supplied by the desktop projection itself. A load pins
// that provider, never searches an ambient directory or maps more code.
extern IMAGE_DOS_HEADER __ImageBase;
static unsigned richReferences;
HMODULE WINAPI LoadLibraryW(LPCWSTR path) {
    static const WCHAR rich[] = L"RICHED20.DLL";
    if (!path) { SetLastError(ERROR_INVALID_PARAMETER); return NULL; }
    for (unsigned i = 0; i < ARRAYSIZE(rich); ++i) {
        WCHAR c = path[i];
        if (c >= 'a' && c <= 'z') c -= 'a' - 'A';
        if (c != rich[i]) { SetLastError(ERROR_MOD_NOT_FOUND); return NULL; }
    }
    if (richReferences == UINT_MAX) { SetLastError(ERROR_TOO_MANY_OPEN_FILES); return NULL; }
    ++richReferences;
    return (HMODULE)&__ImageBase;
}
BOOL WINAPI FreeLibrary(HMODULE module) {
    if (module != (HMODULE)&__ImageBase || !richReferences) {
        SetLastError(ERROR_INVALID_HANDLE);
        return FALSE;
    }
    --richReferences;
    return TRUE;
}
UINT WINAPI GetProfileIntW(LPCWSTR section,LPCWSTR key,INT fallback) {
    (void)section; (void)key;
    SetLastError(ERROR_FILE_NOT_FOUND);
    return fallback;
}
BOOL WINAPI WriteProfileStringW(LPCWSTR section,LPCWSTR key,LPCWSTR value) {
    (void)section; (void)key; (void)value;
    SetLastError(ERROR_ACCESS_DENIED);
    return FALSE;
}
