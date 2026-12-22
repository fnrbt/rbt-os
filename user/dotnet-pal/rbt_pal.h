/* Freestanding capability-only PAL ABI for ring-3 runtimes on rbt-os.
 *
 * Zero Linux syscalls, zero ambient filesystem paths, zero libc dependency.
 * All memory, threading, TLS, fault upcall, clock, RNG, and package-asset
 * operations go through explicit capability syscalls backed by UmSandbox.
 */
#ifndef RBT_PAL_H
#define RBT_PAL_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Generic ring-3 capability syscall numbers (rbt-os UmSandbox ABI). */
#define RBT_SYS_ALLOC_PAGES           0x1001L
#define RBT_SYS_FREE_PAGES            0x1002L
#define RBT_SYS_PROTECT_PAGES         0x1003L
#define RBT_SYS_SPAWN_THREAD          0x1004L
#define RBT_SYS_EXIT_THREAD           0x1005L
#define RBT_SYS_FUTEX_WAIT            0x1006L
#define RBT_SYS_FUTEX_WAKE            0x1007L
#define RBT_SYS_SET_FS_BASE           0x1008L
#define RBT_SYS_REGISTER_FAULT_UPCALL 0x1009L
#define RBT_SYS_CLOCK_NOW_NS          0x100AL
#define RBT_SYS_GET_RANDOM            0x100BL
#define RBT_SYS_PKG_OPEN_ASSET        0x100CL
#define RBT_SYS_EXIT                  0x100DL
#define RBT_SYS_ALLOC_DUAL_CODE       0x100EL
#define RBT_SYS_WRITE_DUAL_CODE       0x100FL
#define RBT_SYS_SEAL_CODE_RX          0x1010L
#define RBT_SYS_PKG_READ_ASSET        0x1011L
#define RBT_SYS_PKG_CLOSE_ASSET       0x1012L
#define RBT_SYS_WRITE_LOG             0x1013L
#define RBT_SYS_VFS_OPEN              0x1014L
#define RBT_SYS_VFS_READ              0x1015L
#define RBT_SYS_VFS_WRITE             0x1016L
#define RBT_SYS_VFS_STAT              0x1017L
#define RBT_SYS_VFS_CLOSE             0x1018L
#define RBT_SYS_VFS_UNLINK            0x1019L
#define RBT_SYS_VFS_MKDIR             0x101AL
#define RBT_SYS_VFS_LIST              0x101BL
#define RBT_SYS_VFS_REVOKE            0x101CL
#define RBT_SYS_VFS_RENAME            0x101DL
#define RBT_SYS_VFS_TRUNCATE          0x101EL

/* Default initial capability handles passed to the guest sandbox. */
#define RBT_PAL_PKG_CAP_DEFAULT       1ULL
#define RBT_PAL_LOG_CAP_DEFAULT       2ULL
#define RBT_PAL_VFS_CAP_DEFAULT       3ULL
#define RBT_PAL_VFS_CHILD_CAP_DEFAULT 4ULL
#define RBT_PAL_VFS_GC_CAP_DEFAULT    5ULL
#define RBT_PAL_VFS_GEN_DEFAULT       1ULL

/* Capability-scoped VfsScope open rights bits (matching os/vfs_scope.fs). */
#define RBT_VFS_RIGHT_READ            (1U << 0)
#define RBT_VFS_RIGHT_WRITE           (1U << 1)

/* Per-page protection flags matching UmSandbox.PagePerm (strictly NO RWX). */
#define RBT_PROT_NOACCESS             0U
#define RBT_PROT_READONLY             1U
#define RBT_PROT_READWRITE            2U
#define RBT_PROT_EXECREAD             3U

/* Positive error codes stored in the per-thread %fs TLS errno slot.
 * Raw syscall ABI returns negative negated values (-RBT_E*) on failure.
 */
#define RBT_OK                        0
#define RBT_EPERM                     1
#define RBT_ENOENT                    2
#define RBT_EAGAIN                    11
#define RBT_ENOMEM                    12
#define RBT_EACCES                    13
#define RBT_EINVAL                    22
#define RBT_ENOSYS                    38
#define RBT_EREVOKED                  130

/* Maximum per-thread TLS slots stored inline inside rbt_pal_tls_t. */
#define RBT_PAL_TLS_SLOTS             32U

/* Minimal x86-64 thread-local control block pointed to by %fs base (MSR 0xC0000100).
 * Offset 0 holds the SysV self-pointer so `%fs:0` yields `rbt_pal_tls_t *`.
 * Offset 8 holds the thread-local errno slot accessible via `%fs:8`.
 * Inline `slots[]` / `slot_gen[]` back PalTlsAlloc/Get/Set without heap allocations.
 */
typedef struct rbt_pal_tls {
    struct rbt_pal_tls *self;
    int32_t err;
    uint32_t reserved;
    uint64_t user_data;
    void *slots[RBT_PAL_TLS_SLOTS];
    uint32_t slot_gen[RBT_PAL_TLS_SLOTS];
} rbt_pal_tls_t;

typedef void (*rbt_pal_thread_entry_t)(uint64_t arg0);
typedef void (*rbt_pal_fault_upcall_t)(uint64_t fault_va, uint64_t error_code);

/* Thread-local errno accessor backed by `%fs:0`. */
int *rbt_pal_errno(void);

/* Return the current thread's `%fs:0` control block pointer. */
rbt_pal_tls_t *rbt_pal_current_tls(void);

/* Bind `tls` as the current thread's `%fs` base and initialize self-pointer. */
int rbt_pal_init_tls(rbt_pal_tls_t *tls);

/* Low-level `%fs` TLS base setter (MSR 0xC0000100). Accepts 0 or canonical user VA. */
int rbt_pal_set_fs_base(uint64_t fs_base);

/* Memory management (strict W^X: no RWX protection flag exists). */
void *rbt_pal_alloc_pages(uint64_t hint_va, size_t page_count, uint32_t prot);
int rbt_pal_free_pages(void *addr, size_t page_count);
int rbt_pal_protect_pages(void *addr, size_t page_count, uint32_t prot);
/* Extended variant writing the prior protection of the first page into
 * `*out_old_prot` when non-NULL (optional r10 parameter on RBT_SYS_PROTECT_PAGES).
 * `*out_old_prot` is preserved unchanged if protection fails.
 */
int rbt_pal_protect_pages_ex(void *addr, size_t page_count, uint32_t prot, uint32_t *out_old_prot);

/* Multi-thread shared-CR3 lifecycle and futex synchronization. */
int64_t rbt_pal_spawn_thread(rbt_pal_thread_entry_t entry, void *stack_top, uint64_t arg0);
_Noreturn void rbt_pal_exit_thread(int64_t code);
int rbt_pal_futex_wait(uint32_t *word, uint32_t expected, uint64_t timeout_ns);
int64_t rbt_pal_futex_wake(uint32_t *word, uint32_t max_wake);

/* Ring-3 #PF fault upcall registration (for GC write barriers / guard pages). */
int rbt_pal_register_fault_upcall(rbt_pal_fault_upcall_t handler);

/* Monotonic clock and cryptographic entropy from host capability. */
int rbt_pal_clock_now_ns(uint64_t *out_ns);
int rbt_pal_get_random(void *buf, size_t len);

/* Open a content-addressed asset inside an explicit Packages/1 capability handle.
 * Never accepts ambient filesystem paths.
 */
int64_t rbt_pal_pkg_open_asset(uint64_t pkg_cap, uint64_t hash_hi, uint64_t hash_lo, uint64_t *out_size);

/* Read a slice from an opened Packages/1 FrozenBuf asset handle with
 * overflow-free bounds checks. Returns bytes read (0 at EOF) or -1 on error.
 */
int64_t rbt_pal_pkg_read_asset(int64_t asset_handle, uint64_t offset, void *dst, size_t len);

/* Close an opened Packages/1 asset handle and release its FrozenBuf grant.
 * Subsequent reads/closes on the stale handle fail with RBT_ENOENT/RBT_EINVAL.
 */
int rbt_pal_pkg_close_asset(int64_t asset_handle);

/* Dynamic W^X JIT code generation (backed by UmSandbox dual-view regions).
 * Ring-3 PTEs remain strictly RX; writes go through the kernel RW alias until
 * rbt_pal_seal_code_rx performs a one-way transition to immutable CodeRx.
 */
int64_t rbt_pal_alloc_dual_code(uint64_t hint_va, size_t page_count, uint64_t *out_va);
int rbt_pal_write_dual_code(int64_t region_id, uint64_t offset, const void *src, size_t len);
int rbt_pal_seal_code_rx(int64_t region_id);

/* Bounded capability log write (zero ambient stdout).
 * Returns bytes written on success, or -1 with errno set on error.
 */
int64_t rbt_pal_write_log(uint64_t log_cap, const void *buf, size_t len);

/* Syscall ABI stat structure for RBT_SYS_VFS_STAT (16 bytes, little-endian). */
typedef struct rbt_pal_vfs_stat {
    uint32_t is_dir;
    uint32_t reserved;
    int64_t  size;
} rbt_pal_vfs_stat_t;

/* Maximum directory entry name length (matches VfsScope.maxSegmentLen). */
#define RBT_PAL_VFS_NAME_MAX          56U
#define RBT_PAL_VFS_MAX_LIST_ENTRIES  64U

/* Syscall ABI directory entry structure for RBT_SYS_VFS_LIST (80 bytes, LE).
 * `name` is NUL-terminated ASCII (at most RBT_PAL_VFS_NAME_MAX bytes).
 */
typedef struct rbt_pal_vfs_dirent {
    uint32_t is_dir;
    uint32_t name_len;
    int64_t  size;
    char     name[64];
} rbt_pal_vfs_dirent_t;

/* Capability-scoped VfsScope file/dir/revoke syscalls (zero ambient paths).
 * Every operation validates `vfs_cap`, liveness/revocation, path containment,
 * open rights, fd ownership, and bounded buffer lengths in ring-0.
 */
int64_t rbt_pal_vfs_open(uint64_t vfs_cap, const char *rel_path, size_t path_len, uint32_t open_rights);
int64_t rbt_pal_vfs_read(uint64_t vfs_cap, int64_t fd, uint64_t offset, void *dst, size_t len);
int64_t rbt_pal_vfs_write(uint64_t vfs_cap, int64_t fd, uint64_t offset, const void *src, size_t len);
int rbt_pal_vfs_stat(uint64_t vfs_cap, const char *rel_path, size_t path_len, rbt_pal_vfs_stat_t *out_stat);
int rbt_pal_vfs_close(uint64_t vfs_cap, int64_t fd);
int rbt_pal_vfs_unlink(uint64_t vfs_cap, const char *rel_path, size_t path_len);
int rbt_pal_vfs_mkdir(uint64_t vfs_cap, const char *rel_path, size_t path_len);
int64_t rbt_pal_vfs_list(
    uint64_t vfs_cap,
    const char *rel_path,
    size_t path_len,
    rbt_pal_vfs_dirent_t *out_entries,
    size_t max_entries,
    uint64_t *out_total);
int rbt_pal_vfs_revoke(uint64_t vfs_cap);
int rbt_pal_vfs_rename(
    uint64_t vfs_cap,
    const char *old_rel_path,
    size_t old_path_len,
    const char *new_rel_path,
    size_t new_path_len);
int rbt_pal_vfs_truncate(uint64_t vfs_cap, int64_t fd, uint64_t new_size);

/* Terminate the current sandbox. */
_Noreturn void rbt_pal_exit(int64_t code);

#ifdef __cplusplus
}
#endif

#endif /* RBT_PAL_H */
