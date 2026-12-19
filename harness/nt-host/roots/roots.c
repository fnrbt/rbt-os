#define CHECK(x) do { if (!(x)) grant_fail(#x); } while (0)
#define UPPER (PXE_PER_PAGE / 2)
#define LOWER_LAST (UPPER - 1)
#define COLOR_COUNT 8
C_ASSERT(PAGE_SIZE == PageBytes);
C_ASSERT(HyperSlots == MI_HYPERSPACE_PTES + 1);
C_ASSERT(sizeof(MMPTE) * PXE_PER_PAGE == PAGE_SIZE);

typedef struct {
    struct Root *root;
    PUCHAR base;
    KIPCR pcr;
    KSPIN_LOCK system_lock;
    EPROCESS parent;
    EPROCESS children[2];
    ETHREAD thread;
    MMPFN frames[MaxPfn + 1];
    MMCOLOR_TABLES colors[FreePageList + 1][COLOR_COUNT];
    unsigned zeroes;
} Space;

#define space (CONTAINING_RECORD(KeGetPcr(), Space, pcr))
MMPTE HostedSystemPtes[SystemSlots];
static MMPTE hyper_ptes[HyperSlots];

/* Phase-0 allocator state is restricted to the four delegated PFNs.
 * No memory notifications, page trimming, or system threads are installed. */
PMMPFN MmPfnDatabase;
PFN_NUMBER MmLowestPhysicalPage = 1, MmHighestPhysicalPage = MaxPfn;
PFN_NUMBER MmAvailablePages, MmMinimumFreePages;
PFN_NUMBER MmLowMemoryThreshold = MaxPfn + 1, MmHighMemoryThreshold = MaxPfn + 2;
PKEVENT MiLowMemoryEvent, MiHighMemoryEvent;
KEVENT MmZeroingPageEvent;
KSPIN_LOCK MmPfnLock;
RTL_BITMAP MiPfnBitMap;
ULONG MmSecondaryColors = COLOR_COUNT, MmSecondaryColorMask = COLOR_COUNT - 1;
PMMCOLOR_TABLES MmFreePagesByColor[FreePageList + 1];
PVOID MmHyperSpaceEnd = (PVOID)HYPER_SPACE_END;
PMMWSL MmWorkingSetList = (PVOID)MI_WORKING_SET_LIST;

extern ULONG MmTotalFreeSystemPtes[MaximumPtePoolTypes];

static unsigned alias_slot(PMMPTE slot)
{
    ULONG_PTR system_offset = (ULONG_PTR)slot - (ULONG_PTR)HostedSystemPtes;
    if (system_offset < sizeof(HostedSystemPtes)) {
        CHECK(system_offset % sizeof(MMPTE) == 0);
        return system_offset / sizeof(MMPTE);
    }
    ULONG_PTR hyper_offset = (ULONG_PTR)slot - (ULONG_PTR)hyper_ptes;
    CHECK(hyper_offset >= sizeof(MMPTE) && hyper_offset < sizeof(hyper_ptes) &&
          hyper_offset % sizeof(MMPTE) == 0);
    return SystemSlots + hyper_offset / sizeof(MMPTE);
}

PVOID RbtAddress(PMMPTE slot)
{
    return space->base + alias_slot(slot) * PAGE_SIZE;
}

PMMPTE RbtPte(PVOID address)
{
    ULONG_PTR offset = (ULONG_PTR)address - (ULONG_PTR)space->base;
#ifdef ROOTS_WITH_LEAVES
    if (offset >= AliasSlots * PAGE_SIZE) return resident_pte(address);
#endif
    CHECK(offset < AliasSlots * PAGE_SIZE && offset % PAGE_SIZE == 0);
    unsigned index = offset / PAGE_SIZE;
    if (index < SystemSlots) return HostedSystemPtes + index;
    CHECK(index != SystemSlots);
    return hyper_ptes + (index - SystemSlots);
}

static PMMPTE frame(PFN_NUMBER pfn)
{
    CHECK(pfn && pfn <= MaxPfn);
    return (PMMPTE)(space->base + (AliasSlots + pfn - 1) * PAGE_SIZE);
}

PMMPTE RbtPxe(PVOID address)
{
    CHECK(address == NULL);
    return frame(ParentRoot);
}

static PFN_NUMBER writable_frame(MMPTE entry)
{
    /* NT's logical valid/write bits authorize this data alias, never host execute. */
    CHECK(entry.u.Hard.Valid && MI_IS_PAGE_WRITEABLE(&entry) && !entry.u.Hard.Owner && !entry.u.Hard.LargePage);
    return entry.u.Hard.PageFrameNumber;
}

VOID RbtStore(PMMPTE slot, MMPTE value)
{
    CHECK(!slot->u.Hard.Valid);
#ifdef ROOTS_WITH_LEAVES
    if (value.u.Hard.Owner) {
        install_leaf(slot, value);
        return;
    }
#endif
    CHECK(!grant_map(space->root, alias_slot(slot), writable_frame(value), GrantRead | GrantWrite));
    *slot = value;
}

VOID RbtEraseRange(PMMPTE first, SIZE_T count)
{
    unsigned index = alias_slot(first);
    unsigned limit = index < SystemSlots ? SystemSlots : AliasSlots;
    CHECK(count && count <= limit - index);
    CHECK(!grant_drop(space->root, index, count));
    RtlZeroMemory(first, count * sizeof(MMPTE));
}

void RbtInvalidate(PVOID address)
{
    PMMPTE slot = RbtPte(address);
    unsigned index = alias_slot(slot);
    CHECK(index < SystemSlots);
    roots_retarget(space->root, index, writable_frame(*slot));
}

VOID RbtFlush(VOID) { grant_flush(space->root); }
unsigned long long HostReadCr8(void) { return space->pcr.Irql; }
void HostWriteCr8(unsigned long long value) { space->pcr.Irql = (KIRQL)value; }

#ifndef ROOTS_WITH_LEAVES
VOID FASTCALL KeZeroPages(PVOID address, ULONG size)
{
    CHECK(size == PAGE_SIZE && HostReadCr8() == DISPATCH_LEVEL && !MmPfnLock);
    CHECK(alias_slot(RbtPte(address)) > SystemSlots);
    RtlZeroMemory(address, size);
    ++space->zeroes;
}
#endif

/* Report any attempt to use kernel facilities outside this hosted experiment. */
VOID NTAPI KeClearEvent(PRKEVENT event) { (void)event; grant_fail("memory threshold event"); }
LONG NTAPI KeSetEvent(PRKEVENT event, KPRIORITY increment, BOOLEAN wait)
{ (void)event; (void)increment; (void)wait; grant_fail("memory threshold or zeroing event"); }
VOID NTAPI MmRebalanceMemoryConsumers(VOID) { grant_fail("PFN pool exhausted"); }
VOID NTAPI KeBugCheckEx(ULONG code, ULONG_PTR a, ULONG_PTR b, ULONG_PTR c, ULONG_PTR d)
{ (void)code; (void)a; (void)b; (void)c; (void)d; grant_fail("native allocator bugcheck"); }
ULONG __cdecl DbgPrint(PCSTR message, ...) { grant_fail(message); }

static MMPTE link_to(PFN_NUMBER pfn)
{
    MMPTE entry = ValidKernelPte;
    entry.u.Hard.PageFrameNumber = pfn;
    return entry;
}

void roots_seed_parent(PVOID address)
{
    PMMPTE entries = address;
    entries[LOWER_LAST] = link_to(KernelA);
    for (unsigned i = UPPER; i < PXE_PER_PAGE; ++i)
        if (i % 3 != 2) entries[i] = link_to(i % 2 ? KernelA : KernelB);
    entries[MiAddressToPxi((PVOID)PXE_SELFMAP)] = link_to(ParentRoot);
}

static void sole_entry(PMMPTE table, unsigned index, PFN_NUMBER pfn)
{
    for (unsigned i = 0; i < PXE_PER_PAGE; ++i)
        CHECK(table[i].u.Long == (i == index ? link_to(pfn).u.Long : 0));
}

static void check_child(PFN_NUMBER pml4, PFN_NUMBER pdpt, PFN_NUMBER pd, PFN_NUMBER pt, PFN_NUMBER ws)
{
    const unsigned self = MiAddressToPxi((PVOID)PXE_SELFMAP);
    const unsigned hyper = MiAddressToPxi((PVOID)HYPER_SPACE);
    const unsigned working = MiAddressToPti(MmWorkingSetList);
    PMMPTE child = frame(pml4), parent = frame(ParentRoot);
    CHECK(self >= UPPER && hyper >= UPPER && self != hyper && working != 0);
    for (unsigned i = 0; i < PXE_PER_PAGE; ++i) {
        ULONG64 want = 0;
        if (i == self) want = link_to(pml4).u.Long;
        else if (i == hyper) want = link_to(pdpt).u.Long;
        else if (i >= UPPER) want = parent[i].u.Long;
        CHECK(child[i].u.Long == want);
    }
    CHECK(frame(child[self].u.Hard.PageFrameNumber) == child);
    PMMPTE hyper_pdpt = frame(child[hyper].u.Hard.PageFrameNumber);
    sole_entry(hyper_pdpt, 0, pd);
    PMMPTE hyper_pd = frame(hyper_pdpt[0].u.Hard.PageFrameNumber);
    sole_entry(hyper_pd, 0, pt);
    PMMPTE hyper_pt = frame(hyper_pd[0].u.Hard.PageFrameNumber);
    sole_entry(hyper_pt, working, ws);
    PUCHAR working_set = (PUCHAR)frame(hyper_pt[working].u.Hard.PageFrameNumber);
    CHECK(*working_set == ws && working_set[PAGE_SIZE - 1] == 0);
}

static void create_child(PEPROCESS process, PFN_NUMBER pml4, PFN_NUMBER pdpt, PFN_NUMBER ws, USHORT color)
{
    ULONG_PTR bases[] = {pml4 << PAGE_SHIFT, pdpt << PAGE_SHIFT};
    C_ASSERT(sizeof(process->Pcb.DirectoryTableBase) == sizeof(bases));
    RtlCopyMemory(process->Pcb.DirectoryTableBase, bases, sizeof(bases));
    unsigned before_zero = space->zeroes;
    PFN_NUMBER before_available = MmAvailablePages;
    process->NextPageColor = color;
    process->WorkingSetPage = ws;
    /* The upstream routine must clear the entire low half, not rely on prezeroed input. */
    RtlFillMemory(frame(pml4), PAGE_SIZE, 0xa5);
    *(PUCHAR)frame(ws) = (UCHAR)ws;
    CHECK(MiArchCreateProcessAddressSpace(process, bases));
    CHECK(process->NextPageColor == color + 2 && MmAvailablePages == before_available - 2);
#ifndef ROOTS_WITH_LEAVES
    CHECK(space->zeroes == before_zero + 1);
#endif
    CHECK(HostReadCr8() == PASSIVE_LEVEL);
    CHECK(MmTotalFreeSystemPtes[SystemPteSpace] == SystemSlots);
    roots_expect_guard(RbtAddress(HostedSystemPtes + SystemSlots - 1));
}

static void seed_allocator(void)
{
    MmPfnDatabase = space->frames;
    for (unsigned list = ZeroedPageList; list <= FreePageList; ++list) {
        MmFreePagesByColor[list] = space->colors[list];
        for (unsigned color = 0; color < COLOR_COUNT; ++color) {
            space->colors[list][color].Flink = LIST_HEAD;
            space->colors[list][color].Blink = (PVOID)LIST_HEAD;
        }
    }
    RtlFillMemory(frame(FirstPt), PAGE_SIZE, 0x39);
    RtlFillMemory(frame(SecondPd), PAGE_SIZE, 0x62);
    KIRQL saved = MiAcquirePfnLock();
    MiInsertPageInList(&MmZeroedPageListHead, FirstPd);
    MiInsertPageInFreeList(FirstPt);
    MiInsertPageInFreeList(SecondPd);
    MiInsertPageInList(&MmZeroedPageListHead, SecondPt);
    MiReleasePfnLock(saved);
    CHECK(MmAvailablePages == 4 && MmZeroedPageListHead.Total == 2 && MmFreePageListHead.Total == 2);
}

static void release_allocator(void)
{
    CHECK(!MmAvailablePages && !MmZeroedPageListHead.Total && !MmFreePageListHead.Total);
    KIRQL saved = MiAcquirePfnLock();
    for (PFN_NUMBER pfn = FirstPd; pfn <= SecondPt; ++pfn) MiInsertPageInFreeList(pfn);
    MiReleasePfnLock(saved);
    CHECK(MmAvailablePages == 4 && MmFreePageListHead.Total == 4);

    PMMPTE reserved = MiReserveSystemPtes(SystemSlots, SystemPteSpace);
    CHECK(reserved == HostedSystemPtes && !MmTotalFreeSystemPtes[SystemPteSpace]);
    CHECK(!MiReserveSystemPtes(1, SystemPteSpace));
    MiReleaseSystemPtes(reserved, SystemSlots, SystemPteSpace);
    CHECK(MmTotalFreeSystemPtes[SystemPteSpace] == SystemSlots && HostReadCr8() == PASSIVE_LEVEL);
}

void roots_run(struct Root *root)
{
    static Space context;
    context.pcr.Self = (PKPCR)&context.pcr;
    roots_install_pcr(&context.pcr);
    space->root = root;
    space->base = grant_base(root);
    space->pcr.CurrentPrcb = &space->pcr.Prcb;
    space->pcr.Prcb.CurrentThread = &space->thread.Tcb;
    space->thread.Tcb.ApcState.Process = &space->parent.Pcb;
    space->pcr.Prcb.LockQueue[LockQueuePfnLock].Lock = &MmPfnLock;
    space->pcr.Prcb.LockQueue[LockQueueSystemSpaceLock].Lock = &space->system_lock;

#ifdef ROOTS_WITH_LEAVES
    CHECK(!grant_map(root, AliasSlots, ParentRoot, GrantRead | GrantWrite));
    roots_seed_parent(space->base + AliasSlots * PAGE_SIZE);
#endif
    for (unsigned pfn = ParentRoot; pfn <= MaxPfn; ++pfn)
        CHECK(!grant_map(root, AliasSlots + pfn - 1, pfn, GrantRead | (pfn == ParentRoot ? 0 : GrantWrite)));
    MiInitializeSystemPtes(HostedSystemPtes, SystemSlots, SystemPteSpace);
    MmFirstReservedMappingPte = hyper_ptes;
    hyper_ptes[0].u.Hard.PageFrameNumber = MI_HYPERSPACE_PTES;
    seed_allocator();

    /* Cover fallback allocation of both the PD and the PT, in separate children. */
    create_child(&space->children[0], FirstRoot, FirstPdpt, FirstWs, 1);
    check_child(FirstRoot, FirstPdpt, FirstPd, FirstPt, FirstWs);
    frame(FirstRoot)[LOWER_LAST] = link_to(FirstWs);
    create_child(&space->children[1], SecondRoot, SecondPdpt, SecondWs, 3);
    check_child(SecondRoot, SecondPdpt, SecondPd, SecondPt, SecondWs);
    CHECK(frame(FirstRoot)[LOWER_LAST].u.Long == link_to(FirstWs).u.Long);
    CHECK(frame(ParentRoot)[LOWER_LAST].u.Long == link_to(KernelA).u.Long);
    CHECK(frame(ParentRoot)[MiAddressToPxi((PVOID)PXE_SELFMAP)].u.Long == link_to(ParentRoot).u.Long);
    CHECK(frame(FirstRoot)[MiAddressToPxi((PVOID)PXE_SELFMAP)].u.Long == link_to(FirstRoot).u.Long);
    CHECK(((PUCHAR)frame(FirstWs))[0] == FirstWs && ((PUCHAR)frame(SecondWs))[0] == SecondWs);
    /* An inherited upper entry in either child names the same backing as the parent. */
    PMMPTE shared = frame(frame(ParentRoot)[UPPER].u.Hard.PageFrameNumber);
    shared[19].u.Long = 0x3456;
    CHECK(frame(frame(FirstRoot)[UPPER].u.Hard.PageFrameNumber)[19].u.Long == 0x3456);
    CHECK(frame(frame(SecondRoot)[UPPER].u.Hard.PageFrameNumber)[19].u.Long == 0x3456);

#ifdef ROOTS_WITH_LEAVES
    exercise_children();
#endif
    release_allocator();
    CHECK(!grant_drop(root, AliasSlots, MaxPfn));
    MmFirstReservedMappingPte = NULL;
    MmPfnDatabase = NULL;
    space->root = NULL;
    space->base = NULL;
}
