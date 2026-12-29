#pragma once
/* W:'s byte range locks, change notifications, oplocks, reparse points and sparse
 * files. Included only by cow_volume.h, after cow_buffer.
 *
 * The authority decides every outcome. A request it can't answer yet gets a
 * ticket, and one work item polls for the answer. After a request has been
 * pended only that worker completes it: cancellation, cleanup and unlocking just
 * mark it and queue the worker. So nothing is completed twice, and no cancel
 * routine has to reach the authority at DISPATCH_LEVEL.
 *
 * There is no thread of our own. While nothing is pended, no timer is set and no
 * work is queued, so nothing here can hold up the guest's shutdown.
 *
 * A lock belongs to a process, a file object and a key. The authority can release only
 * one lock at a time, and is not told when a process closes its last handle to a file
 * object that others still use. The locks granted here are therefore also listed here,
 * with their owners. */

enum {
    CowControlLock = 19,
    CowControlUnlock = 20,
    CowControlNotify = 21,
    CowControlOplock = 22,
    CowControlAcknowledge = 23,
    CowControlPoll = 24,
    CowControlCancel = 25,
    CowControlSetReparse = 26,
    CowControlGetReparse = 27,
    CowControlDeleteReparse = 28,
    CowControlSetSparse = 29,
    CowControlZero = 30,
    CowControlRanges = 31,
};

/* CowControlLock and CowControlUnlock: Options. */
#define COW_LOCK_IMMEDIATE 1u
#define COW_LOCK_EXCLUSIVE 2u

/* CowControlOplock: Access. */
#define COW_OPLOCK_LEVEL_1 1u
#define COW_OPLOCK_LEVEL_2 2u
#define COW_OPLOCK_BATCH 3u
#define COW_OPLOCK_FILTER 4u

/* CowControlAcknowledge: Options. */
#define COW_ACK_ACCEPT 0u  /* Keep level 2, if the break offered it. */
#define COW_ACK_NO_2 1u    /* Keep nothing. */
#define COW_ACK_CLOSING 2u /* A batch or filter owner is about to close. */

#define COW_CONTROL_MAX 65536u  /* The most that cow_control_exchange carries. */
#define COW_REPARSE_MAX 16384u
#define COW_REPARSE_HEADER 8u
#define COW_REPARSE_GUID_HEADER 24u /* For tags that aren't Microsoft's. */
#define COW_TAG_MOUNT_POINT 0xa0000003u
#define COW_TAG_SYMLINK 0xa000000cu

/* The worker's poll interval in ms. It backs off while nothing completes. */
#define COW_POLL_FIRST 10
#define COW_POLL_LAST 100

/* cow_exchange for payloads of up to COW_CONTROL_MAX bytes each way, in the same
 * buffer of `capacity` bytes. It too must allow STATUS_PENDING for ops 19-25. */
static NTSTATUS cow_control_exchange(COW_HEAD *head, PUCHAR payload, ULONG capacity);

/* A request sent to the authority, and afterwards perhaps the lock it obtained.
 * In nonpaged pool. */
typedef struct {
    LIST_ENTRY Link;    /* In cow_waits or cow_locks. */
    PFILE_OBJECT File;  /* The pended IRP, or cleanup still to come, keeps it. */
    ULONG64 Handle, Ticket;
    ULONG Volume, Op;

    PIRP Irp;
    BOOLEAN Detached;   /* The cancel routine has run, or never will. */
    BOOLEAN Aborted;    /* Finish with Abort, unless it's already done. */
    BOOLEAN Done;       /* Status and Information hold the outcome. */
    BOOLEAN Immediate;  /* The authority may not pend this. */
    NTSTATUS Abort, Status;
    ULONG_PTR Information;

    PUCHAR Buffer;      /* Notify: resident, and lives as long as the IRP. */
    PUCHAR Data;        /* The payload. The IRP owns it if it is Buffer. */
    ULONG Capacity;

    PEPROCESS Process;  /* Lock: its owner, or NULL. The reference, which cow_wait_free
                         * drops, keeps its id from being given to another process. */
    ULONG64 Start, Length;
    ULONG Key;
    BOOLEAN Exclusive;
} COW_WAIT;

static KSPIN_LOCK cow_control_lock; /* Covers all of these and the abort fields. */
static LIST_ENTRY cow_waits;        /* Only the worker removes entries. */
static LIST_ENTRY cow_locks;
static WORK_QUEUE_ITEM cow_work;
static KTIMER cow_timer;
static KDPC cow_timer_dpc;
static LONG cow_delay;
static BOOLEAN cow_busy;            /* cow_work is queued or running. */
static BOOLEAN cow_again;           /* Look once more before it ends. */

/* Queue the worker if anything is pended. At IRQL <= DISPATCH_LEVEL. */
static VOID cow_schedule(BOOLEAN reset)
{
    BOOLEAN queue = FALSE;
    KIRQL irql;
    KeAcquireSpinLock(&cow_control_lock, &irql);
    if (!IsListEmpty(&cow_waits)) {
        if (reset) cow_delay = COW_POLL_FIRST;
        cow_again = TRUE;
        queue = !cow_busy;
        cow_busy = TRUE;
    }
    KeReleaseSpinLock(&cow_control_lock, irql);
    if (queue) ExQueueWorkItem(&cow_work, DelayedWorkQueue);
}

/* Have the worker look at once. Without pended requests this does nothing, so it
 * is cheap enough to call after any operation that could complete one. */
static VOID cow_control_wake(VOID)
{
    cow_schedule(TRUE);
}

static VOID cow_control_begin(COW_HEAD *head, ULONG op, ULONG64 handle, ULONG volume)
{
    cow_begin(head, op, handle);
    head->Request.Volume = volume;
}

/* A payload buffer must hold both `capacity` and COW_PAYLOAD bytes, since
 * cow_exchange isn't told its size. See cow_payload. */
static NTSTATUS cow_control_send(COW_HEAD *head, PUCHAR payload, ULONG capacity)
{
    return capacity > COW_PAYLOAD ? cow_control_exchange(head, payload, capacity) : cow_exchange(head, payload);
}

/* Charged to the caller, who can pend any number of requests. */
static PVOID cow_quota(SIZE_T bytes)
{
    PVOID block = ExAllocatePoolWithQuotaTag(NonPagedPool | POOL_QUOTA_FAIL_INSTEAD_OF_RAISE, bytes, COW_TAG);
    if (block) RtlZeroMemory(block, bytes);
    return block;
}

static PUCHAR cow_payload(ULONG capacity)
{
    return cow_quota(max(capacity, COW_PAYLOAD));
}

static COW_WAIT *cow_wait(const COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack, ULONG op)
{
    COW_WAIT *wait = cow_quota(sizeof(*wait));
    if (!wait) return NULL;
    wait->File = stack->FileObject;
    wait->Handle = open->Handle;
    wait->Volume = open->Volume;
    wait->Op = op;
    wait->Irp = irp;
    return wait;
}

/* At PASSIVE_LEVEL and without cow_control_lock: this can be a process's last reference. */
static VOID cow_wait_free(COW_WAIT *wait)
{
    if (wait->Process) ObDereferenceObject(wait->Process);
    if (wait->Data && wait->Data != wait->Buffer) ExFreePoolWithTag(wait->Data, COW_TAG);
    ExFreePoolWithTag(wait, COW_TAG);
}

/* With cow_control_lock held. The first reason stands. */
static VOID cow_abort(COW_WAIT *wait, NTSTATUS status)
{
    if (wait->Aborted) return;
    wait->Aborted = TRUE;
    wait->Abort = status;
}

/* What closing the last handle does to a pended request. */
static NTSTATUS cow_closed_status(const COW_WAIT *wait)
{
    switch (wait->Op) {
    case CowControlLock: return STATUS_RANGE_NOT_LOCKED;
    case CowControlNotify: return STATUS_NOTIFY_CLEANUP;
    default: return STATUS_SUCCESS; /* An oplock is broken to none. */
    }
}

static VOID NTAPI cow_cancel(PDEVICE_OBJECT device, PIRP irp)
{
    /* The worker can't free this before Detached is set. */
    COW_WAIT *wait = irp->Tail.Overlay.DriverContext[0];
    KIRQL irql;
    UNREFERENCED_PARAMETER(device);
    IoReleaseCancelSpinLock(irp->CancelIrql);
    KeAcquireSpinLock(&cow_control_lock, &irql);
    cow_abort(wait, STATUS_CANCELLED);
    wait->Detached = TRUE;
    KeReleaseSpinLock(&cow_control_lock, irql);
    /* The IRP and its record may already be gone. */
    cow_control_wake();
}

static BOOLEAN cow_notify_valid(const UCHAR *data, ULONG length)
{
    const ULONG fixed = FIELD_OFFSET(FILE_NOTIFY_INFORMATION, FileName);
    for (ULONG at = 0;;) {
        const FILE_NOTIFY_INFORMATION *info = (PVOID)(data + at);
        ULONG left = length - at;
        if (left < fixed || info->FileNameLength % sizeof(WCHAR) || info->FileNameLength > left - fixed) return FALSE;
        ULONG next = info->NextEntryOffset;
        if (!next) return TRUE;
        if (next % sizeof(ULONG) || next < fixed + info->FileNameLength || next > left) return FALSE;
        at += next;
    }
}

/* Turn the authority's final answer into the IRP's. */
static VOID cow_judge(COW_WAIT *wait, const COW_REPLY *reply, NTSTATUS status)
{
    ULONG_PTR information = 0;
    switch (wait->Op) {
    case CowControlNotify:
        /* The changes didn't fit, or were lost: the caller must list the
         * directory again. A caller without a buffer always gets this. */
        if (status == STATUS_BUFFER_OVERFLOW || status == STATUS_BUFFER_TOO_SMALL ||
            (NT_SUCCESS(status) && !reply->DataBytes)) {
            status = STATUS_NOTIFY_ENUM_DIR;
        } else if (NT_SUCCESS(status)) {
            if (reply->NameBytes || reply->DataBytes > wait->Capacity ||
                !cow_notify_valid(wait->Data, reply->DataBytes)) {
                status = STATUS_DRIVER_INTERNAL_ERROR;
                break;
            }
            information = reply->DataBytes;
            if (wait->Data != wait->Buffer) RtlCopyMemory(wait->Buffer, wait->Data, information);
        }
        break;
    case CowControlOplock:
    case CowControlAcknowledge:
        if (!NT_SUCCESS(status)) break;
        information = reply->Information;
        /* An acknowledgement that keeps no oplock has no break to report. One
         * that was pended is the level 2 oplock, and ends with its break. */
        if (information != FILE_OPLOCK_BROKEN_TO_LEVEL_2 && information != FILE_OPLOCK_BROKEN_TO_NONE &&
            (information || wait->Op == CowControlOplock || wait->Ticket)) {
            information = 0;
            status = STATUS_DRIVER_INTERNAL_ERROR;
        }
        break;
    }
    wait->Status = status;
    wait->Information = information;
    wait->Done = TRUE;
}

static NTSTATUS cow_unlock(const COW_WAIT *lock)
{
    COW_HEAD head;
    cow_control_begin(&head, CowControlUnlock, lock->Handle, lock->Volume);
    /* The worker may be running this, so not the current process. */
    head.Request.Related = cow_owner(lock->Process);
    head.Request.Offset = lock->Start;
    head.Request.Creation = lock->Length;
    head.Request.Access = lock->Key;
    head.Request.Options = lock->Exclusive ? COW_LOCK_EXCLUSIVE : 0;
    return cow_exchange(&head, NULL);
}

/* Ask for a ticket's outcome, cancelling it first if `cancel`. The cancel's own
 * status says whether it was in time, but so does the poll after it: that gives
 * STATUS_CANCELLED or the completed result, and uses up the ticket. */
static NTSTATUS cow_poll(const COW_WAIT *wait, COW_HEAD *head, BOOLEAN cancel)
{
    if (cancel) {
        cow_control_begin(head, CowControlCancel, wait->Handle, wait->Volume);
        head->Request.Related = wait->Ticket;
        cow_exchange(head, NULL);
    }
    cow_control_begin(head, CowControlPoll, wait->Handle, wait->Volume);
    head->Request.Related = wait->Ticket;
    head->Request.Length = wait->Capacity;
    NTSTATUS status = cow_control_send(head, wait->Data, wait->Capacity);
    return cancel && status == STATUS_PENDING ? STATUS_CANCELLED : status;
}

/* Send a request, and pend the IRP if the authority does. This consumes the
 * record. After STATUS_PENDING the IRP belongs to the worker. */
static NTSTATUS cow_submit(COW_WAIT *wait, COW_HEAD *head)
{
    PIRP irp = wait->Irp;
    KIRQL irql;
    NTSTATUS status = cow_control_send(head, wait->Data, wait->Capacity);

    if (status != STATUS_PENDING) {
        cow_judge(wait, &head->Reply, status);
        status = wait->Status;
        irp->IoStatus.Information = wait->Information;
        BOOLEAN keep = FALSE;
        if (wait->Op == CowControlLock && status == STATUS_SUCCESS) {
            wait->Irp = NULL;
            KeAcquireSpinLock(&cow_control_lock, &irql);
            /* Cleanup has already dropped the locks of a closed handle. */
            keep = !(wait->File->Flags & FO_CLEANUP_COMPLETE);
            if (keep) InsertTailList(&cow_locks, &wait->Link);
            KeReleaseSpinLock(&cow_control_lock, irql);
        }
        if (!keep) cow_wait_free(wait);
        return status;
    }

    wait->Ticket = head->Reply.Id;
    if (!wait->Ticket || wait->Immediate) {
        if (wait->Ticket) cow_poll(wait, head, TRUE);
        cow_wait_free(wait);
        return STATUS_DRIVER_INTERNAL_ERROR;
    }
    irp->Tail.Overlay.DriverContext[0] = wait;
    KeAcquireSpinLock(&cow_control_lock, &irql);
    IoMarkIrpPending(irp);
    InsertTailList(&cow_waits, &wait->Link);
    /* Another thread can close the handle during the exchange. */
    if (wait->File->Flags & FO_CLEANUP_COMPLETE) cow_abort(wait, cow_closed_status(wait));
    IoSetCancelRoutine(irp, cow_cancel);
    /* Cancelled before that: take the routine back, unless it is on its way. */
    if (irp->Cancel && IoSetCancelRoutine(irp, NULL)) {
        cow_abort(wait, STATUS_CANCELLED);
        wait->Detached = TRUE;
    }
    KeReleaseSpinLock(&cow_control_lock, irql);
    cow_control_wake();
    return STATUS_PENDING;
}

/* Worker only. Complete the IRP, unless its cancel routine is still running. That
 * queues the worker again when it's done. */
static BOOLEAN cow_finish(COW_WAIT *wait)
{
    PIRP irp = wait->Irp;
    KIRQL irql;
    KeAcquireSpinLock(&cow_control_lock, &irql);
    if (!IoSetCancelRoutine(irp, NULL) && !wait->Detached) {
        KeReleaseSpinLock(&cow_control_lock, irql);
        return FALSE;
    }
    RemoveEntryList(&wait->Link);
    NTSTATUS status = wait->Status;
    ULONG_PTR information = wait->Information;
    BOOLEAN granted = wait->Op == CowControlLock && status == STATUS_SUCCESS;
    /* A lock can win against a cancel, but not against its owner's unlocking of
     * everything or the end of the handle. */
    BOOLEAN revoked = granted && wait->Aborted && wait->Abort != STATUS_CANCELLED;
    BOOLEAN keep = granted && !revoked;
    if (keep) {
        /* List it first: the owner may unlock as soon as the IRP completes. */
        wait->Irp = NULL;
        InsertTailList(&cow_locks, &wait->Link);
    }
    KeReleaseSpinLock(&cow_control_lock, irql);

    if (revoked) {
        cow_unlock(wait);
        status = wait->Abort;
    }
    if (!keep) cow_wait_free(wait);
    irp->IoStatus.Status = status;
    irp->IoStatus.Information = information;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return TRUE;
}

/* Worker only. TRUE once the request is complete and its record has moved on. */
static BOOLEAN cow_settle(COW_WAIT *wait)
{
    COW_HEAD head;
    KIRQL irql;
    if (wait->Done) return cow_finish(wait);

    KeAcquireSpinLock(&cow_control_lock, &irql);
    BOOLEAN aborted = wait->Aborted;
    KeReleaseSpinLock(&cow_control_lock, irql);
    NTSTATUS status = cow_poll(wait, &head, aborted);
    if (status == STATUS_PENDING) return FALSE;
    cow_judge(wait, &head.Reply, status);
    if (aborted && wait->Status != STATUS_SUCCESS) {
        wait->Status = wait->Abort;
        /* Only an oplock is aborted with success. */
        wait->Information = NT_SUCCESS(wait->Abort) && wait->Op != CowControlNotify ? FILE_OPLOCK_BROKEN_TO_NONE : 0;
    }
    return cow_finish(wait);
}

/* Visit each pended request once. No lock is held across an exchange: entries are
 * only added at the tail, and only this worker removes them. TRUE if any ended. */
static BOOLEAN cow_scan(VOID)
{
    BOOLEAN progress = FALSE;
    KIRQL irql;
    KeAcquireSpinLock(&cow_control_lock, &irql);
    PLIST_ENTRY link = cow_waits.Flink;
    KeReleaseSpinLock(&cow_control_lock, irql);
    while (link != &cow_waits) {
        KeAcquireSpinLock(&cow_control_lock, &irql);
        PLIST_ENTRY next = link->Flink;
        KeReleaseSpinLock(&cow_control_lock, irql);
        if (cow_settle(CONTAINING_RECORD(link, COW_WAIT, Link))) progress = TRUE;
        link = next;
    }
    return progress;
}

/* The authority can't interrupt NT, so a pended request has to be polled for.
 * cow_busy keeps this to one instance, on any of the executive's workers. */
static VOID NTAPI cow_worker(PVOID context)
{
    KIRQL irql;
    UNREFERENCED_PARAMETER(context);
    for (;;) {
        KeAcquireSpinLock(&cow_control_lock, &irql);
        cow_again = FALSE;
        KeReleaseSpinLock(&cow_control_lock, irql);
        BOOLEAN progress = cow_scan();
        KeAcquireSpinLock(&cow_control_lock, &irql);
        if (progress) cow_delay = COW_POLL_FIRST;
        if (!cow_again || IsListEmpty(&cow_waits)) break;
        KeReleaseSpinLock(&cow_control_lock, irql);
    }
    if (IsListEmpty(&cow_waits)) {
        KeCancelTimer(&cow_timer);
    } else {
        LARGE_INTEGER due;
        due.QuadPart = -10000LL * cow_delay;
        KeSetTimer(&cow_timer, due, &cow_timer_dpc);
        cow_delay = min(cow_delay * 2, COW_POLL_LAST);
    }
    /* Once the lock is released the item can be queued again. */
    cow_busy = FALSE;
    KeReleaseSpinLock(&cow_control_lock, irql);
}

static VOID NTAPI cow_tick(PKDPC dpc, PVOID context, PVOID first, PVOID second)
{
    UNREFERENCED_PARAMETER(dpc);
    UNREFERENCED_PARAMETER(context);
    UNREFERENCED_PARAMETER(first);
    UNREFERENCED_PARAMETER(second);
    cow_schedule(FALSE);
}

/* Call once from cow_init, before the device can be opened. This starts nothing,
 * and can't fail. */
static VOID cow_control_init(VOID)
{
    KeInitializeSpinLock(&cow_control_lock);
    InitializeListHead(&cow_waits);
    InitializeListHead(&cow_locks);
    ExInitializeWorkItem(&cow_work, cow_worker, NULL);
    KeInitializeTimer(&cow_timer);
    KeInitializeDpc(&cow_timer_dpc, cow_tick, NULL);
    cow_delay = COW_POLL_FIRST;
}

/* Call from cow_cleanup, after it sets FO_CLEANUP_COMPLETE and before it sends
 * CowCleanup, which drops the authority's side of the locks and oplocks. */
static VOID cow_control_cleanup(PFILE_OBJECT file)
{
    LIST_ENTRY dropped;
    PLIST_ENTRY link, next;
    KIRQL irql;
    InitializeListHead(&dropped);
    KeAcquireSpinLock(&cow_control_lock, &irql);
    for (link = cow_waits.Flink; link != &cow_waits; link = link->Flink) {
        COW_WAIT *wait = CONTAINING_RECORD(link, COW_WAIT, Link);
        if (wait->File == file) cow_abort(wait, cow_closed_status(wait));
    }
    for (link = cow_locks.Flink; link != &cow_locks; link = next) {
        next = link->Flink;
        if (CONTAINING_RECORD(link, COW_WAIT, Link)->File != file) continue;
        RemoveEntryList(link);
        InsertTailList(&dropped, link);
    }
    KeReleaseSpinLock(&cow_control_lock, irql);
    while (!IsListEmpty(&dropped))
        cow_wait_free(CONTAINING_RECORD(RemoveHeadList(&dropped), COW_WAIT, Link));
    cow_control_wake();
}

/* Take one of the process's locks off the list. NULL matches any key or range. */
static COW_WAIT *cow_take_lock(PFILE_OBJECT file, PEPROCESS process, const ULONG *key,
                               const ULONG64 *start, const ULONG64 *length)
{
    COW_WAIT *found = NULL;
    KIRQL irql;
    KeAcquireSpinLock(&cow_control_lock, &irql);
    for (PLIST_ENTRY link = cow_locks.Flink; link != &cow_locks; link = link->Flink) {
        COW_WAIT *lock = CONTAINING_RECORD(link, COW_WAIT, Link);
        if (lock->File != file || lock->Process != process || (key && lock->Key != *key) ||
            (start && lock->Start != *start) || (length && lock->Length != *length)) continue;
        RemoveEntryList(link);
        found = lock;
        break;
    }
    KeReleaseSpinLock(&cow_control_lock, irql);
    return found;
}

static NTSTATUS cow_lock_control(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    PEPROCESS process = cow_requestor(irp);
    ULONG key = stack->Parameters.LockControl.Key;
    ULONG64 start = stack->Parameters.LockControl.ByteOffset.QuadPart, length;
    NTSTATUS status;
    COW_WAIT *lock;
    COW_HEAD head;
    KIRQL irql;
    if (open->Directory) return STATUS_INVALID_PARAMETER;

    switch (stack->MinorFunction) {
    case IRP_MN_LOCK:
        /* The I/O manager has captured the length. */
        length = stack->Parameters.LockControl.Length->QuadPart;
        if (length && start + (length - 1) < start) return STATUS_INVALID_LOCK_RANGE;
        lock = cow_wait(open, irp, stack, CowControlLock);
        if (!lock) return STATUS_INSUFFICIENT_RESOURCES;
        if (process) ObReferenceObject(process);
        lock->Process = process;
        lock->Start = start;
        lock->Length = length;
        lock->Key = key;
        lock->Exclusive = (stack->Flags & SL_EXCLUSIVE_LOCK) != 0;
        cow_control_begin(&head, CowControlLock, open->Handle, open->Volume);
        head.Request.Related = cow_owner(process);
        head.Request.Offset = start;
        head.Request.Creation = length;
        head.Request.Access = key;
        head.Request.Options = (stack->Flags & SL_FAIL_IMMEDIATELY ? COW_LOCK_IMMEDIATE : 0) |
                               (lock->Exclusive ? COW_LOCK_EXCLUSIVE : 0);
        return cow_submit(lock, &head);

    case IRP_MN_UNLOCK_SINGLE:
        length = stack->Parameters.LockControl.Length->QuadPart;
        lock = cow_take_lock(file, process, &key, &start, &length);
        if (!lock) return STATUS_RANGE_NOT_LOCKED;
        status = cow_unlock(lock);
        cow_wait_free(lock);
        break;

    case IRP_MN_UNLOCK_ALL:
    case IRP_MN_UNLOCK_ALL_BY_KEY: {
        const ULONG *match = stack->MinorFunction == IRP_MN_UNLOCK_ALL_BY_KEY ? &key : NULL;
        /* Those still waiting first, or an unlock here could grant one. */
        KeAcquireSpinLock(&cow_control_lock, &irql);
        for (PLIST_ENTRY link = cow_waits.Flink; link != &cow_waits; link = link->Flink) {
            COW_WAIT *wait = CONTAINING_RECORD(link, COW_WAIT, Link);
            if (wait->Op == CowControlLock && wait->File == file && wait->Process == process &&
                (!match || wait->Key == *match)) cow_abort(wait, STATUS_RANGE_NOT_LOCKED);
        }
        KeReleaseSpinLock(&cow_control_lock, irql);
        status = STATUS_RANGE_NOT_LOCKED;
        while ((lock = cow_take_lock(file, process, match, NULL, NULL)) != NULL) {
            NTSTATUS result = cow_unlock(lock);
            cow_wait_free(lock);
            if (status == STATUS_RANGE_NOT_LOCKED || !NT_SUCCESS(result)) status = result;
        }
        break;
    }
    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
    cow_control_wake();
    return status;
}

static DECLSPEC_NOINLINE NTSTATUS cow_probe_write(PVOID buffer, ULONG length)
{
    NTSTATUS status = STATUS_SUCCESS;
    _SEH2_TRY
    {
        ProbeForWrite(buffer, length, sizeof(ULONG));
    }
    _SEH2_EXCEPT(EXCEPTION_EXECUTE_HANDLER)
    {
        status = _SEH2_GetExceptionCode();
    }
    _SEH2_END;
    return status;
}

/* The worker runs in another address space, long after this call. If the IRP has
 * only a user address, give it a system buffer: the I/O manager then copies the
 * result out in the caller's own context, guarded, and frees the buffer. That also
 * holds if the request fails here. */
static NTSTATUS cow_notify_buffer(COW_WAIT *wait, ULONG length)
{
    PIRP irp = wait->Irp;
    if (irp->MdlAddress || irp->AssociatedIrp.SystemBuffer) {
        NTSTATUS status = cow_buffer(irp, length, &wait->Buffer);
        if (!NT_SUCCESS(status)) return status;
        wait->Data = cow_payload(wait->Capacity);
        return wait->Data ? STATUS_SUCCESS : STATUS_INSUFFICIENT_RESOURCES;
    }
    if (!irp->UserBuffer) return STATUS_INVALID_USER_BUFFER;
    if (irp->RequestorMode != KernelMode) {
        NTSTATUS status = cow_probe_write(irp->UserBuffer, length);
        if (!NT_SUCCESS(status)) return status;
    }
    PUCHAR buffer = cow_payload(wait->Capacity);
    if (!buffer) return STATUS_INSUFFICIENT_RESOURCES;
    irp->AssociatedIrp.SystemBuffer = buffer;
    irp->Flags |= IRP_BUFFERED_IO | IRP_DEALLOCATE_BUFFER | IRP_INPUT_OPERATION;
    wait->Buffer = wait->Data = buffer;
    return STATUS_SUCCESS;
}

static NTSTATUS cow_notify(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    ULONG length = stack->Parameters.NotifyDirectory.Length;
    COW_HEAD head;
    if (!open->Directory) return STATUS_INVALID_PARAMETER;
    if (!(open->Access & FILE_LIST_DIRECTORY)) return STATUS_ACCESS_DENIED;
    COW_WAIT *wait = cow_wait(open, irp, stack, CowControlNotify);
    if (!wait) return STATUS_INSUFFICIENT_RESOURCES;
    wait->Capacity = min(length, COW_CONTROL_MAX);
    if (length) {
        NTSTATUS status = cow_notify_buffer(wait, length);
        if (!NT_SUCCESS(status)) {
            cow_wait_free(wait);
            return status;
        }
    }
    cow_control_begin(&head, CowControlNotify, open->Handle, open->Volume);
    head.Request.Access = stack->Parameters.NotifyDirectory.CompletionFilter;
    head.Request.Flag = (stack->Flags & SL_WATCH_TREE) != 0;
    head.Request.Length = wait->Capacity;
    return cow_submit(wait, &head);
}

/* A granted oplock is a pended IRP, which completes when the oplock breaks. Only
 * then can its owner acknowledge the break. If the owner accepts level 2, the
 * acknowledgement is pended in turn, with a ticket of its own, and is then the
 * level 2 oplock. The other acknowledgements are answered at once. */
static NTSTATUS cow_oplock(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack, ULONG op, ULONG level, ULONG options)
{
    COW_HEAD head;
    if (open->Directory) return STATUS_INVALID_PARAMETER;
    /* A synchronous caller would wait for the break it has to acknowledge. */
    if (IoIsOperationSynchronous(irp)) {
        if (op == CowControlOplock) return STATUS_OPLOCK_NOT_GRANTED;
        /* Nor can it wait for the end of level 2, so keep nothing. */
        if (options == COW_ACK_ACCEPT) options = COW_ACK_NO_2;
    }
    /* Information is a break level here, not a byte count. Without this the I/O
     * manager would copy that many bytes to the caller, from a buffer which may
     * be shorter. */
    irp->Flags &= ~IRP_INPUT_OPERATION;
    COW_WAIT *wait = cow_wait(open, irp, stack, op);
    if (!wait) return STATUS_INSUFFICIENT_RESOURCES;
    wait->Immediate = op == CowControlAcknowledge && options != COW_ACK_ACCEPT;
    cow_control_begin(&head, op, open->Handle, open->Volume);
    head.Request.Access = level;
    head.Request.Options = options;
    NTSTATUS status = cow_submit(wait, &head);
    /* An acknowledgement can let others proceed. */
    if (op == CowControlAcknowledge) cow_control_wake();
    return status;
}

/* Every kind of reparse buffer starts like this. The path names of the two kinds
 * that have them are given by byte offsets from the end of their fields. */
typedef struct {
    ULONG Tag;
    USHORT Bytes, Reserved;
    USHORT SubstituteOffset, SubstituteBytes, PrintOffset, PrintBytes;
} COW_REPARSE;

C_ASSERT(FIELD_OFFSET(COW_REPARSE, SubstituteOffset) == COW_REPARSE_HEADER);

static BOOLEAN cow_reparse_name(ULONG offset, ULONG bytes, ULONG space)
{
    return !(offset % sizeof(WCHAR)) && !(bytes % sizeof(WCHAR)) && offset <= space && bytes <= space - offset;
}

static NTSTATUS cow_reparse_valid(const UCHAR *data, ULONG length, BOOLEAN deleting)
{
    const COW_REPARSE *point = (PVOID)data;
    if (length < COW_REPARSE_HEADER || length > COW_REPARSE_MAX) return STATUS_IO_REPARSE_DATA_INVALID;
    /* 0 and 1 are reserved, and so are these bits. */
    if ((point->Tag & 0x0fff0000u) || point->Tag <= 1) return STATUS_IO_REPARSE_TAG_INVALID;
    ULONG header = point->Tag & 0x80000000u ? COW_REPARSE_HEADER : COW_REPARSE_GUID_HEADER;
    if (length < header || point->Bytes != length - header) return STATUS_IO_REPARSE_DATA_INVALID;
    if (deleting) return point->Bytes ? STATUS_IO_REPARSE_DATA_INVALID : STATUS_SUCCESS;

    if (point->Tag == COW_TAG_MOUNT_POINT || point->Tag == COW_TAG_SYMLINK) {
        /* A symbolic link also has a flags field before its names. */
        ULONG fields = point->Tag == COW_TAG_SYMLINK ? 12 : 8;
        if (point->Bytes < fields || !point->SubstituteBytes ||
            !cow_reparse_name(point->SubstituteOffset, point->SubstituteBytes, point->Bytes - fields) ||
            !cow_reparse_name(point->PrintOffset, point->PrintBytes, point->Bytes - fields))
            return STATUS_IO_REPARSE_DATA_INVALID;
    }
    return STATUS_SUCCESS;
}

static NTSTATUS cow_change_reparse(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack, ULONG op)
{
    const UCHAR *input = irp->AssociatedIrp.SystemBuffer;
    ULONG length = stack->Parameters.FileSystemControl.InputBufferLength;
    COW_HEAD head;
    if (!(open->Access & (FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES))) return STATUS_ACCESS_DENIED;
    if (!input || stack->Parameters.FileSystemControl.OutputBufferLength) return STATUS_INVALID_PARAMETER;
    NTSTATUS status = cow_reparse_valid(input, length, op == CowControlDeleteReparse);
    if (!NT_SUCCESS(status)) return status;
    if (op == CowControlSetReparse && !open->Directory && ((const COW_REPARSE *)input)->Tag == COW_TAG_MOUNT_POINT)
        return STATUS_NOT_A_DIRECTORY;

    PUCHAR payload = cow_payload(length);
    if (!payload) return STATUS_INSUFFICIENT_RESOURCES;
    RtlCopyMemory(payload, input, length);
    cow_control_begin(&head, op, open->Handle, open->Volume);
    head.Request.DataBytes = length;
    status = cow_control_send(&head, payload, length);
    ExFreePoolWithTag(payload, COW_TAG);
    return status;
}

/* Always ask for all of it. A short buffer gets the start, and a warning. */
static NTSTATUS cow_get_reparse(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    ULONG length = stack->Parameters.FileSystemControl.OutputBufferLength;
    COW_HEAD head;
    if (length < COW_REPARSE_HEADER) return STATUS_BUFFER_TOO_SMALL;
    if (!irp->AssociatedIrp.SystemBuffer) return STATUS_INVALID_USER_BUFFER;
    PUCHAR payload = cow_payload(COW_REPARSE_MAX);
    if (!payload) return STATUS_INSUFFICIENT_RESOURCES;
    cow_control_begin(&head, CowControlGetReparse, open->Handle, open->Volume);
    head.Request.Length = COW_REPARSE_MAX;
    NTSTATUS status = cow_control_send(&head, payload, COW_REPARSE_MAX);
    if (NT_SUCCESS(status)) {
        ULONG bytes = head.Reply.DataBytes, part = min(bytes, length);
        if (head.Reply.NameBytes || !NT_SUCCESS(cow_reparse_valid(payload, bytes, FALSE))) {
            status = STATUS_DRIVER_INTERNAL_ERROR;
        } else {
            RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, payload, part);
            irp->IoStatus.Information = part;
            if (part < bytes) status = STATUS_BUFFER_OVERFLOW;
        }
    }
    ExFreePoolWithTag(payload, COW_TAG);
    return status;
}

static NTSTATUS cow_set_sparse(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    const BOOLEAN *sparse = irp->AssociatedIrp.SystemBuffer;
    COW_HEAD head;
    if (open->Directory) return STATUS_INVALID_PARAMETER;
    if (!(open->Access & (FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES))) return STATUS_ACCESS_DENIED;
    cow_control_begin(&head, CowControlSetSparse, open->Handle, open->Volume);
    /* Without a FILE_SET_SPARSE_BUFFER, which is one BOOLEAN, it means yes. */
    head.Request.Flag = !stack->Parameters.FileSystemControl.InputBufferLength || !sparse || *sparse;
    return cow_exchange(&head, NULL);
}

static NTSTATUS cow_zero(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    /* FILE_ZERO_DATA_INFORMATION: the first byte, and the one after the last. */
    const LARGE_INTEGER *range = irp->AssociatedIrp.SystemBuffer;
    COW_HEAD head;
    if (open->Directory) return STATUS_INVALID_PARAMETER;
    if (!(open->Access & FILE_WRITE_DATA)) return STATUS_ACCESS_DENIED;
    if (!range || stack->Parameters.FileSystemControl.InputBufferLength < 2 * sizeof(*range) ||
        range[0].QuadPart < 0 || range[1].QuadPart < range[0].QuadPart) return STATUS_INVALID_PARAMETER;
    if (range[0].QuadPart == range[1].QuadPart) return STATUS_SUCCESS;
    cow_control_begin(&head, CowControlZero, open->Handle, open->Volume);
    head.Request.Related = cow_owner(cow_requestor(irp));
    head.Request.Offset = range[0].QuadPart;
    head.Request.Creation = range[1].QuadPart - range[0].QuadPart;
    NTSTATUS status = cow_exchange(&head, NULL);
    cow_control_wake();
    return status;
}

/* METHOD_NEITHER, so both buffers are the caller's own addresses. This never
 * pends: each is copied once, guarded, in the caller's context. */
static NTSTATUS cow_ranges(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    BOOLEAN probe = irp->RequestorMode != KernelMode;
    LARGE_INTEGER range[2]; /* FILE_ALLOCATED_RANGE_BUFFER: offset and length. */
    ULONG capacity = min(stack->Parameters.FileSystemControl.OutputBufferLength, COW_CONTROL_MAX);
    COW_HEAD head;
    if (open->Directory) return STATUS_INVALID_PARAMETER;
    if (!(open->Access & FILE_READ_DATA)) return STATUS_ACCESS_DENIED;
    if (stack->Parameters.FileSystemControl.InputBufferLength < sizeof(range) ||
        !stack->Parameters.FileSystemControl.Type3InputBuffer) return STATUS_INVALID_PARAMETER;
    NTSTATUS status = game_copy(range, stack->Parameters.FileSystemControl.Type3InputBuffer, sizeof(range),
                                FALSE, probe);
    if (!NT_SUCCESS(status)) return status;
    if (range[0].QuadPart < 0 || range[1].QuadPart < 0 || range[0].QuadPart > MAXLONGLONG - range[1].QuadPart)
        return STATUS_INVALID_PARAMETER;
    if (!range[1].QuadPart) return STATUS_SUCCESS;
    capacity -= capacity % sizeof(range);
    if (!capacity) return STATUS_BUFFER_TOO_SMALL;
    if (!irp->UserBuffer) return STATUS_INVALID_USER_BUFFER;

    PUCHAR payload = cow_payload(capacity);
    if (!payload) return STATUS_INSUFFICIENT_RESOURCES;
    cow_control_begin(&head, CowControlRanges, open->Handle, open->Volume);
    head.Request.Offset = range[0].QuadPart;
    head.Request.Creation = range[1].QuadPart;
    head.Request.Length = capacity;
    status = cow_control_send(&head, payload, capacity);
    /* On overflow the caller gets the first ranges, and asks again after them. */
    if (NT_SUCCESS(status) || status == STATUS_BUFFER_OVERFLOW) {
        ULONG bytes = head.Reply.DataBytes;
        if (head.Reply.NameBytes || bytes > capacity || bytes % sizeof(range)) {
            status = STATUS_DRIVER_INTERNAL_ERROR;
        } else if (bytes) {
            NTSTATUS copied = game_copy(irp->UserBuffer, payload, bytes, TRUE, probe);
            if (NT_SUCCESS(copied)) irp->IoStatus.Information = bytes;
            else status = copied;
        }
    }
    ExFreePoolWithTag(payload, COW_TAG);
    return status;
}

static NTSTATUS cow_fsctl(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->MinorFunction != IRP_MN_USER_FS_REQUEST && stack->MinorFunction != IRP_MN_KERNEL_CALL)
        return STATUS_INVALID_DEVICE_REQUEST;
    switch (stack->Parameters.FileSystemControl.FsControlCode) {
    case FSCTL_REQUEST_OPLOCK_LEVEL_1:
        return cow_oplock(open, irp, stack, CowControlOplock, COW_OPLOCK_LEVEL_1, 0);
    case FSCTL_REQUEST_OPLOCK_LEVEL_2:
        return cow_oplock(open, irp, stack, CowControlOplock, COW_OPLOCK_LEVEL_2, 0);
    case FSCTL_REQUEST_BATCH_OPLOCK:
        return cow_oplock(open, irp, stack, CowControlOplock, COW_OPLOCK_BATCH, 0);
    case FSCTL_REQUEST_FILTER_OPLOCK:
        return cow_oplock(open, irp, stack, CowControlOplock, COW_OPLOCK_FILTER, 0);
    case FSCTL_OPLOCK_BREAK_ACKNOWLEDGE:
        return cow_oplock(open, irp, stack, CowControlAcknowledge, 0, COW_ACK_ACCEPT);
    case FSCTL_OPLOCK_BREAK_ACK_NO_2:
        return cow_oplock(open, irp, stack, CowControlAcknowledge, 0, COW_ACK_NO_2);
    case FSCTL_OPBATCH_ACK_CLOSE_PENDING:
        return cow_oplock(open, irp, stack, CowControlAcknowledge, 0, COW_ACK_CLOSING);
    case FSCTL_OPLOCK_BREAK_NOTIFY:
        /* The authority has no way to wait for another handle's break. */
        return STATUS_NOT_SUPPORTED;
    case FSCTL_SET_REPARSE_POINT: return cow_change_reparse(open, irp, stack, CowControlSetReparse);
    case FSCTL_DELETE_REPARSE_POINT: return cow_change_reparse(open, irp, stack, CowControlDeleteReparse);
    case FSCTL_GET_REPARSE_POINT: return cow_get_reparse(open, irp, stack);
    case FSCTL_SET_SPARSE: return cow_set_sparse(open, irp, stack);
    case FSCTL_SET_ZERO_DATA: return cow_zero(open, irp, stack);
    case FSCTL_QUERY_ALLOCATED_RANGES: return cow_ranges(open, irp, stack);
    default: return STATUS_INVALID_DEVICE_REQUEST;
    }
}

/* On STATUS_PENDING the IRP may already be complete: don't touch it again. With
 * any other status the caller completes it, and Information is set. */
static NTSTATUS cow_control(COW_OPEN *open, PIRP irp, PIO_STACK_LOCATION stack)
{
    irp->IoStatus.Information = 0;
    switch (stack->MajorFunction) {
    case IRP_MJ_LOCK_CONTROL: return cow_lock_control(open, irp, stack);
    case IRP_MJ_DIRECTORY_CONTROL:
        if (stack->MinorFunction == IRP_MN_NOTIFY_CHANGE_DIRECTORY) return cow_notify(open, irp, stack);
        return STATUS_INVALID_DEVICE_REQUEST;
    case IRP_MJ_FILE_SYSTEM_CONTROL: return cow_fsctl(open, irp, stack);
    default: return STATUS_INVALID_DEVICE_REQUEST;
    }
}
