/* Service policy for a desktop client in a separate root.
 *
 * The genuine Nt service runs in UserMode after this check and still does its
 * own probes, captures and access checks. Two things those cannot do here:
 *
 *  - MmUserProbeAddress lies above the executive, so a probe accepts executive
 *    addresses. Every pointer a service follows, nested ones included, is
 *    admitted here against the client's own root.
 *  - The client runs under a SYSTEM token, so an ACL check refuses little.
 *    Names, rights and targets are therefore allow-listed.
 *
 * Nothing runs between this check and the service's capture: there is one
 * cooperative processor. Structures a service would keep using after it blocks
 * are refused (asynchronous I/O, but for what split_io.inc sends itself) or need a
 * single-threaded client (hard error strings). Anything not listed is denied.
 *
 * Win64 leaves the high bits of a narrow argument undefined, so each argument
 * is truncated to its declared type before it is judged. */

/* The executive, and the shared user page inside it, end where ntdll begins. */
#define POLICY_CLIENT_BASE 0x8001400000ULL
/* The data aperture: every section view, the PEB, the TEBs and small private
 * data. Other private data is in the sparse range of projection.h. A client may
 * choose an address in these two alone. Images, low or external, are placed by
 * the kernel and judged by their VADs (policy_client). */
#define POLICY_DATA_BASE   0x8006800000ULL
#define POLICY_DATA_LIMIT  0x800c000000ULL
C_ASSERT(POLICY_DATA_LIMIT <= RBT_SPARSE_BASE);

#define POLICY_PATH 160 /* Characters kept to classify a name. */
#define POLICY_ROOT 128 /* Longest accepted root directory name. */

/* csrlib packs a server index and an API number after the capture pointer. */
#define POLICY_CSR(server, api) (((ULONG)(server) << 16) | (api))
enum { POLICY_CSRSRV = 0, POLICY_BASESRV = 1 };
enum { POLICY_CSR_CLIENT_CONNECT = 0, POLICY_CSR_THREAD_CONNECT = 1 };
enum {
    POLICY_BASE_CREATE_THREAD = 1,
    POLICY_BASE_GET_TEMP_FILE = 2,
    POLICY_BASE_EXIT_PROCESS = 3,
    POLICY_BASE_SET_SHUTDOWN_PARAM = 12,
    POLICY_BASE_GET_SHUTDOWN_PARAM = 13,
    POLICY_BASE_NLS_CREATE_SECTION = 16,
    POLICY_BASE_SOUND_SENTRY = 21,
    POLICY_BASE_NLS_UPDATE_CACHE_COUNT = 25,
    POLICY_BASE_REGISTER_THREAD = 29,
    POLICY_BASE_NLS_GET_USER_INFO = 30
};

typedef struct {
    PORT_MESSAGE Header;
    ULONG64 CaptureData; /* CSR checks this against the client's port view. */
    ULONG ApiNumber;
} POLICY_CSR_MESSAGE;
C_ASSERT(FIELD_OFFSET(POLICY_CSR_MESSAGE, CaptureData) == 40);
C_ASSERT(FIELD_OFFSET(POLICY_CSR_MESSAGE, ApiNumber) == 48);

/* Other drivers reuse these codes, so each only counts on its own device. */
typedef enum { POLICY_OTHER, POLICY_WAVE, POLICY_MOUSE } POLICY_DEVICE;
enum {
    POLICY_WAVE_PROBE = 0x222000,
    POLICY_WAVE_CLAIM = 0x222004,
    POLICY_WAVE_SUBMIT = 0x222008,
    POLICY_WAVE_POLL = 0x22200c,
    POLICY_MOUSE_ACQUIRE = 0x222080,
    POLICY_MOUSE_POLL = 0x222084,
    POLICY_MOUSE_RELEASE = 0x222088
};

typedef enum {
    POLICY_ANONYMOUS,
    POLICY_SYNC,
    POLICY_SECTION_CREATE,
    POLICY_SECTION_OPEN,
    POLICY_DIRECTORY,
    POLICY_LINK,
    POLICY_FILE,
    POLICY_KEY
} POLICY_KIND;

/* ---- Memory ---- */

static NTSTATUS policy_reach(BOOLEAN admitted)
{
    return admitted ? STATUS_SUCCESS : STATUS_ACCESS_VIOLATION;
}

/* NT ignores the pointer of an empty buffer. */
static BOOLEAN policy_in(GUEST *guest, ULONG64 va, SIZE_T size)
{
    return !size || admit(guest, va, size, FALSE);
}

static BOOLEAN policy_out(GUEST *guest, ULONG64 va, SIZE_T size)
{
    return !size || admit(guest, va, size, TRUE);
}

static BOOLEAN policy_in_opt(GUEST *guest, ULONG64 va, SIZE_T size)
{
    return !va || admit(guest, va, size, FALSE);
}

static BOOLEAN policy_out_opt(GUEST *guest, ULONG64 va, SIZE_T size)
{
    return !va || admit(guest, va, size, TRUE);
}

/* A buffer of the caller's length and an optional ULONG result length. */
static NTSTATUS policy_query(GUEST *guest, ULONG64 buffer, ULONG64 length, ULONG64 result)
{
    return policy_reach(policy_out(guest, buffer, (ULONG)length) && policy_out_opt(guest, result, sizeof(ULONG)));
}

#define POLICY_FIXED_EXE_BASE  0x140000000ULL
#define POLICY_FIXED_EXE_LIMIT 0x140200000ULL

static BOOLEAN policy_low_private(ULONG64 base, ULONG64 size)
{
    return RbtLowSparseAddress(base) && size <= RBT_LOW_SPARSE_END - base;
}

static BOOLEAN policy_high_private(ULONG64 base, ULONG64 size)
{
    return RbtHighSparseAddress(base) && size <= RBT_SPARSE_END - base;
}

static BOOLEAN policy_fixed_exe(ULONG64 base, ULONG64 size)
{
    return base >= POLICY_FIXED_EXE_BASE && base < POLICY_FIXED_EXE_LIMIT &&
           size <= POLICY_FIXED_EXE_LIMIT - base;
}

static BOOLEAN policy_low_image(ULONG64 base, ULONG64 size)
{
    return base >= 0x10000ULL && base < 0x7ffe0000ULL && size <= 0x7ffe0000ULL - base;
}

/* Client memory other than the shared user page, whatever its protection. */
static BOOLEAN policy_client(ULONG64 va, SIZE_T size)
{
    return (va >= POLICY_CLIENT_BASE || policy_low_private(va, size) || policy_fixed_exe(va, size) ||
            policy_low_image(va, size)) &&
           client_range(va, size);
}

/* Where a section view may go. */
static BOOLEAN policy_window(ULONG64 base, ULONG64 size)
{
    return base >= POLICY_DATA_BASE && base < POLICY_DATA_LIMIT && size <= POLICY_DATA_LIMIT - base;
}

/* Where private memory may be: wholly in the aperture or wholly in either sparse
 * range, never across the gap between them, which holds the external images. */
static BOOLEAN policy_private(ULONG64 base, ULONG64 size)
{
    return policy_window(base, size) || policy_low_private(base, size) || policy_high_private(base, size);
}

/* The kernel builds user frames, 16-byte aligned, below a client stack pointer. */
static BOOLEAN policy_frame(GUEST *guest, ULONG64 rsp, SIZE_T size)
{
    return rsp > size && admit(guest, (rsp - size) & ~15ULL, size, TRUE);
}

static NTSTATUS policy_string(GUEST *guest, ULONG64 va, PUNICODE_STRING string)
{
    if (!capture(guest, string, va, sizeof(*string))) return STATUS_ACCESS_VIOLATION;
    if (string->Length & (sizeof(WCHAR) - 1)) return STATUS_OBJECT_NAME_INVALID;
    return policy_reach(policy_in(guest, (ULONG64)string->Buffer, string->Length));
}

/* ---- Handles ---- */

/* Pseudo-handles and kernel handles are negative. */
static BOOLEAN policy_handle(ULONG64 handle)
{
    return handle && handle <= MAXLONG;
}

static BOOLEAN policy_handle_opt(ULONG64 handle)
{
    return !handle || policy_handle(handle);
}

static BOOLEAN policy_pseudo(ULONG64 handle)
{
    return (HANDLE)handle == NtCurrentProcess() || (HANDLE)handle == NtCurrentThread();
}

static NTSTATUS policy_reference(ULONG64 handle, POBJECT_TYPE type, PVOID *object)
{
    if (!policy_handle(handle)) return STATUS_INVALID_HANDLE;
    return ObReferenceObjectByHandle((HANDLE)handle, 0, type, UserMode, object, NULL);
}

static NTSTATUS policy_typed(ULONG64 handle, POBJECT_TYPE type)
{
    PVOID object;
    NTSTATUS status = policy_reference(handle, type, &object);
    if (NT_SUCCESS(status)) ObDereferenceObject(object);
    return status;
}

static NTSTATUS policy_self(ULONG64 handle)
{
    PVOID process;
    if ((HANDLE)handle == NtCurrentProcess()) return STATUS_SUCCESS;
    NTSTATUS status = policy_reference(handle, PsProcessType, &process);
    if (!NT_SUCCESS(status)) return status;
    if (process != PsGetCurrentProcess()) status = STATUS_ACCESS_DENIED;
    ObDereferenceObject(process);
    return status;
}

/* References a thread of this process. */
static NTSTATUS policy_thread(ULONG64 handle, PETHREAD *thread)
{
    PVOID object;
    if ((HANDLE)handle == NtCurrentThread()) {
        *thread = PsGetCurrentThread();
        ObReferenceObject(*thread);
        return STATUS_SUCCESS;
    }
    NTSTATUS status = policy_reference(handle, PsThreadType, &object);
    if (!NT_SUCCESS(status)) return status;
    *thread = object;
    if ((*thread)->ThreadsProcess == PsGetCurrentProcess()) return STATUS_SUCCESS;
    ObDereferenceObject(object);
    return STATUS_ACCESS_DENIED;
}

static NTSTATUS policy_own_thread(ULONG64 handle)
{
    PETHREAD thread;
    NTSTATUS status = policy_thread(handle, &thread);
    if (NT_SUCCESS(status)) ObDereferenceObject(thread);
    return status;
}

/* ---- Object scopes ---- */

/* Clients never reach \BaseNamedObjects. The unnamed directory of their group
 * takes its place, and OB looks names up in it as in any other. A client's group
 * is what its parent granted to its root: one of its own, or one that several
 * roots share. NtObjectScope.fs decides which names lead there, and base_scope
 * applies that to the captured call.
 *
 * One record per root, from its first use of the object namespace until its last
 * thread exits. Records of a group share one kernel handle, which keeps Directory
 * alive, and the last of them closes it. */
#define SCOPE_QUERY 0x34000003u
#define SCOPE_TAG   'pocS'

typedef struct SCOPE {
    struct SCOPE *Next;
    ULONG Root, Group;
    HANDLE Handle; /* Null until the group needs its directory. */
    PVOID Directory;
} SCOPE;

static SCOPE *scopes;

extern LONG64 RbtCall(ULONG);
extern LONG64 RbtResolveObjectName(LONG64 grant, LONG64 root, LONG64 directory, LONG64 address, LONG64 bytes,
                                   LONG64 session);
/* Is this thread in a service whose object name base_scope has judged? */
static BOOLEAN scope_active(VOID);

static SCOPE *scope_current(VOID)
{
    ULONG_PTR root = PsGetCurrentProcess()->Pcb.DirectoryTableBase[0];
    for (SCOPE *scope = scopes; scope; scope = scope->Next)
        if (scope->Root == root) return scope;
    return NULL;
}

/* The current root's record, or null if it has no group, or no longer the same
 * one. The resolver checks the group's range. The record stays valid while the
 * calling thread lives, also across a yield. */
static SCOPE *scope_join(VOID)
{
    ULONG_PTR root = PsGetCurrentProcess()->Pcb.DirectoryTableBase[0];
    LONG64 group = RbtCall(SCOPE_QUERY);
    if (!root || group <= 0 || group > MAXLONG) return NULL;
    SCOPE *scope = scope_current();
    if (!scope) {
        SCOPE *fresh = ExAllocatePoolWithTag(PagedPool, sizeof(*fresh), SCOPE_TAG);
        if (!fresh) return NULL;
        /* That may have yielded to another thread of this process. */
        scope = scope_current();
        if (scope) ExFreePoolWithTag(fresh, SCOPE_TAG);
        else {
            RtlZeroMemory(fresh, sizeof(*fresh));
            fresh->Root = (ULONG)root;
            fresh->Group = (ULONG)group;
            for (const SCOPE *peer = scopes; peer; peer = peer->Next) {
                if (peer->Group != fresh->Group) continue;
                fresh->Handle = peer->Handle;
                fresh->Directory = peer->Directory;
                break;
            }
            fresh->Next = scopes;
            scopes = scope = fresh;
        }
    }
    return scope->Group == (ULONG)group ? scope : NULL;
}

/* Make sure that the group has its directory. */
static NTSTATUS scope_directory(SCOPE *scope)
{
    OBJECT_ATTRIBUTES attributes;
    HANDLE handle;
    PVOID directory;
    if (scope->Handle) return STATUS_SUCCESS;
    InitializeObjectAttributes(&attributes, NULL, OBJ_KERNEL_HANDLE, NULL, NULL);
    NTSTATUS status = ZwCreateDirectoryObject(&handle, DIRECTORY_ALL_ACCESS, &attributes);
    if (!NT_SUCCESS(status)) return status;
    status = ObReferenceObjectByHandle(handle, 0, ObpDirectoryObjectType, KernelMode, &directory, NULL);
    if (NT_SUCCESS(status)) ObDereferenceObject(directory); /* The handle is enough. */
    /* Another member may have been first while this one yielded. */
    if (!NT_SUCCESS(status) || scope->Handle) {
        ZwClose(handle);
        return status;
    }
    for (SCOPE *member = scopes; member; member = member->Next) {
        if (member->Group != scope->Group) continue;
        member->Handle = handle;
        member->Directory = directory;
    }
    return STATUS_SUCCESS;
}

/* For roots.c: the root's last thread is exiting, or the root is about to be
 * released. Named objects keep the directory itself for as long as they live. */
VOID NTAPI RbtRetireObjectScope(ULONG_PTR root)
{
    for (SCOPE **link = &scopes; *link; link = &(*link)->Next) {
        SCOPE *scope = *link;
        if (scope->Root != root) continue;
        if (KeGetCurrentIrql() > APC_LEVEL) __builtin_trap();
        HANDLE handle = scope->Handle;
        *link = scope->Next;
        for (const SCOPE *peer = scopes; peer; peer = peer->Next)
            if (peer->Group == scope->Group) handle = NULL;
        ExFreePoolWithTag(scope, SCOPE_TAG);
        if (handle) ZwClose(handle);
        return;
    }
}

/* Does this client handle lead to the directory of the client's own group? */
static NTSTATUS scope_owns(ULONG64 handle, BOOLEAN *own)
{
    PVOID directory;
    NTSTATUS status = policy_reference(handle, ObpDirectoryObjectType, &directory);
    if (!NT_SUCCESS(status)) return status;
    const SCOPE *scope = scope_current();
    *own = scope && scope->Handle && scope->Directory == directory;
    ObDereferenceObject(directory);
    return STATUS_SUCCESS;
}

/* Stands in for the one reference that ObpLookupObjectName makes, to the root
 * directory (platform.cmake). The service itself stays in UserMode, which cannot
 * use a kernel handle, so the one that base_scope put there is let through here.
 * Any other handle is the client's. If that leads to the group's directory, the
 * client replaced it after it was judged as another one. */
NTSTATUS NTAPI RbtReferenceObjectRoot(HANDLE handle, ACCESS_MASK access, POBJECT_TYPE type, KPROCESSOR_MODE mode,
                                      PVOID *object, POBJECT_HANDLE_INFORMATION information)
{
    const SCOPE *scope = mode == KernelMode ? NULL : scope_current();
    BOOLEAN own = scope && scope->Handle && handle == scope->Handle && !access && !type && !information &&
                  scope_active();
    NTSTATUS status = ObReferenceObjectByHandle(handle, access, type, own ? KernelMode : mode, object, information);
    if (own || !scope || !scope->Handle || !NT_SUCCESS(status) || *object != scope->Directory) return status;
    ObDereferenceObject(*object);
    *object = NULL;
    return STATUS_ACCESS_DENIED;
}

/* ---- Names ---- */

/* The path is the prefix itself or something below it. */
static BOOLEAN policy_under(PCUNICODE_STRING path, PCWSTR prefix)
{
    UNICODE_STRING wanted;
    RtlInitUnicodeString(&wanted, prefix);
    return RtlPrefixUnicodeString(&wanted, path, TRUE) &&
           (path->Length == wanted.Length || path->Buffer[wanted.Length / sizeof(WCHAR)] == L'\\');
}

/* Strips \Sessions\<n> when n is this process's own session. */
static BOOLEAN policy_session(PCUNICODE_STRING path, PUNICODE_STRING rest)
{
    UNICODE_STRING sessions = RTL_CONSTANT_STRING(L"\\Sessions\\");
    ULONG first = sessions.Length / sizeof(WCHAR), end = path->Length / sizeof(WCHAR), at = first;
    ULONG64 session = 0;
    if (!RtlPrefixUnicodeString(&sessions, path, TRUE)) return FALSE;
    for (; at < end && at - first < 10 && path->Buffer[at] >= L'0' && path->Buffer[at] <= L'9'; ++at)
        session = session * 10 + (path->Buffer[at] - L'0');
    if (at == first || at == end || path->Buffer[at] != L'\\' || session != PsGetCurrentProcessSessionId())
        return FALSE;
    rest->Buffer = path->Buffer + at;
    rest->Length = rest->MaximumLength = (USHORT)(path->Length - at * sizeof(WCHAR));
    return TRUE;
}

static BOOLEAN policy_named_objects(PCUNICODE_STRING path)
{
    UNICODE_STRING rest;
    return policy_under(path, L"\\BaseNamedObjects") ||
           (policy_session(path, &rest) && policy_under(&rest, L"\\BaseNamedObjects"));
}

/* W: is the client's private writable drive. If the path is the drive or something
 * on it, this is the number of characters that name the drive, else zero. */
static ULONG policy_cow_prefix(PCUNICODE_STRING path)
{
    static const PCWSTR roots[] = { L"\\??\\W:", L"\\DosDevices\\W:" };
    for (ULONG i = 0; i < RTL_NUMBER_OF(roots); ++i)
        if (policy_under(path, roots[i])) return (ULONG)wcslen(roots[i]);
    return 0;
}

/* The links that name the CowFs drives, and nothing below them. Win32 opens one to
 * tell whether a path is the root of a volume, as in GetVolumeInformationW. */
static BOOLEAN policy_drive_link(PCUNICODE_STRING path)
{
    static const PCWSTR links[] = {
        L"\\??\\W:", L"\\??\\D:", L"\\??\\P:", L"\\DosDevices\\W:", L"\\DosDevices\\D:", L"\\DosDevices\\P:"
    };
    for (ULONG i = 0; i < RTL_NUMBER_OF(links); ++i)
        if (path->Length == wcslen(links[i]) * sizeof(WCHAR) && policy_under(path, links[i])) return TRUE;
    return FALSE;
}

/* Drives enforce their own capability grants. The raw disk, the capability
 * control device, pipes and \Device names are not reachable. */
static BOOLEAN policy_file_path(PCUNICODE_STRING path)
{
    static const PCWSTR roots[] = {
        L"\\??\\C:", L"\\??\\D:", L"\\DosDevices\\C:", L"\\DosDevices\\D:", L"\\SystemRoot",
        /* The game installation and the private profile. */
        L"\\??\\G:", L"\\??\\P:", L"\\DosDevices\\G:", L"\\DosDevices\\P:",
        L"\\??\\RbtWave", L"\\DosDevices\\RbtWave", L"\\??\\RbtMouse", L"\\DosDevices\\RbtMouse"
    };
    for (ULONG i = 0; i < RTL_NUMBER_OF(roots); ++i)
        if (policy_under(path, roots[i])) return TRUE;
    return policy_cow_prefix(path) != 0;
}

/* Rights this kind of object may be opened with, wherever it lives. */
static BOOLEAN policy_rights(POLICY_KIND kind, ACCESS_MASK access)
{
    switch (kind) {
    case POLICY_FILE:
        /* The volumes judge the rights they are shown. MAXIMUM_ALLOWED would
         * let the SYSTEM token add others behind them. */
        return !(access & (MAXIMUM_ALLOWED | WRITE_DAC | WRITE_OWNER | ACCESS_SYSTEM_SECURITY));
    case POLICY_KEY:
        /* advapi32 asks for MAXIMUM_ALLOWED. That is harmless here, because
         * every service that changes a key is denied. */
        return !(access & ~(KEY_READ | GENERIC_READ | GENERIC_EXECUTE | MAXIMUM_ALLOWED | SYNCHRONIZE |
                            KEY_WOW64_64KEY | KEY_WOW64_32KEY));
    case POLICY_DIRECTORY:
        return !(access & ~(DIRECTORY_QUERY | DIRECTORY_TRAVERSE | DIRECTORY_CREATE_OBJECT |
                            DIRECTORY_CREATE_SUBDIRECTORY | READ_CONTROL));
    case POLICY_LINK:
        return !(access & ~(SYMBOLIC_LINK_QUERY | READ_CONTROL | GENERIC_READ));
    default:
        /* The usual ALL_ACCESS masks include WRITE_DAC and WRITE_OWNER. They
         * have no use here: NtSetSecurityObject is denied. */
        return !(access & ACCESS_SYSTEM_SECURITY);
    }
}

static BOOLEAN policy_path(POLICY_KIND kind, PCUNICODE_STRING path, ACCESS_MASK access)
{
    switch (kind) {
    case POLICY_SYNC:
    case POLICY_SECTION_CREATE:
        return policy_named_objects(path);
    case POLICY_SECTION_OPEN:
        if (policy_named_objects(path)) return TRUE;
        /* The loader asks for write access to known DLLs. They are image
         * sections, so its writes stay private to the process. */
        if (policy_under(path, L"\\KnownDlls"))
            return !(access & ~(SECTION_QUERY | SECTION_MAP_READ | SECTION_MAP_WRITE | SECTION_MAP_EXECUTE));
        return policy_under(path, L"\\NLS") && !(access & ~(SECTION_QUERY | SECTION_MAP_READ));
    case POLICY_DIRECTORY:
        if (policy_named_objects(path)) return TRUE;
        return policy_under(path, L"\\KnownDlls") && !(access & ~(DIRECTORY_QUERY | DIRECTORY_TRAVERSE));
    case POLICY_LINK:
        return policy_under(path, L"\\KnownDlls") || (access == SYMBOLIC_LINK_QUERY && policy_drive_link(path));
    case POLICY_FILE:
        return policy_file_path(path);
    case POLICY_KEY:
        return policy_under(path, L"\\Registry");
    default:
        return FALSE;
    }
}

/* Appends the name of an object directory and a separator. */
static NTSTATUS policy_root(ULONG64 handle, PUNICODE_STRING path)
{
    struct {
        OBJECT_NAME_INFORMATION Info;
        WCHAR Text[POLICY_ROOT];
    } name;
    PVOID directory;
    ULONG needed;
    NTSTATUS status = policy_reference(handle, ObpDirectoryObjectType, &directory);
    if (!NT_SUCCESS(status)) return status;
    status = ObQueryNameString(directory, &name.Info, sizeof(name), &needed);
    ObDereferenceObject(directory);
    if (!NT_SUCCESS(status) || !name.Info.Name.Length) return STATUS_ACCESS_DENIED;
    status = RtlAppendUnicodeStringToString(path, &name.Info.Name);
    return NT_SUCCESS(status) ? RtlAppendUnicodeToString(path, L"\\") : status;
}

/* ---- Security descriptors ---- */

static NTSTATUS policy_sid(GUEST *guest, ULONG64 va)
{
    UCHAR header[2]; /* Revision, SubAuthorityCount */
    if (!capture(guest, header, va, sizeof(header))) return STATUS_ACCESS_VIOLATION;
    if (header[1] > SID_MAX_SUB_AUTHORITIES) return STATUS_INVALID_SID;
    return policy_reach(admit(guest, va, FIELD_OFFSET(SID, SubAuthority) + header[1] * sizeof(ULONG), FALSE));
}

static NTSTATUS policy_acl(GUEST *guest, ULONG64 va)
{
    ACL acl;
    if (!capture(guest, &acl, va, sizeof(acl))) return STATUS_ACCESS_VIOLATION;
    if (acl.AclSize < sizeof(acl)) return STATUS_INVALID_ACL;
    return policy_reach(admit(guest, va, acl.AclSize, FALSE));
}

/* The service validates the contents of the SIDs and ACLs that it captures.
 * An ACL pointer is checked even if the control bits call it absent. */
static NTSTATUS policy_descriptor(GUEST *guest, ULONG64 va)
{
    SECURITY_DESCRIPTOR_RELATIVE relative;
    ULONG64 part[4]; /* Owner, group, SACL, DACL. */
    if (!capture(guest, &relative, va, sizeof(relative))) return STATUS_ACCESS_VIOLATION;
    if (relative.Revision != SECURITY_DESCRIPTOR_REVISION1) return STATUS_UNKNOWN_REVISION;
    if (relative.Control & SE_SELF_RELATIVE) {
        part[0] = relative.Owner ? va + relative.Owner : 0;
        part[1] = relative.Group ? va + relative.Group : 0;
        part[2] = relative.Sacl ? va + relative.Sacl : 0;
        part[3] = relative.Dacl ? va + relative.Dacl : 0;
    } else {
        SECURITY_DESCRIPTOR absolute;
        if (!capture(guest, &absolute, va, sizeof(absolute))) return STATUS_ACCESS_VIOLATION;
        part[0] = (ULONG64)absolute.Owner;
        part[1] = (ULONG64)absolute.Group;
        part[2] = (ULONG64)absolute.Sacl;
        part[3] = (ULONG64)absolute.Dacl;
    }
    for (ULONG i = 0; i < RTL_NUMBER_OF(part); ++i) {
        if (!part[i]) continue;
        NTSTATUS status = i < 2 ? policy_sid(guest, part[i]) : policy_acl(guest, part[i]);
        if (!NT_SUCCESS(status)) return status;
    }
    return STATUS_SUCCESS;
}

/* ---- Object attributes ---- */

static NTSTATUS policy_attributes(GUEST *guest, ULONG64 va, POLICY_KIND kind, ACCESS_MASK access, BOOLEAN optional)
{
    OBJECT_ATTRIBUTES attributes;
    UNICODE_STRING name, path;
    WCHAR text[POLICY_PATH], first = 0;
    NTSTATUS status;

    if (!policy_rights(kind, access)) return STATUS_ACCESS_DENIED;
    if (!va) return optional ? STATUS_SUCCESS : STATUS_INVALID_PARAMETER;
    if (!capture(guest, &attributes, va, sizeof(attributes))) return STATUS_ACCESS_VIOLATION;
    if (attributes.Length != sizeof(attributes)) return STATUS_INVALID_PARAMETER;
    if (attributes.Attributes & ~(ULONG)(OBJ_INHERIT | OBJ_CASE_INSENSITIVE | OBJ_OPENIF | OBJ_OPENLINK))
        return STATUS_ACCESS_DENIED;
    if (attributes.SecurityDescriptor) {
        status = policy_descriptor(guest, (ULONG64)attributes.SecurityDescriptor);
        if (!NT_SUCCESS(status)) return status;
    }
    if (!policy_in_opt(guest, (ULONG64)attributes.SecurityQualityOfService, sizeof(SECURITY_QUALITY_OF_SERVICE)))
        return STATUS_ACCESS_VIOLATION;

    if (!attributes.ObjectName) {
        if (attributes.RootDirectory) return STATUS_OBJECT_NAME_INVALID;
        return optional || kind == POLICY_ANONYMOUS ? STATUS_SUCCESS : STATUS_OBJECT_PATH_SYNTAX_BAD;
    }
    if (kind == POLICY_ANONYMOUS) return STATUS_ACCESS_DENIED;
    status = policy_string(guest, (ULONG64)attributes.ObjectName, &name);
    if (!NT_SUCCESS(status)) return status;
    if (name.Length && !capture(guest, &first, (ULONG64)name.Buffer, sizeof(first))) return STATUS_ACCESS_VIOLATION;

    path.Buffer = text;
    path.Length = 0;
    path.MaximumLength = sizeof(text);
    if (attributes.RootDirectory) {
        if (first == L'\\') return STATUS_OBJECT_PATH_SYNTAX_BAD;
        /* An open file or key was itself admitted, and bounds what is below it. */
        if (kind == POLICY_FILE) return policy_typed((ULONG64)attributes.RootDirectory, IoFileObjectType);
        if (kind == POLICY_KEY) return policy_typed((ULONG64)attributes.RootDirectory, CmpKeyObjectType);
        if (!name.Length) return STATUS_OBJECT_NAME_INVALID;
        BOOLEAN own;
        status = scope_owns((ULONG64)attributes.RootDirectory, &own);
        if (!NT_SUCCESS(status)) return status;
        /* It has no name to classify. base_scope judges what is below it. */
        if (own) return kind == POLICY_LINK ? STATUS_ACCESS_DENIED : STATUS_SUCCESS;
        status = policy_root((ULONG64)attributes.RootDirectory, &path);
        if (!NT_SUCCESS(status)) return status;
    } else if (first != L'\\') {
        /* An empty name creates an unnamed object, as no name at all does. */
        return !name.Length && optional ? STATUS_SUCCESS : STATUS_OBJECT_PATH_SYNTAX_BAD;
    }

    /* The whole name was admitted. Every allowed prefix is far shorter than
     * the part of it that is classified. */
    USHORT room = path.MaximumLength - path.Length, part = min(name.Length, room);
    if (!part || !capture(guest, (PUCHAR)text + path.Length, (ULONG64)name.Buffer, part))
        return STATUS_ACCESS_VIOLATION;
    path.Length += part;
    /* Only an absolute name is led to the group's directory instead. */
    if (attributes.RootDirectory && policy_named_objects(&path)) return STATUS_ACCESS_DENIED;
    return policy_path(kind, &path, access) ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
}

/* The common shape of the create and open services: handle, access, attributes. */
static NTSTATUS policy_open(GUEST *guest, const ULONG64 *args, POLICY_KIND kind, BOOLEAN optional)
{
    if (!policy_out(guest, args[0], sizeof(HANDLE))) return STATUS_ACCESS_VIOLATION;
    return policy_attributes(guest, args[2], kind, (ACCESS_MASK)args[1], optional);
}

/* ---- Contexts and threads ---- */

typedef struct {
    ULONG64 Rip, Rsp;
} POLICY_CONTEXT;

/* The kernel sanitizes selectors and EFLAGS, but loads MXCSR as it is, and a
 * reserved bit there would fault in the executive. */
static NTSTATUS policy_context(GUEST *guest, ULONG64 va, POLICY_CONTEXT *context)
{
    ULONG flags, mxcsr;
    if (!admit(guest, va, sizeof(CONTEXT), FALSE) ||
        !capture(guest, &flags, va + FIELD_OFFSET(CONTEXT, ContextFlags), sizeof(flags)) ||
        !capture(guest, &mxcsr, va + FIELD_OFFSET(CONTEXT, MxCsr), sizeof(mxcsr)) ||
        !capture(guest, &context->Rip, va + FIELD_OFFSET(CONTEXT, Rip), sizeof(context->Rip)) ||
        !capture(guest, &context->Rsp, va + FIELD_OFFSET(CONTEXT, Rsp), sizeof(context->Rsp)))
        return STATUS_ACCESS_VIOLATION;
    if ((flags & CONTEXT_CONTROL) != CONTEXT_CONTROL) return STATUS_INVALID_PARAMETER;
    if ((flags & CONTEXT_FLOATING_POINT) == CONTEXT_FLOATING_POINT && (mxcsr & ~0xffffu))
        return STATUS_INVALID_PARAMETER;
    const BOOLEAN entryPage = context->Rip >= 0x80017ff000ULL && context->Rip < 0x8001800000ULL;
    return policy_reach(entryPage || policy_client(context->Rip, 1));
}

static NTSTATUS policy_continue(GUEST *guest, ULONG64 va)
{
    POLICY_CONTEXT context;
    NTSTATUS status = policy_context(guest, va, &context);
    if (!NT_SUCCESS(status)) return status;
    /* A pending user APC is delivered on the new stack. */
    return policy_reach(policy_frame(guest, context.Rsp, sizeof(UAPC_FRAME)));
}

static NTSTATUS policy_raise(GUEST *guest, const ULONG64 *args)
{
    POLICY_CONTEXT context;
    ULONG parameters;
    if (!admit(guest, args[0], sizeof(EXCEPTION_RECORD), FALSE) ||
        !capture(guest, &parameters, args[0] + FIELD_OFFSET(EXCEPTION_RECORD, NumberParameters), sizeof(parameters)))
        return STATUS_ACCESS_VIOLATION;
    if (parameters > EXCEPTION_MAXIMUM_PARAMETERS) return STATUS_INVALID_PARAMETER;
    NTSTATUS status = policy_context(guest, args[1], &context);
    if (!NT_SUCCESS(status)) return status;
    /* An APC frame, if there is one, goes below the exception frame. */
    return policy_reach(policy_frame(guest, context.Rsp, sizeof(KUSER_EXCEPTION_STACK)) &&
                        policy_frame(guest, (context.Rsp - sizeof(KUSER_EXCEPTION_STACK)) & ~15ULL,
                                     sizeof(UAPC_FRAME)));
}

static NTSTATUS policy_create_thread(GUEST *guest, const ULONG64 *args)
{
    POLICY_CONTEXT context;
    INITIAL_TEB teb;
    NTSTATUS status = policy_open(guest, args, POLICY_ANONYMOUS, TRUE);
    if (NT_SUCCESS(status)) status = policy_self(args[3]);
    if (NT_SUCCESS(status)) status = policy_context(guest, args[5], &context);
    if (!NT_SUCCESS(status)) return status;
    if (!policy_out_opt(guest, args[4], sizeof(CLIENT_ID)) || !capture(guest, &teb, args[6], sizeof(teb)))
        return STATUS_ACCESS_VIOLATION;

    /* The kernel later grows and frees the stack that this describes. */
    ULONG64 low = (ULONG64)teb.AllocatedStackBase, limit = (ULONG64)teb.StackLimit, base = (ULONG64)teb.StackBase;
    if (teb.PreviousStackBase || teb.PreviousStackLimit || low > limit || limit >= base ||
        !policy_private(low, base - low) || !client_range(low, base - low) ||
        context.Rsp <= limit || context.Rsp > base) return STATUS_BAD_INITIAL_STACK;
    return policy_reach(policy_frame(guest, context.Rsp, sizeof(UAPC_FRAME)));
}

typedef NTSTATUS POLICY_TEB(GUEST *guest, ULONG64 teb, ULONG value);

/* A thread frees its own stack as it exits, at the address its TEB gives. */
static NTSTATUS policy_exit_teb(GUEST *guest, ULONG64 teb, ULONG value)
{
    BOOLEAN release;
    ULONG64 stack;
    UNREFERENCED_PARAMETER(value);
    if (!capture(guest, &release, teb + FIELD_OFFSET(TEB, FreeStackOnTermination), sizeof(release)) ||
        !capture(guest, &stack, teb + FIELD_OFFSET(TEB, DeallocationStack), sizeof(stack)))
        return STATUS_ACCESS_VIOLATION;
    return !release || !stack || policy_private(stack, 0) ? STATUS_SUCCESS : STATUS_INVALID_ADDRESS;
}

/* ThreadZeroTlsCell writes through the slot array each TEB points to. */
static NTSTATUS policy_tls_teb(GUEST *guest, ULONG64 teb, ULONG index)
{
    ULONG64 slots;
    if (index < TLS_MINIMUM_AVAILABLE)
        return policy_reach(admit(guest, teb + FIELD_OFFSET(TEB, TlsSlots) + index * sizeof(PVOID),
                                  sizeof(PVOID), TRUE));
    if (index >= TLS_MINIMUM_AVAILABLE + TLS_EXPANSION_SLOTS) return STATUS_INVALID_PARAMETER;
    if (!capture(guest, &slots, teb + FIELD_OFFSET(TEB, TlsExpansionSlots), sizeof(slots)))
        return STATUS_ACCESS_VIOLATION;
    if (!slots) return STATUS_SUCCESS;
    return policy_reach(admit(guest, slots + (index - TLS_MINIMUM_AVAILABLE) * sizeof(PVOID), sizeof(PVOID), TRUE));
}

static NTSTATUS policy_every_teb(GUEST *guest, POLICY_TEB *check, ULONG value)
{
    PEPROCESS process = PsGetCurrentProcess();
    PETHREAD thread = PsGetNextProcessThread(process, NULL);
    while (thread) {
        NTSTATUS status = thread->Tcb.Teb ? check(guest, (ULONG64)thread->Tcb.Teb, value) : STATUS_SUCCESS;
        if (!NT_SUCCESS(status)) {
            ObDereferenceObject(thread);
            return status;
        }
        thread = PsGetNextProcessThread(process, thread); /* Drops the old reference. */
    }
    return STATUS_SUCCESS;
}

static NTSTATUS policy_terminate_thread(GUEST *guest, ULONG64 handle)
{
    PETHREAD thread;
    NTSTATUS status = policy_thread(handle ? handle : (ULONG64)NtCurrentThread(), &thread);
    if (!NT_SUCCESS(status)) return status;
    if (thread->Tcb.Teb) status = policy_exit_teb(guest, (ULONG64)thread->Tcb.Teb, 0);
    ObDereferenceObject(thread);
    return status;
}

/* Only this process and its threads can be opened by identifier. */
static NTSTATUS policy_open_client(GUEST *guest, const ULONG64 *args, BOOLEAN wantThread)
{
    CLIENT_ID id;
    PETHREAD thread;
    NTSTATUS status = policy_open(guest, args, POLICY_ANONYMOUS, FALSE);
    if (!NT_SUCCESS(status)) return status;
    if (!args[3]) return STATUS_INVALID_PARAMETER_MIX;
    if (!capture(guest, &id, args[3], sizeof(id))) return STATUS_ACCESS_VIOLATION;
    if (id.UniqueProcess != PsGetCurrentProcessId() && (id.UniqueProcess || !wantThread)) return STATUS_ACCESS_DENIED;
    if (!id.UniqueThread) return wantThread ? STATUS_INVALID_CID : STATUS_SUCCESS;
    status = PsLookupThreadByThreadId(id.UniqueThread, &thread);
    if (!NT_SUCCESS(status)) return status;
    if (thread->ThreadsProcess != PsGetCurrentProcess()) status = STATUS_ACCESS_DENIED;
    ObDereferenceObject(thread);
    return status;
}

static NTSTATUS policy_token(GUEST *guest, ULONG64 access, ULONG64 attributes, ULONG64 out)
{
    if ((ACCESS_MASK)access & ~(TOKEN_READ | TOKEN_QUERY_SOURCE | GENERIC_READ)) return STATUS_ACCESS_DENIED;
    if ((ULONG)attributes & ~(ULONG)OBJ_INHERIT) return STATUS_ACCESS_DENIED;
    return policy_reach(policy_out(guest, out, sizeof(HANDLE)));
}

/* The SYSTEM token would let a duplicate gain rights that its source was never
 * granted, so a duplicate may only keep or drop them. */
static NTSTATUS policy_duplicate(GUEST *guest, const ULONG64 *args)
{
    PVOID object;
    OBJECT_HANDLE_INFORMATION information;
    ULONG options = (ULONG)args[6];
    NTSTATUS status = policy_self(args[0]);
    if (NT_SUCCESS(status) && args[2]) status = policy_self(args[2]);
    if (!NT_SUCCESS(status)) return status;
    if (options & ~(ULONG)(DUPLICATE_CLOSE_SOURCE | DUPLICATE_SAME_ACCESS | DUPLICATE_SAME_ATTRIBUTES))
        return STATUS_INVALID_PARAMETER;
    if ((ULONG)args[5] & ~(ULONG)OBJ_INHERIT) return STATUS_ACCESS_DENIED;
    if (!args[2] && !(options & DUPLICATE_CLOSE_SOURCE)) return STATUS_INVALID_PARAMETER;
    if (!policy_out_opt(guest, args[3], sizeof(HANDLE))) return STATUS_ACCESS_VIOLATION;
    if (policy_pseudo(args[1])) return STATUS_SUCCESS;
    if (!policy_handle(args[1])) return STATUS_INVALID_HANDLE;
    if (options & DUPLICATE_SAME_ACCESS) return STATUS_SUCCESS;

    status = ObReferenceObjectByHandle((HANDLE)args[1], 0, NULL, UserMode, &object, &information);
    if (!NT_SUCCESS(status)) return status;
    ObDereferenceObject(object);
    return ((ACCESS_MASK)args[4] & ~information.GrantedAccess) ? STATUS_ACCESS_DENIED : STATUS_SUCCESS;
}

static NTSTATUS policy_query_process(GUEST *guest, const ULONG64 *args)
{
    NTSTATUS status = policy_self(args[0]);
    if (!NT_SUCCESS(status)) return status;
    switch ((ULONG)args[1]) {
    case ProcessBasicInformation:
    case ProcessQuotaLimits:
    case ProcessIoCounters:
    case ProcessVmCounters:
    case ProcessTimes:
    case ProcessDebugPort:
    case ProcessDefaultHardErrorMode:
    case ProcessPriorityClass:
    case ProcessHandleCount:
    case ProcessPriorityBoost:
    case ProcessDeviceMap:
    case ProcessSessionInformation:
    case ProcessWow64Information:
    case ProcessImageFileName:
    case ProcessImageFileNameWin32:
    case ProcessBreakOnTermination:
    case ProcessDebugFlags:
    case ProcessExecuteFlags:
    case ProcessCookie:
    case ProcessImageInformation:
        return policy_query(guest, args[2], args[3], args[4]);
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

static NTSTATUS policy_set_process(GUEST *guest, const ULONG64 *args)
{
    PROCESS_PRIORITY_CLASS priority;
    ULONG length = (ULONG)args[3];
    NTSTATUS status = policy_self(args[0]);
    if (!NT_SUCCESS(status)) return status;
    switch ((ULONG)args[1]) {
    case ProcessPriorityClass:
        if (length != sizeof(priority)) return STATUS_INFO_LENGTH_MISMATCH;
        if (!capture(guest, &priority, args[2], sizeof(priority))) return STATUS_ACCESS_VIOLATION;
        /* A realtime client could starve the executive's own threads. */
        return priority.PriorityClass == PROCESS_PRIORITY_CLASS_REALTIME ? STATUS_PRIVILEGE_NOT_HELD : STATUS_SUCCESS;
    case ProcessDefaultHardErrorMode:
    case ProcessEnableAlignmentFaultFixup:
    case ProcessAffinityMask:
    case ProcessPriorityBoost:
    case ProcessExecuteFlags:
        return policy_reach(policy_in(guest, args[2], length));
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

static NTSTATUS policy_query_thread(GUEST *guest, const ULONG64 *args)
{
    NTSTATUS status = policy_own_thread(args[0]);
    if (!NT_SUCCESS(status)) return status;
    switch ((ULONG)args[1]) {
    case ThreadBasicInformation:
    case ThreadTimes:
    case ThreadQuerySetWin32StartAddress:
    case ThreadPerformanceCount:
    case ThreadAmILastThread:
    case ThreadPriorityBoost:
    case ThreadIsIoPending:
    case ThreadHideFromDebugger:
    case ThreadBreakOnTermination:
    case ThreadIsTerminated:
    case ThreadNameInformation:
        return policy_query(guest, args[2], args[3], args[4]);
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

static NTSTATUS policy_set_thread(GUEST *guest, const ULONG64 *args)
{
    UNICODE_STRING name;
    HANDLE token;
    KPRIORITY priority;
    ULONG index, length = (ULONG)args[3];
    NTSTATUS status = policy_own_thread(args[0]);
    if (!NT_SUCCESS(status)) return status;
    switch ((ULONG)args[1]) {
    case ThreadPriority:
        if (length != sizeof(priority)) return STATUS_INFO_LENGTH_MISMATCH;
        if (!capture(guest, &priority, args[2], sizeof(priority))) return STATUS_ACCESS_VIOLATION;
        /* The SYSTEM token holds the privilege that realtime needs. The service
         * itself rejects priorities outside NT's range. */
        return priority >= LOW_REALTIME_PRIORITY ? STATUS_PRIVILEGE_NOT_HELD : STATUS_SUCCESS;
    case ThreadBasePriority: /* Relative: realtime needs the class refused above. */
    case ThreadAffinityMask:
    case ThreadQuerySetWin32StartAddress:
    case ThreadIdealProcessor:
    case ThreadPriorityBoost:
    case ThreadHideFromDebugger:
        return policy_reach(policy_in(guest, args[2], length));
    case ThreadImpersonationToken:
        /* Reverting is the only impersonation a client can do. */
        if (length != sizeof(token)) return STATUS_INFO_LENGTH_MISMATCH;
        if (!capture(guest, &token, args[2], sizeof(token))) return STATUS_ACCESS_VIOLATION;
        return token ? STATUS_ACCESS_DENIED : STATUS_SUCCESS;
    case ThreadZeroTlsCell:
        if (length != sizeof(index)) return STATUS_INFO_LENGTH_MISMATCH;
        if (!capture(guest, &index, args[2], sizeof(index))) return STATUS_ACCESS_VIOLATION;
        return policy_every_teb(guest, policy_tls_teb, index);
    case ThreadNameInformation:
        if (length != sizeof(name)) return STATUS_INFO_LENGTH_MISMATCH;
        return policy_string(guest, args[2], &name);
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

/* ---- Virtual memory and sections ---- */

/* In/out base and size, as the virtual memory services take them. */
static NTSTATUS policy_region(GUEST *guest, ULONG64 process, ULONG64 baseVa, ULONG64 sizeVa,
                              ULONG64 *base, ULONG64 *size)
{
    NTSTATUS status = policy_self(process);
    if (!NT_SUCCESS(status)) return status;
    return policy_reach(policy_out(guest, baseVa, sizeof(*base)) && policy_out(guest, sizeVa, sizeof(*size)) &&
                        capture(guest, base, baseVa, sizeof(*base)) && capture(guest, size, sizeVa, sizeof(*size)));
}

static NTSTATUS policy_allocate(GUEST *guest, const ULONG64 *args)
{
    ULONG64 base, size;
    ULONG type = (ULONG)args[4];
    NTSTATUS status = policy_region(guest, args[0], args[1], args[3], &base, &size);
    if (!NT_SUCCESS(status)) return status;
    if (args[2]) return STATUS_INVALID_PARAMETER_3; /* ZeroBits could steer the choice of address. */
    if (!(type & (MEM_COMMIT | MEM_RESERVE)) || (type & ~(ULONG)(MEM_COMMIT | MEM_RESERVE | MEM_TOP_DOWN)))
        return STATUS_INVALID_PARAMETER_5;
    if (!size || size > RBT_SPARSE_SIZE) return STATUS_INVALID_PARAMETER_4;
    return !base || policy_private(base, size) ? STATUS_SUCCESS : STATUS_CONFLICTING_ADDRESSES;
}

static NTSTATUS policy_free(GUEST *guest, const ULONG64 *args)
{
    ULONG64 base, size;
    ULONG type = (ULONG)args[3];
    NTSTATUS status = policy_region(guest, args[0], args[1], args[2], &base, &size);
    if (!NT_SUCCESS(status)) return status;
    if (type != MEM_RELEASE && type != MEM_DECOMMIT) return STATUS_INVALID_PARAMETER_4;
    return policy_private(base, size) ? STATUS_SUCCESS : STATUS_MEMORY_NOT_ALLOCATED;
}

static NTSTATUS policy_protect(GUEST *guest, const ULONG64 *args)
{
    ULONG64 base, size;
    NTSTATUS status = policy_region(guest, args[0], args[1], args[2], &base, &size);
    if (!NT_SUCCESS(status)) return status;
    if (!policy_out(guest, args[4], sizeof(ULONG))) return STATUS_ACCESS_VIOLATION;
    return policy_client(base, size) ? STATUS_SUCCESS : STATUS_CONFLICTING_ADDRESSES;
}

/* The service finds the view, and writes back only what its section may write. */
static NTSTATUS policy_flush(GUEST *guest, const ULONG64 *args)
{
    ULONG64 base, size;
    NTSTATUS status = policy_region(guest, args[0], args[1], args[2], &base, &size);
    if (!NT_SUCCESS(status)) return status;
    if (!policy_out(guest, args[3], sizeof(IO_STATUS_BLOCK))) return STATUS_ACCESS_VIOLATION;
    return policy_client(base, size ? size : 1) ? STATUS_SUCCESS : STATUS_NOT_MAPPED_VIEW;
}

static NTSTATUS policy_query_memory(GUEST *guest, const ULONG64 *args)
{
    ULONG information = (ULONG)args[2];
    NTSTATUS status = policy_self(args[0]);
    if (!NT_SUCCESS(status)) return status;
    /* The service reports success for other classes without writing anything. */
    if (information != MemoryBasicInformation && information != MemorySectionName) return STATUS_INVALID_INFO_CLASS;
    return policy_reach(policy_out(guest, args[3], args[4]) && policy_out_opt(guest, args[5], sizeof(SIZE_T)));
}

static NTSTATUS policy_copy_memory(GUEST *guest, const ULONG64 *args, BOOLEAN write)
{
    ULONG64 from = write ? args[2] : args[1], to = write ? args[1] : args[2];
    NTSTATUS status = policy_self(args[0]);
    if (!NT_SUCCESS(status)) return status;
    return policy_reach(policy_in(guest, from, args[3]) && policy_out(guest, to, args[3]) &&
                        policy_out_opt(guest, args[4], sizeof(SIZE_T)));
}

static NTSTATUS policy_create_section(GUEST *guest, const ULONG64 *args)
{
    ULONG attributes = (ULONG)args[5];
    NTSTATUS status = policy_open(guest, args, POLICY_SECTION_CREATE, TRUE);
    if (!NT_SUCCESS(status)) return status;
    if (!policy_in_opt(guest, args[3], sizeof(LARGE_INTEGER))) return STATUS_ACCESS_VIOLATION;
    /* No based, large-page or uncached sections. */
    if (attributes & ~(ULONG)(SEC_COMMIT | SEC_RESERVE | SEC_IMAGE)) return STATUS_INVALID_PARAMETER_6;
    if (args[6]) return policy_typed(args[6], IoFileObjectType);
    return (attributes & SEC_IMAGE) ? STATUS_INVALID_FILE_FOR_SECTION : STATUS_SUCCESS;
}

static NTSTATUS policy_map(GUEST *guest, const ULONG64 *args)
{
    ULONG64 base, size;
    LARGE_INTEGER offset;
    PVOID object;
    NTSTATUS status = policy_region(guest, args[1], args[2], args[6], &base, &size);
    if (!NT_SUCCESS(status)) return status;
    if (args[3]) return STATUS_INVALID_PARAMETER_4;
    if ((ULONG)args[8] & ~(ULONG)(MEM_TOP_DOWN | MEM_RESERVE)) return STATUS_INVALID_PARAMETER_9;
    offset.QuadPart = 0;
    if (args[5] && (!policy_out(guest, args[5], sizeof(offset)) || !capture(guest, &offset, args[5], sizeof(offset))))
        return STATUS_ACCESS_VIOLATION;
    if (size > POLICY_DATA_LIMIT - POLICY_DATA_BASE) return STATUS_INVALID_VIEW_SIZE;
    if (offset.QuadPart < 0 || offset.QuadPart > MAXLONGLONG - (LONGLONG)size) return STATUS_INVALID_PARAMETER_6;

    status = policy_reference(args[0], MmSectionObjectType, &object);
    if (!NT_SUCCESS(status)) return status;
    const SECTION *section = object;
    if (section->u.Flags.PhysicalMemory) {
        status = STATUS_ACCESS_DENIED;
    } else if (base && (section->u.Flags.Image || !policy_window(base, size))) {
        /* The kernel places images. A client cannot suggest another address. */
        status = STATUS_CONFLICTING_ADDRESSES;
    }
    ObDereferenceObject(object);
    return status;
}

/* ---- The private drive ---- */

/* documents.c: is this an open file, directory or volume of W:? It judges the
 * device and the file's context, never a name. */
extern BOOLEAN RbtCowFile(PFILE_OBJECT file);
extern BOOLEAN RbtGameFile(PFILE_OBJECT file);

#include "volume.h"

/* Can this file lend its data to a bulk read? CowFs, G: game media, or a
 * file of the immutable boot volume that was opened for reading. */
static BOOLEAN policy_bulk_source(PFILE_OBJECT file)
{
    const UCHAR *bytes;
    ULONG count;
    return RbtCowFile(file) || RbtGameFile(file) || NT_SUCCESS(RbtImageWindow(file, 0, 0, &bytes, &count));
}

/* The largest list of extended attributes that W: takes: RBT_EA_MAX in ea.inc. */
#define POLICY_EA_LIMIT 3968u

/* Does the handle lead to W:? If it leads to any other file, the status is
 * foreign. The rights and the file object's flags are optional results. */
static NTSTATUS policy_cow_handle(ULONG64 handle, NTSTATUS foreign, ACCESS_MASK *granted, ULONG *flags)
{
    PVOID object;
    OBJECT_HANDLE_INFORMATION information;
    if (!policy_handle(handle)) return STATUS_INVALID_HANDLE;
    NTSTATUS status = ObReferenceObjectByHandle((HANDLE)handle, 0, IoFileObjectType, UserMode, &object, &information);
    if (!NT_SUCCESS(status)) return status;
    PFILE_OBJECT file = object;
    if (!RbtCowFile(file)) status = foreign;
    if (granted) *granted = information.GrantedAccess;
    if (flags) *flags = file->Flags;
    ObDereferenceObject(object);
    return status;
}

/* The services that only W: offers need a synchronous file and these rights. NT
 * itself asks for no right to make a hard link. */
static NTSTATUS policy_cow(ULONG64 handle, ACCESS_MASK access, NTSTATUS foreign)
{
    ACCESS_MASK granted;
    ULONG flags;
    NTSTATUS status = policy_cow_handle(handle, foreign, &granted, &flags);
    if (!NT_SUCCESS(status)) return status;
    if (!(flags & FO_SYNCHRONOUS_IO)) return STATUS_NOT_SUPPORTED;
    return (granted & access) == access ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
}

/* Do these object attributes name something on W:? This decides nothing else:
 * policy_file still judges the open. */
static NTSTATUS policy_cow_name(GUEST *guest, ULONG64 va, NTSTATUS foreign)
{
    OBJECT_ATTRIBUTES attributes;
    UNICODE_STRING name, path;
    WCHAR text[POLICY_PATH];
    if (!va) return STATUS_INVALID_PARAMETER;
    if (!capture(guest, &attributes, va, sizeof(attributes))) return STATUS_ACCESS_VIOLATION;
    if (attributes.RootDirectory) return policy_cow_handle((ULONG64)attributes.RootDirectory, foreign, NULL, NULL);
    if (!attributes.ObjectName) return STATUS_OBJECT_PATH_SYNTAX_BAD;
    NTSTATUS status = policy_string(guest, (ULONG64)attributes.ObjectName, &name);
    if (!NT_SUCCESS(status)) return status;
    path.Buffer = text;
    path.Length = path.MaximumLength = min(name.Length, sizeof(text));
    if (path.Length && !capture(guest, text, (ULONG64)name.Buffer, path.Length)) return STATUS_ACCESS_VIOLATION;
    return policy_cow_prefix(&path) ? STATUS_SUCCESS : foreign;
}

/* The whole list only: no names to look for, no index and no single entries. */
static NTSTATUS policy_query_ea(GUEST *guest, const ULONG64 *args)
{
    NTSTATUS status = policy_cow(args[0], FILE_READ_EA, STATUS_ACCESS_DENIED);
    if (!NT_SUCCESS(status)) return status;
    if ((BOOLEAN)args[4] || args[5] || (ULONG)args[6] || args[7]) return STATUS_NOT_SUPPORTED;
    return policy_reach(policy_out(guest, args[1], sizeof(IO_STATUS_BLOCK)) &&
                        policy_out(guest, args[2], (ULONG)args[3]));
}

/* base_ea checks the list, on the copy that the service will use. */
static NTSTATUS policy_set_ea(GUEST *guest, const ULONG64 *args)
{
    ULONG length = (ULONG)args[3];
    NTSTATUS status = policy_cow(args[0], FILE_WRITE_EA, STATUS_ACCESS_DENIED);
    if (!NT_SUCCESS(status)) return status;
    if (length > POLICY_EA_LIMIT) return STATUS_EA_TOO_LARGE;
    return policy_reach(policy_out(guest, args[1], sizeof(IO_STATUS_BLOCK)) && policy_in(guest, args[2], length));
}

/* ---- Locks, notifications and file system controls ---- */

/* desktop_io (split_io.inc) runs these in place of the NT services, and keeps the
 * captured buffers for as long as the driver has the request. So the file may be
 * asynchronous. It must be on a CowFs volume: no other device is ever asked. */
#include "split_fsctl.h"

/* May the client make this call on the file that args[0] names? fsctl_admit
 * decides, as it does again for the object that io_reference takes. */
static NTSTATUS policy_io_file(ULONG service, const ULONG64 *args)
{
    PVOID object;
    OBJECT_HANDLE_INFORMATION information;
    if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
    NTSTATUS status = ObReferenceObjectByHandle((HANDLE)args[0], 0, IoFileObjectType, UserMode, &object, &information);
    if (!NT_SUCCESS(status)) return status;
    status = fsctl_admit(service, args, RbtCowFile(object), information.GrantedAccess);
    ObDereferenceObject(object);
    return status;
}

/* All but NtUnlockFile start with a handle, an event, an APC routine, its context
 * and a status block. No APC: it would run client code with a private address. */
static NTSTATUS policy_io(GUEST *guest, ULONG service, const ULONG64 *args)
{
    const BOOLEAN unlock = service == SERVICE_UnlockFile;
    const ULONG64 block = args[unlock ? 1 : 4];
    NTSTATUS status = policy_io_file(service, args);
    if (!NT_SUCCESS(status)) return status;
    if (!unlock) {
        if (!policy_handle_opt(args[1])) return STATUS_INVALID_HANDLE;
        if (args[2]) return STATUS_NOT_SUPPORTED;
    }
    if (!policy_out(guest, block, sizeof(IO_STATUS_BLOCK))) return STATUS_ACCESS_VIOLATION;
    switch (service) {
    case SERVICE_LockFile:
        return policy_reach(policy_in(guest, args[5], sizeof(LARGE_INTEGER)) &&
                            policy_in(guest, args[6], sizeof(LARGE_INTEGER)));
    case SERVICE_UnlockFile:
        return policy_reach(policy_in(guest, args[2], sizeof(LARGE_INTEGER)) &&
                            policy_in(guest, args[3], sizeof(LARGE_INTEGER)));
    case SERVICE_NotifyChangeDirectoryFile:
        status = fsctl_notify(args[5], (ULONG)args[6], (ULONG)args[7]);
        return NT_SUCCESS(status) ? policy_reach(policy_out(guest, args[5], (ULONG)args[6])) : status;
    default:
        return policy_reach(policy_in(guest, args[6], (ULONG)args[7]) &&
                            policy_out(guest, args[8], (ULONG)args[9]));
    }
}

/* The genuine service. It cancels only what the calling thread itself has sent to
 * this file, and returns once all of that has been completed. */
static NTSTATUS policy_cancel_io(GUEST *guest, const ULONG64 *args)
{
    NTSTATUS status = policy_io_file(SERVICE_CancelIoFile, args);
    if (!NT_SUCCESS(status)) return status;
    return policy_reach(policy_out(guest, args[1], sizeof(IO_STATUS_BLOCK)));
}

/* ---- Files ---- */

static NTSTATUS policy_file(GUEST *guest, const ULONG64 *args, ULONG64 options)
{
    if ((ULONG)options & FILE_OPEN_BY_FILE_ID) return STATUS_NOT_SUPPORTED; /* The name is not a path. */
    if (!policy_out(guest, args[3], sizeof(IO_STATUS_BLOCK))) return STATUS_ACCESS_VIOLATION;
    return policy_open(guest, args, POLICY_FILE, FALSE);
}

static NTSTATUS policy_create_file(GUEST *guest, const ULONG64 *args)
{
    ULONG length = (ULONG)args[10];
    if (args[9] || length) {
        /* Only W: has extended attributes. base_ea checks the list, on the copy
         * that the service will use. */
        NTSTATUS status = policy_cow_name(guest, args[2], STATUS_EAS_NOT_SUPPORTED);
        if (!NT_SUCCESS(status)) return status;
        if (!args[9]) return STATUS_INVALID_PARAMETER;
        if (length > POLICY_EA_LIMIT) return STATUS_EA_TOO_LARGE;
        if (!policy_in(guest, args[9], length)) return STATUS_ACCESS_VIOLATION;
    }
    if (!policy_in_opt(guest, args[4], sizeof(LARGE_INTEGER))) return STATUS_ACCESS_VIOLATION;
    return policy_file(guest, args, args[8]);
}

static NTSTATUS policy_file_attributes(GUEST *guest, const ULONG64 *args, SIZE_T size)
{
    if (!policy_out(guest, args[1], size)) return STATUS_ACCESS_VIOLATION;
    return policy_attributes(guest, args[0], POLICY_FILE, FILE_READ_ATTRIBUTES, FALSE);
}

static POLICY_DEVICE policy_device(const FILE_OBJECT *file)
{
    UNICODE_STRING wave = RTL_CONSTANT_STRING(L"\\Driver\\RbtWave");
    UNICODE_STRING mouse = RTL_CONSTANT_STRING(L"\\Driver\\RbtMouse");
    if (!file->DeviceObject || !file->DeviceObject->DriverObject) return POLICY_OTHER;
    PCUNICODE_STRING driver = &file->DeviceObject->DriverObject->DriverName;
    if (RtlEqualUnicodeString(driver, &wave, TRUE)) return POLICY_WAVE;
    return RtlEqualUnicodeString(driver, &mouse, TRUE) ? POLICY_MOUSE : POLICY_OTHER;
}

/* Handle, event, APC routine, APC context and status block of a transfer. An
 * asynchronous one would keep the client's addresses after this check, so the
 * file must be synchronous. A read or write on a CowFs volume also needs its right
 * here, before the capture. io_reference asks again. */
static NTSTATUS policy_transfer(GUEST *guest, ULONG service, const ULONG64 *args, POLICY_DEVICE *device)
{
    PVOID object;
    OBJECT_HANDLE_INFORMATION information;
    if (!policy_handle_opt(args[1])) return STATUS_INVALID_HANDLE;
    if (args[2] && (service != SERVICE_ReadFile || !policy_client(args[2], 1)))
        return STATUS_NOT_SUPPORTED;
    if (!policy_out(guest, args[4], sizeof(IO_STATUS_BLOCK))) return STATUS_ACCESS_VIOLATION;
    if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
    NTSTATUS status = ObReferenceObjectByHandle((HANDLE)args[0], 0, IoFileObjectType, UserMode, &object, &information);
    if (!NT_SUCCESS(status)) return status;
    PFILE_OBJECT file = object;
    const BOOLEAN gameAsync = service == SERVICE_ReadFile && RbtGameFile(file);
    if (args[2] && !gameAsync) status = STATUS_NOT_SUPPORTED;
    else if (!(file->Flags & FO_SYNCHRONOUS_IO) && !(gameAsync && args[7])) status = STATUS_NOT_SUPPORTED;
    else status = fsctl_grant(service, args, RbtCowFile(file), information.GrantedAccess);
    if (device) *device = policy_device(file);
    ObDereferenceObject(object);
    return status;
}

static NTSTATUS policy_read_write(GUEST *guest, const ULONG64 *args, BOOLEAN read)
{
    ULONG length = (ULONG)args[6];
    NTSTATUS status = policy_transfer(guest, read ? SERVICE_ReadFile : SERVICE_WriteFile, args, NULL);
    if (!NT_SUCCESS(status)) return status;
    return policy_reach((read ? policy_out(guest, args[5], length) : policy_in(guest, args[5], length)) &&
                        policy_in_opt(guest, args[7], sizeof(LARGE_INTEGER)) &&
                        policy_in_opt(guest, args[8], sizeof(ULONG)));
}

/* Both drivers check their owner, and RbtMouse that the window is this
 * process's own foreground window. An empty buffer's pointer is never used. */
static NTSTATUS policy_ioctl(GUEST *guest, const ULONG64 *args)
{
    ULONG code = (ULONG)args[5], in = (ULONG)args[7], out = (ULONG)args[9];
    POLICY_DEVICE device;
    BOOLEAN sized;
    NTSTATUS status = policy_transfer(guest, SERVICE_DeviceIoControlFile, args, &device);
    if (!NT_SUCCESS(status)) return status;
    if (device == POLICY_WAVE && (code == POLICY_WAVE_PROBE || code == POLICY_WAVE_CLAIM)) {
        sized = !in && !out;
    } else if (device == POLICY_WAVE && code == POLICY_WAVE_SUBMIT) {
        sized = in >= 4 && in <= 4096 && !(in & 3) && !out;
    } else if (device == POLICY_WAVE && code == POLICY_WAVE_POLL) {
        sized = !in && out == sizeof(ULONG);
    } else if (device == POLICY_MOUSE && code == POLICY_MOUSE_ACQUIRE) {
        sized = in == sizeof(ULONG64) && !out; /* The HWND. */
    } else if (device == POLICY_MOUSE && code == POLICY_MOUSE_POLL) {
        sized = !in && out == 2 * sizeof(LONG);
    } else if (device == POLICY_MOUSE && code == POLICY_MOUSE_RELEASE) {
        sized = !in && !out;
    } else {
        return STATUS_INVALID_DEVICE_REQUEST;
    }
    if (!sized) return STATUS_INVALID_PARAMETER;
    return policy_reach(policy_in(guest, args[6], in) && policy_out(guest, args[8], out));
}

static NTSTATUS policy_directory_file(GUEST *guest, const ULONG64 *args)
{
    UNICODE_STRING pattern;
    NTSTATUS status = policy_transfer(guest, SERVICE_QueryDirectoryFile, args, NULL);
    if (!NT_SUCCESS(status)) return status;
    switch ((ULONG)args[7]) {
    case FileDirectoryInformation:
    case FileFullDirectoryInformation:
    case FileBothDirectoryInformation:
    case FileNamesInformation:
    case FileIdBothDirectoryInformation:
    case FileIdFullDirectoryInformation:
        break;
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
    if (!policy_out(guest, args[5], (ULONG)args[6])) return STATUS_ACCESS_VIOLATION;
    return args[9] ? policy_string(guest, args[9], &pattern) : STATUS_SUCCESS;
}

/* These services wait for the device themselves, even on an asynchronous file. */
static NTSTATUS policy_file_information(GUEST *guest, const ULONG64 *args, BOOLEAN set)
{
    ULONG length = (ULONG)args[3];
    NTSTATUS status;
    if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
    switch ((ULONG)args[4]) {
    case FileRenameInformation:
    case FileLinkInformation:
        /* These carry a second name and handle, which base_target judges. */
        if (!set) return STATUS_INVALID_INFO_CLASS;
        status = policy_cow(args[0], (ULONG)args[4] == FileRenameInformation ? DELETE : FILE_WRITE_ATTRIBUTES,
                            STATUS_INVALID_INFO_CLASS);
        if (!NT_SUCCESS(status)) return status;
        if (length < sizeof(FILE_RENAME_INFORMATION)) return STATUS_INFO_LENGTH_MISMATCH;
        break;
    case FileBasicInformation:
    case FilePositionInformation:
    case FileEndOfFileInformation: /* The activation context code queries it too. */
        break;
    case FileDispositionInformation:
    case FileAllocationInformation:
        if (!set) return STATUS_INVALID_INFO_CLASS;
        break;
    case FileStandardInformation:
    case FileInternalInformation:
    case FileEaInformation:
    case FileAccessInformation:
    case FileNameInformation:
    case FileModeInformation:
    case FileAlignmentInformation:
    case FileAllInformation:
    case FileAlternateNameInformation:
    case FileStreamInformation:
    case FileCompressionInformation:
    case FileNetworkOpenInformation:
    case FileAttributeTagInformation:
        if (set) return STATUS_INVALID_INFO_CLASS;
        break;
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
    return policy_reach(policy_out(guest, args[1], sizeof(IO_STATUS_BLOCK)) &&
                        (set ? policy_in(guest, args[2], length) : policy_out(guest, args[2], length)));
}

static NTSTATUS policy_volume_information(GUEST *guest, const ULONG64 *args)
{
    if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
    switch ((ULONG)args[4]) {
    case FileFsVolumeInformation:
    case FileFsSizeInformation:
    case FileFsDeviceInformation:
    case FileFsAttributeInformation:
    case FileFsFullSizeInformation:
    case FileFsObjectIdInformation:
        return policy_reach(policy_out(guest, args[1], sizeof(IO_STATUS_BLOCK)) &&
                            policy_out(guest, args[2], (ULONG)args[3]));
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

/* ---- LPC to the session's CSR ---- */

static NTSTATUS policy_csr_port(GUEST *guest, ULONG64 va)
{
    UNICODE_STRING name, path, rest, port = RTL_CONSTANT_STRING(L"\\Windows\\ApiPort");
    WCHAR text[POLICY_PATH];
    NTSTATUS status = policy_string(guest, va, &name);
    if (!NT_SUCCESS(status)) return status;
    if (!name.Length || name.Length > sizeof(text)) return STATUS_ACCESS_DENIED;
    if (!capture(guest, text, (ULONG64)name.Buffer, name.Length)) return STATUS_ACCESS_VIOLATION;
    path.Buffer = text;
    path.Length = path.MaximumLength = name.Length;
    if (!policy_session(&path, &rest)) {
        /* The bare name is session 0's port. */
        if (PsGetCurrentProcessSessionId()) return STATUS_ACCESS_DENIED;
        rest = path;
    }
    return RtlEqualUnicodeString(&rest, &port, TRUE) ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
}

/* NtConnectPort is NtSecureConnectPort without the server SID. */
static NTSTATUS policy_connect(GUEST *guest, const ULONG64 *args, BOOLEAN secure)
{
    const ULONG64 *tail = args + (secure ? 5 : 4); /* Server view, maximum, data, data length. */
    PORT_VIEW view;
    REMOTE_PORT_VIEW remote;
    ULONG length;
    NTSTATUS status = policy_csr_port(guest, args[1]);
    if (!NT_SUCCESS(status)) return status;
    /* csrlib leaves the QoS length unset, and the service ignores it. */
    if (!policy_out(guest, args[0], sizeof(HANDLE)) ||
        !policy_in(guest, args[2], sizeof(SECURITY_QUALITY_OF_SERVICE))) return STATUS_ACCESS_VIOLATION;
    if (args[3]) {
        if (!policy_out(guest, args[3], sizeof(view)) || !capture(guest, &view, args[3], sizeof(view)))
            return STATUS_ACCESS_VIOLATION;
        if (view.Length != sizeof(view)) return STATUS_INVALID_PARAMETER;
        status = policy_typed((ULONG64)view.SectionHandle, MmSectionObjectType);
        if (!NT_SUCCESS(status)) return status;
    }
    if (secure && args[4]) {
        status = policy_sid(guest, args[4]);
        if (!NT_SUCCESS(status)) return status;
    }
    if (tail[0]) {
        if (!policy_out(guest, tail[0], sizeof(remote)) || !capture(guest, &remote, tail[0], sizeof(remote)))
            return STATUS_ACCESS_VIOLATION;
        if (remote.Length != sizeof(remote)) return STATUS_INVALID_PARAMETER;
    }
    if (!policy_out_opt(guest, tail[1], sizeof(ULONG))) return STATUS_ACCESS_VIOLATION;
    if (!tail[2] != !tail[3]) return STATUS_INVALID_PARAMETER;
    if (!tail[3]) return STATUS_SUCCESS;
    return policy_reach(policy_out(guest, tail[3], sizeof(length)) &&
                        capture(guest, &length, tail[3], sizeof(length)) && policy_out(guest, tail[2], length));
}

/* CSR's is the only port that a client can connect to. */
static NTSTATUS policy_client_port(ULONG64 handle, ULONG *maximum)
{
    PVOID object;
    NTSTATUS status = policy_reference(handle, LpcPortObjectType, &object);
    if (!NT_SUCCESS(status)) return status;
    const LPCP_PORT_OBJECT *port = object;
    if ((port->Flags & LPCP_PORT_TYPE_MASK) != LPCP_CLIENT_PORT) status = STATUS_INVALID_PORT_HANDLE;
    *maximum = port->MaxMessageLength;
    ObDereferenceObject(object);
    return status;
}

static NTSTATUS policy_request(GUEST *guest, const ULONG64 *args)
{
    const LONG prefix = RTL_SIZEOF_THROUGH_FIELD(POLICY_CSR_MESSAGE, ApiNumber);
    POLICY_CSR_MESSAGE message;
    ULONG maximum;
    NTSTATUS status = policy_client_port(args[0], &maximum);
    if (!NT_SUCCESS(status)) return status;
    if (!capture(guest, &message, args[1], prefix)) return STATUS_ACCESS_VIOLATION;
    LONG data = message.Header.u1.s1.DataLength, total = message.Header.u1.s1.TotalLength;
    /* A nonzero type asks for a callback, which this kernel cannot perform,
     * and a data offset would describe further client buffers. */
    if (message.Header.u2.ZeroInit || data < 0 || total < prefix || total < data + (LONG)sizeof(PORT_MESSAGE))
        return STATUS_INVALID_PARAMETER;
    if (data < prefix - (LONG)sizeof(PORT_MESSAGE)) return STATUS_INVALID_PARAMETER;
    if ((ULONG)total > maximum) return STATUS_PORT_MESSAGE_TOO_LONG;
    /* The service bounds a reply only by the port's maximum. */
    if (!policy_in(guest, args[1], total) || !policy_out(guest, args[2], maximum)) return STATUS_ACCESS_VIOLATION;

    /* No process creation, DOS devices, VDM, console, shutdown or end-task. */
    switch (message.ApiNumber) {
    case POLICY_CSR(POLICY_CSRSRV, POLICY_CSR_CLIENT_CONNECT):
    case POLICY_CSR(POLICY_CSRSRV, POLICY_CSR_THREAD_CONNECT):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_CREATE_THREAD):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_GET_TEMP_FILE):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_EXIT_PROCESS):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_SET_SHUTDOWN_PARAM):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_GET_SHUTDOWN_PARAM):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_NLS_CREATE_SECTION):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_SOUND_SENTRY):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_NLS_UPDATE_CACHE_COUNT):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_REGISTER_THREAD):
    case POLICY_CSR(POLICY_BASESRV, POLICY_BASE_NLS_GET_USER_INFO):
        return STATUS_SUCCESS;
    default:
        return STATUS_ACCESS_DENIED;
    }
}

/* ---- Everything else ---- */

/* CSR reads string parameters again from the client while this thread waits, so
 * no other thread may be there to change them. */
static NTSTATUS policy_hard_error(GUEST *guest, const ULONG64 *args)
{
    ULONG_PTR parameters[MAXIMUM_HARDERROR_PARAMETERS];
    ULONG count = (ULONG)args[1], strings = (ULONG)args[2], option = (ULONG)args[4];
    if (count > MAXIMUM_HARDERROR_PARAMETERS || !count != !args[3] || (strings >> count))
        return STATUS_INVALID_PARAMETER_2;
    if (option > OptionCancelTryContinue) return STATUS_INVALID_PARAMETER_4;
    if (option == OptionShutdownSystem) return STATUS_PRIVILEGE_NOT_HELD;
    if (!policy_out(guest, args[5], sizeof(ULONG)) ||
        (count && !capture(guest, parameters, args[3], count * sizeof(parameters[0])))) return STATUS_ACCESS_VIOLATION;
    if (strings && PsGetCurrentProcess()->ActiveThreads != 1) return STATUS_NOT_SUPPORTED;
    for (ULONG i = 0; i < count; ++i) {
        UNICODE_STRING string;
        if (!(strings & (1u << i))) continue;
        NTSTATUS status = policy_string(guest, parameters[i], &string);
        if (!NT_SUCCESS(status)) return status;
        if (string.Length > string.MaximumLength) return STATUS_INVALID_PARAMETER;
        if (!policy_in(guest, (ULONG64)string.Buffer, string.MaximumLength)) return STATUS_ACCESS_VIOLATION;
    }
    return STATUS_SUCCESS;
}

/* win32k copies a fixed-size result out of client memory after the callback
 * returns, inside its own exception handler. */
static NTSTATUS policy_callback_return(GUEST *guest, const ULONG64 *args)
{
    ULONG length = (ULONG)args[1];
    SIZE_T span = length ? length : 1;
    if (!args[0]) return length ? STATUS_ACCESS_VIOLATION : STATUS_SUCCESS;
    return policy_reach((args[0] >= POLICY_CLIENT_BASE || policy_low_private(args[0], span) ||
                         policy_fixed_exe(args[0], span)) && admit(guest, args[0], span, FALSE));
}

static NTSTATUS policy_system_information(GUEST *guest, const ULONG64 *args)
{
    /* Nothing that lists processes, handles, modules or kernel addresses. */
    switch ((ULONG)args[0]) {
    case SystemBasicInformation:
    case SystemProcessorInformation:
    case SystemPerformanceInformation:
    case SystemTimeOfDayInformation:
    case SystemProcessorPerformanceInformation:
    case SystemTimeAdjustmentInformation:
    case SystemKernelDebuggerInformation:
    case SystemRegistryQuotaInformation:
    case SystemCurrentTimeZoneInformation:
    case SystemNumaProcessorMap:
    case SystemRecommendedSharedDataAlignment:
    case SystemEmulationBasicInformation:
    case SystemEmulationProcessorInformation:
    case SystemLogicalProcessorInformation:
        return policy_query(guest, args[1], args[2], args[3]);
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

/* The four section types of ex/locale.c, which does not export them. It builds
 * the section and file names itself, from the type and number alone. */
enum {
    POLICY_NLS_SORTKEYS = 9,
    POLICY_NLS_CASEMAP = 10,
    POLICY_NLS_CODEPAGE = 11,
    POLICY_NLS_NORMALIZE = 12
};

/* Type, number, context, and the address and size of the new read-only view. */
static NTSTATUS policy_nls_section(GUEST *guest, const ULONG64 *args)
{
    ULONG id = (ULONG)args[1];
    switch ((ULONG)args[0]) {
    case POLICY_NLS_SORTKEYS:
    case POLICY_NLS_CASEMAP:
        if (id) return STATUS_INVALID_PARAMETER_2;
        break;
    case POLICY_NLS_CODEPAGE:
        if (id > MAXUSHORT) return STATUS_INVALID_PARAMETER_2;
        break;
    case POLICY_NLS_NORMALIZE: /* Forms C, D, KC and KD, and IDNA. */
        if (id != 1 && id != 2 && id != 5 && id != 6 && id != 13) return STATUS_INVALID_PARAMETER_2;
        break;
    default:
        return STATUS_INVALID_PARAMETER_1;
    }
    if (args[2]) return STATUS_INVALID_PARAMETER_3; /* Unused by the service, and NULL in every caller. */
    return policy_reach(policy_out(guest, args[3], sizeof(PVOID)) && policy_out(guest, args[4], sizeof(SIZE_T)));
}

/* The address, locale and size of a new read-only view of locale.nls. The
 * service never writes the optional version. */
static NTSTATUS policy_nls_files(GUEST *guest, const ULONG64 *args)
{
    return policy_reach(policy_out(guest, args[0], sizeof(PVOID)) && policy_out(guest, args[1], sizeof(LCID)) &&
                        policy_out(guest, args[2], sizeof(LARGE_INTEGER)) &&
                        policy_out_opt(guest, args[3], sizeof(ULONG)));
}

static NTSTATUS policy_atom_name(GUEST *guest, const ULONG64 *args)
{
    ULONG length = (ULONG)args[1];
    if (!length || (length & (sizeof(WCHAR) - 1)) || length > RTL_MAXIMUM_ATOM_LENGTH * sizeof(WCHAR))
        return STATUS_INVALID_PARAMETER;
    return policy_reach(policy_in(guest, args[0], length) && policy_out_opt(guest, args[2], sizeof(RTL_ATOM)));
}

static NTSTATUS policy_atom_information(GUEST *guest, const ULONG64 *args)
{
    ULONG length = (ULONG)args[3];
    if ((ULONG)args[1] != AtomBasicInformation) return STATUS_INVALID_INFO_CLASS;
    /* The service terminates the name even if the length leaves no room. */
    if (length < sizeof(ATOM_BASIC_INFORMATION)) return STATUS_INFO_LENGTH_MISMATCH;
    return policy_reach(admit(guest, args[2], (SIZE_T)length + sizeof(WCHAR), TRUE) &&
                        policy_out_opt(guest, args[4], sizeof(ULONG)));
}

/* Outside a callback, the handles checked here are the ones that the service gets
 * (desktop_admit_wait). Inside one, that storage is not this call's to use. */
static NTSTATUS policy_wait_many(GUEST *guest, const ULONG64 *args)
{
    ULONG64 local[MAXIMUM_WAIT_OBJECTS];
    ULONG64 *handles = KeGetCurrentThread()->CallbackStack ? local : guest->WaitHandles;
    ULONG count = (ULONG)args[0];
    if (!count || count > MAXIMUM_WAIT_OBJECTS) return STATUS_INVALID_PARAMETER_1;
    if (!capture(guest, handles, args[1], count * sizeof(handles[0])) ||
        !policy_in_opt(guest, args[4], sizeof(LARGE_INTEGER))) return STATUS_ACCESS_VIOLATION;
    for (ULONG i = 0; i < count; ++i)
        if (!policy_handle(handles[i]) && !policy_pseudo(handles[i])) return STATUS_INVALID_HANDLE;
    return STATUS_SUCCESS;
}

static NTSTATUS policy_link_target(GUEST *guest, const ULONG64 *args)
{
    UNICODE_STRING target;
    if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
    return policy_reach(policy_out(guest, args[1], sizeof(target)) &&
                        capture(guest, &target, args[1], sizeof(target)) &&
                        policy_out(guest, (ULONG64)target.Buffer, target.MaximumLength) &&
                        policy_out_opt(guest, args[2], sizeof(ULONG)));
}

/* A table handle, and an optional output that the service writes back. */
static NTSTATUS policy_handle_out(GUEST *guest, ULONG64 handle, ULONG64 out, SIZE_T size)
{
    if (!policy_handle(handle)) return STATUS_INVALID_HANDLE;
    return policy_reach(policy_out_opt(guest, out, size));
}

/* Handle, class, buffer, length and optional result length. */
static NTSTATUS policy_handle_query(GUEST *guest, const ULONG64 *args)
{
    if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
    return policy_query(guest, args[2], args[3], args[4]);
}

#include "split_gui.inc"

static NTSTATUS desktop_policy_checked(GUEST *guest, ULONG service, const ULONG64 *args, ULONG count)
{
    UNICODE_STRING string;
    ULONG maximum;
    NTSTATUS status;

    if (service >= 0x1000 && service <= 0x1fff) return desktop_gui_policy(guest, service, args, count);

    switch (service) {
    /* Control flow. */
    case SERVICE_Continue:
        return policy_continue(guest, args[0]);
    case SERVICE_RaiseException:
        return policy_raise(guest, args);
    case SERVICE_CallbackReturn:
        return policy_callback_return(guest, args);
    case SERVICE_RaiseHardError:
        return policy_hard_error(guest, args);
    case SERVICE_TestAlert:
    case SERVICE_YieldExecution:
    case SERVICE_FlushWriteBuffer:
    case SERVICE_GetCurrentProcessorNumber:
    case SERVICE_QueryDebugFilterState: /* Two plain values. */
        return STATUS_SUCCESS;

    /* This process and its threads. */
    case SERVICE_CreateThread:
        return policy_create_thread(guest, args);
    case SERVICE_OpenProcess:
        return policy_open_client(guest, args, FALSE);
    case SERVICE_OpenThread:
        return policy_open_client(guest, args, TRUE);
    case SERVICE_TerminateProcess:
        /* No handle means every thread of this process but the caller. */
        status = args[0] ? policy_self(args[0]) : STATUS_SUCCESS;
        return NT_SUCCESS(status) ? policy_every_teb(guest, policy_exit_teb, 0) : status;
    case SERVICE_TerminateThread:
        return policy_terminate_thread(guest, args[0]);
    case SERVICE_SuspendThread:
    case SERVICE_ResumeThread:
    case SERVICE_AlertResumeThread:
        status = policy_own_thread(args[0]);
        return NT_SUCCESS(status) ? policy_reach(policy_out_opt(guest, args[1], sizeof(ULONG))) : status;
    case SERVICE_AlertThread:
        return policy_own_thread(args[0]);
    case SERVICE_QueueApcThread:
        status = policy_own_thread(args[0]);
        return NT_SUCCESS(status) ? policy_reach(policy_client(args[1], 1)) : status;
    case SERVICE_RegisterThreadTerminatePort:
        return policy_client_port(args[0], &maximum);
    case SERVICE_QueryInformationProcess:
        return policy_query_process(guest, args);
    case SERVICE_SetInformationProcess:
        return policy_set_process(guest, args);
    case SERVICE_QueryInformationThread:
        return policy_query_thread(guest, args);
    case SERVICE_SetInformationThread:
        return policy_set_thread(guest, args);
    case SERVICE_OpenProcessToken:
        status = policy_self(args[0]);
        return NT_SUCCESS(status) ? policy_token(guest, args[1], 0, args[2]) : status;
    case SERVICE_OpenProcessTokenEx:
        status = policy_self(args[0]);
        return NT_SUCCESS(status) ? policy_token(guest, args[1], args[2], args[3]) : status;
    case SERVICE_OpenThreadToken:
        status = policy_own_thread(args[0]);
        return NT_SUCCESS(status) ? policy_token(guest, args[1], 0, args[3]) : status;
    case SERVICE_OpenThreadTokenEx:
        status = policy_own_thread(args[0]);
        return NT_SUCCESS(status) ? policy_token(guest, args[1], args[3], args[4]) : status;
    case SERVICE_QueryInformationToken:
        if (!policy_out(guest, args[4], sizeof(ULONG))) return STATUS_ACCESS_VIOLATION;
        return policy_handle_query(guest, args);

    /* Memory. */
    case SERVICE_AllocateVirtualMemory:
        return policy_allocate(guest, args);
    case SERVICE_FreeVirtualMemory:
        return policy_free(guest, args);
    case SERVICE_ProtectVirtualMemory:
        return policy_protect(guest, args);
    case SERVICE_FlushVirtualMemory:
        return policy_flush(guest, args);
    case SERVICE_QueryVirtualMemory:
        return policy_query_memory(guest, args);
    case SERVICE_ReadVirtualMemory:
        return policy_copy_memory(guest, args, FALSE);
    case SERVICE_WriteVirtualMemory:
        return policy_copy_memory(guest, args, TRUE);
    case SERVICE_FlushInstructionCache:
        status = policy_self(args[0]);
        if (!NT_SUCCESS(status) || !args[1] || !args[2]) return status;
        return policy_reach(policy_client(args[1], args[2]));
    case SERVICE_CreateSection:
        return policy_create_section(guest, args);
    case SERVICE_OpenSection:
        return policy_open(guest, args, POLICY_SECTION_OPEN, FALSE);
    case SERVICE_QuerySection: /* Its lengths are SIZE_T. */
        if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
        return policy_reach(policy_out(guest, args[2], args[3]) && policy_out_opt(guest, args[4], sizeof(SIZE_T)));
    case SERVICE_MapViewOfSection:
        return policy_map(guest, args);
    case SERVICE_UnmapViewOfSection:
        status = policy_self(args[0]);
        if (!NT_SUCCESS(status)) return status;
        return policy_client(args[1], 1) ? STATUS_SUCCESS : STATUS_NOT_MAPPED_VIEW;
    case SERVICE_AreMappedFilesTheSame: /* It looks both up and reads neither. */
        return policy_client(args[0], 1) && policy_client(args[1], 1) ? STATUS_SUCCESS : STATUS_INVALID_ADDRESS;

    /* Handles and the object namespace. */
    case SERVICE_Close:
        return policy_handle(args[0]) ? STATUS_SUCCESS : STATUS_INVALID_HANDLE;
    case SERVICE_DuplicateObject:
        return policy_duplicate(guest, args);
    case SERVICE_QueryObject:
        switch ((ULONG)args[1]) {
        case ObjectBasicInformation:
        case ObjectNameInformation:
        case ObjectTypeInformation:
        case ObjectHandleFlagInformation:
            break;
        default:
            return STATUS_INVALID_INFO_CLASS;
        }
        if (!policy_handle(args[0]) && !policy_pseudo(args[0])) return STATUS_INVALID_HANDLE;
        return policy_query(guest, args[2], args[3], args[4]);
    case SERVICE_SetInformationObject:
        if ((ULONG)args[1] != ObjectHandleFlagInformation) return STATUS_INVALID_INFO_CLASS;
        if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
        return policy_reach(policy_in(guest, args[2], (ULONG)args[3]));
    case SERVICE_OpenDirectoryObject:
        return policy_open(guest, args, POLICY_DIRECTORY, FALSE);
    case SERVICE_OpenSymbolicLinkObject:
        return policy_open(guest, args, POLICY_LINK, FALSE);
    case SERVICE_QuerySymbolicLinkObject:
        return policy_link_target(guest, args);

    /* Synchronization. */
    case SERVICE_CreateEvent:
    case SERVICE_CreateMutant:
    case SERVICE_CreateSemaphore:
    case SERVICE_CreateTimer:
    case SERVICE_CreateKeyedEvent:
    case SERVICE_CreateIoCompletion:
        return policy_open(guest, args, POLICY_SYNC, TRUE);
    case SERVICE_OpenEvent:
    case SERVICE_OpenMutant:
    case SERVICE_OpenSemaphore:
    case SERVICE_OpenTimer:
    case SERVICE_OpenKeyedEvent:
    case SERVICE_OpenIoCompletion:
        return policy_open(guest, args, POLICY_SYNC, FALSE);
    case SERVICE_SetEvent:
    case SERVICE_ResetEvent:
    case SERVICE_PulseEvent:
    case SERVICE_ReleaseMutant:
        return policy_handle_out(guest, args[0], args[1], sizeof(LONG));
    case SERVICE_ReleaseSemaphore:
        return policy_handle_out(guest, args[0], args[2], sizeof(LONG));
    case SERVICE_CancelTimer:
        return policy_handle_out(guest, args[0], args[1], sizeof(BOOLEAN));
    case SERVICE_ClearEvent:
    case SERVICE_SetEventBoostPriority:
    case SERVICE_SetIoCompletion: /* The other arguments are opaque values. */
        return policy_handle(args[0]) ? STATUS_SUCCESS : STATUS_INVALID_HANDLE;
    case SERVICE_SetTimer:
        if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
        return policy_reach(policy_in(guest, args[1], sizeof(LARGE_INTEGER)) &&
                            (!args[2] || policy_client(args[2], 1)) &&
                            policy_out_opt(guest, args[6], sizeof(BOOLEAN)));
    case SERVICE_QueryEvent:
    case SERVICE_QueryMutant:
    case SERVICE_QuerySemaphore:
    case SERVICE_QueryTimer:
    case SERVICE_QueryIoCompletion:
        return policy_handle_query(guest, args);
    case SERVICE_RemoveIoCompletion:
        if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
        return policy_reach(policy_out(guest, args[1], sizeof(PVOID)) && policy_out(guest, args[2], sizeof(PVOID)) &&
                            policy_out(guest, args[3], sizeof(IO_STATUS_BLOCK)) &&
                            policy_in_opt(guest, args[4], sizeof(LARGE_INTEGER)));
    case SERVICE_WaitForKeyedEvent:
    case SERVICE_ReleaseKeyedEvent: /* The key is compared, never followed. */
        if (!policy_handle_opt(args[0])) return STATUS_INVALID_HANDLE;
        return policy_reach(policy_in_opt(guest, args[3], sizeof(LARGE_INTEGER)));
    case SERVICE_WaitForSingleObject:
        if (!policy_handle(args[0]) && !policy_pseudo(args[0])) return STATUS_INVALID_HANDLE;
        return policy_reach(policy_in_opt(guest, args[2], sizeof(LARGE_INTEGER)));
    case SERVICE_WaitForMultipleObjects:
        return policy_wait_many(guest, args);
    case SERVICE_SignalAndWaitForSingleObject:
        if (!policy_handle(args[0]) || (!policy_handle(args[1]) && !policy_pseudo(args[1])))
            return STATUS_INVALID_HANDLE;
        return policy_reach(policy_in_opt(guest, args[3], sizeof(LARGE_INTEGER)));
    case SERVICE_DelayExecution:
        return policy_reach(policy_in(guest, args[1], sizeof(LARGE_INTEGER)));

    /* Files, RbtWave and RbtMouse. */
    case SERVICE_CreateFile:
        return policy_create_file(guest, args);
    case SERVICE_OpenFile:
        return policy_file(guest, args, args[5]);
    case SERVICE_QueryAttributesFile:
        return policy_file_attributes(guest, args, sizeof(FILE_BASIC_INFORMATION));
    case SERVICE_QueryFullAttributesFile:
        return policy_file_attributes(guest, args, sizeof(FILE_NETWORK_OPEN_INFORMATION));
    case SERVICE_ReadFile:
        return policy_read_write(guest, args, TRUE);
    case SERVICE_WriteFile:
        return policy_read_write(guest, args, FALSE);
    case SERVICE_DeviceIoControlFile:
        return policy_ioctl(guest, args);
    case SERVICE_QueryDirectoryFile:
        return policy_directory_file(guest, args);
    case SERVICE_QueryInformationFile:
        return policy_file_information(guest, args, FALSE);
    case SERVICE_SetInformationFile:
        return policy_file_information(guest, args, TRUE);
    case SERVICE_QueryVolumeInformationFile:
        return policy_volume_information(guest, args);
    case SERVICE_QueryEaFile:
        return policy_query_ea(guest, args);
    case SERVICE_SetEaFile:
        return policy_set_ea(guest, args);
    case SERVICE_LockFile:
    case SERVICE_UnlockFile:
    case SERVICE_NotifyChangeDirectoryFile:
    case SERVICE_FsControlFile:
        return policy_io(guest, service, args);
    case SERVICE_CancelIoFile:
        return policy_cancel_io(guest, args);
    case SERVICE_FlushBuffersFile:
        if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
        return policy_reach(policy_out(guest, args[1], sizeof(IO_STATUS_BLOCK)));

    /* The registry, read only. */
    case SERVICE_OpenKey:
        return policy_open(guest, args, POLICY_KEY, FALSE);
    case SERVICE_QueryKey:
        if ((ULONG)args[1] > KeyNameInformation) return STATUS_INVALID_INFO_CLASS;
        return policy_handle_query(guest, args);
    case SERVICE_EnumerateKey:
        if ((ULONG)args[2] > KeyNameInformation) return STATUS_INVALID_INFO_CLASS;
        if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
        return policy_query(guest, args[3], args[4], args[5]);
    case SERVICE_QueryValueKey:
    case SERVICE_EnumerateValueKey: /* Alike, but for a name or an index. */
        if ((ULONG)args[2] > KeyValuePartialInformationAlign64) return STATUS_INVALID_INFO_CLASS;
        if (!policy_handle(args[0])) return STATUS_INVALID_HANDLE;
        status = service == SERVICE_QueryValueKey ? policy_string(guest, args[1], &string) : STATUS_SUCCESS;
        return NT_SUCCESS(status) ? policy_query(guest, args[3], args[4], args[5]) : status;

    /* CSR. */
    case SERVICE_SecureConnectPort:
        return policy_connect(guest, args, TRUE);
    case SERVICE_ConnectPort:
        return policy_connect(guest, args, FALSE);
    case SERVICE_RequestWaitReplyPort:
        return policy_request(guest, args);

    /* System queries, atoms and identifiers. */
    case SERVICE_QuerySystemInformation:
        return policy_system_information(guest, args);
    case SERVICE_QuerySystemTime:
        return policy_reach(policy_out(guest, args[0], sizeof(LARGE_INTEGER)));
    case SERVICE_QueryPerformanceCounter:
        return policy_reach(policy_out(guest, args[0], sizeof(LARGE_INTEGER)) &&
                            policy_out_opt(guest, args[1], sizeof(LARGE_INTEGER)));
    case SERVICE_QueryTimerResolution:
        return policy_reach(policy_out(guest, args[0], sizeof(ULONG)) && policy_out(guest, args[1], sizeof(ULONG)) &&
                            policy_out(guest, args[2], sizeof(ULONG)));
    case SERVICE_QueryDefaultLocale:
        return policy_reach(policy_out(guest, args[1], sizeof(LCID)));
    case SERVICE_QueryDefaultUILanguage:
    case SERVICE_QueryInstallUILanguage:
        return policy_reach(policy_out(guest, args[0], sizeof(LANGID)));
    case SERVICE_InitializeNlsFiles:
        return policy_nls_files(guest, args);
    case SERVICE_GetNlsSectionPtr:
        return policy_nls_section(guest, args);
    case SERVICE_AllocateLocallyUniqueId:
        return policy_reach(policy_out(guest, args[0], sizeof(LUID)));
    case SERVICE_AllocateUuids: /* The seed is a six-byte node address. */
        return policy_reach(policy_out(guest, args[0], sizeof(ULARGE_INTEGER)) &&
                            policy_out(guest, args[1], sizeof(ULONG)) && policy_out(guest, args[2], sizeof(ULONG)) &&
                            policy_out(guest, args[3], 6));
    case SERVICE_AddAtom:
    case SERVICE_FindAtom:
        return policy_atom_name(guest, args);
    case SERVICE_DeleteAtom:
        return STATUS_SUCCESS;
    case SERVICE_QueryInformationAtom:
        return policy_atom_information(guest, args);

    default:
        return STATUS_ACCESS_DENIED;
    }
}

#if RBT_NT_SPLIT_TRACE
#define POLICY_TRACE_SERVICES 0x2000
#define POLICY_TRACE_LIMIT 256 /* Lines for the life of the image. */

/* Reports the first rejection of each service: numbers only, never arguments. */
static void policy_trace(ULONG service, NTSTATUS status)
{
    static UCHAR seen[POLICY_TRACE_SERVICES / 8];
    static ULONG lines;
    if (status == STATUS_SUCCESS || service >= POLICY_TRACE_SERVICES || lines >= POLICY_TRACE_LIMIT) return;
    if (seen[service / 8] & (1u << (service % 8))) return;
    seen[service / 8] |= (UCHAR)(1u << (service % 8));
    ++lines;
    DbgPrint("[SPLIT] denied svc=%lx status=%08lx\n", service, (ULONG)status);
}
#endif

/* The caller has checked the service number's argument count and copied the
 * arguments. STATUS_SUCCESS admits the call to the genuine service. */
static NTSTATUS desktop_policy(GUEST *guest, ULONG service, const ULONG64 *args, ULONG count)
{
    NTSTATUS status = desktop_policy_checked(guest, service, args, count);
#if RBT_NT_SPLIT_TRACE
    policy_trace(service, status);
#endif
    return status;
}
