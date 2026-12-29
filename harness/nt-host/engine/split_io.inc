/* NtLockFile, NtUnlockFile, NtNotifyChangeDirectoryFile and NtFsControlFile for an
 * isolated client, on CowFs volumes. Included by split_desktop.inc.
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
 * A request that was pended on an asynchronous file ends in a special kernel APC.
 * A normal one would not run in the critical region where NT rundown waits for a
 * thread's requests. Thread exit cancels them earlier (io_exit), while the thread
 * can still publish.
 *
 * What the driver must do: complete each IRP exactly once, at DISPATCH_LEVEL or
 * below and in any thread; return STATUS_PENDING if and only if it has marked the
 * IRP pending; promptly complete a pending IRP that is cancelled or whose file
 * object is cleaned up; report no more bytes than the output holds; and leave the
 * buffers, which are nonpaged and not its own, alone after completion. */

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
    if (call->Capture) split_discard(call->Capture);
    if (call->Event) ObDereferenceObject(call->Event);
    /* If this was the last reference, OB closes the file later, at PASSIVE_LEVEL. */
    if (call->File) ObDereferenceObject(call->File);
    ExFreePoolWithTag(call, IO_TAG);
}

/* The driver has completed the request. Publish first, then signal. As in NT, a
 * request that fails at once has only its status as a result, and so has one that
 * fails while the service waits. */
static NTSTATUS io_conclude(IO_CALL *call, BOOLEAN deliver)
{
    const IO_STATUS_BLOCK *result = &call->Irp->IoStatus;
    NTSTATUS status = result->Status;
    CAPTURE *cap = call->Capture;
    call->Capture = NULL;
    if (NT_ERROR(status) && (call->Wait || !call->Pended)) {
        split_discard(cap);
        return status;
    }
    status = split_complete(cap, call->Block, call->Output, status, result->Information, deliver);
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

/* The objects are looked up once more, and for good. Another thread may have
 * closed or replaced the handles since the policy looked at them. */
static NTSTATUS io_reference(IO_CALL *call, ULONG service, const ULONG64 *args)
{
    OBJECT_HANDLE_INFORMATION information;
    ACCESS_MASK rights;
    PVOID object;
    NTSTATUS status = policy_io_rights(service, args, &rights);
    if (!NT_SUCCESS(status)) return status;
    status = ObReferenceObjectByHandle((HANDLE)args[0], 0, IoFileObjectType, UserMode, &object, &information);
    if (!NT_SUCCESS(status)) return status;
    call->File = object;
    if (!RbtCowFile(call->File) || (rights && !(information.GrantedAccess & rights))) return STATUS_ACCESS_DENIED;
    /* No client can associate a completion port, and none would be told here. */
    if (call->File->CompletionContext) return STATUS_NOT_SUPPORTED;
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
    /* Has the I/O manager tell the driver when this process closes its handle. */
    if (service == SERVICE_LockFile) file->LockOperation = TRUE;
    if (call->Event) KeClearEvent(call->Event);
    if (synchronous || !call->Wait) KeClearEvent(&file->Event);
    IopUpdateOperationCount(IopOtherTransfer);

    if (call->Wait) {
        if (IoCallDriver(device, call->Irp) == STATUS_PENDING) {
            call->Pended = TRUE;
            io_wait(call);
        }
        status = io_conclude(call, TRUE);
        if (synchronous) {
            file->FinalStatus = status;
            KeSetEvent(&file->Event, IO_NO_INCREMENT, FALSE);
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
    call->Capture = cap;

    PDEVICE_OBJECT device = NULL;
    NTSTATUS status = io_reference(call, service, args);
    if (NT_SUCCESS(status)) {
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

static BOOLEAN io_service(ULONG service)
{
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
