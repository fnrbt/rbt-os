/* Capability-backed PAL bridge for the freestanding ELF64 dynamic loader.
 *
 * Connects user/libc/rbt_dl.{h,c} to user/libc/rbt_posix_pal_adapter.{h,c}
 * and user/dotnet-pal/rbt_pal.h:
 *   - Library resolution goes strictly through the process's capability VFS
 *     namespace (e.g. Packages/1 RO or VfsScope mounted at /usr/lib) using
 *     rbt_posix_open / rbt_posix_fstat / rbt_posix_pread / rbt_posix_close,
 *     with strict path-traversal rejection and read-only opens.
 *   - Code segments use DualCodeWx -> immutable CodeRx via
 *     rbt_pal_alloc_dual_code / rbt_pal_write_dual_code / rbt_pal_seal_code_rx.
 *   - Data segments use RW pages via rbt_pal_alloc_pages(..., RBT_PROT_READWRITE)
 *     and rbt_pal_free_pages.
 *
 * Zero global mutable state, zero heap allocations, zero Linux syscalls.
 * Compiles cleanly both standalone against user/dotnet-pal/rbt_pal.h (no mock
 * define) and under -DRBT_PAL_HOST_MOCK with injected backend callbacks.
 */
#ifndef RBT_DL_PAL_H
#define RBT_DL_PAL_H

#include "rbt_dl.h"
#include "rbt_posix_pal_adapter.h"

#ifdef __cplusplus
extern "C" {
#endif

/* Default capability-namespace library search directory. */
#define RBT_DL_PAL_DEFAULT_LIB_DIR "/usr/lib"

/* Injected PAL memory and DualCodeWx -> CodeRx vtable matching
 * user/dotnet-pal/rbt_pal.h (kept separate from rbt_pal_backend_t so
 * rbt_posix_pal_adapter.h remains untouched).
 */
typedef struct rbt_dl_pal_mem_ops {
    void    *user;
    void   *(*alloc_pages)(void *user, uint64_t hint_va,
                           size_t page_count, uint32_t prot);
    int     (*free_pages)(void *user, void *addr, size_t page_count);
    int64_t (*alloc_dual_code)(void *user, uint64_t hint_va,
                               size_t page_count, uint64_t *out_va);
    int     (*write_dual_code)(void *user, int64_t region_id, uint64_t offset,
                               const void *src, size_t len);
    int     (*seal_code_rx)(void *user, int64_t region_id);
} rbt_dl_pal_mem_ops_t;

/* Returns the direct rbt_pal_* memory/DualCodeWx vtable on ring-3 builds,
 * or NULL when compiled with -DRBT_PAL_HOST_MOCK.
 */
const rbt_dl_pal_mem_ops_t *rbt_dl_pal_default_mem_ops(void);

/* Caller-owned bridge context linking rbt_dl_ops_t to rbt_posix_ctx_t,
 * rbt_pal_backend_t, and rbt_dl_pal_mem_ops_t.
 */
typedef struct rbt_dl_pal_ctx {
    rbt_posix_ctx_t            *posix;
    const rbt_pal_backend_t    *pal;
    const rbt_dl_pal_mem_ops_t *mem;
    char                        lib_dir[RBT_POSIX_PATH_MAX];
    size_t                      lib_dir_len;
} rbt_dl_pal_ctx_t;

/* Initialize a DL-PAL bridge context.
 *   - `posix`: required initialized capability POSIX namespace context.
 *   - `pal`: optional PAL backend (NULL selects rbt_pal_default_backend()).
 *   - `mem`: optional memory/DualCodeWx vtable (NULL selects
 *            rbt_dl_pal_default_mem_ops()).
 *   - `lib_dir`: optional absolute capability-namespace directory
 *                (NULL or "" defaults to RBT_DL_PAL_DEFAULT_LIB_DIR).
 * Returns RBT_DL_OK (0) on success or negative RBT_DL_ERR_* on failure.
 */
int rbt_dl_pal_init(rbt_dl_pal_ctx_t *dl_pal,
                    rbt_posix_ctx_t *posix,
                    const rbt_pal_backend_t *pal,
                    const rbt_dl_pal_mem_ops_t *mem,
                    const char *lib_dir);

/* Return an rbt_dl_ops_t backed by `dl_pal`.
 * If `dl_pal` is NULL, returns a zero-initialized struct that rbt_dl_init()
 * rejects cleanly with RBT_DL_ERR_INVAL.
 */
rbt_dl_ops_t rbt_dl_pal_ops(rbt_dl_pal_ctx_t *dl_pal);

#ifdef __cplusplus
}
#endif

#endif /* RBT_DL_PAL_H */
