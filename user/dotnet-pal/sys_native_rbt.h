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

/* Futex-backed 3-state mutex (0=unlocked, 1=locked uncontended, 2=locked contended). */
typedef struct pal_mutex {
    _Alignas(4) uint32_t state;
} pal_mutex_t;

/* Futex-backed sequence-counted condition variable. */
typedef struct pal_cond {
    _Alignas(4) uint32_t seq;
} pal_cond_t;

#define PAL_MUTEX_INITIALIZER  { 0U }
#define PAL_COND_INITIALIZER   { 0U }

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

/* ---- CoreCLR PAL virtual memory (strict W^X) ---- */

void *PalVirtualAlloc(void *lpAddress, size_t dwSize, uint32_t flProtect);
/* Changes page protection over [lpAddress, lpAddress + dwSize).
 * If lpflOldProtect is non-NULL it is cleared to 0 because RBT_SYS_PROTECT_PAGES
 * does not yet report prior protection (tracked as Wave 2 enhancement).
 */
int PalVirtualProtect(void *lpAddress, size_t dwSize, uint32_t flNewProtect, uint32_t *lpflOldProtect);
int PalVirtualFree(void *lpAddress, size_t dwSize);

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

#ifdef __cplusplus
}
#endif

#endif /* SYS_NATIVE_RBT_H */
