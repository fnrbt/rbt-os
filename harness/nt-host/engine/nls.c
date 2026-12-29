#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "volume.h"
#include "documents.h"
#include "game_window.h"
#ifdef RBT_CAPDLLS
#include "rbtcap.h"
#endif

/* Installed files are immutable, contiguous extents of the G: disk. Only files
 * opened there with read access have one. */
extern BOOLEAN RbtInstallExtent(PFILE_OBJECT file, PLARGE_INTEGER size, PULONG lba);
extern NTSTATUS RbtGameTransfer(BOOLEAN profile, BOOLEAN write, ULONG lba, ULONG count, PVOID bytes);

/* In cow_section.h. NtCreateSection has its own path for CowFs files, with shared
 * pages. Only the kernel's sections of them, made from a file object, come here. */
extern BOOLEAN RbtCowDataSize(PFILE_OBJECT file, PULONG length);
extern NTSTATUS RbtReadCowFile(PFILE_OBJECT file, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb);

C_ASSERT(RGW_PAGE == PAGE_SIZE);
C_ASSERT(RGW_GRANULARITY == MM_VIRTMEM_GRANULARITY);

/* A G: section owns one unused page and this record; its views are separate
 * snapshots. The extent can outlive the file object, so none is kept. One
 * cooperative processor, no reschedule while the table is searched or changed. */
typedef struct {
    PSECTION Section;
    PCONTROL_AREA Area;
    LONGLONG Size; /* The section's maximum, not the file's length. */
    ULONG Lba;
} GAME_SECTION;

/* One per projection grant. */
static GAME_SECTION game_sections[191];

/* Compares keys only: the argument might not be an ARM3 section. */
static GAME_SECTION *find_game_section(PSECTION section)
{
    if (!section) return NULL;
    for (ULONG i = 0; i < RTL_NUMBER_OF(game_sections); ++i)
        if (game_sections[i].Section == section) return &game_sections[i];
    return NULL;
}

static NTSTATUS create_game_section(PVOID *result, ACCESS_MASK access, POBJECT_ATTRIBUTES attrs,
                                    LARGE_INTEGER size, ULONG lba)
{
    LARGE_INTEGER ownerSize;
    PVOID object;
    ownerSize.QuadPart = PAGE_SIZE;
    NTSTATUS status = MmCreateSection(&object, access, attrs, &ownerSize, PAGE_READONLY,
                                      SEC_COMMIT | SEC_NO_CHANGE, NULL, NULL);
    if (!NT_SUCCESS(status)) return status;

    /* Replace any stale record for a previous section at this address. */
    PSECTION section = object;
    GAME_SECTION *record = find_game_section(section);
    for (ULONG i = 0; !record && i < RTL_NUMBER_OF(game_sections); ++i)
        if (!game_sections[i].Section) record = &game_sections[i];
    if (!record) {
        ObDereferenceObject(object);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    *record = (GAME_SECTION){section, section->Segment->ControlArea, size.QuadPart, lba};

    /* Queries report the file's size. Every user view of this section must go
     * through RbtMapGameSection, never to the owner's single page. */
    section->SizeOfSection = size;
    *result = object;
    return STATUS_SUCCESS;
}

/* Create a read-only section and a temporary writable session view of it.
 * User views can't be reprotected. The session view is the only writable one,
 * and finish_snapshot removes it before the section is inserted or mapped. */
static NTSTATUS begin_snapshot(ACCESS_MASK access, POBJECT_ATTRIBUTES attrs, ULONG length,
                               PVOID *section, PVOID *view, PSIZE_T viewSize)
{
    LARGE_INTEGER size;
    size.QuadPart = length;
    NTSTATUS status = MmCreateSection(section, access, attrs, &size, PAGE_READONLY,
                                      SEC_COMMIT | SEC_NO_CHANGE, NULL, NULL);
    if (!NT_SUCCESS(status)) return status;

    *view = NULL;
    *viewSize = ROUND_TO_PAGES(length);
    status = MmMapViewInSessionSpace(*section, view, viewSize);
    if (!NT_SUCCESS(status)) ObDereferenceObject(*section);
    return status;
}

/* Takes the status of filling the first length bytes. Clears the rest, removes
 * the writable view, and releases the section on any failure. */
static NTSTATUS finish_snapshot(PVOID section, PVOID view, SIZE_T viewSize, ULONG length, NTSTATUS status)
{
    if (NT_SUCCESS(status)) rgw_zero_tail(view, viewSize, length);
    NTSTATUS unmap = MmUnmapViewInSessionSpace(view);
    if (NT_SUCCESS(status)) status = unmap;
    if (!NT_SUCCESS(status)) ObDereferenceObject(section);
    return status;
}

NTSTATUS NTAPI RbtCreateDataSection(PVOID *result, ACCESS_MASK access,
                                   POBJECT_ATTRIBUTES attrs, PLARGE_INTEGER maximum,
                                   ULONG protection, ULONG allocation, PFILE_OBJECT file)
{
    const RBT_FILE *grant = RbtDataFile(file);
    LARGE_INTEGER extent = {0};
    ULONG length = 0, lba = 0;
    BOOLEAN game = FALSE, cow = FALSE;
#ifdef RBT_CAPDLLS
    BOOLEAN powerbox = FALSE;
#endif
    if (grant) length = grant->Length;
    else if (RbtInstallExtent(file, &extent, &lba)) game = TRUE;
    else if (RbtCowDataSize(file, &length)) cow = TRUE;
    else if (!RbtDocumentSize(file, &length)) {
#ifdef RBT_CAPDLLS
        /* A snapshot: revocation stops new sections, not existing views. */
        NTSTATUS sized = RbtPowerboxSize(file, &length);
        if (!NT_SUCCESS(sized)) return sized;
        powerbox = TRUE;
#else
        return STATUS_INVALID_FILE_FOR_SECTION;
#endif
    }
    LARGE_INTEGER size;
    size.QuadPart = game ? extent.QuadPart : (LONGLONG)length;
    if (!size.QuadPart) return STATUS_MAPPED_FILE_SIZE_ZERO;
    if (game && !rgw_extent_valid(size.QuadPart, lba)) return STATUS_INVALID_FILE_FOR_SECTION;
    if ((allocation & ~SEC_NO_CHANGE) != SEC_COMMIT) return STATUS_INVALID_PARAMETER_6;
    if (protection != PAGE_READONLY) return STATUS_INVALID_PAGE_PROTECTION;

    if (maximum && maximum->QuadPart) {
        if (maximum->QuadPart < 0) return STATUS_INVALID_PARAMETER_4;
        if (maximum->QuadPart > size.QuadPart) return STATUS_SECTION_NOT_EXTENDED;
        size = *maximum;
    }
    if (game) return create_game_section(result, access, attrs, size, lba);
    length = size.LowPart;

    PVOID section, view;
    SIZE_T viewSize;
    NTSTATUS status = begin_snapshot(access, attrs, length, &section, &view, &viewSize);
    if (!NT_SUCCESS(status)) return status;

    LARGE_INTEGER offset = {0};
    IO_STATUS_BLOCK iosb;
#ifdef RBT_CAPDLLS
    if (powerbox) status = RbtPowerboxRead(file, view, length, &iosb);
    else
#endif
    status = grant ? RbtReadImage(file, &offset, view, length, &iosb) :
             cow ? RbtReadCowFile(file, view, length, &iosb) :
                   RbtReadDocument(file, view, length, &iosb);
    if (NT_SUCCESS(status) && iosb.Information != length) status = STATUS_END_OF_FILE;

    status = finish_snapshot(section, view, viewSize, length, status);
    if (!NT_SUCCESS(status)) return status;

    /* Keep the file length for section queries and bounds; views round up. */
    ((PSECTION)section)->SizeOfSection = size;
    *result = section;
    return STATUS_SUCCESS;
}

BOOLEAN RbtIsGameSection(PSECTION section)
{
    return find_game_section(section) != NULL;
}

/* Called for every backing released by the projection port. */
VOID RbtReleaseGameSection(PCONTROL_AREA area)
{
    if (!area) return;
    for (ULONG i = 0; i < RTL_NUMBER_OF(game_sections); ++i)
        if (game_sections[i].Area == area)
            RtlZeroMemory(&game_sections[i], sizeof(game_sections[i]));
}

/* The caller holds a reference to the section. Each view gets its own sealed
 * snapshot of the requested window, which lives until the view is unmapped. */
NTSTATUS RbtMapGameSection(PSECTION section, PEPROCESS process, PVOID *base, ULONG_PTR zeroBits,
                           SIZE_T commitSize, PLARGE_INTEGER offset, PSIZE_T viewSize,
                           SECTION_INHERIT inherit, ULONG allocationType, ULONG protect)
{
    const GAME_SECTION *record = find_game_section(section);
    if (!record || section->Segment->ControlArea != record->Area) return STATUS_INVALID_PARAMETER_1;
    const GAME_SECTION game = *record;

    if (allocationType & ~(MEM_TOP_DOWN | SEC_NO_CHANGE)) return STATUS_INVALID_PARAMETER_9;
    if (protect != PAGE_READONLY) return STATUS_SECTION_PROTECTION;

    rgw_plan plan;
    switch (rgw_map(game.Size, game.Lba, offset ? offset->QuadPart : 0, *viewSize, &plan)) {
    case RGW_OK: break;
    case RGW_RANGE: return STATUS_INVALID_VIEW_SIZE;
    case RGW_MISALIGNED: return STATUS_MAPPED_ALIGNMENT;
    case RGW_TOO_LARGE: return STATUS_INSUFFICIENT_RESOURCES;
    default: return STATUS_INVALID_FILE_FOR_SECTION;
    }

    PVOID snapshot, view;
    SIZE_T filled;
    NTSTATUS status = begin_snapshot(SECTION_MAP_READ, NULL, plan.window, &snapshot, &view, &filled);
    if (!NT_SUCCESS(status)) return status;

    status = RbtGameTransfer(FALSE, FALSE, plan.lba, plan.sectors, view);
    status = finish_snapshot(snapshot, view, filled, plan.length, status);
    if (!NT_SUCCESS(status)) return status;

    SIZE_T window = plan.window;
    PVOID address = *base;
    LARGE_INTEGER zero = {0};
    status = MmMapViewOfSection(snapshot, process, &address, zeroBits, commitSize, &zero, &window,
                                inherit, allocationType, protect);
    /* A mapped view keeps the control area, and so the pages, alive. */
    ObDereferenceObject(snapshot);
    if (!NT_SUCCESS(status)) return status;
    *base = address;
    *viewSize = window;
    return status;
}

/* The first three compose.NLS_INPUTS grants are page-padded by pack.py.
 * Lay them out consecutively, as ExpInitNls does for separate loader tables. */
enum {
    NlsAnsiSize = ROUND_TO_PAGES(66082),
    NlsOemSize = ROUND_TO_PAGES(66594),
    NlsCaseSize = ROUND_TO_PAGES(5654),
    NlsAnsiOffset = 0,
    NlsOemOffset = NlsAnsiOffset + NlsAnsiSize,
    NlsCaseOffset = NlsOemOffset + NlsOemSize,
    NlsSectionSize = NlsCaseOffset + NlsCaseSize,
};

static const struct {
    const VOID *Source;
    ULONG Offset;
    SIZE_T Size;
} nls_tables[] = {
    { (const VOID *)0x8000e10000ULL, NlsAnsiOffset, NlsAnsiSize },
    { (const VOID *)0x8000e30000ULL, NlsOemOffset, NlsOemSize },
    { (const VOID *)0x8000e50000ULL, NlsCaseOffset, NlsCaseSize },
};

static BOOLEAN nls_status(PCSTR operation, NTSTATUS status)
{
    if (NT_SUCCESS(status)) return TRUE;
    DbgPrint("RBT NLS: %s failed: 0x%08lx\n", operation, (ULONG)status);
    return FALSE;
}

static BOOLEAN create_nls_directory(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\NLS");
    OBJECT_ATTRIBUTES attrs;
    HANDLE directory;
    InitializeObjectAttributes(&attrs, &name, OBJ_CASE_INSENSITIVE | OBJ_PERMANENT | OBJ_KERNEL_HANDLE,
                               NULL, NULL);
    NTSTATUS status = ZwCreateDirectoryObject(&directory, DIRECTORY_ALL_ACCESS, &attrs);
    return nls_status("ZwCreateDirectoryObject", status) && nls_status("ZwClose", ZwClose(directory));
}

static BOOLEAN seed_nls_section(PVOID section)
{
    PVOID view = NULL;
    SIZE_T size = 0;
    if (!nls_status("MmMapViewInSessionSpace", MmMapViewInSessionSpace(section, &view, &size)))
        return FALSE;

    BOOLEAN full = size == NlsSectionSize;
    if (full) {
        for (ULONG i = 0; i < RTL_NUMBER_OF(nls_tables); ++i)
            RtlCopyMemory((PUCHAR)view + nls_tables[i].Offset, nls_tables[i].Source,
                          nls_tables[i].Size);
    } else {
        DbgPrint("RBT NLS: unexpected writable view size\n");
    }
    return nls_status("MmUnmapViewInSessionSpace", MmUnmapViewInSessionSpace(view)) && full;
}

static BOOLEAN prove_nls_section(PVOID section)
{
    PEPROCESS process = PsGetCurrentProcess();
    PVOID view = NULL;
    SIZE_T size = 0;
    LARGE_INTEGER offset = {0};

    /* Match MmCreatePeb's mapping, after the writable alias is gone. */
    if (!nls_status("MmMapViewOfSection", MmMapViewOfSection(section, process, &view, 0, 0,
                    &offset, &size, ViewShare, MEM_TOP_DOWN, PAGE_READONLY)))
        return FALSE;

    BOOLEAN matches = size == NlsSectionSize && offset.QuadPart == 0;
    for (ULONG i = 0; matches && i < RTL_NUMBER_OF(nls_tables); ++i)
        matches = RtlCompareMemory((const UCHAR *)view + nls_tables[i].Offset,
                                   nls_tables[i].Source, nls_tables[i].Size) == nls_tables[i].Size;
    if (!matches) DbgPrint("RBT NLS: read-only view does not match pinned tables\n");
    return nls_status("MmUnmapViewOfSection", MmUnmapViewOfSection(process, view)) && matches;
}

BOOLEAN NTAPI RbtInitNls(VOID)
{
    LARGE_INTEGER maximum;
    PVOID section;
    maximum.QuadPart = NlsSectionSize;
    if (!nls_status("MmCreateSection", MmCreateSection(&section, SECTION_MAP_READ | SECTION_MAP_WRITE,
                    NULL, &maximum, PAGE_READWRITE, SEC_COMMIT, NULL, NULL)))
        return FALSE;

    PSEGMENT segment = ((PSECTION)section)->Segment;
    BOOLEAN ready = seed_nls_section(section) && prove_nls_section(section);
    if (ready && (segment->NumberOfCommittedPages != NlsSectionSize / PAGE_SIZE ||
                  segment->ControlArea->NumberOfMappedViews != 0)) {
        DbgPrint("RBT NLS: unexpected section commitment or live views\n");
        ready = FALSE;
    }
    /* The GUI loaders use NtGetNlsSectionPtr before KERNEL32 initializes. */
    if (!ready || (RBT_BOOT_MEDIA->Count > 2 && !create_nls_directory())) {
        ObDereferenceObject(section);
        return FALSE;
    }

    /* RTL in the kernel keeps using the pinned grants installed by RbtBoot.
     * Publish only the PEB mapping and retain its section object reference. */
    ExpAnsiCodePageDataOffset = NlsAnsiOffset;
    ExpOemCodePageDataOffset = NlsOemOffset;
    ExpUnicodeCaseTableDataOffset = NlsCaseOffset;
    ExpNlsSectionPointer = section;
    return TRUE;
}
