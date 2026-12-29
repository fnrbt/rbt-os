/* Picker wire format shared by kernel and client. The includer provides CTL_CODE. */
#pragma once

#define RBTCAP_BIT_PICK   (1u << 3)
#define IOCTL_RBTCAP_PICK CTL_CODE(FILE_DEVICE_UNKNOWN, 0x804, METHOD_BUFFERED, FILE_ANY_ACCESS)

/* Alias is NUL terminated and zero padded. The reply is one nonzero ULONG GrantId. */
typedef struct {
    ULONG Save;
    WCHAR Alias[64];
} RBTCAP_PICK;

/* The request is one ULONG: a zero-based ordinal among the calling process's own
 * live grants, never a global slot number. Past the last one the status is
 * STATUS_NO_MORE_ENTRIES. */
#define IOCTL_RBTCAP_ENUM_PICK CTL_CODE(FILE_DEVICE_UNKNOWN, 0x805, METHOD_BUFFERED, FILE_ANY_ACCESS)

/* The reply. Alias is NUL terminated and zero padded. */
typedef struct {
    WCHAR Alias[64];
} RBTCAP_ENUM_PICK;
