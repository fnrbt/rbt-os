/* A Winsock 1.1 client for the desktop guest, written against winsock.h and
 * linked only to wsock32.dll and kernel32.dll. guest.sh makes some of the
 * wsock32 imports by ordinal, as old import libraries did.
 *
 * guest.sh builds two programs from this file:
 *   wsockguest.exe expects the grant that ../winsock/tests/spi/echo.py writes,
 *   and echo.py as its peer.
 *   wsockdeny.exe (WSOCK_DENY) expects a boot without a grant, where the same
 *   connect must fail with WSAEACCES.
 * Neither names an endpoint but 10.0.2.2:38971.
 *
 * Exit status: 0, or the failed stage << 16 | the Winsock error, if there is one. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <winsock.h>

#ifdef _WINSOCK2API_
#error "This program must be built with winsock.h alone"
#endif

enum {
    PORT = 38971,
    BYTES = 5000,       /* As in echo.py. */
    TIMEOUT_MS = 10000, /* For each direction. */
};

enum stage {
    BEFORE_STARTUP = 1, /* A socket call works before WSAStartup, or fails with another error. */
    BAD_VERSION,        /* Version 0.0 is not refused with WSAVERNOTSUPPORTED. */
    STARTUP,
    VERSION,            /* Not 1.1; the low word is the version returned. */
    HIGH_VERSION,       /* Not 2.2; the low word is the version returned. */
    MAX_SOCKETS,        /* iMaxSockets, which only Winsock 1 clients are given, is 0. */
    HOOK,               /* The 1.1-only blocking hook calls are refused. */
    BLOCKING,
    ADDRESS,
    SOCKET_,
    CONNECT,
    PEER,
    NONBLOCKING,
    EMPTY,              /* recv with nothing to read does not fail with WSAEWOULDBLOCK. */
    SEND,
    SEND_COUNT,
    SEND_TIMEOUT,
    SELECT,
    SELECT_SET,         /* select's count and set disagree. */
    RECV,
    RECV_EOF,
    RECV_COUNT,
    RECV_TIMEOUT,
    ECHO,               /* The echo differs from what was sent. */
    CLOSE,
    STALE,              /* The closed socket still works, or fails with another error. */
    CLEANUP,
    AFTER_CLEANUP,
    CONNECT_ALLOWED,    /* wsockdeny.exe: connected without a grant. */
    CONNECT_ERROR,      /* wsockdeny.exe: failed, but not with WSAEACCES. */
    NOT_CONNECTED,      /* wsockdeny.exe: the refused socket does not report WSAENOTCONN. */
};

static DECLSPEC_NORETURN void fail(enum stage stage, int error)
{
    ExitProcess((DWORD)stage << 16 | (error & 0xffff));
}

#if WSOCK_DENY

static void run(SOCKET s, const struct sockaddr_in *peer)
{
    char byte = 0;
    int error;
    if (!connect(s, (const struct sockaddr *)peer, sizeof(*peer))) fail(CONNECT_ALLOWED, 0);
    error = WSAGetLastError();
    if (error != WSAEACCES) fail(CONNECT_ERROR, error);
    if (send(s, &byte, 1, 0) != SOCKET_ERROR) fail(NOT_CONNECTED, 0);
    error = WSAGetLastError();
    if (error != WSAENOTCONN) fail(NOT_CONNECTED, error);
}

#else

static char sent[BYTES], received[BYTES];

/* Wait until the socket is readable, or writable. */
static void await(SOCKET s, BOOL write, DWORD start, enum stage timeout_stage)
{
    for (;;) {
        fd_set set;
        struct timeval timeout = {0, 100000};
        int count;
        set.fd_count = 1;
        set.fd_array[0] = s;
        count = select(0, write ? NULL : &set, write ? &set : NULL, NULL, &timeout);
        if (count == SOCKET_ERROR) fail(SELECT, WSAGetLastError());
        /* FD_ISSET calls __WSAFDIsSet, which wsock32.dll exports too. */
        if (count > 1 || count != (int)set.fd_count || count != !!FD_ISSET(s, &set)) fail(SELECT_SET, 0);
        if (count) return;
        if (GetTickCount() - start > TIMEOUT_MS) fail(timeout_stage, 0);
    }
}

static void run(SOCKET s, const struct sockaddr_in *peer)
{
    struct sockaddr_in name;
    int length = sizeof(name), error;
    u_long on = 1;
    DWORD start;

    for (int i = 0; i < BYTES; ++i) sent[i] = (char)(i * 31 + (i >> 8) * 7 + 5); /* As in echo.py. */
    if (connect(s, (const struct sockaddr *)peer, sizeof(*peer))) fail(CONNECT, WSAGetLastError());

    if (getpeername(s, (struct sockaddr *)&name, &length)) fail(PEER, WSAGetLastError());
    if (length != sizeof(name) || name.sin_family != AF_INET || name.sin_port != peer->sin_port
        || name.sin_addr.s_addr != peer->sin_addr.s_addr) fail(PEER, 0);

    /* The provider refuses to connect a nonblocking socket, so this comes after.
     * The peer sends nothing before it receives something. */
    if (ioctlsocket(s, FIONBIO, &on)) fail(NONBLOCKING, WSAGetLastError());
    if (recv(s, received, BYTES, 0) != SOCKET_ERROR) fail(EMPTY, 0);
    error = WSAGetLastError();
    if (error != WSAEWOULDBLOCK) fail(EMPTY, error);

    start = GetTickCount();
    for (int done = 0; done < BYTES;) {
        int n;
        await(s, TRUE, start, SEND_TIMEOUT);
        n = send(s, sent + done, BYTES - done, 0);
        if (n == SOCKET_ERROR) {
            error = WSAGetLastError();
            if (error != WSAEWOULDBLOCK) fail(SEND, error);
            if (GetTickCount() - start > TIMEOUT_MS) fail(SEND_TIMEOUT, 0);
            continue;
        }
        if (n <= 0 || n > BYTES - done) fail(SEND_COUNT, 0);
        done += n;
    }

    start = GetTickCount();
    for (int done = 0; done < BYTES;) {
        int n;
        await(s, FALSE, start, RECV_TIMEOUT);
        n = recv(s, received + done, BYTES - done, 0);
        if (n == SOCKET_ERROR) {
            error = WSAGetLastError();
            if (error != WSAEWOULDBLOCK) fail(RECV, error);
            if (GetTickCount() - start > TIMEOUT_MS) fail(RECV_TIMEOUT, 0);
            continue;
        }
        if (n == 0) fail(RECV_EOF, 0);
        if (n < 0 || n > BYTES - done) fail(RECV_COUNT, 0);
        done += n;
    }
    for (int i = 0; i < BYTES; ++i)
        if (received[i] != sent[i]) fail(ECHO, 0);
}

#endif

/* A socket call must fail because WSAStartup is not in effect. */
static void expect_uninitialised(enum stage stage)
{
    int error;
    if (socket(AF_INET, SOCK_STREAM, 0) != INVALID_SOCKET) fail(stage, 0);
    error = WSAGetLastError();
    if (error != WSANOTINITIALISED) fail(stage, error);
}

void WINAPI GuestMain(void)
{
    static WSADATA data;
    struct sockaddr_in peer;
    SOCKET s;
    char byte = 0;
    int error;

    expect_uninitialised(BEFORE_STARTUP);
    /* WSAStartup returns its error; it does not leave it to WSAGetLastError. */
    error = WSAStartup(MAKEWORD(0, 0), &data);
    if (error != WSAVERNOTSUPPORTED) fail(BAD_VERSION, error);

    error = WSAStartup(MAKEWORD(1, 1), &data);
    if (error) fail(STARTUP, error);
    if (data.wVersion != MAKEWORD(1, 1)) fail(VERSION, data.wVersion);
    if (data.wHighVersion != MAKEWORD(2, 2)) fail(HIGH_VERSION, data.wHighVersion);
    if (!data.iMaxSockets) fail(MAX_SOCKETS, 0);
    /* ws2_32 refuses this with WSAEOPNOTSUPP unless 1.x was negotiated. */
    if (WSAUnhookBlockingHook()) fail(HOOK, WSAGetLastError());
    if (WSAIsBlocking()) fail(BLOCKING, 0);

    peer.sin_family = AF_INET;
    peer.sin_port = htons(PORT);
    peer.sin_addr.s_addr = inet_addr("10.0.2.2");
    if (peer.sin_addr.s_addr != 0x0202000a) fail(ADDRESS, 0);
    for (int i = 0; i < (int)sizeof(peer.sin_zero); ++i) peer.sin_zero[i] = 0;

    s = socket(AF_INET, SOCK_STREAM, 0); /* Protocol 0, the usual 1.1 idiom. */
    if (s == INVALID_SOCKET) fail(SOCKET_, WSAGetLastError());
    run(s, &peer);

    if (closesocket(s)) fail(CLOSE, WSAGetLastError());
    if (send(s, &byte, 1, 0) != SOCKET_ERROR) fail(STALE, 0);
    error = WSAGetLastError();
    if (error != WSAENOTSOCK) fail(STALE, error);

    if (WSACleanup()) fail(CLEANUP, WSAGetLastError());
    expect_uninitialised(AFTER_CLEANUP);
    ExitProcess(0);
}
