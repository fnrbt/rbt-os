/* Isolated executive, RBT_NT_SPLIT=1 only. The kernel runs the client in its
 * own root and returns to the executive's stack at each service or fault. */
#pragma once

/* Real user-thread startup ends here (see return.sh), on the NT kernel stack. */
extern DECLSPEC_NORETURN VOID NTAPI RbtSplitEnter(PKTRAP_FRAME trap);

/* After reaping: did this client finish every required service proof, exit
 * with zero and retire its kernel ticket? */
extern BOOLEAN NTAPI RbtSplitProved(const CLIENT_ID *id);

#if RBT_NT_DESKTOP_SPLIT
/* The desktop split, implemented in split_desktop.inc. A thread is isolated
 * if and only if RbtExternalProcess says so of its process.
 *
 * For the NT units that desktop_callback.sh generates: may the current thread's
 * user stack be written over [base, base + size)? TRUE for a trusted thread.
 * Called at PASSIVE_LEVEL or APC_LEVEL with interrupts enabled. */
extern BOOLEAN NTAPI RbtSplitUserStack(PVOID base, SIZE_T size);
/* Ends the current client. Called at PASSIVE_LEVEL. */
extern DECLSPEC_NORETURN VOID NTAPI RbtSplitBadStack(VOID);

/* For the assembly that return.sh generates. Of these, trusted threads run only
 * RbtSplitIsolated, RbtSplitBegin and RbtSplitEnd. */
extern BOOLEAN NTAPI RbtSplitIsolated(VOID);
extern PVOID NTAPI RbtSplitBegin(PKTRAP_FRAME trap);
extern VOID NTAPI RbtSplitEnd(PKTRAP_FRAME trap, PVOID handler);
extern PVOID NTAPI RbtSplitSeed(PKTRAP_FRAME trap);
extern VOID NTAPI RbtSplitFault(PKTRAP_FRAME trap);
extern VOID NTAPI RbtSplitFinishService(PKTRAP_FRAME trap);
extern VOID NTAPI RbtSplitFinishCallback(PKTRAP_FRAME trap);
extern PVOID NTAPI RbtSplitExitFrame(VOID);
extern DECLSPEC_NORETURN VOID NTAPI RbtSplitResume(PKTRAP_FRAME trap);

/* In the generated trap.S: re-enter NT on the thread's kernel stack, for the
 * stop that the kernel has just published in this private record. */
extern DECLSPEC_NORETURN VOID NTAPI RbtSplitEntry(PVOID frame);
#endif
