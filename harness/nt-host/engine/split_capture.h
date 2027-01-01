/* Private copies of what an isolated client's service call points to.
 *
 * A service reads its arguments again after it blocks, yields or calls back, and
 * the client's other threads run meanwhile. So the genuine service gets pointers
 * to executive pool instead. Inputs are copied before it starts. Outputs are
 * checked again and copied out after it returns, all of them or none.
 *
 * A schema calls split_buffer or split_unicode for each pointer, parents before
 * children: a slot may lie inside a buffer that was captured with CAP_IN.
 *
 * What to know when writing a schema:
 *  - An output is published if the call succeeded, or always with CAP_ALWAYS.
 *    An NT service fails with an error status; a warning such as
 *    STATUS_BUFFER_OVERFLOW publishes. A win32k service fails by returning zero.
 *    One for which zero is a good result (an NTSTATUS, or NtUserGetMessage with
 *    WM_QUIT) needs CAP_ALWAYS.
 *  - The whole buffer is published. CAP_OUT alone zeroes what the service leaves
 *    unwritten; CAP_IN | CAP_OUT keeps the client's bytes there.
 *  - Outputs may coincide exactly, but not otherwise overlap each other.
 *  - Only known pointer fields are turned back into the client's addresses: each
 *    slot that split_buffer redirected, and each field that the service itself
 *    points into an output, which the schema must declare with split_pointer or
 *    split_table. Everything else is published as it is, whatever its value.
 *
 * The includer has one cooperative processor and provides GUEST, admit and the
 * two functions declared below. All of this runs on the calling thread at
 * PASSIVE_LEVEL, but a detached call ends in a special kernel APC of that thread,
 * at APC_LEVEL. Only admit, split_extent and the pool may yield, and no global
 * list is walked across any of them.
 *
 * A call that outlives its service is detached (split_detach). It keeps its
 * buffers and stays in the list, so whatever takes client memory away still
 * revokes its destinations, but no thread's entry or exit will find and free it.
 * Whoever completes the request ends it with split_complete. */
#pragma once

#define CAP_IN       1u
#define CAP_OUT      2u
#define CAP_OPTIONAL 4u /* A null pointer stays null. */
#define CAP_ALWAYS   8u /* Publish even if the service fails. */
#define CAP_ZTERM   16u /* Append a zeroed WCHAR terminator past an input copy. */

/* The paged pool is 4 MB for the whole executive. */
#define CAPTURE_LIMIT    ((SIZE_T)1 << 20) /* One call, unless it is a bulk write (split_bulk). */
#define CAPTURE_BUDGET   ((SIZE_T)2 << 20) /* All calls, bulk writes and buffer headers included. */
#define CAPTURE_BUFFERS  64u
#define CAPTURE_FIELDS   16u /* The most any schema needs is 8. */
#define CAPTURE_ATTEMPTS 16u
#define CAPTURE_TAG      'pacS'
/* For requests that a driver may hold on to. The nonpaged pool has 4 MB too. */
#define CAPTURE_NONPAGED ((SIZE_T)1 << 20) /* All of them. */
#define DETACHED_BYTES   ((SIZE_T)1 << 19) /* Those of one process that are detached. */
#define DETACHED_CALLS   64u

/* The client region (VAD) that holds va, as [*start, *end). */
static BOOLEAN split_extent(ULONG64 va, ULONG64 *start, ULONG64 *end);
/* Changes whenever another thread may have run. */
static ULONG split_switches(VOID);
/* What admit asks, but of resident memory only: it takes no page fault and waits for
 * nothing. FALSE may also mean "not now". */
static BOOLEAN split_resident(GUEST *guest, ULONG64 va, SIZE_T size, BOOLEAN write);

/* The private bytes follow the header. */
typedef struct DECLSPEC_ALIGN(16) CAPTURE_BUFFER {
    struct CAPTURE_BUFFER *Next;
    ULONG64 User;
    SIZE_T Bytes;
    ULONG Flags;
    BOOLEAN Revoked; /* The client gave this destination up. */
    BOOLEAN Nested;  /* Has fields that differ from the client's: must not be read as data. */
    BOOLEAN Shared;  /* May be read as data: must not have such fields. */
} CAPTURE_BUFFER;

/* A place in a private copy that split_restore has to put right. What stood there
 * is kept in User and replaced before the service runs, so the client cannot
 * choose any value that is compared with a private address. */
typedef struct {
    enum {
        FIELD_NESTED,  /* A pointer to a buffer of its own, or null for an empty one. */
        FIELD_POINTER, /* A pointer that the service stores. */
        FIELD_TABLE,   /* A ULONG count that the service stores, of the entries at Private. */
        FIELD_LINKED   /* The same, but Private is where the pointer to them is stored. */
    } Kind;
    PVOID Slot;
    ULONG64 User;
    ULONG64 Private; /* Of a pointer: what stands in Slot if the service left it alone. */
} CAPTURE_FIELD;

/* The count that stands for "the service left it alone". */
#define CAPTURE_UNWRITTEN 0xffffffffu

/* One call in progress. It belongs to a thread and a kernel trap frame, not to
 * the thread's GUEST, which a nested call overwrites. */
typedef struct CAPTURE {
    struct CAPTURE *Next;
    GUEST *Guest;
    PVOID Thread, Process, Trap;
    ULONG Service, Count;
    ULONG Original; /* The service that the client named, if Service replaces it. */
    ULONG Slot;     /* One more than the private DC slot kept for the result, or zero. */
    ULONG64 Dc;     /* The GDI object that this call deletes, or zero. */
    /* A window's child list (split_child_list). Both pointers are to private copies. */
    ULONG64 ListParent;
    const ULONG64 *List;    /* Null if the service was given no room. */
    const ULONG *ListCount; /* Null for every other call. */
    ULONG ListCapacity;
    BOOLEAN ListGiven;      /* The client named a list, if only an empty one. */
    CAPTURE_BUFFER *FontData; /* The output that split_font_data cuts to its result, or null. */
    ULONG64 Accelerator; /* The table that this call translates with or destroys, or zero. */
    PVOID File; /* A bulk transfer's file object, with a reference, or null for every other call. */
    CAPTURE_BUFFER *Borrowed; /* A bulk read's destination (split_borrow): a header with no bytes. */
    const UCHAR *Window;      /* What goes there, during split_lend only. */
    SIZE_T Lent;              /* The bytes at Window. */
    SIZE_T Bytes;
    CAPTURE_BUFFER *Buffers;
    CAPTURE_FIELD Field[CAPTURE_FIELDS];
    ULONG Fields;
    /* While this call may take client memory away: */
    ULONG64 Start, End, Point;
    BOOLEAN Revokes, HasPoint, Self;
    BOOLEAN Sealed; /* The service may run. No more buffers. */
    BOOLEAN NonPaged; /* A driver uses the buffers. Set before the first one. */
    BOOLEAN Detached; /* The request may outlive the service. No Thread and no Trap. */
} CAPTURE;

static CAPTURE *captures; /* Every thread's, newest first. */
static SIZE_T captureBytes;
static SIZE_T captureNonPaged; /* The part of them in nonpaged pool. */

static ULONG64 split_private(const CAPTURE_BUFFER *buffer)
{
    return (ULONG64)(buffer + 1);
}

static BOOLEAN split_overlap(ULONG64 a, ULONG64 aEnd, ULONG64 b, ULONG64 bEnd)
{
    return a < bEnd && b < aEnd;
}

/* ---- Lifetime ---- */

static VOID split_discard(CAPTURE *cap)
{
    if (!cap) return;
    for (CAPTURE **link = &captures; *link; link = &(*link)->Next) {
        if (*link != cap) continue;
        *link = cap->Next;
        break;
    }
    captureBytes -= cap->Bytes;
    if (cap->NonPaged) captureNonPaged -= cap->Bytes;
    while (cap->Buffers) {
        CAPTURE_BUFFER *buffer = cap->Buffers;
        cap->Buffers = buffer->Next;
        ExFreePool(buffer);
    }
    PVOID file = cap->File;
    ExFreePool(cap);
    /* Last, as this may close the file. */
    if (file) ObDereferenceObject(file);
}

static CAPTURE *split_find(PVOID thread, PVOID trap)
{
    for (CAPTURE *cap = captures; cap; cap = cap->Next)
        if (cap->Thread == thread && cap->Trap == trap) return cap;
    return NULL;
}

/* Discard this thread's calls at or below a trap frame. Freeing memory may yield,
 * and any other call may end meanwhile, so start again after each one. */
static VOID split_unwind(PVOID thread, ULONG64 trap)
{
    CAPTURE *cap = captures;
    while (cap) {
        if (cap->Thread == thread && (ULONG64)cap->Trap <= trap) {
            split_discard(cap);
            cap = captures;
        } else cap = cap->Next;
    }
}

/* The thread is exiting: none of its calls will return. */
static VOID split_abandon(PVOID thread)
{
    split_unwind(thread, ~0ULL);
}

/* Begin a call. A kernel stack grows down, so a call of this thread at or below
 * the new trap frame was unwound without returning. */
static CAPTURE *split_open(GUEST *guest, PVOID trap, ULONG service)
{
    PVOID thread = PsGetCurrentThread();
    split_unwind(thread, (ULONG64)trap);
    CAPTURE *cap = ExAllocatePoolWithTag(PagedPool, sizeof(*cap), CAPTURE_TAG);
    if (!cap) return NULL;
    RtlZeroMemory(cap, sizeof(*cap));
    cap->Guest = guest;
    cap->Thread = thread;
    cap->Process = PsGetCurrentProcess();
    cap->Trap = trap;
    cap->Service = service;
    cap->Next = captures;
    captures = cap;
    return cap;
}

/* ---- Bulk transfers ---- */

/* Let this call exceed CAPTURE_LIMIT, though never CAPTURE_BUDGET: it is a write
 * that fsctl_bulk admits, on this file. The call takes over the caller's reference,
 * so no other file can get the same address while it lasts. Call this before the
 * first buffer. The buffers are paged, and the driver reads the data from there: a
 * second copy would be outside the budget.
 *
 * A read that fsctl_bulk_read admits is tied to its file in the same way. Its data is
 * never captured (split_borrow), so it does not need the higher limit. */
static VOID split_bulk(CAPTURE *cap, PVOID file)
{
    cap->File = file;
}

/* May this call's data go to this file, or come from it? A bulk transfer's only if it
 * was captured for this file, whatever its handle leads to by now. */
static BOOLEAN split_bound(const CAPTURE *cap, PVOID file)
{
    return !cap->File || cap->File == file;
}

/* ---- Revocation ---- */

/* This call may free, unmap or reprotect [base, base + size), or the whole
 * region that holds base if size is zero. self: its own outputs count too. The
 * last request before split_seal replaces any earlier one. */
static VOID split_revoke(CAPTURE *cap, ULONG64 base, ULONG64 size, BOOLEAN self)
{
    const ULONG64 page = PAGE_SIZE - 1;
    cap->Start = cap->End = 0;
    cap->HasPoint = FALSE;
    if (size) {
        ULONG64 end = base + size;
        cap->Start = base & ~page;
        cap->End = end < base || end > ~page ? ~0ULL : (end + page) & ~page;
    } else {
        /* If nothing is there yet, only the point matters. */
        if (!split_extent(base, &cap->Start, &cap->End)) cap->Start = cap->End = 0;
        cap->Point = base;
        cap->HasPoint = TRUE;
    }
    cap->Self = self;
    cap->Revokes = TRUE;
}

/* The capture is complete and the service is about to run. From here to the end
 * of a revoking call, no output of the process may be authorized in its range,
 * so memory mapped there again cannot revive an old destination. */
static VOID split_seal(CAPTURE *cap)
{
    cap->Sealed = TRUE;
    if (!cap->Revokes) return;
    for (CAPTURE *other = captures; other; other = other->Next) {
        if (other->Process != cap->Process || (other == cap && !cap->Self)) continue;
        for (CAPTURE_BUFFER *buffer = other->Buffers; buffer; buffer = buffer->Next)
            if ((buffer->Flags & CAP_OUT) &&
                split_overlap(buffer->User, buffer->User + buffer->Bytes, cap->Start, cap->End))
                buffer->Revoked = TRUE;
    }
}

/* Is a call in progress that may take this destination away? */
static BOOLEAN split_revoking(PVOID process, ULONG64 va, SIZE_T bytes)
{
    ULONG64 start = 0, end = ~0ULL;
    BOOLEAN point = FALSE;
    for (const CAPTURE *cap = captures; cap; cap = cap->Next)
        if (cap->Process == process && cap->Sealed && cap->HasPoint) point = TRUE;
    /* This may yield, so look at the list again from the start. */
    if (point && !split_extent(va, &start, &end)) return TRUE;
    for (const CAPTURE *cap = captures; cap; cap = cap->Next) {
        if (cap->Process != process || !cap->Sealed || !cap->Revokes) continue;
        if (split_overlap(va, va + bytes, cap->Start, cap->End)) return TRUE;
        if (cap->HasPoint && cap->Point >= start && cap->Point < end) return TRUE;
    }
    return FALSE;
}

/* ---- Capture ---- */

/* Is this address inside a private copy, with room for bytes? */
static CAPTURE_BUFFER *split_owner(const CAPTURE *cap, ULONG64 at, SIZE_T bytes)
{
    for (CAPTURE_BUFFER *buffer = cap->Buffers; buffer; buffer = buffer->Next) {
        if (buffer == cap->Borrowed) continue; /* It has no private bytes. */
        ULONG64 base = split_private(buffer);
        if (at >= base && at - base < buffer->Bytes && bytes <= buffer->Bytes - (at - base)) return buffer;
    }
    return NULL;
}

/* Allocate, charge and link. */
static CAPTURE_BUFFER *split_allocate(CAPTURE *cap, SIZE_T bytes)
{
    const SIZE_T size = sizeof(CAPTURE_BUFFER) + bytes;
    const SIZE_T limit = cap->File && !cap->Borrowed ? CAPTURE_BUDGET : CAPTURE_LIMIT;
    if (cap->Count >= CAPTURE_BUFFERS || bytes > limit || size > limit - cap->Bytes ||
        captureBytes > CAPTURE_BUDGET || size > CAPTURE_BUDGET - captureBytes) return NULL;
    if (cap->NonPaged && (captureNonPaged > CAPTURE_NONPAGED || size > CAPTURE_NONPAGED - captureNonPaged))
        return NULL;
    CAPTURE_BUFFER *buffer = ExAllocatePoolWithTag(cap->NonPaged ? NonPagedPool : PagedPool, size, CAPTURE_TAG);
    if (!buffer) return NULL;
    RtlZeroMemory(buffer, size);
    buffer->Bytes = bytes;
    cap->Bytes += size;
    captureBytes += size;
    if (cap->NonPaged) captureNonPaged += size;
    ++cap->Count;
    /* Linked at once, so that discarding the call frees and refunds it. */
    buffer->Next = cap->Buffers;
    cap->Buffers = buffer;
    return buffer;
}

/* The caller has checked that there is room. */
static CAPTURE_FIELD *split_field(CAPTURE *cap, ULONG kind, PVOID slot, ULONG64 user, ULONG64 private)
{
    CAPTURE_FIELD *field = &cap->Field[cap->Fields++];
    field->Kind = kind;
    field->Slot = slot;
    field->User = user;
    field->Private = private;
    return field;
}

/* Replace the client pointer in *slot with a private copy of its buffer. On
 * failure the caller must discard the whole call. */
static NTSTATUS split_buffer(CAPTURE *cap, ULONG64 *slot, SIZE_T bytes, ULONG flags)
{
    CAPTURE_BUFFER *parent, *buffer = NULL;
    if (!cap || cap->Sealed || !slot || ((ULONG64)slot & (sizeof(*slot) - 1)) ||
        (flags & ~(CAP_IN | CAP_OUT | CAP_OPTIONAL | CAP_ALWAYS | CAP_ZTERM)) || !(flags & (CAP_IN | CAP_OUT)) ||
        ((flags & CAP_ALWAYS) && !(flags & CAP_OUT)) ||
        ((flags & CAP_ZTERM) && (flags & CAP_OUT))) return STATUS_INVALID_PARAMETER;
    parent = split_owner(cap, (ULONG64)slot, 1);
    if (parent && (!split_owner(cap, (ULONG64)slot, sizeof(*slot)) || !(parent->Flags & CAP_IN) || parent->Shared))
        return STATUS_INVALID_PARAMETER;

    ULONG64 va = *slot;
    if (!va && (!bytes || (flags & CAP_OPTIONAL))) return STATUS_SUCCESS;
    if (parent && cap->Fields == CAPTURE_FIELDS) return STATUS_INSUFFICIENT_RESOURCES;
    if (!bytes) {
        if (parent) {
            split_field(cap, FIELD_NESTED, slot, va, 0);
            parent->Nested = TRUE;
        }
        *slot = 0;
        return STATUS_SUCCESS;
    }
    if (!va || va + bytes < va) return STATUS_ACCESS_VIOLATION;

    /* Inputs are snapshots of the client's own memory, so they may overlap
     * anything. Two outputs must be one buffer, or publishing has no order. */
    if (!(flags & CAP_ZTERM)) {
        for (CAPTURE_BUFFER *other = cap->Buffers; other; other = other->Next) {
            if (!((other->Flags | flags) & CAP_OUT) ||
                !split_overlap(va, va + bytes, other->User, other->User + other->Bytes)) continue;
            if (other->User == va && other->Bytes == bytes) {
                if (other == cap->Borrowed) return STATUS_INVALID_PARAMETER; /* There is no copy to share. */
                buffer = other;
            } else if (other->Flags & flags & CAP_OUT) return STATUS_INVALID_PARAMETER;
        }
    }
    if (buffer) {
        if (buffer == parent) return STATUS_INVALID_PARAMETER;
        /* A second reader might take private pointers for data. */
        if ((flags & CAP_IN) && buffer->Nested) return STATUS_INVALID_PARAMETER;
    } else {
        const SIZE_T extra = (flags & CAP_ZTERM) ? sizeof(WCHAR) : 0;
        if (bytes > CAPTURE_BUDGET - extra || !(buffer = split_allocate(cap, bytes + extra)))
            return STATUS_INSUFFICIENT_RESOURCES;
        buffer->Bytes = bytes;
    }

    if ((flags & CAP_OUT) && split_revoking(cap->Process, va, bytes)) return STATUS_ACCESS_VIOLATION;
    if (!admit(cap->Guest, va, bytes, !!(flags & CAP_OUT))) return STATUS_ACCESS_VIOLATION;
    if (flags & CAP_IN) {
        if (buffer->Flags & CAP_IN) buffer->Shared = TRUE;
        else RtlCopyMemory((PVOID)split_private(buffer), (PVOID)va, bytes);
    }
    buffer->User = va;
    buffer->Flags |= flags & (CAP_IN | CAP_OUT | CAP_ALWAYS);
    /* Also in an input: the same buffer may yet become an output. */
    if (parent) {
        split_field(cap, FIELD_NESTED, slot, va, split_private(buffer));
        parent->Nested = TRUE;
    }
    *slot = split_private(buffer);
    return STATUS_SUCCESS;
}

/* Record the destination of a bulk read, which split_bulk has tied to its file. Only
 * a header is allocated. It is what split_seal revokes, so the destination is watched
 * from here on, but there is no copy: split_lend writes the data to it directly. The
 * service gets no address at all. On failure the caller must discard the whole call. */
static NTSTATUS split_borrow(CAPTURE *cap, ULONG64 *slot, SIZE_T bytes)
{
    if (!cap || cap->Sealed || cap->NonPaged || !cap->File || cap->Borrowed || !slot || !bytes)
        return STATUS_INVALID_PARAMETER;
    const ULONG64 va = *slot;
    if (!va || va + bytes < va) return STATUS_ACCESS_VIOLATION;
    /* Inputs are snapshots, but publishing two outputs has no order. */
    for (const CAPTURE_BUFFER *other = cap->Buffers; other; other = other->Next)
        if ((other->Flags & CAP_OUT) && split_overlap(va, va + bytes, other->User, other->User + other->Bytes))
            return STATUS_INVALID_PARAMETER;
    CAPTURE_BUFFER *buffer = split_allocate(cap, 0);
    if (!buffer) return STATUS_INSUFFICIENT_RESOURCES;
    cap->Borrowed = buffer;
    if (split_revoking(cap->Process, va, bytes) || !admit(cap->Guest, va, bytes, TRUE))
        return STATUS_ACCESS_VIOLATION;
    buffer->User = va;
    buffer->Bytes = bytes;
    buffer->Flags = CAP_OUT;
    *slot = 0;
    return STATUS_SUCCESS;
}

/* May the service's own pointers be declared at this place in an output? */
static CAPTURE_BUFFER *split_declare(const CAPTURE *cap, PVOID slot, SIZE_T bytes)
{
    CAPTURE_BUFFER *output = split_owner(cap, (ULONG64)slot, bytes);
    if (cap->Sealed || ((ULONG64)slot & (bytes - 1)) || !output || !(output->Flags & CAP_OUT) || output->Shared)
        return NULL;
    for (ULONG i = 0; i < cap->Fields; ++i)
        if (cap->Field[i].Slot == slot) return NULL;
    return output;
}

/* The service may store a pointer into a private copy at slot, in an output. It
 * must not read what is there. */
static NTSTATUS split_pointer(CAPTURE *cap, ULONG64 *slot)
{
    CAPTURE_BUFFER *output = split_declare(cap, slot, sizeof(*slot));
    if (!output) return STATUS_INVALID_PARAMETER;
    if (cap->Fields == CAPTURE_FIELDS) return STATUS_INSUFFICIENT_RESOURCES;
    CAPTURE_FIELD *field = split_field(cap, FIELD_POINTER, slot, *slot, 0);
    /* An address that no service is given. */
    field->Private = (ULONG64)field;
    *slot = field->Private;
    output->Nested = TRUE;
    return STATUS_SUCCESS;
}

/* The service may store a count, and that many 16-byte entries that each start
 * with a pointer into a private copy. They are at first, in the same output, or
 * with linked at the address that the service stores there. A service that fails
 * may leave entries out, so such an output cannot be CAP_ALWAYS. */
static NTSTATUS split_table(CAPTURE *cap, ULONG *count, ULONG64 first, BOOLEAN linked)
{
    CAPTURE_BUFFER *output = split_declare(cap, count, sizeof(*count));
    if (!output || (output->Flags & CAP_ALWAYS) || (first & (sizeof(ULONG64) - 1)) ||
        first < split_private(output) || first > split_private(output) + output->Bytes ||
        (linked && split_owner(cap, first, sizeof(ULONG64)) != output)) return STATUS_INVALID_PARAMETER;
    if (cap->Fields == CAPTURE_FIELDS) return STATUS_INSUFFICIENT_RESOURCES;
    split_field(cap, linked ? FIELD_LINKED : FIELD_TABLE, count, *count, first);
    *count = CAPTURE_UNWRITTEN;
    output->Nested = TRUE;
    return STATUS_SUCCESS;
}

/* A UNICODE_STRING and its characters. An input keeps only Length bytes. An
 * output has MaximumLength, starting with what the client had there. */
static NTSTATUS split_unicode(CAPTURE *cap, ULONG64 *slot, ULONG flags)
{
    NTSTATUS status = split_buffer(cap, slot, sizeof(UNICODE_STRING), flags | CAP_IN);
    if (status != STATUS_SUCCESS || !*slot) return status;
    /* CAP_IN was added above, so check what the caller asked for. */
    if (!(flags & (CAP_IN | CAP_OUT))) return STATUS_INVALID_PARAMETER;
    UNICODE_STRING *string = (UNICODE_STRING *)*slot;
    if ((flags & CAP_IN) && (string->Length & 1)) return STATUS_INVALID_PARAMETER;
    if (!(flags & CAP_OUT)) {
        /* The service must not trust a length beyond the copy. */
        string->MaximumLength = string->Length;
        return split_buffer(cap, (ULONG64 *)&string->Buffer, string->Length, CAP_IN);
    }
    if ((flags & CAP_IN) && string->Length > string->MaximumLength) return STATUS_INVALID_PARAMETER;
    return split_buffer(cap, (ULONG64 *)&string->Buffer, string->MaximumLength,
                        CAP_IN | (flags & (CAP_OUT | CAP_ALWAYS)));
}

/* ---- Publication ---- */

/* The client's address for a private one. One past the end counts: a pool header
 * always separates two copies. */
static ULONG64 split_relocate(const CAPTURE *cap, ULONG64 value)
{
    for (const CAPTURE_BUFFER *buffer = cap->Buffers; buffer; buffer = buffer->Next) {
        if (buffer == cap->Borrowed) continue;
        ULONG64 base = split_private(buffer);
        if (value >= base && value - base <= buffer->Bytes) return buffer->User + (value - base);
    }
    return value;
}

/* The entries of a table whose count the service has stored. */
static VOID split_entries(const CAPTURE *cap, const CAPTURE_FIELD *field)
{
    const CAPTURE_BUFFER *output = split_owner(cap, (ULONG64)field->Slot, sizeof(ULONG));
    ULONG64 end = split_private(output) + output->Bytes;
    ULONG64 first = field->Kind == FIELD_LINKED ? *(const ULONG64 *)field->Private : field->Private;
    ULONG count = *(const ULONG *)field->Slot;
    /* A linked table may be absent: then this is null, or was never stored. */
    if (first < split_private(output) || first > end || (first & (sizeof(ULONG64) - 1))) return;
    for (ULONG64 at = first; count && end - at >= 16; at += 16, --count)
        *(ULONG64 *)at = split_relocate(cap, *(const ULONG64 *)at);
}

/* Give each recorded field its value for the client: what the client had there,
 * if the service left it alone, or the client's address for a private one. No
 * other byte is looked at. */
static VOID split_restore(CAPTURE *cap)
{
    /* Tables first: a linked one is found by a pointer that is still private. */
    for (ULONG i = 0; i < cap->Fields; ++i) {
        CAPTURE_FIELD *field = &cap->Field[i];
        if (field->Kind != FIELD_TABLE && field->Kind != FIELD_LINKED) continue;
        ULONG *count = field->Slot;
        if (*count == CAPTURE_UNWRITTEN) *count = (ULONG)field->User;
        else split_entries(cap, field);
    }
    for (ULONG i = 0; i < cap->Fields; ++i) {
        CAPTURE_FIELD *field = &cap->Field[i];
        if (field->Kind != FIELD_NESTED && field->Kind != FIELD_POINTER) continue;
        ULONG64 *slot = field->Slot;
        *slot = *slot == field->Private ? field->User : split_relocate(cap, *slot);
    }
}

static BOOLEAN split_publishes(const CAPTURE_BUFFER *buffer, BOOLEAN success)
{
    return (buffer->Flags & CAP_OUT) && (success || (buffer->Flags & CAP_ALWAYS));
}

/* How much goes to this destination. A borrowed one is judged as a whole, except by
 * split_lend, which knows how much there is. */
static SIZE_T split_extends(const CAPTURE *cap, const CAPTURE_BUFFER *buffer)
{
    return buffer == cap->Borrowed && cap->Window ? cap->Lent : buffer->Bytes;
}

/* Every destination must pass in one go: another thread may revoke any of them,
 * or its pages may leave, if this one yields. resident: take no page fault. */
static BOOLEAN split_ready(const CAPTURE *cap, BOOLEAN success, BOOLEAN resident)
{
    for (ULONG attempt = 0; attempt < CAPTURE_ATTEMPTS; ++attempt) {
        ULONG before = split_switches();
        for (const CAPTURE_BUFFER *buffer = cap->Buffers; buffer; buffer = buffer->Next) {
            if (!split_publishes(buffer, success)) continue;
            const SIZE_T bytes = split_extends(cap, buffer);
            if (buffer->Revoked || !(resident ? split_resident(cap->Guest, buffer->User, bytes, TRUE)
                                              : admit(cap->Guest, buffer->User, bytes, TRUE)) || buffer->Revoked)
                return FALSE;
        }
        if (split_switches() == before) return TRUE;
    }
    return FALSE;
}

/* All outputs or none. Nothing yields between the last check and the copies. */
static BOOLEAN split_publish(const CAPTURE *cap, BOOLEAN success, BOOLEAN resident)
{
    if (!split_ready(cap, success, resident)) return FALSE;
    for (const CAPTURE_BUFFER *buffer = cap->Buffers; buffer; buffer = buffer->Next) {
        if (!split_publishes(buffer, success)) continue;
        if (buffer != cap->Borrowed)
            RtlCopyMemory((PVOID)buffer->User, (PVOID)split_private(buffer), buffer->Bytes);
        else if (cap->Window) RtlCopyMemory((PVOID)buffer->User, cap->Window, cap->Lent);
    }
    return TRUE;
}

/* The service returned. Publish, end the call and return the client's RAX. */
static ULONG64 split_finish(CAPTURE *cap, ULONG64 result, BOOLEAN gui)
{
    /* The two top bits of an NTSTATUS are its severity. */
    BOOLEAN success = gui ? result != 0 : (ULONG)result >> 30 != 3;
    /* The result itself stays: it may be an LRESULT, which the client chooses, and
     * no admitted service returns a pointer that it was given. */
    split_restore(cap);
    if (!split_publish(cap, success, FALSE)) result = gui ? 0 : (ULONG)STATUS_ACCESS_VIOLATION;
    split_discard(cap);
    return result;
}

/* ---- Requests that may outlive their service ---- */

/* Call before the request is sent, on a sealed call. It fails if the process has
 * too much outstanding, and then changes nothing. */
static BOOLEAN split_detach(CAPTURE *cap)
{
    SIZE_T bytes = cap->Bytes;
    ULONG calls = 1;
    for (const CAPTURE *other = captures; other; other = other->Next) {
        if (!other->Detached || other->Process != cap->Process) continue;
        bytes += other->Bytes;
        ++calls;
    }
    if (!cap->Sealed || cap->Borrowed || bytes > DETACHED_BYTES || calls > DETACHED_CALLS) return FALSE;
    cap->Detached = TRUE;
    cap->Thread = cap->Trap = NULL;
    return TRUE;
}

/* A request has completed: publish its status block and the part of its data that
 * the driver filled in, and end the call. block and data are private addresses.
 * data may be zero, and then information is not a length. The result is the status
 * that the client should see.
 *
 * Run this on the thread that made the call, with its GUEST stopped, since only
 * that can ask what the client may still write. If it is gone, pass FALSE for
 * deliver. If only the data has lost its destination, the status block says so. */
static NTSTATUS split_complete(CAPTURE *cap, ULONG64 block, ULONG64 data, NTSTATUS status, ULONG64 information,
                               BOOLEAN deliver)
{
    CAPTURE_BUFFER *output = data ? split_owner(cap, data, 1) : NULL;
    IO_STATUS_BLOCK *result = (PVOID)block;
    /* Only split_lend has anything for a borrowed destination. */
    if (cap->Borrowed) cap->Borrowed->Flags &= ~CAP_OUT;
    if (output && !(output->Flags & CAP_OUT)) output = NULL;
    if (status == STATUS_PENDING || (output && information > output->Bytes)) {
        status = STATUS_DRIVER_INTERNAL_ERROR;
        information = 0;
    }
    if (output) {
        /* Memory that the driver did not fill is not the client's business. */
        if ((ULONG)status >> 30 == 3 || !information) output->Flags &= ~CAP_OUT;
        else output->Bytes = information;
    }
    while (deliver) {
        result->Pointer = (PVOID)(ULONG64)(ULONG)status; /* All eight bytes. */
        result->Information = information;
        if (split_publish(cap, TRUE, FALSE)) break;
        status = STATUS_ACCESS_VIOLATION;
        information = 0;
        if (!output || !(output->Flags & CAP_OUT)) break;
        output->Flags &= ~CAP_OUT;
    }
    split_discard(cap);
    return status;
}

/* The same for a request that the driver has completed, by the way it ended. wait:
 * the service waited for it. pended: the driver returned STATUS_PENDING. *signal
 * says whether the client's event is due.
 *
 * NTFS fills in the status block of a synchronous request that fails: its status,
 * and no information. The event stays clear, and no data goes out. A request that
 * fails at once on an asynchronous file has only the returned status as a result.
 * A request that never reached the driver must not come here. */
static NTSTATUS split_conclude(CAPTURE *cap, ULONG64 block, ULONG64 data, NTSTATUS status, ULONG64 information,
                               BOOLEAN wait, BOOLEAN pended, BOOLEAN deliver, BOOLEAN *signal)
{
    *signal = (ULONG)status >> 30 != 3 || (pended && !wait);
    if (*signal) return split_complete(cap, block, data, status, information, deliver);
    if (wait) return split_complete(cap, block, data, status, 0, deliver);
    split_discard(cap);
    return status;
}

/* ---- Completion of bulk reads ---- */

typedef struct {
    CAPTURE *Capture;
    ULONG64 Block;   /* The private status block. */
    ULONG Moved;     /* Not zero once the read has been published. */
    BOOLEAN Refused; /* The last window was good, but some destination was not ready. */
} CAPTURE_LOAN;

/* The source of a bulk read has `actual` bytes at `bytes`, which stay good until this
 * returns. Copy them and the status block out in one go, or change nothing. This is a
 * callback: the source may hold what a page fault would need, so it takes none, and a
 * page that has left since the last check is a refusal like any other. The status is
 * never STATUS_RETRY, which CowFs takes for an oplock break. */
static NTSTATUS split_lend(PVOID context, const UCHAR *bytes, ULONG actual)
{
    CAPTURE_LOAN *loan = context;
    CAPTURE *cap = loan->Capture;
    const CAPTURE_BUFFER *output = cap->Borrowed;
    if (loan->Moved || !output || !(output->Flags & CAP_OUT) || !cap->Sealed || !bytes || !actual ||
        actual > output->Bytes || !split_owner(cap, loan->Block, sizeof(IO_STATUS_BLOCK)) ||
        /* Only the calling thread can ask about its memory, and only in its own process. */
        cap->Thread != PsGetCurrentThread() || cap->Process != PsGetCurrentProcess())
        return STATUS_DRIVER_INTERNAL_ERROR;
    IO_STATUS_BLOCK *result = (PVOID)loan->Block;
    result->Pointer = (PVOID)(ULONG64)(ULONG)STATUS_SUCCESS; /* All eight bytes. */
    result->Information = actual;
    cap->Window = bytes;
    cap->Lent = actual;
    const BOOLEAN published = split_publish(cap, TRUE, TRUE);
    cap->Window = NULL;
    cap->Lent = 0;
    if (!published) {
        loan->Refused = TRUE;
        return STATUS_ACCESS_VIOLATION;
    }
    loan->Moved = actual;
    return STATUS_SUCCESS;
}

/* Streaming variant for large immutable G: game media reads (no multi-MiB kernel
 * bounce buffer): copies one chunk directly into the sealed Borrowed destination
 * after verifying the chunk's pages are admitted and not revoked. */
static NTSTATUS split_lend_chunk(CAPTURE_LOAN *loan, ULONG offset, const UCHAR *bytes, ULONG count)
{
    CAPTURE *cap = loan->Capture;
    const CAPTURE_BUFFER *output = cap->Borrowed;
    if (loan->Moved || !output || !(output->Flags & CAP_OUT) || !cap->Sealed || !bytes || !count ||
        offset > output->Bytes || count > output->Bytes - offset ||
        cap->Thread != PsGetCurrentThread() || cap->Process != PsGetCurrentProcess())
        return STATUS_DRIVER_INTERNAL_ERROR;
    BOOLEAN ok = FALSE;
    for (ULONG attempt = 0; attempt < CAPTURE_ATTEMPTS; ++attempt) {
        ULONG before = split_switches();
        if (output->Revoked || !admit(cap->Guest, output->User + offset, count, TRUE) || output->Revoked) {
            loan->Refused = TRUE;
            return STATUS_ACCESS_VIOLATION;
        }
        if (split_switches() == before) {
            ok = TRUE;
            break;
        }
    }
    if (!ok) {
        loan->Refused = TRUE;
        return STATUS_ACCESS_VIOLATION;
    }
    RtlCopyMemory((PUCHAR)output->User + offset, bytes, count);
    return STATUS_SUCCESS;
}

static NTSTATUS split_lend_finish(CAPTURE_LOAN *loan, ULONG actual)
{
    CAPTURE *cap = loan->Capture;
    const CAPTURE_BUFFER *output = cap->Borrowed;
    if (loan->Moved || !output || !(output->Flags & CAP_OUT) || !cap->Sealed || !actual ||
        actual > output->Bytes || !split_owner(cap, loan->Block, sizeof(IO_STATUS_BLOCK)) ||
        cap->Thread != PsGetCurrentThread() || cap->Process != PsGetCurrentProcess())
        return STATUS_DRIVER_INTERNAL_ERROR;
    IO_STATUS_BLOCK *result = (PVOID)loan->Block;
    result->Pointer = (PVOID)(ULONG64)(ULONG)STATUS_SUCCESS;
    result->Information = actual;
    cap->Window = NULL;
    cap->Lent = 0;
    if (!split_publish(cap, TRUE, FALSE)) {
        loan->Refused = TRUE;
        return STATUS_ACCESS_VIOLATION;
    }
    loan->Moved = actual;
    return STATUS_SUCCESS;
}

/* Reads once, and has split_lend called with this loan if there is any data. */
typedef NTSTATUS CAPTURE_SOURCE(PVOID request, CAPTURE_LOAN *loan);

/* Run a sealed bulk read, and end the call. *moved is the count that the client was
 * told, or zero if it got an error: then only its status block has changed.
 *
 * The destination is made resident before each attempt, where a page fault does no
 * harm. If a page leaves again before the data is there, the read is made anew: the
 * client has seen none of it. The caller holds the file's lock throughout. */
static NTSTATUS split_read(CAPTURE *cap, ULONG64 block, CAPTURE_SOURCE *source, PVOID request, ULONG *moved)
{
    CAPTURE_LOAN loan = { cap, block, 0, FALSE };
    NTSTATUS status = STATUS_ACCESS_VIOLATION;
    BOOLEAN signal;
    for (ULONG attempt = 0; attempt < CAPTURE_ATTEMPTS; ++attempt) {
        if (!split_ready(cap, TRUE, FALSE)) {
            status = STATUS_ACCESS_VIOLATION;
            break;
        }
        loan.Refused = FALSE;
        status = source(request, &loan);
        if (loan.Moved || !loan.Refused) break;
    }
    *moved = loan.Moved;
    if (loan.Moved) {
        /* The client has its answer, whatever the source has said since. */
        split_discard(cap);
        return STATUS_SUCCESS;
    }
    /* No error, but no data either. */
    if ((ULONG)status >> 30 != 3) status = STATUS_DRIVER_INTERNAL_ERROR;
    return split_conclude(cap, block, 0, status, 0, TRUE, FALSE, TRUE, &signal);
}
