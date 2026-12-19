#include <ntoskrnl.h>

#define DEVICE_MAP L"\\Registry\\Machine\\HARDWARE\\DEVICEMAP"
#define VIDEO_MAP DEVICE_MAP L"\\VIDEO"
#define ADAPTER_KEY L"\\Registry\\Machine\\System\\CurrentControlSet\\Control\\RbtVideo"

static BOOLEAN registry_status(PCWSTR path, NTSTATUS status)
{
    if (NT_SUCCESS(status)) return TRUE;
    DbgPrint("RBT video registry %S failed: 0x%08lx\n", path, (ULONG)status);
    return FALSE;
}

static NTSTATUS close_key(HANDLE key, NTSTATUS status)
{
    NTSTATUS closed = ZwClose(key);
    return NT_SUCCESS(status) ? closed : status;
}

static NTSTATUS create_key(PHANDLE key, PCWSTR path, ACCESS_MASK access)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attrs;
    RtlInitUnicodeString(&name, path);
    InitializeObjectAttributes(&attrs, &name, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);
    return ZwCreateKey(key, access, &attrs, 0, NULL, REG_OPTION_VOLATILE, NULL);
}

static NTSTATUS set_value(HANDLE key, PCWSTR value, ULONG type, PVOID data, ULONG length)
{
    UNICODE_STRING name;
    RtlInitUnicodeString(&name, value);
    return ZwSetValueKey(key, &name, 0, type, data, length);
}

static NTSTATUS set_adapter(ULONG width, ULONG height)
{
    struct { PCWSTR name; ULONG data; } mode[] = {
        { L"DefaultSettings.XResolution", width },
        { L"DefaultSettings.YResolution", height },
        { L"DefaultSettings.BitsPerPel", 32 },
        { L"DefaultSettings.VRefresh", 60 },
    };
    WCHAR drivers[] = L"framebuf\0"; /* explicit list terminator plus the string's NUL */
    HANDLE key;
    NTSTATUS status = create_key(&key, ADAPTER_KEY, KEY_SET_VALUE);
    if (!NT_SUCCESS(status)) return status;
    for (ULONG i = 0; i < RTL_NUMBER_OF(mode); ++i) {
        status = set_value(key, mode[i].name, REG_DWORD, &mode[i].data, sizeof(mode[i].data));
        if (!NT_SUCCESS(status)) return close_key(key, status);
    }
    return close_key(key, set_value(key, L"InstalledDisplayDrivers", REG_MULTI_SZ,
                                    drivers, sizeof(drivers)));
}

static NTSTATUS check_driver_list(VOID)
{
    const WCHAR expected[] = L"framebuf\0";
    UNICODE_STRING path = RTL_CONSTANT_STRING(ADAPTER_KEY);
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"InstalledDisplayDrivers");
    OBJECT_ATTRIBUTES attrs;
    HANDLE key;
    InitializeObjectAttributes(&attrs, &path, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);
    NTSTATUS status = ZwOpenKey(&key, KEY_QUERY_VALUE, &attrs);
    if (!NT_SUCCESS(status)) return status;

    /* Reopen and verify the type, byte count and both terminators from CM. */
    union {
        KEY_VALUE_PARTIAL_INFORMATION info;
        UCHAR bytes[FIELD_OFFSET(KEY_VALUE_PARTIAL_INFORMATION, Data) + sizeof(expected)];
    } value;
    ULONG length;
    status = ZwQueryValueKey(key, &name, KeyValuePartialInformation, &value, sizeof(value.bytes), &length);
    if (NT_SUCCESS(status) &&
        (length != sizeof(value.bytes) || value.info.Type != REG_MULTI_SZ ||
         value.info.DataLength != sizeof(expected) ||
         RtlCompareMemory(value.bytes + FIELD_OFFSET(KEY_VALUE_PARTIAL_INFORMATION, Data),
                          expected, sizeof(expected)) != sizeof(expected)))
        status = STATUS_DATA_ERROR;
    return close_key(key, status);
}

BOOLEAN NTAPI RbtVideoSettings(ULONG width, ULONG height)
{
    if (!registry_status(ADAPTER_KEY, set_adapter(width, height)) ||
        !registry_status(ADAPTER_KEY, check_driver_list())) return FALSE;

    /* The hosted hardware hive is mounted without ARC hardware discovery. */
    HANDLE key;
    NTSTATUS status = create_key(&key, DEVICE_MAP, KEY_READ);
    if (NT_SUCCESS(status)) status = ZwClose(key);
    if (!registry_status(DEVICE_MAP, status)) return FALSE;

    status = create_key(&key, VIDEO_MAP, KEY_SET_VALUE);
    if (NT_SUCCESS(status)) {
        ULONG maxObjectNumber = 0;
        WCHAR adapter[] = ADAPTER_KEY;
        status = set_value(key, L"MaxObjectNumber", REG_DWORD, &maxObjectNumber, sizeof(maxObjectNumber));
        if (NT_SUCCESS(status))
            status = set_value(key, L"\\Device\\Video0", REG_SZ, adapter, sizeof(adapter));
        status = close_key(key, status);
    }
    return registry_status(VIDEO_MAP, status);
}
