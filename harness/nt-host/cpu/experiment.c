#include <ntoskrnl.h>

#define SYSV __attribute__((sysv_abi))
typedef VOID (NTAPI *FiberEntry)(PVOID);
extern SYSV DECLSPEC_NORETURN void HostAbort(const char *, unsigned);
extern SYSV DECLSPEC_NORETURN void HostFinish(const char *);
extern SYSV void HostInstallPcr(void *);
extern SYSV void HostStack(void **, void **);
extern SYSV void *HostCreateFiber(FiberEntry, void *, void **, void **);
extern SYSV void HostSwitchFiber(void *, void *);
extern SYSV ULONGLONG HostClock(int);
extern SYSV void HostSleepUntil(ULONGLONG);
extern SYSV ULONG HostNestedCall(void *, ULONG, ULONG);

#define CHECK(condition) do { if (!(condition)) HostAbort(#condition, __LINE__); } while (0)

typedef struct {
    KTHREAD kernel;
    void *fiber;
    FiberEntry entry;
    void *client;
} HostThread;

static KIPCR pcr;
static KTSS64 tss;
static EPROCESS process;
static HostThread idle, controller, low, first, second, promoted;
static KEVENT gate, done, park;
static TEB teb;
static KTRAP_FRAME start_trap;
static BOOLEAN interrupts_enabled = TRUE;
static unsigned steps;
static unsigned switches, idle_wakes;
static BOOLEAN dispatch_requested;

PKPRCB KiProcessorBlock[] = { &pcr.Prcb };
CCHAR KeNumberProcessors = 1;
ULONG PsPrioritySeparation;
ULONG KeTimeAdjustment;
LONG KiTickOffset;
ULONG64 MmUserProbeAddress = 0x80000000ULL;
PVOID KeUserCallbackDispatcher;
static NTSTATUS NTAPI UnsupportedGdiBatch(VOID)
{
    HostAbort("GDI batching outside hosted fixture", 0);
}

PGDI_BATCHFLUSH_ROUTINE KeGdiFlushUserBatch = UnsupportedGdiBatch;

unsigned long long HostReadCr8(void) { return pcr.Irql; }
void HostWriteCr8(unsigned long long irql) { pcr.Irql = (UCHAR)irql; }
void HostDisableInterrupts(void) { interrupts_enabled = FALSE; }
void HostEnableInterrupts(void) { interrupts_enabled = TRUE; }
ULONGLONG HostInterruptTime(void) { return HostClock(0); }
void HostSystemTime(PLARGE_INTEGER now) { now->QuadPart = HostClock(1) + 116444736000000000ULL; }
void HostTickCount(PLARGE_INTEGER count) { count->QuadPart = HostInterruptTime() / KeMaximumIncrement; }

static VOID FASTCALL RequestDispatch(KIRQL level)
{
    CHECK(level == DISPATCH_LEVEL);
    dispatch_requested = TRUE;
}

static VOID FASTCALL ClearDispatch(KIRQL level)
{
    CHECK(level == DISPATCH_LEVEL);
    dispatch_requested = FALSE;
}

/* NTHALAPI imports in the upstream objects point to these HAL boundaries. */
VOID (FASTCALL *__imp_HalRequestSoftwareInterrupt)(KIRQL) = RequestDispatch;
VOID (FASTCALL *__imp_HalClearSoftwareInterrupt)(KIRQL) = ClearDispatch;

/* The UP idle path calls this in place of the HAL's halt/clock interrupt. The
 * host only arms a deadline; ReactOS removes, signals, and dispatches timers. */
static VOID FASTCALL IdleUntilClock(PPROCESSOR_POWER_STATE state)
{
    ULONGLONG deadline = ~(ULONGLONG)0;
    LARGE_INTEGER ticks;
    UNREFERENCED_PARAMETER(state);
    CHECK(!interrupts_enabled && !pcr.Prcb.NextThread);
    CHECK(!dispatch_requested && pcr.Prcb.CurrentThread == &idle.kernel);
    for (ULONG i = 0; i < TIMER_TABLE_SIZE; ++i)
    {
        PKTIMER_TABLE_ENTRY entry = &KiTimerTableListHead[i];
        if (!IsListEmpty(&entry->Entry) && entry->Time.QuadPart < deadline)
            deadline = entry->Time.QuadPart;
    }
    CHECK(deadline != ~(ULONGLONG)0);
    HostEnableInterrupts();
    HostSleepUntil(deadline);
    HostTickCount(&ticks);
    KiWriteSystemTime(&KeTickCount, ticks);
    pcr.Prcb.TimerHand = (ULONG)(deadline / KeMaximumIncrement);
    pcr.Prcb.TimerRequest = TRUE;
    ++idle_wakes;
}

static VOID SetActiveStack(PKTHREAD thread)
{
    pcr.Prcb.RspBase = tss.Rsp0 = (ULONG_PTR)thread->InitialStack;
}

BOOLEAN FASTCALL KiSwapContext(KIRQL wait_irql, PKTHREAD previous)
{
    PKTHREAD next = KeGetCurrentThread();
    KIRQL irql = KeGetCurrentIrql();
    BOOLEAN enabled = interrupts_enabled;
    UNREFERENCED_PARAMETER(wait_irql);
    CHECK(next != previous && next->State == Running);
    CHECK(!next->ApcState.KernelApcPending);
    SetActiveStack(next);
    ++switches;
    HostSwitchFiber(CONTAINING_RECORD(previous, HostThread, kernel)->fiber,
                    CONTAINING_RECORD(next, HostThread, kernel)->fiber);
    CHECK(KeGetCurrentThread() == previous);
    CHECK(pcr.Prcb.RspBase == (ULONG_PTR)previous->InitialStack);
    CHECK(tss.Rsp0 == (ULONG_PTR)previous->InitialStack);
    interrupts_enabled = enabled;
    KeLowerIrql(irql);
    return FALSE; /* No pending kernel APCs in the single CPU fixture. */
}

/* Fail on out-of-scope privileged or exception paths instead of returning fake results. */
VOID NTAPI KiDeliverApc(KPROCESSOR_MODE mode, PKEXCEPTION_FRAME exception, PKTRAP_FRAME trap)
{
    HostAbort("APC delivery outside hosted fixture", mode);
}

VOID NTAPI KeBugCheck(ULONG code)
{
    HostAbort("KeBugCheck", code);
}

VOID NTAPI KeBugCheckEx(ULONG code, ULONG_PTR p1, ULONG_PTR p2, ULONG_PTR p3, ULONG_PTR p4)
{
    HostAbort("KeBugCheckEx", code);
}

VOID FASTCALL KiIpiSend(KAFFINITY targets, ULONG request)
{
    HostAbort("IPI outside single CPU fixture", request);
}

ULONG __cdecl DbgPrint(PCSTR format, ...)
{
    HostAbort(format, 0);
}

VOID NTAPI DbgBreakPoint(VOID)
{
    HostAbort("DbgBreakPoint", 0);
}

VOID NTAPI RtlRaiseStatus(NTSTATUS status)
{
    HostAbort("ReactOS exception outside hosted fixture", (unsigned)status);
}

VOID NTAPI ExRaiseDatatypeMisalignment(VOID) { RtlRaiseStatus(STATUS_DATATYPE_MISALIGNMENT); }
VOID NTAPI ExRaiseAccessViolation(VOID) { RtlRaiseStatus(STATUS_ACCESS_VIOLATION); }

NTSTATUS NTAPI MmGrowKernelStack(PVOID stack)
{
    HostAbort("hosted fiber stack too small", 0);
}

static VOID Step(unsigned expected)
{
    CHECK(++steps == expected);
    CHECK(KeGetCurrentIrql() == PASSIVE_LEVEL);
}

static VOID NTAPI FiberMain(PVOID context)
{
    HostThread *thread = context;
    CHECK(KeGetCurrentThread() == &thread->kernel);
    CHECK((ULONG_PTR)&thread > thread->kernel.StackLimit &&
          (ULONG_PTR)&thread < (ULONG_PTR)thread->kernel.StackBase);
    HostEnableInterrupts();
    KeLowerIrql(PASSIVE_LEVEL);
    thread->entry(thread);
    CHECK(KeWaitForSingleObject(&park, Executive, KernelMode, FALSE, NULL) == STATUS_WAIT_0);
    HostAbort("parked fiber resumed", 0);
}

static VOID PrepareFiber(HostThread *thread, KPRIORITY priority, FiberEntry entry)
{
    PVOID base, top;
    PKTHREAD kernel = &thread->kernel;
    /* Bootstrap resident dispatcher objects, not NT process/thread creation. */
    thread->fiber = HostCreateFiber(FiberMain, thread, &base, &top);
    thread->entry = entry;
    kernel->StackLimit = (ULONG_PTR)base;
    kernel->StackBase = kernel->InitialStack = top;
    kernel->State = Initialized;
    kernel->Header.Type = ThreadObject;
    InitializeListHead(&kernel->Header.WaitListHead);
    InitializeListHead(&kernel->ApcState.ApcListHead[KernelMode]);
    InitializeListHead(&kernel->ApcState.ApcListHead[UserMode]);
    kernel->ApcState.Process = &process.Pcb;
    kernel->KernelStackResident = TRUE;
    kernel->Affinity = 1;
    kernel->Priority = kernel->BasePriority = (SCHAR)priority;
    kernel->Quantum = kernel->QuantumReset = 6;
    KeInitializeTimer(&kernel->Timer);
    for (ULONG i = 0; i <= TIMER_WAIT_BLOCK; ++i)
        kernel->WaitBlock[i].Thread = kernel;
    PKWAIT_BLOCK timer = &kernel->WaitBlock[TIMER_WAIT_BLOCK];
    timer->Object = &kernel->Timer;
    timer->WaitKey = STATUS_TIMEOUT;
    timer->WaitType = WaitAny;
    timer->WaitListEntry.Flink = timer->WaitListEntry.Blink = &kernel->Timer.Header.WaitListHead;
}

static const ULONG outer_payload = 0x9ac7e214, inner_payload = 0x25db15f8;
static const ULONG outer_result = 0xc6f18a51;
static ULONG inner_result;

static VOID NTAPI UserDispatch(PUCALLOUT_FRAME call)
{
    PKTHREAD thread = KeGetCurrentThread();
    PKCALLOUT_FRAME frame = thread->CallbackStack;
    PKTRAP_FRAME trap = thread->TrapFrame;
    CHECK(call->Length == sizeof(ULONG));
    CHECK((PVOID)(call + 1) == call->Buffer);
    if (call->ApiNumber == 7)
    {
        PVOID result;
        ULONG length;
        CHECK(*(const ULONG *)call->Buffer == outer_payload);
        CHECK(frame->CallbackStack == 0 && frame->TrapFrame == (ULONG_PTR)&start_trap);
        CHECK(KeUserModeCallback(8, (PVOID)&inner_payload, sizeof(inner_payload),
                                 &result, &length) == STATUS_BUFFER_OVERFLOW);
        CHECK(result == &inner_result && length == sizeof(inner_result));
        CHECK(inner_result == (inner_payload ^ 0x54aee2dc));
        CHECK(thread->CallbackStack == frame && thread->TrapFrame == trap);
        CHECK(thread->InitialStack == frame && tss.Rsp0 == (ULONG_PTR)frame);
        CHECK(pcr.Prcb.RspBase == (ULONG_PTR)frame && trap->Rsp == (ULONG_PTR)call);
        NtCallbackReturn((PVOID)&outer_result, sizeof(outer_result), STATUS_SUCCESS);
    }
    else
    {
        KEVENT never;
        KTIMER alarm;
        LARGE_INTEGER interval;
        ULONGLONG before;
        CHECK(call->ApiNumber == 8 && *(const ULONG *)call->Buffer == inner_payload);
        CHECK(frame->CallbackStack != 0);
        Step(5);
        KeInitializeEvent(&never, NotificationEvent, FALSE);
        interval.QuadPart = -500000; /* 50 ms in 100 ns units. */
        before = HostInterruptTime();
        CHECK(KeWaitForSingleObject(&never, Executive, KernelMode, FALSE, &interval) == STATUS_TIMEOUT);
        CHECK(HostInterruptTime() - before >= (ULONGLONG)-interval.QuadPart);
        CHECK(!thread->Timer.Header.Inserted && IsListEmpty(&never.Header.WaitListHead));
        CHECK(thread->CallbackStack == frame && thread->TrapFrame == trap);
        Step(8);
        KeInitializeTimerEx(&alarm, SynchronizationTimer);
        CHECK(!KeSetTimer(&alarm, interval, NULL));
        before = alarm.DueTime.QuadPart;
        CHECK(KeWaitForSingleObject(&alarm, Executive, KernelMode, FALSE, NULL) == STATUS_WAIT_0);
        CHECK(HostInterruptTime() >= before);
        CHECK(!alarm.Header.Inserted && !KeReadStateTimer(&alarm));
        before = HostInterruptTime();
        inner_result = HostNestedCall(first.client, call->ApiNumber, *(ULONG *)call->Buffer);
        CHECK(HostInterruptTime() - before >= 200000);
        CHECK(!thread->Timer.Header.Inserted && thread->PreviousMode == UserMode);
        CHECK(thread->CallbackStack == frame && thread->TrapFrame == trap);
        NtCallbackReturn((PVOID)&inner_result, sizeof(inner_result), STATUS_BUFFER_OVERFLOW);
    }
    HostAbort("NtCallbackReturn returned from active callback", 0);
}

/* Replace sysret/swapgs only. The dispatcher runs on the host fiber, and
 * presents the callback trap frame when entering the nested NT service. */
DECLSPEC_NORETURN VOID HostUserCallbackExit(PKTRAP_FRAME trap)
{
    CHECK(interrupts_enabled);
    CHECK(trap->Rip == (ULONG_PTR)UserDispatch);
    KeGetCurrentThread()->TrapFrame = trap;
    UserDispatch((PUCALLOUT_FRAME)trap->Rsp);
    HostAbort("hosted user dispatch returned", 0);
}

static VOID NTAPI Waiter(PVOID context)
{
    PVOID user_base, user_top, result;
    ULONG length;
    LARGE_INTEGER timeout;
    PKTHREAD thread = KeGetCurrentThread();
    PVOID initial = thread->InitialStack;
    UNREFERENCED_PARAMETER(context);
    Step(2);
    timeout.QuadPart = -50000000;
    CHECK(KeWaitForSingleObject(&gate, Executive, KernelMode, FALSE, &timeout) == STATUS_WAIT_0);
    CHECK(!thread->Timer.Header.Inserted && IsListEmpty(&gate.Header.WaitListHead));
    CHECK(thread->Priority == 11);
    Step(4);
    HostStack(&user_base, &user_top);
    start_trap.Rsp = (ULONG_PTR)user_top;
    thread->Teb = &teb;
    thread->TrapFrame = &start_trap;
    thread->PreviousMode = UserMode;
    CHECK(NtCallbackReturn(NULL, 0, STATUS_SUCCESS) == STATUS_NO_CALLBACK_ACTIVE);
    CHECK(KeUserModeCallback(7, (PVOID)&outer_payload, sizeof(outer_payload),
                             &result, &length) == STATUS_SUCCESS);
    CHECK(result == &outer_result && length == sizeof(outer_result));
    CHECK(thread->TrapFrame == &start_trap && start_trap.Rsp == (ULONG_PTR)user_top);
    CHECK(thread->InitialStack == initial && thread->CallbackStack == NULL);
    CHECK(tss.Rsp0 == (ULONG_PTR)initial && pcr.Prcb.RspBase == (ULONG_PTR)initial);
    Step(9);
    /* Atomic signal-and-wait lets the actual dispatcher pick the controller. */
    KeSetEvent(&done, 0, TRUE);
}

static VOID NTAPI Signaler(PVOID context)
{
    UNREFERENCED_PARAMETER(context);
    Step(3);
    CHECK(first.kernel.State == Waiting && first.kernel.Timer.Header.Inserted);
    CHECK(KeSetEvent(&gate, 2, FALSE) == 0);
    Step(6);
}

static VOID NTAPI ObserveLow(PVOID context)
{
    UNREFERENCED_PARAMETER(context);
    Step(7);
    CHECK(first.kernel.State == Waiting && first.kernel.Timer.Header.Inserted);
    CHECK(first.kernel.CallbackStack != NULL);
}

static VOID NTAPI ObservePromoted(PVOID context)
{
    UNREFERENCED_PARAMETER(context);
    Step(1);
    CHECK(promoted.kernel.Priority == 12);
}

static VOID NTAPI RunTests(PVOID context)
{
    UNREFERENCED_PARAMETER(context);
    PrepareFiber(&low, 6, ObserveLow);
    PrepareFiber(&first, 9, Waiter);
    PrepareFiber(&second, 9, Signaler);
    PrepareFiber(&promoted, 5, ObservePromoted);
    KeReadyThread(&low.kernel);
    KeReadyThread(&first.kernel);
    KeReadyThread(&second.kernel);
    KeReadyThread(&promoted.kernel);
    CHECK(pcr.Prcb.ReadySummary == ((1u << 5) | (1u << 6) | (1u << 9)));
    CHECK(KeSetPriorityThread(&promoted.kernel, 12) == 5);
    CHECK(pcr.Prcb.ReadySummary == ((1u << 12) | (1u << 6) | (1u << 9)));
    CHECK(KeWaitForSingleObject(&done, Executive, KernelMode, FALSE, NULL) == STATUS_WAIT_0);
    CHECK(steps == 9 && switches >= 12 && idle_wakes == 3);
    CHECK(!pcr.Prcb.ReadySummary && !pcr.Prcb.NextThread);
    HostFinish("cpu: ReactOS priority/FIFO, event preemption, Linux stackful waits, timer expiration, and nested callback restoration passed");
}

DECLSPEC_NORETURN VOID NTAPI HostRun(PVOID bootstrap_fiber, PVOID client)
{
    first.client = client;
    idle.fiber = bootstrap_fiber;
    idle.kernel.State = Running;
    idle.kernel.Affinity = 1;
    pcr.Self = (PKPCR)&pcr;
    pcr.CurrentPrcb = &pcr.Prcb;
    pcr.TssBase = &tss;
    pcr.Prcb.SetMember = 1;
    pcr.Prcb.CurrentThread = pcr.Prcb.IdleThread = &idle.kernel;
    pcr.Prcb.PowerState.IdleFunction = IdleUntilClock;
    InitializeListHead(&pcr.Prcb.WaitListHead);
    InitializeListHead(&pcr.Prcb.DpcData[0].DpcListHead);
    InitializeListHead(&pcr.Prcb.DpcData[1].DpcListHead);
    for (ULONG i = 0; i <= HIGH_PRIORITY; ++i)
        InitializeListHead(&pcr.Prcb.DispatcherReadyListHead[i]);
    for (ULONG i = 0; i < TIMER_TABLE_SIZE; ++i)
    {
        InitializeListHead(&KiTimerTableListHead[i].Entry);
        KiTimerTableListHead[i].Time.QuadPart = ~(ULONGLONG)0;
    }
    HostInstallPcr(&pcr);
    process.Pcb.State = ProcessInMemory;
    KeSetTimeIncrement(10000, 10000);
    KeUserCallbackDispatcher = UserDispatch;
    KeInitializeEvent(&gate, SynchronizationEvent, FALSE);
    KeInitializeEvent(&park, NotificationEvent, FALSE);
    KeInitializeEvent(&done, NotificationEvent, FALSE);
    KeRaiseIrqlToDpcLevel();
    PrepareFiber(&controller, 20, RunTests);
    KiReadyThread(&controller.kernel);
    KiIdleLoop();
}
