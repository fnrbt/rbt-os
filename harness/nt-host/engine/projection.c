/* The executive owns sections, protections, commitment and VADs. This port
 * projects their pages into the calling component's private loan aperture.
 * One cooperative processor, no reschedule inside a grant transaction. */
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "projection.h"

#define APERTURE 0x8004000000ULL
#define VIEWS    0x8005000000ULL
#define LIMIT    0x800c000000ULL
/* The last grant backs the guarded system-stack arena. */
static PCONTROL_AREA grants[191];
extern LONG64 RbtCall(ULONG);
extern NTSTATUS NTAPI MmSessionCreate(PULONG);

static ULONG slot(PCONTROL_AREA area)
{
    for (ULONG i = 0; i < RTL_NUMBER_OF(grants); i++)
        if (grants[i] == area) return i;
    return RTL_NUMBER_OF(grants);
}

BOOLEAN NTAPI RbtPresentSection(PSECTION section)
{
    ULONG index = slot(section->Segment->ControlArea);
    return index < RTL_NUMBER_OF(grants) && !RbtCall(0x38000000 | index << 16);
}

BOOLEAN RbtBack(PCONTROL_AREA area)
{
    ULONG i = slot(NULL);
    ULONG count = area->Segment->TotalNumberOfPtes;
    if (i == RTL_NUMBER_OF(grants)) DbgPrint("Section limit %lu\n", count);
    if (i == RTL_NUMBER_OF(grants) || !count || count > 4096 ||
        RbtCall(0x12000000 | i << 16 | count)) return FALSE;
    grants[i] = area;
    return TRUE;
}

VOID RbtRelease(PCONTROL_AREA area)
{
    ULONG i = slot(area);
    if (i >= RTL_NUMBER_OF(grants) || RbtCall(0x14000000 | i << 16)) __builtin_trap();
    grants[i] = NULL;
}

static ULONG page(PVOID va)
{
    return (ULONG)(((ULONG_PTR)va - APERTURE) >> PAGE_SHIFT);
}

VOID RbtUnproject(PCONTROL_AREA area, PVOID va)
{
    if (RbtCall(0x13000000 | slot(area) << 16 | page(va))) __builtin_trap();
}

VOID RbtCommit(PCONTROL_AREA area, PMMPTE first, SIZE_T pages)
{
    /* The backing and page tables were reserved up front. A denial here
     * means lost ownership: never resume an NT client with partial aliases. */
    SIZE_T start = first - area->Segment->PrototypePte;
    SIZE_T total = area->Segment->TotalNumberOfPtes;
    if (!pages || start >= total || pages > total - start ||
        RbtCall(0x15000000 | slot(area) << 16) ||
        RbtCall(0x11000000 | (ULONG)start << 12 | (ULONG)(pages - 1)))
        __builtin_trap();
}

NTSTATUS RbtProject(PCONTROL_AREA area, PVOID va, SIZE_T start, SIZE_T pages, ULONG protection)
{
    ULONG_PTR base = (ULONG_PTR)va;
    SIZE_T total = area->Segment->TotalNumberOfPtes;
    if (base < VIEWS || base >= LIMIT || (base & (PAGE_SIZE - 1)) ||
        !pages || pages > ((LIMIT - base) >> PAGE_SHIFT) || start >= total || pages > total - start)
        return STATUS_INVALID_VIEW_SIZE;
    /* CSRSRV uses execute flags for the legacy based shared heap.
     * RBT data grants always impose NX, including on read-only aliases. */
    if (area->u.Flags.Based && protection == MM_EXECUTE_READWRITE) protection = MM_READWRITE;
    if (area->u.Flags.Based && protection == MM_EXECUTE_READ) protection = MM_READONLY;
    if (protection != MM_READONLY && protection != MM_READWRITE) return STATUS_INVALID_PAGE_PROTECTION;
    if (RbtCall(0x10000000 | slot(area) << 16 | (protection == MM_READWRITE ? 0x8000 : 0) | page(va)) ||
        RbtCall(0x11000000 | (ULONG)start << 12 | (ULONG)(pages - 1))) return STATUS_NO_MEMORY;

    /* A later view inherits only committed runs, including nonzero offsets. */
    PMMPTE ptes = area->Segment->PrototypePte;
    for (SIZE_T i = start; i < start + pages;) {
        if (!ptes[i].u.Long) { ++i; continue; }
        SIZE_T run = i;
        while (i < start + pages && ptes[i].u.Long) ++i;
        RbtCommit(area, &ptes[run], i - run);
    }
    return STATUS_SUCCESS;
}

BOOLEAN NTAPI RbtStartSession(VOID)
{
    /* Each private image has exactly one session. Its control pages are
     * resident in this component, not mapped into a machine-wide directory. */
    static MM_SESSION_SPACE session;
    static DECLSPEC_ALIGN(PAGE_SIZE) UCHAR workingSet[PAGE_SIZE];
    ULONG id;
    MmSessionSpace = &session;
    MiSessionSpaceWs = workingSet;
    MmSessionBase = MiSessionViewStart = (PVOID)VIEWS;
    MmSessionViewSize = 16 << 20;
    MiSessionSpaceEnd = (PVOID)(VIEWS + MmSessionViewSize);
    /* The first four MiB above session space belong to guarded NT stacks. */
    MiSystemViewStart = (PVOID)0x8006400000ULL;
    MmSystemViewSize = 4 << 20;
    KeInitializeGuardedMutex(&MmSectionCommitMutex);
    KeInitializeGuardedMutex(&MmSectionBasedMutex);
    /* Keep top-down process stacks, TEBs and NLS above the based arena. */
    MmHighSectionBase = (PVOID)(LIMIT - (6 << 20) - 1);
    InitializeListHead(&MmWorkingSetExpansionHead);
    MiInitializeSessionWsSupport();
    MiInitializeSessionIds();
    return MiInitializeSystemSpaceMap(NULL) && NT_SUCCESS(MmSessionCreate(&id)) &&
           session.u.Flags.Initialized && session.SessionId == id && PsGetCurrentProcess()->ProcessInSession;
}
