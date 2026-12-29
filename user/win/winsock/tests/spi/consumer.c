// Drives the provider as ws2_32.dll does: WSPStartup with an upcall table, then its
// procedure table. host.c loads this image and carries RbtTcpCall over real sockets.
// TestMain returns 0 or the failing line here.
#include "consumer.h"

enum { CatalogId = 1001, MaxHandles = 32, Bytes = 5000, WaitMs = 10000 };
#define PATTERN(i, seed) ((char)((i) * 31 + ((i) >> 8) * 7 + (seed)))
#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
// The call fails with exactly this error.
#define FAILS(call, expected) do { error = 0; CHECK((call) == SOCKET_ERROR && error == (expected)); } while (0)

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID); // provider.c

const struct Host *host;
static WSPPROC_TABLE provider;
static int error;

INT64 WINAPI RbtTcpCall(INT64 op, void *buffer, INT64 length, INT64 token)
{
    return host->tcp(op, buffer, length, token);
}

static BOOL KernelHandleOpen(HANDLE handle) { return host->control(HandleOpen, (INT64)handle) != 0; }
static int KernelHandles(void) { return (int)host->control(Handles, 0); }

// --- ws2_32's side ---------------------------------------------------------------

static SOCKET associated[MaxHandles];
static int associations, badUpcalls;
static BOOL refuseHandle;

static SOCKET WSPAPI modifyIfsHandle(DWORD catalogId, SOCKET proposed, LPINT err)
{
    BOOL known = FALSE;
    for (int i = 0; i < associations; ++i) known |= associated[i] == proposed;
    if (catalogId != CatalogId || known || !KernelHandleOpen((HANDLE)proposed) || associations == MaxHandles) {
        ++badUpcalls;
        *err = WSAEINVAL;
        return INVALID_SOCKET;
    }
    if (refuseHandle) {
        *err = WSAENOBUFS;
        return INVALID_SOCKET;
    }
    associated[associations++] = proposed;
    return proposed;
}

static int WSPAPI fdIsSet(SOCKET s, fd_set *set)
{
    for (u_int i = 0; i < set->fd_count; ++i)
        if (set->fd_array[i] == s) return 1;
    return 0;
}

// No other upcall is part of the provider's contract, so each is reported as a failure.
static INT_PTR WSPAPI unexpected(void)
{
    ++badUpcalls;
    return 0;
}

static int startup(void)
{
    static WSAPROTOCOL_INFOW info;
    static WSPDATA data;
    static WSPUPCALLTABLE upcalls;
    void **slots = (void **)&upcalls;
    for (unsigned i = 0; i < sizeof upcalls / sizeof *slots; ++i) slots[i] = (void *)unexpected;
    upcalls.lpWPUModifyIFSHandle = modifyIfsHandle;
    upcalls.lpWPUFDIsSet = fdIsSet;
    // As in ../../catalog.h.
    info.dwServiceFlags1 = XP1_GUARANTEED_DELIVERY | XP1_GUARANTEED_ORDER;
    info.dwProviderFlags = PFL_MATCHES_PROTOCOL_ZERO;
    info.dwCatalogEntryId = CatalogId;
    info.ProtocolChain.ChainLen = BASE_PROTOCOL;
    info.iVersion = 2;
    info.iAddressFamily = AF_INET;
    info.iMaxSockAddr = info.iMinSockAddr = sizeof(struct sockaddr_in);
    info.iSocketType = SOCK_STREAM;
    info.iProtocol = IPPROTO_TCP;
    CHECK(WSPStartup(MAKEWORD(2, 2), &data, &info, upcalls, &provider) == 0);
    CHECK(data.wVersion == MAKEWORD(2, 2));
    // ws2_32 refuses a provider that leaves any entry empty.
    void *const *procedures = (void *const *)&provider;
    for (unsigned i = 0; i < sizeof provider / sizeof *procedures; ++i) CHECK(procedures[i]);
    return 0;
}

// --- helpers -----------------------------------------------------------------------

static struct Stats stats(void)
{
    struct Stats now;
    host->stats(&now);
    return now;
}

static SOCKET open(void)
{
    static WSAPROTOCOL_INFOW info;
    info.dwCatalogEntryId = CatalogId;
    info.iAddressFamily = AF_INET;
    info.iSocketType = SOCK_STREAM;
    info.iProtocol = IPPROTO_TCP;
    error = 0;
    return provider.lpWSPSocket(AF_INET, SOCK_STREAM, IPPROTO_TCP, &info, 0, WSA_FLAG_OVERLAPPED, &error);
}

static int connectTo(SOCKET s, UINT ip, INT64 port)
{
    struct sockaddr_in peer;
    peer.sin_family = AF_INET;
    peer.sin_port = (USHORT)(port << 8 | port >> 8);
    peer.sin_addr.s_addr = ip >> 24 | (ip >> 8 & 0xff00) | (ip << 8 & 0xff0000) | ip << 24;
    for (unsigned i = 0; i < sizeof peer.sin_zero; ++i) peer.sin_zero[i] = 0;
    return provider.lpWSPConnect(s, (const struct sockaddr *)&peer, sizeof peer, NULL, NULL, NULL, NULL, &error);
}

enum { Loopback = 0x7f000001 };
static int connectEcho(SOCKET s) { return connectTo(s, Loopback, host->control(EchoPort, 0)); }

static int closeSocket(SOCKET s) { return provider.lpWSPCloseSocket(s, &error); }

// The bytes transferred, or SOCKET_ERROR.
static int sendSome(SOCKET s, char *data, int length)
{
    WSABUF buffer = {(ULONG)length, data};
    DWORD sent = 0;
    const int result = provider.lpWSPSend(s, &buffer, 1, &sent, 0, NULL, NULL, NULL, &error);
    return result ? result : (int)sent;
}

static int recvSome(SOCKET s, char *data, int length)
{
    WSABUF buffer = {(ULONG)length, data};
    DWORD received = 0, flags = 0;
    const int result = provider.lpWSPRecv(s, &buffer, 1, &received, &flags, NULL, NULL, NULL, &error);
    return result ? result : (int)received;
}

static int setNonBlocking(SOCKET s, u_long on)
{
    DWORD returned = 0;
    return provider.lpWSPIoctl(s, FIONBIO, &on, sizeof on, NULL, 0, &returned, NULL, NULL, NULL, &error);
}

// What select returns for one socket. Also checks that the set agrees.
static int selectOne(SOCKET s, BOOL write, int ms)
{
    fd_set set;
    const struct timeval timeout = {ms / 1000, ms % 1000 * 1000};
    set.fd_count = 1;
    set.fd_array[0] = s;
    error = 0;
    const int count = provider.lpWSPSelect(0, write ? NULL : &set, write ? &set : NULL, NULL, &timeout, &error);
    if (count >= 0 && (count > 1 || set.fd_count != (u_int)count || (count && set.fd_array[0] != s))) return -2;
    return count;
}

// Send and receive the pattern on a blocking socket.
static int echo(SOCKET s, int length, int seed)
{
    static char data[Bytes];
    CHECK(length <= Bytes);
    for (int i = 0; i < length; ++i) data[i] = PATTERN(i, seed);
    for (int done = 0; done < length;) {
        const int n = sendSome(s, data + done, length - done);
        CHECK(n > 0 && n <= length - done);
        done += n;
    }
    for (int i = 0; i < length; ++i) data[i] = 0;
    for (int done = 0; done < length;) {
        CHECK(selectOne(s, FALSE, WaitMs) == 1);
        const int n = recvSome(s, data + done, length - done);
        CHECK(n > 0 && n <= length - done);
        done += n;
    }
    for (int i = 0; i < length; ++i) CHECK(data[i] == PATTERN(i, seed));
    return 0;
}

// Every operation rejects the handle without reaching the transport.
static int notSocket(SOCKET s)
{
    char byte = 0;
    const int calls = stats().calls;
    FAILS(sendSome(s, &byte, 1), WSAENOTSOCK);
    FAILS(recvSome(s, &byte, 1), WSAENOTSOCK);
    FAILS(connectEcho(s), WSAENOTSOCK);
    CHECK(selectOne(s, FALSE, 0) == SOCKET_ERROR && error == WSAENOTSOCK);
    FAILS(closeSocket(s), WSAENOTSOCK);
    CHECK(stats().calls == calls);
    return 0;
}

// --- tests -------------------------------------------------------------------------

static int denials(void)
{
    char byte = 0;
    SOCKET s = open();
    CHECK(s != INVALID_SOCKET && KernelHandleOpen((HANDLE)s));
    FAILS(connectEcho(s), WSAEACCES); // Nothing is granted yet.
    FAILS(sendSome(s, &byte, 1), WSAENOTCONN);
    FAILS(recvSome(s, &byte, 1), WSAENOTCONN);
    CHECK(closeSocket(s) == 0 && !KernelHandleOpen((HANDLE)s));

    host->control(Grant, 1);
    s = open();
    CHECK(s != INVALID_SOCKET);
    FAILS(connectTo(s, Loopback, host->control(OtherPort, 0)), WSAEACCES);
    CHECK(closeSocket(s) == 0);
    s = open();
    CHECK(s != INVALID_SOCKET);
    FAILS(connectTo(s, Loopback + 1, host->control(EchoPort, 0)), WSAEACCES);
    CHECK(closeSocket(s) == 0);
    CHECK(host->control(OtherConnections, 0) == 0);
    CHECK(stats().connects == 0 && stats().denied == 3);

    // ws2_32 refuses the handle: no socket, and nothing leaks.
    refuseHandle = TRUE;
    CHECK(open() == INVALID_SOCKET && error == WSAENOBUFS);
    refuseHandle = FALSE;
    CHECK(KernelHandles() == 0);
    return 0;
}

static int transfers(void)
{
    static char data[1000];
    const SOCKET s = open();
    CHECK(s != INVALID_SOCKET);
    CHECK(connectEcho(s) == 0 && stats().open == 1);
    CHECK(selectOne(s, TRUE, 0) == 1);
    const INT64 start = host->control(Milliseconds, 0);
    CHECK(selectOne(s, FALSE, 60) == 0);
    CHECK(host->control(Milliseconds, 0) - start >= 50);
    RUN(echo(s, 1, 9));
    RUN(echo(s, Bytes, 5));

    // Without blocking: no data yet, then a peer that stops reading until sends block.
    CHECK(setNonBlocking(s, 1) == 0);
    FAILS(recvSome(s, data, sizeof data), WSAEWOULDBLOCK);
    host->control(PausePeer, 1);
    int sent = 0;
    for (;;) {
        for (int i = 0; i < (int)sizeof data; ++i) data[i] = PATTERN(sent + i, 3);
        error = 0;
        const int n = sendSome(s, data, sizeof data);
        if (n == SOCKET_ERROR) break;
        CHECK(n > 0 && n <= (int)sizeof data);
        sent += n;
        CHECK(sent < 64 << 20);
    }
    CHECK(error == WSAEWOULDBLOCK && sent > 0);
    host->control(PausePeer, 0);
    for (int done = 0; done < sent;) { // Nothing was lost or sent twice.
        CHECK(selectOne(s, FALSE, WaitMs) == 1);
        const int n = recvSome(s, data, sizeof data);
        CHECK(n > 0 && n <= sent - done);
        for (int i = 0; i < n; ++i) CHECK(data[i] == PATTERN(done + i, 3));
        done += n;
    }
    FAILS(recvSome(s, data, sizeof data), WSAEWOULDBLOCK);
    CHECK(setNonBlocking(s, 0) == 0);

    // The peer closes: readable, and then the end of the stream.
    host->control(ClosePeer, 0);
    CHECK(selectOne(s, FALSE, WaitMs) == 1);
    CHECK(recvSome(s, data, sizeof data) == 0);
    CHECK(closeSocket(s) == 0 && stats().open == 0 && KernelHandles() == 0);
    return 0;
}

static int isolation(void)
{
    char one = 'a', two = 'b', got = 0;
    const SOCKET a = open(), b = open();
    CHECK(a != INVALID_SOCKET && b != INVALID_SOCKET && a != b);
    CHECK(connectEcho(a) == 0 && connectEcho(b) == 0 && stats().open == 2);
    CHECK(sendSome(a, &one, 1) == 1);
    CHECK(selectOne(a, FALSE, WaitMs) == 1 && selectOne(b, FALSE, 0) == 0);
    CHECK(sendSome(b, &two, 1) == 1);
    CHECK(recvSome(b, &got, 1) == 1 && got == two);
    CHECK(recvSome(a, &got, 1) == 1 && got == one);

    CHECK(closeSocket(a) == 0 && stats().open == 1);
    CHECK(!KernelHandleOpen((HANDLE)a));
    RUN(notSocket(a)); // Stale.
    RUN(notSocket((SOCKET)0x7ffffff0)); // Never existed.
    const HANDLE other = CreateEventW(NULL, TRUE, FALSE, NULL); // A live handle that is no socket.
    CHECK(other);
    RUN(notSocket((SOCKET)other));
    CHECK(KernelHandleOpen(other));
    CHECK(CloseHandle(other));
    RUN(echo(b, Bytes, 77));
    CHECK(closeSocket(b) == 0 && stats().open == 0 && KernelHandles() == 0);
    return 0;
}

// The transport cannot connect in the background, so the provider must refuse to try.
static int nonBlockingConnect(void)
{
    const SOCKET s = open();
    CHECK(s != INVALID_SOCKET && setNonBlocking(s, 1) == 0);
    const struct Stats before = stats();
    FAILS(connectEcho(s), WSAEOPNOTSUPP);
    CHECK(stats().calls == before.calls && stats().connects == before.connects && stats().open == 0);

    // The refusal leaves the socket usable: connect first, then stop blocking.
    CHECK(setNonBlocking(s, 0) == 0 && connectEcho(s) == 0);
    CHECK(stats().connects == before.connects + 1);
    CHECK(setNonBlocking(s, 1) == 0);
    RUN(echo(s, 100, 6));
    CHECK(closeSocket(s) == 0 && stats().open == 0 && KernelHandles() == 0);
    return 0;
}

static void fill(void *at, int bytes)
{
    for (int i = 0; i < bytes; ++i) ((BYTE *)at)[i] = 0xa5;
}

static BOOL filled(const void *at, int bytes)
{
    for (int i = 0; i < bytes; ++i)
        if (((const BYTE *)at)[i] != 0xa5) return FALSE;
    return TRUE;
}

// Whether this is an AF_INET address of these octets and port, and nothing else.
static BOOL isAddress(const struct sockaddr_in *address, const BYTE *octets, UINT port)
{
    const BYTE *const at = (const BYTE *)address;
    BOOL same = address->sin_family == AF_INET && at[2] == port >> 8 && at[3] == (port & 0xff);
    for (int i = 0; i < 4; ++i) same &= at[4 + i] == octets[i];
    for (int i = 8; i < 16; ++i) same &= at[i] == 0;
    return same;
}

static int peerNames(void)
{
    static const BYTE loopback[4] = {127, 0, 0, 1};
    struct sockaddr_in name[2]; // The second one must stay untouched.
    int length = sizeof name;
    const SOCKET s = open();
    CHECK(s != INVALID_SOCKET);
    fill(name, sizeof name);
    FAILS(provider.lpWSPGetPeerName(s, (struct sockaddr *)name, &length, &error), WSAENOTCONN);
    CHECK(connectEcho(s) == 0);
    length = sizeof *name - 1;
    FAILS(provider.lpWSPGetPeerName(s, (struct sockaddr *)name, &length, &error), WSAEFAULT);
    CHECK(filled(name, sizeof name));

    const int calls = stats().calls;
    length = sizeof name;
    CHECK(provider.lpWSPGetPeerName(s, (struct sockaddr *)name, &length, &error) == 0);
    CHECK(length == sizeof *name && filled(&name[1], sizeof *name));
    CHECK(isAddress(name, loopback, (UINT)host->control(EchoPort, 0)));
    CHECK(stats().calls == calls);
    CHECK(closeSocket(s) == 0);
    length = sizeof name;
    FAILS(provider.lpWSPGetPeerName(s, (struct sockaddr *)name, &length, &error), WSAENOTSOCK);
    CHECK(stats().open == 0 && KernelHandles() == 0);
    return 0;
}

static int addressText(void)
{
    enum { Room = 32 };
    static const struct {
        BYTE octets[4];
        UINT port; // 0 is left out of the text.
        const WCHAR *text;
    } good[] = {
        {{0, 0, 0, 0}, 0, L"0.0.0.0"},
        {{10, 0, 2, 2}, 38971, L"10.0.2.2:38971"},
        {{127, 0, 0, 1}, 1, L"127.0.0.1:1"},
        {{128, 200, 254, 129}, 128, L"128.200.254.129:128"}, // Bytes with the sign bit set.
        {{9, 99, 100, 109}, 32768, L"9.99.100.109:32768"},
        {{255, 255, 255, 255}, 0, L"255.255.255.255"},
        {{255, 255, 255, 255}, 65535, L"255.255.255.255:65535"},
    };
    static const WCHAR *const bad[] = {
        L"", L"1.2.3", L"1.2.3.4.5", L"1..3.4", L"256.0.0.1", L"1.2.3.256", L"1.2.3.0004", L"-1.2.3.4",
        L" 1.2.3.4", L"1.2.3.4 ", L"1.2.3.4:", L"1.2.3.4:65536", L"1.2.3.4:100000", L"1.2.3.4:1:2", L"a.b.c.d",
    };
    const int calls = stats().calls;
    for (unsigned i = 0; i < sizeof good / sizeof *good; ++i) {
        struct sockaddr_in address[2];
        WCHAR text[Room];
        DWORD needed = 0, length;
        int size = sizeof address;
        while (good[i].text[needed++]) {} // With the terminator.

        fill(address, sizeof address);
        CHECK(provider.lpWSPStringToAddress((LPWSTR)good[i].text, AF_INET, NULL, (LPSOCKADDR)address, &size, &error) == 0);
        CHECK(size == sizeof *address && isAddress(address, good[i].octets, good[i].port));
        CHECK(filled(&address[1], sizeof *address));

        // Exactly enough room, and nothing written beyond it.
        fill(text, sizeof text);
        length = needed;
        CHECK(provider.lpWSPAddressToString((LPSOCKADDR)address, sizeof *address, NULL, text, &length, &error) == 0);
        CHECK(length == needed);
        for (DWORD c = 0; c < needed; ++c) CHECK(text[c] == good[i].text[c]);
        CHECK(filled(text + needed, (int)((Room - needed) * sizeof *text)));

        // Any less fails, tells the size and writes no part of the text.
        for (DWORD room = 0; room < needed; ++room) {
            fill(text, sizeof text);
            length = room;
            FAILS(provider.lpWSPAddressToString((LPSOCKADDR)address, sizeof *address, NULL, text, &length, &error), WSAEFAULT);
            CHECK(length == needed && filled(text, sizeof text));
        }
    }
    for (unsigned i = 0; i < sizeof bad / sizeof *bad; ++i) {
        struct sockaddr_in address;
        int size = sizeof address;
        fill(&address, sizeof address);
        FAILS(provider.lpWSPStringToAddress((LPWSTR)bad[i], AF_INET, NULL, (LPSOCKADDR)&address, &size, &error), WSAEINVAL);
        CHECK(filled(&address, sizeof address));
    }
    struct sockaddr_in address;
    int size = sizeof address - 1;
    fill(&address, sizeof address);
    FAILS(provider.lpWSPStringToAddress((LPWSTR)good[1].text, AF_INET, NULL, (LPSOCKADDR)&address, &size, &error), WSAEFAULT);
    CHECK(size == sizeof address && filled(&address, sizeof address));
    CHECK(stats().calls == calls);
    return 0;
}

static int revocation(void)
{
    char byte = 0;
    const SOCKET s = open(), late = open();
    CHECK(s != INVALID_SOCKET && late != INVALID_SOCKET);
    CHECK(connectEcho(s) == 0);
    RUN(echo(s, 10, 1));
    host->control(Grant, 0);
    error = 0;
    CHECK(sendSome(s, &byte, 1) == SOCKET_ERROR && error && error != WSAEWOULDBLOCK);
    error = 0;
    CHECK(recvSome(s, &byte, 1) == SOCKET_ERROR && error && error != WSAEWOULDBLOCK);
    const INT64 start = host->control(Milliseconds, 0);
    CHECK(selectOne(s, FALSE, WaitMs) != 0); // Ready or failed, but not waiting for data.
    CHECK(host->control(Milliseconds, 0) - start < WaitMs / 2);
    FAILS(connectEcho(late), WSAEACCES);

    // A new grant does not bring the old connection back.
    host->control(Grant, 1);
    error = 0;
    CHECK(sendSome(s, &byte, 1) == SOCKET_ERROR && error && error != WSAEWOULDBLOCK);
    closeSocket(s); // May report the lost connection, but must release the handle.
    CHECK(!KernelHandleOpen((HANDLE)s));
    RUN(notSocket(s));
    CHECK(closeSocket(late) == 0 && stats().open == 0 && KernelHandles() == 0);
    return 0;
}

static int cleanup(void)
{
    const SOCKET connected = open(), idle = open();
    CHECK(connected != INVALID_SOCKET && idle != INVALID_SOCKET);
    CHECK(connectEcho(connected) == 0);
    RUN(startup()); // A second user of the provider.
    CHECK(provider.lpWSPCleanup(&error) == 0);
    RUN(echo(connected, 100, 2)); // The first one is still there.
    CHECK(provider.lpWSPCleanup(&error) == 0);
    CHECK(stats().open == 0 && KernelHandles() == 0);
    CHECK(open() == INVALID_SOCKET && error == WSANOTINITIALISED);
    FAILS(provider.lpWSPCleanup(&error), WSANOTINITIALISED);

    RUN(startup());
    RUN(notSocket(connected)); // It does not survive into the next session.
    const SOCKET s = open();
    CHECK(s != INVALID_SOCKET && connectEcho(s) == 0);
    RUN(echo(s, 100, 4));
    CHECK(closeSocket(s) == 0);
    CHECK(provider.lpWSPCleanup(&error) == 0);
    CHECK(stats().open == 0 && KernelHandles() == 0);
    return 0;
}

// What one more thread does. It has its own error, and touches no static of this file but
// the procedure table.
struct Worker {
    SOCKET s;
    int seed, line, result, error;
    INT64 ended;
};

static void notifyThread(DWORD reason)
{
    if (!threadCallsDisabled) DllMain((HINSTANCE)&__ImageBase, reason, NULL);
}

static void WINAPI blockedRecv(void *argument)
{
    struct Worker *const w = argument;
    char byte;
    WSABUF buffer = {1, &byte};
    DWORD received = 0, flags = 0;
    notifyThread(DLL_THREAD_ATTACH);
    w->result = provider.lpWSPRecv(w->s, &buffer, 1, &received, &flags, NULL, NULL, NULL, &w->error);
    w->ended = host->control(Milliseconds, 0);
    notifyThread(DLL_THREAD_DETACH);
}

// Round trips with blocking calls.
static int exchange(struct Worker *w)
{
    for (int round = 0; round < 200; ++round) {
        char out[64], in[64];
        const int length = 1 + (round * 7 + w->seed) % 64;
        WSABUF buffer = {(ULONG)length, out};
        DWORD count = 0, flags = 0;
        for (int i = 0; i < length; ++i) out[i] = PATTERN(round * 64 + i, w->seed);
        CHECK(provider.lpWSPSend(w->s, &buffer, 1, &count, 0, NULL, NULL, NULL, &w->error) == 0);
        CHECK(count == (DWORD)length);
        for (int done = 0; done < length; done += (int)count) {
            buffer = (WSABUF){(ULONG)(length - done), in + done};
            CHECK(provider.lpWSPRecv(w->s, &buffer, 1, &count, &flags, NULL, NULL, NULL, &w->error) == 0);
            CHECK(count > 0 && count <= (DWORD)(length - done));
        }
        for (int i = 0; i < length; ++i) CHECK(in[i] == out[i]);
    }
    return 0;
}

static void WINAPI exchanger(void *argument)
{
    struct Worker *const w = argument;
    notifyThread(DLL_THREAD_ATTACH);
    w->line = exchange(w);
    notifyThread(DLL_THREAD_DETACH);
}

static int threads(void)
{
    enum { Workers = 4 };
    static struct Worker workers[Workers], blocked;
    INT64 running[Workers];
    CHECK(threadCallsDisabled);
    for (int i = 0; i < Workers; ++i) {
        workers[i].s = open();
        workers[i].seed = 11 * i + 1;
        CHECK(workers[i].s != INVALID_SOCKET && connectEcho(workers[i].s) == 0);
    }
    for (int i = 0; i < Workers; ++i) running[i] = host->thread(exchanger, &workers[i]);
    for (int i = 0; i < Workers; ++i) host->join(running[i]);
    for (int i = 0; i < Workers; ++i) {
        RUN(workers[i].line);
        CHECK(closeSocket(workers[i].s) == 0);
    }
    CHECK(stats().open == 0 && KernelHandles() == 0);

    // Closing a socket wakes a receive that is blocked on it.
    blocked.s = open();
    CHECK(blocked.s != INVALID_SOCKET && connectEcho(blocked.s) == 0);
    const INT64 thread = host->thread(blockedRecv, &blocked);
    const INT64 start = host->control(Milliseconds, 0);
    while (!host->control(Waiting, (INT64)blocked.s)) {
        CHECK(host->control(Milliseconds, 0) - start < WaitMs);
        host->control(SleepFor, 0);
    }
    const INT64 closed = host->control(Milliseconds, 0);
    CHECK(closeSocket(blocked.s) == 0);
    host->join(thread);
    CHECK(blocked.result == SOCKET_ERROR && blocked.error == WSAEINTR);
    CHECK(blocked.ended - closed < 1000);
    CHECK(stats().open == 0 && KernelHandles() == 0);
    return 0;
}

// Unloading the DLL ends whatever a user without WSPCleanup left, and a new load starts afresh.
static int unload(void)
{
    const HINSTANCE instance = (HINSTANCE)&__ImageBase;
    RUN(startup());
    const SOCKET connected = open(), idle = open();
    CHECK(connected != INVALID_SOCKET && idle != INVALID_SOCKET && connectEcho(connected) == 0);
    CHECK(stats().open == 1 && KernelHandles() == 2);
    CHECK(DllMain(instance, DLL_PROCESS_DETACH, NULL));
    CHECK(stats().open == 0 && KernelHandles() == 0 && host->control(Sections, 0) == 0);

    CHECK(DllMain(instance, DLL_PROCESS_ATTACH, NULL));
    CHECK(open() == INVALID_SOCKET && error == WSANOTINITIALISED);
    CHECK(DllMain(instance, DLL_PROCESS_DETACH, NULL));
    CHECK(host->control(Sections, 0) == 0);
    return 0;
}

INT32 WINAPI TestMain(const struct Host *callbacks)
{
    host = callbacks;
    CHECK(DllMain((HINSTANCE)&__ImageBase, DLL_PROCESS_ATTACH, NULL));
    CHECK(host->control(Sections, 0) == 1);
    RUN(startup());
    RUN(denials());
    RUN(transfers());
    RUN(isolation());
    RUN(nonBlockingConnect());
    RUN(peerNames());
    RUN(addressText());
    RUN(threads());
    RUN(revocation());
    RUN(cleanup());
    RUN(unload());
    CHECK(badUpcalls == 0 && stats().violations == 0);
    return 0;
}
