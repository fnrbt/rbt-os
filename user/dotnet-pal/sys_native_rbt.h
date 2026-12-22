/* Freestanding capability-backed System.Native + CoreCLR PAL foundation.
 *
 * Layered strictly over user/dotnet-pal/rbt_pal.h: zero Linux syscalls,
 * zero ambient paths, zero libc dependency, strict W^X (no RWX flag).
 */
#ifndef SYS_NATIVE_RBT_H
#define SYS_NATIVE_RBT_H

#include "rbt_pal.h"

#ifdef __cplusplus
extern "C" {
#endif

#define PAL_PAGE_SIZE          4096ULL

/* CoreCLR PAL page protection constants (strictly matching UmSandbox.PagePerm; NO RWX). */
#define PAL_PAGE_NOACCESS      RBT_PROT_NOACCESS
#define PAL_PAGE_READONLY      RBT_PROT_READONLY
#define PAL_PAGE_READWRITE     RBT_PROT_READWRITE
#define PAL_PAGE_EXECUTE_READ  RBT_PROT_EXECREAD

/* CoreCLR PAL virtual memory allocation / free type flags (strict W^X; no RWX). */
#define PAL_MEM_COMMIT         0x00001000U
#define PAL_MEM_RESERVE        0x00002000U
#define PAL_MEM_DECOMMIT       0x00004000U
#define PAL_MEM_RELEASE        0x00008000U

/* Per-reservation tracking bounds (pure BSS, zero heap pointers). */
#define PAL_VM_MAX_RESERVATIONS 32U
#define PAL_VM_MAX_RES_PAGES    256U

/* Capability rights bits matching os/vfs_scope.fs (zero ambient paths). */
#define PAL_VFS_RIGHT_READ        RBT_VFS_RIGHT_READ
#define PAL_VFS_RIGHT_WRITE       RBT_VFS_RIGHT_WRITE
#define PAL_VFS_MAX_SEGMENTS      32U
#define PAL_VFS_MAX_SEGMENT_LEN   56U

/* Capability rights bits for scoped netsvc transports (zero ambient sockets/DNS). */
#define PAL_NET_RIGHT_TCP_CLIENT  (1U << 0)
#define PAL_NET_RIGHT_TCP_LISTEN  (1U << 1)
#define PAL_NET_RIGHT_UDP         (1U << 2)
#define PAL_NET_RIGHT_DNS         (1U << 3)

#define PAL_VFS_CAP_NONE          { 0ULL, 0ULL, 0U, 0U }
#define PAL_NET_CAP_NONE          { 0ULL, 0ULL, 0U, 0U }

/* Capability-scoped VfsScope handle (handle == 0 means ungranted). */
typedef struct pal_vfs_cap {
    uint64_t handle;
    uint64_t generation;
    uint32_t rights;
    uint32_t reserved;
} pal_vfs_cap_t;

/* Capability-scoped netsvc transport handle (handle == 0 means ungranted). */
typedef struct pal_net_cap {
    uint64_t handle;
    uint64_t generation;
    uint32_t rights;
    uint32_t reserved;
} pal_net_cap_t;

/* Minimal System.Native FileStatus mirror for scoped VfsScope stat queries. */
typedef struct pal_vfs_stat {
    uint32_t is_dir;
    uint32_t reserved;
    int64_t  size;
} pal_vfs_stat_t;

/* Scoped VfsScope directory entry mirror matching rbt_pal_vfs_dirent_t. */
typedef struct pal_vfs_dirent {
    uint32_t is_dir;
    uint32_t name_len;
    int64_t  size;
    char     name[64];
} pal_vfs_dirent_t;

/* Capability-scoped descriptor / socket handle. */
typedef int64_t pal_fd_t;

/* Explicit IPv4/IPv6 capability-scoped endpoint (no ambient sockaddr/AF_UNIX). */
typedef struct pal_net_endpoint {
    uint8_t  addr_len;   /* 4 = IPv4, 16 = IPv6 */
    uint8_t  reserved;
    uint16_t port;       /* network byte order */
    uint8_t  addr[16];
} pal_net_endpoint_t;

/* Futex-backed 3-state mutex (0=unlocked, 1=locked uncontended, 2=locked contended). */
typedef struct pal_mutex {
    _Alignas(4) uint32_t state;
} pal_mutex_t;

/* Futex-backed sequence-counted condition variable. */
typedef struct pal_cond {
    _Alignas(4) uint32_t seq;
} pal_cond_t;

/* Futex-backed manual-reset or auto-reset event. */
typedef struct pal_event {
    _Alignas(4) uint32_t signaled;
    uint32_t manual_reset;
} pal_event_t;

#define PAL_MUTEX_INITIALIZER  { 0U }
#define PAL_COND_INITIALIZER   { 0U }
#define PAL_EVENT_INITIALIZER(manual) { 0U, (manual) ? 1U : 0U }

/* Per-thread TLS slot constants (backed inline by rbt_pal_tls_t). */
#define PAL_TLS_INVALID_INDEX  0xFFFFFFFFU
#define PAL_TLS_MAX_SLOTS      RBT_PAL_TLS_SLOTS

/* ---- System.Native entropy and monotonic time ---- */

/* Fill `buffer[0..bufferLength-1]` with cryptographic entropy from RBT_SYS_GET_RANDOM.
 * Chunks requests to <= 4096 bytes per syscall. Returns 0 on success, -1 on error.
 */
int32_t SystemNative_GetCryptographicallySecureRandomBytes(uint8_t *buffer, int32_t bufferLength);

/* Monotonic nanosecond timestamp (matches SystemNative_GetTimestampResolution = 1 GHz).
 * Returns 0 on failure with thread-local errno set.
 */
int64_t SystemNative_GetTimestamp(void);
int64_t SystemNative_GetTimestampResolution(void);

/* ---- CoreCLR PAL virtual memory (strict W^X; GC-segment reserve/commit) ---- */

/* Explicit reserve/commit splitting over NoAccess (reserve) -> RW/RO/RX (commit).
 * `flAllocationType` must be PAL_MEM_RESERVE, PAL_MEM_COMMIT, or both.
 * - PAL_MEM_RESERVE: reserves pages strictly as NoAccess and records bounds.
 * - PAL_MEM_COMMIT: requires an existing reservation fully covering the range;
 *   rejects unreserved/out-of-bounds commits with RBT_EINVAL and exec->RW with RBT_EACCES.
 * - PAL_MEM_RESERVE | PAL_MEM_COMMIT: reserves and commits in one step.
 */
void *PalVirtualAllocEx(void *lpAddress, size_t dwSize, uint32_t flAllocationType, uint32_t flProtect);
void *PalVirtualAlloc(void *lpAddress, size_t dwSize, uint32_t flProtect);
/* Changes page protection over [lpAddress, lpAddress + dwSize).
 * When lpflOldProtect is non-NULL, receives the real prior protection of the
 * first page via RBT_SYS_PROTECT_PAGES (r10 out-param); preserved on failure.
 * Latches per-page exec state permanently inside any matching reservation.
 */
int PalVirtualProtect(void *lpAddress, size_t dwSize, uint32_t flNewProtect, uint32_t *lpflOldProtect);
/* Explicit decommit/release:
 * - PAL_MEM_DECOMMIT: reverts a sub-range within an active reservation to NoAccess
 *   without releasing the reservation (rejects exec pages with RBT_EACCES).
 * - PAL_MEM_RELEASE: releases an entire reservation given its base address
 *   (`dwSize == 0` or exact reservation size). Rejects double-release / partial
 *   release with RBT_EINVAL and any reservation containing exec pages with RBT_EACCES.
 */
int PalVirtualFreeEx(void *lpAddress, size_t dwSize, uint32_t dwFreeType);
int PalVirtualFree(void *lpAddress, size_t dwSize);

/* ---- Capability-scoped VfsScope fd ops & netsvc socket ABI stubs ----
 * Zero ambient paths, zero POSIX open("/..."), zero ambient sockets/DNS.
 * Ungranted/zero-handle/insufficient-right capabilities return -1 with RBT_EPERM;
 * invalid arguments or traversal/absolute paths fail deterministically;
 * granted PalVfs* calls route through RBT_SYS_VFS_* (0x1014..0x101D) backed by
 * os/vfs_scope.fs (PalVfsTruncate still returns RBT_ENOSYS); granted PalNet*
 * calls still return -1 with RBT_ENOSYS until ring-0 netsvc IPC binding.
 */
pal_fd_t PalVfsOpen(const pal_vfs_cap_t *cap, const char *rel_path, uint32_t open_rights);
int64_t PalVfsRead(const pal_vfs_cap_t *cap, pal_fd_t fd, uint64_t offset, void *dst, size_t len);
int64_t PalVfsWrite(const pal_vfs_cap_t *cap, pal_fd_t fd, uint64_t offset, const void *src, size_t len);
int PalVfsStat(const pal_vfs_cap_t *cap, const char *rel_path, pal_vfs_stat_t *out_stat);
int PalVfsClose(const pal_vfs_cap_t *cap, pal_fd_t fd);
int PalVfsUnlink(const pal_vfs_cap_t *cap, const char *rel_path);
int PalVfsMkdir(const pal_vfs_cap_t *cap, const char *rel_path);
int PalVfsRename(const pal_vfs_cap_t *cap, const char *old_rel_path, const char *new_rel_path);
int PalVfsTruncate(const pal_vfs_cap_t *cap, pal_fd_t fd, uint64_t new_size);
int64_t PalVfsList(
    const pal_vfs_cap_t *cap,
    const char *rel_path,
    pal_vfs_dirent_t *out_entries,
    size_t max_entries,
    uint64_t *out_total);
int PalVfsRevoke(const pal_vfs_cap_t *cap);

pal_fd_t PalNetSocket(const pal_net_cap_t *cap, uint32_t kind);
int PalNetConnect(const pal_net_cap_t *cap, pal_fd_t sock, const pal_net_endpoint_t *ep);
int64_t PalNetSend(const pal_net_cap_t *cap, pal_fd_t sock, const void *buf, size_t len);
int64_t PalNetRecv(const pal_net_cap_t *cap, pal_fd_t sock, void *buf, size_t len);
int PalNetClose(const pal_net_cap_t *cap, pal_fd_t sock);
int PalNetResolve(const pal_net_cap_t *cap, const char *hostname, pal_net_endpoint_t *out_ep);

/* ---- CoreCLR PAL threads ---- */

/* Spawn a shared-CR3 worker thread using the caller-provided stack buffer.
 * `stack_size` must be >= PAL_PAGE_SIZE; top-of-stack is 16-byte aligned for SysV ABI.
 * The thread entry is responsible for calling rbt_pal_init_tls() before using errno.
 */
int64_t PalCreateThread(rbt_pal_thread_entry_t entry, void *stack_base, size_t stack_size, uint64_t arg0);

/* ---- Futex-backed mutex and condition variable ---- */

int pal_mutex_init(pal_mutex_t *m);
int pal_mutex_trylock(pal_mutex_t *m);
int pal_mutex_lock(pal_mutex_t *m);
int pal_mutex_unlock(pal_mutex_t *m);

int pal_cond_init(pal_cond_t *c);
int pal_cond_wait(pal_cond_t *c, pal_mutex_t *m);
int pal_cond_signal(pal_cond_t *c);
int pal_cond_broadcast(pal_cond_t *c);

/* ---- Futex-backed manual/auto-reset event primitives ---- */

int pal_event_init(pal_event_t *ev, int manual_reset, int initial_state);
int pal_event_set(pal_event_t *ev);
int pal_event_reset(pal_event_t *ev);
int pal_event_wait(pal_event_t *ev);

/* ---- Capability-scoped Packages/1 & log helpers (no PalGetModuleFileName) ---- */

int64_t PalPkgOpen(uint64_t pkg_cap, uint64_t hash_hi, uint64_t hash_lo, uint64_t *out_size);
int64_t PalPkgRead(int64_t asset_handle, uint64_t offset, void *dst, size_t len);
int PalPkgClose(int64_t asset_handle);
int64_t PalWriteLog(uint64_t log_cap, const void *buf, size_t len);

/* ---- Per-thread TLS slots backed by rbt_pal_tls_t ---- */

uint32_t PalTlsAlloc(void);
int PalTlsFree(uint32_t slot_index);
void *PalTlsGet(uint32_t slot_index);
int PalTlsSet(uint32_t slot_index, void *value);

/* ---- Full-barrier Interlocked* atomics ---- */

int32_t PalInterlockedIncrement32(volatile int32_t *addend);
int32_t PalInterlockedDecrement32(volatile int32_t *addend);
int32_t PalInterlockedExchange32(volatile int32_t *target, int32_t value);
int32_t PalInterlockedCompareExchange32(volatile int32_t *dest, int32_t exchange, int32_t comparand);
int32_t PalInterlockedAdd32(volatile int32_t *addend, int32_t value);

int64_t PalInterlockedIncrement64(volatile int64_t *addend);
int64_t PalInterlockedDecrement64(volatile int64_t *addend);
int64_t PalInterlockedExchange64(volatile int64_t *target, int64_t value);
int64_t PalInterlockedCompareExchange64(volatile int64_t *dest, int64_t exchange, int64_t comparand);
int64_t PalInterlockedAdd64(volatile int64_t *addend, int64_t value);

#ifdef __cplusplus
}
#endif

#endif /* SYS_NATIVE_RBT_H */
