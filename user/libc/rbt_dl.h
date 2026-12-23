/* Freestanding, strict-W^X ELF64 (ET_DYN / EM_X86_64) dynamic loader.
 *
 * Design constraints:
 *   - Strict C11, zero hosted libc dependencies (only stdbool/stddef/stdint).
 *   - Zero ambient host paths and zero global mutable state; all state lives
 *     inside caller-owned rbt_dl_ctx_t.
 *   - Capability-backed backend (rbt_dl_ops_t) resolves libraries through
 *     Packages/1 or VfsScope capabilities and manages DualCodeWx -> CodeRx
 *     and PrivateRwNx allocations.
 *   - Strict W^X: any PT_LOAD with both PF_W and PF_X is rejected. Code
 *     segments are allocated via alloc_dual_code, written via write_dual_code
 *     (including pre-seal relocations if needed), and permanently sealed via
 *     seal_code_rx before DT_INIT or returning a handle.
 */
#ifndef RBT_DL_H
#define RBT_DL_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Static table limits (no dynamic heap allocation inside rbt_dl.c). */
#define RBT_DL_PAGE_SIZE       4096U
#define RBT_DL_MAX_MODS        16U
#define RBT_DL_MAX_SEGS        8U
#define RBT_DL_MAX_NEEDED      8U
#define RBT_DL_MAX_PHDRS       64U
#define RBT_DL_NAME_MAX        128U
#define RBT_DL_ERR_MAX         160U
#define RBT_DL_MAX_DEPTH       16U
#define RBT_DL_MAX_SYMS_SCAN   65536U
#define RBT_DL_MAX_DYN_ENTRIES 512U
#define RBT_DL_MAX_FILE_SIZE   (64ULL * 1024ULL * 1024ULL)

/* Standard error codes (negative values returned by helpers where applicable). */
#define RBT_DL_OK              0
#define RBT_DL_ERR_INVAL       (-22)
#define RBT_DL_ERR_NOENT       (-2)
#define RBT_DL_ERR_NOMEM       (-12)
#define RBT_DL_ERR_ACCES       (-13)
#define RBT_DL_ERR_LOOP        (-40)
#define RBT_DL_ERR_FORMAT      (-8)
#define RBT_DL_ERR_RELOC       (-84)

/* Injected host symbol entry for resolving imports against the runtime/PAL. */
typedef struct rbt_dl_host_sym {
    const char *name;
    uint64_t    addr;
} rbt_dl_host_sym_t;

/* Capability-backed library & W^X memory backend.
 *
 * Required callbacks (must be non-NULL):
 *   - open_lib, read_lib, close_lib
 *   - alloc_dual_code, write_dual_code, seal_code_rx
 *   - alloc_data, free_data
 *
 * Optional callbacks (may be NULL in zero-initialized structs):
 *   - free_dual_code: rollback-only cleanup for UNSEALED DualCodeWx regions
 *     when a load fails before seal_code_rx. Never called on sealed CodeRx.
 *   - write_data / read_data / read_code: used to access segment pages when
 *     returned VAs are not directly addressable in the caller's address space
 *     (e.g. mocked guest VAs). When NULL, rbt_dl.c accesses directly through
 *     (uintptr_t)va.
 *   - invoke_init / invoke_fini: called for validated DT_INIT / DT_INIT_ARRAY
 *     (forward) and DT_FINI_ARRAY (reverse) / DT_FINI VAs.
 *     When NULL, init/fini VAs are validated and recorded without jumping
 *     directly to potentially unmapped mock addresses.
 *   - is_builtin_soname: optional predicate identifying SONAMEs satisfied
 *     directly by the host symbol table (e.g. libc.musl-x86_64.so.1). When
 *     true for a DT_NEEDED entry, no .so file is opened.
 *
 * All callbacks returning int use 0 for success and negative values for error.
 */
typedef struct rbt_dl_ops {
    void *ctx;

    int (*open_lib)(void *ctx, const char *soname,
                    uint64_t *out_size, uint64_t *out_handle);
    int (*read_lib)(void *ctx, uint64_t handle, uint64_t offset,
                    void *dst, size_t len);
    int (*close_lib)(void *ctx, uint64_t handle);

    int (*alloc_dual_code)(void *ctx, uint64_t page_count,
                           uint64_t *out_region_id, uint64_t *out_rx_va);
    int (*write_dual_code)(void *ctx, uint64_t region_id, uint64_t offset,
                           const void *src, size_t len);
    int (*read_code)(void *ctx, uint64_t region_id, uint64_t offset,
                     void *dst, size_t len);
    int (*seal_code_rx)(void *ctx, uint64_t region_id);
    int (*free_dual_code)(void *ctx, uint64_t region_id);

    int (*alloc_data)(void *ctx, uint64_t page_count, uint64_t *out_va);
    int (*free_data)(void *ctx, uint64_t va, uint64_t page_count);
    int (*protect_ro)(void *ctx, uint64_t va, uint64_t page_count);

    int (*write_data)(void *ctx, uint64_t va, uint64_t offset,
                      const void *src, size_t len);
    int (*read_data)(void *ctx, uint64_t va, uint64_t offset,
                     void *dst, size_t len);

    void (*invoke_init)(void *ctx, uint64_t va);
    void (*invoke_fini)(void *ctx, uint64_t va);

    bool (*is_builtin_soname)(void *ctx, const char *soname);
} rbt_dl_ops_t;

typedef struct rbt_dl_seg {
    uint64_t vaddr_start;
    uint64_t vaddr_end;
    uint64_t p_vaddr;
    uint64_t p_offset;
    uint64_t p_filesz;
    uint64_t p_memsz;
    uint64_t mapped_va;
    uint64_t page_count;
    uint64_t region_id;
    uint32_t p_flags;
    bool     is_code;
    bool     is_ro;
    bool     is_writable;
    bool     sealed;
    bool     allocated;
} rbt_dl_seg_t;

typedef enum rbt_dl_mod_state {
    RBT_DL_MOD_FREE    = 0,
    RBT_DL_MOD_LOADING = 1,
    RBT_DL_MOD_LOADED  = 2,
    RBT_DL_MOD_CLOSING = 3
} rbt_dl_mod_state_t;

typedef struct rbt_dl_mod {
    rbt_dl_mod_state_t state;
    char               name[RBT_DL_NAME_MAX];
    char               soname[RBT_DL_NAME_MAX];
    uint32_t           refcount;

    rbt_dl_seg_t       segs[RBT_DL_MAX_SEGS];
    uint32_t           seg_count;

    int32_t            deps[RBT_DL_MAX_NEEDED];
    uint32_t           dep_count;

    uint64_t           strtab_vaddr;
    uint64_t           strsz;
    uint64_t           symtab_vaddr;
    uint64_t           hash_vaddr;
    uint64_t           gnu_hash_vaddr;
    uint64_t           rela_vaddr;
    uint64_t           relasz;
    uint64_t           jmprel_vaddr;
    uint64_t           pltrelsz;
    uint64_t           init_va;
    uint64_t           fini_va;
    uint64_t           init_array_vaddr;
    uint64_t           init_arraysz;
    uint64_t           fini_array_vaddr;
    uint64_t           fini_arraysz;
    uint64_t           tls_modid;
    uint64_t           tls_vaddr;
    uint64_t           tls_filesz;
    uint64_t           tls_memsz;
    uint64_t           tls_align;
    uint64_t           load_bias;
    uint64_t           phdr_vaddr;
    uint16_t           phnum;
    uint16_t           phentsize;
    uint32_t           sym_count;
    bool               has_strtab;
    bool               has_strsz;
    bool               has_symtab;
    bool               has_hash;
    bool               has_gnu_hash;
    bool               has_rela;
    bool               has_jmprel;
    bool               has_init_array;
    bool               has_fini_array;
    bool               has_tls;
} rbt_dl_mod_t;

/* ABI-compatible dl_phdr_info layout for rbt_dl_iterate_phdr / dl_iterate_phdr. */
typedef struct rbt_dl_phdr_info {
    uint64_t    dlpi_addr;
    const char *dlpi_name;
    const void *dlpi_phdr;
    uint16_t    dlpi_phnum;
    uint64_t    dlpi_adds;
    uint64_t    dlpi_subs;
    uint64_t    dlpi_tls_modid;
    void       *dlpi_tls_data;
} rbt_dl_phdr_info_t;

typedef int (*rbt_dl_phdr_cb_t)(const rbt_dl_phdr_info_t *info,
                                size_t size, void *data);

typedef void *rbt_dl_handle_t;

typedef struct rbt_dl_ctx {
    rbt_dl_ops_t              ops;
    const rbt_dl_host_sym_t  *host_syms;
    size_t                    host_sym_count;
    rbt_dl_mod_t              mods[RBT_DL_MAX_MODS];
    uint32_t                  load_depth;
    uint64_t                  next_tls_modid;
    uint64_t                  mods_added;
    uint64_t                  mods_removed;
    bool                      has_error;
    char                      last_error[RBT_DL_ERR_MAX];
} rbt_dl_ctx_t;

/* Initialize a loader context with injected capability backend and optional
 * host symbol table (may be NULL with host_sym_count == 0).
 * Returns RBT_DL_OK (0) on success or negative RBT_DL_ERR_* on failure.
 */
int rbt_dl_init(rbt_dl_ctx_t *ctx,
                const rbt_dl_ops_t *ops,
                const rbt_dl_host_sym_t *host_syms,
                size_t host_sym_count);

/* Load (or increment refcount on) an ELF64 ET_DYN x86-64 shared object by
 * capability-resolved soname. Returns NULL on error and sets rbt_dl_error().
 */
rbt_dl_handle_t rbt_dl_open(rbt_dl_ctx_t *ctx, const char *soname);

/* Bounds-checked symbol lookup within handle and its DT_NEEDED dependencies.
 * Uses DT_HASH, DT_GNU_HASH, or segment-bounded DT_SYMTAB linear scan.
 * Returns mapped runtime VA on success, or NULL with rbt_dl_error() set.
 */
void *rbt_dl_sym(rbt_dl_ctx_t *ctx, rbt_dl_handle_t handle, const char *symbol);

/* Decrement refcount on handle. When refcount reaches 0, invokes fini (if
 * hook is set), releases RW/RO data pages via free_data, drops dependency
 * refs, and clears the module slot. Sealed CodeRx regions are never freed.
 * Returns RBT_DL_OK (0) on success or negative RBT_DL_ERR_* on failure.
 */
int rbt_dl_close(rbt_dl_ctx_t *ctx, rbt_dl_handle_t handle);

/* Return and clear the last error message (POSIX dlerror() semantics).
 * Returns NULL if no error is pending.
 */
const char *rbt_dl_error(rbt_dl_ctx_t *ctx);

/* Iterate all currently loaded modules in dl_iterate_phdr style.
 * Stops early and returns the callback's non-zero return value if any.
 */
int rbt_dl_iterate_phdr(const rbt_dl_ctx_t *ctx,
                        rbt_dl_phdr_cb_t callback,
                        void *data);

/* Locate a loaded module owning PT_TLS module ID `modid`.
 * Returns NULL if no loaded module matches.
 */
const rbt_dl_mod_t *rbt_dl_find_tls_mod(const rbt_dl_ctx_t *ctx,
                                        uint64_t modid);

/* Copy `len` bytes from a loaded module's segment covering `vaddr` using the
 * backend's read_code / read_data callbacks (or direct memory read if NULL).
 */
int rbt_dl_read_mod_vaddr(const rbt_dl_ctx_t *ctx,
                          const rbt_dl_mod_t *mod,
                          uint64_t vaddr,
                          void *dst,
                          size_t len);

#ifdef __cplusplus
}
#endif

#endif /* RBT_DL_H */
