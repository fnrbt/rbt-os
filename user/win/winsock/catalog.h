/* The Winsock catalog that ReactOS's stock ws2_32.dll reads during WSAStartup:
 * one transport provider, rbttcp.dll, and no name space providers.
 *
 * registry.c includes this after its key helpers, only with RBT_NT_TCP. ws2_32
 * itself is unchanged. dcatalog.c, dcatitem.c and nscatalo.c define the format. */
#pragma once

#define RBT_SERVICES_KEY CONTROL_SET L"\\Services"
#define RBT_WINSOCK_KEY RBT_SERVICES_KEY L"\\WinSock2"
#define RBT_WINSOCK_PARAMETERS RBT_WINSOCK_KEY L"\\Parameters"
#define RBT_PROTOCOL_CATALOG RBT_WINSOCK_PARAMETERS L"\\Protocol_Catalog9"
#define RBT_NAMESPACE_CATALOG RBT_WINSOCK_PARAMETERS L"\\NameSpace_Catalog5"

#define RBT_TCP_CATALOG_ID 1001 /* The first ID that ws2_32 assigns. */

/* WSAPROTOCOL_INFOW. The kernel headers cannot include winsock2.h. */
typedef struct {
    ULONG ServiceFlags[4];
    ULONG ProviderFlags;
    GUID ProviderId;
    ULONG CatalogEntryId;
    LONG ChainLength;
    ULONG ChainEntries[7];
    LONG Version;
    LONG AddressFamily;
    LONG MaxSockAddr;
    LONG MinSockAddr;
    LONG SocketType;
    LONG Protocol;
    LONG ProtocolMaxOffset;
    LONG NetworkByteOrder;
    LONG SecurityScheme;
    ULONG MessageSize;
    ULONG ProviderReserved;
    WCHAR Name[256];
} RBT_PROTOCOL_INFO;

/* PackedCatalogItem: an ANSI path, then the protocol. */
typedef struct {
    CHAR DllPath[260];
    RBT_PROTOCOL_INFO Info;
} RBT_CATALOG_ITEM;

C_ASSERT(sizeof(RBT_PROTOCOL_INFO) == 628);
C_ASSERT(FIELD_OFFSET(RBT_PROTOCOL_INFO, CatalogEntryId) == 36);
C_ASSERT(FIELD_OFFSET(RBT_PROTOCOL_INFO, Version) == 72);
C_ASSERT(FIELD_OFFSET(RBT_PROTOCOL_INFO, Name) == 116);
C_ASSERT(FIELD_OFFSET(RBT_CATALOG_ITEM, Info) == 260);
C_ASSERT(sizeof(RBT_CATALOG_ITEM) == 888);

/* The provider's sockets are event handles that it registers through
 * WPUModifyIFSHandle. They are not file handles, so ReadFile and WriteFile
 * cannot work on them. XP1_IFS_HANDLES must stay clear: it would promise that,
 * and make ws2_32 offer the provider every handle it does not recognize.
 * XP1_GRACEFUL_CLOSE is clear too, as the transport cannot close one direction. */
static const RBT_CATALOG_ITEM rbt_tcp_item = {
    /* volume.c publishes every private DLL in this directory. */
    .DllPath = "C:\\ReactOS\\System32\\rbttcp.dll",
    .Info = {
        .ServiceFlags = { 0x00000002 | 0x00000004 }, /* XP1_GUARANTEED_DELIVERY, XP1_GUARANTEED_ORDER */
        .ProviderFlags = 0x00000008,                 /* PFL_MATCHES_PROTOCOL_ZERO */
        .ProviderId = { 0x7c1d5e92, 0x3b0f, 0x4a68, { 0x9d, 0x47, 0x52, 0xb1, 0xc0, 0xe8, 0xf6, 0xa3 } },
        .CatalogEntryId = RBT_TCP_CATALOG_ID,
        .ChainLength = 1,                            /* BASE_PROTOCOL */
        .Version = 2,
        .AddressFamily = 2,                          /* AF_INET */
        .MaxSockAddr = 16,                           /* sizeof(struct sockaddr_in) */
        .MinSockAddr = 16,
        .SocketType = 1,                             /* SOCK_STREAM */
        .Protocol = 6,                               /* IPPROTO_TCP */
        /* BIGENDIAN, SECURITY_PROTOCOL_NONE and a stream's message size are 0. */
        .Name = L"RBT TCP/IPv4",
    },
};

typedef struct {
    PCWSTR Name;
    ULONG Type;
    const VOID *Data;
    ULONG Length;
} RBT_CATALOG_VALUE;

#define RBT_CATALOG_DATA(name, type, data) { name, type, &(data), sizeof(data) }

/* Create one volatile key, which must not exist yet, and its values. */
static NTSTATUS create_catalog_key(PCWSTR path, const RBT_CATALOG_VALUE *values, ULONG count)
{
    HANDLE key;
    NTSTATUS status = create_key(&key, path, REG_OPTION_VOLATILE, KEY_SET_VALUE);
    if (!NT_SUCCESS(status)) return status;
    for (ULONG i = 0; i < count; ++i) {
        UNICODE_STRING name;
        RtlInitUnicodeString(&name, values[i].Name);
        status = ZwSetValueKey(key, &name, 0, values[i].Type, (PVOID)values[i].Data, values[i].Length);
        if (!NT_SUCCESS(status)) break;
    }
    return close_key(key, status);
}

/* Publish the catalog for this boot only. Every key is volatile, so no
 * checkpoint keeps a provider that a later boot may not carry.
 *
 * An existing WinSock2 key can only come from a persistent hive. Neither replace
 * it nor merge with it: report the collision and return FALSE, which ends boot. */
static BOOLEAN publish_winsock_catalog(VOID)
{
    static const WCHAR version[] = L"2.2";
    static const WCHAR protocolName[] = L"Protocol_Catalog9";
    static const WCHAR namespaceName[] = L"NameSpace_Catalog5";
    static const ULONG zero = 0, one = 1, nextId = RBT_TCP_CATALOG_ID + 1;

    static const RBT_CATALOG_VALUE parameters[] = {
        RBT_CATALOG_DATA(L"WinSock_Registry_Version", REG_SZ, version),
        RBT_CATALOG_DATA(L"Current_Protocol_Catalog", REG_SZ, protocolName),
        RBT_CATALOG_DATA(L"Current_NameSpace_Catalog", REG_SZ, namespaceName),
    };
    /* ws2_32 takes a serial number of 0 to mean that it is up to date. */
    static const RBT_CATALOG_VALUE protocols[] = {
        RBT_CATALOG_DATA(L"Num_Catalog_Entries", REG_DWORD, one),
        RBT_CATALOG_DATA(L"Next_Catalog_Entry_ID", REG_DWORD, nextId),
        RBT_CATALOG_DATA(L"Serial_Access_Num", REG_DWORD, one),
    };
    static const RBT_CATALOG_VALUE item[] = {
        RBT_CATALOG_DATA(L"PackedCatalogItem", REG_BINARY, rbt_tcp_item),
    };
    static const RBT_CATALOG_VALUE namespaces[] = {
        RBT_CATALOG_DATA(L"Num_Catalog_Entries", REG_DWORD, zero),
        RBT_CATALOG_DATA(L"Serial_Access_Num", REG_DWORD, one),
    };
    /* Parents first. Entry names are 12-digit indices from 1, not catalog IDs. */
    static const struct {
        PCWSTR Path;
        const RBT_CATALOG_VALUE *Values;
        ULONG Count;
    } keys[] = {
        { RBT_WINSOCK_KEY, NULL, 0 },
        { RBT_WINSOCK_PARAMETERS, parameters, RTL_NUMBER_OF(parameters) },
        { RBT_PROTOCOL_CATALOG, protocols, RTL_NUMBER_OF(protocols) },
        { RBT_PROTOCOL_CATALOG L"\\Catalog_Entries", NULL, 0 },
        { RBT_PROTOCOL_CATALOG L"\\Catalog_Entries\\000000000001", item, RTL_NUMBER_OF(item) },
        { RBT_NAMESPACE_CATALOG, namespaces, RTL_NUMBER_OF(namespaces) },
        { RBT_NAMESPACE_CATALOG L"\\Catalog_Entries", NULL, 0 },
    };

    /* Services is shared by all drivers and services, so it may exist. */
    NTSTATUS status = make_key(RBT_SERVICES_KEY, REG_OPTION_VOLATILE);
    if (status != STATUS_OBJECT_NAME_COLLISION && !registry_status(RBT_SERVICES_KEY, status)) return FALSE;
    for (ULONG i = 0; i < RTL_NUMBER_OF(keys); ++i)
        if (!registry_status(keys[i].Path, create_catalog_key(keys[i].Path, keys[i].Values, keys[i].Count)))
            return FALSE;
    return TRUE;
}
