#include <ntoskrnl.h>

extern PSECURITY_DESCRIPTOR NTAPI RbtInitRegistryRoot(VOID);
extern KTIMER CmpDelayDerefKCBTimer;
extern ULONG CmpDelayDerefKCBIntervalInSeconds;
extern BOOLEAN NTAPI CmpLinkKeyToHive(PCWSTR LinkKeyName, PCWSTR TargetKeyName);

static NTSTATUS MountHardwareVideoMap(PSECURITY_DESCRIPTOR SecurityDescriptor)
{
    UNICODE_STRING KeyName = RTL_CONSTANT_STRING(L"\\Registry\\Machine\\HARDWARE");
    OBJECT_ATTRIBUTES Attributes;
    PCMHIVE Hive;
    HANDLE DeviceMap, Video;
    NTSTATUS CloseStatus;

    NTSTATUS Status = CmpInitializeHive(&Hive, HINIT_CREATE, HIVE_VOLATILE,
                                       HFILE_TYPE_PRIMARY, NULL, NULL, NULL,
                                       NULL, NULL, NULL,
                                       CM_CHECK_REGISTRY_DONT_PURGE_VOLATILES);
    if (!NT_SUCCESS(Status))
        return Status;

    Status = CmpLinkHiveToMaster(&KeyName, NULL, Hive, TRUE, SecurityDescriptor);
    if (!NT_SUCCESS(Status))
    {
        CmpDestroyHive(Hive);
        return Status;
    }
    CmpMachineHiveList[0].CmHive = Hive;

    /* No SYSTEM hive or loader hardware data is mounted by this bootstrap. */
    RtlInitUnicodeString(&KeyName, L"\\Registry\\Machine\\HARDWARE\\DEVICEMAP");
    InitializeObjectAttributes(&Attributes, &KeyName,
                               OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                               NULL, NULL);
    Status = NtCreateKey(&DeviceMap, KEY_CREATE_SUB_KEY, &Attributes, 0, NULL,
                         REG_OPTION_VOLATILE, NULL);
    if (!NT_SUCCESS(Status))
        return Status;

    RtlInitUnicodeString(&KeyName, L"VIDEO");
    InitializeObjectAttributes(&Attributes, &KeyName,
                               OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                               DeviceMap, NULL);
    Status = NtCreateKey(&Video, KEY_READ, &Attributes, 0, NULL,
                         REG_OPTION_VOLATILE, NULL);
    if (NT_SUCCESS(Status))
        Status = NtClose(Video);
    CloseStatus = NtClose(DeviceMap);
    return NT_SUCCESS(Status) ? CloseStatus : Status;
}

/* Use the SYSTEM token's HKCU path so the query exercises both the registry
 * symbolic link and the hive mount. */
static NTSTATUS CheckDefaultValue(VOID)
{
    UNICODE_STRING KeyName = RTL_CONSTANT_STRING(
        L"\\Registry\\User\\S-1-5-18\\Control Panel\\Desktop\\WindowMetrics");
    UNICODE_STRING ValueName = RTL_CONSTANT_STRING(L"AppliedDPI");
    OBJECT_ATTRIBUTES Attributes;
    HANDLE Key;
    ULONG Bytes, Dpi;
    union
    {
        KEY_VALUE_PARTIAL_INFORMATION Info;
        UCHAR Buffer[FIELD_OFFSET(KEY_VALUE_PARTIAL_INFORMATION, Data) + sizeof(ULONG)];
    } Value;

    InitializeObjectAttributes(&Attributes, &KeyName,
                               OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                               NULL, NULL);
    NTSTATUS Status = NtOpenKey(&Key, KEY_QUERY_VALUE, &Attributes);
    if (!NT_SUCCESS(Status))
        return Status;

    Status = NtQueryValueKey(Key, &ValueName, KeyValuePartialInformation,
                             Value.Buffer, sizeof(Value.Buffer), &Bytes);
    NTSTATUS CloseStatus = NtClose(Key);
    if (!NT_SUCCESS(Status))
        return Status;
    if (!NT_SUCCESS(CloseStatus))
        return CloseStatus;

    if (Bytes != sizeof(Value.Buffer) || Value.Info.Type != REG_DWORD ||
        Value.Info.DataLength != sizeof(Dpi))
        return STATUS_DATA_ERROR;

    RtlCopyMemory(&Dpi, Value.Buffer + FIELD_OFFSET(KEY_VALUE_PARTIAL_INFORMATION, Data),
                  sizeof(Dpi));
    return Dpi == 96 ? STATUS_SUCCESS : STATUS_DATA_ERROR;
}

int NTAPI RbtMount(PVOID Data, SIZE_T Bytes)
{
    static const WCHAR DefaultPath[] = L"\\Registry\\User\\.Default";
    const HBASE_BLOCK *Header = Data;
    UNICODE_STRING KeyName;
    PCMHIVE Hive;

    /* CMLIB receives no input length. This entry takes only the trusted,
     * pristine mkhive artifact supplied to this instance. */
    if (Bytes < 2 * HBLOCK_SIZE || Header->Length != Bytes - HBLOCK_SIZE ||
        Header->Length % HBLOCK_SIZE || Header->RootCell >= Header->Length ||
        HvGetCellType(Header->RootCell) != Stable)
        return STATUS_REGISTRY_CORRUPT;

    PSECURITY_DESCRIPTOR SecurityDescriptor = RbtInitRegistryRoot();
    NTSTATUS Status = CmpInitializeHive(&Hive, HINIT_MEMORY, HIVE_VOLATILE,
                                       HFILE_TYPE_PRIMARY, Data, NULL, NULL,
                                       NULL, NULL, NULL,
                                       CM_CHECK_REGISTRY_PURGE_VOLATILES);
    if (NT_SUCCESS(Status))
    {
        RtlInitUnicodeString(&KeyName, DefaultPath);
        Status = CmpLinkHiveToMaster(&KeyName, NULL, Hive, FALSE, SecurityDescriptor);
        if (!NT_SUCCESS(Status))
            CmpDestroyHive(Hive);
    }
    if (NT_SUCCESS(Status))
        Status = MountHardwareVideoMap(SecurityDescriptor);
    ExFreePoolWithTag(SecurityDescriptor, TAG_CMSD);
    if (!NT_SUCCESS(Status))
        return Status;

    /* The stock boot sequence permits this one volatile master-hive key. */
    CmpNoVolatileCreates = FALSE;
    BOOLEAN Linked = CmpLinkKeyToHive(L"\\Registry\\User\\S-1-5-18", DefaultPath);
    CmpNoVolatileCreates = TRUE;
    if (!Linked)
        return STATUS_UNSUCCESSFUL;

    Status = CheckDefaultValue();
    if (!NT_SUCCESS(Status))
        return Status;
    /* Bootstrap has not delivered a clock tick yet. The delayed dereference
     * must be pending, not an immediately signalled absolute deadline. */
    if (!CmpDelayDerefKCBTimer.Header.Inserted || CmpDelayDerefKCBTimer.Header.Absolute ||
        CmpDelayDerefKCBTimer.DueTime.QuadPart != 10000000LL * CmpDelayDerefKCBIntervalInSeconds)
        return STATUS_INVALID_DEVICE_STATE;
    return STATUS_SUCCESS;
}
