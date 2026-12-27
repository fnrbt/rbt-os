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
extern BOOLEAN NTAPI RbtFontSettings(VOID);
extern BOOLEAN NTAPI RbtServerRan(HANDLE, BOOLEAN);
extern BOOLEAN NTAPI RbtCheckServer(HANDLE);
extern BOOLEAN NTAPI RbtCreateClientThread(HANDLE, PHANDLE, PCWSTR, PCLIENT_ID);
extern BOOLEAN NTAPI RbtProveClientTwins(const CLIENT_ID *);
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

extern VOID FASTCALL KeUpdateSystemTime(PKTRAP_FRAME, ULONG, KIRQL);

/* One hosted CPU. Deliver clock interrupts at the desktop pump's safe
 * point, not inside a page grant transaction or another NT interrupt. */
static ULONG desktop_ticks(ULONG previous)
{
    LONG64 now = RbtCall(0x39000002);
    if (now < 0) exit_instance(102);
    ULONG elapsed = ((ULONG)now - previous) & 0x3fffffff;
    KTRAP_FRAME frame = {0};
    frame.PreviousMode = KernelMode;
    while (elapsed--) {
        KIRQL old;
        KeRaiseIrql(CLOCK_LEVEL, &old);
        KeUpdateSystemTime(&frame, KeMaximumIncrement, old);
        KeLowerIrql(old);
    }
    return (ULONG)now;
}

VOID NTAPI RbtPhaseOne(PVOID context)
{
    PETHREAD current = (PETHREAD)KeGetCurrentThread();
    if (context != &loader || PsGetCurrentProcess() != PsInitialSystemProcess ||
        current->ThreadsProcess != PsInitialSystemProcess || !current->Cid.UniqueThread ||
        !current->Tcb.ContextSwitches || KeGetCurrentIrql() != PASSIVE_LEVEL) exit_instance(31);
    ExpInitializationPhase = 1;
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
            PVOID surface;
            ULONG size;
            if (!RbtVideoSurface(display, &surface, &size) || size < width * height * sizeof(ULONG))
                exit_instance(99);
            if (RbtCall(0x0ce60000 | identity)) exit_instance(98);
            if (RbtCall(0x0d000000)) exit_instance(94);
            LONG64 connected = RbtCall(0x39000001);
            if (connected < 0 || connected > 1) exit_instance(74);
            if (connected) {
                typedef ULONG (NTAPI *RL_PACK)(PVOID, ULONG, ULONG, ULONG);
                RL_PACK rl_pack = *(RL_PACK const *)0x8000e00220ULL;
                if (rootlessMode && !rl_pack) exit_instance(106);
                /* The input and graphics threads run ahead of this pump. */
                KeSetPriorityThread(KeGetCurrentThread(), LOW_PRIORITY + 1);
                if (rootlessMode) rl_pack(surface, size, width, height);
                if (!RbtPresentVideo(display)) exit_instance(75);
                if (RbtCall(0x0ce70000 | identity)) exit_instance(98);
                ULONG paint = 0;
                ULONG now = (ULONG)RbtCall(0x39000002), lastPaint = now;
                for (;;) {
                    /* The transport-only guest waits indefinitely. This guest
                     * also owns a video refresh deadline and two post-input
                     * frames; time spent dispatching input counts toward it. */
                    ULONG elapsed = (now - lastPaint) & 0x3fffffff;
                    ULONG interval = rootlessMode ? 33 : 100;
                    ULONG delay = elapsed < interval ? interval - elapsed : 0;
                    if (paint && delay > 8) delay = 8;
                    LONG64 event = RbtCall(0x39000100 | delay);
                    now = desktop_ticks(now);
                    if (event < 0) exit_instance(76);
                    if (event == 0x06000000) {
                        if (!RbtInput(input, 0x05000000)) exit_instance(101);
                        break;
                    }
                    if (event) {
                        if (!RbtInput(input, (ULONG)event)) exit_instance(101);
                        paint = 2;
                    }
                    if ((!event && paint) || ((now - lastPaint) & 0x3fffffff) >= interval) {
                        if (rootlessMode) rl_pack(surface, size, width, height);
                        if (!RbtPresentVideo(display)) exit_instance(77);
                        lastPaint = now;
                        if (paint) --paint;
                    }
                }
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
    reap_client(child[0], userThread[0], &id[0], expected);
    if (!csr) reap_client(child[1], userThread[1], &id[1], expected ^ 1);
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
    if (RbtCall(0x0cb00000 | expected)) exit_instance(64);
    if (RbtCall(0x0ce40000 | identity)) exit_instance(90);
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
    MmHighestUserAddress = (PVOID)0x803fffffffULL;
    MmUserProbeAddress = 0x8040000000ULL;
    MiHighestUserPte = MiAddressToPte(MmHighestUserAddress);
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
