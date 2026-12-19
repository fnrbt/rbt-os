#include <ntoskrnl.h>

#define RBT_BOOT_DRIVE L"C:"
#define RBT_BOOT_ROOT RBT_BOOT_DRIVE L"\\ReactOS"
#define RBT_BOOT_DLL_PATH RBT_BOOT_ROOT L"\\System32"

/* The native boot environment uses guest DOS paths, not a mounted host volume. */
static const WCHAR bootEnvironment[] =
    L"Path=" RBT_BOOT_DLL_PATH L"\0"
    L"SystemDrive=" RBT_BOOT_DRIVE L"\0"
    L"SystemRoot=" RBT_BOOT_ROOT L"\0";

/* The first string follows the parameter header on a pointer boundary. */
C_ASSERT(sizeof(RTL_USER_PROCESS_PARAMETERS) % sizeof(PVOID) == 0);

/* System owns the new child and its PEB; no child thread is running yet.
 * The caller supplies kernel strings that remain valid across the attach. */
BOOLEAN NTAPI RbtChildParameters(PEPROCESS process, PCWSTR imagePath, PCWSTR commandLine)
{
    PPEB peb = process->Peb;
    UNICODE_STRING image, command;
    if (!peb || !NT_SUCCESS(RtlInitUnicodeStringEx(&image, imagePath)) || !image.Length)
        return FALSE;
    if (!commandLine) command = image;
    else if (!NT_SUCCESS(RtlInitUnicodeStringEx(&command, commandLine))) return FALSE;

    const struct {
        SIZE_T offset;
        UNICODE_STRING value;
        USHORT capacity;
    } strings[] = {
        {FIELD_OFFSET(RTL_USER_PROCESS_PARAMETERS, CurrentDirectory.DosPath),
         RTL_CONSTANT_STRING(RBT_BOOT_ROOT L"\\"), MAX_WIN32_PATH * sizeof(WCHAR)},
        {FIELD_OFFSET(RTL_USER_PROCESS_PARAMETERS, DllPath),
         RTL_CONSTANT_STRING(RBT_BOOT_DLL_PATH), sizeof(RBT_BOOT_DLL_PATH)},
        {FIELD_OFFSET(RTL_USER_PROCESS_PARAMETERS, ImagePathName), image, image.MaximumLength},
        {FIELD_OFFSET(RTL_USER_PROCESS_PARAMETERS, CommandLine), command, command.MaximumLength},
        {FIELD_OFFSET(RTL_USER_PROCESS_PARAMETERS, WindowTitle), RTL_CONSTANT_STRING(L""), sizeof(WCHAR)},
        {FIELD_OFFSET(RTL_USER_PROCESS_PARAMETERS, DesktopInfo), RTL_CONSTANT_STRING(L""), sizeof(WCHAR)},
        {FIELD_OFFSET(RTL_USER_PROCESS_PARAMETERS, ShellInfo), RTL_CONSTANT_STRING(L""), sizeof(WCHAR)},
    };
    /* All capacities are USHORTs; their aligned sum fits the ULONG length fields. */
    SIZE_T length = sizeof(RTL_USER_PROCESS_PARAMETERS);
    for (ULONG i = 0; i < RTL_NUMBER_OF(strings); ++i)
        length += ALIGN_UP_BY(strings[i].capacity, sizeof(PVOID));

    KAPC_STATE apc;
    BOOLEAN initialized = FALSE;
    PVOID environment = NULL, allocation = NULL;
    KeStackAttachProcess(&process->Pcb, &apc);
    if (peb->ProcessParameters) goto detach;

    /* RTL may replace and release the environment independently of the parameters. */
    SIZE_T size = sizeof(bootEnvironment);
    NTSTATUS status = ZwAllocateVirtualMemory(NtCurrentProcess(), &environment, 0, &size,
                                              MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!NT_SUCCESS(status)) goto detach;
    size = length;
    status = ZwAllocateVirtualMemory(NtCurrentProcess(), &allocation, 0, &size,
                                     MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!NT_SUCCESS(status)) {
        size = 0;
        ZwFreeVirtualMemory(NtCurrentProcess(), &environment, &size, MEM_RELEASE);
        goto detach;
    }

    RtlCopyMemory(environment, bootEnvironment, sizeof(bootEnvironment));
    PRTL_USER_PROCESS_PARAMETERS parameters = allocation;
    parameters->Length = parameters->MaximumLength = (ULONG)length;
    parameters->Flags = RTL_USER_PROCESS_PARAMETERS_NORMALIZED;
    parameters->Environment = environment;
    parameters->EnvironmentSize = sizeof(bootEnvironment);
    /* Unset handles, runtime data and other optional fields stay zero. */
    PUCHAR dest = (PUCHAR)(parameters + 1);
    for (ULONG i = 0; i < RTL_NUMBER_OF(strings); ++i) {
        PUNICODE_STRING field = (PUNICODE_STRING)((PUCHAR)parameters + strings[i].offset);
        field->Length = strings[i].value.Length;
        field->MaximumLength = strings[i].capacity;
        field->Buffer = (PWSTR)dest;
        RtlCopyMemory(dest, strings[i].value.Buffer, field->Length + sizeof(WCHAR));
        dest += ALIGN_UP_BY(field->MaximumLength, sizeof(PVOID));
    }
    peb->ProcessParameters = parameters;
    initialized = TRUE;

detach:
    KeUnstackDetachProcess(&apc);
    return initialized;
}
