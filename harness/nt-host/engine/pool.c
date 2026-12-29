/* Supply ARM3 executive pool pages from this instance's precommitted grants. */
#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>

#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "projection.h"

#define RBT_POOL_BYTES (4u * 1024u * 1024u)
#define RBT_POOL_PAGES (RBT_POOL_BYTES / PAGE_SIZE)
#define RBT_POOL_WORDS ((RBT_POOL_PAGES + 31) / 32)
#define RBT_POOL_VIEW_BYTES (2u * RBT_POOL_BYTES)

typedef struct _RBT_POOL
{
    ULONG_PTR Base;
    RTL_BITMAP Free, Heads, Tails;
    ULONG FreeBits[RBT_POOL_WORDS];
    ULONG HeadBits[RBT_POOL_WORDS];
    ULONG TailBits[RBT_POOL_WORDS];
} RBT_POOL;

static RBT_POOL RbtPools[2];
static KSPIN_LOCK RbtPoolLock;
static BOOLEAN RbtPoolsReady;

static PVOID
RbtTakeRun(RBT_POOL *Pool, ULONG Pages)
{
    ULONG First = RtlFindSetBitsAndClear(&Pool->Free, Pages, 0);

    if (First == MAXULONG)
        return NULL;

    RtlSetBit(&Pool->Heads, First);
    RtlSetBit(&Pool->Tails, First + Pages - 1);
    return (PVOID)(Pool->Base + ((ULONG_PTR)First << PAGE_SHIFT));
}

static ULONG
RbtReturnRun(RBT_POOL *Pool, ULONG_PTR Address)
{
    ULONG First, Last, Pages;

    if ((Address & (PAGE_SIZE - 1)) || Address < Pool->Base ||
        Address - Pool->Base >= RBT_POOL_BYTES)
        return 0;

    First = (ULONG)((Address - Pool->Base) >> PAGE_SHIFT);
    if (!RtlCheckBit(&Pool->Heads, First))
        return 0;

    /* Every live head has a tail at or after it, before any later run's tail. */
    Last = RtlFindSetBits(&Pool->Tails, 1, First);
    Pages = Last - First + 1;
    RtlClearBit(&Pool->Heads, First);
    RtlClearBit(&Pool->Tails, Last);
    RtlSetBits(&Pool->Free, First, Pages);
    return Pages;
}

static BOOLEAN
RbtCheckPool(RBT_POOL *Pool, ULONG_PTR Base)
{
    PVOID First, Rest;

    Pool->Base = Base;
    RtlInitializeBitMap(&Pool->Free, Pool->FreeBits, RBT_POOL_PAGES);
    RtlInitializeBitMap(&Pool->Heads, Pool->HeadBits, RBT_POOL_PAGES);
    RtlInitializeBitMap(&Pool->Tails, Pool->TailBits, RBT_POOL_PAGES);
    RtlSetAllBits(&Pool->Free);
    RtlClearAllBits(&Pool->Heads);
    RtlClearAllBits(&Pool->Tails);

    First = RbtTakeRun(Pool, 2);
    Rest = RbtTakeRun(Pool, RBT_POOL_PAGES - 2);
    if (First != (PVOID)Base || Rest != (PVOID)(Base + 2 * PAGE_SIZE) ||
        RbtTakeRun(Pool, 1) ||
        RbtReturnRun(Pool, Base + 1) ||
        RbtReturnRun(Pool, Base + PAGE_SIZE) ||
        RbtReturnRun(Pool, Base + RBT_POOL_BYTES) ||
        RbtReturnRun(Pool, Base) != 2 ||
        RbtReturnRun(Pool, Base) ||
        RbtTakeRun(Pool, 3) ||
        RbtReturnRun(Pool, (ULONG_PTR)Rest) != RBT_POOL_PAGES - 2)
        return FALSE;

    return RbtTakeRun(Pool, RBT_POOL_PAGES) == First &&
           RbtReturnRun(Pool, Base) == RBT_POOL_PAGES;
}

static BOOLEAN
RbtCheckAliases(ULONG_PTR NonPaged, ULONG_PTR Paged, SIZE_T Offset)
{
    volatile UCHAR *Np = (volatile UCHAR *)(NonPaged + Offset);
    volatile UCHAR *Pp = (volatile UCHAR *)(Paged + Offset);
    const volatile UCHAR *NpAlias = (const volatile UCHAR *)(NonPaged + RBT_POOL_BYTES + Offset);
    const volatile UCHAR *PpAlias = (const volatile UCHAR *)(Paged + RBT_POOL_BYTES + Offset);
    UCHAR NpSaved = *Np, PpSaved = *Pp;
    UCHAR NpProbe = *NpAlias ^ 0xff, PpProbe = *PpAlias ^ 0xff;
    BOOLEAN Match;

    /* Observe simultaneous distinct writes; neither twin may alias the other donor. */
    if (NpProbe == PpProbe)
        PpProbe ^= 1;
    *Np = NpProbe;
    *Pp = PpProbe;
    Match = *NpAlias == NpProbe && *PpAlias == PpProbe;
    *Np = NpSaved;
    *Pp = PpSaved;
    return Match;
}

BOOLEAN NTAPI
RbtInitPools(PVOID NonPaged, SIZE_T NpBytes, PVOID Paged, SIZE_T PBytes)
{
    ULONG_PTR Np = (ULONG_PTR)NonPaged, Pp = (ULONG_PTR)Paged;

    if (RbtPoolsReady || !Np || !Pp || NpBytes != RBT_POOL_BYTES || PBytes != RBT_POOL_BYTES ||
        ((Np | Pp) & (PAGE_SIZE - 1)) ||
        Np > MAXULONG_PTR - (RBT_POOL_VIEW_BYTES - 1) ||
        Pp > MAXULONG_PTR - (RBT_POOL_VIEW_BYTES - 1) ||
        (Np < Pp ? Pp - Np : Np - Pp) < RBT_POOL_VIEW_BYTES)
        return FALSE;

    if (!RbtCheckAliases(Np, Pp, 0) || !RbtCheckAliases(Np, Pp, RBT_POOL_BYTES - 1) ||
        !RbtCheckPool(&RbtPools[NonPagedPool], Np) || !RbtCheckPool(&RbtPools[PagedPool], Pp))
        return FALSE;

    /* InitializePool sizes its tables from the grant; MmDeterminePoolType
     * uses inclusive bounds, so neither read-only twin is part of a pool. */
    MmNonPagedPoolStart = NonPaged;
    MmNonPagedPoolEnd = (PVOID)(Np + NpBytes - 1);
    MmSizeOfNonPagedPoolInBytes = MmMaximumNonPagedPoolInBytes = NpBytes;
    MmMaximumNonPagedPoolInPages = RBT_POOL_PAGES;
    MmPagedPoolStart = Paged;
    MmPagedPoolEnd = (PVOID)(Pp + PBytes - 1);
    MmSizeOfPagedPoolInBytes = PBytes;
    MmSizeOfPagedPoolInPages = RBT_POOL_PAGES;

    /* A page freed here goes back to its pool and to nobody else, so both pools
     * stay charged in full. Each twin maps the same pages again. */
    if (!RbtInitMemory(2 * RBT_POOL_PAGES))
        return FALSE;

    KeInitializeSpinLock(&RbtPoolLock);
    RbtPoolsReady = TRUE;
    return TRUE;
}

PVOID NTAPI
RbtAllocatePoolPages(POOL_TYPE PoolType, SIZE_T SizeInBytes)
{
    KIRQL OldIrql;
    PVOID Address;

    if (!RbtPoolsReady || !SizeInBytes || SizeInBytes > RBT_POOL_BYTES)
        return NULL;

    KeAcquireSpinLock(&RbtPoolLock, &OldIrql);
    Address = RbtTakeRun(&RbtPools[PoolType & BASE_POOL_TYPE_MASK],
                         (ULONG)BYTES_TO_PAGES(SizeInBytes));
    KeReleaseSpinLock(&RbtPoolLock, OldIrql);
    return Address;
}

ULONG NTAPI
RbtFreePoolPages(PVOID StartingVa)
{
    KIRQL OldIrql;
    ULONG Pages;

    if (!RbtPoolsReady)
        return 0;

    KeAcquireSpinLock(&RbtPoolLock, &OldIrql);
    Pages = RbtReturnRun(&RbtPools[NonPagedPool], (ULONG_PTR)StartingVa);
    if (!Pages)
        Pages = RbtReturnRun(&RbtPools[PagedPool], (ULONG_PTR)StartingVa);
    KeReleaseSpinLock(&RbtPoolLock, OldIrql);
    return Pages;
}
