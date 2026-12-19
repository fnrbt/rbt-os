/* One hosted NT image owns two logical children. Only the active child's
 * leaves are projected into the common aperture; no NT root becomes CR3. */
static PMMPTE resident_pte(PVOID address);
static void install_leaf(PMMPTE slot, MMPTE value);
static void exercise_children(void);
#include "../roots/roots.c"

#ifdef HOST_NATIVE_PROCESS
enum { UserSlot = 288, LeafCount = DataLast - DataFirst + 1 };
#else
enum { UserSlot = 284, LeafCount = 3 };
#endif
static unsigned scenario;
C_ASSERT((unsigned)Slots <= UserSlot && UserSlot + LeafCount <= 300);
PMMPTE MiHighestUserPte;
PVOID MiSessionImageStart, MiSessionImageEnd, MiSessionViewStart, MiSessionSpaceWs;
ULONG64 KeFeatureBits;
BOOLEAN NTAPI KeIsAttachedProcess(VOID) { grant_fail("unexpected guard page"); }
BOOLEAN NTAPI RtlTestBit(PRTL_BITMAP bitmap, ULONG index) { grant_fail("sparse database"); }

#ifdef HOST_NATIVE_PROCESS
/* A private executive image per instance, one resident processor. The PE
 * runtime owns the hardware GS base; kernel intrinsics use the local PCR. */
static PKIPCR cpu;
ROOTS_SYSV void roots_install_pcr(void *raw) { cpu = raw; }
unsigned long long processor_read(unsigned long offset)
{
    CHECK(cpu && offset <= sizeof(*cpu) - sizeof(ULONG64));
    ULONG64 value;
    RtlCopyMemory(&value, (PUCHAR)cpu + offset, sizeof(value));
    return value;
}
#else
/* RBT installs the private exchange page as the thread's GS prefix. */
ROOTS_SYSV void roots_install_pcr(void *raw)
{
    PKIPCR pcr = raw;
    PKIPCR prefix = (PKIPCR)0x8000030000ULL;
    pcr->Prcb.CurrentThread = &CONTAINING_RECORD(pcr, Space, pcr)->thread.Tcb;
    pcr->CurrentPrcb = &pcr->Prcb;
    RtlCopyMemory(prefix, pcr, FIELD_OFFSET(KIPCR, Prcb.CurrentThread) + sizeof(PKTHREAD));
}
#endif

static PUCHAR user_base(void) { return space->base + UserSlot * PAGE_SIZE; }
static PEPROCESS active(void)
{
    PEPROCESS child = (PEPROCESS)space->thread.Tcb.ApcState.Process;
    CHECK(child == &space->children[0] || child == &space->children[1]);
    return child;
}

static PMMPTE directory_entry(void)
{
    PVOID va = user_base();
    PMMPTE root = frame(active()->Pcb.DirectoryTableBase[0] >> PAGE_SHIFT);
    MMPTE top = root[MiAddressToPxi(va)];
    CHECK(top.u.Hard.Valid && top.u.Hard.Owner);
    MMPTE mid = frame(PFN_FROM_PTE(&top))[((ULONG_PTR)va >> 30) & 511];
    CHECK(mid.u.Hard.Valid && mid.u.Hard.Owner);
    return frame(PFN_FROM_PTE(&mid)) + MiAddressToPdi(va);
}

static PMMPTE leaves(void)
{
    PMMPTE entry = directory_entry();
    CHECK(entry->u.Hard.Valid && entry->u.Hard.Owner);
    return frame(PFN_FROM_PTE(entry)) + MiAddressToPti(user_base());
}

BOOLEAN resident_table_address(PVOID address)
{
    return (ULONG_PTR)address - (ULONG_PTR)leaves() < LeafCount * sizeof(MMPTE);
}

static PMMPTE resident_pte(PVOID address)
{
    if (resident_table_address(address)) return directory_entry();
    ULONG_PTR offset = (ULONG_PTR)address - (ULONG_PTR)user_base();
    CHECK(offset < LeafCount * PAGE_SIZE);
    return leaves() + (offset >> PAGE_SHIFT);
}

static void install_leaf(PMMPTE slot, MMPTE value)
{
    CHECK(resident_table_address(slot) && value.u.Hard.Valid && value.u.Hard.Owner && value.u.Hard.NoExecute);
    PFN_NUMBER data = PFN_FROM_PTE(&value);
    CHECK(data >= DataFirst && data <= DataLast);
    unsigned i = slot - leaves();
#ifdef HOST_NATIVE_PROCESS
    CHECK(i < LeafCount && value.u.Hard.Write);
#else
    CHECK(i < 2 && !!value.u.Hard.Write == (i == 0));
#endif
    CHECK(!grant_map(space->root, UserSlot + i, data, value.u.Hard.Write ? 3 : 1));
    *slot = value;
}

/* Seed just the resident user directory chain. Procsup built the root,
 * self map, shared kernel half and working set hierarchy before this point. */
static void prepare(PEPROCESS child, PFN_NUMBER pdpt)
{
    PVOID va = user_base();
    PMMPTE root = frame(child->Pcb.DirectoryTableBase[0] >> PAGE_SHIFT);
    PMMPTE top = root + MiAddressToPxi(va);
    CHECK(!top->u.Long && MiAddressToPti(va) + LeafCount <= PTE_PER_PAGE);
    MMPTE link = link_to(pdpt);
    link.u.Hard.Owner = 1;
    *top = link;
    link.u.Hard.PageFrameNumber = pdpt + 1;
    frame(pdpt)[((ULONG_PTR)va >> 30) & 511] = link;
    link.u.Hard.PageFrameNumber = pdpt + 2;
    frame(pdpt + 1)[MiAddressToPdi(va)] = link;
    PMMPFN table = &space->frames[pdpt + 2];
    table->u3.e1.PageLocation = ActiveAndValid;
    table->u3.e2.ReferenceCount = table->u2.ShareCount = 1;
    PMMPTE pt = frame(pdpt + 2) + MiAddressToPti(va);
#ifdef HOST_NATIVE_PROCESS
    for (unsigned j = 0; j < LeafCount; ++j) {
        MI_MAKE_SOFTWARE_PTE(&pt[j], MM_READWRITE);
    }
#else
    MI_MAKE_SOFTWARE_PTE(&pt[0], MM_READWRITE);
    MI_MAKE_SOFTWARE_PTE(&pt[1], MM_READONLY);
    ULONG protection = scenario == 6 ? MM_READONLY : MM_READWRITE;
    MI_MAKE_SOFTWARE_PTE(&pt[2], protection);
#endif
}

static void select_child(unsigned i)
{
    CHECK(!grant_drop(space->root, UserSlot, LeafCount));
    space->thread.Tcb.ApcState.Process = &space->children[i].Pcb;
    PMMPTE pt = leaves();
    MiHighestUserPte = pt + LeafCount - 1;
    for (unsigned j = 0; j < LeafCount; ++j)
        if (pt[j].u.Hard.Valid) install_leaf(pt + j, pt[j]);
}

unsigned resolve(void *address, unsigned write)
{
    PEPROCESS child = active();
    PMMPTE pte = resident_pte(address);
    CHECK(resident_table_address(pte) && !pte->u.Hard.Valid && write <= 1);
    MMPTE original = *pte;
    SIZE_T count = child->NumberOfPrivatePages;
    PFN_NUMBER available = MmAvailablePages;
    NTSTATUS status = DemandResolve(address, pte, write, child);
    CHECK(HostReadCr8() == PASSIVE_LEVEL && !MmPfnLock && !space->system_lock);
    CHECK(MmTotalFreeSystemPtes[SystemPteSpace] == SystemSlots);
    if (status != STATUS_PAGE_FAULT_DEMAND_ZERO) {
        CHECK(status == STATUS_ACCESS_VIOLATION || status == STATUS_NO_MEMORY);
        CHECK(pte->u.Long == original.u.Long && available == MmAvailablePages && count == child->NumberOfPrivatePages);
        return (unsigned)status;
    }
    CHECK(pte->u.Hard.Valid && available == MmAvailablePages + 1 && child->NumberOfPrivatePages == count + 1);
    PMMPFN pfn = &space->frames[PFN_FROM_PTE(pte)];
    CHECK(pfn->u4.PteFrame == PFN_FROM_PTE(directory_entry()) && pfn->PteAddress == pte);
    CHECK(pfn->OriginalPte.u.Long == original.u.Long && pfn->u2.ShareCount == 1);
    return 0;
}

static void exercise_children(void)
{
    prepare(&space->children[0], FirstUserPdpt);
    prepare(&space->children[1], SecondUserPdpt);
    /* RBT supplies zeroed frames. Keep a dirty reserve to exercise the
     * synchronous zeroing path, without needing an NT zero-page thread. */
    unsigned dirty = DataLast - 3;
    for (unsigned i = dirty; i <= DataLast; ++i)
        RtlFillMemory(frame(i), PAGE_SIZE, 0xbd);
    /* Remove the writable observers before delegating pages to ARM3. */
    CHECK(!grant_drop(space->root, AliasSlots + DataFirst - 1, DataLast - DataFirst + 1));
    KIRQL saved = MiAcquirePfnLock();
    for (unsigned i = DataFirst; i < dirty; ++i) MiInsertPageInList(&MmZeroedPageListHead, i);
    for (unsigned i = dirty; i <= DataLast; ++i) MiInsertPageInFreeList(i);
    MiReleasePfnLock(saved);
    arm_faults();
#ifdef HOST_NATIVE_PROCESS
    select_child(scenario & 1);
    launch_process(active(), &space->thread, user_base(), LeafCount * PAGE_SIZE, scenario);
    grant_fail("returned from native startup");
#else
    volatile UCHAR *rw = user_base(), *ro = rw + PAGE_SIZE;
    const unsigned offset = PAGE_SIZE - 17;
    for (unsigned i = 0; i < 2; ++i) {
        select_child(i);
        if (i == 0) rw[offset] = 0x39;
        else { CHECK(rw[offset] == 0); rw[offset] = 0x78; }
        CHECK(ro[0] == 0);
        for (unsigned j = 0; j < PAGE_SIZE; ++j) {
            CHECK(ro[j] == 0);
            CHECK(rw[j] == (j == offset ? (i ? 0x78 : 0x39) : 0));
        }
        CHECK(active()->NumberOfPrivatePages == 2);
    }
    select_child(0);
    CHECK(rw[offset] == 0x39 && ro[0] == 0);
    select_child(1);
    CHECK(rw[offset] == 0x78 && ro[0] == 0);
    CHECK(space->pcr.Prcb.MmDemandZeroCount == 4 && !MmAvailablePages);
    if (scenario != 4) {
        finish(scenario);
        if (scenario == 5) (void)rw[2 * PAGE_SIZE]; /* exhausted */
        if (scenario == 6) rw[2 * PAGE_SIZE] = 1; /* denied before allocation */
        if (scenario == 7) ro[0] = 1; /* present hardware protection */
        grant_fail("denied access returned");
    }
    CHECK(!grant_drop(space->root, UserSlot, LeafCount));
    space->thread.Tcb.ApcState.Process = &space->parent.Pcb;
#endif
}

unsigned run(unsigned mode)
{
    scenario = mode;
    roots_run(open_root());
    finish(mode);
    return 0;
}
