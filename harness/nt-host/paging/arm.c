/* The hosted target owns logical NT metadata only. One resident CPU per
 * process root; no concurrent access to the logical PTE array in this test. */
#define CHECK(x) do { if (!(x)) grant_fail(#x); } while (0)
#define ZERO_BASE (MI_HYPERSPACE_PTES + 1)
#define IMAGE_BASE (ZERO_BASE + MI_ZERO_PTES + 1)
#define SLOTS (IMAGE_BASE + 2)
C_ASSERT(SLOTS <= 300);

typedef struct {
    struct Root *root;
    PUCHAR base;
    KIRQL irql;
    MMPTE entries[SLOTS];
} Space;

/* Bind the backend to this instance's existing hyperspace anchor rather than
 * maintaining a host-wide table of processes or physical addresses. */
static Space *current(void)
{
    return CONTAINING_RECORD(MmFirstReservedMappingPte, Space, entries);
}

/* ARM3 also calls the valid-PTE writer for prototype entries in ordinary
 * memory. Only the registered leaf extent can change host translations. */
static BOOLEAN in_table(PMMPTE slot)
{
    return (ULONG_PTR)slot - (ULONG_PTR)current()->entries < sizeof(current()->entries);
}

static unsigned index_of(PMMPTE slot)
{
    ULONG_PTR bytes = (ULONG_PTR)slot - (ULONG_PTR)current()->entries;
    CHECK(in_table(slot) && bytes % sizeof(MMPTE) == 0);
    return bytes / sizeof(MMPTE);
}

PMMPTE RbtPte(PVOID address)
{
    ULONG_PTR page = ((ULONG_PTR)address - (ULONG_PTR)current()->base) >> PAGE_SHIFT;
    CHECK(page < SLOTS);
    return current()->entries + page;
}

PVOID RbtAddress(PMMPTE slot)
{
    return current()->base + index_of(slot) * PAGE_SIZE;
}

VOID RbtEraseRange(PMMPTE first, SIZE_T count)
{
    if (in_table(first)) {
        unsigned index = index_of(first);
        CHECK(count && count <= SLOTS - index);
        CHECK(!grant_drop(current()->root, index, (unsigned)count));
    } else CHECK(count == 1);
    for (SIZE_T i = 0; i < count; ++i) first[i].u.Long = 0;
}

VOID RbtStore(PMMPTE slot, MMPTE value)
{
    if (!in_table(slot)) {
        *slot = value;
        return;
    }
    unsigned index = index_of(slot);
    /* Both reserved ranges use the first entry as an allocation cursor. */
    CHECK(index != 0 && index != ZERO_BASE);
    if (value.u.Hard.Valid) {
        unsigned rights = 1 | (value.u.Hard.Write ? 2 : 0) | (value.u.Hard.NoExecute ? 0 : 4);
        CHECK(!grant_map(current()->root, index, value.u.Hard.PageFrameNumber, rights));
    } else if (slot->u.Hard.Valid) {
        CHECK(!grant_drop(current()->root, index, 1));
    }
    /* Publish only after the host has committed the mapping. Invalid entries
     * may still encode NT decommit, transition or pagefile state. */
    *slot = value;
}

ULONG64 RbtExchange(PMMPTE slot, ULONG64 value, BOOLEAN compare, ULONG64 expected)
{
    ULONG64 old = slot->u.Long;
    if (!compare || old == expected) {
        MMPTE next;
        next.u.Long = value;
        RbtStore(slot, next);
    }
    return old;
}

unsigned long long HostReadCr8(void) { return current()->irql; }
void HostWriteCr8(unsigned long long value) { current()->irql = (KIRQL)value; }
VOID RbtFlush(VOID) { grant_flush(current()->root); }
VOID NTAPI KeFlushEntireTb(BOOLEAN invalid, BOOLEAN all)
{
    CHECK(invalid && all);
    RbtFlush();
}
ULONG __cdecl DbgPrint(PCSTR message, ...) { grant_fail(message); }

PMMPFN MmPfnDatabase;
VOID NTAPI MiSetSystemCodeProtection(PMMPTE first, PMMPTE last, ULONG flags);

static void hyperspace(PEPROCESS process)
{
    KIRQL saved;
    PUCHAR first = NULL;
    /* Consume the real free-slot cursor and force the wrapped slot to name a
     * different frame. A stale alias would still contain the first byte. */
    for (unsigned i = 0; i <= MI_HYPERSPACE_PTES; ++i) {
        PUCHAR address = MiMapPageInHyperSpace(process, i == MI_HYPERSPACE_PTES ? 2 : 1, &saved);
        CHECK(saved == PASSIVE_LEVEL && current()->irql == DISPATCH_LEVEL);
        CHECK(MiPteToAddress(MiAddressToPte(address + 19)) == address);
        if (!i) {
            first = address;
            CHECK(*first == 0);
            *first = 0xb7;
        } else if (i == MI_HYPERSPACE_PTES) {
            CHECK(address == first && *address == 0);
            *address = 0x64;
        } else CHECK(*address == 0xb7);
        MiUnmapPageInHyperSpace(process, address, saved);
        CHECK(current()->irql == PASSIVE_LEVEL && !MiAddressToPte(address)->u.Long);
        if (!i || i == MI_HYPERSPACE_PTES) expect_access(address, 0, 0);
    }
}

static void zero_space(void)
{
    PMMPFN frames = MmPfnDatabase;
    frames[1].u1.Flink = (ULONG_PTR)&frames[2];
    frames[2].u1.Flink = LIST_HEAD;
    PUCHAR start = MiMapPagesInZeroSpace(&frames[1], 2);
    CHECK(start[0] == 0x64 && start[PAGE_SIZE] == 0xb7);
    start[0] = start[PAGE_SIZE] = 0;
    MiUnmapPagesInZeroSpace(start, 2);
    expect_access(start, 0, 0);
    expect_access(start + PAGE_SIZE, 0, 0);
    CHECK(!RbtPte(start)->u.Long && !RbtPte(start + PAGE_SIZE)->u.Long);
}

static void image_pages(PMMPTE data)
{
    MMPTE value;
    MI_MAKE_HARDWARE_PTE_KERNEL(&value, data, MM_READWRITE, 3);
    MMPTE prototype = {0};
    MI_WRITE_VALID_PTE(&prototype, value);
    PUCHAR ptr = RbtAddress(data);
    CHECK(prototype.u.Long == value.u.Long && !data->u.Long);
    expect_access(ptr, 0, 0);
    MI_WRITE_VALID_PTE(data, prototype);
    MI_ERASE_PTE(&prototype);
    *ptr = 0x3c;
    MiSetSystemCodeProtection(data, data, IMAGE_SCN_MEM_READ);
    CHECK(*ptr == 0x3c && !data->u.Hard.Write && data->u.Hard.NoExecute);
    expect_access(ptr, 1, 0);
    MiSetSystemCodeProtection(data, data, IMAGE_SCN_MEM_WRITE);
    expect_access(ptr, 1, 1);
    MI_WRITE_INVALID_PTE(data, MmDecommittedPte);
    CHECK(data->u.Long && data->u.Long == MmDecommittedPte.u.Long);
    expect_access(ptr, 0, 0);
    ULONG64 old = data->u.Long;
    CHECK(InterlockedCompareExchangePte(data, value.u.Long, 0) == old);
    expect_access(ptr, 0, 0);
    CHECK(InterlockedCompareExchangePte(data, value.u.Long, old) == old);
    CHECK(*ptr == 0x3c);
    CHECK(InterlockedExchangePte(data, 0) == value.u.Long);
    expect_access(ptr, 0, 0);

    PMMPTE text = data + 1;
    MI_MAKE_HARDWARE_PTE_KERNEL(&value, text, MM_READONLY, 4);
    MI_WRITE_VALID_PTE(text, value);
    MiSetSystemCodeProtection(text, text, IMAGE_SCN_MEM_EXECUTE | IMAGE_SCN_MEM_READ);
    CHECK(!text->u.Hard.Write && !text->u.Hard.NoExecute);
    CHECK(((int (*)(void))RbtAddress(text))() == 42);
    expect_access(RbtAddress(text), 1, 0);
    MI_ERASE_PTE(text);
    expect_access(RbtAddress(text), 0, 0);
}

static void run_mappings(struct Root *root)
{
    UNREFERENCED_PARAMETER(root);
    EPROCESS process = {0};
    MMPFN frames[5] = {0};
    MmPfnDatabase = frames;
    hyperspace(&process);
    zero_space();
    image_pages(current()->entries + IMAGE_BASE);
    MmPfnDatabase = NULL;
}

void arm_enter(struct Root *root, void (*scenario)(struct Root *))
{
    Space space = {.root = root, .base = grant_base(root)};
    MmFirstReservedMappingPte = space.entries;
    MiFirstReservedZeroingPte = space.entries + ZERO_BASE;
    MmFirstReservedMappingPte->u.Hard.PageFrameNumber = MI_HYPERSPACE_PTES;
    MiFirstReservedZeroingPte->u.Hard.PageFrameNumber = MI_ZERO_PTES;
    /* Upstream AMD64 starts with executable RW templates. Hyperspace and
     * zero-space are temporary data aliases and must never be executable. */
    ValidKernelPteLocal.u.Hard.NoExecute = ValidKernelPte.u.Hard.NoExecute = 1;
    scenario(root);
    MmFirstReservedMappingPte = MiFirstReservedZeroingPte = NULL;
}

void arm_run(struct Root *root)
{
    arm_enter(root, run_mappings);
}
