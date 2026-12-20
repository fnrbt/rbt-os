#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "volume.h"
#include "documents.h"

NTSTATUS NTAPI RbtCreateDataSection(PVOID *result, ACCESS_MASK access,
                                   POBJECT_ATTRIBUTES attrs, PLARGE_INTEGER maximum,
                                   ULONG protection, ULONG allocation, PFILE_OBJECT file)
{
    const RBT_FILE *grant = RbtDataFile(file);
    ULONG length;
    if (grant) length = grant->Length;
    else if (!RbtDocumentSize(file, &length)) return STATUS_INVALID_FILE_FOR_SECTION;
    if (!length) return STATUS_MAPPED_FILE_SIZE_ZERO;
    if ((allocation & ~SEC_NO_CHANGE) != SEC_COMMIT) return STATUS_INVALID_PARAMETER_6;
    if (protection != PAGE_READONLY) return STATUS_INVALID_PAGE_PROTECTION;

    if (maximum && maximum->QuadPart) {
        if (maximum->QuadPart < 0) return STATUS_INVALID_PARAMETER_4;
        if (maximum->QuadPart > length) return STATUS_SECTION_NOT_EXTENDED;
        length = (ULONG)maximum->QuadPart;
    }

    /* User views can't be reprotected. Only the temporary session view is
     * writable, and it is removed before the section object is inserted. */
    LARGE_INTEGER size;
    size.QuadPart = length;
    PVOID section;
    NTSTATUS status = MmCreateSection(&section, access, attrs, &size, PAGE_READONLY,
                                      SEC_COMMIT | SEC_NO_CHANGE, NULL, NULL);
    if (!NT_SUCCESS(status)) return status;

    PVOID view = NULL;
    SIZE_T viewSize = ROUND_TO_PAGES(length);
    status = MmMapViewInSessionSpace(section, &view, &viewSize);
    if (NT_SUCCESS(status)) {
        LARGE_INTEGER offset = {0};
        IO_STATUS_BLOCK iosb;
        status = grant ? RbtReadImage(file, &offset, view, length, &iosb) :
                         RbtReadDocument(file, view, length, &iosb);
        if (NT_SUCCESS(status)) {
            if (iosb.Information == length)
                RtlZeroMemory((PUCHAR)view + length, viewSize - length);
            else
                status = STATUS_END_OF_FILE;
        }

        NTSTATUS unmap = MmUnmapViewInSessionSpace(view);
        if (NT_SUCCESS(status)) status = unmap;
    }
    if (!NT_SUCCESS(status)) {
        ObDereferenceObject(section);
        return status;
    }

    /* Keep the file length for section queries and bounds; views round up. */
    ((PSECTION)section)->SizeOfSection = size;
    *result = section;
    return STATUS_SUCCESS;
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
