#include <ntoskrnl.h>
#include "hive.h"
#if RBT_NT_XAUDIO2_7
#include "volume.h"
#endif

extern BOOLEAN NTAPI CmpLinkKeyToHive(PCWSTR, PCWSTR);

#define SYSTEM_KEY L"\\Registry\\Machine\\System"
#define SOFTWARE_KEY L"\\Registry\\Machine\\Software"
#define MICROSOFT_KEY SOFTWARE_KEY L"\\Microsoft"
#define WINDOWS_NT_KEY MICROSOFT_KEY L"\\Windows NT"
#define NT_CURRENT_VERSION WINDOWS_NT_KEY L"\\CurrentVersion"
#define CONTROL_SET SYSTEM_KEY L"\\ControlSet001"
#define CURRENT_SET SYSTEM_KEY L"\\CurrentControlSet"
#define PROFILES_KEY CONTROL_SET L"\\Hardware Profiles"
#define PROFILE_KEY PROFILES_KEY L"\\0001"
#define CLASSES_KEY SOFTWARE_KEY L"\\Classes"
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

#if RBT_NT_TCP
#include "catalog.h" /* Staged from user/win/winsock. Uses the helpers above. */
#else
/* Publish an empty volatile WinSock2 catalog so stock ws2_32.dll WSAStartup()
 * succeeds under read-only external registry policy without needing NtCreateKey. */
static BOOLEAN publish_empty_winsock_catalog(VOID)
{
    static const WCHAR version[] = L"2.2";
    static const WCHAR protocolName[] = L"Protocol_Catalog9";
    static const WCHAR namespaceName[] = L"NameSpace_Catalog5";
    static const ULONG zero = 0, one = 1, nextId = 1001;
    NTSTATUS st = make_key(CONTROL_SET L"\\Services", REG_OPTION_VOLATILE);
    if (st != STATUS_OBJECT_NAME_COLLISION && !registry_status(CONTROL_SET L"\\Services", st)) return FALSE;
    st = make_key(CONTROL_SET L"\\Services\\WinSock2", REG_OPTION_VOLATILE);
    if (st != STATUS_OBJECT_NAME_COLLISION && !registry_status(CONTROL_SET L"\\Services\\WinSock2", st)) return FALSE;

    HANDLE key;
    st = create_key(&key, CONTROL_SET L"\\Services\\WinSock2\\Parameters", REG_OPTION_VOLATILE, KEY_SET_VALUE);
    if (NT_SUCCESS(st)) {
        UNICODE_STRING n1 = RTL_CONSTANT_STRING(L"WinSock_Registry_Version");
        UNICODE_STRING n2 = RTL_CONSTANT_STRING(L"Current_Protocol_Catalog");
        UNICODE_STRING n3 = RTL_CONSTANT_STRING(L"Current_NameSpace_Catalog");
        ZwSetValueKey(key, &n1, 0, REG_SZ, (PVOID)version, sizeof(version));
        ZwSetValueKey(key, &n2, 0, REG_SZ, (PVOID)protocolName, sizeof(protocolName));
        ZwSetValueKey(key, &n3, 0, REG_SZ, (PVOID)namespaceName, sizeof(namespaceName));
        ZwClose(key);
    } else if (st != STATUS_OBJECT_NAME_COLLISION) return registry_status(L"WinSock2\\Parameters", st);

    st = create_key(&key, CONTROL_SET L"\\Services\\WinSock2\\Parameters\\Protocol_Catalog9", REG_OPTION_VOLATILE, KEY_SET_VALUE);
    if (NT_SUCCESS(st)) {
        UNICODE_STRING n1 = RTL_CONSTANT_STRING(L"Num_Catalog_Entries");
        UNICODE_STRING n2 = RTL_CONSTANT_STRING(L"Next_Catalog_Entry_ID");
        UNICODE_STRING n3 = RTL_CONSTANT_STRING(L"Serial_Access_Num");
        ZwSetValueKey(key, &n1, 0, REG_DWORD, (PVOID)&zero, sizeof(zero));
        ZwSetValueKey(key, &n2, 0, REG_DWORD, (PVOID)&nextId, sizeof(nextId));
        ZwSetValueKey(key, &n3, 0, REG_DWORD, (PVOID)&one, sizeof(one));
        ZwClose(key);
    } else if (st != STATUS_OBJECT_NAME_COLLISION) return registry_status(L"Protocol_Catalog9", st);

    st = make_key(CONTROL_SET L"\\Services\\WinSock2\\Parameters\\Protocol_Catalog9\\Catalog_Entries", REG_OPTION_VOLATILE);
    if (st != STATUS_OBJECT_NAME_COLLISION && !registry_status(L"Protocol_Catalog9\\Catalog_Entries", st)) return FALSE;

    st = create_key(&key, CONTROL_SET L"\\Services\\WinSock2\\Parameters\\NameSpace_Catalog5", REG_OPTION_VOLATILE, KEY_SET_VALUE);
    if (NT_SUCCESS(st)) {
        UNICODE_STRING n1 = RTL_CONSTANT_STRING(L"Num_Catalog_Entries");
        UNICODE_STRING n2 = RTL_CONSTANT_STRING(L"Serial_Access_Num");
        ZwSetValueKey(key, &n1, 0, REG_DWORD, (PVOID)&zero, sizeof(zero));
        ZwSetValueKey(key, &n2, 0, REG_DWORD, (PVOID)&one, sizeof(one));
        ZwClose(key);
    } else if (st != STATUS_OBJECT_NAME_COLLISION) return registry_status(L"NameSpace_Catalog5", st);

    st = make_key(CONTROL_SET L"\\Services\\WinSock2\\Parameters\\NameSpace_Catalog5\\Catalog_Entries", REG_OPTION_VOLATILE);
    if (st != STATUS_OBJECT_NAME_COLLISION && !registry_status(L"NameSpace_Catalog5\\Catalog_Entries", st)) return FALSE;
    return TRUE;
}
#endif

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
    /* Advapi opens these backing keys for HKCR and HKCC. Populate missing
     * branches on older disks too, without replacing existing class data.
     * Only the current-profile alias is volatile, like CurrentControlSet. */
    static const PCWSTR branches[] = {
        CLASSES_KEY, CLASSES_KEY L"\\CLSID",
        PROFILES_KEY, PROFILE_KEY, PROFILE_KEY L"\\Software",
    };
    for (ULONG i = 0; i < RTL_NUMBER_OF(branches); ++i) {
        NTSTATUS status = make_key(branches[i], options);
        if (status != STATUS_OBJECT_NAME_COLLISION && !registry_status(branches[i], status)) return FALSE;
    }
    if (!CmpLinkKeyToHive(PROFILES_KEY L"\\Current", PROFILE_KEY)) return FALSE;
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
#if RBT_NT_TCP
    if (!publish_winsock_catalog()) return FALSE;
#else
    if (!publish_empty_winsock_catalog()) return FALSE;
#endif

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

#if RBT_NT_XAUDIO2_7
#define XAUDIO2_7_CLASS_KEY CLASSES_KEY L"\\CLSID\\{5A508685-A254-4FBA-9B82-9A24B00306AF}"
#define XAUDIO2_7_SERVER_KEY XAUDIO2_7_CLASS_KEY L"\\InprocServer32"

/* RbtStartVolume has already validated every record: names are terminated and
 * unique, and offsets, lengths and image RVAs lie in their windows. */
static BOOLEAN xaudio2_7_staged(VOID)
{
    static const UNICODE_STRING expected = RTL_CONSTANT_STRING(L"xaudio2_7.dll");
    const RBT_MEDIA *media = RBT_BOOT_MEDIA;
    if (media->Count > RBT_FILE_MAX || media->Reserved) return FALSE;
    for (ULONG i = 0; i < media->Count; ++i) {
        const RBT_FILE *file = &media->Files[i];
        ULONG length = 0;
        while (length < RTL_NUMBER_OF(file->Name) && file->Name[length]) ++length;
        if (length == RTL_NUMBER_OF(file->Name)) return FALSE;

        UNICODE_STRING name = { length * sizeof(WCHAR), (length + 1) * sizeof(WCHAR), (PWSTR)file->Name };
        /* A data file has no image RVA. */
        if (RtlEqualUnicodeString(&name, &expected, TRUE))
            return file->ImageRva && file->Length && !file->Reserved;
    }
    return FALSE;
}

/* Register the staged DLL for this boot only, without running its own
 * registration code. The keys are volatile, so no checkpoint keeps a server
 * that a later boot may not carry. A missing DLL or an existing class key
 * returns FALSE, which ends boot.
 *
 * CmpNoVolatileCreates stays TRUE: like the Winsock catalog, these keys are in
 * a mounted hive. Only the SYSTEM_USER link in the master hive needs it clear. */
static BOOLEAN publish_xaudio2_7(VOID)
{
    static const RBT_FONT_VALUE server[] = {
        { L"", L"C:\\ReactOS\\System32\\xaudio2_7.dll" }, /* The default value. */
        { L"ThreadingModel", L"Both" },
    };
    if (!RBT_DESKTOP_BOOT) return TRUE;
    if (!xaudio2_7_staged())
        return registry_status(XAUDIO2_7_SERVER_KEY, STATUS_DLL_NOT_FOUND);
    return registry_status(XAUDIO2_7_CLASS_KEY, make_key(XAUDIO2_7_CLASS_KEY, REG_OPTION_VOLATILE)) &&
           registry_status(XAUDIO2_7_SERVER_KEY,
                           set_font_values(XAUDIO2_7_SERVER_KEY, REG_OPTION_VOLATILE,
                                           server, RTL_NUMBER_OF(server)));
}
#endif

/* boot.c calls this only for a desktop boot, after RbtStartVolume. */
BOOLEAN NTAPI RbtFontSettings(VOID)
{
#if RBT_NT_XAUDIO2_7
    if (!publish_xaudio2_7()) return FALSE;
#endif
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
    NTSTATUS status = RbtCheckRegistry(boot_identity) ?
        RbtWriteHiveSet(boot_identity, generation, persistent_hives) : STATUS_DATA_ERROR;
    if (!NT_SUCCESS(status)) {
        DbgPrint("RBT hive save failed generation=%lu identity=%lu: 0x%08lx\n",
                 generation, boot_identity, (ULONG)status);
        return FALSE;
    }
    DbgPrint("RBT hive saved generation=%lu identity=%lu\n", generation, boot_identity);
    return TRUE;
}
