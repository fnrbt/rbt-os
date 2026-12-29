/* ARM3 owns kernel-stack lifetime and its small-stack cache. The private
 * component owns one sparse, writable stack loan, separate from NT views. */
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "projection.h"

#define STACK_START 0x8006000000ULL
#define STACK_END   0x8006400000ULL
#define LOAN_START  0x8004000000ULL
#define STACK_GRANT 191u
#define STACK_COUNT ((ULONG)((STACK_END - STACK_START) / SLOT_SIZE))
#define SLOT_PAGES  (1u + KERNEL_LARGE_STACK_SIZE / PAGE_SIZE)
#define SLOT_SIZE   (SLOT_PAGES * PAGE_SIZE)
#define LOAN_PAGES  (STACK_COUNT * SLOT_PAGES)
#define VIEW_PAGE   ((ULONG)((STACK_START - LOAN_START) >> PAGE_SHIFT))

C_ASSERT(STACK_START + LOAN_PAGES * PAGE_SIZE <= STACK_END);
C_ASSERT(KERNEL_LARGE_STACK_SIZE % PAGE_SIZE == 0 && KERNEL_STACK_SIZE % PAGE_SIZE == 0);
C_ASSERT(LOAN_PAGES <= 4096 && VIEW_PAGE < 0x4000);

/* The first page of each slot is never populated. Both stack sizes start
 * immediately above it, so a recycled large stack cannot spoil a guard.
 * Grants cannot depopulate a subrange: keep the populated prefix and scrub
 * the body on release. Cached small stacks stay in use until actually freed.
 * One cooperative NT CPU, with no NT reschedule during the loan operations. */
static struct {
    UCHAR Populated;
    BOOLEAN InUse;
} slots[STACK_COUNT];

extern LONG64 RbtCall(ULONG);

SIZE_T NTAPI RbtKernelStackSize(BOOLEAN large)
{
    return large ? MmLargeStackSize : KERNEL_STACK_SIZE;
}

static BOOLEAN reserve_stack_view(VOID)
{
    return !RbtCall(0x10008000u | (STACK_GRANT << 16) | VIEW_PAGE) &&
           !RbtCall(0x11000000u | (LOAN_PAGES - 1));
}

BOOLEAN NTAPI RbtInitStacks(VOID)
{
    if (MmLargeStackSize < KERNEL_STACK_SIZE || MmLargeStackSize > KERNEL_LARGE_STACK_SIZE ||
        MmLargeStackSize % PAGE_SIZE) return FALSE;

    if (RbtCall(0x12000000u | (STACK_GRANT << 16) | LOAN_PAGES)) return FALSE;
    if (!reserve_stack_view()) {
        if (RbtCall(0x14000000u | (STACK_GRANT << 16))) __builtin_trap();
        return FALSE;
    }

    /* The host has allocated the whole arena, whichever stacks are in use. */
    RbtChargeSection(LOAN_PAGES);
    InitializeSListHead(&MmDeadStackSListHead);
    return TRUE;
}

PVOID NTAPI RbtAllocateStack(BOOLEAN large)
{
    ULONG i = 0;
    while (i < STACK_COUNT && slots[i].InUse) ++i;
    if (i == STACK_COUNT) {
        if (PsInitialSystemProcess) DbgPrint("NT stack arena full: %lu slots\n", i);
        return NULL;
    }

    ULONG pages = (ULONG)(RbtKernelStackSize(large) >> PAGE_SHIFT);
    ULONG first = i * SLOT_PAGES + 1; /* skip the permanent guard */
    ULONG old = slots[i].Populated;
    if (pages > old) {
        if (RbtCall(0x15000000u | STACK_GRANT << 16) ||
            RbtCall(0x11000000u | ((first + old) << 12) | (pages - old - 1))) __builtin_trap();
        slots[i].Populated = (UCHAR)pages;
    }
    slots[i].InUse = TRUE;
    return (PVOID)(STACK_START + ((ULONG_PTR)(first + pages) << PAGE_SHIFT));
}

VOID NTAPI RbtFreeStack(PVOID base, BOOLEAN large)
{
    SIZE_T size = RbtKernelStackSize(large);
    ULONG_PTR bottom = (ULONG_PTR)base - size;
    ULONG_PTR offset = bottom - (STACK_START + PAGE_SIZE);
    if (offset >= LOAN_PAGES * PAGE_SIZE || offset % SLOT_SIZE) __builtin_trap();
    ULONG i = (ULONG)(offset / SLOT_SIZE);
    if (!slots[i].InUse) __builtin_trap();

    RtlZeroMemory((PVOID)bottom, size);
    slots[i].InUse = FALSE;
}

NTSTATUS NTAPI RbtGrowStack(PKTHREAD thread, PVOID stackPointer, ULONG growSize)
{
    ULONG_PTR base = (ULONG_PTR)thread->StackBase;
    ULONG_PTR bottom = base - RbtKernelStackSize(thread->LargeStack);
    ULONG_PTR pointer = (ULONG_PTR)stackPointer;

    /* Every allocated stack is committed to bottom. Grow checks available
     * space, rather than populating memory or allowing access to the guard. */
    if (pointer > base || pointer < bottom || growSize > pointer - bottom)
        return STATUS_STACK_OVERFLOW;
    thread->StackLimit = bottom;
    return STATUS_SUCCESS;
}

#define PROVE(test) do { \
    if (!(test)) { \
        DbgPrint("RBT stack proof:%u: %s\n", (unsigned)__LINE__, #test); \
        return FALSE; \
    } \
} while (0)

static ULONG sample(ULONG identity, ULONG stack, ULONG page)
{
    return 0x53000000u | ((identity & 0xff) << 16) | (stack << 8) | page;
}

static BOOLEAN markers_zero(ULONG_PTR bottom, SIZE_T size)
{
    for (ULONG p = 0; p < size / PAGE_SIZE; ++p) {
        volatile ULONG *page = (volatile ULONG *)(bottom + p * PAGE_SIZE);
        if (page[0] || page[PAGE_SIZE / sizeof(*page) - 1]) return FALSE;
    }
    return TRUE;
}

static VOID drain_dead_stacks(VOID)
{
    PSLIST_ENTRY entry;
    while ((entry = InterlockedPopEntrySList(&MmDeadStackSListHead)) != NULL)
        RbtFreeStack(entry + 1, FALSE);
}

static BOOLEAN prove_limit(PVOID base, SIZE_T size, BOOLEAN large)
{
    KTHREAD thread;
    ULONG_PTR bottom = (ULONG_PTR)base - size;
    thread.StackBase = base;
    thread.StackLimit = (ULONG_PTR)base - KERNEL_STACK_SIZE;
    thread.LargeStack = large;
    PROVE(RbtGrowStack(&thread, base, (ULONG)size) == STATUS_SUCCESS);
    PROVE(thread.StackLimit == bottom);
    PROVE(RbtGrowStack(&thread, base, (ULONG)size + 1) == STATUS_STACK_OVERFLOW);
    PROVE(RbtGrowStack(&thread, (PVOID)(bottom - 1), 0) == STATUS_STACK_OVERFLOW);
    PROVE(thread.StackLimit == bottom);
    return TRUE;
}

/* Run before PsInitSystem, with an empty native cache and no live loan stack.
 * Prove writable independent pages and check the reserved lower page of each
 * stack is outside both its grow limit and every other stack's body. RBT does
 * not resume this component from an intentional hardware guard fault. */
BOOLEAN NTAPI RbtProveStacks(ULONG identity)
{
    PVOID bases[STACK_COUNT];
    for (ULONG i = 0; i < STACK_COUNT; ++i) {
        BOOLEAN large = !(i & 1);
        SIZE_T size = RbtKernelStackSize(large);
        bases[i] = MmCreateKernelStack(large, 0);
        ULONG_PTR top = (ULONG_PTR)bases[i], bottom = top - size;
        PROVE(bases[i] && !(top % PAGE_SIZE) && bottom >= STACK_START + PAGE_SIZE && top <= STACK_END);
        for (ULONG j = 0; j < i; ++j) {
            ULONG_PTR other = (ULONG_PTR)bases[j];
            SIZE_T otherSize = RbtKernelStackSize(!(j & 1));
            PROVE(bottom >= other + PAGE_SIZE || other - otherSize >= top + PAGE_SIZE);
        }
        for (ULONG p = 0; p < size / PAGE_SIZE; ++p) {
            volatile ULONG *page = (volatile ULONG *)(bottom + p * PAGE_SIZE);
            page[0] = sample(identity, i, p);
            page[PAGE_SIZE / sizeof(*page) - 1] = ~page[0];
        }
    }
    PROVE(MmCreateKernelStack(TRUE, 0) == NULL);

    for (ULONG i = 0; i < STACK_COUNT; ++i) {
        SIZE_T size = RbtKernelStackSize(!(i & 1));
        ULONG_PTR bottom = (ULONG_PTR)bases[i] - size;
        for (ULONG p = 0; p < size / PAGE_SIZE; ++p) {
            volatile ULONG *page = (volatile ULONG *)(bottom + p * PAGE_SIZE);
            ULONG value = sample(identity, i, p);
            PROVE(page[0] == value && page[PAGE_SIZE / sizeof(*page) - 1] == ~value);
        }
    }
    PROVE(prove_limit(bases[0], RbtKernelStackSize(TRUE), TRUE));
    PROVE(prove_limit(bases[1], KERNEL_STACK_SIZE, FALSE));

    /* The native cache retains the small stack and its untouched contents;
     * a GUI allocation must not consume that undersized cached stack. */
    if (MmMaximumDeadKernelStacks) {
        MmDeleteKernelStack(bases[1], FALSE);
        PROVE(MmCreateKernelStack(TRUE, 0) == NULL);
        PROVE(MmCreateKernelStack(FALSE, 0) == bases[1]);
        PROVE(*(volatile ULONG *)((PUCHAR)bases[1] - KERNEL_STACK_SIZE) == sample(identity, 1, 0));
    }

    /* Reuse the only free slot across sizes. The lower bound and its guard
     * stay fixed; marker words from the original large stack must be gone. */
    PVOID largeBase = bases[0];
    SIZE_T largeSize = RbtKernelStackSize(TRUE);
    ULONG_PTR bottom = (ULONG_PTR)largeBase - largeSize;
    MmDeleteKernelStack(largeBase, TRUE);
    PVOID smallBase = MmCreateKernelStack(FALSE, 0);
    PROVE((ULONG_PTR)smallBase == bottom + KERNEL_STACK_SIZE);
    PROVE(markers_zero(bottom, KERNEL_STACK_SIZE));
    PROVE(prove_limit(smallBase, KERNEL_STACK_SIZE, FALSE));
    MmDeleteKernelStack(smallBase, FALSE);
    drain_dead_stacks();

    bases[0] = MmCreateKernelStack(TRUE, 0);
    PROVE(bases[0] == largeBase);
    PROVE(markers_zero(bottom, largeSize));

    for (ULONG i = 0; i < STACK_COUNT; ++i) MmDeleteKernelStack(bases[i], !(i & 1));
    drain_dead_stacks();
    for (ULONG i = 0; i < STACK_COUNT; ++i) PROVE(!slots[i].InUse);

    /* No stack is live yet. Reset the view so the proof leaves no present
     * stack PTEs behind; the executive retains the same scrubbed backing. */
    PROVE(RbtCall(0x13000000u | (STACK_GRANT << 16) | VIEW_PAGE) == 0);
    RtlZeroMemory(slots, sizeof(slots));
    PROVE(reserve_stack_view());
    return TRUE;
}
