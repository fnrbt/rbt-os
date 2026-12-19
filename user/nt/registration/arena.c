/* Back the hosted executive pool with two precommitted RW grants. */
#include <ntoskrnl.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>

#define RBT_POOL_BYTES (4 * 1024 * 1024)
#define RBT_POOL_PAGES (RBT_POOL_BYTES / PAGE_SIZE)

C_ASSERT(RBT_POOL_PAGES <= MAXUSHORT);

typedef struct _RBT_POOL_ARENA
{
    ULONG_PTR Base;
    RTL_BITMAP InUse;
    ULONG Bits[(RBT_POOL_PAGES + 31) / 32];
    USHORT RunPages[RBT_POOL_PAGES]; /* Nonzero only at allocation starts. */
} RBT_POOL_ARENA;

/* One cooperative processor per hosted image. No operation here yields or
 * can be interrupted by a pool caller, so bitmap and extent updates serialize. */
static RBT_POOL_ARENA PoolArenas[2];

static VOID
BindArena(RBT_POOL_ARENA *Arena, ULONG_PTR Base)
{
    RtlInitializeBitMap(&Arena->InUse, Arena->Bits, RBT_POOL_PAGES);
    RtlClearAllBits(&Arena->InUse);
    Arena->Base = Base;
}

BOOLEAN NTAPI
RbtBindPoolPages(PVOID NonPaged, SIZE_T NonPagedBytes, PVOID Paged, SIZE_T PagedBytes)
{
    ULONG_PTR NonPagedBase = (ULONG_PTR)NonPaged, PagedBase = (ULONG_PTR)Paged;
    ULONG_PTR NonPagedEnd, PagedEnd;

    if (PoolArenas[NonPagedPool].Base || !NonPagedBase || !PagedBase ||
        NonPagedBytes != RBT_POOL_BYTES || PagedBytes != RBT_POOL_BYTES ||
        ((NonPagedBase | PagedBase) & (PAGE_SIZE - 1)) ||
        NonPagedBase > MAXULONG_PTR - (NonPagedBytes - 1) ||
        PagedBase > MAXULONG_PTR - (PagedBytes - 1))
        return FALSE;

    NonPagedEnd = NonPagedBase + (NonPagedBytes - 1);
    PagedEnd = PagedBase + (PagedBytes - 1);
    if (NonPagedBase <= PagedEnd && PagedBase <= NonPagedEnd)
        return FALSE;

    BindArena(&PoolArenas[NonPagedPool], NonPagedBase);
    BindArena(&PoolArenas[PagedPool], PagedBase);

    /* MmDeterminePoolType uses inclusive bounds; InitializePool sizes its
     * trackers using the nonpaged grant size. Neither includes the RO aliases. */
    MmNonPagedPoolStart = NonPaged;
    MmNonPagedPoolEnd = (PVOID)NonPagedEnd;
    MmSizeOfNonPagedPoolInBytes = NonPagedBytes;
    MmPagedPoolStart = Paged;
    MmPagedPoolEnd = (PVOID)PagedEnd;
    MmSizeOfPagedPoolInBytes = PagedBytes;
    return TRUE;
}

PVOID NTAPI
RbtAllocatePoolPages(POOL_TYPE Type, SIZE_T Bytes)
{
    RBT_POOL_ARENA *Arena = &PoolArenas[Type & BASE_POOL_TYPE_MASK];
    ULONG Count, Index;

    if (!Arena->Base || !Bytes || Bytes > RBT_POOL_BYTES)
        return NULL;

    Count = (ULONG)BYTES_TO_PAGES(Bytes);
    Index = RtlFindClearBitsAndSet(&Arena->InUse, Count, 0);
    if (Index == MAXULONG)
        return NULL;

    Arena->RunPages[Index] = (USHORT)Count;
    return (PVOID)(Arena->Base + ((ULONG_PTR)Index << PAGE_SHIFT));
}

ULONG NTAPI
RbtFreePoolPages(PVOID Base)
{
    ULONG_PTR Address = (ULONG_PTR)Base;
    ULONG Slot;

    if (!PoolArenas[NonPagedPool].Base || (Address & (PAGE_SIZE - 1)))
        return 0;

    for (Slot = 0; Slot < RTL_NUMBER_OF(PoolArenas); ++Slot)
    {
        RBT_POOL_ARENA *Arena = &PoolArenas[Slot];
        if (Address >= Arena->Base && Address - Arena->Base < RBT_POOL_BYTES)
        {
            ULONG Index = (ULONG)((Address - Arena->Base) >> PAGE_SHIFT);
            ULONG Count = Arena->RunPages[Index];

            if (!Count)
                return 0;

            Arena->RunPages[Index] = 0;
            RtlClearBits(&Arena->InUse, Index, Count);
            return Count;
        }
    }
    return 0;
}
