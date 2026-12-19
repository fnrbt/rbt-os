#include <ntoskrnl.h>

extern PVOID ExpNlsTableBase;
extern SIZE_T ExpNlsTableSize;
extern NLSTABLEINFO ExpNlsTableInfo;

static BOOLEAN
CheckTranslations(VOID)
{
    static const CHAR AnsiEuro = (CHAR)0x80;
    static const CHAR OemAcute = (CHAR)0x82;
    USHORT AnsiPage = 0, OemPage = 0;
    ULONG Bytes = 0;
    WCHAR Character = 0;

    RtlGetDefaultCodePage(&AnsiPage, &OemPage);
    if (AnsiPage != 1252 || OemPage != 437 ||
        RtlMultiByteToUnicodeN(&Character, sizeof(Character), &Bytes,
                               &AnsiEuro, sizeof(AnsiEuro)) != STATUS_SUCCESS ||
        Bytes != sizeof(Character) || Character != 0x20ac)
        return FALSE;

    Bytes = 0;
    Character = 0;
    return RtlOemToUnicodeN(&Character, sizeof(Character), &Bytes,
                            &OemAcute, sizeof(OemAcute)) == STATUS_SUCCESS &&
           Bytes == sizeof(Character) && Character == 0x00e9 &&
           RtlUpcaseUnicodeChar(Character) == 0x00c9 &&
           RtlDowncaseUnicodeChar(0x00c9) == Character;
}

int NTAPI
RbtNls(PVOID Ansi, PVOID Oem, PVOID Case, PVOID End)
{
    const ULONG_PTR Start = (ULONG_PTR)Ansi, Limit = (ULONG_PTR)End;
    const ULONG_PTR OemStart = (ULONG_PTR)Oem, CaseStart = (ULONG_PTR)Case;
    const ACCESS_MASK Access = SECTION_QUERY | SECTION_MAP_READ;
    LARGE_INTEGER SectionSize;
    OBJECT_ATTRIBUTES Attributes;
    HANDLE Handle;
    PVOID Section;
    NLSTABLEINFO TableInfo;
    NTSTATUS Status;

    if (ExpNlsSectionPointer)
        return STATUS_ALREADY_INITIALIZED;
    if (!Start || Start >= OemStart || OemStart >= CaseStart || CaseStart >= Limit ||
        ((Start | Limit) & (PAGE_SIZE - 1)) || ((OemStart | CaseStart) & (sizeof(USHORT) - 1)) ||
        Limit - Start > MAXULONG)
        return STATUS_INVALID_PARAMETER;

    /* ExpInitNls phase 1: create the real section object and pin it after
     * closing the handle. The hosted view uses the launch grant instead of
     * creating and filling a pagefile view. No writable view is needed. */
    SectionSize.QuadPart = Limit - Start;
    InitializeObjectAttributes(&Attributes, NULL, OBJ_KERNEL_HANDLE, NULL, NULL);
    Status = ZwCreateSection(&Handle, Access, &Attributes, &SectionSize,
                             PAGE_READONLY, SEC_COMMIT | 1, NULL);
    if (!NT_SUCCESS(Status))
        return Status;

    Status = ObReferenceObjectByHandle(Handle, Access, MmSectionObjectType,
                                       KernelMode, &Section, NULL);
    ObCloseHandle(Handle, KernelMode);
    if (!NT_SUCCESS(Status))
        return Status;

    RtlInitNlsTables(Ansi, Oem, Case, &TableInfo);
    RtlResetRtlTranslations(&TableInfo);
    if (!CheckTranslations())
    {
        ObDereferenceObject(Section);
        return STATUS_DATA_ERROR;
    }

    /* Bind this one section to its original immutable pages before
     * publishing it to MmCreatePeb. The launch grant outlives all views. */
    ExpNlsTableBase = Ansi;
    ExpNlsTableSize = SectionSize.QuadPart;
    ExpAnsiCodePageDataOffset = 0;
    ExpOemCodePageDataOffset = (ULONG)(OemStart - Start);
    ExpUnicodeCaseTableDataOffset = (ULONG)(CaseStart - Start);
    ExpNlsTableInfo = TableInfo;
    ExpNlsSectionPointer = Section;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI
RbtMapNls(PVOID Section, PEPROCESS Process, PVOID *BaseAddress,
          ULONG_PTR ZeroBits, SIZE_T CommitSize, PLARGE_INTEGER SectionOffset,
          PSIZE_T ViewSize, SECTION_INHERIT InheritDisposition,
          ULONG AllocationType, ULONG Win32Protect)
{
    if (!Section || Section != ExpNlsSectionPointer)
        return STATUS_NOT_MAPPED_VIEW;
    if (!KeIsAttachedProcess() || !Process || Process != PsGetCurrentProcess() ||
        !BaseAddress || *BaseAddress || ZeroBits || CommitSize ||
        !SectionOffset || SectionOffset->QuadPart || !ViewSize || *ViewSize ||
        InheritDisposition != ViewShare || AllocationType != MEM_TOP_DOWN)
        return STATUS_INVALID_PARAMETER;
    if (Win32Protect != PAGE_READONLY)
        return STATUS_INVALID_PAGE_PROTECTION;

    *BaseAddress = ExpNlsTableBase;
    *ViewSize = ExpNlsTableSize;
    return STATUS_SUCCESS;
}

int NTAPI
RbtCheckNlsMap(VOID)
{
    PEPROCESS Process = PsGetCurrentProcess();
    LARGE_INTEGER Offset;
    PVOID Base = NULL;
    SIZE_T ViewSize = 0;
    NTSTATUS Status;

    Offset.QuadPart = 0;
    Status = RbtMapNls(ExpNlsSectionPointer, Process, &Base, 0, 0, &Offset,
                       &ViewSize, ViewShare, MEM_TOP_DOWN, PAGE_READWRITE);
    if (Status != STATUS_INVALID_PAGE_PROTECTION || Base || ViewSize || Offset.QuadPart)
        return STATUS_DATA_ERROR;
    Status = RbtMapNls(ExpNlsSectionPointer, Process, &Base, 0, 0, &Offset,
                       &ViewSize, ViewShare, MEM_TOP_DOWN, PAGE_READONLY);
    if (!NT_SUCCESS(Status))
        return Status;

    return Base == ExpNlsTableBase && ViewSize == ExpNlsTableSize &&
           Offset.QuadPart == 0 ? STATUS_SUCCESS : STATUS_DATA_ERROR;
}
