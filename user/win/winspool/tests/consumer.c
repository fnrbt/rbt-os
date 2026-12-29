// An SDK consumer of winspool.drv, compiled twice without a CRT.
// By default it is the guest's printproof.exe, which expects a grant of at least 7 bytes per job,
// and commits exactly one job: `proof`. It imports only winspool.drv, ExitProcess and GetLastError.
// With HOST_TEST it is a native test on a real PrintGrant.fs, which also covers quota and revocation.
// Each test returns the line of its first failed check, or 0.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <winspool.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(test) do { const int line = (test); if (line) return line; } while (0)

#define LAST_ERROR(code) (GetLastError() == (code))

#ifdef HOST_TEST
// endpoint.c
void TestGrant(unsigned bytes); // A fresh grant with this quota per job, or none. Empties the output.
void TestRevoke(void);
int TestOutput(const void *data, unsigned bytes); // Is this the last committed job? 0 bytes: was there none?
int TestLoad(void);   // DllMain. Both also fail if the library has misused KERNEL32.
int TestUnload(void);
#define OUTPUT(data, bytes) TestOutput(data, bytes)
#else
#define OUTPUT(data, bytes) TRUE // The guest cannot see it.
#endif

#define FILL 0xcc

static const WCHAR queue[] = L"RBT RAW Output";
static const BYTE proof[] = {0x52, 0x42, 0x54, 0, 0xff, 0x0d, 0x0a};
static const BYTE other[] = {1, 2, 3, 4, 5, 6, 7};
static HANDLE printer;

// --- both character sets --------------------------------------------------------------

static LPSTR narrow(const WCHAR *text, CHAR *out)
{
    if (!text) return NULL;
    unsigned i = 0;
    do out[i] = (CHAR)text[i]; while (text[i++]);
    return out;
}

// Without an access mask there are no defaults at all.
static BOOL openQueue(BOOL wide, const WCHAR *name, ACCESS_MASK access)
{
    printer = NULL;
    if (wide) {
        PRINTER_DEFAULTSW defaults = {(LPWSTR)L"RAW", NULL, access};
        return OpenPrinterW((LPWSTR)name, &printer, access ? &defaults : NULL);
    }
    CHAR ansi[64];
    PRINTER_DEFAULTSA defaults = {(LPSTR)"RAW", NULL, access};
    return OpenPrinterA(narrow(name, ansi), &printer, access ? &defaults : NULL);
}

static DWORD startDocument(BOOL wide, DWORD level, const WCHAR *path, const WCHAR *datatype)
{
    if (wide) {
        DOC_INFO_1W document = {(LPWSTR)L"Proof", (LPWSTR)path, (LPWSTR)datatype};
        return StartDocPrinterW(printer, level, (LPBYTE)&document);
    }
    CHAR ansiPath[64], ansiType[64];
    DOC_INFO_1A document = {(LPSTR)"Proof", narrow(path, ansiPath), narrow(datatype, ansiType)};
    return StartDocPrinterA(printer, level, (LPBYTE)&document);
}

static BOOL startPage(BOOL wide) { return startDocument(wide, 1, NULL, L"RAW") && StartPagePrinter(printer); }

static BOOL put(const BYTE *data, DWORD bytes)
{
    static BYTE scratch[16];
    DWORD written = ~0u;
    for (DWORD i = 0; i < bytes; ++i) scratch[i] = data[i];
    const BOOL done = WritePrinter(printer, scratch, bytes, &written);
    for (DWORD i = 0; i < bytes; ++i) scratch[i] = FILL; // The caller may reuse its buffer at once.
    return done && written == bytes;
}

static BOOL refused(const BYTE *data, DWORD bytes)
{
    DWORD written = ~0u;
    return !WritePrinter(printer, (LPVOID)data, bytes, &written) && written == 0;
}

// --- enumeration ----------------------------------------------------------------------

static DWORD needed, returned;

static BOOL enumerate(BOOL wide, void *buffer, DWORD bytes)
{
    needed = returned = 0xaaaaaaaa;
    return wide ? EnumPrintersW(PRINTER_ENUM_LOCAL, NULL, 4, buffer, bytes, &needed, &returned)
                : EnumPrintersA(PRINTER_ENUM_LOCAL, NULL, 4, buffer, bytes, &needed, &returned);
}

static int testEnumeration(BOOL wide)
{
    static union { PRINTER_INFO_4A ansi; PRINTER_INFO_4W wide; BYTE bytes[1024]; } buffer;
    const DWORD characters = sizeof queue / sizeof *queue;
    const DWORD nameBytes = characters * (wide ? sizeof(WCHAR) : sizeof(CHAR));

    CHECK(!enumerate(wide, NULL, 0));
    CHECK(LAST_ERROR(ERROR_INSUFFICIENT_BUFFER)); // Callers rely on this one.
    CHECK(returned == 0 && needed >= sizeof(PRINTER_INFO_4W) + nameBytes && needed < sizeof buffer);
    const DWORD size = needed;

    for (DWORD i = 0; i < sizeof buffer; ++i) buffer.bytes[i] = FILL;
    CHECK(!enumerate(wide, &buffer, size - 1));
    CHECK(LAST_ERROR(ERROR_INSUFFICIENT_BUFFER));
    CHECK(returned == 0 && needed == size);
    for (DWORD i = size - 1; i < sizeof buffer; ++i) CHECK(buffer.bytes[i] == FILL);

    CHECK(enumerate(wide, &buffer, size));
    CHECK(returned == 1 && needed == size);
    for (DWORD i = size; i < sizeof buffer; ++i) CHECK(buffer.bytes[i] == FILL);

    // The name is inside the part of the buffer that the caller offered.
    const ULONG_PTR start = (ULONG_PTR)&buffer;
    const ULONG_PTR name = wide ? (ULONG_PTR)buffer.wide.pPrinterName : (ULONG_PTR)buffer.ansi.pPrinterName;
    CHECK(name >= start + sizeof(PRINTER_INFO_4W) && name <= start + size - nameBytes);
    CHECK(!wide || name % sizeof(WCHAR) == 0);
    for (DWORD i = 0; i < characters; ++i)
        CHECK((wide ? buffer.wide.pPrinterName[i] : (WCHAR)(BYTE)buffer.ansi.pPrinterName[i]) == queue[i]);
    const DWORD attributes = wide ? buffer.wide.Attributes : buffer.ansi.Attributes;
    CHECK(wide ? !buffer.wide.pServerName : !buffer.ansi.pServerName);
    CHECK((attributes & PRINTER_ATTRIBUTE_LOCAL) && !(attributes & PRINTER_ATTRIBUTE_NETWORK));
    return 0;
}

// --- handles and jobs -----------------------------------------------------------------

static int testOpen(BOOL wide)
{
    CHECK(!openQueue(wide, L"RBT RAW Outpu", 0));
    CHECK(!openQueue(wide, L"RBT RAW Output 2", 0));
    CHECK(!openQueue(wide, L"\\\\server\\RBT RAW Output", 0));
    CHECK(!openQueue(wide, L"", 0));
    CHECK(!openQueue(wide, NULL, 0)); // There is no print server to open.
    CHECK(!openQueue(wide, queue, PRINTER_ACCESS_ADMINISTER));
    CHECK(!openQueue(wide, queue, PRINTER_ALL_ACCESS));
    CHECK(openQueue(wide, queue, PRINTER_ACCESS_USE) && printer);
    CHECK(ClosePrinter(printer));
    return 0;
}

// Every operation fails on this handle, which is not open.
static int testDeadHandle(HANDLE handle)
{
    const HANDLE live = printer;
    printer = handle;
    CHECK(!startDocument(FALSE, 1, NULL, L"RAW") && !startDocument(TRUE, 1, NULL, L"RAW"));
    CHECK(!StartPagePrinter(printer));
    CHECK(refused(other, sizeof other) && LAST_ERROR(ERROR_INVALID_HANDLE));
    CHECK(!EndPagePrinter(printer));
    CHECK(!EndDocPrinter(printer) && LAST_ERROR(ERROR_INVALID_HANDLE));
    CHECK(!AbortPrinter(printer));
    CHECK(!ClosePrinter(printer));
    printer = live;
    return 0;
}

// Page and document calls fail while the open printer has no job.
static int testNoJob(void)
{
    CHECK(!StartPagePrinter(printer));
    CHECK(refused(other, sizeof other));
    CHECK(!EndPagePrinter(printer));
    CHECK(!EndDocPrinter(printer));
    return 0;
}

static int testDenied(BOOL wide)
{
    CHECK(openQueue(wide, queue, 0));
    CHECK(!startDocument(wide, 0, NULL, L"RAW"));
    CHECK(!startDocument(wide, 1, L"C:\\proof.prn", L"RAW"));
    CHECK(!startDocument(wide, 1, L"proof.prn", L"RAW"));
    CHECK(!startDocument(wide, 1, L"FILE:", L"RAW"));
    CHECK(!startDocument(wide, 1, NULL, L"TEXT"));
    CHECK(!startDocument(wide, 1, NULL, L"NT EMF 1.008"));
    CHECK(!startDocument(wide, 1, NULL, L"RAW [FF appended]"));
    RUN(testNoJob()); // None of these left a job behind.
    CHECK(ClosePrinter(printer));
    return 0;
}

// Nothing here commits, so the output stays empty.
static int testCanceled(BOOL wide)
{
    CHECK(openQueue(wide, queue, 0));
    RUN(testNoJob());
    CHECK(startPage(wide));
    CHECK(!startDocument(wide, 1, NULL, L"RAW")); // One job at a time
    CHECK(put(other, sizeof other));
    CHECK(AbortPrinter(printer));
    CHECK(refused(other, sizeof other));
    EndDocPrinter(printer); // Whatever this returns, it must not commit the aborted job.
    CHECK(OUTPUT(proof, 0));

    // The handle takes another job. Closing it with a page open cancels that one too.
    CHECK(startPage(wide));
    CHECK(put(other, sizeof other));
    CHECK(ClosePrinter(printer));
    CHECK(OUTPUT(proof, 0));

    const HANDLE stale = printer;
    RUN(testDeadHandle(stale));
    CHECK(openQueue(wide, queue, 0));
    CHECK(printer != stale); // The library never reuses a value, so an old handle stays dead.
    CHECK(startPage(wide));  // The new handle has no old job.
    CHECK(put(other, 3));
    RUN(testDeadHandle(stale)); // This neither commits, cancels nor closes the new handle's job.
    CHECK(OUTPUT(proof, 0));
    CHECK(put(other + 3, sizeof other - 3));
    CHECK(AbortPrinter(printer) && ClosePrinter(printer));
    CHECK(OUTPUT(proof, 0));
    return 0;
}

// Commits `proof` on the open printer, where the output is still empty. Calls that are out of place
// fail on the way, and the exact output shows that they changed nothing.
static int printProof(BOOL wide)
{
    CHECK(startDocument(wide, 1, NULL, L"RAW"));
    CHECK(refused(other, sizeof other)); // Before the first page
    CHECK(!EndPagePrinter(printer));
    CHECK(StartPagePrinter(printer));
    CHECK(!StartPagePrinter(printer)); // The page is open already.
    CHECK(put(proof, 2));
    CHECK(!EndDocPrinter(printer)); // The page has to end first.
    CHECK(OUTPUT(proof, 0));
    CHECK(put(proof + 2, 2));
    CHECK(EndPagePrinter(printer));
    CHECK(!EndPagePrinter(printer));
    CHECK(refused(other, sizeof other)); // Between pages
    CHECK(StartPagePrinter(printer));
    CHECK(put(proof + 4, 1));
    CHECK(put(proof + 5, 2));
    CHECK(EndPagePrinter(printer));
    CHECK(OUTPUT(proof, 0)); // Only the end of the document commits.
    CHECK(EndDocPrinter(printer));
    CHECK(OUTPUT(proof, sizeof proof));
    return 0;
}

// The part for both guest and host. Its only commit is the last job.
static int testGranted(BOOL commitWide)
{
    RUN(testDeadHandle(NULL));
    RUN(testDeadHandle(INVALID_HANDLE_VALUE));
    for (int wide = FALSE; wide <= TRUE; ++wide) {
        RUN(testEnumeration(wide));
        RUN(testOpen(wide));
        RUN(testDenied(wide));
        RUN(testCanceled(wide));
    }
    CHECK(openQueue(commitWide, queue, 0));
    RUN(printProof(commitWide));
    RUN(testNoJob());
    CHECK(ClosePrinter(printer));
    CHECK(OUTPUT(proof, sizeof proof));
    return 0;
}

#ifdef HOST_TEST

// --- the grant ------------------------------------------------------------------------

static int testNoGrant(void)
{
    for (int wide = FALSE; wide <= TRUE; ++wide) {
        SetLastError(12345);
        CHECK(enumerate(wide, NULL, 0) && !needed && !returned);
        CHECK(LAST_ERROR(12345)); // The denial behind this is no failure.
        CHECK(!openQueue(wide, queue, 0) && LAST_ERROR(ERROR_ACCESS_DENIED));
    }
    return 0;
}

// Write `data` in two parts, the first perhaps empty, on a grant that is one byte short. The job is
// lost whole, even if the application goes on as if nothing had happened.
static int testOverQuota(const BYTE *data, DWORD first, DWORD bytes)
{
    TestGrant(bytes - 1);
    CHECK(openQueue(TRUE, queue, 0));
    CHECK(startPage(TRUE));
    CHECK(put(data, first));
    CHECK(refused(data + first, bytes - first) && LAST_ERROR(ERROR_NOT_ENOUGH_QUOTA));
    CHECK(refused(data, 1)); // This would fit.
    EndPagePrinter(printer);
    CHECK(!EndDocPrinter(printer));
    CHECK(OUTPUT(data, 0));
    RUN(testNoJob());

    // The same handle takes another job, which has the full quota.
    CHECK(startPage(TRUE));
    DWORD written = 0;
    CHECK(WritePrinter(printer, (LPVOID)data, bytes - 1, &written) && written == bytes - 1);
    CHECK(EndPagePrinter(printer) && EndDocPrinter(printer));
    CHECK(OUTPUT(data, bytes - 1));
    CHECK(ClosePrinter(printer));
    return 0;
}

// One request carries at most 4092 bytes of data, so longer writes take several.
static int testFrames(void)
{
    static const DWORD sizes[] = {4091, 4092, 4093, 2 * 4092, 2 * 4092 + 1, 3 * 4092 + 5};
    static BYTE data[3 * 4092 + 5];
    for (DWORD i = 0; i < sizeof data; ++i) data[i] = (BYTE)(i * 37 + (i >> 8));
    for (unsigned i = 0; i < sizeof sizes / sizeof *sizes; ++i) {
        TestGrant(sizes[i]);
        CHECK(openQueue(TRUE, queue, 0));
        CHECK(startPage(TRUE));
        DWORD written = 0;
        CHECK(WritePrinter(printer, data, sizes[i], &written) && written == sizes[i]);
        CHECK(OUTPUT(data, 0));
        CHECK(EndPagePrinter(printer) && EndDocPrinter(printer));
        CHECK(OUTPUT(data, sizes[i]));
        CHECK(ClosePrinter(printer));
        RUN(testOverQuota(data, 0, sizes[i])); // From 4093 on, the earlier frames were accepted.
    }
    return 0;
}

static int testQuota(void)
{
    RUN(testOverQuota(proof, 0, sizeof proof));
    RUN(testOverQuota(proof, 3, sizeof proof));

    // An exact fit. The quota is per job, so a canceled job does not use it up.
    TestGrant(sizeof proof);
    CHECK(openQueue(TRUE, queue, 0));
    CHECK(startPage(TRUE));
    CHECK(put(other, sizeof other));
    CHECK(AbortPrinter(printer) && ClosePrinter(printer));
    CHECK(openQueue(TRUE, queue, 0));
    RUN(printProof(TRUE));

    // Canceled jobs leave an earlier output alone.
    CHECK(startPage(TRUE));
    CHECK(put(other, sizeof other));
    CHECK(OUTPUT(proof, sizeof proof));
    CHECK(AbortPrinter(printer) && OUTPUT(proof, sizeof proof));
    CHECK(ClosePrinter(printer));
    CHECK(openQueue(TRUE, queue, 0));
    CHECK(startPage(TRUE));
    CHECK(put(other, sizeof other));
    CHECK(ClosePrinter(printer) && OUTPUT(proof, sizeof proof));
    return 0;
}

static int testRevoked(BOOL complete)
{
    TestGrant(64);
    CHECK(openQueue(TRUE, queue, 0));
    RUN(printProof(TRUE));
    CHECK(startPage(TRUE));
    CHECK(put(other, 3));
    if (complete) CHECK(put(other + 3, sizeof other - 3) && EndPagePrinter(printer));
    TestRevoke();
    if (!complete) {
        CHECK(refused(other + 3, sizeof other - 3));
        EndPagePrinter(printer);
    }
    CHECK(!EndDocPrinter(printer) && LAST_ERROR(ERROR_ACCESS_DENIED));
    CHECK(OUTPUT(proof, sizeof proof));
    CHECK(!startDocument(TRUE, 1, NULL, L"RAW") && LAST_ERROR(ERROR_ACCESS_DENIED));
    CHECK(ClosePrinter(printer)); // The handle can still be given back.
    CHECK(OUTPUT(proof, sizeof proof));
    return testNoGrant();
}

// Unloading the library cancels an open job. The grant allows one at a time, so the next job shows it.
static int testUnload(void)
{
    TestGrant(64);
    CHECK(openQueue(TRUE, queue, 0));
    CHECK(startPage(TRUE));
    CHECK(put(other, sizeof other));
    const HANDLE stale = printer;
    CHECK(TestUnload() && OUTPUT(proof, 0));
    CHECK(TestLoad());
    RUN(testDeadHandle(stale));
    CHECK(openQueue(TRUE, queue, 0));
    RUN(printProof(TRUE));
    CHECK(ClosePrinter(printer));
    return 0;
}

int WINAPI TestMain(unsigned)
{
    CHECK(TestLoad());
    TestGrant(0);
    RUN(testNoGrant());
    CHECK(OUTPUT(proof, 0));
    for (int wide = FALSE; wide <= TRUE; ++wide) {
        TestGrant(64);
        RUN(testGranted(wide));
    }
    RUN(testQuota());
    RUN(testFrames());
    RUN(testRevoked(FALSE));
    RUN(testRevoked(TRUE));
    TestGrant(64); // A new grant works after a revoked one.
    RUN(testGranted(TRUE));
    RUN(testUnload());
    CHECK(TestUnload());
    return 0;
}

#else

// Exits with 0, or with the failed line in the high word and the last error in the low word.
void WINAPI mainCRTStartup(void)
{
    const int line = testGranted(TRUE);
    ExitProcess(line ? (UINT)line << 16 | (GetLastError() & 0xffff) : 0);
}

#endif
