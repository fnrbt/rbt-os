#pragma once
/* W:, D: and P: a bridge from NT file IRPs to the CowFs authority on the other
 * side of one shared window. Included only by documents.c, after documents.h and
 * game_volume.h. NtFileWire.fs describes the window. Each drive is a device of its
 * own, and one volume at the authority: a handle means nothing on another, so every
 * request names its volume.
 *
 * The authority owns names, sharing, delete state, attributes and bytes. Each
 * file object has one authority handle, whatever number of NT handles refer to
 * it, and no address of an NT object or of a caller is sent. Processes can share a
 * file object, but not its byte range locks. So whatever takes, drops or must heed
 * those locks also names its process, by id: see cow_owner.
 *
 * A call leases a slot and a range of the window's bulk area, posts a header to
 * the submission ring, and rings the doorbell unless another thread's doorbell
 * has already completed it. A spin lock covers the rings and leases for a few
 * instructions at a time. No lock is held while the doorbell runs, or while a
 * payload is copied. Files here have no section pointers: cow_section.h maps them.
 * cow_control.h has locks, notifications, oplocks and file system controls, and
 * cow_private.h the kernel's own files. */

#include "cow_lease.h"

extern LONG64 RbtCall(ULONG);

/* True only for a file object of these drives which has not been cleaned up. */
extern BOOLEAN RbtCowFile(PFILE_OBJECT);

#define COW_TAG 'woCR'
#define COW_AVAILABLE 0x3da00002u
#define COW_DOORBELL 0x3da00003u
#define COW_MAGIC 0x3146544eu
#define COW_HEADER 128
#define COW_PAYLOAD 3968 /* Most names and EAs in one call. File data has no such limit. */

#define COW_WINDOW ((PUCHAR)(ULONG_PTR)0x8000200000ULL)
#define COW_WORD(at) (*(volatile LONG *)(COW_WINDOW + (at)))
#define COW_WINDOW_MAGIC 0x3252544eu
/* 2: one call is one transaction. An authority of version 1 could commit only the
 * start of a large write, and none of its windows has room for the largest. */
#define COW_WINDOW_VERSION 2
#define COW_TRANSFER_MAX 0x200000u /* 2 MiB: most file data in one call, and so in one IRP. */
#define COW_WINDOW_MIN 0x20000u
#define COW_WINDOW_MAX (COW_BULK + COW_TRANSFER_MAX) /* Any other size is a power of two. */
#define COW_SUBMIT_TAIL 64
#define COW_COMPLETE_TAIL 192
#define COW_COMPLETE_HEAD 256
#define COW_SUBMIT_RING 4096
#define COW_COMPLETE_RING 8192
#define COW_BULK 12288u
#define COW_ENTRIES 32u
#define COW_BULK_PAGES (COW_TRANSFER_MAX / PAGE_SIZE)

#define COW_UNIT 4096 /* The authority's allocation unit. */
#define COW_SECTOR 512

#define COW_DRIVES 3 /* W:, D: and P:, by volume number. The hives have no device. */

/* 14 duplicates a handle. NT handles share a file object, so it has no use here.
 * 19 to 31 are in cow_control.h. */
enum {
    CowOpen = 1,
    CowQuery = 2,
    CowRead = 3,
    CowWrite = 4,
    CowFlush = 5,
    CowSetEnd = 6,
    CowSetBasic = 7,
    CowDisposition = 8,
    CowRename = 9,
    CowLink = 10,
    CowEnumerate = 11,
    CowCleanup = 12,
    CowClose = 13,
    CowQueryEa = 15,
    CowSetEa = 16,
    CowStreams = 17,
    CowSpace = 18, /* Takes no handle. */
    CowSetAllocation = 32,
    CowPinMapping = 40,
    CowUnpinMapping = 41,
    CowPagingRead = 42,
    CowPagingWrite = 43,
};

typedef struct {
    ULONG Magic, Op;
    ULONG64 Handle, Related;
    ULONG NameBytes, DataBytes;
    ULONG Access, Share, Disposition, Options, Attributes, Flag;
    ULONG64 Creation, LastAccess, LastWrite, Change;
    ULONG64 Offset;
    ULONG Length;
    ULONG Volume; /* 0 is W:. The others are in documents.h. */
    ULONG Bulk, BulkBytes; /* cow_call sets these and the cookie. */
    ULONG64 Cookie;
} COW_REQUEST;

typedef struct {
    ULONG Magic, Status, Information, Attributes;
    ULONG64 Handle, Id, Size, Allocation;
    ULONG64 Creation, LastAccess, LastWrite, Change;
    ULONG Links, Pending, NameBytes, DataBytes;
    ULONG64 Reserved[2];
    ULONG64 Cookie;
} COW_REPLY;

typedef union {
    COW_REQUEST Request;
    COW_REPLY Reply;
    UCHAR Bytes[COW_HEADER];
} COW_HEAD;

/* The name, then the data. */
typedef struct {
    COW_HEAD Head;
    UCHAR Payload[COW_PAYLOAD];
} COW_PACKET;

C_ASSERT(FIELD_OFFSET(COW_REQUEST, Magic) == 0);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Op) == 4);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Handle) == 8);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Related) == 16);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, NameBytes) == 24);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, DataBytes) == 28);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Access) == 32);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Share) == 36);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Disposition) == 40);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Options) == 44);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Attributes) == 48);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Flag) == 52);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Creation) == 56);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, LastAccess) == 64);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, LastWrite) == 72);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Change) == 80);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Offset) == 88);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Length) == 96);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Volume) == 100);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Bulk) == 104);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, BulkBytes) == 108);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Cookie) == 112);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Magic) == 0);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Status) == 4);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Information) == 8);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Attributes) == 12);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Handle) == 16);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Id) == 24);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Size) == 32);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Allocation) == 40);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Creation) == 48);
C_ASSERT(FIELD_OFFSET(COW_REPLY, LastAccess) == 56);
C_ASSERT(FIELD_OFFSET(COW_REPLY, LastWrite) == 64);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Change) == 72);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Links) == 80);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Pending) == 84);
C_ASSERT(FIELD_OFFSET(COW_REPLY, NameBytes) == 88);
C_ASSERT(FIELD_OFFSET(COW_REPLY, DataBytes) == 92);
C_ASSERT(FIELD_OFFSET(COW_REPLY, Cookie) == 112);
C_ASSERT(sizeof(COW_HEAD) == COW_HEADER);
C_ASSERT(FIELD_OFFSET(COW_PACKET, Payload) == COW_HEADER);
C_ASSERT(sizeof(COW_PACKET) == PAGE_SIZE);

/* Per file object, in nonpaged pool. */
typedef struct {
    FSRTL_COMMON_FCB_HEADER Header;
    ULONG64 Handle;
    ULONG Volume;
    PVOID Mapping; /* Of cow_section.h. */
    ACCESS_MASK Access;
    BOOLEAN Directory;
    KGUARDED_MUTEX Cursor; /* Covers the fields up to Pattern. */
    BOOLEAN Searched;      /* The first directory query fixed the pattern. */
    ULONG NextEntry;       /* 0 is ".", 1 is "..", then the authority's index + 2. */
    ULONG NextEa;
    UNICODE_STRING Pattern;
    USHORT LeafBytes;      /* Only for a rename or link target's parent. */
    WCHAR Leaf[];
} COW_OPEN;

/* A call's slot, and its pages of the bulk area. */
typedef struct {
    ULONG Slot, First, Pages;
} COW_LEASE;

static PDEVICE_OBJECT cow_devices[COW_DRIVES]; /* By volume. NULL if not mounted. */

/* What cow_connect has found. It never changes again after the last two. */
enum { CowStateNew, CowStateBusy, CowStateReady, CowStateRefused };
static volatile LONG cow_state;

static struct {
    KSPIN_LOCK Lock;  /* Covers everything below, and the ring entries. */
    KGUARDED_MUTEX Gate; /* Held while taking a lease, and so while waiting for room. */
    KEVENT Room;      /* Set when a lease ends. */
    ULONG Posted;     /* This side's index in each ring. The copies in the */
    ULONG Reaped;     /* window are only written. */
    ULONG Pages;      /* In the bulk area. */
    ULONG64 Calls;
    BOOLEAN Dead;     /* The authority has gone, for good. */
    COW_LEASE_WORD Slots[COW_LEASE_WORDS(COW_ENTRIES)], Bulk[COW_LEASE_WORDS(COW_BULK_PAGES)];
    struct {
        ULONG64 Cookie;
        volatile BOOLEAN Done;
        COW_HEAD Reply;
    } Entries[COW_ENTRIES];
} cow;

C_ASSERT(COW_ENTRIES == 32);

/* Both sides must agree on the layout. The window's size depends on the memory
 * that was available. */
static BOOLEAN cow_prepare(VOID)
{
    ULONG bytes = (ULONG)COW_WORD(16);
    if ((ULONG)COW_WORD(0) != COW_WINDOW_MAGIC || COW_WORD(4) != COW_WINDOW_VERSION ||
        (ULONG)COW_WORD(8) != COW_ENTRIES || (ULONG)COW_WORD(12) != COW_BULK) return FALSE;
    if (bytes != COW_WINDOW_MAX &&
        (bytes < COW_WINDOW_MIN || bytes > COW_TRANSFER_MAX || (bytes & (bytes - 1)))) return FALSE;
    cow.Pages = (bytes - COW_BULK) / PAGE_SIZE;
    KeInitializeSpinLock(&cow.Lock);
    KeInitializeGuardedMutex(&cow.Gate);
    KeInitializeEvent(&cow.Room, NotificationEvent, FALSE);
    RtlZeroMemory(cow.Slots, sizeof(cow.Slots));
    RtlZeroMemory(cow.Bulk, sizeof(cow.Bulk));
    return TRUE;
}

/* Set up this side of the window, once. RbtCowPrivate needs it long before
 * cow_start, and the rings must then go on from where they are. Only call this
 * with the grant: without it the window is not mapped. */
static BOOLEAN cow_connect(VOID)
{
    LONG state = InterlockedCompareExchange(&cow_state, CowStateBusy, CowStateNew);
    if (state == CowStateNew) {
        state = cow_prepare() ? CowStateReady : CowStateRefused;
        InterlockedExchange(&cow_state, state);
    }
    while (state == CowStateBusy) {
        LARGE_INTEGER due;
        due.QuadPart = -10000; /* 1 ms */
        KeDelayExecutionThread(KernelMode, FALSE, &due);
        state = cow_state;
    }
    return state == CowStateReady;
}

/* For volume 0. Anyone else must set the volume too, as cow_request does. */
static VOID cow_begin(COW_HEAD *head, ULONG op, ULONG64 handle)
{
    RtlZeroMemory(head, sizeof(*head));
    head->Request.Magic = COW_MAGIC;
    head->Request.Op = op;
    head->Request.Handle = handle;
}

static VOID cow_request(COW_HEAD *head, ULONG op, const COW_OPEN *open)
{
    cow_begin(head, op, open->Handle);
    head->Request.Volume = open->Volume;
}

/* Wait for a slot and enough of the bulk area, which must have this many pages at
 * all. A thread has at most one lease, taken whole, and needs nothing else to end it,
 * so this cannot deadlock. A lease of the whole area needs every other to have ended:
 * the gate keeps later threads from taking what the first one waits for. The critical
 * region keeps a thread from being suspended while others wait for it. */
static VOID cow_lease(COW_LEASE *lease, ULONG pages)
{
    KIRQL irql;
    ASSERT(pages && pages <= cow.Pages);
    lease->Pages = pages;
    FsRtlEnterFileSystem();
    KeAcquireGuardedMutex(&cow.Gate);
    for (;;) {
        KeAcquireSpinLock(&cow.Lock, &irql);
        lease->First = cow_lease_take(cow.Bulk, cow.Pages, pages);
        lease->Slot = lease->First == COW_LEASE_NONE ? COW_LEASE_NONE : cow_lease_take(cow.Slots, COW_ENTRIES, 1);
        BOOLEAN leased = lease->Slot != COW_LEASE_NONE;
        if (!leased) {
            if (lease->First != COW_LEASE_NONE) cow_lease_release(cow.Bulk, lease->First, pages);
            /* Whatever ends a lease from here on sets it again. */
            KeClearEvent(&cow.Room);
        }
        KeReleaseSpinLock(&cow.Lock, irql);
        if (leased) break;
        KeWaitForSingleObject(&cow.Room, Executive, KernelMode, FALSE, NULL);
    }
    KeReleaseGuardedMutex(&cow.Gate);
}

static VOID cow_return(const COW_LEASE *lease)
{
    KIRQL irql;
    KeAcquireSpinLock(&cow.Lock, &irql);
    cow_lease_release(cow.Slots, lease->Slot, 1);
    cow_lease_release(cow.Bulk, lease->First, lease->Pages);
    KeReleaseSpinLock(&cow.Lock, irql);
    KeSetEvent(&cow.Room, IO_NO_INCREMENT, FALSE);
    FsRtlExitFileSystem();
}

static PUCHAR cow_bulk(const COW_LEASE *lease)
{
    return COW_WINDOW + COW_BULK + lease->First * PAGE_SIZE;
}

/* Hand every completion to the call it belongs to. Call this with the lock. */
static VOID cow_reap(VOID)
{
    ULONG tail = (ULONG)COW_WORD(COW_COMPLETE_TAIL);
    if (tail - cow.Reaped > COW_ENTRIES) cow.Dead = TRUE;
    if (cow.Dead) return;
    KeMemoryBarrier();
    while (cow.Reaped != tail) {
        const COW_HEAD *entry = (PVOID)(COW_WINDOW + COW_COMPLETE_RING + cow.Reaped % COW_ENTRIES * COW_HEADER);
        ULONG64 cookie = entry->Reply.Cookie;
        ULONG slot = (ULONG)(cookie % COW_ENTRIES);
        ++cow.Reaped;
        if (cow.Entries[slot].Cookie != cookie || cow.Entries[slot].Done) {
            cow.Dead = TRUE;
            break;
        }
        RtlCopyMemory(&cow.Entries[slot].Reply, entry, sizeof(*entry));
        cow.Entries[slot].Done = TRUE;
    }
    InterlockedExchange(&COW_WORD(COW_COMPLETE_HEAD), (LONG)cow.Reaped);
}

/* Which success codes a reply may have. The I/O manager and the callers here act on
 * most of them, so none may turn up where it isn't expected.
 *
 * STATUS_OPLOCK_BREAK_IN_PROGRESS is a success code with two meanings. An open with
 * FILE_COMPLETE_IF_OPLOCKED has succeeded, and has a handle. Any other request has
 * done nothing and must be sent again, once the oplock's holder has answered. That
 * can't be awaited here, as the holder may need this very lease to answer. So it
 * becomes the error STATUS_RETRY, for which cow_dispatch waits. */
static NTSTATUS cow_verdict(ULONG op, const COW_REPLY *reply)
{
    NTSTATUS status = (NTSTATUS)reply->Status;
    if (!NT_SUCCESS(status)) return status;
    switch (status) {
    case STATUS_SUCCESS: return status;
    case STATUS_OPLOCK_BREAK_IN_PROGRESS: return op == CowOpen && reply->Handle ? status : STATUS_RETRY;
    /* 19 to 25 are the requests of cow_control.h that have tickets. */
    case STATUS_PENDING:
    case STATUS_NOTIFY_CLEANUP:
    case STATUS_NOTIFY_ENUM_DIR:
        if (op >= 19 && op <= 25) return status;
    }
    return STATUS_DRIVER_INTERNAL_ERROR;
}

/* The I/O manager can cancel an IRP at any time. `ending` is for a caller without one,
 * whose request is pointless once its thread is ending. Cleanup and the memory manager
 * have neither: their requests must go on even then. */
static BOOLEAN cow_cancelled(PIRP irp, BOOLEAN ending)
{
    return (irp && *(volatile BOOLEAN *)&irp->Cancel) || (ending && PsIsThreadTerminating(PsGetCurrentThread()));
}

/* Send a request, whose payload is already in the leased pages, and replace it
 * with its reply. The reply's payload is then in the same pages, and its lengths
 * are within capacity, or zero after a failure here. The request can be cancelled, as
 * cow_cancelled says, until it is posted. After that only the reply counts. */
static NTSTATUS cow_post(const COW_LEASE *lease, COW_HEAD *head, ULONG capacity, PIRP irp, BOOLEAN ending)
{
    const COW_REPLY *reply = &head->Reply;
    const ULONG op = head->Request.Op;
    KIRQL irql;
    BOOLEAN done = FALSE;

    ASSERT(capacity <= lease->Pages * PAGE_SIZE);
    head->Request.Bulk = COW_BULK + lease->First * PAGE_SIZE;
    head->Request.BulkBytes = capacity;
    KeAcquireSpinLock(&cow.Lock, &irql);
    BOOLEAN cancelled = cow_cancelled(irp, ending);
    BOOLEAN posted = !cancelled && !cow.Dead;
    if (posted) {
        head->Request.Cookie = ++cow.Calls * COW_ENTRIES + lease->Slot;
        cow.Entries[lease->Slot].Cookie = head->Request.Cookie;
        cow.Entries[lease->Slot].Done = FALSE;
        /* Leased slots bound the calls in flight, so there is always room. */
        RtlCopyMemory(COW_WINDOW + COW_SUBMIT_RING + cow.Posted % COW_ENTRIES * COW_HEADER, head, sizeof(*head));
        InterlockedExchange(&COW_WORD(COW_SUBMIT_TAIL), (LONG)++cow.Posted);
    }
    KeReleaseSpinLock(&cow.Lock, irql);

    if (posted) {
        /* Releasing the lock can switch threads. Whichever rings first has the
         * calls of all of them completed. */
        LONG64 failed = cow.Entries[lease->Slot].Done || cow.Dead ? 0 : RbtCall(COW_DOORBELL);
        KeAcquireSpinLock(&cow.Lock, &irql);
        cow_reap();
        done = cow.Entries[lease->Slot].Done;
        /* A doorbell which fails, or leaves its caller's request behind, is the
         * last. The authority might still write to the pages of that request, but
         * no later call can use them. */
        if (failed || !done) cow.Dead = TRUE;
        if (done) RtlCopyMemory(head, &cow.Entries[lease->Slot].Reply, sizeof(*head));
        KeReleaseSpinLock(&cow.Lock, irql);
    }
    if (!done) {
        RtlZeroMemory(head, sizeof(*head));
        return cancelled ? STATUS_CANCELLED : STATUS_IO_DEVICE_ERROR;
    }

    BOOLEAN valid = reply->Magic == COW_MAGIC && !(reply->NameBytes % sizeof(WCHAR)) &&
                    reply->NameBytes <= capacity && reply->DataBytes <= capacity - reply->NameBytes;
    NTSTATUS status = valid ? cow_verdict(op, reply) : STATUS_DRIVER_INTERNAL_ERROR;
    /* Nor is there anything to use in a reply whose own status was replaced. */
    if (!valid || status != (NTSTATUS)reply->Status) RtlZeroMemory(head, sizeof(*head));
    return status;
}

static NTSTATUS cow_call(const COW_LEASE *lease, COW_HEAD *head, ULONG capacity)
{
    return cow_post(lease, head, capacity, NULL, FALSE);
}

/* Send a request with its payload, and replace both with the reply, in one call.
 * The arguments are private memory, and the payload buffer has `capacity` bytes, at
 * most 64 KiB: even the smallest window has room for that. Without a buffer the
 * request has no payload, and the reply's is dropped. This allocates nothing. */
static NTSTATUS cow_control_exchange(COW_HEAD *head, PUCHAR payload, ULONG capacity)
{
    ULONG name = head->Request.NameBytes, data = head->Request.DataBytes;
    COW_LEASE lease;
    if (!payload) capacity = 0;
    NTSTATUS status = capacity > 65536 || name > capacity || data > capacity - name ? STATUS_INVALID_PARAMETER :
                      !cow_connect() ? STATUS_REVISION_MISMATCH : STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) {
        RtlZeroMemory(head, sizeof(*head));
        return status;
    }

    /* A dropped payload must still fit, or the reply would be an overflow. */
    ULONG room = payload ? capacity : COW_PAYLOAD;
    cow_lease(&lease, BYTES_TO_PAGES(max(room, 1u)));
    if (name + data) RtlCopyMemory(cow_bulk(&lease), payload, name + data);
    status = cow_call(&lease, head, room);
    if (payload) RtlCopyMemory(payload, cow_bulk(&lease), head->Reply.NameBytes + head->Reply.DataBytes);
    cow_return(&lease);
    return status;
}

/* The same for a payload buffer of COW_PAYLOAD bytes, or none. */
static NTSTATUS cow_exchange(COW_HEAD *head, PUCHAR payload)
{
    return cow_control_exchange(head, payload, COW_PAYLOAD);
}

static COW_PACKET *cow_packet(VOID)
{
    return ExAllocatePoolWithTag(NonPagedPool, sizeof(COW_PACKET), COW_TAG);
}

/* A request with no payload. It allocates nothing, so cleanup and close can't
 * fail for want of memory. */
static NTSTATUS cow_simple(const COW_OPEN *open, ULONG op, ULONG64 offset, ULONG flag)
{
    COW_HEAD head;
    cow_request(&head, op, open);
    head.Request.Offset = offset;
    head.Request.Flag = flag;
    return cow_exchange(&head, NULL);
}

/* NT ignores the result of cleanup and close. */
static VOID cow_release(const COW_OPEN *open, ULONG op)
{
    NTSTATUS status = cow_simple(open, op, 0, 0);
    if (!NT_SUCCESS(status))
        DbgPrint("RBT CowFs: %s failed: 0x%08lx\n", op == CowCleanup ? "cleanup" : "close", (ULONG)status);
}

static BOOLEAN cow_ended(NTSTATUS status)
{
    return status == STATUS_NO_MORE_FILES || status == STATUS_NO_MORE_ENTRIES || status == STATUS_NO_SUCH_FILE;
}

/* The volume of one of these devices, or COW_DRIVES for any other. */
static ULONG cow_drive(PDEVICE_OBJECT device)
{
    ULONG volume = 0;
    if (!device) return COW_DRIVES;
    while (volume < COW_DRIVES && cow_devices[volume] != device) ++volume;
    return volume;
}

static COW_OPEN *cow_opened(PFILE_OBJECT file)
{
    if (!file || cow_drive(file->DeviceObject) == COW_DRIVES || (file->Flags & FO_CLEANUP_COMPLETE)) return NULL;
    return file->FsContext2;
}

BOOLEAN RbtCowFile(PFILE_OBJECT file)
{
    return cow_opened(file) != NULL;
}

/* The I/O manager's copy of the caller's buffer, or a kernel caller's MDL. */
static NTSTATUS cow_buffer(PIRP irp, ULONG length, PUCHAR *buffer)
{
    if (irp->MdlAddress) {
        if (MmGetMdlByteCount(irp->MdlAddress) < length) return STATUS_INVALID_PARAMETER;
        *buffer = MmGetSystemAddressForMdlSafe(irp->MdlAddress, NormalPagePriority);
        return *buffer ? STATUS_SUCCESS : STATUS_INSUFFICIENT_RESOURCES;
    }
    *buffer = irp->AssociatedIrp.SystemBuffer;
    return *buffer ? STATUS_SUCCESS : STATUS_INVALID_USER_BUFFER;
}

/* The process that a request is made for, without a reference. An IRP names its thread,
 * whose process counts even while it is attached to another. Without an IRP it is the
 * current thread. NULL if the IRP has no thread. Only for the dispatching thread. */
static PEPROCESS cow_requestor(PIRP irp)
{
    return irp ? IoGetRequestorProcess(irp) : IoThreadToProcess(PsGetCurrentThread());
}

/* A process as the owner of byte range locks, for Request.Related. The id comes from
 * the process object, never from a caller. It isn't used again while a reference to
 * the process is held, as every COW_WAIT of a lock does. */
static ULONG64 cow_owner(PEPROCESS process)
{
    return process ? (ULONG_PTR)PsGetProcessId(process) : 0;
}

/* One read or write of file data, in one call and so in one transaction: all of a
 * write is committed, or none of it. A write's data is resident memory. `access` is the
 * kind of pin for a paging read, and otherwise the key of the caller's byte range locks.
 * On success some bytes have moved, fewer than `length` only for a read that met the end
 * of the file, and `at` is where in the file they are. The caller then has the lease,
 * with what was read at its start, and must return it. After a failure there is none.
 * The caller may hold a file's lock, but no other lease. */
static NTSTATUS cow_transact_leased(const COW_OPEN *open, PIRP irp, BOOLEAN ending, ULONG op, ULONG access,
                                    BOOLEAN append, LONGLONG offset, const UCHAR *data, ULONG length,
                                    COW_LEASE *lease, PULONG moved, PLONGLONG at)
{
    BOOLEAN write = op == CowWrite;
    COW_HEAD head;
    const COW_REPLY *reply = &head.Reply;
    *moved = 0;
    /* No lease could ever be this large, and part of the request is no answer. */
    if (length > cow.Pages * PAGE_SIZE) return STATUS_INSUFFICIENT_RESOURCES;

    cow_request(&head, op, open);
    head.Request.Access = access;
    /* Paging heeds no locks, and so has no owner. */
    if (op == CowRead || op == CowWrite) head.Request.Related = cow_owner(cow_requestor(irp));
    if (!append) head.Request.Offset = offset;
    if (write) {
        head.Request.DataBytes = length;
        head.Request.Flag = append;
    } else {
        head.Request.Length = length;
    }

    cow_lease(lease, BYTES_TO_PAGES(length));
    /* That may have taken a while. cow_post looks again, after the copy. */
    NTSTATUS status = cow_cancelled(irp, ending) ? STATUS_CANCELLED : STATUS_SUCCESS;
    if (NT_SUCCESS(status)) {
        if (write) {
            RtlCopyMemory(cow_bulk(lease), data, length);
        }
        status = cow_post(lease, &head, length, irp, ending);
    }
    if (NT_SUCCESS(status)) {
        ULONG count = write ? reply->Information : reply->DataBytes;
        *at = append ? (LONGLONG)reply->Size - count : offset;
        if (count > length || reply->NameBytes || *at < 0 || (write && count != length))
            status = STATUS_DRIVER_INTERNAL_ERROR;
        else if (!count) status = STATUS_END_OF_FILE;
        else *moved = count;
    }
    if (!NT_SUCCESS(status)) cow_return(lease);
    return status;
}

/* The same without the lease: what was read is copied, once, to resident memory. */
static NTSTATUS cow_transact(const COW_OPEN *open, PIRP irp, ULONG op, ULONG access, BOOLEAN append,
                             LONGLONG offset, PUCHAR data, ULONG length, PULONG moved, PLONGLONG at)
{
    COW_LEASE lease;
    NTSTATUS status = cow_transact_leased(open, irp, FALSE, op, access, append, offset, data, length, &lease,
                                          moved, at);
    if (!NT_SUCCESS(status)) return status;
    if (op != CowWrite) RtlCopyMemory(data, cow_bulk(&lease), *moved);
    cow_return(&lease);
    return status;
}

/* What a read or write IRP asks for. */
typedef struct {
    PUCHAR Buffer;
    LONGLONG Offset; /* 0 for an append. */
    ULONG Length, Key;
    BOOLEAN Write, Append;
} COW_IO;

/* With a length of 0 there is no buffer, and nothing to do. */
static NTSTATUS cow_io_begin(const COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack, COW_IO *io)
{
    BOOLEAN write = stack->MajorFunction == IRP_MJ_WRITE;
    io->Write = write;
    io->Offset = write ? stack->Parameters.Write.ByteOffset.QuadPart : stack->Parameters.Read.ByteOffset.QuadPart;
    io->Length = write ? stack->Parameters.Write.Length : stack->Parameters.Read.Length;
    io->Key = write ? stack->Parameters.Write.Key : stack->Parameters.Read.Key;
    io->Buffer = NULL;
    if (!(open->Access & (write ? FILE_WRITE_DATA | FILE_APPEND_DATA : FILE_READ_DATA))) return STATUS_ACCESS_DENIED;
    /* -1 is FILE_WRITE_TO_END_OF_FILE. */
    io->Append = write && (io->Offset == -1 || !(open->Access & FILE_WRITE_DATA));
    if (io->Append) io->Offset = 0;
    if (io->Offset < 0 || io->Offset > MAXLONGLONG - io->Length) return STATUS_INVALID_PARAMETER;
    return io->Length ? cow_buffer(irp, io->Length, &io->Buffer) : STATUS_SUCCESS;
}

/* `end` is where in the file the bytes that moved end. */
static NTSTATUS cow_io_end(PIRP irp, PFILE_OBJECT file, LONGLONG end, ULONG moved)
{
    if ((file->Flags & FO_SYNCHRONOUS_IO) && !(irp->Flags & IRP_PAGING_IO)) file->CurrentByteOffset.QuadPart = end;
    irp->IoStatus.Information = moved;
    return STATUS_SUCCESS;
}

#include "cow_control.h"
#include "cow_private.h"

/* Give the holder of an oplock time to answer its break. As in NT there is no
 * limit, but cancelling the IRP or ending its thread stops the wait. The I/O
 * manager's lock on a synchronous file holds off the APC that would interrupt it,
 * so ask whether the thread is ending as well. The memory manager's requests in
 * cow_section.h have no IRP. The caller holds no lock and no lease. */
static NTSTATUS cow_await_break(PIRP irp, PULONG delay)
{
    LARGE_INTEGER due;
    /* The holder may be another file here, which has yet to hear of the break. */
    cow_control_wake();
    due.QuadPart = -10000LL * *delay;
    *delay = min(*delay * 2, COW_POLL_LAST);
    NTSTATUS status = KeDelayExecutionThread(irp ? irp->RequestorMode : ExGetPreviousMode(), FALSE, &due);
    return status != STATUS_SUCCESS || (irp && irp->Cancel) || PsIsThreadTerminating(PsGetCurrentThread()) ?
           STATUS_CANCELLED : STATUS_SUCCESS;
}

#include "cow_section.h"

static NTSTATUS cow_create(ULONG volume, PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    PACCESS_STATE state = stack->Parameters.Create.SecurityContext->AccessState;
    ULONG options = stack->Parameters.Create.Options & 0xffffff;
    ULONG disposition = stack->Parameters.Create.Options >> 24;
    ULONG eaLength = stack->Parameters.Create.EaLength;
    ULONG share = stack->Parameters.Create.ShareAccess;
    BOOLEAN target = (stack->Flags & SL_OPEN_TARGET_DIRECTORY) != 0;
    UNICODE_STRING name = file->FileName, leaf = {0};
    ULONG64 related = 0;

    /* The secure open check has moved rights it granted out of
     * RemainingDesiredAccess, so start from what was asked for. Only that
     * check can say what MAXIMUM_ALLOWED came to. */
    ACCESS_MASK access = state->OriginalDesiredAccess;
    RtlMapGenericMask(&access, IoGetFileObjectGenericMapping());
    if (access & MAXIMUM_ALLOWED)
        access = (access & ~MAXIMUM_ALLOWED) | state->PreviouslyGrantedAccess;

    if (disposition > FILE_MAXIMUM_DISPOSITION) return STATUS_INVALID_PARAMETER;
    {
        static ULONG cow_cr = 0;
        (void)cow_cr;
    }
    if ((options & FILE_OPEN_BY_FILE_ID) || (stack->Flags & SL_OPEN_PAGING_FILE)) return STATUS_NOT_SUPPORTED;
    if ((options & FILE_DELETE_ON_CLOSE) && !(access & DELETE)) return STATUS_ACCESS_DENIED;
    if (name.Length % sizeof(WCHAR)) return STATUS_OBJECT_NAME_INVALID;
    if (eaLength && (target || !irp->AssociatedIrp.SystemBuffer)) return STATUS_INVALID_PARAMETER;

    if (file->RelatedFileObject) {
        const COW_OPEN *base = cow_opened(file->RelatedFileObject);
        if (!base) return STATUS_INVALID_HANDLE;
        if (base->Volume != volume) return STATUS_NOT_SAME_DEVICE;
        related = base->Handle;
    }

    if (target) {
        /* The authority gets the whole name, and opens its parent. Keep the last
         * component, with any trailing separator, for the rename or link. */
        ULONG start = name.Length / sizeof(WCHAR);
        if (start && name.Buffer[start - 1] == L'\\') --start;
        while (start && name.Buffer[start - 1] != L'\\') --start;
        leaf.Buffer = name.Buffer + start;
        leaf.Length = name.Length - (USHORT)(start * sizeof(WCHAR));
    }
    if (name.Length > COW_PAYLOAD) return STATUS_NAME_TOO_LONG;
    if (eaLength > COW_PAYLOAD - (ULONG)name.Length) return STATUS_EA_TOO_LARGE;

    /* Allocate first, so that little can fail after a successful open. */
    NTSTATUS status = STATUS_INSUFFICIENT_RESOURCES;
    COW_PACKET *packet = cow_packet();
    COW_OPEN *open = ExAllocatePoolZero(NonPagedPool, FIELD_OFFSET(COW_OPEN, Leaf) + leaf.Length, COW_TAG);
    if (!packet || !open) goto done;
    open->Header.NodeByteSize = sizeof(*open);
    open->Header.IsFastIoPossible = FastIoIsNotPossible;
    KeInitializeGuardedMutex(&open->Cursor);
    open->Volume = volume;
    open->Access = access;
    open->LeafBytes = leaf.Length;
    if (leaf.Length) RtlCopyMemory(open->Leaf, leaf.Buffer, leaf.Length);

    COW_REQUEST *request = &packet->Head.Request;
    cow_request(&packet->Head, CowOpen, open); /* Its handle is still 0. */
    request->Related = related;
    request->Access = access;
    request->Share = share;
    request->Disposition = disposition;
    request->Options = options;
    request->Attributes = stack->Parameters.Create.FileAttributes;
    request->Flag = target;
    request->NameBytes = name.Length;
    request->DataBytes = eaLength;
    RtlCopyMemory(packet->Payload, name.Buffer, name.Length);
    if (eaLength) RtlCopyMemory(packet->Payload + name.Length, irp->AssociatedIrp.SystemBuffer, eaLength);

    /* This can also succeed with STATUS_OPLOCK_BREAK_IN_PROGRESS, which the caller
     * asked for and must see. */
    status = cow_exchange(&packet->Head, packet->Payload);
    if (!NT_SUCCESS(status)) goto done;
    open->Handle = packet->Head.Reply.Handle;
    open->Directory = (packet->Head.Reply.Attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
    ULONG_PTR result = packet->Head.Reply.Information;
    NTSTATUS attached = STATUS_DRIVER_INTERNAL_ERROR;
    if (open->Handle && (target ? result == FILE_EXISTS || result == FILE_DOES_NOT_EXIST : result <= FILE_OVERWRITTEN))
        attached = cow_attach(file, open, &packet->Head.Reply);
    if (!NT_SUCCESS(attached)) {
        status = attached;
        if (open->Handle) {
            cow_release(open, CowCleanup);
            cow_release(open, CowClose);
        }
        goto done;
    }

    /* The authority has checked sharing. These only describe the open. */
    file->ReadAccess = (access & (FILE_READ_DATA | FILE_EXECUTE)) != 0;
    file->WriteAccess = (access & (FILE_WRITE_DATA | FILE_APPEND_DATA)) != 0;
    file->DeleteAccess = (access & DELETE) != 0;
    file->SharedRead = (share & FILE_SHARE_READ) != 0;
    file->SharedWrite = (share & FILE_SHARE_WRITE) != 0;
    file->SharedDelete = (share & FILE_SHARE_DELETE) != 0;
    file->FsContext = &open->Header;
    file->FsContext2 = open;
    open = NULL;
    irp->IoStatus.Information = result;

done:
    if (open) ExFreePoolWithTag(open, COW_TAG);
    if (packet) ExFreePoolWithTag(packet, COW_TAG);
    return status;
}

static VOID cow_cleanup(PFILE_OBJECT file)
{
    COW_OPEN *open = file->FsContext2;
    if (!open || (file->Flags & FO_CLEANUP_COMPLETE)) return;
    file->Flags |= FO_CLEANUP_COMPLETE;
    cow_control_cleanup(file);
    cow_release(open, CowCleanup);
    /* What this handle held may have kept others waiting. */
    cow_control_wake();
}

static VOID cow_close(PFILE_OBJECT file)
{
    COW_OPEN *open = file->FsContext2;
    if (!open) return;
    cow_cleanup(file);
    cow_detach(file, open);
    cow_release(open, CowClose);
    file->FsContext = file->FsContext2 = NULL;
    if (open->Pattern.Buffer) ExFreePoolWithTag(open->Pattern.Buffer, COW_TAG);
    ExFreePoolWithTag(open, COW_TAG);
}

/* One IRP is one call, whatever its length. One that the window can't hold is refused
 * whole, with STATUS_INSUFFICIENT_RESOURCES. */
static NTSTATUS cow_transfer(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    COW_IO io;
    ULONG moved;
    LONGLONG at;
    NTSTATUS status = cow_io_begin(open, irp, stack, &io);
    if (!NT_SUCCESS(status) || !io.Length) return status;
    status = cow_transact(open, irp, io.Write ? CowWrite : CowRead, io.Key, io.Append, io.Offset, io.Buffer,
                          io.Length, &moved, &at);
    return NT_SUCCESS(status) ? cow_io_end(irp, stack->FileObject, at + moved, moved) : status;
}

/* One attempt at a bulk read, in step with the file's views as in cow_mapped_io. On
 * success the caller has the lease, which holds the bytes to publish, but no lock. */
static NTSTATUS cow_read_leased(const COW_OPEN *open, LONGLONG offset, ULONG length, ULONG key, COW_LEASE *lease,
                                PULONG moved)
{
    COW_FILE *node = open->Mapping;
    COW_SPAN live = {0}, sent = {0};
    LONGLONG at;
    NTSTATUS status = STATUS_SUCCESS;

    if (node) {
        KeAcquireGuardedMutex(&node->Lock);
        if (!node->Shadow) { /* Nothing can be dirty. */
            KeReleaseGuardedMutex(&node->Lock);
            node = NULL;
        }
    }
    if (node && cow_map_overlap(node, offset, length)) status = cow_map_reserve(node, &live, &sent);
    if (NT_SUCCESS(status))
        status = cow_transact_leased(open, NULL, TRUE, CowRead, key, FALSE, offset, NULL, length, lease, moved, &at);
    if (NT_SUCCESS(status) && live.Base) cow_map_sync(node, FALSE, at, cow_bulk(lease), *moved, &live, &sent);
    cow_window_close(&sent);
    cow_window_close(&live);
    if (node) KeReleaseGuardedMutex(&node->Lock);
    return status;
}

NTSTATUS RbtCowReadBulk(PFILE_OBJECT file, LARGE_INTEGER offset, ULONG length, ULONG key,
                        NTSTATUS (*publish)(PVOID context, const UCHAR *bytes, ULONG actual), PVOID context)
{
    COW_LEASE lease;
    ULONG moved = 0, delay = COW_POLL_FIRST;
    NTSTATUS status;
    if (KeGetCurrentIrql() != PASSIVE_LEVEL) return STATUS_INVALID_DEVICE_STATE;
    if (offset.QuadPart < 0 || offset.QuadPart > MAXLONGLONG - length) return STATUS_INVALID_PARAMETER;
    do {
        /* The handle may have been closed during the wait. */
        const COW_OPEN *open = cow_opened(file);
        if (!open) return STATUS_FILE_CLOSED;
        status = length ? cow_read_leased(open, offset.QuadPart, length, key, &lease, &moved) : STATUS_SUCCESS;
    } while (status == STATUS_RETRY && (status = cow_await_break(NULL, &delay)) == STATUS_SUCCESS);
    if (!NT_SUCCESS(status)) return status;

    /* Outside the loop: whatever publish returns, it is not called again. */
    status = publish(context, length ? cow_bulk(&lease) : NULL, moved);
    if (length) cow_return(&lease);
    return NT_SUCCESS(status) ? STATUS_SUCCESS : status;
}

/* With a payload buffer, it then holds the full path from the volume's root.
 * Without one, it doesn't matter if the path is too long or, for a file already
 * deleted, gone. The authority hides the attributes and times from a handle that
 * can't read them, but every handle may know that it has a directory. */
static NTSTATUS cow_describe(const COW_OPEN *open, COW_HEAD *head, PUCHAR path)
{
    cow_request(head, CowQuery, open);
    NTSTATUS status = cow_exchange(head, path);
    if (status == STATUS_BUFFER_OVERFLOW) status = path ? STATUS_NAME_TOO_LONG : STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) return status;
    if (open->Directory) head->Reply.Attributes |= FILE_ATTRIBUTE_DIRECTORY;
    if (path && !head->Reply.NameBytes) return STATUS_FILE_DELETED;
    return path && *(PWCHAR)path != L'\\' ? STATUS_DRIVER_INTERNAL_ERROR : STATUS_SUCCESS;
}

/* The payload is then the file's EA list, which is empty if it has none. With
 * STATUS_BUFFER_OVERFLOW it holds the first entries of a longer list. */
static NTSTATUS cow_list_ea(const COW_OPEN *open, COW_PACKET *packet)
{
    COW_REPLY *reply = &packet->Head.Reply;
    ULONG error;
    cow_request(&packet->Head, CowQueryEa, open);
    packet->Head.Request.Length = COW_PAYLOAD;
    NTSTATUS status = cow_exchange(&packet->Head, packet->Payload);
    if (status == STATUS_NO_EAS_ON_FILE || status == STATUS_NO_MORE_EAS) {
        reply->DataBytes = 0;
        return STATUS_SUCCESS;
    }
    if (!NT_ERROR(status) && (reply->NameBytes || (reply->DataBytes &&
        !NT_SUCCESS(IoCheckEaBufferValidity((PFILE_FULL_EA_INFORMATION)packet->Payload, reply->DataBytes, &error)))))
        status = STATUS_DRIVER_INTERNAL_ERROR;
    return status;
}

/* Every reparse buffer starts with its tag, so its beginning is enough. */
static NTSTATUS cow_reparse_tag(const COW_OPEN *open, COW_PACKET *packet, PULONG tag)
{
    cow_request(&packet->Head, CowControlGetReparse, open);
    packet->Head.Request.Length = COW_PAYLOAD;
    NTSTATUS status = cow_exchange(&packet->Head, packet->Payload);
    if (!NT_SUCCESS(status) && status != STATUS_BUFFER_OVERFLOW) return status;
    if (packet->Head.Reply.NameBytes || packet->Head.Reply.DataBytes < sizeof(*tag)) return STATUS_DRIVER_INTERNAL_ERROR;
    RtlCopyMemory(tag, packet->Payload, sizeof(*tag));
    return STATUS_SUCCESS;
}

static ULONG cow_attributes(const COW_REPLY *reply)
{
    return reply->Attributes ? reply->Attributes : FILE_ATTRIBUTE_NORMAL;
}

static VOID cow_basic(PFILE_BASIC_INFORMATION info, const COW_REPLY *reply)
{
    RtlZeroMemory(info, sizeof(*info));
    info->CreationTime.QuadPart = reply->Creation;
    info->LastAccessTime.QuadPart = reply->LastAccess;
    info->LastWriteTime.QuadPart = reply->LastWrite;
    info->ChangeTime.QuadPart = reply->Change;
    info->FileAttributes = cow_attributes(reply);
}

static VOID cow_standard(PFILE_STANDARD_INFORMATION info, const COW_REPLY *reply)
{
    RtlZeroMemory(info, sizeof(*info));
    info->AllocationSize.QuadPart = reply->Allocation;
    info->EndOfFile.QuadPart = reply->Size;
    info->NumberOfLinks = reply->Links;
    info->DeletePending = reply->Pending != 0;
    info->Directory = (reply->Attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

/* FileNameLength is the full length even if only the start of the name fits. */
static NTSTATUS cow_name(PFILE_NAME_INFORMATION info, ULONG capacity, const COW_PACKET *packet, PULONG_PTR written)
{
    ULONG length = packet->Head.Reply.NameBytes;
    ULONG part = min(length, capacity & ~(ULONG)(sizeof(WCHAR) - 1));
    info->FileNameLength = length;
    RtlCopyMemory(info->FileName, packet->Payload, part);
    *written += part;
    return part < length ? STATUS_BUFFER_OVERFLOW : STATUS_SUCCESS;
}

/* Only complete entries. The authority's names are already in the NT form,
 * such as "::$DATA". */
static NTSTATUS cow_streams(const COW_OPEN *open, COW_PACKET *packet, PUCHAR buffer, ULONG length,
                            PULONG_PTR written)
{
    const ULONG fixed = FIELD_OFFSET(FILE_STREAM_INFORMATION, StreamName);
    const COW_REPLY *reply = &packet->Head.Reply;
    PFILE_STREAM_INFORMATION last = NULL;
    ULONG used = 0;
    for (ULONG index = 0;; ++index) {
        cow_request(&packet->Head, CowStreams, open);
        packet->Head.Request.Offset = index;
        NTSTATUS status = cow_exchange(&packet->Head, packet->Payload);
        if (cow_ended(status)) return STATUS_SUCCESS;
        if (!NT_SUCCESS(status)) {
            *written = 0;
            return status;
        }
        ULONG at = (used + 7) & ~7u, size = fixed + reply->NameBytes;
        if (at > length || size > length - at) return STATUS_BUFFER_OVERFLOW;
        PFILE_STREAM_INFORMATION info = (PVOID)(buffer + at);
        RtlZeroMemory(buffer + used, at - used + fixed);
        info->StreamNameLength = reply->NameBytes;
        info->StreamSize.QuadPart = reply->Size;
        info->StreamAllocationSize.QuadPart = reply->Allocation;
        RtlCopyMemory(info->StreamName, packet->Payload, reply->NameBytes);
        if (last) last->NextEntryOffset = (ULONG)((PUCHAR)info - (PUCHAR)last);
        last = info;
        used = at + size;
        *written = used;
    }
}

/* The I/O manager has checked each class's access against the handle. It also
 * queries on its own behalf, for example for a rename, so don't check again. */
static NTSTATUS cow_query(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    FILE_INFORMATION_CLASS kind = stack->Parameters.QueryFile.FileInformationClass;
    ULONG length = stack->Parameters.QueryFile.Length, size;
    PULONG_PTR written = &irp->IoStatus.Information;
    PUCHAR buffer;

    switch (kind) {
    case FileBasicInformation: size = sizeof(FILE_BASIC_INFORMATION); break;
    case FileStandardInformation: size = sizeof(FILE_STANDARD_INFORMATION); break;
    case FileInternalInformation: size = sizeof(FILE_INTERNAL_INFORMATION); break;
    case FileEaInformation: size = sizeof(FILE_EA_INFORMATION); break;
    case FilePositionInformation: size = sizeof(FILE_POSITION_INFORMATION); break;
    case FileNetworkOpenInformation: size = sizeof(FILE_NETWORK_OPEN_INFORMATION); break;
    case FileAttributeTagInformation: size = sizeof(FILE_ATTRIBUTE_TAG_INFORMATION); break;
    case FileNameInformation: size = FIELD_OFFSET(FILE_NAME_INFORMATION, FileName); break;
    case FileStreamInformation: size = FIELD_OFFSET(FILE_STREAM_INFORMATION, StreamName); break;
    case FileAllInformation: size = FIELD_OFFSET(FILE_ALL_INFORMATION, NameInformation.FileName); break;
    case FileAlternateNameInformation: return STATUS_OBJECT_NAME_NOT_FOUND; /* No short names. */
    default: return STATUS_INVALID_INFO_CLASS;
    }
    if (length < size) return STATUS_INFO_LENGTH_MISMATCH;
    NTSTATUS status = cow_buffer(irp, length, &buffer);
    if (!NT_SUCCESS(status)) return status;
    if (kind == FilePositionInformation) {
        ((PFILE_POSITION_INFORMATION)buffer)->CurrentByteOffset = stack->FileObject->CurrentByteOffset;
        *written = size;
        return STATUS_SUCCESS;
    }

    COW_PACKET *packet = cow_packet();
    if (!packet) return STATUS_INSUFFICIENT_RESOURCES;
    const COW_REPLY *reply = &packet->Head.Reply;
    if (kind == FileStreamInformation) {
        status = cow_streams(open, packet, buffer, length, written);
        goto done;
    }
    status = cow_describe(open, &packet->Head,
                          kind == FileNameInformation || kind == FileAllInformation ? packet->Payload : NULL);
    if (!NT_SUCCESS(status)) goto done;

    *written = size;
    switch (kind) {
    case FileBasicInformation:
        cow_basic((PVOID)buffer, reply);
        break;
    case FileStandardInformation:
        cow_standard((PVOID)buffer, reply);
        break;
    case FileInternalInformation:
        ((PFILE_INTERNAL_INFORMATION)buffer)->IndexNumber.QuadPart = reply->Id;
        break;
    case FileEaInformation:
        ((PFILE_EA_INFORMATION)buffer)->EaSize = reply->Information;
        break;
    case FileNetworkOpenInformation: {
        PFILE_NETWORK_OPEN_INFORMATION info = (PVOID)buffer;
        RtlZeroMemory(info, sizeof(*info));
        info->CreationTime.QuadPart = reply->Creation;
        info->LastAccessTime.QuadPart = reply->LastAccess;
        info->LastWriteTime.QuadPart = reply->LastWrite;
        info->ChangeTime.QuadPart = reply->Change;
        info->AllocationSize.QuadPart = reply->Allocation;
        info->EndOfFile.QuadPart = reply->Size;
        info->FileAttributes = cow_attributes(reply);
        break;
    }
    case FileAttributeTagInformation: {
        PFILE_ATTRIBUTE_TAG_INFORMATION info = (PVOID)buffer;
        info->FileAttributes = cow_attributes(reply);
        info->ReparseTag = 0;
        if (info->FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)
            status = cow_reparse_tag(open, packet, &info->ReparseTag);
        break;
    }
    case FileNameInformation:
        status = cow_name((PVOID)buffer, length - size, packet, written);
        break;
    default: {
        /* The I/O manager has filled in the access, mode and alignment. */
        PFILE_ALL_INFORMATION info = (PVOID)buffer;
        cow_basic(&info->BasicInformation, reply);
        cow_standard(&info->StandardInformation, reply);
        info->InternalInformation.IndexNumber.QuadPart = reply->Id;
        info->EaInformation.EaSize = reply->Information;
        info->PositionInformation.CurrentByteOffset = stack->FileObject->CurrentByteOffset;
        status = cow_name(&info->NameInformation, length - size, packet, written);
    }
    }

done:
    ExFreePoolWithTag(packet, COW_TAG);
    return status;
}

/* Without a target parent, only a bare name is valid. It is sent as it is: the
 * authority resolves it in the file's own directory, atomically with the move, or
 * renames the open stream of the same file if it starts with a colon. */
static NTSTATUS cow_leaf(const FILE_RENAME_INFORMATION *info, ULONG length, PUCHAR leaf, PULONG bytes)
{
    ULONG count = info->FileNameLength / sizeof(WCHAR);
    if (!count || info->FileNameLength % sizeof(WCHAR) || info->RootDirectory ||
        info->FileNameLength > length - FIELD_OFFSET(FILE_RENAME_INFORMATION, FileName)) return STATUS_INVALID_PARAMETER;
    if (info->FileNameLength > COW_PAYLOAD) return STATUS_NAME_TOO_LONG;
    for (ULONG i = 0; i < count; ++i)
        if (info->FileName[i] == L'\\' || info->FileName[i] == L'/') return STATUS_OBJECT_NAME_INVALID;
    if (info->FileName[0] == L'.' && (count == 1 || (count == 2 && info->FileName[1] == L'.')))
        return STATUS_OBJECT_NAME_INVALID;
    RtlCopyMemory(leaf, info->FileName, info->FileNameLength);
    *bytes = info->FileNameLength;
    return STATUS_SUCCESS;
}

C_ASSERT(FIELD_OFFSET(FILE_LINK_INFORMATION, RootDirectory) == FIELD_OFFSET(FILE_RENAME_INFORMATION, RootDirectory));
C_ASSERT(FIELD_OFFSET(FILE_LINK_INFORMATION, FileNameLength) == FIELD_OFFSET(FILE_RENAME_INFORMATION, FileNameLength));
C_ASSERT(FIELD_OFFSET(FILE_LINK_INFORMATION, FileName) == FIELD_OFFSET(FILE_RENAME_INFORMATION, FileName));

/* Rename, or make a hard link. For anything but a bare name the I/O manager has
 * opened the target's parent with SL_OPEN_TARGET_DIRECTORY. */
static NTSTATUS cow_move(COW_OPEN *open, PIO_STACK_LOCATION stack, const FILE_RENAME_INFORMATION *info, ULONG op)
{
    PFILE_OBJECT parent = stack->Parameters.SetFile.FileObject;
    ULONG length = stack->Parameters.SetFile.Length, bytes;
    ULONG64 related = 0;
    NTSTATUS status = STATUS_SUCCESS;
    if (length < (ULONG)FIELD_OFFSET(FILE_RENAME_INFORMATION, FileName)) return STATUS_INFO_LENGTH_MISMATCH;

    COW_PACKET *packet = cow_packet();
    if (!packet) return STATUS_INSUFFICIENT_RESOURCES;
    if (parent) {
        const COW_OPEN *target = cow_opened(parent);
        if (!target || target->Volume != open->Volume) status = STATUS_NOT_SAME_DEVICE;
        else if (!target->LeafBytes) status = STATUS_INVALID_PARAMETER;
        else {
            related = target->Handle;
            bytes = target->LeafBytes;
            RtlCopyMemory(packet->Payload, target->Leaf, bytes);
        }
    } else {
        status = cow_leaf(info, length, packet->Payload, &bytes);
    }
    if (NT_SUCCESS(status)) {
        cow_request(&packet->Head, op, open);
        packet->Head.Request.Related = related;
        packet->Head.Request.NameBytes = bytes;
        packet->Head.Request.Flag = stack->Parameters.SetFile.ReplaceIfExists != 0;
        status = cow_exchange(&packet->Head, packet->Payload);
    }
    ExFreePoolWithTag(packet, COW_TAG);
    return status;
}

static NTSTATUS cow_set(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    FILE_INFORMATION_CLASS kind = stack->Parameters.SetFile.FileInformationClass;
    ULONG length = stack->Parameters.SetFile.Length;
    PUCHAR buffer;
    NTSTATUS status = cow_buffer(irp, length, &buffer);
    if (!NT_SUCCESS(status)) return status;

    switch (kind) {
    case FileBasicInformation: {
        const FILE_BASIC_INFORMATION *info = (PVOID)buffer;
        COW_HEAD head;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        if (!(open->Access & FILE_WRITE_ATTRIBUTES)) return STATUS_ACCESS_DENIED;
        /* Zero leaves a field alone, and -1 is passed on unchanged. */
        cow_request(&head, CowSetBasic, open);
        head.Request.Creation = info->CreationTime.QuadPart;
        head.Request.LastAccess = info->LastAccessTime.QuadPart;
        head.Request.LastWrite = info->LastWriteTime.QuadPart;
        head.Request.Change = info->ChangeTime.QuadPart;
        head.Request.Attributes = info->FileAttributes;
        return cow_exchange(&head, NULL);
    }
    case FileDispositionInformation: {
        if (length < sizeof(FILE_DISPOSITION_INFORMATION)) return STATUS_INFO_LENGTH_MISMATCH;
        if (!(open->Access & DELETE)) return STATUS_ACCESS_DENIED;
        BOOLEAN pending = ((PFILE_DISPOSITION_INFORMATION)buffer)->DeleteFile != 0;
        status = cow_simple(open, CowDisposition, 0, pending);
        if (NT_SUCCESS(status)) file->DeletePending = pending;
        return status;
    }
    case FileRenameInformation:
        if (!(open->Access & DELETE)) return STATUS_ACCESS_DENIED;
        return cow_move(open, stack, (PVOID)buffer, CowRename);
    case FileLinkInformation:
        if (!(open->Access & FILE_WRITE_ATTRIBUTES)) return STATUS_ACCESS_DENIED;
        return cow_move(open, stack, (PVOID)buffer, CowLink);
    case FilePositionInformation:
    case FileEndOfFileInformation:
    case FileAllocationInformation:
        break;
    default:
        return STATUS_INVALID_INFO_CLASS;
    }

    /* Each of these is a single LARGE_INTEGER. */
    if (length < sizeof(LARGE_INTEGER)) return STATUS_INFO_LENGTH_MISMATCH;
    LONGLONG size = ((PLARGE_INTEGER)buffer)->QuadPart;
    if (size < 0) return STATUS_INVALID_PARAMETER;
    if (kind == FilePositionInformation) {
        file->CurrentByteOffset.QuadPart = size;
        return STATUS_SUCCESS;
    }
    if (!(open->Access & FILE_WRITE_DATA)) return STATUS_ACCESS_DENIED;
    /* The authority rounds an allocation to its units, and truncates if that is
     * below the end of file. A larger one never moves the end. */
    return cow_simple(open, kind == FileAllocationInformation ? CowSetAllocation : CowSetEnd, size, 0);
}

C_ASSERT(FIELD_OFFSET(FILE_BOTH_DIR_INFORMATION, EaSize) == FIELD_OFFSET(FILE_FULL_DIR_INFORMATION, EaSize));
C_ASSERT(FIELD_OFFSET(FILE_ID_FULL_DIR_INFORMATION, EaSize) == FIELD_OFFSET(FILE_FULL_DIR_INFORMATION, EaSize));
C_ASSERT(FIELD_OFFSET(FILE_ID_BOTH_DIR_INFORMATION, EaSize) == FIELD_OFFSET(FILE_FULL_DIR_INFORMATION, EaSize));

/* Fill in one directory entry of any class. There are no short names, so those
 * fields stay zero. */
static VOID cow_entry(PUCHAR buffer, FILE_INFORMATION_CLASS kind, ULONG fixed, const COW_REPLY *reply,
                      PCUNICODE_STRING name, ULONG copied)
{
    RtlZeroMemory(buffer, fixed);
    if (kind == FileNamesInformation) {
        ((PFILE_NAMES_INFORMATION)buffer)->FileNameLength = name->Length;
    } else {
        /* The other classes all start with these fields. */
        PFILE_DIRECTORY_INFORMATION info = (PVOID)buffer;
        info->CreationTime.QuadPart = reply->Creation;
        info->LastAccessTime.QuadPart = reply->LastAccess;
        info->LastWriteTime.QuadPart = reply->LastWrite;
        info->ChangeTime.QuadPart = reply->Change;
        info->EndOfFile.QuadPart = reply->Size;
        info->AllocationSize.QuadPart = reply->Allocation;
        info->FileAttributes = cow_attributes(reply);
        info->FileNameLength = name->Length;
        /* The one class without an EA size has its name there. */
        if (kind != FileDirectoryInformation)
            ((PFILE_FULL_DIR_INFORMATION)buffer)->EaSize = reply->Information;
        if (kind == FileIdBothDirectoryInformation)
            ((PFILE_ID_BOTH_DIR_INFORMATION)buffer)->FileId.QuadPart = reply->Id;
        else if (kind == FileIdFullDirectoryInformation)
            ((PFILE_ID_FULL_DIR_INFORMATION)buffer)->FileId.QuadPart = reply->Id;
    }
    RtlCopyMemory(buffer + fixed, name->Buffer, copied);
}

static NTSTATUS cow_capture(COW_OPEN *open, PCUNICODE_STRING pattern)
{
    if (pattern && pattern->Length && !(pattern->Length == sizeof(WCHAR) && pattern->Buffer[0] == L'*')) {
        if (pattern->Length % sizeof(WCHAR)) return STATUS_OBJECT_NAME_INVALID;
        PWCHAR chars = ExAllocatePoolWithTag(NonPagedPool, pattern->Length, COW_TAG);
        if (!chars) return STATUS_INSUFFICIENT_RESOURCES;
        /* The expression matcher folds only the name. */
        for (ULONG i = 0; i < pattern->Length / sizeof(WCHAR); ++i)
            chars[i] = RtlUpcaseUnicodeChar(pattern->Buffer[i]);
        open->Pattern.Buffer = chars;
        open->Pattern.Length = open->Pattern.MaximumLength = pattern->Length;
    }
    open->Searched = TRUE;
    return STATUS_SUCCESS;
}

/* Get the entry at the cursor. The name points into the packet, or is a dot
 * entry: the authority lists none, and the root has none. */
static NTSTATUS cow_next(COW_OPEN *open, COW_PACKET *packet, PUNICODE_STRING name)
{
    static WCHAR dots[] = L"..";
    COW_REPLY *reply = &packet->Head.Reply;
    NTSTATUS status;
    if (open->NextEntry < 2) {
        status = cow_describe(open, &packet->Head, NULL);
        if (!NT_SUCCESS(status)) return status;
        if (!(reply->Attributes & FILE_ATTRIBUTE_DIRECTORY)) return STATUS_INVALID_PARAMETER;
        if (reply->NameBytes == sizeof(WCHAR)) {
            open->NextEntry = 2;
        } else {
            name->Buffer = dots;
            name->Length = name->MaximumLength = (USHORT)((open->NextEntry + 1) * sizeof(WCHAR));
            reply->Information = 0; /* Dot entries list no EA size. */
            if (open->NextEntry) reply->Id = 0; /* The parent's is not known here. */
            return STATUS_SUCCESS;
        }
    }
    cow_request(&packet->Head, CowEnumerate, open);
    packet->Head.Request.Offset = open->NextEntry - 2;
    status = cow_exchange(&packet->Head, packet->Payload);
    if (NT_SUCCESS(status) && !reply->NameBytes) return STATUS_DRIVER_INTERNAL_ERROR;
    name->Buffer = (PWCHAR)packet->Payload;
    name->Length = name->MaximumLength = NT_SUCCESS(status) ? (USHORT)reply->NameBytes : 0;
    return status;
}

static NTSTATUS cow_directory(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    FILE_INFORMATION_CLASS kind = stack->Parameters.QueryDirectory.FileInformationClass;
    ULONG length = stack->Parameters.QueryDirectory.Length, fixed, used = 0;
    PULONG last = NULL; /* Every class starts with NextEntryOffset. */
    PUCHAR buffer;

    if (stack->MinorFunction != IRP_MN_QUERY_DIRECTORY) return STATUS_INVALID_DEVICE_REQUEST;
    switch (kind) {
    case FileDirectoryInformation: fixed = FIELD_OFFSET(FILE_DIRECTORY_INFORMATION, FileName); break;
    case FileFullDirectoryInformation: fixed = FIELD_OFFSET(FILE_FULL_DIR_INFORMATION, FileName); break;
    case FileBothDirectoryInformation: fixed = FIELD_OFFSET(FILE_BOTH_DIR_INFORMATION, FileName); break;
    case FileIdFullDirectoryInformation: fixed = FIELD_OFFSET(FILE_ID_FULL_DIR_INFORMATION, FileName); break;
    case FileIdBothDirectoryInformation: fixed = FIELD_OFFSET(FILE_ID_BOTH_DIR_INFORMATION, FileName); break;
    case FileNamesInformation: fixed = FIELD_OFFSET(FILE_NAMES_INFORMATION, FileName); break;
    default: return STATUS_INVALID_INFO_CLASS;
    }
    if (stack->Flags & SL_INDEX_SPECIFIED) return STATUS_NOT_SUPPORTED;
    if (!(open->Access & FILE_LIST_DIRECTORY)) return STATUS_ACCESS_DENIED;
    if (length < fixed) return STATUS_INFO_LENGTH_MISMATCH;
    NTSTATUS status = cow_buffer(irp, length, &buffer);
    if (!NT_SUCCESS(status)) return status;
    COW_PACKET *packet = cow_packet();
    if (!packet) return STATUS_INSUFFICIENT_RESOURCES;

    KeAcquireGuardedMutex(&open->Cursor);
    BOOLEAN first = !open->Searched;
    if (first) status = cow_capture(open, stack->Parameters.QueryDirectory.FileName);
    if (stack->Flags & SL_RESTART_SCAN) open->NextEntry = 0;
    while (NT_SUCCESS(status)) {
        UNICODE_STRING name;
        status = cow_next(open, packet, &name);
        if (cow_ended(status)) status = first ? STATUS_NO_SUCH_FILE : STATUS_NO_MORE_FILES;
        if (!NT_SUCCESS(status)) break;
        if (open->Pattern.Length && !RtlIsNameInExpression(&open->Pattern, &name, TRUE, NULL)) {
            ++open->NextEntry;
            continue;
        }

        ULONG at = (used + 7) & ~7u, size = fixed + name.Length;
        if (at > length || size > length - at) {
            if (used) break;
            /* Not even one fits. Return its start, and leave the cursor there
             * so that a larger buffer gets all of it. */
            ULONG part = (length - fixed) & ~(ULONG)(sizeof(WCHAR) - 1);
            cow_entry(buffer, kind, fixed, &packet->Head.Reply, &name, part);
            irp->IoStatus.Information = fixed + part;
            status = STATUS_BUFFER_OVERFLOW;
            break;
        }
        RtlZeroMemory(buffer + used, at - used);
        cow_entry(buffer + at, kind, fixed, &packet->Head.Reply, &name, name.Length);
        if (last) *last = (ULONG)(buffer + at - (PUCHAR)last);
        last = (PULONG)(buffer + at);
        used = at + size;
        ++open->NextEntry;
        if (stack->Flags & SL_RETURN_SINGLE_ENTRY) break;
    }
    KeReleaseGuardedMutex(&open->Cursor);
    ExFreePoolWithTag(packet, COW_TAG);

    if (!used) return status;
    /* Whatever ended the scan will meet the next query. */
    irp->IoStatus.Information = used;
    return STATUS_SUCCESS;
}

static NTSTATUS cow_query_ea(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    ULONG length = stack->Parameters.QueryEa.Length, used = 0;
    PFILE_FULL_EA_INFORMATION last = NULL;
    PUCHAR buffer;
    if (!(open->Access & FILE_READ_EA)) return STATUS_ACCESS_DENIED;
    /* NtQueryEaFile refuses these too. */
    if (stack->Parameters.QueryEa.EaList || (stack->Flags & SL_INDEX_SPECIFIED)) return STATUS_NOT_SUPPORTED;
    NTSTATUS status = cow_buffer(irp, length, &buffer);
    if (!NT_SUCCESS(status)) return status;
    COW_PACKET *packet = cow_packet();
    if (!packet) return STATUS_INSUFFICIENT_RESOURCES;
    status = cow_list_ea(open, packet);
    BOOLEAN partial = status == STATUS_BUFFER_OVERFLOW;
    if (!packet->Head.Reply.DataBytes && !NT_ERROR(status)) status = STATUS_NO_EAS_ON_FILE;
    if (!NT_SUCCESS(status) && !(partial && status == STATUS_BUFFER_OVERFLOW)) goto done;

    KeAcquireGuardedMutex(&open->Cursor);
    if (stack->Flags & SL_RESTART_SCAN) open->NextEa = 0;
    status = STATUS_NO_MORE_EAS;
    /* cow_list_ea has checked every offset and length. */
    const FILE_FULL_EA_INFORMATION *ea = (PVOID)packet->Payload;
    for (ULONG index = 0;; ++index) {
        if (index >= open->NextEa) {
            ULONG at = (used + 3) & ~3u;
            ULONG size = FIELD_OFFSET(FILE_FULL_EA_INFORMATION, EaName) + ea->EaNameLength + 1 + ea->EaValueLength;
            if (at > length || size > length - at) {
                status = used ? STATUS_BUFFER_OVERFLOW : STATUS_BUFFER_TOO_SMALL;
                break;
            }
            PFILE_FULL_EA_INFORMATION info = (PVOID)(buffer + at);
            RtlZeroMemory(buffer + used, at - used);
            RtlCopyMemory(info, ea, size);
            info->NextEntryOffset = 0;
            if (last) last->NextEntryOffset = (ULONG)((PUCHAR)info - (PUCHAR)last);
            last = info;
            used = at + size;
            ++open->NextEa;
            status = STATUS_SUCCESS;
            if (stack->Flags & SL_RETURN_SINGLE_ENTRY) break;
        }
        if (!ea->NextEntryOffset) {
            if (partial) status = STATUS_BUFFER_OVERFLOW;
            break;
        }
        ea = (PVOID)((const UCHAR *)ea + ea->NextEntryOffset);
    }
    KeReleaseGuardedMutex(&open->Cursor);
    irp->IoStatus.Information = used;

done:
    ExFreePoolWithTag(packet, COW_TAG);
    return status;
}

static NTSTATUS cow_set_ea(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    ULONG length = stack->Parameters.SetEa.Length, error = 0;
    PUCHAR buffer;
    if (!(open->Access & FILE_WRITE_EA)) return STATUS_ACCESS_DENIED;
    /* Splitting a list would let only part of it be set. */
    if (length > COW_PAYLOAD) return STATUS_EA_TOO_LARGE;
    NTSTATUS status = cow_buffer(irp, length, &buffer);
    if (!NT_SUCCESS(status)) return status;
    COW_PACKET *packet = cow_packet();
    if (!packet) return STATUS_INSUFFICIENT_RESOURCES;
    RtlCopyMemory(packet->Payload, buffer, length);
    status = IoCheckEaBufferValidity((PFILE_FULL_EA_INFORMATION)packet->Payload, length, &error);
    if (NT_SUCCESS(status)) {
        cow_request(&packet->Head, CowSetEa, open);
        packet->Head.Request.DataBytes = length;
        status = cow_exchange(&packet->Head, packet->Payload);
        if (NT_WARNING(status)) error = min(packet->Head.Reply.Information, length);
    }
    /* The offset of the entry at fault. */
    if (NT_WARNING(status)) irp->IoStatus.Information = error;
    ExFreePoolWithTag(packet, COW_TAG);
    return status;
}

static NTSTATUS cow_query_volume(const COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    static const WCHAR title[] = L"CowFs"; /* Both the label and the type. */
    const ULONG titleBytes = sizeof(title) - sizeof(WCHAR);
    ULONG length = stack->Parameters.QueryVolume.Length, fixed;
    PUCHAR buffer;

    switch (stack->Parameters.QueryVolume.FsInformationClass) {
    case FileFsVolumeInformation: fixed = FIELD_OFFSET(FILE_FS_VOLUME_INFORMATION, VolumeLabel); break;
    case FileFsAttributeInformation: fixed = FIELD_OFFSET(FILE_FS_ATTRIBUTE_INFORMATION, FileSystemName); break;
    case FileFsDeviceInformation: fixed = sizeof(FILE_FS_DEVICE_INFORMATION); break;
    case FileFsSizeInformation: fixed = sizeof(FILE_FS_SIZE_INFORMATION); break;
    case FileFsFullSizeInformation: fixed = sizeof(FILE_FS_FULL_SIZE_INFORMATION); break;
    default: return STATUS_INVALID_INFO_CLASS;
    }
    if (length < fixed) return STATUS_INFO_LENGTH_MISMATCH;
    NTSTATUS status = cow_buffer(irp, length, &buffer);
    if (!NT_SUCCESS(status)) return status;
    FS_INFORMATION_CLASS kind = stack->Parameters.QueryVolume.FsInformationClass;
    COW_HEAD head;
    if (kind == FileFsSizeInformation || kind == FileFsFullSizeInformation) {
        cow_begin(&head, CowSpace, 0);
        head.Request.Volume = open->Volume;
        status = cow_exchange(&head, NULL);
        if (!NT_SUCCESS(status)) return status;
    }
    RtlZeroMemory(buffer, fixed);
    irp->IoStatus.Information = fixed;

    switch (kind) {
    case FileFsSizeInformation: {
        PFILE_FS_SIZE_INFORMATION info = (PVOID)buffer;
        info->TotalAllocationUnits.QuadPart = head.Reply.Size / COW_UNIT;
        info->AvailableAllocationUnits.QuadPart = head.Reply.Allocation / COW_UNIT;
        info->SectorsPerAllocationUnit = COW_UNIT / COW_SECTOR;
        info->BytesPerSector = COW_SECTOR;
        return STATUS_SUCCESS;
    }
    case FileFsFullSizeInformation: {
        PFILE_FS_FULL_SIZE_INFORMATION info = (PVOID)buffer;
        info->TotalAllocationUnits.QuadPart = head.Reply.Size / COW_UNIT;
        info->CallerAvailableAllocationUnits.QuadPart = head.Reply.Allocation / COW_UNIT;
        info->ActualAvailableAllocationUnits.QuadPart = head.Reply.Allocation / COW_UNIT;
        info->SectorsPerAllocationUnit = COW_UNIT / COW_SECTOR;
        info->BytesPerSector = COW_SECTOR;
        return STATUS_SUCCESS;
    }
    case FileFsDeviceInformation:
        ((PFILE_FS_DEVICE_INFORMATION)buffer)->DeviceType = FILE_DEVICE_DISK;
        ((PFILE_FS_DEVICE_INFORMATION)buffer)->Characteristics = cow_devices[open->Volume]->Characteristics;
        return STATUS_SUCCESS;
    case FileFsVolumeInformation:
        /* The volume has no serial number or creation time. */
        ((PFILE_FS_VOLUME_INFORMATION)buffer)->VolumeLabelLength = titleBytes;
        break;
    default: {
        PFILE_FS_ATTRIBUTE_INFORMATION info = (PVOID)buffer;
        info->FileSystemAttributes = FILE_CASE_PRESERVED_NAMES | FILE_UNICODE_ON_DISK | FILE_NAMED_STREAMS |
                                     FILE_SUPPORTS_HARD_LINKS | FILE_SUPPORTS_EXTENDED_ATTRIBUTES |
                                     FILE_SUPPORTS_SPARSE_FILES | FILE_SUPPORTS_REPARSE_POINTS;
        info->MaximumComponentNameLength = 255;
        info->FileSystemNameLength = titleBytes;
    }
    }
    ULONG part = min(titleBytes, (length - fixed) & ~(ULONG)(sizeof(WCHAR) - 1));
    RtlCopyMemory(buffer + fixed, title, part);
    irp->IoStatus.Information += part;
    return part < titleBytes ? STATUS_BUFFER_OVERFLOW : STATUS_SUCCESS;
}

/* One attempt at a request. After STATUS_PENDING the IRP may already be gone. */
static NTSTATUS cow_perform(PDEVICE_OBJECT device, PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    UCHAR major = stack->MajorFunction;
    COW_OPEN *open = cow_opened(file);
    NTSTATUS status;

    switch (major) {
    case IRP_MJ_CREATE: return cow_create(cow_drive(device), irp, stack);
    case IRP_MJ_CLEANUP:
        cow_cleanup(file);
        return STATUS_SUCCESS;
    case IRP_MJ_CLOSE:
        cow_close(file);
        return STATUS_SUCCESS;
    case IRP_MJ_READ:
    case IRP_MJ_WRITE:
        /* Paging may go on after the last handle is gone, until the close. */
        if (file && (irp->Flags & IRP_PAGING_IO)) open = file->FsContext2;
        break;
    }
    if (!open) return STATUS_FILE_CLOSED;

    switch (major) {
    case IRP_MJ_READ:
    case IRP_MJ_WRITE:
        if (!cow_mapped_io(irp, stack, open, &status)) status = cow_transfer(open, irp, stack);
        return status;
    case IRP_MJ_FLUSH_BUFFERS:
        status = cow_mapped_flush(file, open);
        return NT_SUCCESS(status) ? cow_simple(open, CowFlush, 0, 0) : status;
    case IRP_MJ_SET_INFORMATION:
        status = cow_set(open, irp, stack);
        /* Renames and deletions are what most notifications wait for. */
        cow_control_wake();
        return status;
    case IRP_MJ_DIRECTORY_CONTROL:
        if (stack->MinorFunction == IRP_MN_NOTIFY_CHANGE_DIRECTORY) return cow_control(open, irp, stack);
        return cow_directory(open, irp, stack);
    case IRP_MJ_LOCK_CONTROL:
    case IRP_MJ_FILE_SYSTEM_CONTROL: return cow_control(open, irp, stack);
    case IRP_MJ_QUERY_INFORMATION: return cow_query(open, irp, stack);
    case IRP_MJ_QUERY_EA: return cow_query_ea(open, irp, stack);
    case IRP_MJ_SET_EA: return cow_set_ea(open, irp, stack);
    case IRP_MJ_QUERY_VOLUME_INFORMATION: return cow_query_volume(open, irp, stack);
    default: return STATUS_INVALID_DEVICE_REQUEST;
    }
}

/* A request that met an oplock has changed nothing, and has let go of every lease
 * and lock on its way back here. So wait, and do it all again: by then even the
 * handle may be gone. */
static NTSTATUS NTAPI cow_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    ULONG delay = COW_POLL_FIRST;
    NTSTATUS status;
    do {
        irp->IoStatus.Information = 0;
        status = cow_perform(device, irp, stack);
        if (status == STATUS_PENDING) return status;
        if (status != STATUS_RETRY) break;
        irp->IoStatus.Information = 0;
        status = cow_await_break(irp, &delay);
    } while (NT_SUCCESS(status));
    irp->IoStatus.Status = status;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

/* Mount all of the drives or, after a failure, none. The I/O manager itself refuses
 * every major function not listed here, such as security and setting the label. */
static NTSTATUS NTAPI cow_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    static const UCHAR requests[] = {IRP_MJ_CREATE, IRP_MJ_CLEANUP, IRP_MJ_CLOSE, IRP_MJ_READ, IRP_MJ_WRITE,
        IRP_MJ_FLUSH_BUFFERS, IRP_MJ_QUERY_INFORMATION, IRP_MJ_SET_INFORMATION, IRP_MJ_DIRECTORY_CONTROL,
        IRP_MJ_QUERY_EA, IRP_MJ_SET_EA, IRP_MJ_QUERY_VOLUME_INFORMATION, IRP_MJ_LOCK_CONTROL,
        IRP_MJ_FILE_SYSTEM_CONTROL};
    static UNICODE_STRING names[COW_DRIVES] = {RTL_CONSTANT_STRING(L"\\Device\\RbtCowFs"),
        RTL_CONSTANT_STRING(L"\\Device\\RbtCowDocuments"), RTL_CONSTANT_STRING(L"\\Device\\RbtCowProfile")};
    static UNICODE_STRING letters[COW_DRIVES] = {RTL_CONSTANT_STRING(L"\\??\\W:"),
        RTL_CONSTANT_STRING(L"\\??\\D:"), RTL_CONSTANT_STRING(L"\\??\\P:")};
    NTSTATUS status = STATUS_SUCCESS;
    UNREFERENCED_PARAMETER(registryPath);
    driver->Flags |= DRVO_LEGACY_DRIVER;
    for (ULONG i = 0; i < RTL_NUMBER_OF(requests); ++i) driver->MajorFunction[requests[i]] = cow_dispatch;
    cow_control_init();
    cow_map_init();

    for (ULONG volume = 0; NT_SUCCESS(status) && volume < COW_DRIVES; ++volume) {
        PDEVICE_OBJECT device;
        /* P: is the profile of the game on G:. */
        if (volume == RbtCowProfile && !RbtGameCapacity(FALSE)) continue;
        status = IoCreateDevice(driver, 0, &names[volume], FILE_DEVICE_DISK_FILE_SYSTEM,
                                FILE_DEVICE_SECURE_OPEN, FALSE, &device);
        if (!NT_SUCCESS(status)) break;
        device->Flags |= DO_BUFFERED_IO;
        status = IoCreateSymbolicLink(&letters[volume], &names[volume]);
        if (NT_SUCCESS(status)) cow_devices[volume] = device;
        else IoDeleteDevice(device);
    }
    if (NT_SUCCESS(status)) {
        IopReadyDeviceObjects(driver);
        return status;
    }
    for (ULONG volume = 0; volume < COW_DRIVES; ++volume) {
        if (!cow_devices[volume]) continue;
        IoDeleteSymbolicLink(&letters[volume]);
        IoDeleteDevice(cow_devices[volume]);
        cow_devices[volume] = NULL;
    }
    return status;
}

/* An instance without the grant has none of these drives, and its window is never
 * touched. With it, RbtCowPrivate may have been using the window for some time. */
static BOOLEAN cow_start(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtCowFs");
    if (RbtCall(COW_AVAILABLE)) return TRUE;
    NTSTATUS status = cow_connect() ? IoCreateDriver(&name, cow_init) : STATUS_REVISION_MISMATCH;
    if (NT_SUCCESS(status)) DbgPrint("RBT CowFs: mounted W: D:%s\n", cow_devices[RbtCowProfile] ? " P:" : "");
    else DbgPrint("RBT CowFs: mount failed: 0x%08lx\n", (ULONG)status);
    return NT_SUCCESS(status);
}
