#pragma once
/* NT's physical, available and committed pages (projection.c). RbtTakeBudget comes
 * first and consumes the host's launch record. RbtInitMemory gives the pages of both
 * pools and comes before every other charge. If either is FALSE, boot must stop. */
BOOLEAN RbtTakeBudget(PVOID launch);
BOOLEAN RbtInitMemory(SIZE_T resident);
VOID RbtChargeSection(SIZE_T pages);

BOOLEAN RbtBack(PCONTROL_AREA area);
VOID RbtRelease(PCONTROL_AREA area);
VOID RbtUnproject(PCONTROL_AREA area, PVOID va);
VOID RbtCommit(PCONTROL_AREA area, PMMPTE first, SIZE_T pages);
NTSTATUS RbtProject(PCONTROL_AREA area, PVOID va, SIZE_T start, SIZE_T pages, ULONG protection);

/* Views and sections of CowFs files (cow_section.h). The two BOOLEAN hooks for a
 * view return FALSE, and do nothing, if it is not of such a file. */
BOOLEAN RbtCowMaster(PCONTROL_AREA area);
VOID RbtReleaseCowSection(PCONTROL_AREA area);
VOID RbtCowUnmapped(PCONTROL_AREA area);
BOOLEAN RbtFlushCowView(PEPROCESS process, PVOID *base, PSIZE_T size, PIO_STATUS_BLOCK iosb, NTSTATUS *status);
BOOLEAN RbtProtectCowView(PMMVAD vad, ULONG protection, PULONG old, NTSTATUS *status);

/* A write to a present page of the current process. Gives the page a private copy
 * if it is in a PAGE_WRITECOPY view, and fails for any other. Takes the address
 * creation lock itself, unless this thread already has it. */
NTSTATUS RbtCowFault(ULONG_PTR va);

/* Private data of an external process, backed on demand by the host. The VAD
 * tree owns addresses and commit charge; the host owns per-page state. */
#define RBT_SPARSE_BASE 0x8100000000ULL
#define RBT_SPARSE_END  0x8300000000ULL
#define RBT_SPARSE_SIZE (RBT_SPARSE_END - RBT_SPARSE_BASE)

/* Sub-4 GiB private low-VA sparse window in PML4[0] (PDPT[2] PDE[8..511], 1008 MiB). */
#define RBT_LOW_SPARSE_BASE 0x81000000ULL
#define RBT_LOW_SPARSE_END  0xC0000000ULL
#define RBT_LOW_SPARSE_SIZE (RBT_LOW_SPARSE_END - RBT_LOW_SPARSE_BASE)

FORCEINLINE BOOLEAN RbtLowSparseAddress(ULONG_PTR va)
{
    return va >= RBT_LOW_SPARSE_BASE && va < RBT_LOW_SPARSE_END;
}

FORCEINLINE BOOLEAN RbtHighSparseAddress(ULONG_PTR va)
{
    return va >= RBT_SPARSE_BASE && va < RBT_SPARSE_END;
}

FORCEINLINE BOOLEAN RbtSparseAddress(ULONG_PTR va)
{
    return RbtLowSparseAddress(va) || RbtHighSparseAddress(va);
}

/* Decided by address, not by RbtExternalProcess: a dying process loses its
 * external mark with its last image view, perhaps before its private VADs. */
FORCEINLINE BOOLEAN RbtSparse(PMMVAD vad)
{
    return vad->u.VadFlags.PrivateMemory && RbtSparseAddress(vad->StartingVpn << PAGE_SHIFT);
}

/* Does [start, end) touch either sparse range? */
FORCEINLINE BOOLEAN RbtSparseOverlap(PVOID start, PVOID end)
{
    return ((ULONG_PTR)start < RBT_SPARSE_END && (ULONG_PTR)end > RBT_SPARSE_BASE) ||
           ((ULONG_PTR)start < RBT_LOW_SPARSE_END && (ULONG_PTR)end > RBT_LOW_SPARSE_BASE);
}

/* Where to put a private VAD first, and which fallback ranges to try next. */
#define RBT_PLACE_SPARSE         1u
#define RBT_PLACE_FALLBACK       2u
#define RBT_PLACE_LOW            4u
#define RBT_PLACE_APERTURE_FIRST 8u
ULONG RbtPlacePrivate(PMMVAD vad, ULONG_PTR base, SIZE_T size, ULONG_PTR highest, ULONG_PTR alignment);

/* The caller holds the address creation lock and is attached to the owner.
 * Ranges are inclusive and lie inside the VAD. Protections are MM_* masks. */
BOOLEAN RbtSparseProtection(ULONG mask);
NTSTATUS RbtSparseReserve(PMMVAD vad);
NTSTATUS RbtSparseRelease(PMMVAD vad);
NTSTATUS RbtSparseCommit(PMMVAD vad, ULONG_PTR start, ULONG_PTR end, ULONG mask);
NTSTATUS RbtSparseDecommit(PMMVAD vad, ULONG_PTR start, ULONG_PTR end);
NTSTATUS RbtSparseProtect(PMMVAD vad, ULONG_PTR start, ULONG_PTR end, ULONG mask, PULONG old);
ULONG RbtSparseQuery(PMMVAD vad, ULONG_PTR va, PULONG protect, PVOID *next);
/* Takes the address creation lock itself, unless this thread already has it. */
NTSTATUS RbtSparseFault(ULONG_PTR va, BOOLEAN write);
