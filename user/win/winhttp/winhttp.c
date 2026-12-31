// winhttp.dll: the Win64 signatures and Win32 calls around WinHttp.fs.
//
// Only synchronous sessions exist. This is a private DLL of one application, not a replacement
// for the system's: a function missing from winhttp.def fails the application's load, and an
// unsupported use of one that is here fails with an error. Nothing falls back to another library.
#define WIN32_LEAN_AND_MEAN
#define _WINHTTP_INTERNAL_ // Define these functions instead of importing them.
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <winhttp.h>

// Laid out by WinHttp.fs: 32 slots of 4736 bytes, plus RingBase (8 bytes + pad) at 151552.
static int64_t state[(32 * 4736 + 16) / 8];
static CRITICAL_SECTION lock;

// WinHttp.fs. Each returns a result >= 0 or a negated error.
int64_t WINAPI RbtHttpOpen(int64_t *, const WCHAR *agent, int64_t access, int64_t proxy, int64_t flags);
int64_t WINAPI RbtHttpConnect(int64_t *, int64_t session, const WCHAR *host, int64_t port);
int64_t WINAPI RbtHttpOpenRequest(int64_t *, int64_t connection, const WCHAR *verb, const WCHAR *target, int64_t flags);
int64_t WINAPI RbtHttpAgent(int64_t *, int64_t request, const WCHAR *name);
int64_t WINAPI RbtHttpHeader(int64_t *, int64_t request, int64_t comma, const WCHAR *name, const WCHAR *value);
int64_t WINAPI RbtHttpHeaders(int64_t *, int64_t request, const WCHAR *lines, int64_t length, int64_t modifiers);
int64_t WINAPI RbtHttpSend(int64_t *, int64_t request, const void *data, int64_t length, int64_t total);
int64_t WINAPI RbtHttpWrite(int64_t *, int64_t request, const void *data, int64_t length);
int64_t WINAPI RbtHttpReceive(int64_t *, int64_t request);
int64_t WINAPI RbtHttpQuery(int64_t *, int64_t request, int64_t info, const WCHAR *name, void *buffer, DWORD *length, DWORD *index);
int64_t WINAPI RbtHttpAvailable(int64_t *, int64_t request);
int64_t WINAPI RbtHttpRead(int64_t *, int64_t request, void *buffer, int64_t length);
int64_t WINAPI RbtHttpSetOption(int64_t *, int64_t handle, int64_t option, int64_t value);
int64_t WINAPI RbtHttpGetOption(int64_t *, int64_t handle, int64_t option);
int64_t WINAPI RbtHttpSetTimeouts(int64_t *, int64_t handle, int64_t connect, int64_t send, int64_t receive);
int64_t WINAPI RbtHttpClose(int64_t *, int64_t handle);
int64_t WINAPI RbtHttpCloseAll(int64_t *);
int64_t WINAPI RbtHttpAttachRing(int64_t *, void *ring);

// --- imported by WinHttp.fs as win64:NAME --------------------------------------

int64_t WINAPI RbtHttpLock(int64_t unused) { (void)unused; EnterCriticalSection(&lock); return 0; }
int64_t WINAPI RbtHttpUnlock(int64_t unused) { (void)unused; LeaveCriticalSection(&lock); return 0; }
int64_t WINAPI RbtHttpTicks(int64_t unused) { (void)unused; return GetTickCount(); }
int64_t WINAPI RbtHttpSleep(int64_t milliseconds) { Sleep((DWORD)milliseconds); return 0; }

// Doorbell-only wakeup over RingLink (0x10B0) for zero-copy SPSC rbt_ring WinHTTP transfers.
int64_t WINAPI RbtHttpDoorbell(int64_t op, int64_t arg1, int64_t arg2)
{
    int64_t ret = 0x10B0;
    register int64_t r10 __asm__("r10") = op;
    register int64_t rdx __asm__("rdx") = arg1;
    register int64_t r8 __asm__("r8") = arg2;
    __asm__ volatile("syscall" : "+a"(ret) : "r"(r10), "r"(rdx), "r"(r8) : "rcx", "r11", "memory");
    return ret;
}

// --- results --------------------------------------------------------------------

static BOOL finish(int64_t result)
{
    if (result < 0) SetLastError((DWORD)-result);
    return result >= 0;
}

static HINTERNET handle(int64_t result) { return finish(result) ? (HINTERNET)(intptr_t)result : NULL; }
static BOOL invalid(void) { return finish(-ERROR_INVALID_PARAMETER); }

// A transfer reports its size; a failed one reports 0.
static BOOL count(int64_t result, LPDWORD size)
{
    *size = result < 0 ? 0 : (DWORD)result;
    return finish(result);
}

// --- exports --------------------------------------------------------------------

HINTERNET WINAPI WinHttpOpen(LPCWSTR agent, DWORD access, LPCWSTR proxy, LPCWSTR bypass, DWORD flags)
{
    return handle(RbtHttpOpen(state, agent, access, proxy || bypass, flags));
}

HINTERNET WINAPI WinHttpConnect(HINTERNET session, LPCWSTR host, INTERNET_PORT port, DWORD reserved)
{
    if (reserved || !host) return handle(-ERROR_INVALID_PARAMETER);
    return handle(RbtHttpConnect(state, (intptr_t)session, host, port));
}

static BOOL is_version_1_1(LPCWSTR version)
{
    static const WCHAR expected[] = L"HTTP/1.1";
    unsigned i = 0;
    while (expected[i] && version[i] == expected[i]) ++i;
    return version[i] == expected[i];
}

HINTERNET WINAPI WinHttpOpenRequest(HINTERNET connection, LPCWSTR verb, LPCWSTR target, LPCWSTR version, LPCWSTR referrer,
                                    LPCWSTR *types, DWORD flags)
{
    if (version && *version && !is_version_1_1(version)) return handle(-ERROR_NOT_SUPPORTED);
    const int64_t request = RbtHttpOpenRequest(state, (intptr_t)connection, verb, target, flags);
    if (request < 0) return handle(request);
    int64_t result = RbtHttpAgent(state, request, L"User-Agent");
    if (result >= 0 && referrer) result = RbtHttpHeader(state, request, FALSE, L"Referer", referrer);
    for (; result >= 0 && types && *types; ++types) result = RbtHttpHeader(state, request, TRUE, L"Accept", *types);
    if (result >= 0) return handle(request);
    RbtHttpClose(state, request);
    return handle(result);
}

BOOL WINAPI WinHttpAddRequestHeaders(HINTERNET request, LPCWSTR lines, DWORD length, DWORD modifiers)
{
    if (!lines) return invalid();
    return finish(RbtHttpHeaders(state, (intptr_t)request, lines, length, modifiers));
}

// The context is only for callbacks, and there are none.
BOOL WINAPI WinHttpSendRequest(HINTERNET request, LPCWSTR lines, DWORD length, LPVOID data, DWORD size, DWORD total,
                               DWORD_PTR context)
{
    (void)context;
    if (size && !data) return invalid();
    if (lines && length) {
        const DWORD replace = WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE;
        const int64_t result = RbtHttpHeaders(state, (intptr_t)request, lines, length, replace);
        if (result < 0) return finish(result);
    }
    return finish(RbtHttpSend(state, (intptr_t)request, data, size, total));
}

BOOL WINAPI WinHttpWriteData(HINTERNET request, LPCVOID data, DWORD size, LPDWORD written)
{
    if (!written || (size && !data)) return invalid();
    return count(RbtHttpWrite(state, (intptr_t)request, data, size), written);
}

BOOL WINAPI WinHttpReceiveResponse(HINTERNET request, LPVOID reserved)
{
    if (reserved) return invalid();
    return finish(RbtHttpReceive(state, (intptr_t)request));
}

BOOL WINAPI WinHttpQueryHeaders(HINTERNET request, DWORD info, LPCWSTR name, LPVOID buffer, LPDWORD length, LPDWORD index)
{
    if (!length) return invalid();
    return finish(RbtHttpQuery(state, (intptr_t)request, info, name, buffer, length, index));
}

BOOL WINAPI WinHttpQueryDataAvailable(HINTERNET request, LPDWORD size)
{
    if (!size) return invalid();
    return count(RbtHttpAvailable(state, (intptr_t)request), size);
}

BOOL WINAPI WinHttpReadData(HINTERNET request, LPVOID buffer, DWORD size, LPDWORD read)
{
    if (!read || (size && !buffer)) return invalid();
    return count(RbtHttpRead(state, (intptr_t)request, buffer, size), read);
}

// Every supported option is a DWORD.
BOOL WINAPI WinHttpSetOption(HINTERNET object, DWORD option, LPVOID buffer, DWORD length)
{
    if (!buffer || length != sizeof(DWORD)) return invalid();
    return finish(RbtHttpSetOption(state, (intptr_t)object, option, *(const UNALIGNED DWORD *)buffer));
}

BOOL WINAPI WinHttpQueryOption(HINTERNET object, DWORD option, LPVOID buffer, LPDWORD length)
{
    if (!length) return invalid();
    const int64_t result = RbtHttpGetOption(state, (intptr_t)object, option);
    if (result < 0) return finish(result);
    const BOOL fits = buffer && *length >= sizeof(DWORD);
    *length = sizeof(DWORD);
    if (!fits) return finish(-ERROR_INSUFFICIENT_BUFFER);
    *(UNALIGNED DWORD *)buffer = (DWORD)result;
    return TRUE;
}

// The address is part of the grant, so there is no name resolution to limit.
BOOL WINAPI WinHttpSetTimeouts(HINTERNET object, int resolve, int connect, int send, int receive)
{
    if (resolve < -1 || connect < -1 || send < -1 || receive < -1) return invalid();
    return finish(RbtHttpSetTimeouts(state, (intptr_t)object, connect, send, receive));
}

// A callback would never be called, so installing one fails. Removing none succeeds.
WINHTTP_STATUS_CALLBACK WINAPI WinHttpSetStatusCallback(HINTERNET object, WINHTTP_STATUS_CALLBACK callback, DWORD flags,
                                                        DWORD_PTR reserved)
{
    (void)object; (void)flags; (void)reserved;
    if (!callback) return NULL;
    SetLastError(ERROR_NOT_SUPPORTED);
    return WINHTTP_INVALID_STATUS_CALLBACK;
}

BOOL WINAPI WinHttpCloseHandle(HINTERNET object) { return finish(RbtHttpClose(state, (intptr_t)object)); }

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) {
        InitializeCriticalSection(&lock);
        DisableThreadLibraryCalls(instance);
    } else if (reason == DLL_PROCESS_DETACH && !terminating) {
        RbtHttpCloseAll(state); // For a user that kept handles open.
        DeleteCriticalSection(&lock);
    }
    return TRUE;
}
