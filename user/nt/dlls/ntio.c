/* Native ABI for rbtcap.fs: a stack frame per call and three system calls.
 * Policy, validation and sequencing are in F#. */
#include "client.h"
#include <winioctl.h>
#include <stddef.h>
#include "picker.h"

/* Declared here, under private names, so that no particular native header is needed. */
typedef struct {
    USHORT Length;
    USHORT MaximumLength;
    const WCHAR *Buffer;
} NT_NAME;

typedef struct {
    ULONG Length;
    HANDLE RootDirectory;
    const NT_NAME *ObjectName;
    ULONG Attributes;
    PVOID SecurityDescriptor;
    PVOID SecurityQualityOfService;
} NT_ATTRIBUTES;

typedef struct {
    union {
        LONG Status;
        PVOID Pointer;
    } u;
    ULONG_PTR Information;
} NT_IO_STATUS;

__declspec(dllimport) LONG WINAPI NtOpenFile(HANDLE *, ULONG, const NT_ATTRIBUTES *, NT_IO_STATUS *, ULONG, ULONG);
__declspec(dllimport) LONG WINAPI NtDeviceIoControlFile(HANDLE, HANDLE, PVOID, PVOID, NT_IO_STATUS *,
                                                      ULONG, PVOID, ULONG, PVOID, ULONG);
__declspec(dllimport) LONG WINAPI NtClose(HANDLE);

#define NT_CASE_INSENSITIVE  0x40u
#define NT_SYNC_NONALERT     0x20u
#define NT_INVALID_PARAMETER ((LONG)0xC000000D)
#define NT_UNSUCCESSFUL      ((LONG)0xC0000001)

typedef struct {
    HANDLE Handle;
    LONGLONG Status;
    ULONGLONG Information;
    UCHAR Input[256];
    UCHAR Output[128];
} FRAME;

/* rbtcap.fs uses these numbers. */
_Static_assert(offsetof(FRAME, Handle) == 0 && offsetof(FRAME, Status) == 8 &&
               offsetof(FRAME, Information) == 16 && offsetof(FRAME, Input) == 24 &&
               offsetof(FRAME, Output) == 280 && sizeof(FRAME) == 408, "frame layout");
_Static_assert(IOCTL_RBTCAP_PICK == 0x222010 && sizeof(RBTCAP_PICK) == 132 &&
               offsetof(RBTCAP_PICK, Alias) == 4, "picker wire format");
_Static_assert(IOCTL_RBTCAP_ENUM_PICK == 0x222014 && sizeof(RBTCAP_ENUM_PICK) == 128 &&
               sizeof(RBTCAP_ENUM_PICK) <= sizeof(((FRAME *)0)->Output), "enumeration wire format");
_Static_assert(IOCTL_RBTCAP_CHOOSE == 0x222018, "chooser wire format");
_Static_assert(sizeof(RBTCAP_CLIENT_INFO) == 88 && offsetof(RBTCAP_CLIENT_INFO, OwnerPid) == 8 &&
               offsetof(RBTCAP_CLIENT_INFO, AllowedIoctlMask) == 16 &&
               offsetof(RBTCAP_CLIENT_INFO, Service) == 20, "info wire format");
_Static_assert(sizeof(NT_NAME) == 16 && sizeof(NT_ATTRIBUTES) == 48 && sizeof(NT_IO_STATUS) == 16,
               "native ABI");

LONGLONG WINAPI RbtCoreClock(LONGLONG frame, LONGLONG milliseconds);
LONGLONG WINAPI RbtCoreInfo(LONGLONG frame, LONGLONG info, LONGLONG bytes);
LONGLONG WINAPI RbtCoreLog(LONGLONG frame, LONGLONG text, LONGLONG bytes);
LONGLONG WINAPI RbtCorePick(LONGLONG frame, LONGLONG alias, LONGLONG chars, LONGLONG save);
LONGLONG WINAPI RbtCoreEnumPick(LONGLONG frame, LONGLONG ordinal, LONGLONG alias, LONGLONG chars);
LONGLONG WINAPI RbtCoreChoose(LONGLONG frame, LONGLONG save, LONGLONG alias, LONGLONG chars);

LONGLONG WINAPI RbtIoOpen(LONGLONG frame, LONGLONG service);
LONGLONG WINAPI RbtIoControl(LONGLONG frame, LONGLONG code, LONGLONG inputBytes, LONGLONG outputBytes);
LONGLONG WINAPI RbtIoClose(LONGLONG frame);

static const WCHAR clockPath[] = L"\\Device\\RbtCap\\Clock";
static const WCHAR pickerPath[] = L"\\Device\\RbtCap\\Picker";
#define NAME(path) { sizeof(path) - sizeof(WCHAR), sizeof(path), path }
/* Indexed by the service numbers in rbtcap.fs. */
enum { CLOCK_SERVICE = 0, PICKER_SERVICE = 1, SERVICE_COUNT };
_Static_assert(CLOCK_SERVICE == 0 && PICKER_SERVICE == 1, "service numbers");
static const NT_NAME services[SERVICE_COUNT] = {
    [CLOCK_SERVICE] = NAME(clockPath),
    [PICKER_SERVICE] = NAME(pickerPath),
};

LONGLONG WINAPI RbtIoOpen(LONGLONG address, LONGLONG service)
{
    FRAME *frame = (FRAME *)address;
    if (service < 0 || service >= SERVICE_COUNT) return NT_INVALID_PARAMETER;
    NT_ATTRIBUTES attributes = {
        sizeof(attributes), NULL, &services[service], NT_CASE_INSENSITIVE, NULL, NULL
    };
    NT_IO_STATUS io = { { NT_UNSUCCESSFUL }, 0 };
    /* The IOCTLs are FILE_ANY_ACCESS, so ask for no data access. Synchronous
     * I/O means no request can outlive the caller's stack frame. */
    return NtOpenFile(&frame->Handle, FILE_READ_ATTRIBUTES | SYNCHRONIZE, &attributes, &io,
                      FILE_SHARE_READ | FILE_SHARE_WRITE, NT_SYNC_NONALERT);
}

LONGLONG WINAPI RbtIoControl(LONGLONG address, LONGLONG code, LONGLONG inputBytes, LONGLONG outputBytes)
{
    FRAME *frame = (FRAME *)address;
    if (inputBytes < 0 || inputBytes > (LONGLONG)sizeof(frame->Input) ||
        outputBytes < 0 || outputBytes > (LONGLONG)sizeof(frame->Output))
        return NT_INVALID_PARAMETER;
    NT_IO_STATUS io = { { NT_UNSUCCESSFUL }, 0 };
    LONG status = NtDeviceIoControlFile(frame->Handle, NULL, NULL, NULL, &io, (ULONG)code,
                                        inputBytes ? frame->Input : NULL, (ULONG)inputBytes,
                                        outputBytes ? frame->Output : NULL, (ULONG)outputBytes);
    frame->Status = io.u.Status;
    frame->Information = io.Information;
    return status;
}

LONGLONG WINAPI RbtIoClose(LONGLONG address)
{
    FRAME *frame = (FRAME *)address;
    HANDLE handle = frame->Handle;
    frame->Handle = NULL;
    return NtClose(handle);
}

LONGLONG WINAPI RbtClock(ULONGLONG *milliseconds)
{
    FRAME frame;
    return RbtCoreClock((LONGLONG)&frame, (LONGLONG)milliseconds);
}

LONGLONG WINAPI RbtInfo(RBTCAP_CLIENT_INFO *info, LONGLONG bytes)
{
    FRAME frame;
    return RbtCoreInfo((LONGLONG)&frame, (LONGLONG)info, bytes);
}

LONGLONG WINAPI RbtLog(const char *text, LONGLONG bytes)
{
    FRAME frame;
    return RbtCoreLog((LONGLONG)&frame, (LONGLONG)text, bytes);
}

LONGLONG WINAPI RbtPick(WCHAR *alias, LONGLONG chars, LONGLONG save)
{
    FRAME frame;
    return RbtCorePick((LONGLONG)&frame, (LONGLONG)alias, chars, save);
}

LONGLONG WINAPI RbtEnumPick(LONGLONG ordinal, WCHAR *alias, LONGLONG chars)
{
    FRAME frame;
    return RbtCoreEnumPick((LONGLONG)&frame, ordinal, (LONGLONG)alias, chars);
}

LONGLONG WINAPI RbtChoose(LONGLONG save, WCHAR *alias, LONGLONG chars)
{
    FRAME frame;
    return RbtCoreChoose((LONGLONG)&frame, save, (LONGLONG)alias, chars);
}
