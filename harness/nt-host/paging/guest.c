/* Freestanding Win64 component. The only authority is the request/reply
 * endpoint installed at launch. PFNs are one-based indices in its grant. */
#define SYSV __attribute__((sysv_abi))
#define REQUIRE(x) do { if (!(x)) grant_fail(#x); } while (0)
struct Root {
    EPROCESS process;
    unsigned mode;
    BOOLEAN lazy;
};
C_ASSERT(sizeof(struct Root) <= PAGE_SIZE);

static LONG64 request(ULONG word)
{
    LONG64 result;
    __asm__ volatile("syscall" : "=a"(result) : "a"(0x66ULL), "D"((ULONG64)word)
                     : "rcx", "r11", "memory", "cc");
    return result;
}

SYSV void grant_fail(const char *reason)
{
    UNREFERENCED_PARAMETER(reason);
    __asm__ volatile("syscall; ud2" : : "a"(0x62ULL), "D"(91ULL) : "rcx", "r11", "memory");
    __builtin_unreachable();
}

SYSV void *grant_base(struct Root *root)
{
    UNREFERENCED_PARAMETER(root);
    return (void *)0x8004000000ULL;
}

SYSV int grant_map(struct Root *root, unsigned slot, unsigned long long pfn, unsigned rights)
{
    if (slot >= 4096 || pfn >= 4096 || (rights != 1 && rights != 3)) return -1;
    unsigned op = rights | (root->lazy ? 8 : 0);
    return request((op << 24) | ((unsigned)pfn << 12) | slot) == 0 ? 0 : -1;
}

SYSV int grant_drop(struct Root *root, unsigned slot, unsigned count)
{
    UNREFERENCED_PARAMETER(root);
    if (slot >= 4096 || count >= 4096) return -1;
    return request(0x02000000 | (count << 12) | slot) == 0 ? 0 : -1;
}

SYSV void grant_flush(struct Root *root)
{
    UNREFERENCED_PARAMETER(root);
    /* A completed remap has already reloaded the BSP's user CR3. */
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
}

static void scenario(struct Root *root)
{
    KIRQL saved;
    root->lazy = TRUE;
    volatile UCHAR *a = MiMapPageInHyperSpace(&root->process, 1, &saved);
    REQUIRE(a[31] == 0);
    a[31] = 0xa5;
    MiUnmapPageInHyperSpace(&root->process, (PVOID)a, saved);
    volatile UCHAR *b = MiMapPageInHyperSpace(&root->process, 2, &saved);
    b[43] = 0x6b;
    REQUIRE(b[31] == 0);
    root->lazy = FALSE;
    PMMPTE pte = MiAddressToPte((PVOID)b);
    MMPTE next = *pte;
    next.u.Hard.PageFrameNumber = 1;
    REQUIRE(InterlockedExchangePte(pte, next.u.Long) != next.u.Long);
    REQUIRE(b[31] == 0xa5 && b[43] == 0);
    MiSetSystemCodeProtection(pte, pte, IMAGE_SCN_MEM_READ);
    REQUIRE(b[31] == 0xa5);
    REQUIRE(request(0x40000000) == -22); /* no forged fault records */
    REQUIRE(request(0x030040fe) == 1 && request(0x070010fe) == 1);
    REQUIRE(request(0x03001000 | 300) == 1 && request(0x02ffffff) == 1);
    REQUIRE(b[31] == 0xa5);
    if (root->mode != 2) {
        MiSetSystemCodeProtection(pte, pte, IMAGE_SCN_MEM_WRITE);
        b[0] = 0xc3;
        if (root->mode != 3) MiUnmapPageInHyperSpace(&root->process, (PVOID)b, saved);
    }
    REQUIRE(request(0x0f000000 | root->mode) == 0);
    if (root->mode == 1) (void)b[31];
    if (root->mode == 2) b[31] = 0;
    if (root->mode == 3) ((void (*)(void))b)();
    REQUIRE(root->mode == 0);
}

unsigned run(unsigned mode)
{
    /* Per-instance private exchange page, never a kernel pointer. */
    struct Root *root = (struct Root *)0x8000030000ULL;
    root->mode = mode;
    arm_enter(root, scenario);
    return 0;
}
