#ifndef NT_NATIVE_H
#define NT_NATIVE_H

#include <stddef.h>
#include <stdint.h>

// Win64 native API declarations for SDK-free builds.
#ifdef NT_HOST_UNIT_TEST
#define NTAPI
#define NTSYSAPI
typedef int32_t LONG;
typedef uint32_t ULONG;
#else
#define NTAPI __stdcall
#ifdef BUILD_NTDLL
#define NTSYSAPI
#else
#define NTSYSAPI __declspec(dllimport)
#endif
typedef long LONG;
typedef unsigned long ULONG;
#endif

typedef void *HANDLE;
typedef LONG NTSTATUS;
typedef ULONG ACCESS_MASK;
typedef unsigned short USHORT;
typedef unsigned char BOOLEAN;
typedef wchar_t WCHAR;
typedef uintptr_t ULONG_PTR;
typedef size_t SIZE_T;

typedef union {
    struct { ULONG LowPart; LONG HighPart; } u;
    long long QuadPart;
} LARGE_INTEGER;

typedef struct {
    USHORT Length;
    USHORT MaximumLength;
    WCHAR *Buffer;
} UNICODE_STRING;

typedef struct {
    ULONG Length;
    HANDLE RootDirectory;
    UNICODE_STRING *ObjectName;
    ULONG Attributes;
    void *SecurityDescriptor;
    void *SecurityQualityOfService;
} OBJECT_ATTRIBUTES;

typedef enum { NotificationEvent, SynchronizationEvent } EVENT_TYPE;
typedef enum { WaitAll, WaitAny } WAIT_TYPE;
typedef enum { ObjectBasicInformation = 0 } OBJECT_INFORMATION_CLASS;

typedef struct {
    ULONG Attributes;
    ACCESS_MASK GrantedAccess;
    ULONG HandleCount;
    ULONG PointerCount;
    ULONG Reserved[10];
} OBJECT_BASIC_INFORMATION;

typedef enum { ViewShare = 1, ViewUnmap = 2 } SECTION_INHERIT;
typedef enum { ProcessBasicInformation = 0 } PROCESSINFOCLASS;

typedef struct {
    NTSTATUS ExitStatus;
    void *PebBaseAddress;
    ULONG_PTR AffinityMask;
    LONG BasePriority;
    ULONG_PTR UniqueProcessId;
    ULONG_PTR InheritedFromUniqueProcessId;
} PROCESS_BASIC_INFORMATION;

#define NT_SUCCESS(status) ((NTSTATUS)(status) >= 0)
#define STATUS_SUCCESS           ((NTSTATUS)0x00000000L)
#define STATUS_TIMEOUT           ((NTSTATUS)0x00000102L)
#define STATUS_PENDING           ((NTSTATUS)0x00000103L)
#define STATUS_UNSUCCESSFUL      ((NTSTATUS)0xC0000001L)
#define STATUS_INVALID_INFO_CLASS ((NTSTATUS)0xC0000003L)
#define STATUS_INFO_LENGTH_MISMATCH ((NTSTATUS)0xC0000004L)
#define STATUS_INVALID_HANDLE    ((NTSTATUS)0xC0000008L)
#define STATUS_INVALID_PARAMETER ((NTSTATUS)0xC000000DL)
#define STATUS_ACCESS_DENIED     ((NTSTATUS)0xC0000022L)
#define STATUS_OBJECT_TYPE_MISMATCH ((NTSTATUS)0xC0000024L)
#define STATUS_INVALID_PARAMETER_MIX ((NTSTATUS)0xC0000030L)
#define STATUS_MUTANT_NOT_OWNED  ((NTSTATUS)0xC0000046L)
#define STATUS_SEMAPHORE_LIMIT_EXCEEDED ((NTSTATUS)0xC0000047L)
#define STATUS_INVALID_PARAMETER_1 ((NTSTATUS)0xC00000EFL)

#define OBJ_OPENIF        0x00000080UL
#define EVENT_MODIFY_STATE 0x00000002UL
#define MUTANT_QUERY_STATE 0x00000001UL
#define SEMAPHORE_MODIFY_STATE 0x00000002UL
#define SYNCHRONIZE       0x00100000UL
#define SECTION_MAP_WRITE 0x00000002UL
#define SECTION_MAP_READ  0x00000004UL
#define PAGE_READONLY     0x00000002UL
#define PAGE_READWRITE    0x00000004UL
#define MEM_COMMIT        0x00001000UL
#define MEM_RESERVE       0x00002000UL
#define MEM_RELEASE       0x00008000UL
#define SEC_COMMIT        0x08000000UL
#define NtCurrentProcess() ((HANDLE)(intptr_t)-1)

NTSYSAPI NTSTATUS NTAPI NtCreateEvent(HANDLE *EventHandle, ACCESS_MASK DesiredAccess,
    OBJECT_ATTRIBUTES *ObjectAttributes, EVENT_TYPE EventType, BOOLEAN InitialState);
NTSYSAPI NTSTATUS NTAPI NtOpenEvent(HANDLE *EventHandle, ACCESS_MASK DesiredAccess,
    OBJECT_ATTRIBUTES *ObjectAttributes);
NTSYSAPI NTSTATUS NTAPI NtSetEvent(HANDLE EventHandle, LONG *PreviousState);
NTSYSAPI NTSTATUS NTAPI NtResetEvent(HANDLE EventHandle, LONG *PreviousState);
NTSYSAPI NTSTATUS NTAPI NtClearEvent(HANDLE EventHandle);
NTSYSAPI NTSTATUS NTAPI NtDuplicateObject(HANDLE SourceProcessHandle, HANDLE SourceHandle,
    HANDLE TargetProcessHandle, HANDLE *TargetHandle, ACCESS_MASK DesiredAccess,
    ULONG HandleAttributes, ULONG Options);
NTSYSAPI NTSTATUS NTAPI NtQueryObject(HANDLE Handle, OBJECT_INFORMATION_CLASS ObjectInformationClass,
    void *ObjectInformation, ULONG ObjectInformationLength, ULONG *ReturnLength);
NTSYSAPI NTSTATUS NTAPI NtCreateMutant(HANDLE *MutantHandle, ACCESS_MASK DesiredAccess,
    OBJECT_ATTRIBUTES *ObjectAttributes, BOOLEAN InitialOwner);
NTSYSAPI NTSTATUS NTAPI NtReleaseMutant(HANDLE MutantHandle, LONG *PreviousCount);
NTSYSAPI NTSTATUS NTAPI NtCreateSemaphore(HANDLE *SemaphoreHandle, ACCESS_MASK DesiredAccess,
    OBJECT_ATTRIBUTES *ObjectAttributes, LONG InitialCount, LONG MaximumCount);
NTSYSAPI NTSTATUS NTAPI NtReleaseSemaphore(HANDLE SemaphoreHandle, LONG ReleaseCount,
    LONG *PreviousCount);
NTSYSAPI NTSTATUS NTAPI NtWaitForSingleObject(HANDLE Handle, BOOLEAN Alertable,
    LARGE_INTEGER *Timeout);
// Multiple waits and delays accept only non-alertable, finite relative timeouts up to one second.
NTSYSAPI NTSTATUS NTAPI NtWaitForMultipleObjects(ULONG Count, HANDLE Handles[], WAIT_TYPE WaitType,
    BOOLEAN Alertable, LARGE_INTEGER *Timeout);
NTSYSAPI NTSTATUS NTAPI NtDelayExecution(BOOLEAN Alertable, LARGE_INTEGER *DelayInterval);
NTSYSAPI NTSTATUS NTAPI NtCreateSection(HANDLE *SectionHandle, ACCESS_MASK DesiredAccess,
    OBJECT_ATTRIBUTES *ObjectAttributes, LARGE_INTEGER *MaximumSize,
    ULONG SectionPageProtection, ULONG AllocationAttributes, HANDLE FileHandle);
NTSYSAPI NTSTATUS NTAPI NtMapViewOfSection(HANDLE SectionHandle, HANDLE ProcessHandle,
    void **BaseAddress, ULONG_PTR ZeroBits, SIZE_T CommitSize, LARGE_INTEGER *SectionOffset,
    SIZE_T *ViewSize, SECTION_INHERIT InheritDisposition, ULONG AllocationType, ULONG Win32Protect);
NTSYSAPI NTSTATUS NTAPI NtUnmapViewOfSection(HANDLE ProcessHandle, void *BaseAddress);
NTSYSAPI NTSTATUS NTAPI NtClose(HANDLE Handle);
NTSYSAPI NTSTATUS NTAPI NtAllocateVirtualMemory(HANDLE ProcessHandle, void **BaseAddress,
    ULONG_PTR ZeroBits, SIZE_T *RegionSize, ULONG AllocationType, ULONG Protect);
NTSYSAPI NTSTATUS NTAPI NtFreeVirtualMemory(HANDLE ProcessHandle, void **BaseAddress,
    SIZE_T *RegionSize, ULONG FreeType);
NTSYSAPI NTSTATUS NTAPI NtProtectVirtualMemory(HANDLE ProcessHandle, void **BaseAddress,
    SIZE_T *RegionSize, ULONG NewProtect, ULONG *OldProtect);
NTSYSAPI NTSTATUS NTAPI NtQueryInformationProcess(HANDLE ProcessHandle,
    PROCESSINFOCLASS ProcessInformationClass, void *ProcessInformation,
    ULONG ProcessInformationLength, ULONG *ReturnLength);
NTSYSAPI NTSTATUS NTAPI NtTerminateProcess(HANDLE ProcessHandle, NTSTATUS ExitStatus);

typedef struct { ULONG SizeOfBitMap; ULONG *Buffer; } RTL_BITMAP;

/* Canonical RBT-OS mapped Read-Only kernel clock & per-process status pages.
 * Matches os/clock_page.fs, user/dotnet-pal/rbt_pal.h, and user/win/win_protocol.h. */
#define RBT_CLOCK_PAGE_VA         UINT64_C(0x803FFFE000)
#define RBT_PROC_STATUS_PAGE_VA   UINT64_C(0x803FFFF000)
#define RBT_CLOCK_MAGIC           UINT64_C(0x524254434C4B3031)
#define RBT_STATUS_MAGIC          UINT64_C(0x5242545354413031)
#define RBT_CLOCK_FLAG_VALID      1U
#define RBT_CLOCK_FLAG_TSC_INV    2U
#define RBT_CLOCK_FLAG_WALL_VALID 4U
#define RBT_STATUS_FLAG_WIN32_SEQ 1U

#define RBT_FUTEX_WAIT            0U
#define RBT_FUTEX_WAKE            1U

typedef struct {
    uint64_t magic;
    uint32_t version;
    uint32_t flags;
    uint64_t tsc_freq_hz;
    uint32_t tsc_mult;
    uint32_t tsc_shift;
    uint64_t tsc_base;
    uint64_t mono_ns_base;
    uint64_t wall_unix_ns_base;
    uint64_t tick_count_ms;
    uint64_t qpc_freq_hz;
    uint64_t irq_ticks;
    uint64_t reserved[6];
    uint32_t kusd_tick_low;
    uint32_t kusd_reserved;
    uint64_t kusd_interrupt_100ns;
    uint64_t kusd_system_100ns;
    uint64_t kusd_tick_count_quad;
} RBT_CLOCK_PAGE;

typedef struct {
    uint64_t magic;
    uint32_t version;
    uint32_t flags;
    uint32_t win32_msg_seq;
    uint32_t win32_pending;
    uint64_t process_id;
    uint32_t thread_msg_seq[64];
} RBT_PROC_STATUS_PAGE;

/* Win64 RTL_CRITICAL_SECTION (40 bytes). */
typedef struct {
    void *DebugInfo;
    LONG LockCount;
    LONG RecursionCount;
    HANDLE OwningThread;
    HANDLE LockSemaphore;
    ULONG_PTR SpinCount;
} RTL_CRITICAL_SECTION;

NTSYSAPI NTSTATUS NTAPI NtQueryPerformanceCounter(LARGE_INTEGER *PerformanceCounter,
    LARGE_INTEGER *PerformanceFrequency);
NTSYSAPI BOOLEAN NTAPI RtlQueryPerformanceCounter(LARGE_INTEGER *PerformanceCounter);
NTSYSAPI BOOLEAN NTAPI RtlQueryPerformanceFrequency(LARGE_INTEGER *PerformanceFrequency);
NTSYSAPI int NTAPI QueryPerformanceCounter(LARGE_INTEGER *PerformanceCounter);
NTSYSAPI int NTAPI QueryPerformanceFrequency(LARGE_INTEGER *PerformanceFrequency);
NTSYSAPI uint64_t NTAPI GetTickCount64(void);

NTSYSAPI NTSTATUS NTAPI RtlInitializeCriticalSection(RTL_CRITICAL_SECTION *CriticalSection);
NTSYSAPI NTSTATUS NTAPI RtlInitializeCriticalSectionAndSpinCount(
    RTL_CRITICAL_SECTION *CriticalSection, ULONG SpinCount);
NTSYSAPI NTSTATUS NTAPI RtlEnterCriticalSection(RTL_CRITICAL_SECTION *CriticalSection);
NTSYSAPI BOOLEAN NTAPI RtlTryEnterCriticalSection(RTL_CRITICAL_SECTION *CriticalSection);
NTSYSAPI NTSTATUS NTAPI RtlLeaveCriticalSection(RTL_CRITICAL_SECTION *CriticalSection);
NTSYSAPI NTSTATUS NTAPI RtlDeleteCriticalSection(RTL_CRITICAL_SECTION *CriticalSection);

NTSYSAPI void NTAPI RtlInitializeBitMap(RTL_BITMAP *, ULONG *, ULONG);
NTSYSAPI void NTAPI RtlClearAllBits(RTL_BITMAP *);
NTSYSAPI void NTAPI RtlSetAllBits(RTL_BITMAP *);
NTSYSAPI void NTAPI RtlClearBits(RTL_BITMAP *, ULONG, ULONG);
NTSYSAPI void NTAPI RtlSetBits(RTL_BITMAP *, ULONG, ULONG);
NTSYSAPI ULONG NTAPI RtlFindSetBits(RTL_BITMAP *, ULONG, ULONG);
NTSYSAPI void NTAPI RtlInitUnicodeString(UNICODE_STRING *DestinationString, const WCHAR *SourceString);
// FreeLoader NLS folds ASCII only; there is no ambient system locale.
NTSYSAPI WCHAR NTAPI RtlUpcaseUnicodeChar(WCHAR Source);
// Compare counted UTF-16 code units.
NTSYSAPI LONG NTAPI RtlCompareUnicodeString(const UNICODE_STRING *String1,
    const UNICODE_STRING *String2, BOOLEAN CaseInsensitive);
NTSYSAPI void NTAPI RtlZeroMemory(void *Destination, SIZE_T Length);

#endif
