/* Host regression test for split_capture.h and split_fsctl.h, the code the executive
 * runs. Sending requests and their APCs (split_io.inc) needs NT itself. Only
 * memory is imitated here: a small client address space with regions and page
 * protection, a counting pool, and a current thread that the test switches. */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef uint64_t ULONG64;
typedef uint32_t ULONG;
typedef uint16_t USHORT, WCHAR;
typedef int32_t NTSTATUS;
typedef uint8_t BOOLEAN, UCHAR;
typedef int64_t LONGLONG;
typedef size_t SIZE_T;
typedef void *PVOID;
#define VOID void
#define TRUE 1
#define FALSE 0
#define PAGE_SIZE 4096
#define DECLSPEC_ALIGN(n) __attribute__((aligned(n)))
#define STATUS_SUCCESS                ((NTSTATUS)0)
#define STATUS_BUFFER_OVERFLOW        ((NTSTATUS)0x80000005)
#define STATUS_UNSUCCESSFUL           ((NTSTATUS)0xC0000001)
#define STATUS_ACCESS_VIOLATION       ((NTSTATUS)0xC0000005)
#define STATUS_INVALID_PARAMETER      ((NTSTATUS)0xC000000D)
#define STATUS_INSUFFICIENT_RESOURCES ((NTSTATUS)0xC000009A)
#define STATUS_PENDING                ((NTSTATUS)0x00000103)
#define STATUS_DATATYPE_MISALIGNMENT  ((NTSTATUS)0x80000002)
#define STATUS_INVALID_DEVICE_REQUEST ((NTSTATUS)0xC0000010)
#define STATUS_CANCELLED              ((NTSTATUS)0xC0000120)
#define STATUS_DRIVER_INTERNAL_ERROR  ((NTSTATUS)0xC0000183)
#define STATUS_INVALID_LOCK_RANGE     ((NTSTATUS)0xC00001A1)
#define STATUS_IO_REPARSE_TAG_INVALID ((NTSTATUS)0xC0000276)
#define STATUS_IO_REPARSE_DATA_INVALID ((NTSTATUS)0xC0000278)
#define MAXLONGLONG            INT64_MAX
#define FILE_READ_DATA         0x0001u
#define FILE_WRITE_DATA        0x0002u
#define FILE_READ_ATTRIBUTES   0x0080u
#define FILE_WRITE_ATTRIBUTES  0x0100u
#define FILE_NOTIFY_VALID_MASK 0x0fffu
#define FSCTL_REQUEST_OPLOCK_LEVEL_1    0x90000u
#define FSCTL_REQUEST_OPLOCK_LEVEL_2    0x90004u
#define FSCTL_REQUEST_BATCH_OPLOCK      0x90008u
#define FSCTL_OPLOCK_BREAK_ACKNOWLEDGE  0x9000cu
#define FSCTL_OPBATCH_ACK_CLOSE_PENDING 0x90010u
#define FSCTL_OPLOCK_BREAK_ACK_NO_2     0x90050u
#define FSCTL_REQUEST_FILTER_OPLOCK     0x9005cu
#define FSCTL_SET_REPARSE_POINT         0x900a4u
#define FSCTL_GET_REPARSE_POINT         0x900a8u
#define FSCTL_DELETE_REPARSE_POINT      0x900acu
#define FSCTL_SET_SPARSE                0x900c4u
#define FSCTL_SET_ZERO_DATA             0x980c8u
#define FSCTL_QUERY_ALLOCATED_RANGES    0x940cfu
#define RtlCopyMemory(to, from, size) memcpy(to, from, size)
#define RtlZeroMemory(to, size)       memset(to, 0, size)

typedef struct {
    USHORT Length, MaximumLength;
    WCHAR *Buffer;
} UNICODE_STRING;
_Static_assert(sizeof(UNICODE_STRING) == 16, "UNICODE_STRING");

typedef struct {
    union {
        NTSTATUS Status;
        PVOID Pointer;
    };
    ULONG64 Information;
} IO_STATUS_BLOCK;
_Static_assert(sizeof(IO_STATUS_BLOCK) == 16, "IO_STATUS_BLOCK");

typedef struct { ULONG64 Args[16]; } GUEST;

/* ---- The pool */
enum { NonPagedPool, PagedPool };
static long live, failAt = -1; /* Allocations until one fails. */
static int lastPool;
static VOID (*onFree)(VOID); /* What other threads do while ExFreePool yields. */
static PVOID ExAllocatePoolWithTag(int type, SIZE_T size, ULONG tag)
{
    (void)tag;
    lastPool = type;
    if (failAt >= 0 && failAt-- == 0) return NULL;
    PVOID block = aligned_alloc(16, (size + 15) & ~(SIZE_T)15);
    if (!block) abort();
    memset(block, 0xA5, size); /* Pool is not zeroed. */
    ++live;
    return block;
}
static VOID ExFreePool(PVOID block)
{
    --live;
    free(block);
    if (onFree) {
        VOID (*hook)(VOID) = onFree;
        onFree = NULL;
        hook();
    }
}

/* ---- Threads */
static char threads[3], processes[2];
static PVOID thread = &threads[0], process = &processes[0];
static ULONG switches;
static PVOID PsGetCurrentThread(VOID) { return thread; }
static PVOID PsGetCurrentProcess(VOID) { return process; }

/* ---- Client memory: the region of each page, or 0 if it is free */
#define PAGES 600
static DECLSPEC_ALIGN(PAGE_SIZE) unsigned char client[PAGES * PAGE_SIZE];
static int region[PAGES];
static BOOLEAN readOnly[PAGES];
static VOID (*onAdmit)(VOID); /* What other threads do while admit yields. */
static int admitDelay;        /* Calls of admit before the one that does. */

static BOOLEAN admit(GUEST *guest, ULONG64 va, SIZE_T size, BOOLEAN write)
{
    (void)guest;
    if (onAdmit && !admitDelay--) {
        VOID (*hook)(VOID) = onAdmit;
        onAdmit = NULL;
        ++switches;
        hook();
    }
    ULONG64 base = (ULONG64)client, end = va + size;
    if (!size || end <= va || va < base || end > base + sizeof(client)) return FALSE;
    SIZE_T first = (va - base) / PAGE_SIZE;
    for (SIZE_T i = first; i <= (end - 1 - base) / PAGE_SIZE; ++i)
        if (!region[i] || region[i] != region[first] || (write && readOnly[i])) return FALSE;
    return TRUE;
}

#include "split_capture.h"
#include "split_fsctl.h"

static BOOLEAN split_extent(ULONG64 va, ULONG64 *start, ULONG64 *end)
{
    ULONG64 base = (ULONG64)client;
    if (va < base || va >= base + sizeof(client)) return FALSE;
    SIZE_T first = (va - base) / PAGE_SIZE, last = first;
    if (!region[first]) return FALSE;
    while (first && region[first - 1] == region[last]) --first;
    while (last + 1 < PAGES && region[last + 1] == region[first]) ++last;
    *start = base + first * PAGE_SIZE;
    *end = base + (last + 1) * PAGE_SIZE;
    return TRUE;
}
static ULONG split_switches(VOID) { return switches; }

/* ---- The test */
#define CHECK(x) do { if (!(x)) { \
    fprintf(stderr, "capture_test.c:%d: %s: %s\n", __LINE__, __func__, #x); exit(1); } } while (0)
#define OK(x) CHECK((x) == STATUS_SUCCESS)
#define TRAP(n) ((PVOID)(uintptr_t)(n))

static GUEST guest;
static ULONG64 *const args = guest.Args;
static int nextRegion;

static ULONG64 at(SIZE_T page, SIZE_T offset) { return (ULONG64)client + page * PAGE_SIZE + offset; }
static PVOID ptr(ULONG64 va) { return (PVOID)va; }

static VOID map(SIZE_T first, SIZE_T count)
{
    ++nextRegion;
    for (SIZE_T i = first; i < first + count; ++i) {
        region[i] = nextRegion;
        readOnly[i] = FALSE;
        memset(client + i * PAGE_SIZE, 0x11, PAGE_SIZE);
    }
}
static VOID unmap(SIZE_T first, SIZE_T count)
{
    for (SIZE_T i = first; i < first + count; ++i) region[i] = 0;
}

/* Four regions of two pages, the rest one large region. */
static VOID reset(VOID)
{
    CHECK(!captures && !captureBytes && !captureNonPaged && !live && !onAdmit && !onFree && failAt == -1);
    thread = &threads[0];
    process = &processes[0];
    memset(&guest, 0, sizeof(guest));
    for (SIZE_T i = 0; i < 8; i += 2) map(i, 2);
    map(8, PAGES - 8);
}

static CAPTURE *begin(SIZE_T trap)
{
    CAPTURE *cap = split_open(&guest, TRAP(trap), 1);
    CHECK(cap);
    return cap;
}

/* One sealed call with a single buffer at va. */
static CAPTURE *call(SIZE_T trap, ULONG64 va, SIZE_T bytes, ULONG flags)
{
    CAPTURE *cap = begin(trap);
    args[0] = va;
    OK(split_buffer(cap, &args[0], bytes, flags));
    split_seal(cap);
    return cap;
}

/* The service sees its own bytes while another thread rewrites the client's and
 * a nested call on the same thread overwrites GUEST. */
static VOID test_suspended_and_nested(VOID)
{
    reset();
    strcpy(ptr(at(0, 8)), "input");
    CAPTURE *outer = begin(9000);
    args[0] = at(0, 8);
    args[1] = at(2, 0);
    OK(split_buffer(outer, &args[0], 6, CAP_IN));
    OK(split_buffer(outer, &args[1], 8, CAP_OUT));
    split_seal(outer);
    CHECK(split_buffer(outer, &args[2], 8, CAP_IN) == STATUS_INVALID_PARAMETER);
    char *input = ptr(args[0]);
    ULONG64 *output = ptr(args[1]);
    CHECK(!((ULONG64)input & 15) && !((ULONG64)output & 15) && !*output);

    strcpy(ptr(at(0, 8)), "wrong");
    CAPTURE *inner = call(8000, at(4, 0), 8, CAP_OUT); /* From a callback. */
    ULONG64 *nested = ptr(args[0]);
    memset(&guest, 0xEE, sizeof(guest));
    thread = &threads[1];
    CAPTURE *other = call(9000, at(6, 0), 8, CAP_OUT); /* The same trap address, another thread. */
    CHECK(split_find(&threads[0], TRAP(9000)) == outer && split_find(&threads[1], TRAP(9000)) == other);
    CHECK(split_finish(other, 0, FALSE) == 0);
    thread = &threads[0];

    *nested = 7;
    CHECK(split_finish(inner, 0, FALSE) == 0 && *(ULONG64 *)ptr(at(4, 0)) == 7);
    CHECK(!strcmp(input, "input"));
    *output = 42;
    CHECK(*(ULONG64 *)ptr(at(2, 0)) == 0x1111111111111111);
    CHECK(split_finish(outer, 0, FALSE) == 0 && *(ULONG64 *)ptr(at(2, 0)) == 42);
    CHECK(!strcmp(ptr(at(0, 8)), "wrong")); /* An input is not written back. */
}

/* No private address reaches the client, whoever put it there. */
static VOID test_nested_pointers(VOID)
{
    reset();
    UNICODE_STRING *string = ptr(at(0, 0));
    *string = (UNICODE_STRING){ 4, 12, ptr(at(2, 0)) };
    memcpy(ptr(at(2, 0)), u"abcdef", 12);
    CAPTURE *cap = begin(9000);
    args[0] = at(0, 0);
    OK(split_unicode(cap, &args[0], CAP_IN | CAP_OUT));
    UNICODE_STRING *copy = ptr(args[0]);
    string->Buffer = ptr(0x1234); /* The client changes its mind. */
    CHECK(copy->Buffer != ptr(at(2, 0)) && !memcmp(copy->Buffer, u"abcdef", 12));
    copy->Buffer[0] = 'X';
    copy->Length = 2;
    split_seal(cap);
    CHECK(split_finish(cap, 0, FALSE) == 0);
    CHECK(string->Buffer == ptr(at(2, 0)) && string->Length == 2 && !memcmp(string->Buffer, u"Xbcdef", 12));

    /* An input: only Length bytes, and no claim to more. */
    *string = (UNICODE_STRING){ 4, 4000, ptr(at(1, PAGE_SIZE - 4)) };
    cap = begin(9000);
    args[0] = at(0, 0);
    OK(split_unicode(cap, &args[0], CAP_IN));
    copy = ptr(args[0]);
    CHECK(copy->Length == 4 && copy->MaximumLength == 4);
    split_discard(cap);
    string->Length = 3;
    cap = begin(9000);
    args[0] = at(0, 0);
    CHECK(split_unicode(cap, &args[0], CAP_IN) == STATUS_INVALID_PARAMETER);
    args[1] = 0;
    OK(split_unicode(cap, &args[1], CAP_IN | CAP_OPTIONAL));
    CHECK(!args[1]);
    CHECK(split_unicode(cap, &args[1], CAP_IN) == STATUS_ACCESS_VIOLATION);
    split_discard(cap);

    /* An empty buffer becomes null for the service only. */
    *string = (UNICODE_STRING){ 0, 0, ptr(0x5678) };
    cap = begin(9000);
    args[0] = at(0, 0);
    OK(split_unicode(cap, &args[0], CAP_OUT));
    CHECK(!((UNICODE_STRING *)ptr(args[0]))->Buffer);
    split_seal(cap);
    CHECK(split_finish(cap, 0, FALSE) == 0 && string->Buffer == ptr(0x5678));

    /* The service moves a redirected pointer within its buffer, or clears it. */
    *string = (UNICODE_STRING){ 4, 12, ptr(at(2, 0)) };
    for (int clear = 0; clear < 2; ++clear) {
        cap = begin(9000);
        args[0] = at(0, 0);
        OK(split_unicode(cap, &args[0], CAP_IN | CAP_OUT));
        copy = ptr(args[0]);
        copy->Buffer = clear ? NULL : copy->Buffer + 6;
        split_seal(cap);
        CHECK(split_finish(cap, 0, FALSE) == 0 && string->Buffer == (clear ? NULL : ptr(at(2, 12))));
        string->Buffer = ptr(at(2, 0));
    }

    /* A structure that is an input first and then, exactly, an output. */
    cap = begin(9000);
    args[0] = args[1] = at(0, 0);
    OK(split_unicode(cap, &args[0], CAP_IN));
    OK(split_buffer(cap, &args[1], sizeof(*string), CAP_OUT));
    CHECK(args[0] == args[1]);
    split_seal(cap);
    CHECK(split_finish(cap, 0, FALSE) == 0 && string->Buffer == ptr(at(2, 0)));
}

/* Only declared fields are translated. Any other word is data, even if it equals
 * a private address. */
static VOID test_opaque(VOID)
{
    /* A file read, or a window procedure's result. */
    for (int gui = 0; gui < 2; ++gui) {
        reset();
        CAPTURE *cap = call(9000, at(0, 0), 64, CAP_IN | CAP_OUT);
        ULONG64 *copy = ptr(args[0]), base = args[0], *user = ptr(at(0, 0));
        for (int i = 0; i < 8; ++i) copy[i] = base + 8 * (ULONG64)i;
        CHECK(split_finish(cap, gui ? base + 8 : 0, gui) == (gui ? base + 8 : 0));
        for (int i = 0; i < 8; ++i) CHECK(user[i] == base + 8 * (ULONG64)i);
    }

    /* On both sides of a declared field and of a redirected slot. */
    reset();
    ULONG64 *user = ptr(at(0, 0));
    user[1] = at(2, 0);
    CAPTURE *cap = begin(9000);
    args[0] = at(0, 0);
    OK(split_buffer(cap, &args[0], 64, CAP_IN | CAP_OUT));
    ULONG64 *copy = ptr(args[0]), base = args[0];
    OK(split_buffer(cap, &copy[1], 16, CAP_IN));
    OK(split_pointer(cap, &copy[4]));
    OK(split_pointer(cap, &copy[6]));
    ULONG64 child = copy[1];
    split_seal(cap);
    copy[0] = copy[2] = child;
    copy[3] = copy[5] = base + 48;
    copy[4] = base + 48;
    copy[6] = base + 64; /* One past the end. */
    CHECK(split_finish(cap, 0, FALSE) == 0);
    CHECK(user[0] == child && user[1] == at(2, 0) && user[2] == child);
    CHECK(user[3] == base + 48 && user[4] == at(0, 48) && user[5] == base + 48 && user[6] == at(0, 64));

    /* A declared field that the service leaves alone keeps the client's word,
     * even a correct guess. The pool hands the same block out again, or the test
     * makes the guess right by reading the address first. A null is a result. */
    const ULONG results[] = { 0, (ULONG)STATUS_BUFFER_OVERFLOW, (ULONG)STATUS_UNSUCCESSFUL };
    for (int i = 0; i < 6; ++i) {
        reset();
        user = ptr(at(0, 0));
        cap = begin(9000);
        args[0] = at(0, 0);
        OK(split_buffer(cap, &args[0], 64, CAP_IN | CAP_OUT | CAP_ALWAYS));
        copy = ptr(args[0]);
        base = args[0];
        user[1] = copy[1] = base + 16; /* As if the client had guessed. */
        OK(split_pointer(cap, &copy[1]));
        CHECK(copy[1] != base + 16);
        split_seal(cap);
        if (i >= 3) copy[1] = 0;
        CHECK(split_finish(cap, results[i % 3], FALSE) == results[i % 3]);
        CHECK(user[1] == (i >= 3 ? 0 : base + 16) && user[0] == 0x1111111111111111 && user[2] == user[0]);
    }
}

/* TOKEN_GROUPS, and the linked arrays of TOKEN_GROUPS_AND_PRIVILEGES. */
static VOID test_tables(VOID)
{
    for (int linked = 0; linked < 2; ++linked) {
        for (int kind = 0; kind < 5; ++kind) {
            reset();
            ULONG64 *user = ptr(at(0, 0));
            CAPTURE *cap = begin(9000);
            args[0] = at(0, 0);
            OK(split_buffer(cap, &args[0], 72, CAP_IN | CAP_OUT));
            ULONG64 *copy = ptr(args[0]), base = args[0];
            /* The count, then the entries at 8, or a pointer at 8 to entries at 24. */
            const int first = linked ? 3 : 1;
            for (int i = first; i < 9; ++i) user[i] = copy[i] = base + 32;
            if (linked) OK(split_pointer(cap, &copy[1]));
            OK(split_table(cap, (ULONG *)copy, base + 8, linked));
            split_seal(cap);
            ULONG *count = (ULONG *)copy;
            CHECK(*count == CAPTURE_UNWRITTEN);
            if (kind) {
                /* None, two, more than fit, and an absent linked table. */
                const ULONG counts[] = { 0, 0, 2, 1000, 2 };
                *count = counts[kind];
                if (linked) copy[1] = kind == 4 ? 0 : base + 24;
            }
            CHECK(split_finish(cap, 0, FALSE) == 0);
            CHECK((ULONG)user[0] == (kind == 0 ? 0x11111111 : kind == 1 ? 0 : kind == 3 ? 1000 : 2));
            CHECK(user[0] >> 32 == 0x11111111);
            if (linked) CHECK(user[1] == (kind == 0 ? 0x1111111111111111 : kind == 4 ? 0 : at(0, 24)));
            int entries = kind == 2 || (kind == 4 && !linked) ? 2 : kind == 3 ? (9 - first) / 2 : 0;
            for (int i = first; i < 9; ++i) {
                BOOLEAN pointer = !((i - first) & 1) && (i - first) / 2 < entries;
                CHECK(user[i] == (pointer ? at(0, 32) : base + 32)); /* Attributes and the rest are data. */
            }
        }
    }

    /* What may not be declared. */
    reset();
    CAPTURE *cap = begin(9000);
    args[0] = at(0, 0);
    args[1] = at(2, 0);
    args[2] = args[3] = at(4, 0);
    OK(split_buffer(cap, &args[0], 32, CAP_IN));
    OK(split_buffer(cap, &args[1], 32, CAP_OUT | CAP_ALWAYS));
    OK(split_buffer(cap, &args[2], 32, CAP_IN | CAP_OUT));
    ULONG64 *input = ptr(args[0]), *always = ptr(args[1]), *output = ptr(args[2]);
    CHECK(split_pointer(cap, input) == STATUS_INVALID_PARAMETER);
    CHECK(split_pointer(cap, args) == STATUS_INVALID_PARAMETER);
    CHECK(split_pointer(cap, output + 4) == STATUS_INVALID_PARAMETER);
    CHECK(split_table(cap, (ULONG *)always, (ULONG64)(always + 1), FALSE) == STATUS_INVALID_PARAMETER);
    CHECK(split_table(cap, (ULONG *)output, (ULONG64)(output + 5), FALSE) == STATUS_INVALID_PARAMETER);
    CHECK(split_table(cap, (ULONG *)output, (ULONG64)(always + 1), TRUE) == STATUS_INVALID_PARAMETER);
    OK(split_pointer(cap, output));
    CHECK(split_pointer(cap, output) == STATUS_INVALID_PARAMETER);
    /* The field's stand-in must not be read as the client's data. */
    CHECK(split_buffer(cap, &args[3], 32, CAP_IN) == STATUS_INVALID_PARAMETER);
    split_discard(cap);

    /* The number of fields is limited, for both kinds. */
    cap = begin(9000);
    args[0] = at(4, 0);
    OK(split_buffer(cap, &args[0], 256, CAP_IN | CAP_OUT));
    output = ptr(args[0]);
    for (ULONG i = 0; i < CAPTURE_FIELDS; ++i) OK(split_pointer(cap, output + i));
    CHECK(split_pointer(cap, output + CAPTURE_FIELDS) == STATUS_INSUFFICIENT_RESOURCES);
    output[CAPTURE_FIELDS] = at(2, 0);
    CHECK(split_buffer(cap, output + CAPTURE_FIELDS, 8, CAP_IN) == STATUS_INSUFFICIENT_RESOURCES);
    split_discard(cap);
}

/* A destination that is taken away stays dead, even with new memory there, and
 * takes the other outputs of its call with it. */
static VOID test_revocation(VOID)
{
    for (int kind = 0; kind < 3; ++kind) {
        reset();
        CAPTURE *waiting = begin(9000);
        args[0] = at(0, 0);
        args[1] = at(2, 0);
        OK(split_buffer(waiting, &args[0], 8, CAP_OUT));
        OK(split_buffer(waiting, &args[1], 8, CAP_OUT | CAP_ALWAYS));
        split_seal(waiting);
        thread = &threads[1];
        CAPTURE *revoker = begin(9000);
        /* One page, a whole region by any address in it, a protection change. */
        split_revoke(revoker, kind == 1 ? at(3, 5) : at(2, 5), kind == 1 ? 0 : 1, kind != 2);
        split_seal(revoker);
        if (kind != 2) unmap(2, 2);
        split_finish(revoker, 0, FALSE);
        if (kind != 2) map(2, 2);
        thread = &threads[0];
        CHECK(admit(&guest, at(2, 0), 8, TRUE)); /* A check on return alone would pass. */
        CHECK((NTSTATUS)split_finish(waiting, 0, FALSE) == STATUS_ACCESS_VIOLATION);
        CHECK(*(ULONG64 *)ptr(at(0, 0)) == 0x1111111111111111 && *(ULONG64 *)ptr(at(2, 0)) == 0x1111111111111111);
    }

    /* Neighbours, inputs and other processes are not affected. */
    reset();
    CAPTURE *near = begin(9000);
    args[0] = at(8, 0);
    args[1] = at(9, 0);
    OK(split_buffer(near, &args[0], 8, CAP_OUT));
    OK(split_buffer(near, &args[1], 8, CAP_IN));
    split_seal(near);
    process = &processes[1];
    thread = &threads[2];
    CAPTURE *foreign = call(9000, at(9, 0), 8, CAP_OUT);
    process = &processes[0];
    thread = &threads[1];
    CAPTURE *revoker = begin(9000);
    split_revoke(revoker, at(9, 0), PAGE_SIZE, TRUE);
    split_seal(revoker);
    split_finish(revoker, 0, FALSE);
    CHECK(split_finish(near, 0, FALSE) == 0 && *(ULONG64 *)ptr(at(8, 0)) == 0);
    CHECK(split_finish(foreign, 0, FALSE) == 0);

    /* While the revoking call runs, nothing new is authorized in its range. */
    for (int whole = 0; whole < 2; ++whole) {
        reset();
        revoker = begin(9000);
        split_revoke(revoker, at(2, 0), whole ? 0 : 2 * PAGE_SIZE, TRUE);
        split_seal(revoker);
        thread = &threads[1];
        CAPTURE *late = begin(9000);
        if (whole) map(1, 3); /* The address now belongs to a larger region. */
        args[0] = at(whole ? 1 : 3, 0);
        CHECK(split_buffer(late, &args[0], 8, CAP_OUT) == STATUS_ACCESS_VIOLATION);
        OK(split_buffer(late, &args[0], 8, CAP_IN));
        args[1] = at(4, 0);
        OK(split_buffer(late, &args[1], 8, CAP_OUT));
        split_discard(late);
        split_discard(revoker);
        late = call(9000, at(3, 0), 8, CAP_OUT);
        CHECK(split_finish(late, 0, FALSE) == 0);
    }

    /* A call's own outputs: dead if it freed them, not if it reprotected them. */
    for (int self = 0; self < 2; ++self) {
        reset();
        CAPTURE *cap = begin(9000);
        args[0] = at(2, 0);
        OK(split_buffer(cap, &args[0], 8, CAP_OUT));
        split_revoke(cap, at(2, 0), 8, self);
        split_seal(cap);
        CHECK((NTSTATUS)split_finish(cap, 0, FALSE) == (self ? STATUS_ACCESS_VIOLATION : 0));
    }

    /* Ranges at the top of the address space do not wrap. */
    reset();
    CAPTURE *cap = begin(9000);
    split_revoke(cap, ~0ULL - 10, 5, TRUE);
    CHECK(cap->End == ~0ULL);
    split_revoke(cap, at(0, 0), ~0ULL, TRUE);
    CHECK(cap->End == ~0ULL && cap->Start == at(0, 0));
    split_discard(cap);
}

static SIZE_T victim; /* The page that a sibling thread takes away. */
static VOID revoke_from_sibling(VOID)
{
    PVOID self = thread;
    thread = &threads[1];
    CAPTURE *revoker = begin(5000);
    split_revoke(revoker, at(victim, 0), PAGE_SIZE, TRUE);
    split_seal(revoker);
    unmap(victim, 2);
    split_finish(revoker, 0, FALSE);
    map(victim, 2);
    thread = self;
}
static VOID protect_from_sibling(VOID) { readOnly[victim] = TRUE; }
static VOID nothing(VOID) {}

/* Nothing is written until every destination has passed without a yield. */
static VOID test_publication(VOID)
{
    VOID (*const hooks[])(VOID) = { NULL, revoke_from_sibling, protect_from_sibling, nothing };
    /* The yield comes in the first or the second check, and takes either
     * destination: also one that has already passed. */
    for (int variant = 0; variant < 16; ++variant) {
        int kind = variant & 3;
        reset();
        CAPTURE *cap = begin(9000);
        args[0] = at(0, 0);
        args[1] = at(2, 0);
        OK(split_buffer(cap, &args[0], 8, CAP_OUT));
        OK(split_buffer(cap, &args[1], 8, CAP_OUT));
        split_seal(cap);
        victim = variant & 4 ? 2 : 0;
        if (!kind) readOnly[victim] = TRUE;
        admitDelay = variant >> 3;
        onAdmit = hooks[kind];
        ULONG64 result = split_finish(cap, 1, kind & 1);
        if (kind == 3) {
            CHECK(result == 1 && !*(ULONG64 *)ptr(at(0, 0)) && !*(ULONG64 *)ptr(at(2, 0)));
        } else {
            CHECK(result == (kind & 1 ? 0 : (ULONG)STATUS_ACCESS_VIOLATION));
            CHECK(*(ULONG64 *)ptr(at(0, 0)) == 0x1111111111111111 && *(ULONG64 *)ptr(at(2, 0)) == 0x1111111111111111);
        }
    }

    /* What a failure, a warning and a zero from win32k publish. */
    const struct { ULONG64 Result; BOOLEAN Gui, Publishes; } cases[] = {
        { 0, FALSE, TRUE }, { (ULONG)STATUS_BUFFER_OVERFLOW, FALSE, TRUE },
        { (ULONG)STATUS_UNSUCCESSFUL, FALSE, FALSE }, { 1, TRUE, TRUE }, { 0, TRUE, FALSE },
        { (ULONG)STATUS_UNSUCCESSFUL, TRUE, TRUE },
    };
    for (SIZE_T i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        reset();
        CAPTURE *cap = begin(9000);
        args[0] = at(0, 0);
        args[1] = at(2, 0);
        args[2] = at(4, 0);
        OK(split_buffer(cap, &args[0], 8, CAP_OUT));
        OK(split_buffer(cap, &args[1], 8, CAP_OUT | CAP_ALWAYS));
        OK(split_buffer(cap, &args[2], 8, CAP_IN | CAP_OUT));
        split_seal(cap);
        CHECK(split_finish(cap, cases[i].Result, cases[i].Gui) == cases[i].Result);
        CHECK((*(ULONG64 *)ptr(at(0, 0)) == 0) == cases[i].Publishes);
        CHECK(*(ULONG64 *)ptr(at(2, 0)) == 0);
        CHECK(*(ULONG64 *)ptr(at(4, 0)) == 0x1111111111111111); /* Unwritten bytes survive CAP_IN. */
    }
}

static VOID test_arguments(VOID)
{
    reset();
    CAPTURE *cap = begin(9000);
    const ULONG bad[] = { 0, CAP_ALWAYS, CAP_OPTIONAL, CAP_IN | CAP_ALWAYS, CAP_IN | 32 };
    for (SIZE_T i = 0; i < sizeof(bad) / sizeof(bad[0]); ++i) {
        args[0] = at(0, 0);
        CHECK(split_buffer(cap, &args[0], 8, bad[i]) == STATUS_INVALID_PARAMETER);
    }
    CHECK(split_buffer(cap, NULL, 8, CAP_IN) == STATUS_INVALID_PARAMETER);
    CHECK(split_buffer(cap, ptr((ULONG64)args + 4), 8, CAP_IN) == STATUS_INVALID_PARAMETER);
    args[0] = 0;
    CHECK(split_buffer(cap, &args[0], 8, CAP_IN) == STATUS_ACCESS_VIOLATION);
    OK(split_buffer(cap, &args[0], 8, CAP_IN | CAP_OPTIONAL));
    OK(split_buffer(cap, &args[0], 0, CAP_IN));
    args[0] = 0x10; /* Never followed. */
    OK(split_buffer(cap, &args[0], 0, CAP_IN));
    CHECK(!args[0]);
    args[0] = ~0ULL - 3;
    CHECK(split_buffer(cap, &args[0], 8, CAP_IN) == STATUS_ACCESS_VIOLATION);
    split_discard(cap);

    /* Refused addresses: executive memory, two regions, read-only. */
    readOnly[0] = TRUE;
    const ULONG64 refused[] = { (ULONG64)&guest, at(1, PAGE_SIZE - 4), at(0, 0) };
    for (int i = 0; i < 3; ++i) {
        cap = begin(9000);
        args[0] = refused[i];
        CHECK(split_buffer(cap, &args[0], 8, CAP_OUT) == STATUS_ACCESS_VIOLATION);
        split_discard(cap);
    }
}

static VOID test_overlap(VOID)
{
    /* The same range as input and output is one buffer, in either order. */
    for (int order = 0; order < 2; ++order) {
        reset();
        *(ULONG64 *)ptr(at(0, 0)) = 5;
        CAPTURE *cap = begin(9000);
        args[0] = args[1] = at(0, 0);
        OK(split_buffer(cap, &args[0], 8, order ? CAP_OUT : CAP_IN));
        OK(split_buffer(cap, &args[1], 8, order ? CAP_IN : CAP_OUT));
        CHECK(args[0] == args[1] && *(ULONG64 *)ptr(args[0]) == 5);
        *(ULONG64 *)ptr(args[0]) = 6;
        split_seal(cap);
        CHECK(split_finish(cap, 0, FALSE) == 0 && *(ULONG64 *)ptr(at(0, 0)) == 6);
    }

    reset();
    CAPTURE *cap = begin(9000);
    args[0] = at(0, 0);
    args[1] = at(0, 8);
    args[2] = at(0, 8);
    OK(split_buffer(cap, &args[0], 16, CAP_OUT));
    CHECK(split_buffer(cap, &args[1], 16, CAP_OUT) == STATUS_INVALID_PARAMETER);
    OK(split_buffer(cap, &args[2], 16, CAP_IN)); /* A snapshot. */
    split_discard(cap);

    /* A structure that points to itself never yields a private address as data. */
    reset();
    UNICODE_STRING *string = ptr(at(0, 0));
    *string = (UNICODE_STRING){ 16, 16, (WCHAR *)string };
    cap = begin(9000);
    args[0] = args[1] = at(0, 0);
    OK(split_unicode(cap, &args[0], CAP_IN));
    CHECK(!memcmp(((UNICODE_STRING *)ptr(args[0]))->Buffer, string, 16));
    split_discard(cap);
    cap = begin(9000);
    args[0] = at(0, 0);
    CHECK(split_unicode(cap, &args[0], CAP_IN | CAP_OUT) == STATUS_INVALID_PARAMETER);
    split_discard(cap);
    string->Buffer = ptr(at(2, 0));
    cap = begin(9000);
    args[0] = args[1] = at(0, 0);
    OK(split_unicode(cap, &args[0], CAP_IN | CAP_OUT));
    CHECK(split_buffer(cap, &args[1], 16, CAP_IN) == STATUS_INVALID_PARAMETER);
    split_discard(cap);
    cap = begin(9000);
    args[0] = args[1] = at(0, 0);
    OK(split_buffer(cap, &args[0], 16, CAP_IN | CAP_OUT));
    OK(split_buffer(cap, &args[1], 16, CAP_IN));
    string = ptr(args[0]);
    CHECK(split_buffer(cap, (ULONG64 *)&string->Buffer, 16, CAP_IN) == STATUS_INVALID_PARAMETER);
    split_discard(cap);
}

static VOID test_lifetime(VOID)
{
    /* A thread that exits inside nested calls leaves nothing, and only it. */
    reset();
    call(9000, at(0, 0), 8, CAP_OUT);
    call(8000, at(2, 0), 8, CAP_OUT);
    thread = &threads[1];
    CAPTURE *other = call(8000, at(4, 0), 8, CAP_OUT);
    split_abandon(&threads[0]);
    CHECK(captures == other && !other->Next);
    split_discard(other);
    split_abandon(&threads[1]);

    /* Calls unwound without returning go at the next entry. Outer ones stay. */
    reset();
    CAPTURE *outer = call(9000, at(0, 0), 8, CAP_OUT);
    call(8000, at(2, 0), 8, CAP_OUT);
    call(7000, at(2, 0), 8, CAP_OUT);
    CAPTURE *fresh = call(8000, at(4, 0), 8, CAP_OUT);
    CHECK(captures == fresh && fresh->Next == outer && !outer->Next);
    CHECK(!split_find(&threads[0], TRAP(7000)));
    split_abandon(&threads[0]);

    /* The GUI conversion: dropped, then captured again at another address. */
    reset();
    split_discard(call(9000, at(0, 0), 8, CAP_OUT));
    split_discard(split_find(&threads[0], TRAP(9000)));
    CHECK(split_finish(call(20000, at(0, 0), 8, CAP_OUT), 0, FALSE) == 0);

    /* Each allocation of a call can fail. */
    for (long n = 0; n < 4; ++n) {
        reset();
        *(UNICODE_STRING *)ptr(at(0, 0)) = (UNICODE_STRING){ 2, 2, ptr(at(2, 0)) };
        failAt = n;
        CAPTURE *cap = split_open(&guest, TRAP(9000), 1);
        CHECK(!cap == !n);
        if (cap) {
            args[0] = at(0, 0);
            CHECK(split_unicode(cap, &args[0], CAP_IN) == (n < 3 ? STATUS_INSUFFICIENT_RESOURCES : STATUS_SUCCESS));
            split_discard(cap);
        }
        failAt = -1;
    }

    /* Limits: one call, all calls, and the number of buffers. */
    reset();
    CAPTURE *cap = begin(9000);
    args[0] = at(8, 0);
    CHECK(split_buffer(cap, &args[0], CAPTURE_LIMIT, CAP_IN) == STATUS_INSUFFICIENT_RESOURCES);
    CHECK(split_buffer(cap, &args[0], ~0ULL - at(8, 0), CAP_IN) == STATUS_INSUFFICIENT_RESOURCES);
    OK(split_buffer(cap, &args[0], CAPTURE_LIMIT - PAGE_SIZE, CAP_IN));
    CAPTURE *second = call(8000, at(8, 0), CAPTURE_LIMIT - PAGE_SIZE, CAP_IN);
    CAPTURE *third = begin(7000);
    args[0] = at(8, 0);
    CHECK(split_buffer(third, &args[0], 3 * PAGE_SIZE, CAP_IN) == STATUS_INSUFFICIENT_RESOURCES);
    split_discard(second);
    OK(split_buffer(third, &args[0], 3 * PAGE_SIZE, CAP_IN));
    split_abandon(&threads[0]);
    cap = begin(9000);
    for (ULONG i = 0; i < CAPTURE_BUFFERS; ++i) {
        args[0] = at(8, 0);
        OK(split_buffer(cap, &args[0], 8, CAP_IN));
    }
    args[0] = at(8, 0);
    CHECK(split_buffer(cap, &args[0], 8, CAP_IN) == STATUS_INSUFFICIENT_RESOURCES);
    split_discard(cap);
}

/* ---- Requests that outlive their service */

#define BLOCK at(2, 0)
#define DATA  at(4, 0)
#define UNTOUCHED 0x1111111111111111

/* As desktop_io captures one: args[0] and args[1] are the status block and data. */
static CAPTURE *request(SIZE_T bytes)
{
    CAPTURE *cap = begin(9000);
    cap->NonPaged = TRUE;
    args[0] = BLOCK;
    args[1] = bytes > PAGE_SIZE ? at(8, 0) : DATA; /* Only the last region is large. */
    OK(split_buffer(cap, &args[0], sizeof(IO_STATUS_BLOCK), CAP_IN | CAP_OUT | CAP_ALWAYS));
    OK(split_buffer(cap, &args[1], bytes, CAP_OUT));
    CHECK(lastPool == NonPagedPool);
    split_seal(cap);
    return cap;
}

static BOOLEAN block_is(NTSTATUS status, ULONG64 information)
{
    const ULONG64 *block = ptr(BLOCK);
    return block[0] == (ULONG)status && block[1] == information;
}
static BOOLEAN untouched(ULONG64 va) { return *(ULONG64 *)ptr(va) == UNTOUCHED; }

static VOID test_completion(VOID)
{
    /* A thread that makes other calls, or exits, does not free a detached one, and
     * the driver's buffer stays. Only what the driver reports is published. */
    reset();
    CAPTURE *cap = request(64);
    ULONG64 block = args[0], data = args[1];
    CHECK(split_detach(cap) && !split_find(&threads[0], TRAP(9000)));
    CHECK(split_finish(call(20000, at(0, 0), 8, CAP_OUT), 0, FALSE) == 0);
    call(9000, at(0, 0), 8, CAP_OUT);
    split_abandon(&threads[0]);
    CHECK(captures == cap && !cap->Next && untouched(BLOCK) && untouched(DATA));
    memset(ptr(data), 0x22, 64);
    OK(split_complete(cap, block, data, STATUS_SUCCESS, 8, TRUE));
    CHECK(block_is(STATUS_SUCCESS, 8) && *(ULONG64 *)ptr(DATA) == 0x2222222222222222 && untouched(at(4, 8)));

    /* Without data, information is not a length: how an oplock was broken. */
    reset();
    cap = request(0);
    CHECK(!args[1] && split_detach(cap));
    OK(split_complete(cap, args[0], 0, STATUS_SUCCESS, 7, TRUE));
    CHECK(block_is(STATUS_SUCCESS, 7));

    /* What else a driver may report, and what the client sees of it. */
    const struct { NTSTATUS Status; ULONG64 Information; BOOLEAN Deliver; NTSTATUS Seen; ULONG64 Bytes; } cases[] = {
        { STATUS_CANCELLED, 0, TRUE, STATUS_CANCELLED, 0 },
        { STATUS_CANCELLED, 8, TRUE, STATUS_CANCELLED, 8 },
        { STATUS_SUCCESS, 0, TRUE, STATUS_SUCCESS, 0 },
        { STATUS_BUFFER_OVERFLOW, 64, TRUE, STATUS_BUFFER_OVERFLOW, 64 },
        { STATUS_SUCCESS, 65, TRUE, STATUS_DRIVER_INTERNAL_ERROR, 0 },
        { STATUS_SUCCESS, ~0ULL, TRUE, STATUS_DRIVER_INTERNAL_ERROR, 0 },
        { STATUS_PENDING, 8, TRUE, STATUS_DRIVER_INTERNAL_ERROR, 0 },
        { STATUS_SUCCESS, 64, FALSE, STATUS_SUCCESS, 64 }, /* The thread is gone. */
    };
    for (SIZE_T i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        reset();
        cap = request(64);
        CHECK(split_detach(cap));
        data = args[1];
        CHECK(split_complete(cap, args[0], data, cases[i].Status, cases[i].Information, cases[i].Deliver) ==
              cases[i].Seen);
        if (cases[i].Deliver) CHECK(block_is(cases[i].Seen, cases[i].Bytes));
        else CHECK(untouched(BLOCK));
        CHECK(untouched(DATA) == !(cases[i].Seen == STATUS_BUFFER_OVERFLOW && cases[i].Bytes));
    }
}

/* Memory that was withdrawn while the request was pending, or while its results
 * are being published, gets nothing, although the same address is mapped again. */
static VOID test_withdrawal(VOID)
{
    for (int variant = 0; variant < 8; ++variant) {
        reset();
        CAPTURE *cap = request(64);
        const ULONG64 block = args[0], data = args[1];
        const int late = variant & 1, status = variant & 2, protect = variant & 4;
        CHECK(split_detach(cap));
        victim = status ? 2 : 4;
        VOID (*const hook)(VOID) = protect ? protect_from_sibling : revoke_from_sibling;
        if (late) {
            admitDelay = 1; /* One destination has already passed. */
            onAdmit = hook;
        } else hook();
        CHECK(split_complete(cap, block, data, STATUS_SUCCESS, 64, TRUE) == STATUS_ACCESS_VIOLATION);
        CHECK(untouched(DATA));
        if (status) CHECK(untouched(BLOCK)); /* Nowhere to say so. */
        else CHECK(block_is(STATUS_ACCESS_VIOLATION, 0));
    }

    /* Another process may free the same address. */
    reset();
    CAPTURE *cap = request(64);
    const ULONG64 block = args[0], data = args[1];
    CHECK(split_detach(cap));
    process = &processes[1];
    CAPTURE *foreign = begin(5000);
    split_revoke(foreign, DATA, PAGE_SIZE, TRUE);
    split_seal(foreign);
    split_discard(foreign);
    process = &processes[0];
    OK(split_complete(cap, block, data, STATUS_SUCCESS, 64, TRUE));
    CHECK(!untouched(DATA) && block_is(STATUS_SUCCESS, 64));
}

static CAPTURE *pending;
static VOID complete_pending(VOID)
{
    split_complete(pending, 0, 0, STATUS_CANCELLED, 0, FALSE);
}

static VOID test_detached_limits(VOID)
{
    /* Too many requests, or too much memory. A refused call is still intact. */
    for (int large = 0; large < 2; ++large) {
        reset();
        const SIZE_T bytes = large ? 65536 : 8;
        ULONG calls = 0;
        CAPTURE *cap;
        while (split_detach(cap = request(bytes))) CHECK(++calls <= DETACHED_CALLS);
        CHECK(large ? calls && calls * bytes < DETACHED_BYTES : calls == DETACHED_CALLS);
        CHECK(split_find(&threads[0], TRAP(9000)) == cap && !cap->Detached);
        split_discard(cap);
        process = &processes[1];
        CHECK(split_detach(request(bytes))); /* Its own limit. */
        process = &processes[0];
        split_complete(captures->Next, 0, 0, STATUS_CANCELLED, 0, FALSE);
        CHECK(split_detach(request(bytes)));
        while (captures) split_complete(captures, 0, 0, STATUS_CANCELLED, 0, FALSE);
    }

    /* Nonpaged memory has a limit of its own, and paged captures do not count. */
    reset();
    CAPTURE *paged = call(9500, at(8, 0), CAPTURE_LIMIT / 2, CAP_IN);
    CHECK(lastPool == PagedPool && !captureNonPaged);
    CAPTURE *cap = begin(9000);
    cap->NonPaged = TRUE;
    args[0] = args[1] = at(8, 0);
    OK(split_buffer(cap, &args[0], CAPTURE_NONPAGED - PAGE_SIZE, CAP_IN));
    CAPTURE *second = begin(8000);
    second->NonPaged = TRUE;
    CHECK(split_buffer(second, &args[1], PAGE_SIZE, CAP_IN) == STATUS_INSUFFICIENT_RESOURCES);
    split_discard(second);
    split_discard(cap);
    split_discard(paged);

    /* The next call in the list ends while this one's memory is being freed. */
    for (int exits = 0; exits < 2; ++exits) {
        reset();
        pending = request(64);
        CHECK(split_detach(pending));
        call(8000, at(0, 0), 8, CAP_OUT);
        onFree = complete_pending;
        if (exits) split_abandon(&threads[0]);
        else split_discard(begin(9000));
        CHECK(!captures);
    }
}

/* ---- What may be asked of a volume */

static VOID test_controls(VOID)
{
    const ULONG write = FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES;
    const struct { ULONG Code, In, Out; NTSTATUS Status; ULONG Rights; } cases[] = {
        { FSCTL_SET_SPARSE, 0, 0, 0, write }, { FSCTL_SET_SPARSE, 1, 0, 0, write },
        { FSCTL_SET_SPARSE, 2, 0, STATUS_INVALID_PARAMETER, write },
        { FSCTL_SET_SPARSE, 1, 1, STATUS_INVALID_PARAMETER, write },
        { FSCTL_SET_ZERO_DATA, 16, 0, 0, FILE_WRITE_DATA },
        { FSCTL_SET_ZERO_DATA, 15, 0, STATUS_INVALID_PARAMETER, FILE_WRITE_DATA },
        { FSCTL_QUERY_ALLOCATED_RANGES, 16, 65536, 0, FILE_READ_DATA },
        { FSCTL_QUERY_ALLOCATED_RANGES, 16, 65537, STATUS_INVALID_PARAMETER, FILE_READ_DATA },
        { FSCTL_QUERY_ALLOCATED_RANGES, 0, 16, STATUS_INVALID_PARAMETER, FILE_READ_DATA },
        { FSCTL_SET_REPARSE_POINT, 16384, 0, 0, write },
        { FSCTL_SET_REPARSE_POINT, 16385, 0, STATUS_INVALID_PARAMETER, write },
        { FSCTL_SET_REPARSE_POINT, 7, 0, STATUS_INVALID_PARAMETER, write },
        { FSCTL_GET_REPARSE_POINT, 0, 65536, 0, FILE_READ_ATTRIBUTES },
        { FSCTL_GET_REPARSE_POINT, 0, ~0u, STATUS_INVALID_PARAMETER, FILE_READ_ATTRIBUTES },
        { FSCTL_GET_REPARSE_POINT, 0, 7, STATUS_INVALID_PARAMETER, FILE_READ_ATTRIBUTES },
        { FSCTL_GET_REPARSE_POINT, 8, 64, STATUS_INVALID_PARAMETER, FILE_READ_ATTRIBUTES },
        { FSCTL_DELETE_REPARSE_POINT, 8, 0, 0, write }, { FSCTL_DELETE_REPARSE_POINT, 24, 0, 0, write },
        { FSCTL_DELETE_REPARSE_POINT, 16, 0, STATUS_INVALID_PARAMETER, write },
        { FSCTL_REQUEST_OPLOCK_LEVEL_1, 0, 0, 0, 0 }, { FSCTL_REQUEST_FILTER_OPLOCK, 0, 0, 0, 0 },
        { FSCTL_OPLOCK_BREAK_ACKNOWLEDGE, 0, 0, 0, 0 },
        { FSCTL_REQUEST_BATCH_OPLOCK, 4, 0, STATUS_INVALID_PARAMETER, 0 },
        { FSCTL_OPLOCK_BREAK_ACK_NO_2, 0, 4, STATUS_INVALID_PARAMETER, 0 },
        { 0x90014, 0, 0, STATUS_INVALID_DEVICE_REQUEST, 0 },  /* FSCTL_OPLOCK_BREAK_NOTIFY */
        { 0x90018, 0, 0, STATUS_INVALID_DEVICE_REQUEST, 0 },  /* FSCTL_LOCK_VOLUME */
        { 0x90240, 12, 24, STATUS_INVALID_DEVICE_REQUEST, 0 }, /* FSCTL_REQUEST_OPLOCK */
        { 0x222008, 4, 0, STATUS_INVALID_DEVICE_REQUEST, 0 }, /* RbtWave */
        { FSCTL_QUERY_ALLOCATED_RANGES - 3, 16, 16, STATUS_INVALID_DEVICE_REQUEST, 0 }, /* Another method. */
    };
    for (SIZE_T i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        ULONG rights = ~0u;
        CHECK(fsctl_judge(cases[i].Code, cases[i].In, cases[i].Out, &rights) == cases[i].Status);
        CHECK(rights == cases[i].Rights);
    }

    OK(fsctl_range(FSCTL_SET_ZERO_DATA, (const LONGLONG[]){ 5, 5 }));
    CHECK(fsctl_range(FSCTL_SET_ZERO_DATA, (const LONGLONG[]){ 5, 4 }) == STATUS_INVALID_PARAMETER);
    CHECK(fsctl_range(FSCTL_SET_ZERO_DATA, (const LONGLONG[]){ -1, 4 }) == STATUS_INVALID_PARAMETER);
    OK(fsctl_range(FSCTL_QUERY_ALLOCATED_RANGES, (const LONGLONG[]){ 5, MAXLONGLONG - 5 }));
    CHECK(fsctl_range(FSCTL_QUERY_ALLOCATED_RANGES, (const LONGLONG[]){ 6, MAXLONGLONG - 5 }) ==
          STATUS_INVALID_PARAMETER);

    OK(fsctl_lock(~0ULL, 1));
    OK(fsctl_lock(~0ULL, 0));
    OK(fsctl_lock(0, ~0ULL));
    CHECK(fsctl_lock(~0ULL, 2) == STATUS_INVALID_LOCK_RANGE);

    OK(fsctl_notify(0x1000, 65536, 1));
    OK(fsctl_notify(0x1001, 0, 0xfff));
    CHECK(fsctl_notify(0x1002, 16, 1) == STATUS_DATATYPE_MISALIGNMENT);
    CHECK(fsctl_notify(0x1000, 65537, 1) == STATUS_INVALID_PARAMETER);
    CHECK(fsctl_notify(0x1000, 16, 0) == STATUS_INVALID_PARAMETER);
    CHECK(fsctl_notify(0x1000, 16, 0x1000) == STATUS_INVALID_PARAMETER);
}

static VOID test_reparse(VOID)
{
    union {
        FSCTL_REPARSE Point;
        UCHAR Bytes[64];
    } data;
    UNICODE_STRING target;

    /* A mount point: 8 bytes of header, 8 of fields, then u"\??\D:". */
    memset(&data, 0, sizeof(data));
    data.Point = (FSCTL_REPARSE){ .Tag = FSCTL_TAG_MOUNT_POINT, .Bytes = 20, .SubstituteBytes = 12, .PrintOffset = 12 };
    memcpy(data.Bytes + 16, u"\\??\\D:", 12);
    OK(fsctl_reparse(&data, 28, FALSE, &target));
    CHECK(target.Length == 12 && !memcmp(target.Buffer, u"\\??\\D:", 12));
    CHECK(fsctl_reparse(&data, 27, FALSE, &target) == STATUS_IO_REPARSE_DATA_INVALID);
    CHECK(fsctl_reparse(&data, 28, TRUE, &target) == STATUS_IO_REPARSE_DATA_INVALID);
    const struct { USHORT Offset, Bytes, PrintOffset, PrintBytes; } bad[] = {
        { 0, 0, 0, 0 }, { 0, 14, 0, 0 }, { 2, 12, 0, 0 }, { 1, 2, 0, 0 }, { 0, 3, 0, 0 },
        { 0xfffe, 4, 0, 0 }, { 0, 12, 12, 2 }, { 0, 12, 14, 0 },
    };
    for (SIZE_T i = 0; i < sizeof(bad) / sizeof(bad[0]); ++i) {
        data.Point.SubstituteOffset = bad[i].Offset;
        data.Point.SubstituteBytes = bad[i].Bytes;
        data.Point.PrintOffset = bad[i].PrintOffset;
        data.Point.PrintBytes = bad[i].PrintBytes;
        CHECK(fsctl_reparse(&data, 28, FALSE, &target) == STATUS_IO_REPARSE_DATA_INVALID && !target.Length);
    }

    /* A link names a place of its own only if it is absolute. */
    for (ULONG flags = 0; flags < 3; ++flags) {
        data.Point = (FSCTL_REPARSE){ .Tag = FSCTL_TAG_SYMLINK, .Bytes = 16, .SubstituteBytes = 4, .Flags = flags };
        CHECK(fsctl_reparse(&data, 24, FALSE, &target) == (flags == 2 ? STATUS_IO_REPARSE_DATA_INVALID : 0));
        CHECK(target.Length == (flags ? 0 : 4));
    }
    data.Point.Bytes = 8; /* No room for the flags. */
    CHECK(fsctl_reparse(&data, 16, FALSE, &target) == STATUS_IO_REPARSE_DATA_INVALID);

    /* Reserved tags, and the longer header of tags that are not Microsoft's. */
    const ULONG reserved[] = { 0, 1, 0xa0010003 };
    for (int i = 0; i < 3; ++i) {
        data.Point = (FSCTL_REPARSE){ .Tag = reserved[i] };
        CHECK(fsctl_reparse(&data, 8, TRUE, &target) == STATUS_IO_REPARSE_TAG_INVALID);
    }
    data.Point = (FSCTL_REPARSE){ .Tag = 0x1234 };
    CHECK(fsctl_reparse(&data, 8, TRUE, &target) == STATUS_IO_REPARSE_DATA_INVALID);
    OK(fsctl_reparse(&data, 24, TRUE, &target));
    data.Point.Tag = FSCTL_TAG_MOUNT_POINT;
    OK(fsctl_reparse(&data, 8, TRUE, &target));
}

int main(VOID)
{
    test_suspended_and_nested();
    test_nested_pointers();
    test_opaque();
    test_tables();
    test_revocation();
    test_publication();
    test_arguments();
    test_overlap();
    test_lifetime();
    test_completion();
    test_withdrawal();
    test_detached_limits();
    test_controls();
    test_reparse();
    reset();
    puts("capture_test: ok");
    return 0;
}
