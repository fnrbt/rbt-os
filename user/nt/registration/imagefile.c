#include <ntoskrnl.h>
#include "client.h"

extern NTSTATUS MmCreateImageSection(PSECTION *, ACCESS_MASK, POBJECT_ATTRIBUTES,
                                    PLARGE_INTEGER, ULONG, ULONG, PFILE_OBJECT);

typedef struct _RBT_IMAGE_FILE
{
    FILE_OBJECT File;
    SECTION_OBJECT_POINTERS Sections;
    const UCHAR *Raw;
    ULONG RawBytes;
} RBT_IMAGE_FILE;

/* FsContext2 identifies our device-less objects, not arbitrary stream files. */
static UCHAR RbtImageFileTag;
#define RBT_KNOWN_DLL(Name) \
    { RTL_CONSTANT_STRING(L"\\Device\\RbtImage\\" Name), RTL_CONSTANT_STRING(Name) }
static const struct
{
    UNICODE_STRING File;
    UNICODE_STRING KnownDll;
} RbtImageNames[] =
{
    [RbtImageCsrss] = { RTL_CONSTANT_STRING(L"\\Device\\RbtImage\\csrss.exe"), {0} },
    [RbtImageNtdll] = { RTL_CONSTANT_STRING(L"\\Device\\RbtImage\\ntdll.dll"), {0} },
    [RbtImageCsrsrv] = RBT_KNOWN_DLL(L"csrsrv.dll"),
    [RbtImageBasesrv] = RBT_KNOWN_DLL(L"basesrv.dll"),
    [RbtImageWinsrv] = RBT_KNOWN_DLL(L"winsrv.dll"),
    [RbtImageAdvapi32] = RBT_KNOWN_DLL(L"advapi32.dll"),
    [RbtImageAdvapi32Vista] = RBT_KNOWN_DLL(L"advapi32_vista.dll"),
    [RbtImageGdi32] = RBT_KNOWN_DLL(L"gdi32.dll"),
    [RbtImageKernel32] = RBT_KNOWN_DLL(L"kernel32.dll"),
    [RbtImageKernel32Vista] = RBT_KNOWN_DLL(L"kernel32_vista.dll"),
    [RbtImageMsvcrt] = RBT_KNOWN_DLL(L"msvcrt.dll"),
    [RbtImageNtdllVista] = RBT_KNOWN_DLL(L"ntdll_vista.dll"),
    [RbtImageRpcrt4] = RBT_KNOWN_DLL(L"rpcrt4.dll"),
    [RbtImageUser32] = RBT_KNOWN_DLL(L"user32.dll"),
    [RbtImageWs2_32] = RBT_KNOWN_DLL(L"ws2_32.dll"),
    [RbtImageWs2help] = RBT_KNOWN_DLL(L"ws2help.dll"),
};
C_ASSERT(RTL_NUMBER_OF(RbtImageNames) == RbtImageCount);
#undef RBT_KNOWN_DLL

BOOLEAN NTAPI RbtIsKnownDll(PCUNICODE_STRING Name)
{
    for (ULONG i = 0; i < RTL_NUMBER_OF(RbtImageNames); ++i)
    {
        PCUNICODE_STRING KnownDll = &RbtImageNames[i].KnownDll;
        if (KnownDll->Length && RtlEqualUnicodeString(Name, KnownDll, TRUE))
            return TRUE;
    }
    return FALSE;
}

/* Keep the temporary names in this instance's Ob root until teardown. */
static HANDLE RbtKnownDllDirectory;
static HANDLE RbtKnownDllPath;

typedef struct _RBT_KNOWN_DLL_SECURITY
{
    SECURITY_DESCRIPTOR Descriptor;
    union
    {
        ACL Acl;
        UCHAR Storage[sizeof(ACL) + FIELD_OFFSET(ACCESS_ALLOWED_ACE, SidStart) + sizeof(SID)];
    } Dacl;
} RBT_KNOWN_DLL_SECURITY;

static NTSTATUS InitKnownDllSecurity(RBT_KNOWN_DLL_SECURITY *Security, ACCESS_MASK Access)
{
    NTSTATUS Status;

    Status = RtlCreateSecurityDescriptor(&Security->Descriptor, SECURITY_DESCRIPTOR_REVISION);
    if (!NT_SUCCESS(Status))
        return Status;

    Status = RtlCreateAcl(&Security->Dacl.Acl, sizeof(Security->Dacl), ACL_REVISION);
    if (!NT_SUCCESS(Status))
        return Status;

    /* The child inherits the System process token. Give only that identity
     * the access NTDLL needs, without inheriting the root directory ACL. */
    Status = RtlAddAccessAllowedAce(&Security->Dacl.Acl, ACL_REVISION, Access,
                                    SeExports->SeLocalSystemSid);
    if (!NT_SUCCESS(Status))
        return Status;

    return RtlSetDaclSecurityDescriptor(&Security->Descriptor, TRUE, &Security->Dacl.Acl, FALSE);
}

NTSTATUS NTAPI RbtKnownDlls(VOID)
{
    UNICODE_STRING Name = RTL_CONSTANT_STRING(L"\\KnownDlls");
    UNICODE_STRING Target = RTL_CONSTANT_STRING(L"C:\\ReactOS\\System32");
    RBT_KNOWN_DLL_SECURITY Security;
    OBJECT_ATTRIBUTES Attributes;
    HANDLE Directory;
    NTSTATUS Status;

    Status = InitKnownDllSecurity(&Security, DIRECTORY_QUERY | DIRECTORY_TRAVERSE);
    if (!NT_SUCCESS(Status))
        return Status;

    InitializeObjectAttributes(&Attributes, &Name, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                               NULL, &Security.Descriptor);
    Status = NtCreateDirectoryObject(&Directory, DIRECTORY_CREATE_OBJECT, &Attributes);
    if (!NT_SUCCESS(Status))
        return Status;

    Status = InitKnownDllSecurity(&Security, SYMBOLIC_LINK_QUERY);
    if (NT_SUCCESS(Status))
    {
        /* NTDLL queries this DOS spelling; no file-system path is opened. */
        RtlInitUnicodeString(&Name, L"KnownDllPath");
        InitializeObjectAttributes(&Attributes, &Name, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                                   Directory, &Security.Descriptor);
        Status = NtCreateSymbolicLinkObject(&RbtKnownDllPath, SYMBOLIC_LINK_QUERY, &Attributes,
                                            &Target);
    }

    if (NT_SUCCESS(Status))
        RbtKnownDllDirectory = Directory;
    else
        ObCloseHandle(Directory, KernelMode);
    return Status;
}

NTSTATUS NTAPI RbtImageFileRead(PFILE_OBJECT File, PLARGE_INTEGER FileOffset,
                              PVOID Buffer, ULONG Length, PIO_STATUS_BLOCK Iosb)
{
    ULONGLONG Offset = FileOffset->QuadPart;
    RBT_IMAGE_FILE *Image;

    Iosb->Information = 0;
    if (File->FsContext2 != &RbtImageFileTag)
        return Iosb->Status = STATUS_INVALID_FILE_FOR_SECTION;

    Image = CONTAINING_RECORD(File, RBT_IMAGE_FILE, File);
    if (Offset >= Image->RawBytes)
        return Iosb->Status = STATUS_END_OF_FILE;

    Length = min(Length, Image->RawBytes - (ULONG)Offset);
    RtlCopyMemory(Buffer, Image->Raw + (ULONG)Offset, Length);
    Iosb->Information = Length;
    return Iosb->Status = STATUS_SUCCESS;
}

NTSTATUS NTAPI RbtQueryImageFileName(PFILE_OBJECT File, BOOLEAN QueryDosName,
                                   POBJECT_NAME_INFORMATION Name, ULONG Length,
                                   PULONG ReturnLength)
{
    if (File->FsContext2 != &RbtImageFileTag)
        return STATUS_NOT_SUPPORTED;

    /* The audit identity is not a mounted or openable path. */
    if (QueryDosName)
    {
        *ReturnLength = 0;
        return STATUS_OBJECT_PATH_NOT_FOUND;
    }

    *ReturnLength = sizeof(*Name) + File->FileName.MaximumLength;
    if (Length < *ReturnLength)
        return STATUS_INFO_LENGTH_MISMATCH;

    Name->Name = File->FileName;
    Name->Name.Buffer = (PWSTR)(Name + 1);
    RtlCopyMemory(Name->Name.Buffer, File->FileName.Buffer, Name->Name.MaximumLength);
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI RbtImageSection(ULONG Slot, PVOID Raw, ULONG Bytes, PHANDLE Handle)
{
    const ACCESS_MASK Access = SECTION_QUERY | SECTION_MAP_READ | SECTION_MAP_EXECUTE;
    UNICODE_STRING Name;
    RBT_KNOWN_DLL_SECURITY Security;
    OBJECT_ATTRIBUTES Attributes;
    LARGE_INTEGER MaximumSize = {0};
    RBT_IMAGE_FILE *Image;
    PSECTION Section;
    NTSTATUS Status;

    *Handle = NULL;
    if (Slot >= RTL_NUMBER_OF(RbtImageNames) || !Raw || !Bytes)
        return STATUS_INVALID_PARAMETER;

    Name = RbtImageNames[Slot].KnownDll;
    if (Name.Length)
    {
        if (!RbtKnownDllDirectory)
            return STATUS_OBJECT_PATH_NOT_FOUND;

        /* LdrpCheckForKnownDll requests write-map access even for SEC_IMAGE;
         * the native image segments still determine the view protections. */
        Status = InitKnownDllSecurity(&Security,
                                      SECTION_MAP_READ | SECTION_MAP_WRITE | SECTION_MAP_EXECUTE);
        if (!NT_SUCCESS(Status))
            return Status;

        InitializeObjectAttributes(&Attributes, &Name, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                                   RbtKnownDllDirectory, &Security.Descriptor);
    }
    else
    {
        InitializeObjectAttributes(&Attributes, NULL, OBJ_KERNEL_HANDLE, NULL, NULL);
    }

    /* The file has only pointer references. Its cache pointers live in its Ob
     * body, and its name and bytes are immutable for the instance lifetime. */
    Status = ObCreateObject(KernelMode, IoFileObjectType, NULL, KernelMode, NULL,
                            sizeof(*Image), 0, sizeof(*Image), (PVOID *)&Image);
    if (!NT_SUCCESS(Status))
        return Status;

    RtlZeroMemory(Image, sizeof(*Image));
    Image->File.Type = IO_TYPE_FILE;
    Image->File.Size = sizeof(Image->File);
    Image->File.SectionObjectPointer = &Image->Sections;
    Image->File.FsContext2 = &RbtImageFileTag;
    Image->File.ReadAccess = TRUE;
    Image->File.SharedRead = TRUE;
    Image->File.FileName = RbtImageNames[Slot].File;
    KeInitializeEvent(&Image->File.Event, NotificationEvent, FALSE);
    KeInitializeEvent(&Image->File.Lock, SynchronizationEvent, FALSE);
    Image->Raw = Raw;
    Image->RawBytes = Bytes;

    /* The general MmCreateSection path with a FileObject can fall back to a
     * data section when parsing fails. This grant must produce SEC_IMAGE. */
    Status = MmCreateImageSection(&Section, Access, &Attributes, &MaximumSize,
                                  PAGE_EXECUTE_READ, SEC_IMAGE, &Image->File);
    /* On success the native image segment already owns a reference. */
    ObDereferenceObject(&Image->File);
    if (!NT_SUCCESS(Status))
        return Status;

    /* ObInsertObject consumes the section reference on success and failure.
     * Keep the named sections' kernel handles open to retain their temporary names. */
    return ObInsertObject(Section, NULL, Access, 0, NULL, Handle);
}
