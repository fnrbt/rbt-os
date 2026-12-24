/* Capability interjection devices for hosted ReactOS instances:
 *   \Device\RbtCap      - per-process revocable service IOCTL broker
 *   \Device\RbtPowerbox - per-process revocable flat single-file grants
 *   \RbtDomains\P<pid>  - per-process isolated object directory helper
 *
 * Deny-by-default on open and re-validated on every IOCTL/read/write so live
 * revocation immediately fails already-open HANDLEs with STATUS_ACCESS_DENIED.
 * FileObject->FsContext2 stores only a generation-tagged GrantId, never a raw
 * unvalidated pointer. */
#include <ntoskrnl.h>
#include "rbtcap.h"

#define RBTCAP_TAG          'paCR'
#define RBTCAP_MAX_FILE_CAP (1u << 20)
#define RBTCAP_SLOT_MASK    0xffu
#define RBTCAP_GEN_SHIFT    8u
#define RBTCAP_GEN_MASK     0x00ffffffu

typedef struct _RBTCAP_GRANT {
    ULONG GrantId;
    PEPROCESS Owner;
    WCHAR Service[RBTCAP_SERVICE_MAX];
    ULONG AllowedIoctlMask;
    BOOLEAN Revoked;
    BOOLEAN Active;
} RBTCAP_GRANT;

typedef struct _RBTCAP_FILE {
    ULONG GrantId;
    PEPROCESS Owner;
    WCHAR Alias[RBTCAP_ALIAS_MAX];
    PUCHAR Data;
    ULONG Size;
    ULONG Capacity;
    ULONG OpenCount;
    BOOLEAN Writable;
    BOOLEAN Revoked;
    BOOLEAN Active;
} RBTCAP_FILE;

static PDEVICE_OBJECT capDevice;
static PDEVICE_OBJECT powerboxDevice;
static ERESOURCE capLock;
static BOOLEAN capLockReady;
static HANDLE domainsRoot;

static RBTCAP_GRANT capGrants[RBTCAP_MAX_GRANTS];
static RBTCAP_FILE powerboxFiles[RBTCAP_MAX_FILES];
static ULONG nextCapGen = 1u;
static ULONG nextFileGen = 1u;

static VOID cap_acquire(VOID)
{
    FsRtlEnterFileSystem();
    ExAcquireResourceExclusiveLite(&capLock, TRUE);
}

static VOID cap_release(VOID)
{
    ExReleaseResourceLite(&capLock);
    FsRtlExitFileSystem();
}

static ULONG make_grant_id(ULONG *genCounter, ULONG slotIndex)
{
    ULONG gen = (*genCounter) & RBTCAP_GEN_MASK;
    if (!gen) gen = 1u;
    *genCounter = ((gen + 1u) & RBTCAP_GEN_MASK);
    if (!*genCounter) *genCounter = 1u;
    return (gen << RBTCAP_GEN_SHIFT) | (slotIndex & RBTCAP_SLOT_MASK);
}

static BOOLEAN valid_flat_name(PCUNICODE_STRING name, ULONG maxChars)
{
    if (!name || !name->Buffer || !name->Length || (name->Length % sizeof(WCHAR)))
        return FALSE;
    ULONG n = name->Length / sizeof(WCHAR);
    if (n >= maxChars) return FALSE;
    if (n == 1 && name->Buffer[0] == L'.') return FALSE;
    if (n == 2 && name->Buffer[0] == L'.' && name->Buffer[1] == L'.') return FALSE;
    if (name->Buffer[n - 1] == L'.' || name->Buffer[n - 1] == L' ') return FALSE;
    for (ULONG i = 0; i < n; ++i) {
        WCHAR c = name->Buffer[i];
        if (c < L' ' || wcschr(L"\\/:*?\"<>|", c)) return FALSE;
    }
    return TRUE;
}

static BOOLEAN valid_flat_cstr(PCWSTR str, ULONG maxChars, PUNICODE_STRING out)
{
    if (!str) return FALSE;
    ULONG len = 0;
    while (len < maxChars && str[len]) ++len;
    if (!len || len >= maxChars) return FALSE;
    out->Buffer = (PWSTR)str;
    out->Length = (USHORT)(len * sizeof(WCHAR));
    out->MaximumLength = out->Length;
    return valid_flat_name(out, maxChars);
}

static BOOLEAN strip_leading_slash(PCUNICODE_STRING src, PUNICODE_STRING dst)
{
    *dst = *src;
    if (dst->Length >= sizeof(WCHAR) && dst->Buffer && dst->Buffer[0] == L'\\') {
        dst->Buffer++;
        dst->Length -= sizeof(WCHAR);
        dst->MaximumLength = dst->Length;
    }
    return TRUE;
}

static RBTCAP_GRANT *lookup_cap_grant_active(ULONG grantId)
{
    ULONG idx = grantId & RBTCAP_SLOT_MASK;
    if (!(grantId >> RBTCAP_GEN_SHIFT) || idx >= RBTCAP_MAX_GRANTS) return NULL;
    RBTCAP_GRANT *slot = &capGrants[idx];
    if (!slot->Active || slot->Revoked || slot->GrantId != grantId) return NULL;
    return slot;
}

static RBTCAP_FILE *lookup_powerbox_any(ULONG grantId)
{
    ULONG idx = grantId & RBTCAP_SLOT_MASK;
    if (!(grantId >> RBTCAP_GEN_SHIFT) || idx >= RBTCAP_MAX_FILES) return NULL;
    RBTCAP_FILE *slot = &powerboxFiles[idx];
    if (!slot->Active || slot->GrantId != grantId) return NULL;
    return slot;
}

static RBTCAP_FILE *lookup_powerbox_active(ULONG grantId)
{
    RBTCAP_FILE *slot = lookup_powerbox_any(grantId);
    if (!slot || slot->Revoked) return NULL;
    return slot;
}

static VOID release_powerbox_slot_locked(RBTCAP_FILE *slot)
{
    if (slot->Data) {
        ExFreePoolWithTag(slot->Data, RBTCAP_TAG);
        slot->Data = NULL;
    }
    RtlZeroMemory(slot, sizeof(*slot));
}

NTSTATUS NTAPI RbtCapGrant(PEPROCESS owner,
                           PCWSTR service,
                           ULONG allowedIoctlMask,
                           PULONG outGrantId)
{
    UNICODE_STRING svc;
    if (!capLockReady || !owner || !outGrantId) return STATUS_INVALID_PARAMETER;
    if (!valid_flat_cstr(service, RBTCAP_SERVICE_MAX, &svc)) return STATUS_OBJECT_NAME_INVALID;

    NTSTATUS status = STATUS_INSUFFICIENT_RESOURCES;
    cap_acquire();
    for (ULONG i = 0; i < RBTCAP_MAX_GRANTS; ++i) {
        RBTCAP_GRANT *slot = &capGrants[i];
        if (slot->Active) continue;
        RtlZeroMemory(slot, sizeof(*slot));
        slot->GrantId = make_grant_id(&nextCapGen, i);
        slot->Owner = owner;
        RtlCopyMemory(slot->Service, svc.Buffer, svc.Length);
        slot->Service[svc.Length / sizeof(WCHAR)] = L'\0';
        slot->AllowedIoctlMask = allowedIoctlMask;
        slot->Revoked = FALSE;
        slot->Active = TRUE;
        *outGrantId = slot->GrantId;
        status = STATUS_SUCCESS;
        break;
    }
    cap_release();
    return status;
}

NTSTATUS NTAPI RbtCapRevoke(ULONG grantId)
{
    if (!capLockReady) return STATUS_DEVICE_NOT_READY;
    NTSTATUS status = STATUS_NOT_FOUND;
    cap_acquire();
    RBTCAP_GRANT *slot = lookup_cap_grant_active(grantId);
    if (slot) {
        slot->Revoked = TRUE;
        slot->Active = FALSE;
        slot->Owner = NULL;
        slot->AllowedIoctlMask = 0;
        slot->Service[0] = L'\0';
        status = STATUS_SUCCESS;
    }
    cap_release();
    return status;
}

NTSTATUS NTAPI RbtPowerboxGrant(PEPROCESS owner,
                                PCWSTR alias,
                                const VOID *initial,
                                ULONG size,
                                ULONG capacity,
                                BOOLEAN writable,
                                PULONG outGrantId)
{
    UNICODE_STRING name;
    if (!capLockReady || !owner || !outGrantId) return STATUS_INVALID_PARAMETER;
    if (!valid_flat_cstr(alias, RBTCAP_ALIAS_MAX, &name)) return STATUS_OBJECT_NAME_INVALID;
    if (size > capacity || (size && !initial)) return STATUS_INVALID_PARAMETER;
    if (capacity > RBTCAP_MAX_FILE_CAP) return STATUS_INSUFFICIENT_RESOURCES;

    PUCHAR buf = NULL;
    if (capacity) {
        buf = ExAllocatePoolWithTag(PagedPool, capacity, RBTCAP_TAG);
        if (!buf) return STATUS_INSUFFICIENT_RESOURCES;
        RtlZeroMemory(buf, capacity);
        if (size) RtlCopyMemory(buf, initial, size);
    }

    NTSTATUS status = STATUS_INSUFFICIENT_RESOURCES;
    cap_acquire();
    for (ULONG i = 0; i < RBTCAP_MAX_FILES; ++i) {
        RBTCAP_FILE *slot = &powerboxFiles[i];
        if (slot->Active || slot->OpenCount) continue;
        RtlZeroMemory(slot, sizeof(*slot));
        slot->GrantId = make_grant_id(&nextFileGen, i);
        slot->Owner = owner;
        RtlCopyMemory(slot->Alias, name.Buffer, name.Length);
        slot->Alias[name.Length / sizeof(WCHAR)] = L'\0';
        slot->Data = buf;
        slot->Size = size;
        slot->Capacity = capacity;
        slot->OpenCount = 0;
        slot->Writable = writable;
        slot->Revoked = FALSE;
        slot->Active = TRUE;
        *outGrantId = slot->GrantId;
        buf = NULL;
        status = STATUS_SUCCESS;
        break;
    }
    cap_release();

    if (buf) ExFreePoolWithTag(buf, RBTCAP_TAG);
    return status;
}

NTSTATUS NTAPI RbtPowerboxRevoke(ULONG grantId)
{
    if (!capLockReady) return STATUS_DEVICE_NOT_READY;
    NTSTATUS status = STATUS_NOT_FOUND;
    cap_acquire();
    RBTCAP_FILE *slot = lookup_powerbox_active(grantId);
    if (slot) {
        slot->Revoked = TRUE;
        slot->Owner = NULL;
        if (!slot->OpenCount) release_powerbox_slot_locked(slot);
        status = STATUS_SUCCESS;
    }
    cap_release();
    return status;
}

static ACCESS_MASK map_file_access(ACCESS_MASK desired)
{
    GENERIC_MAPPING mapping = {
        FILE_GENERIC_READ,
        FILE_GENERIC_WRITE,
        FILE_GENERIC_EXECUTE,
        FILE_ALL_ACCESS
    };
    RtlMapGenericMask(&desired, &mapping);
    return desired;
}

static NTSTATUS cap_create(PIO_STACK_LOCATION stack, PULONG_PTR info)
{
    PFILE_OBJECT file = stack->FileObject;
    ULONG options = stack->Parameters.Create.Options;
    if (file->RelatedFileObject) return STATUS_INVALID_HANDLE;
    if ((options & FILE_OPEN_BY_FILE_ID) || (stack->Flags & SL_OPEN_TARGET_DIRECTORY))
        return STATUS_NOT_SUPPORTED;
    if (options & FILE_DIRECTORY_FILE) return STATUS_NOT_A_DIRECTORY;

    UNICODE_STRING service;
    strip_leading_slash(&file->FileName, &service);
    if (!valid_flat_name(&service, RBTCAP_SERVICE_MAX))
        return STATUS_OBJECT_NAME_INVALID;

    PEPROCESS caller = PsGetCurrentProcess();
    for (ULONG i = 0; i < RBTCAP_MAX_GRANTS; ++i) {
        RBTCAP_GRANT *slot = &capGrants[i];
        if (!slot->Active || slot->Revoked || slot->Owner != caller) continue;
        UNICODE_STRING slotName;
        RtlInitUnicodeString(&slotName, slot->Service);
        if (RtlEqualUnicodeString(&service, &slotName, TRUE)) {
            file->FsContext2 = (PVOID)(ULONG_PTR)slot->GrantId;
            *info = FILE_OPENED;
            return STATUS_SUCCESS;
        }
    }
    return STATUS_ACCESS_DENIED;
}

static NTSTATUS cap_ioctl(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    ULONG grantId = (ULONG)(ULONG_PTR)file->FsContext2;
    RBTCAP_GRANT *slot = lookup_cap_grant_active(grantId);
    if (!slot || slot->Owner != PsGetCurrentProcess())
        return STATUS_ACCESS_DENIED;

    ULONG code = stack->Parameters.DeviceIoControl.IoControlCode;
    ULONG inLen = stack->Parameters.DeviceIoControl.InputBufferLength;
    ULONG outLen = stack->Parameters.DeviceIoControl.OutputBufferLength;
    PVOID buf = irp->AssociatedIrp.SystemBuffer;

    switch (code) {
    case IOCTL_RBTCAP_QUERY_INFO: {
        if (!(slot->AllowedIoctlMask & RBTCAP_BIT_INFO)) return STATUS_ACCESS_DENIED;
        if (!buf || outLen < sizeof(RBTCAP_INFO)) return STATUS_BUFFER_TOO_SMALL;
        PRBTCAP_INFO out = (PRBTCAP_INFO)buf;
        RtlZeroMemory(out, sizeof(*out));
        out->Version = RBTCAP_VERSION;
        out->GrantId = slot->GrantId;
        out->OwnerPid = (ULONG_PTR)PsGetProcessId(slot->Owner);
        out->AllowedIoctlMask = slot->AllowedIoctlMask;
        RtlCopyMemory(out->Service, slot->Service, sizeof(slot->Service));
        irp->IoStatus.Information = sizeof(*out);
        return STATUS_SUCCESS;
    }
    case IOCTL_RBTCAP_CLOCK_MS: {
        if (!(slot->AllowedIoctlMask & RBTCAP_BIT_CLOCK)) return STATUS_ACCESS_DENIED;
        if (!buf || outLen < sizeof(ULONGLONG)) return STATUS_BUFFER_TOO_SMALL;
        *(PULONGLONG)buf = KeQueryInterruptTime() / 10000ULL;
        irp->IoStatus.Information = sizeof(ULONGLONG);
        return STATUS_SUCCESS;
    }
    case IOCTL_RBTCAP_LOG_WRITE: {
        if (!(slot->AllowedIoctlMask & RBTCAP_BIT_LOG)) return STATUS_ACCESS_DENIED;
        CHAR msg[RBTCAP_LOG_MAX + 1];
        ULONG limit = inLen < RBTCAP_LOG_MAX ? inLen : RBTCAP_LOG_MAX;
        ULONG len = 0;
        if (limit) {
            if (!buf) return STATUS_INVALID_PARAMETER;
            PCCHAR src = (PCCHAR)buf;
            while (len < limit && src[len]) {
                msg[len] = src[len];
                ++len;
            }
        }
        msg[len] = '\0';
        DbgPrint("[RBT-CAP-LOG] %.*s\n", (int)len, msg);
        irp->IoStatus.Information = len;
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

static NTSTATUS pb_create(PIO_STACK_LOCATION stack, PULONG_PTR info)
{
    PFILE_OBJECT file = stack->FileObject;
    ULONG options = stack->Parameters.Create.Options;
    ULONG disposition = options >> 24;
    if (file->RelatedFileObject) return STATUS_INVALID_HANDLE;
    if ((options & (FILE_DELETE_ON_CLOSE | FILE_OPEN_BY_FILE_ID)) ||
        (stack->Flags & SL_OPEN_TARGET_DIRECTORY))
        return STATUS_NOT_SUPPORTED;
    if (options & FILE_DIRECTORY_FILE) return STATUS_NOT_A_DIRECTORY;

    UNICODE_STRING alias;
    strip_leading_slash(&file->FileName, &alias);
    if (!valid_flat_name(&alias, RBTCAP_ALIAS_MAX))
        return STATUS_OBJECT_NAME_INVALID;

    ACCESS_MASK access = map_file_access(
        stack->Parameters.Create.SecurityContext->AccessState->OriginalDesiredAccess);
    PEPROCESS caller = PsGetCurrentProcess();

    for (ULONG i = 0; i < RBTCAP_MAX_FILES; ++i) {
        RBTCAP_FILE *slot = &powerboxFiles[i];
        if (!slot->Active || slot->Revoked || slot->Owner != caller) continue;
        UNICODE_STRING slotName;
        RtlInitUnicodeString(&slotName, slot->Alias);
        if (!RtlEqualUnicodeString(&alias, &slotName, TRUE)) continue;

        BOOLEAN wantsWrite = (access & (FILE_WRITE_DATA | FILE_APPEND_DATA | DELETE)) != 0;
        BOOLEAN overwrite = (disposition == FILE_OVERWRITE || disposition == FILE_OVERWRITE_IF);
        if (!slot->Writable && (wantsWrite || overwrite)) return STATUS_ACCESS_DENIED;
        if (overwrite) slot->Size = 0;

        ++slot->OpenCount;
        file->FsContext = (PVOID)(ULONG_PTR)access;
        file->FsContext2 = (PVOID)(ULONG_PTR)slot->GrantId;
        *info = overwrite ? FILE_OVERWRITTEN : FILE_OPENED;
        return STATUS_SUCCESS;
    }
    return STATUS_ACCESS_DENIED;
}

static NTSTATUS pb_transfer(PIRP irp, PIO_STACK_LOCATION stack, BOOLEAN write)
{
    PFILE_OBJECT file = stack->FileObject;
    ULONG grantId = (ULONG)(ULONG_PTR)file->FsContext2;
    ACCESS_MASK access = (ACCESS_MASK)(ULONG_PTR)file->FsContext;
    RBTCAP_FILE *slot = lookup_powerbox_active(grantId);
    if (!slot || slot->Owner != PsGetCurrentProcess())
        return STATUS_ACCESS_DENIED;

    PVOID buf = irp->AssociatedIrp.SystemBuffer;
    LONGLONG offset = write ? stack->Parameters.Write.ByteOffset.QuadPart
                            : stack->Parameters.Read.ByteOffset.QuadPart;
    ULONG length = write ? stack->Parameters.Write.Length
                         : stack->Parameters.Read.Length;

    if (!write) {
        if (!(access & FILE_READ_DATA)) return STATUS_ACCESS_DENIED;
        if (offset < 0) return STATUS_INVALID_PARAMETER;
        if (!length) return STATUS_SUCCESS;
        if (!buf) return STATUS_INVALID_PARAMETER;
        if ((ULONGLONG)offset >= slot->Size) return STATUS_END_OF_FILE;
        ULONG avail = slot->Size - (ULONG)offset;
        ULONG copy = length < avail ? length : avail;
        RtlCopyMemory(buf, slot->Data + (ULONG)offset, copy);
        irp->IoStatus.Information = copy;
        if (file->Flags & FO_SYNCHRONOUS_IO)
            file->CurrentByteOffset.QuadPart = offset + copy;
        return STATUS_SUCCESS;
    }

    if (!slot->Writable || !(access & (FILE_WRITE_DATA | FILE_APPEND_DATA)))
        return STATUS_ACCESS_DENIED;
    if (offset == -1 || !(access & FILE_WRITE_DATA)) offset = slot->Size;
    if (offset < 0) return STATUS_INVALID_PARAMETER;
    if ((ULONGLONG)offset > slot->Capacity ||
        length > slot->Capacity - (ULONG)offset)
        return STATUS_DISK_FULL;
    if (!length) return STATUS_SUCCESS;
    if (!buf) return STATUS_INVALID_PARAMETER;
    if ((ULONG)offset > slot->Size)
        RtlZeroMemory(slot->Data + slot->Size, (ULONG)offset - slot->Size);
    RtlCopyMemory(slot->Data + (ULONG)offset, buf, length);
    if ((ULONG)offset + length > slot->Size) slot->Size = (ULONG)offset + length;
    irp->IoStatus.Information = length;
    if (file->Flags & FO_SYNCHRONOUS_IO)
        file->CurrentByteOffset.QuadPart = offset + length;
    return STATUS_SUCCESS;
}

static NTSTATUS NTAPI cap_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    PFILE_OBJECT file = stack->FileObject;
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    irp->IoStatus.Information = 0;

    cap_acquire();
    if (device == capDevice) {
        switch (stack->MajorFunction) {
        case IRP_MJ_CREATE:
            status = cap_create(stack, &irp->IoStatus.Information);
            break;
        case IRP_MJ_CLOSE:
            file->FsContext2 = NULL;
            status = STATUS_SUCCESS;
            break;
        case IRP_MJ_DEVICE_CONTROL:
            status = cap_ioctl(irp, stack);
            break;
        default:
            status = STATUS_INVALID_DEVICE_REQUEST;
            break;
        }
    } else if (device == powerboxDevice) {
        switch (stack->MajorFunction) {
        case IRP_MJ_CREATE:
            status = pb_create(stack, &irp->IoStatus.Information);
            break;
        case IRP_MJ_CLEANUP:
            status = STATUS_SUCCESS;
            break;
        case IRP_MJ_CLOSE: {
            ULONG grantId = (ULONG)(ULONG_PTR)file->FsContext2;
            RBTCAP_FILE *slot = lookup_powerbox_any(grantId);
            if (slot && slot->OpenCount) {
                --slot->OpenCount;
                if (!slot->OpenCount && slot->Revoked)
                    release_powerbox_slot_locked(slot);
            }
            file->FsContext = NULL;
            file->FsContext2 = NULL;
            status = STATUS_SUCCESS;
            break;
        }
        case IRP_MJ_READ:
            status = pb_transfer(irp, stack, FALSE);
            break;
        case IRP_MJ_WRITE:
            status = pb_transfer(irp, stack, TRUE);
            break;
        default:
            status = STATUS_INVALID_DEVICE_REQUEST;
            break;
        }
    }
    cap_release();

    irp->IoStatus.Status = status;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static NTSTATUS append_wstr(WCHAR *buf, ULONG bufChars, ULONG *pos, PCWSTR s)
{
    while (*s) {
        if (*pos + 1 >= bufChars) return STATUS_BUFFER_TOO_SMALL;
        buf[(*pos)++] = *s++;
    }
    buf[*pos] = L'\0';
    return STATUS_SUCCESS;
}

static NTSTATUS append_u64_dec(WCHAR *buf, ULONG bufChars, ULONG *pos, ULONG_PTR val)
{
    WCHAR rev[24];
    ULONG n = 0;
    do {
        rev[n++] = (WCHAR)(L'0' + (val % 10));
        val /= 10;
    } while (val);
    if (*pos + n + 1 > bufChars) return STATUS_BUFFER_TOO_SMALL;
    while (n) buf[(*pos)++] = rev[--n];
    buf[*pos] = L'\0';
    return STATUS_SUCCESS;
}

static NTSTATUS format_domain_path_pid(ULONG_PTR pid,
                                       PCWSTR leaf,
                                       PUNICODE_STRING outPath,
                                       WCHAR *buf,
                                       ULONG bufChars)
{
    if (!outPath || !buf || !bufChars) return STATUS_INVALID_PARAMETER;
    if (leaf && leaf[0]) {
        UNICODE_STRING leafName;
        if (!valid_flat_cstr(leaf, RBTCAP_ALIAS_MAX, &leafName))
            return STATUS_OBJECT_NAME_INVALID;
    }
    ULONG pos = 0;
    NTSTATUS status = append_wstr(buf, bufChars, &pos, L"\\RbtDomains\\P");
    if (!NT_SUCCESS(status)) return status;
    status = append_u64_dec(buf, bufChars, &pos, pid);
    if (!NT_SUCCESS(status)) return status;
    if (leaf && leaf[0]) {
        status = append_wstr(buf, bufChars, &pos, L"\\");
        if (!NT_SUCCESS(status)) return status;
        status = append_wstr(buf, bufChars, &pos, leaf);
        if (!NT_SUCCESS(status)) return status;
    }
    outPath->Buffer = buf;
    outPath->Length = (USHORT)(pos * sizeof(WCHAR));
    outPath->MaximumLength = (USHORT)(bufChars * sizeof(WCHAR));
    return STATUS_SUCCESS;
}

static NTSTATUS ensure_domains_root(VOID)
{
    if (domainsRoot) return STATUS_SUCCESS;
    UNICODE_STRING rootName = RTL_CONSTANT_STRING(L"\\RbtDomains");
    OBJECT_ATTRIBUTES attrs;
    HANDLE handle = NULL;
    InitializeObjectAttributes(&attrs, &rootName,
                               OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE | OBJ_OPENIF,
                               NULL, NULL);
    NTSTATUS status = ZwCreateDirectoryObject(&handle, DIRECTORY_ALL_ACCESS, &attrs);
    if (!NT_SUCCESS(status)) return status;
    domainsRoot = handle;
    return STATUS_SUCCESS;
}

static NTSTATUS create_domain_dir_pid(ULONG_PTR pid, PHANDLE outDir)
{
    if (!outDir) return STATUS_INVALID_PARAMETER;
    *outDir = NULL;
    NTSTATUS status = ensure_domains_root();
    if (!NT_SUCCESS(status)) return status;

    WCHAR pathBuf[128];
    UNICODE_STRING dirPath;
    status = format_domain_path_pid(pid, NULL, &dirPath, pathBuf, RTL_NUMBER_OF(pathBuf));
    if (!NT_SUCCESS(status)) return status;

    OBJECT_ATTRIBUTES attrs;
    InitializeObjectAttributes(&attrs, &dirPath,
                               OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE | OBJ_OPENIF,
                               NULL, NULL);
    return ZwCreateDirectoryObject(outDir, DIRECTORY_ALL_ACCESS, &attrs);
}

NTSTATUS NTAPI RbtFormatDomainObjectPath(PEPROCESS process,
                                         PCWSTR leaf,
                                         PUNICODE_STRING outPath,
                                         WCHAR *buf,
                                         ULONG bufChars)
{
    if (!process) return STATUS_INVALID_PARAMETER;
    return format_domain_path_pid((ULONG_PTR)PsGetProcessId(process), leaf, outPath, buf, bufChars);
}

NTSTATUS NTAPI RbtCreateDomainNamespace(PEPROCESS process, PHANDLE outDir)
{
    if (!process || !outDir) return STATUS_INVALID_PARAMETER;
    return create_domain_dir_pid((ULONG_PTR)PsGetProcessId(process), outDir);
}

static NTSTATUS NTAPI cap_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING capName = RTL_CONSTANT_STRING(L"\\Device\\RbtCap");
    UNICODE_STRING capLink = RTL_CONSTANT_STRING(L"\\??\\RbtCap");
    UNICODE_STRING pbName = RTL_CONSTANT_STRING(L"\\Device\\RbtPowerbox");
    UNICODE_STRING pbLink = RTL_CONSTANT_STRING(L"\\??\\RbtPowerbox");
    static const UCHAR requests[] = {
        IRP_MJ_CREATE, IRP_MJ_CLEANUP, IRP_MJ_CLOSE,
        IRP_MJ_READ, IRP_MJ_WRITE, IRP_MJ_DEVICE_CONTROL
    };
    UNREFERENCED_PARAMETER(registryPath);

    driver->Flags |= DRVO_LEGACY_DRIVER;
    for (ULONG i = 0; i < RTL_NUMBER_OF(requests); ++i)
        driver->MajorFunction[requests[i]] = cap_dispatch;

    NTSTATUS status = ExInitializeResourceLite(&capLock);
    if (!NT_SUCCESS(status)) return status;
    capLockReady = TRUE;

    status = IoCreateDevice(driver, 0, &capName, FILE_DEVICE_UNKNOWN,
                            FILE_DEVICE_SECURE_OPEN, FALSE, &capDevice);
    if (!NT_SUCCESS(status)) goto fail_lock;
    capDevice->Flags |= DO_BUFFERED_IO;

    status = IoCreateSymbolicLink(&capLink, &capName);
    if (!NT_SUCCESS(status)) goto fail_cap;

    status = IoCreateDevice(driver, 0, &pbName, FILE_DEVICE_UNKNOWN,
                            FILE_DEVICE_SECURE_OPEN, FALSE, &powerboxDevice);
    if (!NT_SUCCESS(status)) goto fail_cap_link;
    powerboxDevice->Flags |= DO_BUFFERED_IO;

    status = IoCreateSymbolicLink(&pbLink, &pbName);
    if (!NT_SUCCESS(status)) goto fail_pb;

    IopReadyDeviceObjects(driver);
    return STATUS_SUCCESS;

fail_pb:
    IoDeleteDevice(powerboxDevice);
    powerboxDevice = NULL;
fail_cap_link:
    IoDeleteSymbolicLink(&capLink);
fail_cap:
    IoDeleteDevice(capDevice);
    capDevice = NULL;
fail_lock:
    capLockReady = FALSE;
    ExDeleteResourceLite(&capLock);
    return status;
}

BOOLEAN NTAPI RbtStartCapDevices(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtCap");
    NTSTATUS status = IoCreateDriver(&name, cap_driver_init);
    if (!NT_SUCCESS(status))
        DbgPrint("RBT CapSymbiosis: driver init failed: 0x%08lx\n", (ULONG)status);
    return NT_SUCCESS(status);
}

static BOOLEAN cap_expect(PCSTR step, NTSTATUS actual, NTSTATUS expected)
{
    if (actual == expected) return TRUE;
    DbgPrint("RBT CapSymbiosis FAIL: %s got 0x%08lx expected 0x%08lx\n",
             step, (ULONG)actual, (ULONG)expected);
    return FALSE;
}

static NTSTATUS open_dev_path(PCWSTR path, ACCESS_MASK access, PHANDLE outHandle)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attrs;
    IO_STATUS_BLOCK iosb;
    RtlInitUnicodeString(&name, path);
    InitializeObjectAttributes(&attrs, &name, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);
    return ZwOpenFile(outHandle, access, &attrs, &iosb,
                      FILE_SHARE_READ | FILE_SHARE_WRITE, FILE_SYNCHRONOUS_IO_NONALERT);
}

BOOLEAN NTAPI RbtProveCapSymbiosis(VOID)
{
    PEPROCESS self = PsGetCurrentProcess();
    HANDLE handle = NULL, fileHandle = NULL, dirA = NULL, dirB = NULL;
    ULONG clockGrant = 0, peerGrant = 0, fileGrant = 0;
    IO_STATUS_BLOCK iosb;
    NTSTATUS status;
    BOOLEAN ok = TRUE;

    /* 1. Deny-by-default ungranted open of \Device\RbtCap\Clock. */
    status = open_dev_path(L"\\Device\\RbtCap\\Clock", GENERIC_READ | SYNCHRONIZE, &handle);
    if (!cap_expect("ungranted RbtCap\\Clock open", status, STATUS_ACCESS_DENIED)) {
        if (NT_SUCCESS(status)) ZwClose(handle);
        return FALSE;
    }

    /* 2. Grant \Clock (INFO|CLOCK), exercise allowed & disallowed IOCTLs. */
    status = RbtCapGrant(self, L"Clock", RBTCAP_BIT_INFO | RBTCAP_BIT_CLOCK, &clockGrant);
    if (!cap_expect("RbtCapGrant Clock", status, STATUS_SUCCESS)) return FALSE;

    status = open_dev_path(L"\\Device\\RbtCap\\Clock", GENERIC_READ | SYNCHRONIZE, &handle);
    if (!cap_expect("granted RbtCap\\Clock open", status, STATUS_SUCCESS)) {
        RbtCapRevoke(clockGrant);
        return FALSE;
    }

    RBTCAP_INFO info;
    RtlZeroMemory(&info, sizeof(info));
    status = ZwDeviceIoControlFile(handle, NULL, NULL, NULL, &iosb,
                                   IOCTL_RBTCAP_QUERY_INFO, NULL, 0, &info, sizeof(info));
    if (!cap_expect("IOCTL_RBTCAP_QUERY_INFO", status, STATUS_SUCCESS) ||
        info.Version != RBTCAP_VERSION || info.GrantId != clockGrant ||
        info.OwnerPid != (ULONG_PTR)PsGetProcessId(self) ||
        info.AllowedIoctlMask != (RBTCAP_BIT_INFO | RBTCAP_BIT_CLOCK) ||
        iosb.Information != sizeof(info)) {
        ok = FALSE;
    }

    ULONGLONG ms = 0;
    status = ZwDeviceIoControlFile(handle, NULL, NULL, NULL, &iosb,
                                   IOCTL_RBTCAP_CLOCK_MS, NULL, 0, &ms, sizeof(ms));
    if (!cap_expect("IOCTL_RBTCAP_CLOCK_MS", status, STATUS_SUCCESS) ||
        iosb.Information != sizeof(ms)) {
        ok = FALSE;
    }

    const CHAR logMsg[] = "should-be-denied";
    status = ZwDeviceIoControlFile(handle, NULL, NULL, NULL, &iosb,
                                   IOCTL_RBTCAP_LOG_WRITE, (PVOID)logMsg, sizeof(logMsg) - 1,
                                   NULL, 0);
    if (!cap_expect("disallowed IOCTL_RBTCAP_LOG_WRITE", status, STATUS_ACCESS_DENIED))
        ok = FALSE;

    /* 3. Live revocation on the already-open HANDLE. */
    status = RbtCapRevoke(clockGrant);
    if (!cap_expect("RbtCapRevoke Clock", status, STATUS_SUCCESS)) ok = FALSE;
    status = ZwDeviceIoControlFile(handle, NULL, NULL, NULL, &iosb,
                                   IOCTL_RBTCAP_QUERY_INFO, NULL, 0, &info, sizeof(info));
    if (!cap_expect("post-revoke IOCTL_RBTCAP_QUERY_INFO", status, STATUS_ACCESS_DENIED))
        ok = FALSE;
    ZwClose(handle);
    handle = NULL;
    if (!ok) return FALSE;

    /* 4. Powerbox: ungranted, traversal, cross-owner, RO grant, live revoke. */
    status = open_dev_path(L"\\Device\\RbtPowerbox\\report.txt",
                           FILE_READ_DATA | SYNCHRONIZE, &fileHandle);
    if (!cap_expect("ungranted Powerbox open", status, STATUS_ACCESS_DENIED)) {
        if (NT_SUCCESS(status)) ZwClose(fileHandle);
        return FALSE;
    }

    status = open_dev_path(L"\\Device\\RbtPowerbox\\..\\secret",
                           FILE_READ_DATA | SYNCHRONIZE, &fileHandle);
    if (!cap_expect("traversal Powerbox open", status, STATUS_OBJECT_NAME_INVALID)) {
        if (NT_SUCCESS(status)) ZwClose(fileHandle);
        return FALSE;
    }

    const CHAR peerData[] = "peer";
    status = RbtPowerboxGrant((PEPROCESS)(ULONG_PTR)0x1000, L"report.txt",
                              peerData, sizeof(peerData) - 1, sizeof(peerData) - 1,
                              FALSE, &peerGrant);
    if (!cap_expect("RbtPowerboxGrant peer", status, STATUS_SUCCESS)) return FALSE;
    status = open_dev_path(L"\\Device\\RbtPowerbox\\report.txt",
                           FILE_READ_DATA | SYNCHRONIZE, &fileHandle);
    if (!cap_expect("cross-owner Powerbox open", status, STATUS_ACCESS_DENIED)) {
        if (NT_SUCCESS(status)) ZwClose(fileHandle);
        ok = FALSE;
    }
    RbtPowerboxRevoke(peerGrant);
    if (!ok) return FALSE;

    static const CHAR payload[] = "RBT-POWERBOX-RO-OK";
    ULONG payloadLen = sizeof(payload) - 1;
    status = RbtPowerboxGrant(self, L"report.txt", payload, payloadLen, payloadLen,
                              FALSE, &fileGrant);
    if (!cap_expect("RbtPowerboxGrant report.txt", status, STATUS_SUCCESS)) return FALSE;

    status = open_dev_path(L"\\Device\\RbtPowerbox\\report.txt",
                           FILE_WRITE_DATA | SYNCHRONIZE, &fileHandle);
    if (!cap_expect("RO Powerbox write open", status, STATUS_ACCESS_DENIED)) {
        if (NT_SUCCESS(status)) ZwClose(fileHandle);
        RbtPowerboxRevoke(fileGrant);
        return FALSE;
    }

    status = open_dev_path(L"\\Device\\RbtPowerbox\\report.txt",
                           FILE_READ_DATA | SYNCHRONIZE, &fileHandle);
    if (!cap_expect("RO Powerbox read open", status, STATUS_SUCCESS)) {
        RbtPowerboxRevoke(fileGrant);
        return FALSE;
    }

    CHAR readBuf[32];
    LARGE_INTEGER offset = {0};
    RtlZeroMemory(readBuf, sizeof(readBuf));
    status = ZwReadFile(fileHandle, NULL, NULL, NULL, &iosb,
                        readBuf, sizeof(readBuf), &offset, NULL);
    if (!cap_expect("RO Powerbox read", status, STATUS_SUCCESS) ||
        iosb.Information != payloadLen ||
        RtlCompareMemory(readBuf, payload, payloadLen) != payloadLen) {
        ok = FALSE;
    }

    status = RbtPowerboxRevoke(fileGrant);
    if (!cap_expect("RbtPowerboxRevoke report.txt", status, STATUS_SUCCESS)) ok = FALSE;
    offset.QuadPart = 0;
    status = ZwReadFile(fileHandle, NULL, NULL, NULL, &iosb,
                        readBuf, sizeof(readBuf), &offset, NULL);
    if (!cap_expect("post-revoke Powerbox read", status, STATUS_ACCESS_DENIED))
        ok = FALSE;
    ZwClose(fileHandle);
    fileHandle = NULL;
    if (!ok) return FALSE;

    /* 5. Per-process isolated object namespace \RbtDomains\P<pid>. */
    ULONG_PTR pidA = (ULONG_PTR)PsGetProcessId(self);
    ULONG_PTR pidB = pidA + 1u;
    WCHAR bufA[128], bufB[128], badBuf[128];
    UNICODE_STRING pathA, pathB, badPath;

    status = RbtCreateDomainNamespace(self, &dirA);
    if (!cap_expect("RbtCreateDomainNamespace self", status, STATUS_SUCCESS)) return FALSE;
    status = create_domain_dir_pid(pidB, &dirB);
    if (!cap_expect("create_domain_dir_pid peer", status, STATUS_SUCCESS)) {
        ZwClose(dirA);
        return FALSE;
    }

    status = RbtFormatDomainObjectPath(self, L"chan", &pathA, bufA, RTL_NUMBER_OF(bufA));
    if (!cap_expect("RbtFormatDomainObjectPath self", status, STATUS_SUCCESS)) ok = FALSE;
    status = format_domain_path_pid(pidB, L"chan", &pathB, bufB, RTL_NUMBER_OF(bufB));
    if (!cap_expect("format_domain_path_pid peer", status, STATUS_SUCCESS)) ok = FALSE;
    if (ok && RtlEqualUnicodeString(&pathA, &pathB, TRUE)) {
        DbgPrint("RBT CapSymbiosis FAIL: domain paths collided\n");
        ok = FALSE;
    }
    status = RbtFormatDomainObjectPath(self, L"..\\evil", &badPath, badBuf, RTL_NUMBER_OF(badBuf));
    if (!cap_expect("RbtFormatDomainObjectPath traversal", status, STATUS_OBJECT_NAME_INVALID))
        ok = FALSE;

    ZwClose(dirB);
    ZwClose(dirA);
    if (!ok) return FALSE;

    DbgPrint("RBT CapSymbiosis: PASS (RbtCap + Powerbox + LiveRevoke + DomainNS)\n");
    return TRUE;
}
