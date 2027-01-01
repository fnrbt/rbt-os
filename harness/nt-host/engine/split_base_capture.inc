/* Freezes the memory parameters of an admitted base service.
 *
 * desktop_policy has just admitted the call and nothing has run since. The
 * service may block, though, and then another client thread can change, unmap or
 * reprotect what its arguments point to. So every pointer that a service follows
 * is replaced here by an executive copy, nested ones included.
 *
 * These stay as they are: handles, the addresses that memory services operate
 * on, APC routines and contexts, keyed event keys, and addresses inside results.
 * Results may point into their own buffer, as names and SIDs do. Each such field
 * is declared here, by information class, and split_finish turns it back into the
 * client's address. What a call takes away from the client's address space is up
 * to the caller (desktop_revoke).
 *
 * Every service that desktop_policy admits has a case here. The caller handles
 * Continue, RaiseException, CallbackReturn and QuerySystemTime itself. Anything
 * else is refused. On failure the caller discards the whole call. */

/* An output copy starts with the client's bytes, so whatever the service leaves
 * alone is published unchanged: the tail of a short read, or the outputs of a
 * wait that timed out with a success code. */
#define BASE_OUT    (CAP_IN | CAP_OUT)
/* Also published on failure: status blocks and required lengths. */
#define BASE_ALWAYS (CAP_IN | CAP_OUT | CAP_ALWAYS)

/* Room for two SIDs and two ACLs of the largest size, with some padding. */
#define BASE_DESCRIPTOR_LIMIT ((SIZE_T)0x21000)

/* NtWriteVirtualMemory copies up to this much through a buffer of its own. Above
 * it, it locks the source pages, which it can do for client memory only. */
#define BASE_POOL_COPY 512

/* ---- Security descriptors and object attributes ---- */

/* The size of a SID or ACL, from its first eight bytes. Zero if malformed. */
static SIZE_T base_part_size(const VOID *head, BOOLEAN sid)
{
    if (sid) {
        ULONG count = ((const UCHAR *)head)[1];
        return count <= SID_MAX_SUB_AUTHORITIES ? FIELD_OFFSET(SID, SubAuthority) + count * sizeof(ULONG) : 0;
    }
    ULONG size = ((const ACL *)head)->AclSize;
    return size >= sizeof(ACL) ? size : 0;
}
C_ASSERT(FIELD_OFFSET(SID, SubAuthority) == 8 && sizeof(ACL) == 8);

static NTSTATUS base_measure(CAPTURE *cap, ULONG64 va, BOOLEAN sid, SIZE_T *size)
{
    ULONG64 head;
    if (!capture(cap->Guest, &head, va, sizeof(head))) return STATUS_ACCESS_VIOLATION;
    *size = base_part_size(&head, sid);
    return *size ? STATUS_SUCCESS : sid ? STATUS_INVALID_SID : STATUS_INVALID_ACL;
}

/* An optional SID or ACL. The copy must still have the size it was given. */
static NTSTATUS base_part(CAPTURE *cap, ULONG64 *slot, BOOLEAN sid)
{
    SIZE_T size;
    if (!*slot) return STATUS_SUCCESS;
    NTSTATUS status = base_measure(cap, *slot, sid, &size);
    if (NT_SUCCESS(status)) status = split_buffer(cap, slot, size, CAP_IN);
    if (!NT_SUCCESS(status)) return status;
    return base_part_size((PVOID)*slot, sid) == size ? STATUS_SUCCESS : STATUS_INVALID_SECURITY_DESCR;
}

static NTSTATUS base_descriptor(CAPTURE *cap, ULONG64 *slot)
{
    SECURITY_DESCRIPTOR_RELATIVE head;
    ULONG64 va = *slot;
    NTSTATUS status;
    if (!va) return STATUS_SUCCESS;
    if (!capture(cap->Guest, &head, va, sizeof(head))) return STATUS_ACCESS_VIOLATION;

    if (!(head.Control & SE_SELF_RELATIVE)) {
        status = split_buffer(cap, slot, sizeof(SECURITY_DESCRIPTOR), CAP_IN);
        if (!NT_SUCCESS(status)) return status;
        SECURITY_DESCRIPTOR *absolute = (PVOID)*slot;
        if (absolute->Control & SE_SELF_RELATIVE) return STATUS_INVALID_SECURITY_DESCR;
        status = base_part(cap, (ULONG64 *)&absolute->Owner, TRUE);
        if (NT_SUCCESS(status)) status = base_part(cap, (ULONG64 *)&absolute->Group, TRUE);
        if (NT_SUCCESS(status)) status = base_part(cap, (ULONG64 *)&absolute->Sacl, FALSE);
        if (NT_SUCCESS(status)) status = base_part(cap, (ULONG64 *)&absolute->Dacl, FALSE);
        return status;
    }

    /* The offsets stay valid if everything is copied as one block. A descriptor
     * with its parts scattered further apart than any real one is refused. */
    const ULONG offset[4] = { head.Owner, head.Group, head.Sacl, head.Dacl };
    SIZE_T size[4] = { 0 }, span = sizeof(head);
    for (ULONG i = 0; i < RTL_NUMBER_OF(offset); ++i) {
        if (!offset[i]) continue;
        status = base_measure(cap, va + offset[i], i < 2, &size[i]);
        if (!NT_SUCCESS(status)) return status;
        span = max(span, offset[i] + size[i]);
    }
    if (span > BASE_DESCRIPTOR_LIMIT) return STATUS_NOT_SUPPORTED;
    status = split_buffer(cap, slot, span, CAP_IN);
    if (!NT_SUCCESS(status)) return status;

    const UCHAR *copy = (PVOID)*slot;
    if (!RtlEqualMemory(copy, &head, sizeof(head))) return STATUS_INVALID_SECURITY_DESCR;
    for (ULONG i = 0; i < RTL_NUMBER_OF(offset); ++i)
        if (offset[i] && base_part_size(copy + offset[i], i < 2) != size[i]) return STATUS_INVALID_SECURITY_DESCR;
    return STATUS_SUCCESS;
}

/* desktop_policy has decided whether the attributes and the name may be absent. */
static NTSTATUS base_attributes(CAPTURE *cap, ULONG64 *slot)
{
    NTSTATUS status = split_buffer(cap, slot, sizeof(OBJECT_ATTRIBUTES), CAP_IN | CAP_OPTIONAL);
    if (!NT_SUCCESS(status) || !*slot) return status;
    OBJECT_ATTRIBUTES *attributes = (PVOID)*slot;
    status = split_unicode(cap, (ULONG64 *)&attributes->ObjectName, CAP_IN | CAP_OPTIONAL);
    if (NT_SUCCESS(status)) status = base_descriptor(cap, (ULONG64 *)&attributes->SecurityDescriptor);
    if (!NT_SUCCESS(status)) return status;
    return split_buffer(cap, (ULONG64 *)&attributes->SecurityQualityOfService, sizeof(SECURITY_QUALITY_OF_SERVICE),
                        CAP_IN | CAP_OPTIONAL);
}

/* ---- Object scopes ---- */

/* The services whose names lead to the group's directory (split_policy.inc). */
static BOOLEAN base_scoped(ULONG service)
{
    switch (service) {
    case SERVICE_CreateSection:
    case SERVICE_OpenSection:
    case SERVICE_OpenDirectoryObject:
    case SERVICE_CreateEvent:
    case SERVICE_CreateMutant:
    case SERVICE_CreateSemaphore:
    case SERVICE_CreateTimer:
    case SERVICE_CreateKeyedEvent:
    case SERVICE_CreateIoCompletion:
    case SERVICE_OpenEvent:
    case SERVICE_OpenMutant:
    case SERVICE_OpenSemaphore:
    case SERVICE_OpenTimer:
    case SERVICE_OpenKeyedEvent:
    case SERVICE_OpenIoCompletion:
        return TRUE;
    default:
        return FALSE;
    }
}

/* In these services only base_scope can have put a kernel handle in the captured
 * attributes: it refuses a client's own, as desktop_policy does. */
static BOOLEAN scope_active(VOID)
{
    const CAPTURE *cap = split_find(PsGetCurrentThread(), KeGetCurrentThread()->TrapFrame);
    return cap && cap->Sealed && base_scoped(cap->Service);
}

/* The final decision on an object's name, made on the copy that the service will
 * use. A name in the group's directory becomes a leaf below the kernel's handle,
 * so closing or reusing the client's handle cannot lead it elsewhere. */
static NTSTATUS base_scope(ULONG service, OBJECT_ATTRIBUTES *attributes)
{
    const BOOLEAN directory = service == SERVICE_OpenDirectoryObject;
    BOOLEAN own = FALSE;
    NTSTATUS status;
    /* Join for an unnamed object too: the group's directory should last from its
     * first member's start, normally the loader's \KnownDlls, to its last's exit. */
    SCOPE *scope = scope_join();
    if (!attributes) return STATUS_SUCCESS;
    UNICODE_STRING *name = attributes->ObjectName;
    if (!name || !name->Length) return attributes->RootDirectory ? STATUS_OBJECT_NAME_INVALID : STATUS_SUCCESS;

    if (attributes->RootDirectory) {
        status = scope_owns((ULONG64)attributes->RootDirectory, &own);
        if (!NT_SUCCESS(status)) return status;
    }
    /* The loader's own directories. desktop_policy has admitted the name. */
    if (!own && (directory || service == SERVICE_OpenSection) &&
        (attributes->RootDirectory || policy_under(name, L"\\KnownDlls") ||
         (!directory && policy_under(name, L"\\NLS")))) return STATUS_SUCCESS;
    if (!scope || (attributes->RootDirectory && !own)) return STATUS_ACCESS_DENIED;

    LONG64 leaf = RbtResolveObjectName(scope->Group, own ? scope->Group : 0, directory, (LONG64)name->Buffer,
                                       name->Length, PsGetCurrentProcessSessionId());
    /* Only the directory itself has no leaf. */
    if (leaf < 0 || leaf > name->Length || (leaf & 1) || (leaf == name->Length) != directory)
        return STATUS_ACCESS_DENIED;
    status = scope_directory(scope);
    if (!NT_SUCCESS(status)) return status;
    attributes->RootDirectory = scope->Handle;
    name->Length = name->MaximumLength = (USHORT)(name->Length - leaf);
    name->Buffer = directory ? NULL : name->Buffer + leaf / sizeof(WCHAR);
    return STATUS_SUCCESS;
}

/* ---- Common shapes ---- */

/* Create and open services: handle, access, attributes. */
static NTSTATUS base_open(CAPTURE *cap, ULONG64 *a)
{
    NTSTATUS status = split_buffer(cap, &a[0], sizeof(HANDLE), BASE_OUT);
    if (NT_SUCCESS(status)) status = base_attributes(cap, &a[2]);
    if (!NT_SUCCESS(status) || !base_scoped(cap->Service)) return status;
    return base_scope(cap->Service, (PVOID)a[2]);
}

/* An optional timeout, offset or maximum size. */
static NTSTATUS base_large(CAPTURE *cap, ULONG64 *slot)
{
    return split_buffer(cap, slot, sizeof(LARGE_INTEGER), CAP_IN | CAP_OPTIONAL);
}

static NTSTATUS base_status_block(CAPTURE *cap, ULONG64 *slot)
{
    return split_buffer(cap, slot, sizeof(IO_STATUS_BLOCK), BASE_ALWAYS);
}

/* A result of the caller's length, and an optional ULONG result length. */
static NTSTATUS base_query(CAPTURE *cap, ULONG64 *buffer, ULONG64 length, ULONG64 *result)
{
    NTSTATUS status = split_buffer(cap, buffer, (ULONG)length, BASE_OUT);
    return NT_SUCCESS(status) ? split_buffer(cap, result, sizeof(ULONG), BASE_ALWAYS | CAP_OPTIONAL) : status;
}

/* The same for the memory manager, whose lengths are SIZE_T. */
static NTSTATUS base_query_long(CAPTURE *cap, ULONG64 *buffer, SIZE_T length, ULONG64 *result)
{
    NTSTATUS status = split_buffer(cap, buffer, length, BASE_OUT);
    return NT_SUCCESS(status) ? split_buffer(cap, result, sizeof(SIZE_T), BASE_ALWAYS | CAP_OPTIONAL) : status;
}

/* ---- Results that point into themselves ---- */

/* The service stores a pointer at this offset of the result. It fails if there
 * is no room, so there is nothing to declare then. */
static NTSTATUS base_pointer(CAPTURE *cap, ULONG64 copy, SIZE_T length, ULONG offset)
{
    if (!copy || length < offset + sizeof(PVOID)) return STATUS_SUCCESS;
    return split_pointer(cap, (ULONG64 *)(copy + offset));
}

/* A UNICODE_STRING followed by its characters. OBJECT_NAME_INFORMATION and
 * MEMORY_SECTION_NAME are nothing else, and OBJECT_TYPE_INFORMATION and
 * THREAD_NAME_INFORMATION begin with one. */
static NTSTATUS base_name(CAPTURE *cap, ULONG64 copy, SIZE_T length)
{
    return base_pointer(cap, copy, length, FIELD_OFFSET(UNICODE_STRING, Buffer));
}
C_ASSERT(FIELD_OFFSET(OBJECT_NAME_INFORMATION, Name) == 0 && FIELD_OFFSET(OBJECT_TYPE_INFORMATION, TypeName) == 0);
C_ASSERT(sizeof(MEMORY_SECTION_NAME) == sizeof(UNICODE_STRING));

/* A count in the result, and a SID_AND_ATTRIBUTES array at an offset or, if
 * linked, at the address that the service stores at that offset. */
static NTSTATUS base_sids(CAPTURE *cap, ULONG64 copy, ULONG count, ULONG offset, BOOLEAN linked)
{
    return split_table(cap, (ULONG *)(copy + count), copy + offset, linked);
}
C_ASSERT(FIELD_OFFSET(SID_AND_ATTRIBUTES, Sid) == 0 && sizeof(SID_AND_ATTRIBUTES) == 16);

static NTSTATUS base_token_fields(CAPTURE *cap, ULONG information, ULONG64 copy, ULONG length)
{
    NTSTATUS status;
    switch (information) {
    case TokenUser:
    case TokenOwner:
    case TokenPrimaryGroup:
    case TokenDefaultDacl:
        return base_pointer(cap, copy, length, 0);
    case TokenGroups:
    case TokenRestrictedSids:
        /* With less room there can be no group. */
        if (!copy || length < FIELD_OFFSET(TOKEN_GROUPS, Groups)) return STATUS_SUCCESS;
        return base_sids(cap, copy, FIELD_OFFSET(TOKEN_GROUPS, GroupCount), FIELD_OFFSET(TOKEN_GROUPS, Groups), FALSE);
    case TokenGroupsAndPrivileges:
        if (!copy || length < sizeof(TOKEN_GROUPS_AND_PRIVILEGES)) return STATUS_SUCCESS;
        status = base_pointer(cap, copy, length, FIELD_OFFSET(TOKEN_GROUPS_AND_PRIVILEGES, Sids));
        if (NT_SUCCESS(status))
            status = base_pointer(cap, copy, length, FIELD_OFFSET(TOKEN_GROUPS_AND_PRIVILEGES, RestrictedSids));
        if (NT_SUCCESS(status))
            status = base_pointer(cap, copy, length, FIELD_OFFSET(TOKEN_GROUPS_AND_PRIVILEGES, Privileges));
        if (NT_SUCCESS(status))
            status = base_sids(cap, copy, FIELD_OFFSET(TOKEN_GROUPS_AND_PRIVILEGES, SidCount),
                               FIELD_OFFSET(TOKEN_GROUPS_AND_PRIVILEGES, Sids), TRUE);
        if (NT_SUCCESS(status))
            status = base_sids(cap, copy, FIELD_OFFSET(TOKEN_GROUPS_AND_PRIVILEGES, RestrictedSidCount),
                               FIELD_OFFSET(TOKEN_GROUPS_AND_PRIVILEGES, RestrictedSids), TRUE);
        return status;
    default:
        return STATUS_SUCCESS;
    }
}
C_ASSERT(FIELD_OFFSET(TOKEN_USER, User) == 0 && FIELD_OFFSET(TOKEN_GROUPS, Groups) == 8);

/* Handle, class, buffer, length and result length. */
static NTSTATUS base_class_query(CAPTURE *cap, ULONG service, ULONG64 *a)
{
    ULONG information = (ULONG)a[1], length = (ULONG)a[3];
    BOOLEAN name = FALSE;
    NTSTATUS status = base_query(cap, &a[2], length, &a[4]);
    if (!NT_SUCCESS(status)) return status;
    switch (service) {
    case SERVICE_QueryInformationToken:
        return base_token_fields(cap, information, a[2], length);
    case SERVICE_QueryObject:
        name = information == ObjectNameInformation || information == ObjectTypeInformation;
        break;
    case SERVICE_QueryInformationProcess:
        name = information == ProcessImageFileName || information == ProcessImageFileNameWin32;
        break;
    case SERVICE_QueryInformationThread:
        name = information == ThreadNameInformation;
        break;
    }
    return name ? base_name(cap, a[2], length) : status;
}

static NTSTATUS base_query_memory(CAPTURE *cap, ULONG64 *a)
{
    NTSTATUS status = base_query_long(cap, &a[3], a[4], &a[5]);
    if (!NT_SUCCESS(status) || (ULONG)a[2] != MemorySectionName) return status;
    return base_name(cap, a[3], a[4]);
}

/* ---- Particular services ---- */

static NTSTATUS base_create_thread(CAPTURE *cap, ULONG64 *a)
{
    NTSTATUS status = base_open(cap, a);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[4], sizeof(CLIENT_ID), BASE_OUT | CAP_OPTIONAL);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[5], sizeof(CONTEXT), CAP_IN);
    /* The stack addresses in it are what the service operates on. */
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[6], sizeof(INITIAL_TEB), CAP_IN);
    return status;
}

/* The client addresses that these take or return are values in the copies. */
static NTSTATUS base_region(CAPTURE *cap, ULONG64 *base, ULONG64 *size)
{
    NTSTATUS status = split_buffer(cap, base, sizeof(PVOID), BASE_OUT);
    return NT_SUCCESS(status) ? split_buffer(cap, size, sizeof(SIZE_T), BASE_OUT) : status;
}

/* Some client memory cannot be copied, because it is used where it is. It holds
 * still only if this is the one thread that could change it: a thread inside a
 * service runs no client code, and no other process can add a thread. */
static BOOLEAN base_alone(VOID)
{
    return PsGetCurrentProcess()->ActiveThreads == 1;
}

/* The address in args[1] is the target. args[2] is the caller's buffer. */
static NTSTATUS base_copy_memory(CAPTURE *cap, ULONG64 *a, BOOLEAN write)
{
    NTSTATUS status = STATUS_SUCCESS;
    /* A long source has to stay in place. */
    if (!write) status = split_buffer(cap, &a[2], a[3], BASE_OUT);
    else if (a[3] <= BASE_POOL_COPY) status = split_buffer(cap, &a[2], a[3], CAP_IN);
    else if (!base_alone()) return STATUS_NOT_SUPPORTED;
    return NT_SUCCESS(status) ? split_buffer(cap, &a[4], sizeof(SIZE_T), BASE_ALWAYS | CAP_OPTIONAL) : status;
}

/* The service fills the buffer in place, and keeps to the maximum length. */
static NTSTATUS base_link_target(CAPTURE *cap, ULONG64 *a)
{
    NTSTATUS status = split_buffer(cap, &a[1], sizeof(UNICODE_STRING), BASE_OUT);
    if (!NT_SUCCESS(status)) return status;
    UNICODE_STRING *target = (PVOID)a[1];
    status = split_buffer(cap, (ULONG64 *)&target->Buffer, target->MaximumLength, BASE_OUT);
    return NT_SUCCESS(status) ? split_buffer(cap, &a[2], sizeof(ULONG), BASE_ALWAYS | CAP_OPTIONAL) : status;
}

C_ASSERT(FSCTL_BULK_WRITE == CAPTURE_LIMIT - PAGE_SIZE);

/* If this is a bulk read or write, tie the call to the file. Otherwise change nothing:
 * a length that is too large is then refused by split_buffer. policy_transfer has judged
 * the rights, but the handle may lead to another CowFs file by now. If that one denies
 * the call, say so here, before split_buffer finds the length too large. */
static NTSTATUS base_bulk(CAPTURE *cap, const ULONG64 *a, BOOLEAN read)
{
    PVOID object;
    OBJECT_HANDLE_INFORMATION information;
    if ((ULONG)a[6] <= FSCTL_BULK_WRITE) return STATUS_SUCCESS;
    if (!policy_handle(a[0])) return STATUS_INVALID_HANDLE;
    NTSTATUS status = ObReferenceObjectByHandle((HANDLE)a[0], 0, IoFileObjectType, UserMode, &object, &information);
    if (!NT_SUCCESS(status)) return status;
    PFILE_OBJECT file = object;
    const BOOLEAN synchronous = BooleanFlagOn(file->Flags, FO_SYNCHRONOUS_IO) || (read && RbtGameFile(file));
    status = fsctl_grant(read ? SERVICE_ReadFile : SERVICE_WriteFile, a, RbtCowFile(file), information.GrantedAccess);
    if (!NT_SUCCESS(status)) {
        ObDereferenceObject(object);
        return status;
    }
    if (read ? fsctl_bulk_read_limit(SERVICE_ReadFile, a, policy_bulk_source(file), synchronous,
                                     information.GrantedAccess,
                                     RbtGameFile(file) ? FSCTL_BULK_READ_GAME_MOST : FSCTL_BULK_READ_MOST)
             : fsctl_bulk(SERVICE_WriteFile, a, RbtCowFile(file), synchronous, information.GrantedAccess))
        split_bulk(cap, file);
    else ObDereferenceObject(object);
    return STATUS_SUCCESS;
}

static NTSTATUS base_read_write(CAPTURE *cap, ULONG64 *a, BOOLEAN read)
{
    NTSTATUS status = base_bulk(cap, a, read);
    if (NT_SUCCESS(status)) status = base_status_block(cap, &a[4]);
    if (NT_SUCCESS(status)) status = read && cap->File ? split_borrow(cap, &a[5], (ULONG)a[6]) :
                                     split_buffer(cap, &a[5], (ULONG)a[6], read ? BASE_OUT : CAP_IN);
    if (NT_SUCCESS(status)) status = base_large(cap, &a[7]);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[8], sizeof(ULONG), CAP_IN | CAP_OPTIONAL);
    return status;
}

static NTSTATUS base_ioctl(CAPTURE *cap, ULONG64 *a)
{
    NTSTATUS status = base_status_block(cap, &a[4]);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[6], (ULONG)a[7], CAP_IN);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[8], (ULONG)a[9], BASE_OUT);
    return status;
}

static NTSTATUS base_directory_file(CAPTURE *cap, ULONG64 *a)
{
    NTSTATUS status = base_status_block(cap, &a[4]);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[5], (ULONG)a[6], BASE_OUT);
    if (NT_SUCCESS(status)) status = split_unicode(cap, &a[9], CAP_IN | CAP_OPTIONAL);
    return status;
}

/* Status block, buffer and length, as file and volume queries take them. */
static NTSTATUS base_file_information(CAPTURE *cap, ULONG64 *a, BOOLEAN set)
{
    NTSTATUS status = base_status_block(cap, &a[1]);
    return NT_SUCCESS(status) ? split_buffer(cap, &a[2], (ULONG)a[3], set ? CAP_IN : BASE_OUT) : status;
}

/* The I/O manager opens a target's directory in KernelMode, and keeps the name's
 * length in a USHORT. This leaves room there for the name of the device. */
#define BASE_TARGET_LIMIT 0xff00u

C_ASSERT(sizeof(FILE_LINK_INFORMATION) == sizeof(FILE_RENAME_INFORMATION));
C_ASSERT(FIELD_OFFSET(FILE_LINK_INFORMATION, RootDirectory) == FIELD_OFFSET(FILE_RENAME_INFORMATION, RootDirectory));
C_ASSERT(FIELD_OFFSET(FILE_LINK_INFORMATION, FileNameLength) == FIELD_OFFSET(FILE_RENAME_INFORMATION, FileNameLength));
C_ASSERT(FIELD_OFFSET(FILE_LINK_INFORMATION, FileName) == FIELD_OFFSET(FILE_RENAME_INFORMATION, FileName));

/* The final decision on where a rename or link on W: leads, made on the copy that
 * the service will use: a new name in the same directory, a new ":stream" name on
 * the same file, a path below a directory of W:, or a full path on W:. The drive
 * judges the names below its own root. The I/O manager also compares the devices,
 * once it has opened the target. */
static NTSTATUS base_target(const FILE_RENAME_INFORMATION *target, ULONG length)
{
    UNICODE_STRING name;
    ULONG bytes = target->FileNameLength;
    if (!bytes || (bytes & (sizeof(WCHAR) - 1)) || bytes > length - FIELD_OFFSET(FILE_RENAME_INFORMATION, FileName))
        return STATUS_INVALID_PARAMETER;
    if (bytes > BASE_TARGET_LIMIT) return STATUS_NAME_TOO_LONG;
    name.Buffer = (PWSTR)target->FileName;
    name.Length = name.MaximumLength = (USHORT)bytes;

    if (target->RootDirectory) {
        if (name.Buffer[0] == L'\\') return STATUS_OBJECT_PATH_SYNTAX_BAD;
        NTSTATUS status = policy_cow_handle((ULONG64)target->RootDirectory, STATUS_NOT_SAME_DEVICE, NULL, NULL);
        if (!NT_SUCCESS(status)) return status;
        /* The service looks the handle up later, when it may have waited for the
         * file. Another thread could have put a different object there. */
        return base_alone() ? STATUS_SUCCESS : STATUS_NOT_SUPPORTED;
    }
    if (name.Buffer[0] == L'\\') {
        ULONG prefix = policy_cow_prefix(&name);
        if (!prefix) return STATUS_NOT_SAME_DEVICE;
        /* The drive and its root are not names that a file can take. */
        return bytes / sizeof(WCHAR) > prefix + 1 ? STATUS_SUCCESS : STATUS_OBJECT_NAME_INVALID;
    }
    for (ULONG i = 0; i < bytes / sizeof(WCHAR); ++i)
        if (name.Buffer[i] == L'\\') return STATUS_OBJECT_NAME_INVALID;
    return STATUS_SUCCESS;
}

static NTSTATUS base_set_file(CAPTURE *cap, ULONG64 *a)
{
    ULONG information = (ULONG)a[4];
    NTSTATUS status = base_file_information(cap, a, TRUE);
    if (!NT_SUCCESS(status) || (information != FileRenameInformation && information != FileLinkInformation))
        return status;
    return base_target((PVOID)a[2], (ULONG)a[3]);
}

/* A list of extended attributes, frozen. The I/O manager would raise an exception
 * for a bad one in a create, so none gets that far. These are its own rules: each
 * entry and the null after its name fit in what is left, and the next one follows
 * at the first multiple of four. The copy is aligned, and so is every entry. */
static NTSTATUS base_ea(CAPTURE *cap, ULONG64 *slot, ULONG length)
{
    const ULONG header = FIELD_OFFSET(FILE_FULL_EA_INFORMATION, EaName);
    if (length > POLICY_EA_LIMIT) return STATUS_EA_TOO_LARGE;
    NTSTATUS status = split_buffer(cap, slot, length, CAP_IN);
    if (!NT_SUCCESS(status)) return status;
    for (ULONG at = 0;;) {
        if (length - at < header) return STATUS_EA_LIST_INCONSISTENT;
        const FILE_FULL_EA_INFORMATION *entry = (PVOID)(*slot + at);
        ULONG used = header + entry->EaNameLength + 1 + entry->EaValueLength, next = entry->NextEntryOffset;
        if (length - at < used || entry->EaName[entry->EaNameLength]) return STATUS_EA_LIST_INCONSISTENT;
        if (!next) return STATUS_SUCCESS;
        if (next != ALIGN_UP_BY(used, sizeof(ULONG)) || next > length - at) return STATUS_EA_LIST_INCONSISTENT;
        at += next;
    }
}

static NTSTATUS base_set_ea(CAPTURE *cap, ULONG64 *a)
{
    NTSTATUS status = base_status_block(cap, &a[1]);
    return NT_SUCCESS(status) ? base_ea(cap, &a[2], (ULONG)a[3]) : status;
}

/* ---- Locks, notifications and file system controls ---- */

/* desktop_io gives these copies to the driver itself, so they are nonpaged. It
 * publishes no more of an output than the driver reports, and the rest is zero. */
static NTSTATUS base_range_lock(CAPTURE *cap, ULONG64 *block, ULONG64 *offset, ULONG64 *length)
{
    cap->NonPaged = TRUE;
    NTSTATUS status = base_status_block(cap, block);
    if (NT_SUCCESS(status)) status = split_buffer(cap, offset, sizeof(LARGE_INTEGER), CAP_IN);
    if (NT_SUCCESS(status)) status = split_buffer(cap, length, sizeof(LARGE_INTEGER), CAP_IN);
    return NT_SUCCESS(status) ? fsctl_lock(*(const ULONG64 *)*offset, *(const ULONG64 *)*length) : status;
}

/* An output of its own: publication cannot give one address two contents. */
static NTSTATUS base_io_output(CAPTURE *cap, ULONG64 block, ULONG64 *slot, ULONG length)
{
    NTSTATUS status = split_buffer(cap, slot, length, CAP_OUT);
    return NT_SUCCESS(status) && *slot == block ? STATUS_INVALID_PARAMETER : status;
}

static NTSTATUS base_notify(CAPTURE *cap, ULONG64 *a)
{
    cap->NonPaged = TRUE;
    NTSTATUS status = base_status_block(cap, &a[4]);
    return NT_SUCCESS(status) ? base_io_output(cap, a[4], &a[5], (ULONG)a[6]) : status;
}

/* The final decision on what the input says, made on the copy that the driver will
 * use. A mount point or link may lead only where the client may open files anyway.
 * The volumes there still judge each open. */
static NTSTATUS base_fsctl(CAPTURE *cap, ULONG64 *a)
{
    const ULONG code = (ULONG)a[5], in = (ULONG)a[7];
    UNICODE_STRING target;
    cap->NonPaged = TRUE;
    NTSTATUS status = base_status_block(cap, &a[4]);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[6], in, CAP_IN);
    if (NT_SUCCESS(status)) status = base_io_output(cap, a[4], &a[8], (ULONG)a[9]);
    if (!NT_SUCCESS(status)) return status;
    switch (code) {
    case FSCTL_SET_ZERO_DATA:
    case FSCTL_QUERY_ALLOCATED_RANGES:
        return fsctl_range(code, (PVOID)a[6]);
    case FSCTL_SET_REPARSE_POINT:
    case FSCTL_DELETE_REPARSE_POINT:
        status = fsctl_reparse((PVOID)a[6], in, code == FSCTL_DELETE_REPARSE_POINT, &target);
        if (!NT_SUCCESS(status)) return status;
        return !target.Length || policy_file_path(&target) ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
    default:
        return STATUS_SUCCESS;
    }
}

static NTSTATUS base_connect(CAPTURE *cap, ULONG64 *a, BOOLEAN secure)
{
    ULONG64 *tail = a + (secure ? 5 : 4); /* Server view, maximum, data, data length. */
    NTSTATUS status = split_buffer(cap, &a[0], sizeof(HANDLE), BASE_OUT);
    if (NT_SUCCESS(status)) status = split_unicode(cap, &a[1], CAP_IN);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[2], sizeof(SECURITY_QUALITY_OF_SERVICE), CAP_IN);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &a[3], sizeof(PORT_VIEW), BASE_OUT | CAP_OPTIONAL);
    if (NT_SUCCESS(status) && secure) status = base_part(cap, &a[4], TRUE);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &tail[0], sizeof(REMOTE_PORT_VIEW), BASE_OUT | CAP_OPTIONAL);
    if (NT_SUCCESS(status)) status = split_buffer(cap, &tail[1], sizeof(ULONG), BASE_OUT | CAP_OPTIONAL);
    /* A server that refuses may still say why in the connection data. */
    if (NT_SUCCESS(status)) status = split_buffer(cap, &tail[3], sizeof(ULONG), BASE_ALWAYS | CAP_OPTIONAL);
    if (!NT_SUCCESS(status) || !tail[3]) return status;
    /* The length that the service will use is the one in the copy. */
    return split_buffer(cap, &tail[2], *(const ULONG *)tail[3], BASE_ALWAYS);
}

/* The capture buffer that a CSR message names stays in the shared port view. CSR
 * checks its address against that view, copies it once, and uses only its copy,
 * with the size and count that it checked. */
static NTSTATUS base_request(CAPTURE *cap, ULONG64 *a)
{
    PORT_MESSAGE header;
    ULONG maximum;
    NTSTATUS status = policy_client_port(a[0], &maximum);
    if (!NT_SUCCESS(status)) return status;
    if (!capture(cap->Guest, &header, a[1], sizeof(header))) return STATUS_ACCESS_VIOLATION;
    if (header.u1.s1.TotalLength < (LONG)sizeof(header)) return STATUS_INVALID_PARAMETER;
    status = split_buffer(cap, &a[1], header.u1.s1.TotalLength, CAP_IN);
    if (!NT_SUCCESS(status)) return status;
    const PORT_MESSAGE *copy = (PVOID)a[1];
    if (copy->u1.Length != header.u1.Length || copy->u2.ZeroInit) return STATUS_INVALID_PARAMETER;
    /* A reply may be as long as the port allows, whatever the request was. */
    return split_buffer(cap, &a[2], maximum, BASE_OUT);
}

/* Memory that only this process can write. */
static BOOLEAN base_private(ULONG64 va)
{
    PEPROCESS process = PsGetCurrentProcess();
    MmLockAddressSpace(&process->Vm);
    PMMVAD vad = MiLocateAddress((PVOID)va);
    BOOLEAN ok = vad && vad->u.VadFlags.PrivateMemory;
    MmUnlockAddressSpace(&process->Vm);
    return ok;
}

/* CSR reads the strings from the client by address while this thread waits, so
 * they cannot be moved. There must be no other thread, and the string headers,
 * which hold pointers, must be out of reach of other processes. The characters
 * are only data. */
static NTSTATUS base_hard_error(CAPTURE *cap, ULONG64 *a)
{
    ULONG count = (ULONG)a[1], strings = (ULONG)a[2];
    NTSTATUS status = split_buffer(cap, &a[3], count * sizeof(ULONG_PTR), CAP_IN);
    if (!NT_SUCCESS(status)) return status;
    if (count && strings && !base_alone()) return STATUS_NOT_SUPPORTED;
    const ULONG_PTR *parameters = (PVOID)a[3];
    for (ULONG i = 0; i < count; ++i)
        if ((strings & (1u << i)) && !base_private(parameters[i])) return STATUS_NOT_SUPPORTED;
    return split_buffer(cap, &a[5], sizeof(ULONG), BASE_OUT);
}

static NTSTATUS base_set_thread(CAPTURE *cap, ULONG64 *a)
{
    ULONG information = (ULONG)a[1];
    if (information == ThreadNameInformation) return split_unicode(cap, &a[2], CAP_IN);
    NTSTATUS status = split_buffer(cap, &a[2], (ULONG)a[3], CAP_IN);
    if (!NT_SUCCESS(status) || information != ThreadZeroTlsCell) return status;
    /* The first slots are in each TEB itself. The service reaches the others
     * through a pointer in the TEB, which another thread could change after
     * desktop_policy has checked it. */
    if (*(const ULONG *)a[2] >= TLS_MINIMUM_AVAILABLE && !base_alone()) return STATUS_NOT_SUPPORTED;
    return STATUS_SUCCESS;
}

/* ---- Every admitted base service ---- */

static NTSTATUS split_base_capture(CAPTURE *cap, ULONG service, ULONG64 *a, ULONG count)
{
    NTSTATUS status;
    UNREFERENCED_PARAMETER(count);

    switch (service) {
    /* No argument is a pointer that the service follows. Terminations capture
     * nothing, so a service that never returns has nothing of its own to free. */
    case SERVICE_TerminateProcess:
    case SERVICE_TerminateThread:
    case SERVICE_TestAlert:
    case SERVICE_YieldExecution:
    case SERVICE_FlushWriteBuffer:
    case SERVICE_GetCurrentProcessorNumber:
    case SERVICE_QueryDebugFilterState:
    case SERVICE_AlertThread:
    case SERVICE_QueueApcThread:
    case SERVICE_RegisterThreadTerminatePort:
    case SERVICE_FlushInstructionCache:
    case SERVICE_AreMappedFilesTheSame:
    case SERVICE_UnmapViewOfSection:
    case SERVICE_Close:
    case SERVICE_ClearEvent:
    case SERVICE_SetEventBoostPriority:
    case SERVICE_SetIoCompletion:
    case SERVICE_DeleteAtom:
        return STATUS_SUCCESS;

    case SERVICE_RaiseHardError:
        return base_hard_error(cap, a);

    /* This process and its threads. */
    case SERVICE_CreateThread:
        return base_create_thread(cap, a);
    case SERVICE_OpenProcess:
    case SERVICE_OpenThread:
        status = base_open(cap, a);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[3], sizeof(CLIENT_ID), CAP_IN) : status;
    case SERVICE_SuspendThread:
    case SERVICE_ResumeThread:
    case SERVICE_AlertResumeThread:
        return split_buffer(cap, &a[1], sizeof(ULONG), BASE_OUT | CAP_OPTIONAL);
    case SERVICE_SetInformationThread:
        return base_set_thread(cap, a);
    case SERVICE_SetInformationProcess:
    case SERVICE_SetInformationObject:
        return split_buffer(cap, &a[2], (ULONG)a[3], CAP_IN);
    case SERVICE_OpenProcessToken:
        return split_buffer(cap, &a[2], sizeof(HANDLE), BASE_OUT);
    case SERVICE_OpenProcessTokenEx:
    case SERVICE_OpenThreadToken:
        return split_buffer(cap, &a[3], sizeof(HANDLE), BASE_OUT);
    case SERVICE_OpenThreadTokenEx:
        return split_buffer(cap, &a[4], sizeof(HANDLE), BASE_OUT);

    /* Handle, class, buffer, length and result length. */
    case SERVICE_QueryInformationProcess:
    case SERVICE_QueryInformationThread:
    case SERVICE_QueryInformationToken:
    case SERVICE_QueryObject:
    case SERVICE_QueryEvent:
    case SERVICE_QueryMutant:
    case SERVICE_QuerySemaphore:
    case SERVICE_QueryTimer:
    case SERVICE_QueryIoCompletion:
    case SERVICE_QueryKey:
        return base_class_query(cap, service, a);

    /* Memory. */
    case SERVICE_AllocateVirtualMemory:
        return base_region(cap, &a[1], &a[3]);
    case SERVICE_FreeVirtualMemory:
        return base_region(cap, &a[1], &a[2]);
    case SERVICE_ProtectVirtualMemory:
        status = base_region(cap, &a[1], &a[2]);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[4], sizeof(ULONG), BASE_OUT) : status;
    case SERVICE_FlushVirtualMemory:
        status = base_region(cap, &a[1], &a[2]);
        return NT_SUCCESS(status) ? base_status_block(cap, &a[3]) : status;
    case SERVICE_QueryVirtualMemory:
        return base_query_memory(cap, a);
    case SERVICE_ReadVirtualMemory:
        return base_copy_memory(cap, a, FALSE);
    case SERVICE_WriteVirtualMemory:
        return base_copy_memory(cap, a, TRUE);
    case SERVICE_CreateSection:
        status = base_open(cap, a);
        return NT_SUCCESS(status) ? base_large(cap, &a[3]) : status;
    case SERVICE_QuerySection:
        return base_query_long(cap, &a[2], a[3], &a[4]);
    case SERVICE_MapViewOfSection:
        status = base_region(cap, &a[2], &a[6]);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[5], sizeof(LARGE_INTEGER), BASE_OUT | CAP_OPTIONAL) : status;

    /* Handles and the object namespace. */
    case SERVICE_DuplicateObject: /* A failure stores NULL. */
        return split_buffer(cap, &a[3], sizeof(HANDLE), CAP_OUT | CAP_ALWAYS | CAP_OPTIONAL);
    case SERVICE_QuerySymbolicLinkObject:
        return base_link_target(cap, a);

    /* Services with no other pointer than those of base_open. */
    case SERVICE_OpenSection:
    case SERVICE_OpenDirectoryObject:
    case SERVICE_OpenSymbolicLinkObject:
    case SERVICE_CreateEvent:
    case SERVICE_CreateMutant:
    case SERVICE_CreateSemaphore:
    case SERVICE_CreateTimer:
    case SERVICE_CreateKeyedEvent:
    case SERVICE_CreateIoCompletion:
    case SERVICE_OpenEvent:
    case SERVICE_OpenMutant:
    case SERVICE_OpenSemaphore:
    case SERVICE_OpenTimer:
    case SERVICE_OpenKeyedEvent:
    case SERVICE_OpenIoCompletion:
    case SERVICE_OpenKey:
        return base_open(cap, a);

    /* Synchronization. */
    case SERVICE_SetEvent:
    case SERVICE_ResetEvent:
    case SERVICE_PulseEvent:
    case SERVICE_ReleaseMutant:
        return split_buffer(cap, &a[1], sizeof(LONG), BASE_OUT | CAP_OPTIONAL);
    case SERVICE_ReleaseSemaphore:
        return split_buffer(cap, &a[2], sizeof(LONG), BASE_OUT | CAP_OPTIONAL);
    case SERVICE_CancelTimer:
        return split_buffer(cap, &a[1], sizeof(BOOLEAN), BASE_OUT | CAP_OPTIONAL);
    case SERVICE_SetTimer:
        status = split_buffer(cap, &a[1], sizeof(LARGE_INTEGER), CAP_IN);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[6], sizeof(BOOLEAN), BASE_OUT | CAP_OPTIONAL) : status;
    case SERVICE_RemoveIoCompletion:
        status = split_buffer(cap, &a[1], sizeof(PVOID), BASE_OUT);
        if (NT_SUCCESS(status)) status = split_buffer(cap, &a[2], sizeof(PVOID), BASE_OUT);
        if (NT_SUCCESS(status)) status = split_buffer(cap, &a[3], sizeof(IO_STATUS_BLOCK), BASE_OUT);
        return NT_SUCCESS(status) ? base_large(cap, &a[4]) : status;
    case SERVICE_WaitForKeyedEvent:
    case SERVICE_ReleaseKeyedEvent:
    case SERVICE_SignalAndWaitForSingleObject:
        return base_large(cap, &a[3]);
    case SERVICE_WaitForSingleObject:
        return base_large(cap, &a[2]);
    case SERVICE_WaitForMultipleObjects:
        status = split_buffer(cap, &a[1], (SIZE_T)(ULONG)a[0] * sizeof(HANDLE), CAP_IN);
        return NT_SUCCESS(status) ? base_large(cap, &a[4]) : status;
    case SERVICE_DelayExecution:
        return split_buffer(cap, &a[1], sizeof(LARGE_INTEGER), CAP_IN);

    /* Files, RbtWave and RbtMouse. desktop_policy admits transfers on synchronous
     * files alone, so no request of an NT service outlives it. Those of desktop_io
     * may, and it then keeps this call for them. */
    case SERVICE_CreateFile:
        status = base_open(cap, a);
        if (NT_SUCCESS(status)) status = base_status_block(cap, &a[3]);
        if (NT_SUCCESS(status)) status = base_large(cap, &a[4]);
        if (!NT_SUCCESS(status)) return status;
        /* Extended attributes, on W: alone. No length means none, as in NT. */
        if (!(ULONG)a[10]) return split_buffer(cap, &a[9], 0, CAP_IN);
        return base_ea(cap, &a[9], (ULONG)a[10]);
    case SERVICE_OpenFile:
        status = base_open(cap, a);
        return NT_SUCCESS(status) ? base_status_block(cap, &a[3]) : status;
    case SERVICE_QueryAttributesFile:
        status = base_attributes(cap, &a[0]);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[1], sizeof(FILE_BASIC_INFORMATION), BASE_OUT) : status;
    case SERVICE_QueryFullAttributesFile:
        status = base_attributes(cap, &a[0]);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[1], sizeof(FILE_NETWORK_OPEN_INFORMATION), BASE_OUT) : status;
    case SERVICE_ReadFile:
        return base_read_write(cap, a, TRUE);
    case SERVICE_WriteFile:
        return base_read_write(cap, a, FALSE);
    case SERVICE_DeviceIoControlFile:
        return base_ioctl(cap, a);
    case SERVICE_QueryDirectoryFile:
        return base_directory_file(cap, a);
    case SERVICE_QueryInformationFile:
    case SERVICE_QueryVolumeInformationFile:
    case SERVICE_QueryEaFile: /* desktop_policy admits no list or index. */
        return base_file_information(cap, a, FALSE);
    case SERVICE_SetInformationFile:
        return base_set_file(cap, a);
    case SERVICE_SetEaFile:
        return base_set_ea(cap, a);
    case SERVICE_LockFile:
        return base_range_lock(cap, &a[4], &a[5], &a[6]);
    case SERVICE_UnlockFile:
        return base_range_lock(cap, &a[1], &a[2], &a[3]);
    case SERVICE_NotifyChangeDirectoryFile:
        return base_notify(cap, a);
    case SERVICE_FsControlFile:
        return base_fsctl(cap, a);
    case SERVICE_FlushBuffersFile:
    case SERVICE_CancelIoFile:
        return base_status_block(cap, &a[1]);

    /* The registry. */
    case SERVICE_QueryValueKey:
        status = split_unicode(cap, &a[1], CAP_IN);
        return NT_SUCCESS(status) ? base_query(cap, &a[3], a[4], &a[5]) : status;
    case SERVICE_EnumerateKey:
    case SERVICE_EnumerateValueKey:
        return base_query(cap, &a[3], a[4], &a[5]);

    /* CSR. */
    case SERVICE_SecureConnectPort:
        return base_connect(cap, a, TRUE);
    case SERVICE_ConnectPort:
        return base_connect(cap, a, FALSE);
    case SERVICE_RequestWaitReplyPort:
        return base_request(cap, a);

    /* System queries, atoms and identifiers. */
    case SERVICE_QuerySystemInformation:
        return base_query(cap, &a[1], a[2], &a[3]);
    case SERVICE_QueryPerformanceCounter:
        status = split_buffer(cap, &a[0], sizeof(LARGE_INTEGER), BASE_OUT);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[1], sizeof(LARGE_INTEGER), BASE_OUT | CAP_OPTIONAL) : status;
    case SERVICE_QueryTimerResolution:
        status = split_buffer(cap, &a[0], sizeof(ULONG), BASE_OUT);
        if (NT_SUCCESS(status)) status = split_buffer(cap, &a[1], sizeof(ULONG), BASE_OUT);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[2], sizeof(ULONG), BASE_OUT) : status;
    case SERVICE_QueryDefaultLocale:
        return split_buffer(cap, &a[1], sizeof(LCID), BASE_OUT);
    case SERVICE_QueryDefaultUILanguage:
    case SERVICE_QueryInstallUILanguage:
        return split_buffer(cap, &a[0], sizeof(LANGID), BASE_OUT);
    /* These open and map a file before they write. Nothing writes the version. */
    case SERVICE_InitializeNlsFiles:
        status = split_buffer(cap, &a[0], sizeof(PVOID), BASE_OUT);
        if (NT_SUCCESS(status)) status = split_buffer(cap, &a[1], sizeof(LCID), BASE_OUT);
        if (NT_SUCCESS(status)) status = split_buffer(cap, &a[2], sizeof(LARGE_INTEGER), BASE_OUT);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[3], sizeof(ULONG), BASE_OUT | CAP_OPTIONAL) : status;
    case SERVICE_GetNlsSectionPtr:
        return base_region(cap, &a[3], &a[4]);
    case SERVICE_AllocateLocallyUniqueId:
        return split_buffer(cap, &a[0], sizeof(LUID), BASE_OUT);
    case SERVICE_AllocateUuids: /* The seed is a six-byte node address. */
        status = split_buffer(cap, &a[0], sizeof(ULARGE_INTEGER), BASE_OUT);
        if (NT_SUCCESS(status)) status = split_buffer(cap, &a[1], sizeof(ULONG), BASE_OUT);
        if (NT_SUCCESS(status)) status = split_buffer(cap, &a[2], sizeof(ULONG), BASE_OUT);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[3], 6, BASE_OUT) : status;
    case SERVICE_AddAtom:
    case SERVICE_FindAtom:
        status = split_buffer(cap, &a[0], (ULONG)a[1], CAP_IN);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[2], sizeof(RTL_ATOM), BASE_OUT | CAP_OPTIONAL) : status;
    case SERVICE_QueryInformationAtom:
        /* The service may write a terminator just past the caller's length.
         * desktop_policy has admitted that much, and the copy must hold it. */
        status = split_buffer(cap, &a[2], (SIZE_T)(ULONG)a[3] + sizeof(WCHAR), BASE_OUT);
        return NT_SUCCESS(status) ? split_buffer(cap, &a[4], sizeof(ULONG), BASE_ALWAYS | CAP_OPTIONAL) : status;

    default:
        return STATUS_NOT_SUPPORTED;
    }
}
