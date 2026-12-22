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

/* ---- CoreCLR PAL virtual memory (strict W^X) ---- */

void *PalVirtualAlloc(void *lpAddress, size_t dwSize, uint32_t flProtect);
/* Changes page protection over [lpAddress, lpAddress + dwSize).
 * When lpflOldProtect is non-NULL, receives the real prior protection of the
 * first page via RBT_SYS_PROTECT_PAGES (r10 out-param); preserved on failure.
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
