/* What PspExitThread does with an isolated client's memory. Included at the end
 * of split_gui.inc.
 *
 * NT reads the exiting thread's TEB only after it has waited, sent messages and
 * run win32k's callouts. The client's other threads run meanwhile and can write
 * to that TEB. So the request to free the stack is read once, before any of it,
 * and judged against the VADs when it is carried out. By then this thread has no
 * GUEST: desktop_exit has retired it. */
#include "split_capture.h"

static GUEST *desktop_guest(VOID); /* split_desktop.inc */

/* desktop_callback.sh copies from here: thread rundown */
typedef struct {
    ULONG64 Stack; /* The allocation to free, or zero. */
    ULONG64 Rsp;   /* Where the client last ran. */
} RBT_SPLIT_RUNDOWN;

/* Called at PASSIVE_LEVEL before the exiting thread first waits. FALSE means a
 * trusted thread, for which NT must go on as usual. */
extern BOOLEAN NTAPI RbtSplitRundownBegin(RBT_SPLIT_RUNDOWN *rundown);
/* In place of NT's own calls, for an isolated thread only. */
extern VOID NTAPI RbtSplitRundownStack(const RBT_SPLIT_RUNDOWN *rundown);
extern VOID NTAPI RbtSplitRundownTeb(PEPROCESS process, PTEB teb);
/* desktop_callback.sh copies up to here: thread rundown */

/* Nothing here yields. NT made both pages of the TEB resident when it created
 * the thread, and the client can neither free nor reprotect them. */
BOOLEAN NTAPI RbtSplitRundownBegin(RBT_SPLIT_RUNDOWN *rundown)
{
    const TEB *teb = PsGetCurrentThread()->Tcb.Teb;
    rundown->Stack = rundown->Rsp = 0;
    if (!RbtSplitIsolated()) return FALSE;

    /* Without a ticket the client never ran, and cannot have asked. */
    const GUEST *guest = desktop_guest();
    if (!teb || !guest || !guest->Ticket) return TRUE;
    rundown->Rsp = guest->Frame.Rsp;
    _SEH2_TRY
    {
        if (*(const volatile BOOLEAN *)&teb->FreeStackOnTermination)
            rundown->Stack = *(const volatile ULONG64 *)&teb->DeallocationStack;
    }
    _SEH2_EXCEPT(EXCEPTION_EXECUTE_HANDLER)
    {
        rundown->Stack = 0;
    }
    _SEH2_END;
    return TRUE;
}

/* The stack must be a whole private allocation, where a client may have one, and
 * the one that this thread was last running on. */
static BOOLEAN rundown_extent(const RBT_SPLIT_RUNDOWN *rundown, ULONG64 *start, ULONG64 *end)
{
    PEPROCESS process = PsGetCurrentProcess();
    const ULONG64 stack = rundown->Stack;
    if (stack & (PAGE_SIZE - 1)) return FALSE;
    MmLockAddressSpace(&process->Vm);
    PMMVAD vad = MiLocateAddress((PVOID)stack);
    /* NoChange marks the PEB and the TEBs. */
    BOOLEAN ok = vad && vad->StartingVpn == stack >> PAGE_SHIFT && vad->u.VadFlags.PrivateMemory &&
                 vad->u.VadFlags.VadType == VadNone && !vad->u.VadFlags.NoChange;
    if (ok) {
        *start = stack;
        *end = ((ULONG64)vad->EndingVpn + 1) << PAGE_SHIFT;
    }
    MmUnlockAddressSpace(&process->Vm);
    return ok && policy_private(*start, *end - *start) && rundown->Rsp > *start && rundown->Rsp <= *end;
}

/* From here to rundown_release, no pending or new call of the process may publish
 * to [start, end), as for a service that frees memory (split_seal). The record is
 * on the caller's stack, so this cannot fail. It has no thread, so nothing that
 * looks for a thread's calls will find it and free it. Neither function may be
 * inlined: the compiler would warn about the address of a local. */
static DECLSPEC_NOINLINE VOID rundown_hold(CAPTURE *hold, ULONG64 start, ULONG64 end)
{
    RtlZeroMemory(hold, sizeof(*hold));
    hold->Process = PsGetCurrentProcess();
    hold->Next = captures;
    captures = hold;
    split_revoke(hold, start, end - start, FALSE);
    split_seal(hold);
}

static DECLSPEC_NOINLINE VOID rundown_release(CAPTURE *hold)
{
    for (CAPTURE **link = &captures; *link; link = &(*link)->Next) {
        if (*link != hold) continue;
        *link = hold->Next;
        return;
    }
    __builtin_trap();
}

/* A refused stack stays allocated until the process ends. */
VOID NTAPI RbtSplitRundownStack(const RBT_SPLIT_RUNDOWN *rundown)
{
    ULONG64 start, end;
    CAPTURE hold;
    if (!rundown->Stack) return;
    if (!rundown_extent(rundown, &start, &end)) {
        DbgPrint("Desktop client %p.%p: stack %p not freed\n", PsGetCurrentProcessId(), PsGetCurrentThreadId(),
                 (PVOID)rundown->Stack);
        return;
    }
    rundown_hold(&hold, start, end);
    /* The exact size makes NT refuse if a region of another size is there by now. */
    PVOID base = (PVOID)start;
    SIZE_T size = end - start;
    NTSTATUS status = ZwFreeVirtualMemory(NtCurrentProcess(), &base, &size, MEM_RELEASE);
    rundown_release(&hold);
    if (!NT_SUCCESS(status)) DbgPrint("Desktop client stack %p not freed: %08lx\n", (PVOID)start, (ULONG)status);
}

VOID NTAPI RbtSplitRundownTeb(PEPROCESS process, PTEB teb)
{
    CAPTURE hold;
    rundown_hold(&hold, (ULONG64)teb, (ULONG64)teb + ROUND_TO_PAGES(sizeof(*teb)));
    MmDeleteTeb(process, teb);
    rundown_release(&hold);
}
