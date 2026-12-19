#include <ntoskrnl.h>
#include "client.h"
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>

extern PVOID PspSystemDllSection;
extern PVOID ExpNlsTableBase;
extern NTSTATUS NTAPI PspInitializeSystemDll(VOID);
extern SLIST_HEADER MmDeadStackSListHead;
extern ULONG MmMaximumDeadKernelStacks;
extern NTSTATUS NTAPI PsLookupProcessThreadByCid(PCLIENT_ID, PEPROCESS *, PETHREAD *);

typedef enum { CsrApiWorker, SbApiWorker, ApiWorkerCount } API_WORKER_INDEX;

typedef struct {
    HANDLE Handle;
    HANDLE ThreadId;
    PVOID Entry;
} API_WORKER;

#define API_STACK_ALLOCATION 0x8003800000ULL
#define API_STACK_LIMIT 0x80039f0000ULL
#define API_STACK_TOP 0x8003a00000ULL

static const struct {
    PVOID Teb;
    PVOID KernelStack;
    ULONG_PTR StackOffset;
    ULONG MessageBytes;
} ApiGrants[ApiWorkerCount] = {
    [CsrApiWorker] = {RBT_API_TEB, (PVOID)0x8001857000ULL, 0, 376},
    [SbApiWorker] = {RBT_SB_TEB, (PVOID)0x8001867000ULL, 0x200000, 288},
};

/* One boot-owned, non-transferable mirror per kernel PE instance. The
 * scheduler may retain this binding while the client is parked. */
static struct {
    PEPROCESS Process;
    PVOID Image;
    PVOID Entry;
    PVOID Section;
    RBT_CHECK_GUI Check;
    BOOLEAN Launch;
    HANDLE KnownDlls[RbtImageCount - RBT_FIRST_KNOWN_DLL];
    HANDLE Directory;
    HANDLE Sessions;
    HANDLE Links;
    HANDLE SessionZero;
    HANDLE BaseDirectory;
    HANDLE PowerRequest;
    HANDLE MediaRequest;
    HANDLE ApiPort;
    HANDLE SbApiPort;
    HANDLE ApiReady;
    API_WORKER Workers[ApiWorkerCount];
    PETHREAD InitialThread;
    PVOID CreatingTeb;
    PVOID SharedSection;
    KEVENT Park;
    int Result;
} Client;

BOOLEAN NTAPI RbtAcquireMirror(PEPROCESS Process, PULONG_PTR Directory)
{
    if (!Client.Section || Process->SectionObject != Client.Section || Client.Process ||
        PsGetCurrentProcess() != PsInitialSystemProcess || !Client.Image)
        return FALSE;
    Client.Process = Process;
    Directory[0] = PsInitialSystemProcess->Pcb.DirectoryTableBase[0];
    Directory[1] = PsInitialSystemProcess->Pcb.DirectoryTableBase[1];
    return TRUE;
}

PVOID NTAPI RbtTebGrant(VOID)
{
    return Client.CreatingTeb ? Client.CreatingTeb : RBT_TEB;
}

/* ARM3 owns the VADs and quota, RBT owns these pages until root teardown. */
BOOLEAN NTAPI RbtPrivateVad(ULONG_PTR First, ULONG_PTR Last)
{
    if (RbtIsClientTeb((PVOID)(First << PAGE_SHIFT)))
        return Last == First + BYTES_TO_PAGES(sizeof(TEB)) - 1;
    return First == Last && (First == ((ULONG_PTR)RBT_PEB >> PAGE_SHIFT) ||
                             First == (USER_SHARED_DATA >> PAGE_SHIFT));
}

VOID NTAPI RbtReleaseMirror(PEPROCESS Process)
{
    if (Client.Process != Process) __builtin_trap();
    Client.Process = NULL;
    Client.Section = NULL;
}

static API_WORKER_INDEX FindApiWorker(PETHREAD Thread)
{
    for (API_WORKER_INDEX Index = CsrApiWorker; Index < ApiWorkerCount; ++Index)
        if (Thread->Tcb.Teb == ApiGrants[Index].Teb &&
            Thread->Cid.UniqueThread == Client.Workers[Index].ThreadId)
            return Index;
    return ApiWorkerCount;
}

static BOOLEAN InitialApc(PETHREAD Thread, PTEB Teb, PVOID Entry, PVOID Parameter)
{
    PKTRAP_FRAME Trap = KeGetTrapFrame(&Thread->Tcb);
    ULONG_PTR Top = (ULONG_PTR)Teb->NtTib.StackBase;
    ULONG_PTR EntryStack = Top - 5 * sizeof(PVOID);
    ULONG_PTR Address = ALIGN_DOWN_BY(EntryStack - sizeof(UAPC_FRAME), 16);
    if (Trap->Rip != (ULONG_PTR)KeUserApcDispatcher || Trap->Rsp != Address ||
        Address < (ULONG_PTR)Teb->NtTib.StackLimit || Trap->PreviousMode != UserMode ||
        (Trap->SegCs & MODE_MASK) != UserMode || !SharedUserData->Cookie)
        return FALSE;
    PUAPC_FRAME Frame = (PUAPC_FRAME)Address;
    PCONTEXT Saved = &Frame->Context;
    return Saved->P1Home == 0 && Saved->P2Home == (ULONG_PTR)PspSystemDllBase &&
           Saved->P3Home == 0 && Saved->P4Home == (ULONG_PTR)PspSystemDllEntryPoint &&
           Saved->Rip == (ULONG_PTR)Entry && Saved->Rsp == EntryStack &&
           Saved->Rcx == (ULONG_PTR)Parameter &&
           Frame->MachineFrame.Rip == Saved->Rip && Frame->MachineFrame.Rsp == Saved->Rsp;
}

/* The stopped peer never supplies a kernel pointer. Its request is copied
 * into this instance's private exchange page and decoded in UserMode. */
typedef struct {
    ULONG Bytes;
    ACCESS_MASK Access;
    HANDLE Input;
    HANDLE Result;
    SIZE_T Size;
    WCHAR Name[512];
    ULONG Flags;
    ULONG ExtraBytes;
    WCHAR Extra[512];
    ULONG TargetBytes;
    WCHAR Target[512];
} LOADER_REQUEST;
C_ASSERT(FIELD_OFFSET(LOADER_REQUEST, Name) == 32);
C_ASSERT(FIELD_OFFSET(LOADER_REQUEST, Extra) == 1064);
C_ASSERT(FIELD_OFFSET(LOADER_REQUEST, TargetBytes) == 2088);
C_ASSERT(FIELD_OFFSET(LOADER_REQUEST, Target) == 2092);
C_ASSERT(sizeof(LOADER_REQUEST) <= PAGE_SIZE);

#define CSR_BASE ((PVOID)0x8007400000ULL)
#define CSR_SIZE 0xc00000

static NTSTATUS CreateShared(LOADER_REQUEST *Request)
{
    LARGE_INTEGER Size;
    Size.QuadPart = CSR_SIZE;
    if (Client.SharedSection || Request->Access != SECTION_ALL_ACCESS)
        return STATUS_ACCESS_DENIED;
    NTSTATUS Status = NtCreateSection(&Request->Result, Request->Access, NULL, &Size,
        PAGE_EXECUTE_READWRITE, SEC_BASED | SEC_RESERVE, NULL);
    if (!NT_SUCCESS(Status)) return Status;
    Status = ObReferenceObjectByHandle(Request->Result, SECTION_MAP_READ | SECTION_MAP_WRITE,
        MmSectionObjectType, UserMode, &Client.SharedSection, NULL);
    if (!NT_SUCCESS(Status)) NtClose(Request->Result);
    return Status;
}

static NTSTATUS MapShared(LOADER_REQUEST *Request)
{
    PVOID Section;
    NTSTATUS Status = ObReferenceObjectByHandle(Request->Input, SECTION_MAP_READ | SECTION_MAP_WRITE,
        MmSectionObjectType, UserMode, &Section, NULL);
    if (!NT_SUCCESS(Status)) return Status;
    if (Section != Client.SharedSection) Status = STATUS_ACCESS_DENIED;
    else
    {
        /* ARM3 owns the based VAD. This reservation does not install any
         * hardware mappings; RBT page permissions are granted on commit. */
        Status = NtMapViewOfSection(Request->Input, NtCurrentProcess(), &Request->Result,
            0, 0, NULL, &Request->Size, ViewUnmap, MEM_TOP_DOWN, PAGE_EXECUTE_READWRITE);
    }
    ObDereferenceObject(Section);
    return Status;
}

C_ASSERT(FIELD_OFFSET(PEB, KernelCallbackTable) == 0x58);
C_ASSERT(FIELD_OFFSET(PEB, ReadOnlySharedMemoryBase) == 0x88);
C_ASSERT(FIELD_OFFSET(PEB, ReadOnlyStaticServerData) == 0x98);

BOOLEAN NTAPI RbtSharedVad(PEPROCESS Process, PMMVAD Vad)
{
    PSECTION Section = Client.SharedSection;
    return Section && Process == Client.Process && !Vad->u.VadFlags.PrivateMemory &&
           Vad->ControlArea == Section->Segment->ControlArea &&
           Vad->StartingVpn == ((ULONG_PTR)CSR_BASE >> PAGE_SHIFT) &&
           Vad->EndingVpn == Vad->StartingVpn + CSR_SIZE / PAGE_SIZE - 1;
}

static NTSTATUS SharedMemory(ULONG_PTR Service, LOADER_REQUEST *Request)
{
    if (!Client.SharedSection) return STATUS_ACCESS_DENIED;
    if (Service == 186)
    {
        if (Request->Input != CSR_BASE) return STATUS_ACCESS_DENIED;
        C_ASSERT(sizeof(MEMORY_BASIC_INFORMATION) == 48);
        RtlZeroMemory(Request->Name, sizeof(MEMORY_BASIC_INFORMATION));
        return NtQueryVirtualMemory(NtCurrentProcess(), CSR_BASE, MemoryBasicInformation,
                                    Request->Name, sizeof(MEMORY_BASIC_INFORMATION), NULL);
    }

    /* The relay puts the commit byte count in Access; Size is output-only. */
    ULONG_PTR Offset = (ULONG_PTR)Request->Input - (ULONG_PTR)CSR_BASE;
    SIZE_T Size = Request->Access;
    if (Offset >= CSR_SIZE || !Size || Size > CSR_SIZE - Offset ||
        ((Offset | Size) & (PAGE_SIZE - 1)))
        return STATUS_ACCESS_DENIED;

    Request->Result = Request->Input;
    Request->Size = Size;
    return NtAllocateVirtualMemory(NtCurrentProcess(), &Request->Result, 0, &Request->Size,
                                   MEM_COMMIT, PAGE_READWRITE);
}

static NTSTATUS MapKnownDll(LOADER_REQUEST *Request)
{
    PVOID Section;
    NTSTATUS Status = ObReferenceObjectByHandle(Request->Input,
        SECTION_MAP_READ | SECTION_MAP_EXECUTE | SECTION_MAP_WRITE,
        MmSectionObjectType, UserMode, &Section, NULL);
    if (!NT_SUCCESS(Status)) return Status;
    Status = RbtMapKnownDll(Section, Client.Process, &Request->Result, &Request->Size);
    ObDereferenceObject(Section);
    return Status;
}

/* Only the process-local, self-issued TOKEN_QUERY request crosses the
 * boundary. Return the in-record SID offset, never a host pointer. */
static NTSTATUS QueryUser(LOADER_REQUEST *Request)
{
    ULONG Length = 0;
    PTOKEN_USER User = (PTOKEN_USER)Request->Name;
    RtlZeroMemory(User, sizeof(Request->Name));
    NTSTATUS Status = NtQueryInformationToken(Request->Input, TokenUser,
        Request->Bytes ? User : NULL, Request->Bytes, &Length);
    Request->Size = Length;
    if (NT_SUCCESS(Status))
    {
        if (Length < sizeof(*User) || Length > Request->Bytes || User->User.Sid != (PSID)(User + 1))
            return STATUS_INVALID_PARAMETER;
        User->User.Sid = NULL;
    }
    return Status;
}

static NTSTATUS CaptureDacl(LOADER_REQUEST *Request, PSECURITY_DESCRIPTOR Descriptor)
{
    PACL Acl = (PACL)Request->Extra;
    if (Request->ExtraBytes < sizeof(ACL) || Request->ExtraBytes > sizeof(Request->Extra) ||
        Acl->AclSize != Request->ExtraBytes || !RtlValidAcl(Acl)) return STATUS_INVALID_PARAMETER;
    NTSTATUS Status = RtlCreateSecurityDescriptor(Descriptor, SECURITY_DESCRIPTOR_REVISION);
    if (!NT_SUCCESS(Status)) return Status;
    return RtlSetDaclSecurityDescriptor(Descriptor, TRUE, Acl, FALSE);
}

static NTSTATUS SessionObject(ULONG_PTR Service, LOADER_REQUEST *Request, PUNICODE_STRING Name)
{
    static const UNICODE_STRING Links = RTL_CONSTANT_STRING(L"\\Sessions\\BNOLINKS");
    static const UNICODE_STRING Zero = RTL_CONSTANT_STRING(L"0");
    static const UNICODE_STRING Base = RTL_CONSTANT_STRING(L"\\BaseNamedObjects");
    static const UNICODE_STRING Session = RTL_CONSTANT_STRING(L"\\Sessions\\0");
    static const UNICODE_STRING Dos = RTL_CONSTANT_STRING(L"DosDevices");
    static const UNICODE_STRING Windows = RTL_CONSTANT_STRING(L"\\Windows");
    static const UNICODE_STRING Global = RTL_CONSTANT_STRING(L"Global");
    static const UNICODE_STRING Local = RTL_CONSTANT_STRING(L"Local");
    static const UNICODE_STRING SessionLink = RTL_CONSTANT_STRING(L"Session");
    static const UNICODE_STRING Restricted = RTL_CONSTANT_STRING(L"Restricted");
    static const UNICODE_STRING Nls = RTL_CONSTANT_STRING(L"\\NLS");
    ULONG Open = OBJ_CASE_INSENSITIVE | OBJ_OPENIF;
    OBJECT_ATTRIBUTES Attributes;
    SECURITY_DESCRIPTOR Descriptor;
    InitializeObjectAttributes(&Attributes, Name, Request->Flags, Request->Input, NULL);
    if (Service == 54)
    {
        if (Request->Access != SYMBOLIC_LINK_ALL_ACCESS) return STATUS_ACCESS_DENIED;
        PCUNICODE_STRING Expected = &Base;
        if (Client.BaseDirectory && Request->Input == Client.BaseDirectory &&
            Request->Flags == (Open | OBJ_PERMANENT))
        {
            if (RtlEqualUnicodeString(Name, &SessionLink, TRUE)) Expected = &Links;
            else if (!RtlEqualUnicodeString(Name, &Global, TRUE) &&
                     !RtlEqualUnicodeString(Name, &Local, TRUE)) return STATUS_ACCESS_DENIED;
            NTSTATUS Status = CaptureDacl(Request, &Descriptor);
            if (!NT_SUCCESS(Status)) return Status;
            Attributes.SecurityDescriptor = &Descriptor;
        }
        else if (!Client.Links || Request->Input != Client.Links || Request->Flags != Open ||
                 !RtlEqualUnicodeString(Name, &Zero, FALSE) || Request->ExtraBytes)
            return STATUS_ACCESS_DENIED;
        if (Request->TargetBytes != Expected->MaximumLength ||
            !RtlEqualMemory(Request->Target, Expected->Buffer, Expected->MaximumLength))
            return STATUS_ACCESS_DENIED;
        UNICODE_STRING Target = {Expected->Length, Expected->MaximumLength, Request->Target};
        return NtCreateSymbolicLinkObject(&Request->Result, Request->Access, &Attributes, &Target);
    }
    if (!Request->Input && Request->Flags == (OBJ_CASE_INSENSITIVE | OBJ_PERMANENT) &&
        Request->Access == (DIRECTORY_TRAVERSE | DIRECTORY_CREATE_OBJECT) &&
        RtlEqualUnicodeString(Name, &Nls, TRUE))
    {
        NTSTATUS Status = CaptureDacl(Request, &Descriptor);
        if (!NT_SUCCESS(Status)) return Status;
        Attributes.SecurityDescriptor = &Descriptor;
        return NtCreateDirectoryObject(&Request->Result, Request->Access, &Attributes);
    }
    if (Request->Access != DIRECTORY_ALL_ACCESS) return STATUS_ACCESS_DENIED;
    PHANDLE Keep = NULL;
    if (!Request->Input && Request->Flags == Open && RtlEqualUnicodeString(Name, &Links, TRUE))
        Keep = &Client.Links;
    else if (!Request->Input && Request->Flags == Open && RtlEqualUnicodeString(Name, &Session, TRUE))
        Keep = &Client.SessionZero;
    else if (Client.SessionZero && Request->Input == Client.SessionZero &&
             Request->Flags == OBJ_CASE_INSENSITIVE && RtlEqualUnicodeString(Name, &Dos, TRUE))
        Keep = NULL;
    else if (!Request->Input && Request->Flags == (Open | OBJ_PERMANENT) &&
             RtlEqualUnicodeString(Name, &Base, TRUE) && !Client.BaseDirectory)
        Keep = &Client.BaseDirectory;
    else if (Client.BaseDirectory && Request->Input == Client.BaseDirectory &&
             Request->Flags == (Open | OBJ_PERMANENT) && RtlEqualUnicodeString(Name, &Restricted, TRUE))
        Keep = NULL;
    else if (Request->Input || Request->Flags != (Open | OBJ_PERMANENT) ||
             !RtlEqualUnicodeString(Name, &Windows, TRUE)) return STATUS_ACCESS_DENIED;
    if (Keep == &Client.SessionZero || Keep == &Client.BaseDirectory || Request->Input)
    {
        NTSTATUS Status = CaptureDacl(Request, &Descriptor);
        if (!NT_SUCCESS(Status)) return Status;
        Attributes.SecurityDescriptor = &Descriptor;
    }
    else if (Request->ExtraBytes) return STATUS_INVALID_PARAMETER;
    NTSTATUS Status = NtCreateDirectoryObject(&Request->Result, Request->Access, &Attributes);
    if (NT_SUCCESS(Status) && Keep) *Keep = Request->Result;
    return Status;
}

/* Only the shared CSRSS launch stack is writable in both domains. Activate
 * the actual Win32k process/thread on the first USER call, not at APC entry. */
static NTSTATUS ConnectUser(LOADER_REQUEST *Request)
{
    typedef NTSTATUS (NTAPI *CONNECT)(HANDLE, PVOID, ULONG);
    const KSERVICE_TABLE_DESCRIPTOR *Table = &KeServiceDescriptorTableShadow[1];
    PETHREAD Thread = PsGetCurrentThread();
    ULONG_PTR Buffer = (ULONG_PTR)Request->Input;
    const ULONG Index = 0xfa;
    if (Buffer < 0x8001951000ULL || Buffer > 0x80019b1000ULL - 0x240 ||
        (Buffer & 7) || Request->Bytes != 0x240 || !Table->Base || !Table->Number ||
        Index >= Table->Limit || Table->Number[Index] != 3 * sizeof(PVOID) ||
        !Table->Base[Index] || PsGetProcessWin32Process(Client.Process) ||
        PsGetThreadWin32Thread(Thread)) return STATUS_INVALID_PARAMETER;
    NTSTATUS Status = PspW32ProcessCallout(Client.Process, TRUE);
    if (!NT_SUCCESS(Status)) return Status;
    Status = PspW32ThreadCallout(Thread, PsW32ThreadCalloutInitialize);
    if (!NT_SUCCESS(Status)) return Status;
    if (Client.Check(PsGetProcessWin32Process(Client.Process), PsGetThreadWin32Thread(Thread)))
        return STATUS_UNSUCCESSFUL;
    return ((CONNECT)Table->Base[Index])(NtCurrentProcess(), Request->Input, Request->Bytes);
}

static BOOLEAN StackField(ULONG_PTR Address, SIZE_T Bytes, ULONG_PTR Limit, ULONG_PTR Top)
{
    return Address >= Limit && Address <= Top - Bytes && !(Address & 7);
}

/* Thread creation captures pointers only from the stopped initial thread's
 * launch stack, which is mapped in both roots. */
static BOOLEAN LaunchField(ULONG_PTR Address, SIZE_T Bytes)
{
    return StackField(Address, Bytes, 0x8001951000ULL, 0x80019b1000ULL);
}

static NTSTATUS CreateApiThread(LOADER_REQUEST *Request)
{
    if (PsGetCurrentThread() != Client.InitialThread) return STATUS_ACCESS_DENIED;
    API_WORKER_INDEX Index = Client.SbApiPort ? SbApiWorker : CsrApiWorker;
    API_WORKER *Worker = &Client.Workers[Index];
    ULONG_PTR Offset = ApiGrants[Index].StackOffset;
    HANDLE Parameter = Index == CsrApiWorker ? Client.ApiReady : NULL;
    ULONG_PTR Fields[4];
    RtlCopyMemory(Fields, Request->Name, sizeof(Fields));
    PHANDLE Handle = (PHANDLE)Fields[0];
    PCLIENT_ID Id = (PCLIENT_ID)Fields[1];
    PCONTEXT Context = (PCONTEXT)Fields[2];
    PINITIAL_TEB Stack = (PINITIAL_TEB)Fields[3];
    if (Worker->Handle || (Index == CsrApiWorker && !Parameter) || Request->Bytes != sizeof(Fields) ||
        /* WS03 user headers request fewer rights than the kernel macro. */
        Request->Access != (STANDARD_RIGHTS_REQUIRED | SYNCHRONIZE | 0x3ff) ||
        !LaunchField(Fields[0], sizeof(*Handle)) ||
        !LaunchField(Fields[1], sizeof(*Id)) || !LaunchField(Fields[2], sizeof(*Context)) ||
        !LaunchField(Fields[3], sizeof(*Stack)) || Context->Rip < 0x8001800000ULL ||
        Context->Rip >= 0x8001811000ULL || Context->Rcx != (ULONG_PTR)Parameter ||
        Context->Rsp != API_STACK_TOP + Offset || Stack->StackBase != (PVOID)Context->Rsp ||
        Stack->StackLimit != (PVOID)(API_STACK_LIMIT + Offset) ||
        Stack->AllocatedStackBase != (PVOID)(API_STACK_ALLOCATION + Offset) ||
        ExQueryDepthSList(&MmDeadStackSListHead)) return STATUS_INVALID_PARAMETER;
    OBJECT_ATTRIBUTES Attributes;
    InitializeObjectAttributes(&Attributes, NULL, 0, NULL, NULL);
    MmDeleteKernelStack(ApiGrants[Index].KernelStack, FALSE);
    Client.CreatingTeb = ApiGrants[Index].Teb;
    NTSTATUS Status = NtCreateThread(Handle, Request->Access, &Attributes, NtCurrentProcess(),
                                     Id, Context, Stack, TRUE);
    Client.CreatingTeb = NULL;
    if (!NT_SUCCESS(Status)) return Status;
    PETHREAD Thread;
    Status = ObReferenceObjectByHandle(*Handle, THREAD_SUSPEND_RESUME, PsThreadType,
                                       UserMode, (PVOID *)&Thread, NULL);
    if (!NT_SUCCESS(Status)) return Status;
    if (Thread->ThreadsProcess != Client.Process || Thread->Tcb.Teb != ApiGrants[Index].Teb ||
        Thread->Tcb.StackBase != ApiGrants[Index].KernelStack || Thread->Tcb.SuspendCount != 1 ||
        Thread->Cid.UniqueThread != Id->UniqueThread || Thread->Cid.UniqueProcess != Id->UniqueProcess ||
        Thread->Cid.UniqueThread == PsGetCurrentThreadId() ||
        (Index == SbApiWorker && Thread->Cid.UniqueThread == Client.Workers[CsrApiWorker].ThreadId))
        Status = STATUS_INVALID_DEVICE_STATE;
    if (NT_SUCCESS(Status))
    {
        Worker->Handle = *Handle;
        Worker->ThreadId = Thread->Cid.UniqueThread;
        Worker->Entry = (PVOID)Context->Rip;
        /* Run ahead of the bootstrap system thread, but let the CSRSS
         * initial thread decide when to hand off to this worker. */
        KeSetPriorityThread(&Thread->Tcb, LOW_REALTIME_PRIORITY - 1);
    }
    ObDereferenceObject(Thread);
    return Status;
}

static NTSTATUS WaitForApiReceive(const API_WORKER *Worker)
{
    PETHREAD Thread;
    NTSTATUS Status = ObReferenceObjectByHandle(Worker->Handle, SYNCHRONIZE, PsThreadType,
                                                UserMode, (PVOID *)&Thread, NULL);
    if (!NT_SUCCESS(Status)) return Status;
    /* Lower the parent below the worker until its native LPC wait. */
    PKTHREAD Parent = KeGetCurrentThread();
    KPRIORITY Old = KeSetPriorityThread(Parent, LOW_REALTIME_PRIORITY - 2);
    KeSetPriorityThread(Parent, Old);
    if (Thread->Cid.UniqueThread != Worker->ThreadId ||
        Thread->Tcb.State != Waiting || Thread->Tcb.WaitReason != WrLpcReceive)
        Status = STATUS_INVALID_DEVICE_STATE;
    ObDereferenceObject(Thread);
    return Status;
}

static NTSTATUS ResumeApiThread(HANDLE Handle)
{
    if (!Handle || PsGetCurrentThread() != Client.InitialThread) return STATUS_ACCESS_DENIED;
    for (API_WORKER_INDEX Index = CsrApiWorker; Index < ApiWorkerCount; ++Index)
    {
        const API_WORKER *Worker = &Client.Workers[Index];
        if (Handle != Worker->Handle) continue;
        NTSTATUS Status = NtResumeThread(Handle, NULL);
        if (NT_SUCCESS(Status) && Index == SbApiWorker) return WaitForApiReceive(Worker);
        return Status;
    }
    return STATUS_ACCESS_DENIED;
}

static NTSTATUS ReceiveApiMessage(LOADER_REQUEST *Request)
{
    API_WORKER_INDEX Index = FindApiWorker(PsGetCurrentThread());
    if (Index == ApiWorkerCount) return STATUS_ACCESS_DENIED;
    HANDLE Port = Index == CsrApiWorker ? Client.ApiPort : Client.SbApiPort;
    if (!Port || Request->Input != Port || Request->Bytes != 2 * sizeof(PVOID))
        return STATUS_ACCESS_DENIED;
    ULONG_PTR Fields[2];
    RtlCopyMemory(Fields, Request->Name, sizeof(Fields));
    ULONG_PTR Offset = ApiGrants[Index].StackOffset;
    if (!StackField(Fields[0], sizeof(PVOID), API_STACK_LIMIT + Offset, API_STACK_TOP + Offset) ||
        !StackField(Fields[1], ApiGrants[Index].MessageBytes, API_STACK_LIMIT + Offset, API_STACK_TOP + Offset))
        return STATUS_INVALID_PARAMETER;
    return NtReplyWaitReceivePort(Port, (PVOID *)Fields[0], NULL, (PPORT_MESSAGE)Fields[1]);
}

static NTSTATUS LoaderService(ULONG_PTR Service, LOADER_REQUEST *Request)
{
    static const UNICODE_STRING Options = RTL_CONSTANT_STRING(
        L"\\Registry\\Machine\\Software\\Microsoft\\Windows NT\\CurrentVersion\\Image File Execution Options");
    static const UNICODE_STRING Directory = RTL_CONSTANT_STRING(L"\\KnownDlls");
    static const UNICODE_STRING Link = RTL_CONSTANT_STRING(L"KnownDllPath");
    static const UNICODE_STRING Manager = RTL_CONSTANT_STRING(
        L"\\Registry\\Machine\\System\\CurrentControlSet\\Control\\Session Manager");
    if (ExGetPreviousMode() != UserMode || PsGetCurrentProcess() != Client.Process ||
        Request->Bytes > sizeof(Request->Name) || Request->Bytes % sizeof(WCHAR))
        return STATUS_ACCESS_DENIED;
    UNICODE_STRING Name = {(USHORT)Request->Bytes, (USHORT)Request->Bytes, Request->Name};
    OBJECT_ATTRIBUTES Attributes;
    InitializeObjectAttributes(&Attributes, &Name, OBJ_CASE_INSENSITIVE, Request->Input, NULL);
    Request->Result = NULL;
    Request->Size = 0;
    NTSTATUS Status;
    switch (Service)
    {
        case 161:
            if (Request->Input != NtCurrentProcess() || Request->Access != ProcessLUIDDeviceMapsEnabled)
                break;
            return NtQueryInformationProcess(NtCurrentProcess(), ProcessLUIDDeviceMapsEnabled,
                                             Request->Name, sizeof(ULONG), NULL);
        case 203:
            return ReceiveApiMessage(Request);
        case 268:
            return NtTestAlert();
        case 214:
            return ResumeApiThread(Request->Input);
        case 281:
            if (Client.ApiReady && Request->Input == Client.ApiReady &&
                PsGetCurrentThread() == Client.InitialThread)
                return NtWaitForSingleObject(Request->Input, FALSE, NULL);
            break;
        case 228:
            if (Client.ApiReady && Request->Input == Client.ApiReady &&
                FindApiWorker(PsGetCurrentThread()) == CsrApiWorker && NtCurrentTeb()->CsrClientThread &&
                Client.InitialThread->Tcb.State == Waiting)
                return NtSetEvent(Request->Input, NULL);
            break;
        case 55:
            return CreateApiThread(Request);
        case 48:
        {
            static const UNICODE_STRING Port = RTL_CONSTANT_STRING(L"\\Windows\\ApiPort");
            static const UNICODE_STRING Sb = RTL_CONSTANT_STRING(L"\\Windows\\SbApiPort");
            SECURITY_DESCRIPTOR Descriptor;
            ULONG MessageBytes;
            RtlCopyMemory(&MessageBytes, Request->Target, sizeof(MessageBytes));
            if (!Client.MediaRequest || Request->Input || Request->Flags || Client.SbApiPort)
                return STATUS_ACCESS_DENIED;
            if (!Client.ApiPort)
            {
                if (!RtlEqualUnicodeString(&Name, &Port, FALSE) || Request->Access != 56 ||
                    MessageBytes != ApiGrants[CsrApiWorker].MessageBytes ||
                    Request->TargetBytes != 16 * PAGE_SIZE || Request->ExtraBytes)
                    return STATUS_ACCESS_DENIED;
            }
            else
            {
                if (PsGetCurrentThread() != Client.InitialThread || Client.ApiReady ||
                    !RtlEqualUnicodeString(&Name, &Sb, FALSE) || Request->Access != 244 ||
                    MessageBytes != ApiGrants[SbApiWorker].MessageBytes || Request->TargetBytes != 32 * MessageBytes)
                    return STATUS_ACCESS_DENIED;
                Status = CaptureDacl(Request, &Descriptor);
                if (!NT_SUCCESS(Status)) return Status;
                PACL Acl = (PACL)Request->Extra;
                PACCESS_ALLOWED_ACE Ace;
                if (Acl->AceCount != 1 || !NT_SUCCESS(RtlGetAce(Acl, 0, (PVOID *)&Ace)) ||
                    Ace->Header.AceType != ACCESS_ALLOWED_ACE_TYPE || Ace->Header.AceFlags ||
                    Ace->Header.AceSize != FIELD_OFFSET(ACCESS_ALLOWED_ACE, SidStart) + 12 ||
                    Ace->Mask != PORT_ALL_ACCESS || !RtlValidSid(&Ace->SidStart) ||
                    !RtlEqualSid(&Ace->SidStart, SeExports->SeLocalSystemSid)) return STATUS_ACCESS_DENIED;
                Attributes.SecurityDescriptor = &Descriptor;
            }
            Attributes.Attributes = 0;
            Status = NtCreatePort(&Request->Result, &Attributes, Request->Access, MessageBytes, Request->TargetBytes);
            if (NT_SUCCESS(Status))
            {
                if (Client.ApiPort) Client.SbApiPort = Request->Result;
                else Client.ApiPort = Request->Result;
            }
            return Status;
        }
        case 37:
        {
            if (!PsGetThreadWin32Thread(PsGetCurrentThread()) || Client.ApiReady ||
                (Client.MediaRequest && !Client.ApiPort) ||
                Request->Access != EVENT_ALL_ACCESS || Request->Bytes || Request->Input)
                return STATUS_ACCESS_DENIED;
            Status = NtCreateEvent(&Request->Result, Request->Access, NULL, SynchronizationEvent, FALSE);
            if (NT_SUCCESS(Status))
            {
                if (!Client.PowerRequest) Client.PowerRequest = Request->Result;
                else if (!Client.MediaRequest) Client.MediaRequest = Request->Result;
                else Client.ApiReady = Request->Result;
            }
            return Status;
        }
        case 0x125a:
        {
            typedef NTSTATUS (NTAPI *INITIALIZE)(ULONG, HANDLE, HANDLE);
            const KSERVICE_TABLE_DESCRIPTOR *Table = &KeServiceDescriptorTableShadow[1];
            const ULONG Index = 0x25a;
            HANDLE Media;
            RtlCopyMemory(&Media, Request->Name, sizeof(Media));
            if (!Client.PowerRequest || !Client.MediaRequest || Request->Access != 0x50000 ||
                Request->Bytes != sizeof(Media) || Request->Input != Client.PowerRequest ||
                Media != Client.MediaRequest || Index >= Table->Limit ||
                Table->Number[Index] != 3 * sizeof(PVOID) || !Table->Base[Index])
                return STATUS_ACCESS_DENIED;
            return ((INITIALIZE)Table->Base[Index])(Request->Access, Request->Input, Media);
        }
        case 0x10fa:
            return ConnectUser(Request);
        case 0x125b:
        {
            typedef NTSTATUS (NTAPI *REGISTER)(PVOID, PVOID, PVOID, PVOID);
            const KSERVICE_TABLE_DESCRIPTOR *Table = &KeServiceDescriptorTableShadow[1];
            const ULONG Index = 0x25b;
            if (Request->Bytes != 57 * sizeof(PVOID) ||
                !PsGetThreadWin32Thread(PsGetCurrentThread()) ||
                Index >= Table->Limit || Table->Number[Index] != 4 * sizeof(PVOID) ||
                !Table->Base[Index]) return STATUS_INVALID_PARAMETER;
            /* Copy from the captured request, not the pristine image mirror.
             * The registered values are client VAs, never callable in this root. */
            PVOID *Vector = (PVOID *)Request->Name;
            return ((REGISTER)Table->Base[Index])(Vector, Vector + 23, Vector + 46, Request->Input);
        }
        case 0x11e0:
        {
            typedef LONG (NTAPI *GDI_INIT)(VOID);
            const KSERVICE_TABLE_DESCRIPTOR *Table = &KeServiceDescriptorTableShadow[1];
            const ULONG Index = 0x1e0;
            if (!PsGetThreadWin32Thread(PsGetCurrentThread()) || Index >= Table->Limit ||
                Table->Number[Index] || !Table->Base[Index]) return STATUS_INVALID_PARAMETER;
            return ((GDI_INIT)Table->Base[Index])();
        }
        case 181:
            if (Request->Access == SystemRangeStartInformation && Request->Bytes == sizeof(ULONG_PTR))
                return NtQuerySystemInformation(SystemRangeStartInformation, Request->Name,
                                                Request->Bytes, NULL);
            if (Request->Access != SystemTimeOfDayInformation ||
                Request->Bytes != sizeof(SYSTEM_TIMEOFDAY_INFORMATION)) break;
            return NtQuerySystemInformation(SystemTimeOfDayInformation, Request->Name,
                                            Request->Bytes, NULL);
        case 236:
            if (!Client.BaseDirectory || Request->Input != Client.BaseDirectory ||
                Request->Access != ObjectSessionInformation) break;
            return NtSetInformationObject(Client.BaseDirectory, ObjectSessionInformation, NULL, 0);
        case 129:
            if (Request->Input == NtCurrentProcess() && Request->Access == TOKEN_QUERY)
                return NtOpenProcessToken(NtCurrentProcess(), TOKEN_QUERY, &Request->Result);
            break;
        case 163:
            return QueryUser(Request);
        case 246:
        {
            if (Request->Input != NtCurrentProcess() || Request->Access != DACL_SECURITY_INFORMATION)
                break;
            SECURITY_DESCRIPTOR Descriptor;
            Status = CaptureDacl(Request, &Descriptor);
            if (!NT_SUCCESS(Status)) return Status;
            return NtSetSecurityObject(NtCurrentProcess(), Request->Access, &Descriptor);
        }
        case 36:
        case 54:
            return SessionObject(Service, Request, &Name);
        case 125:
            if (!Request->Input && Request->Access == KEY_READ && RtlEqualUnicodeString(&Name, &Manager, TRUE))
                return NtOpenKey(&Request->Result, Request->Access, &Attributes);
            if (!Request->Input && Request->Access == KEY_ENUMERATE_SUB_KEYS &&
                RtlEqualUnicodeString(&Name, &Options, TRUE))
                return NtOpenKey(&Request->Result, Request->Access, &Attributes);
            break;
        case 119:
            if (Request->Input || Request->Access != (DIRECTORY_QUERY | DIRECTORY_TRAVERSE) ||
                !RtlEqualUnicodeString(&Name, &Directory, TRUE)) break;
            Status = NtOpenDirectoryObject(&Request->Result, Request->Access, &Attributes);
            if (NT_SUCCESS(Status)) Client.Directory = Request->Result;
            return Status;
        case 133:
            if (Client.Directory && Request->Input == Client.Directory &&
                Request->Access == SYMBOLIC_LINK_QUERY && RtlEqualUnicodeString(&Name, &Link, TRUE))
                return NtOpenSymbolicLinkObject(&Request->Result, Request->Access, &Attributes);
            break;
        case 178:
            Name.Length = 0;
            Status = NtQuerySymbolicLinkObject(Request->Input, &Name, NULL);
            Request->Bytes = Name.Length;
            return Status;
        case 131:
            if (Client.Directory && Request->Input == Client.Directory &&
                Request->Access == (SECTION_MAP_READ | SECTION_MAP_WRITE | SECTION_MAP_EXECUTE) &&
                RbtIsKnownDll(&Name))
                return NtOpenSection(&Request->Result, Request->Access, &Attributes);
            break;
        case 186:
        case 18:
            return SharedMemory(Service, Request);
        case 52:
            return CreateShared(Request);
        case 113:
            return Request->Flags == ViewUnmap ? MapShared(Request) : MapKnownDll(Request);
        case 27:
            Status = NtClose(Request->Input);
            if (NT_SUCCESS(Status) && Client.Directory == Request->Input) Client.Directory = NULL;
            if (NT_SUCCESS(Status) && Client.ApiReady == Request->Input)
            {
                Client.ApiReady = NULL;
                return WaitForApiReceive(&Client.Workers[CsrApiWorker]);
            }
            return Status;
    }
    return STATUS_ACCESS_DENIED;
}

static int Activate(PETHREAD Thread)
{
    PEPROCESS Process = PsGetCurrentProcess(), Owner;
    PETHREAD Found;
    PTEB Teb = NtCurrentTeb();
    API_WORKER_INDEX Index = FindApiWorker(Thread);
    BOOLEAN Api = Index != ApiWorkerCount;
    PVOID Entry = Api ? Client.Workers[Index].Entry : Client.Entry;
    if (Process != Client.Process || Thread != PsGetCurrentThread() ||
        Thread->ThreadsProcess != Process || Thread->Tcb.PreviousMode != UserMode ||
        Thread->SystemThread || Thread->StartAddress != Entry ||
        Thread->Tcb.Teb != Teb || (!Api && Teb != RBT_TEB) || Teb->NtTib.Self != (PNT_TIB)Teb ||
        Teb->ProcessEnvironmentBlock != Process->Peb || Teb->ClientId.UniqueProcess != Process->UniqueProcessId ||
        Teb->ClientId.UniqueThread != Thread->Cid.UniqueThread ||
        !NT_SUCCESS(PsLookupProcessThreadByCid(&Thread->Cid, &Owner, &Found))) return 201;
    BOOLEAN Matches = Owner == Process && Found == Thread;
    ObDereferenceObject(Found);
    ObDereferenceObject(Owner);
    if (!Matches || !PspW32ProcessCallout || !PspW32ThreadCallout) return 202;
    PVOID Parameter = Api ? (Index == CsrApiWorker ? Client.ApiReady : NULL) :
                            (PVOID)Teb->ProcessEnvironmentBlock;
    if (!InitialApc(Thread, Teb, Entry, Parameter)) return 216;
    if (Client.Launch)
    {
        if (!Api) Client.InitialThread = Thread;
        /* The process is not a GUI client until it requests GUI services.
         * Hand off the native APC before entering any user instruction. */
        PKTRAP_FRAME Trap = KeGetTrapFrame(&Thread->Tcb);
        ULONG_PTR Request = Api ? 0x10073 : 0x10071;
        __asm__ volatile("syscall" : "+a"(Request) : "D"(Trap->Rip), "S"(Trap->Rsp)
                         : "rcx", "r11", "memory");
        for (;;)
        {
            NTSTATUS Status = LoaderService(Request, (LOADER_REQUEST *)0x8000030000ULL);
            Request = Api ? 0x10074 : 0x10072;
            __asm__ volatile("syscall" : "+a"(Request) : "D"((ULONG_PTR)(ULONG)Status)
                             : "rcx", "r11", "memory");
        }
    }
    /* The native APC is ready. Verify registered callouts without entering
     * user mode in this root or consuming the pending user frame. */
    if (!NT_SUCCESS(PspW32ProcessCallout(Process, TRUE))) return 203;
    if (!NT_SUCCESS(PspW32ThreadCallout(Thread, PsW32ThreadCalloutInitialize))) return 204;
    if (Thread->Tcb.PreviousMode != UserMode || !InitialApc(Thread, Teb, Entry, Parameter)) return 205;
    return Client.Check(PsGetProcessWin32Process(Process), PsGetThreadWin32Thread(Thread));
}

VOID NTAPI RbtClientReady(PETHREAD Thread)
{
    Client.Result = Activate(Thread);
    for (;;) KeWaitForSingleObject(&Client.Park, Executive, KernelMode, FALSE, NULL);
}

static NTSTATUS Bind(ULONG Slot, const RBT_IMAGE_GRANT *Grant, PHANDLE Handle, PVOID *Section)
{
    NTSTATUS Status = RbtImageSection(Slot, Grant->Raw, Grant->RawBytes, Handle);
    if (!NT_SUCCESS(Status)) return Status;
    Status = RbtBindImage(Slot, *Handle, Grant->Base, Grant->ViewBytes);
    if (!NT_SUCCESS(Status) || !Section) return Status;
    return ObReferenceObjectByHandle(*Handle, SECTION_MAP_EXECUTE, MmSectionObjectType,
                                     KernelMode, Section, NULL);
}

int NTAPI RbtClient(const RBT_IMAGE_GRANT Grants[RbtImageCount],
                    PVOID KernelStack, PVOID UserStack, RBT_CHECK_GUI Check, BOOLEAN Launch)
{
    const RBT_IMAGE_GRANT *CsrGrant = &Grants[RbtImageCsrss];
    const RBT_IMAGE_GRANT *DllGrant = &Grants[RbtImageNtdll];
    OBJECT_ATTRIBUTES Attributes;
    HANDLE Csr, Dll, Process, Thread;
    CLIENT_ID Id;
    CONTEXT Context = {0};
    INITIAL_TEB Stack = {0};
    PETHREAD Worker;
    if (Client.Process || !MmMaximumDeadKernelStacks || ExQueryDepthSList(&MmDeadStackSListHead))
        return 190;
    if (!NT_SUCCESS(Bind(RbtImageCsrss, CsrGrant, &Csr, &Client.Section))) return 191;
    if (!NT_SUCCESS(Bind(RbtImageNtdll, DllGrant, &Dll, &PspSystemDllSection))) return 192;
    ZwClose(Dll);
    if (Launch)
    {
        /* This hosted instance runs only the user half of ARM3. Constrain
         * based-section placement above the boot grants in its own aperture. */
        KeInitializeGuardedMutex(&MmSectionBasedMutex);
        KeInitializeGuardedMutex(&MmSectionCommitMutex);
        MmHighSectionBase = (PVOID)0x8007ffffffULL;
        /* SMSS normally creates this parent before launching CSRSS. Keep
         * its sole naming handle within the private boot instance. */
        UNICODE_STRING Sessions = RTL_CONSTANT_STRING(L"\\Sessions");
        InitializeObjectAttributes(&Attributes, &Sessions, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                                   NULL, NULL);
        if (!NT_SUCCESS(NtCreateDirectoryObject(&Client.Sessions, DIRECTORY_CREATE_SUBDIRECTORY,
                                                 &Attributes))) return 220;
        if (!NT_SUCCESS(RbtKnownDlls())) return 218;
        /* The instance keeps the naming handles until root retirement. */
        for (ULONG Slot = RBT_FIRST_KNOWN_DLL; Slot < RbtImageCount; ++Slot)
        {
            if (!NT_SUCCESS(Bind(Slot, &Grants[Slot],
                                 &Client.KnownDlls[Slot - RBT_FIRST_KNOWN_DLL], NULL)))
                return Slot == RbtImageCsrsrv ? 219 : 221 + (int)(Slot - RbtImageBasesrv);
        }
    }
    Client.Image = CsrGrant->Base;
    Client.Check = Check;
    Client.Launch = Launch;
    PspSystemDllBase = DllGrant->Base;
    if (!NT_SUCCESS(PspInitializeSystemDll()) || !PspSystemDllEntryPoint || !KeUserCallbackDispatcher)
        return 193;
    InitializeObjectAttributes(&Attributes, NULL, OBJ_KERNEL_HANDLE, NULL, NULL);
    NTSTATUS Status = NtCreateProcessEx(&Process, PROCESS_ALL_ACCESS, &Attributes,
                                         NtCurrentProcess(), 0, Csr, NULL, NULL, FALSE);
    ZwClose(Csr);
    if (!NT_SUCCESS(Status)) return 194;
    PEPROCESS Child = Client.Process;
    if (!Child) return 195;
    if (!Child->UniqueProcessId) return 213;
    if (!Child->ObjectTable || Child->ObjectTable == PsInitialSystemProcess->ObjectTable) return 214;
    if (Child->InheritedFromUniqueProcessId != PsInitialSystemProcess->UniqueProcessId) return 215;
    if (Child->SectionBaseAddress != CsrGrant->Base) return 208;
    if (Child->Peb != RBT_PEB) return 209;
    if (Child->Peb->ImageBaseAddress != CsrGrant->Base) return 210;
    if (Child->Peb->ImageSubsystem != IMAGE_SUBSYSTEM_NATIVE) return 211;
    if (Child->Peb->AnsiCodePageData != ExpNlsTableBase) return 212;
    if (Launch)
    {
        PRTL_USER_PROCESS_PARAMETERS Params = (PVOID)((PUCHAR)RBT_PEB + 3 * PAGE_SIZE);
        if (Params->Length < sizeof(*Params) || Params->MaximumLength > PAGE_SIZE ||
            Params->Length > Params->MaximumLength || Params->EnvironmentSize > PAGE_SIZE ||
            Params->Environment != (PVOID)((PUCHAR)Params + PAGE_SIZE) ||
            Params->CurrentDirectory.Handle || Params->ConsoleHandle ||
            Params->StandardInput || Params->StandardOutput || Params->StandardError ||
            (Params->Flags & RTL_USER_PROCESS_PARAMETERS_NORMALIZED))
            return 217;
        Child->Peb->ProcessParameters = Params;
        /* Supply committed room for the native loader APC before stack growth. */
        Child->Peb->MinimumStackCommit = 16 * PAGE_SIZE;
    }
    KeAttachProcess(&Child->Pcb);
    Status = RbtCheckNlsMap();
    KeDetachProcess();
    if (!NT_SUCCESS(Status)) return 196;
    PIMAGE_NT_HEADERS Headers = RtlImageNtHeader(CsrGrant->Base);
    if (!Headers || !Headers->OptionalHeader.AddressOfEntryPoint ||
        Headers->OptionalHeader.AddressOfEntryPoint >= CsrGrant->ViewBytes) return 197;
    Client.Entry = (PUCHAR)CsrGrant->Base + Headers->OptionalHeader.AddressOfEntryPoint;
    Stack.StackBase = UserStack;
    Stack.StackLimit = Stack.AllocatedStackBase = (PUCHAR)UserStack - 96 * PAGE_SIZE;
    RtlInitializeContext(Process, &Context, Child->Peb, Client.Entry, Stack.StackBase);
    Client.Result = 198;
    KeInitializeEvent(&Client.Park, NotificationEvent, FALSE);
    MmDeleteKernelStack(KernelStack, FALSE);
    Status = NtCreateThread(&Thread, THREAD_ALL_ACCESS, &Attributes, Process, &Id, &Context, &Stack, FALSE);
    if (!NT_SUCCESS(Status)) return 199;
    if (!NT_SUCCESS(ObReferenceObjectByHandle(Thread, SYNCHRONIZE, PsThreadType, KernelMode,
                                               (PVOID *)&Worker, NULL))) return 200;
    KeSetPriorityThread(&Worker->Tcb, LOW_REALTIME_PRIORITY);
    BOOLEAN Parked = Worker->Tcb.State == Waiting && Worker->Tcb.StackBase == KernelStack &&
                     Worker->Tcb.WaitBlockList && Worker->Tcb.WaitBlockList->Object == &Client.Park;
    ObDereferenceObject(Worker);
    ZwClose(Thread);
    ZwClose(Process);
    return Parked ? Client.Result : 198;
}
