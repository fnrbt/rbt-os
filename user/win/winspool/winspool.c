// winspool.drv: the Win32 signatures, storage and lock around Winspool.fs, which implements the queue.
//
// One lock covers each call whole, its transport request included, so calls from several threads
// take effect one after the other. A successful call leaves the last error alone.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <winspool.h>
#include <stddef.h>
#include <stdint.h>

// transport.c, in an object of its own so that tests can replace it. Returns a Win32 error.
uint32_t PrintRequest(uint32_t op, uint32_t *job, const void *data, uint32_t bytes);

// Winspool.fs relies on this layout, and on those below.
static struct Spool {
    int64_t handle, generation, phase, reason;
    uint32_t job;
} spool;
#define AT(type, field, at) _Static_assert(offsetof(type, field) == (at), #type "." #field)
AT(struct Spool, generation, 8);
AT(struct Spool, phase, 16);
AT(struct Spool, reason, 24);
AT(struct Spool, job, 32);
AT(PRINTER_INFO_4W, pServerName, 8);
AT(PRINTER_INFO_4W, Attributes, 16);
AT(PRINTER_DEFAULTSW, DesiredAccess, 16);
AT(DOC_INFO_1W, pOutputFile, 8);
AT(DOC_INFO_1W, pDatatype, 16);
_Static_assert(sizeof(PRINTER_INFO_4A) == 24 && sizeof(PRINTER_INFO_4W) == 24, "PRINTER_INFO_4");
_Static_assert(PRINTER_ENUM_LOCAL == 2 && PRINTER_ATTRIBUTE_LOCAL == 0x40, "printer constants");

// Winspool.fs. Each returns a Win32 error. The last argument of the first two is scratch space for
// the job that PrintRequest always takes.
int64_t WINAPI RbtSpoolEnum(int64_t flags, int64_t level, BYTE *, int64_t size, DWORD *needed, DWORD *returned,
                            int64_t width, uint32_t *);
int64_t WINAPI RbtSpoolOpen(struct Spool *, const void *name, HANDLE *, const void *defaults, int64_t width, uint32_t *);
int64_t WINAPI RbtSpoolClose(struct Spool *, HANDLE);
int64_t WINAPI RbtSpoolUnload(struct Spool *);
int64_t WINAPI RbtSpoolStartDoc(struct Spool *, HANDLE, int64_t level, const void *info, int64_t width, DWORD *job);
int64_t WINAPI RbtSpoolStartPage(struct Spool *, HANDLE);
int64_t WINAPI RbtSpoolEndPage(struct Spool *, HANDLE);
int64_t WINAPI RbtSpoolWrite(struct Spool *, HANDLE, const void *, int64_t bytes, DWORD *written);
int64_t WINAPI RbtSpoolEndDoc(struct Spool *, HANDLE);
int64_t WINAPI RbtSpoolAbort(struct Spool *, HANDLE);

// Imported by Winspool.fs, whose foreign calls take and return 64-bit integers only.
int64_t WINAPI RbtSpoolRequest(int64_t op, int64_t job, int64_t data, int64_t bytes)
{
    return PrintRequest((uint32_t)op, (uint32_t *)(intptr_t)job, (const void *)(intptr_t)data, (uint32_t)bytes);
}

static CRITICAL_SECTION lock;

static DWORD enter(void)
{
    const DWORD last = GetLastError();
    EnterCriticalSection(&lock);
    return last;
}

static BOOL leave(DWORD last, int64_t error)
{
    LeaveCriticalSection(&lock);
    SetLastError(error ? (DWORD)error : last);
    return !error;
}

static BOOL enumerate(DWORD flags, DWORD level, BYTE *buffer, DWORD size, DWORD *needed, DWORD *returned, int width)
{
    uint32_t scratch = 0;
    const DWORD last = enter();
    return leave(last, RbtSpoolEnum(flags, level, buffer, size, needed, returned, width, &scratch));
}

static BOOL openPrinter(const void *name, HANDLE *printer, const void *defaults, int width)
{
    uint32_t scratch = 0;
    const DWORD last = enter();
    return leave(last, RbtSpoolOpen(&spool, name, printer, defaults, width, &scratch));
}

static DWORD startDocument(HANDLE printer, DWORD level, const void *info, int width)
{
    DWORD job = 0;
    const DWORD last = enter();
    leave(last, RbtSpoolStartDoc(&spool, printer, level, info, width, &job));
    return job;
}

BOOL WINAPI EnumPrintersA(DWORD flags, LPSTR, DWORD level, LPBYTE buffer, DWORD size, LPDWORD needed, LPDWORD returned)
{
    return enumerate(flags, level, buffer, size, needed, returned, sizeof(CHAR));
}

BOOL WINAPI EnumPrintersW(DWORD flags, LPWSTR, DWORD level, LPBYTE buffer, DWORD size, LPDWORD needed, LPDWORD returned)
{
    return enumerate(flags, level, buffer, size, needed, returned, sizeof(WCHAR));
}

BOOL WINAPI OpenPrinterA(LPSTR name, LPHANDLE printer, LPPRINTER_DEFAULTSA defaults)
{
    return openPrinter(name, printer, defaults, sizeof(CHAR));
}

BOOL WINAPI OpenPrinterW(LPWSTR name, LPHANDLE printer, LPPRINTER_DEFAULTSW defaults)
{
    return openPrinter(name, printer, defaults, sizeof(WCHAR));
}

DWORD WINAPI StartDocPrinterA(HANDLE printer, DWORD level, LPBYTE info)
{
    return startDocument(printer, level, info, sizeof(CHAR));
}

DWORD WINAPI StartDocPrinterW(HANDLE printer, DWORD level, LPBYTE info)
{
    return startDocument(printer, level, info, sizeof(WCHAR));
}

BOOL WINAPI WritePrinter(HANDLE printer, LPVOID data, DWORD bytes, LPDWORD written)
{
    const DWORD last = enter();
    return leave(last, RbtSpoolWrite(&spool, printer, data, bytes, written));
}

#define ON_PRINTER(name, entry) \
    BOOL WINAPI name(HANDLE printer) \
    { \
        const DWORD last = enter(); \
        return leave(last, entry(&spool, printer)); \
    }
ON_PRINTER(StartPagePrinter, RbtSpoolStartPage)
ON_PRINTER(EndPagePrinter, RbtSpoolEndPage)
ON_PRINTER(EndDocPrinter, RbtSpoolEndDoc)
ON_PRINTER(AbortPrinter, RbtSpoolAbort)
ON_PRINTER(ClosePrinter, RbtSpoolClose)

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) {
        InitializeCriticalSection(&lock);
        DisableThreadLibraryCalls(instance);
    } else if (reason == DLL_PROCESS_DETACH && !terminating) {
        RbtSpoolUnload(&spool); // When the whole process ends, its uncommitted job ends with it.
        DeleteCriticalSection(&lock);
    }
    return TRUE;
}
