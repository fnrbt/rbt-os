/* Host bootstrap only: use the linked kernel's own objects, initializers
 * and ABI. No thread is scheduled by NT until it owns a processor context. */
#include <ntoskrnl.h>
#include "addresses.h"

#define UPSTREAM(name) ((__typeof__(&name))VA_##name)
#ifdef RBT_HOSTED
#include "pcr.inc"
#include "grants.h"
extern NTSTATUS NTAPI RegistrationHiveProbe(PVOID image, SIZE_T bytes);
int PrepareObjects(void);
extern int NTAPI RbtNamespace(PVOID, int (*)(VOID));
int RunDriver(VOID);
extern int NTAPI RbtMount(PVOID, SIZE_T);
extern int NTAPI RbtSync(PVOID);
extern int NTAPI RbtNls(PVOID, PVOID, PVOID, PVOID);
extern BOOLEAN NTAPI RbtInitIo(VOID);
C_ASSERT(FIELD_OFFSET(KIPCR, Irql) == 0x50);
C_ASSERT(FIELD_OFFSET(KIPCR, HalReserved) == 0xc0);
C_ASSERT(sizeof(KIPCR) <= 5 * PAGE_SIZE);
static KTSS64 tss;
extern VOID NTAPI KiInitializeHandBuiltThread(PKTHREAD, PKPROCESS, PVOID);
extern BOOLEAN NTAPI ExInitSystem(VOID);

static BOOLEAN CheckDispatcher(void)
{
    KSEMAPHORE counter;
    PKEVENT event = VA_KiSwapEvent;
    UPSTREAM(KeInitializeSemaphore)(&counter, 0, 2);
    if (UPSTREAM(KeSetEvent)(event, IO_NO_INCREMENT, FALSE) ||
        !UPSTREAM(KeReadStateEvent)(event) ||
        UPSTREAM(KeWaitForSingleObject)(event, Executive, KernelMode, FALSE, NULL) != STATUS_SUCCESS ||
        UPSTREAM(KeReadStateEvent)(event))
        return FALSE;
    if (UPSTREAM(KeReleaseSemaphore)(&counter, IO_NO_INCREMENT, 2, FALSE) ||
        UPSTREAM(KeReadStateSemaphore)(&counter) != 2)
        return FALSE;
    return UPSTREAM(KeWaitForSingleObject)(&counter, Executive, KernelMode, FALSE, NULL) == STATUS_SUCCESS &&
           UPSTREAM(KeReadStateSemaphore)(&counter) == 1 && KeGetCurrentIrql() == PASSIVE_LEVEL;
}
#else
static UCHAR initialStack[KERNEL_STACK_SIZE] __attribute__((aligned(64)));
#endif

int PrepareExecutive(void)
{
    PKPROCESS process = &((PEPROCESS)VA_KiInitialProcess)->Pcb;
    PKTHREAD thread = &((PETHREAD)VA_KiInitialThread)->Tcb;
    PKSERVICE_TABLE_DESCRIPTOR native = VA_KeServiceDescriptorTable;
    PKSERVICE_TABLE_DESCRIPTOR shadow = VA_KeServiceDescriptorTableShadow;
    ULONG_PTR directory[2] = {0};

#ifdef RBT_HOSTED
    /* This domain runs only the kernel. Reuse the private GS allocation;
     * client TEBs live in other address spaces, never in this one. */
    PKIPCR pcr = (PKIPCR)__readgsqword(FIELD_OFFSET(NT_TIB, Self));
    PVOID stack = *(PVOID *)VA_KiP0BootStack;
    tss.Rsp0 = (ULONG_PTR)stack;
    KiInitializePcr(pcr, 0, NULL, NULL, &tss, thread, NULL);
    *(PKPRCB *)VA_KiProcessorBlock = &pcr->Prcb;
    if (UPSTREAM(KeGetCurrentThread)() != thread || KeGetCurrentPrcb() != &pcr->Prcb)
        return 108;
#else
    PVOID stack = initialStack + sizeof(initialStack);
#endif
    UPSTREAM(KiInitSystem)();
#ifndef RBT_HOSTED
    UPSTREAM(ExpResourceInitialization)();
    if (!IsListEmpty((PLIST_ENTRY)VA_ExpSystemResourcesList))
        return 106;
#endif
    if (native->Base != VA_MainSSDT || native->Number != VA_MainSSPT ||
        native->Limit != *(ULONG *)VA_KiServiceLimit || !native->Limit ||
        shadow->Base != native->Base || shadow->Limit != native->Limit ||
        shadow->Number != native->Number || shadow[1].Base ||
        UPSTREAM(KeReadStateEvent)(VA_KiSwapEvent))
        return 106;

    UPSTREAM(KeInitializeProcess)(process, 0, 1, directory, FALSE);
#ifdef RBT_HOSTED
    UPSTREAM(KiInitializeHandBuiltThread)(thread, process, stack);
    if (thread->PreviousMode != KernelMode) return 144;
    *(CCHAR *)VA_KeNumberProcessors = 1;
    /* The launch clock is milliseconds since 1970; NT stores 100 ns since
     * 1601. The headless harness starts at the Unix epoch. */
    PKUSER_SHARED_DATA shared = VA_Clock;
    LARGE_INTEGER time;
    time.QuadPart = (*(ULONGLONG *)0x8000030040ULL + 11644473600000ULL) * 10000;
    shared->SystemTime.High2Time = time.HighPart;
    shared->SystemTime.LowPart = time.LowPart;
    shared->SystemTime.High1Time = time.HighPart;
    shared->NtMajorVersion = 5;
    shared->NtMinorVersion = 2;
    if (thread->State != Running || process->ThreadListHead.Flink != &thread->ThreadListEntry ||
        !UPSTREAM(ExInitSystem)() || !CheckDispatcher())
        return 109;
    NLSTABLEINFO nls;
    UPSTREAM(RtlInitNlsTables)(VA_Ansi, VA_Oem, VA_CaseMap, &nls);
    UPSTREAM(RtlResetRtlTranslations)(&nls);
    PHBASE_BLOCK header = VA_Hive;
    ULONG originalBootType = header->BootType;
    if (!NT_SUCCESS(RegistrationHiveProbe(VA_Hive, SIZE_Hive)))
        return 110;
    header->BootType = originalBootType;
    int result = PrepareObjects();
    if (result)
        return result;
    *(PVOID *)VA_MmHighestUserAddress = (PVOID)0x803fffffffULL;
    *(ULONG_PTR *)VA_MmUserProbeAddress = 0x8040000000ULL;
    if (!NT_SUCCESS(UPSTREAM(MmInitSectionImplementation)()) || !*(PVOID *)VA_MmSectionObjectType)
        return 130;
#else
    NTSTATUS status = UPSTREAM(KeInitThread)(thread, stack, NULL, NULL, NULL, NULL, NULL, process);
    if (!NT_SUCCESS(status) || thread->State != Initialized)
        return 107;
#endif
    if (thread->Process != process || thread->ApcState.Process != process ||
        thread->ServiceTable != native || thread->StackBase != stack ||
        thread->StackLimit != (ULONG_PTR)stack - KERNEL_STACK_SIZE || thread->KernelStack >= thread->StackBase ||
        (ULONG_PTR)thread->KernelStack < thread->StackLimit ||
        UPSTREAM(KeReadStateSemaphore)(&thread->SuspendSemaphore) ||
        UPSTREAM(KeReadStateTimer)(&thread->Timer))
        return 107;
#ifdef RBT_HOSTED
    return UPSTREAM(RbtNamespace)(VA_SystemStack, RunDriver);
#else
    return 0;
#endif
}

#ifdef RBT_HOSTED
int MountRegistry(void)
{
    int status = UPSTREAM(RbtSync)((PUCHAR)VA_WaitStack + SIZE_WaitStack);
    if (status) return status;
    status = UPSTREAM(RbtNls)(VA_Ansi, VA_Oem, VA_CaseMap, VA_NlsEnd);
    if (status) return status;
    if (!UPSTREAM(RbtInitIo)()) return 185;
    if (!UPSTREAM(ExpWin32kInit)()) return 145;
    return UPSTREAM(RbtMount)(VA_Hive, SIZE_Hive);
}
#endif
