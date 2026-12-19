#include "user_exports.h"

void enter_user(void);
NTSTATUS NTAPI HostNtTerminateProcess(HANDLE process, NTSTATUS status);

typedef VOID (NTAPI *VoidRoutine)(VOID);
typedef NTSTATUS (NTAPI *InitializeCriticalSection)(PRTL_CRITICAL_SECTION);
typedef VOID (NTAPI *NativeEntry)(PPEB);

#define USER_TEB_ADDRESS 0x8000030000ULL
#define USER_STACK_BASE 0x803ff01000ULL
#define USER_STACK_LIMIT (USER_STACK_BASE - 16 * PAGE_SIZE)
#define IMAGE_PATH L"\\SystemRoot\\System32\\autochk.exe"
#define COMMAND_LINE L"autochk.exe *"

/* The normalized strings live inside their parameter block. The empty
 * environment is a distinct, double-NUL-terminated block. */
static struct ProcessBlock {
    RTL_USER_PROCESS_PARAMETERS params;
    WCHAR image_path[RTL_NUMBER_OF(IMAGE_PATH)];
    WCHAR command_line[RTL_NUMBER_OF(COMMAND_LINE)];
} process = {
    .params = {
        .MaximumLength = sizeof(struct ProcessBlock),
        .Length = sizeof(struct ProcessBlock),
        .Flags = RTL_USER_PROCESS_PARAMETERS_NORMALIZED,
        .ImagePathName = RTL_CONSTANT_STRING(process.image_path),
        .CommandLine = RTL_CONSTANT_STRING(process.command_line),
    },
    .image_path = IMAGE_PATH,
    .command_line = COMMAND_LINE,
};
static WCHAR environment[2];
static PVOID process_heaps[1];
static RTL_CRITICAL_SECTION peb_lock;
static PEB peb;
static PEB_LDR_DATA loader;
static LDR_DATA_TABLE_ENTRY image, ntdll;
static SIZE_T heap_capacity;

C_ASSERT(sizeof(TEB) <= 8192);

static const IMAGE_NT_HEADERS64 *image_headers(ULONG_PTR base)
{
    return (const IMAGE_NT_HEADERS64 *)(base + ((const IMAGE_DOS_HEADER *)base)->e_lfanew);
}

static void record_image(PLDR_DATA_TABLE_ENTRY entry, ULONG_PTR base,
                         const IMAGE_NT_HEADERS64 *headers, ULONG flags)
{
    ULONG rva = headers->OptionalHeader.AddressOfEntryPoint;
    entry->DllBase = (PVOID)base;
    entry->EntryPoint = rva ? (PVOID)(base + rva) : NULL;
    entry->SizeOfImage = headers->OptionalHeader.SizeOfImage;
    entry->TimeDateStamp = headers->FileHeader.TimeDateStamp;
    entry->Flags = flags;
    entry->LoadCount = (USHORT)-1;
    InsertTailList(&loader.InLoadOrderModuleList, &entry->InLoadOrderLinks);
    InsertTailList(&loader.InMemoryOrderModuleList, &entry->InMemoryOrderLinks);
}

static void initialize_peb(SIZE_T bytes)
{
    const IMAGE_NT_HEADERS64 *headers = image_headers(USER_IMAGE);

    loader.Length = sizeof(loader);
    InitializeListHead(&loader.InLoadOrderModuleList);
    InitializeListHead(&loader.InMemoryOrderModuleList);
    InitializeListHead(&loader.InInitializationOrderModuleList);
    image.FullDllName = process.params.ImagePathName;
    image.BaseDllName = (UNICODE_STRING)RTL_CONSTANT_STRING(L"autochk.exe");
    ntdll.FullDllName = (UNICODE_STRING)RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\ntdll.dll");
    ntdll.BaseDllName = (UNICODE_STRING)RTL_CONSTANT_STRING(L"ntdll.dll");
    record_image(&image, USER_IMAGE, headers, LDRP_ENTRY_PROCESSED);
    record_image(&ntdll, USER_NTDLL, image_headers(USER_NTDLL), LDRP_IMAGE_DLL | LDRP_ENTRY_PROCESSED);
    InsertTailList(&loader.InInitializationOrderModuleList, &ntdll.InInitializationOrderLinks);
    loader.Initialized = TRUE;

    process.params.Environment = environment;
    process.params.EnvironmentSize = sizeof(environment);
    peb.ImageBaseAddress = image.DllBase;
    peb.Ldr = &loader;
    peb.ProcessParameters = &process.params;
    peb.FastPebLock = &peb_lock;
    peb.LoaderLock = (PRTL_CRITICAL_SECTION)USER_LdrpLoaderLock;
    peb.AnsiCodePageData = (PVOID)USER_NLS_ANSI;
    peb.OemCodePageData = (PVOID)USER_NLS_OEM;
    peb.UnicodeCaseTableData = (PVOID)USER_NLS_CASE;
    peb.NumberOfProcessors = 1;
    peb.ImageProcessAffinityMask = 1;
    peb.HeapSegmentReserve = bytes;
    peb.HeapSegmentCommit = PAGE_SIZE;
    peb.HeapDeCommitFreeBlockThreshold = PAGE_SIZE;
    peb.HeapDeCommitTotalFreeThreshold = 64 * 1024;
    peb.ProcessHeaps = process_heaps;
    peb.MaximumNumberOfHeaps = RTL_NUMBER_OF(process_heaps);
    peb.OSMajorVersion = VER_PRODUCTMAJORVERSION;
    peb.OSMinorVersion = VER_PRODUCTMINORVERSION;
    peb.OSBuildNumber = VER_PRODUCTBUILD;
    peb.OSPlatformId = VER_PLATFORM_WIN32_NT;
    peb.ImageSubsystem = headers->OptionalHeader.Subsystem;
    peb.ImageSubsystemMajorVersion = headers->OptionalHeader.MajorSubsystemVersion;
    peb.ImageSubsystemMinorVersion = headers->OptionalHeader.MinorSubsystemVersion;
}

static void initialize_teb(PTEB teb, unsigned identity)
{
    RtlZeroMemory(teb, sizeof(*teb));
    teb->NtTib.Self = &teb->NtTib;
    teb->NtTib.Version = 30 << 8;
    teb->NtTib.StackBase = (PVOID)USER_STACK_BASE;
    teb->NtTib.StackLimit = (PVOID)USER_STACK_LIMIT;
    teb->DeallocationStack = teb->NtTib.StackLimit;
    teb->ClientId.UniqueProcess = ULongToHandle(identity);
    teb->ClientId.UniqueThread = ULongToHandle(identity + 16);
    teb->RealClientId = teb->ClientId;
    teb->ProcessEnvironmentBlock = &peb;
    teb->CurrentLocale = 0x0409;
    teb->StaticUnicodeString.Buffer = teb->StaticUnicodeBuffer;
    teb->StaticUnicodeString.MaximumLength = sizeof(teb->StaticUnicodeBuffer);
}

static NTSTATUS NTAPI commit_heap(PVOID base, PVOID *address, PSIZE_T size)
{
    SIZE_T offset = (ULONG_PTR)*address - (ULONG_PTR)base;

    /* The hosted aperture is already committed and faults in on first use.
     * Expose only the donor's span; do not allocate another segment. */
    if (offset > heap_capacity || *size > heap_capacity - offset)
        return STATUS_NO_MEMORY;
    return STATUS_SUCCESS;
}

static DECLSPEC_NORETURN void startup_failed(NTSTATUS status)
{
    HostNtTerminateProcess(NtCurrentProcess(), status);
    __builtin_trap();
}

void start_native(void *heap, unsigned bytes, unsigned identity)
{
    NLSTABLEINFO nls;
    RTL_HEAP_PARAMETERS parameters = {
        .Length = sizeof(parameters),
        .MaximumAllocationSize = bytes,
        .InitialCommit = PAGE_SIZE,
        .InitialReserve = bytes,
        .CommitRoutine = commit_heap,
    };
    InitializeCriticalSection initialize_lock = (InitializeCriticalSection)USER_RtlInitializeCriticalSection;
    NTSTATUS status;

    initialize_peb(bytes);
    heap_capacity = bytes;
    enter_user();
    initialize_teb((PTEB)USER_TEB_ADDRESS, identity);

    ((__typeof__(&RtlInitNlsTables))USER_RtlInitNlsTables)(
        peb.AnsiCodePageData, peb.OemCodePageData, peb.UnicodeCaseTableData, &nls);
    ((__typeof__(&RtlResetRtlTranslations))USER_RtlResetRtlTranslations)(&nls);
    ((VoidRoutine)USER_RtlpInitDeferredCriticalSection)();
    status = initialize_lock(peb.LoaderLock);
    if (!NT_SUCCESS(status)) startup_failed(status);
    status = initialize_lock(peb.FastPebLock);
    if (!NT_SUCCESS(status)) startup_failed(status);

    ((VoidRoutine)USER_RtlInitializeHeapManager)();
    peb.ProcessHeap = ((__typeof__(&RtlCreateHeap))USER_RtlCreateHeap)(
        HEAP_NO_SERIALIZE, heap, bytes, PAGE_SIZE, NULL, &parameters);
    if (!peb.ProcessHeap) startup_failed(STATUS_NO_MEMORY);

    ((NativeEntry)USER_ENTRY)(&peb);
    startup_failed(STATUS_UNSUCCESSFUL);
}
