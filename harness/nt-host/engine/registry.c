#include <ntoskrnl.h>
#include "hive.h"
#include "documents.h"

extern BOOLEAN NTAPI CmpLinkKeyToHive(PCWSTR, PCWSTR);

#define SYSTEM_KEY L"\\Registry\\Machine\\System"
#define SOFTWARE_KEY L"\\Registry\\Machine\\Software"
#define MICROSOFT_KEY SOFTWARE_KEY L"\\Microsoft"
#define WINDOWS_NT_KEY MICROSOFT_KEY L"\\Windows NT"
#define NT_CURRENT_VERSION WINDOWS_NT_KEY L"\\CurrentVersion"
#define CONTROL_SET SYSTEM_KEY L"\\ControlSet001"
#define CURRENT_SET SYSTEM_KEY L"\\CurrentControlSet"
#define DEFAULT_USER L"\\Registry\\User\\.Default"
#define SYSTEM_USER L"\\Registry\\User\\S-1-5-18"
#define PROBE_SUBKEY L"\\Control\\Rbt"

static ULONG boot_identity;
static ULONG loaded_generation;
static BOOLEAN hive_granted;
static PCMHIVE persistent_hives[RbtHiveCount];

static BOOLEAN seed_fonts(ULONG options);

static BOOLEAN registry_status(PCWSTR path, NTSTATUS status)
{
    if (NT_SUCCESS(status)) return TRUE;
    DbgPrint("RBT registry %S failed: 0x%08lx\n", path, (ULONG)status);
    return FALSE;
}

static NTSTATUS close_key(HANDLE key, NTSTATUS status)
{
    NTSTATUS closed = ZwClose(key);
    return NT_SUCCESS(status) ? closed : status;
}

static NTSTATUS create_key(PHANDLE key, PCWSTR path, ULONG options, ACCESS_MASK access)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attrs;
    ULONG disposition;
    RtlInitUnicodeString(&name, path);
    InitializeObjectAttributes(&attrs, &name, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                               NULL, NULL);
    NTSTATUS status = ZwCreateKey(key, access, &attrs, 0, NULL, options, &disposition);
    if (NT_SUCCESS(status) && disposition != REG_CREATED_NEW_KEY)
        return close_key(*key, STATUS_OBJECT_NAME_COLLISION);
    return status;
}

static NTSTATUS make_key(PCWSTR path, ULONG options)
{
    HANDLE key;
    NTSTATUS status = create_key(&key, path, options, KEY_READ);
    return NT_SUCCESS(status) ? ZwClose(key) : status;
}

BOOLEAN NTAPI RbtMountHives(PSECURITY_DESCRIPTOR security)
{
    static const struct { ULONG slot; RBT_HIVE_SLOT storage; PCWSTR path; } mounts[] = {
        { 0, RbtHiveCount, L"\\Registry\\Machine\\Hardware" },
        { 2, RbtSoftwareHive, SOFTWARE_KEY },
        { 3, RbtSystemHive, SYSTEM_KEY },
        { 4, RbtDefaultHive, DEFAULT_USER },
    };
    BOOLEAN result = FALSE;
    NTSTATUS status = RbtLoadHiveSet(boot_identity, persistent_hives, &hive_granted, &loaded_generation);
    if (!NT_SUCCESS(status)) {
        DbgPrint("RBT hive restore failed identity=%lu: 0x%08lx\n", boot_identity, (ULONG)status);
        goto done;
    }

    for (ULONG i = 0; i < RTL_NUMBER_OF(mounts); ++i) {
        UNICODE_STRING path;
        RBT_HIVE_SLOT storage = mounts[i].storage;
        BOOLEAN stable = hive_granted && storage != RbtHiveCount;
        ULONG flags = stable ? 0 : HIVE_VOLATILE;
        PCMHIVE hive = stable ? persistent_hives[storage] : NULL;
        BOOLEAN create = !hive;
        if (create)
            status = CmpInitializeHive(&hive, HINIT_CREATE, flags, HFILE_TYPE_PRIMARY,
                                       NULL, NULL, NULL, NULL, NULL, NULL,
                                       CM_CHECK_REGISTRY_DONT_PURGE_VOLATILES);
        if (NT_SUCCESS(status)) {
            RtlInitUnicodeString(&path, mounts[i].path);
            status = CmpLinkHiveToMaster(&path, NULL, hive, create, security);
        }
        if (!registry_status(mounts[i].path, status)) goto done;
        CmpMachineHiveList[mounts[i].slot].HHiveFlags |= flags;
        CmpMachineHiveList[mounts[i].slot].CmHive = hive;
        if (stable) persistent_hives[storage] = hive;
    }
    result = TRUE;
done:
    ExFreePoolWithTag(security, TAG_CMSD);
    return result;
}

static NTSTATUS set_keyboard_toggles(ULONG options)
{
    static struct { PCWSTR name; WCHAR data[2]; } values[] = {
        { L"Hotkey", L"1" }, { L"Language Hotkey", L"1" }, { L"Layout Hotkey", L"2" },
    };
    HANDLE key;
    NTSTATUS status = create_key(&key, DEFAULT_USER L"\\Keyboard Layout\\Toggle",
                                 options, KEY_SET_VALUE);
    if (!NT_SUCCESS(status)) return status;
    for (ULONG i = 0; i < RTL_NUMBER_OF(values); ++i) {
        UNICODE_STRING name;
        RtlInitUnicodeString(&name, values[i].name);
        status = ZwSetValueKey(key, &name, 0, REG_SZ, values[i].data, sizeof(values[i].data));
        if (!NT_SUCCESS(status)) break;
    }
    return close_key(key, status);
}

static NTSTATUS open_probe(PHANDLE key, ACCESS_MASK access)
{
    UNICODE_STRING path = RTL_CONSTANT_STRING(CURRENT_SET PROBE_SUBKEY);
    OBJECT_ATTRIBUTES attrs;
    InitializeObjectAttributes(&attrs, &path, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);
    return ZwOpenKey(key, access, &attrs);
}

static NTSTATUS verify_dword(HANDLE key, PCWSTR name, ULONG expected)
{
    UNICODE_STRING value_name;
    KEY_VALUE_PARTIAL_INFORMATION value;
    ULONG length, actual;
    const ULONG offset = FIELD_OFFSET(KEY_VALUE_PARTIAL_INFORMATION, Data);
    RtlInitUnicodeString(&value_name, name);
    NTSTATUS status = ZwQueryValueKey(key, &value_name, KeyValuePartialInformation,
                                     &value, sizeof(value), &length);
    if (!NT_SUCCESS(status)) return status;
    if (value.Type != REG_DWORD || value.DataLength != sizeof(actual) ||
        length != offset + sizeof(actual))
        return STATUS_DATA_ERROR;
    RtlCopyMemory(&actual, value.Data, sizeof(actual));
    return actual == expected ? STATUS_SUCCESS : STATUS_DATA_ERROR;
}

static NTSTATUS set_dword(HANDLE key, PCWSTR name, ULONG value)
{
    UNICODE_STRING value_name;
    RtlInitUnicodeString(&value_name, name);
    return ZwSetValueKey(key, &value_name, 0, REG_DWORD, &value, sizeof(value));
}

static NTSTATUS update_probe(ULONG options)
{
    HANDLE key;
    NTSTATUS status;
    if (loaded_generation) {
        if (loaded_generation == MAXULONG) return STATUS_INTEGER_OVERFLOW;
        status = open_probe(&key, KEY_QUERY_VALUE | KEY_SET_VALUE);
        if (!NT_SUCCESS(status)) return status;
        /* Prove both values were recovered before changing either value. */
        status = verify_dword(key, L"Identity", boot_identity);
        if (NT_SUCCESS(status)) status = verify_dword(key, L"BootCount", loaded_generation);
    } else {
        status = create_key(&key, CONTROL_SET PROBE_SUBKEY, options, KEY_SET_VALUE);
        if (!NT_SUCCESS(status)) return status;
        status = set_dword(key, L"Identity", boot_identity);
    }
    if (NT_SUCCESS(status) && hive_granted)
        status = set_dword(key, L"BootCount", loaded_generation + 1);
    return close_key(key, status);
}

BOOLEAN NTAPI RbtInitRegistry(ULONG identity)
{
    boot_identity = identity;
    if (!CmInitSystem1()) return FALSE;

    ULONG options = hive_granted ? REG_OPTION_NON_VOLATILE : REG_OPTION_VOLATILE;
    if (!loaded_generation) {
        static const PCWSTR keys[] = { CONTROL_SET, CONTROL_SET L"\\Control",
                                      DEFAULT_USER L"\\Keyboard Layout" };
        for (ULONG i = 0; i < RTL_NUMBER_OF(keys); ++i)
            if (!registry_status(keys[i], make_key(keys[i], options))) return FALSE;
    }
    if (!CmpLinkKeyToHive(CURRENT_SET, CONTROL_SET)) return FALSE;
    CmpNoVolatileCreates = FALSE;
    BOOLEAN linked = CmpLinkKeyToHive(SYSTEM_USER, DEFAULT_USER);
    CmpNoVolatileCreates = TRUE;
    if (!linked) return FALSE;

    if (!loaded_generation &&
        !registry_status(DEFAULT_USER L"\\Keyboard Layout\\Toggle", set_keyboard_toggles(options))) return FALSE;
    NTSTATUS status = update_probe(options);
    if (!registry_status(CONTROL_SET PROBE_SUBKEY, status)) {
        if (loaded_generation)
            DbgPrint("RBT hive restore failed generation=%lu identity=%lu: 0x%08lx\n",
                     loaded_generation, identity, (ULONG)status);
        return FALSE;
    }

    if (hive_granted) {
        if (!loaded_generation && !seed_fonts(options)) return FALSE;
        DbgPrint("RBT hive loaded generation=%lu identity=%lu\n", loaded_generation, identity);
    }
    return TRUE;
}

typedef struct {
    PCWSTR Name;
    PCWSTR Data;
} RBT_FONT_VALUE;

static NTSTATUS set_font_values(PCWSTR path, ULONG options, const RBT_FONT_VALUE *values, ULONG count)
{
    HANDLE key;
    NTSTATUS status = create_key(&key, path, options, KEY_SET_VALUE);
    if (!NT_SUCCESS(status)) return status;

    for (ULONG i = 0; i < count; ++i) {
        UNICODE_STRING name, data;
        RtlInitUnicodeString(&name, values[i].Name);
        RtlInitUnicodeString(&data, values[i].Data);
        status = ZwSetValueKey(key, &name, 0, REG_SZ, data.Buffer, data.MaximumLength);
        if (!NT_SUCCESS(status)) break;
    }
    return close_key(key, status);
}

static BOOLEAN seed_fonts(ULONG options)
{
    static const PCWSTR parents[] = { MICROSOFT_KEY, WINDOWS_NT_KEY, NT_CURRENT_VERSION };
    static const RBT_FONT_VALUE fonts[] = {
        { L"Tahoma (TrueType)", L"tahoma.ttf" },
        { L"Tahoma Bold (TrueType)", L"tahomabd.ttf" },
        { L"Marlett (TrueType)", L"Marlett.ttf" },
    };
    /* The Latin aliases in ReactOS font.inf resolve to the granted Tahoma. */
    static const RBT_FONT_VALUE substitutes[] = {
        { L"MS Shell Dlg", L"Tahoma" },
        { L"MS Shell Dlg 2", L"Tahoma" },
    };
    static const WCHAR fontsKey[] = NT_CURRENT_VERSION L"\\Fonts";
    static const WCHAR substitutesKey[] = NT_CURRENT_VERSION L"\\FontSubstitutes";

    for (ULONG i = 0; i < RTL_NUMBER_OF(parents); ++i)
        if (!registry_status(parents[i], make_key(parents[i], options))) return FALSE;

    return registry_status(fontsKey, set_font_values(fontsKey, options, fonts, RTL_NUMBER_OF(fonts))) &&
           registry_status(substitutesKey, set_font_values(substitutesKey, options, substitutes,
                                                          RTL_NUMBER_OF(substitutes)));
}

BOOLEAN NTAPI RbtFontSettings(VOID)
{
    return hive_granted || seed_fonts(REG_OPTION_VOLATILE);
}

BOOLEAN NTAPI RbtCheckRegistry(ULONG identity)
{
    /* Reopen through the alias, with neither the original handle nor its data. */
    HANDLE key;
    NTSTATUS status = open_probe(&key, KEY_QUERY_VALUE);
    if (NT_SUCCESS(status)) {
        status = verify_dword(key, L"Identity", identity);
        if (NT_SUCCESS(status) && hive_granted)
            status = verify_dword(key, L"BootCount", loaded_generation + 1);
        status = close_key(key, status);
    }
    return registry_status(CURRENT_SET PROBE_SUBKEY, status);
}

BOOLEAN NTAPI RbtSaveHives(VOID)
{
    if (!hive_granted) return TRUE;
    ULONG generation = loaded_generation + 1;
    NTSTATUS status = RbtSaveDocuments();
    if (NT_SUCCESS(status))
        status = RbtCheckRegistry(boot_identity) ?
            RbtWriteHiveSet(boot_identity, generation, persistent_hives) : STATUS_DATA_ERROR;
    if (!NT_SUCCESS(status)) {
        DbgPrint("RBT hive save failed generation=%lu identity=%lu: 0x%08lx\n",
                 generation, boot_identity, (ULONG)status);
        return FALSE;
    }
    DbgPrint("RBT hive saved generation=%lu identity=%lu\n", generation, boot_identity);
    return TRUE;
}
