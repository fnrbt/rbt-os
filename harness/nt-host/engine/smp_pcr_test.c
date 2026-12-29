/* Hosted test of two processor blocks over the pinned NT scheduler: startup, ready queuing,
 * affinity, interrupts between processors, and whether two running threads may return to
 * user mode together. Built and run by smp_pcr_test.sh, under a private 64-bit Wine.
 * smp_pcr.inc says what is real and what is replaced.
 *
 * NT threads reach the Running state, but none of their code is ever executed: there is a
 * single host thread throughout. */
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>

__declspec(dllimport) PVOID NTAPI GetStdHandle(ULONG);
__declspec(dllimport) LONG NTAPI WriteFile(PVOID, const VOID *, ULONG, PULONG, PVOID);
__declspec(dllimport) DECLSPEC_NORETURN VOID NTAPI ExitProcess(ULONG);

static VOID print(PCSTR text)
{
    ULONG length = 0, written;
    while (text[length]) ++length;
    if (!WriteFile(GetStdHandle((ULONG)-11), text, length, &written, NULL) || written != length)
        ExitProcess(3);
}

static VOID print_number(ULONG value)
{
    CHAR digits[11];
    ULONG at = sizeof(digits) - 1;
    digits[at] = 0;
    do digits[--at] = (CHAR)('0' + value % 10);
    while (value /= 10);
    print(&digits[at]);
}

static DECLSPEC_NORETURN VOID smp_stop(PCSTR file, ULONG line, PCSTR what)
{
    print("smp_pcr_test: FAIL: ");
    print(file);
    print(":");
    print_number(line);
    print(": ");
    print(what);
    print("\n");
    ExitProcess(1);
}

#include "smp_pcr.inc"

#define CHECK SMP_REQUIRE
#define PATTERN 0x5a

typedef struct {
    DECLSPEC_ALIGN(4096) UCHAR Bytes[KERNEL_STACK_SIZE];
} STACK;

typedef struct {
    DECLSPEC_ALIGN(4096) KIPCR Pcr;
    DECLSPEC_ALIGN(64) KTSS64 Tss;
    DECLSPEC_ALIGN(64) ETHREAD Idle;
} PROCESSOR;

/* Two pinned threads, and four that may run on either processor. */
enum { ON_0, ON_1, EITHER_A, EITHER_B, EITHER_C, EITHER_D, THREADS };

static PROCESSOR processors[SMP_PROCESSORS];
static STACK idleStacks[SMP_PROCESSORS], dpcStacks[SMP_PROCESSORS], threadStacks[THREADS];
static DECLSPEC_ALIGN(64) EPROCESS processes[3]; /* Affinity 1, 2 and 3. */
static DECLSPEC_ALIGN(64) ETHREAD threads[THREADS];
static ULONG contexts[THREADS]; /* Only their addresses matter. */
static PKTHREAD pinned[SMP_PROCESSORS], either[SMP_PROCESSORS][2]; /* By ideal processor. */

static PVOID stack_top(STACK *stack) { return stack->Bytes + sizeof(stack->Bytes); }
static PKPROCESS process_of(ULONG t) { return &processes[t < 2 ? t : 2].Pcb; }

static VOID NTAPI never_system(VOID) { smp_forbidden("a thread's system routine"); }
static VOID NTAPI never_start(PVOID context)
{
    UNREFERENCED_PARAMETER(context);
    smp_forbidden("a thread's start routine");
}

extern UCHAR first_return[] __asm__("KiThreadStartup");
extern UCHAR last_return[] __asm__("KiInvalidSystemThreadStartupExit");

/* ---- Startup ---- */

static VOID describe(ULONG n, SMP_PROCESSOR *cpu)
{
    cpu->Pcr = &processors[n].Pcr;
    cpu->Tss = &processors[n].Tss;
    cpu->IdleThread = &processors[n].Idle;
    cpu->IdleStack = stack_top(&idleStacks[n]);
    cpu->DpcStack = stack_top(&dpcStacks[n]);
}

/* What KiInitializePcr and KiInitSpinLocks leave in one block. */
static VOID check_processor(ULONG n)
{
    PKIPCR pcr = &processors[n].Pcr;
    PKPRCB prcb = &pcr->Prcb;
    const KAFFINITY self = (KAFFINITY)1 << n;

    CHECK((PVOID)pcr->Self == (PVOID)pcr && pcr->CurrentPrcb == prcb);
    CHECK((PVOID)pcr->TssBase == (PVOID)&processors[n].Tss);
    CHECK(prcb->Number == n && prcb->SetMember == self);
    CHECK(prcb->MultiThreadProcessorSet == self && prcb->MultiThreadSetMaster == prcb);
    CHECK(prcb->CurrentThread == &processors[n].Idle.Tcb && prcb->IdleThread == prcb->CurrentThread);
    CHECK(!prcb->NextThread && !prcb->IdleSchedule);
    CHECK(prcb->RspBase == (ULONG_PTR)stack_top(&idleStacks[n]));
    CHECK((PVOID)prcb->DpcStack == stack_top(&dpcStacks[n]));
    CHECK(prcb->MxCsr != 0 && prcb->MxCsr != 0xa5a5a5a5);
    CHECK(pcr->Irql == PASSIVE_LEVEL && !SMP_IRR(pcr));

    CHECK(!prcb->ReadySummary && !prcb->DeferredReadyListHead.Next);
    for (ULONG i = 0; i < MAXIMUM_PRIORITY; ++i)
        CHECK(IsListEmpty(&prcb->DispatcherReadyListHead[i]));
    CHECK(IsListEmpty(&prcb->WaitListHead));
    CHECK(IsListEmpty(&prcb->DpcData[DPC_NORMAL].DpcListHead));
    CHECK(prcb->MaximumDpcQueueDepth && prcb->MaximumDpcQueueDepth == KiMaximumDpcQueueDepth);
    CHECK(prcb->MinimumDpcRate && prcb->MinimumDpcRate == KiMinimumDpcRate);
    CHECK(prcb->AdjustDpcThreshold && prcb->AdjustDpcThreshold == KiAdjustDpcThreshold);
    CHECK(prcb->CallDpc.Number == n + MAXIMUM_PROCESSORS);
    CHECK(prcb->CallDpc.Importance == HighImportance);
    /* One dispatcher lock, reached through a queue entry of each processor's own. */
    CHECK(prcb->LockQueue[LockQueueDispatcherLock].Lock == &KiDispatcherLock);
    CHECK(prcb->ParentNode == KeNodeBlock[0] && KiProcessorBlock[n] == prcb);
}

static ULONG frame_words(PKTHREAD thread, const VOID *value)
{
    ULONG found = 0;
    for (ULONG_PTR *at = thread->KernelStack; at < (ULONG_PTR *)thread->InitialStack; ++at)
        found += *at == (ULONG_PTR)value;
    return found;
}

/* The frame KiInitializeContextThread built lies in this thread's stack and no other. */
static VOID check_stack(PKTHREAD thread, STACK *stack)
{
    const ULONG_PTR bottom = (ULONG_PTR)stack->Bytes, top = (ULONG_PTR)stack_top(stack);
    const ULONG_PTR initial = (ULONG_PTR)thread->InitialStack, kernel = (ULONG_PTR)thread->KernelStack;
    CHECK((ULONG_PTR)thread->StackBase == top && (ULONG_PTR)thread->StackLimit == bottom);
    CHECK(!(initial & 63) && initial < top && top - initial >= KeXStateLength);
    /* KiInitializeContextThread writes these for every frame. */
    const XMM_SAVE_AREA32 *save = (const XMM_SAVE_AREA32 *)thread->StateSaveArea;
    CHECK((ULONG_PTR)save == initial);
    CHECK(save->ControlWord == INITIAL_FPCSR && save->MxCsr == INITIAL_MXCSR);
    CHECK(!(kernel & 7) && kernel > bottom + KERNEL_STACK_SIZE / 2 && kernel < initial);
    CHECK(frame_words(thread, first_return) == 1 && frame_words(thread, last_return) == 1);
    /* The frame is small, and construction writes nothing far below it. */
    for (ULONG i = 0; i < KERNEL_STACK_SIZE / 2; ++i) CHECK(stack->Bytes[i] == PATTERN);
}

static VOID test_startup(VOID)
{
    PKPROCESS idleProcess = &KiInitialProcess.Pcb;
    ULONG_PTR roots[2] = {0};
    SMP_PROCESSOR cpus[SMP_PROCESSORS];

    memset(idleStacks, PATTERN, sizeof(idleStacks));
    memset(dpcStacks, PATTERN, sizeof(dpcStacks));
    memset(threadStacks, PATTERN, sizeof(threadStacks));
    for (ULONG i = 0; i < SMP_PROCESSORS; ++i) {
        /* KiInitializePcr has to clear whatever was there. */
        memset(&processors[i].Pcr, 0xa5, sizeof(processors[i].Pcr));
        describe(i, &cpus[i]);
        smp_initialize_processor(i, &cpus[i]);
    }
    for (ULONG i = 0; i < SMP_PROCESSORS; ++i) check_processor(i); /* The second left the first alone. */
    smp_describe_processors();
    CHECK(KeNumberProcessors == 2 && KeActiveProcessors == 3 && KeNodeBlock[0]->ProcessorMask == 3);

    KeInitializeProcess(idleProcess, 0, 3, roots, FALSE);
    CHECK(idleProcess->Affinity == 3 && !idleProcess->ActiveProcessors);
    CHECK(IsListEmpty(&idleProcess->ThreadListHead));
    for (ULONG i = 0; i < SMP_PROCESSORS; ++i) {
        smp_start_idle_thread(i, &cpus[i], idleProcess);
        CHECK(idleProcess->ActiveProcessors == ((KAFFINITY)2 << i) - 1);
        CHECK(idleProcess->StackCount == i + 1 && smp_locks.Completed == i + 1);
    }

    PLIST_ENTRY entry = idleProcess->ThreadListHead.Flink;
    for (ULONG i = 0; i < SMP_PROCESSORS; ++i, entry = entry->Flink) {
        PKTHREAD idle = &processors[i].Idle.Tcb;
        CHECK(CONTAINING_RECORD(entry, KTHREAD, ThreadListEntry) == idle);
        CHECK(idle->State == Running && idle->NextProcessor == i && idle->IdealProcessor == i);
        CHECK(idle->Affinity == (KAFFINITY)1 << i && idle->ApcState.Process == idleProcess);
        check_stack(idle, &idleStacks[i]);
        CHECK(processors[i].Tss.Rsp0 == (ULONG_PTR)idle->InitialStack);
        CHECK(processors[i].Pcr.Prcb.RspBase == (ULONG_PTR)idle->InitialStack);
        for (ULONG j = 0; j < sizeof(dpcStacks[i].Bytes); ++j) CHECK(dpcStacks[i].Bytes[j] == PATTERN);
    }
    CHECK(entry == &idleProcess->ThreadListHead);
    print("startup: two PCRs, TSSs, idle threads and DPC stacks from the pinned constructors\n");
}

/* Every kind of per-processor state, written through one selection and read by both. */
static VOID test_isolation(VOID)
{
    static const struct { KIRQL Irql; UCHAR Irr; ULONG Dpcs; } state[SMP_PROCESSORS] = {
        { DISPATCH_LEVEL, 1 << APC_LEVEL, 7 },
        { APC_LEVEL, 1 << DISPATCH_LEVEL, 11 },
    };
    for (ULONG i = 0; i < SMP_PROCESSORS; ++i) {
        smp_select(i);
        CHECK(KeGetCurrentPcr() == &processors[i].Pcr && KeGetCurrentPrcb()->Number == i);
        CHECK(KeGetCurrentThread() == &processors[i].Idle.Tcb);
        CHECK(KeGetCurrentPcr()->Irql == PASSIVE_LEVEL && !SMP_IRR(KeGetCurrentPcr()));
        CHECK(!KeGetCurrentPrcb()->DpcData[DPC_NORMAL].DpcCount);
        KeGetCurrentPcr()->Irql = state[i].Irql;
        SMP_IRR(KeGetCurrentPcr()) = state[i].Irr;
        KeGetCurrentPrcb()->DpcData[DPC_NORMAL].DpcCount = state[i].Dpcs;
    }
    for (ULONG i = 0; i < SMP_PROCESSORS; ++i) {
        smp_select(i);
        CHECK(KeGetCurrentPcr()->Irql == state[i].Irql && SMP_IRR(KeGetCurrentPcr()) == state[i].Irr);
        CHECK(KeGetCurrentPrcb()->DpcData[DPC_NORMAL].DpcCount == state[i].Dpcs);
        KeGetCurrentPcr()->Irql = PASSIVE_LEVEL;
        SMP_IRR(KeGetCurrentPcr()) = 0;
        KeGetCurrentPrcb()->DpcData[DPC_NORMAL].DpcCount = 0;
    }
    CHECK(processors[0].Tss.Rsp0 != processors[1].Tss.Rsp0);
    print("isolation: IRQL, IRR, TSS and PRCB state is each processor's own\n");
}

/* ---- Consumers ---- */

static VOID test_threads(VOID)
{
    ULONG_PTR roots[2] = {0};
    const ULONG before = smp_locks.Completed;

    for (ULONG i = 0; i < 3; ++i) {
        PKPROCESS process = &processes[i].Pcb;
        KeInitializeProcess(process, 8, i + 1, roots, FALSE);
        CHECK(process->Affinity == i + 1 && !process->ActiveProcessors);
        CHECK(process->Affinity >> process->ThreadSeed & 1);
    }

    for (ULONG i = 0; i < THREADS; ++i) {
        PKTHREAD thread = &threads[i].Tcb;
        PKPROCESS process = process_of(i);
        const KIRQL irql = (i & 1) ? APC_LEVEL : PASSIVE_LEVEL;
        smp_select(i & 1);
        KeGetCurrentPcr()->Irql = irql;
        KeInitializeThread(process, thread, (PVOID)never_system, (PVOID)never_start, &contexts[i],
                           NULL, NULL, stack_top(&threadStacks[i]));
        CHECK(KeGetCurrentPcr()->Irql == irql); /* Raised for the locks, and restored. */
        KeGetCurrentPcr()->Irql = PASSIVE_LEVEL;

        CHECK(thread->State == Initialized && thread->ApcState.Process == process);
        CHECK(thread->Affinity == process->Affinity && thread->UserAffinity == process->Affinity);
        CHECK(thread->Priority == 8 && thread->BasePriority == 8);
        CHECK(thread->IdealProcessor == process->ThreadSeed);
        CHECK(thread->Affinity >> thread->IdealProcessor & 1);
        CHECK(process->ThreadListHead.Blink == &thread->ThreadListEntry);
        CHECK(thread->SuspendApc.Thread == thread && !thread->SuspendApc.Inserted);
        CHECK(!thread->SuspendSemaphore.Header.SignalState && thread->SuspendSemaphore.Limit == 2);
        check_stack(thread, &threadStacks[i]);
        CHECK(frame_words(thread, never_system) == 1 && frame_words(thread, never_start) == 1);
        CHECK(frame_words(thread, &contexts[i]) == 1);
    }

    CHECK(threads[ON_0].Tcb.IdealProcessor == 0 && threads[ON_1].Tcb.IdealProcessor == 1);
    pinned[0] = &threads[ON_0].Tcb;
    pinned[1] = &threads[ON_1].Tcb;
    /* The seed rotates over the node's processors. */
    ULONG found[SMP_PROCESSORS] = {0};
    for (ULONG t = EITHER_A; t < THREADS; ++t) {
        const ULONG ideal = threads[t].Tcb.IdealProcessor;
        CHECK(found[ideal] < 2);
        either[ideal][found[ideal]++] = &threads[t].Tcb;
    }
    CHECK(processes[0].Pcb.StackCount == 1 && processes[1].Pcb.StackCount == 1);
    CHECK(processes[2].Pcb.StackCount == 4);
    CHECK(processes[2].Pcb.ThreadListHead.Flink == &threads[EITHER_A].Tcb.ThreadListEntry);
    CHECK(smp_locks.Completed == before + THREADS && !smp_locks.Owner && !KiDispatcherLock);
    for (ULONG i = 0; i < 3; ++i) CHECK(!processes[i].Pcb.ProcessLock);
    print("threads: affinity, ideal processors, first frames and balanced locks\n");
}

static VOID test_processor_choice(VOID)
{
    for (UCHAR n = 0; n < SMP_PROCESSORS; ++n) {
        CHECK(KeFindNextRightSetAffinity(n, 1) == 0 && KeFindNextRightSetAffinity(n, 2) == 1);
        CHECK(KeFindNextRightSetAffinity(n, 3) == 1 - n);
        CHECK(KiFindIdealProcessor(1, n) == 0 && KiFindIdealProcessor(2, n) == 1);
        CHECK(KiFindIdealProcessor(3, n) == n);
    }

    CHECK(!KiIdleSummary);
    for (ULONG idle = 0; idle <= 3; ++idle) {
        KiIdleSummary = idle;
        /* The other processor being idle never moves a pinned thread. */
        CHECK(KiSelectNextProcessor(&threads[ON_0].Tcb) == 0);
        CHECK(KiSelectNextProcessor(&threads[ON_1].Tcb) == 1);
        for (ULONG t = EITHER_A; t < THREADS; ++t) {
            const ULONG ideal = threads[t].Tcb.IdealProcessor;
            const ULONG expected = idle == 1 ? 0 : idle == 2 ? 1 : ideal;
            CHECK(KiSelectNextProcessor(&threads[t].Tcb) == expected);
        }
    }
    KiIdleSummary = 0;
    print("choice: a lone idle processor beats the ideal one, and affinity beats both\n");
}

/* ---- Queuing ---- */

static VOID enter(ULONG n)
{
    smp_select(n);
    smp_enter_scheduler();
}

static VOID leave(VOID)
{
    smp_leave_scheduler();
    CHECK(smp_unlocked() && KeGetCurrentIrql() == PASSIVE_LEVEL);
    for (ULONG t = 0; t < THREADS; ++t) CHECK(!threads[t].Tcb.ThreadLock);
}

/* On the current processor's deferred list, which is last in, first out. */
static VOID defer(PKTHREAD thread, SCHAR priority)
{
    thread->Priority = priority;
    KiInsertDeferredReadyList(thread);
    CHECK(thread->State == DeferredReady && thread->DeferredProcessor == KeGetCurrentPrcb()->Number);
}

static VOID queue(PKTHREAD thread, SCHAR priority)
{
    defer(thread, priority);
    smp_process_deferred();
}

static BOOLEAN standby_on(ULONG n, PKTHREAD thread)
{
    return thread->State == Standby && thread->NextProcessor == n && KiProcessorBlock[n]->NextThread == thread;
}

static BOOLEAN ready_on(ULONG n, PKTHREAD thread)
{
    PKPRCB prcb = KiProcessorBlock[n];
    PLIST_ENTRY head = &prcb->DispatcherReadyListHead[(ULONG)thread->Priority];
    ULONG found = 0;
    for (PLIST_ENTRY entry = head->Flink; entry != head; entry = entry->Flink)
        found += entry == &thread->WaitListEntry;
    return thread->State == Ready && thread->NextProcessor == n && found == 1 &&
           (prcb->ReadySummary & (1ul << thread->Priority));
}

/* Between tests: take back every interrupt and thread. Discarding NextThread is the test's
 * own reset; it stands for no NT operation, and in particular not for a switch. */
static VOID withdraw(VOID)
{
    for (ULONG n = 0; n < SMP_PROCESSORS; ++n) {
        PKPRCB prcb = KiProcessorBlock[n];
        smp_select(n);
        smp_drain();
        enter(n);
        while (prcb->ReadySummary) smp_next_thread(prcb)->State = Initialized;
        if (prcb->NextThread) prcb->NextThread->State = Initialized;
        prcb->NextThread = NULL;
        smp_refresh_idle();
        leave();
        CHECK(!SMP_IRR(KeGetCurrentPcr()));
    }
    CHECK(KiIdleSummary == 3 && KiProcessorBlock[0]->IdleSchedule && KiProcessorBlock[1]->IdleSchedule);
}

/* Until the idle threads leave HIGH_PRIORITY nothing can preempt them, so all threads queue. */
static VOID test_selection(VOID)
{
    PKPRCB first = KiProcessorBlock[0], second = KiProcessorBlock[1];
    const ULONG sent = smp_ipi.Count;

    enter(0);
    queue(pinned[0], 10);
    queue(either[1][0], 12);
    defer(either[1][1], 8);
    defer(pinned[1], 8); /* Deferred last, so queued first. */
    smp_process_deferred();
    CHECK(ready_on(0, pinned[0]) && ready_on(1, pinned[1]));
    CHECK(ready_on(1, either[1][0]) && ready_on(1, either[1][1]));
    CHECK(first->ReadySummary == 1ul << 10 && second->ReadySummary == (1ul << 12 | 1ul << 8));
    CHECK(!first->NextThread && !second->NextThread && !KiIdleSummary && smp_ipi.Count == sent);
    leave();

    /* Highest priority first, then in order of arrival. */
    enter(1);
    CHECK(smp_next_thread(second) == either[1][0] && second->ReadySummary == 1ul << 8);
    CHECK(smp_next_thread(second) == pinned[1] && second->ReadySummary == 1ul << 8);
    CHECK(smp_next_thread(second) == either[1][1] && !second->ReadySummary);
    CHECK(IsListEmpty(&second->DispatcherReadyListHead[12]) && IsListEmpty(&second->DispatcherReadyListHead[8]));
    leave();

    CHECK(first->ReadySummary == 1ul << 10); /* None of it touched the first one's queue. */
    enter(0);
    CHECK(smp_next_thread(first) == pinned[0] && !first->ReadySummary && !KiIdleSummary);
    leave();
    print("selection: real ready queues, by affinity, ideal processor, priority and arrival\n");
}

static VOID test_idle(VOID)
{
    for (ULONG n = 0; n < SMP_PROCESSORS; ++n) {
        enter(n);
        smp_enter_idle();
        leave();
        CHECK(KiIdleSummary == ((ULONG)2 << n) - 1 && KiProcessorBlock[n]->IdleSchedule);
    }
    for (ULONG n = 0; n < SMP_PROCESSORS; ++n) CHECK(!KiIdleSchedule(KiProcessorBlock[n]));
    print("note: upstream KiIdleSchedule is unimplemented and returns no thread\n");
    print("idle: each processor becomes idle for itself, once its idle thread's priority drops\n");
}

static VOID test_stale_idle(VOID)
{
    PKPRCB first = KiProcessorBlock[0], second = KiProcessorBlock[1];
    PKTHREAD peer = either[1][0], other = either[1][1];
    ULONG sent = smp_ipi.Count;

    /* The defect: NT alone reserves processor 1, and still calls it idle. */
    enter(0);
    defer(pinned[1], 8);
    KiProcessDeferredReadyList(first);
    CHECK(standby_on(1, pinned[1]) && smp_ipi.Count == ++sent);
    CHECK(KiIdleSummary == 3 && second->IdleSchedule);
    CHECK(KiSelectNextProcessor(peer) == 1);
    print("note: upstream leaves a reserved processor idle, and sends it the next thread as well\n");

    /* The repair: the peer gets the processor that is still idle, though not its ideal. */
    smp_refresh_idle();
    CHECK(KiIdleSummary == 1 && first->IdleSchedule && !second->IdleSchedule);
    CHECK(KiSelectNextProcessor(peer) == 0);
    queue(peer, 8);
    CHECK(standby_on(0, peer) && standby_on(1, pinned[1]) && !KiIdleSummary && smp_ipi.Count == sent);

    /* A displaced thread with nowhere else to go returns to its own ready queue. */
    queue(other, 9);
    CHECK(standby_on(1, other) && ready_on(1, pinned[1]) && standby_on(0, peer));
    CHECK(second->ReadySummary == 1ul << 8 && !first->ReadySummary && !KiIdleSummary);

    /* The reservation is apart from the ready queue, and outlives an empty one. */
    CHECK(smp_next_thread(second) == pinned[1] && standby_on(1, other));
    CHECK(smp_next_thread(second) == &processors[1].Idle.Tcb && standby_on(1, other));
    CHECK(!KiIdleSummary && !second->IdleSchedule && smp_ipi.Count == sent);
    leave();
    withdraw();

    /* The recursive choice is fresh too: the displaced thread moves to the idle processor. */
    enter(0);
    queue(peer, 8);
    CHECK(standby_on(1, peer) && KiIdleSummary == 1 && smp_ipi.Count == ++sent);
    queue(pinned[1], 9);
    CHECK(standby_on(1, pinned[1]) && standby_on(0, peer) && !KiIdleSummary);
    CHECK(!first->ReadySummary && !second->ReadySummary && smp_ipi.Count == sent);
    leave();
    withdraw();
    print("repair: threads, displaced ones included, go to processors that are really idle\n");
}

static VOID test_affinity(VOID)
{
    PKPRCB first = KiProcessorBlock[0], second = KiProcessorBlock[1];
    PKTHREAD thread = either[0][0];

    CHECK(thread->ApcState.Process->Affinity == 3); /* So every mask below is valid. */
    enter(0);
    queue(pinned[0], 10);
    queue(pinned[1], 10);
    queue(thread, 8);
    CHECK(standby_on(0, pinned[0]) && standby_on(1, pinned[1]) && ready_on(0, thread));

    CHECK(KiSetAffinityThread(thread, 1) == 3);
    smp_process_deferred();
    CHECK(thread->Affinity == 1 && thread->UserAffinity == 1);
    CHECK(ready_on(0, thread) && !second->ReadySummary);

    CHECK(KiSetAffinityThread(thread, 2) == 1);
    smp_process_deferred();
    CHECK(thread->Affinity == 2 && thread->UserAffinity == 2);
    CHECK(ready_on(1, thread) && !first->ReadySummary);
    CHECK(standby_on(0, pinned[0]) && standby_on(1, pinned[1]));
    leave();
    withdraw();

    /* An idle processor outside the mask is not eligible. */
    enter(0);
    queue(pinned[1], 10);
    CHECK(KiIdleSummary == 1 && KiSelectNextProcessor(thread) == 1);
    queue(thread, 8);
    CHECK(ready_on(1, thread) && !first->NextThread && !first->ReadySummary && KiIdleSummary == 1);
    leave();
    withdraw();

    enter(0);
    CHECK(KiSetAffinityThread(thread, 3) == 2 && thread->Affinity == 3 && thread->UserAffinity == 3);
    smp_process_deferred();
    leave();
    print("affinity: a ready thread follows its mask, and never to an ineligible processor\n");
}

/* ---- Interrupts ---- */

#define APC_BIT (1u << APC_LEVEL)
#define DPC_BIT (1u << DISPATCH_LEVEL)

/* Drain the current processor, and expect these levels, in this order. */
static VOID check_drain(ULONG count, KIRQL level0, KIRQL level1)
{
    const KIRQL levels[2] = { level0, level1 };
    smp_drain();
    CHECK(smp_delivered.Count == count && !smp_delivered.Arrival);
    for (ULONG i = 0; i < count; ++i) {
        CHECK(smp_delivered.Log[i].Processor == KeGetCurrentProcessorNumber());
        CHECK(smp_delivered.Log[i].Level == levels[i]);
    }
}

static VOID send(ULONG sender, ULONG request)
{
    const KAFFINITY target = KiProcessorBlock[1 - sender]->SetMember;
    const ULONG sent = smp_ipi.Count;
    smp_select(sender);
    KiIpiSend(target, request);
    CHECK(smp_ipi.Count == sent + 1 && smp_ipi.Sender == &processors[sender].Pcr);
    CHECK(smp_ipi.Targets == target);
    CHECK(smp_ipi.Level == (request == IPI_APC ? APC_LEVEL : DISPATCH_LEVEL));
}

static VOID test_delivery(ULONG sender)
{
    const ULONG target = 1 - sender;
    PKIPCR from = &processors[sender].Pcr, to = &processors[target].Pcr;
    const ULONG sent = smp_ipi.Count;

    /* A thread queued remotely: pending there, and only there, until the target drains. */
    enter(sender);
    queue(pinned[target], 8);
    CHECK(smp_ipi.Count == sent + 1 && smp_ipi.Sender == from && smp_ipi.Level == DISPATCH_LEVEL);
    leave();
    CHECK(standby_on(target, pinned[target]) && SMP_IRR(to) == DPC_BIT && !SMP_IRR(from));
    check_drain(0, 0, 0);
    CHECK(SMP_IRR(to) == DPC_BIT);
    smp_select(target);
    check_drain(1, DISPATCH_LEVEL, 0);
    CHECK(!SMP_IRR(to) && standby_on(target, pinned[target]));
    CHECK(to->Prcb.CurrentThread == to->Prcb.IdleThread);
    withdraw();

    /* Repeated requests coalesce, and the DPC goes first. */
    send(sender, IPI_APC);
    send(sender, IPI_DPC);
    send(sender, IPI_DPC);
    send(sender, IPI_APC);
    CHECK(SMP_IRR(to) == (APC_BIT | DPC_BIT) && !SMP_IRR(from));
    smp_select(target);
    check_drain(2, DISPATCH_LEVEL, APC_LEVEL);
    check_drain(0, 0, 0);

    /* The interrupt mask holds back both, and so does DISPATCH_LEVEL. APC_LEVEL: one. */
    send(sender, IPI_APC);
    send(sender, IPI_DPC);
    smp_select(target);
    SMP_MASKED(to) = 1;
    check_drain(0, 0, 0);
    SMP_MASKED(to) = 0;
    to->Irql = DISPATCH_LEVEL;
    check_drain(0, 0, 0);
    CHECK(SMP_IRR(to) == (APC_BIT | DPC_BIT));
    to->Irql = APC_LEVEL;
    check_drain(1, DISPATCH_LEVEL, 0);
    CHECK(SMP_IRR(to) == APC_BIT);
    to->Irql = PASSIVE_LEVEL;
    check_drain(1, APC_LEVEL, 0);

    /* One that arrives while a handler runs is taken after it, even at the same level. */
    static const KIRQL levels[] = { APC_LEVEL, DISPATCH_LEVEL };
    for (ULONG i = 0; i < 4; ++i) {
        const KIRQL running = levels[i & 1], arriving = levels[i >> 1];
        send(sender, running == APC_LEVEL ? IPI_APC : IPI_DPC);
        smp_select(target);
        smp_delivered.Arrival = arriving;
        check_drain(2, running, arriving);
    }
    CHECK(!SMP_IRR(to) && !SMP_MASKED(to) && !SMP_IRR(from) && !SMP_MASKED(from));
}

static VOID test_ipi(VOID)
{
    static const ULONG levels[] = {
        PASSIVE_LEVEL, DISPATCH_LEVEL + 1, SYNCH_LEVEL, HIGH_LEVEL, 32 + DISPATCH_LEVEL,
    };
    for (ULONG sender = 0; sender < SMP_PROCESSORS; ++sender) test_delivery(sender);

    /* Refused whole: no target, the sender, an absent processor, or another level. */
    for (ULONG sender = 0; sender < SMP_PROCESSORS; ++sender) {
        PKIPCR from = &processors[sender].Pcr;
        const KAFFINITY self = from->Prcb.SetMember, remote = 3 & ~self;
        const KAFFINITY masks[] = { 0, self, 3, 4, remote | 4, ~(KAFFINITY)0 };
        for (ULONG i = 0; i < RTL_NUMBER_OF(masks); ++i)
            CHECK(!smp_latch(from, masks[i], APC_LEVEL) && !smp_latch(from, masks[i], DISPATCH_LEVEL));
        for (ULONG i = 0; i < RTL_NUMBER_OF(levels); ++i) CHECK(!smp_latch(from, remote, levels[i]));
        for (ULONG n = 0; n < SMP_PROCESSORS; ++n) CHECK(!SMP_IRR(&processors[n].Pcr));
    }
    print("ipi: pending on the target alone, coalesced, and taken there by the engine's drain\n");
    print("note: delivery stops at the entries of KiDpcInterruptHandler and KiDeliverApc\n");
    print("note: no generic rendezvous: KeIpiGenericCall is unimplemented upstream and not run\n");
}

/* ---- Eligibility ---- */

static DECLSPEC_ALIGN(64) EPROCESS pairProcess;
static DECLSPEC_ALIGN(64) ETHREAD pairThreads[SMP_PROCESSORS];
static STACK pairStacks[SMP_PROCESSORS];
static CONTEXT pairContexts[SMP_PROCESSORS];
static DECLSPEC_ALIGN(4096) UCHAR pairTebs[SMP_PROCESSORS][4096], userStacks[SMP_PROCESSORS][4096];

/* Change one thing, expect a refusal, and put it back. __typeof__ rejects bit-fields. */
#define VETO_AS(type, field, value) \
    do { \
        type saved = (field); \
        (field) = (value); \
        CHECK(!smp_pair_eligible(pair)); \
        (field) = saved; \
        CHECK(smp_pair_eligible(pair)); \
    } while (0)
#define VETO(field, value) VETO_AS(__typeof__(field), field, value)
#define VETO_FLAG(field) VETO_AS(ULONG, field, 1)

/* Two user threads of one process, each made Running on its own processor by pinned code. */
static VOID start_pair(SMP_PAIR *pair)
{
    PKPROCESS idle = &KiInitialProcess.Pcb, process = &pairProcess.Pcb;
    ULONG_PTR roots[2] = { 0x1000, 0x2000 }; /* Compared, never loaded. */
    const ULONG sent = smp_ipi.Count;

    withdraw();
    KeInitializeProcess(process, 8, 3, roots, FALSE);
    CHECK(idle->ActiveProcessors == 3 && process->Affinity == 3 && !process->ActiveProcessors);
    for (ULONG n = 0; n < SMP_PROCESSORS; ++n) {
        PKTHREAD thread = &pairThreads[n].Tcb;
        CONTEXT *context = &pairContexts[n];
        context->ContextFlags = CONTEXT_CONTROL;
        context->SegCs = KGDT64_R3_CODE | 3;
        context->SegSs = KGDT64_R3_DATA | 3;
        context->EFlags = 0x200;
        context->Rip = (ULONG_PTR)never_start;
        context->Rsp = (ULONG_PTR)userStacks[n] + sizeof(userStacks[n]);
        smp_select(n);
        KeInitializeThread(process, thread, (PVOID)never_system, (PVOID)never_start, context,
                           context, pairTebs[n], stack_top(&pairStacks[n]));
        pairThreads[n].ThreadsProcess = &pairProcess;
        CHECK(thread->State == Initialized && thread->PreviousMode == UserMode && !thread->NpxState);
        CHECK(thread->Teb == (PVOID)pairTebs[n]);
        /* The user frame, with room below the context's stack for a return address and home area. */
        const KUINIT_FRAME *frame = (const KUINIT_FRAME *)thread->KernelStack;
        CHECK(frame->TrapFrame.Rip == context->Rip);
        CHECK(frame->TrapFrame.Rsp == context->Rsp - 5 * sizeof(PVOID));
        CHECK(frame->TrapFrame.SegCs == (KGDT64_R3_CODE | 3));
        CHECK(frame->TrapFrame.PreviousMode == UserMode);

        enter(n);
        CHECK(KiSetAffinityThread(thread, (KAFFINITY)1 << n) == 3);
        queue(thread, 8);
        CHECK(standby_on(n, thread));
        leave();
    }
    CHECK(smp_ipi.Count == sent); /* Each processor queued its own. */

    for (ULONG n = 0; n < SMP_PROCESSORS; ++n) {
        const KAFFINITY self = (KAFFINITY)1 << n;
        smp_select(n);
        smp_run_standby();
        CHECK(pairThreads[n].Tcb.State == Running && KeGetCurrentThread() == &pairThreads[n].Tcb);
        /* The defect: the switch is complete, and the old process still has the processor. */
        CHECK((idle->ActiveProcessors & self) && !(process->ActiveProcessors & self));
        /* A precondition that the test sets. NT would lower IRQL on its way out. */
        KeGetCurrentPcr()->Irql = PASSIVE_LEVEL;
        /* For the second thread, only the missing membership now stands in the way. */
        CHECK(!smp_pair_prepare(pair, &pairProcess, &pairThreads[0], &pairThreads[1]));
        smp_transfer_membership(idle, process);
        CHECK(idle->ActiveProcessors == (n ? 0 : 2) && process->ActiveProcessors == (n ? 3 : 1));
    }
    CHECK(smp_pair_prepare(pair, &pairProcess, &pairThreads[0], &pairThreads[1]));
    print("running: two user threads of one process, by the pinned idle loop and switch resume\n");
    print("note: the pinned switch leaves ActiveProcessors stale; the test transfers membership\n");
}

static VOID test_member_vetoes(const SMP_PAIR *pair, ULONG n)
{
    PKIPCR pcr = &processors[n].Pcr;
    PKPRCB prcb = &pcr->Prcb;
    PETHREAD owner = &pairThreads[n];
    PKTHREAD thread = &owner->Tcb;
    PKPROCESS process = &pairProcess.Pcb;
    const KAFFINITY other = 3 & ~prcb->SetMember;
    KAPC apc;

    /* Identity, process and processor. */
    VETO(prcb->CurrentThread, prcb->IdleThread);
    VETO(thread->State, Standby);
    VETO(thread->NextProcessor, 1 - n);
    VETO(thread->SwapBusy, TRUE);
    VETO(thread->Preempted, TRUE);
    VETO(thread->ContextSwitches, thread->ContextSwitches + 1);
    VETO(owner->ThreadsProcess, &processes[2]);
    VETO(thread->ApcState.Process, &processes[2].Pcb);
    VETO(thread->Process, NULL);
    VETO(thread->ApcStateIndex, AttachedApcEnvironment);
    VETO(process->ActiveProcessors, other);
    VETO(process->Affinity, other);
    VETO(thread->Affinity, other);
    VETO(thread->UserAffinity, other);
    VETO_FLAG(thread->SystemAffinityActive);
    VETO(pcr->TssBase->Rsp0, (ULONG_PTR)prcb->IdleThread->InitialStack);
    VETO(prcb->RspBase, (ULONG_PTR)prcb->IdleThread->InitialStack);
    VETO(pcr->NtTib.Self, (PVOID)pairTebs[1 - n]);

    /* Work for the processor. */
    VETO(pcr->Irql, APC_LEVEL);
    VETO(SMP_MASKED(pcr), 1);
    VETO(prcb->DeferredReadyListHead.Next, (PVOID)thread);
    VETO(prcb->ReadySummary, 1ul << (thread->Priority + 1));
    VETO(prcb->QuantumEnd, TRUE);
    VETO(prcb->TimerRequest, 1);
    VETO(prcb->DpcRoutineActive, TRUE);
    VETO(prcb->DpcThreadActive, TRUE);
    VETO(prcb->DpcInterruptRequested, TRUE);
    VETO(prcb->DpcThreadRequested, TRUE);
    for (ULONG i = 0; i < 2; ++i) VETO(prcb->DpcData[i].DpcQueueDepth, 1);

    /* Locks, APCs and the thread's own life. */
    VETO(prcb->PrcbLock, 1);
    VETO(thread->ThreadLock, 1);
    VETO(thread->ApcQueueLock, 1);
    VETO(thread->CombinedApcDisable, 1);
    VETO(thread->ApcState.KernelApcInProgress, TRUE);
    VETO(thread->ApcState.KernelApcPending, TRUE);
    VETO(thread->ApcState.UserApcPending, TRUE);
    VETO_FLAG(thread->SuspendCount);
    VETO_FLAG(thread->FreezeCount);
    VETO(thread->PreviousMode, KernelMode);
    VETO(thread->TrapFrame, (PVOID)thread);
    VETO(thread->CallbackStack, (PVOID)thread);
    VETO_FLAG(owner->Terminated);
    VETO_FLAG(owner->DeadThread);
    VETO_FLAG(owner->SystemThread);

    /* Real APCs, queued without their pending flags. */
    KeInitializeApc(&apc, thread, OriginalApcEnvironment, (PVOID)never_system, NULL,
                    (PVOID)never_start, UserMode, NULL);
    PKAPC const apcs[] = { &thread->SuspendApc, &apc };
    for (ULONG mode = KernelMode; mode <= UserMode; ++mode) {
        CHECK(apcs[mode]->Thread == thread);
        InsertTailList(&thread->ApcState.ApcListHead[mode], &apcs[mode]->ApcListEntry);
        CHECK(!thread->ApcState.KernelApcPending && !thread->ApcState.UserApcPending);
        CHECK(!smp_pair_eligible(pair));
        RemoveEntryList(&apcs[mode]->ApcListEntry);
        CHECK(smp_pair_eligible(pair));
    }

    /* A real preemption. KiDeferredReadyThread also marks the running thread Preempted. The
     * test's own reset, as in withdraw, discards the reservation and that mark together. */
    enter(n);
    CHECK(!smp_pair_eligible(pair)); /* The dispatcher lock is held. */
    queue(pinned[n], 12);
    leave();
    CHECK(standby_on(n, pinned[n]) && thread->Preempted && !smp_pair_eligible(pair));
    enter(n);
    prcb->NextThread->State = Initialized;
    prcb->NextThread = NULL;
    thread->Preempted = FALSE;
    smp_refresh_idle();
    leave();
    CHECK(smp_pair_eligible(pair));

    /* A real interrupt from the other processor: masked, then pending, then taken. */
    SMP_MASKED(pcr) = 1;
    send(1 - n, IPI_DPC);
    smp_select(n);
    check_drain(0, 0, 0);
    CHECK(SMP_IRR(pcr) == DPC_BIT && !smp_pair_eligible(pair));
    SMP_MASKED(pcr) = 0;
    CHECK(!smp_pair_eligible(pair));
    check_drain(1, DISPATCH_LEVEL, 0);
    CHECK(smp_pair_eligible(pair));

    /* One thread cannot stand for both. */
    SMP_PAIR twice = *pair;
    twice.Thread[1 - n] = twice.Thread[n];
    twice.Switches[1 - n] = twice.Switches[n];
    CHECK(!smp_pair_eligible(&twice));
}

static VOID test_eligibility(VOID)
{
    SMP_PAIR prepared, *pair = &prepared;
    PKTHREAD thread = &pairThreads[1].Tcb;

    start_pair(pair);
    for (ULONG n = 0; n < SMP_PROCESSORS; ++n) test_member_vetoes(pair, n);
    VETO(KiDispatcherLock, 1);
    VETO(pairProcess.Pcb.ProcessLock, 1);
    VETO_FLAG(pairProcess.ProcessExiting);
    VETO_FLAG(pairProcess.ProcessDelete);

    /* Cancelled between the first check and the commit, with nothing else changed. */
    CHECK(smp_pair_eligible(pair));
    pair->Cancelled = TRUE;
    CHECK(!smp_pair_eligible(pair));
    CHECK(smp_pair_prepare(pair, &pairProcess, &pairThreads[0], &pairThreads[1]));
    print("eligibility: each unsafe state on either processor, or a cancellation, is a veto\n");

    /* Last, as it leaves a switch that cannot be finished here: processor 0 takes the
     * running thread's processor away. A lower-priority ready thread alone is no veto. */
    enter(1);
    queue(pinned[1], 6);
    leave();
    CHECK(ready_on(1, pinned[1]) && smp_pair_eligible(pair));
    const ULONG sent = smp_ipi.Count;
    enter(0);
    CHECK(KiSetAffinityThread(thread, 1) == 2);
    smp_process_deferred();
    leave();
    CHECK(thread->Affinity == 1 && thread->State == Running);
    CHECK(KiProcessorBlock[1]->CurrentThread == thread && standby_on(1, pinned[1]));
    CHECK(smp_ipi.Count == sent + 1 && smp_ipi.Sender == &processors[0].Pcr);
    CHECK(smp_ipi.Targets == 2 && smp_ipi.Level == DISPATCH_LEVEL);
    CHECK(SMP_IRR(&processors[1].Pcr) == DPC_BIT && !SMP_IRR(&processors[0].Pcr));
    CHECK(!smp_pair_eligible(pair));
    /* Taking the interrupt is not enough: the replacement still has to be switched to. */
    smp_select(1);
    check_drain(1, DISPATCH_LEVEL, 0);
    CHECK(!smp_pair_eligible(pair));
    print("eligibility: a remote affinity change interrupts its target alone, and is a veto\n");
    print("note: scheduler state only; no stack, root or TLS switch, user entry, job or gate\n");
}

DECLSPEC_NORETURN VOID NTAPI SmpPcrEntry(VOID)
{
    test_startup();
    test_isolation();
    test_threads();
    test_processor_choice();
    test_selection();
    test_idle();
    test_stale_idle();
    test_affinity();
    test_ipi();
    test_eligibility();
    CHECK(smp_unlocked());
    print("note: one host thread played both processors; no NT thread's code ran\n");
    print("PASS: pinned NT scheduler startup, queuing, interrupts and pair eligibility on two processor blocks\n");
    ExitProcess(0);
}
