/* Capability interjection devices for hosted ReactOS instances:
 *   \Device\RbtCap      - per-process revocable service IOCTL broker
 *   \Device\RbtPowerbox - per-process revocable flat single-file grants
 *   \RbtDomains\P<pid>  - per-process isolated object directory helper
 *
 * Deny-by-default on open and re-validated on every IOCTL/read/write so live
 * revocation immediately fails already-open HANDLEs with STATUS_ACCESS_DENIED.
 * FileObject->FsContext2 stores only a generation-tagged GrantId, never a raw
 * unvalidated pointer.
 *
 * RBT_CAPDLLS adds the desktop picker: admitted executables receive private
 * grants when their process is created, P: names the Powerbox, and Powerbox
 * files answer the Win32 file calls. The picker selects an existing grant. The
 * only request that creates one is IOCTL_RBTCAP_CHOOSE on captest.exe's Picker,
 * which plays back a fixed test sequence (cap_choose); every other Picker has no
 * chooser. In that build FsContext2 also carries the open's rights in its upper
 * half, and FsContext is a real FCB header. */
#include <ntoskrnl.h>
#include "rbtcap.h"
#ifdef RBT_CAPDLLS
#include "volume.h"
#include "picker.h"

C_ASSERT(RBTCAP_BIT_PICK == (1u << 3));
C_ASSERT(sizeof(RBTCAP_PICK) == sizeof(ULONG) + RBTCAP_ALIAS_MAX * sizeof(WCHAR));
C_ASSERT(sizeof(RBTCAP_ENUM_PICK) == RBTCAP_ALIAS_MAX * sizeof(WCHAR));
C_ASSERT(sizeof(ULONG_PTR) == 8);
#endif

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
#ifdef RBT_CAPDLLS
    ULONG Decision; /* One-based next entry of decisions[]; 0 is no chooser. */
#endif
    BOOLEAN Revoked;
    BOOLEAN Active;
} RBTCAP_GRANT;

typedef struct _RBTCAP_FILE {
#ifdef RBT_CAPDLLS
    FSRTL_COMMON_FCB_HEADER Header; /* First: FsContext points here. */
    SHARE_ACCESS Shares;
#endif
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

static VOID pb_set_size(RBTCAP_FILE *slot, ULONG size)
{
    slot->Size = size;
#ifdef RBT_CAPDLLS
    slot->Header.FileSize.QuadPart = slot->Header.ValidDataLength.QuadPart = size;
#endif
}

static VOID revoke_cap_locked(RBTCAP_GRANT *slot)
{
    slot->Revoked = TRUE;
    slot->Active = FALSE;
    slot->Owner = NULL;
    slot->AllowedIoctlMask = 0;
#ifdef RBT_CAPDLLS
    slot->Decision = 0;
#endif
    slot->Service[0] = L'\0';
}

/* Open handles keep the slot, but not the authority, until they close. */
static VOID revoke_powerbox_locked(RBTCAP_FILE *slot)
{
    slot->Revoked = TRUE;
    slot->Owner = NULL;
    if (!slot->OpenCount) release_powerbox_slot_locked(slot);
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
        revoke_cap_locked(slot);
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
#ifdef RBT_CAPDLLS
        slot->Header.NodeByteSize = sizeof(*slot);
        slot->Header.Resource = &capLock;
        slot->Header.IsFastIoPossible = FastIoIsNotPossible;
        slot->Header.AllocationSize.QuadPart = capacity;
#endif
        pb_set_size(slot, size);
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
        revoke_powerbox_locked(slot);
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

#ifdef RBT_CAPDLLS
static RBTCAP_FILE *find_powerbox_locked(PEPROCESS owner, PCUNICODE_STRING alias)
{
    for (ULONG i = 0; i < RBTCAP_MAX_FILES; ++i) {
        RBTCAP_FILE *slot = &powerboxFiles[i];
        if (!slot->Active || slot->Revoked || slot->Owner != owner) continue;
        UNICODE_STRING name;
        RtlInitUnicodeString(&name, slot->Alias);
        if (RtlEqualUnicodeString(alias, &name, TRUE)) return slot;
    }
    return NULL;
}

/* The user chose a name in a trusted dialog. Confirm that it is one of the
 * caller's own live grants, with write authority for a save. A missing and
 * an insufficient grant look the same to the caller. */
static NTSTATUS cap_pick(PIRP irp, ULONG inLen, ULONG outLen)
{
    PVOID buf = irp->AssociatedIrp.SystemBuffer;
    if (!buf || inLen != sizeof(RBTCAP_PICK)) return STATUS_INVALID_PARAMETER;
    if (outLen < sizeof(ULONG)) return STATUS_BUFFER_TOO_SMALL;

    RBTCAP_PICK pick;
    UNICODE_STRING alias;
    RtlCopyMemory(&pick, buf, sizeof(pick)); /* The reply shares this buffer. */
    if (pick.Save > 1) return STATUS_INVALID_PARAMETER;
    if (!valid_flat_cstr(pick.Alias, RTL_NUMBER_OF(pick.Alias), &alias))
        return STATUS_OBJECT_NAME_INVALID;

    RBTCAP_FILE *slot = find_powerbox_locked(PsGetCurrentProcess(), &alias);
    if (!slot || (pick.Save && !slot->Writable)) return STATUS_ACCESS_DENIED;
    *(PULONG)buf = slot->GrantId;
    irp->IoStatus.Information = sizeof(ULONG);
    return STATUS_SUCCESS;
}

/* Name the caller's own live grants, one per call. The ordinal counts only
 * those, so it says nothing about other processes' grants or slot numbers. */
static NTSTATUS cap_enum_pick(PIRP irp, ULONG inLen, ULONG outLen)
{
    PVOID buf = irp->AssociatedIrp.SystemBuffer;
    if (!buf || inLen != sizeof(ULONG)) return STATUS_INVALID_PARAMETER;
    if (outLen < sizeof(RBTCAP_ENUM_PICK)) return STATUS_BUFFER_TOO_SMALL;

    ULONG remaining = *(PULONG)buf; /* The reply shares this buffer. */
    PEPROCESS caller = PsGetCurrentProcess();
    for (ULONG i = 0; i < RBTCAP_MAX_FILES; ++i) {
        RBTCAP_FILE *slot = &powerboxFiles[i];
        if (!slot->Active || slot->Revoked || slot->Owner != caller) continue;
        if (remaining--) continue;
        /* Grant creation zeroed the slot, so the alias is already padded. */
        RtlCopyMemory(buf, slot->Alias, sizeof(RBTCAP_ENUM_PICK));
        irp->IoStatus.Information = sizeof(RBTCAP_ENUM_PICK);
        return STATUS_SUCCESS;
    }
    return STATUS_NO_MORE_ENTRIES;
}

/* Test fixture, not a chooser: the answers captest.exe gets, in order, each once.
 * captest.c repeats the aliases and contents. */
static const struct {
    ULONG Save;
    NTSTATUS Refusal; /* Used when there is no alias to grant. */
    PCWSTR Alias;
    PCSTR Data;
    ULONG Size, Capacity;
    BOOLEAN Writable;
} decisions[] = {
    { 0, STATUS_CANCELLED, NULL, NULL, 0, 0, FALSE },
    { 1, STATUS_ACCESS_DENIED, NULL, NULL, 0, 0, FALSE },
    { 0, STATUS_SUCCESS, L"rbt-3f9c51e7.dat", "broker open", 11, 11, FALSE },
    { 1, STATUS_SUCCESS, L"rbt-a82d06b4.dat", NULL, 0, 64, TRUE },
};

/* cap_ioctl has checked the owner and the right, and capLock is held. A request
 * that is malformed or in the wrong mode leaves the sequence where it was. */
static NTSTATUS cap_choose(RBTCAP_GRANT *grant, PIRP irp, ULONG inLen, ULONG outLen)
{
    PVOID buf = irp->AssociatedIrp.SystemBuffer;
    if (!grant->Decision) return STATUS_INVALID_DEVICE_REQUEST;
    if (!buf || inLen != sizeof(ULONG) || outLen != sizeof(RBTCAP_ENUM_PICK))
        return STATUS_INVALID_PARAMETER;
    ULONG save = *(PULONG)buf; /* The reply shares this buffer. */
    if (save > 1) return STATUS_INVALID_PARAMETER;

    ULONG i = grant->Decision - 1;
    if (save != decisions[i].Save) return STATUS_ACCESS_DENIED;
    /* Spent from here on, even if the grant below fails. */
    grant->Decision = i + 1 < RTL_NUMBER_OF(decisions) ? i + 2 : 0;
    if (!decisions[i].Alias) return decisions[i].Refusal;

    UNICODE_STRING alias;
    ULONG id;
    RtlInitUnicodeString(&alias, decisions[i].Alias);
    if (find_powerbox_locked(grant->Owner, &alias)) return STATUS_OBJECT_NAME_COLLISION;
    NTSTATUS status = RbtPowerboxGrant(grant->Owner, decisions[i].Alias, decisions[i].Data,
                                       decisions[i].Size, decisions[i].Capacity,
                                       decisions[i].Writable, &id);
    if (!NT_SUCCESS(status)) return status;
    /* Still locked, so the new slot is live. Its alias is zero padded. */
    RtlCopyMemory(buf, lookup_powerbox_active(id)->Alias, sizeof(RBTCAP_ENUM_PICK));
    irp->IoStatus.Information = sizeof(RBTCAP_ENUM_PICK);
    return STATUS_SUCCESS;
}
#endif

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
#ifdef RBT_CAPDLLS
    case IOCTL_RBTCAP_PICK:
        if (!(slot->AllowedIoctlMask & RBTCAP_BIT_PICK)) return STATUS_ACCESS_DENIED;
        return cap_pick(irp, inLen, outLen);
    case IOCTL_RBTCAP_ENUM_PICK:
        if (!(slot->AllowedIoctlMask & RBTCAP_BIT_PICK)) return STATUS_ACCESS_DENIED;
        return cap_enum_pick(irp, inLen, outLen);
    case IOCTL_RBTCAP_CHOOSE:
        if (!(slot->AllowedIoctlMask & RBTCAP_BIT_PICK)) return STATUS_ACCESS_DENIED;
        return cap_choose(slot, irp, inLen, outLen);
#endif
    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

#ifdef RBT_CAPDLLS
static ACCESS_MASK pb_access(PFILE_OBJECT file)
{
    return (ACCESS_MASK)((ULONG_PTR)file->FsContext2 >> 32);
}

/* The one gate for every operation after create. A handle duplicated into
 * another process, or outliving its grant, resolves to nothing here. */
static RBTCAP_FILE *pb_slot(PFILE_OBJECT file, ACCESS_MASK required)
{
    RBTCAP_FILE *slot = lookup_powerbox_active((ULONG)(ULONG_PTR)file->FsContext2);
    if (!slot || slot->Owner != PsGetCurrentProcess() ||
        (file->Flags & FO_CLEANUP_COMPLETE) || (pb_access(file) & required) != required)
        return NULL;
    return slot;
}

static NTSTATUS pb_create(PIO_STACK_LOCATION stack, PULONG_PTR info)
{
    PFILE_OBJECT file = stack->FileObject;
    ULONG options = stack->Parameters.Create.Options;
    ULONG disposition = options >> 24;
    if (file->RelatedFileObject) return STATUS_INVALID_HANDLE;
    if ((options & (FILE_DELETE_ON_CLOSE | FILE_OPEN_BY_FILE_ID | FILE_NO_INTERMEDIATE_BUFFERING)) ||
        stack->Parameters.Create.EaLength || (stack->Flags & SL_OPEN_TARGET_DIRECTORY))
        return STATUS_NOT_SUPPORTED;
    if (options & FILE_DIRECTORY_FILE) return STATUS_NOT_A_DIRECTORY;

    UNICODE_STRING alias;
    strip_leading_slash(&file->FileName, &alias);
    if (!valid_flat_name(&alias, RBTCAP_ALIAS_MAX)) return STATUS_OBJECT_NAME_INVALID;
    RBTCAP_FILE *slot = find_powerbox_locked(PsGetCurrentProcess(), &alias);
    if (!slot) return STATUS_ACCESS_DENIED;

    /* Allow-list the rights: no delete, execute, security or MAXIMUM_ALLOWED. */
    ACCESS_MASK access = map_file_access(
        stack->Parameters.Create.SecurityContext->AccessState->OriginalDesiredAccess);
    ACCESS_MASK allowed = FILE_GENERIC_READ;
    if (slot->Writable) allowed |= FILE_GENERIC_WRITE;
    if (access & ~allowed) return STATUS_ACCESS_DENIED;

    BOOLEAN overwrite = disposition == FILE_OVERWRITE || disposition == FILE_OVERWRITE_IF;
    if (disposition == FILE_SUPERSEDE || disposition > FILE_OVERWRITE_IF) return STATUS_NOT_SUPPORTED;
    if (disposition == FILE_CREATE) return STATUS_OBJECT_NAME_COLLISION;
    if (overwrite && !(access & FILE_WRITE_DATA)) return STATUS_ACCESS_DENIED;
    NTSTATUS status = IoCheckShareAccess(access, stack->Parameters.Create.ShareAccess,
                                         file, &slot->Shares, TRUE);
    if (!NT_SUCCESS(status)) return status;
    if (overwrite) pb_set_size(slot, 0);

    ++slot->OpenCount;
    file->FsContext = &slot->Header;
    file->FsContext2 = (PVOID)(((ULONG_PTR)access << 32) | slot->GrantId);
    *info = overwrite ? FILE_OVERWRITTEN : FILE_OPENED;
    return STATUS_SUCCESS;
}

static VOID pb_cleanup(PFILE_OBJECT file)
{
    RBTCAP_FILE *slot = lookup_powerbox_any((ULONG)(ULONG_PTR)file->FsContext2);
    if (slot && !(file->Flags & FO_CLEANUP_COMPLETE)) IoRemoveShareAccess(file, &slot->Shares);
    file->Flags |= FO_CLEANUP_COMPLETE;
}

static NTSTATUS pb_query(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    FILE_INFORMATION_CLASS kind = stack->Parameters.QueryFile.FileInformationClass;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;
    ULONG size = stack->Parameters.QueryFile.Length;
    /* As in NT, size and position need only the handle; attributes need a right. */
    BOOLEAN sizeOnly = kind == FileStandardInformation || kind == FilePositionInformation;
    RBTCAP_FILE *slot = pb_slot(file, sizeOnly ? 0 : FILE_READ_ATTRIBUTES);
    if (!slot) return STATUS_ACCESS_DENIED;
    ULONG attributes = slot->Writable ? FILE_ATTRIBUTE_ARCHIVE : FILE_ATTRIBUTE_READONLY;

    switch (kind) {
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
        info->EndOfFile = slot->Header.FileSize;
        info->AllocationSize = slot->Header.AllocationSize;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileStandardInformation: {
        PFILE_STANDARD_INFORMATION info = buffer;
        if (size < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->NumberOfLinks = 1;
        info->EndOfFile = slot->Header.FileSize;
        info->AllocationSize = slot->Header.AllocationSize;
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

static NTSTATUS pb_set(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    FILE_INFORMATION_CLASS kind = stack->Parameters.SetFile.FileInformationClass;
    BOOLEAN position = kind == FilePositionInformation;
    RBTCAP_FILE *slot = pb_slot(file, position ? 0 : FILE_WRITE_DATA);
    if (!slot || (!position && !slot->Writable)) return STATUS_ACCESS_DENIED;
    if (!position && kind != FileEndOfFileInformation && kind != FileAllocationInformation)
        return STATUS_INVALID_INFO_CLASS;

    /* All three classes are a single LARGE_INTEGER. */
    if (stack->Parameters.SetFile.Length < sizeof(LARGE_INTEGER)) return STATUS_INFO_LENGTH_MISMATCH;
    LONGLONG value = ((PLARGE_INTEGER)irp->AssociatedIrp.SystemBuffer)->QuadPart;
    if (value < 0) return STATUS_INVALID_PARAMETER;
    if (position) {
        file->CurrentByteOffset.QuadPart = value;
        return STATUS_SUCCESS;
    }
    if (value > slot->Capacity) return STATUS_DISK_FULL;
    ULONG size = (ULONG)value;
    /* Allocation can truncate a file but never extends it. */
    if (kind == FileAllocationInformation && size >= slot->Size) return STATUS_SUCCESS;
    if (size > slot->Size) RtlZeroMemory(slot->Data + slot->Size, size - slot->Size);
    pb_set_size(slot, size);
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI RbtPowerboxSize(PFILE_OBJECT file, PULONG length)
{
    if (!powerboxDevice || !file || file->DeviceObject != powerboxDevice)
        return STATUS_INVALID_FILE_FOR_SECTION;
    cap_acquire();
    RBTCAP_FILE *slot = pb_slot(file, FILE_READ_DATA);
    if (slot) *length = slot->Size;
    cap_release();
    return slot ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
}

NTSTATUS NTAPI RbtPowerboxRead(PFILE_OBJECT file, PVOID buffer, ULONG length,
                               PIO_STATUS_BLOCK iosb)
{
    iosb->Information = 0;
    if (!powerboxDevice || !file || file->DeviceObject != powerboxDevice)
        return iosb->Status = STATUS_INVALID_FILE_FOR_SECTION;
    cap_acquire();
    RBTCAP_FILE *slot = pb_slot(file, FILE_READ_DATA);
    if (slot) {
        length = min(length, slot->Size);
        if (length) RtlCopyMemory(buffer, slot->Data, length);
        iosb->Information = length;
    }
    cap_release();
    return iosb->Status = slot ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
}
#else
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
        if (overwrite) pb_set_size(slot, 0);

        ++slot->OpenCount;
        file->FsContext = (PVOID)(ULONG_PTR)access;
        file->FsContext2 = (PVOID)(ULONG_PTR)slot->GrantId;
        *info = overwrite ? FILE_OVERWRITTEN : FILE_OPENED;
        return STATUS_SUCCESS;
    }
    return STATUS_ACCESS_DENIED;
}
#endif

static NTSTATUS pb_transfer(PIRP irp, PIO_STACK_LOCATION stack, BOOLEAN write)
{
    PFILE_OBJECT file = stack->FileObject;
#ifdef RBT_CAPDLLS
    ACCESS_MASK access = pb_access(file);
    RBTCAP_FILE *slot = pb_slot(file, 0); /* Data rights are checked below. */
    if (!slot) return STATUS_ACCESS_DENIED;
#else
    ULONG grantId = (ULONG)(ULONG_PTR)file->FsContext2;
    ACCESS_MASK access = (ACCESS_MASK)(ULONG_PTR)file->FsContext;
    RBTCAP_FILE *slot = lookup_powerbox_active(grantId);
    if (!slot || slot->Owner != PsGetCurrentProcess())
        return STATUS_ACCESS_DENIED;
#endif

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
    if ((ULONG)offset + length > slot->Size) pb_set_size(slot, (ULONG)offset + length);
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
#ifdef RBT_CAPDLLS
            pb_cleanup(file);
#endif
            status = STATUS_SUCCESS;
            break;
#ifdef RBT_CAPDLLS
        case IRP_MJ_QUERY_INFORMATION:
            status = pb_query(irp, stack);
            break;
        case IRP_MJ_SET_INFORMATION:
            status = pb_set(irp, stack);
            break;
#endif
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

#ifdef RBT_CAPDLLS
#define FILES_PER_LAUNCH 2

/* Each entry holds a process reference, so a grant's owner address cannot be
 * reused by another process while the grant is live. */
static PEPROCESS launches[RBTCAP_MAX_FILES / FILES_PER_LAUNCH];

static VOID revoke_owner_locked(PEPROCESS owner)
{
    for (ULONG i = 0; i < RBTCAP_MAX_GRANTS; ++i)
        if (capGrants[i].Active && capGrants[i].Owner == owner) revoke_cap_locked(&capGrants[i]);
    for (ULONG i = 0; i < RBTCAP_MAX_FILES; ++i)
        if (powerboxFiles[i].Active && powerboxFiles[i].Owner == owner)
            revoke_powerbox_locked(&powerboxFiles[i]);
}

/* The caller holds its own reference. Safe to repeat. */
static VOID retire_launch(PEPROCESS process)
{
    BOOLEAN listed = FALSE;
    cap_acquire();
    revoke_owner_locked(process);
    for (ULONG i = 0; i < RTL_NUMBER_OF(launches); ++i) {
        if (launches[i] != process) continue;
        launches[i] = NULL;
        listed = TRUE;
    }
    cap_release();
    if (listed) ObDereferenceObject(process);
}

/* NT reports exit from a process's last thread. One that was created but never
 * given a thread has no exit notice, so drop it once no handle can start it. */
static VOID sweep_launches(VOID)
{
    for (ULONG i = 0; i < RTL_NUMBER_OF(launches); ++i) {
        cap_acquire();
        PEPROCESS process = launches[i];
        if (process && !process->ActiveThreads && !OBJECT_TO_OBJECT_HEADER(process)->HandleCount) {
            revoke_owner_locked(process);
            launches[i] = NULL;
        } else {
            process = NULL;
        }
        cap_release();
        /* This may delete the process, so never under the lock. */
        if (process) ObDereferenceObject(process);
    }
}

/* Identity is the image section's file in the immutable boot catalog, not the
 * command line, the PEB or the truncated EPROCESS name. */
static BOOLEAN is_picker_client(PEPROCESS process, PBOOLEAN fixture)
{
    static const UNICODE_STRING clients[] = {
        RTL_CONSTANT_STRING(L"captest.exe"), /* First: the only one with the fixture. */
        RTL_CONSTANT_STRING(L"notepad.exe"),
    };
    BOOLEAN admitted = FALSE;
    *fixture = FALSE;
    if (!ExAcquireRundownProtection(&process->RundownProtect)) return FALSE;
    PSECTION section = process->SectionObject;
    if (section && section->u.Flags.Image) {
        const RBT_FILE *image =
            RbtImageFile(((PMM_IMAGE_SECTION_OBJECT)section->Segment)->FileObject);
        if (image) {
            UNICODE_STRING name;
            RtlInitUnicodeString(&name, image->Name);
            for (ULONG i = 0; i < RTL_NUMBER_OF(clients); ++i) {
                if (!RtlEqualUnicodeString(&name, &clients[i], TRUE)) continue;
                admitted = TRUE;
                *fixture = i == 0;
            }
        }
    }
    ExReleaseRundownProtection(&process->RundownProtect);
    return admitted;
}

static VOID grant_launch(PEPROCESS process, BOOLEAN fixture)
{
    static const CHAR notes[] = "hello", public[] = "read";
    NTSTATUS status = STATUS_INSUFFICIENT_RESOURCES;
    ULONG id;

    ObReferenceObject(process);
    cap_acquire();
    for (ULONG i = 0; i < RTL_NUMBER_OF(launches); ++i) {
        if (launches[i]) continue;
        launches[i] = process;
        status = STATUS_SUCCESS;
        break;
    }
    cap_release();
    if (!NT_SUCCESS(status)) {
        ObDereferenceObject(process);
    } else {
        /* One hold, so this Picker is never visible without its sequence. */
        cap_acquire();
        status = RbtCapGrant(process, L"Picker", RBTCAP_BIT_PICK, &id);
        if (NT_SUCCESS(status) && fixture) lookup_cap_grant_active(id)->Decision = 1;
        cap_release();
        if (NT_SUCCESS(status))
            status = RbtCapGrant(process, L"Clock", RBTCAP_BIT_INFO | RBTCAP_BIT_CLOCK, &id);
        if (NT_SUCCESS(status))
            status = RbtPowerboxGrant(process, L"notes.txt", notes, sizeof(notes) - 1,
                                      8192, TRUE, &id);
        if (NT_SUCCESS(status))
            status = RbtPowerboxGrant(process, L"public.txt", public, sizeof(public) - 1,
                                      sizeof(public) - 1, FALSE, &id);
        /* The process handle is already visible to its creator, which could
         * have run and ended the process before this point. */
        if (NT_SUCCESS(status) && PspIsProcessExiting(process)) status = STATUS_PROCESS_IS_TERMINATING;
        /* All or nothing: the client still runs, without any authority. */
        if (!NT_SUCCESS(status)) retire_launch(process);
    }
    DbgPrint("RBT CapDlls: pid %p grants: 0x%08lx\n", PsGetProcessId(process), (ULONG)status);
}

/* PspCreateProcess calls this before returning the process to its creator, so
 * grants precede the first user instruction. Exit arrives from the last thread,
 * before NT closes the process's handles. */
static VOID NTAPI launch_notify(HANDLE parent, HANDLE id, BOOLEAN create)
{
    PEPROCESS process;
    UNREFERENCED_PARAMETER(parent);
    if (!NT_SUCCESS(PsLookupProcessByProcessId(id, &process))) return;
    if (!create) {
        retire_launch(process);
    } else {
        BOOLEAN fixture;
        sweep_launches();
        if (is_picker_client(process, &fixture)) grant_launch(process, fixture);
    }
    ObDereferenceObject(process);
}

/* The last step of driver startup; undoes itself on failure. */
static NTSTATUS start_picker(PUNICODE_STRING powerbox)
{
    UNICODE_STRING drive = RTL_CONSTANT_STRING(L"\\??\\P:");
    if (!RBT_DESKTOP_BOOT) return STATUS_SUCCESS;
    NTSTATUS status = IoCreateSymbolicLink(&drive, powerbox);
    if (!NT_SUCCESS(status)) return status;
    status = PsSetCreateProcessNotifyRoutine(launch_notify, FALSE);
    if (!NT_SUCCESS(status)) IoDeleteSymbolicLink(&drive);
    return status;
}
#endif

static NTSTATUS NTAPI cap_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING capName = RTL_CONSTANT_STRING(L"\\Device\\RbtCap");
    UNICODE_STRING capLink = RTL_CONSTANT_STRING(L"\\??\\RbtCap");
    UNICODE_STRING pbName = RTL_CONSTANT_STRING(L"\\Device\\RbtPowerbox");
    UNICODE_STRING pbLink = RTL_CONSTANT_STRING(L"\\??\\RbtPowerbox");
    static const UCHAR requests[] = {
        IRP_MJ_CREATE, IRP_MJ_CLEANUP, IRP_MJ_CLOSE,
        IRP_MJ_READ, IRP_MJ_WRITE, IRP_MJ_DEVICE_CONTROL,
#ifdef RBT_CAPDLLS
        IRP_MJ_QUERY_INFORMATION, IRP_MJ_SET_INFORMATION,
#endif
    };
#ifdef RBT_CAPDLLS
    /* The I/O manager reports this type itself; Win32 maps it to a disk file. */
    const DEVICE_TYPE powerboxType = FILE_DEVICE_DISK_FILE_SYSTEM;
#else
    const DEVICE_TYPE powerboxType = FILE_DEVICE_UNKNOWN;
#endif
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

    status = IoCreateDevice(driver, 0, &pbName, powerboxType,
                            FILE_DEVICE_SECURE_OPEN, FALSE, &powerboxDevice);
    if (!NT_SUCCESS(status)) goto fail_cap_link;
    powerboxDevice->Flags |= DO_BUFFERED_IO;

    status = IoCreateSymbolicLink(&pbLink, &pbName);
    if (!NT_SUCCESS(status)) goto fail_pb;

#ifdef RBT_CAPDLLS
    status = start_picker(&pbName);
    if (!NT_SUCCESS(status)) {
        IoDeleteSymbolicLink(&pbLink);
        goto fail_pb;
    }
#endif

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

#if RBT_NT_EXTERNAL
extern NTSTATUS NTAPI RbtWatchRenderExit(VOID);
#endif

#if RBT_NT_EXTERNAL
#define RENDER_MIN_BYTES 28u
#define RENDER_MAX_BYTES (4u << 20)
#define RENDER_MAX_ROOT  4095u

typedef BOOLEAN (NTAPI *RL_RESOLVE_GPU)(ULONG_PTR, PEPROCESS, ULONG, PULONG, PULONG, PULONG, PBOOLEAN);

/* boot.c: pack and present a frame now, so the host learns a new binding. */
extern BOOLEAN NTAPI RbtRefreshRootless(VOID);

/* Synchronous. As with split.c's trap_exec, do not rely on the kernel to
 * preserve floating-point state. */
static LONG64 render_exec(ULONG64 ticket, ULONG64 surface, ULONG64 width, ULONG64 height,
                          ULONG64 hwnd)
{
    register ULONG64 r8 __asm__("r8") = height;
    register ULONG64 r9 __asm__("r9") = hwnd;
    ULONG mxcsr;
    LONG64 result;
    __asm__ volatile("stmxcsr %0" : "=m"(mxcsr));
    __asm__ volatile("syscall\n\tcld"
                     : "=a"(result), "+D"(ticket), "+S"(surface), "+d"(width), "+r"(r8), "+r"(r9)
                     : "0"(0x71ULL)
                     : "rcx", "r10", "r11", "memory", "cc",
                       "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "xmm6", "xmm7",
                       "xmm8", "xmm9", "xmm10", "xmm11", "xmm12", "xmm13", "xmm14", "xmm15");
    __asm__ volatile("ldmxcsr %0" : : "m"(mxcsr));
    return result;
}

/* The current process is the only authority here. The host reads the command
 * range from the stopped client's own saved syscall and the root from the packed
 * frame, so neither is forwarded. The full HWND is forwarded only so the host
 * can authenticate it against the stopped client's original R10. */
NTSTATUS NTAPI RbtDesktopRender(ULONG_PTR hwnd, const VOID *cmd, ULONG bytes, ULONG64 ticket)
{
    PEPROCESS process = PsGetCurrentProcess();
    ULONG_PTR root = process->Pcb.DirectoryTableBase[0];
    ULONG surface, width, height;
    BOOLEAN refresh;

    if (!hwnd || !cmd || !ticket || (bytes & 3) ||
        bytes < RENDER_MIN_BYTES || bytes > RENDER_MAX_BYTES) return STATUS_INVALID_PARAMETER;
    if (KeGetCurrentIrql() != PASSIVE_LEVEL || KeIsAttachedProcess())
        return STATUS_INVALID_DEVICE_STATE;
    if (!root || root > RENDER_MAX_ROOT) return STATUS_ACCESS_DENIED;
    if (PspIsProcessExiting(process)) return STATUS_PROCESS_IS_TERMINATING;

    RL_RESOLVE_GPU resolve = *(RL_RESOLVE_GPU const *)0x8000e00228ULL;
    if (!resolve) return STATUS_DEVICE_NOT_READY;
    if (!resolve(hwnd, process, (ULONG)root, &surface, &width, &height, &refresh))
        return STATUS_ACCESS_DENIED;
    if (refresh) {
        ULONG bound = surface, boundWidth = width, boundHeight = height;
        if (!RbtRefreshRootless()) return STATUS_UNSUCCESSFUL;
        /* The refresh can yield, so the window or process may have changed. */
        if (PspIsProcessExiting(process)) return STATUS_PROCESS_IS_TERMINATING;
        if (!resolve(hwnd, process, (ULONG)root, &surface, &width, &height, &refresh))
            return STATUS_ACCESS_DENIED;
        if (refresh || surface != bound || width != boundWidth || height != boundHeight)
            return STATUS_RETRY;
    }
    return render_exec(ticket, surface, width, height, hwnd) ? STATUS_UNSUCCESSFUL : STATUS_SUCCESS;
}
#endif

BOOLEAN NTAPI RbtStartCapDevices(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtCap");
    NTSTATUS status;
#if RBT_NT_EXTERNAL
    /* Without exit notification a dead client could keep its renderer. */
    status = RbtWatchRenderExit();
    if (!NT_SUCCESS(status)) {
        DbgPrint("RBT CapSymbiosis: render exit watch failed: 0x%08lx\n", (ULONG)status);
        return FALSE;
    }
#endif
    status = IoCreateDriver(&name, cap_driver_init);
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

#ifdef RBT_CAPDLLS
static NTSTATUS pick(HANDLE picker, ULONG save, PCWSTR alias, ULONG length, PULONG id)
{
    RBTCAP_PICK request = {0};
    IO_STATUS_BLOCK iosb;
    request.Save = save;
    if (alias) RtlCopyMemory(request.Alias, alias, (wcslen(alias) + 1) * sizeof(WCHAR));
    else for (ULONG i = 0; i < RTL_NUMBER_OF(request.Alias); ++i) request.Alias[i] = L'a';
    *id = 0;
    return ZwDeviceIoControlFile(picker, NULL, NULL, NULL, &iosb, IOCTL_RBTCAP_PICK,
                                 &request, length, id, sizeof(*id));
}

static NTSTATUS choose(HANDLE picker, ULONG save, ULONG inLen, ULONG outLen)
{
    ULONG request[2] = { save, 0 };
    RBTCAP_ENUM_PICK reply;
    IO_STATUS_BLOCK iosb;
    return ZwDeviceIoControlFile(picker, NULL, NULL, NULL, &iosb, IOCTL_RBTCAP_CHOOSE,
                                 inLen ? request : NULL, inLen, outLen ? &reply : NULL, outLen);
}

/* An ordinary Picker has no chooser, however it is asked and however often, and
 * asking makes no grant: public.txt remains the caller's only one. */
static BOOLEAN prove_no_chooser(HANDLE picker)
{
    static const struct { ULONG Save, In, Out; } requests[] = {
        { 0, 0, 0 }, { 0, 3, 128 }, { 0, 8, 128 }, { 0, 4, 127 }, { 2, 4, 128 },
        { 0, 4, 128 }, { 0, 4, 128 }, { 1, 4, 128 }, { 1, 4, 128 },
    };
    ULONG ordinal = 1;
    RBTCAP_ENUM_PICK reply;
    IO_STATUS_BLOCK iosb;
    for (ULONG i = 0; i < RTL_NUMBER_OF(requests); ++i)
        if (!cap_expect("choose without chooser",
                        choose(picker, requests[i].Save, requests[i].In, requests[i].Out),
                        STATUS_INVALID_DEVICE_REQUEST)) return FALSE;
    return cap_expect("choose made no grant",
                      ZwDeviceIoControlFile(picker, NULL, NULL, NULL, &iosb, IOCTL_RBTCAP_ENUM_PICK,
                                            &ordinal, sizeof(ordinal), &reply, sizeof(reply)),
                      STATUS_NO_MORE_ENTRIES);
}

/* Give the grant behind an open handle to another holder. It only loses authority
 * here, and is still revoked by id. The owner is compared, never dereferenced. */
static BOOLEAN prove_foreign_picker(HANDLE picker, ULONG id)
{
    HANDLE again = NULL;
    cap_acquire();
    RBTCAP_GRANT *slot = lookup_cap_grant_active(id);
    if (slot) slot->Owner = (PEPROCESS)(ULONG_PTR)0x1000;
    cap_release();
    BOOLEAN ok = slot &&
        cap_expect("cross-holder choose", choose(picker, 0, 4, 128), STATUS_ACCESS_DENIED) &&
        cap_expect("cross-holder choose save", choose(picker, 1, 4, 128), STATUS_ACCESS_DENIED) &&
        cap_expect("cross-holder empty choose", choose(picker, 0, 0, 0), STATUS_ACCESS_DENIED) &&
        cap_expect("cross-holder Picker open", open_dev_path(L"\\Device\\RbtCap\\Picker",
                                                             GENERIC_READ | SYNCHRONIZE, &again),
                   STATUS_ACCESS_DENIED);
    if (again) ZwClose(again);
    return ok;
}

static BOOLEAN prove_picker(PEPROCESS self)
{
    ULONG picker = 0, grant = 0, id;
    HANDLE dialog = NULL, file = NULL;
    IO_STATUS_BLOCK iosb;
    FILE_STANDARD_INFORMATION info;
    LARGE_INTEGER end = {0};
    const ULONG full = sizeof(RBTCAP_PICK);

    BOOLEAN ok = cap_expect("grant Picker", RbtCapGrant(self, L"Picker", RBTCAP_BIT_PICK, &picker),
                            STATUS_SUCCESS) &&
        cap_expect("grant public.txt", RbtPowerboxGrant(self, L"public.txt", "read", 4, 4, FALSE, &grant),
                   STATUS_SUCCESS) &&
        cap_expect("open Picker", open_dev_path(L"\\Device\\RbtCap\\Picker", GENERIC_READ | SYNCHRONIZE,
                                                &dialog), STATUS_SUCCESS) &&
        cap_expect("pick granted", pick(dialog, 0, L"public.txt", full, &id), STATUS_SUCCESS) &&
        id == grant &&
        cap_expect("pick read-only for save", pick(dialog, 1, L"public.txt", full, &id), STATUS_ACCESS_DENIED) &&
        cap_expect("pick ungranted", pick(dialog, 0, L"sibling.txt", full, &id), STATUS_ACCESS_DENIED) &&
        cap_expect("pick path", pick(dialog, 0, L"P:\\public.txt", full, &id), STATUS_OBJECT_NAME_INVALID) &&
        cap_expect("pick unterminated", pick(dialog, 0, NULL, full, &id), STATUS_OBJECT_NAME_INVALID) &&
        cap_expect("pick bad mode", pick(dialog, 2, L"public.txt", full, &id), STATUS_INVALID_PARAMETER) &&
        cap_expect("pick short", pick(dialog, 0, L"public.txt", full - 1, &id), STATUS_INVALID_PARAMETER) &&
        prove_no_chooser(dialog) &&
        cap_expect("open public.txt", open_dev_path(L"\\Device\\RbtPowerbox\\public.txt",
                                                    GENERIC_READ | SYNCHRONIZE, &file), STATUS_SUCCESS) &&
        cap_expect("query size", ZwQueryInformationFile(file, &iosb, &info, sizeof(info),
                                                        FileStandardInformation), STATUS_SUCCESS) &&
        info.EndOfFile.QuadPart == 4 &&
        cap_expect("truncate read-only", ZwSetInformationFile(file, &iosb, &end, sizeof(end),
                                                              FileEndOfFileInformation), STATUS_ACCESS_DENIED) &&
        cap_expect("revoke public.txt", RbtPowerboxRevoke(grant), STATUS_SUCCESS) &&
        cap_expect("query revoked", ZwQueryInformationFile(file, &iosb, &info, sizeof(info),
                                                           FileStandardInformation), STATUS_ACCESS_DENIED) &&
        cap_expect("pick revoked", pick(dialog, 0, L"public.txt", full, &id), STATUS_ACCESS_DENIED) &&
        prove_foreign_picker(dialog, picker); /* Last: the grant does not come back. */

    if (file) ZwClose(file);
    if (dialog) ZwClose(dialog);
    if (grant) RbtPowerboxRevoke(grant); /* Harmless when already revoked. */
    if (picker) RbtCapRevoke(picker);
    if (!ok) DbgPrint("RBT CapDlls: picker proof failed\n");
    return ok;
}
#endif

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
#ifdef RBT_CAPDLLS
    if (!prove_picker(self)) return FALSE;
#endif

    DbgPrint("RBT CapSymbiosis: PASS (RbtCap + Powerbox + LiveRevoke + DomainNS)\n");
    return TRUE;
}
