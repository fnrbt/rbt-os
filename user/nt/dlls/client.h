/* rbtcap.dll client API. Each call opens its device, makes one request and closes.
 * Results are 0 or a failing NTSTATUS, sign-extended to LONGLONG. Outputs are
 * written only on success. Nothing here falls back to another path. Only RbtChoose
 * can lead to a new grant, and the host makes that after the user approves; the rest
 * are decided from grants the calling process already holds. */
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

/* Ask the user, through the host's chooser, for one file to open (save 0) or save
 * (save 1), and wait for the answer. alias and chars are as for RbtEnumPick; the
 * file is then P:\alias. STATUS_CANCELLED (0xC0000120) is the user's cancel.
 * STATUS_INVALID_DEVICE_REQUEST (0xC0000010) means this Picker has no chooser.
 * With a NULL alias and chars 0 nothing is shown and the call always fails; only
 * that last status then says that there is no chooser. */
LONGLONG WINAPI RbtChoose(LONGLONG save, WCHAR *alias, LONGLONG chars);

#ifdef __cplusplus
}
#endif
