#include <ntoskrnl.h>

extern ULONG NTAPI ExComputeTickCountMultiplier(ULONG);
extern ULONG ExpTickCountMultiplier;

static BOOLEAN CheckSystemToken(VOID)
{
    const LUID SystemId = SYSTEM_LUID;
    PACCESS_TOKEN Token = PsReferencePrimaryToken(PsGetCurrentProcess());
    LUID LogonId;
    BOOLEAN Valid;

    if (!Token)
        return FALSE;

    Valid = SeTokenType(Token) == TokenPrimary &&
            NT_SUCCESS(SeQueryAuthenticationIdToken(Token, &LogonId)) &&
            RtlEqualLuid(&LogonId, &SystemId);
    PsDereferencePrimaryToken(Token);
    return Valid;
}

static BOOLEAN CheckName(PCWSTR Path, POBJECT_TYPE Type, PVOID Expected)
{
    UNICODE_STRING Name;
    PVOID Object;
    BOOLEAN Matches;

    RtlInitUnicodeString(&Name, Path);
    if (!NT_SUCCESS(ObReferenceObjectByName(&Name, OBJ_CASE_INSENSITIVE, NULL,
                                             0, Type, KernelMode, NULL, &Object)))
        return FALSE;

    Matches = Object == Expected;
    ObDereferenceObject(Object);
    return Matches;
}

extern SLIST_HEADER MmDeadStackSListHead;
extern ULONG MmMaximumDeadKernelStacks;
extern NTSTATUS NTAPI PsLookupProcessThreadByCid(PCLIENT_ID, PEPROCESS *, PETHREAD *);

struct startup {
    int (*Run)(VOID);
    PVOID Stack;
};

static BOOLEAN CheckIdentity(VOID)
{
    PETHREAD Thread = PsGetCurrentThread(), Found;
    PEPROCESS Process = PsGetCurrentProcess(), Owner;
    CLIENT_ID Id = Thread->Cid;
    if (!Id.UniqueThread || Id.UniqueThread == Id.UniqueProcess ||
        Process != PsInitialSystemProcess || !Id.UniqueProcess ||
        Id.UniqueProcess != Process->UniqueProcessId ||
        Thread->ThreadsProcess != Process || !IsListEmpty(&Thread->IrpList) ||
        Thread->Tcb.State != Running || Thread->Tcb.PreviousMode != KernelMode ||
        !NT_SUCCESS(PsLookupProcessThreadByCid(&Id, &Owner, &Found)))
        return FALSE;
    BOOLEAN Matches = Owner == Process && Found == Thread;
    ObDereferenceObject(Found);
    ObDereferenceObject(Owner);
    Id.UniqueProcess = Id.UniqueThread;
    return Matches && PsLookupProcessThreadByCid(&Id, NULL, &Found) == STATUS_INVALID_CID;
}

static int PhaseOne(struct startup *Boot)
{
    PKTHREAD Current = KeGetCurrentThread();
    if (Current->StackBase != Boot->Stack || Current->Teb ||
        !Current->ContextSwitches || KeGetCurrentIrql() != PASSIVE_LEVEL ||
        !CheckIdentity() || !CheckSystemToken())
        return 119;
    ExpInitializationPhase = 1;

    /* The second ObInitSystem call creates and populates the private root. */
    if (!ObInitSystem())
        return 117;
    if (!CheckName(L"\\", ObpDirectoryObjectType, ObpRootDirectoryObject) ||
        !CheckName(L"\\ObjectTypes", ObpDirectoryObjectType, ObpTypeDirectoryObject) ||
        !CheckName(L"\\ObjectTypes\\Token", ObpTypeObjectType, SeTokenObjectType))
        return 118;
    if (!LpcInitSystem() || !LpcPortObjectType ||
        !CheckName(L"\\ObjectTypes\\Port", ObpTypeObjectType, LpcPortObjectType))
        return 219;
    return Boot->Run();
}

VOID NTAPI RbtPhaseOne(PVOID Context)
{
    ULONG_PTR Status = (ULONG)PhaseOne(Context);
    __asm__ volatile("syscall" : : "a"(0x10062), "D"(Status) : "rcx", "r11", "memory");
    __builtin_unreachable();
}

int NTAPI RbtNamespace(PVOID Stack, int (*Run)(VOID))
{
    PKPRCB Cpu = KeGetCurrentPrcb();
    struct startup Boot = { Run, Stack };
    Cpu->IdleThread = Cpu->CurrentThread;
    Cpu->ParentNode = KeNodeBlock[0];
    KeActiveProcessors = Cpu->ParentNode->ProcessorMask = Cpu->SetMember;
    /* Hosted deadlines and boot epoch are expressed in milliseconds. */
    KeSetTimeIncrement(10000, 10000);
    KiTimeIncrementReciprocal = KiComputeReciprocal(KeMaximumIncrement, &KiTimeIncrementShiftCount);
    ExpTickCountMultiplier = ExComputeTickCountMultiplier(KeMaximumIncrement);
    SharedUserData->TickCountMultiplier = ExpTickCountMultiplier;

    /* Security phase zero installs the real boot token on this process. */
    if (!SeInitSystem() || !CheckSystemToken())
        return 116;
    if (!MmMaximumDeadKernelStacks) return 120;
    InitializeSListHead(&MmDeadStackSListHead);
    MmDeleteKernelStack(Stack, FALSE);
    if (ExQueryDepthSList(&MmDeadStackSListHead) != 1 ||
        !PsInitSystem((PLOADER_PARAMETER_BLOCK)&Boot) ||
        ExQueryDepthSList(&MmDeadStackSListHead) ||
        !PsInitialSystemProcess || PsInitialSystemProcess == PsIdleProcess ||
        PsInitialSystemProcess->ObjectTable != ObpKernelHandleTable ||
        !Cpu->ReadySummary)
        return 121;
    KeSetPriorityThread(Cpu->IdleThread, LOW_PRIORITY);
    return 122; /* The hosted phase-one worker exits the domain. */
}
