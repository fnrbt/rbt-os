/* POSIX dlopen/dlsym/dlclose/dlerror layer for musl 1.2.5 on rbt-os.
 *
 * Bridges standard POSIX dynamic loading symbols to user/libc/rbt_dl.{h,c} and
 * user/libc/rbt_dl_pal.{h,c}, using strict W^X DualCodeWx -> CodeRx code
 * segments and PrivateRwNx data segments resolved through capability paths
 * (/pkg, /usr/lib, or explicit absolute paths inside the bound VFS namespace).
 *
 * Zero Linux syscalls, zero ambient host paths, zero RWE mappings.
 */
#ifndef RBT_MUSL_DL_H
#define RBT_MUSL_DL_H

#include "rbt_dl_pal.h"

#ifdef __cplusplus
extern "C" {
#endif

/* Contiguous RX+RW shared-object arena constants matching os/pal_probe.fs
 * runtimeMode layout so GCC -fPIC -shared RIP-relative displacements remain
 * exact while keeping RX (DualCodeWx -> CodeRx) and RW (PrivateRwNx) strictly
 * separated with zero RWE pages.
 */
#define RBT_SO_ARENA_BASE      0x0000008015000000ULL
#define RBT_SO_SLOT_COUNT      8U
#define RBT_SO_SLOT_STRIDE     0x00400000ULL /* 4 MiB per slot */
#define RBT_SO_SLOT_RX_BYTES   0x003C0000ULL /* 3.75 MiB (960 pages) */
#define RBT_SO_SLOT_RW_PAGES   64U           /* 256 KiB per slot */

/* Weak hook allowing a host ELF (e.g. generic python3-dyn.elf) to export
 * runtime + libc symbols to dynamically loaded .so modules without patching
 * upstream sources. Return NULL and *out_count = 0 if no table is provided.
 */
const rbt_dl_host_sym_t *rbt_musl_get_host_syms(size_t *out_count);

/* Bind the process-global musl dynamic loader onto a capability POSIX
 * namespace, PAL backend, memory/DualCodeWx vtable, and optional lib_dir.
 * Passing lib_dir == NULL (or "") enables capability namespace lookup across
 * "/pkg", "/usr/lib", and explicit absolute paths inside `posix`.
 * Returns RBT_DL_OK (0) on success or negative RBT_DL_ERR_* on failure.
 */
int rbt_musl_dl_bind(rbt_posix_ctx_t *posix,
                     const rbt_pal_backend_t *pal,
                     const rbt_dl_pal_mem_ops_t *mem,
                     const char *lib_dir);

/* Unbind and reset loader state (intended for tests and teardown). */
void rbt_musl_dl_reset(void);

/* Return the active rbt_dl_ctx_t when bound, or NULL otherwise. */
rbt_dl_ctx_t *rbt_musl_dl_ctx(void);

/* ABI-compatible Dl_info structure for dladdr(). */
typedef struct rbt_dl_info {
    const char *dli_fname;
    void       *dli_fbase;
    const char *dli_sname;
    void       *dli_saddr;
} rbt_dl_info_t;

/* Core implementation entry points (always exported for unit tests without
 * colliding with glibc/ASan's own dlopen/dlsym interceptors on host builds).
 */
void *rbt_musl_dlopen(const char *filename, int flags);
void *rbt_musl_dlsym(void *handle, const char *symbol);
int   rbt_musl_dlclose(void *handle);
char *rbt_musl_dlerror(void);
int   rbt_musl_dladdr(const void *addr, rbt_dl_info_t *info);

#ifndef RBT_PAL_HOST_MOCK
/* Strong POSIX dynamic-loading symbols overriding musl's static stubs. */
void *dlopen(const char *filename, int flags);
void *dlsym(void *handle, const char *symbol);
int   dlclose(void *handle);
char *dlerror(void);
int   dladdr(const void *addr, rbt_dl_info_t *info);
#endif

#ifdef __cplusplus
}
#endif

#endif /* RBT_MUSL_DL_H */
