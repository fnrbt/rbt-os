/* NT executive for a client in a separate root. The current ReactOS thread and
 * process supply all authority: nothing the client sends names a process.
 *
 * MmUserProbeAddress lies above the executive's own image, pools and stacks,
 * so NT's probes cannot tell a client pointer from an executive one. Every
 * client pointer is therefore admitted against the client's VADs and root
 * first, and the Nt services only ever see captured executive locals. */
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "split.h"

extern NTSTATUS NTAPI RbtFault(PVOID, BOOLEAN);
extern NTSTATUS RbtCowFault(ULONG_PTR);

/* The table's order is the service number, as in ntoskrnl's own MainSSDT. */
#undef SVC_
#define SVC_(name, argcount) SERVICE_##name,
enum {
#include <sysfuncs.h>
};
#undef SVC_

#define SERVICE_ARGS 5 /* In a ring request. */
#if RBT_NT_DESKTOP_SPLIT
#define GUEST_ARGS   16 /* The most NT's service entry copies. */
#else
#define GUEST_ARGS   SERVICE_ARGS
#endif
#define DOORBELL     0x10b1u

typedef struct {
    ULONG64 Rax, Rbx, Rcx, Rdx, Rsi, Rdi, Rbp, Rsp;
    ULONG64 R8, R9, R10, R11, R12, R13, R14, R15;
    ULONG64 Rip, Rflags, Gs, Ticket, Reason, Vector, FaultVa, Error;
} SPLIT_FRAME;
C_ASSERT(sizeof(SPLIT_FRAME) == 192);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Rsp) == 56);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Rip) == 128);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Ticket) == 152);
C_ASSERT(FIELD_OFFSET(SPLIT_FRAME, Error) == 184);

enum { TRAP_ENTER, TRAP_RESUME, TRAP_RETIRE, TRAP_RETRY, TRAP_PROBE };
enum { REASON_SYSCALL = 1, REASON_FAULT = 3 };

/* Per-client proof counters. Each must be nonzero before a zero exit. */
enum {
    TIME_RING, TIME_DIRECT,
    POINTER_RING, POINTER_DIRECT, /* rejected client pointers */
    DENIED_RING, DENIED_DIRECT,   /* NtOpenProcess */
    EVENT_CREATED,                /* unsignaled, through the ring */
    EVENT_SET,                    /* the same handle, by direct syscall */
    EVENT_CONSUMED,               /* that signal, through the ring */
    EVENT_CLOSED,
    PROOFS
};

/* The kernel writes a stopped client's state into Frame, so it must be private
 * executive image data. NT kernel stacks do not qualify: grants can alias them.
 * Each client gets a page of its own, which also holds the rest of its state. */
typedef struct DECLSPEC_ALIGN(PAGE_SIZE) {
    SPLIT_FRAME Frame;
#if RBT_NT_DESKTOP_SPLIT
    XMM_SAVE_AREA32 Fx; /* The rest of the kernel's desktop record. */
#endif
    CONTEXT Context; /* Captured before it is checked. */
    ULONG64 Args[GUEST_ARGS];
    ULONG64 Ticket;
    PETHREAD Thread; /* The owner; NULL once it has finished. */
    CLIENT_ID Id;
    HANDLE Event;
    BOOLEAN Ring; /* The current request came through the ring. */
    BOOLEAN Proved;
    ULONG Count[PROOFS];
#if RBT_NT_DESKTOP_SPLIT
    EXCEPTION_RECORD Record; /* Captured for NtRaiseException. */
    ULONG64 UserRsp;  /* The client's, while Bridge is set. */
    SIZE_T Extent;    /* Of the last stack range admitted for NT to write. */
    PVOID Result;     /* Pool copy of the last callback result. */
    NTSTATUS Refusal; /* What the refusing handler returns. */
    BOOLEAN Bridge;   /* KiSystemCallHandler is reading Args. */
    BOOLEAN Due;      /* A run has ended and its time is not charged yet. */
    /* Memory DCs that this thread got when it asked for the screen's. GDI owns
     * them. Zero is a free slot. */
    ULONG64 PrivateDcs[16];
    /* The inputs of a wait made outside any user callback (desktop_admit_wait). NT
     * copies them on entry. A wait inside a callback must leave them alone. */
    LARGE_INTEGER WaitTimeout;
    ULONG64 WaitHandles[MAXIMUM_WAIT_OBJECTS];
#if RBT_NT_ASYNC
    struct {
        ULONG64 Served;    /* Requests completed through the ring. */
        ULONG64 Fast;      /* Those with no kernel call since the one before. */
        ULONG64 Polls;     /* TRAP_COLLECT calls. */
        ULONG64 Waits;     /* TRAP_WAIT calls. */
        ULONG64 Pending;   /* Either one found the client still running. */
        ULONG64 Stops;     /* Either one collected a stop, */
        ULONG64 Quanta;    /* and it was the end of a quantum. */
        ULONG64 Charges;   /* Times the clock was brought up to date after a run. */
        ULONG64 Run;       /* Pending waits since a request or another kind of stop. */
        ULONG64 Idle;      /* The most that Run has been. */
        ULONG64 Doorbells; /* Must stay zero. */
        BOOLEAN Shown;     /* The first long idle run has been logged. */
    } Async;
#endif
#endif
} GUEST;
C_ASSERT(FIELD_OFFSET(GUEST, Frame) == 0);
#if RBT_NT_DESKTOP_SPLIT
C_ASSERT(FIELD_OFFSET(GUEST, Fx) == 192 && sizeof(XMM_SAVE_AREA32) == 512);
C_ASSERT(FIELD_OFFSET(XMM_SAVE_AREA32, XmmRegisters) == 160);
#endif
C_ASSERT(sizeof(GUEST) == PAGE_SIZE);

/* One per twin, so both can be suspended at once. Slots are never reused. */
static GUEST guests[2];
static ULONG guestCount;

/* The executive-only image aperture, as the kernel's frame check defines it. */
#define APERTURE_BASE  0x8000000000ULL
#define APERTURE_LIMIT 0x8001400000ULL

/* Called with interrupts disabled on the one cooperative processor. */
static GUEST *claim(VOID)
{
    PETHREAD thread = PsGetCurrentThread();
    for (ULONG i = 0; i < guestCount; ++i) {
        if (guests[i].Thread == thread || guests[i].Id.UniqueProcess == thread->Cid.UniqueProcess ||
            guests[i].Id.UniqueThread == thread->Cid.UniqueThread) return NULL;
    }
    if (guestCount == RTL_NUMBER_OF(guests)) return NULL;
    GUEST *guest = &guests[guestCount];
    ULONG64 at = (ULONG64)guest;
    if ((at & (PAGE_SIZE - 1)) || at < APERTURE_BASE || at > APERTURE_LIMIT - sizeof(*guest)) return NULL;
    ++guestCount;
    guest->Thread = thread;
    guest->Id = thread->Cid;
    return guest;
}

/* Only the owning thread may use a slot's frame and ticket. The kernel
 * preserves the executive's integer state. Do not rely on it for the
 * floating-point state, which the client has used in the meantime. */
static LONG64 trap_exec(GUEST *guest, ULONG64 op, ULONG64 value, ULONG64 size, ULONG64 write)
{
    if (guest->Thread != PsGetCurrentThread()) __builtin_trap();
    ULONG64 ticket = guest->Ticket;
    register ULONG64 r8 __asm__("r8") = (ULONG64)&guest->Frame;
    register ULONG64 r9 __asm__("r9") = size;
    register ULONG64 r10 __asm__("r10") = write;
    ULONG mxcsr;
    LONG64 result;
    __asm__ volatile("stmxcsr %0" : "=m"(mxcsr));
    __asm__ volatile("syscall\n\tcld"
                     : "=a"(result), "+D"(op), "+S"(ticket), "+d"(value), "+r"(r8), "+r"(r9), "+r"(r10)
                     : "0"(0x70ULL)
                     : "rcx", "r11", "memory", "cc",
                       "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "xmm6", "xmm7",
                       "xmm8", "xmm9", "xmm10", "xmm11", "xmm12", "xmm13", "xmm14", "xmm15");
    __asm__ volatile("ldmxcsr %0" : : "m"(mxcsr));
    return result;
}

/* The real service runs down the current thread, its handles and its address
 * space. The process is always the current one, never a client's handle. */
static DECLSPEC_NORETURN VOID terminate(NTSTATUS status)
{
    KeGetCurrentThread()->PreviousMode = UserMode;
    NtTerminateProcess(NtCurrentProcess(), status);
    __builtin_trap();
}

/* NtTerminateProcess for this client, whether requested or forced. A client
 * cannot report success without its proofs, nor outlive its ticket. */
static DECLSPEC_NORETURN VOID finish(GUEST *guest, NTSTATUS status)
{
    BOOLEAN proved = status == STATUS_SUCCESS && guest->Ticket;
    for (ULONG i = 0; i < PROOFS; ++i) {
        if (guest->Count[i]) continue;
        if (status == STATUS_SUCCESS) DbgPrint("Split client exited without proof %lu\n", i);
        proved = FALSE;
    }
    if (status == STATUS_SUCCESS && !proved) status = STATUS_UNSUCCESSFUL;

    /* No client code can run past this point. A refused retirement means the
     * kernel and executive disagree about a thread that is about to vanish. */
    if (guest->Ticket && trap_exec(guest, TRAP_RETIRE, 0, 0, 0)) __builtin_trap();
    guest->Ticket = 0;

    /* The slot stays spent. Its identity and verdict outlive the thread, but
     * the pointer does not: another thread may be allocated there. */
    guest->Proved = proved;
    guest->Thread = NULL;
    terminate(status);
}

BOOLEAN NTAPI RbtSplitProved(const CLIENT_ID *id)
{
    for (ULONG i = 0; i < guestCount; ++i) {
        if (guests[i].Id.UniqueProcess == id->UniqueProcess &&
            guests[i].Id.UniqueThread == id->UniqueThread) return !guests[i].Thread && guests[i].Proved;
    }
    return FALSE;
}

/* One VAD must cover the whole range. This excludes the executive and also
 * the ring windows, which are not client memory in the executive's root. */
static BOOLEAN client_range(ULONG64 va, SIZE_T size)
{
    ULONG64 end = va + size;
    if (!size || end <= va || end > MmUserProbeAddress) return FALSE;
    PEPROCESS process = PsGetCurrentProcess();
    MmLockAddressSpace(&process->Vm);
    PMMVAD vad = MiLocateAddress((PVOID)va);
    BOOLEAN ok = vad && (va >> PAGE_SHIFT) >= vad->StartingVpn && ((end - 1) >> PAGE_SHIFT) <= vad->EndingVpn;
    MmUnlockAddressSpace(&process->Vm);
    return ok;
}

/* The client's root, not the executive's, decides access. As with NT's own
 * probes, a committed page which is not resident yet is faulted in. No client
 * thread runs meanwhile, so the answer holds until the executive yields. */
static BOOLEAN admit(GUEST *guest, ULONG64 va, SIZE_T size, BOOLEAN write)
{
    if (client_range(va, size)) {
#if RBT_NT_DESKTOP_SPLIT
        /* Usually resident: ask once instead of once per page. */
        if (!trap_exec(guest, TRAP_PROBE, va, size, write)) return TRUE;
#endif
        ULONG64 at = va, end = va + size;
        while (at < end) {
            ULONG64 next = min((at & ~(ULONG64)(PAGE_SIZE - 1)) + PAGE_SIZE, end);
            if (trap_exec(guest, TRAP_PROBE, at, next - at, write) &&
                (RbtFault((PVOID)at, write) != STATUS_SUCCESS ||
                 trap_exec(guest, TRAP_PROBE, at, next - at, write))) break;
            at = next;
        }
        if (at == end) return TRUE;
    }
    ++guest->Count[guest->Ring ? POINTER_RING : POINTER_DIRECT];
    return FALSE;
}

static BOOLEAN capture(GUEST *guest, PVOID local, ULONG64 va, SIZE_T size)
{
    if (!admit(guest, va, size, FALSE)) return FALSE;
    RtlCopyMemory(local, (PVOID)va, size);
    return TRUE;
}

#if RBT_NT_DESKTOP_SPLIT
#include "split_tcp.inc"
#endif

/* Only the process's own handle table is reachable. NT refuses kernel handles
 * from UserMode itself, but resolves the pseudo-handles, which are negative. */
static BOOLEAN table_handle(HANDLE handle)
{
    return handle && (ULONG_PTR)handle <= MAXLONG;
}

/* The genuine service, on an executive local. It never yields. */
static NTSTATUS query_time(PLARGE_INTEGER now)
{
    KeGetCurrentThread()->PreviousMode = UserMode;
    return NtQuerySystemTime(now);
}

/* Outputs are admitted before the service has any effect and written only on
 * success. Both transports arrive here, with the same handles and checks.
 * Win64 leaves the unused high bits of a narrow argument undefined, so each
 * one is truncated to its declared type before it is judged. */
static NTSTATUS dispatch(GUEST *guest, ULONG service)
{
    const ULONG64 *args = guest->Args;
    HANDLE handle = (HANDLE)args[0];
    NTSTATUS status;
    KeGetCurrentThread()->PreviousMode = UserMode;

    switch (service) {
    case SERVICE_CreateEvent: {
        EVENT_TYPE type = (EVENT_TYPE)(ULONG)args[3];
        BOOLEAN signaled = (BOOLEAN)args[4];
        HANDLE event = NULL;
        if (args[2]) return STATUS_ACCESS_DENIED; /* Anonymous events only. */
        if (!admit(guest, args[0], sizeof(event), TRUE)) return STATUS_ACCESS_VIOLATION;
        status = NtCreateEvent(&event, (ACCESS_MASK)args[1], NULL, type, signaled);
        if (!NT_SUCCESS(status)) return status;
        RtlCopyMemory((PVOID)args[0], &event, sizeof(event));
        if (guest->Ring && !guest->Event && type == SynchronizationEvent && !signaled) {
            guest->Event = event;
            ++guest->Count[EVENT_CREATED];
        }
        return status;
    }
    case SERVICE_SetEvent: {
        LONG previous = -1;
        if (!table_handle(handle)) return STATUS_INVALID_HANDLE;
        if (args[1] && !admit(guest, args[1], sizeof(previous), TRUE)) return STATUS_ACCESS_VIOLATION;
        status = NtSetEvent(handle, &previous);
        if (!NT_SUCCESS(status)) return status;
        if (args[1]) RtlCopyMemory((PVOID)args[1], &previous, sizeof(previous));
        if (!guest->Ring && guest->Event && handle == guest->Event && !previous) ++guest->Count[EVENT_SET];
        return status;
    }
    case SERVICE_WaitForSingleObject: {
        LARGE_INTEGER timeout;
        if (!table_handle(handle)) return STATUS_INVALID_HANDLE;
        /* A blocking or alertable wait needs APC delivery into the client. */
        if ((BOOLEAN)args[1] || !args[2]) return STATUS_ACCESS_DENIED;
        if (!capture(guest, &timeout, args[2], sizeof(timeout))) return STATUS_ACCESS_VIOLATION;
        if (timeout.QuadPart) return STATUS_ACCESS_DENIED;
        status = NtWaitForSingleObject(handle, FALSE, &timeout);
        if (status == STATUS_SUCCESS && guest->Ring && guest->Event && handle == guest->Event &&
            guest->Count[EVENT_SET]) ++guest->Count[EVENT_CONSUMED];
        return status;
    }
    case SERVICE_Close:
        if (!table_handle(handle)) return STATUS_INVALID_HANDLE;
        status = NtClose(handle);
        if (NT_SUCCESS(status) && guest->Event && handle == guest->Event) {
            guest->Event = NULL;
            ++guest->Count[EVENT_CLOSED];
        }
        return status;
    case SERVICE_QuerySystemTime: {
        LARGE_INTEGER now;
        if (!admit(guest, args[0], sizeof(now), TRUE)) return STATUS_ACCESS_VIOLATION;
        status = query_time(&now);
        if (!NT_SUCCESS(status)) return status;
        RtlCopyMemory((PVOID)args[0], &now, sizeof(now));
        ++guest->Count[guest->Ring ? TIME_RING : TIME_DIRECT];
        return status;
    }
    case SERVICE_TerminateProcess:
        if (handle != NtCurrentProcess()) return STATUS_ACCESS_DENIED;
        finish(guest, (NTSTATUS)args[1]);
    case SERVICE_OpenProcess:
        ++guest->Count[guest->Ring ? DENIED_RING : DENIED_DIRECT];
        return STATUS_ACCESS_DENIED;
    default:
        return STATUS_ACCESS_DENIED;
    }
}

/* One SPSC pair per process root, seen from the executive's side. Only this
 * side can write its control and transmit pages; the peer's are read-only. */
#define RING_BASE       0x8010000000ULL
#define RING_SLOTS      16u
#define RING_OWN        0u
#define RING_PEER       1u
#define RING_STATUS     2u
#define RING_TRANSMIT   3u
#define RING_RECEIVE    (RING_TRANSMIT + RING_SLOTS)
#define RING_HEAD       0u
#define RING_TAIL       64u
#define RING_WORD(page, offset) (*(volatile ULONG *)(RING_BASE + (page) * PAGE_SIZE + (offset)))

typedef struct {
    ULONG Tag, Length, Sidecar, Reserved;
    ULONG64 Data[(PAGE_SIZE - 16) / sizeof(ULONG64)];
} RING_SLOT;
C_ASSERT(sizeof(RING_SLOT) == PAGE_SIZE);
C_ASSERT(FIELD_OFFSET(RING_SLOT, Data) == 16);

static volatile RING_SLOT *ring_slot(ULONG first, ULONG index)
{
    return (volatile RING_SLOT *)(RING_BASE + (first + index % RING_SLOTS) * PAGE_SIZE);
}

/* Any protocol violation is fatal to the client; none has a safe reply. x86
 * keeps loads and stores in order, and the volatile accesses keep the compiler
 * to it. Each field is read exactly once, then judged from the copy. */
static BOOLEAN ring_receive(PULONG service, ULONG64 args[SERVICE_ARGS])
{
    if (RING_WORD(RING_STATUS, 0)) return FALSE;
    ULONG tail = RING_WORD(RING_OWN, RING_TAIL);
    ULONG ready = RING_WORD(RING_PEER, RING_HEAD) - tail;
    if (!ready || ready > RING_SLOTS) return FALSE;
    /* Know there is room to answer before performing the request. */
    if (RING_WORD(RING_OWN, RING_HEAD) - RING_WORD(RING_PEER, RING_TAIL) >= RING_SLOTS) return FALSE;

    const volatile RING_SLOT *slot = ring_slot(RING_RECEIVE, tail);
    ULONG tag = slot->Tag, length = slot->Length, sidecar = slot->Sidecar, reserved = slot->Reserved;
    for (ULONG i = 0; i < SERVICE_ARGS; ++i) args[i] = slot->Data[i];
    RING_WORD(RING_OWN, RING_TAIL) = tail + 1;
    *service = tag;
    return length == SERVICE_ARGS * sizeof(ULONG64) && !sidecar && !reserved;
}

static VOID ring_reply(ULONG service, NTSTATUS status)
{
    ULONG head = RING_WORD(RING_OWN, RING_HEAD);
    volatile RING_SLOT *slot = ring_slot(RING_TRANSMIT, head);
    slot->Tag = service;
    slot->Length = sizeof(ULONG64);
    slot->Sidecar = 0;
    slot->Reserved = 0;
    slot->Data[0] = (ULONG)status;
    RING_WORD(RING_OWN, RING_HEAD) = head + 1;
    __asm__ volatile("mfence" : : : "memory");
}

/* Returns the client's RAX. */
static ULONG64 serve(GUEST *guest)
{
    const SPLIT_FRAME *frame = &guest->Frame;
    ULONG64 *args = guest->Args;
    ULONG service = (ULONG)frame->Rax;

    guest->Ring = service == DOORBELL;
    if (guest->Ring) {
        if (!ring_receive(&service, args)) {
            DbgPrint("Split client broke the ring protocol\n");
            finish(guest, STATUS_PORT_DISCONNECTED);
        }
        ring_reply(service, dispatch(guest, service));
        return 0;
    }
    args[0] = frame->R10;
    args[1] = frame->Rdx;
    args[2] = frame->R8;
    args[3] = frame->R9;
    args[4] = 0;
    /* The fifth argument follows the return address and home space. No other
     * admitted service takes one. */
    if (service == SERVICE_CreateEvent &&
        !capture(guest, &args[4], frame->Rsp + 40, sizeof(args[4]))) return (ULONG)STATUS_ACCESS_VIOLATION;
    return (ULONG)dispatch(guest, service);
}

#define FAULT_PRESENT 1u
#define FAULT_WRITE   2u
#define FAULT_USER    4u

static NTSTATUS resolve(const SPLIT_FRAME *frame)
{
    switch (frame->Vector) {
    case 14:
        /* A write to a present page can only be resolved by copying the page. */
        if (frame->Error == (FAULT_PRESENT | FAULT_WRITE | FAULT_USER))
            return client_range(frame->FaultVa, 1) ? RbtCowFault(frame->FaultVa) : STATUS_ACCESS_VIOLATION;
        /* Otherwise demand-zero data only: no protection, reserved-bit or fetch fault. */
        if ((frame->Error & ~(ULONG64)FAULT_WRITE) != FAULT_USER || !client_range(frame->FaultVa, 1))
            return STATUS_ACCESS_VIOLATION;
        return RbtFault((PVOID)frame->FaultVa, !!(frame->Error & FAULT_WRITE));
    case 0: return STATUS_INTEGER_DIVIDE_BY_ZERO;
    case 3: return STATUS_BREAKPOINT;
    case 6: return STATUS_ILLEGAL_INSTRUCTION;
    case 13: return STATUS_ACCESS_VIOLATION;
    default: return STATUS_UNHANDLED_EXCEPTION;
    }
}

/* PspUserThreadStartup has redirected the trap frame to KiUserApcDispatcher,
 * with the thread's original context in the APC frame on its user stack. This
 * profile has no loader, so start that context instead. The executive wrote it
 * and no client code has run, but accept it only if it is the thread NT made. */
static BOOLEAN initial_frame(GUEST *guest, PKTRAP_FRAME trap)
{
    SPLIT_FRAME *frame = &guest->Frame;
    CONTEXT *context = &guest->Context;
    PETHREAD thread = PsGetCurrentThread();
    PEPROCESS process = PsGetCurrentProcess();
    if (thread->SystemThread || thread->ThreadsProcess != process || process == PsInitialSystemProcess ||
        KeIsAttachedProcess() || process->ActiveThreads != 1 || !thread->Tcb.Teb || !process->Peb ||
        !process->SectionObject || KeGetCurrentIrql() != PASSIVE_LEVEL) return FALSE;
    if (trap->Rip != (ULONG64)KeUserApcDispatcher || !client_range(trap->Rsp, sizeof(UAPC_FRAME))) return FALSE;

    PIMAGE_NT_HEADERS nt = RtlImageNtHeader(process->SectionBaseAddress);
    RtlCopyMemory(context, &((PUAPC_FRAME)trap->Rsp)->Context, sizeof(*context));
    if (!nt || (PVOID)context->Rip != thread->StartAddress ||
        context->Rip != (ULONG64)process->SectionBaseAddress + nt->OptionalHeader.AddressOfEntryPoint ||
        context->Rcx != (ULONG64)process->Peb || (context->Rsp & 15) != 8 ||
        context->Rsp <= trap->Rsp || !client_range(trap->Rsp, context->Rsp - trap->Rsp)) return FALSE;

    RtlZeroMemory(frame, sizeof(*frame));
    frame->Rax = context->Rax;
    frame->Rbx = context->Rbx;
    frame->Rcx = context->Rcx;
    frame->Rdx = context->Rdx;
    frame->Rsi = context->Rsi;
    frame->Rdi = context->Rdi;
    frame->Rbp = context->Rbp;
    frame->Rsp = context->Rsp;
    frame->R8 = context->R8;
    frame->R9 = context->R9;
    frame->R10 = context->R10;
    frame->R11 = context->R11;
    frame->R12 = context->R12;
    frame->R13 = context->R13;
    frame->R14 = context->R14;
    frame->R15 = context->R15;
    frame->Rip = context->Rip;
    frame->Rflags = EFLAGS_INTERRUPT_MASK | 2;
    frame->Gs = (ULONG64)thread->Tcb.Teb;
    return TRUE;
}

DECLSPEC_NORETURN VOID NTAPI RbtSplitEnter(PKTRAP_FRAME trap)
{
    GUEST *guest = claim();
    PKTHREAD thread = KeGetCurrentThread();
    _enable();

    if (!guest) {
        DbgPrint("Split client has no frame\n");
        terminate(STATUS_INSUFFICIENT_RESOURCES);
    }
    if (!initial_frame(guest, trap)) {
        DbgPrint("Split client has no valid initial context\n");
        finish(guest, STATUS_BAD_INITIAL_PC);
    }
    const SPLIT_FRAME *frame = &guest->Frame;
    LONG64 result = trap_exec(guest, TRAP_ENTER, 0, 0, 0);
    for (;;) {
        /* One cooperative processor: only this thread can observe its trap. */
        if (KeGetCurrentThread() != thread || KeGetCurrentIrql() != PASSIVE_LEVEL) __builtin_trap();
        if (result || !frame->Ticket) {
            DbgPrint("Split client switch failed: %ld\n", (LONG)result);
            finish(guest, STATUS_UNSUCCESSFUL);
        }
        guest->Ticket = frame->Ticket;

        if (frame->Reason == REASON_SYSCALL) {
            ULONG64 reply = serve(guest);
            /* There is no dispatcher in the client to deliver one to. */
            if (thread->ApcState.UserApcPending) finish(guest, STATUS_NOT_SUPPORTED);
            result = trap_exec(guest, TRAP_RESUME, reply, 0, 0);
        } else if (frame->Reason == REASON_FAULT) {
            NTSTATUS status = resolve(frame);
            if (status != STATUS_SUCCESS) {
                DbgPrint("Split client fault: vector=%lu error=%lx va=%p rip=%p status=%08lx\n",
                         (ULONG)frame->Vector, (ULONG)frame->Error,
                         (PVOID)frame->FaultVa, (PVOID)frame->Rip, status);
                /* A nonzero exit even if RbtFault returned a success code. */
                finish(guest, NT_SUCCESS(status) ? STATUS_ACCESS_VIOLATION : status);
            }
            result = trap_exec(guest, TRAP_RETRY, 0, 0, 0);
        } else {
            DbgPrint("Split client trapped for unknown reason %lu\n", (ULONG)frame->Reason);
            finish(guest, STATUS_UNSUCCESSFUL);
        }
    }
}

#if RBT_NT_DESKTOP_SPLIT
#include "split_desktop.inc"
#endif
