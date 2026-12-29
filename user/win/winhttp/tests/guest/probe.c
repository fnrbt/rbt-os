/* An ordinary Win64 WinHTTP client for the desktop guest. It fetches the fixed
 * response of serve.py and checks its status, every byte and the end of the body.
 *
 * PROBE_TLS selects https on port 18882 instead of http on port 18881.
 *
 * Prints "RBT-WINHTTP: PASS" and exits 0 only on success. Otherwise it prints the
 * failed step and exits with that step's line number in this file. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <winhttp.h>

/* Exported by ntdll.dll, but not declared by the SDK headers. */
__declspec(dllimport) ULONG __cdecl DbgPrint(const char *format, ...);

#ifdef PROBE_TLS
enum { PORT = 18882, FLAGS = WINHTTP_FLAG_SECURE };
#else
enum { PORT = 18881, FLAGS = 0 };
#endif

enum { BODY_BYTES = 5003 }; /* As in serve.py. */

static unsigned char buffer[2048];

/* As in serve.py: covers all byte values and differs between 256-byte blocks. */
static unsigned char expected(DWORD i)
{
    return (unsigned char)(i * 31 + (i >> 8) * 17 + 7);
}

static DECLSPEC_NORETURN void fail(const char *step, UINT line)
{
    DWORD error = GetLastError(); /* Before DbgPrint can change it. */
    DbgPrint("RBT-WINHTTP: FAIL %s line %u error %lu\n", step, line, error);
    ExitProcess(line);
}
#define STAGE(step) DbgPrint("RBT-WINHTTP: " step "\n")
#define CHECK(step, condition) do { if (!(condition)) fail(step, __LINE__); } while (0)

DECLSPEC_NORETURN void ProbeMain(void)
{
    static const DWORD pieces[] = { 1, 7, 64, 1000, sizeof buffer };
    HINTERNET session, connection, request;
    DWORD status = 0, size = sizeof status, total = 0, turn = 0, got, i;

    STAGE("Open");
    session = WinHttpOpen(L"rbt-winhttp-probe", WINHTTP_ACCESS_TYPE_NO_PROXY,
                          WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    CHECK("Open", session);
    STAGE("Connect");
    connection = WinHttpConnect(session, L"web.test", PORT, 0);
    CHECK("Connect", connection);
    STAGE("OpenRequest");
    request = WinHttpOpenRequest(connection, L"GET", L"/proof", NULL, WINHTTP_NO_REFERER,
                                 WINHTTP_DEFAULT_ACCEPT_TYPES, FLAGS);
    CHECK("OpenRequest", request);
    STAGE("SendRequest");
    CHECK("SendRequest", WinHttpSendRequest(request, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                                            WINHTTP_NO_REQUEST_DATA, 0, 0, 0));
    STAGE("ReceiveResponse");
    CHECK("ReceiveResponse", WinHttpReceiveResponse(request, NULL));
    STAGE("QueryHeaders");
    CHECK("QueryHeaders", WinHttpQueryHeaders(request,
                                              WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                                              WINHTTP_HEADER_NAME_BY_INDEX, &status, &size,
                                              WINHTTP_NO_HEADER_INDEX));
    CHECK("status", size == sizeof status && status == 200);

    STAGE("ReadData");
    /* A read may return less than was asked for. Only zero bytes means the end. */
    for (;;) {
        DWORD want = pieces[turn++ % ARRAYSIZE(pieces)];
        got = ~0u;
        CHECK("ReadData", WinHttpReadData(request, buffer, want, &got));
        CHECK("read count", got <= want);
        if (got == 0)
            break;
        CHECK("body too long", got <= BODY_BYTES - total);
        for (i = 0; i < got; i++)
            CHECK("body bytes", buffer[i] == expected(total + i));
        total += got;
    }
    CHECK("body too short", total == BODY_BYTES);
    got = ~0u;
    CHECK("ReadData after end", WinHttpReadData(request, buffer, sizeof buffer, &got) && got == 0);

    STAGE("CloseHandle");
    CHECK("CloseHandle request", WinHttpCloseHandle(request));
    CHECK("CloseHandle connection", WinHttpCloseHandle(connection));
    CHECK("CloseHandle session", WinHttpCloseHandle(session));
    DbgPrint("RBT-WINHTTP: PASS\n");
    ExitProcess(0);
}
