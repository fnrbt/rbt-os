/* One resident logical address space and one CPU per Linux identity. Page
 * tables, the PFN database and the process/thread objects cannot page out. */
#define CHECK(x) do { if (!(x)) grant_fail(#x); } while (0)

C_ASSERT(DemandPage == PAGE_SIZE);
C_ASSERT(DEMAND_RESOLVED == (ULONG)STATUS_PAGE_FAULT_DEMAND_ZERO);
C_ASSERT(DEMAND_DENIED == (ULONG)STATUS_ACCESS_VIOLATION);
C_ASSERT(DEMAND_EXHAUSTED == (ULONG)STATUS_NO_MEMORY);

static struct Root *root;
static PUCHAR base;
static KIPCR pcr;
static KSPIN_LOCK system_pte_lock;
static EPROCESS process;
static ETHREAD thread;
static MMPTE entries[SlotCount], resident_table;
static MMPFN frames[FrameTable + 1];
static MMCOLOR_TABLES zero_color = { .Flink = LIST_HEAD, .Blink = (PVOID)LIST_HEAD };
static MMCOLOR_TABLES free_color = { .Flink = LIST_HEAD, .Blink = (PVOID)LIST_HEAD };

PMMPTE MiHighestUserPte = &entries[SlotExhausted];
PMMPFN MmPfnDatabase = frames;
PFN_NUMBER MmLowestPhysicalPage = FrameWritable, MmHighestPhysicalPage = FrameTable;
PFN_NUMBER MmAvailablePages;
PFN_NUMBER MmMinimumFreePages;
PFN_NUMBER MmLowMemoryThreshold = FrameTable + 1, MmHighMemoryThreshold = FrameTable + 2;
PKEVENT MiLowMemoryEvent, MiHighMemoryEvent;
KEVENT MmZeroingPageEvent;
KSPIN_LOCK MmPfnLock;
ULONG64 KeFeatureBits; /* No optional hosted CPU features advertised. */
RTL_BITMAP MiPfnBitMap; /* Dense fixture; all PFNs through the upper bound have entries. */
ULONG MmSecondaryColors = 1, MmSecondaryColorMask;
PMMCOLOR_TABLES MmFreePagesByColor[FreePageList + 1] = {
    [ZeroedPageList] = &zero_color, [FreePageList] = &free_color
};
PVOID MiSessionImageStart, MiSessionImageEnd, MiSessionViewStart, MiSessionSpaceWs;

PMMPTE DemandPteBase(VOID) { return entries; }

static unsigned slot_of(PMMPTE pte)
{
    ULONG_PTR delta = (ULONG_PTR)pte - (ULONG_PTR)entries;
    CHECK(delta < sizeof(entries) && delta % sizeof(*pte) == 0);
    return delta / sizeof(*pte);
}

PMMPTE RbtPte(PVOID address)
{
    ULONG_PTR delta = (ULONG_PTR)address - (ULONG_PTR)base;
    if (delta < SlotCount * PAGE_SIZE)
        return entries + (delta >> PAGE_SHIFT);
    if (MI_IS_PAGE_TABLE_ADDRESS(address))
        return &resident_table;
    grant_fail("PTE lookup outside the resident fixture");
}

PVOID RbtAddress(PMMPTE pte)
{
    return base + slot_of(pte) * PAGE_SIZE;
}

VOID RbtStore(PMMPTE pte, MMPTE value)
{
    unsigned slot = slot_of(pte);
    if (value.u.Hard.Valid)
    {
        CHECK(value.u.Hard.Owner == (slot < SlotSystem));
        CHECK(value.u.Hard.NoExecute);
        CHECK(!grant_map(root, slot, value.u.Hard.PageFrameNumber, value.u.Hard.Write ? 3 : 1));
    }
    else if (pte->u.Hard.Valid)
        CHECK(!grant_drop(root, slot, 1));
    *pte = value;
}

VOID RbtEraseRange(PMMPTE first, SIZE_T count)
{
    unsigned slot = slot_of(first);
    CHECK(slot >= SlotSystem && count && count <= SlotCount - slot);
    CHECK(!grant_drop(root, slot, count));
    for (SIZE_T i = 0; i < count; ++i)
        first[i].u.Long = 0;
}

VOID RbtFlush(VOID) { grant_flush(root); }
unsigned long long HostReadCr8(void) { return pcr.Irql; }
void HostWriteCr8(unsigned long long value)
{
    CHECK(value == DISPATCH_LEVEL || value == PASSIVE_LEVEL);
    pcr.Irql = (KIRQL)value;
}

/* Link-only paths outside the resident UP fixture: never pretend they worked. */
VOID NTAPI KeBugCheckEx(ULONG code, ULONG_PTR p1, ULONG_PTR p2, ULONG_PTR p3, ULONG_PTR p4)
{
    grant_fail("unexpected NT bugcheck");
}
ULONG __cdecl DbgPrint(PCSTR message, ...) { grant_fail(message); }
BOOLEAN NTAPI KeIsAttachedProcess(VOID) { grant_fail("guard page path"); }
VOID NTAPI KeClearEvent(PRKEVENT event) { grant_fail("memory threshold event"); }
LONG NTAPI KeSetEvent(PRKEVENT event, KPRIORITY increment, BOOLEAN wait) { grant_fail("memory threshold event"); }
VOID NTAPI MmRebalanceMemoryConsumers(VOID) { grant_fail("memory rebalance path"); }
BOOLEAN NTAPI RtlTestBit(PRTL_BITMAP bitmap, ULONG index) { grant_fail("sparse PFN database"); }
PVOID NTAPI MiMapPageInHyperSpace(PEPROCESS owner, PFN_NUMBER page, PKIRQL irql) { grant_fail("hyperspace zeroing path"); }
VOID NTAPI MiUnmapPageInHyperSpace(PEPROCESS owner, PVOID address, KIRQL irql) { grant_fail("hyperspace zeroing path"); }

void demand_init(struct Root *grant_root)
{
    CHECK(!root);
    root = grant_root;
    base = grant_base(root);
    pcr.Self = (PKPCR)&pcr;
    pcr.CurrentPrcb = &pcr.Prcb;
    pcr.Prcb.CurrentThread = &thread.Tcb;
    pcr.Prcb.LockQueue[LockQueuePfnLock].Lock = &MmPfnLock;
    pcr.Prcb.LockQueue[LockQueueSystemSpaceLock].Lock = &system_pte_lock;
    thread.Tcb.ApcState.Process = &process.Pcb;
    demand_install_pcr(&pcr);

    /* The synthetic parent is permanently resident, not a delegated data frame. */
    resident_table.u.Hard.Valid = 1;
    resident_table.u.Hard.PageFrameNumber = FrameTable;
    frames[FrameTable].u3.e1.PageLocation = ActiveAndValid;
    frames[FrameTable].u3.e2.ReferenceCount = frames[FrameTable].u2.ShareCount = 1;
    MI_MAKE_SOFTWARE_PTE(&entries[SlotWritable], MM_READWRITE);
    MI_MAKE_SOFTWARE_PTE(&entries[SlotReadOnly], MM_READONLY);
    MI_MAKE_SOFTWARE_PTE(&entries[SlotExhausted], MM_READWRITE);

    /* AMD64's default kernel template is executable; the temporary zeroing
     * alias is data only and must be accepted as such by the provider. */
    ValidKernelPte.u.Hard.NoExecute = 1;
    MiInitializeSystemPtes(entries + SlotSystem, SlotCount - SlotSystem, SystemPteSpace);
    KIRQL saved = MiAcquirePfnLock();
    MiInsertPageInFreeList(FrameWritable);
    MiInsertPageInFreeList(FrameReadOnly);
    MiReleasePfnLock(saved);
    CHECK(MmAvailablePages == 2 && pcr.Irql == PASSIVE_LEVEL);
}

unsigned demand_fault(void *address, unsigned write)
{
    PMMPTE pte = RbtPte(address);
    unsigned slot = slot_of(pte);
    CHECK(slot < SlotSystem && write <= 1 && pcr.Irql == PASSIVE_LEVEL);
    MMPTE original = *pte;
    PFN_NUMBER available = MmAvailablePages;
    SIZE_T private_pages = process.NumberOfPrivatePages;
    ULONG faults = pcr.Prcb.MmDemandZeroCount;
    NTSTATUS status = DemandResolve(address, pte, (BOOLEAN)write, &process);
    CHECK(pcr.Irql == PASSIVE_LEVEL && !MmPfnLock && !system_pte_lock);
    CHECK(MmTotalFreeSystemPtes[SystemPteSpace] == SlotCount - SlotSystem);
    CHECK(!entries[SlotSystem].u.Hard.Valid && !entries[SlotSystem + 1].u.Hard.Valid);
    if (status == STATUS_PAGE_FAULT_DEMAND_ZERO)
    {
        CHECK(slot == SlotWritable || slot == SlotReadOnly);
        CHECK(pte->u.Hard.Valid && pte->u.Hard.Owner && pte->u.Hard.NoExecute);
        CHECK(!!pte->u.Hard.Write == (slot == SlotWritable));
        CHECK(!!pte->u.Hard.Dirty == (slot == SlotWritable));
        PFN_NUMBER page = PFN_FROM_PTE(pte);
        CHECK(page == (slot == SlotWritable ? FrameWritable : FrameReadOnly));
        PMMPFN pfn = &frames[page];
        CHECK(pfn->PteAddress == pte && pfn->OriginalPte.u.Long == original.u.Long);
        CHECK(pfn->u3.e2.ReferenceCount == 1 && pfn->u2.ShareCount == 1);
        CHECK(pfn->u3.e1.PageLocation == ActiveAndValid && pfn->u4.PteFrame == FrameTable);
        CHECK(frames[FrameTable].u2.ShareCount == 2 + private_pages);
        CHECK(MmAvailablePages + 1 == available);
        CHECK(process.NumberOfPrivatePages == private_pages + 1 && pcr.Prcb.MmDemandZeroCount == faults + 1);
    }
    else
    {
        CHECK(status == STATUS_ACCESS_VIOLATION || status == STATUS_NO_MEMORY);
        CHECK(pte->u.Long == original.u.Long && MmAvailablePages == available);
        CHECK(process.NumberOfPrivatePages == private_pages && pcr.Prcb.MmDemandZeroCount == faults);
    }
    return (unsigned)status;
}
