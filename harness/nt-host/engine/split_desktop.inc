/* The desktop split: every thread of an external process runs in its own root,
 * behind the real NT service entry. Included at the end of split.c.
 *
 * A client is always in exactly one of two states. While it runs, its thread is
 * inside the kernel switch in RbtSplitResume. While it is stopped, its registers
 * are in the thread's private record and the thread runs NT code on its normal
 * kernel stack, under a normal trap frame. Each stop abandons the C stack and
 * enters NT afresh (RbtSplitEntry), and each NT exit to user mode ends in
 * RbtSplitResume, so APCs, callbacks, exceptions, NtContinue and thread contexts
 * all see the trap frames they expect. No client value is ever loaded into the
 * executive's RSP, RFLAGS or MXCSR, and no client address is ever jumped to.
 *
 *   service:  RbtSplitEntry, RbtSplitSeed, KiSystemCallEntry64 [RbtSplitBegin,
 *             KiSystemCallHandler, RbtSplitEnd, the service, RbtSplitReturn],
 *             RbtSplitFinishService, RbtSplitResume
 *   fault:    RbtSplitEntry, RbtSplitSeed, RbtSplitFault, RbtSplitResume
 *   others:   KiServiceExit3 or KiUserCallbackExit, RbtSplitResume */
#include "projection.h"

extern PMMPTE RbtLeaf(PMMVAD vad, ULONG_PTR va);
extern BOOLEAN RbtExternalProcess(PEPROCESS process);
extern NTSTATUS NTAPI RbtDebugService(ULONG service, PUCHAR bytes, ULONG count, PVOID arg1, PVOID arg2);
extern NTSTATUS NTAPI RbtDesktopRender(ULONG_PTR hwnd, const VOID *cmd, ULONG bytes, ULONG64 ticket);
/* boot.c: run the desktop pump here if it is overdue. Can switch threads, and
 * does not return once the desktop is closing. */
extern VOID NTAPI RbtDesktopSafePoint(VOID);
/* boot.c: deliver the clock interrupts owed for a client's run, then do the same.
 * trap is the client's, and linked. stamp is the host's clock at the stop, or
 * MAXULONG to read the clock. Call at PASSIVE_LEVEL, with no client running. */
extern VOID NTAPI RbtDesktopCollected(PKTRAP_FRAME trap, ULONG stamp);

/* static NTSTATUS desktop_policy(GUEST *guest, ULONG service, const ULONG64 *args, ULONG count)
 * STATUS_SUCCESS admits the call. It uses client_range, admit and capture. */
#include "split_policy.inc"

/* static NTSTATUS split_base_capture(CAPTURE *cap, ULONG service, ULONG64 *a, ULONG count)
 * static NTSTATUS split_gui_capture(CAPTURE *cap, ULONG service, ULONG64 *a, ULONG count)
 * STATUS_SUCCESS means that the service may run on what a now points to. */
#include "split_capture.h"
#include "split_base_capture.inc"
#include "split_gui_capture.inc"

/* In trap.S. No header declares it for this architecture. */
extern NTSTATUS KiConvertToGuiThread(VOID);
/* For the assembly that return.sh generates. Trusted threads run it too. */
extern VOID NTAPI RbtSplitReturn(PKTRAP_FRAME trap, ULONG64 result);

#if RBT_NT_ASYNC
/* The first two only enqueue the client. The rest take no ticket, and name the
 * running client by its record alone. */
enum { TRAP_ENTER_DESKTOP = 8, TRAP_LOAD, TRAP_COLLECT, TRAP_CANCEL, TRAP_WAIT };
#define TRAP_PENDING (-11)
/* In microseconds, for the first two. Zero would mean no such stop. */
#define TRAP_QUANTUM 16000
#else
/* Both return with the client stopped. Unless it faulted, the record's Vector is
 * then the host's clock at the stop, in the units of boot.c's desktop_clock. */
enum { TRAP_LOAD = 5, TRAP_ENTER_DESKTOP = 7 };
#define TRAP_QUANTUM 1000 /* Also in microseconds: one NT clock interrupt. */
#endif
/* The client's quantum has expired between two of its instructions. */
#define REASON_QUANTUM 2
#define TRAP_NO_TICKET (-1)

/* Outside both NT service tables. They match probe_fast.S and the kernel. */
#define DESKTOP_DOORBELL 0x71000000u
#define DESKTOP_DEBUG    0x71000001u
#define DESKTOP_RENDER   0x71000002u
#define DESKTOP_TCP      0x71000003u
#define DESKTOP_RESOURCES 0x71000004u
/* 0x71000005 waits on the ring link and never comes here. */
#define DESKTOP_READBACK 0x71000006u

#define DEBUG_BYTES  512u
#define RENDER_LEAST 28u
#define RENDER_MOST  4194304u
#define READBACK_COMMANDS 1024u
#define READBACK_LEAST    4u
#define READBACK_MOST     262144u

/* The assembly in return.sh uses these offsets. */
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Rbx) == 8);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Rsi) == 32);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Rdi) == 40);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Rbp) == 48);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, R12) == 96);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, R15) == 120);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Reason) == 160);
C_ASSERT(FIELD_OFFSET(GUEST, Fx) + FIELD_OFFSET(XMM_SAVE_AREA32, XmmRegisters) + 6 * sizeof(M128A) == 448);
C_ASSERT(sizeof(KTRAP_FRAME) % 16 == 0 && MAX_SYSCALL_PARAM_SIZE == GUEST_ARGS * sizeof(ULONG64));

/* Argument counts, in service order. */
#undef SVC_
#define SVC_(name, argcount) argcount,
static const UCHAR ntArguments[] = {
#include <sysfuncs.h>
};
static const UCHAR guiArguments[] = {
#include "w32ksvc64.h"
};
#undef SVC_
#define GUI_BASE (1u << TABLE_OFFSET_BITS)
C_ASSERT(RTL_NUMBER_OF(ntArguments) <= GUI_BASE);
C_ASSERT(RTL_NUMBER_OF(guiArguments) <= GUI_BASE);

/* One record per live client thread, as many as the kernel keeps for one
 * process. Only the owning thread touches a claimed record. */
static GUEST desktops[64];

/* A failed client takes its whole process with it. A sibling may already be
 * ending the process, in which case NT refuses and only this thread is left. */
static DECLSPEC_NORETURN VOID desktop_fail(PCSTR what, NTSTATUS status)
{
    DbgPrint("Desktop client %p.%p ended: %s, status=%08lx\n",
             PsGetCurrentProcessId(), PsGetCurrentThreadId(), what, (ULONG)status);
    if (NT_SUCCESS(status)) status = STATUS_UNSUCCESSFUL;
    KeGetCurrentThread()->PreviousMode = UserMode;
    NtTerminateProcess(NtCurrentProcess(), status);
    NtTerminateThread(NtCurrentThread(), status);
    __builtin_trap();
}

static GUEST *desktop_guest(VOID)
{
    PETHREAD thread = PsGetCurrentThread();
    for (ULONG i = 0; i < RTL_NUMBER_OF(desktops); ++i)
        if (desktops[i].Thread == thread) return &desktops[i];
    return NULL;
}

/* split_io.inc: cancel the exiting thread's requests and let them complete. */
static VOID io_exit(VOID);

/* NT runs this on the exiting thread itself, before its TEB or address space
 * goes. PspExitThread has marked the thread, so it cannot claim again. The
 * services that it was in, at any callback depth, will not return. */
static VOID NTAPI desktop_exit(HANDLE process, HANDLE id, BOOLEAN create)
{
    UNREFERENCED_PARAMETER(process);
    if (create) return;
    split_abandon(PsGetCurrentThread());
    GUEST *guest = desktop_guest();
    if (!guest || guest->Id.UniqueThread != id) return;
    if (guest->Ticket) {
        io_exit();
        /* A client whose record failed validation is already retired. Any other
         * refusal means the kernel could still run a thread NT has lost. */
        LONG64 result = trap_exec(guest, TRAP_RETIRE, 0, 0, 0);
        if (result && result != TRAP_NO_TICKET) __builtin_trap();
    }
#if RBT_NT_ASYNC
    /* An exiting thread is not in desktop_async, so its client is not running. */
    DbgPrint("[NT-ASYNC] exit %p.%p ring=%I64u fast=%I64u polls=%I64u waits=%I64u pending=%I64u "
             "stops=%I64u quanta=%I64u charges=%I64u direct=%lu doorbells=%I64u idle-waits=%I64u\n",
             guest->Id.UniqueProcess, guest->Id.UniqueThread, guest->Async.Served, guest->Async.Fast,
             guest->Async.Polls, guest->Async.Waits, guest->Async.Pending, guest->Async.Stops,
             guest->Async.Quanta, guest->Async.Charges, guest->Count[TIME_DIRECT],
             guest->Async.Doorbells, guest->Async.Idle);
#endif
    PVOID result = guest->Result;
    RtlZeroMemory(guest, sizeof(*guest));
    if (result) ExFreePool(result);
}

/* The first load. The initial user context is on the client's stack, in the APC
 * frame, so the registers need only be valid and free of executive state. */
static VOID desktop_reset(GUEST *guest)
{
    RtlZeroMemory(&guest->Frame, sizeof(guest->Frame));
    RtlZeroMemory(&guest->Fx, sizeof(guest->Fx));
    guest->Fx.ControlWord = INITIAL_FPCSR;
    guest->Fx.MxCsr = INITIAL_MXCSR;
}

static GUEST *desktop_claim(VOID)
{
    static BOOLEAN watching;
    PETHREAD thread = PsGetCurrentThread();
    if (!watching) {
        /* Registration does not yield, so no thread can exit unwatched. */
        if (!NT_SUCCESS(PsSetCreateThreadNotifyRoutine(desktop_exit))) return NULL;
        watching = TRUE;
        /* Otherwise KiDispatchException walks the client's own loader lists,
         * for a kernel debugger this component does not have. */
        KdIgnoreUmExceptions = TRUE;
    }
    for (ULONG i = 0; i < RTL_NUMBER_OF(desktops); ++i) {
        GUEST *guest = &desktops[i];
        ULONG64 at = (ULONG64)guest;
        if (guest->Thread) continue;
        if ((at & (PAGE_SIZE - 1)) || at < APERTURE_BASE || at > APERTURE_LIMIT - sizeof(*guest)) return NULL;
        RtlZeroMemory(guest, sizeof(*guest));
        guest->Thread = thread;
        guest->Id = thread->Cid;
        return guest;
    }
    return NULL;
}

BOOLEAN NTAPI RbtSplitIsolated(VOID)
{
    PETHREAD thread = PsGetCurrentThread();
    return !thread->SystemThread && RbtExternalProcess(thread->ThreadsProcess);
}

/* Before a thread's first entry there is no ticket to probe with, and its
 * creator chose its stack. Accept only private data, which is always writable
 * once it is resident, and make each page resident. */
static BOOLEAN desktop_private(ULONG64 va, SIZE_T size)
{
    PEPROCESS process = PsGetCurrentProcess();
    if (!client_range(va, size)) return FALSE;
    for (ULONG64 at = va, end = va + size; at < end; at = (at & ~(ULONG64)(PAGE_SIZE - 1)) + PAGE_SIZE) {
        PMMPTE leaf = NULL;
        BOOLEAN sparse = FALSE, resident = FALSE;
        MmLockAddressSpace(&process->Vm);
        PMMVAD vad = MiLocateAddress((PVOID)at);
        if (vad && vad->u.VadFlags.PrivateMemory) {
            sparse = RbtSparse(vad);
            if (!sparse) leaf = RbtLeaf(vad, at);
            resident = leaf && leaf->u.Hard.Valid;
        }
        MmUnlockAddressSpace(&process->Vm);
        if (!sparse && !leaf) return FALSE;
        /* RbtFault refuses a resident page unless it is sparse. */
        if (!resident && RbtFault((PVOID)at, TRUE) != STATUS_SUCCESS) return FALSE;
    }
    return TRUE;
}

/* Runs at PASSIVE_LEVEL or APC_LEVEL. client_range rejects a wrapped range. */
BOOLEAN NTAPI RbtSplitUserStack(PVOID base, SIZE_T size)
{
    if (!RbtSplitIsolated()) return TRUE;
    GUEST *guest = desktop_guest();
    if (guest && guest->Ticket) {
        guest->Extent = size;
        return admit(guest, (ULONG64)base, size, TRUE);
    }
    /* An exiting thread has no client left, although win32k may call one. */
    if (PsGetCurrentThread()->Terminated) return FALSE;
    return desktop_private((ULONG64)base, size);
}

DECLSPEC_NORETURN VOID NTAPI RbtSplitBadStack(VOID)
{
    desktop_fail("invalid user stack", STATUS_STACK_OVERFLOW);
}

/* ---- Private services. They run where an NT service would, with the client's
 * first four arguments, and return its RAX. */

static ULONG64 NTAPI desktop_refuse(VOID)
{
    return (ULONG)desktop_guest()->Refusal;
}

static ULONG64 NTAPI desktop_time(VOID)
{
    GUEST *guest = desktop_guest();
    guest->Ring = FALSE;
    return (ULONG)dispatch(guest, SERVICE_QuerySystemTime);
}

static ULONG64 NTAPI desktop_ring(VOID)
{
    GUEST *guest = desktop_guest();
#if RBT_NT_ASYNC
    /* The ring is served only while the client runs. */
    ++guest->Async.Doorbells;
    desktop_fail("doorbell", STATUS_PORT_DISCONNECTED);
#else
    ULONG service;
    if (!ring_receive(&service, guest->Args)) desktop_fail("ring protocol", STATUS_PORT_DISCONNECTED);
    guest->Ring = TRUE;
    NTSTATUS status = service == SERVICE_QuerySystemTime ? dispatch(guest, service) : STATUS_ACCESS_DENIED;
    guest->Ring = FALSE;
    ring_reply(service, status);
    return 0;
#endif
}

static ULONG64 NTAPI desktop_debug(ULONG64 service, ULONG64 bytes, ULONG64 count)
{
    UCHAR text[DEBUG_BYTES];
    ULONG length = (ULONG)count;
    if ((ULONG)service != 1) return (ULONG)STATUS_NOT_SUPPORTED;
    if (length > sizeof(text)) return (ULONG)STATUS_INVALID_BUFFER_SIZE;
    if (length && !capture(desktop_guest(), text, bytes, length)) return (ULONG)STATUS_ACCESS_VIOLATION;
    /* Drop the component and level, which only a kernel debugger filters by. */
    return (ULONG)RbtDebugService(1, text, length, NULL, NULL);
}

static ULONG64 render_submit(GUEST *guest, ULONG64 hwnd, ULONG64 commands, ULONG64 bytes)
{
    NTSTATUS status = RbtDesktopRender(hwnd, (const VOID *)commands, (ULONG)bytes, guest->Ticket);
    /* This service never waits, so a client that only renders would starve the
     * desktop pump. No lock is held and the client's commands are consumed. */
    if (NT_SUCCESS(status)) RbtDesktopSafePoint();
    return (ULONG)status;
}

static ULONG64 NTAPI desktop_render(ULONG64 hwnd, ULONG64 commands, ULONG64 bytes)
{
    GUEST *guest = desktop_guest();
    /* A hint that drawing may be deferred. The host reads it from the stopped
     * caller's registers. */
    bytes &= ~(1ULL << 32);
    if (bytes < RENDER_LEAST || bytes > RENDER_MOST) return (ULONG)STATUS_INVALID_PARAMETER;
    if (!admit(guest, commands, bytes, FALSE)) return (ULONG)STATUS_ACCESS_VIOLATION;
    return render_submit(guest, hwnd, commands, bytes);
}

/* Render without presenting, and return what the batch read back. lengths holds
 * the command bytes in its low half and the exact output bytes in its high half.
 * The output is only checked and made resident here. The host takes its address
 * and length from the stopped caller's registers, checks it again, and writes
 * all of it or nothing. */
static ULONG64 NTAPI desktop_readback(ULONG64 hwnd, ULONG64 commands, ULONG64 lengths, ULONG64 output)
{
    GUEST *guest = desktop_guest();
    ULONG bytes = (ULONG)lengths, room = (ULONG)(lengths >> 32);
    if (bytes < RENDER_LEAST || bytes > READBACK_COMMANDS || (bytes & 3) ||
        room < READBACK_LEAST || room > READBACK_MOST || (room & 3)) return (ULONG)STATUS_INVALID_PARAMETER;
    if (!admit(guest, commands, bytes, FALSE) || !admit(guest, output, room, TRUE))
        return (ULONG)STATUS_ACCESS_VIOLATION;
    return render_submit(guest, hwnd, commands, bytes);
}

/* The reply is a signed 64-bit value, not an NTSTATUS. */
static ULONG64 NTAPI desktop_socket(ULONG64 op, ULONG64 va, ULONG64 len, ULONG64 token)
{
    GUEST *guest = desktop_guest();
    return (ULONG64)desktop_tcp(guest, op, va, len, token, guest->Ticket);
}

#include "split_resources.inc"
#include "split_io.inc"

/* ---- NT services whose own capture is unsafe or incomplete here. */

/* Replace a client CONTEXT with a private and complete one. NT would leave the
 * parts it lacks to uninitialized stack. As in NT, x87 state is not part of it. */
static NTSTATUS desktop_context(GUEST *guest, ULONG64 *argument)
{
    const SPLIT_FRAME *frame = &guest->Frame;
    CONTEXT *context = &guest->Context;
    if (!capture(guest, context, *argument, sizeof(*context))) return STATUS_ACCESS_VIOLATION;
    ULONG flags = context->ContextFlags;
    if (!(flags & CONTEXT_AMD64)) return STATUS_INVALID_PARAMETER;

    if (!(flags & (CONTEXT_CONTROL & ~CONTEXT_AMD64))) {
        context->Rip = frame->Rip;
        context->Rsp = frame->Rsp;
        context->EFlags = (ULONG)frame->Rflags;
    }
    if (!(flags & (CONTEXT_INTEGER & ~CONTEXT_AMD64))) {
        context->Rax = frame->Rax;
        context->Rbx = frame->Rbx;
        context->Rcx = frame->Rcx;
        context->Rdx = frame->Rdx;
        context->Rsi = frame->Rsi;
        context->Rdi = frame->Rdi;
        context->Rbp = frame->Rbp;
        context->R8 = frame->R8;
        context->R9 = frame->R9;
        context->R10 = frame->R10;
        context->R11 = frame->R11;
        context->R12 = frame->R12;
        context->R13 = frame->R13;
        context->R14 = frame->R14;
        context->R15 = frame->R15;
    }
    if (!(flags & (CONTEXT_FLOATING_POINT & ~CONTEXT_AMD64))) {
        context->FltSave = guest->Fx;
        context->MxCsr = guest->Fx.MxCsr;
    }
    /* No debug registers and no choice of selectors. */
    context->ContextFlags = CONTEXT_FULL;
    context->SegCs = KGDT64_R3_CODE | RPL_MASK;
    context->SegSs = KGDT64_R3_DATA | RPL_MASK;
    *argument = (ULONG64)context;
    return STATUS_SUCCESS;
}

static NTSTATUS desktop_record(GUEST *guest, ULONG64 *argument)
{
    EXCEPTION_RECORD *record = &guest->Record;
    const SIZE_T header = FIELD_OFFSET(EXCEPTION_RECORD, ExceptionInformation);
    RtlZeroMemory(record, sizeof(*record));
    if (!capture(guest, record, *argument, header)) return STATUS_ACCESS_VIOLATION;
    ULONG count = record->NumberParameters;
    if (count > EXCEPTION_MAXIMUM_PARAMETERS) return STATUS_INVALID_PARAMETER;
    if (count && !capture(guest, record->ExceptionInformation, *argument + header,
                          count * sizeof(record->ExceptionInformation[0]))) return STATUS_ACCESS_VIOLATION;
    /* A breakpoint with a command is a kernel debugger service, which would
     * take the client's pointers as its own. Leave a plain breakpoint. */
    if (((ULONG)record->ExceptionCode & ~(ULONG)KI_EXCEPTION_INTERNAL) == (ULONG)STATUS_BREAKPOINT)
        record->ExceptionInformation[0] = 0;
    *argument = (ULONG64)record;
    return STATUS_SUCCESS;
}

#define RESULT_LIMIT ((SIZE_T)1 << 20)

/* win32k reads a callback's result through the pointer the client returns, for
 * the length it expects and in places without SEH. Hand it a private copy,
 * padded with zeros to at least what it sent, which RbtSplitFinishCallback put in
 * the callout frame. No win32k result that is not a copy of the arguments
 * approaches a page. A bad result fails the callback, not this service. */
static NTSTATUS desktop_result(GUEST *guest, ULONG64 *args)
{
    PKCALLOUT_FRAME callout = KeGetCurrentThread()->CallbackStack;
    if (!callout) return STATUS_NO_CALLBACK_ACTIVE;
    SIZE_T length = (ULONG)args[1], size = max((SIZE_T)callout->P1Home, (SIZE_T)PAGE_SIZE);
    NTSTATUS status = (NTSTATUS)args[2];
    PVOID copy = NULL;

    /* This status would replace the interrupted service's trap frame. */
    if (status == STATUS_CALLBACK_POP_STACK) status = STATUS_UNSUCCESSFUL;
    if (NT_SUCCESS(status)) {
        if (length > size && length > RESULT_LIMIT) status = STATUS_INVALID_BUFFER_SIZE;
        else {
            size = max(size, length);
            copy = ExAllocatePoolWithTag(PagedPool, size, 'tlpS');
            if (!copy) status = STATUS_NO_MEMORY;
        }
    }
    if (copy) {
        RtlZeroMemory(copy, size);
        if (args[0] && length && !capture(guest, copy, args[0], length)) {
            ExFreePool(copy);
            copy = NULL;
            status = STATUS_ACCESS_VIOLATION;
        }
    }
    /* win32k is done with a result before its thread can call back again. */
    if (guest->Result) ExFreePool(guest->Result);
    guest->Result = copy;
    args[0] = (ULONG64)copy;
    args[1] = copy ? length : 0;
    args[2] = (ULONG)status;
    return STATUS_SUCCESS;
}

/* ---- Private copies of what a service's pointers lead to (split_capture.h). */

static BOOLEAN split_extent(ULONG64 va, ULONG64 *start, ULONG64 *end)
{
    PEPROCESS process = PsGetCurrentProcess();
    MmLockAddressSpace(&process->Vm);
    PMMVAD vad = MiLocateAddress((PVOID)va);
    BOOLEAN found = vad && (va >> PAGE_SHIFT) >= vad->StartingVpn && (va >> PAGE_SHIFT) <= vad->EndingVpn;
    if (found) {
        *start = (ULONG64)vad->StartingVpn << PAGE_SHIFT;
        *end = ((ULONG64)vad->EndingVpn + 1) << PAGE_SHIFT;
    }
    MmUnlockAddressSpace(&process->Vm);
    return found;
}

/* client_range and TRAP_PROBE without RbtFault, and without waiting for the lock: its
 * holder may itself be waiting for CowFs, whose window the caller may hold. */
static BOOLEAN split_resident(GUEST *guest, ULONG64 va, SIZE_T size, BOOLEAN write)
{
    const ULONG64 end = va + size;
    PEPROCESS process = PsGetCurrentProcess();
    if (!size || end <= va || end > MmUserProbeAddress ||
        !KeTryToAcquireGuardedMutex(&process->AddressCreationLock)) return FALSE;
    PMMVAD vad = MiLocateAddress((PVOID)va);
    const BOOLEAN found = vad && (va >> PAGE_SHIFT) >= vad->StartingVpn && ((end - 1) >> PAGE_SHIFT) <= vad->EndingVpn;
    KeReleaseGuardedMutex(&process->AddressCreationLock);
    return found && !trap_exec(guest, TRAP_PROBE, va, size, write);
}

/* KiSwapContextResume counts each time this thread is switched to. */
static ULONG split_switches(VOID)
{
    return *(volatile ULONG *)&KeGetCurrentThread()->ContextSwitches;
}

/* What an admitted call may take from the client's address space, read from the
 * private copies that the service will use. This has the last word over what a
 * schema asked for: every reprotection counts, also one that stays writable. */
static NTSTATUS desktop_revoke(CAPTURE *cap, ULONG service, const ULONG64 *args)
{
    if (service == SERVICE_UnmapViewOfSection) {
        split_revoke(cap, args[1], 0, TRUE);
        return STATUS_SUCCESS;
    }
    if (service != SERVICE_FreeVirtualMemory && service != SERVICE_ProtectVirtualMemory) return STATUS_SUCCESS;
    if (!split_owner(cap, args[1], sizeof(ULONG64)) || !split_owner(cap, args[2], sizeof(ULONG64)))
        return STATUS_NOT_SUPPORTED;
    ULONG64 base = *(const ULONG64 *)args[1], size = *(const ULONG64 *)args[2];
    /* Reprotection leaves the memory in place, so for its own outputs the check
     * on return is enough. Programs do unprotect the page they keep them in. */
    if (service == SERVICE_ProtectVirtualMemory) split_revoke(cap, base, size ? size : 1, FALSE);
    else split_revoke(cap, base, size, TRUE);
    return STATUS_SUCCESS;
}

/* Replace the client's pointers in args. A failure leaves no call behind. */
static NTSTATUS desktop_capture(GUEST *guest, PKTRAP_FRAME trap, ULONG service, ULONG64 *args, ULONG count,
                                CAPTURE **call)
{
    CAPTURE *cap = split_open(guest, trap, service);
    if (!cap) return STATUS_INSUFFICIENT_RESOURCES;
    NTSTATUS status = service >= GUI_BASE ? split_gui_capture(cap, service, args, count)
                                          : split_base_capture(cap, service, args, count);
    if (status == STATUS_SUCCESS) status = desktop_revoke(cap, service, args);
    if (status == STATUS_SUCCESS) {
        *call = cap;
        return status;
    }
    split_discard(cap);
    return NT_SUCCESS(status) ? STATUS_ACCESS_DENIED : status;
}

/* What a service's caller takes for failure, given the reason. Only NT services
 * and a few of win32k's return an NTSTATUS. To the others' callers it would be
 * TRUE, a handle or a count, and they would go on to use unwritten outputs.
 * The return types are those of the pinned ntuser.h, ntgdi.h and win32k. */
static ULONG desktop_failure(ULONG service, NTSTATUS status)
{
    /* No such service, so no other type is known. */
    if (service < GUI_BASE || service >= GUI_LIMIT_SERVICE) return (ULONG)status;
    if (service >= GUI_GdiDdDDICreateAllocation && service <= GUI_GdiDdDDIWaitForSynchronizationObject)
        return (ULONG)status;
    switch (service) {
    case GUI_UserBuildHimcList:
    case GUI_UserBuildHwndList:
    case GUI_UserBuildNameList:
    case GUI_UserBuildPropList:
    case GUI_UserConsoleControl:
    case GUI_UserCreateLocalMemHandle:
    case GUI_UserEnumDisplaySettings:
    case GUI_UserInitialize:
    case GUI_UserInitializeClientPfnArrays:
    case GUI_UserProcessConnect:
    case GUI_UserQueryInformationThread:
    case GUI_UserSetInformationThread:
    case GUI_GdiDdDDICreateDCFromMemory:
    case GUI_GdiDdDDIDestroyDCFromMemory:
    case GUI_GdiDdUnattachSurface:
    case GUI_GdiEngDeleteClip:
    case GUI_GdiEngDeletePath:
    case GUI_GdiEngUnlockSurface:
    case GUI_GdiFlush:
    case GUI_GdiFONTOBJ_vGetInfo:
    case GUI_GdiFullscreenControl:
    case GUI_GdiGetStats:
    case GUI_GdiPATHOBJ_vEnumStart:
    case GUI_GdiPATHOBJ_vEnumStartClipLines:
    case GUI_GdiPATHOBJ_vGetBounds:
    case GUI_GdiSTROBJ_vEnumStart:
        return (ULONG)status;

    /* 32-bit results for which zero is a good one: WM_QUIT, black, no devices. */
    case GUI_UserEnumDisplayMonitors:
    case GUI_UserGetMessage:
    case GUI_UserGetRawInputBuffer:
    case GUI_UserGetRawInputData:
    case GUI_UserGetRawInputDeviceInfo:
    case GUI_UserGetRawInputDeviceList:
    case GUI_UserGetRegisteredRawInputDevices:
    case GUI_UserVkKeyScanEx:
    case GUI_UserWaitForInputIdle:
    case GUI_GdiGetFontData: /* Usp10 allocates and parses a table for any other result. */
    case GUI_GdiGetGlyphIndicesW:
    case GUI_GdiGetPixel:
    case GUI_GdiGetRandomRgn:
    case GUI_GdiSetLayout:
    case GUI_GdiSetPixel:
        return ~0u;
    }
    return 0;
}

#if RBT_NT_SPLIT_TRACE
#define CAPTURE_TRACE_LIMIT 128 /* Lines for the life of the image. */

/* Reports the first call of each service that policy admitted but that could not
 * be captured: numbers only, never arguments. */
static VOID desktop_trace(ULONG service, NTSTATUS status)
{
    static UCHAR seen[2 * GUI_BASE / 8];
    static ULONG lines;
    if (service >= 2 * GUI_BASE || lines >= CAPTURE_TRACE_LIMIT) return;
    if (seen[service / 8] & (1u << (service % 8))) return;
    seen[service / 8] |= (UCHAR)(1u << (service % 8));
    ++lines;
    DbgPrint("[SPLIT] uncaptured svc=%lx status=%08lx\n", service, (ULONG)status);
}

/* Reports the first few reads, and the first few writes, that policy admitted but
 * that could not be captured: the status and the length asked for, and nothing
 * else. Call this before desktop_trace, whose line may end the consumer's run. */
static VOID desktop_trace_transfer(ULONG service, NTSTATUS status, ULONG length)
{
    static ULONG lines[2];
    const BOOLEAN write = service == SERVICE_WriteFile;
    if ((!write && service != SERVICE_ReadFile) || lines[write] >= 16) return;
    ++lines[write];
    DbgPrint("[SPLIT] uncaptured %s status=%08lx length=%lx\n", write ? "write" : "read", (ULONG)status, length);
}

/* Reports each refused pair of message and FNID once, whether policy or capture
 * refused it. Neither changes these arguments. */
static VOID desktop_trace_message(ULONG service, const ULONG64 *args, NTSTATUS status)
{
    static ULONG64 seen[16];
    static ULONG lines;
    if (service != GUI_UserMessageCall || lines >= RTL_NUMBER_OF(seen)) return;
    const ULONG64 pair = (args[5] << 32) | (ULONG)args[1];
    for (ULONG i = 0; i < lines; ++i)
        if (seen[i] == pair) return;
    seen[lines++] = pair;
    DbgPrint("[SPLIT] denied message hwnd=%I64x msg=%lx fnid=%lx status=%08lx\n",
             args[0], (ULONG)args[1], (ULONG)args[5], (ULONG)status);
}

/* Reports the first few windows that win32k itself did not create. Calls made
 * meanwhile have replaced the guest's arguments, so this reads the numbers from
 * the client's registers and stack again: a hint, which the client may have
 * changed. A class given by name shows as atom 0. */
static VOID desktop_trace_window(const CAPTURE *cap, const KTRAP_FRAME *trap, ULONG64 result)
{
    static ULONG lines;
    ULONG64 tail[7]; /* Arguments 4 to 10: the style first, then four numbers, the parent and the menu or id. */
    if (result || cap->Service != GUI_UserCreateWindowEx || lines >= 8) return;
    ++lines;
    const ULONG atom = trap->Rdx <= MAXUSHORT ? (ULONG)trap->Rdx : 0;
    if (capture(cap->Guest, tail, trap->Rsp + 40, sizeof(tail)))
        DbgPrint("[SPLIT] window not created: atom=%lx style=%08lx parent=%I64x id=%I64x\n",
                 atom, (ULONG)tail[0], tail[5], tail[6]);
    else DbgPrint("[SPLIT] window not created: atom=%lx\n", atom);
}
#else
#define desktop_trace(service, status) ((VOID)0)
#define desktop_trace_transfer(service, status, length) ((VOID)0)
#define desktop_trace_message(service, args, status) ((VOID)0)
#define desktop_trace_window(cap, trap, result) ((VOID)0)
#endif

/* combase opens the root of the COM classes with NtCreateKey, although the key
 * always exists. A client may not create keys, so that one call, exactly as
 * combase makes it, becomes an NtOpenKey for reading. Its arguments are judged
 * here, and its attributes by desktop_classes_root once they are captured. */
static BOOLEAN desktop_classes_open(ULONG64 *args)
{
    /* Access, title index, class, options and disposition. */
    if ((ACCESS_MASK)args[1] != MAXIMUM_ALLOWED || (ULONG)args[3] || args[4] || (ULONG)args[5] || args[6])
        return FALSE;
    args[1] = KEY_READ;
    RtlZeroMemory(&args[3], (GUEST_ARGS - 3) * sizeof(args[0]));
    return TRUE;
}

/* The attributes are the private copy that NtOpenKey will use. */
static BOOLEAN desktop_classes_root(const OBJECT_ATTRIBUTES *attributes)
{
    UNICODE_STRING classes = RTL_CONSTANT_STRING(L"\\Registry\\Machine\\Software\\Classes");
    return attributes && attributes->Length == sizeof(*attributes) && !attributes->RootDirectory &&
           attributes->Attributes == OBJ_CASE_INSENSITIVE && !attributes->SecurityDescriptor &&
           !attributes->SecurityQualityOfService && attributes->ObjectName &&
           RtlEqualUnicodeString(attributes->ObjectName, &classes, TRUE);
}

/* May this call do without a CAPTURE, outside any user callback? Either it is a wait,
 * which only takes inputs and copies them all on entry: *timeout is then the argument
 * that holds its timeout. Or it is a signal that is given no pointer at all, and
 * *timeout stays zero. */
static BOOLEAN desktop_direct(ULONG service, const ULONG64 *args, ULONG *timeout)
{
    switch (service) {
    case SERVICE_DelayExecution: *timeout = 1; return TRUE;
    case SERVICE_WaitForSingleObject: *timeout = 2; return TRUE;
    case SERVICE_SignalAndWaitForSingleObject:
    case SERVICE_WaitForKeyedEvent:
    case SERVICE_ReleaseKeyedEvent: *timeout = 3; return TRUE;
    case SERVICE_WaitForMultipleObjects: *timeout = 4; return TRUE;

    /* Their only pointer is the optional output for the previous state or count. */
    case SERVICE_SetEvent:
    case SERVICE_ResetEvent:
    case SERVICE_PulseEvent:
    case SERVICE_ReleaseMutant:
    case SERVICE_CancelTimer: return !args[1];
    case SERVICE_ReleaseSemaphore: return !args[2];
    case SERVICE_ClearEvent: return TRUE;
    }
    return FALSE;
}

/* desktop_admit for those signals. All that is judged is in args already, and no client
 * memory is read, so a thread switch cannot make the verdict stale: no retry. */
static NTSTATUS desktop_admit_signal(GUEST *guest, PKTRAP_FRAME trap, ULONG service, const ULONG64 *args, ULONG count)
{
    /* As in split_open: RbtSplitReturn must not find an abandoned call here. */
    split_unwind(PsGetCurrentThread(), (ULONG64)trap);
    NTSTATUS status = desktop_policy(guest, service, args, count);
    return status != STATUS_SUCCESS && NT_SUCCESS(status) ? STATUS_ACCESS_DENIED : status;
}

/* desktop_admit for those waits, outside any user callback. The inputs go to the
 * thread's own record, so there is no CAPTURE, no pool and nothing to publish.
 * args changes only on success. */
static NTSTATUS desktop_admit_wait(GUEST *guest, PKTRAP_FRAME trap, ULONG service, ULONG64 *args, ULONG count,
                                   ULONG timeout)
{
    /* As in split_open: RbtSplitReturn must not find an abandoned call here. */
    split_unwind(PsGetCurrentThread(), (ULONG64)trap);
    for (ULONG attempt = 0; attempt < CAPTURE_ATTEMPTS; ++attempt) {
        ULONG before = split_switches();
        NTSTATUS status = desktop_policy(guest, service, args, count);
        if (status != STATUS_SUCCESS) return NT_SUCCESS(status) ? STATUS_ACCESS_DENIED : status;
        if (split_switches() != before) continue;
        /* Nothing below yields, so what was admitted still holds. */
        if (args[timeout]) {
            RtlCopyMemory(&guest->WaitTimeout, (PVOID)args[timeout], sizeof(guest->WaitTimeout));
            args[timeout] = (ULONG64)&guest->WaitTimeout;
        }
        /* policy_wait_many has put the handles that it checked there. */
        if (service == SERVICE_WaitForMultipleObjects) args[1] = (ULONG64)guest->WaitHandles;
        return STATUS_SUCCESS;
    }
    desktop_trace(service, STATUS_RETRY);
    return STATUS_RETRY;
}

/* Judge the call and capture what was judged. Both may yield on a lock or a page
 * fault, and another client thread could then change memory between them. If
 * this thread was switched out, start again: the pages are resident by now.
 * On success *number is the service to run, which may not be the one asked for. */
static NTSTATUS desktop_admit(GUEST *guest, PKTRAP_FRAME trap, ULONG *number, ULONG64 *args, ULONG count)
{
    ULONG64 original[GUEST_ARGS];
    ULONG service = *number;
    ULONG timeout = 0;
    if (desktop_direct(service, args, &timeout) && !KeGetCurrentThread()->CallbackStack)
        return timeout ? desktop_admit_wait(guest, trap, service, args, count, timeout)
                       : desktop_admit_signal(guest, trap, service, args, count);
    const BOOLEAN classes = service == SERVICE_CreateKey;
    if (classes) {
        if (!desktop_classes_open(args)) {
#if RBT_NT_SPLIT_TRACE
            policy_trace(service, STATUS_ACCESS_DENIED);
#endif
            return STATUS_ACCESS_DENIED;
        }
        /* From here on it is an NtOpenKey, for the policy and the capture too. */
        service = SERVICE_OpenKey;
        count = ntArguments[service];
    }
    RtlCopyMemory(original, args, sizeof(original));
    for (ULONG attempt = 0; attempt < CAPTURE_ATTEMPTS; ++attempt) {
        CAPTURE *cap = NULL;
        ULONG before = split_switches();
        RtlCopyMemory(args, original, sizeof(original));
        NTSTATUS status = desktop_policy(guest, service, args, count);
        if (status != STATUS_SUCCESS) return NT_SUCCESS(status) ? STATUS_ACCESS_DENIED : status;
        /* These three do not return here, and have private copies of their own. */
        if (service == SERVICE_Continue) status = desktop_context(guest, &args[0]);
        else if (service == SERVICE_RaiseException) {
            status = desktop_record(guest, &args[0]);
            if (status == STATUS_SUCCESS) status = desktop_context(guest, &args[1]);
        } else if (service == SERVICE_CallbackReturn) status = desktop_result(guest, args);
        else status = desktop_capture(guest, trap, service, args, count, &cap);
        if (status == STATUS_SUCCESS && classes && !desktop_classes_root((PVOID)args[2])) {
            split_discard(cap);
            status = STATUS_ACCESS_DENIED;
        }
        if (status != STATUS_SUCCESS) {
            desktop_trace_transfer(service, status, (ULONG)original[6]);
            desktop_trace(*number, status);
            return status;
        }
        if (split_switches() == before) {
            if (cap) split_seal(cap);
            *number = service;
            return STATUS_SUCCESS;
        }
        split_discard(cap);
    }
    desktop_trace_transfer(service, STATUS_RETRY, (ULONG)original[6]);
    desktop_trace(service, STATUS_RETRY);
    return STATUS_RETRY;
}

/* A free private DC slot, plus one, or zero. Calls in progress hold theirs in
 * their CAPTURE, so a call that never returns gives its slot back. */
static ULONG desktop_dc_slot(const GUEST *guest)
{
    for (ULONG slot = 1; slot <= RTL_NUMBER_OF(guest->PrivateDcs); ++slot) {
        if (guest->PrivateDcs[slot - 1]) continue;
        const CAPTURE *cap = captures;
        while (cap && (cap->Guest != guest || cap->Slot != slot)) cap = cap->Next;
        if (!cap) return slot;
    }
    return 0;
}

/* This handle has been deleted, or issued anew, so no older record of it holds.
 * Any thread of the process may delete a DC, hence every record. This only takes
 * the right to release away. GDI looks at the low 32 bits of a handle. */
static VOID desktop_forget_dc(ULONG64 dc)
{
    for (ULONG i = 0; i < RTL_NUMBER_OF(desktops); ++i)
        for (ULONG j = 0; j < RTL_NUMBER_OF(desktops[i].PrivateDcs); ++j)
            if ((ULONG)desktops[i].PrivateDcs[j] == (ULONG)dc) desktops[i].PrivateDcs[j] = 0;
}

/* The NT service, or whatever ran in its place, has returned to
 * KiSystemCallEntry64, and no user APC has been looked at. This may change the
 * result in the trap frame. Trusted threads, private services, and the waits and
 * signals that desktop_direct admits without a CAPTURE have no call to finish. */
VOID NTAPI RbtSplitReturn(PKTRAP_FRAME trap, ULONG64 result)
{
    CAPTURE *cap = split_find(PsGetCurrentThread(), trap);
    if (!cap) return;
    desktop_trace_window(cap, trap, result);
    /* RbtSplitEnd has made sure that this is the genuine service's own result: an
     * HDC or null, or a BOOL. */
    if (cap->Slot && result) {
        desktop_forget_dc(result);
        cap->Guest->PrivateDcs[cap->Slot - 1] = result;
    } else if (cap->Dc && (ULONG)result) desktop_forget_dc(cap->Dc);
    if (cap->ListCount) result = split_child_list(cap, result);
    if (cap->FontData) result = split_font_data(cap, result);
    /* If an output's destination has been revoked, split_finish returns zero for
     * a win32k service, else STATUS_ACCESS_VIOLATION. Where zero does not mean
     * failure, ask for the status. Those services return no pointers to turn
     * back, publish whatever their result (but for font data, whose GDI_ERROR reads
     * as a failed status too), and if they do not return an NTSTATUS themselves,
     * never return this value. */
    const ULONG revoked = (ULONG)STATUS_ACCESS_VIOLATION;
    ULONG failure = desktop_failure(cap->Service, STATUS_ACCESS_VIOLATION);
    result = split_finish(cap, result, !failure);
    trap->Rax = failure && (ULONG)result == revoked ? failure : result;
}

/* ---- The service entry. */

static PVOID desktop_refusal(GUEST *guest, ULONG service, NTSTATUS status)
{
    guest->Refusal = (NTSTATUS)desktop_failure(service, status);
    return desktop_refuse;
}

/* Charge the run that has just ended to NT's clock, once, and pump the desktop if
 * that is due. This can switch threads, and then deliver kernel APCs, so the
 * thread's trap frame must be linked. Nothing has dispatched since the stop, so
 * the host's stamp, where there is one, is still the present. */
static VOID desktop_charge(GUEST *guest, PKTRAP_FRAME trap)
{
    ULONG stamp = MAXULONG;
    if (!guest->Due) return;
    guest->Due = FALSE;
#if RBT_NT_ASYNC
    ++guest->Async.Charges;
#else
    if (guest->Frame.Reason != REASON_FAULT) stamp = (ULONG)guest->Frame.Vector;
#endif
    RbtDesktopCollected(trap, stamp);
}

/* The same where no service entry has linked the trap frame. */
static VOID desktop_charge_at(GUEST *guest, PKTRAP_FRAME trap)
{
    PKTHREAD thread = KeGetCurrentThread();
    trap->TrapFrame = (ULONG64)thread->TrapFrame;
    thread->TrapFrame = trap;
    desktop_charge(guest, trap);
    thread->TrapFrame = KiGetLinkedTrapFrame(trap);
}

/* Called before KiSystemCallHandler, and again if the thread has just become a
 * GUI thread. A result replaces both that handler and the NT service. Otherwise
 * the handler runs, but finds its stack arguments in this thread's record: the
 * values that were checked are the values that the service gets. */
PVOID NTAPI RbtSplitBegin(PKTRAP_FRAME trap)
{
    if (!RbtSplitIsolated()) return NULL;
    PKTHREAD thread = KeGetCurrentThread();
    GUEST *guest = desktop_guest();
    if (!guest || !guest->Ticket || guest->Bridge) __builtin_trap();
    thread->PreviousMode = trap->PreviousMode = UserMode;
    trap->ExceptionFrame = 0;

    ULONG64 *args = guest->Args;
    RtlZeroMemory(args, sizeof(guest->Args));
    args[0] = trap->Rcx;
    args[1] = trap->Rdx;
    args[2] = trap->R8;
    args[3] = trap->R9;

    ULONG service = (ULONG)trap->Rax;
    ULONG64 stack = trap->Rsp;
    /* Before the service, so that its timeouts start from the present. Another
     * thread may set this one's context meanwhile, but that is for the return:
     * this call keeps the registers it was made with. */
    desktop_charge(guest, trap);
    switch (service) {
    case DESKTOP_DOORBELL: return desktop_ring;
    case DESKTOP_DEBUG: return desktop_debug;
    case DESKTOP_RENDER: return desktop_render;
    case DESKTOP_TCP: return desktop_socket;
    case DESKTOP_RESOURCES: return desktop_resources;
    case DESKTOP_READBACK: return desktop_readback;
    case SERVICE_QuerySystemTime: return desktop_time;
    }

    /* NT ignores the high bits of a service number. Do not: what is checked
     * here must be what it dispatches. */
    ULONG count;
    if (service < RTL_NUMBER_OF(ntArguments)) count = ntArguments[service];
    else if (service >= GUI_BASE && service - GUI_BASE < RTL_NUMBER_OF(guiArguments))
        count = guiArguments[service - GUI_BASE];
    else return desktop_refusal(guest, service, STATUS_INVALID_SYSTEM_SERVICE);
    if (count > GUEST_ARGS) return desktop_refusal(guest, service, STATUS_NOT_SUPPORTED);

    /* The rest follow the return address and the home space. */
    if (count > 4 && !capture(guest, &args[4], stack + 40, (count - 4) * sizeof(args[0])))
        return desktop_refusal(guest, service, STATUS_ACCESS_VIOLATION);
    const ULONG asked = service;
    service = gui_private_dc(guest, service, args);
    const BOOLEAN instead = service != asked;
    if (instead) count = guiArguments[service - GUI_BASE];
    NTSTATUS status = desktop_admit(guest, trap, &service, args, count);
    if (status != STATUS_SUCCESS) {
        desktop_trace_message(service, args, status);
        return desktop_refusal(guest, asked, status);
    }
    if (io_service(split_find(PsGetCurrentThread(), trap), service, args)) return desktop_io;
    if (instead || service == GUI_GdiDeleteObjectApp) {
        /* The admitted call. Nothing has yielded since it was sealed. */
        CAPTURE *cap = split_find(PsGetCurrentThread(), trap);
        if (instead) cap->Original = asked;
        if (service == GUI_GdiDeleteObjectApp) cap->Dc = args[0];
        else if (!(cap->Slot = desktop_dc_slot(guest))) {
            split_discard(cap);
            return desktop_refusal(guest, asked, STATUS_INSUFFICIENT_RESOURCES);
        }
    }

    /* No APC may look at or change the trap frame while its RSP is not the
     * client's. The handler reads argument n at RSP + 8 + 8n. */
    KeEnterGuardedRegion();
    thread->PreviousMode = UserMode;
    /* The handler dispatches on this. It must be the service that was admitted,
     * whatever the client asked for or another thread has set since. */
    trap->Rax = service;
    guest->UserRsp = trap->Rsp;
    guest->Bridge = TRUE;
    trap->Rsp = (ULONG64)args - sizeof(ULONG64);
    return NULL;
}

/* Called with what KiSystemCallHandler or RbtSplitBegin returned. The assembly
 * then loads the four arguments and the handler from the trap frame's home
 * space. The register slots will not do: another thread of the process may set
 * this one's context at any APC, after the arguments were checked. */
VOID NTAPI RbtSplitEnd(PKTRAP_FRAME trap, PVOID handler)
{
    ULONG64 first = trap->Rcx, second = trap->Rdx, third = trap->R8, fourth = trap->R9;
    BOOLEAN bridge = FALSE;
    if (RbtSplitIsolated()) {
        GUEST *guest = desktop_guest();
        first = guest->Args[0];
        second = guest->Args[1];
        third = guest->Args[2];
        fourth = guest->Args[3];
        bridge = guest->Bridge;
        if (bridge) {
            trap->Rsp = guest->UserRsp;
            guest->Bridge = FALSE;
            CAPTURE *cap = split_find(PsGetCurrentThread(), trap);
            if (cap && handler == (PVOID)KiConvertToGuiThread) {
                /* RbtSplitBegin will read the client's own request again. */
                if (cap->Original) trap->Rax = cap->Original;
            } else if (cap && handler != gui_service(cap->Service)) {
                /* What runs instead returns a status, not a DC. */
                cap->Slot = 0;
                cap->Dc = 0;
            }
        }
    }
    trap->P1Home = first;
    trap->P2Home = second;
    trap->P3Home = third;
    trap->P4Home = fourth;
    trap->P5 = (ULONG64)handler;
    if (bridge) KeLeaveGuardedRegion();
    /* The conversion moves the kernel stack, and this trap frame with it, and
     * then calls RbtSplitBegin again, which captures afresh. */
    if (bridge && handler == (PVOID)KiConvertToGuiThread)
        split_discard(split_find(PsGetCurrentThread(), trap));
}

/* ---- Stops and exits. */

/* Build the trap frame that a syscall or fault would have pushed. Returns the
 * record, from which the assembly loads the nonvolatile registers: NT finds them
 * by unwinding to this frame. Nothing here yields. */
PVOID NTAPI RbtSplitSeed(PKTRAP_FRAME trap)
{
    GUEST *guest = desktop_guest();
    if (!guest || !guest->Ticket) __builtin_trap();
    const SPLIT_FRAME *frame = &guest->Frame;
    const M128A *xmm = guest->Fx.XmmRegisters;

    /* Contexts are copied out of this frame to the client, so leave nothing of
     * the kernel stack in it. */
    RtlZeroMemory(trap, sizeof(*trap));
    trap->PreviousMode = UserMode;
    trap->Rax = frame->Rax;
    trap->Rcx = frame->Reason == REASON_SYSCALL ? frame->R10 : frame->Rcx;
    trap->Rdx = frame->Rdx;
    trap->R8 = frame->R8;
    trap->R9 = frame->R9;
    trap->R10 = frame->R10;
    trap->R11 = frame->R11;
    trap->Rbp = frame->Rbp;
    trap->Rip = frame->Rip;
    trap->Rsp = frame->Rsp;
    trap->EFlags = ((ULONG)frame->Rflags & 0xCD5) | EFLAGS_INTERRUPT_MASK | 2;
    trap->MxCsr = guest->Fx.MxCsr;
    trap->Xmm0 = xmm[0];
    trap->Xmm1 = xmm[1];
    trap->Xmm2 = xmm[2];
    trap->Xmm3 = xmm[3];
    trap->Xmm4 = xmm[4];
    trap->Xmm5 = xmm[5];
    trap->SegCs = KGDT64_R3_CODE | RPL_MASK;
    trap->SegSs = KGDT64_R3_DATA | RPL_MASK;
    trap->SegDs = KGDT64_R3_DATA | RPL_MASK;
    trap->SegEs = KGDT64_R3_DATA | RPL_MASK;
    trap->SegFs = KGDT64_R3_CMTEB | RPL_MASK;
    trap->SegGs = KGDT64_R3_DATA | RPL_MASK;
    return &guest->Frame;
}

/* In probe_fast.S, on the immutable page that every client has here. */
#if RBT_NT_ASYNC
#define ASYNC_STORE   0x80017ff300ULL
#define ASYNC_REFUSED 0x80017ff310ULL
#else
/* The fast performance counter's RDTSC, which CR4.TSD may forbid, its only two
 * stores to its caller's memory, and the code that makes the call with the full
 * NT service instead. */
#define QPC_RDTSC           0x80017ff49cULL
#define QPC_STORE_COUNTER   0x80017ff610ULL
#define QPC_STORE_FREQUENCY 0x80017ff620ULL
#define QPC_SERVICE         0x80017ff630ULL
#endif

/* Every stop but a service. Only a first touch of the client's own memory is
 * resumable. The kernel has already dealt with image pages. Any other fault ends
 * the client. The end of a quantum is no fault: the trap frame and the live
 * nonvolatile registers are the client's own, and once NT has had its turn they
 * go back as they are, through the APC check. */
VOID NTAPI RbtSplitFault(PKTRAP_FRAME trap)
{
    GUEST *guest = desktop_guest();
    const SPLIT_FRAME *frame = &guest->Frame;
#if RBT_NT_ASYNC
    ULONG64 before = KeQueryInterruptTime();
#endif
    desktop_charge_at(guest, trap);
    if (frame->Reason == REASON_QUANTUM) {
#if RBT_NT_ASYNC
        if (++guest->Async.Quanta == 1)
            DbgPrint("[NT-ASYNC] %p.%p first quantum stop: rip=%p, NT time then advanced %I64u x 100ns\n",
                     guest->Id.UniqueProcess, guest->Id.UniqueThread, (PVOID)frame->Rip,
                     KeQueryInterruptTime() - before);
#endif
        return;
    }
    const BOOLEAN store = frame->Vector == 13 || (frame->Vector == 14 && (frame->Error & FAULT_WRITE));
#if !RBT_NT_ASYNC
    if ((store && (frame->Rip == QPC_STORE_COUNTER || frame->Rip == QPC_STORE_FREQUENCY)) ||
        (frame->Vector == 13 && frame->Rip == QPC_RDTSC)) {
        /* Unless another thread has set this one's context since the stop. */
        if (trap->Rip == frame->Rip) trap->Rip = QPC_SERVICE;
        return;
    }
#endif
    NTSTATUS status = resolve(frame);
    if (status == STATUS_SUCCESS) return;
#if RBT_NT_ASYNC
    /* NTDLL's entry stores a ring reply itself, with this one instruction. The
     * code at ASYNC_REFUSED returns STATUS_ACCESS_VIOLATION to its caller. */
    if (frame->Rip == ASYNC_STORE && store) {
        /* Unless another thread has set this one's context since the stop. */
        if (trap->Rip == ASYNC_STORE) trap->Rip = ASYNC_REFUSED;
        return;
    }
#endif
    DbgPrint("Desktop client fault: vector=%lu error=%lx va=%p rip=%p\n", (ULONG)frame->Vector,
             (ULONG)frame->Error, (PVOID)frame->FaultVa, (PVOID)frame->Rip);
    desktop_fail("fault", status);
}

C_ASSERT(FIELD_OFFSET(KTRAP_FRAME, Xmm5) == FIELD_OFFSET(KTRAP_FRAME, Xmm0) + 5 * sizeof(M128A));
static VOID clear_vectors(PKTRAP_FRAME trap)
{
    RtlZeroMemory((PUCHAR)trap + FIELD_OFFSET(KTRAP_FRAME, Xmm0), 6 * sizeof(M128A));
}

/* A service has returned and its APCs have run. Leave what SYSRET would. */
VOID NTAPI RbtSplitFinishService(PKTRAP_FRAME trap)
{
    KeGetCurrentThread()->TrapFrame = KiGetLinkedTrapFrame(trap);
    trap->Rcx = trap->Rip;
    trap->Rdx = 0;
    trap->R8 = trap->Rsp;
    trap->R9 = trap->Rbp;
    trap->R10 = 0;
    trap->R11 = trap->EFlags;
    clear_vectors(trap);
}

/* KiUserModeCallout has made a copy of the service's trap frame for the user
 * callback dispatcher, which gets only RIP and RSP. */
VOID NTAPI RbtSplitFinishCallback(PKTRAP_FRAME trap)
{
    GUEST *guest = desktop_guest();
    PKCALLOUT_FRAME callout = KeGetCurrentThread()->CallbackStack;
    if (!guest || !callout) __builtin_trap();
    /* This was home space for KiUserModeCallout, which never returns. */
    callout->P1Home = guest->Extent;
    trap->Rax = trap->Rcx = trap->Rdx = trap->Rbp = 0;
    trap->R8 = trap->R9 = trap->R10 = trap->R11 = 0;
    trap->EFlags = EFLAGS_INTERRUPT_MASK;
    clear_vectors(trap);
}

/* The record for the assembly to save the nonvolatile registers in. */
PVOID NTAPI RbtSplitExitFrame(VOID)
{
    /* An exception exit arrives with interrupts disabled. */
    _enable();
    GUEST *guest = desktop_guest();
    if (!guest) {
        if (PsGetCurrentThread()->Terminated) {
            NtTerminateThread(NtCurrentThread(), STATUS_THREAD_IS_TERMINATING);
            __builtin_trap();
        }
        guest = desktop_claim();
    }
    if (!guest) desktop_fail("no private record", STATUS_INSUFFICIENT_RESOURCES);
    return &guest->Frame;
}

#if RBT_NT_ASYNC
/* ---- While the client runs. Its thread stays in desktop_async until the client
 * has stopped for good, so no NT code can switch threads, exit this one, or look
 * at the client's memory or record meanwhile. */

#define ASYNC_SPINS   32u /* Looks at the ring between two kernel calls. */
#define ASYNC_WINDOWS 8u  /* As many of those without a request, then sleep. */
#define ASYNC_LONG    20u /* Pending waits in a row worth a line in the log. */

enum { ASYNC_EMPTY, ASYNC_SERVED, ASYNC_BROKEN };

static ULONG ring_acquire(ULONG page, ULONG offset)
{
    return __atomic_load_n(&RING_WORD(page, offset), __ATOMIC_ACQUIRE);
}

static VOID ring_release(ULONG offset, ULONG value)
{
    __atomic_store_n(&RING_WORD(RING_OWN, offset), value, __ATOMIC_RELEASE);
}

/* Answer at most one request. Only the time can be asked for, without arguments:
 * the client stores the answer itself. It has one exchange at a time, and has
 * consumed a reply before it publishes the next request, so reading its head
 * first gives a tail at least that recent. */
static ULONG async_ring(VOID)
{
    if (ring_acquire(RING_STATUS, 0)) return ASYNC_BROKEN;
    ULONG tail = RING_WORD(RING_OWN, RING_TAIL), head = RING_WORD(RING_OWN, RING_HEAD);
    ULONG ready = ring_acquire(RING_PEER, RING_HEAD) - tail;
    ULONG unread = head - ring_acquire(RING_PEER, RING_TAIL);
    if (ready > 1 || unread > 1 || (ready && unread)) return ASYNC_BROKEN;
    if (!ready) return ASYNC_EMPTY;

    const volatile RING_SLOT *request = ring_slot(RING_RECEIVE, tail);
    ULONG tag = request->Tag, length = request->Length;
    ULONG sidecar = request->Sidecar, reserved = request->Reserved;
    if (tag != SERVICE_QuerySystemTime || length || sidecar || reserved) return ASYNC_BROKEN;
    ring_release(RING_TAIL, tail + 1);

    LARGE_INTEGER now;
    NTSTATUS status = query_time(&now);
    volatile RING_SLOT *reply = ring_slot(RING_TRANSMIT, head);
    reply->Tag = tag;
    reply->Length = 2 * sizeof(ULONG64);
    reply->Sidecar = 0;
    reply->Reserved = 0;
    reply->Data[0] = (ULONG)status;
    reply->Data[1] = NT_SUCCESS(status) ? (ULONG64)now.QuadPart : 0;
    ring_release(RING_HEAD, head + 1);
    return ASYNC_SERVED;
}

/* Not a kernel result: the client broke the ring protocol. */
#define ASYNC_PROTOCOL (-71)

/* Stop the client, if it still runs, and retire it. No ticket results. If the
 * kernel refuses, it could still run a client that NT is about to lose. */
static VOID async_cancel(GUEST *guest)
{
    LONG64 result = trap_exec(guest, TRAP_CANCEL, 0, 0, 0);
    if (result && result != TRAP_NO_TICKET) __builtin_trap();
}

/* The client has been enqueued. Serve its ring until it stops. Zero means that
 * its record holds the stop. After any other result it has been retired. Either
 * way it no longer runs. The kernel is asked after every window, however busy
 * the ring is. An exchange may span stops: its state is all in the ring. */
static LONG64 desktop_async(GUEST *guest)
{
    ULONG empty = 0;
    BOOLEAN asked = FALSE, waited = FALSE;
    for (;;) {
        BOOLEAN served = FALSE;
        for (ULONG spin = 0; spin < ASYNC_SPINS; ++spin) {
            ULONG found = async_ring();
            if (found == ASYNC_BROKEN) {
                async_cancel(guest);
                return ASYNC_PROTOCOL;
            }
            if (found == ASYNC_EMPTY) {
                YieldProcessor();
                continue;
            }
            ++guest->Async.Served;
            if (!asked) ++guest->Async.Fast;
            asked = FALSE;
            served = TRUE;
        }
        if (served) {
            empty = 0;
            guest->Async.Run = 0;
        } else {
            if (empty < ASYNC_WINDOWS) ++empty;
            /* A wait that a request ended does not count. */
            if (waited && ++guest->Async.Run > guest->Async.Idle) guest->Async.Idle = guest->Async.Run;
        }

        waited = empty == ASYNC_WINDOWS;
        if (waited) ++guest->Async.Waits;
        else ++guest->Async.Polls;
        LONG64 result = trap_exec(guest, waited ? TRAP_WAIT : TRAP_COLLECT, 0, 0, 0);
        asked = TRUE;
        if (result == TRAP_PENDING) {
            ++guest->Async.Pending;
            continue;
        }
        if (result == TRAP_NO_TICKET) return result; /* Revoked, so already stopped. */
        if (result || !guest->Frame.Ticket) {
            async_cancel(guest);
            return result ? result : TRAP_NO_TICKET;
        }
        ++guest->Async.Stops;
        if (guest->Frame.Reason != REASON_QUANTUM) guest->Async.Run = 0;
        return 0;
    }
}
#endif

/* The only way into client code. The kernel checks RIP, RSP and GS against the
 * client's ranges and sanitizes RFLAGS and MXCSR; a bad one ends the client. */
DECLSPEC_NORETURN VOID NTAPI RbtSplitResume(PKTRAP_FRAME trap)
{
    GUEST *guest = desktop_guest();
    PKTHREAD thread = KeGetCurrentThread();
    if (!guest || guest->Bridge || !(trap->SegCs & MODE_MASK) || KeGetCurrentIrql() != PASSIVE_LEVEL ||
        KeIsAttachedProcess() || !RbtSplitIsolated()) __builtin_trap();

    SPLIT_FRAME *frame = &guest->Frame;
    M128A *xmm = guest->Fx.XmmRegisters;
    ULONG64 op = TRAP_LOAD;
    if (guest->Ticket) {
        frame->Rax = trap->Rax;
        frame->Rcx = trap->Rcx;
        frame->Rdx = trap->Rdx;
        frame->Rbp = trap->Rbp;
        frame->R8 = trap->R8;
        frame->R9 = trap->R9;
        frame->R10 = trap->R10;
        frame->R11 = trap->R11;
        guest->Fx.MxCsr = trap->MxCsr & 0xFFFF;
        xmm[0] = trap->Xmm0;
        xmm[1] = trap->Xmm1;
        xmm[2] = trap->Xmm2;
        xmm[3] = trap->Xmm3;
        xmm[4] = trap->Xmm4;
        xmm[5] = trap->Xmm5;
    } else {
        op = TRAP_ENTER_DESKTOP;
        desktop_reset(guest);
    }
    frame->Rip = trap->Rip;
    frame->Rsp = trap->Rsp;
    frame->Rflags = (trap->EFlags & 0xCD5) | EFLAGS_INTERRUPT_MASK | 2;
    frame->Gs = (ULONG64)thread->Teb;
    frame->Ticket = 0;

    LONG64 result = trap_exec(guest, op, TRAP_QUANTUM, 0, 0);
#if RBT_NT_ASYNC
    if (!result) {
        guest->Ticket = 0; /* Consumed. The stop brings a fresh one. */
        result = desktop_async(guest);
        guest->Due = TRUE;
        /* After a stop, RbtSplitEntry builds a trap frame for it first. A retired
         * client gets none, and this one still describes its thread. */
        if (result) desktop_charge_at(guest, trap);
        if (result == ASYNC_PROTOCOL) desktop_fail("ring protocol", STATUS_PORT_DISCONNECTED);
    }
#endif
    if (KeGetCurrentThread() != thread || KeGetCurrentIrql() != PASSIVE_LEVEL) __builtin_trap();
    /* The kernel wrote the record behind the compiler's back, but trap_exec
     * clobbers memory, so these are fresh reads. */
    if (result || !frame->Ticket) {
        DbgPrint("Desktop client switch %lu failed: %ld rip=%p rsp=%p\n", (ULONG)op, (LONG)result,
                 (PVOID)trap->Rip, (PVOID)trap->Rsp);
        desktop_fail("switch", STATUS_UNSUCCESSFUL);
    }
    guest->Ticket = frame->Ticket;
    if (frame->Reason != REASON_SYSCALL && frame->Reason != REASON_FAULT && frame->Reason != REASON_QUANTUM)
        desktop_fail("unknown stop", STATUS_UNSUCCESSFUL);
#if !RBT_NT_ASYNC
    guest->Due = TRUE; /* RbtSplitBegin or RbtSplitFault charges it. */
#else
    if (!guest->Async.Shown && guest->Async.Idle >= ASYNC_LONG) {
        guest->Async.Shown = TRUE;
        DbgPrint("[NT-ASYNC] %p.%p ran through %I64u waits without a request, then stopped: reason=%lu\n",
                 guest->Id.UniqueProcess, guest->Id.UniqueThread, guest->Async.Idle, (ULONG)frame->Reason);
    }
#endif
    RbtSplitEntry(frame);
}
