/* A private flat D: for small application documents. The bytes and names,
 * not handles, are committed with this instance's DEFAULT hive at F12 or
 * normal shutdown. Without a disk grant this is a RAM volume. No execution,
 * writable mappings, subdirectories or access to the underlying device. */
#include <ntoskrnl.h>
#include "documents.h"

/* FsRtlIsNameInExpression is an ntoskrnl export alias for this RTL function. */
extern BOOLEAN NTAPI RtlIsNameInExpression(PUNICODE_STRING, PUNICODE_STRING, BOOLEAN, PWCH);

#define DOC_TAG 'coDR'
#define DOC_COUNT 4
#define DOC_NAME 64
/* An 8 KiB value needs at most three 4 KiB hive blocks including
 * the bin/cell headers. Leave space in the 64 KiB DEFAULT slot for
 * the registry's own keys and application preferences. */
#define DOC_BYTES (2 * PAGE_SIZE)

typedef struct {
    FSRTL_COMMON_FCB_HEADER Header;
    SECTION_OBJECT_POINTERS Sections;
    SHARE_ACCESS Shares;
    UNICODE_STRING Name;
    WCHAR Chars[DOC_NAME];
    PUCHAR Bytes;
    ULONG Opens;
    BOOLEAN Dirty;
    BOOLEAN Restored;
    BOOLEAN DeletePending;
} DOCUMENT;

typedef struct {
    ULONG Next;
    UNICODE_STRING Pattern;
    WCHAR Chars[DOC_NAME];
} SEARCH;

static PDEVICE_OBJECT drive;
static ERESOURCE lock;
static DOCUMENT root, files[DOC_COUNT];
static UCHAR contents[DOC_COUNT][DOC_BYTES];
/* Slots are stable while open. Only the first occupant of each slot can
 * have a value from the previous checkpoint to remove. */
static WCHAR removed[DOC_COUNT][DOC_NAME];
static UNICODE_STRING directory = RTL_CONSTANT_STRING(L"\\Registry\\User\\.Default\\Documents");

static VOID acquire(VOID)
{
    FsRtlEnterFileSystem();
    ExAcquireResourceExclusiveLite(&lock, TRUE);
}

static VOID release(VOID)
{
    ExReleaseResourceLite(&lock);
    FsRtlExitFileSystem();
}

static BOOLEAN valid_name(PCUNICODE_STRING name)
{
    ULONG n = name->Length / sizeof(WCHAR);
    if (!n || n >= DOC_NAME || name->Length % sizeof(WCHAR) ||
        name->Buffer[n - 1] == L'.' || name->Buffer[n - 1] == L' ') return FALSE;
    for (ULONG i = 0; i < n; ++i)
        if (name->Buffer[i] < L' ' || wcschr(L"\\/:*?\"<>|", name->Buffer[i])) return FALSE;
    return TRUE;
}

static VOID init_file(DOCUMENT *doc, PCUNICODE_STRING name)
{
    doc->Header.NodeByteSize = sizeof(*doc);
    doc->Header.Resource = &lock;
    doc->Header.IsFastIoPossible = FastIoIsNotPossible;
    if (name) {
        doc->Header.AllocationSize.QuadPart = DOC_BYTES;
        doc->Bytes = contents[doc - files];
        RtlInitEmptyUnicodeString(&doc->Name, doc->Chars, sizeof(doc->Chars));
        RtlCopyUnicodeString(&doc->Name, name);
    }
}

static VOID resize(DOCUMENT *doc, ULONG size)
{
    ULONG prior = doc->Header.FileSize.LowPart;
    if (size > prior) RtlZeroMemory(doc->Bytes + prior, size - prior);
    doc->Header.FileSize.QuadPart = doc->Header.ValidDataLength.QuadPart = size;
    doc->Dirty = TRUE;
}

static NTSTATUS restore(VOID)
{
    OBJECT_ATTRIBUTES attrs;
    HANDLE key;
    InitializeObjectAttributes(&attrs, &directory, OBJ_KERNEL_HANDLE | OBJ_CASE_INSENSITIVE, NULL, NULL);
    NTSTATUS status = ZwOpenKey(&key, KEY_QUERY_VALUE, &attrs);
    if (status == STATUS_OBJECT_NAME_NOT_FOUND) return STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) return status;
    ULONG capacity = sizeof(KEY_VALUE_FULL_INFORMATION) + DOC_NAME * sizeof(WCHAR) + DOC_BYTES;
    PKEY_VALUE_FULL_INFORMATION value = ExAllocatePoolWithTag(PagedPool, capacity, DOC_TAG);
    if (!value) status = STATUS_INSUFFICIENT_RESOURCES;
    for (ULONG count = 0; NT_SUCCESS(status); ++count) {
        ULONG used;
        status = ZwEnumerateValueKey(key, count, KeyValueFullInformation, value, capacity, &used);
        if (status == STATUS_NO_MORE_ENTRIES) {
            status = STATUS_SUCCESS;
            break;
        }
        if (!NT_SUCCESS(status)) break;
        UNICODE_STRING name = {value->NameLength, value->NameLength, value->Name};
        if (count == DOC_COUNT || !valid_name(&name) || value->Type != REG_BINARY ||
            value->DataLength > DOC_BYTES || (value->DataLength &&
            (value->DataOffset > used || value->DataLength > used - value->DataOffset))) {
            status = STATUS_DATA_ERROR;
            break;
        }
        DOCUMENT *doc = &files[count];
        init_file(doc, &name);
        doc->Restored = TRUE;
        doc->Header.FileSize.QuadPart = doc->Header.ValidDataLength.QuadPart = value->DataLength;
        if (value->DataLength)
            RtlCopyMemory(doc->Bytes, (PUCHAR)value + value->DataOffset, value->DataLength);
    }
    if (value) ExFreePoolWithTag(value, DOC_TAG);
    ZwClose(key);
    return status;
}

NTSTATUS RbtSaveDocuments(VOID)
{
    OBJECT_ATTRIBUTES attrs;
    HANDLE key = NULL;
    NTSTATUS status = STATUS_SUCCESS;
    InitializeObjectAttributes(&attrs, &directory, OBJ_KERNEL_HANDLE | OBJ_CASE_INSENSITIVE, NULL, NULL);
    acquire();
    for (ULONG i = 0; i < DOC_COUNT; ++i) {
        if (!removed[i][0] && !files[i].Dirty) continue;
        status = ZwCreateKey(&key, KEY_SET_VALUE, &attrs, 0, NULL, REG_OPTION_NON_VOLATILE, NULL);
        break;
    }
    /* Remove old names before writing replacements: a recreated name
     * may have moved to a different slot, including a lower one. */
    for (ULONG i = 0; key && NT_SUCCESS(status) && i < DOC_COUNT; ++i) {
        if (!removed[i][0]) continue;
        UNICODE_STRING name;
        RtlInitUnicodeString(&name, removed[i]);
        status = ZwDeleteValueKey(key, &name);
        if (NT_SUCCESS(status)) removed[i][0] = 0;
    }
    for (ULONG i = 0; key && NT_SUCCESS(status) && i < DOC_COUNT; ++i) {
        DOCUMENT *doc = &files[i];
        if (!doc->Dirty) continue;
        status = ZwSetValueKey(key, &doc->Name, 0, REG_BINARY, doc->Bytes, doc->Header.FileSize.LowPart);
        if (NT_SUCCESS(status)) {
            doc->Restored = TRUE;
            doc->Dirty = FALSE;
        }
    }
    if (key) ZwClose(key);
    release();
    return status;
}

static NTSTATUS create(PIO_STACK_LOCATION stack, PULONG_PTR result)
{
    PFILE_OBJECT file = stack->FileObject;
    ACCESS_MASK access = stack->Parameters.Create.SecurityContext->AccessState->OriginalDesiredAccess;
    ULONG options = stack->Parameters.Create.Options;
    ULONG disposition = options >> 24;
    UNICODE_STRING name = file->FileName;
    if ((options & (FILE_DELETE_ON_CLOSE | FILE_OPEN_BY_FILE_ID | FILE_NO_INTERMEDIATE_BUFFERING)) ||
        stack->Parameters.Create.EaLength || (stack->Flags & SL_OPEN_TARGET_DIRECTORY))
        return STATUS_NOT_SUPPORTED;
    if (file->RelatedFileObject) {
        PFILE_OBJECT parent = file->RelatedFileObject;
        if (parent->DeviceObject != drive || parent->FsContext != &root ||
            (parent->Flags & FO_CLEANUP_COMPLETE)) return STATUS_INVALID_HANDLE;
    } else if (name.Length && name.Buffer[0] == L'\\') {
        ++name.Buffer;
        name.Length -= sizeof(WCHAR);
    }
    DOCUMENT *doc = &root;
    BOOLEAN fresh = FALSE;
    BOOLEAN overwrite = disposition == FILE_OVERWRITE || disposition == FILE_OVERWRITE_IF;
    if (!name.Length) {
        if (options & FILE_NON_DIRECTORY_FILE) return STATUS_FILE_IS_A_DIRECTORY;
        if (disposition != FILE_OPEN) return STATUS_ACCESS_DENIED;
        if (access & ~(FILE_GENERIC_READ | FILE_GENERIC_EXECUTE)) return STATUS_ACCESS_DENIED;
    } else {
        if (!valid_name(&name)) return STATUS_OBJECT_NAME_INVALID;
        if (options & FILE_DIRECTORY_FILE) return STATUS_NOT_A_DIRECTORY;
        if (access & ~(FILE_GENERIC_READ | FILE_GENERIC_WRITE | DELETE)) return STATUS_ACCESS_DENIED;
        if (disposition == FILE_SUPERSEDE || disposition > FILE_OVERWRITE_IF) return STATUS_NOT_SUPPORTED;
        if (overwrite && !(access & FILE_WRITE_DATA)) return STATUS_ACCESS_DENIED;
        doc = NULL;
        DOCUMENT *available = NULL;
        for (ULONG i = 0; i < DOC_COUNT; ++i) {
            if (!files[i].Name.Length) {
                if (!available) available = &files[i];
                continue;
            }
            if (RtlEqualUnicodeString(&name, &files[i].Name, TRUE)) {
                if (files[i].DeletePending) return STATUS_DELETE_PENDING;
                if ((file->Flags & FO_OPENED_CASE_SENSITIVE) &&
                    !RtlEqualUnicodeString(&name, &files[i].Name, FALSE)) return STATUS_OBJECT_NAME_NOT_FOUND;
                doc = &files[i];
                break;
            }
        }
        if (!doc) {
            if (disposition == FILE_OPEN || disposition == FILE_OVERWRITE) return STATUS_OBJECT_NAME_NOT_FOUND;
            if (!available) return STATUS_DISK_FULL;
            doc = available;
            fresh = TRUE;
        } else if (disposition == FILE_CREATE) return STATUS_OBJECT_NAME_COLLISION;
    }
    NTSTATUS status = IoCheckShareAccess(access, stack->Parameters.Create.ShareAccess,
                                         file, &doc->Shares, TRUE);
    if (!NT_SUCCESS(status)) return status;
    if (fresh) init_file(doc, &name);
    ++doc->Opens;
    if (fresh || overwrite) resize(doc, 0);
    file->FsContext = doc;
    if (doc != &root) {
        file->FsContext2 = (PVOID)(ULONG_PTR)access;
        file->SectionObjectPointer = &doc->Sections;
    }
    *result = fresh ? FILE_CREATED : overwrite ? FILE_OVERWRITTEN : FILE_OPENED;
    return STATUS_SUCCESS;
}

static DOCUMENT *readable(PFILE_OBJECT file)
{
    if (!drive || !file || file->DeviceObject != drive || !file->FsContext || file->FsContext == &root ||
        (file->Flags & FO_CLEANUP_COMPLETE) || !((ULONG_PTR)file->FsContext2 & FILE_READ_DATA)) return NULL;
    return file->FsContext;
}

BOOLEAN RbtDocumentSize(PFILE_OBJECT file, PULONG length)
{
    DOCUMENT *doc = readable(file);
    if (!doc) return FALSE;
    *length = doc->Header.FileSize.LowPart;
    return TRUE;
}

static NTSTATUS read_bytes(DOCUMENT *doc, LONGLONG offset, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb)
{
    if (!doc) return STATUS_ACCESS_DENIED;
    if (offset < 0) return STATUS_INVALID_PARAMETER;
    if (!length) return STATUS_SUCCESS;
    if (offset >= doc->Header.FileSize.QuadPart) return STATUS_END_OF_FILE;
    length = min(length, doc->Header.FileSize.LowPart - (ULONG)offset);
    RtlCopyMemory(buffer, doc->Bytes + offset, length);
    iosb->Information = length;
    return STATUS_SUCCESS;
}

/* PAGE_READONLY mappings are snapshots, like the NLS file sections. */
NTSTATUS RbtReadDocument(PFILE_OBJECT file, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb)
{
    acquire();
    NTSTATUS status = read_bytes(readable(file), 0, buffer, length, iosb);
    release();
    return status;
}

static NTSTATUS transfer(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    DOCUMENT *doc = file->FsContext;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;
    BOOLEAN write = stack->MajorFunction == IRP_MJ_WRITE;
    LONGLONG offset = write ? stack->Parameters.Write.ByteOffset.QuadPart : stack->Parameters.Read.ByteOffset.QuadPart;
    ULONG length = write ? stack->Parameters.Write.Length : stack->Parameters.Read.Length;
    if (doc == &root) return STATUS_FILE_IS_A_DIRECTORY;
    if (!write) {
        NTSTATUS status = read_bytes(readable(file), offset, buffer, length, &irp->IoStatus);
        if (!NT_SUCCESS(status)) return status;
    } else {
        ACCESS_MASK access = (ULONG_PTR)file->FsContext2;
        if (!(access & (FILE_WRITE_DATA | FILE_APPEND_DATA))) return STATUS_ACCESS_DENIED;
        if (offset == -1 || !(access & FILE_WRITE_DATA)) offset = doc->Header.FileSize.QuadPart;
        if (offset < 0) return STATUS_INVALID_PARAMETER;
        if (offset > DOC_BYTES || length > DOC_BYTES - offset) return STATUS_DISK_FULL;
        if (!length) return STATUS_SUCCESS;
        if (offset > doc->Header.FileSize.QuadPart) resize(doc, offset);
        RtlCopyMemory(doc->Bytes + offset, buffer, length);
        doc->Header.FileSize.QuadPart = doc->Header.ValidDataLength.QuadPart =
            max(doc->Header.FileSize.QuadPart, offset + length);
        doc->Dirty = TRUE;
        irp->IoStatus.Information = length;
    }
    if (file->Flags & FO_SYNCHRONOUS_IO) file->CurrentByteOffset.QuadPart = offset + irp->IoStatus.Information;
    return STATUS_SUCCESS;
}

static NTSTATUS query(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    DOCUMENT *doc = file->FsContext;
    ULONG attributes = doc == &root ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_ARCHIVE;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;
    ULONG size = stack->Parameters.QueryFile.Length;
    switch (stack->Parameters.QueryFile.FileInformationClass) {
    case FileBasicInformation: {
        PFILE_BASIC_INFORMATION info = buffer;
        if (size < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->FileAttributes = attributes;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileAttributeTagInformation: {
        PFILE_ATTRIBUTE_TAG_INFORMATION info = buffer;
        if (size < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        info->FileAttributes = attributes;
        info->ReparseTag = 0;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileNetworkOpenInformation: {
        PFILE_NETWORK_OPEN_INFORMATION info = buffer;
        if (size < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->FileAttributes = attributes;
        info->EndOfFile = doc->Header.FileSize;
        info->AllocationSize = doc->Header.AllocationSize;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileStandardInformation: {
        PFILE_STANDARD_INFORMATION info = buffer;
        if (size < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->Directory = doc == &root;
        info->NumberOfLinks = 1;
        info->DeletePending = doc->DeletePending;
        info->EndOfFile = doc->Header.FileSize;
        info->AllocationSize = doc->Header.AllocationSize;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FilePositionInformation: {
        PFILE_POSITION_INFORMATION info = buffer;
        if (size < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        info->CurrentByteOffset = file->CurrentByteOffset;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

static NTSTATUS set_info(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    DOCUMENT *doc = file->FsContext;
    if (doc == &root) return STATUS_FILE_IS_A_DIRECTORY;
    if (stack->Parameters.SetFile.FileInformationClass == FileDispositionInformation) {
        PFILE_DISPOSITION_INFORMATION info = irp->AssociatedIrp.SystemBuffer;
        if (stack->Parameters.SetFile.Length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        if (!file->DeleteAccess) return STATUS_ACCESS_DENIED;
        doc->DeletePending = file->DeletePending = info->DeleteFile;
        return STATUS_SUCCESS;
    }
    if (stack->Parameters.SetFile.Length < sizeof(LARGE_INTEGER)) return STATUS_INFO_LENGTH_MISMATCH;
    LONGLONG size = ((PLARGE_INTEGER)irp->AssociatedIrp.SystemBuffer)->QuadPart;
    if (size < 0) return STATUS_INVALID_PARAMETER;
    switch (stack->Parameters.SetFile.FileInformationClass) {
    case FilePositionInformation:
        file->CurrentByteOffset.QuadPart = size;
        return STATUS_SUCCESS;
    case FileAllocationInformation:
    case FileEndOfFileInformation:
        if (!((ULONG_PTR)file->FsContext2 & FILE_WRITE_DATA)) return STATUS_ACCESS_DENIED;
        if (size > DOC_BYTES) return STATUS_DISK_FULL;
        if (stack->Parameters.SetFile.FileInformationClass == FileEndOfFileInformation ||
            size < doc->Header.FileSize.QuadPart) resize(doc, size);
        return STATUS_SUCCESS;
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

static NTSTATUS enumerate(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    if (file->FsContext != &root || stack->MinorFunction != IRP_MN_QUERY_DIRECTORY)
        return STATUS_INVALID_DEVICE_REQUEST;
    FILE_INFORMATION_CLASS kind = stack->Parameters.QueryDirectory.FileInformationClass;
    if (kind != FileBothDirectoryInformation && kind != FileFullDirectoryInformation)
        return STATUS_INVALID_INFO_CLASS;
    SEARCH *search = file->FsContext2;
    BOOLEAN first = !search || (stack->Flags & SL_RESTART_SCAN);
    if (!search) {
        PUNICODE_STRING pattern = stack->Parameters.QueryDirectory.FileName;
        if (pattern && pattern->Length > sizeof(search->Chars)) return STATUS_NAME_TOO_LONG;
        search = ExAllocatePoolZero(PagedPool, sizeof(*search), DOC_TAG);
        if (!search) return STATUS_INSUFFICIENT_RESOURCES;
        if (pattern) {
            RtlInitEmptyUnicodeString(&search->Pattern, search->Chars, sizeof(search->Chars));
            RtlCopyUnicodeString(&search->Pattern, pattern);
        }
        file->FsContext2 = search;
    }
    if (first) search->Next = 0;
    while (search->Next < DOC_COUNT) {
        DOCUMENT *doc = &files[search->Next];
        if (!doc->Name.Length || (search->Pattern.Length &&
            !RtlIsNameInExpression(&search->Pattern, &doc->Name, TRUE, NULL))) {
            ++search->Next;
            continue;
        }
        /* One result per request; both structures share the fixed fields. */
        PFILE_BOTH_DIR_INFORMATION info = irp->AssociatedIrp.SystemBuffer;
        ULONG offset = kind == FileBothDirectoryInformation ? FIELD_OFFSET(FILE_BOTH_DIR_INFORMATION, FileName) :
                                                             FIELD_OFFSET(FILE_FULL_DIR_INFORMATION, FileName);
        ULONG used = offset + doc->Name.Length;
        if (stack->Parameters.QueryDirectory.Length < used) return STATUS_BUFFER_OVERFLOW;
        RtlZeroMemory(info, offset);
        info->FileIndex = search->Next++;
        /* Newly written files carry ARCHIVE. A zero DOS attribute mask
         * would also match USER32's exclusive DDL_DIRECTORY filter. */
        info->FileAttributes = FILE_ATTRIBUTE_ARCHIVE;
        info->AllocationSize = doc->Header.AllocationSize;
        info->EndOfFile = doc->Header.FileSize;
        info->FileNameLength = doc->Name.Length;
        RtlCopyMemory((PUCHAR)info + offset, doc->Name.Buffer, doc->Name.Length);
        irp->IoStatus.Information = used;
        return STATUS_SUCCESS;
    }
    return first ? STATUS_NO_SUCH_FILE : STATUS_NO_MORE_FILES;
}

static NTSTATUS NTAPI dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    PFILE_OBJECT file = stack->FileObject;
    DOCUMENT *doc = file->FsContext;
    NTSTATUS status = STATUS_SUCCESS;
    irp->IoStatus.Information = 0;
    acquire();
    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        status = create(stack, &irp->IoStatus.Information);
        break;
    case IRP_MJ_CLEANUP:
        if (doc && !(file->Flags & FO_CLEANUP_COMPLETE)) {
            IoRemoveShareAccess(file, &doc->Shares);
            file->Flags |= FO_CLEANUP_COMPLETE;
            /* Metadata-only opens aren't counted by IoCheckShareAccess. */
            if (!--doc->Opens && doc->DeletePending) {
                if (doc->Restored)
                    RtlCopyMemory(removed[doc - files], doc->Chars, doc->Name.Length + sizeof(WCHAR));
                RtlZeroMemory(doc, sizeof(*doc));
            }
        }
        break;
    case IRP_MJ_CLOSE:
        if (doc == &root && file->FsContext2) ExFreePoolWithTag(file->FsContext2, DOC_TAG);
        file->FsContext = file->FsContext2 = file->SectionObjectPointer = NULL;
        break;
    case IRP_MJ_READ:
    case IRP_MJ_WRITE:
        status = transfer(irp, stack);
        break;
    case IRP_MJ_QUERY_INFORMATION:
        status = query(irp, stack);
        break;
    case IRP_MJ_SET_INFORMATION:
        status = set_info(irp, stack);
        break;
    case IRP_MJ_DIRECTORY_CONTROL:
        status = enumerate(irp, stack);
        break;
    case IRP_MJ_QUERY_VOLUME_INFORMATION: {
        PFILE_FS_DEVICE_INFORMATION info = irp->AssociatedIrp.SystemBuffer;
        if (stack->Parameters.QueryVolume.FsInformationClass != FileFsDeviceInformation)
            status = STATUS_INVALID_INFO_CLASS;
        else if (stack->Parameters.QueryVolume.Length < sizeof(*info)) status = STATUS_INFO_LENGTH_MISMATCH;
        else {
            info->DeviceType = FILE_DEVICE_DISK;
            info->Characteristics = device->Characteristics;
            irp->IoStatus.Information = sizeof(*info);
        }
        break;
    }
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
    }
    release();
    irp->IoStatus.Status = status;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static NTSTATUS NTAPI init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING device = RTL_CONSTANT_STRING(L"\\Device\\RbtDocuments");
    UNICODE_STRING letter = RTL_CONSTANT_STRING(L"\\??\\D:");
    static const UCHAR requests[] = {IRP_MJ_CREATE, IRP_MJ_CLEANUP, IRP_MJ_CLOSE, IRP_MJ_READ,
        IRP_MJ_WRITE, IRP_MJ_QUERY_INFORMATION, IRP_MJ_SET_INFORMATION, IRP_MJ_DIRECTORY_CONTROL,
        IRP_MJ_QUERY_VOLUME_INFORMATION};
    UNREFERENCED_PARAMETER(registryPath);
    driver->Flags |= DRVO_LEGACY_DRIVER;
    for (ULONG i = 0; i < RTL_NUMBER_OF(requests); ++i) driver->MajorFunction[requests[i]] = dispatch;
    NTSTATUS status = restore();
    if (!NT_SUCCESS(status)) return status;
    status = ExInitializeResourceLite(&lock);
    if (!NT_SUCCESS(status)) return status;
    init_file(&root, NULL);
    status = IoCreateDevice(driver, 0, &device, FILE_DEVICE_DISK_FILE_SYSTEM,
                            FILE_DEVICE_SECURE_OPEN, FALSE, &drive);
    if (NT_SUCCESS(status)) {
        drive->Flags |= DO_BUFFERED_IO;
        status = IoCreateSymbolicLink(&letter, &device);
        if (NT_SUCCESS(status)) {
            IopReadyDeviceObjects(driver);
            return status;
        }
        IoDeleteDevice(drive);
        drive = NULL;
    }
    ExDeleteResourceLite(&lock);
    return status;
}

BOOLEAN NTAPI RbtStartDocuments(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtDocuments");
    NTSTATUS status = IoCreateDriver(&name, init);
    if (!NT_SUCCESS(status)) DbgPrint("RBT documents: mount failed: 0x%08lx\n", (ULONG)status);
    return NT_SUCCESS(status);
}
