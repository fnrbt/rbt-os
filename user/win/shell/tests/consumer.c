// An SDK program that imports rbtshell.dll, which check.sh links with transport.S here. Returns the
// line of the first failed check, 10000 + the line in targets.txt, or 0. TestMain adds 100000 times
// the index of the broker's reply.
#include "endpoint.h"
#include <shellapi.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)

int64_t WINAPI CallChecked(const void *function, const int64_t arguments[6]);

static const struct Vector { int line, kind; const WCHAR *text; } vectors[] = {
#include "vectors.inc"
};
static const WCHAR verb[] = L"open", good[] = L"https://example.com/a", empty[] = L"";
static struct Endpoint *endpoint;
static int64_t reply; // The broker's answer to every request: 0 opens, anything else refuses.

static void reset(void)
{
    endpoint->calls = 0;
    endpoint->result = reply;
    SetLastError(12345);
}

// Whether the request ended as it must: a valid one is the broker's to decide, from exactly this
// text, and any other is refused without a call.
static BOOL settled(BOOL opened, BOOL valid, const WCHAR *text)
{
    const BOOL expected = valid && reply == 0;
    if (endpoint->violations || opened != expected || endpoint->calls != (unsigned)valid) return FALSE;
    if (GetLastError() != (expected ? 12345 : ERROR_ACCESS_DENIED)) return FALSE;
    if (!valid) return TRUE;
    int64_t i = 0;
    while (i < endpoint->length && text[i] == endpoint->target[i]) ++i;
    return i == endpoint->length && !text[i];
}

static BOOL execute(LPCWSTR operation, LPCWSTR file, LPCWSTR parameters, LPCWSTR directory, BOOL valid)
{
    reset();
    const int64_t arguments[] = {(intptr_t)0x1234, (intptr_t)operation, (intptr_t)file, (intptr_t)parameters,
                                 (intptr_t)directory, (int64_t)0xdeadbeef00000000 | SW_SHOWNORMAL};
    const int64_t result = CallChecked(ShellExecuteW, arguments);
    return (result > 32 || result == SE_ERR_ACCESSDENIED) && settled(result > 32, valid, file);
}

static SHELLEXECUTEINFOW request(LPCWSTR operation, LPCWSTR file, ULONG mask)
{
    // Every field that needs a mask bit holds garbage.
    return (SHELLEXECUTEINFOW){.cbSize = sizeof(SHELLEXECUTEINFOW), .fMask = mask, .hwnd = (HWND)0x1234,
        .lpVerb = operation, .lpFile = file, .nShow = SW_SHOWNORMAL, .hInstApp = (HINSTANCE)99, .lpIDList = (void *)1,
        .lpClass = (LPCWSTR)1, .hkeyClass = (HKEY)1, .dwHotKey = 1, .hIcon = (HANDLE)1, .hProcess = (HANDLE)1};
}

static BOOL executeEx(SHELLEXECUTEINFOW info, BOOL valid)
{
    const SHELLEXECUTEINFOW before = info;
    reset();
    const int64_t arguments[6] = {(intptr_t)&info};
    const int64_t result = CallChecked(ShellExecuteExW, arguments);
    const BOOL opened = (BOOL)result;
    return (result == TRUE || result == FALSE) && settled(opened, valid, info.lpFile) &&
           (opened ? (intptr_t)info.hInstApp > 32 : (intptr_t)info.hInstApp == SE_ERR_ACCESSDENIED) &&
           !info.hProcess && info.cbSize == before.cbSize && info.fMask == before.fMask && info.hwnd == before.hwnd &&
           info.lpVerb == before.lpVerb && info.lpFile == before.lpFile && info.lpIDList == before.lpIDList &&
           info.lpClass == before.lpClass && info.hkeyClass == before.hkeyClass && info.hIcon == before.hIcon;
}

// The text at the very end of the last mapped page: reading past its terminator faults.
static const WCHAR *atEdge(const WCHAR *text)
{
    int length = 0;
    while (text[length]) ++length;
    WCHAR *copy = (WCHAR *)(GUARD_PAGE + 4096) - length - 1;
    for (int i = 0; i <= length; ++i) copy[i] = text[i];
    return copy;
}

static int testVerbs(void)
{
    CHECK(execute(L"open", good, NULL, NULL, TRUE) && execute(L"OPEN", good, NULL, NULL, TRUE));
    CHECK(execute(L"oPeN", good, NULL, NULL, TRUE) && execute(atEdge(verb), good, NULL, NULL, TRUE));
    CHECK(executeEx(request(L"Open", good, 0), TRUE));
    static const WCHAR *const refused[] = {
        NULL, L"", L"o", L"ope", L"opens", L"open ", L" open", L"openas", L"runas", L"edit", L"print", L"explore",
        L"find", L"properties", L"\u014fpen", L"ope\u016e", L"\xff4fpen", L"\x2fpen", L"open\\command",
    };
    for (unsigned i = 0; i < ARRAYSIZE(refused); ++i) {
        CHECK(execute(refused[i], good, NULL, NULL, FALSE));
        CHECK(executeEx(request(refused[i], good, SEE_MASK_FLAG_NO_UI), FALSE));
        if (refused[i]) CHECK(execute(atEdge(refused[i]), good, NULL, NULL, FALSE));
    }
    return 0;
}

static int testArguments(void)
{
    CHECK(execute(verb, NULL, NULL, NULL, FALSE) && execute(verb, empty, NULL, NULL, FALSE));
    CHECK(execute(verb, good, L"/c calc", NULL, FALSE) && execute(verb, good, empty, NULL, FALSE));
    CHECK(execute(verb, good, NULL, L"C:\\", FALSE) && execute(verb, good, NULL, empty, FALSE));

    SHELLEXECUTEINFOW info = request(verb, good, 0);
    info.lpParameters = L"/c calc";
    CHECK(executeEx(info, FALSE));
    info = request(verb, good, 0);
    info.lpDirectory = L"C:\\";
    CHECK(executeEx(info, FALSE));
    CHECK(executeEx(request(verb, NULL, 0), FALSE));

    CHECK(executeEx(request(verb, good, SEE_MASK_FLAG_NO_UI), TRUE));
    for (int bit = 0; bit < 32; ++bit) {
        const ULONG mask = 1ul << bit;
        if (mask == SEE_MASK_FLAG_NO_UI) continue;
        CHECK(executeEx(request(verb, good, mask), FALSE));
        CHECK(executeEx(request(verb, good, mask | SEE_MASK_FLAG_NO_UI), FALSE));
    }

    reset();
    CHECK(!ShellExecuteExW(NULL) && GetLastError() == ERROR_INVALID_PARAMETER && !endpoint->calls);
    static const DWORD sizes[] = {0, sizeof info - 1, sizeof info + 1, 60, 0xffffffff};
    for (unsigned i = 0; i < ARRAYSIZE(sizes); ++i) {
        info = request(verb, good, 0);
        info.cbSize = sizes[i];
        reset();
        CHECK(!ShellExecuteExW(&info) && GetLastError() == ERROR_INVALID_PARAMETER && !endpoint->calls);
        CHECK(info.hInstApp == (HINSTANCE)99 && info.hProcess == (HANDLE)1); // Not a struct we know
    }
    return 0;
}

static int testTargets(void)
{
    unsigned valid = 0;
    for (unsigned i = 0; i < ARRAYSIZE(vectors); ++i) {
        const struct Vector *v = &vectors[i];
        int length = 0;
        while (v->text[length]) ++length;
        const WCHAR *text = length < 2048 ? atEdge(v->text) : v->text;
        if (!execute(verb, text, NULL, NULL, v->kind != 0) || !executeEx(request(verb, text, 0), v->kind != 0))
            return 10000 + v->line;
        valid += v->kind != 0;
    }
    CHECK(valid >= 25 && ARRAYSIZE(vectors) - valid >= 100);
    return 0;
}

int WINAPI TestMain(unsigned)
{
    // Only 0 is success, in all 64 bits: the old transport's 1 is a refusal, and so is a byte count.
    static const int64_t replies[] = {
        0, -1, 1, -ERROR_ACCESS_DENIED, -14, 2, 33, 1024, 0x100000000, -0x100000000, INT64_MAX, INT64_MIN,
    };
    static int (*const tests[])(void) = {testVerbs, testArguments, testTargets};
    endpoint = EndpointState();
    for (unsigned r = 0; r < ARRAYSIZE(replies); ++r) {
        reply = replies[r];
        for (unsigned i = 0; i < ARRAYSIZE(tests); ++i) {
            const int line = tests[i]();
            if (line) return (int)r * 100000 + line;
        }
    }
    return 0;
}
