#include <ntoskrnl.h>

extern POBJECT_TYPE ExTimerType, ExKeyedEventObjectType;
extern struct _EX_KEYED_EVENT *ExpCritSecOutOfMemoryEvent;
extern SLIST_HEADER MmDeadStackSListHead;
extern ULONG MmMaximumDeadKernelStacks;

enum
{
    SyncPrerequisites = 170,
    SyncEventType,
    SyncMutantType,
    SyncSemaphoreType,
    SyncTimerType,
    SyncKeyedEventType,
    SyncCreateEvent,
    SyncEventAccess,
    SyncEventState,
    SyncCreateThread,
    SyncThreadIdentity,
    SyncThreadWait,
    SyncThreadWake,
    SyncCloseThread,
    SyncCloseEvent
};

static KEVENT EventAcknowledged, ParkEvent;

static BOOLEAN ExpectEventReference(HANDLE Handle, ACCESS_MASK Access, NTSTATUS Expected)
{
    PVOID Object;
    NTSTATUS Status = ObReferenceObjectByHandle(Handle, Access, ExEventObjectType,
                                                UserMode, &Object, NULL);
    if (NT_SUCCESS(Status))
        ObDereferenceObject(Object);
    return Status == Expected;
}

static BOOLEAN CheckEventState(HANDLE Handle, PKEVENT Event)
{
    LARGE_INTEGER Poll = {0};
    LONG Previous;

    /* The Win32k queue event starts clear and a single wait consumes a set. */
    return ZwWaitForSingleObject(Handle, FALSE, &Poll) == STATUS_TIMEOUT &&
           ZwSetEvent(Handle, &Previous) == STATUS_SUCCESS && Previous == 0 &&
           KeReadStateEvent(Event) == 1 &&
           ZwWaitForSingleObject(Handle, FALSE, &Poll) == STATUS_SUCCESS &&
           ZwWaitForSingleObject(Handle, FALSE, &Poll) == STATUS_TIMEOUT &&
           ZwSetEvent(Handle, &Previous) == STATUS_SUCCESS && Previous == 0 &&
           ZwClearEvent(Handle) == STATUS_SUCCESS &&
           ZwWaitForSingleObject(Handle, FALSE, &Poll) == STATUS_TIMEOUT;
}

static VOID NTAPI EventWaiter(PVOID Context)
{
    PKEVENT Event = Context;
    NTSTATUS Status = KeWaitForSingleObject(Event, Executive, KernelMode, FALSE, NULL);
    ObDereferenceObject(Event);
    if (Status == STATUS_SUCCESS)
        KeSetEvent(&EventAcknowledged, IO_NO_INCREMENT, FALSE);

    /* Returning from a Ps start routine queues its stack to the thread reaper.
     * Hosted boot does not start executive workers; keep this thread blocked. */
    for (;;)
        KeWaitForSingleObject(&ParkEvent, Executive, KernelMode, FALSE, NULL);
}

static BOOLEAN IsWaitingOn(PKTHREAD Thread, PKEVENT Event)
{
    PKWAIT_BLOCK Wait = &Thread->WaitBlock[0];
    return Thread->State == Waiting && Thread->WaitBlockList == Wait &&
           Wait->Object == Event && Event->Header.WaitListHead.Flink == &Wait->WaitListEntry;
}

static int CheckRendezvous(PVOID Stack, HANDLE EventHandle, PKEVENT Event)
{
    PKTHREAD Caller = KeGetCurrentThread();
    OBJECT_ATTRIBUTES Attributes;
    CLIENT_ID Id;
    HANDLE Handle;
    PETHREAD Thread;
    LARGE_INTEGER Poll = {0};
    LONG Previous;
    int Result = SyncThreadIdentity;

    KeInitializeEvent(&EventAcknowledged, SynchronizationEvent, FALSE);
    KeInitializeEvent(&ParkEvent, SynchronizationEvent, FALSE);
    InitializeObjectAttributes(&Attributes, NULL, OBJ_KERNEL_HANDLE, NULL, NULL);

    /* Seed the initialized stock dead-stack cache rather than entering the
     * system-PTE allocator. Ps takes this single granted stack from the cache. */
    MmDeleteKernelStack(Stack, FALSE);
    ObReferenceObject(Event); /* The waiter owns this reference on creation. */
    if (!NT_SUCCESS(PsCreateSystemThread(&Handle, SYNCHRONIZE, &Attributes, NULL,
                                         &Id, EventWaiter, Event)))
    {
        ObDereferenceObject(Event);
        return SyncCreateThread;
    }

    if (NT_SUCCESS(ObReferenceObjectByHandle(Handle, SYNCHRONIZE, PsThreadType,
                                             KernelMode, (PVOID *)&Thread, NULL)))
    {
        if (!ExQueryDepthSList(&MmDeadStackSListHead) && Thread != PsGetCurrentThread() &&
            Thread->SystemThread && Thread->ThreadsProcess == PsInitialSystemProcess &&
            Id.UniqueProcess == PsGetCurrentProcessId() && Id.UniqueProcess == Thread->Cid.UniqueProcess &&
            Id.UniqueThread && Id.UniqueThread == Thread->Cid.UniqueThread &&
            Id.UniqueThread != PsGetCurrentThreadId() &&
            Thread->Tcb.StackBase == Stack &&
            Thread->Tcb.StackLimit == (ULONG_PTR)Stack - KERNEL_STACK_SIZE && !Thread->Tcb.Teb)
        {
            /* On the sole CPU this dispatches the waiter until it blocks; a
             * real-time priority keeps the event wake above the caller too. */
            KeSetPriorityThread(&Thread->Tcb, LOW_REALTIME_PRIORITY);
            Result = SyncThreadWait;
            if (KeGetCurrentThread() == Caller && KeGetCurrentIrql() == PASSIVE_LEVEL &&
                Thread->Tcb.ContextSwitches && Thread->Tcb.PreviousMode == KernelMode &&
                IsWaitingOn(&Thread->Tcb, Event))
            {
                Result = SyncThreadWake;
                if (ZwSetEvent(EventHandle, &Previous) == STATUS_SUCCESS && Previous == 0 &&
                    KeGetCurrentThread() == Caller && KeGetCurrentIrql() == PASSIVE_LEVEL &&
                    !KeReadStateEvent(Event) && IsListEmpty(&Event->Header.WaitListHead) &&
                    KeWaitForSingleObject(&EventAcknowledged, Executive, KernelMode,
                                          FALSE, &Poll) == STATUS_SUCCESS &&
                    IsWaitingOn(&Thread->Tcb, &ParkEvent))
                    Result = 0;
            }
        }
        ObDereferenceObject(Thread);
    }

    if (ZwClose(Handle) != STATUS_SUCCESS)
        return SyncCloseThread;
    return Result;
}

int NTAPI RbtSync(PVOID Stack)
{
    const ACCESS_MASK Access = EVENT_MODIFY_STATE | SYNCHRONIZE;
    HANDLE Handle;
    PKEVENT Event;
    OBJECT_HANDLE_INFORMATION Info;
    LARGE_INTEGER Poll = {0};
    int Result;

    if (ExpInitializationPhase != 1 || !ObpTypeDirectoryObject ||
        KeGetCurrentIrql() != PASSIVE_LEVEL || ExGetPreviousMode() != KernelMode ||
        PsGetCurrentProcess() != PsInitialSystemProcess ||
        KeGetCurrentThread()->Priority >= LOW_REALTIME_PRIORITY ||
        !Stack || (ULONG_PTR)Stack % PAGE_SIZE ||
        !MmMaximumDeadKernelStacks || ExQueryDepthSList(&MmDeadStackSListHead) ||
        ExEventObjectType || ExMutantObjectType || ExSemaphoreObjectType ||
        ExTimerType || ExKeyedEventObjectType)
        return SyncPrerequisites;

    /* Stock Ex phase one follows Ob phase one. Take only the object-type
     * initializers needed here, not the worker, callback or profiling setup. */
    if (!ExpInitializeEventImplementation()) return SyncEventType;
    if (!ExpInitializeMutantImplementation()) return SyncMutantType;
    if (!ExpInitializeSemaphoreImplementation()) return SyncSemaphoreType;
    if (!ExpInitializeTimerImplementation()) return SyncTimerType;
    /* RTL critical sections fall back to \KernelObjects\CritSecOutOfMemoryEvent. */
    if (!ExpInitializeKeyedEventImplementation() || !ExpCritSecOutOfMemoryEvent)
        return SyncKeyedEventType;

    /* As with the Win32k queue handle, omit OBJ_KERNEL_HANDLE so the handle
     * is genuinely usable under a UserMode lookup. */
    if (ZwCreateEvent(&Handle, Access, NULL, SynchronizationEvent, FALSE) != STATUS_SUCCESS)
        return SyncCreateEvent;

    Result = SyncEventAccess;
    if (NT_SUCCESS(ObReferenceObjectByHandle(Handle, Access, ExEventObjectType,
                                             UserMode, (PVOID *)&Event, &Info)))
    {
        if (Info.GrantedAccess == Access &&
            ExpectEventReference(Handle, EVENT_QUERY_STATE, STATUS_ACCESS_DENIED))
            Result = CheckEventState(Handle, Event) ? CheckRendezvous(Stack, Handle, Event) : SyncEventState;
    }
    else
    {
        Event = NULL;
    }

    if (ZwClose(Handle) != STATUS_SUCCESS ||
        !ExpectEventReference(Handle, SYNCHRONIZE, STATUS_INVALID_HANDLE))
        Result = SyncCloseEvent;
    else if (Result == 0)
    {
        /* The server's reference still owns the dispatcher object after the
         * client handle has gone, as it does during queue teardown. */
        if (KeSetEvent(Event, IO_NO_INCREMENT, FALSE) ||
            KeWaitForSingleObject(Event, Executive, KernelMode, FALSE, &Poll) != STATUS_SUCCESS ||
            KeReadStateEvent(Event))
            Result = SyncCloseEvent;
    }
    if (Event)
        ObDereferenceObject(Event);
    return Result;
}
