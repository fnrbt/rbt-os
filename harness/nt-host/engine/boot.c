/* Component entry in the upstream PE kernel. RBT schedules the enclosing
 * process; ReactOS dispatches its own System thread on one virtual CPU. */
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "pcr.inc"

extern VOID NTAPI KiInitializeHandBuiltThread(PKTHREAD, PKPROCESS, PVOID);
extern BOOLEAN NTAPI ExInitSystem(VOID);
extern ULONG NTAPI ExComputeTickCountMultiplier(ULONG);
extern ULONG ExpTickCountMultiplier;
extern BOOLEAN NTAPI RbtInitStacks(VOID);
extern VOID NTAPI RbtInterrupts(PKIPCR);
extern BOOLEAN NTAPI RbtProveStacks(ULONG);
extern BOOLEAN NTAPI RbtStartWorkers(VOID);
extern BOOLEAN NTAPI RbtDrainWorkers(VOID);
extern BOOLEAN NTAPI RbtStartVideo(ULONG, ULONG, PDEVICE_OBJECT *);
extern BOOLEAN NTAPI RbtVideoSettings(ULONG, ULONG);
extern BOOLEAN NTAPI RbtVideoSurface(PDEVICE_OBJECT, PVOID *, PULONG);
extern BOOLEAN NTAPI RbtPresentVideo(PDEVICE_OBJECT);
extern BOOLEAN NTAPI RbtInitChildImages(PLOADER_PARAMETER_BLOCK, PHANDLE, BOOLEAN);
extern BOOLEAN NTAPI RbtCreateChild(HANDLE, PHANDLE, BOOLEAN);
#include "volume.h"
#include "input.h"
#include "disk.h"
#include "documents.h"
#include "rbtcap.h"
#ifdef RBT_NT_SPLIT
#include "split.h"
#endif
extern BOOLEAN NTAPI RbtFontSettings(VOID);
extern BOOLEAN NTAPI RbtServerRan(HANDLE, BOOLEAN);
extern BOOLEAN NTAPI RbtCheckServer(HANDLE);
extern BOOLEAN NTAPI RbtCreateClientThread(HANDLE, PHANDLE, PCWSTR, PCLIENT_ID);
extern BOOLEAN NTAPI RbtProveClientTwins(const CLIENT_ID *);
extern BOOLEAN RbtTakeBudget(PVOID);
extern BOOLEAN NTAPI RbtInitPools(PVOID, SIZE_T, PVOID, SIZE_T);
extern PVOID KiP0BootStack;
C_ASSERT(FIELD_OFFSET(KIPCR, Irql) == 0x50);
C_ASSERT(FIELD_OFFSET(KIPCR, HalReserved) == 0xc0);
C_ASSERT(sizeof(KIPCR) <= 5 * PAGE_SIZE);

extern BOOLEAN NTAPI RbtPublishImages(const VOID *);
extern BOOLEAN NTAPI RbtTestImages(VOID);
extern BOOLEAN NTAPI RbtInitRegistry(ULONG);
extern BOOLEAN NTAPI RbtCheckRegistry(ULONG);
static KTSS64 tss;
static LOADER_PARAMETER_BLOCK loader;
static ULONG identity;

extern BOOLEAN NTAPI RbtStartSession(VOID);
extern BOOLEAN NTAPI RbtProveSections(ULONG);
extern BOOLEAN NTAPI RbtLoadGraphics(VOID);
extern BOOLEAN NTAPI RbtProveClient(VOID);
extern BOOLEAN NTAPI RbtInitIo(VOID);
extern BOOLEAN NTAPI RbtSaveHives(VOID);

LONG64 RbtCall(ULONG word)
{
    LONG64 result;
    __asm__ volatile("syscall" : "=a"(result) : "0"(0x66ULL), "D"((ULONG64)word)
                     : "rcx", "r11", "memory", "cc");
    return result;
}

static DECLSPEC_NORETURN void exit_instance(ULONG status)
{
    __asm__ volatile("syscall; ud2" : : "a"(0x62ULL), "D"((ULONG64)status) : "rcx", "r11", "memory");
    __builtin_unreachable();
}

static ULONG counter_half(ULONG word)
{
    LONG64 value = RbtCall(word);
    if (value < 0 || value > 0x3fffffff) exit_instance(109);
    return (ULONG)value;
}

/* The kernel's KeQueryPerformanceCounter import. The host supplies its
 * monotonic microsecond count as two 30-bit halves, before any display joins.
 * Reread the high half so that a carry cannot tear the count. */
LARGE_INTEGER NTAPI RbtQueryPerformanceCounter(PLARGE_INTEGER frequency)
{
    LARGE_INTEGER count;
    ULONG high = counter_half(0x39000005), low, again;
    for (;;) {
        low = counter_half(0x39000004);
        again = counter_half(0x39000005);
        if (again == high) break;
        high = again;
    }
    if (frequency) frequency->QuadPart = 1000000;
    count.QuadPart = ((LONG64)high << 30) | low;
    return count;
}

static VOID reap_client(HANDLE child, HANDLE thread, const CLIENT_ID *id, NTSTATUS expected)
{
    if (ZwWaitForSingleObject(child, FALSE, NULL) != STATUS_SUCCESS) exit_instance(61);
    PROCESS_BASIC_INFORMATION info;
    if (!NT_SUCCESS(ZwQueryInformationProcess(child, ProcessBasicInformation, &info, sizeof(info), NULL)) ||
        (HANDLE)info.UniqueProcessId != id->UniqueProcess) exit_instance(62);
    if (info.ExitStatus != expected) {
        DbgPrint("Unexpected native exit: %08lx (expected %08lx)\n", info.ExitStatus, expected);
        exit_instance(62);
    }
    if (ZwWaitForSingleObject(thread, FALSE, NULL) != STATUS_SUCCESS ||
        !NT_SUCCESS(ZwClose(thread)) || !NT_SUCCESS(ZwClose(child))) exit_instance(63);
}

static BOOLEAN client_ids_retired(const CLIENT_ID *id)
{
    PEPROCESS process;
    PETHREAD thread;
    NTSTATUS status = PsLookupProcessByProcessId(id->UniqueProcess, &process);
    if (NT_SUCCESS(status)) ObDereferenceObject(process);
    if (status != STATUS_INVALID_PARAMETER) return FALSE;
    status = PsLookupThreadByThreadId(id->UniqueThread, &thread);
    if (NT_SUCCESS(status)) ObDereferenceObject(thread);
    return status == STATUS_INVALID_PARAMETER;
}

typedef ULONG (NTAPI *RL_PACK)(PVOID, ULONG, ULONG, ULONG);

/* Published only while the connected rootless pump runs. The boot thread's
 * device reference outlives publication; the lock covers every use of it. */
static struct {
    KGUARDED_MUTEX Lock;
    PDEVICE_OBJECT Display; /* NULL when inactive. */
    RL_PACK Pack;
    ULONG Width, Height;
} rootless;

static VOID publish_rootless(PDEVICE_OBJECT display, RL_PACK pack, ULONG width, ULONG height)
{
    KeAcquireGuardedMutex(&rootless.Lock);
    rootless.Display = display;
    rootless.Pack = pack;
    rootless.Width = width;
    rootless.Height = height;
    KeReleaseGuardedMutex(&rootless.Lock);
}

/* Waits out a refresh in progress. Later ones return FALSE. */
static VOID retire_rootless(VOID)
{
    publish_rootless(NULL, NULL, 0, 0);
}

/* Pack and present the rootless windows now. FALSE when there is no active
 * rootless pump, or when presentation fails. Call at PASSIVE_LEVEL, outside
 * any guarded region and without the rootless or video lock. */
BOOLEAN NTAPI RbtRefreshRootless(VOID)
{
    BOOLEAN ok = FALSE;
    PVOID surface;
    ULONG size;
    KAPC_STATE apc;
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    /* Present from the pump's own root, whichever process asks. Detach only
     * after leaving the mutex's guarded region, so pending APCs can drain. */
    KeStackAttachProcess(&PsInitialSystemProcess->Pcb, &apc);
    KeAcquireGuardedMutex(&rootless.Lock);
    /* Look the surface up each time instead of keeping its address. */
    if (rootless.Display && RbtVideoSurface(rootless.Display, &surface, &size) &&
        size >= rootless.Width * rootless.Height * sizeof(ULONG)) {
        rootless.Pack(surface, size, rootless.Width, rootless.Height);
        ok = RbtPresentVideo(rootless.Display);
    }
    KeReleaseGuardedMutex(&rootless.Lock);
    KeUnstackDetachProcess(&apc);
    return ok;
}

extern VOID FASTCALL KeUpdateSystemTime(PKTRAP_FRAME, ULONG, KIRQL);

#define DESKTOP_CLOCK      0x39000002u
#define DESKTOP_CLOCK_MASK 0x3fffffffu
#define DESKTOP_POLL       0x39000100u /* | milliseconds to wait */
#define DESKTOP_CLOSE      0x06000000
#define DESKTOP_CADENCE    8u /* Least time between a client's pumps, in ms. */
#define DESKTOP_BURST      8u /* Most input events in one of them. */

enum { DESKTOP_IDLE, DESKTOP_OPEN, DESKTOP_CLOSING };

/* The connected desktop's clock, input and refresh state. The boot thread's
 * pump runs only when nothing else is ready, so a client that never waits also
 * pumps, from RbtDesktopSafePoint. There is one hosted CPU, and threads switch
 * only where NT dispatches: plain code between two such points is atomic.
 * Commit each change here before anything that can dispatch. A pump that is
 * switched out then leaves nothing that the next one cannot finish. */
static struct {
    volatile ULONG State;
    ULONG Clock;    /* Host time already accounted for, in ms. */
    ULONG Owed;     /* Clock interrupts up to then, not yet delivered. */
    LONG64 Event;   /* Polled but not yet delivered, or zero. */
    ULONG Painted;  /* Clock at the last refresh. */
    ULONG Interval; /* Longest time between refreshes. */
    ULONG Frames;   /* Refreshes still due after input. */
    BOOLEAN Rootless;
    PDEVICE_OBJECT Display;
    PVOID Input;
    KEVENT Parked;  /* Never signaled. */
#if RBT_NT_ASYNC
    ULONG Pumped;     /* Clock when a pump last polled; a collect only ticks. */
    ULONG FirstClock; /* Clock and NT's interrupt time at desktop_open, for */
    ULONG64 FirstInterrupt; /* desktop_audit only. */
    BOOLEAN Audited;  /* The evidence is in the log. */
#endif
} desktop;

static ULONG desktop_clock(VOID)
{
    LONG64 now = RbtCall(DESKTOP_CLOCK);
    if (now < 0) exit_instance(102);
    return (ULONG)now;
}

static VOID desktop_open(PVOID input, PDEVICE_OBJECT display, BOOLEAN rootlessMode)
{
    KeInitializeEvent(&desktop.Parked, NotificationEvent, FALSE);
    desktop.Input = input;
    desktop.Display = display;
    desktop.Rootless = rootlessMode;
    desktop.Interval = rootlessMode ? 33 : 100;
    desktop.Clock = desktop.Painted = desktop_clock();
#if RBT_NT_ASYNC
    desktop.Pumped = desktop.FirstClock = desktop.Clock;
    desktop.FirstInterrupt = KeQueryInterruptTime();
#endif
    desktop.State = DESKTOP_OPEN;
}

#if RBT_NT_ASYNC
#define DESKTOP_TICK 10000u /* One clock interrupt, 1 ms, in units of 100 ns. */

/* NT's own interrupt time since desktop_open, plus the ticks still owed, must be
 * exactly the host time accounted for, modulo the host's 30-bit clock. Each tick
 * leaves Owed and enters interrupt time without a dispatch between, so this
 * holds wherever a thread can be switched out or in. A lost or repeated tick
 * ends the instance. Call at PASSIVE_LEVEL. */
static VOID desktop_audit(VOID)
{
    ULONG64 interrupt = KeQueryInterruptTime() - desktop.FirstInterrupt;
    ULONG64 ticks = interrupt / DESKTOP_TICK;
    ULONG host = (desktop.Clock - desktop.FirstClock) & DESKTOP_CLOCK_MASK, owed = desktop.Owed;
    BOOLEAN exact = !(interrupt % DESKTOP_TICK) && ((ticks + owed) & DESKTOP_CLOCK_MASK) == host;
    if (exact && (desktop.Audited || !ticks)) return;
    desktop.Audited = TRUE;
    DbgPrint("[NT-ASYNC] clock %s: host=%lu ms interrupt=%I64u ms (%I64u x 100ns) owed=%lu ms\n",
             exact ? "exact" : "MISMATCH", host, ticks, interrupt, owed);
    if (!exact) exit_instance(115);
}
#else
#define desktop_audit() ((VOID)0)
#endif

/* Deliver clock interrupts at a pump's safe point, not inside a page grant
 * transaction or another NT interrupt. Each can switch threads. Whoever pumps
 * next delivers what is still owed, so no tick is lost or repeated. */
static VOID desktop_ticks(VOID)
{
    KTRAP_FRAME frame = {0};
    frame.PreviousMode = KernelMode;
    ULONG now = desktop_clock();
    desktop.Owed += (now - desktop.Clock) & DESKTOP_CLOCK_MASK;
    desktop.Clock = now;
    desktop_audit();
    while (desktop.Owed) {
        KIRQL old;
        --desktop.Owed;
        KeRaiseIrql(CLOCK_LEVEL, &old);
        KeUpdateSystemTime(&frame, KeMaximumIncrement, old);
        KeLowerIrql(old);
        /* Other threads may have run here, and pumped. */
        desktop_audit();
    }
}

/* Poll, advance time and deliver at most one event. TRUE if there was one. Call
 * at PASSIVE_LEVEL in the System process's root. The single event slot keeps
 * input in order: nobody polls again until the event in it is delivered. */
static BOOLEAN desktop_step(ULONG delay)
{
    if (desktop.State != DESKTOP_OPEN) return FALSE;
    if (!desktop.Event) desktop.Event = RbtCall(DESKTOP_POLL | delay);
    if (desktop.Event < 0) exit_instance(76);
    desktop_ticks();
#if RBT_NT_ASYNC
    desktop.Pumped = desktop.Clock;
#endif

    /* Another pump may have delivered it, and even polled a later one. */
    LONG64 event = desktop.Event;
    if (!event) return FALSE;
    desktop.Event = 0;
    BOOLEAN closing = event == DESKTOP_CLOSE;
    if (closing) desktop.State = DESKTOP_CLOSING;
    else desktop.Frames = 2;

    /* RbtInput can take both ports' reads before completing either. Do not
     * switch between the two: a preempted boot thread may not run again. */
    KIRQL old;
    KeRaiseIrql(DISPATCH_LEVEL, &old);
    BOOLEAN ok = RbtInput(desktop.Input, closing ? 0x05000000 : (ULONG)event);
    KeLowerIrql(old);
    if (!ok) exit_instance(101);
    return TRUE;
}

/* Refresh if it is due now, or if the deadline has passed. The claim comes
 * first, because presenting can switch threads. */
static VOID desktop_refresh(BOOLEAN due)
{
    if (desktop.State != DESKTOP_OPEN) return;
    if (!due && ((desktop.Clock - desktop.Painted) & DESKTOP_CLOCK_MASK) < desktop.Interval) return;
    desktop.Painted = desktop.Clock;
    if (desktop.Frames) --desktop.Frames;
    BOOLEAN ok = desktop.Rootless ? RbtRefreshRootless() : RbtPresentVideo(desktop.Display);
    /* Closing retires the rootless display, perhaps while this one waited. */
    if (!ok && desktop.State == DESKTOP_OPEN) exit_instance(77);
}

#ifdef RBT_NT_EXTERNAL
/* The external program's end, signaled by logon.c. Only the boot thread uses
 * these pointers. Both are NULL in an instance that launches nothing. */
static struct {
    PKEVENT Closed; /* The program exited. */
    PKEVENT Failed; /* It never started. */
} application;

/* Returns the handle that keeps the name alive, and a reference in *event that
 * outlives it. */
static HANDLE application_event(PCWSTR path, PKEVENT *event)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attrs;
    HANDLE handle;
    RtlInitUnicodeString(&name, path);
    InitializeObjectAttributes(&attrs, &name, OBJ_KERNEL_HANDLE, NULL, NULL);
    if (!NT_SUCCESS(ZwCreateEvent(&handle, SYNCHRONIZE, &attrs, NotificationEvent, FALSE)) ||
        !NT_SUCCESS(ObReferenceObjectByHandle(handle, SYNCHRONIZE, ExEventObjectType, KernelMode,
                                              (PVOID *)event, NULL))) exit_instance(113);
    return handle;
}

/* Turn the program's exit into the desktop's own close event, for desktop_step
 * to deliver. An event already in the slot goes first; the signal stays set
 * for the next look. Nothing here can dispatch. */
static VOID application_poll(VOID)
{
    if (!application.Closed) return;
    if (KeReadStateEvent(application.Failed)) exit_instance(114);
    if (!desktop.Event && KeReadStateEvent(application.Closed)) desktop.Event = DESKTOP_CLOSE;
}

/* Call once the pump has returned. logon.c's own handles stay valid. */
static VOID application_release(VOID)
{
    if (!application.Closed) return;
    ObDereferenceObject(application.Closed);
    ObDereferenceObject(application.Failed);
    application.Closed = application.Failed = NULL;
}
#endif

/* The boot thread's pump. Returns once the desktop is closing, whichever thread
 * received that event, or once the external program has exited. */
static VOID desktop_run(VOID)
{
    while (desktop.State == DESKTOP_OPEN) {
#ifdef RBT_NT_EXTERNAL
        application_poll();
#endif
        /* The transport-only guest waits indefinitely. This guest also owns a
         * video refresh deadline and two post-input frames; time spent
         * dispatching input counts toward it. */
        ULONG elapsed = (desktop.Clock - desktop.Painted) & DESKTOP_CLOCK_MASK;
        ULONG delay = elapsed < desktop.Interval ? desktop.Interval - elapsed : 0;
        if (desktop.Frames && delay > 8) delay = 8;
        BOOLEAN idle = !desktop_step(delay);
        desktop_refresh(idle && desktop.Frames);
    }
}

#ifdef RBT_NT_EXTERNAL
/* Called by a client's thread after the host accepted its work, with no lock
 * held. A client that always has more work would otherwise keep the boot thread
 * from ever running, and with it the clock, input and refreshes. This never
 * waits for the host. The ticks also end the thread's quantum, so its peers
 * run too. */
VOID NTAPI RbtDesktopSafePoint(VOID)
{
    KAPC_STATE apc;
    if (desktop.State == DESKTOP_IDLE || KeGetCurrentIrql() != PASSIVE_LEVEL ||
        KeAreApcsDisabled() || KeIsAttachedProcess()) return;
    if (desktop.State == DESKTOP_OPEN) {
#if RBT_NT_ASYNC
        /* Collects keep Clock fresh without polling, so it cannot tell. */
        ULONG pumped = desktop.Pumped;
#else
        ULONG pumped = desktop.Clock;
#endif
        if (((desktop_clock() - pumped) & DESKTOP_CLOCK_MASK) < DESKTOP_CADENCE) return;
        /* The boot thread's own root, for the input driver and the display. */
        KeStackAttachProcess(&PsInitialSystemProcess->Pcb, &apc);
        for (ULONG i = 0; i < DESKTOP_BURST && desktop_step(0); ++i) {}
        desktop_refresh(FALSE);
        KeUnstackDetachProcess(&apc);
    }
    /* Only the boot thread can save the hives and end the instance, and it needs
     * the CPU for that. This thread has nothing left to do. */
    if (desktop.State == DESKTOP_CLOSING)
        KeWaitForSingleObject(&desktop.Parked, Executive, KernelMode, FALSE, NULL);
}
#endif

#if RBT_NT_ASYNC
/* Called by a client's own thread once the host has collected or cancelled its
 * run, so that no client is running. Delivers the time that passed meanwhile,
 * from the pump's clock and debt, and nothing else: no input and no refresh.
 * Can switch threads. As in the pump, time stops once the desktop is closing. */
VOID NTAPI RbtDesktopCollected(VOID)
{
    /* Byte 0xc0 of the PCR is the hosted interrupt mask (interrupts.c). */
    if (KeGetCurrentIrql() != PASSIVE_LEVEL || __readgsbyte(0xc0) || KeIsAttachedProcess())
        exit_instance(116);
    if (desktop.State == DESKTOP_OPEN) desktop_ticks();
}
#endif

VOID NTAPI RbtPhaseOne(PVOID context)
{
    PETHREAD current = (PETHREAD)KeGetCurrentThread();
    if (context != &loader || PsGetCurrentProcess() != PsInitialSystemProcess ||
        current->ThreadsProcess != PsInitialSystemProcess || !current->Cid.UniqueThread ||
        !current->Tcb.ContextSwitches || KeGetCurrentIrql() != PASSIVE_LEVEL) exit_instance(31);
    ExpInitializationPhase = 1;
    KeInitializeGuardedMutex(&rootless.Lock);
    if (!ObInitSystem() || !LpcInitSystem() || !ExpInitializeEventImplementation()) exit_instance(32);
    if (!ExpInitializeMutantImplementation() || !ExpInitializeSemaphoreImplementation() ||
        !ExpInitializeTimerImplementation() || !ExpInitializeKeyedEventImplementation() ||
        !ExpWin32kInit() || !SeInitSystem()) exit_instance(40);
    if (!RbtTestImages()) exit_instance(41);
    if (!RbtInitRegistry(identity)) exit_instance(42);
    if (!RbtStartSession()) exit_instance(45);
    if (!RbtProveSections(identity)) exit_instance(46);
    if (RbtCall(0x0c400000 | identity)) exit_instance(47);
    if (!RbtStartWorkers()) exit_instance(54);
    if (RbtCall(0x0c800000 | identity)) exit_instance(55);
    /* PoInitSystem phase zero's volume support. ACPI and machine power
     * remain with RBT, but each FILE_DEVICE_DISK registers its own VPB. */
    InitializeListHead(&PopVolumeDevices);
    KeInitializeGuardedMutex(&PopVolumeLock);
    KeInitializeSpinLock(&PopDopeGlobalLock);
    if (!RbtInitIo()) exit_instance(52);
    if (!RbtStartCapDevices() || !RbtProveCapSymbiosis()) exit_instance(105);
    if (RBT_DESKTOP_BOOT && RbtCall(0x3d400000) &&
        (!RbtStartDisk() || !RbtDiskProof())) exit_instance(102);
    if (RbtCall(0x0c700000 | identity)) exit_instance(53);
    if (!RbtLoadGraphics()) exit_instance(48);
    BOOLEAN rootlessMode = FALSE;
    {
        typedef VOID (NTAPI *RL_ENABLE)(BOOLEAN);
        typedef BOOLEAN (NTAPI *RL_SELFTEST)(VOID);
        RL_SELFTEST rl_selftest = *(RL_SELFTEST const *)0x8000e00210ULL;
        RL_ENABLE rl_enable = *(RL_ENABLE const *)0x8000e00208ULL;
        if (!rl_selftest || !rl_selftest()) exit_instance(106);
        if (RBT_DESKTOP_BOOT) {
            rootlessMode = (RbtCall(0x39000003) == 1);
            if (!rl_enable) exit_instance(106);
            rl_enable(rootlessMode);
        }
    }
    if (RbtCall(0x0c500000 | identity)) exit_instance(49);
    if (!RbtProveClient()) exit_instance(50);
    if (RbtCall(0x0c600000 | identity)) exit_instance(51);
    HANDLE child[2], userThread[2], executable;
    CLIENT_ID id[2];
    BOOLEAN csr = RBT_BOOT_MEDIA->Count != 0;
    if (csr && !RbtStartVolume(RBT_BOOT_MEDIA)) exit_instance(78);
    if (RBT_DESKTOP_BOOT && !RbtStartDocuments()) exit_instance(104);
    BOOLEAN gui = RBT_BOOT_MEDIA->Count > 2;
    ULONG width = identity & 1 ? 800 : 1024, height = identity & 1 ? 600 : 768;
    PDEVICE_OBJECT display = NULL;
    if (gui && (!RbtStartVideo(width, height, RBT_DESKTOP_BOOT ? &display : NULL) ||
                !RbtVideoSettings(width, height))) exit_instance(83);
    if (!RbtInitChildImages(&loader, &executable, csr) ||
        !RbtCreateChild(executable, &child[0], csr)) exit_instance(56);
    if (!csr && !RbtCreateChild(executable, &child[1], FALSE)) exit_instance(87);
    if (!NT_SUCCESS(ZwClose(executable))) exit_instance(56);
    if (RbtCall(0x0c900000 | identity)) exit_instance(57);
    /* The second rejection is reached only after a complete based heap
     * initialization, registration of the core server, and directory creation. */
    BOOLEAN based = csr && !(identity & 1);
    PCWSTR command = based ? L"C:\\ReactOS\\System32\\csrss.exe ObjectDirectory=\\Windows SharedSection=1024,12288,512 Windows=On SubSystemType=Windows ServerDll=basesrv,1 ServerDll=invalid,99" :
                     csr ? L"C:\\ReactOS\\System32\\csrss.exe ObjectDirectory=\\Windows SharedSection=invalid" :
                     identity & 1 ? L"autochk.exe" : L"autochk.exe *";
    /* Standalone ReactOS server mode: without a SubSystemType it does
     * not ask SMSS to register it. The real CSR API port is still required. */
    if (gui) command = L"C:\\ReactOS\\System32\\csrss.exe ObjectDirectory=\\Windows "
                       L"SharedSection=1024,12288,512 Windows=On ServerDll=basesrv,1 "
                       L"ServerDll=winsrv:UserServerDllInitialization,3 "
                       L"ServerDll=winsrv:ConServerDllInitialization,2 ProfileControl=Off MaxRequestThreads=16";
    HANDLE ready = NULL, desktop = NULL;
#ifdef RBT_NT_EXTERNAL
    HANDLE pump = NULL; /* Only identity 10 launches the external program. */
    HANDLE closedName = NULL, failedName = NULL; /* Set whenever pump is. */
#endif
    PVOID input = NULL;
    if (RBT_SESSION_BOOT) {
        UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\RbtSessionReady");
        OBJECT_ATTRIBUTES attrs;
        InitializeObjectAttributes(&attrs, &name, OBJ_KERNEL_HANDLE, NULL, NULL);
        if (!NT_SUCCESS(ZwCreateEvent(&ready, SYNCHRONIZE, &attrs, NotificationEvent, FALSE))) exit_instance(90);
        command = L"C:\\ReactOS\\System32\\smss.exe";
        if (RBT_DESKTOP_BOOT) {
            PopInitShutdownList();
            if (!RbtFontSettings() || !RbtStartInput(width, height, &input)) exit_instance(95);
            RtlInitUnicodeString(&name, L"\\RbtDesktopReady");
            if (!NT_SUCCESS(ZwCreateEvent(&desktop, SYNCHRONIZE, &attrs, NotificationEvent, FALSE))) exit_instance(96);
#ifdef RBT_NT_EXTERNAL
            /* logon.c holds the external program until the pump is presenting.
             * Without this event it launches nothing. */
            if (identity == 10) {
                RtlInitUnicodeString(&name, L"\\RbtDesktopPumpReady");
                if (!NT_SUCCESS(ZwCreateEvent(&pump, SYNCHRONIZE | EVENT_MODIFY_STATE, &attrs,
                                              NotificationEvent, FALSE))) exit_instance(112);
                closedName = application_event(L"\\RbtApplicationClosed", &application.Closed);
                failedName = application_event(L"\\RbtApplicationFailed", &application.Failed);
            }
#endif
            command = L"C:\\ReactOS\\System32\\smss.exe desktop";
        }
    }
    if (!RbtCreateClientThread(child[0], &userThread[0], command, &id[0])) exit_instance(58);
    if (!csr && (!RbtCreateClientThread(child[1], &userThread[1],
                                       identity & 1 ? L"autochk.exe *" : L"autochk.exe", &id[1]) ||
                 !RbtProveClientTwins(id))) exit_instance(88);
    if (RbtCall(0x0ca00000 | identity)) exit_instance(59);
    ULONG previous;
    if (!NT_SUCCESS(ZwResumeThread(userThread[0], &previous)) || previous != 1) exit_instance(60);
    if (!csr && (!NT_SUCCESS(ZwResumeThread(userThread[1], &previous)) || previous != 1)) exit_instance(89);
    if (ready) {
        HANDLE handles[] = {ready, child[0]};
        KeSetPriorityThread(KeGetCurrentThread(), LOW_PRIORITY + 1);
        NTSTATUS status = ZwWaitForMultipleObjects(2, handles, WaitAny, FALSE, NULL);
        if (status != STATUS_WAIT_0) {
            PROCESS_BASIC_INFORMATION info;
            if (NT_SUCCESS(ZwQueryInformationProcess(child[0], ProcessBasicInformation, &info, sizeof(info), NULL)))
                DbgPrint("SMSS failed wait=%08lx exit=%08lx\n", status, info.ExitStatus);
            exit_instance(91);
        }
        ZwClose(ready);
        PEPROCESS server = ExpDefaultErrorPortProcess;
        HANDLE handle;
        if (!server || server->InheritedFromUniqueProcessId != id[0].UniqueProcess ||
            strcmp((PCSTR)server->ImageFileName, "csrss.exe") ||
            !NT_SUCCESS(ObOpenObjectByPointer(server, OBJ_KERNEL_HANDLE, NULL, PROCESS_QUERY_INFORMATION,
                                               PsProcessType, KernelMode, &handle))) exit_instance(92);
        if (!RbtCheckServer(handle) || !NT_SUCCESS(ZwClose(handle))) exit_instance(93);
        if (RbtCall(0x0ce50000 | identity)) exit_instance(94);
        if (desktop) {
            handles[0] = desktop;
            if (ZwWaitForMultipleObjects(2, handles, WaitAny, FALSE, NULL) != STATUS_WAIT_0) exit_instance(97);
            ZwClose(desktop);
            PVOID surface = NULL;
            ULONG size = 0;
            if (!RbtVideoSurface(display, &surface, &size) || size < width * height * sizeof(ULONG)) {
                DbgPrint("RBT desktop: display surface %p size %lu, expected %lux%lu at 32 bits\n",
                         surface, size, width, height);
                exit_instance(99);
            }
            if (RbtCall(0x0ce60000 | identity)) exit_instance(98);
            if (RbtCall(0x0d000000)) exit_instance(94);
            LONG64 connected = RbtCall(0x39000001);
            if (connected < 0 || connected > 1) exit_instance(74);
#ifdef RBT_NT_EXTERNAL
            /* The program would wait forever for a pump that never starts. */
            if (pump && !connected) {
                DbgPrint("RBT desktop: the external program requires a connected display\n");
                exit_instance(110);
            }
#endif
            if (connected) {
                RL_PACK rl_pack = *(RL_PACK const *)0x8000e00220ULL;
                if (rootlessMode && !rl_pack) exit_instance(106);
                /* The input and graphics threads run ahead of this pump. */
                KeSetPriorityThread(KeGetCurrentThread(), LOW_PRIORITY + 1);
                if (rootlessMode) publish_rootless(display, rl_pack, width, height);
                if (!(rootlessMode ? RbtRefreshRootless() : RbtPresentVideo(display))) exit_instance(75);
                if (RbtCall(0x0ce70000 | identity)) exit_instance(98);
                /* Before the external program can start: it may never let this
                 * thread run again. */
                desktop_open(input, display, rootlessMode);
#ifdef RBT_NT_EXTERNAL
                /* logon.c opened all three events before it signaled
                 * RbtDesktopReady, so these handles are no longer needed. */
                if (pump && (!NT_SUCCESS(ZwSetEvent(pump, NULL)) || !NT_SUCCESS(ZwClose(pump)) ||
                             !NT_SUCCESS(ZwClose(closedName)) ||
                             !NT_SUCCESS(ZwClose(failedName)))) exit_instance(111);
#endif
                desktop_run();
#ifdef RBT_NT_EXTERNAL
                application_release();
#endif
                if (rootlessMode) retire_rootless();
            }
            ObDereferenceObject(display);
            if (!RbtSaveHives()) exit_instance(103);
        } else {
            if (RbtCall(0x0d000000)) exit_instance(94);
        }
        if (RbtCall(0x0f000000 | identity)) exit_instance(94);
        exit_instance(0);
    }
    if (gui) {
        if (ZwWaitForSingleObject(userThread[0], FALSE, NULL) != STATUS_SUCCESS) exit_instance(84);
        if (!RbtCheckServer(child[0])) exit_instance(85);
        if (RbtCall(0x0ce30000 | identity) || RbtCall(0x0d000000) ||
            RbtCall(0x0f000000 | identity)) exit_instance(86);
        exit_instance(0);
    }
    NTSTATUS expected = based ? STATUS_TOO_MANY_NAMES : csr ? STATUS_INVALID_PARAMETER : (NTSTATUS)(identity & 1);
#ifdef RBT_NT_SPLIT
    /* The probe ignores its command line: both twins must succeed. */
    const NTSTATUS status[2] = {STATUS_SUCCESS, STATUS_SUCCESS};
#else
    const NTSTATUS status[2] = {expected, expected ^ 1};
#endif
    reap_client(child[0], userThread[0], &id[0], status[0]);
    if (!csr) reap_client(child[1], userThread[1], &id[1], status[1]);
    if (!RbtDrainWorkers()) exit_instance(65);
    if (!client_ids_retired(&id[0]) || (!csr && !client_ids_retired(&id[1]))) exit_instance(66);
    if (csr) {
        if (!RbtServerRan(id[0].UniqueProcess, based) || MmSectionBasedRoot.NumberGenericTableElements) exit_instance(79);
        if (based && RbtCall(0x0ce20000 | identity)) exit_instance(82);
        if (based && RbtCall(0x0ce10000 | identity)) exit_instance(81);
        if (RbtCall(0x0ce00000 | identity) || RbtCall(0x0d000000) ||
            RbtCall(0x0f000000 | identity)) exit_instance(80);
        exit_instance(0);
    }
    /* Without CSR, expected is identity & 1 in either profile. */
    if (RbtCall(0x0cb00000 | expected)) exit_instance(64);
    if (RbtCall(0x0ce40000 | identity)) exit_instance(90);
#ifdef RBT_NT_SPLIT
    if (!RbtSplitProved(&id[0]) || !RbtSplitProved(&id[1])) exit_instance(107);
    if (RbtCall(0x0ce80000 | identity)) exit_instance(108);
#endif
    if (!RbtStartVideo(width, height, NULL)) exit_instance(67);
    if (!RbtVideoSettings(width, height)) exit_instance(68);
    typedef BOOLEAN (NTAPI *PAINT)(PVOID, ULONG);
    typedef NTSTATUS (NTAPI *DISPLAY_PROBE)(ULONG, ULONG, ULONG, PDEVICE_OBJECT *, PVOID *, PAINT *, PVOID *);
    DISPLAY_PROBE probe = *(DISPLAY_PROBE const *)0x8000e00200ULL;
    PDEVICE_OBJECT adapter;
    PVOID scanout, backing;
    ULONG bytes, color = identity & 1 ? 0x003261c2 : 0x00703512;
    PAINT draw;
    PVOID surface;
    NTSTATUS video = probe(width, height, color, &adapter, &scanout, &draw, &surface);
    if (!NT_SUCCESS(video)) {
        DbgPrint("RBT display discovery failed: %08lx\n", video);
        exit_instance(69);
    }
    if (RbtCall(0x0cc00000 | width)) exit_instance(70);
    if (!RbtVideoSurface(adapter, &backing, &bytes) || backing != scanout ||
        bytes != width * height * sizeof(ULONG)) exit_instance(71);
    PULONG pixels = backing;
    if (pixels[0] || pixels[width] || pixels[width+1] != color ||
        pixels[(height-1)*width-2] != color || pixels[height*width-1]) exit_instance(72);
    if (RbtCall(0x0c000000 | color)) exit_instance(73);
    /* Same name but opposite states while both roots are live. A shared
     * namespace either collides on creation or yields the wrong wait result. */
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\BootReady");
    OBJECT_ATTRIBUTES attrs;
    InitializeObjectAttributes(&attrs, &name, OBJ_CASE_INSENSITIVE, NULL, NULL);
    HANDLE event, other;
    if (ZwCreateEvent(&event, EVENT_ALL_ACCESS, &attrs, NotificationEvent, identity & 1) != STATUS_SUCCESS)
        exit_instance(33);
    if (RbtCall(0x0d000000)) exit_instance(34);
    if (!RbtCheckRegistry(identity)) exit_instance(43);
    if (RbtCall(0x0c300000 | identity)) exit_instance(44);
    if (!NT_SUCCESS(ZwOpenEvent(&other, SYNCHRONIZE, &attrs))) exit_instance(35);
    LARGE_INTEGER poll = {0};
    NTSTATUS result = ZwWaitForSingleObject(other, FALSE, &poll);
    if (result != ((identity & 1) ? STATUS_SUCCESS : STATUS_TIMEOUT)) exit_instance(36);
    if (!NT_SUCCESS(ZwClose(other)) || !NT_SUCCESS(ZwClose(event))) exit_instance(37);
    if (ZwOpenEvent(&other, SYNCHRONIZE, &attrs) != STATUS_OBJECT_NAME_NOT_FOUND) exit_instance(38);
    LONG64 connected = RbtCall(0x39000001);
    if (connected < 0 || connected > 1) exit_instance(74);
    if (connected) {
        if (!RbtPresentVideo(adapter)) exit_instance(75);
        /* Transport proof only. The desktop will feed these records to
         * input devices, not to a host-side message dispatcher. */
        BOOLEAN clicked = FALSE, drawn = FALSE;
        for (;;) {
            LONG64 input = RbtCall(0x39000000);
            if (input < 0 || input == 0x06000000) exit_instance(76);
            if (input == 0x05000000) clicked = FALSE;
            if (input == 0x03010110) clicked = TRUE;
            if (clicked && input == (identity & 1 ? 0x01010030 : 0x0101001e)) {
                if (!draw(surface, identity & 1 ? 0x008c4595 : 0x00367d42) ||
                    !RbtPresentVideo(adapter)) exit_instance(77);
                drawn = TRUE;
            }
            if (drawn && input == 0x0101001c) break;
        }
    }
    ObDereferenceObject(adapter);
    if (RbtCall(0x0c200000 | result) || RbtCall(0x0f000000 | identity)) exit_instance(39);
    exit_instance(0);
}

unsigned NTAPI RbtBoot(unsigned instance)
{
    PKIPCR pcr = (PKIPCR)0x8000030000ULL;
    PKTHREAD thread = &KiInitialThread.Tcb;
    PKPROCESS process = &KiInitialProcess.Pcb;
    ULONG_PTR roots[2] = {0};
    /* The host's launch record is in the last of the PCR's five pages. Take it
     * before KiInitializePcr, which clears only sizeof(KIPCR). */
    if (!RbtTakeBudget((PUCHAR)pcr + 4 * PAGE_SIZE)) return 23;
    identity = instance;
    tss.Rsp0 = (ULONG_PTR)KiP0BootStack;
    KiInitializePcr(pcr, 0, NULL, NULL, &tss, thread, NULL);
    RbtInterrupts(pcr);
    KiProcessorBlock[0] = &pcr->Prcb;
    KeNumberProcessors = 1;
    if (KeGetCurrentPrcb() != &pcr->Prcb) return 11;
    KiInitSystem();
    KeInitializeProcess(process, 0, 1, roots, FALSE);
    KiInitializeHandBuiltThread(thread, process, KiP0BootStack);
    SharedUserData->NtMajorVersion = 5;
    SharedUserData->NtMinorVersion = 2;
    SharedUserData->ImageNumberLow = IMAGE_FILE_MACHINE_NATIVE;
    SharedUserData->ImageNumberHigh = IMAGE_FILE_MACHINE_NATIVE;
    RtlInitEmptyUnicodeString(&NtSystemRoot, SharedUserData->NtSystemRoot, sizeof(SharedUserData->NtSystemRoot));
    if (!NT_SUCCESS(RtlAppendUnicodeToString(&NtSystemRoot, L"C:\\ReactOS"))) return 21;
    if (!ExInitSystem()) return 12;
    if (!RbtPublishImages((PVOID)0x8000e00000ULL)) return 19;
    NLSTABLEINFO nls;
    RtlInitNlsTables((PVOID)0x8000e10000ULL, (PVOID)0x8000e30000ULL, (PVOID)0x8000e50000ULL, &nls);
    RtlResetRtlTranslations(&nls);
    KiInitSpinLocks(&pcr->Prcb, 0);
    ExInitPoolLookasidePointers();
    if (!RbtInitPools((PVOID)0x8004000000ULL, 4 << 20, (PVOID)0x8004800000ULL, 4 << 20)) return 13;
    InitializePool(NonPagedPool, 0);
    InitializePool(PagedPool, 0);
    ExpInitializeHandleTables();
    if (!ObInitSystem()) return 14;
    /* Includes the sparse VM window above the fixed client images, and the
     * 64 KiB guard above that window. */
    MmHighestUserAddress = (PVOID)0x830000ffffULL;
    MmUserProbeAddress = 0x8300010000ULL;
    MiHighestUserPte = MiAddressToPte(MmHighestUserAddress);
    /* This bootstrap bypasses mminit.c phase zero. PEB creation copies this
     * relative timeout to RTL; zero would report any contended critical
     * section as a deadlock. */
    MmCriticalSectionTimeout.QuadPart = MmCritsectTimeoutSeconds * (-10000000LL);
    if (!NT_SUCCESS(MmInitSectionImplementation())) return 18;
    pcr->Prcb.IdleThread = thread;
    pcr->Prcb.ParentNode = KeNodeBlock[0];
    KeActiveProcessors = pcr->Prcb.ParentNode->ProcessorMask = 1;
    KeSetTimeIncrement(10000, 10000);
    KiTimeIncrementReciprocal = KiComputeReciprocal(KeMaximumIncrement, &KiTimeIncrementShiftCount);
    SharedUserData->TickCountMultiplier = ExpTickCountMultiplier = ExComputeTickCountMultiplier(KeMaximumIncrement);
    if (!SeInitSystem()) return 15;
    if (!RbtInitStacks() || !RbtProveStacks(identity)) return 20;
    pcr->Prcb.DpcStack = MmCreateKernelStack(FALSE, 0);
    if (!pcr->Prcb.DpcStack) return 22;
    if (!PsInitSystem(&loader) || !PsInitialSystemProcess || !pcr->Prcb.ReadySummary) return 16;
    KeSetPriorityThread(thread, LOW_PRIORITY);
    return 17;
}
