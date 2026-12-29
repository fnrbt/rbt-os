/* Hosted test of two processor blocks over the pinned NT scheduler: startup, and the
 * functions that consume what startup leaves. Built and run by smp_pcr_test.sh, under a
 * private 64-bit Wine. smp_pcr.inc says what is real and what is replaced.
 *
 * It creates NT threads but never runs one, and has a single host thread throughout. */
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

/* Two pinned threads, and two that may run on either processor. */
enum { ON_0, ON_1, EITHER_A, EITHER_B, THREADS };

static PROCESSOR processors[SMP_PROCESSORS];
static STACK idleStacks[SMP_PROCESSORS], dpcStacks[SMP_PROCESSORS], threadStacks[THREADS];
static DECLSPEC_ALIGN(64) EPROCESS processes[3]; /* Affinity 1, 2 and 3. */
static DECLSPEC_ALIGN(64) ETHREAD threads[THREADS];
static ULONG contexts[THREADS]; /* Only their addresses matter. */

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
    /* The seed rotates over the node's processors. */
    CHECK(threads[EITHER_A].Tcb.IdealProcessor != threads[EITHER_B].Tcb.IdealProcessor);
    CHECK(processes[0].Pcb.StackCount == 1 && processes[1].Pcb.StackCount == 1);
    CHECK(processes[2].Pcb.StackCount == 2);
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
        for (ULONG t = EITHER_A; t <= EITHER_B; ++t) {
            const ULONG ideal = threads[t].Tcb.IdealProcessor;
            const ULONG expected = idle == 1 ? 0 : idle == 2 ? 1 : ideal;
            CHECK(KiSelectNextProcessor(&threads[t].Tcb) == expected);
        }
    }
    KiIdleSummary = 0;
    print("choice: a lone idle processor beats the ideal one, and affinity beats both\n");
}

/* The test's own insertion, on the processor NT chose. Real queuing is the next phase. */
static VOID arrange_ready(ULONG t, SCHAR priority, ULONG expected)
{
    PKTHREAD thread = &threads[t].Tcb;
    const ULONG target = KiSelectNextProcessor(thread);
    CHECK(target == expected);
    PKPRCB prcb = KiProcessorBlock[target];
    thread->NextProcessor = (UCHAR)target;
    thread->Priority = priority;
    thread->State = Ready;
    InsertTailList(&prcb->DispatcherReadyListHead[(ULONG)priority], &thread->WaitListEntry);
    prcb->ReadySummary |= 1ul << priority;
}

static VOID test_selection(VOID)
{
    PKPRCB first = KiProcessorBlock[0], second = KiProcessorBlock[1];

    /* Nothing is ready: only the processor that looked becomes idle. */
    smp_select(1);
    CHECK(KiSelectNextThread(KeGetCurrentPrcb()) == &processors[1].Idle.Tcb);
    CHECK(KiIdleSummary == 2 && second->IdleSchedule && !first->IdleSchedule);

    /* That draws both unpinned threads to it, and not the one pinned elsewhere. */
    arrange_ready(ON_0, 10, 0);
    arrange_ready(ON_1, 8, 1);
    arrange_ready(EITHER_A, 12, 1);
    arrange_ready(EITHER_B, 8, 1);
    CHECK(first->ReadySummary == 1ul << 10 && second->ReadySummary == (1ul << 12 | 1ul << 8));

    /* Highest priority first, then in order of arrival. */
    CHECK(KiSelectNextThread(second) == &threads[EITHER_A].Tcb && second->ReadySummary == 1ul << 8);
    CHECK(IsListEmpty(&second->DispatcherReadyListHead[12]));
    CHECK(KiIdleSummary == 2 && second->IdleSchedule);
    print("note: upstream leaves KiIdleSummary and IdleSchedule stale once a thread is selected\n");
    CHECK(KiSelectNextThread(second) == &threads[ON_1].Tcb && second->ReadySummary == 1ul << 8);
    CHECK(KiSelectNextThread(second) == &threads[EITHER_B].Tcb && !second->ReadySummary);
    CHECK(IsListEmpty(&second->DispatcherReadyListHead[8]));
    CHECK(KiSelectNextThread(second) == &processors[1].Idle.Tcb);

    /* None of it touched the first processor's queue. */
    CHECK(first->ReadySummary == 1ul << 10 && !first->IdleSchedule && KiIdleSummary == 2);
    smp_select(0);
    CHECK(KiSelectNextThread(KeGetCurrentPrcb()) == &threads[ON_0].Tcb && !first->ReadySummary);
    CHECK(KiIdleSummary == 2);
    CHECK(KiSelectNextThread(KeGetCurrentPrcb()) == &processors[0].Idle.Tcb);
    CHECK(KiIdleSummary == 3 && first->IdleSchedule);

    CHECK(!KiIdleSchedule(first) && !KiIdleSchedule(second));
    print("note: upstream KiIdleSchedule is unimplemented and returns no thread\n");
    print("selection: each processor consumes its own queue by priority and arrival, then idles\n");
}

static VOID test_ipi(VOID)
{
    static const struct { ULONG Request; KIRQL Level; } requests[] = {
        { IPI_APC, APC_LEVEL }, { IPI_DPC, DISPATCH_LEVEL },
    };
    ULONG sent = 0;
    for (ULONG sender = 0; sender < SMP_PROCESSORS; ++sender) {
        const KAFFINITY target = KiProcessorBlock[1 - sender]->SetMember;
        for (ULONG i = 0; i < RTL_NUMBER_OF(requests); ++i) {
            smp_select(sender);
            KiIpiSend(target, requests[i].Request);
            CHECK(smp_ipi.Count == ++sent && smp_ipi.Sender == &processors[sender].Pcr);
            CHECK(smp_ipi.Targets == target && smp_ipi.Level == requests[i].Level);
            /* Observed at the HAL, and pending nowhere. */
            for (ULONG n = 0; n < SMP_PROCESSORS; ++n)
                CHECK(!SMP_IRR(&processors[n].Pcr) && processors[n].Pcr.Irql == PASSIVE_LEVEL);
        }
    }
    print("ipi: KiIpiSend names the remote processor and the level; nothing is delivered\n");
    print("note: no generic rendezvous: KeIpiGenericCall is unimplemented upstream and not run\n");
}

DECLSPEC_NORETURN VOID NTAPI SmpPcrEntry(VOID)
{
    test_startup();
    test_isolation();
    test_threads();
    test_processor_choice();
    test_selection();
    test_ipi();
    CHECK(!smp_locks.Owner && !KiDispatcherLock);
    print("note: one host thread played both processors; no NT thread ran\n");
    print("PASS: pinned NT scheduler startup and consumers on two processor blocks\n");
    ExitProcess(0);
}
