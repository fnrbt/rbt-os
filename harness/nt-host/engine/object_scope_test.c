// Host test of NtObjectScope.fs. object_scope_test.sh links this with the Windows object itself.
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <uchar.h>
#include <unistd.h>

__attribute__((ms_abi)) int64_t RbtResolveObjectName(int64_t grant, int64_t root, int64_t directory,
                                                     int64_t address, int64_t bytes, int64_t session);

enum { Grant = 7, Shared = 4096 + Grant, Session = 12, MaxBytes = 65532, Arena = 1 << 17 };
enum { Object = 0, Directory = 1 };
#define DENIED (-1)
#define UNITS(text) (sizeof(text) / sizeof(char16_t) - 1)
#define BASE u"\\BaseNamedObjects"
#define OWN u"\\Sessions\\12\\BaseNamedObjects"

static uint8_t *guard; // The first byte after the arena. Reading it faults.
static int checks, failures;

// The name ends at the guard page, so that reading past it faults.
static int64_t resolve(int64_t grant, int64_t root, int64_t directory, const void *name, int64_t bytes,
                       int64_t session)
{
    uint8_t *at = guard - bytes;
    memcpy(at, name, (size_t)bytes);
    const int64_t result = RbtResolveObjectName(grant, root, directory, (int64_t)(uintptr_t)at, bytes, session);
    if (memcmp(at, name, (size_t)bytes) != 0) {
        fputs("the name was modified\n", stderr);
        ++failures;
    }
    return result;
}

static void expect(int line, int64_t actual, int64_t expected)
{
    ++checks;
    if (actual == expected) return;
    fprintf(stderr, "object_scope_test.c:%d: got %lld, expected %lld\n", line, (long long)actual,
            (long long)expected);
    ++failures;
}

#define CHECK(root, directory, text, session, expected) \
    expect(__LINE__, resolve(Grant, root, directory, text, 2 * UNITS(text), session), expected)
// The leaf must start right after `prefix`.
#define LEAF(root, prefix, leaf) CHECK(root, Object, prefix leaf, Session, 2 * (int64_t)UNITS(prefix))
#define NO_LEAF(root, text) CHECK(root, Object, text, Session, DENIED)
#define DIRECTORY(root, text) CHECK(root, Directory, text, Session, 2 * (int64_t)UNITS(text))
#define NO_DIRECTORY(root, text) CHECK(root, Directory, text, Session, DENIED)
#define RAW(grant, root, directory, address, bytes, session) \
    expect(__LINE__, RbtResolveObjectName(grant, root, directory, address, bytes, session), DENIED)

static void arguments(void)
{
    static const char16_t name[] = u"Event";
    const int64_t bytes = 2 * UNITS(name), at = (int64_t)(uintptr_t)name;
    expect(__LINE__, resolve(1, 1, Object, name, bytes, 0), 0);
    expect(__LINE__, resolve(4095, 4095, Object, name, bytes, 0xFFFFFFFF), 0);
    static const int64_t grants[] = { 0, -1, 4096, 8192, 8193, 12289, INT64_MIN, INT64_MAX,
                                      (1ll << 32) + Grant, (1ll << 32) + Shared };
    for (size_t i = 0; i < sizeof grants / sizeof *grants; ++i) {
        RAW(grants[i], grants[i], Object, at, bytes, Session);
        RAW(grants[i], 0, Directory, (int64_t)(uintptr_t)BASE, 2 * UNITS(BASE), Session);
        if (grants[i] != 0) {
            RAW(Grant, grants[i], Object, at, bytes, Session);
            RAW(Shared, grants[i], Object, at, bytes, Session);
        }
    }
    RAW(Grant, Grant + 1, Object, at, bytes, Session);
    RAW(Grant, Grant - 1, Directory, (int64_t)(uintptr_t)u"Global", 12, Session);
    RAW(Grant, Grant, 2, at, bytes, Session);
    RAW(Grant, Grant, -1, at, bytes, Session);
    RAW(Grant, Grant, Object, 0, bytes, Session);
    RAW(Grant, Grant, Object, at, 0, Session);
    RAW(Grant, Grant, Directory, at, 0, Session);
    RAW(Grant, Grant, Object, at, -2, Session);
    RAW(Grant, Grant, Object, at, bytes - 1, Session);
    RAW(Grant, Grant, Object, at, INT64_MIN, Session);
    RAW(Grant, Grant, Object, at, bytes, -1);
    RAW(Grant, Grant, Object, at, bytes, 1ll << 32);
}

// Private groups are 1..4095 and shared ones 4097..8191. A root works only in its own group.
static void groups(void)
{
    static const char16_t leaf[] = u"Global\\Event", alias[] = u"Local", path[] = BASE u"\\Event";
    static const int64_t valid[] = { 1, Grant, Grant + 1, 4095, 4097, Shared, Shared + 1, 8191 };
    enum { Count = sizeof valid / sizeof *valid };
    for (size_t i = 0; i < Count; ++i) {
        expect(__LINE__, resolve(valid[i], 0, Object, path, 2 * UNITS(path), Session), 2 * UNITS(BASE u"\\"));
        expect(__LINE__, resolve(valid[i], 0, Directory, BASE, 2 * UNITS(BASE), Session), 2 * UNITS(BASE));
        for (size_t j = 0; j < Count; ++j) {
            expect(__LINE__, resolve(valid[i], valid[j], Object, leaf, 2 * UNITS(leaf), Session),
                   i == j ? 2 * (int64_t)UNITS(u"Global\\") : DENIED);
            expect(__LINE__, resolve(valid[i], valid[j], Directory, alias, 2 * UNITS(alias), Session),
                   i == j ? 2 * (int64_t)UNITS(alias) : DENIED);
        }
    }
}

static void absolute(void)
{
    LEAF(0, BASE u"\\", u"Event");
    LEAF(0, u"\\bASEnAMEDoBJECTS\\", u"MiXeD");
    LEAF(0, OWN u"\\", u"Event");
    LEAF(0, u"\\SESSIONS\\12\\BASENAMEDOBJECTS\\", u"x");
    LEAF(0, BASE u"\\Global\\", u"Event");
    LEAF(0, BASE u"\\lOCAL\\", u"Event");
    LEAF(0, OWN u"\\GLOBAL\\", u"Event");
    LEAF(0, OWN u"\\Local\\", u"Event");
    LEAF(0, BASE u"\\", u"Global"); // An alias without a tail is an ordinary leaf.
    LEAF(0, BASE u"\\", u"Globals");

    NO_LEAF(0, u"Event"); // Relative names need a root.
    NO_LEAF(0, u"Global\\Event");
    NO_LEAF(0, u"BaseNamedObjects\\Event");
    NO_LEAF(0, u"\\");
    NO_LEAF(0, u"\\Event");
    NO_LEAF(0, u"\\Global\\Event");
    NO_LEAF(0, BASE);
    NO_LEAF(0, BASE u"\\");
    NO_LEAF(0, OWN);
    NO_LEAF(0, OWN u"\\");
    NO_LEAF(0, BASE u"2\\Event");
    NO_LEAF(0, BASE u"|Event");
    NO_LEAF(0, u"|BaseNamedObjects\\Event"); // '|' is '\' with bit 5 set.
    NO_LEAF(0, u"|Sessions|12\\BaseNamedObjects\\Event");
    NO_LEAF(0, u"\\\\BaseNamedObjects\\Event");
    NO_LEAF(0, u"\\??" BASE u"\\Event");
    NO_LEAF(0, u"/BaseNamedObjects/Event");
    NO_LEAF(0, u"\\\u0162aseNamedObjects\\Event"); // The low byte of the first letter is 'b'.
    NO_LEAF(0, u"\\Ba\u017FeNamedObjects\\Event"); // U+017F folds to 's' only outside ASCII.
    NO_LEAF(0, u"\\KernelObjects\\Event");
    NO_LEAF(0, u"\\Device\\Event");
}

static void sessions(void)
{
    CHECK(0, Object, u"\\Sessions\\0\\BaseNamedObjects\\E", 0, 58);
    CHECK(0, Object, u"\\Sessions\\4294967295\\BaseNamedObjects\\E", 0xFFFFFFFF, 76);
    CHECK(0, Object, u"\\Sessions\\1\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\2\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\13\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\123\\BaseNamedObjects\\E", Session, DENIED);
    // Zeros may pad the number to ten digits, as in policy_session.
    LEAF(0, u"\\Sessions\\012\\BaseNamedObjects\\", u"E");
    LEAF(0, u"\\Sessions\\0000000012\\BaseNamedObjects\\", u"E");
    DIRECTORY(0, u"\\Sessions\\0000000012\\BaseNamedObjects");
    CHECK(0, Object, u"\\Sessions\\00\\BaseNamedObjects\\E", 0, 60);
    CHECK(0, Object, u"\\Sessions\\0000000000\\BaseNamedObjects\\E", 0, 76);
    CHECK(0, Object, u"\\Sessions\\00000000012\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\00000000000\\BaseNamedObjects\\E", 0, DENIED);
    CHECK(0, Object, u"\\Sessions\\0000000013\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\0000000000\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\\\BaseNamedObjects\\E", 0, DENIED);
    CHECK(0, Object, u"\\Sessions\\+12\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\-1\\BaseNamedObjects\\E", 1, DENIED);
    CHECK(0, Object, u"\\Sessions\\1:\\BaseNamedObjects\\E", 20, DENIED); // ':' follows '9'.
    CHECK(0, Object, u"\\Sessions\\0xC\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\\u0661\\BaseNamedObjects\\E", 1, DENIED); // Arabic-Indic digit.
    // 2^32 + 12 and 2^64 + 12, and ten digits with an eleventh.
    CHECK(0, Object, u"\\Sessions\\4294967308\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\18446744073709551628\\BaseNamedObjects\\E", Session, DENIED);
    CHECK(0, Object, u"\\Sessions\\42949672950\\BaseNamedObjects\\E", 0xFFFFFFFF, DENIED);
    NO_LEAF(0, u"\\Sessions\\12");
    NO_LEAF(0, u"\\Sessions\\12\\");
    NO_LEAF(0, u"\\Sessions\\12\\Event");
    NO_LEAF(0, u"\\Sessions\\12\\Windows\\Event");
    NO_LEAF(0, u"\\Sessions\\BNOLINKS\\12\\Event");
    NO_LEAF(0, u"\\Sessions\\12" OWN u"\\Event");
    NO_LEAF(0, u"\\Session\\12\\BaseNamedObjects\\Event");
}

static void relative(void)
{
    LEAF(Grant, u"", u"Event");
    LEAF(Grant, u"", u"e");
    LEAF(Grant, u"Global\\", u"Event");
    LEAF(Grant, u"lOcAl\\", u"Event");
    LEAF(Grant, u"Global\\", u"Local"); // One alias is a prefix, the next is a leaf.
    LEAF(Grant, u"", u"Global");
    LEAF(Grant, u"", u"local");
    LEAF(Grant, u"", u"Locals");
    LEAF(Grant, u"", u"Global|Event");
    LEAF(Grant, u"", u"a/b:*? .");
    LEAF(Grant, u"", u"\u00c9v\u00e9nement\U0001f600");
    LEAF(Grant, u"", u"\u5c5c\u005b"); // Bytes 5C, but no separator.

    NO_LEAF(Grant, u"\\");
    NO_LEAF(Grant, u"\\Event");
    NO_LEAF(Grant, u"Event\\");
    NO_LEAF(Grant, u"a\\b");
    NO_LEAF(Grant, u"Global\\");
    NO_LEAF(Grant, u"Local\\");
    NO_LEAF(Grant, u"Global\\\\Event");
    NO_LEAF(Grant, u"Global\\a\\b");
    NO_LEAF(Grant, u"Global\\Local\\Event");
    NO_LEAF(Grant, u"Global\\Global\\Event");
    NO_LEAF(Grant, u"Globals\\Event");
    NO_LEAF(Grant, u"Loca\\Event");
    NO_LEAF(Grant, u"Session\\12\\Event");
    NO_LEAF(Grant, u"\0");
    NO_LEAF(Grant, u"\0Event");
    NO_LEAF(Grant, u"Ev\0ent");
    NO_LEAF(Grant, u"Event\0");
    NO_LEAF(Grant, u"Global\0Event\\x");
    NO_LEAF(Grant, u"Global\\Event\0");
    NO_LEAF(0, BASE u"\\Event\0");
    NO_LEAF(0, BASE u"\\a\\b");
    NO_LEAF(0, BASE u"\\Restricted\\Event");
    NO_LEAF(0, BASE u"\\\\Event");
    NO_LEAF(0, BASE u"\\Global\\");
    NO_LEAF(0, OWN u"\\Global\\Local\\Event");
    NO_LEAF(Grant, BASE u"\\Event"); // An absolute name under a root.
    NO_LEAF(Grant, OWN u"\\Event");
}

static void directories(void)
{
    DIRECTORY(0, BASE);
    DIRECTORY(0, OWN);
    DIRECTORY(0, u"\\basenamedobjects");
    DIRECTORY(0, BASE u"\\Global");
    DIRECTORY(0, BASE u"\\LOCAL");
    DIRECTORY(0, OWN u"\\global");
    DIRECTORY(0, OWN u"\\Local");
    DIRECTORY(Grant, u"Global");
    DIRECTORY(Grant, u"local");

    NO_DIRECTORY(0, u"\\");
    NO_DIRECTORY(0, u"\\Sessions");
    NO_DIRECTORY(0, u"\\Sessions\\12");
    NO_DIRECTORY(0, u"\\Sessions\\13\\BaseNamedObjects");
    NO_DIRECTORY(0, BASE u"\\");
    NO_DIRECTORY(0, BASE u"s");
    NO_DIRECTORY(0, BASE u"\0");
    NO_DIRECTORY(0, BASE u"\\Restricted");
    NO_DIRECTORY(0, BASE u"\\Globals");
    NO_DIRECTORY(0, BASE u"\\Global\\");
    NO_DIRECTORY(0, BASE u"\\Global\\Local");
    NO_DIRECTORY(0, u"Global");
    NO_DIRECTORY(0, u"\\Global");
    NO_DIRECTORY(Grant, u"Event");
    NO_DIRECTORY(Grant, u"Global\\");
    NO_DIRECTORY(Grant, u"\\Global");
    NO_DIRECTORY(Grant, u"Global\0");
    NO_DIRECTORY(Grant, BASE);
}

// Every truncation of a name, each against the guard page.
static void truncations(void)
{
    static const char16_t name[] = OWN u"\\Global\\Event";
    const int64_t base = UNITS(OWN), alias = UNITS(OWN u"\\Global");
    for (int64_t units = 1; units <= (int64_t)UNITS(name); ++units) {
        const int64_t leaf = units > alias + 1 ? alias + 1 : units > base + 1 && units <= alias ? base + 1 : 0;
        expect(__LINE__, resolve(Grant, 0, Object, name, 2 * units, Session), leaf ? 2 * leaf : DENIED);
        expect(__LINE__, resolve(Grant, 0, Directory, name, 2 * units, Session),
               units == base || units == alias ? 2 * units : DENIED);
    }
}

static void longest(void)
{
    static char16_t name[MaxBytes / 2 + 1];
    for (size_t i = 0; i < sizeof name / sizeof *name; ++i) name[i] = u'a';
    expect(__LINE__, resolve(Grant, Grant, Object, name, MaxBytes, Session), 0);
    expect(__LINE__, resolve(Grant, Grant, Object, name, MaxBytes + 2, Session), DENIED);
    name[MaxBytes / 2 - 1] = u'\\'; // The last unit is examined too.
    expect(__LINE__, resolve(Grant, Grant, Object, name, MaxBytes, Session), DENIED);
}

int main(void)
{
    const long page = sysconf(_SC_PAGESIZE);
    uint8_t *arena = mmap(NULL, Arena + (size_t)page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (arena == MAP_FAILED || mprotect(arena + Arena, (size_t)page, PROT_NONE) != 0) {
        perror("object_scope_test");
        return 2;
    }
    guard = arena + Arena;
    arguments();
    groups();
    absolute();
    sessions();
    relative();
    directories();
    truncations();
    longest();
    if (failures) {
        fprintf(stderr, "object scope: %d of %d checks failed\n", failures, checks);
        return 1;
    }
    printf("object scope: %d checks passed\n", checks);
    return 0;
}
