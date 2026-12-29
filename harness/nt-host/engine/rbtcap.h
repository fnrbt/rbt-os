#pragma once

#define RBTCAP_VERSION     1u
#define RBTCAP_MAX_GRANTS  32u
#define RBTCAP_MAX_FILES   16u
#define RBTCAP_SERVICE_MAX 32u
#define RBTCAP_ALIAS_MAX   64u
#define RBTCAP_LOG_MAX     256u

#define RBTCAP_BIT_INFO    (1u << 0)
#define RBTCAP_BIT_CLOCK   (1u << 1)
#define RBTCAP_BIT_LOG     (1u << 2)

#define IOCTL_RBTCAP_QUERY_INFO CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_RBTCAP_CLOCK_MS   CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_RBTCAP_LOG_WRITE  CTL_CODE(FILE_DEVICE_UNKNOWN, 0x803, METHOD_BUFFERED, FILE_ANY_ACCESS)

typedef struct _RBTCAP_INFO {
    ULONG Version;
    ULONG GrantId;
    ULONG_PTR OwnerPid;
    ULONG AllowedIoctlMask;
    WCHAR Service[RBTCAP_SERVICE_MAX];
} RBTCAP_INFO, *PRBTCAP_INFO;

BOOLEAN NTAPI RbtStartCapDevices(VOID);

NTSTATUS NTAPI RbtCapGrant(PEPROCESS owner,
                           PCWSTR service,
                           ULONG allowedIoctlMask,
                           PULONG outGrantId);
NTSTATUS NTAPI RbtCapRevoke(ULONG grantId);

NTSTATUS NTAPI RbtPowerboxGrant(PEPROCESS owner,
                                PCWSTR alias,
                                const VOID *initial,
                                ULONG size,
                                ULONG capacity,
                                BOOLEAN writable,
                                PULONG outGrantId);
NTSTATUS NTAPI RbtPowerboxRevoke(ULONG grantId);

#ifdef RBT_CAPDLLS
/* Section creation copies a readable grant once. Both calls revalidate the
 * grant, its owner and the open's rights; Size returns
 * STATUS_INVALID_FILE_FOR_SECTION for files on any other device. */
NTSTATUS NTAPI RbtPowerboxSize(PFILE_OBJECT file, PULONG length);
NTSTATUS NTAPI RbtPowerboxRead(PFILE_OBJECT file, PVOID buffer, ULONG length,
                               PIO_STATUS_BLOCK iosb);
#endif

NTSTATUS NTAPI RbtCreateDomainNamespace(PEPROCESS process, PHANDLE outDir);
NTSTATUS NTAPI RbtFormatDomainObjectPath(PEPROCESS process,
                                         PCWSTR leaf,
                                         PUNICODE_STRING outPath,
                                         WCHAR *buf,
                                         ULONG bufChars);

#if RBT_NT_EXTERNAL
/* Render one command buffer into the calling process's own top-level window.
 * The split dispatcher has already checked that cmd..cmd+bytes is client
 * memory, and ticket is that client's current stopped-syscall ticket. */
NTSTATUS NTAPI RbtDesktopRender(ULONG_PTR hwnd,
                                const VOID *cmd,
                                ULONG bytes,
                                ULONG64 ticket);
#endif

BOOLEAN NTAPI RbtProveCapSymbiosis(VOID);
