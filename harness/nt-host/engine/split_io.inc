/* NtLockFile, NtUnlockFile, NtNotifyChangeDirectoryFile, NtFsControlFile, NtReadFile
 * and NtWriteFile for an isolated client, on CowFs volumes. Included by
 * split_desktop.inc.
 *
 * The genuine services will not do. They signal the client's event as soon as the
 * request completes, when its results are still in private copies. On an
 * asynchronous file they also return first, and the driver would go on writing to
 * copies that had been freed. So these requests are sent from here, and
 *
 *  - the CAPTURE, with every buffer that the driver was given, lives until the
 *    driver has completed the IRP. Cancelling, closing the handle or exiting only
 *    asks the driver to complete it sooner.
 *  - results go out on the issuing thread, whose ticket is what can ask the kernel
 *    about the client's memory, and only to memory that the client has held and
 *    left alone since the call (split_seal). An address is no authority: memory
 *    that is mapped there later gets nothing.
 *  - the event is signaled after that. It is signaled even if the results could
 *    not be delivered, as in NT, or a waiter would hang.
 *
 * Reads and writes, on synchronous files only, are here for another reason. If the
 * driver fails one at once, the genuine service returns the status but leaves the
 * status block alone, unlike NTFS. From outside, that looks just like a call that
 * it refused itself, which must not touch the block. Here the two are distinct:
 * only what the driver has completed gets to io_conclude.
 *
 * A write of nearly 1 MiB or more is a bulk write (split_bulk). It is one request
 * under one hold of the file's lock, like any other, but the driver reads the data
 * from the capture itself. The capture is tied to the file that it was judged for,
 * so if the handle leads elsewhere by now, the data goes nowhere.
 *
 * A read of that size, up to 2 MiB, is a bulk read (split_borrow), and the boot volume
 * serves those too. It has no IRP and no buffer. The capture knows only where the data
 * is to go. The volume lends the bytes that it has read to split_lend, which copies as
 * many as there are straight to the client. The volume is never given an address of the
 * client's. Files on any other device keep the ordinary limit.
 *
 * A request that was pended on an asynchronous file ends in a special kernel APC.
 * A normal one would not run in the critical region where NT rundown waits for a
 * thread's requests. Thread exit cancels them earlier (io_exit), while the thread
 * can still publish.
 *
 * What the driver must do: complete each IRP exactly once, at DISPATCH_LEVEL or
 * below and in any thread; return STATUS_PENDING if and only if it has marked the
 * IRP pending; promptly complete a pending IRP that is cancelled or whose file
 * object is cleaned up; report no more bytes than the output holds; and leave the
 * buffers, which are not its own, alone after completion. They are nonpaged, but for
 * the data of a bulk write: that is in paged pool, to be read below DISPATCH_LEVEL
 * only, and never to be written. */

#include "documents.h"

#define IO_TAG 'oipS'

enum { IO_ISSUED, IO_DETACHED, IO_DONE };

typedef struct {
    union {
        KAPC Apc;
        WORK_QUEUE_ITEM Work;
    } Later;
    KEVENT Done;           /* Signaled only if Wait is set. */
    PIRP Irp;
    PFILE_OBJECT File;
    PKEVENT Event;         /* The client's, or null. */
    CAPTURE *Capture;
    ULONG64 Block, Output; /* Private addresses. Output may be zero. */
    LARGE_INTEGER Length;  /* Of a lock. The driver keeps a pointer to it. */
    PVOID System;          /* The driver's own buffer for a read or write, or null. */
    LARGE_INTEGER Offset;  /* Of a read or write, unless Position is set. */
    IOP_TRANSFER_TYPE Transfer;
    BOOLEAN Position;      /* It starts at the file's position. */
    volatile LONG State;   /* If Wait is not set. */
    BOOLEAN Wait;          /* The service itself waits for completion. */
    BOOLEAN Pended;
} IO_CALL;

/* Frees a request that the driver does not have, and all it still holds. */
static VOID io_free(IO_CALL *call)
{
    if (call->Irp) {
        KIRQL irql;
        KeRaiseIrql(APC_LEVEL, &irql);
        IopUnQueueIrpFromThread(call->Irp);
        KeLowerIrql(irql);
        IoFreeIrp(call->Irp);
    }
    if (call->System) ExFreePoolWithTag(call->System, IO_TAG);
    if (call->Capture) split_discard(call->Capture);
    if (call->Event) ObDereferenceObject(call->Event);
    /* If this was the last reference, OB closes the file later, at PASSIVE_LEVEL. */
    if (call->File) ObDereferenceObject(call->File);
    ExFreePoolWithTag(call, IO_TAG);
}

/* The driver has completed the request. Publish first, then signal, if
 * split_conclude finds that a signal is due. */
static NTSTATUS io_conclude(IO_CALL *call, BOOLEAN deliver)
{
    const IO_STATUS_BLOCK *result = &call->Irp->IoStatus;
    NTSTATUS status = result->Status;
    CAPTURE *cap = call->Capture;
    BOOLEAN signal;
    call->Capture = NULL;
    /* What a read moved. split_complete refuses a count that is too large. */
    if (call->System && call->Output && !NT_ERROR(status)) {
        const CAPTURE_BUFFER *output = split_owner(cap, call->Output, 1);
        if (output && result->Information <= output->Bytes)
            RtlCopyMemory((PVOID)call->Output, call->System, result->Information);
    }
    status = split_conclude(cap, call->Block, call->Output, status, result->Information,
                            call->Wait, call->Pended, deliver, &signal);
    if (!signal) return status;
    if (call->Event) KeSetEvent(call->Event, IO_NO_INCREMENT, FALSE);
    else if (!call->Wait) {
        /* The client may wait for the file itself. */
        call->File->FinalStatus = status;
        KeSetEvent(&call->File->Event, IO_NO_INCREMENT, FALSE);
    }
    return status;
}

/* On the issuing thread, at APC_LEVEL. While its client runs it has no ticket, but
 * then no NT code runs on it either. It has none, or no record, once it is exiting. */
static VOID NTAPI io_apc(PKAPC apc, PKNORMAL_ROUTINE *normal, PVOID *context, PVOID *first, PVOID *second)
{
    IO_CALL *call = CONTAINING_RECORD(apc, IO_CALL, Later.Apc);
    const GUEST *guest = desktop_guest();
    UNREFERENCED_PARAMETER(normal);
    UNREFERENCED_PARAMETER(context);
    UNREFERENCED_PARAMETER(first);
    UNREFERENCED_PARAMETER(second);
    io_conclude(call, guest && guest == call->Capture->Guest && guest->Ticket);
    /* NtCancelIoFile and thread rundown wait until the IRP leaves the thread. */
    io_free(call);
}

/* The issuing thread gave up on the driver and is gone, and its client memory may
 * be too. */
static VOID NTAPI io_orphan(PVOID context)
{
    IO_CALL *call = context;
    /* Only its own thread could have taken the IRP off its list. */
    if (!IsListEmpty(&call->Irp->ThreadListEntry)) __builtin_trap();
    io_conclude(call, FALSE);
    io_free(call);
}

/* Keeps the IRP from the I/O manager, which would finish it for the caller. */
static NTSTATUS NTAPI io_done(PDEVICE_OBJECT device, PIRP irp, PVOID context)
{
    IO_CALL *call = context;
    KIRQL irql;
    UNREFERENCED_PARAMETER(device);
    if (call->Wait) {
        KeSetEvent(&call->Done, IO_NO_INCREMENT, FALSE);
        return STATUS_MORE_PROCESSING_REQUIRED;
    }
    /* Nothing may come between reading the thread and queueing to it. */
    KeRaiseIrql(DISPATCH_LEVEL, &irql);
    if (InterlockedExchange(&call->State, IO_DONE) == IO_DETACHED) {
        PETHREAD thread = irp->Tail.Overlay.Thread;
        BOOLEAN queued = FALSE;
        if (thread) {
            KeInitializeApc(&call->Later.Apc, &thread->Tcb, OriginalApcEnvironment, io_apc, NULL, NULL,
                            KernelMode, NULL);
            queued = KeInsertQueueApc(&call->Later.Apc, NULL, NULL, IO_NO_INCREMENT);
        }
        if (!queued) {
            ExInitializeWorkItem(&call->Later.Work, io_orphan, call);
            ExQueueWorkItem(&call->Later.Work, DelayedWorkQueue);
        }
    }
    KeLowerIrql(irql);
    return STATUS_MORE_PROCESSING_REQUIRED;
}

static BOOLEAN io_transfer(ULONG service)
{
    return service == SERVICE_ReadFile || service == SERVICE_WriteFile;
}

/* The objects are looked up once more, and for good. Another thread may have
 * closed or replaced the handles since the policy looked at them. */
static NTSTATUS io_reference(IO_CALL *call, ULONG service, const ULONG64 *args)
{
    OBJECT_HANDLE_INFORMATION information;
    PVOID object;
    NTSTATUS status = ObReferenceObjectByHandle((HANDLE)args[0], 0, IoFileObjectType, UserMode, &object, &information);
    if (!NT_SUCCESS(status)) return status;
    call->File = object;
    if (!split_bound(call->Capture, object)) return STATUS_INVALID_HANDLE;
    const BOOLEAN volume = (call->Capture->Borrowed || (service == SERVICE_ReadFile && RbtGameFile(call->File)))
                         ? policy_bulk_source(call->File) : RbtCowFile(call->File);
    status = fsctl_admit(service, args, volume, information.GrantedAccess);
    if (!NT_SUCCESS(status)) return status;
    /* No client can associate a completion port, and none would be told here. */
    if (call->File->CompletionContext) return STATUS_NOT_SUPPORTED;
    if (io_transfer(service)) {
        /* policy_transfer has asked this of the handle, as it was then. */
        const BOOLEAN gameAsync = service == SERVICE_ReadFile && RbtGameFile(call->File);
        if (!(call->File->Flags & FO_SYNCHRONOUS_IO) && !gameAsync) return STATUS_NOT_SUPPORTED;
        const ULONG sector = call->File->Flags & FO_NO_INTERMEDIATE_BUFFERING ?
                             IoGetRelatedDeviceObject(call->File)->SectorSize : 0;
        status = fsctl_transfer(service == SERVICE_WriteFile, (const LONGLONG *)args[7], (ULONG)args[6], sector,
                                information.GrantedAccess, &call->Offset.QuadPart, &call->Position);
        if (!NT_SUCCESS(status)) return status;
        if (!(call->File->Flags & FO_SYNCHRONOUS_IO) && call->Position) return STATUS_INVALID_PARAMETER;
    }
    if (service == SERVICE_UnlockFile || !args[1]) return STATUS_SUCCESS;
    status = ObReferenceObjectByHandle((HANDLE)args[1], EVENT_MODIFY_STATE, ExEventObjectType, UserMode, &object, NULL);
    if (NT_SUCCESS(status)) call->Event = object;
    return status;
}

/* The arguments are the captured ones: every pointer is to a private copy. */
static NTSTATUS io_build(IO_CALL *call, PDEVICE_OBJECT device, ULONG service, const ULONG64 *args)
{
    PIRP irp = IoAllocateIrp(device->StackSize, FALSE);
    if (!irp) return STATUS_INSUFFICIENT_RESOURCES;
    call->Irp = irp;
    irp->RequestorMode = UserMode;
    irp->Tail.Overlay.Thread = PsGetCurrentThread();
    irp->Tail.Overlay.OriginalFileObject = call->File;

    PIO_STACK_LOCATION stack = IoGetNextIrpStackLocation(irp);
    stack->FileObject = call->File;
    switch (service) {
    case SERVICE_LockFile:
        call->Block = args[4];
        call->Length = *(const LARGE_INTEGER *)args[6];
        stack->MajorFunction = IRP_MJ_LOCK_CONTROL;
        stack->MinorFunction = IRP_MN_LOCK;
        stack->Flags = ((BOOLEAN)args[8] ? SL_FAIL_IMMEDIATELY : 0) | ((BOOLEAN)args[9] ? SL_EXCLUSIVE_LOCK : 0);
        stack->Parameters.LockControl.Length = &call->Length;
        stack->Parameters.LockControl.Key = (ULONG)args[7];
        stack->Parameters.LockControl.ByteOffset = *(const LARGE_INTEGER *)args[5];
        break;
    case SERVICE_UnlockFile:
        call->Block = args[1];
        call->Length = *(const LARGE_INTEGER *)args[3];
        stack->MajorFunction = IRP_MJ_LOCK_CONTROL;
        stack->MinorFunction = IRP_MN_UNLOCK_SINGLE;
        stack->Parameters.LockControl.Length = &call->Length;
        stack->Parameters.LockControl.Key = (ULONG)args[4];
        stack->Parameters.LockControl.ByteOffset = *(const LARGE_INTEGER *)args[2];
        break;
    case SERVICE_NotifyChangeDirectoryFile:
        call->Block = args[4];
        call->Output = args[5];
        stack->MajorFunction = IRP_MJ_DIRECTORY_CONTROL;
        stack->MinorFunction = IRP_MN_NOTIFY_CHANGE_DIRECTORY;
        if ((BOOLEAN)args[8]) stack->Flags = SL_WATCH_TREE;
        stack->Parameters.NotifyDirectory.Length = (ULONG)args[6];
        stack->Parameters.NotifyDirectory.CompletionFilter = (ULONG)args[7];
        if (call->Output) {
            /* Without IRP_DEALLOCATE_BUFFER: the copy belongs to the CAPTURE. */
            irp->Flags = IRP_BUFFERED_IO | IRP_INPUT_OPERATION;
            irp->AssociatedIrp.SystemBuffer = (PVOID)call->Output;
        }
        break;
    case SERVICE_FsControlFile: {
        const ULONG code = (ULONG)args[5];
        call->Block = args[4];
        call->Output = args[8];
        stack->MajorFunction = IRP_MJ_FILE_SYSTEM_CONTROL;
        stack->MinorFunction = IRP_MN_USER_FS_REQUEST;
        stack->Parameters.FileSystemControl.OutputBufferLength = (ULONG)args[9];
        stack->Parameters.FileSystemControl.InputBufferLength = (ULONG)args[7];
        stack->Parameters.FileSystemControl.FsControlCode = code;
        if ((code & 3) == METHOD_NEITHER) {
            /* The driver would probe a user's buffers, and these are the
             * executive's own. The rights were judged in io_reference. */
            irp->RequestorMode = KernelMode;
            irp->UserBuffer = (PVOID)args[8];
            stack->Parameters.FileSystemControl.Type3InputBuffer = (PVOID)args[6];
        } else if (args[6] || args[8]) {
            /* fsctl_judge admits no buffered code with both. */
            irp->Flags = IRP_BUFFERED_IO | (args[8] ? IRP_INPUT_OPERATION : 0);
            irp->AssociatedIrp.SystemBuffer = (PVOID)(args[8] ? args[8] : args[6]);
        }
        break;
    }
    case SERVICE_ReadFile:
    case SERVICE_WriteFile: {
        const BOOLEAN write = service == SERVICE_WriteFile;
        const ULONG length = (ULONG)args[6], key = args[8] ? *(const ULONG *)args[8] : 0;
        /* As in NT, a nonpaged buffer for as long as the request lasts. The captures
         * have too little nonpaged memory for transfers of any size. A bulk write has
         * no second buffer: the capture stays until the request is done. */
        const BOOLEAN bulk = call->Capture->File != NULL;
        if (length && !bulk) {
            call->System = ExAllocatePoolWithTag(NonPagedPool, length, IO_TAG);
            if (!call->System) return STATUS_INSUFFICIENT_RESOURCES;
            if (write) RtlCopyMemory(call->System, (PVOID)args[5], length);
        }
        call->Block = args[4];
        call->Transfer = write ? IopWriteTransfer : IopReadTransfer;
        irp->AssociatedIrp.SystemBuffer = bulk ? (PVOID)args[5] : call->System;
        irp->Flags = IRP_BUFFERED_IO | (write ? IRP_WRITE_OPERATION : IRP_READ_OPERATION | IRP_INPUT_OPERATION);
        if (call->File->Flags & FO_NO_INTERMEDIATE_BUFFERING) irp->Flags |= IRP_NOCACHE;
        /* io_send sets the offset. */
        if (write) {
            stack->MajorFunction = IRP_MJ_WRITE;
            if (call->File->Flags & FO_WRITE_THROUGH) stack->Flags = SL_WRITE_THROUGH;
            stack->Parameters.Write.Length = length;
            stack->Parameters.Write.Key = key;
        } else {
            /* If the data and the status block share one place, NT writes the
             * block last. */
            if (args[5] != args[4]) call->Output = args[5];
            stack->MajorFunction = IRP_MJ_READ;
            stack->Parameters.Read.Length = length;
            stack->Parameters.Read.Key = key;
        }
        break;
    }
    default:
        return STATUS_INVALID_SYSTEM_SERVICE;
    }
    IoSetCompletionRoutine(irp, io_done, call, TRUE, TRUE, TRUE);
    return STATUS_SUCCESS;
}

/* An interrupted wait cancels the request, but does not return before the driver
 * is done with the buffers. */
static VOID io_wait(IO_CALL *call)
{
    NTSTATUS status = KeWaitForSingleObject(&call->Done, Executive, UserMode,
                                            BooleanFlagOn(call->File->Flags, FO_ALERTABLE_IO), NULL);
    if (status == STATUS_SUCCESS) return;
    if (!KeReadStateEvent(&call->Done)) IoCancelIrp(call->Irp);
    KeWaitForSingleObject(&call->Done, Executive, KernelMode, FALSE, NULL);
}

/* Sends the request. Unless it stays with the driver, this also frees it. */
static NTSTATUS io_send(IO_CALL *call, PDEVICE_OBJECT device, ULONG service)
{
    PFILE_OBJECT file = call->File;
    const BOOLEAN synchronous = BooleanFlagOn(file->Flags, FO_SYNCHRONOUS_IO);
    NTSTATUS status;
    if (synchronous) {
        status = IopLockFileObject(file, UserMode);
        if (status != STATUS_SUCCESS) {
            io_free(call);
            /* STATUS_USER_APC and STATUS_ALERTED are success codes. */
            return NT_SUCCESS(status) ? STATUS_CANCELLED : status;
        }
    }
    if (io_transfer(service)) {
        PIO_STACK_LOCATION stack = IoGetNextIrpStackLocation(call->Irp);
        /* Only the lock keeps other transfers from moving it. */
        if (call->Position) call->Offset = file->CurrentByteOffset;
        if (service == SERVICE_WriteFile) stack->Parameters.Write.ByteOffset = call->Offset;
        else stack->Parameters.Read.ByteOffset = call->Offset;
    }
    /* Has the I/O manager tell the driver when this process closes its handle. */
    if (service == SERVICE_LockFile) file->LockOperation = TRUE;
    if (call->Event) KeClearEvent(call->Event);
    if (synchronous || !call->Wait) KeClearEvent(&file->Event);
    IopUpdateOperationCount(call->Transfer);

    if (call->Wait) {
        if (IoCallDriver(device, call->Irp) == STATUS_PENDING) {
            call->Pended = TRUE;
            io_wait(call);
        }
        const IO_STATUS_BLOCK result = call->Irp->IoStatus;
        const BOOLEAN failed = NT_ERROR(result.Status);
        status = io_conclude(call, TRUE);
        if (io_transfer(service) && !failed) IopUpdateTransferCount(call->Transfer, (ULONG)result.Information);
        if (synchronous) {
            /* A transfer that fails at once leaves the file unsignaled, as it does
             * in the genuine services. */
            if (!io_transfer(service) || !failed || call->Pended) {
                file->FinalStatus = status;
                KeSetEvent(&file->Event, IO_NO_INCREMENT, FALSE);
            }
            IopUnlockFileObject(file);
        }
        io_free(call);
        return status;
    }

    /* Where NtCancelIoFile and thread rundown will find it. */
    IopQueueIrpToThread(call->Irp);
    const BOOLEAN pended = IoCallDriver(device, call->Irp) == STATUS_PENDING;
    call->Pended = pended;
    /* From here on it belongs to the APC, unless it has been completed already. */
    if (pended && InterlockedCompareExchange(&call->State, IO_DETACHED, IO_ISSUED) == IO_ISSUED)
        return STATUS_PENDING;
    status = io_conclude(call, TRUE);
    io_free(call);
    return pended ? STATUS_PENDING : status;
}

typedef struct {
    PFILE_OBJECT File;
    LARGE_INTEGER Offset;
    ULONG Length, Key;
} IO_BULK_READ;

/* A CAPTURE_SOURCE. */
static NTSTATUS io_borrow(PVOID request, CAPTURE_LOAN *loan)
{
    const IO_BULK_READ *read = request;
    const UCHAR *bytes;
    ULONG count;
    if (PsIsThreadTerminating(PsGetCurrentThread())) return STATUS_CANCELLED;
    if (RbtCowFile(read->File))
        return RbtCowReadBulk(read->File, read->Offset, read->Length, read->Key, split_lend, loan);
    if (RbtGameFile(read->File)) {
        PUCHAR bounce = ExAllocatePoolWithTag(PagedPool, 0x8000, IO_TAG);
        if (!bounce) return STATUS_INSUFFICIENT_RESOURCES;
        ULONG done = 0;
        NTSTATUS status = STATUS_SUCCESS;
        while (done < read->Length) {
            ULONG part = min(read->Length - done, 0x8000u);
            IO_STATUS_BLOCK iosb = {0};
            status = RbtReadGameFile(read->File, read->Offset.QuadPart + done, bounce, part, &iosb);
            if (status == STATUS_END_OF_FILE && done) {
                status = STATUS_SUCCESS;
                break;
            }
            if (!NT_SUCCESS(status)) break;
            ULONG moved = (ULONG)iosb.Information;
            if (!moved) break;
            status = split_lend_chunk(loan, done, bounce, moved);
            if (!NT_SUCCESS(status)) break;
            done += moved;
            if (moved < part) break;
        }
        ExFreePoolWithTag(bounce, IO_TAG);
        if (!NT_SUCCESS(status)) return status;
        if (!done) return STATUS_END_OF_FILE;
        return split_lend_finish(loan, done);
    }
    /* The boot volume has no byte range locks, and its bytes never change or move. */
    NTSTATUS status = RbtImageWindow(read->File, read->Offset.QuadPart, read->Length, &bytes, &count);
    return NT_SUCCESS(status) ? split_lend(loan, bytes, count) : status;
}

static VOID NTAPI io_user_apc_kernel(PKAPC apc, PKNORMAL_ROUTINE *normal, PVOID *context, PVOID *arg1, PVOID *arg2)
{
    UNREFERENCED_PARAMETER(normal);
    UNREFERENCED_PARAMETER(context);
    UNREFERENCED_PARAMETER(arg1);
    UNREFERENCED_PARAMETER(arg2);
    ExFreePoolWithTag(apc, IO_TAG);
}

static VOID NTAPI io_user_apc_rundown(PKAPC apc)
{
    ExFreePoolWithTag(apc, IO_TAG);
}

static VOID io_queue_user_apc(ULONG64 apcRoutine, ULONG64 apcContext, ULONG64 userIosb)
{
    if (!apcRoutine || !userIosb) return;
    PKAPC apc = ExAllocatePoolWithTag(NonPagedPool, sizeof(KAPC), IO_TAG);
    if (!apc) return;
    KeInitializeApc(apc, &PsGetCurrentThread()->Tcb, OriginalApcEnvironment,
                    io_user_apc_kernel, io_user_apc_rundown, (PKNORMAL_ROUTINE)apcRoutine,
                    UserMode, (PVOID)apcContext);
    if (!KeInsertQueueApc(apc, (PVOID)userIosb, NULL, IO_NO_INCREMENT))
        ExFreePoolWithTag(apc, IO_TAG);
}

/* Synchronous completion of overlapped / ReadFileEx reads on read-only G: media.
 * Completes before returning so no client addresses are ever retained. */
static NTSTATUS io_game_async_read(IO_CALL *call, const ULONG64 *args, ULONG64 userIosb)
{
    PFILE_OBJECT file = call->File;
    CAPTURE *cap = call->Capture;
    const BOOLEAN sync = BooleanFlagOn(file->Flags, FO_SYNCHRONOUS_IO);
    const ULONG length = (ULONG)args[6];
    PUCHAR dst = (PUCHAR)args[5];
    NTSTATUS status = STATUS_SUCCESS;
    ULONG done = 0;

    if (sync) {
        status = IopLockFileObject(file, UserMode);
        if (status != STATUS_SUCCESS) {
            io_free(call);
            return NT_SUCCESS(status) ? STATUS_CANCELLED : status;
        }
    }
    LONGLONG offset = call->Position ? file->CurrentByteOffset.QuadPart : call->Offset.QuadPart;
    if (call->Event) KeClearEvent(call->Event);
    KeClearEvent(&file->Event);
    IopUpdateOperationCount(IopReadTransfer);

    while (done < length) {
        ULONG part = min(length - done, 0x20000u);
        IO_STATUS_BLOCK iosb = {0};
        status = RbtReadGameFile(file, offset + done, dst + done, part, &iosb);
        if (status == STATUS_END_OF_FILE && done) {
            status = STATUS_SUCCESS;
            break;
        }
        if (!NT_SUCCESS(status)) break;
        ULONG moved = (ULONG)iosb.Information;
        if (!moved) break;
        done += moved;
        if (moved < part) break;
    }
    if (NT_SUCCESS(status) && length && !done) status = STATUS_END_OF_FILE;

    BOOLEAN signal = FALSE;
    call->Capture = NULL;
    status = split_conclude(cap, args[4], args[5] != args[4] ? args[5] : 0, status, done, TRUE, FALSE, TRUE, &signal);
    if (done) {
        if (sync) file->CurrentByteOffset.QuadPart = offset + done;
        IopUpdateTransferCount(IopReadTransfer, done);
    }
    if (signal) {
        if (call->Event) KeSetEvent(call->Event, IO_NO_INCREMENT, FALSE);
        else {
            file->FinalStatus = status;
            KeSetEvent(&file->Event, IO_NO_INCREMENT, FALSE);
        }
    }
    if (args[2] && userIosb)
        io_queue_user_apc(args[2], args[3], userIosb);
    if (sync) IopUnlockFileObject(file);
    io_free(call);
    return status;
}

/* What io_build, io_send and io_conclude do for any other read. io_reference has judged
 * the file and the handle. This frees the call. */
static NTSTATUS io_bulk_read(IO_CALL *call, const ULONG64 *args, ULONG64 userIosb)
{
    PFILE_OBJECT file = call->File;
    CAPTURE *cap = call->Capture;
    const BOOLEAN sync = BooleanFlagOn(file->Flags, FO_SYNCHRONOUS_IO);
    IO_BULK_READ read;
    ULONG moved;
    NTSTATUS status = STATUS_SUCCESS;
    if (sync) {
        status = IopLockFileObject(file, UserMode);
        if (status != STATUS_SUCCESS) {
            io_free(call);
            /* As in io_send. */
            return NT_SUCCESS(status) ? STATUS_CANCELLED : status;
        }
    }
    read.File = file;
    /* Only the lock keeps other transfers from moving it. */
    read.Offset = call->Position ? file->CurrentByteOffset : call->Offset;
    read.Length = (ULONG)args[6];
    read.Key = args[8] ? *(const ULONG *)args[8] : 0;
    if (call->Event) KeClearEvent(call->Event);
    KeClearEvent(&file->Event);
    IopUpdateOperationCount(IopReadTransfer);
    call->Capture = NULL; /* split_read ends it. */
    status = split_read(cap, args[4], io_borrow, &read, &moved);
    if (moved) {
        if (sync) file->CurrentByteOffset.QuadPart = read.Offset.QuadPart + moved;
        IopUpdateTransferCount(IopReadTransfer, moved);
        if (call->Event) KeSetEvent(call->Event, IO_NO_INCREMENT, FALSE);
        /* A read that fails leaves both unsignaled. */
        file->FinalStatus = status;
        KeSetEvent(&file->Event, IO_NO_INCREMENT, FALSE);
    }
    if (args[2] && userIosb)
        io_queue_user_apc(args[2], args[3], userIosb);
    if (sync) IopUnlockFileObject(file);
    io_free(call);
    return status;
}

/* RbtSplitBegin has admitted and captured the call, and has the arguments point to
 * the copies. This ends the call itself, so RbtSplitReturn finds nothing to do. */
static ULONG64 NTAPI desktop_io(VOID)
{
    ULONG64 args[10];
    /* A callback or another call would replace these. */
    RtlCopyMemory(args, desktop_guest()->Args, sizeof(args));
    /* This thread's newest call. */
    CAPTURE *cap = captures;
    while (cap && cap->Thread != PsGetCurrentThread()) cap = cap->Next;
    if (!cap) __builtin_trap();
    const ULONG service = cap->Service;

    IO_CALL *call = ExAllocatePoolWithTag(NonPagedPool, sizeof(*call), IO_TAG);
    if (!call) {
        split_discard(cap);
        return (ULONG)STATUS_INSUFFICIENT_RESOURCES;
    }
    RtlZeroMemory(call, sizeof(*call));
    KeInitializeEvent(&call->Done, NotificationEvent, FALSE);
    call->State = IO_ISSUED;
    call->Transfer = IopOtherTransfer;
    call->Capture = cap;

    PDEVICE_OBJECT device = NULL;
    NTSTATUS status = io_reference(call, service, args);
    if (NT_SUCCESS(status)) {
        const CAPTURE_BUFFER *iosbBuf = split_owner(cap, args[4], sizeof(IO_STATUS_BLOCK));
        const ULONG64 userIosb = iosbBuf ? iosbBuf->User : 0;
        if (cap->Borrowed) return (ULONG)io_bulk_read(call, args, userIosb);
        if (service == SERVICE_ReadFile && RbtGameFile(call->File) &&
            (!(call->File->Flags & FO_SYNCHRONOUS_IO) || args[2] != 0))
            return (ULONG)io_game_async_read(call, args, userIosb);
        device = IoGetRelatedDeviceObject(call->File);
        status = io_build(call, device, service, args);
    }
    if (NT_SUCCESS(status)) {
        /* NtUnlockFile waits on every kind of file. */
        call->Wait = service == SERVICE_UnlockFile || BooleanFlagOn(call->File->Flags, FO_SYNCHRONOUS_IO);
        if (!call->Wait && !split_detach(cap)) status = STATUS_INSUFFICIENT_RESOURCES;
    }
    if (!NT_SUCCESS(status)) {
        io_free(call);
        return (ULONG)status;
    }
    return (ULONG)io_send(call, device, service);
}

/* Does desktop_io run this admitted call? Transfers on any other device stay with
 * the genuine services. If the handle changes after this, io_reference judges the
 * file that it then leads to. A bulk transfer never goes to a genuine service, even if
 * its handle has changed already: io_reference then refuses it. */
static BOOLEAN io_service(const CAPTURE *cap, ULONG service, const ULONG64 *args)
{
    if (cap && cap->File) return TRUE;
    if (io_transfer(service)) {
        if (NT_SUCCESS(policy_cow_handle(args[0], STATUS_ACCESS_DENIED, NULL, NULL))) return TRUE;
        if (service == SERVICE_ReadFile) {
            PVOID object;
            if (NT_SUCCESS(ObReferenceObjectByHandle((HANDLE)args[0], 0, IoFileObjectType, UserMode, &object, NULL))) {
                PFILE_OBJECT file = object;
                const BOOLEAN gameAsync = RbtGameFile(file) && (!(file->Flags & FO_SYNCHRONOUS_IO) || args[2] != 0);
                ObDereferenceObject(object);
                if (gameAsync) return TRUE;
            }
        }
        return FALSE;
    }
    return service == SERVICE_LockFile || service == SERVICE_UnlockFile ||
           service == SERVICE_NotifyChangeDirectoryFile || service == SERVICE_FsControlFile;
}

/* The current thread is exiting, but still has its ticket. NT rundown is about to
 * cancel its requests anyway. Done now, their results still reach the client's
 * other threads. This gives up after a while: rundown waits longer, and what
 * completes then only signals. */
static VOID io_exit(VOID)
{
    const PLIST_ENTRY list = &PsGetCurrentThread()->IrpList;
    LARGE_INTEGER pause;
    pause.QuadPart = -100000; /* 10 ms. */
    for (ULONG attempt = 0; attempt < 20; ++attempt) {
        KIRQL irql;
        /* Holds back the APCs that take entries off the list. */
        KeRaiseIrql(APC_LEVEL, &irql);
        const BOOLEAN empty = IsListEmpty(list);
        if (!attempt)
            for (PLIST_ENTRY entry = list->Flink; entry != list; entry = entry->Flink)
                IoCancelIrp(CONTAINING_RECORD(entry, IRP, ThreadListEntry));
        KeLowerIrql(irql);
        if (empty) return;
        KeDelayExecutionThread(KernelMode, FALSE, &pause);
    }
}
