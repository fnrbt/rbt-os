/* Native image VADs for the client images already resident in RBT grants. */
#include <ntoskrnl.h>
#include "client.h"
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>

typedef struct _RBT_IMAGE_BINDING
{
    PSECTION Section;
    ULONG_PTR Base;
    SIZE_T GrantSize;
    SIZE_T ViewSize;
} RBT_IMAGE_BINDING;

/* Bind once on the System worker, before process creation. The section
 * reference and immutable RO/NX mirror both live for this private root. */
static RBT_IMAGE_BINDING Images[RbtImageCount];

NTSTATUS NTAPI
RbtBindImage(ULONG Slot, HANDLE SectionHandle, PVOID Base, SIZE_T Size)
{
    ULONG_PTR Start = (ULONG_PTR)Base;
    ULONG_PTR Highest = (ULONG_PTR)MM_HIGHEST_VAD_ADDRESS;
    SIZE_T Extent = 0;
    PSECTION Section;
    PMM_IMAGE_SECTION_OBJECT Image;
    NTSTATUS Status;
    ULONG i;

    /* A fixed image base must meet the native 64-KiB placement constraint,
     * even though the mirror is supplied in pages. */
    if (Slot >= RTL_NUMBER_OF(Images) || !Start || !Size ||
        (Start & (MM_VIRTMEM_GRANULARITY - 1)) || (Size & (PAGE_SIZE - 1)) ||
        Highest > (ULONG_PTR)MM_HIGHEST_USER_ADDRESS ||
        Start > Highest || Size > Highest - Start)
        return STATUS_INVALID_PARAMETER;

    if (Images[Slot].Section)
        return STATUS_OBJECT_NAME_COLLISION;

    for (i = 0; i < RTL_NUMBER_OF(Images); ++i)
    {
        if (Images[i].Section && Start < Images[i].Base + Images[i].GrantSize &&
            Images[i].Base < Start + Size)
            return STATUS_CONFLICTING_ADDRESSES;
    }

    Status = ObReferenceObjectByHandle(SectionHandle,
                                       SECTION_MAP_READ | SECTION_MAP_EXECUTE,
                                       MmSectionObjectType, KernelMode,
                                       (PVOID *)&Section, NULL);
    if (!NT_SUCCESS(Status))
        return Status;

    Status = STATUS_INVALID_IMAGE_FORMAT;
    if (!MiIsRosSectionObject(Section) || !Section->u.Flags.Image)
        goto Reject;

    Image = (PMM_IMAGE_SECTION_OBJECT)Section->Segment;
    if (Image->ImageInformation.Machine != IMAGE_FILE_MACHINE_AMD64 ||
        !!(Image->ImageInformation.ImageCharacteristics & IMAGE_FILE_DLL) != (Slot != RbtImageCsrss) ||
        (Start != (ULONG_PTR)Image->BasedAddress &&
         (Image->ImageInformation.ImageCharacteristics & IMAGE_FILE_RELOCS_STRIPPED)) ||
        !Image->NrSegments || Image->Segments[0].Image.VirtualAddress != 0)
        goto Reject;

    /* MmMapViewOfSection maps every native segment, ignoring the input view
     * size for images. Bound those segments before it can insert any VAD. */
    Status = STATUS_INVALID_VIEW_SIZE;
    if (Image->ImageInformation.ImageFileSize > Size)
        goto Reject;

    for (i = 0; i < Image->NrSegments; ++i)
    {
        ULONG_PTR Offset = Image->Segments[i].Image.VirtualAddress;
        ULONGLONG Length = Image->Segments[i].Length.QuadPart;

        if ((Offset & (PAGE_SIZE - 1)) || !Length || (Length & (PAGE_SIZE - 1)) ||
            Offset > Size || Length > Size - Offset)
            goto Reject;
        Extent = max(Extent, Offset + (SIZE_T)Length);
    }

    Images[Slot] = (RBT_IMAGE_BINDING){Section, Start, Size, Extent};
    return STATUS_SUCCESS;

Reject:
    ObDereferenceObject(Section);
    return Status;
}

static const RBT_IMAGE_BINDING *
FindImageBinding(PVOID SectionObject, ULONG FirstSlot)
{
    for (ULONG Slot = FirstSlot; Slot < RTL_NUMBER_OF(Images); ++Slot)
    {
        if (Images[Slot].Section && Images[Slot].Section == SectionObject)
            return &Images[Slot];
    }
    return NULL;
}

static NTSTATUS
MapImageBinding(const RBT_IMAGE_BINDING *Binding,
                PEPROCESS Process,
                PVOID *BaseAddress,
                ULONG_PTR ZeroBits,
                SIZE_T CommitSize,
                PLARGE_INTEGER SectionOffset,
                PSIZE_T ViewSize,
                SECTION_INHERIT InheritDisposition,
                ULONG AllocationType,
                ULONG Protect)
{
    PVOID MappedBase;
    SIZE_T MappedSize = 0;
    NTSTATUS Status;

    if (!Binding)
        return STATUS_ACCESS_DENIED;

    MappedBase = (PVOID)Binding->Base;
    if (*BaseAddress && *BaseAddress != MappedBase)
        return STATUS_CONFLICTING_ADDRESSES;
    if (ZeroBits || CommitSize || *ViewSize || (SectionOffset && SectionOffset->QuadPart))
        return STATUS_INVALID_PARAMETER;

    Status = MmMapViewOfSection(Binding->Section, Process, &MappedBase, ZeroBits,
                                CommitSize, SectionOffset, &MappedSize,
                                InheritDisposition, AllocationType, Protect);
    if (!NT_SUCCESS(Status))
        return Status;

    if (MappedBase != (PVOID)Binding->Base || MappedSize != Binding->ViewSize ||
        (Status != STATUS_SUCCESS && Status != STATUS_IMAGE_NOT_AT_BASE))
    {
        Status = MmUnmapViewOfSection(Process, MappedBase);
        return NT_SUCCESS(Status) ? STATUS_CONFLICTING_ADDRESSES : Status;
    }

    /* Only the exact non-executable mirror is accepted. PE export lookup
     * uses RVAs; the separate executable view still needs relocation. */
    *BaseAddress = MappedBase;
    *ViewSize = MappedSize;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI
RbtMapImage(PVOID SectionObject,
            PEPROCESS Process,
            PVOID *BaseAddress,
            ULONG_PTR ZeroBits,
            SIZE_T CommitSize,
            PLARGE_INTEGER SectionOffset,
            PSIZE_T ViewSize,
            SECTION_INHERIT InheritDisposition,
            ULONG AllocationType,
            ULONG Protect)
{
    return MapImageBinding(FindImageBinding(SectionObject, 0), Process, BaseAddress,
                           ZeroBits, CommitSize, SectionOffset, ViewSize,
                           InheritDisposition, AllocationType, Protect);
}

NTSTATUS NTAPI
RbtMapKnownDll(PVOID SectionObject, PEPROCESS Process, PVOID *BaseAddress, PSIZE_T ViewSize)
{
    /* Only the exact section object bound in a named slot may be relayed. */
    return MapImageBinding(FindImageBinding(SectionObject, RBT_FIRST_KNOWN_DLL),
                           Process, BaseAddress, 0, 0, NULL, ViewSize, ViewShare, 0, PAGE_READWRITE);
}

BOOLEAN NTAPI
RbtIsImageMirror(PMEMORY_AREA Area)
{
    ULONG_PTR Start = MA_GetStartingAddress(Area);
    ULONG i;

    if (Area->Type != MEMORY_AREA_SECTION_VIEW || Area->VadNode.u.VadFlags.VadType != VadImageMap)
        return FALSE;

    for (i = 0; i < RTL_NUMBER_OF(Images); ++i)
    {
        const RBT_IMAGE_BINDING *Binding = &Images[i];
        PMM_IMAGE_SECTION_OBJECT Image;
        ULONG j;

        if (!Binding->Section || Start < Binding->Base || Start - Binding->Base >= Binding->ViewSize)
            continue;

        Image = (PMM_IMAGE_SECTION_OBJECT)Binding->Section->Segment;
        for (j = 0; j < Image->NrSegments; ++j)
        {
            PMM_SECTION_SEGMENT Segment = &Image->Segments[j];
            if (Area->SectionData.Segment == Segment)
                return Start - Binding->Base == Segment->Image.VirtualAddress &&
                       MA_GetEndingAddress(Area) - Start == (SIZE_T)Segment->Length.QuadPart;
        }
    }

    return FALSE;
}
