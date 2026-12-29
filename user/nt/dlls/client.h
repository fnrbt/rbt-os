/* rbtcap.dll client API. Each call opens its device, makes one request and closes.
 * Results are 0 or a failing NTSTATUS, sign-extended to LONGLONG. Outputs are
 * written only on success. Nothing here creates a grant or falls back to another
 * path: the kernel decides from grants the calling process already holds. */
#pragma once

#include <windows.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct {
    ULONG Version;
    ULONG GrantId;
    ULONG_PTR OwnerPid;
    ULONG AllowedIoctlMask;
    WCHAR Service[32];
} RBTCAP_CLIENT_INFO;

/* Interrupt time in milliseconds, through the Clock service. */
LONGLONG WINAPI RbtClock(ULONGLONG *milliseconds);

/* Describe the caller's Clock grant. bytes must be sizeof(RBTCAP_CLIENT_INFO). */
LONGLONG WINAPI RbtInfo(RBTCAP_CLIENT_INFO *info, LONGLONG bytes);

/* Write 1..256 bytes, without NULs, to the kernel log through the Clock service.
 * A Clock grant without the log right gives STATUS_ACCESS_DENIED. */
LONGLONG WINAPI RbtLog(const char *text, LONGLONG bytes);

/* Check that the process already holds a grant for a bare alias (no path).
 * chars is 1..63 and excludes any NUL; save is 0 or 1. */
LONGLONG WINAPI RbtPick(WCHAR *alias, LONGLONG chars, LONGLONG save);

/* Name one of the process's own live grants. ordinal is 0..16; start at 0 and
 * count up until STATUS_NO_MORE_ENTRIES (0x8000001A). chars is the capacity of
 * alias in WCHARs, at least 64; exactly 64 are written, NUL terminated and zero
 * padded. Revocation renumbers later grants, so ordinals are not identities. */
LONGLONG WINAPI RbtEnumPick(LONGLONG ordinal, WCHAR *alias, LONGLONG chars);

#ifdef __cplusplus
}
#endif
