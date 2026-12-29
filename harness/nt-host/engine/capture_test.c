/* Host regression test for split_capture.h and split_fsctl.h, the code the executive
 * runs. Sending requests and their APCs (split_io.inc) needs NT itself. Only
 * memory is imitated here: a small client address space with regions and page
 * protection, a counting pool, and a current thread that the test switches. */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef uint64_t ULONG64;
typedef uint32_t ULONG, ACCESS_MASK;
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
#define STATUS_ACCESS_DENIED          ((NTSTATUS)0xC0000022)
#define STATUS_INSUFFICIENT_RESOURCES ((NTSTATUS)0xC000009A)
#define STATUS_PENDING                ((NTSTATUS)0x00000103)
#define STATUS_END_OF_FILE            ((NTSTATUS)0xC0000011)
#define STATUS_FILE_LOCK_CONFLICT     ((NTSTATUS)0xC0000054)
#define STATUS_LOCK_NOT_GRANTED       ((NTSTATUS)0xC0000055)
#define STATUS_RANGE_NOT_LOCKED       ((NTSTATUS)0xC000007E)
#define STATUS_DISK_FULL              ((NTSTATUS)0xC000007F)
#define STATUS_DATATYPE_MISALIGNMENT  ((NTSTATUS)0x80000002)
#define STATUS_INVALID_DEVICE_REQUEST ((NTSTATUS)0xC0000010)
#define STATUS_CANCELLED              ((NTSTATUS)0xC0000120)
#define STATUS_DRIVER_INTERNAL_ERROR  ((NTSTATUS)0xC0000183)
#define STATUS_INVALID_LOCK_RANGE     ((NTSTATUS)0xC00001A1)
#define STATUS_IO_REPARSE_TAG_INVALID ((NTSTATUS)0xC0000276)
#define STATUS_IO_REPARSE_DATA_INVALID ((NTSTATUS)0xC0000278)
#define MAXLONGLONG            INT64_MAX
#define FILE_READ_DATA         0x0001u
#define FILE_LIST_DIRECTORY    0x0001u /* FILE_READ_DATA, of a directory. */
#define FILE_WRITE_DATA        0x0002u
#define FILE_APPEND_DATA       0x0004u
#define FILE_READ_ATTRIBUTES   0x0080u
#define FILE_WRITE_ATTRIBUTES  0x0100u
#define FILE_GENERIC_READ      0x00120089u
#define FILE_ALL_ACCESS        0x001f01ffu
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

/* ---- File objects: only their references matter */
static char files[2];
static long fileReferences;
static VOID ObDereferenceObject(PVOID file)
{
    if (file != &files[0] || fileReferences <= 0) abort();
    --fileReferences;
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
static BOOLEAN absent[PAGES]; /* Mapped but not resident. Only admit brings a page back. */

/* In split_desktop.inc this is a probe that takes no page fault. It never yields. */
static BOOLEAN split_resident(GUEST *guest, ULONG64 va, SIZE_T size, BOOLEAN write)
{
    (void)guest;
    ULONG64 base = (ULONG64)client, end = va + size;
    if (!size || end <= va || va < base || end > base + sizeof(client)) return FALSE;
    SIZE_T first = (va - base) / PAGE_SIZE;
    for (SIZE_T i = first; i <= (end - 1 - base) / PAGE_SIZE; ++i)
        if (!region[i] || region[i] != region[first] || (write && readOnly[i]) || absent[i]) return FALSE;
    return TRUE;
}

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
    for (SIZE_T i = first; i <= (end - 1 - base) / PAGE_SIZE; ++i) {
        if (!region[i] || region[i] != region[first] || (write && readOnly[i])) return FALSE;
        absent[i] = FALSE;
    }
    return TRUE;
}

/* split.c numbers these from NT's own table. Here they need only differ. */
enum {
    SERVICE_LockFile = 1, SERVICE_UnlockFile, SERVICE_NotifyChangeDirectoryFile, SERVICE_FsControlFile,
    SERVICE_CancelIoFile, SERVICE_DeviceIoControlFile, SERVICE_ReadFile, SERVICE_WriteFile
};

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
        readOnly[i] = absent[i] = FALSE;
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
    CHECK(!fileReferences);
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

/* What io_conclude does with a request that the driver has failed. */
static VOID test_failed_requests(VOID)
{
    const NTSTATUS errors[] = { STATUS_END_OF_FILE, STATUS_FILE_LOCK_CONFLICT, STATUS_LOCK_NOT_GRANTED,
                                STATUS_RANGE_NOT_LOCKED, STATUS_DISK_FULL, STATUS_CANCELLED };
    BOOLEAN signal;
    for (SIZE_T i = 0; i < sizeof(errors) / sizeof(errors[0]); ++i) {
        for (int variant = 0; variant < 8; ++variant) {
            const BOOLEAN wait = variant & 1, pended = !!(variant & 2), data = !!(variant & 4);
            const NTSTATUS error = errors[i];
            reset();
            CAPTURE *cap = request(data ? 64 : 0);
            const ULONG64 block = args[0], output = args[1];
            if (output) memset(ptr(output), 0x22, 64);
            signal = 2;
            CHECK(split_conclude(cap, block, output, error, 8, wait, pended, TRUE, &signal) == error);
            CHECK(!captures && untouched(DATA) && untouched(at(2, 16)));
            /* Synchronous: the status and no count, pended or not, and no signal. */
            if (wait) CHECK(block_is(error, 0) && !signal);
            else if (pended) CHECK(block_is(error, 8) && signal == TRUE);
            else CHECK(untouched(BLOCK) && untouched(at(2, 8)) && !signal);
        }
    }

    /* Success and warnings publish and signal, however the request went. */
    const NTSTATUS good[] = { STATUS_SUCCESS, STATUS_BUFFER_OVERFLOW };
    for (int variant = 0; variant < 8; ++variant) {
        const NTSTATUS status = good[variant >> 2];
        reset();
        CAPTURE *cap = request(64);
        const ULONG64 block = args[0], output = args[1];
        signal = 2;
        CHECK(split_conclude(cap, block, output, status, 8, variant & 1, !!(variant & 2), TRUE, &signal) == status);
        CHECK(signal == TRUE && block_is(status, 8) && !*(ULONG64 *)ptr(DATA) && untouched(at(4, 8)));
    }

    /* A block that was withdrawn gets nothing, not even an error. Data that was
     * withdrawn is no matter: a failed request has none to deliver. */
    for (int variant = 0; variant < 8; ++variant) {
        const int late = variant & 1, data = variant & 2, protect = variant & 4;
        VOID (*const hook)(VOID) = protect ? protect_from_sibling : revoke_from_sibling;
        reset();
        CAPTURE *cap = request(64);
        const ULONG64 block = args[0], output = args[1];
        victim = data ? 4 : 2;
        if (late) {
            admitDelay = 0; /* While the block is being checked. */
            onAdmit = hook;
        } else hook();
        const NTSTATUS seen = data ? STATUS_END_OF_FILE : STATUS_ACCESS_VIOLATION;
        CHECK(split_conclude(cap, block, output, STATUS_END_OF_FILE, 0, TRUE, FALSE, TRUE, &signal) == seen);
        CHECK(!signal && !captures && untouched(DATA));
        if (data) CHECK(block_is(STATUS_END_OF_FILE, 0));
        else CHECK(untouched(BLOCK) && untouched(at(2, 8)));
    }

    /* A call refused before the driver had it is discarded, as in io_free. */
    reset();
    split_discard(request(64));
    CHECK(untouched(BLOCK) && untouched(at(2, 8)) && untouched(DATA));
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

/* ---- Bulk writes */

#define OBSERVED 0x1d1600u /* The write of an installer that CAPTURE_LIMIT refused. */
#define SOURCE   at(8, 0)
#define START    at(6, 0)
/* What the status block, the offset and three headers take from the budget. */
#define BULK_OVERHEAD (3 * sizeof(CAPTURE_BUFFER) + sizeof(IO_STATUS_BLOCK) + sizeof(LONGLONG))
#define BULK_MOST     (CAPTURE_BUDGET - BULK_OVERHEAD)
_Static_assert(FSCTL_BULK_WRITE == CAPTURE_LIMIT - PAGE_SIZE, "FSCTL_BULK_WRITE");

static UCHAR pattern(SIZE_T i) { return (UCHAR)(i ^ (i >> 8) ^ (i >> 16)); }

/* The buffers of base_read_write, in its order: args[0] to args[2] are the status
 * block, the data and the offset. It is sealed if *status is STATUS_SUCCESS. */
static CAPTURE *bulk_write(SIZE_T trap, SIZE_T bytes, NTSTATUS *status)
{
    CAPTURE *cap = begin(trap);
    ++fileReferences;
    split_bulk(cap, &files[0]);
    args[0] = BLOCK;
    args[1] = SOURCE;
    args[2] = START;
    *status = split_buffer(cap, &args[0], sizeof(IO_STATUS_BLOCK), CAP_IN | CAP_OUT | CAP_ALWAYS);
    if (*status == STATUS_SUCCESS) *status = split_buffer(cap, &args[1], bytes, CAP_IN);
    if (*status == STATUS_SUCCESS) *status = split_buffer(cap, &args[2], sizeof(LONGLONG), CAP_IN | CAP_OPTIONAL);
    if (*status == STATUS_SUCCESS) split_seal(cap);
    return cap;
}

static VOID test_bulk_lengths(VOID)
{
    const SIZE_T lengths[] = { FSCTL_BULK_WRITE + 1, CAPTURE_LIMIT - 1, CAPTURE_LIMIT, CAPTURE_LIMIT + 1, OBSERVED,
                               BULK_MOST };
    NTSTATUS status;
    BOOLEAN signal;
    for (SIZE_T i = 0; i < sizeof(lengths) / sizeof(lengths[0]); ++i) {
        const SIZE_T bytes = lengths[i];
        reset();
        UCHAR *source = ptr(SOURCE);
        for (SIZE_T j = 0; j < bytes; ++j) source[j] = pattern(j);
        *(LONGLONG *)ptr(START) = 12345;
        CAPTURE *cap = bulk_write(9000, bytes, &status);
        OK(status);
        /* The call and its three buffers, and no other copy. */
        CHECK(live == 4 && lastPool == PagedPool && !captureNonPaged && captureBytes == bytes + BULK_OVERHEAD);

        /* The driver gets what the client had at the time of the call. */
        const UCHAR *data = ptr(args[1]);
        const LONGLONG *start = ptr(args[2]);
        memset(source, 0x77, bytes);
        *(LONGLONG *)ptr(START) = -1;
        unmap(8, PAGES - 8);
        for (SIZE_T j = 0; j < bytes; ++j) CHECK(data[j] == pattern(j));
        CHECK(*start == 12345 && fileReferences == 1);
        OK(split_conclude(cap, args[0], 0, STATUS_SUCCESS, bytes, TRUE, FALSE, TRUE, &signal));
        CHECK(signal && block_is(STATUS_SUCCESS, bytes) && source[0] == 0x77 && source[bytes - 1] == 0x77);
        CHECK(!captures && !captureBytes && !live && !fileReferences);
    }

    /* One byte too many: no room for the offset, then none for the data. */
    const SIZE_T refused[] = { BULK_MOST + 1, CAPTURE_BUDGET, CAPTURE_BUDGET + 1 };
    for (int i = 0; i < 3; ++i) {
        reset();
        CAPTURE *cap = bulk_write(9000, refused[i], &status);
        CHECK(status == STATUS_INSUFFICIENT_RESOURCES && live == (i ? 2 : 3) && captureBytes <= CAPTURE_BUDGET);
        split_discard(cap);
        CHECK(!captureBytes && !live && !fileReferences && untouched(BLOCK));
    }
}

/* The budget is for all calls together, in either order. */
static VOID test_bulk_competition(VOID)
{
    const SIZE_T left = CAPTURE_BUDGET - OBSERVED - BULK_OVERHEAD - sizeof(CAPTURE_BUFFER);
    NTSTATUS status;
    for (int over = 0; over < 2; ++over) {
        reset();
        thread = &threads[1];
        CAPTURE *rival = call(9000, SOURCE, left + over, CAP_IN);
        thread = &threads[0];
        CAPTURE *cap = bulk_write(9000, OBSERVED, &status);
        CHECK(status == (over ? STATUS_INSUFFICIENT_RESOURCES : STATUS_SUCCESS) && captureBytes <= CAPTURE_BUDGET);
        if (!over) CHECK(captureBytes == CAPTURE_BUDGET);
        split_discard(rival);
        if (over) {
            split_discard(cap);
            cap = bulk_write(9000, OBSERVED, &status);
            OK(status);
        }
        split_discard(cap);
    }

    reset();
    CAPTURE *cap = bulk_write(9000, OBSERVED, &status);
    OK(status);
    thread = &threads[1];
    CAPTURE *second = bulk_write(9000, CAPTURE_LIMIT, &status);
    CHECK(status == STATUS_INSUFFICIENT_RESOURCES && fileReferences == 2);
    split_discard(second);
    CAPTURE *other = begin(9000);
    args[0] = SOURCE;
    CHECK(split_buffer(other, &args[0], left + 1, CAP_IN) == STATUS_INSUFFICIENT_RESOURCES);
    OK(split_buffer(other, &args[0], left, CAP_IN));
    CHECK(captureBytes == CAPTURE_BUDGET);
    split_discard(other);
    split_discard(cap);
}

/* What is no bulk write keeps CAPTURE_LIMIT. */
static VOID test_bulk_refusals(VOID)
{
    const struct {
        ULONG Service, Length;
        BOOLEAN Cow, Synchronous;
        ACCESS_MASK Granted;
        BOOLEAN Bulk;
    } cases[] = {
        { SERVICE_WriteFile, OBSERVED, TRUE, TRUE, FILE_WRITE_DATA, TRUE },
        { SERVICE_WriteFile, OBSERVED, TRUE, TRUE, FILE_APPEND_DATA, TRUE },
        { SERVICE_WriteFile, FSCTL_BULK_WRITE + 1, TRUE, TRUE, FILE_ALL_ACCESS, TRUE },
        { SERVICE_WriteFile, FSCTL_BULK_WRITE, TRUE, TRUE, FILE_ALL_ACCESS, FALSE },
        { SERVICE_WriteFile, 0, TRUE, TRUE, FILE_ALL_ACCESS, FALSE },
        { SERVICE_WriteFile, OBSERVED, FALSE, TRUE, FILE_ALL_ACCESS, FALSE }, /* Another device. */
        { SERVICE_WriteFile, OBSERVED, TRUE, FALSE, FILE_ALL_ACCESS, FALSE }, /* Asynchronous. */
        { SERVICE_WriteFile, OBSERVED, TRUE, TRUE, FILE_GENERIC_READ, FALSE },
        { SERVICE_WriteFile, OBSERVED, TRUE, TRUE, 0, FALSE },
        { SERVICE_ReadFile, OBSERVED, TRUE, TRUE, FILE_ALL_ACCESS, FALSE },
        { SERVICE_DeviceIoControlFile, OBSERVED, TRUE, TRUE, FILE_ALL_ACCESS, FALSE },
        { SERVICE_FsControlFile, OBSERVED, TRUE, TRUE, FILE_ALL_ACCESS, FALSE },
    };
    for (SIZE_T i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        const ULONG64 a[10] = { [6] = cases[i].Length };
        CHECK(fsctl_bulk(cases[i].Service, a, cases[i].Cow, cases[i].Synchronous, cases[i].Granted) == cases[i].Bulk);
    }

    const SIZE_T lengths[] = { CAPTURE_LIMIT - sizeof(CAPTURE_BUFFER) + 1, CAPTURE_LIMIT, CAPTURE_LIMIT + 1, OBSERVED };
    for (int variant = 0; variant < 8; ++variant) {
        reset();
        CAPTURE *cap = begin(9000);
        cap->NonPaged = variant & 1;
        args[0] = SOURCE;
        CHECK(split_buffer(cap, &args[0], lengths[variant >> 1], CAP_IN) == STATUS_INSUFFICIENT_RESOURCES);
        CHECK(live == 1 && !captureBytes);
        split_discard(cap);
    }
}

/* However the request ends, the client learns the count or the error, and the
 * memory and the file are given back. */
static VOID test_bulk_results(VOID)
{
    const struct { NTSTATUS Status; ULONG64 Information, Seen; BOOLEAN Signal; } cases[] = {
        { STATUS_SUCCESS, OBSERVED, OBSERVED, TRUE },
        { STATUS_SUCCESS, CAPTURE_LIMIT, CAPTURE_LIMIT, TRUE }, /* A later part has failed. */
        { STATUS_DISK_FULL, 0, 0, FALSE },
        { STATUS_FILE_LOCK_CONFLICT, 0, 0, FALSE },
        { STATUS_CANCELLED, CAPTURE_LIMIT, 0, FALSE },
    };
    const SIZE_T count = sizeof(cases) / sizeof(cases[0]);
    NTSTATUS status;
    BOOLEAN signal;
    for (SIZE_T i = 0; i < 2 * count; ++i) {
        const SIZE_T n = i / 2;
        reset();
        CAPTURE *cap = bulk_write(9000, OBSERVED, &status);
        OK(status);
        CHECK(split_conclude(cap, args[0], 0, cases[n].Status, cases[n].Information, TRUE, i & 1, TRUE, &signal) ==
              cases[n].Status);
        CHECK(block_is(cases[n].Status, cases[n].Seen) && signal == cases[n].Signal);
        CHECK(!captures && !captureBytes && !live && !fileReferences);
    }

    /* Only the file that it was captured for may have the data. */
    reset();
    CAPTURE *cap = bulk_write(9000, OBSERVED, &status);
    OK(status);
    CHECK(split_bound(cap, &files[0]) && !split_bound(cap, &files[1]) && !split_bound(cap, NULL));
    CHECK(!split_detach(cap)); /* Nor does it outlive its service. */
    split_discard(cap); /* As io_free does when io_reference refuses. */
    CHECK(untouched(BLOCK) && !fileReferences);
    cap = call(9000, at(0, 0), 8, CAP_IN);
    CHECK(split_bound(cap, &files[0]) && split_bound(cap, &files[1]));
    split_discard(cap);

    /* The thread exits, or was unwound and calls again. */
    reset();
    bulk_write(9000, OBSERVED, &status);
    OK(status);
    split_abandon(&threads[0]);
    CHECK(!captureBytes && !live && !fileReferences);
    bulk_write(8000, OBSERVED, &status);
    OK(status);
    cap = bulk_write(9000, OBSERVED, &status);
    OK(status);
    CHECK(captures == cap && !cap->Next && fileReferences == 1);
    split_discard(cap);

    /* One of the buffers cannot be allocated, or the source cannot be read. */
    for (long n = 1; n < 5; ++n) {
        reset();
        if (n < 4) failAt = n;
        else unmap(PAGES / 2, 1);
        cap = bulk_write(9000, OBSERVED, &status);
        CHECK(status == (n < 4 ? STATUS_INSUFFICIENT_RESOURCES : STATUS_ACCESS_VIOLATION));
        split_discard(cap);
        CHECK(untouched(BLOCK));
    }
}

/* ---- Bulk reads */

#define SINK SOURCE /* Where the data goes: the same large region. */
static UCHAR window[FSCTL_BULK_READ_MOST]; /* The volume's own bytes. */

/* As base_read_write captures one: args[0] to args[2] are the status block, the data
 * and the offset. It is sealed if *status is STATUS_SUCCESS. */
static CAPTURE *bulk_read(SIZE_T bytes, NTSTATUS *status)
{
    CAPTURE *cap = begin(9000);
    ++fileReferences;
    split_bulk(cap, &files[0]);
    args[0] = BLOCK;
    args[1] = SINK;
    args[2] = START;
    *status = split_buffer(cap, &args[0], sizeof(IO_STATUS_BLOCK), CAP_IN | CAP_OUT | CAP_ALWAYS);
    if (*status == STATUS_SUCCESS) *status = split_borrow(cap, &args[1], bytes);
    if (*status == STATUS_SUCCESS) *status = split_buffer(cap, &args[2], sizeof(LONGLONG), CAP_IN | CAP_OPTIONAL);
    if (*status == STATUS_SUCCESS) split_seal(cap);
    return cap;
}

/* In place of RbtCowReadBulk and RbtImageWindow: how the volume answers. */
typedef struct {
    NTSTATUS Status;      /* If this is an error, nothing is lent. */
    const UCHAR *Bytes;
    ULONG Count;
    BOOLEAN Silent;       /* Nothing is lent, whatever Status is. */
    BOOLEAN Twice;        /* It lends once more, which must be refused. */
    int Foreign;          /* It lends on another thread (1) or in another process (2). */
    NTSTATUS After;       /* An error that it has after lending. */
    VOID (*Wait)(VOID);   /* What other threads do while it reads. */
    ULONG Evictions;      /* The victim's page leaves this many times before it lends. */
    ULONG Calls;          /* Counted here. */
} ANSWER;
static SIZE_T evicted;

static NTSTATUS answer(PVOID context, CAPTURE_LOAN *loan)
{
    ANSWER *a = context;
    ++a->Calls;
    if (a->Wait) {
        ++switches;
        a->Wait();
    }
    if (a->Evictions) {
        --a->Evictions;
        absent[evicted] = TRUE;
    }
    if (a->Silent || a->Status != STATUS_SUCCESS) return a->Status;
    if (a->Foreign == 1) thread = &threads[1];
    if (a->Foreign == 2) process = &processes[1];
    const NTSTATUS status = split_lend(loan, a->Bytes, a->Count);
    thread = &threads[0];
    process = &processes[0];
    if (a->Twice) CHECK(split_lend(loan, a->Bytes + 1, a->Count) == STATUS_DRIVER_INTERNAL_ERROR);
    return a->After ? a->After : status;
}

/* The client has the first `count` bytes of the window, and nothing after them. */
static BOOLEAN sunk(SIZE_T count, SIZE_T bytes)
{
    const UCHAR *sink = ptr(SINK);
    for (SIZE_T i = 0; i < bytes + PAGE_SIZE; ++i)
        if (sink[i] != (i < count ? window[i] : 0x11)) return FALSE;
    return TRUE;
}

/* The whole read: capture, read, publish and end. */
static NTSTATUS bulk_run(SIZE_T bytes, ANSWER *a, ULONG *moved)
{
    NTSTATUS status;
    CAPTURE *cap = bulk_read(bytes, &status);
    OK(status);
    *moved = ~0u;
    status = split_read(cap, args[0], answer, a, moved);
    CHECK(!captures && !captureBytes && !live && !fileReferences);
    return status;
}

static VOID test_bulk_read_admission(VOID)
{
    const struct {
        ULONG Service, Length;
        BOOLEAN Source, Synchronous;
        ACCESS_MASK Granted;
        BOOLEAN Bulk;
    } cases[] = {
        { SERVICE_ReadFile, OBSERVED, TRUE, TRUE, FILE_READ_DATA, TRUE },
        { SERVICE_ReadFile, OBSERVED, TRUE, TRUE, FILE_GENERIC_READ, TRUE },
        { SERVICE_ReadFile, FSCTL_BULK_WRITE + 1, TRUE, TRUE, FILE_READ_DATA, TRUE },
        { SERVICE_ReadFile, FSCTL_BULK_READ_MOST, TRUE, TRUE, FILE_READ_DATA, TRUE },
        { SERVICE_ReadFile, FSCTL_BULK_READ_MOST + 1, TRUE, TRUE, FILE_READ_DATA, FALSE },
        { SERVICE_ReadFile, ~0u, TRUE, TRUE, FILE_READ_DATA, FALSE },
        { SERVICE_ReadFile, FSCTL_BULK_WRITE, TRUE, TRUE, FILE_READ_DATA, FALSE },
        { SERVICE_ReadFile, 0, TRUE, TRUE, FILE_READ_DATA, FALSE },
        { SERVICE_ReadFile, OBSERVED, FALSE, TRUE, FILE_ALL_ACCESS, FALSE }, /* Another device. */
        { SERVICE_ReadFile, OBSERVED, TRUE, FALSE, FILE_ALL_ACCESS, FALSE }, /* Asynchronous. */
        { SERVICE_ReadFile, OBSERVED, TRUE, TRUE, FILE_ALL_ACCESS & ~FILE_READ_DATA, FALSE },
        { SERVICE_ReadFile, OBSERVED, TRUE, TRUE, 0, FALSE },
        { SERVICE_WriteFile, OBSERVED, TRUE, TRUE, FILE_ALL_ACCESS, FALSE },
        { SERVICE_FsControlFile, OBSERVED, TRUE, TRUE, FILE_ALL_ACCESS, FALSE },
    };
    for (SIZE_T i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        const ULONG64 a[10] = { [6] = cases[i].Length };
        CHECK(fsctl_bulk_read(cases[i].Service, a, cases[i].Source, cases[i].Synchronous, cases[i].Granted) ==
              cases[i].Bulk);
    }
}

/* No memory is taken for the data, however much is asked for, and only what there is
 * gets written. */
static VOID test_bulk_read_lengths(VOID)
{
    const SIZE_T lengths[] = { FSCTL_BULK_WRITE + 1, CAPTURE_LIMIT, OBSERVED, FSCTL_BULK_READ_MOST };
    NTSTATUS status;
    ULONG moved;
    for (SIZE_T i = 0; i < 4 * sizeof(lengths) / sizeof(lengths[0]); ++i) {
        const SIZE_T bytes = lengths[i / 4];
        const SIZE_T counts[] = { 1, PAGE_SIZE + 7, bytes - 1, bytes };
        const ULONG count = (ULONG)counts[i % 4];
        reset();
        *(LONGLONG *)ptr(START) = 12345;
        CAPTURE *cap = bulk_read(bytes, &status);
        OK(status);
        /* The call and three headers. The service gets no address for the data. */
        CHECK(live == 4 && captureBytes == BULK_OVERHEAD && !captureNonPaged && !args[1]);
        CHECK(*(const LONGLONG *)ptr(args[2]) == 12345 && fileReferences == 1);
        ANSWER a = { .Bytes = window, .Count = count };
        OK(split_read(cap, args[0], answer, &a, &moved));
        CHECK(moved == count && a.Calls == 1 && block_is(STATUS_SUCCESS, count) && sunk(count, bytes));
        CHECK(!captures && !captureBytes && !live && !fileReferences);
    }

    /* Nothing is left for other calls to take: the budget is not charged. */
    reset();
    thread = &threads[1];
    CAPTURE *first = call(9000, SOURCE, CAPTURE_LIMIT - PAGE_SIZE, CAP_IN);
    CAPTURE *second = call(8000, SOURCE, CAPTURE_LIMIT - PAGE_SIZE, CAP_IN);
    thread = &threads[0];
    CAPTURE *cap = bulk_read(FSCTL_BULK_READ_MOST, &status);
    OK(status);
    split_discard(first);
    split_discard(second);
    split_discard(cap); /* As io_free does when io_reference refuses. */
    CHECK(sunk(0, FSCTL_BULK_READ_MOST) && untouched(BLOCK));
}

/* A read that fails, or a volume that breaks its contract, changes no data. */
static VOID test_bulk_read_failures(VOID)
{
    const NTSTATUS broken = STATUS_DRIVER_INTERNAL_ERROR;
    const struct { ANSWER Answer; NTSTATUS Seen; } cases[] = {
        { { .Status = STATUS_END_OF_FILE }, STATUS_END_OF_FILE },
        { { .Status = STATUS_FILE_LOCK_CONFLICT }, STATUS_FILE_LOCK_CONFLICT },
        { { .Status = STATUS_CANCELLED }, STATUS_CANCELLED },
        { { .Status = STATUS_ACCESS_VIOLATION }, STATUS_ACCESS_VIOLATION }, /* Its own: not made anew. */
        { { .Silent = TRUE }, broken },
        { { .Status = STATUS_PENDING }, broken },
        { { .Status = STATUS_BUFFER_OVERFLOW }, broken },
        { { .Bytes = window, .Count = 0 }, broken },
        { { .Bytes = window, .Count = OBSERVED + 1 }, broken },
        { { .Bytes = window, .Count = ~0u }, broken },
        { { .Bytes = NULL, .Count = 64 }, broken },
        { { .Bytes = window, .Count = 64, .Foreign = 1 }, broken },
        { { .Bytes = window, .Count = 64, .Foreign = 2 }, broken },
    };
    ULONG moved;
    for (SIZE_T i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        reset();
        ANSWER a = cases[i].Answer;
        CHECK(bulk_run(OBSERVED, &a, &moved) == cases[i].Seen);
        CHECK(!moved && a.Calls == 1 && block_is(cases[i].Seen, 0) && sunk(0, OBSERVED));
    }

    /* Once published, a read has succeeded. It is published once. */
    const ANSWER late[] = {
        { .Bytes = window, .Count = 5000, .After = STATUS_CANCELLED },
        { .Bytes = window, .Count = 5000, .Twice = TRUE },
    };
    for (int i = 0; i < 2; ++i) {
        reset();
        ANSWER a = late[i];
        OK(bulk_run(OBSERVED, &a, &moved));
        CHECK(moved == 5000 && a.Calls == 1 && block_is(STATUS_SUCCESS, 5000) && sunk(5000, OBSERVED));
    }
}

/* Another thread frees the victim's page. It is mapped again at once, so that only
 * the record of it can tell. */
static VOID withdraw(VOID)
{
    PVOID self = thread;
    thread = &threads[1];
    CAPTURE *revoker = begin(5000);
    split_revoke(revoker, at(victim, 0), PAGE_SIZE, TRUE);
    split_seal(revoker);
    split_finish(revoker, 0, FALSE);
    thread = self;
}
static VOID withdraw_foreign(VOID)
{
    process = &processes[1];
    withdraw();
    process = &processes[0];
}

static VOID test_bulk_read_withdrawal(VOID)
{
    const ULONG count = 3 * PAGE_SIZE;
    const SIZE_T last = 8 + (OBSERVED - 1) / PAGE_SIZE;
    const struct { VOID (*Wait)(VOID); SIZE_T Victim; BOOLEAN Delivered; } cases[] = {
        { withdraw, 8, FALSE }, { withdraw, 10, FALSE },
        { withdraw, last, FALSE },     /* Past the data, but part of the destination. */
        { withdraw, last + 1, TRUE },  /* Next to it. */
        { withdraw_foreign, 8, TRUE },
        { protect_from_sibling, 8, FALSE }, { protect_from_sibling, 10, FALSE },
        { protect_from_sibling, 11, TRUE }, /* Nothing is written there. */
        { revoke_from_sibling, 8, FALSE },
        { withdraw, 2, FALSE }, { protect_from_sibling, 2, FALSE }, { revoke_from_sibling, 2, FALSE },
    };
    ULONG moved;
    for (SIZE_T i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        reset();
        victim = cases[i].Victim;
        ANSWER a = { .Bytes = window, .Count = count, .Wait = cases[i].Wait };
        const NTSTATUS status = bulk_run(OBSERVED, &a, &moved);
        CHECK(a.Calls == 1);
        if (cases[i].Delivered) {
            CHECK(status == STATUS_SUCCESS && moved == count);
            CHECK(block_is(STATUS_SUCCESS, count) && sunk(count, OBSERVED));
        } else {
            CHECK(status == STATUS_ACCESS_VIOLATION && !moved && sunk(0, OBSERVED));
            if (victim == 2) CHECK(untouched(BLOCK) && untouched(at(2, 8))); /* Nowhere to say so. */
            else CHECK(block_is(STATUS_ACCESS_VIOLATION, 0));
        }
    }

    /* Withdrawn before the read is sent: the volume is not asked. */
    for (int late = 0; late < 2; ++late) {
        reset();
        NTSTATUS status;
        CAPTURE *cap = bulk_read(OBSERVED, &status);
        OK(status);
        victim = 9;
        if (late) {
            admitDelay = 1; /* While the destinations are being checked. */
            onAdmit = withdraw;
        } else withdraw();
        ANSWER a = { .Bytes = window, .Count = count };
        CHECK(split_read(cap, args[0], answer, &a, &moved) == STATUS_ACCESS_VIOLATION);
        CHECK(!a.Calls && !moved && sunk(0, OBSERVED) && block_is(STATUS_ACCESS_VIOLATION, 0));
    }
}

/* split_lend takes no page fault. A page that has left is brought back outside the
 * volume, and the read is made anew, but not forever. */
static VOID test_bulk_read_residency(VOID)
{
    const SIZE_T pages[] = { 8, 10, 2 }; /* The last one has the status block. */
    ULONG moved;
    for (int i = 0; i < 6; ++i) {
        const BOOLEAN forever = i & 1;
        reset();
        evicted = pages[i / 2];
        ANSWER a = { .Bytes = window, .Count = 3 * PAGE_SIZE, .Evictions = forever ? ~0u : 2 };
        const NTSTATUS status = bulk_run(OBSERVED, &a, &moved);
        if (forever) {
            CHECK(status == STATUS_ACCESS_VIOLATION && !moved && a.Calls == CAPTURE_ATTEMPTS);
            CHECK(sunk(0, OBSERVED) && block_is(STATUS_ACCESS_VIOLATION, 0));
        } else {
            CHECK(status == STATUS_SUCCESS && moved == 3 * PAGE_SIZE && a.Calls == 3);
            CHECK(sunk(3 * PAGE_SIZE, OBSERVED) && block_is(STATUS_SUCCESS, 3 * PAGE_SIZE));
        }
    }

    /* A page that gets no data may stay away. */
    reset();
    evicted = 11;
    ANSWER a = { .Bytes = window, .Count = 3 * PAGE_SIZE, .Evictions = 1 };
    OK(bulk_run(OBSERVED, &a, &moved));
    CHECK(a.Calls == 1 && absent[11] && sunk(3 * PAGE_SIZE, OBSERVED));
}

/* What split_borrow refuses, and what a borrowed destination cannot be used for. */
static VOID test_bulk_read_capture(VOID)
{
    NTSTATUS status;
    reset();
    CAPTURE *cap = begin(9000);
    args[0] = SINK;
    CHECK(split_borrow(cap, &args[0], OBSERVED) == STATUS_INVALID_PARAMETER); /* No file. */
    ++fileReferences;
    split_bulk(cap, &files[0]);
    CHECK(split_borrow(cap, &args[0], 0) == STATUS_INVALID_PARAMETER);
    args[0] = 0;
    CHECK(split_borrow(cap, &args[0], OBSERVED) == STATUS_ACCESS_VIOLATION);
    args[0] = ~0ULL - 3;
    CHECK(split_borrow(cap, &args[0], OBSERVED) == STATUS_ACCESS_VIOLATION);
    args[0] = SINK + 16;
    OK(split_buffer(cap, &args[0], sizeof(IO_STATUS_BLOCK), CAP_IN | CAP_OUT | CAP_ALWAYS));
    args[1] = SINK;
    CHECK(split_borrow(cap, &args[1], OBSERVED) == STATUS_INVALID_PARAMETER); /* Holds the block. */
    split_discard(cap);

    /* A page that is read-only or free, and a call that is about to free one. */
    for (int i = 0; i < 3; ++i) {
        reset();
        CAPTURE *revoker = NULL;
        if (i == 0) readOnly[100] = TRUE;
        if (i == 1) unmap(100, 1);
        if (i == 2) {
            thread = &threads[1];
            revoker = begin(5000);
            split_revoke(revoker, at(100, 0), PAGE_SIZE, TRUE);
            split_seal(revoker);
            thread = &threads[0];
        }
        cap = bulk_read(OBSERVED, &status);
        CHECK(status == STATUS_ACCESS_VIOLATION && args[1] == SINK);
        split_discard(cap);
        split_discard(revoker);
        CHECK(untouched(BLOCK) && untouched(SINK));
    }

    /* The block, the destination's header and the offset can each fail. */
    for (long n = 1; n < 4; ++n) {
        reset();
        failAt = n;
        cap = bulk_read(OBSERVED, &status);
        CHECK(status == STATUS_INSUFFICIENT_RESOURCES);
        split_discard(cap);
    }

    /* The offset may lie in the destination. It is a snapshot. */
    reset();
    cap = begin(9000);
    ++fileReferences;
    split_bulk(cap, &files[0]);
    args[0] = args[1] = SINK;
    OK(split_borrow(cap, &args[0], OBSERVED));
    CHECK(split_borrow(cap, &args[1], OBSERVED) == STATUS_INVALID_PARAMETER);
    CHECK(split_buffer(cap, &args[1], OBSERVED, CAP_IN) == STATUS_INVALID_PARAMETER);
    CHECK(split_buffer(cap, &args[1], sizeof(LONGLONG), CAP_OUT) == STATUS_INVALID_PARAMETER);
    OK(split_buffer(cap, &args[1], sizeof(LONGLONG), CAP_IN));
    CHECK(*(const ULONG64 *)ptr(args[1]) == UNTOUCHED);
    /* It has no private bytes, not even next to its header. */
    CHECK(!split_owner(cap, split_private(cap->Borrowed), 1));
    CHECK(split_relocate(cap, split_private(cap->Borrowed)) == split_private(cap->Borrowed));
    split_seal(cap);
    CHECK(split_bound(cap, &files[0]) && !split_bound(cap, &files[1]) && !split_detach(cap));
    split_discard(cap);

    /* Without split_lend, no way to end the call writes to the destination. */
    for (int i = 0; i < 2; ++i) {
        reset();
        cap = bulk_read(OBSERVED, &status);
        OK(status);
        if (i) OK(split_complete(cap, args[0], 0, STATUS_SUCCESS, 7, TRUE));
        else CHECK(split_finish(cap, 0, FALSE) == 0);
        CHECK(sunk(0, OBSERVED));
    }
}

/* ---- Rights come before memory */

/* A read or write on a synchronous file, decided in the order of policy_transfer,
 * base_bulk and base_read_write. Null if it was denied before there was a capture. */
static CAPTURE *transfer(BOOLEAN read, ULONG bytes, BOOLEAN cow, ACCESS_MASK granted, NTSTATUS *status)
{
    const ULONG service = read ? SERVICE_ReadFile : SERVICE_WriteFile;
    const ULONG64 a[10] = { [6] = bytes };
    *status = fsctl_grant(service, a, cow, granted);
    if (*status != STATUS_SUCCESS) return NULL;
    if (read && fsctl_bulk_read(service, a, cow, TRUE, granted)) return bulk_read(bytes, status);
    if (!read && fsctl_bulk(service, a, cow, TRUE, granted)) return bulk_write(9000, bytes, status);
    CAPTURE *cap = begin(9000);
    args[0] = BLOCK;
    args[1] = SOURCE;
    *status = split_buffer(cap, &args[0], sizeof(IO_STATUS_BLOCK), CAP_IN | CAP_OUT | CAP_ALWAYS);
    if (*status == STATUS_SUCCESS) *status = split_buffer(cap, &args[1], bytes, read ? CAP_IN | CAP_OUT : CAP_IN);
    return cap;
}

static VOID test_transfer_grants(VOID)
{
    const ACCESS_MASK both = FILE_WRITE_DATA | FILE_APPEND_DATA;
    const ACCESS_MASK lacking[2][3] = {
        { 0, FILE_GENERIC_READ, FILE_ALL_ACCESS & ~both },
        { 0, both, FILE_ALL_ACCESS & ~FILE_READ_DATA },
    };
    /* With the right, is there room for it alone, and next to other calls that have
     * taken nearly the whole budget? Indexed by write or read. Foreign: is there room
     * for it alone on another device, where it is an ordinary call either way? */
    const struct { ULONG Length; BOOLEAN Alone[2], Crowded[2], Foreign; } cases[] = {
        { 0, { TRUE, TRUE }, { TRUE, TRUE }, TRUE },
        { 64, { TRUE, TRUE }, { TRUE, TRUE }, TRUE },
        { FSCTL_BULK_WRITE - 1, { TRUE, TRUE }, { FALSE, FALSE }, TRUE },
        { FSCTL_BULK_WRITE, { TRUE, TRUE }, { FALSE, FALSE }, TRUE },
        /* A bulk read takes no memory. An ordinary call still fits: CAPTURE_LIMIT is a page more. */
        { FSCTL_BULK_WRITE + 1, { TRUE, TRUE }, { FALSE, TRUE }, TRUE },
        { 0x100000, { TRUE, TRUE }, { FALSE, TRUE }, FALSE },
        { 0x200000, { FALSE, TRUE }, { FALSE, TRUE }, FALSE },
        { 0x200001, { FALSE, FALSE }, { FALSE, FALSE }, FALSE },
        { ~0u, { FALSE, FALSE }, { FALSE, FALSE }, FALSE },
    };
    NTSTATUS status;
    for (SIZE_T i = 0; i < 4 * sizeof(cases) / sizeof(cases[0]); ++i) {
        const ULONG length = cases[i / 4].Length;
        const int read = i & 1, crowded = !!(i & 2);
        CAPTURE *first = NULL, *second = NULL;
        reset();
        if (crowded) {
            thread = &threads[1];
            first = call(9000, SOURCE, CAPTURE_LIMIT - PAGE_SIZE, CAP_IN);
            second = call(8000, SOURCE, CAPTURE_LIMIT - PAGE_SIZE, CAP_IN);
            thread = &threads[0];
        }

        /* Denied, however long it is and however little memory is left. */
        const SIZE_T bytes = captureBytes;
        const long blocks = live;
        for (int j = 0; j < 3; ++j) {
            CHECK(!transfer(read, length, TRUE, lacking[read][j], &status) && status == STATUS_ACCESS_DENIED);
            CHECK(captures == second && captureBytes == bytes && live == blocks && !fileReferences);
        }
        for (SIZE_T j = 0; j < sizeof(client); ++j) CHECK(client[j] == 0x11);

        /* With the right, only memory can be short. */
        CAPTURE *cap = transfer(read, length, TRUE, read ? FILE_READ_DATA : FILE_WRITE_DATA, &status);
        const BOOLEAN fits = crowded ? cases[i / 4].Crowded[read] : cases[i / 4].Alone[read];
        CHECK(cap && status == (fits ? STATUS_SUCCESS : STATUS_INSUFFICIENT_RESOURCES));
        split_discard(cap);
        CHECK(captureBytes == bytes && live == blocks && !fileReferences);
        split_discard(second);
        split_discard(first);

        /* Another device judges its own handles, and its transfers are never bulk ones. */
        const ACCESS_MASK rights[] = { 0, FILE_ALL_ACCESS };
        for (int j = 0; j < 2; ++j) {
            cap = transfer(read, length, FALSE, rights[j], &status);
            CHECK(cap && !cap->File && !cap->Borrowed);
            CHECK(status == (cases[i / 4].Foreign ? STATUS_SUCCESS : STATUS_INSUFFICIENT_RESOURCES));
            split_discard(cap);
        }
    }

    /* Either right to write is enough. Other services are judged elsewhere. */
    const ULONG64 a[10] = { [6] = 0x100000 };
    OK(fsctl_grant(SERVICE_WriteFile, a, TRUE, FILE_APPEND_DATA));
    OK(fsctl_grant(SERVICE_DeviceIoControlFile, a, TRUE, 0));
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

/* Where io_reference has a transfer start, or refuses it before the driver. */
static VOID test_transfers(VOID)
{
    const ACCESS_MASK append = FILE_APPEND_DATA, both = FILE_WRITE_DATA | FILE_APPEND_DATA;
    const struct {
        BOOLEAN Write, Given;
        LONGLONG At;
        ULONG Length, Sector;
        ACCESS_MASK Granted;
        NTSTATUS Status;
        LONGLONG Offset;
        BOOLEAN Position;
    } cases[] = {
        { FALSE, TRUE, 0, 64, 0, FILE_READ_DATA, 0, 0, FALSE },
        { FALSE, TRUE, MAXLONGLONG, 64, 0, FILE_READ_DATA, 0, MAXLONGLONG, FALSE }, /* The driver judges this. */
        { FALSE, FALSE, 0, 64, 0, FILE_READ_DATA, 0, 0, TRUE },
        { FALSE, TRUE, -2, 64, 0, FILE_READ_DATA, 0, -2, TRUE },
        { FALSE, TRUE, -1, 64, 0, FILE_READ_DATA, STATUS_INVALID_PARAMETER, 0, FALSE },
        { FALSE, TRUE, -3, 64, 0, FILE_READ_DATA, STATUS_INVALID_PARAMETER, 0, FALSE },
        { TRUE, TRUE, 5, 64, 0, both, 0, 5, FALSE },
        { TRUE, TRUE, -1, 64, 0, FILE_WRITE_DATA, 0, -1, FALSE },
        { TRUE, TRUE, -2, 64, 0, FILE_WRITE_DATA, 0, -2, TRUE },
        { TRUE, TRUE, -3, 64, 0, both, STATUS_INVALID_PARAMETER, 0, FALSE },
        { TRUE, FALSE, 0, 64, 0, both, 0, 0, TRUE },
        /* Only the right to append. */
        { TRUE, TRUE, 5, 64, 0, append, 0, -1, FALSE },
        { TRUE, TRUE, -2, 64, 0, append, 0, -1, FALSE },
        { TRUE, FALSE, 0, 64, 0, append, 0, -1, TRUE },
        { FALSE, TRUE, 5, 64, 0, FILE_READ_DATA | FILE_APPEND_DATA, 0, 5, FALSE },
        /* Without buffering. */
        { FALSE, TRUE, 512, 1024, 512, FILE_READ_DATA, 0, 512, FALSE },
        { FALSE, TRUE, 512, 100, 512, FILE_READ_DATA, STATUS_INVALID_PARAMETER, 0, FALSE },
        { FALSE, TRUE, 100, 512, 512, FILE_READ_DATA, STATUS_INVALID_PARAMETER, 0, FALSE },
        { FALSE, TRUE, -2, 512, 512, FILE_READ_DATA, STATUS_INVALID_PARAMETER, 0, FALSE },
        { FALSE, FALSE, 0, 512, 512, FILE_READ_DATA, 0, 0, TRUE },
        { TRUE, TRUE, -1, 512, 512, both, 0, -1, FALSE },
        { TRUE, TRUE, -2, 512, 512, both, 0, -2, TRUE },
        { TRUE, TRUE, 100, 512, 512, both, STATUS_INVALID_PARAMETER, 0, FALSE },
        /* The same rules for a bulk read, */
        { FALSE, TRUE, 5, OBSERVED, 0, FILE_READ_DATA, 0, 5, FALSE },
        { FALSE, TRUE, -2, OBSERVED, 0, FILE_READ_DATA, 0, -2, TRUE },
        { FALSE, FALSE, 0, OBSERVED, 0, FILE_READ_DATA, 0, 0, TRUE },
        { FALSE, TRUE, -1, OBSERVED, 0, FILE_READ_DATA, STATUS_INVALID_PARAMETER, 0, FALSE },
        { FALSE, TRUE, 512, OBSERVED + 1, 512, FILE_READ_DATA, STATUS_INVALID_PARAMETER, 0, FALSE },
        /* and for a bulk write. */
        { TRUE, TRUE, 5, OBSERVED, 0, both, 0, 5, FALSE },
        { TRUE, TRUE, -1, OBSERVED, 0, both, 0, -1, FALSE },
        { TRUE, TRUE, -2, OBSERVED, 0, both, 0, -2, TRUE },
        { TRUE, FALSE, 0, OBSERVED, 0, both, 0, 0, TRUE },
        { TRUE, FALSE, 0, OBSERVED, 0, append, 0, -1, TRUE },
        { TRUE, TRUE, 512, OBSERVED, 512, both, 0, 512, FALSE },
        { TRUE, TRUE, 512, OBSERVED + 1, 512, both, STATUS_INVALID_PARAMETER, 0, FALSE },
    };
    for (SIZE_T i = 0; i < sizeof(cases) / sizeof(cases[0]); ++i) {
        LONGLONG offset;
        BOOLEAN position;
        CHECK(fsctl_transfer(cases[i].Write, cases[i].Given ? &cases[i].At : NULL, cases[i].Length, cases[i].Sector,
                             cases[i].Granted, &offset, &position) == cases[i].Status);
        if (cases[i].Status == STATUS_SUCCESS) CHECK(offset == cases[i].Offset && position == cases[i].Position);
    }
}

/* The decision that policy_io_file and io_reference both leave to fsctl_admit. */
static VOID test_grants(VOID)
{
    const ACCESS_MASK write = FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES;
    const struct {
        ULONG Service, Code, In, Out;
        ACCESS_MASK Any;  /* The rights of which one is enough, or zero. */
        BOOLEAN ReadOnly; /* Will a handle opened for reading do? */
    } calls[] = {
        { SERVICE_ReadFile, 0, 0, 0, FILE_READ_DATA, TRUE },
        { SERVICE_WriteFile, 0, 0, 0, FILE_WRITE_DATA | FILE_APPEND_DATA, FALSE },
        { SERVICE_LockFile, 0, 0, 0, FILE_READ_DATA | FILE_WRITE_DATA, TRUE },
        { SERVICE_UnlockFile, 0, 0, 0, FILE_READ_DATA | FILE_WRITE_DATA, TRUE },
        { SERVICE_NotifyChangeDirectoryFile, 0, 0, 0, FILE_LIST_DIRECTORY, TRUE },
        { SERVICE_FsControlFile, FSCTL_SET_SPARSE, 0, 0, write, FALSE },
        { SERVICE_FsControlFile, FSCTL_SET_SPARSE, 1, 0, write, FALSE },
        { SERVICE_FsControlFile, FSCTL_SET_ZERO_DATA, 16, 0, FILE_WRITE_DATA, FALSE },
        { SERVICE_FsControlFile, FSCTL_QUERY_ALLOCATED_RANGES, 16, 64, FILE_READ_DATA, TRUE },
        { SERVICE_FsControlFile, FSCTL_SET_REPARSE_POINT, 28, 0, write, FALSE },
        { SERVICE_FsControlFile, FSCTL_DELETE_REPARSE_POINT, 8, 0, write, FALSE },
        { SERVICE_FsControlFile, FSCTL_GET_REPARSE_POINT, 0, 64, FILE_READ_ATTRIBUTES, TRUE },
        /* NT asks for no right to an oplock or to cancel, only for the file. */
        { SERVICE_FsControlFile, FSCTL_REQUEST_OPLOCK_LEVEL_1, 0, 0, 0, TRUE },
        { SERVICE_FsControlFile, FSCTL_REQUEST_OPLOCK_LEVEL_2, 0, 0, 0, TRUE },
        { SERVICE_FsControlFile, FSCTL_REQUEST_BATCH_OPLOCK, 0, 0, 0, TRUE },
        { SERVICE_FsControlFile, FSCTL_REQUEST_FILTER_OPLOCK, 0, 0, 0, TRUE },
        { SERVICE_FsControlFile, FSCTL_OPLOCK_BREAK_ACKNOWLEDGE, 0, 0, 0, TRUE },
        { SERVICE_FsControlFile, FSCTL_OPLOCK_BREAK_ACK_NO_2, 0, 0, 0, TRUE },
        { SERVICE_FsControlFile, FSCTL_OPBATCH_ACK_CLOSE_PENDING, 0, 0, 0, TRUE },
        { SERVICE_CancelIoFile, 0, 0, 0, 0, TRUE },
    };
    for (SIZE_T i = 0; i < sizeof(calls) / sizeof(calls[0]); ++i) {
        const ULONG service = calls[i].Service;
        const ACCESS_MASK any = calls[i].Any;
        const NTSTATUS lacking = any ? STATUS_ACCESS_DENIED : STATUS_SUCCESS;
        const ULONG64 a[10] = { [5] = calls[i].Code, [7] = calls[i].In, [9] = calls[i].Out };

        /* No right makes up for a file that is not on a CowFs volume. */
        CHECK(fsctl_admit(service, a, FALSE, 0) == STATUS_ACCESS_DENIED);
        CHECK(fsctl_admit(service, a, FALSE, FILE_ALL_ACCESS) == STATUS_ACCESS_DENIED);
        CHECK(fsctl_admit(service, a, FALSE, ~0u) == STATUS_ACCESS_DENIED);

        OK(fsctl_admit(service, a, TRUE, FILE_ALL_ACCESS));
        CHECK(fsctl_admit(service, a, TRUE, FILE_GENERIC_READ) ==
              (calls[i].ReadOnly ? STATUS_SUCCESS : STATUS_ACCESS_DENIED));
        /* No rights, every right but the ones that count, and each right alone. */
        CHECK(fsctl_admit(service, a, TRUE, 0) == lacking);
        CHECK(fsctl_admit(service, a, TRUE, ~any) == lacking);
        for (ULONG bit = 0; bit < 32; ++bit)
            CHECK(fsctl_admit(service, a, TRUE, 1u << bit) == (any & (1u << bit) ? STATUS_SUCCESS : lacking));
    }

    /* The volume and the rights are judged before the numbers. */
    const ULONG64 wrong[10] = { [5] = FSCTL_SET_ZERO_DATA, [7] = 15 };
    CHECK(fsctl_admit(SERVICE_FsControlFile, wrong, FALSE, FILE_ALL_ACCESS) == STATUS_ACCESS_DENIED);
    CHECK(fsctl_admit(SERVICE_FsControlFile, wrong, TRUE, FILE_GENERIC_READ) == STATUS_ACCESS_DENIED);
    CHECK(fsctl_admit(SERVICE_FsControlFile, wrong, TRUE, FILE_ALL_ACCESS) == STATUS_INVALID_PARAMETER);

    /* Full rights admit no other code and no other service. */
    const ULONG64 other[10] = { [5] = 0x90018 }; /* FSCTL_LOCK_VOLUME */
    CHECK(fsctl_admit(SERVICE_FsControlFile, other, FALSE, FILE_ALL_ACCESS) == STATUS_ACCESS_DENIED);
    CHECK(fsctl_admit(SERVICE_FsControlFile, other, TRUE, FILE_ALL_ACCESS) == STATUS_INVALID_DEVICE_REQUEST);
    CHECK(fsctl_admit(SERVICE_DeviceIoControlFile, other, TRUE, FILE_ALL_ACCESS) == STATUS_ACCESS_DENIED);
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
    test_failed_requests();
    test_detached_limits();
    test_bulk_lengths();
    test_bulk_competition();
    test_bulk_refusals();
    test_bulk_results();
    for (SIZE_T i = 0; i < sizeof(window); ++i) window[i] = (UCHAR)(pattern(i) | 0x80); /* Never 0x11. */
    test_bulk_read_admission();
    test_bulk_read_lengths();
    test_bulk_read_failures();
    test_bulk_read_withdrawal();
    test_bulk_read_residency();
    test_bulk_read_capture();
    test_transfer_grants();
    test_controls();
    test_reparse();
    test_transfers();
    test_grants();
    reset();
    puts("capture_test: ok");
    return 0;
}
