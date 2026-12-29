/* Host regression test of the executive's half of desktop readback. render_readback_test.sh
 * extracts the services, their admission and RbtDesktopRender into production.inc.
 * Only what lies below them is imitated: VADs, the host's probe and render calls, page
 * faults and the window manager's resolver. */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>

typedef uint64_t ULONG64, ULONG_PTR;
typedef uint32_t ULONG, *PULONG;
typedef int64_t LONG64;
typedef int32_t NTSTATUS;
typedef uint8_t BOOLEAN, *PBOOLEAN;
typedef size_t SIZE_T;
typedef void VOID, *PVOID;
#define NTAPI
#define TRUE 1
#define FALSE 0
#define PAGE_SIZE 4096
#define PAGE_SHIFT 12
#define PASSIVE_LEVEL 0
#define NT_SUCCESS(status) ((status) >= 0)
#define UNREFERENCED_PARAMETER(p) (void)(p)
#define min(a, b) ((a) < (b) ? (a) : (b))
#define STATUS_SUCCESS                ((NTSTATUS)0)
#define STATUS_UNSUCCESSFUL           ((NTSTATUS)0xC0000001)
#define STATUS_ACCESS_VIOLATION       ((NTSTATUS)0xC0000005)
#define STATUS_INVALID_PARAMETER      ((NTSTATUS)0xC000000D)
#define STATUS_ACCESS_DENIED          ((NTSTATUS)0xC0000022)
#define STATUS_DEVICE_NOT_READY       ((NTSTATUS)0xC00000A3)
#define STATUS_PROCESS_IS_TERMINATING ((NTSTATUS)0xC000010A)
#define STATUS_INVALID_DEVICE_STATE   ((NTSTATUS)0xC0000184)
#define STATUS_RETRY                  ((NTSTATUS)0xC000022D)
#define RBT_NT_DESKTOP_SPLIT 1

#define CHECK(condition) \
    do { \
        if (!(condition)) { \
            fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #condition); \
            exit(1); \
        } \
    } while (0)

typedef struct { ULONG64 StartingVpn, EndingVpn; } MMVAD, *PMMVAD;
typedef struct { int Vm; struct { ULONG_PTR DirectoryTableBase[1]; } Pcb; BOOLEAN Exiting; } EPROCESS, *PEPROCESS;
typedef struct { ULONG64 Ticket; BOOLEAN Ring; ULONG Count[2]; } GUEST;
enum { POINTER_DIRECT, POINTER_RING };
enum { TRAP_PROBE = 4 };

#define TICKET   99
#define WINDOW   0x10020
#define COMMANDS 0x8006800fc0ull
#define OUTPUT   0x8007000fecull
#define EXECUTIVE 0x8000100000ull
static const ULONG64 MmUserProbeAddress = 0x8300000000ull;

/* Two client allocations. Their pages start out absent and may refuse writes. */
enum { PAGES = 80 };
static struct { MMVAD Vad; BOOLEAN Resident[PAGES], Fixed[PAGES]; } areas[2];
static EPROCESS process;
static GUEST guest;
static unsigned faults, renders, safepoints, refreshes;
static ULONG64 rendered[5];
static LONG64 host;
static BOOLEAN stale;

static PEPROCESS PsGetCurrentProcess(void) { return &process; }
static GUEST *desktop_guest(void) { return &guest; }
static void MmLockAddressSpace(int *vm) { ++*vm; }
static void MmUnlockAddressSpace(int *vm) { --*vm; }
static int KeGetCurrentIrql(void) { return PASSIVE_LEVEL; }
static BOOLEAN KeIsAttachedProcess(void) { return FALSE; }
static BOOLEAN PspIsProcessExiting(PEPROCESS p) { return p->Exiting; }

static PMMVAD MiLocateAddress(PVOID va)
{
    ULONG64 vpn = (ULONG64)va >> PAGE_SHIFT;
    for (int i = 0; i < 2; ++i)
        if (vpn >= areas[i].Vad.StartingVpn && vpn <= areas[i].Vad.EndingVpn) return &areas[i].Vad;
    return NULL;
}

static BOOLEAN reach(ULONG64 at, ULONG64 write, BOOLEAN fault)
{
    PMMVAD vad = MiLocateAddress((PVOID)at);
    if (!vad) return FALSE;
    int area = vad == &areas[1].Vad;
    ULONG64 i = (at >> PAGE_SHIFT) - vad->StartingVpn;
    if (write && areas[area].Fixed[i]) return FALSE;
    if (fault) areas[area].Resident[i] = TRUE;
    return areas[area].Resident[i];
}

static LONG64 trap_exec(GUEST *g, ULONG64 op, ULONG64 va, ULONG64 size, ULONG64 write)
{
    CHECK(g == &guest && op == TRAP_PROBE && size);
    for (ULONG64 at = va & ~4095ull; at < va + size; at += PAGE_SIZE)
        if (!reach(at, write, FALSE)) return -22;
    return 0;
}

static NTSTATUS RbtFault(PVOID va, BOOLEAN write)
{
    ++faults;
    return reach((ULONG64)va, write, TRUE) ? STATUS_SUCCESS : STATUS_ACCESS_VIOLATION;
}

static LONG64 render_exec(ULONG64 ticket, ULONG64 surface, ULONG64 width, ULONG64 height, ULONG64 hwnd)
{
    ULONG64 call[] = { ticket, surface, width, height, hwnd };
    memcpy(rendered, call, sizeof(call));
    ++renders;
    return host;
}

static VOID RbtDesktopSafePoint(VOID) { ++safepoints; }
static BOOLEAN RbtRefreshRootless(VOID)
{
    ++refreshes;
    stale = FALSE;
    return TRUE;
}

static BOOLEAN resolve_gpu(ULONG_PTR hwnd, PEPROCESS owner, ULONG root, PULONG surface, PULONG width,
                           PULONG height, PBOOLEAN refresh)
{
    if (hwnd != WINDOW || owner != &process || root != 7) return FALSE;
    *surface = 77;
    *width = 32;
    *height = 16;
    *refresh = stale;
    return TRUE;
}

/* The other private services, which select_service names but this test never calls. */
static VOID desktop_ring(VOID) { }
static VOID desktop_debug(VOID) { }
static VOID desktop_socket(VOID) { }
static VOID desktop_resources(VOID) { }
static VOID desktop_time(VOID) { }
#define SERVICE_QuerySystemTime 0x57u

#include "production.inc"

typedef ULONG64 (NTAPI *RENDER)(ULONG64, ULONG64, ULONG64);
typedef ULONG64 (NTAPI *READBACK)(ULONG64, ULONG64, ULONG64, ULONG64);

static void reset(void)
{
    memset(areas, 0, sizeof(areas));
    areas[0].Vad = (MMVAD){ COMMANDS >> PAGE_SHIFT, (COMMANDS >> PAGE_SHIFT) + 1 };
    areas[1].Vad = (MMVAD){ OUTPUT >> PAGE_SHIFT, (OUTPUT >> PAGE_SHIFT) + 65 };
    /* Commands need only be readable. */
    memset(areas[0].Fixed, 1, sizeof(areas[0].Fixed));
    memset(&process, 0, sizeof(process));
    process.Pcb.DirectoryTableBase[0] = 7;
    guest = (GUEST){ .Ticket = TICKET };
    faults = renders = safepoints = refreshes = 0;
    host = 0;
    stale = FALSE;
}

/* RbtSplitEnd passes every service all four registers. In C each one must be called
 * by its own type, which for the older service has no output. */
static NTSTATUS invoke(ULONG service, ULONG64 hwnd, ULONG64 commands, ULONG64 lengths, ULONG64 output)
{
    PVOID run = select_service(service);
    CHECK(run && (service == 0x71000002 || service == 0x71000006));
    ULONG64 result = service == 0x71000002 ? ((RENDER)run)(hwnd, commands, lengths)
                                           : ((READBACK)run)(hwnd, commands, lengths, output);
    CHECK(result <= UINT32_MAX && process.Vm == 0);
    return (NTSTATUS)result;
}

static ULONG64 pack(ULONG commands, ULONG output) { return (ULONG64)output << 32 | commands; }

static void refused(NTSTATUS expected, ULONG64 hwnd, ULONG64 commands, ULONG64 lengths, ULONG64 output)
{
    NTSTATUS status = invoke(0x71000006, hwnd, commands, lengths, output);
    if (status != expected) fprintf(stderr, "lengths=%016llx output=%llx: status %08x\n",
                                    (unsigned long long)lengths, (unsigned long long)output, (unsigned)status);
    CHECK(status == expected && !renders && !safepoints);
}

static void test_readback(void)
{
    static const ULONG sizes[][2] = { { 28, 4 }, { 128, 64 }, { 1024, 262144 } };
    for (int i = 0; i < 3; ++i) {
        reset();
        CHECK(invoke(0x71000006, WINDOW, COMMANDS, pack(sizes[i][0], sizes[i][1]), OUTPUT) == STATUS_SUCCESS);
        CHECK(renders == 1 && safepoints == 1);
        /* The host gets no address or length from the executive. */
        const ULONG64 call[] = { TICKET, 77, 32, 16, WINDOW };
        CHECK(!memcmp(rendered, call, sizeof(call)));
        /* All of the output was made resident, and nothing after it. */
        ULONG64 pages = ((OUTPUT + sizes[i][1] - 1) >> PAGE_SHIFT) - (OUTPUT >> PAGE_SHIFT) + 1;
        for (ULONG64 p = 0; p < PAGES; ++p) CHECK(areas[1].Resident[p] == (p < pages));
    }
    reset();
    stale = TRUE;
    CHECK(invoke(0x71000006, WINDOW, COMMANDS, pack(128, 64), OUTPUT) == STATUS_SUCCESS && refreshes == 1);
    reset();
    host = -5;
    CHECK(invoke(0x71000006, WINDOW, COMMANDS, pack(128, 64), OUTPUT) == STATUS_UNSUCCESSFUL);
    CHECK(renders == 1 && !safepoints);
}

static void test_lengths(void)
{
    static const ULONG bad[][2] = {
        { 0, 64 }, { 24, 64 }, { 126, 64 }, { 1028, 64 }, { 4194304, 64 }, { 0xfffffffc, 64 },
        { 128, 0 }, { 128, 2 }, { 128, 66 }, { 128, 262148 }, { 128, 0xfffffffc },
        /* The plain service's deferred bit is an output length here. */
        { 128, 1 },
    };
    for (unsigned i = 0; i < sizeof(bad) / sizeof(bad[0]); ++i) {
        reset();
        refused(STATUS_INVALID_PARAMETER, WINDOW, COMMANDS, pack(bad[i][0], bad[i][1]), OUTPUT);
        CHECK(!faults);
    }
}

static void test_ranges(void)
{
    static const ULONG64 bad[] = { 0, EXECUTIVE, ~0ull - 31, MmUserProbeAddress - 32, OUTPUT + 65 * 4096 };
    for (unsigned i = 0; i < sizeof(bad) / sizeof(bad[0]); ++i) {
        reset();
        refused(STATUS_ACCESS_VIOLATION, WINDOW, COMMANDS, pack(128, 64), bad[i]);
        reset();
        refused(STATUS_ACCESS_VIOLATION, WINDOW, bad[i], pack(128, 64), OUTPUT);
    }
    /* A page in the middle or at the end that the client may not write. */
    for (int page = 0; page <= 64; page += 32) {
        reset();
        areas[1].Fixed[page] = TRUE;
        refused(STATUS_ACCESS_VIOLATION, WINDOW, COMMANDS, pack(128, 262144), OUTPUT);
    }
    /* Commands are readable only, so they are no output. */
    reset();
    refused(STATUS_ACCESS_VIOLATION, WINDOW, COMMANDS, pack(128, 64), COMMANDS);
}

static void test_owner(void)
{
    reset();
    refused(STATUS_ACCESS_DENIED, WINDOW + 1, COMMANDS, pack(128, 64), OUTPUT);
    refused(STATUS_INVALID_PARAMETER, 0, COMMANDS, pack(128, 64), OUTPUT);
    process.Pcb.DirectoryTableBase[0] = 8;
    refused(STATUS_ACCESS_DENIED, WINDOW, COMMANDS, pack(128, 64), OUTPUT);
    reset();
    process.Exiting = TRUE;
    refused(STATUS_PROCESS_IS_TERMINATING, WINDOW, COMMANDS, pack(128, 64), OUTPUT);
    reset();
    guest.Ticket = 0;
    refused(STATUS_INVALID_PARAMETER, WINDOW, COMMANDS, pack(128, 64), OUTPUT);
}

/* The older service has no output, and takes no output length. That the host ignores
 * the R9 of its caller is tested in render_readback_test.fsx. */
static void test_plain(void)
{
    reset();
    CHECK(invoke(0x71000002, WINDOW, COMMANDS, 128, 0) == STATUS_SUCCESS);
    CHECK(renders == 1 && safepoints == 1 && !areas[1].Resident[0]);
    reset();
    CHECK(invoke(0x71000002, WINDOW, COMMANDS, pack(128, 64), 0) == STATUS_INVALID_PARAMETER);
    CHECK(!renders);
}

/* Bit 32 of the plain service's length marks a draw that the host may defer. The
 * executive checks the length without it, and passes nothing of it to the host, which
 * reads the caller's register itself. */
static void test_deferred(void)
{
    const ULONG64 mark = 1ull << 32;
    static const ULONG sizes[] = { 28, 128, 4096 };
    for (unsigned i = 0; i < sizeof(sizes) / sizeof(sizes[0]); ++i) {
        reset();
        CHECK(invoke(0x71000002, WINDOW, COMMANDS, mark | sizes[i], 0) == STATUS_SUCCESS);
        const ULONG64 call[] = { TICKET, 77, 32, 16, WINDOW };
        CHECK(renders == 1 && safepoints == 1 && !memcmp(rendered, call, sizeof(call)));
        /* Exactly the commands were made resident. */
        ULONG64 pages = ((COMMANDS + sizes[i] - 1) >> PAGE_SHIFT) - (COMMANDS >> PAGE_SHIFT) + 1;
        for (ULONG64 p = 0; p < PAGES; ++p) CHECK(areas[0].Resident[p] == (p < pages) && !areas[1].Resident[p]);
    }
    /* Any other high bit, with or without the mark, and lengths that are bad without it. */
    for (int bit = 33; bit < 64; ++bit)
        for (int marked = 0; marked < 2; ++marked) {
            reset();
            CHECK(invoke(0x71000002, WINDOW, COMMANDS, 1ull << bit | (marked ? mark : 0) | 128, 0) ==
                  STATUS_INVALID_PARAMETER);
            CHECK(!renders && !faults);
        }
    static const ULONG bad[] = { 0, 24, 126, 4194308, 0xfffffffc };
    for (unsigned i = 0; i < sizeof(bad) / sizeof(bad[0]); ++i) {
        reset();
        CHECK(invoke(0x71000002, WINDOW, COMMANDS, mark | bad[i], 0) == STATUS_INVALID_PARAMETER && !renders);
    }
    reset();
    CHECK(invoke(0x71000002, WINDOW, EXECUTIVE, mark | 128, 0) == STATUS_ACCESS_VIOLATION && !renders);
    reset();
    CHECK(invoke(0x71000002, WINDOW + 1, COMMANDS, mark | 128, 0) == STATUS_ACCESS_DENIED && !renders);
    reset();
    host = -5;
    CHECK(invoke(0x71000002, WINDOW, COMMANDS, mark | 128, 0) == STATUS_UNSUCCESSFUL && renders == 1 && !safepoints);
}

int main(void)
{
    /* RbtDesktopRender finds the window manager's resolver at a fixed address. */
    void *table = mmap((void *)0x8000e00000ull, 4096, PROT_READ | PROT_WRITE,
                       MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    CHECK(table == (void *)0x8000e00000ull);
    *(RL_RESOLVE_GPU *)0x8000e00228ull = resolve_gpu;
    test_readback();
    test_lengths();
    test_ranges();
    test_owner();
    test_plain();
    test_deferred();
    CHECK(!select_service(0x71000005) && !select_service(0x71000007));
    puts("PASS: executive readback admission, ownership, plain and deferred submissions");
    return 0;
}
