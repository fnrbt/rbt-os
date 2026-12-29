/* Startup of several processor blocks over the pinned NT scheduler, for hosted tests.
 * Opt-in: nothing in the engine's own build includes this.
 *
 * The includer opens <ntoskrnl.h> and <debug.h>, with CONFIG_SMP, and declares
 *   static DECLSPEC_NORETURN VOID smp_stop(PCSTR file, ULONG line, PCSTR what);
 * smp_pcr_test.sh extracts smp_pcr_upstream.inc from the pinned sources, unmodified.
 *
 * One host thread plays every processor in turn. The "current" processor is an explicit
 * pointer, so neither GS nor FS is ever read or changed. What is replaced is only what
 * ring 3 cannot do: finding the current PCR, raising IRQL, and the HAL's interrupts.
 *
 * Next phase, in these same files:
 *  1. Queue on the selected target with the real KiDeferredReadyThread, under the
 *     target's PRCB lock, instead of the test's own list insertion.
 *  2. Latch the observed IPI in the target's IRR. Drain it only once the target is
 *     selected, holds no lock and is below the interrupt's level; never on the sender.
 *  3. At that same boundary, repair the target's stale KiIdleSummary bit and
 *     IdleSchedule, which the pinned KiSelectNextThread sets but does not clear. */
#ifndef CONFIG_SMP
#error "smp_pcr.inc requires CONFIG_SMP for every pinned function"
#endif
#if DBG
#error "smp_pcr.inc requires DBG=0: checked asserts read the hardware IRQL"
#endif

#define SMP_REQUIRE(condition) \
    do { if (!(condition)) smp_stop(__FILE__, __LINE__, #condition); } while (0)

/* The engine's software interrupt state: see processor.h and interrupts.c. */
C_ASSERT(FIELD_OFFSET(KIPCR, Irql) == 0x50);
C_ASSERT(FIELD_OFFSET(KIPCR, HalReserved) == 0xc0);
#define SMP_IRR(pcr) (((volatile UCHAR *)(pcr))[0xc1])

/* ---- No CRT ---- */

void *__cdecl memset(void *to, int value, size_t count)
{
    void *at = to;
    __asm__ volatile("rep stosb" : "+D"(at), "+c"(count) : "a"(value) : "memory");
    return to;
}

void *__cdecl memcpy(void *to, const void *from, size_t count)
{
    void *at = to;
    __asm__ volatile("rep movsb" : "+D"(at), "+S"(from), "+c"(count) : : "memory");
    return to;
}

/* ---- Paths that must never run ---- */

DECLSPEC_NORETURN __attribute__((used)) VOID smp_forbidden(PCSTR name)
{
    smp_stop("forbidden path entered", 0, name);
}

/* Defined in assembly, so that no prototype has to be repeated here. Entering one, by
 * call or by switching to a thread's first frame, ends the process. */
#define SMP_FORBID(name) \
    __asm__(".section .rdata,\"dr\"\n" \
            "smp_name_" #name ":\t.asciz \"" #name "\"\n" \
            "\t.text\n\t.p2align 4\n\t.globl " #name "\n" \
            #name ":\n" \
            "\tleaq smp_name_" #name "(%rip), %rcx\n" \
            "\tjmp smp_forbidden\n")

SMP_FORBID(MmCreateKernelStack);
SMP_FORBID(MmDeleteKernelStack);
SMP_FORBID(KiThreadStartup);
SMP_FORBID(KiInvalidSystemThreadStartupExit);
SMP_FORBID(KiUserThreadStartupExit);
SMP_FORBID(KiServiceExit3);
SMP_FORBID(KeContextToTrapFrame);
SMP_FORBID(KiSuspendNop);
SMP_FORBID(KiSuspendRundown);
SMP_FORBID(KiSuspendThread);
SMP_FORBID(KeBugCheck);
SMP_FORBID(KeBugCheckEx);
SMP_FORBID(DbgBreakPoint);
SMP_FORBID(DbgPrint);
SMP_FORBID(RtlRaiseStatus);

/* ---- The selected processor ---- */

static PKIPCR smp_selected;

static PKIPCR smp_current(VOID)
{
    SMP_REQUIRE(smp_selected != NULL);
    return smp_selected;
}

#undef KeGetPcr
#undef KeGetCurrentPcr
#undef KeGetCurrentPrcb
#undef KeGetCurrentThread
#define KeGetPcr() smp_current()
#define KeGetCurrentPcr() smp_current()
#define KeGetCurrentPrcb() (&smp_current()->Prcb)
#define KeGetCurrentThread() (smp_current()->Prcb.CurrentThread)

/* ---- Locks ---- */

/* KeStartThread's two locks. The owner's PCR goes in the real lock words, so a second
 * owner is refused; with one host thread, waiting for it could only deadlock. IRQL is
 * the selected PCR's own byte. The order is process, dispatcher, and back out. */
static struct {
    PKIPCR Owner;                /* NULL when neither lock is held. */
    PKSPIN_LOCK Process;
    PKLOCK_QUEUE_HANDLE Handle;
    PKSPIN_LOCK Dispatcher;      /* NULL unless held. */
    ULONG Completed;             /* Balanced process/dispatcher pairs so far. */
    BOOLEAN Nested;              /* The dispatcher lock was taken in this pair. */
} smp_locks;

static VOID smp_lock_word(PKSPIN_LOCK lock, PKIPCR owner)
{
    SMP_REQUIRE(InterlockedCompareExchangePointer((PVOID volatile *)lock, owner, NULL) == NULL);
}

static VOID smp_unlock_word(PKSPIN_LOCK lock, PKIPCR owner)
{
    SMP_REQUIRE(InterlockedCompareExchangePointer((PVOID volatile *)lock, NULL, owner) == owner);
}

static VOID smp_acquire_process(PKPROCESS process, PKLOCK_QUEUE_HANDLE handle)
{
    PKIPCR pcr = smp_current();
    SMP_REQUIRE(!smp_locks.Owner && !smp_locks.Dispatcher && pcr->Irql <= SYNCH_LEVEL);
    handle->OldIrql = pcr->Irql;
    pcr->Irql = SYNCH_LEVEL;
    handle->LockQueue.Next = NULL;
    handle->LockQueue.Lock = &process->ProcessLock;
    smp_lock_word(&process->ProcessLock, pcr);
    smp_locks.Owner = pcr;
    smp_locks.Process = &process->ProcessLock;
    smp_locks.Handle = handle;
    smp_locks.Nested = FALSE;
}

extern KSPIN_LOCK KiDispatcherLock;

static VOID smp_acquire_dispatcher(VOID)
{
    PKIPCR pcr = smp_current();
    /* As KiInitSpinLocks left it in this processor's own queue. */
    PKSPIN_LOCK lock = pcr->Prcb.LockQueue[LockQueueDispatcherLock].Lock;
    SMP_REQUIRE(smp_locks.Owner == pcr && !smp_locks.Dispatcher && !smp_locks.Nested);
    SMP_REQUIRE(pcr->Irql == SYNCH_LEVEL && lock == &KiDispatcherLock);
    smp_lock_word(lock, pcr);
    smp_locks.Dispatcher = lock;
    smp_locks.Nested = TRUE;
}

static VOID smp_release_dispatcher(VOID)
{
    PKIPCR pcr = smp_current();
    SMP_REQUIRE(smp_locks.Owner == pcr && smp_locks.Dispatcher && pcr->Irql == SYNCH_LEVEL);
    smp_unlock_word(smp_locks.Dispatcher, pcr);
    smp_locks.Dispatcher = NULL;
}

static VOID smp_release_process(PKLOCK_QUEUE_HANDLE handle)
{
    PKIPCR pcr = smp_current();
    SMP_REQUIRE(smp_locks.Owner == pcr && !smp_locks.Dispatcher && smp_locks.Nested);
    SMP_REQUIRE(smp_locks.Handle == handle && handle->LockQueue.Lock == smp_locks.Process);
    SMP_REQUIRE(pcr->Irql == SYNCH_LEVEL);
    smp_unlock_word(smp_locks.Process, pcr);
    smp_locks.Owner = NULL;
    smp_locks.Process = NULL;
    smp_locks.Handle = NULL;
    ++smp_locks.Completed;
    pcr->Irql = handle->OldIrql;
}

#undef KiAcquireProcessLockRaiseToSynch
#undef KiReleaseProcessLock
#undef KiAcquireDispatcherLockAtSynchLevel
#undef KiReleaseDispatcherLockFromSynchLevel
#undef KeInitializeSpinLock
#define KiAcquireProcessLockRaiseToSynch(process, handle) smp_acquire_process((process), (handle))
#define KiReleaseProcessLock(handle) smp_release_process(handle)
#define KiAcquireDispatcherLockAtSynchLevel() smp_acquire_dispatcher()
#define KiReleaseDispatcherLockFromSynchLevel() smp_release_dispatcher()
#define KeInitializeSpinLock(lock) ((void)(*(lock) = 0))

/* ---- The HAL's interrupt boundary ---- */

/* Records what KiIpiSend asks for. Nothing is delivered, on any processor. */
static struct {
    ULONG Count;
    PKIPCR Sender;
    KAFFINITY Targets;
    KIRQL Level;
} smp_ipi;

extern VOID FASTCALL KiIpiSend(KAFFINITY, ULONG);

static VOID smp_hal_send(KAFFINITY targets, KIRQL level);

#undef HalSendSoftwareInterrupt
#undef HalSendNMI
#define HalSendSoftwareInterrupt(targets, level) smp_hal_send((targets), (level))
#define HalSendNMI(...) smp_stop(__FILE__, __LINE__, "HalSendNMI: freeze is out of scope")

/* ---- NT ---- */

#include "smp_pcr_upstream.inc"

/* Globals whose defining units are not extracted. These are tentative definitions, so
 * they agree with any that the pinned declarations above already contain. */
#define SMP_GLOBAL(name) __typeof__(name) name
SMP_GLOBAL(KeNumberProcessors);
SMP_GLOBAL(KeActiveProcessors);
SMP_GLOBAL(KeFeatureBits);
SMP_GLOBAL(KeXStateLength);
KSPIN_LOCK KiTimerTableLock[LOCK_QUEUE_TIMER_TABLE_LOCKS];
KSERVICE_TABLE_DESCRIPTOR KeServiceDescriptorTable[SSDT_MAX_ENTRIES];

static VOID smp_hal_send(KAFFINITY targets, KIRQL level)
{
    PKIPCR sender = smp_current();
    SMP_REQUIRE(targets && !(targets & ~KeActiveProcessors));
    SMP_REQUIRE(!(targets & sender->Prcb.SetMember));
    SMP_REQUIRE(level == APC_LEVEL || level == DISPATCH_LEVEL);
    ++smp_ipi.Count;
    smp_ipi.Sender = sender;
    smp_ipi.Targets = targets;
    smp_ipi.Level = level;
}

/* ---- Startup ---- */

#define SMP_PROCESSORS 2

typedef struct {
    PKIPCR Pcr;
    PKTSS64 Tss;
    PETHREAD IdleThread;
    PVOID IdleStack, DpcStack; /* Their tops. The idle one has KERNEL_STACK_SIZE bytes. */
} SMP_PROCESSOR;

/* Become processor n. Not while holding a lock: it belongs to the processor. */
static VOID smp_select(ULONG n)
{
    SMP_REQUIRE(n < SMP_PROCESSORS && KiProcessorBlock[n] && !smp_locks.Owner);
    smp_selected = CONTAINING_RECORD(KiProcessorBlock[n], KIPCR, Prcb);
    SMP_REQUIRE(smp_selected->CurrentPrcb == KiProcessorBlock[n]);
}

/* First, once for each processor, in order. */
static VOID smp_initialize_processor(ULONG n, const SMP_PROCESSOR *cpu)
{
    PKPRCB prcb = &cpu->Pcr->Prcb;
    SMP_REQUIRE(n < SMP_PROCESSORS && !KiProcessorBlock[n] && (!n || KiProcessorBlock[n - 1]));
    SMP_REQUIRE(!((ULONG_PTR)cpu->IdleStack & 15) && !((ULONG_PTR)cpu->DpcStack & 15));
    cpu->Tss->Rsp0 = (ULONG_PTR)cpu->IdleStack;
    KiInitializePcr(cpu->Pcr, n, NULL, NULL, cpu->Tss, &cpu->IdleThread->Tcb, cpu->DpcStack);
    prcb->IdleThread = &cpu->IdleThread->Tcb;
    prcb->MultiThreadSetMaster = prcb; /* No SMT siblings. */
    prcb->ParentNode = KeNodeBlock[0];
    KiInitSpinLocks(prcb, (CCHAR)n);
    KiProcessorBlock[n] = prcb;
}

/* Second. KeInitializeProcess and KeStartThread read all of this to choose seeds and
 * ideal processors, so it must precede the first process. It describes the topology to
 * those functions; no other host thread runs as a processor. */
static VOID smp_describe_processors(VOID)
{
    KAFFINITY mask = 0;
    for (ULONG i = 0; i < SMP_PROCESSORS; ++i) {
        SMP_REQUIRE(KiProcessorBlock[i] && !(mask & KiProcessorBlock[i]->SetMember));
        mask |= KiProcessorBlock[i]->SetMember;
    }
    KeNodeBlock[0]->ProcessorMask = mask;
    KeNumberProcessors = SMP_PROCESSORS;
    KeActiveProcessors = mask;
    /* The legacy FXSAVE area, as KiInitializeContextThread reserves it. */
    KeXStateLength = 512;
    KeFeatureBits = 0;
}

/* Third, once the idle process exists. Leaves processor n selected. */
static VOID smp_start_idle_thread(ULONG n, const SMP_PROCESSOR *cpu, PKPROCESS process)
{
    PKTHREAD thread = &cpu->IdleThread->Tcb;
    smp_select(n);
    SMP_REQUIRE(KeGetCurrentThread() == thread);
    KiInitializeHandBuiltThread(thread, process, cpu->IdleStack);
    /* The state save area now lies between InitialStack and StackBase. An interrupt
     * must enter below it, as after any switch to this thread. */
    cpu->Tss->Rsp0 = cpu->Pcr->Prcb.RspBase = (ULONG_PTR)thread->InitialStack;
}
