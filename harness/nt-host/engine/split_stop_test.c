/* Host regression test of a stopped client's charge and fault handling.
 * split_stop_test.sh extracts the code under test into types.inc and production.inc.
 * Only what lies below it is imitated: the current thread, the clock's delivery, VADs,
 * page faults and the end of a client. The addresses expected here are literal, so that
 * they do not follow a mistake in the source. */
#include <setjmp.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>

typedef uint64_t ULONG64, ULONG_PTR;
typedef uint32_t ULONG;
typedef int32_t NTSTATUS;
typedef uint8_t BOOLEAN;
typedef size_t SIZE_T;
typedef void VOID, *PVOID;
#define NTAPI
#define TRUE 1
#define FALSE 0
#define MAXULONG 0xffffffffu
#define STATUS_SUCCESS                ((NTSTATUS)0)
#define STATUS_BREAKPOINT             ((NTSTATUS)0x80000003)
#define STATUS_ACCESS_VIOLATION       ((NTSTATUS)0xC0000005)
#define STATUS_ILLEGAL_INSTRUCTION    ((NTSTATUS)0xC000001D)
#define STATUS_INTEGER_DIVIDE_BY_ZERO ((NTSTATUS)0xC0000094)
#define STATUS_UNHANDLED_EXCEPTION    ((NTSTATUS)0xC0000144)

#define CHECK(condition) \
    do { \
        if (!(condition)) { \
            fprintf(stderr, "%s:%d: async=%d: %s\n", __FILE__, __LINE__, RBT_NT_ASYNC, #condition); \
            exit(1); \
        } \
    } while (0)

#include "types.inc"

typedef struct { ULONG64 TrapFrame, Rip; } KTRAP_FRAME, *PKTRAP_FRAME;
typedef struct { PKTRAP_FRAME TrapFrame; } KTHREAD, *PKTHREAD;
typedef struct {
    SPLIT_FRAME Frame;
    struct { PVOID UniqueProcess, UniqueThread; } Id;
    BOOLEAN Due;
#if RBT_NT_ASYNC
    struct { ULONG64 Quanta, Charges; } Async;
#endif
} GUEST;
#define KiGetLinkedTrapFrame(trap) ((PKTRAP_FRAME)(trap)->TrapFrame)

#define PAGE     0x80017ff000ull
#define ORDINARY 0x8006801234ull
#define MOVED    0x8006805678ull
#define DATA     0x8007000008ull
/* Page fault errors. */
enum { READ = 4, PROTECTED_READ = 5, WRITE = 6, COW_WRITE = 7 };

static KTRAP_FRAME outer, trap;
static KTHREAD thread;
static GUEST guest;
static unsigned collected, resolved;
static ULONG stamped;
static BOOLEAN move;        /* Another thread sets this one's context during the charge. */
static NTSTATUS page;       /* What a page fault comes to. */
static NTSTATUS failed;
static jmp_buf out;

static VOID desktop_charge(GUEST *g, PKTRAP_FRAME t);

static GUEST *desktop_guest(VOID) { return &guest; }
static PKTHREAD KeGetCurrentThread(VOID) { return &thread; }
static VOID DbgPrint(const char *format, ...) { (void)format; }
#if RBT_NT_ASYNC
static ULONG64 KeQueryInterruptTime(VOID) { return 0; }
#endif

static VOID RbtDesktopCollected(PKTRAP_FRAME t, ULONG stamp)
{
    CHECK(t == &trap && thread.TrapFrame == &trap && trap.TrapFrame == (ULONG64)&outer);
    CHECK(++collected == 1);
    stamped = stamp;
    if (move) trap.Rip = MOVED;
    desktop_charge(&guest, t); /* The run is already paid for. */
}

/* Faults are resolved after the charge, with the thread's own trap frame back. */
static NTSTATUS page_fault(ULONG64 va)
{
    CHECK(va == DATA && collected == 1 && thread.TrapFrame == &outer);
    ++resolved;
    return page;
}

static BOOLEAN client_range(ULONG64 va, SIZE_T size) { return va == DATA && size == 1; }
static NTSTATUS RbtCowFault(ULONG_PTR va) { return page_fault(va); }
static NTSTATUS RbtFault(PVOID va, BOOLEAN write)
{
    CHECK(write == (guest.Frame.Error == WRITE));
    return page_fault((ULONG64)va);
}

static _Noreturn VOID desktop_fail(const char *what, NTSTATUS status)
{
    (void)what;
    CHECK(collected == 1 && thread.TrapFrame == &outer);
    failed = status;
    longjmp(out, 1);
}

#include "production.inc"

/* FALSE if the client was ended. */
static BOOLEAN survives(VOID)
{
    if (setjmp(out)) return FALSE;
    RbtSplitFault(&trap);
    return TRUE;
}

static VOID stopped(ULONG64 reason, ULONG64 rip, ULONG64 vector, ULONG64 error)
{
    trap = (KTRAP_FRAME){ .Rip = rip };
    guest = (GUEST){ .Due = TRUE };
    guest.Frame.Reason = reason;
    guest.Frame.Rip = rip;
    guest.Frame.Vector = vector;
    guest.Frame.Error = error;
    guest.Frame.FaultVa = DATA;
    thread.TrapFrame = &outer;
    collected = resolved = 0;
    failed = STATUS_SUCCESS;
}

static VOID charged(ULONG expected)
{
    CHECK(collected == 1 && !guest.Due && thread.TrapFrame == &outer);
    CHECK(stamped == expected);
#if RBT_NT_ASYNC
    CHECK(guest.Async.Charges == 1);
#endif
}

/* The fault resumes the client at to, after so many attempts to resolve it. */
static BOOLEAN lands(ULONG64 rip, ULONG64 vector, ULONG64 error, ULONG64 to, unsigned attempts)
{
    stopped(REASON_FAULT, rip, vector, error);
    BOOLEAN alive = survives();
    charged(MAXULONG); /* Vector is no stamp here. */
    return alive && trap.Rip == to && resolved == attempts;
}

static BOOLEAN ends(ULONG64 rip, ULONG64 vector, ULONG64 error, NTSTATUS status)
{
    stopped(REASON_FAULT, rip, vector, error);
    BOOLEAN alive = survives();
    charged(MAXULONG);
    return !alive && failed == status;
}

/* No redirect: only resolving the fault can save the client. */
static VOID ordinary(ULONG64 rip)
{
    page = STATUS_SUCCESS;
    CHECK(lands(rip, 14, READ, rip, 1));
    CHECK(lands(rip, 14, WRITE, rip, 1));
    CHECK(lands(rip, 14, COW_WRITE, rip, 1));
    CHECK(ends(rip, 14, PROTECTED_READ, STATUS_ACCESS_VIOLATION));
    CHECK(ends(rip, 13, 0, STATUS_ACCESS_VIOLATION));
    CHECK(ends(rip, 6, 0, STATUS_ILLEGAL_INSTRUCTION));
    page = STATUS_ACCESS_VIOLATION;
    CHECK(ends(rip, 14, READ, STATUS_ACCESS_VIOLATION) && resolved == 1);
    CHECK(ends(rip, 14, WRITE, STATUS_ACCESS_VIOLATION) && resolved == 1);
    page = STATUS_SUCCESS;
    move = TRUE;
    CHECK(lands(rip, 14, WRITE, MOVED, 1));
    move = FALSE;
}

static VOID test_charge(VOID)
{
    /* A service: its entry has linked the frame, and conversion to a GUI thread
     * begins the same call again. */
    stopped(REASON_SYSCALL, ORDINARY, 1234, 0);
    trap.TrapFrame = (ULONG64)&outer;
    thread.TrapFrame = &trap;
    desktop_charge(&guest, &trap);
    desktop_charge(&guest, &trap);
    CHECK(thread.TrapFrame == &trap);
    thread.TrapFrame = &outer;
    charged(RBT_NT_ASYNC ? MAXULONG : 1234);

    /* Handling a stop again does not charge it again. The next run is charged. */
    page = STATUS_SUCCESS;
    CHECK(lands(ORDINARY, 14, READ, ORDINARY, 1));
    CHECK(survives() && resolved == 2);
    charged(MAXULONG);
    guest.Due = TRUE;
    collected = 0;
    CHECK(survives() && collected == 1 && !guest.Due);
}

/* The stamps look like fault vectors, at instructions whose faults are redirected. */
static VOID test_quantum(VOID)
{
    static const ULONG64 rips[] = { ORDINARY, PAGE + 0x300, PAGE + 0x49c, PAGE + 0x610, PAGE + 0x620 };
    page = STATUS_SUCCESS;
    for (unsigned i = 0; i < 4 * sizeof(rips) / sizeof(rips[0]); ++i) {
        const ULONG stamp = i & 1 ? 13 : 14;
        move = !!(i & 2);
        stopped(2, rips[i / 4], stamp, WRITE);
        CHECK(survives() && !resolved);
        CHECK(trap.Rip == (move ? MOVED : rips[i / 4]));
        charged(RBT_NT_ASYNC ? MAXULONG : stamp);
#if RBT_NT_ASYNC
        CHECK(guest.Async.Quanta == 1);
#endif
    }
    move = FALSE;
}

#if RBT_NT_ASYNC
static VOID test_redirects(VOID)
{
    const ULONG64 store = PAGE + 0x300, refused = PAGE + 0x310;
    page = STATUS_SUCCESS;
    CHECK(lands(store, 14, READ, store, 1));
    CHECK(lands(store, 14, WRITE, store, 1));
    CHECK(lands(store, 14, COW_WRITE, store, 1));
    page = STATUS_ACCESS_VIOLATION;
    CHECK(lands(store, 14, WRITE, refused, 1));
    CHECK(lands(store, 14, COW_WRITE, refused, 1));
    CHECK(lands(store, 13, 0, refused, 0));
    CHECK(ends(store, 14, READ, STATUS_ACCESS_VIOLATION) && resolved == 1);
    CHECK(ends(store, 6, 0, STATUS_ILLEGAL_INSTRUCTION));
    move = TRUE;
    CHECK(lands(store, 14, WRITE, MOVED, 1));
    CHECK(lands(store, 13, 0, MOVED, 0));
    move = FALSE;
    ordinary(store - 1);
    ordinary(store + 1);

    /* The other build's addresses mean nothing here. */
    ordinary(PAGE + 0x49c);
    ordinary(PAGE + 0x610);
    ordinary(PAGE + 0x620);
}
#else
static VOID test_redirects(VOID)
{
    const ULONG64 rdtsc = PAGE + 0x49c, service = PAGE + 0x630;
    for (ULONG64 store = PAGE + 0x610; store <= PAGE + 0x620; store += 0x10) {
        /* Even a write that could be resolved is redirected, without trying. */
        page = STATUS_SUCCESS;
        CHECK(lands(store, 13, 0, service, 0));
        CHECK(lands(store, 14, WRITE, service, 0));
        CHECK(lands(store, 14, COW_WRITE, service, 0));
        CHECK(lands(store, 14, READ, store, 1));
        CHECK(ends(store, 14, PROTECTED_READ, STATUS_ACCESS_VIOLATION));
        CHECK(ends(store, 6, 0, STATUS_ILLEGAL_INSTRUCTION));
        move = TRUE;
        CHECK(lands(store, 13, 0, MOVED, 0));
        CHECK(lands(store, 14, WRITE, MOVED, 0));
        move = FALSE;
        ordinary(store - 1);
        ordinary(store + 1);
    }

    /* RDTSC: a general protection fault only. Page faults there are ordinary. */
    page = STATUS_SUCCESS;
    CHECK(lands(rdtsc, 13, 0, service, 0));
    CHECK(lands(rdtsc, 14, READ, rdtsc, 1));
    CHECK(lands(rdtsc, 14, WRITE, rdtsc, 1));
    CHECK(lands(rdtsc, 14, COW_WRITE, rdtsc, 1));
    CHECK(ends(rdtsc, 6, 0, STATUS_ILLEGAL_INSTRUCTION));
    page = STATUS_ACCESS_VIOLATION;
    CHECK(ends(rdtsc, 14, READ, STATUS_ACCESS_VIOLATION) && resolved == 1);
    CHECK(ends(rdtsc, 14, WRITE, STATUS_ACCESS_VIOLATION) && resolved == 1);
    move = TRUE;
    CHECK(lands(rdtsc, 13, 0, MOVED, 0));
    move = FALSE;
    ordinary(rdtsc - 1);
    ordinary(rdtsc + 1);
    ordinary(service);

    /* The other build's address means nothing here. */
    ordinary(PAGE + 0x300);
}
#endif

int main(void)
{
    test_charge();
    test_quantum();
    ordinary(ORDINARY);
    test_redirects();
    printf("split_stop_test: async=%d ok\n", RBT_NT_ASYNC);
    return 0;
}
