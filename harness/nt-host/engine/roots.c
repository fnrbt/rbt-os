/* DirectoryTableBase[0] holds an opaque pager token, not a physical CR3.
 * Boot uses token zero; all other slots and generations belong to RBT. */
#include <ntoskrnl.h>

#define RBT_ROOT_ALLOCATE 0x16000000u
#define RBT_ROOT_SWITCH   0x17000000u
#define RBT_ROOT_RELEASE  0x18000000u
#define RBT_RENDER_RETIRE 0x34000001u
#define RBT_ROOT_BITS     12u
#define RBT_ROOT_MAX      ((1u << RBT_ROOT_BITS) - 1u)

extern LONG64 RbtCall(ULONG);
#if RBT_NT_DESKTOP_SPLIT
extern VOID NTAPI RbtRetireObjectScope(ULONG_PTR);
#endif

BOOLEAN NTAPI RbtAllocateProcessRoot(PULONG_PTR Root)
{
    LONG64 Token = RbtCall(RBT_ROOT_ALLOCATE);
    if (Token <= 0) return FALSE;
    if (Token > RBT_ROOT_MAX) __builtin_trap();
    *Root = (ULONG_PTR)Token;
    return TRUE;
}

VOID NTAPI RbtSwapProcessRoot(PKPROCESS NewProcess, PKPROCESS OldProcess)
{
    ULONG OldRoot = (ULONG)OldProcess->DirectoryTableBase[0];
    ULONG NewRoot = (ULONG)NewProcess->DirectoryTableBase[0];
    if (OldRoot != NewRoot &&
        RbtCall(RBT_ROOT_SWITCH | (OldRoot << RBT_ROOT_BITS) | NewRoot)) __builtin_trap();
}

VOID NTAPI RbtReleaseProcessRoot(ULONG_PTR Root)
{
#if RBT_NT_DESKTOP_SPLIT
    /* Normally done by RenderExitNotify. This can yield, so do it while the
     * token is still ours. */
    RbtRetireObjectScope(Root);
#endif
    if (RbtCall(RBT_ROOT_RELEASE | (ULONG)Root)) __builtin_trap();
}

/* NT reports an exit from the process's last thread, while its root is still
 * active. The request names no root: RBT retires the renderer of the active
 * one. The id only confirms the current process and is never looked up. */
static VOID NTAPI RenderExitNotify(HANDLE Parent, HANDLE Id, BOOLEAN Create)
{
    PEPROCESS Process = PsGetCurrentProcess();
    ULONG_PTR Root = Process->Pcb.DirectoryTableBase[0];
    UNREFERENCED_PARAMETER(Parent);
    if (Create || PsGetCurrentThread()->ThreadsProcess != Process ||
        Process->UniqueProcessId != Id || Process->ActiveThreads ||
        !PspIsProcessExiting(Process) || !Root || Root > RBT_ROOT_MAX) return;
    /* Most roots have no renderer, so refusal is not an error here.
     * RbtReleaseProcessRoot remains the final cleanup. */
    (VOID)RbtCall(RBT_RENDER_RETIRE);
#if RBT_NT_DESKTOP_SPLIT
    RbtRetireObjectScope(Root);
#endif
}

NTSTATUS NTAPI RbtWatchRenderExit(VOID)
{
    return PsSetCreateProcessNotifyRoutine(RenderExitNotify, FALSE);
}
