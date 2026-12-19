#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>

/* A component does not have a high-half kernel. Accept worker routines in
 * executable sections of this root's immutable kernel image inventory. */
BOOLEAN NTAPI RbtWorkerCode(PVOID routine)
{
    for (PLIST_ENTRY link = PsLoadedModuleList.Flink; link != &PsLoadedModuleList; link = link->Flink) {
        PLDR_DATA_TABLE_ENTRY entry = CONTAINING_RECORD(link, LDR_DATA_TABLE_ENTRY, InLoadOrderLinks);
        ULONG_PTR rva = (ULONG_PTR)routine - (ULONG_PTR)entry->DllBase;
        if (rva >= entry->SizeOfImage) continue;
        PIMAGE_NT_HEADERS nt = RtlImageNtHeader(entry->DllBase);
        if (!nt) return FALSE;
        PIMAGE_SECTION_HEADER section = IMAGE_FIRST_SECTION(nt);
        for (ULONG i = 0; i < nt->FileHeader.NumberOfSections; i++, section++) {
            if (rva - section->VirtualAddress < section->Misc.VirtualSize)
                return (section->Characteristics & (IMAGE_SCN_MEM_EXECUTE | IMAGE_SCN_MEM_WRITE)) == IMAGE_SCN_MEM_EXECUTE;
        }
        return FALSE;
    }
    return FALSE;
}

typedef struct {
    WORK_QUEUE_ITEM item;
    KEVENT done;
    PETHREAD worker;
} HANDOFF;

static VOID NTAPI receive(PVOID parameter)
{
    HANDOFF *request = parameter;
    if (KeGetCurrentIrql() == PASSIVE_LEVEL && PsGetCurrentThread()->ActiveExWorker &&
        PsGetCurrentProcess() == PsInitialSystemProcess) request->worker = PsGetCurrentThread();
    KeSetEvent(&request->done, IO_NO_INCREMENT, FALSE);
}

BOOLEAN NTAPI RbtDrainWorkers(VOID)
{
    HANDOFF handoff;
    if (RbtWorkerCode(&handoff) || RbtWorkerCode((PVOID)0x8001400000ULL) || !RbtWorkerCode(receive)) return FALSE;
    /* Thread reaping on HyperCritical can queue deferred deletes on
     * Critical. Insert our barrier in that order. */
    for (ULONG n = MaximumWorkQueue; n; --n) {
        ULONG i = n - 1;
        handoff.worker = NULL;
        KeInitializeEvent(&handoff.done, SynchronizationEvent, FALSE);
        ExInitializeWorkItem(&handoff.item, receive, &handoff);
        ExQueueWorkItem(&handoff.item, i);
        if (KeWaitForSingleObject(&handoff.done, Executive, KernelMode, FALSE, NULL) != STATUS_SUCCESS ||
            !handoff.worker || handoff.worker == PsGetCurrentThread()) return FALSE;
    }
    return TRUE;
}

BOOLEAN NTAPI RbtStartWorkers(VOID)
{
    ExpInitializeWorkerThreads();
    return RbtDrainWorkers();
}
