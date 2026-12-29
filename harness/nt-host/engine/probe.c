/* Native client of the split executive. It is entered directly, without Ldr:
 * the packer has already bound the IAT. Imported NTDLL routines take the ring,
 * RbtDirect executes the Windows syscall instruction. Both must reach the same
 * dispatcher and the same handle table. The exit status names the failed check. */
#include "probe_services.h" /* SERVICE_*, generated from the pinned sysfuncs.h. */

typedef int NTSTATUS;
typedef unsigned int ULONG;
typedef unsigned long long ULONG64;
typedef long long LONG64;
typedef void *HANDLE;

typedef struct {
    ULONG Length;
    HANDLE RootDirectory;
    void *ObjectName;
    ULONG Attributes;
    void *SecurityDescriptor;
    void *SecurityQualityOfService;
} OBJECT_ATTRIBUTES;

typedef struct {
    HANDLE UniqueProcess, UniqueThread;
} CLIENT_ID;

_Static_assert(sizeof(OBJECT_ATTRIBUTES) == 48, "OBJECT_ATTRIBUTES ABI");
_Static_assert(sizeof(CLIENT_ID) == 16, "CLIENT_ID ABI");

#define STATUS_SUCCESS          ((NTSTATUS)0)
#define STATUS_TIMEOUT          ((NTSTATUS)0x00000102)
#define STATUS_ACCESS_VIOLATION ((NTSTATUS)0xc0000005)
#define STATUS_INVALID_HANDLE   ((NTSTATUS)0xc0000008)
#define STATUS_ACCESS_DENIED    ((NTSTATUS)0xc0000022)

#define SYNCHRONIZE               0x00100000u
#define EVENT_MODIFY_STATE        0x0002u
#define PROCESS_QUERY_INFORMATION 0x0400u
#define SynchronizationEvent      1

#define CURRENT_PROCESS ((HANDLE)(LONG64)-1)
#define UNTOUCHED       ((HANDLE)0x5a5a5a5a5a5a5a5aULL)
/* The executive's entry page: valid in its root, never in a client's. */
#define EXECUTIVE_PAGE  0x8000001000ULL

#define NTIMPORT __declspec(dllimport) NTSTATUS
NTIMPORT NtQuerySystemTime(LONG64 *);
NTIMPORT NtOpenProcess(HANDLE *, ULONG, OBJECT_ATTRIBUTES *, CLIENT_ID *);
NTIMPORT NtCreateEvent(HANDLE *, ULONG, OBJECT_ATTRIBUTES *, ULONG, unsigned char);
NTIMPORT NtWaitForSingleObject(HANDLE, unsigned char, LONG64 *);
NTIMPORT NtSetEvent(HANDLE, ULONG *);
NTIMPORT NtClose(HANDLE);
NTIMPORT NtTerminateProcess(HANDLE, NTSTATUS);

/* The first five arguments already sit where the service ABI wants them. */
extern NTSTATUS RbtDirect(ULONG64 a1, ULONG64 a2, ULONG64 a3, ULONG64 a4, ULONG64 a5, ULONG service);
#define ARG(value) ((ULONG64)(value))

/* Writable image data. The executive also uses the first word of .data to
 * prove that the twins do not share it, before either thread runs. */
static OBJECT_ATTRIBUTES attributes = {.Length = sizeof(OBJECT_ATTRIBUTES)};
static CLIENT_ID system = {.UniqueProcess = (HANDLE)4};

static __attribute__((noreturn)) void fail(ULONG code)
{
    RbtDirect(ARG(CURRENT_PROCESS), code, 0, 0, 0, SERVICE_TerminateProcess);
    __builtin_trap();
}

#define CHECK(code, test) do { if (!(test)) fail(code); } while (0)

__attribute__((noreturn)) void ProbeMain(void)
{
    /* Zero is a valid time: only the desktop pump advances NT's clock. */
    LONG64 first = -1, second = -1;
    CHECK(1, NtQuerySystemTime(&first) == STATUS_SUCCESS);
    CHECK(2, first >= 0);
    CHECK(3, RbtDirect(ARG(&second), 0, 0, 0, 0, SERVICE_QuerySystemTime) == STATUS_SUCCESS);
    CHECK(4, second >= first);

    CHECK(5, NtQuerySystemTime((LONG64 *)EXECUTIVE_PAGE) == STATUS_ACCESS_VIOLATION);
    CHECK(6, RbtDirect(EXECUTIVE_PAGE, 0, 0, 0, 0, SERVICE_QuerySystemTime) == STATUS_ACCESS_VIOLATION);

    /* Well-formed requests, so only missing authority can reject them. */
    HANDLE process = UNTOUCHED;
    CHECK(7, NtOpenProcess(&process, PROCESS_QUERY_INFORMATION, &attributes, &system) == STATUS_ACCESS_DENIED);
    CHECK(8, process == UNTOUCHED);
    CHECK(9, RbtDirect(ARG(&process), PROCESS_QUERY_INFORMATION, ARG(&attributes), ARG(&system), 0,
                       SERVICE_OpenProcess) == STATUS_ACCESS_DENIED);
    CHECK(10, process == UNTOUCHED);

    HANDLE event = UNTOUCHED;
    LONG64 poll = 0;
    ULONG previous = ~0u;
    CHECK(11, NtCreateEvent(&event, EVENT_MODIFY_STATE | SYNCHRONIZE, 0, SynchronizationEvent, 0) == STATUS_SUCCESS);
    CHECK(12, event && event != UNTOUCHED);
    CHECK(13, NtWaitForSingleObject(event, 0, &poll) == STATUS_TIMEOUT);
    CHECK(14, RbtDirect(ARG(event), ARG(&previous), 0, 0, 0, SERVICE_SetEvent) == STATUS_SUCCESS);
    CHECK(15, previous == 0);
    CHECK(16, NtWaitForSingleObject(event, 0, &poll) == STATUS_SUCCESS);
    CHECK(17, NtWaitForSingleObject(event, 0, &poll) == STATUS_TIMEOUT);

    CHECK(18, NtClose(event) == STATUS_SUCCESS);
    CHECK(19, RbtDirect(ARG(event), 0, 0, 0, 0, SERVICE_SetEvent) == STATUS_INVALID_HANDLE);
    CHECK(20, NtSetEvent(event, 0) == STATUS_INVALID_HANDLE);

    NtTerminateProcess(CURRENT_PROCESS, STATUS_SUCCESS);
    fail(21);
}
