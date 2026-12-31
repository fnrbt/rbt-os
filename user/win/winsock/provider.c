// rbttcp.dll: the Winsock 2 SPI signatures and Win32 calls around Provider.fs.
//
// Every slot is filled. What the transport cannot do fails with WSAEOPNOTSUPP, and nothing here
// falls back to another provider. ReactOS's WPUCreateSocketHandle is a stub, so a socket is a real
// event handle that WPUModifyIFSHandle registers with ws2_32; the event also wakes blocked calls
// when the socket is closed.
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <winsock2.h>
#include <ws2spi.h>
#include <windows.h>

// Laid out by Provider.fs: the startup count, a WSAPROTOCOL_INFOW, 64 slots of 112 bytes,
// plus RingBase (8 bytes) + padding at offset 7808 for zero-copy SPSC rbt_ring transport.
static int64_t state[(640 + 64 * 112 + 16) / 8];
_Static_assert(sizeof(WSAPROTOCOL_INFOW) == 628 && offsetof(WSAPROTOCOL_INFOW, dwCatalogEntryId) == 36 &&
               offsetof(WSAPROTOCOL_INFOW, iAddressFamily) == 76 && offsetof(WSAPROTOCOL_INFOW, iSocketType) == 88 &&
               offsetof(WSAPROTOCOL_INFOW, iProtocol) == 92, "Provider.fs protocol info layout");
_Static_assert(sizeof(WSABUF) == 16 && offsetof(WSABUF, len) == 0 && offsetof(WSABUF, buf) == 8 &&
               sizeof(((WSABUF *)0)->len) == 4, "Provider.fs buffer layout");
_Static_assert(offsetof(fd_set, fd_count) == 0 && offsetof(fd_set, fd_array) == 8 && sizeof(SOCKET) == 8,
               "Provider.fs fd_set layout");
_Static_assert(sizeof(struct timeval) == 8 && sizeof(struct sockaddr_in) == 16 &&
               offsetof(struct sockaddr_in, sin_port) == 2 && offsetof(struct sockaddr_in, sin_addr) == 4,
               "Provider.fs time and address layout");
_Static_assert((uint32_t)FIONBIO == 0x8004667e, "Provider.fs FIONBIO");

static CRITICAL_SECTION lock;
static LPWPUMODIFYIFSHANDLE modifyHandle;

// Provider.fs. Each returns a result >= 0 or a negated WSA error.
int64_t WINAPI RbtWspStartup(int64_t *, int64_t major, int64_t minor, const WSAPROTOCOL_INFOW *);
int64_t WINAPI RbtWspCleanup(int64_t *, int64_t all);
int64_t WINAPI RbtWspSocket(int64_t *, int64_t family, int64_t type, int64_t protocol, const WSAPROTOCOL_INFOW *, int64_t flags);
int64_t WINAPI RbtWspClose(int64_t *, SOCKET);
int64_t WINAPI RbtWspConnect(int64_t *, SOCKET, const struct sockaddr *, int64_t length, int64_t extra, int64_t *frame);
int64_t WINAPI RbtWspSend(int64_t *, SOCKET, const WSABUF *, int64_t count, int64_t flags);
int64_t WINAPI RbtWspRecv(int64_t *, SOCKET, const WSABUF *, int64_t count, int64_t flags);
int64_t WINAPI RbtWspShutdown(int64_t *, SOCKET, int64_t how);
int64_t WINAPI RbtWspSelect(int64_t *, fd_set *, fd_set *, fd_set *, const TIMEVAL *, int64_t *frame);
int64_t WINAPI RbtWspIoctl(int64_t *, SOCKET, int64_t code, const void *, int64_t length);
int64_t WINAPI RbtWspGetOption(int64_t *, SOCKET, int64_t level, int64_t option, char *, int *length);
int64_t WINAPI RbtWspSetOption(int64_t *, SOCKET, int64_t level, int64_t option, const char *, int64_t length);
int64_t WINAPI RbtWspPeerName(int64_t *, SOCKET, struct sockaddr *, int *length);
int64_t WINAPI RbtWspUnsupported(int64_t *, SOCKET);
int64_t WINAPI RbtWspAddressToText(const struct sockaddr *, int64_t size, WCHAR *, DWORD *length, int64_t *frame);
int64_t WINAPI RbtWspTextToAddress(const WCHAR *, int64_t family, struct sockaddr *, int *length);
int64_t WINAPI RbtWspAttachRing(int64_t *, void *ring);

// --- imported by Provider.fs as win64:NAME ------------------------------------

int64_t WINAPI RbtWspLock(int64_t unused) { (void)unused; EnterCriticalSection(&lock); return 0; }
int64_t WINAPI RbtWspUnlock(int64_t unused) { (void)unused; LeaveCriticalSection(&lock); return 0; }
int64_t WINAPI RbtWspTicks(int64_t unused) { (void)unused; return GetTickCount(); }
int64_t WINAPI RbtWspCreateEvent(int64_t unused) { (void)unused; return (intptr_t)CreateEventW(NULL, TRUE, FALSE, NULL); }
int64_t WINAPI RbtWspSetEvent(int64_t event) { return SetEvent((HANDLE)(intptr_t)event); }
int64_t WINAPI RbtWspCloseHandle(int64_t handle) { return CloseHandle((HANDLE)(intptr_t)handle); }
int64_t WINAPI RbtWspWait(int64_t event, int64_t milliseconds)
{
    return WaitForSingleObject((HANDLE)(intptr_t)event, (DWORD)milliseconds);
}

// Doorbell-only wakeup over RingLink (0x10B0) for zero-copy SPSC rbt_ring transfers.
int64_t WINAPI RbtWspDoorbell(int64_t op, int64_t arg1, int64_t arg2)
{
    int64_t ret = 0x10B0;
    register int64_t r10 __asm__("r10") = op;
    register int64_t rdx __asm__("rdx") = arg1;
    register int64_t r8 __asm__("r8") = arg2;
    __asm__ volatile("syscall" : "+a"(ret) : "r"(r10), "r"(rdx), "r"(r8) : "rcx", "r11", "memory");
    return ret;
}

int64_t WINAPI RbtWspAdopt(int64_t catalogId, int64_t event)
{
    int error = 0;
    const SOCKET s = modifyHandle((DWORD)catalogId, (SOCKET)event, &error);
    if (s == INVALID_SOCKET) return error > 0 ? -(int64_t)error : -WSASYSCALLFAILURE;
    return (int64_t)s;
}

// --- results -------------------------------------------------------------------

static void set_error(LPINT error, int64_t result)
{
    if (error) *error = result < 0 ? (int)-result : 0;
}

static int finish(int64_t result, LPINT error)
{
    set_error(error, result);
    return result < 0 ? SOCKET_ERROR : 0;
}

static int unsupported(SOCKET s, LPINT error) { return finish(RbtWspUnsupported(state, s), error); }

// --- supported slots -----------------------------------------------------------

static SOCKET WSPAPI WSPSocket(int family, int type, int protocol, LPWSAPROTOCOL_INFOW info, GROUP group,
                               DWORD flags, LPINT error)
{
    const int64_t result = group ? -WSAEINVAL : RbtWspSocket(state, family, type, protocol, info, flags);
    set_error(error, result);
    return result < 0 ? INVALID_SOCKET : (SOCKET)result;
}

static int WSPAPI WSPCloseSocket(SOCKET s, LPINT error) { return finish(RbtWspClose(state, s), error); }
static int WSPAPI WSPCleanup(LPINT error) { return finish(RbtWspCleanup(state, FALSE), error); }

static int WSPAPI WSPConnect(SOCKET s, const struct sockaddr *name, int length, LPWSABUF caller, LPWSABUF callee,
                             LPQOS sqos, LPQOS gqos, LPINT error)
{
    int64_t frame[1];
    return finish(RbtWspConnect(state, s, name, length, caller || callee || sqos || gqos, frame), error);
}

// Only synchronous transfers: an overlapped one must not appear to have been queued.
static int WSPAPI WSPSend(SOCKET s, LPWSABUF buffers, DWORD count, LPDWORD sent, DWORD flags, LPWSAOVERLAPPED overlapped,
                          LPWSAOVERLAPPED_COMPLETION_ROUTINE routine, LPWSATHREADID, LPINT error)
{
    if (overlapped || routine) return unsupported(s, error);
    if (!sent) return finish(-WSAEFAULT, error);
    const int64_t result = RbtWspSend(state, s, buffers, count, flags);
    *sent = result < 0 ? 0 : (DWORD)result;
    return finish(result, error);
}

static int WSPAPI WSPRecv(SOCKET s, LPWSABUF buffers, DWORD count, LPDWORD received, LPDWORD flags,
                          LPWSAOVERLAPPED overlapped, LPWSAOVERLAPPED_COMPLETION_ROUTINE routine, LPWSATHREADID,
                          LPINT error)
{
    if (overlapped || routine) return unsupported(s, error);
    if (!received || !flags) return finish(-WSAEFAULT, error);
    const int64_t result = RbtWspRecv(state, s, buffers, count, *flags);
    *received = result < 0 ? 0 : (DWORD)result;
    return finish(result, error);
}

// On a connected stream the address is ignored in both directions.
static int WSPAPI WSPSendTo(SOCKET s, LPWSABUF buffers, DWORD count, LPDWORD sent, DWORD flags, const struct sockaddr *,
                            int, LPWSAOVERLAPPED overlapped, LPWSAOVERLAPPED_COMPLETION_ROUTINE routine,
                            LPWSATHREADID thread, LPINT error)
{
    return WSPSend(s, buffers, count, sent, flags, overlapped, routine, thread, error);
}

static int WSPAPI WSPRecvFrom(SOCKET s, LPWSABUF buffers, DWORD count, LPDWORD received, LPDWORD flags,
                              struct sockaddr *, LPINT, LPWSAOVERLAPPED overlapped,
                              LPWSAOVERLAPPED_COMPLETION_ROUTINE routine, LPWSATHREADID thread, LPINT error)
{
    return WSPRecv(s, buffers, count, received, flags, overlapped, routine, thread, error);
}

static int WSPAPI WSPShutdown(SOCKET s, int how, LPINT error) { return finish(RbtWspShutdown(state, s, how), error); }

static int WSPAPI WSPSelect(int, fd_set *reads, fd_set *writes, fd_set *excepts, const TIMEVAL *timeout, LPINT error)
{
    int64_t frame[4 + 3 * 64];
    const int64_t result = RbtWspSelect(state, reads, writes, excepts, timeout, frame);
    set_error(error, result);
    return result < 0 ? SOCKET_ERROR : (int)result;
}

static int WSPAPI WSPIoctl(SOCKET s, DWORD code, LPVOID in, DWORD inBytes, LPVOID, DWORD, LPDWORD returned,
                           LPWSAOVERLAPPED overlapped, LPWSAOVERLAPPED_COMPLETION_ROUTINE routine, LPWSATHREADID,
                           LPINT error)
{
    if (overlapped || routine) return unsupported(s, error);
    if (!returned) return finish(-WSAEFAULT, error);
    *returned = 0;
    return finish(RbtWspIoctl(state, s, code, in, inBytes), error);
}

static int WSPAPI WSPGetSockOpt(SOCKET s, int level, int option, char *value, LPINT length, LPINT error)
{
    return finish(RbtWspGetOption(state, s, level, option, value, length), error);
}

static int WSPAPI WSPSetSockOpt(SOCKET s, int level, int option, const char *value, int length, LPINT error)
{
    return finish(RbtWspSetOption(state, s, level, option, value, length), error);
}

static int WSPAPI WSPGetPeerName(SOCKET s, struct sockaddr *name, LPINT length, LPINT error)
{
    return finish(RbtWspPeerName(state, s, name, length), error);
}

static INT WSPAPI WSPAddressToString(LPSOCKADDR address, DWORD size, LPWSAPROTOCOL_INFOW, LPWSTR text, LPDWORD length,
                                     LPINT error)
{
    int64_t frame[6]; // "255.255.255.255:65535"
    return finish(RbtWspAddressToText(address, size, text, length, frame), error);
}

static INT WSPAPI WSPStringToAddress(LPWSTR text, INT family, LPWSAPROTOCOL_INFOW, LPSOCKADDR address, LPINT length,
                                     LPINT error)
{
    return finish(RbtWspTextToAddress(text, family, address, length), error);
}

// --- unsupported slots ---------------------------------------------------------

static SOCKET WSPAPI WSPAccept(SOCKET s, struct sockaddr *, LPINT, LPCONDITIONPROC, DWORD_PTR, LPINT error)
{
    unsupported(s, error);
    return INVALID_SOCKET;
}

static SOCKET WSPAPI WSPJoinLeaf(SOCKET s, const struct sockaddr *, int, LPWSABUF, LPWSABUF, LPQOS, LPQOS, DWORD,
                                 LPINT error)
{
    unsupported(s, error);
    return INVALID_SOCKET;
}

static WINBOOL WSPAPI WSPGetOverlappedResult(SOCKET s, LPWSAOVERLAPPED, LPDWORD, WINBOOL, LPDWORD, LPINT error)
{
    unsupported(s, error);
    return FALSE;
}

static WINBOOL WSPAPI WSPGetQOSByName(SOCKET s, LPWSABUF, LPQOS, LPINT error)
{
    unsupported(s, error);
    return FALSE;
}

static int WSPAPI WSPCancelBlockingCall(LPINT error) { return finish(-WSAEOPNOTSUPP, error); }
static int WSPAPI WSPAsyncSelect(SOCKET s, HWND, unsigned int, __LONG32, LPINT error) { return unsupported(s, error); }
static int WSPAPI WSPBind(SOCKET s, const struct sockaddr *, int, LPINT error) { return unsupported(s, error); }
static int WSPAPI WSPDuplicateSocket(SOCKET s, DWORD, LPWSAPROTOCOL_INFOW, LPINT error) { return unsupported(s, error); }
static int WSPAPI WSPEnumNetworkEvents(SOCKET s, WSAEVENT, LPWSANETWORKEVENTS, LPINT error) { return unsupported(s, error); }
static int WSPAPI WSPEventSelect(SOCKET s, WSAEVENT, __LONG32, LPINT error) { return unsupported(s, error); }
static int WSPAPI WSPGetSockName(SOCKET s, struct sockaddr *, LPINT, LPINT error) { return unsupported(s, error); }
static int WSPAPI WSPListen(SOCKET s, int, LPINT error) { return unsupported(s, error); }
static int WSPAPI WSPRecvDisconnect(SOCKET s, LPWSABUF, LPINT error) { return unsupported(s, error); }
static int WSPAPI WSPSendDisconnect(SOCKET s, LPWSABUF, LPINT error) { return unsupported(s, error); }

// --- startup -------------------------------------------------------------------

// Returns the error itself. Assigning field by field keeps the compiler from calling memcpy.
int WSPAPI WSPStartup(WORD version, LPWSPDATA data, LPWSAPROTOCOL_INFOW info, WSPUPCALLTABLE upcalls,
                      LPWSPPROC_TABLE table)
{
    if (!data || !info || !table) return WSAEFAULT;
    if (!upcalls.lpWPUModifyIFSHandle) return WSAEPROVIDERFAILEDINIT;
    EnterCriticalSection(&lock);
    modifyHandle = upcalls.lpWPUModifyIFSHandle;
    LeaveCriticalSection(&lock);
    const int64_t result = RbtWspStartup(state, LOBYTE(version), HIBYTE(version), info);
    if (result < 0) return (int)-result;

    table->lpWSPAccept = WSPAccept;
    table->lpWSPAddressToString = WSPAddressToString;
    table->lpWSPAsyncSelect = WSPAsyncSelect;
    table->lpWSPBind = WSPBind;
    table->lpWSPCancelBlockingCall = WSPCancelBlockingCall;
    table->lpWSPCleanup = WSPCleanup;
    table->lpWSPCloseSocket = WSPCloseSocket;
    table->lpWSPConnect = WSPConnect;
    table->lpWSPDuplicateSocket = WSPDuplicateSocket;
    table->lpWSPEnumNetworkEvents = WSPEnumNetworkEvents;
    table->lpWSPEventSelect = WSPEventSelect;
    table->lpWSPGetOverlappedResult = WSPGetOverlappedResult;
    table->lpWSPGetPeerName = WSPGetPeerName;
    table->lpWSPGetSockName = WSPGetSockName;
    table->lpWSPGetSockOpt = WSPGetSockOpt;
    table->lpWSPGetQOSByName = WSPGetQOSByName;
    table->lpWSPIoctl = WSPIoctl;
    table->lpWSPJoinLeaf = WSPJoinLeaf;
    table->lpWSPListen = WSPListen;
    table->lpWSPRecv = WSPRecv;
    table->lpWSPRecvDisconnect = WSPRecvDisconnect;
    table->lpWSPRecvFrom = WSPRecvFrom;
    table->lpWSPSelect = WSPSelect;
    table->lpWSPSend = WSPSend;
    table->lpWSPSendDisconnect = WSPSendDisconnect;
    table->lpWSPSendTo = WSPSendTo;
    table->lpWSPSetSockOpt = WSPSetSockOpt;
    table->lpWSPShutdown = WSPShutdown;
    table->lpWSPSocket = WSPSocket;
    table->lpWSPStringToAddress = WSPStringToAddress;

    data->wVersion = data->wHighVersion = MAKEWORD(2, 2);
    data->szDescription[0] = L'R';
    data->szDescription[1] = L'B';
    data->szDescription[2] = L'T';
    data->szDescription[3] = 0;
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) {
        InitializeCriticalSection(&lock);
        DisableThreadLibraryCalls(instance);
    } else if (reason == DLL_PROCESS_DETACH && !terminating) {
        RbtWspCleanup(state, TRUE); // For a user that skipped WSPCleanup. Usually there is nothing left.
        DeleteCriticalSection(&lock);
    }
    return TRUE;
}
