/* An ordinary Win64 Winsock client for the desktop guest. It knows nothing of the
 * provider: only ws2_32.dll and kernel32.dll are imported.
 *
 * guest.sh builds two programs from this file:
 *   tcpguest.exe expects the grant that echo.py writes, and echo.py as its peer.
 *   tcpdeny.exe (TCP_DENY) expects a boot without a grant, where the same connect
 *   must fail with WSAEACCES.
 * Neither ever names an endpoint but 10.0.2.2:38971, which QEMU's user network maps
 * to the host's 127.0.0.1:38971.
 *
 * Exit status: 0, or the failed stage << 16 | the Winsock error, if there is one. */
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <windows.h>

enum {
    PORT = 38971,
    BYTES = 5000,       /* More than three of the transport's 1460-byte transfers. As in echo.py. */
    TIMEOUT_MS = 10000, /* For each direction. */
};

enum stage {
    STARTUP = 1,
    VERSION,
    SOCKET_,
    CONNECT,
    SEND,
    SEND_COUNT,
    SEND_TIMEOUT,
    SELECT,
    SELECT_SET,     /* select's count and set disagree. */
    RECV,
    RECV_EOF,
    RECV_COUNT,
    RECV_TIMEOUT,
    ECHO,           /* The echo differs from what was sent. */
    CLOSE,
    STALE,          /* The closed socket still works, or fails with another error. */
    CLEANUP,
    AFTER_CLEANUP,
    CONNECT_ALLOWED, /* tcpdeny.exe: connected without a grant. */
    CONNECT_ERROR,   /* tcpdeny.exe: failed, but not with WSAEACCES. */
    NOT_CONNECTED,   /* tcpdeny.exe: the refused socket does not report WSAENOTCONN. */
};

static DECLSPEC_NORETURN void fail(enum stage stage, int error)
{
    ExitProcess((DWORD)stage << 16 | (error & 0xffff));
}

#if TCP_DENY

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
        if (count != (int)set.fd_count || count > 1 || (count && set.fd_array[0] != s)) fail(SELECT_SET, 0);
        if (count) return;
        if (GetTickCount() - start > TIMEOUT_MS) fail(timeout_stage, 0);
    }
}

static void run(SOCKET s, const struct sockaddr_in *peer)
{
    DWORD start;
    int error;

    for (int i = 0; i < BYTES; ++i) sent[i] = (char)(i * 31 + (i >> 8) * 7 + 5); /* As in echo.py. */
    if (connect(s, (const struct sockaddr *)peer, sizeof(*peer))) fail(CONNECT, WSAGetLastError());

    start = GetTickCount();
    for (int done = 0; done < BYTES;) {
        int n;
        await(s, TRUE, start, SEND_TIMEOUT);
        n = send(s, sent + done, BYTES - done, 0);
        if (n == SOCKET_ERROR) {
            error = WSAGetLastError();
            if (error != WSAEWOULDBLOCK) fail(SEND, error);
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

void WINAPI GuestMain(void)
{
    static WSADATA data;
    struct sockaddr_in peer;
    SOCKET s;
    char byte = 0;
    int error;

    /* WSAStartup returns its error; WSAGetLastError is not usable yet. */
    error = WSAStartup(MAKEWORD(2, 2), &data);
    if (error) fail(STARTUP, error);
    if (data.wVersion != MAKEWORD(2, 2)) fail(VERSION, data.wVersion);

    s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) fail(SOCKET_, WSAGetLastError());

    peer.sin_family = AF_INET;
    peer.sin_port = htons(PORT);
    peer.sin_addr.s_addr = htonl(0x0a000202); /* 10.0.2.2 */
    for (int i = 0; i < (int)sizeof(peer.sin_zero); ++i) peer.sin_zero[i] = 0;
    run(s, &peer);

    if (closesocket(s)) fail(CLOSE, WSAGetLastError());
    if (send(s, &byte, 1, 0) != SOCKET_ERROR) fail(STALE, 0);
    error = WSAGetLastError();
    if (error != WSAENOTSOCK) fail(STALE, error);

    if (WSACleanup()) fail(CLEANUP, WSAGetLastError());
    if (socket(AF_INET, SOCK_STREAM, IPPROTO_TCP) != INVALID_SOCKET) fail(AFTER_CLEANUP, 0);
    error = WSAGetLastError();
    if (error != WSANOTINITIALISED) fail(AFTER_CLEANUP, error);
    ExitProcess(0);
}
