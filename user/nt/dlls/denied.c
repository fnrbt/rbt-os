/* Real Win64 consumer of rbtcap.dll for a process with no broker and no grants.
 * No CRT. The exit code of a failure is the number in the require() that failed;
 * success is exit code 0 and the pass line on stdout. */
#include "client.h"

#define STATUS(value) ((LONGLONG)(LONG)(value))
#define BAD_PARAMETER STATUS(0xC000000D)
#define BAD_NAME      STATUS(0xC0000033)
#define CHARS(text)   ((LONGLONG)(sizeof(text) / sizeof(WCHAR) - 1))
#define PICK(text)    RbtPick((WCHAR[]){ text }, CHARS(text), 0)
#define FILL          0xA5

static void require(UINT code, BOOL ok)
{
    if (!ok) ExitProcess(code);
}

/* A valid request must get as far as the device open and be refused there: access
 * denied, or no such object name or path. Validation errors do not count. */
static BOOL refused(LONGLONG status)
{
    return status == STATUS(0xC0000022) || status == STATUS(0xC0000034) ||
           status == STATUS(0xC000003A);
}

static void fill(void *data, SIZE_T bytes)
{
    for (SIZE_T i = 0; i < bytes; i++) ((UCHAR *)data)[i] = FILL;
}

static BOOL untouched(const void *data, SIZE_T bytes)
{
    for (SIZE_T i = 0; i < bytes; i++)
        if (((const UCHAR *)data)[i] != FILL) return FALSE;
    return TRUE;
}

static void test_clock(void)
{
    ULONGLONG output[3]; /* The middle one is passed; the others are guards. */
    fill(output, sizeof(output));
    require(10, RbtClock(NULL) == BAD_PARAMETER);
    require(11, refused(RbtClock(&output[1])));
    require(12, untouched(output, sizeof(output)));
}

static void test_info(void)
{
    RBTCAP_CLIENT_INFO output[3];
    const LONGLONG size = sizeof(output[1]);
    fill(output, sizeof(output));
    require(20, RbtInfo(NULL, size) == BAD_PARAMETER);
    require(21, RbtInfo(&output[1], 0) == BAD_PARAMETER);
    require(22, RbtInfo(&output[1], size - 1) == BAD_PARAMETER);
    require(23, RbtInfo(&output[1], size + 1) == BAD_PARAMETER);
    require(24, RbtInfo(&output[1], -1) == BAD_PARAMETER);
    require(25, RbtInfo(&output[1], size + (1LL << 32)) == BAD_PARAMETER);
    require(26, untouched(output, sizeof(output)));
    require(27, refused(RbtInfo(&output[1], size)));
    require(28, untouched(output, sizeof(output)));
}

static void test_log(void)
{
    char text[257];
    for (SIZE_T i = 0; i < sizeof(text); i++) text[i] = 'x';
    require(30, RbtLog(NULL, 1) == BAD_PARAMETER);
    require(31, RbtLog(text, 0) == BAD_PARAMETER);
    require(32, RbtLog(text, -1) == BAD_PARAMETER);
    require(33, RbtLog(text, 257) == BAD_PARAMETER);
    require(34, RbtLog(text, 1 + (1LL << 32)) == BAD_PARAMETER);
    require(35, RbtLog("", 1) == BAD_PARAMETER);
    require(36, RbtLog("a\0b", 3) == BAD_PARAMETER);
    /* The length must exclude the terminator. */
    require(37, RbtLog("hello", sizeof("hello")) == BAD_PARAMETER);
    require(38, refused(RbtLog("hello", sizeof("hello") - 1)));
    require(39, refused(RbtLog(text, 1)));
    require(40, refused(RbtLog(text, 256)));
    text[255] = 0;
    require(41, RbtLog(text, 256) == BAD_PARAMETER);
    require(42, refused(RbtLog(text, 255)));
}

static void test_pick(void)
{
    WCHAR alias[65];
    for (SIZE_T i = 0; i < 65; i++) alias[i] = L'a';

    require(50, RbtPick(NULL, 1, 0) == BAD_PARAMETER);
    require(51, RbtPick(alias, 1, 2) == BAD_PARAMETER);
    require(52, RbtPick(alias, 1, -1) == BAD_PARAMETER);
    require(53, RbtPick(alias, 1, 1LL << 32) == BAD_PARAMETER);

    require(54, RbtPick(alias, 0, 0) == BAD_NAME);
    require(55, RbtPick(alias, -1, 0) == BAD_NAME);
    require(56, RbtPick(alias, 64, 0) == BAD_NAME);
    require(57, RbtPick(alias, 64, 1) == BAD_NAME);
    require(58, RbtPick(alias, 1 + (1LL << 32), 0) == BAD_NAME);

    require(60, PICK(L".") == BAD_NAME);
    require(61, PICK(L"..") == BAD_NAME);
    require(62, PICK(L"..\\secret.txt") == BAD_NAME);
    require(63, PICK(L"../secret.txt") == BAD_NAME);
    require(64, PICK(L"dir\\..\\secret.txt") == BAD_NAME);
    require(65, PICK(L"\\Device\\RbtCap\\Clock") == BAD_NAME);
    require(66, PICK(L"C:secret.txt") == BAD_NAME);
    require(67, PICK(L"secret.txt.") == BAD_NAME);
    require(68, PICK(L"secret.txt ") == BAD_NAME);
    require(69, PICK(L"*.txt") == BAD_NAME);
    require(70, PICK(L"a\0b") == BAD_NAME);
    require(71, PICK(L"a\nb") == BAD_NAME);

    require(80, refused(PICK(L"notes.txt")));
    require(81, refused(RbtPick(alias, 1, 0)));
    require(82, refused(RbtPick(alias, 1, 1)));
    require(83, refused(RbtPick(alias, 63, 0)));
    require(84, refused(RbtPick(alias, 63, 1)));
}

static void test_enum_pick(void)
{
    WCHAR output[67]; /* A guard, up to 65 characters of alias, and a guard. */
    WCHAR *alias = &output[1];
    fill(output, sizeof(output));

    require(100, RbtEnumPick(0, NULL, 64) == BAD_PARAMETER);
    require(101, RbtEnumPick(-1, alias, 64) == BAD_PARAMETER);
    require(102, RbtEnumPick(17, alias, 64) == BAD_PARAMETER);
    require(103, RbtEnumPick(1LL << 32, alias, 64) == BAD_PARAMETER);
    require(104, RbtEnumPick(0, alias, 0) == BAD_PARAMETER);
    require(105, RbtEnumPick(0, alias, -1) == BAD_PARAMETER);
    require(106, RbtEnumPick(0, alias, 63) == BAD_PARAMETER);
    /* Negative, but 64 if truncated to 32 bits. */
    require(107, RbtEnumPick(0, alias, 64 - (1LL << 32)) == BAD_PARAMETER);
    require(108, untouched(output, sizeof(output)));

    /* Codes 110..126 identify the ordinal. */
    for (UINT ordinal = 0; ordinal <= 16; ordinal++)
        require(110 + ordinal, refused(RbtEnumPick(ordinal, alias, 64)));
    require(127, refused(RbtEnumPick(0, alias, 65)));
    require(128, untouched(output, sizeof(output)));
}

static void test_choose(void)
{
    WCHAR output[67]; /* As in test_enum_pick. */
    WCHAR *alias = &output[1];
    fill(output, sizeof(output));

    require(43, RbtChoose(2, alias, 64) == BAD_PARAMETER);
    require(44, RbtChoose(-1, alias, 64) == BAD_PARAMETER);
    require(45, RbtChoose(1LL << 32, alias, 64) == BAD_PARAMETER);
    require(46, RbtChoose(2, NULL, 0) == BAD_PARAMETER);
    require(47, RbtChoose(0, NULL, 64) == BAD_PARAMETER);
    require(48, RbtChoose(0, NULL, 1LL << 32) == BAD_PARAMETER);
    require(49, RbtChoose(0, alias, 0) == BAD_PARAMETER);
    require(91, RbtChoose(0, alias, -1) == BAD_PARAMETER);
    require(92, RbtChoose(1, alias, 63) == BAD_PARAMETER);
    require(93, RbtChoose(0, alias, 64 - (1LL << 32)) == BAD_PARAMETER);
    require(94, untouched(output, sizeof(output)));

    require(95, refused(RbtChoose(0, alias, 64)));
    require(96, refused(RbtChoose(1, alias, 64)));
    require(97, refused(RbtChoose(0, alias, 65)));
    require(98, refused(RbtChoose(0, NULL, 0))); /* the query for a chooser */
    require(99, untouched(output, sizeof(output)));
}

void WINAPI entry(void)
{
    static const char pass[] = "rbtcap denied: all checks passed\n";
    DWORD written = 0;
    test_clock();
    test_info();
    test_log();
    test_pick();
    test_enum_pick();
    test_choose();
    require(90, WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), pass, sizeof(pass) - 1, &written, NULL) &&
                written == sizeof(pass) - 1);
    ExitProcess(0);
}
