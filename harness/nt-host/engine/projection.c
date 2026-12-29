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
extern VOID RbtReleaseGameSection(PCONTROL_AREA area);
extern NTSTATUS NTAPI RbtGrowUserStack(PVOID address);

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
    RbtReleaseGameSection(area);
    RbtReleaseCowSection(area);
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
    /* These pages already are the view's own copy. */
    if (protection == MM_WRITECOPY && RbtCowCopyArea(area)) protection = MM_READWRITE;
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

/* Sparse private memory. Range requests take two words: the first page, then
 * the operation, protection and length. The host applies each one entirely or
 * not at all, in the current root. */
#define SPARSE_START    0x20000000u
#define SPARSE_RESERVE  0x21u
#define SPARSE_COMMIT   0x22u
#define SPARSE_DECOMMIT 0x23u
#define SPARSE_RELEASE  0x24u
#define SPARSE_MAP      0x25000000u
#define SPARSE_PROTECT  0x26u
#define SPARSE_QUERY    0x27000000u
#define SPARSE_ALLOCATE 0x28u /* Reserve and commit. */
#define SPARSE_VPN      (RBT_SPARSE_BASE >> PAGE_SHIFT)
#define SPARSE_PAGES    (RBT_SPARSE_SIZE >> PAGE_SHIFT)
C_ASSERT(SPARSE_PAGES == 1u << 21);

enum { SPARSE_RW, SPARSE_RO, SPARSE_NOACCESS };

static NTSTATUS sparse_status(LONG64 reply)
{
    switch (reply) {
    case 0: return STATUS_SUCCESS;
    case 1: return STATUS_INVALID_PARAMETER;
    case 2: return STATUS_CONFLICTING_ADDRESSES;
    case 3: return STATUS_NO_MEMORY;
    case 4: return STATUS_NOT_COMMITTED;
    default: return STATUS_ACCESS_DENIED;
    }
}

static NTSTATUS sparse_range(ULONG op, ULONG_PTR vpn, SIZE_T pages, ULONG protection)
{
    ULONG_PTR page = vpn - SPARSE_VPN;
    if (vpn < SPARSE_VPN || page >= SPARSE_PAGES || !pages || pages > SPARSE_PAGES - page)
        return STATUS_INVALID_PARAMETER;
    LONG64 reply = RbtCall(SPARSE_START | (ULONG)page);
    if (!reply) reply = RbtCall(op << 24 | protection << 21 | (ULONG)(pages - 1));
    return sparse_status(reply);
}

/* The host has no guard state. A sparse VAD may have one guard page, enough
 * for a thread stack: the host denies all access to it, and the VAD keeps its
 * page number in a field that only section views use. Zero means none. */
static ULONG_PTR guard_page(PMMVAD vad)
{
    return (ULONG_PTR)vad->LastContiguousPte;
}

static VOID set_guard(PMMVAD vad, ULONG_PTR vpn)
{
    vad->LastContiguousPte = (PMMPTE)vpn;
}

/* Compare whole masks: MM_NOACCESS contains the MM_GUARDPAGE bit. */
#define SPARSE_GUARD (MM_READWRITE | MM_GUARDPAGE)

/* The pages now have the requested protection. */
static VOID update_guard(PMMVAD vad, ULONG_PTR first, ULONG_PTR last, ULONG mask)
{
    ULONG_PTR guard = guard_page(vad);
    if (mask == SPARSE_GUARD) set_guard(vad, first);
    else if (guard >= first && guard <= last) set_guard(vad, 0);
}

/* Data only: executable, copy-on-write and uncached pages have no encoding. */
static BOOLEAN host_protection(ULONG mask, PULONG protection)
{
    switch (mask) {
    case MM_READWRITE: *protection = SPARSE_RW; return TRUE;
    case MM_READONLY: *protection = SPARSE_RO; return TRUE;
    case MM_NOACCESS: *protection = SPARSE_NOACCESS; return TRUE;
    default: return FALSE;
    }
}

BOOLEAN RbtSparseProtection(ULONG mask)
{
    ULONG protection;
    return host_protection(mask, &protection);
}

static BOOLEAN range_protection(PMMVAD vad, ULONG_PTR first, ULONG_PTR last, ULONG mask, PULONG protection)
{
    if (mask != SPARSE_GUARD) return host_protection(mask, protection);
    ULONG_PTR guard = guard_page(vad);
    *protection = SPARSE_NOACCESS;
    return first == last && (!guard || guard == first);
}

/* The PAGE_* access of a page, or zero if it is only reserved, and how many
 * pages from there on share it. The run never leaves the VAD. */
static BOOLEAN sparse_run(PMMVAD vad, ULONG_PTR vpn, PULONG access, SIZE_T *pages)
{
    static const ULONG states[] = {0, PAGE_READWRITE, PAGE_READONLY, PAGE_NOACCESS};
    if (vpn < vad->StartingVpn || vpn > vad->EndingVpn ||
        vpn < SPARSE_VPN || vpn - SPARSE_VPN >= SPARSE_PAGES) return FALSE;
    LONG64 reply = RbtCall(SPARSE_QUERY | (ULONG)(vpn - SPARSE_VPN));
    if ((reply & ~0x7fffffLL) != 0x10000000) return FALSE;

    SIZE_T run = (SIZE_T)(reply & 0x1fffff) + 1, inside = vad->EndingVpn - vpn + 1;
    ULONG_PTR guard = guard_page(vad);
    *access = states[(reply >> 21) & 3];
    if (vpn == guard) {
        *access = PAGE_READWRITE | PAGE_GUARD;
        run = 1;
    } else if (vpn < guard && run > guard - vpn) run = guard - vpn;
    *pages = run < inside ? run : inside;
    return TRUE;
}

static VOID charge_process(SIZE_T pages)
{
    PEPROCESS process = PsGetCurrentProcess();
    process->CommitCharge += pages;
    if (process->CommitCharge > process->CommitChargePeak) process->CommitChargePeak = process->CommitCharge;
}

/* MiInsertVadEx has already charged a committed VAD, but not its process. */
NTSTATUS RbtSparseReserve(PMMVAD vad)
{
    ULONG protection;
    SIZE_T pages = vad->EndingVpn - vad->StartingVpn + 1;
    BOOLEAN commit = vad->u.VadFlags.MemCommit;
    if (!host_protection(vad->u.VadFlags.Protection, &protection)) return STATUS_INVALID_PAGE_PROTECTION;
    NTSTATUS status = sparse_range(commit ? SPARSE_ALLOCATE : SPARSE_RESERVE, vad->StartingVpn, pages,
                                   commit ? protection : 0);
    if (NT_SUCCESS(status) && commit) charge_process(pages);
    return status;
}

/* On failure the allocation is intact, so the VAD must stay in the tree. */
NTSTATUS RbtSparseRelease(PMMVAD vad)
{
    NTSTATUS status = sparse_range(SPARSE_RELEASE, vad->StartingVpn, vad->EndingVpn - vad->StartingVpn + 1, 0);
    if (!NT_SUCCESS(status)) return status;
    PsGetCurrentProcess()->CommitCharge -= vad->u.VadFlags.CommitCharge;
    vad->u.VadFlags.CommitCharge = 0;
    set_guard(vad, 0);
    return status;
}

/* Committing a committed page keeps its contents and changes its protection.
 * Only the pages that were merely reserved are charged. */
NTSTATUS RbtSparseCommit(PMMVAD vad, ULONG_PTR start, ULONG_PTR end, ULONG mask)
{
    ULONG_PTR first = start >> PAGE_SHIFT, last = end >> PAGE_SHIFT;
    SIZE_T count = last - first + 1, fresh = 0, pages;
    ULONG protection, access;
    BOOLEAN change = FALSE;
    if (!range_protection(vad, first, last, mask, &protection)) return STATUS_INVALID_PAGE_PROTECTION;
    for (ULONG_PTR vpn = first; vpn <= last; vpn += pages) {
        if (!sparse_run(vad, vpn, &access, &pages)) return STATUS_UNSUCCESSFUL;
        if (pages > last - vpn + 1) pages = last - vpn + 1;
        if (!access) fresh += pages;
        else if (access != MmProtectToValue[mask]) change = TRUE;
    }

    NTSTATUS status = STATUS_SUCCESS;
    if (fresh) {
        status = sparse_range(SPARSE_COMMIT, first, count, protection);
        if (!NT_SUCCESS(status)) return status;
        vad->u.VadFlags.CommitCharge += fresh;
        charge_process(fresh);
    }
    /* If this fails, the new pages stay committed and charged. */
    if (change) status = sparse_range(SPARSE_PROTECT, first, count, protection);
    if (NT_SUCCESS(status)) update_guard(vad, first, last, mask);
    return status;
}

/* Pages that are already reserved may be in the range, but were not charged. */
NTSTATUS RbtSparseDecommit(PMMVAD vad, ULONG_PTR start, ULONG_PTR end)
{
    ULONG_PTR first = start >> PAGE_SHIFT, last = end >> PAGE_SHIFT;
    SIZE_T committed = 0, pages;
    ULONG access;
    for (ULONG_PTR vpn = first; vpn <= last; vpn += pages) {
        if (!sparse_run(vad, vpn, &access, &pages)) return STATUS_UNSUCCESSFUL;
        if (pages > last - vpn + 1) pages = last - vpn + 1;
        if (access) committed += pages;
    }
    if (!committed) return STATUS_SUCCESS;
    NTSTATUS status = sparse_range(SPARSE_DECOMMIT, first, last - first + 1, 0);
    if (!NT_SUCCESS(status)) return status;
    vad->u.VadFlags.CommitCharge -= committed;
    PsGetCurrentProcess()->CommitCharge -= committed;
    update_guard(vad, first, last, 0);
    return status;
}

NTSTATUS RbtSparseProtect(PMMVAD vad, ULONG_PTR start, ULONG_PTR end, ULONG mask, PULONG old)
{
    ULONG_PTR first = start >> PAGE_SHIFT, last = end >> PAGE_SHIFT;
    SIZE_T pages;
    ULONG protection, access;
    *old = 0;
    if (!range_protection(vad, first, last, mask, &protection)) return STATUS_INVALID_PAGE_PROTECTION;
    for (ULONG_PTR vpn = first; vpn <= last; vpn += pages) {
        if (!sparse_run(vad, vpn, &access, &pages)) return STATUS_UNSUCCESSFUL;
        if (!access) return STATUS_NOT_COMMITTED;
        if (vpn == first) *old = access;
    }
    NTSTATUS status = sparse_range(SPARSE_PROTECT, first, last - first + 1, protection);
    if (NT_SUCCESS(status)) update_guard(vad, first, last, mask);
    return status;
}

ULONG RbtSparseQuery(PMMVAD vad, ULONG_PTR va, PULONG protect, PVOID *next)
{
    ULONG_PTR vpn = va >> PAGE_SHIFT;
    SIZE_T pages;
    if (!sparse_run(vad, vpn, protect, &pages)) {
        /* Do not let the caller retry every remaining page. */
        *protect = 0;
        pages = vad->EndingVpn - vpn + 1;
    }
    *next = (PVOID)((vpn + pages) << PAGE_SHIFT);
    return *protect ? MEM_COMMIT : MEM_RESERVE;
}

NTSTATUS RbtSparseFault(ULONG_PTR va, BOOLEAN write)
{
    PEPROCESS process = PsGetCurrentProcess();
    ULONG_PTR vpn = va >> PAGE_SHIFT;
    BOOLEAN owned = process->AddressCreationLock.Owner == KeGetCurrentThread();
    BOOLEAN guarded = FALSE;
    NTSTATUS status = STATUS_ACCESS_VIOLATION;
    ULONG access;
    SIZE_T pages;

    if (!owned) MmLockAddressSpace(&process->Vm);
    PMMVAD vad = process->VmDeleted ? NULL : MiLocateAddress((PVOID)va);
    if (vad && RbtSparse(vad) && sparse_run(vad, vpn, &access, &pages)) {
        if (access & PAGE_GUARD) {
            /* As in MiAccessCheck, only the thread's own process can grow a
             * stack. The guard is consumed whatever happens next. */
            if (!owned && !KeIsAttachedProcess()) {
                status = sparse_range(SPARSE_PROTECT, vpn, 1, SPARSE_RW);
                if (NT_SUCCESS(status)) {
                    set_guard(vad, 0);
                    guarded = TRUE;
                }
            }
        } else if (access == PAGE_READWRITE || (access == PAGE_READONLY && !write)) status = STATUS_SUCCESS;
    }
    if (!owned) MmUnlockAddressSpace(&process->Vm);
    if (!NT_SUCCESS(status)) return status;

    if (guarded) {
        /* This commits the next guard page, so it needs the lock released. */
        if (!KeGetCurrentThread()->Teb) return STATUS_GUARD_PAGE_VIOLATION;
        status = RbtGrowUserStack((PVOID)va);
        if (status != STATUS_PAGE_FAULT_GUARD_PAGE) return status;
    }
    switch (RbtCall(SPARSE_MAP | (ULONG)(vpn - SPARSE_VPN))) {
    case 0: return STATUS_SUCCESS;
    case 3: return STATUS_NO_MEMORY;
    default: return STATUS_ACCESS_VIOLATION;
    }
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
