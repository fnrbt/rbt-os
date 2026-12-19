#include "native.h"

enum {
    CreateEvent = 1, OpenEvent, SetEvent, ResetEvent, PollEvent, Close, WaitEvent, ReferenceSection,
    DuplicateEvent = 9, QueryEvent, CreateMutant, ReleaseMutant, CreateSemaphore, ReleaseSemaphore,
    WaitMultiple, DelayExecution,
    Manual = 1, Signaled = 2, OpenIf = 4,
    WaitLimit = 8, MillisecondLimit = 1000, TicksPerMillisecond = 10000,
    RecordLimit = 64, SectionSize = 4096,
    SectionRights = SECTION_MAP_READ | SECTION_MAP_WRITE,
    VmAllocate = 1, VmProtect, VmRelease, PageSize = 4096
};

typedef struct {
    uint8_t op;
    uint8_t flags;
    uint16_t name_bytes;
    uint32_t handle;
    uint32_t argument;
} RecordHeader;

_Static_assert(sizeof(WCHAR) == 2 && sizeof(NTSTATUS) == 4, "Win64 native ABI");
_Static_assert(sizeof(RecordHeader) == 12 && offsetof(RecordHeader, handle) == 4 &&
    offsetof(RecordHeader, argument) == 8, "NT record wire ABI");
_Static_assert(sizeof(OBJECT_BASIC_INFORMATION) == 56, "Win64 object information ABI");
_Static_assert(sizeof(PROCESS_BASIC_INFORMATION) == 48 &&
    offsetof(PROCESS_BASIC_INFORMATION, UniqueProcessId) == 32, "Win64 process information ABI");

#define Exchange ((volatile RecordHeader *)(uintptr_t)UINT64_C(0x8000030000))
#define PrivateBase UINT64_C(0x8000100000)
#define PageMask ((SIZE_T)PageSize - 1)

uint64_t NtRecordCall(uint32_t length);
uintptr_t NtMapCall(uint32_t handle, uint32_t rights);
NTSTATUS NtUnmapCall(void *address);
uint64_t NtVmCall(uint32_t op, uintptr_t address, SIZE_T bytes, ULONG protection);
NTSTATUS NtExitCall(uint32_t code);

static uint64_t record(uint8_t op, uint8_t flags, uint32_t handle, uint32_t argument,
                       uint16_t name_bytes, uint32_t extra_bytes)
{
    Exchange->op = op;
    Exchange->flags = flags;
    Exchange->name_bytes = name_bytes;
    Exchange->handle = handle;
    Exchange->argument = argument;
    return NtRecordCall(sizeof(*Exchange) + name_bytes + extra_bytes);
}

static NTSTATUS reply_status(uint64_t reply)
{
    return (NTSTATUS)(uint32_t)reply;
}

static uint32_t reply_output(uint64_t reply)
{
    return (uint32_t)(reply >> 32);
}

static NTSTATUS return_handle(uint64_t reply, HANDLE *result)
{
    NTSTATUS status = reply_status(reply);
    if (NT_SUCCESS(status))
        *result = (HANDLE)(uintptr_t)reply_output(reply);
    return status;
}

static int flat_attributes(const OBJECT_ATTRIBUTES *attributes, ULONG allowed)
{
    return attributes && attributes->Length == sizeof(*attributes) && !attributes->RootDirectory &&
        !(attributes->Attributes & ~allowed) && !attributes->SecurityDescriptor &&
        !attributes->SecurityQualityOfService;
}

static NTSTATUS named_event(uint8_t op, uint8_t flags, HANDLE *event, ACCESS_MASK access,
                           const OBJECT_ATTRIBUTES *attributes)
{
    if (!event || !flat_attributes(attributes, op == CreateEvent ? OBJ_OPENIF : 0) ||
        !attributes->ObjectName)
        return STATUS_INVALID_PARAMETER;

    const UNICODE_STRING *name = attributes->ObjectName;
    uint16_t bytes = name->Length;
    if (bytes == 0 || bytes > RecordLimit - sizeof(*Exchange) || bytes % sizeof(WCHAR) ||
        bytes > name->MaximumLength || !name->Buffer)
        return STATUS_INVALID_PARAMETER;

    volatile WCHAR *destination = (volatile WCHAR *)(Exchange + 1);
    for (size_t i = 0; i < bytes / sizeof(WCHAR); ++i) {
        WCHAR code = name->Buffer[i];
        if (!code || code == L'\\')
            return STATUS_INVALID_PARAMETER;
        destination[i] = code;
    }
    if (attributes->Attributes & OBJ_OPENIF)
        flags |= OpenIf;
    return return_handle(record(op, flags, 0, access, bytes, 0), event);
}

static uint64_t handle_request(uint8_t op, HANDLE handle, uint32_t argument)
{
    if ((uintptr_t)handle > UINT32_MAX)
        return (uint32_t)STATUS_INVALID_HANDLE;
    return record(op, 0, (uint32_t)(uintptr_t)handle, argument, 0, 0);
}

static NTSTATUS handle_operation(uint8_t op, HANDLE handle)
{
    return reply_status(handle_request(op, handle, 0));
}

static int anonymous_attributes(const OBJECT_ATTRIBUTES *attributes)
{
    return !attributes || (flat_attributes(attributes, 0) && !attributes->ObjectName);
}

static int relative_milliseconds(const LARGE_INTEGER *timeout, uint32_t *milliseconds)
{
    if (!timeout)
        return 0;
    long long ticks = timeout->QuadPart;
    if (ticks > 0 || ticks < -(long long)MillisecondLimit * TicksPerMillisecond)
        return 0;
    // Round up so sub-millisecond intervals cannot turn into polls.
    *milliseconds = (uint32_t)((-ticks + TicksPerMillisecond - 1) / TicksPerMillisecond);
    return 1;
}

NTSTATUS NTAPI NtCreateEvent(HANDLE *event, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes,
                             EVENT_TYPE type, BOOLEAN initial)
{
    if (type != NotificationEvent && type != SynchronizationEvent)
        return STATUS_INVALID_PARAMETER;
    return named_event(CreateEvent, (type == NotificationEvent ? Manual : 0) | (initial ? Signaled : 0),
        event, access, attributes);
}

NTSTATUS NTAPI NtOpenEvent(HANDLE *event, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes)
{
    return named_event(OpenEvent, 0, event, access, attributes);
}

// The event service does not return the previous signal state.
NTSTATUS NTAPI NtSetEvent(HANDLE event, LONG *previous)
{
    return previous ? STATUS_INVALID_PARAMETER : handle_operation(SetEvent, event);
}

NTSTATUS NTAPI NtResetEvent(HANDLE event, LONG *previous)
{
    return previous ? STATUS_INVALID_PARAMETER : handle_operation(ResetEvent, event);
}

NTSTATUS NTAPI NtClearEvent(HANDLE event)
{
    return NtResetEvent(event, NULL);
}

NTSTATUS NTAPI NtDuplicateObject(HANDLE source_process, HANDLE source, HANDLE target_process,
    HANDLE *target, ACCESS_MASK access, ULONG attributes, ULONG options)
{
    if (source_process != NtCurrentProcess() || target_process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (!target || attributes || options)
        return STATUS_INVALID_PARAMETER;
    return return_handle(handle_request(DuplicateEvent, source, access), target);
}

NTSTATUS NTAPI NtQueryObject(HANDLE handle, OBJECT_INFORMATION_CLASS info_class, void *information,
    ULONG length, ULONG *return_length)
{
    if (info_class != ObjectBasicInformation)
        return STATUS_INVALID_INFO_CLASS;
    if (return_length)
        *return_length = sizeof(OBJECT_BASIC_INFORMATION);
    if (length < sizeof(OBJECT_BASIC_INFORMATION))
        return STATUS_INFO_LENGTH_MISMATCH;
    if (!information)
        return STATUS_INVALID_PARAMETER;

    uint64_t reply = handle_request(QueryEvent, handle, 0);
    NTSTATUS status = reply_status(reply);
    if (NT_SUCCESS(status)) {
        OBJECT_BASIC_INFORMATION *basic = information;
        // The event service reports only the rights of this handle.
        RtlZeroMemory(basic, sizeof(*basic));
        basic->GrantedAccess = reply_output(reply);
    }
    return status;
}

NTSTATUS NTAPI NtCreateMutant(HANDLE *mutant, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes,
    BOOLEAN initial_owner)
{
    if (!mutant || !anonymous_attributes(attributes))
        return STATUS_INVALID_PARAMETER;
    return return_handle(record(CreateMutant, initial_owner != 0, 0, access, 0, 0), mutant);
}

static NTSTATUS release(uint8_t op, HANDLE handle, uint32_t argument, LONG *previous)
{
    uint64_t reply = handle_request(op, handle, argument);
    NTSTATUS status = reply_status(reply);
    if (previous && NT_SUCCESS(status))
        *previous = (LONG)reply_output(reply);
    return status;
}

NTSTATUS NTAPI NtReleaseMutant(HANDLE mutant, LONG *previous)
{
    return release(ReleaseMutant, mutant, 0, previous);
}

NTSTATUS NTAPI NtCreateSemaphore(HANDLE *semaphore, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes,
    LONG initial, LONG limit)
{
    if (!semaphore || !anonymous_attributes(attributes) || initial < 0 || limit <= 0 || initial > limit)
        return STATUS_INVALID_PARAMETER;
    volatile uint32_t *counts = (volatile uint32_t *)(Exchange + 1);
    counts[0] = (uint32_t)initial;
    counts[1] = (uint32_t)limit;
    return return_handle(record(CreateSemaphore, 0, 0, access, 0, 2 * sizeof(*counts)), semaphore);
}

NTSTATUS NTAPI NtReleaseSemaphore(HANDLE semaphore, LONG count, LONG *previous)
{
    if (count <= 0)
        return STATUS_INVALID_PARAMETER;
    return release(ReleaseSemaphore, semaphore, (uint32_t)count, previous);
}

NTSTATUS NTAPI NtWaitForSingleObject(HANDLE handle, BOOLEAN alertable, LARGE_INTEGER *timeout)
{
    if (alertable || (timeout && timeout->QuadPart != 0))
        return STATUS_INVALID_PARAMETER;
    return handle_operation(timeout ? PollEvent : WaitEvent, handle);
}

NTSTATUS NTAPI NtWaitForMultipleObjects(ULONG count, HANDLE handles[], WAIT_TYPE type, BOOLEAN alertable,
    LARGE_INTEGER *timeout)
{
    uint32_t milliseconds;
    if (!count || count > WaitLimit)
        return STATUS_INVALID_PARAMETER_1;
    if (!handles || (type != WaitAll && type != WaitAny) || alertable ||
        !relative_milliseconds(timeout, &milliseconds))
        return STATUS_INVALID_PARAMETER;

    volatile uint32_t *targets = (volatile uint32_t *)(Exchange + 1);
    for (ULONG i = 0; i < count; ++i) {
        uintptr_t token = (uintptr_t)handles[i];
        if (token > UINT32_MAX)
            return STATUS_INVALID_HANDLE;
        targets[i] = (uint32_t)token;
    }
    return reply_status(record(WaitMultiple, (uint8_t)type, count, milliseconds, 0,
        count * sizeof(*targets)));
}

NTSTATUS NTAPI NtDelayExecution(BOOLEAN alertable, LARGE_INTEGER *interval)
{
    uint32_t milliseconds;
    if (alertable || !relative_milliseconds(interval, &milliseconds))
        return STATUS_INVALID_PARAMETER;
    return reply_status(record(DelayExecution, 0, 0, milliseconds, 0, 0));
}

NTSTATUS NTAPI NtCreateSection(HANDLE *section, ACCESS_MASK access, OBJECT_ATTRIBUTES *attributes,
                              LARGE_INTEGER *maximum, ULONG protection, ULONG allocation, HANDLE file)
{
    if (!section || access != SectionRights || !maximum || maximum->QuadPart != SectionSize ||
        protection != PAGE_READWRITE || allocation != SEC_COMMIT || file ||
        !anonymous_attributes(attributes))
        return STATUS_INVALID_PARAMETER;
    return return_handle(record(ReferenceSection, 0, 0, access, 0, 0), section);
}

NTSTATUS NTAPI NtMapViewOfSection(HANDLE section, HANDLE process, void **base, ULONG_PTR zero_bits,
    SIZE_T commit, LARGE_INTEGER *offset, SIZE_T *size, SECTION_INHERIT inherit, ULONG allocation,
    ULONG protection)
{
    if (process != NtCurrentProcess() || (uintptr_t)section > UINT32_MAX)
        return STATUS_INVALID_HANDLE;
    if (!base || *base || !size || (*size && *size != SectionSize) || zero_bits || commit ||
        (offset && offset->QuadPart != 0) || (inherit != ViewShare && inherit != ViewUnmap) ||
        allocation || protection != PAGE_READWRITE)
        return STATUS_INVALID_PARAMETER;

    uintptr_t mapped = NtMapCall((uint32_t)(uintptr_t)section, SectionRights);
    if (!mapped)
        return STATUS_UNSUCCESSFUL;
    *base = (void *)mapped;
    *size = SectionSize;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI NtUnmapViewOfSection(HANDLE process, void *base)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    return NtUnmapCall(base);
}

NTSTATUS NTAPI NtClose(HANDLE handle)
{
    return handle_operation(Close, handle);
}

static SIZE_T page_span(SIZE_T bytes, SIZE_T offset)
{
    if (!bytes || bytes > SIZE_MAX - offset - PageMask)
        return 0;
    return (bytes + offset + PageMask) & ~PageMask;
}

NTSTATUS NTAPI NtAllocateVirtualMemory(HANDLE process, void **base, ULONG_PTR zero_bits,
    SIZE_T *size, ULONG allocation, ULONG protection)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (!base || !size || *base || zero_bits || allocation != (MEM_RESERVE | MEM_COMMIT) ||
        protection != PAGE_READWRITE)
        return STATUS_INVALID_PARAMETER;

    SIZE_T bytes = page_span(*size, 0);
    if (!bytes)
        return STATUS_INVALID_PARAMETER;

    uint64_t reply = NtVmCall(VmAllocate, 0, bytes, protection);
    NTSTATUS status = (NTSTATUS)(uint32_t)reply;
    if (NT_SUCCESS(status)) {
        uintptr_t page = (reply >> 32) - 1;
        *base = (void *)(PrivateBase + page * PageSize);
        *size = bytes;
    }
    return status;
}

NTSTATUS NTAPI NtFreeVirtualMemory(HANDLE process, void **base, SIZE_T *size, ULONG free_type)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (!base || !size || !*base || *size || free_type != MEM_RELEASE)
        return STATUS_INVALID_PARAMETER;

    // The wire protocol releases a whole allocation without reporting its size.
    return (NTSTATUS)(uint32_t)NtVmCall(VmRelease, (uintptr_t)*base, 0, 0);
}

NTSTATUS NTAPI NtProtectVirtualMemory(HANDLE process, void **base, SIZE_T *size,
    ULONG protection, ULONG *old_protection)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (!base || !size || !old_protection || !*base ||
        (protection != PAGE_READONLY && protection != PAGE_READWRITE))
        return STATUS_INVALID_PARAMETER;

    uintptr_t address = (uintptr_t)*base;
    SIZE_T bytes = page_span(*size, address & PageMask);
    if (!bytes)
        return STATUS_INVALID_PARAMETER;

    address &= ~PageMask;
    uint64_t reply = NtVmCall(VmProtect, address, bytes, protection);
    NTSTATUS status = (NTSTATUS)(uint32_t)reply;
    if (NT_SUCCESS(status)) {
        *base = (void *)address;
        *size = bytes;
        *old_protection = (ULONG)(reply >> 32);
    }
    return status;
}

NTSTATUS NTAPI NtQueryInformationProcess(HANDLE process, PROCESSINFOCLASS info_class,
    void *information, ULONG length, ULONG *return_length)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    if (info_class != ProcessBasicInformation)
        return STATUS_INVALID_INFO_CLASS;
    if (return_length)
        *return_length = sizeof(PROCESS_BASIC_INFORMATION);
    if (length < sizeof(PROCESS_BASIC_INFORMATION))
        return STATUS_INFO_LENGTH_MISMATCH;
    if (!information)
        return STATUS_INVALID_PARAMETER;

    PROCESS_BASIC_INFORMATION *basic = information;
    void *peb;
    ULONG_PTR pid;
    __asm__("movq %%gs:0x60, %0\n\tmovq %%gs:0x40, %1" : "=r"(peb), "=r"(pid));
    basic->ExitStatus = STATUS_PENDING;
    basic->PebBaseAddress = peb;
    basic->UniqueProcessId = pid;
    // These values are not present in the native environment.
    basic->AffinityMask = 0;
    basic->BasePriority = 0;
    basic->InheritedFromUniqueProcessId = 0;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI NtTerminateProcess(HANDLE process, NTSTATUS status)
{
    if (process != NtCurrentProcess())
        return STATUS_INVALID_HANDLE;
    return NtExitCall((uint32_t)status);
}
