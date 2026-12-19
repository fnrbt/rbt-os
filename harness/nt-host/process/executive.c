/* Direct Win64 bindings in the instance, never RBT syscall translations.
 * No drive, keyboard or registry provider is delegated to this process. */
#define CHECK(x) do { if (!(x)) grant_fail(#x); } while (0)
PFN_COUNT MmNumberOfPhysicalPages = MaxPfn;
PVOID MmHighestUserAddress = (PVOID)0x803fffffffULL;
KAFFINITY KeActiveProcessors = 1;
CCHAR KeNumberProcessors = 1;
ULONG KeMaximumIncrement = 5000; /* 500 us RBT slice, in 100 ns units */
KGUARDED_MUTEX ObpDeviceMapLock;
PDEVICE_MAP ObSystemDeviceMap;
static DEVICE_MAP map;
static unsigned lookups;

/* Only the uncontended path exists with one resident thread per image. */
VOID FASTCALL KiAcquireGuardedMutex(PKGUARDED_MUTEX mutex) { grant_fail("unexpected contention"); }
VOID FASTCALL KeSignalGateBoostPriority(PKGATE gate) { grant_fail("unexpected waiter"); }
VOID NTAPI KiCheckForKernelApcDelivery(VOID) { grant_fail("unexpected pending APC"); }

void launch_process(PEPROCESS process, PETHREAD thread, void *heap, unsigned bytes, unsigned identity)
{
    CHECK(PsGetCurrentProcess() == process && KeGetCurrentThread() == &thread->Tcb);
    process->UniqueProcessId = ULongToHandle(identity);
    thread->Cid.UniqueProcess = process->UniqueProcessId;
    thread->Cid.UniqueThread = ULongToHandle(identity + 16);
    thread->ThreadsProcess = process;
    InitializeListHead(&thread->Tcb.ApcState.ApcListHead[KernelMode]);
    InitializeListHead(&thread->Tcb.ApcState.ApcListHead[UserMode]);
    KeInitializeGuardedMutex(&ObpDeviceMapLock);
    process->DeviceMap = &map;
    map.ReferenceCount = 1;
    start_native(heap, bytes, identity);
}

void enter_user(void) { KeGetCurrentThread()->PreviousMode = UserMode; }

NTSTATUS NTAPI HostNtQueryInformationProcess(HANDLE handle, PROCESSINFOCLASS kind,
                                              PVOID data, ULONG size, PULONG returned)
{
    if (handle != NtCurrentProcess()) return STATUS_INVALID_HANDLE;
    if (kind != ProcessDeviceMap) return STATUS_INVALID_INFO_CLASS;
    if (size != RTL_FIELD_SIZE(PROCESS_DEVICEMAP_INFORMATION, Query)) return STATUS_INFO_LENGTH_MISMATCH;
    PEPROCESS process = PsGetCurrentProcess();
    NTSTATUS status = ObQueryDeviceMapInformation(process, data, 0);
    if (NT_SUCCESS(status)) {
        if (returned) *returned = size;
        CHECK(process->NumberOfPrivatePages >= 2 && !lookups);
        lookups |= 1;
        /* Keep both instances alive with populated heaps; check that the
         * suspended process resumes on the same thread and page set. */
        ULONG_PTR pid = (ULONG_PTR)process->UniqueProcessId;
        SIZE_T pages = process->NumberOfPrivatePages;
        rendezvous();
        CHECK(PsGetCurrentProcess() == process && (ULONG_PTR)process->UniqueProcessId == pid);
        CHECK(process->NumberOfPrivatePages == pages && ((PETHREAD)KeGetCurrentThread())->Cid.UniqueProcess == process->UniqueProcessId);
    }
    return status;
}

static NTSTATUS missing(POBJECT_ATTRIBUTES attributes, unsigned op)
{
    if (!attributes || attributes->Length != sizeof(*attributes)) return STATUS_INVALID_PARAMETER;
    if (attributes->RootDirectory) return STATUS_INVALID_HANDLE;
    PUNICODE_STRING path = attributes->ObjectName;
    if (!path || path->Length < sizeof(WCHAR) || path->Length > path->MaximumLength ||
        !path->Buffer || path->Buffer[0] != L'\\') return STATUS_OBJECT_PATH_SYNTAX_BAD;
    lookups |= op;
    return STATUS_OBJECT_PATH_NOT_FOUND;
}

NTSTATUS NTAPI HostNtOpenKey(PHANDLE handle, ACCESS_MASK access, POBJECT_ATTRIBUTES attributes)
{
    return missing(attributes, 2);
}
NTSTATUS NTAPI HostNtOpenFile(PHANDLE handle, ACCESS_MASK access, POBJECT_ATTRIBUTES attributes,
                             PIO_STATUS_BLOCK io, ULONG share, ULONG options)
{
    return missing(attributes, 4);
}

void HostNtUnsupported(unsigned offset)
{
    report(offset & 0xffffff);
    grant_fail("unbound native service");
}

NTSTATUS NTAPI HostNtTerminateProcess(HANDLE process, NTSTATUS status)
{
    if (process != NtCurrentProcess()) return STATUS_INVALID_HANDLE;
    if (status != STATUS_SUCCESS) report(status & 0xffffff);
    CHECK(status == STATUS_SUCCESS && lookups == 7);
    PEPROCESS current = PsGetCurrentProcess();
    unsigned identity = HandleToULong(current->UniqueProcessId);
    CHECK(current->NumberOfPrivatePages == KeGetCurrentPrcb()->MmDemandZeroCount);
    current->ExitStatus = status;
    report(0x100000 | (lookups << 8) | (unsigned)current->NumberOfPrivatePages);
    finish(identity);
    __asm__ volatile("syscall; ud2" : : "a"(0x62ULL), "D"((ULONG64)status) : "rcx", "r11", "memory");
    __builtin_unreachable();
}
