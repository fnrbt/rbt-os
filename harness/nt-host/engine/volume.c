#include <ntoskrnl.h>
#include "volume.h"

#define RBT_VOLUME_BASE 0x8000000000ULL
#define RBT_MEDIA_START 0xc000000UL
#define RBT_MEDIA_END   0x10000000UL
#define RBT_IMAGE_START 0x1900000UL
#define RBT_IMAGE_END   0x4000000UL
#define RBT_EXTERNAL_START 0x10200000UL
#define RBT_EXTERNAL_END   0x3fc00000UL
#define RBT_IMAGE_ALIGN 0x10000UL
#define RBT_REACTOS_PATH L"\\ReactOS"
#define RBT_GLOBALIZATION_PATH RBT_REACTOS_PATH L"\\Globalization"

C_ASSERT(sizeof(RBT_FILE) == 112);
C_ASSERT(FIELD_OFFSET(RBT_MEDIA, Files) == 8);

enum {
    VolumeRoot,
    VolumeReactOS,
    VolumeSystem32,
    VolumeGlobalization,
    VolumeSorting,
    VolumeFonts,
    VolumeDirectoryCount,
};

/* Each canonical prefix includes the separator before a child name. */
static const struct {
    ULONG Parent;
    UNICODE_STRING Prefix;
} volume_directories[VolumeDirectoryCount] = {
    [VolumeRoot] = {VolumeRoot, RTL_CONSTANT_STRING(L"\\")},
    [VolumeReactOS] = {VolumeRoot, RTL_CONSTANT_STRING(RBT_REACTOS_PATH L"\\")},
    [VolumeSystem32] = {VolumeReactOS, RTL_CONSTANT_STRING(RBT_REACTOS_PATH L"\\System32\\")},
    [VolumeGlobalization] = {VolumeReactOS, RTL_CONSTANT_STRING(RBT_GLOBALIZATION_PATH L"\\")},
    [VolumeSorting] = {VolumeGlobalization, RTL_CONSTANT_STRING(RBT_GLOBALIZATION_PATH L"\\Sorting\\")},
    [VolumeFonts] = {VolumeReactOS, RTL_CONSTANT_STRING(RBT_REACTOS_PATH L"\\Fonts\\")},
};

typedef struct {
    FSRTL_COMMON_FCB_HEADER Header;
    SECTION_OBJECT_POINTERS Sections;
    ERESOURCE Resource;
    SHARE_ACCESS Shares;
    const RBT_FILE *File;
    UNICODE_STRING Name;
    ULONG Directory;
} RBT_VOLUME_NODE;

typedef struct {
    ULONG Count;
    ULONG DirectoryMask;
    RBT_VOLUME_NODE Nodes[];
} RBT_VOLUME;

/* Only lent to the synchronous IoCreateDriver initializer by the boot thread. */
static const RBT_MEDIA *volume_boot_media;
static NTSTATUS NTAPI volume_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath);

static BOOLEAN volume_file_name(const RBT_FILE *file, UNICODE_STRING *name)
{
    ULONG length = 0;
    for (; length < RTL_NUMBER_OF(file->Name); ++length) {
        WCHAR ch = file->Name[length];
        if (!ch) break;
        if (ch < L' ') return FALSE;
        switch (ch) {
        case L'\\': case L'/': case L':': case L'*': case L'?':
        case L'"': case L'<': case L'>': case L'|':
            return FALSE;
        }
    }
    if (!length || length == RTL_NUMBER_OF(file->Name) ||
        file->Name[length - 1] == L' ' || file->Name[length - 1] == L'.')
        return FALSE;

    name->Buffer = (PWSTR)file->Name;
    name->Length = length * sizeof(WCHAR);
    name->MaximumLength = name->Length + sizeof(WCHAR);
    return TRUE;
}

static BOOLEAN volume_is_font(const UNICODE_STRING *name)
{
    static const UNICODE_STRING fonts[] = {
        RTL_CONSTANT_STRING(L"tahoma.ttf"),
        RTL_CONSTANT_STRING(L"tahomabd.ttf"),
        RTL_CONSTANT_STRING(L"Marlett.ttf"),
    };
    for (ULONG i = 0; i < RTL_NUMBER_OF(fonts); ++i)
        if (RtlEqualUnicodeString(name, &fonts[i], TRUE)) return TRUE;
    return FALSE;
}

/* Image admission checks the full mapped size against the same windows. */
static BOOLEAN volume_image_rva(ULONG rva)
{
    return !(rva & (RBT_IMAGE_ALIGN - 1)) &&
           ((rva >= RBT_IMAGE_START && rva < RBT_IMAGE_END) ||
            (rva >= RBT_EXTERNAL_START && rva < RBT_EXTERNAL_END));
}

static BOOLEAN volume_init_files(RBT_VOLUME *volume, const RBT_MEDIA *media)
{
    static const UNICODE_STRING sortName = RTL_CONSTANT_STRING(L"sortdefault.nls");
    RBT_VOLUME_NODE *nodes = &volume->Nodes[VolumeDirectoryCount];
    volume->DirectoryMask = (1u << VolumeReactOS) | (1u << VolumeSystem32);
    for (ULONG i = 0; i < media->Count; ++i) {
        const RBT_FILE *file = &media->Files[i];
        if (file->Reserved || file->Offset < RBT_MEDIA_START || file->Offset >= RBT_MEDIA_END ||
            (file->Offset & (PAGE_SIZE - 1)) || !file->Length || file->Length > RBT_MEDIA_END - file->Offset ||
            (file->ImageRva && !volume_image_rva(file->ImageRva)) ||
            !volume_file_name(file, &nodes[i].Name))
            return FALSE;

        for (ULONG j = 0; j < i; ++j) {
            const RBT_FILE *other = nodes[j].File;
            if (RtlEqualUnicodeString(&nodes[i].Name, &nodes[j].Name, TRUE) ||
                (file->ImageRva && file->ImageRva == other->ImageRva) ||
                (file->Offset < other->Offset + other->Length &&
                 other->Offset < file->Offset + file->Length))
                return FALSE;
        }

        nodes[i].File = file;
        if (volume_is_font(&nodes[i].Name)) {
            if (file->ImageRva) return FALSE;
            nodes[i].Directory = VolumeFonts;
            volume->DirectoryMask |= 1u << VolumeFonts;
        } else if (!file->ImageRva && RtlEqualUnicodeString(&nodes[i].Name, &sortName, TRUE)) {
            nodes[i].Directory = VolumeSorting;
            volume->DirectoryMask |= (1u << VolumeGlobalization) | (1u << VolumeSorting);
        } else {
            nodes[i].Directory = VolumeSystem32;
        }
        FSRTL_COMMON_FCB_HEADER *header = &nodes[i].Header;
        header->AllocationSize.QuadPart = ROUND_TO_PAGES(file->Length);
        header->FileSize.QuadPart = header->ValidDataLength.QuadPart = file->Length;
    }
    return TRUE;
}

static NTSTATUS volume_lookup(PDEVICE_OBJECT device, PFILE_OBJECT file,
                              RBT_VOLUME_NODE **result)
{
    RBT_VOLUME *volume = device->DeviceExtension;
    PFILE_OBJECT related = file->RelatedFileObject;
    UNICODE_STRING rest = file->FileName;
    BOOLEAN ignoreCase = !(file->Flags & FO_OPENED_CASE_SENSITIVE);
    RBT_VOLUME_NODE *node = &volume->Nodes[VolumeRoot];

    if (related) {
        if (related->DeviceObject != device || (related->Flags & FO_CLEANUP_COMPLETE) ||
            !related->FsContext)
            return STATUS_INVALID_HANDLE;
        node = related->FsContext;
        if (node->File) return STATUS_NOT_A_DIRECTORY;
    }

    if (rest.Length % sizeof(WCHAR)) return STATUS_OBJECT_NAME_INVALID;
    if (rest.Length && rest.Buffer[0] == L'\\') {
        if (related) return STATUS_OBJECT_PATH_SYNTAX_BAD;
        ++rest.Buffer;
        rest.Length -= sizeof(WCHAR);
    }

    while (rest.Length) {
        USHORT length = 0;
        while (length < rest.Length && rest.Buffer[length / sizeof(WCHAR)] != L'\\')
            length += sizeof(WCHAR);
        if (!length) return STATUS_OBJECT_PATH_NOT_FOUND;

        UNICODE_STRING component = {length, length, rest.Buffer};
        BOOLEAN last = length == rest.Length;
        ULONG parent = (ULONG)(node - volume->Nodes);
        node = NULL;

        if (parent == VolumeSystem32 || parent == VolumeSorting || parent == VolumeFonts) {
            RBT_VOLUME_NODE *child = &volume->Nodes[VolumeDirectoryCount];
            RBT_VOLUME_NODE *end = child + volume->Count;
            for (; child != end; ++child) {
                if (child->Directory == parent &&
                    RtlEqualUnicodeString(&component, &child->Name, ignoreCase)) {
                    node = child;
                    break;
                }
            }
        } else {
            USHORT prefixLength = volume_directories[parent].Prefix.Length;
            for (ULONG i = VolumeReactOS; i < VolumeDirectoryCount; ++i) {
                if (!(volume->DirectoryMask & (1u << i)) || volume_directories[i].Parent != parent)
                    continue;

                const UNICODE_STRING *prefix = &volume_directories[i].Prefix;
                USHORT nameLength = prefix->Length - prefixLength - sizeof(WCHAR);
                UNICODE_STRING name = {nameLength, nameLength,
                                       prefix->Buffer + prefixLength / sizeof(WCHAR)};
                if (RtlEqualUnicodeString(&component, &name, ignoreCase)) {
                    node = &volume->Nodes[i];
                    break;
                }
            }
        }

        if (!node) return last ? STATUS_OBJECT_NAME_NOT_FOUND : STATUS_OBJECT_PATH_NOT_FOUND;
        if (node->File && !last) return STATUS_NOT_A_DIRECTORY;
        if (!last) length += sizeof(WCHAR);
        rest.Buffer += length / sizeof(WCHAR);
        rest.Length -= length;
    }

    *result = node;
    return STATUS_SUCCESS;
}

static VOID volume_lock(RBT_VOLUME_NODE *node)
{
    FsRtlEnterFileSystem();
    ExAcquireResourceExclusiveLite(&node->Resource, TRUE);
}

static VOID volume_unlock(RBT_VOLUME_NODE *node)
{
    ExReleaseResourceLite(&node->Resource);
    FsRtlExitFileSystem();
}

static NTSTATUS volume_create(PDEVICE_OBJECT device, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    PIO_SECURITY_CONTEXT security = stack->Parameters.Create.SecurityContext;
    /* FILE_DEVICE_SECURE_OPEN may already have moved the requested rights out
     * of RemainingDesiredAccess. Validate the original (generic-mapped) mask. */
    ACCESS_MASK access = security->AccessState->OriginalDesiredAccess;
    ULONG options = stack->Parameters.Create.Options;
    if ((options >> 24) != FILE_OPEN || (options & FILE_DELETE_ON_CLOSE))
        return STATUS_MEDIA_WRITE_PROTECTED;
    if (access & ~(FILE_GENERIC_READ | FILE_GENERIC_EXECUTE)) return STATUS_ACCESS_DENIED;
    if ((options & FILE_OPEN_BY_FILE_ID) || (stack->Flags & SL_OPEN_TARGET_DIRECTORY) ||
        stack->Parameters.Create.EaLength)
        return STATUS_INVALID_PARAMETER;

    RBT_VOLUME_NODE *node;
    NTSTATUS status = volume_lookup(device, file, &node);
    if (!NT_SUCCESS(status)) return status;
    if (node->File) {
        if (options & FILE_DIRECTORY_FILE) return STATUS_NOT_A_DIRECTORY;
        if (!node->File->ImageRva && (access & FILE_EXECUTE)) return STATUS_ACCESS_DENIED;
    } else if (options & FILE_NON_DIRECTORY_FILE) {
        return STATUS_FILE_IS_A_DIRECTORY;
    }

    if (access & (FILE_READ_DATA | FILE_EXECUTE)) {
        volume_lock(node);
        status = IoCheckShareAccess(access, stack->Parameters.Create.ShareAccess,
                                    file, &node->Shares, TRUE);
        volume_unlock(node);
        if (!NT_SUCCESS(status)) return status;
    }

    file->FsContext = &node->Header;
    file->FsContext2 = (PVOID)(ULONG_PTR)access;
    if (node->File) file->SectionObjectPointer = &node->Sections;
    return STATUS_SUCCESS;
}

static const RBT_VOLUME_NODE *volume_file(PFILE_OBJECT file, ACCESS_MASK required)
{
    if (!file || !file->DeviceObject || file->DeviceObject->DriverObject->DriverInit != volume_driver_init)
        return NULL;

    const RBT_VOLUME_NODE *node = file->FsContext;
    if (!node || !node->File || file->SectionObjectPointer != &node->Sections ||
        ((ULONG_PTR)file->FsContext2 & required) != required)
        return NULL;
    return node;
}

const RBT_FILE *NTAPI RbtImageFile(PFILE_OBJECT file)
{
    const RBT_VOLUME_NODE *node = volume_file(file, FILE_READ_DATA | FILE_EXECUTE);
    return node && node->File->ImageRva ? node->File : NULL;
}

const RBT_FILE *NTAPI RbtDataFile(PFILE_OBJECT file)
{
    const RBT_VOLUME_NODE *node = volume_file(file, FILE_READ_DATA);
    return node && !node->File->ImageRva ? node->File : NULL;
}

NTSTATUS NTAPI RbtReadImage(PFILE_OBJECT file, PLARGE_INTEGER offset, PVOID buffer,
                            ULONG length, PIO_STATUS_BLOCK iosb)
{
    const RBT_VOLUME_NODE *node = volume_file(file, FILE_READ_DATA);
    NTSTATUS status = STATUS_SUCCESS;
    iosb->Information = 0;
    if (!node) {
        status = STATUS_ACCESS_DENIED;
    } else if (offset->QuadPart < 0) {
        status = STATUS_INVALID_PARAMETER;
    } else if (length) {
        LONGLONG remaining = node->Header.FileSize.QuadPart - offset->QuadPart;
        if (remaining <= 0) {
            status = STATUS_END_OF_FILE;
        } else {
            const UCHAR *bytes = (const UCHAR *)(ULONG_PTR)(RBT_VOLUME_BASE + node->File->Offset);
            if (remaining < length) length = (ULONG)remaining;
            RtlCopyMemory(buffer, bytes + offset->QuadPart, length);
            iosb->Information = length;
        }
    }
    iosb->Status = status;
    return status;
}

static NTSTATUS volume_read(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    LARGE_INTEGER offset = stack->Parameters.Read.ByteOffset;
    ULONG length = stack->Parameters.Read.Length;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;

    /* Ordinary reads are buffered by I/O; IoPageRead supplies an MDL. */
    if (length && irp->MdlAddress) {
        buffer = MmGetSystemAddressForMdlSafe(irp->MdlAddress, NormalPagePriority);
        if (!buffer) return STATUS_INSUFFICIENT_RESOURCES;
    }

    NTSTATUS status = RbtReadImage(file, &offset, buffer, length, &irp->IoStatus);
    if (NT_SUCCESS(status) && irp->IoStatus.Information &&
        (file->Flags & FO_SYNCHRONOUS_IO) && !(irp->Flags & IRP_PAGING_IO))
        file->CurrentByteOffset.QuadPart = offset.QuadPart + irp->IoStatus.Information;
    return status;
}

static NTSTATUS volume_query_name(const RBT_VOLUME *volume, const RBT_VOLUME_NODE *node,
                                  PFILE_NAME_INFORMATION info, ULONG length, PULONG_PTR written)
{
    const ULONG headerSize = FIELD_OFFSET(FILE_NAME_INFORMATION, FileName);
    if (length < headerSize) return STATUS_INFO_LENGTH_MISMATCH;

    ULONG directory = node->File ? node->Directory : (ULONG)(node - volume->Nodes);
    const UNICODE_STRING *prefix = &volume_directories[directory].Prefix;
    ULONG prefixLength = prefix->Length;
    ULONG nameLength = 0;
    if (node->File)
        nameLength = node->Name.Length;
    else if (directory != VolumeRoot)
        prefixLength -= sizeof(WCHAR);

    /* FileNameLength is the full byte length even when only a prefix fits. */
    ULONG available = length - headerSize;
    ULONG prefixBytes = min(prefixLength, available);
    ULONG nameBytes = min(nameLength, available - prefixBytes);
    info->FileNameLength = prefixLength + nameLength;
    RtlCopyMemory(info->FileName, prefix->Buffer, prefixBytes);
    if (nameBytes)
        RtlCopyMemory((PUCHAR)info->FileName + prefixBytes, node->Name.Buffer, nameBytes);
    *written = headerSize + prefixBytes + nameBytes;
    return available < info->FileNameLength ? STATUS_BUFFER_OVERFLOW : STATUS_SUCCESS;
}

static NTSTATUS volume_query(PDEVICE_OBJECT device, PIRP irp, PIO_STACK_LOCATION stack)
{
    const RBT_VOLUME_NODE *node = stack->FileObject->FsContext;
    if (!node) return STATUS_INVALID_DEVICE_REQUEST;

    const FSRTL_COMMON_FCB_HEADER *header = &node->Header;
    BOOLEAN directory = !node->File;
    ULONG attributes = directory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_READONLY;
    ULONG length = stack->Parameters.QueryFile.Length;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;

    /* IopQueryAttributesFile creates a dummy FILE_OBJECT, then sends this
     * same buffered query IRP. No handle or Fast I/O path is needed. */
    switch (stack->Parameters.QueryFile.FileInformationClass) {
    case FileNameInformation:
        return volume_query_name(device->DeviceExtension, node, buffer, length,
                                 &irp->IoStatus.Information);
    case FileBasicInformation: {
        PFILE_BASIC_INFORMATION info = buffer;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->FileAttributes = attributes;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileNetworkOpenInformation: {
        PFILE_NETWORK_OPEN_INFORMATION info = buffer;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->FileAttributes = attributes;
        info->AllocationSize = header->AllocationSize;
        info->EndOfFile = header->FileSize;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileStandardInformation: {
        PFILE_STANDARD_INFORMATION info = buffer;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->AllocationSize = header->AllocationSize;
        info->EndOfFile = header->FileSize;
        info->NumberOfLinks = 1;
        info->Directory = directory;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

static VOID volume_cleanup(PFILE_OBJECT file)
{
    RBT_VOLUME_NODE *node = file->FsContext;

    /* Keep the FCB and open rights until close: MM can still hold the object
     * and page from it after the last handle is gone. */
    if (node && file->ReadAccess) {
        volume_lock(node);
        if (!(file->Flags & FO_CLEANUP_COMPLETE)) {
            IoRemoveShareAccess(file, &node->Shares);
            file->Flags |= FO_CLEANUP_COMPLETE;
        }
        volume_unlock(node);
    } else {
        file->Flags |= FO_CLEANUP_COMPLETE;
    }
}

static NTSTATUS NTAPI volume_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    NTSTATUS status = STATUS_SUCCESS;
    irp->IoStatus.Information = 0;

    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        status = volume_create(device, stack);
        if (NT_SUCCESS(status)) irp->IoStatus.Information = FILE_OPENED;
        break;
    case IRP_MJ_READ:
        status = volume_read(irp, stack);
        break;
    case IRP_MJ_QUERY_INFORMATION:
        status = volume_query(device, irp, stack);
        break;
    case IRP_MJ_CLEANUP:
        volume_cleanup(stack->FileObject);
        break;
    case IRP_MJ_CLOSE:
        stack->FileObject->FsContext = stack->FileObject->FsContext2 = NULL;
        stack->FileObject->SectionObjectPointer = NULL;
        break;
    case IRP_MJ_WRITE:
        status = STATUS_MEDIA_WRITE_PROTECTED;
        break;
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    irp->IoStatus.Status = status;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static NTSTATUS NTAPI volume_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING deviceName = RTL_CONSTANT_STRING(L"\\Device\\RbtBootVolume");
    UNICODE_STRING drive = RTL_CONSTANT_STRING(L"\\??\\C:");
    UNICODE_STRING root = RTL_CONSTANT_STRING(L"\\SystemRoot");
    UNICODE_STRING rootTarget = RTL_CONSTANT_STRING(L"\\Device\\RbtBootVolume" RBT_REACTOS_PATH);
    const RBT_MEDIA *media = volume_boot_media;
    ULONG count = VolumeDirectoryCount + media->Count;
    ULONG initialized = 0;
    PDEVICE_OBJECT device;
    UNREFERENCED_PARAMETER(registryPath);

    driver->Flags |= DRVO_LEGACY_DRIVER;
    driver->MajorFunction[IRP_MJ_CREATE] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_READ] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_QUERY_INFORMATION] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_CLEANUP] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_CLOSE] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_WRITE] = volume_dispatch;

    NTSTATUS status = IoCreateDevice(driver, sizeof(RBT_VOLUME) + count * sizeof(RBT_VOLUME_NODE),
                                     &deviceName, FILE_DEVICE_DISK_FILE_SYSTEM,
                                     FILE_DEVICE_SECURE_OPEN | FILE_READ_ONLY_DEVICE,
                                     FALSE, &device);
    if (!NT_SUCCESS(status)) return status;

    RBT_VOLUME *volume = device->DeviceExtension;
    volume->Count = media->Count;
    if (!volume_init_files(volume, media)) {
        status = STATUS_INVALID_PARAMETER;
        goto fail;
    }
    for (; initialized < count; ++initialized) {
        RBT_VOLUME_NODE *node = &volume->Nodes[initialized];
        status = ExInitializeResourceLite(&node->Resource);
        if (!NT_SUCCESS(status)) goto fail;
        node->Header.NodeByteSize = sizeof(*node);
        node->Header.Resource = &node->Resource;
        node->Header.IsFastIoPossible = FastIoIsNotPossible;
    }
    device->Flags |= DO_BUFFERED_IO;

    status = IoCreateSymbolicLink(&drive, &deviceName);
    if (!NT_SUCCESS(status)) goto fail;
    status = IoCreateSymbolicLink(&root, &rootTarget);
    if (!NT_SUCCESS(status)) {
        IoDeleteSymbolicLink(&drive);
        goto fail;
    }

    IopReadyDeviceObjects(driver);
    return STATUS_SUCCESS;

fail:
    while (initialized) ExDeleteResourceLite(&volume->Nodes[--initialized].Resource);
    IoDeleteDevice(device);
    return status;
}

BOOLEAN NTAPI RbtStartVolume(const RBT_MEDIA *media)
{
    UNICODE_STRING driverName = RTL_CONSTANT_STRING(L"\\Driver\\RbtBootVolume");
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    /* RBT_BOOT_MEDIA spans two immutable pages, asserted in volume.h. */
    if (!media || media->Count > RBT_FILE_MAX || media->Reserved)
        return FALSE;

    volume_boot_media = media;
    NTSTATUS status = IoCreateDriver(&driverName, volume_driver_init);
    volume_boot_media = NULL;
    if (!NT_SUCCESS(status))
        DbgPrint("RBT volume: driver creation failed: 0x%08lx\n", (ULONG)status);
    return NT_SUCCESS(status);
}
