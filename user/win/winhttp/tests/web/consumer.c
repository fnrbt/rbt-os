// An ordinary WinHTTP application: it imports winhttp.dll and KERNEL32 and nothing else.
// The command line is "SCENARIO PORT". EntryPoint returns 0 or the failing line.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <winhttp.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
// The call fails with exactly this error.
#define FAILS(call, error) do { SetLastError(0); CHECK(!(call) && GetLastError() == (error)); } while (0)

enum { Room = 300001 };
static char data[Room];
static INTERNET_PORT port;
static DWORD secureFlag;
static HINTERNET session, connection;

static BOOL same(const char *text, DWORD length)
{
    DWORD i = 0;
    while (i < length && text[i] && data[i] == text[i]) ++i;
    return i == length && !text[i];
}

static BOOL contains(const char *text)
{
    for (const char *at = data; *at; ++at) {
        DWORD i = 0;
        while (text[i] && at[i] == text[i]) ++i;
        if (!text[i]) return TRUE;
    }
    return FALSE;
}

static BOOL sameWide(const WCHAR *a, const WCHAR *b)
{
    while (*a && *a == *b) ++a, ++b;
    return *a == *b;
}

static char pattern(DWORD i) { return (char)(i * 31 + (i >> 8) * 7); }

static HINTERNET get(const WCHAR *target)
{
    return WinHttpOpenRequest(connection, NULL, target, NULL, NULL, NULL, secureFlag);
}

static BOOL exchange(HINTERNET request)
{
    return WinHttpSendRequest(request, NULL, 0, NULL, 0, 0, 0) && WinHttpReceiveResponse(request, NULL);
}

static DWORD status(HINTERNET request)
{
    DWORD value = 0, size = sizeof value;
    const DWORD info = WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER;
    return WinHttpQueryHeaders(request, info, NULL, &value, &size, NULL) && size == sizeof value ? value : 0;
}

// The whole body, which must be the text.
static int body(HINTERNET request, const char *text)
{
    DWORD size;
    CHECK(WinHttpReadData(request, data, Room, &size) && same(text, size));
    CHECK(WinHttpReadData(request, data, Room, &size) && size == 0);
    CHECK(WinHttpQueryDataAvailable(request, &size) && size == 0);
    return 0;
}

static int fetch(const WCHAR *target, DWORD code, const char *text)
{
    const HINTERNET request = get(target);
    CHECK(request && exchange(request) && status(request) == code);
    RUN(body(request, text));
    CHECK(WinHttpCloseHandle(request));
    return 0;
}

static int post(void)
{
    enum { First = 5000, Total = 25000 };
    for (DWORD i = 0; i < Total; ++i) data[i] = pattern(i);
    const HINTERNET request = WinHttpOpenRequest(connection, L"POST", L"/echo", L"HTTP/1.1", NULL, NULL, secureFlag);
    CHECK(request && WinHttpSendRequest(request, L"X-Test: 1", (DWORD)-1, data, First, Total, 7));
    DWORD size;
    for (DWORD at = First; at < Total; at += 10000) CHECK(WinHttpWriteData(request, data + at, 10000, &size) && size == 10000);
    FAILS(WinHttpWriteData(request, data, 1, &size), ERROR_INVALID_PARAMETER);
    for (DWORD i = 0; i < Total; ++i) data[i] = 0;
    CHECK(WinHttpReceiveResponse(request, NULL) && status(request) == 200);
    CHECK(WinHttpReadData(request, data, Room, &size) && size == Total);
    for (DWORD i = 0; i < Total; ++i) CHECK(data[i] == pattern(i));
    CHECK(WinHttpCloseHandle(request));
    return 0;
}

static int bigBody(void)
{
    const HINTERNET request = get(L"/big");
    CHECK(request && exchange(request));
    DWORD at = 0, size;
    while (WinHttpQueryDataAvailable(request, &size) && size) {
        const DWORD ready = size;
        CHECK(at + ready <= 300000 && WinHttpReadData(request, data + at, ready, &size) && size == ready);
        at += size;
    }
    CHECK(at == 300000);
    for (DWORD i = 0; i < at; ++i) CHECK(data[i] == pattern(i));
    CHECK(WinHttpCloseHandle(request));
    return 0;
}

static int redirects(void)
{
    RUN(fetch(L"/a/relative", 200, "query"));
    RUN(fetch(L"/absolute", 200, "hello"));
    static const WCHAR *const away[] = {L"/otherhost", L"/otherport", L"/otherscheme", L"/loop"};
    for (unsigned i = 0; i < sizeof away / sizeof *away; ++i) {
        const HINTERNET request = get(away[i]);
        CHECK(request && WinHttpSendRequest(request, NULL, 0, NULL, 0, 0, 0));
        FAILS(WinHttpReceiveResponse(request, NULL), ERROR_WINHTTP_REDIRECT_FAILED);
        CHECK(WinHttpCloseHandle(request));
    }
    HINTERNET request = get(L"/otherhost");
    DWORD value = WINHTTP_DISABLE_REDIRECTS;
    CHECK(request && WinHttpSetOption(request, WINHTTP_OPTION_DISABLE_FEATURE, &value, sizeof value));
    CHECK(exchange(request) && status(request) == 302);
    RUN(body(request, "moved"));
    CHECK(WinHttpCloseHandle(request));
    request = get(L"/hello");
    value = WINHTTP_OPTION_REDIRECT_POLICY_ALWAYS;
    FAILS(WinHttpSetOption(request, WINHTTP_OPTION_REDIRECT_POLICY, &value, sizeof value), ERROR_NOT_SUPPORTED);
    CHECK(WinHttpCloseHandle(request));
    return 0;
}

static int denied(void)
{
    const HINTERNET elsewhere = WinHttpConnect(session, L"127.0.0.1", port, 0);
    CHECK(elsewhere);
    FAILS(WinHttpOpenRequest(elsewhere, NULL, L"/hello", NULL, NULL, NULL, secureFlag), ERROR_ACCESS_DENIED);
    CHECK(WinHttpCloseHandle(elsewhere));
    const HINTERNET otherPort = WinHttpConnect(session, L"localhost", (INTERNET_PORT)(port ^ 1), 0);
    CHECK(otherPort);
    FAILS(WinHttpOpenRequest(otherPort, NULL, L"/hello", NULL, NULL, NULL, secureFlag), ERROR_ACCESS_DENIED);
    CHECK(WinHttpCloseHandle(otherPort));
    // Neither up nor, above all, down.
    FAILS(WinHttpOpenRequest(connection, NULL, L"/hello", NULL, NULL, NULL, secureFlag ^ WINHTTP_FLAG_SECURE), ERROR_ACCESS_DENIED);
    return 0;
}

static int headers(void)
{
    LPCWSTR types[] = {L"text/plain", L"*/*", NULL};
    HINTERNET request = WinHttpOpenRequest(connection, L"GET", L"head", NULL, L"http://from/", types, secureFlag);
    CHECK(request);
    CHECK(WinHttpAddRequestHeaders(request, L"One: 1\r\nTwo:  2 \r\n\r\n", (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD));
    CHECK(WinHttpAddRequestHeaders(request, L"Two: 3XX", 6, WINHTTP_ADDREQ_FLAG_REPLACE));
    FAILS(WinHttpAddRequestHeaders(request, L"One: 1", (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD_IF_NEW), ERROR_WINHTTP_HEADER_ALREADY_EXISTS);
    FAILS(WinHttpAddRequestHeaders(request, L"None", (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD), ERROR_WINHTTP_INVALID_HEADER);
    FAILS(WinHttpAddRequestHeaders(request, L"Host: other", (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD), ERROR_ACCESS_DENIED);
    static WCHAR longLine[9010] = L"Long: ";
    for (int i = 6; i < 9006; ++i) longLine[i] = L'x';
    CHECK(WinHttpAddRequestHeaders(request, longLine, (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD));
    DWORD size;
    FAILS(WinHttpReceiveResponse(request, NULL), ERROR_WINHTTP_INCORRECT_HANDLE_STATE);
    FAILS(WinHttpReadData(request, data, 1, &size), ERROR_WINHTTP_INCORRECT_HANDLE_STATE);
    CHECK(exchange(request) && WinHttpReadData(request, data, Room - 1, &size));
    data[size] = 0;
    CHECK(contains("GET /head HTTP/1.1\r\n") && contains("\r\nUser-Agent: Test/1\r\n") && contains("\r\nReferer: http://from/\r\n"));
    CHECK(contains("\r\nAccept: text/plain, */*\r\n") && contains("\r\nOne: 1\r\n") && contains("\r\nTwo: 3\r\n"));
    CHECK(size > 9000 && contains("Long: xxxxxxxxxx") && !contains("other"));
    CHECK(WinHttpCloseHandle(request));

    request = get(L"/missing");
    CHECK(request && exchange(request) && status(request) == 404);
    WCHAR text[200];
    size = 0;
    FAILS(WinHttpQueryHeaders(request, WINHTTP_QUERY_STATUS_TEXT, NULL, NULL, &size, NULL), ERROR_INSUFFICIENT_BUFFER);
    CHECK(size == 18);
    --size;
    FAILS(WinHttpQueryHeaders(request, WINHTTP_QUERY_STATUS_TEXT, NULL, text, &size, NULL), ERROR_INSUFFICIENT_BUFFER);
    CHECK(size == 18 && WinHttpQueryHeaders(request, WINHTTP_QUERY_STATUS_TEXT, NULL, text, &size, NULL));
    CHECK(size == 16 && sameWide(text, L"Not Here"));
    DWORD index = 0;
    size = sizeof text;
    CHECK(WinHttpQueryHeaders(request, WINHTTP_QUERY_CUSTOM, L"X-Twice", text, &size, &index) && index == 1 && sameWide(text, L"one"));
    size = sizeof text;
    CHECK(WinHttpQueryHeaders(request, WINHTTP_QUERY_CUSTOM, L"X-Twice", text, &size, &index) && index == 2 && sameWide(text, L"two"));
    size = sizeof text;
    FAILS(WinHttpQueryHeaders(request, WINHTTP_QUERY_CUSTOM, L"X-Twice", text, &size, &index), ERROR_WINHTTP_HEADER_NOT_FOUND);
    FAILS(WinHttpQueryHeaders(request, WINHTTP_QUERY_LOCATION, NULL, text, &size, NULL), ERROR_WINHTTP_HEADER_NOT_FOUND);
    size = sizeof text;
    CHECK(WinHttpQueryHeaders(request, WINHTTP_QUERY_RAW_HEADERS_CRLF, NULL, text, &size, NULL));
    CHECK(sameWide(text, L"HTTP/1.1 404 Not Here\r\nContent-Length: 4\r\nX-Twice: one\r\nx-twice: two\r\n\r\n"));
    RUN(body(request, "gone"));
    CHECK(WinHttpCloseHandle(request));

    request = get(L"/a b\u00e9\xd83d\xde00%?x y");
    CHECK(request && exchange(request) && status(request) == 400 && WinHttpCloseHandle(request));
    FAILS(get(L"/a#b"), ERROR_WINHTTP_INVALID_URL);
    return 0;
}

static int misuse(void)
{
    FAILS(WinHttpOpen(NULL, 0, NULL, NULL, WINHTTP_FLAG_ASYNC), ERROR_NOT_SUPPORTED);
    FAILS(WinHttpOpen(NULL, WINHTTP_ACCESS_TYPE_NAMED_PROXY, L"proxy", NULL, 0), ERROR_NOT_SUPPORTED);
    FAILS(WinHttpConnect(connection, L"localhost", port, 0), ERROR_WINHTTP_INCORRECT_HANDLE_TYPE);
    FAILS(WinHttpOpenRequest(session, NULL, NULL, NULL, NULL, NULL, 0), ERROR_WINHTTP_INCORRECT_HANDLE_TYPE);
    FAILS(WinHttpCloseHandle(NULL), ERROR_INVALID_HANDLE);
    FAILS(WinHttpCloseHandle((HINTERNET)(INT_PTR)-1), ERROR_INVALID_HANDLE);
    SetLastError(0);
    CHECK(WinHttpSetStatusCallback(session, (WINHTTP_STATUS_CALLBACK)(INT_PTR)1, 0, 0) == WINHTTP_INVALID_STATUS_CALLBACK);
    CHECK(GetLastError() == ERROR_NOT_SUPPORTED);
    const HINTERNET request = get(L"/hello");
    DWORD value = 0x3300; // Every SECURITY_FLAG_IGNORE.
    FAILS(WinHttpSetOption(request, WINHTTP_OPTION_SECURITY_FLAGS, &value, sizeof value), ERROR_NOT_SUPPORTED);
    value = WINHTTP_FLAG_SECURE_PROTOCOL_TLS1;
    FAILS(WinHttpSetOption(request, WINHTTP_OPTION_SECURE_PROTOCOLS, &value, sizeof value), ERROR_NOT_SUPPORTED);
    FAILS(WinHttpSetOption(request, 9999, &value, sizeof value), ERROR_WINHTTP_INVALID_OPTION);
    DWORD size = sizeof value;
    CHECK(WinHttpQueryOption(request, WINHTTP_OPTION_HANDLE_TYPE, &value, &size) && value == WINHTTP_HANDLE_TYPE_REQUEST);
    CHECK(WinHttpCloseHandle(request));
    FAILS(WinHttpCloseHandle(request), ERROR_INVALID_HANDLE);
    FAILS(WinHttpSendRequest(request, NULL, 0, NULL, 0, 0, 0), ERROR_INVALID_HANDLE);

    HINTERNET many[64];
    unsigned count = 0;
    while (count < 64 && (many[count] = WinHttpOpen(NULL, 0, NULL, NULL, 0))) ++count;
    CHECK(count > 8 && count < 64 && GetLastError() == ERROR_WINHTTP_OUT_OF_HANDLES);
    while (count) CHECK(WinHttpCloseHandle(many[--count]));
    return 0;
}

static DWORD cancelled;
static DWORD WINAPI waiter(void *request)
{
    cancelled = WinHttpReceiveResponse(request, NULL) ? 0 : GetLastError();
    return 0;
}

static int waiting(void)
{
    HINTERNET request = get(L"/slow");
    DWORD value = 200;
    CHECK(request && WinHttpSetOption(request, WINHTTP_OPTION_RECEIVE_RESPONSE_TIMEOUT, &value, sizeof value));
    CHECK(WinHttpSendRequest(request, NULL, 0, NULL, 0, 0, 0));
    DWORD started = GetTickCount();
    FAILS(WinHttpReceiveResponse(request, NULL), ERROR_WINHTTP_TIMEOUT);
    CHECK(GetTickCount() - started >= 200 && GetTickCount() - started < 1300);
    CHECK(WinHttpCloseHandle(request));

    // What arrived is delivered; the next call reports the timeout.
    request = get(L"/stall");
    CHECK(request && WinHttpSetTimeouts(request, 0, 0, 0, 200) && exchange(request));
    DWORD size;
    CHECK(WinHttpReadData(request, data, 10, &size) && same("stall", size));
    FAILS(WinHttpReadData(request, data, 10, &size), ERROR_WINHTTP_TIMEOUT);
    CHECK(size == 0 && WinHttpCloseHandle(request));

    // Closing the handle ends a call that is waiting on it.
    request = get(L"/slow");
    CHECK(request && WinHttpSendRequest(request, NULL, 0, NULL, 0, 0, 0));
    const HANDLE thread = CreateThread(NULL, 0, waiter, request, 0, NULL);
    Sleep(100);
    FAILS(WinHttpQueryDataAvailable(request, &size), ERROR_WINHTTP_INCORRECT_HANDLE_STATE); // One call at a time.
    started = GetTickCount();
    CHECK(WinHttpCloseHandle(request) && WaitForSingleObject(thread, INFINITE) == WAIT_OBJECT_0);
    CHECK(cancelled == ERROR_WINHTTP_OPERATION_CANCELLED && GetTickCount() - started < 500);
    CloseHandle(thread);
    return 0;
}

static int broken(void)
{
    HINTERNET request = get(L"/short");
    DWORD size;
    CHECK(request && exchange(request) && WinHttpReadData(request, data, 10, &size) && same("short", size));
    FAILS(WinHttpReadData(request, data, 10, &size), ERROR_WINHTTP_CONNECTION_ERROR);
    CHECK(WinHttpCloseHandle(request));
    request = get(L"/both");
    CHECK(request && WinHttpSendRequest(request, NULL, 0, NULL, 0, 0, 0));
    FAILS(WinHttpReceiveResponse(request, NULL), ERROR_WINHTTP_INVALID_SERVER_RESPONSE);
    CHECK(WinHttpCloseHandle(request));
    return 0;
}

static int refused(void) // The server certificate is not acceptable.
{
    const HINTERNET request = get(L"/hello");
    CHECK(request);
    FAILS(WinHttpSendRequest(request, NULL, 0, NULL, 0, 0, 0), ERROR_WINHTTP_SECURE_FAILURE);
    FAILS(WinHttpReceiveResponse(request, NULL), ERROR_WINHTTP_SECURE_FAILURE);
    FAILS(WinHttpOpenRequest(connection, NULL, L"/hello", NULL, NULL, NULL, 0), ERROR_ACCESS_DENIED);
    CHECK(WinHttpCloseHandle(request));
    return 0;
}

static int revoked(void) // The broker revokes the grant during the fourth read.
{
    const HINTERNET request = get(L"/big");
    DWORD size;
    CHECK(request && exchange(request));
    for (int i = 0; i < 3; ++i) CHECK(WinHttpReadData(request, data, 1000, &size) && size == 1000);
    FAILS(WinHttpReadData(request, data, 1000, &size), ERROR_ACCESS_DENIED);
    CHECK(size == 0);
    FAILS(get(L"/hello"), ERROR_ACCESS_DENIED);
    CHECK(WinHttpCloseHandle(request));
    return 0;
}

int WINAPI EntryPoint(void)
{
    const WCHAR *arguments = GetCommandLineW();
    const WCHAR scenario = arguments[0], detail = arguments[4]; // http, https, insecure, misnamed, revoked
    while (*arguments && *arguments != L' ') ++arguments;
    while (*++arguments) port = (INTERNET_PORT)(port * 10 + (*arguments - L'0'));
    if (scenario == L'i' || scenario == L'm' || (scenario == L'h' && detail == L's')) secureFlag = WINHTTP_FLAG_SECURE;

    session = WinHttpOpen(L"Test/1", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    CHECK(session);
    connection = WinHttpConnect(session, scenario == L'm' ? L"localhost.example" : L"LocalHost", port, 0);
    CHECK(connection);
    if (scenario == L'i' || scenario == L'm') return refused();
    if (scenario == L'r') return revoked();
    RUN(fetch(L"/hello", 200, "hello"));
    RUN(fetch(L"/chunked", 200, "first and second"));
    RUN(fetch(L"/close", 200, "until close"));
    RUN(fetch(L"/empty", 204, ""));
    RUN(post());
    RUN(bigBody());
    RUN(redirects());
    RUN(denied());
    RUN(headers());
    RUN(misuse());
    RUN(waiting());
    RUN(broken());
    // Leave a request open: unloading the DLL must close it.
    const HINTERNET left = get(L"/big");
    CHECK(left && exchange(left));
    return 0;
}
