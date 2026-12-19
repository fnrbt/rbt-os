/* DirectoryTableBase[0] holds an opaque pager token, not a physical CR3.
 * Boot uses token zero; all other slots and generations belong to RBT. */
#include <ntoskrnl.h>

#define RBT_ROOT_ALLOCATE 0x16000000u
#define RBT_ROOT_SWITCH   0x17000000u
#define RBT_ROOT_RELEASE  0x18000000u
#define RBT_ROOT_BITS     12u
#define RBT_ROOT_MAX      ((1u << RBT_ROOT_BITS) - 1u)

extern LONG64 RbtCall(ULONG);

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
    if (RbtCall(RBT_ROOT_RELEASE | (ULONG)Root)) __builtin_trap();
}
