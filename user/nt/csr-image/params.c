/* Run in a loader-initialized user producer linked against the pinned NTDLL. */
#include <ndk/rtlfuncs.h>
#include <string.h>
#include "command.h"

typedef struct _RBT_PARAMETER_GRANT
{
    PVOID View;
    SIZE_T Capacity;
} RBT_PARAMETER_GRANT;

typedef struct _RBT_PARAMETER_REQUEST
{
    UNICODE_STRING ImagePathName;
    UNICODE_STRING DllPath;
    UNICODE_STRING CurrentDirectory;
    UNICODE_STRING CommandLine;
    const WCHAR *Environment;
    SIZE_T EnvironmentSize; /* Input bytes, including the terminal NULs. */
    ULONG Flags;            /* Launch flags; never NORMALIZED. */
    RBT_PARAMETER_GRANT Parameters;
    RBT_PARAMETER_GRANT EnvironmentGrant;
    ULONG_PTR ChildEnvironment;
} RBT_PARAMETER_REQUEST;

static BOOLEAN
ParameterString(const UNICODE_STRING *Source, PUNICODE_STRING String)
{
    if (Source->Length % sizeof(WCHAR) ||
        Source->Length > MAXUSHORT - sizeof(WCHAR) ||
        Source->Length > Source->MaximumLength ||
        (Source->Length && !Source->Buffer))
        return FALSE;

    *String = *Source;
    /* The input need not have spare or zero-terminated storage. */
    String->MaximumLength = Source->Length + sizeof(WCHAR);
    return TRUE;
}

static BOOLEAN
NeedsDirectorySlash(const UNICODE_STRING *Directory)
{
    return Directory->Length && Directory->Buffer[Directory->Length / sizeof(WCHAR) - 1] != L'\\';
}

/* ppb.c scans without a bound; check the terminator before handing it over. */
static SIZE_T
EnvironmentBytes(const WCHAR *Environment, SIZE_T Bytes)
{
    /* The native entrypoint represents this block as a UNICODE_STRING. */
    if (!Environment || Bytes < sizeof(WCHAR) || Bytes > MAXUSHORT || Bytes % sizeof(WCHAR))
        return 0;

    SIZE_T Count = Bytes / sizeof(WCHAR);
    if (!Environment[0])
        return Count == 1 || (Count == 2 && !Environment[1]) ? sizeof(WCHAR) : 0;

    for (SIZE_T Index = 1; Index < Count; ++Index)
        if (!Environment[Index] && !Environment[Index - 1])
            return Index == Count - 1 ? Bytes : 0;
    return 0;
}

/* The caller supplies stable input and disjoint, private RW grant views.
 * ChildEnvironment is the child's VA of EnvironmentGrant's first byte,
 * not necessarily its address in the producer. After success, the caller
 * may publish the child VA of Parameters as its PEB.ProcessParameters.
 */
NTSTATUS NTAPI
RbtCreateProcessParameters(const RBT_PARAMETER_REQUEST *Request)
{
    UNICODE_STRING Image, Dll, Directory, Command;
    if (!Request || !Request->Parameters.View || !Request->EnvironmentGrant.View ||
        (ULONG_PTR)Request->Parameters.View % sizeof(PVOID) ||
        !Request->ChildEnvironment || Request->ChildEnvironment % sizeof(WCHAR) ||
        (Request->Flags & RTL_USER_PROCESS_PARAMETERS_NORMALIZED) ||
        !ParameterString(&Request->ImagePathName, &Image) ||
        !ParameterString(&Request->DllPath, &Dll) ||
        !ParameterString(&Request->CurrentDirectory, &Directory) ||
        !ParameterString(&Request->CommandLine, &Command) ||
        Directory.MaximumLength > MAX_PATH * sizeof(WCHAR) ||
        (Directory.MaximumLength == MAX_PATH * sizeof(WCHAR) && NeedsDirectorySlash(&Directory)))
        return STATUS_INVALID_PARAMETER;

    SIZE_T Bytes = EnvironmentBytes(Request->Environment, Request->EnvironmentSize);
    if (!Bytes)
        return STATUS_INVALID_PARAMETER;
    if (Bytes > Request->EnvironmentGrant.Capacity)
        return STATUS_BUFFER_TOO_SMALL;

    PRTL_USER_PROCESS_PARAMETERS Params;
    NTSTATUS Status = RtlCreateProcessParameters(&Params, &Image, &Dll, &Directory, &Command,
                                                 (PWSTR)Request->Environment, NULL, NULL, NULL, NULL);
    if (!NT_SUCCESS(Status))
        return Status;

    if (Params->EnvironmentSize != Bytes || Params->Length > Params->MaximumLength)
    {
        RtlDestroyProcessParameters(Params);
        return STATUS_DATA_ERROR;
    }
    if (Params->MaximumLength > Request->Parameters.Capacity)
    {
        RtlDestroyProcessParameters(Params);
        return STATUS_BUFFER_TOO_SMALL;
    }

    /* User RTL always inherits these three fields from its own PEB. None
     * is a grant to the child. Standard handles are already zeroed by RTL. */
    Params->CurrentDirectory.Handle = NULL;
    Params->ConsoleHandle = NULL;
    Params->ConsoleFlags = 0;
    Params->Flags |= Request->Flags;

    /* ppb.c denormalizes the inline strings, but not the environment. */
    RtlMoveMemory(Request->EnvironmentGrant.View, Params->Environment, Params->EnvironmentSize);
    Params->Environment = (PWSTR)Request->ChildEnvironment;
    RtlMoveMemory(Request->Parameters.View, Params, Params->Length);
    return RtlDestroyProcessParameters(Params);
}

static BOOLEAN
CheckString(const RTL_USER_PROCESS_PARAMETERS *Params, const UNICODE_STRING *Result,
            const UNICODE_STRING *Source, USHORT Capacity, BOOLEAN AddSlash)
{
    ULONG_PTR Offset = (ULONG_PTR)Result->Buffer - (ULONG_PTR)Params;
    USHORT Length = Source->Length + (AddSlash ? sizeof(WCHAR) : 0);
    return Offset >= sizeof(*Params) && Offset <= Params->Length &&
           Result->MaximumLength == Capacity && Capacity <= Params->Length - Offset &&
           Result->Length == Length && Length + sizeof(WCHAR) <= Capacity &&
           (!Source->Length || RtlEqualMemory(Result->Buffer, Source->Buffer, Source->Length)) &&
           (!AddSlash || Result->Buffer[Source->Length / sizeof(WCHAR)] == L'\\') &&
           !Result->Buffer[Length / sizeof(WCHAR)];
}

/* Probe with the real stock inputs from startup metadata, in unpublished
 * grants. Normalize at the producer's grant VA, then restore the transfer
 * representation before returning. The child environment VA is never read. */
NTSTATUS NTAPI
RbtCheckProcessParameters(const RBT_PARAMETER_REQUEST *Request)
{
    NTSTATUS Status = RbtCreateProcessParameters(Request);
    if (!NT_SUCCESS(Status))
        return Status;

    PRTL_USER_PROCESS_PARAMETERS Params = Request->Parameters.View;
    SIZE_T Bytes = EnvironmentBytes(Request->Environment, Request->EnvironmentSize);
    if (Params->Length < sizeof(*Params) || Params->Length > Params->MaximumLength ||
        Params->MaximumLength > Request->Parameters.Capacity || Params->Flags != Request->Flags ||
        Params->CurrentDirectory.Handle || Params->ConsoleHandle || Params->ConsoleFlags ||
        Params->StandardInput || Params->StandardOutput || Params->StandardError ||
        (ULONG_PTR)Params->Environment != Request->ChildEnvironment || Params->EnvironmentSize != Bytes ||
        !RtlEqualMemory(Request->EnvironmentGrant.View, Request->Environment, Bytes))
        return STATUS_DATA_ERROR;

    const UNICODE_STRING *Fields[] = {
        &Params->ImagePathName, &Params->DllPath, &Params->CommandLine, &Params->CurrentDirectory.DosPath
    };
    PWSTR Offsets[RTL_NUMBER_OF(Fields)];
    for (SIZE_T Index = 0; Index < RTL_NUMBER_OF(Fields); ++Index)
        Offsets[Index] = Fields[Index]->Buffer;

    RtlNormalizeProcessParams(Params);
    BOOLEAN Matches = Params->Flags == (Request->Flags | RTL_USER_PROCESS_PARAMETERS_NORMALIZED) &&
        (ULONG_PTR)Params->Environment == Request->ChildEnvironment &&
        CheckString(Params, &Params->ImagePathName, &Request->ImagePathName,
                    Request->ImagePathName.Length + sizeof(WCHAR), FALSE) &&
        CheckString(Params, &Params->DllPath, &Request->DllPath,
                    Request->DllPath.Length + sizeof(WCHAR), FALSE) &&
        CheckString(Params, &Params->CommandLine, &Request->CommandLine,
                    Request->CommandLine.Length + sizeof(WCHAR), FALSE) &&
        CheckString(Params, &Params->CurrentDirectory.DosPath, &Request->CurrentDirectory,
                    MAX_PATH * sizeof(WCHAR), NeedsDirectorySlash(&Request->CurrentDirectory));
    RtlDeNormalizeProcessParams(Params);

    for (SIZE_T Index = 0; Index < RTL_NUMBER_OF(Fields); ++Index)
        if (Fields[Index]->Buffer != Offsets[Index])
            Matches = FALSE;
    return Matches && Params->Flags == Request->Flags &&
        (ULONG_PTR)Params->Environment == Request->ChildEnvironment ? STATUS_SUCCESS : STATUS_DATA_ERROR;
}

#define SYSTEM_PATH L"C:\\ReactOS\\bin;C:\\ReactOS\\System32;C:\\ReactOS;C:\\ReactOS\\System32\\Wbem"
#define GRANT_BYTES 4096
#define CHILD_ENVIRONMENT 0x80019c4000ULL

static const WCHAR Environment[] =
    L"SystemDrive=C:\0SystemRoot=C:\\ReactOS\0Path=" SYSTEM_PATH L"\0"
    L"ComSpec=C:\\ReactOS\\system32\\cmd.exe\0PATHEXT=.COM;.EXE;.BAT;.CMD\0"
    L"TEMP=C:\\ReactOS\\TEMP\0TMP=C:\\ReactOS\\TEMP\0windir=C:\\ReactOS\0";

/* The live producer's two grants become the child's pages at the same VAs. */
static const RBT_PARAMETER_REQUEST StockParameters = {
    RTL_CONSTANT_STRING(L"\\??\\C:\\ReactOS\\system32\\csrss.exe"),
    RTL_CONSTANT_STRING(L"C:\\ReactOS\\system32;" SYSTEM_PATH),
    RTL_CONSTANT_STRING(L"C:\\ReactOS\\system32"),
    RTL_CONSTANT_STRING(CSR_COMMAND),
    Environment, sizeof(Environment),
    RTL_USER_PROCESS_PARAMETERS_RESERVE_1MB | RTL_USER_PROCESS_PARAMETERS_NX,
    {(PVOID)0x80019c3000ULL, GRANT_BYTES}, {(PVOID)CHILD_ENVIRONMENT, GRANT_BYTES},
    CHILD_ENVIRONMENT
};

int NTAPI CsrParameterProduce(void)
{
    return RbtCheckProcessParameters(&StockParameters);
}

int NTAPI CsrParameterProbe(void)
{
    static ULONG_PTR Parameters[GRANT_BYTES / sizeof(ULONG_PTR)];
    static WCHAR Transfer[GRANT_BYTES / sizeof(WCHAR)];
    RBT_PARAMETER_REQUEST Request = StockParameters;
    Request.Parameters = (RBT_PARAMETER_GRANT){Parameters, sizeof(Parameters)};
    Request.EnvironmentGrant = (RBT_PARAMETER_GRANT){Transfer, sizeof(Transfer)};
    Request.EnvironmentSize -= sizeof(WCHAR);
    if (RbtCreateProcessParameters(&Request) != STATUS_INVALID_PARAMETER) return 151;
    Request.EnvironmentSize = sizeof(Environment);
    Request.Parameters.Capacity = sizeof(RTL_USER_PROCESS_PARAMETERS);
    if (RbtCreateProcessParameters(&Request) != STATUS_BUFFER_TOO_SMALL) return 152;
    Request.Parameters.Capacity = sizeof(Parameters);
    return NT_SUCCESS(RbtCheckProcessParameters(&Request)) ? 0 : 153;
}
