/* The executive owns sections, protections, commitment and VADs. This port
 * projects their pages into the calling component's private loan aperture.
 * One cooperative processor, no reschedule inside a grant transaction. */
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "projection.h"
#include "memory_budget.h"

#define APERTURE 0x8004000000ULL
#define VIEWS    0x8005000000ULL
#define LIMIT    0x800c000000ULL
/* The last grant backs the guarded system-stack arena. */
static PCONTROL_AREA grants[191];
static ULONG grantPages[RTL_NUMBER_OF(grants)];
extern LONG64 RbtCall(ULONG);
extern NTSTATUS NTAPI MmSessionCreate(PULONG);
extern VOID RbtReleaseGameSection(PCONTROL_AREA area);
extern NTSTATUS NTAPI RbtGrowUserStack(PVOID address);

/* NT's memory totals. Physical memory is what the host lets this instance have:
 * the two pools, granted for good before boot, and the two budgets. A page counts
 * as used and as committed from when the host charges it until it refunds it, so
 * available and committed pages always add up to the total. There are no frame
 * numbers to go with it: the PFN bounds stay empty. */
C_ASSERT(sizeof(BUDGET_GRANT) == 24);
static MEMORY_BUDGET sectionMemory, sparseMemory; /* Limits set once, by RbtTakeBudget. */
static SIZE_T residentMemory;

static VOID publish_memory(LONG committed)
{
    SIZE_T total = residentMemory + sectionMemory.Limit + sparseMemory.Limit;
    MmNumberOfPhysicalPages = (PFN_COUNT)total;
    MmTotalCommitLimit = total;
    SharedUserData->NumberOfPhysicalPages = (ULONG)total;
    MmAvailablePages = sectionMemory.Limit - sectionMemory.Used + sparseMemory.Limit - sparseMemory.Used;
    UpdateTotalCommittedPages(committed);
}

/* The host has already accepted the request. If it does not fit, the two disagree
 * about the limits or about who owns the pages. */
static VOID charge_memory(MEMORY_BUDGET *budget, SIZE_T pages)
{
    if (!budget_charge(budget, pages)) __builtin_trap();
    publish_memory((LONG)pages);
}

static VOID refund_memory(MEMORY_BUDGET *budget, SIZE_T pages)
{
    if (!budget_refund(budget, pages)) __builtin_trap();
    publish_memory(-(LONG)pages);
}

/* Touches only the record and this file's data: there is no PCR yet. */
BOOLEAN RbtTakeBudget(PVOID launch)
{
    return budget_take(launch, &sectionMemory, &sparseMemory);
}

BOOLEAN RbtInitMemory(SIZE_T resident)
{
    SIZE_T total;
    if (!budget_total(resident, sectionMemory.Limit, sparseMemory.Limit, &total)) return FALSE;
    residentMemory = resident;
    publish_memory((LONG)resident);
    return TRUE;
}

VOID RbtChargeSection(SIZE_T pages)
{
    charge_memory(&sectionMemory, pages);
}

/* A mapped copy-on-write view. The host charges a page when it gives the view its
 * own copy, and refunds them all with the view. It does not say whether a fault
 * made the copy or found one, so the pages are marked here. */
typedef struct COPY_VIEW {
    struct COPY_VIEW *Next;
    PEPROCESS Process;
    ULONG_PTR Vpn;
    SIZE_T Pages, Copied;
    ULONG Bits[];
} COPY_VIEW;
#define COPY_TAG 'pCbR'
static COPY_VIEW *copyViews;

static VOID count_copy(PEPROCESS process, ULONG_PTR vpn)
{
    COPY_VIEW *view = copyViews;
    while (view && (view->Process != process || vpn < view->Vpn || vpn - view->Vpn >= view->Pages)) view = view->Next;
    if (!view) __builtin_trap();
    if (!copy_mark(view->Bits, vpn - view->Vpn)) return;
    ++view->Copied;
    charge_memory(&sectionMemory, 1);
}

static VOID drop_copies(PEPROCESS process, ULONG_PTR vpn)
{
    for (COPY_VIEW **link = &copyViews; *link; link = &(*link)->Next) {
        COPY_VIEW *view = *link;
        if (view->Process != process || view->Vpn != vpn) continue;
        *link = view->Next;
        refund_memory(&sectionMemory, view->Copied);
        ExFreePoolWithTag(view, COPY_TAG);
        return;
    }
}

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
    grantPages[i] = count;
    charge_memory(&sectionMemory, count);
    return TRUE;
}

VOID RbtRelease(PCONTROL_AREA area)
{
    RbtReleaseGameSection(area);
    RbtReleaseCowSection(area);
    ULONG i = slot(area);
    if (i >= RTL_NUMBER_OF(grants) || RbtCall(0x14000000 | i << 16)) __builtin_trap();
    grants[i] = NULL;
    refund_memory(&sectionMemory, grantPages[i]);
}

static ULONG page(PVOID va)
{
    return (ULONG)(((ULONG_PTR)va - APERTURE) >> PAGE_SHIFT);
}

VOID RbtUnproject(PCONTROL_AREA area, PVOID va)
{
    if (RbtCall(0x13000000 | slot(area) << 16 | page(va))) __builtin_trap();
    drop_copies(PsGetCurrentProcess(), (ULONG_PTR)va >> PAGE_SHIFT);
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
    /* The host maps the section's own pages read-only, and lets RbtCowFault
     * replace them in this view, one at a time. */
    BOOLEAN copy = protection == MM_WRITECOPY && RbtCowMaster(area);
    if (!copy && protection != MM_READONLY && protection != MM_READWRITE) return STATUS_INVALID_PAGE_PROTECTION;
    COPY_VIEW *view = NULL;
    if (copy) {
        view = ExAllocatePoolZero(NonPagedPool, sizeof(*view) + COPY_WORDS(pages) * sizeof(view->Bits[0]), COPY_TAG);
        if (!view) return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (RbtCall((copy ? 0x19000000 : 0x10000000) | slot(area) << 16 |
                (protection == MM_READWRITE ? 0x8000 : 0) | page(va)) ||
        RbtCall(0x11000000 | (ULONG)start << 12 | (ULONG)(pages - 1))) {
        if (view) ExFreePoolWithTag(view, COPY_TAG);
        return STATUS_NO_MEMORY;
    }
    if (view) {
        view->Process = PsGetCurrentProcess();
        view->Vpn = base >> PAGE_SHIFT;
        view->Pages = pages;
        view->Next = copyViews;
        copyViews = view;
    }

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

/* The VAD says whether the view may be written, and the host whether this page is
 * still shared. Another thread may have been here first, which is success too. */
NTSTATUS RbtCowFault(ULONG_PTR va)
{
    PEPROCESS process = PsGetCurrentProcess();
    ULONG_PTR vpn = va >> PAGE_SHIFT;
    BOOLEAN owned = process->AddressCreationLock.Owner == KeGetCurrentThread();
    LONG64 reply = 1;
    if (va < VIEWS || va >= LIMIT) return STATUS_ACCESS_VIOLATION;

    if (!owned) MmLockAddressSpace(&process->Vm);
    PMMVAD vad = process->VmDeleted ? NULL : MiLocateAddress((PVOID)va);
    if (vad && vpn >= vad->StartingVpn && vpn <= vad->EndingVpn && !vad->u.VadFlags.PrivateMemory &&
        vad->u.VadFlags.VadType == VadNone && vad->ControlArea && vad->u.VadFlags.Protection == MM_WRITECOPY)
        reply = RbtCall(0x1a000000 | page((PVOID)va));
    if (reply == 0) count_copy(process, vpn);
    if (!owned) MmUnlockAddressSpace(&process->Vm);
    return reply == 0 ? STATUS_SUCCESS : reply == 3 ? STATUS_NO_MEMORY : STATUS_ACCESS_VIOLATION;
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
#define SPARSE_LOW_FLAG 0x00800000u
#define SPARSE_VPN      (RBT_SPARSE_BASE >> PAGE_SHIFT)
#define SPARSE_PAGES    (RBT_SPARSE_SIZE >> PAGE_SHIFT)
#define LOW_SPARSE_VPN  (RBT_LOW_SPARSE_BASE >> PAGE_SHIFT)
#define LOW_SPARSE_PAGES (RBT_LOW_SPARSE_SIZE >> PAGE_SHIFT)
C_ASSERT(SPARSE_PAGES == 1u << 21);
C_ASSERT(LOW_SPARSE_PAGES == 0x3F000u);

enum { SPARSE_RW, SPARSE_RO, SPARSE_NOACCESS };

static BOOLEAN sparse_translate(ULONG_PTR vpn, SIZE_T pages, PULONG out_page, PULONG out_flag)
{
    if (vpn >= LOW_SPARSE_VPN && vpn - LOW_SPARSE_VPN < LOW_SPARSE_PAGES) {
        ULONG_PTR p = vpn - LOW_SPARSE_VPN;
        if (!pages || pages > LOW_SPARSE_PAGES - p) return FALSE;
        *out_page = (ULONG)p;
        *out_flag = SPARSE_LOW_FLAG;
        return TRUE;
    }
    if (vpn >= SPARSE_VPN && vpn - SPARSE_VPN < SPARSE_PAGES) {
        ULONG_PTR p = vpn - SPARSE_VPN;
        if (!pages || pages > SPARSE_PAGES - p) return FALSE;
        *out_page = (ULONG)p;
        *out_flag = 0;
        return TRUE;
    }
    return FALSE;
}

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
    ULONG page, flag;
    if (!sparse_translate(vpn, pages, &page, &flag))
        return STATUS_INVALID_PARAMETER;
    LONG64 reply = RbtCall(SPARSE_START | flag | page);
    if (!reply) reply = RbtCall((op << 24) | flag | (protection << 21) | (ULONG)(pages - 1));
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
    ULONG page, flag;
    if (vpn < vad->StartingVpn || vpn > vad->EndingVpn || !sparse_translate(vpn, 1, &page, &flag)) return FALSE;
    LONG64 reply = RbtCall(SPARSE_QUERY | flag | page);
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

/* Sparse pages that the host has just committed, or given back. */
static VOID charge_process(SIZE_T pages)
{
    PEPROCESS process = PsGetCurrentProcess();
    process->CommitCharge += pages;
    if (process->CommitCharge > process->CommitChargePeak) process->CommitChargePeak = process->CommitCharge;
    charge_memory(&sparseMemory, pages);
}

static VOID refund_process(SIZE_T pages)
{
    PsGetCurrentProcess()->CommitCharge -= pages;
    refund_memory(&sparseMemory, pages);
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
    refund_process(vad->u.VadFlags.CommitCharge);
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
    refund_process(committed);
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
    ULONG page, flag;
    if (!sparse_translate(vpn, 1, &page, &flag)) return STATUS_ACCESS_VIOLATION;
    switch (RbtCall(SPARSE_MAP | flag | page)) {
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
