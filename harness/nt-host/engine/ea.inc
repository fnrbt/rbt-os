/* NtQueryEaFile and NtSetEaFile, included by the generated iofunc.c in place
 * of its stubs. Only the CowFs volume (W:) has extended attributes. Both
 * calls capture and return caller data with the file object unlocked, and the
 * IRP refers only to kernel memory. */

/* The largest EA list that CowFs exchanges in one page. */
#define RBT_EA_MAX 3968

/* documents.c: true only for a live file on the CowFs device. */
extern BOOLEAN RbtCowFile(PFILE_OBJECT);

/* irp.c: signals a pended request and leaves the IRP to its owner. */
IO_COMPLETION_ROUTINE IopSynchronousCompletion;

/* Other volumes keep the stock result, whatever access the handle has. */
static NTSTATUS
IopReferenceEaFile(HANDLE FileHandle, ACCESS_MASK Access, KPROCESSOR_MODE PreviousMode,
                   PFILE_OBJECT *FileObject)
{
    OBJECT_HANDLE_INFORMATION Information;
    NTSTATUS Status;

    Status = ObReferenceObjectByHandle(FileHandle, 0, IoFileObjectType, PreviousMode,
                                       (PVOID *)FileObject, &Information);
    if (!NT_SUCCESS(Status)) return Status;

    if (!RbtCowFile(*FileObject)) Status = STATUS_NOT_IMPLEMENTED;
    else if (!(Information.GrantedAccess & Access)) Status = STATUS_ACCESS_DENIED;
    if (!NT_SUCCESS(Status)) ObDereferenceObject(*FileObject);
    return Status;
}

static PVOID
IopAllocateEaBuffer(ULONG Length)
{
    /* Quota allocations must not be empty. */
    return ExAllocatePoolWithQuotaTag(NonPagedPool | POOL_QUOTA_FAIL_INSTEAD_OF_RAISE,
                                      max(Length, 1), TAG_EA);
}

/* A failure means that no request was sent. Otherwise Result has its outcome.
 * The completion routine keeps the IRP and its buffer from IopCompleteRequest,
 * which would write to the caller before the file object is unlocked. */
static NTSTATUS
IopPerformEaRequest(PFILE_OBJECT FileObject, KPROCESSOR_MODE PreviousMode, UCHAR MajorFunction,
                    UCHAR Flags, PVOID SystemBuffer, ULONG Length, PIO_STATUS_BLOCK Result)
{
    PDEVICE_OBJECT DeviceObject = IoGetRelatedDeviceObject(FileObject);
    BOOLEAN Synchronous = BooleanFlagOn(FileObject->Flags, FO_SYNCHRONOUS_IO);
    PIO_STACK_LOCATION Stack;
    NTSTATUS Status;
    KEVENT Event;
    PIRP Irp;

    Irp = IoAllocateIrp(DeviceObject->StackSize, FALSE);
    if (!Irp) return STATUS_INSUFFICIENT_RESOURCES;

    if (Synchronous)
    {
        Status = IopLockFileObject(FileObject, PreviousMode);
        if (Status != STATUS_SUCCESS)
        {
            /* STATUS_USER_APC and STATUS_ALERTED are success codes. */
            IoFreeIrp(Irp);
            return NT_SUCCESS(Status) ? STATUS_CANCELLED : Status;
        }
        KeClearEvent(&FileObject->Event);
    }

    Irp->RequestorMode = PreviousMode;
    Irp->Flags = IRP_BUFFERED_IO | IRP_SYNCHRONOUS_API;
    Irp->AssociatedIrp.SystemBuffer = SystemBuffer;
    Irp->Tail.Overlay.Thread = PsGetCurrentThread();
    Irp->Tail.Overlay.OriginalFileObject = FileObject;

    Stack = IoGetNextIrpStackLocation(Irp);
    Stack->MajorFunction = MajorFunction;
    Stack->Flags = Flags;
    Stack->FileObject = FileObject;
    if (MajorFunction == IRP_MJ_QUERY_EA)
    {
        Irp->Flags |= IRP_INPUT_OPERATION;
        Stack->Parameters.QueryEa.Length = Length;
    }
    else
    {
        Stack->Parameters.SetEa.Length = Length;
    }

    KeInitializeEvent(&Event, NotificationEvent, FALSE);
    IoSetCompletionRoutine(Irp, IopSynchronousCompletion, &Event, TRUE, TRUE, TRUE);
    IopUpdateOperationCount(IopOtherTransfer);

    /* A KernelMode wait cannot be abandoned while the driver has the IRP. */
    if (IoCallDriver(DeviceObject, Irp) == STATUS_PENDING)
        KeWaitForSingleObject(&Event, Executive, KernelMode, FALSE, NULL);

    Result->Status = Irp->IoStatus.Status;
    Result->Information = Irp->IoStatus.Information;
    IoFreeIrp(Irp);

    if (!NT_ERROR(Result->Status))
        IopUpdateTransferCount(IopOtherTransfer, (ULONG)Result->Information);
    if (Synchronous)
    {
        FileObject->FinalStatus = Result->Status;
        KeSetEvent(&FileObject->Event, IO_NO_INCREMENT, FALSE);
        IopUnlockFileObject(FileObject);
    }
    return STATUS_SUCCESS;
}

/* Copy the fields, not the structure: Status shares a union with a pointer,
 * so half of that union is kernel stack residue. */
static NTSTATUS
IopReturnEaStatus(PIO_STATUS_BLOCK IoStatusBlock, const IO_STATUS_BLOCK *Result)
{
    NTSTATUS Status = Result->Status;

    _SEH2_TRY
    {
        IoStatusBlock->Information = Result->Information;
        IoStatusBlock->Status = Result->Status;
    }
    _SEH2_EXCEPT(EXCEPTION_EXECUTE_HANDLER)
    {
        Status = _SEH2_GetExceptionCode();
    }
    _SEH2_END;
    return Status;
}

/* CowFs returns only the full list, so EaList, EaIndex and ReturnSingleEntry
 * are refused. */
NTSTATUS
NTAPI
NtQueryEaFile(IN HANDLE FileHandle,
              OUT PIO_STATUS_BLOCK IoStatusBlock,
              OUT PVOID Buffer,
              IN ULONG Length,
              IN BOOLEAN ReturnSingleEntry,
              IN PVOID EaList OPTIONAL,
              IN ULONG EaListLength,
              IN PULONG EaIndex OPTIONAL,
              IN BOOLEAN RestartScan)
{
    KPROCESSOR_MODE PreviousMode = ExGetPreviousMode();
    ULONG Capacity = min(Length, RBT_EA_MAX);
    PVOID SystemBuffer = NULL;
    PFILE_OBJECT FileObject;
    IO_STATUS_BLOCK Result;
    NTSTATUS Status;
    PAGED_CODE();

    Status = IopReferenceEaFile(FileHandle, FILE_READ_EA, PreviousMode, &FileObject);
    if (!NT_SUCCESS(Status)) return Status;

    if (ReturnSingleEntry || EaList || EaIndex)
    {
        Status = STATUS_NOT_SUPPORTED;
        goto Done;
    }

    if (PreviousMode != KernelMode)
    {
        _SEH2_TRY
        {
            ProbeForWriteIoStatusBlock(IoStatusBlock);
            ProbeForWrite(Buffer, Length, sizeof(ULONG));
        }
        _SEH2_EXCEPT(EXCEPTION_EXECUTE_HANDLER)
        {
            Status = _SEH2_GetExceptionCode();
        }
        _SEH2_END;
        if (!NT_SUCCESS(Status)) goto Done;
    }

    SystemBuffer = IopAllocateEaBuffer(Capacity);
    if (!SystemBuffer)
    {
        Status = STATUS_INSUFFICIENT_RESOURCES;
        goto Done;
    }
    /* The driver need not write the padding between entries. */
    RtlZeroMemory(SystemBuffer, Capacity);

    Status = IopPerformEaRequest(FileObject, PreviousMode, IRP_MJ_QUERY_EA,
                                 RestartScan ? SL_RESTART_SCAN : 0,
                                 SystemBuffer, Capacity, &Result);
    if (!NT_SUCCESS(Status)) goto Done;

    /* Warnings such as STATUS_BUFFER_OVERFLOW return data too. */
    if (!NT_ERROR(Result.Status))
    {
        if (Result.Information > Capacity)
        {
            Result.Status = STATUS_DRIVER_INTERNAL_ERROR;
            Result.Information = 0;
        }
        else
        {
            _SEH2_TRY
            {
                RtlCopyMemory(Buffer, SystemBuffer, Result.Information);
            }
            _SEH2_EXCEPT(EXCEPTION_EXECUTE_HANDLER)
            {
                Result.Status = _SEH2_GetExceptionCode();
                Result.Information = 0;
            }
            _SEH2_END;
        }
    }
    Status = IopReturnEaStatus(IoStatusBlock, &Result);

Done:
    if (SystemBuffer) ExFreePoolWithTag(SystemBuffer, TAG_EA);
    ObDereferenceObject(FileObject);
    return Status;
}

NTSTATUS
NTAPI
NtSetEaFile(IN HANDLE FileHandle,
            IN PIO_STATUS_BLOCK IoStatusBlock,
            IN PVOID EaBuffer,
            IN ULONG EaBufferSize)
{
    KPROCESSOR_MODE PreviousMode = ExGetPreviousMode();
    PVOID SystemBuffer = NULL;
    PFILE_OBJECT FileObject;
    IO_STATUS_BLOCK Result;
    ULONG ErrorOffset;
    NTSTATUS Status;
    PAGED_CODE();

    Status = IopReferenceEaFile(FileHandle, FILE_WRITE_EA, PreviousMode, &FileObject);
    if (!NT_SUCCESS(Status)) return Status;

    if (EaBufferSize > RBT_EA_MAX)
    {
        Status = STATUS_EA_TOO_LARGE;
        goto Done;
    }

    SystemBuffer = IopAllocateEaBuffer(EaBufferSize);
    if (!SystemBuffer)
    {
        Status = STATUS_INSUFFICIENT_RESOURCES;
        goto Done;
    }

    _SEH2_TRY
    {
        if (PreviousMode != KernelMode)
        {
            ProbeForWriteIoStatusBlock(IoStatusBlock);
            ProbeForRead(EaBuffer, EaBufferSize, sizeof(ULONG));
        }
        RtlCopyMemory(SystemBuffer, EaBuffer, EaBufferSize);
    }
    _SEH2_EXCEPT(EXCEPTION_EXECUTE_HANDLER)
    {
        Status = _SEH2_GetExceptionCode();
    }
    _SEH2_END;
    if (!NT_SUCCESS(Status)) goto Done;

    /* Check the captured list, which the caller can no longer change. */
    Status = IoCheckEaBufferValidity(SystemBuffer, EaBufferSize, &ErrorOffset);
    if (!NT_SUCCESS(Status))
    {
        Result.Status = Status;
        Result.Information = ErrorOffset;
    }
    else
    {
        Status = IopPerformEaRequest(FileObject, PreviousMode, IRP_MJ_SET_EA, 0,
                                     SystemBuffer, EaBufferSize, &Result);
        if (!NT_SUCCESS(Status)) goto Done;
    }
    Status = IopReturnEaStatus(IoStatusBlock, &Result);

Done:
    if (SystemBuffer) ExFreePoolWithTag(SystemBuffer, TAG_EA);
    ObDereferenceObject(FileObject);
    return Status;
}
