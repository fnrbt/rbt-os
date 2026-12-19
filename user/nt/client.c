#include "native.h"

enum {
    Producer, Consumer, DeniedCreate, InvalidPointer, WaitTimeout = 5,
    PrivateMemory, WriteProtected, ReadReleased, NativeDispatcher = 9,
    SessionWriter, SessionReader
};
enum {
    BadRole = 10, BadPrivateData, CreateGoFailed, CreateDoneFailed, WaitGoFailed,
    CreateSectionFailed, MapFailed, SignalDoneFailed, WaitDoneFailed, BadSharedData,
    UnmapFailed, CloseSectionFailed, CloseDoneFailed, CloseGoFailed, ExpectedDenial,
    ExpectedFault, BadEnvironment, ExpectedTimeout, BadProcessInfo, AllocateFailed,
    ProtectFailed, BadPrivateMemory, ReleaseFailed, TerminateReturned,
    BadUnicodeString, BadUnicodeComparison, BadZeroMemory, OpenEventFailed, DuplicateFailed,
    QueryObjectFailed, BadEventRights, BadEventState, CreateMutantFailed, BadMutantState,
    CreateSemaphoreFailed, BadSemaphoreState, BadWaitAny, BadWaitAll, BadWaitArguments,
    BadDispatcherClose, BadDelay, BadBitmap
};

extern const struct IMAGE_DOS_HEADER __ImageBase;

static int valid_environment(void)
{
    const uintptr_t *teb, *peb;
    __asm__("movq %%gs:0x30, %0\n\tmovq %%gs:0x60, %1" : "=r"(teb), "=r"(peb));
    return teb && peb && teb[0x30 / sizeof(*teb)] == (uintptr_t)teb &&
        peb[0x10 / sizeof(*peb)] == (uintptr_t)&__ImageBase;
}

static NTSTATUS create_event(HANDLE *event, WCHAR *name, USHORT size, ACCESS_MASK access)
{
    UNICODE_STRING string = { size - sizeof(WCHAR), size, name };
    OBJECT_ATTRIBUTES attributes = { sizeof(attributes), NULL, &string, OBJ_OPENIF, NULL, NULL };
    return NtCreateEvent(event, access, &attributes, NotificationEvent, 0);
}

static int handoff(unsigned role)
{
    enum { SharedSize = 4096, Payload = 0x12345678 };
    static volatile uint32_t private_data = UINT32_C(0xA5A5A5A5);
    const uint32_t initial = UINT32_C(0xA5A5A5A5);
    if (private_data != initial)
        return BadPrivateData;

    int result = 0;
    HANDLE go = NULL, done = NULL, section = NULL;
    void *base = NULL;
    LARGE_INTEGER maximum = { .QuadPart = SharedSize };
    SIZE_T size = 0;

    if (!NT_SUCCESS(create_event(&go, L"Go", sizeof(L"Go"), SYNCHRONIZE))) {
        result = CreateGoFailed;
        goto cleanup;
    }
    // Open Done before waiting on Go so the producer's close cannot discard the signal.
    ACCESS_MASK done_access = role == Producer ? EVENT_MODIFY_STATE : SYNCHRONIZE;
    if (!NT_SUCCESS(create_event(&done, L"Done", sizeof(L"Done"), done_access))) {
        result = CreateDoneFailed;
        goto cleanup;
    }
    if (NtWaitForSingleObject(go, 0, NULL) != STATUS_SUCCESS) {
        result = WaitGoFailed;
        goto cleanup;
    }
    if (!NT_SUCCESS(NtCreateSection(&section, SECTION_MAP_READ | SECTION_MAP_WRITE, NULL,
                                    &maximum, PAGE_READWRITE, SEC_COMMIT, NULL))) {
        result = CreateSectionFailed;
        goto cleanup;
    }
    if (!NT_SUCCESS(NtMapViewOfSection(section, NtCurrentProcess(), &base, 0, 0, NULL,
                                       &size, ViewUnmap, 0, PAGE_READWRITE))) {
        result = MapFailed;
        goto cleanup;
    }

    volatile uint32_t *shared = base;
    if (role == Producer) {
        private_data = Payload;
        *shared = Payload;
        if (!NT_SUCCESS(NtSetEvent(done, NULL)))
            result = SignalDoneFailed;
    } else if (NtWaitForSingleObject(done, 0, NULL) != STATUS_SUCCESS) {
        result = WaitDoneFailed;
    } else if (*shared != Payload) {
        result = BadSharedData;
    } else if (private_data != initial) {
        result = BadPrivateData;
    }

cleanup:
    if (base && !NT_SUCCESS(NtUnmapViewOfSection(NtCurrentProcess(), base)) && !result)
        result = UnmapFailed;
    if (section && !NT_SUCCESS(NtClose(section)) && !result)
        result = CloseSectionFailed;
    if (done && !NT_SUCCESS(NtClose(done)) && !result)
        result = CloseDoneFailed;
    if (go && !NT_SUCCESS(NtClose(go)) && !result)
        result = CloseGoFailed;
    return result;
}

static int private_memory(unsigned role)
{
    enum { PageSize = 4096, Payload = 0x12345678, OtherPayload = 0x23456789 };
    HANDLE process = NtCurrentProcess();
    if (role == PrivateMemory) {
        PROCESS_BASIC_INFORMATION basic;
        ULONG length = 0;
        uintptr_t peb, pid;
        __asm__("movq %%gs:0x60, %0\n\tmovq %%gs:0x40, %1" : "=r"(peb), "=r"(pid));
        if (!NT_SUCCESS(NtQueryInformationProcess(process, ProcessBasicInformation,
                                                &basic, sizeof(basic), &length)) ||
            length != sizeof(basic) || basic.ExitStatus != STATUS_PENDING ||
            (uintptr_t)basic.PebBaseAddress != peb || !pid || basic.UniqueProcessId != pid)
            return BadProcessInfo;
    }

    void *base = NULL;
    SIZE_T size = PageSize + 1;
    if (!NT_SUCCESS(NtAllocateVirtualMemory(process, &base, 0, &size, MEM_RESERVE | MEM_COMMIT,
                                            PAGE_READWRITE)) ||
        !base || size != 2 * PageSize)
        return AllocateFailed;

    volatile uint32_t *first = base;
    volatile uint32_t *second = (volatile uint32_t *)((uintptr_t)base + PageSize);
    if (*first || *second)
        return BadPrivateMemory;
    *first = Payload;
    *second = OtherPayload;

    if (role != ReadReleased) {
        void *range = base;
        SIZE_T span = size;
        ULONG old_protection = 0;
        if (!NT_SUCCESS(NtProtectVirtualMemory(process, &range, &span, PAGE_READONLY,
                                               &old_protection)) ||
            range != base || span != size || old_protection != PAGE_READWRITE)
            return ProtectFailed;
        if (*first != Payload || *second != OtherPayload)
            return BadPrivateMemory;
        if (role == WriteProtected) {
            *second = Payload;
            return ExpectedFault;
        }

        if (!NT_SUCCESS(NtProtectVirtualMemory(process, &range, &span, PAGE_READWRITE,
                                               &old_protection)) ||
            range != base || span != size || old_protection != PAGE_READONLY)
            return ProtectFailed;
        *second = Payload;
        if (*second != Payload)
            return BadPrivateMemory;
    }

    size = 0;
    if (!NT_SUCCESS(NtFreeVirtualMemory(process, &base, &size, MEM_RELEASE)))
        return ReleaseFailed;
    if (role == ReadReleased) {
        (void)*second;
        return ExpectedFault;
    }

    NtTerminateProcess(process, STATUS_SUCCESS);
    return TerminateReturned;
}

static int runtime_helpers(void)
{
    // Exercise the linked ReactOS implementation across a word boundary,
    // including wraparound search and padding outside the declared bitmap.
    ULONG words[4] = {0, 0, 0, 0x31323334};
    RTL_BITMAP bitmap;
    RtlInitializeBitMap(&bitmap, words, 70);
    RtlSetAllBits(&bitmap);
    RtlClearBits(&bitmap, 31, 35);
    if (words[0] != 0x7fffffff || words[1] != 0 || words[2] != 0xfffffffc ||
        RtlFindSetBits(&bitmap, 5, 67) != 0) return BadBitmap;
    RtlClearAllBits(&bitmap);
    RtlSetBits(&bitmap, 29, 7);
    if (RtlFindSetBits(&bitmap, 7, 0) != 29 || RtlFindSetBits(&bitmap, 8, 0) != 0xffffffff ||
        words[3] != 0x31323334) return BadBitmap;

    UNICODE_STRING empty, a, b;
    const WCHAR *source = L"aB";
    RtlInitUnicodeString(&empty, NULL);
    RtlInitUnicodeString(&a, source);
    RtlInitUnicodeString(&b, L"AB");
    if (empty.Length || empty.MaximumLength || empty.Buffer ||
        a.Length != sizeof(L"aB") - sizeof(WCHAR) || a.MaximumLength != sizeof(L"aB") ||
        a.Buffer != source)
        return BadUnicodeString;
    if (RtlCompareUnicodeString(&a, &b, 1) != 0 || RtlCompareUnicodeString(&a, &b, 0) <= 0 ||
        RtlCompareUnicodeString(&empty, &a, 0) >= 0)
        return BadUnicodeComparison;

    // The lengths, not embedded terminators, bound the ordinal comparison.
    UNICODE_STRING low = { 3 * sizeof(WCHAR), sizeof(L"A\0\u00c4"), L"A\0\u00c4" };
    UNICODE_STRING high = { 3 * sizeof(WCHAR), sizeof(L"a\0\u00e4"), L"a\0\u00e4" };
    if (RtlCompareUnicodeString(&low, &high, 1) >= 0)
        return BadUnicodeComparison;

    unsigned char data[] = { 1, 2, 3, 4, 5 };
    RtlZeroMemory(data + 1, sizeof(data) - 2);
    return data[0] == 1 && !data[1] && !data[2] && !data[3] && data[4] == 5 ? 0 : BadZeroMemory;
}

static int native_events(void)
{
    HANDLE process = NtCurrentProcess(), event, opened, duplicate, escalated = NULL;
    ACCESS_MASK rights = SYNCHRONIZE | EVENT_MODIFY_STATE;
    LARGE_INTEGER poll = { .QuadPart = 0 };
    UNICODE_STRING name;
    RtlInitUnicodeString(&name, L"Native9");
    OBJECT_ATTRIBUTES attributes = { sizeof(attributes), NULL, &name, 0, NULL, NULL };
    if (NtCreateEvent(&event, rights, &attributes, NotificationEvent, 0) != STATUS_SUCCESS)
        return CreateGoFailed;
    if (NtOpenEvent(&opened, EVENT_MODIFY_STATE, &attributes) != STATUS_SUCCESS)
        return OpenEventFailed;
    if (NtDuplicateObject(process, event, process, &duplicate, SYNCHRONIZE, 0, 0) != STATUS_SUCCESS ||
        duplicate == event)
        return DuplicateFailed;

    OBJECT_BASIC_INFORMATION info;
    ULONG length = 0;
    if (NtQueryObject(event, ObjectBasicInformation, &info, sizeof(info) - 1, &length)
            != STATUS_INFO_LENGTH_MISMATCH || length != sizeof(info))
        return QueryObjectFailed;
    if (NtQueryObject(event, ObjectBasicInformation, &info, sizeof(info), NULL) != STATUS_SUCCESS ||
        info.GrantedAccess != rights ||
        NtQueryObject(duplicate, ObjectBasicInformation, &info, sizeof(info), NULL) != STATUS_SUCCESS ||
        info.GrantedAccess != SYNCHRONIZE)
        return QueryObjectFailed;

    if (NtDuplicateObject(process, duplicate, process, &escalated, rights, 0, 0) != STATUS_ACCESS_DENIED ||
        escalated || NtSetEvent(duplicate, NULL) != STATUS_ACCESS_DENIED ||
        NtClearEvent(duplicate) != STATUS_ACCESS_DENIED ||
        NtWaitForSingleObject(opened, 0, &poll) != STATUS_ACCESS_DENIED)
        return BadEventRights;
    HANDLE targets[] = { duplicate };
    if (NtWaitForMultipleObjects(1, targets, WaitAny, 0, &poll) != STATUS_OBJECT_TYPE_MISMATCH)
        return BadWaitArguments;

    // Both restricted handles remain usable after closing the original.
    if (NtClose(event) != STATUS_SUCCESS)
        return CloseGoFailed;
    if (NtWaitForSingleObject(duplicate, 0, &poll) != STATUS_TIMEOUT ||
        NtSetEvent(opened, NULL) != STATUS_SUCCESS ||
        NtWaitForSingleObject(duplicate, 0, &poll) != STATUS_SUCCESS ||
        NtResetEvent(opened, NULL) != STATUS_SUCCESS ||
        NtWaitForSingleObject(duplicate, 0, &poll) != STATUS_TIMEOUT ||
        NtSetEvent(opened, NULL) != STATUS_SUCCESS ||
        NtWaitForSingleObject(duplicate, 0, &poll) != STATUS_SUCCESS ||
        NtClearEvent(opened) != STATUS_SUCCESS ||
        NtWaitForSingleObject(duplicate, 0, &poll) != STATUS_TIMEOUT)
        return BadEventState;
    if (NtClose(opened) != STATUS_SUCCESS || NtClose(duplicate) != STATUS_SUCCESS)
        return CloseGoFailed;
    return 0;
}

static int native_dispatcher(void)
{
    HANDLE mutant, ready, empty;
    LARGE_INTEGER poll = { .QuadPart = 0 }, short_wait = { .QuadPart = -10000 };
    LONG previous = 123;
    // Ownership, not MUTANT_QUERY_STATE, authorizes release.
    if (NtCreateMutant(&mutant, SYNCHRONIZE, NULL, 1) != STATUS_SUCCESS)
        return CreateMutantFailed;
    if (NtWaitForSingleObject(mutant, 0, &poll) != STATUS_SUCCESS ||
        NtReleaseMutant(mutant, &previous) != STATUS_SUCCESS || previous != -1 ||
        NtReleaseMutant(mutant, &previous) != STATUS_SUCCESS || previous != 0 ||
        NtReleaseMutant(mutant, NULL) != STATUS_MUTANT_NOT_OWNED)
        return BadMutantState;

    if (NtCreateSemaphore(&ready, SYNCHRONIZE | SEMAPHORE_MODIFY_STATE, NULL, 1, 2) != STATUS_SUCCESS ||
        NtCreateSemaphore(&empty, SYNCHRONIZE, NULL, 0, 1) != STATUS_SUCCESS)
        return CreateSemaphoreFailed;
    previous = 123;
    if (NtReleaseSemaphore(empty, 1, NULL) != STATUS_ACCESS_DENIED ||
        NtReleaseSemaphore(ready, 2, &previous) != STATUS_SEMAPHORE_LIMIT_EXCEEDED || previous != 123 ||
        NtReleaseSemaphore(ready, 1, &previous) != STATUS_SUCCESS || previous != 1)
        return BadSemaphoreState;

    HANDLE any[] = { empty, ready };
    if (NtWaitForMultipleObjects(2, any, WaitAny, 0, &poll) != STATUS_SUCCESS + 1 ||
        NtWaitForSingleObject(ready, 0, NULL) != STATUS_SUCCESS ||
        NtWaitForSingleObject(ready, 0, &poll) != STATUS_TIMEOUT ||
        NtWaitForMultipleObjects(2, any, WaitAny, 0, &poll) != STATUS_TIMEOUT)
        return BadWaitAny;

    HANDLE all[] = { mutant, ready };
    if (NtWaitForMultipleObjects(2, all, WaitAll, 0, &short_wait) != STATUS_TIMEOUT ||
        NtReleaseMutant(mutant, NULL) != STATUS_MUTANT_NOT_OWNED ||
        NtReleaseSemaphore(ready, 1, &previous) != STATUS_SUCCESS || previous != 0 ||
        NtWaitForMultipleObjects(2, all, WaitAll, 0, &poll) != STATUS_SUCCESS ||
        NtWaitForSingleObject(ready, 0, &poll) != STATUS_TIMEOUT ||
        NtReleaseMutant(mutant, &previous) != STATUS_SUCCESS || previous != 0)
        return BadWaitAll;

    HANDLE aliases[] = { ready, ready };
    if (NtWaitForMultipleObjects(2, aliases, WaitAll, 0, &poll) != STATUS_INVALID_PARAMETER_MIX ||
        NtWaitForMultipleObjects(0, any, WaitAny, 0, &poll) != STATUS_INVALID_PARAMETER_1 ||
        NtWaitForMultipleObjects(2, any, WaitAny, 1, &poll) != STATUS_INVALID_PARAMETER ||
        NtWaitForMultipleObjects(2, any, WaitAny, 0, NULL) != STATUS_INVALID_PARAMETER)
        return BadWaitArguments;

    HANDLE fresh;
    if (NtClose(empty) != STATUS_SUCCESS ||
        NtCreateSemaphore(&fresh, SYNCHRONIZE, NULL, 1, 1) != STATUS_SUCCESS ||
        fresh == empty || NtWaitForSingleObject(empty, 0, &poll) != STATUS_INVALID_HANDLE ||
        NtClose(fresh) != STATUS_SUCCESS || NtClose(ready) != STATUS_SUCCESS ||
        NtClose(mutant) != STATUS_SUCCESS)
        return BadDispatcherClose;

    LARGE_INTEGER absolute = { .QuadPart = 1 };
    if (NtDelayExecution(0, &poll) != STATUS_SUCCESS ||
        NtDelayExecution(0, &short_wait) != STATUS_SUCCESS ||
        NtDelayExecution(0, &absolute) != STATUS_INVALID_PARAMETER ||
        NtDelayExecution(1, &short_wait) != STATUS_INVALID_PARAMETER)
        return BadDelay;
    return 0;
}

int HiveProbe(void);

int NTAPI ClientMain(unsigned role)
{
    if (!valid_environment())
        return BadEnvironment;
    switch (role) {
    case Producer:
    case Consumer:
        return handoff(role);
    case DeniedCreate: {
        HANDLE event = NULL;
        NTSTATUS status = create_event(&event, L"Denied", sizeof(L"Denied"), SYNCHRONIZE);
        if (event)
            NtClose(event);
        return status == STATUS_ACCESS_DENIED ? 0 : ExpectedDenial;
    }
    case InvalidPointer: {
        HANDLE event = NULL;
        OBJECT_ATTRIBUTES *inaccessible = (OBJECT_ATTRIBUTES *)(uintptr_t)1;
        NtCreateEvent(&event, SYNCHRONIZE, inaccessible, NotificationEvent, 0);
        return ExpectedFault;
    }
    case SessionWriter:
    case SessionReader: {
        // Leave both handles open: peer retirement must drop the final reference.
        HANDLE go = NULL, done = NULL;
        if (!NT_SUCCESS(create_event(&go, L"Go", sizeof(L"Go"), SYNCHRONIZE)))
            return CreateGoFailed;
        if (NtWaitForSingleObject(go, 0, NULL) != STATUS_SUCCESS)
            return WaitGoFailed;
        NTSTATUS status = create_event(&done, L"Done", sizeof(L"Done"), EVENT_MODIFY_STATE);
        if (role == SessionReader)
            return status == STATUS_ACCESS_DENIED && !done ? 0 : ExpectedDenial;
        if (!NT_SUCCESS(status))
            return CreateDoneFailed;
        return NtSetEvent(done, NULL) == STATUS_SUCCESS ? 0 : SignalDoneFailed;
    }
    case WaitTimeout: {
        HANDLE event = NULL;
        if (!NT_SUCCESS(create_event(&event, L"Go", sizeof(L"Go"), SYNCHRONIZE)))
            return CreateGoFailed;
        NTSTATUS status = NtWaitForSingleObject(event, 0, NULL);
        NTSTATUS closed = NtClose(event);
        if (status != STATUS_TIMEOUT)
            return ExpectedTimeout;
        return NT_SUCCESS(closed) ? 0 : CloseGoFailed;
    }
    case PrivateMemory:
    case WriteProtected:
    case ReadReleased:
        return private_memory(role);
    case NativeDispatcher: {
        int result = runtime_helpers();
        if (!result)
            result = HiveProbe();
        if (!result)
            result = native_events();
        return result ? result : native_dispatcher();
    }
    default:
        return BadRole;
    }
}
