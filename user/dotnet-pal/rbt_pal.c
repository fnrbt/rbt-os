/* Freestanding x86-64 capability syscall wrappers for rbt-os ring-3 user processes.
 * Zero Linux syscalls, zero ambient paths, zero libc dependency.
 */
#include "rbt_pal.h"

#ifndef __x86_64__
#error "user/dotnet-pal requires x86-64"
#endif

static inline int64_t rbt_syscall6(
    int64_t nr,
    int64_t a0,
    int64_t a1,
    int64_t a2,
    int64_t a3,
    int64_t a4,
    int64_t a5)
{
    int64_t ret;
    register int64_t r10 __asm__("r10") = a3;
    register int64_t r8  __asm__("r8")  = a4;
    register int64_t r9  __asm__("r9")  = a5;
    __asm__ volatile(
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a0), "S"(a1), "d"(a2), "r"(r10), "r"(r8), "r"(r9)
        : "rcx", "r11", "memory");
    return ret;
}

static inline int64_t rbt_syscall0(int64_t nr) {
    return rbt_syscall6(nr, 0, 0, 0, 0, 0, 0);
}

static inline int64_t rbt_syscall1(int64_t nr, int64_t a0) {
    return rbt_syscall6(nr, a0, 0, 0, 0, 0, 0);
}

static inline int64_t rbt_syscall2(int64_t nr, int64_t a0, int64_t a1) {
    return rbt_syscall6(nr, a0, a1, 0, 0, 0, 0);
}

static inline int64_t rbt_syscall3(int64_t nr, int64_t a0, int64_t a1, int64_t a2) {
    return rbt_syscall6(nr, a0, a1, a2, 0, 0, 0);
}

static inline int64_t rbt_syscall4(int64_t nr, int64_t a0, int64_t a1, int64_t a2, int64_t a3) {
    return rbt_syscall6(nr, a0, a1, a2, a3, 0, 0);
}

static inline int64_t rbt_syscall5(
    int64_t nr, int64_t a0, int64_t a1, int64_t a2, int64_t a3, int64_t a4) {
    return rbt_syscall6(nr, a0, a1, a2, a3, a4, 0);
}

/* Read the current thread's control block pointer via `%fs:0` (SysV TLS self-pointer). */
rbt_pal_tls_t *rbt_pal_current_tls(void) {
    rbt_pal_tls_t *tls;
    __asm__ volatile("movq %%fs:0, %0" : "=r"(tls) : : "memory");
    return tls;
}

#ifdef RBT_PAL_USE_LIBC_ERRNO
extern int *__errno_location(void);

int *rbt_pal_errno(void) {
    return __errno_location();
}

static inline void rbt_set_errno(int err) {
    *__errno_location() = err;
}
#else
/* Read the thread-local errno pointer via `%fs:0` (SysV TLS self-pointer). */
int *rbt_pal_errno(void) {
    return (int *)&rbt_pal_current_tls()->err;
}

static inline void rbt_set_errno(int err) {
    __asm__ volatile("movl %0, %%fs:8" : : "r"(err) : "memory");
}
#endif

static inline int rbt_is_valid_prot(uint32_t prot) {
    return prot <= RBT_PROT_EXECREAD;
}

static inline int rbt_finish_int(int64_t res) {
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return 0;
}

int rbt_pal_set_fs_base(uint64_t fs_base) {
    int64_t res = rbt_syscall1(RBT_SYS_SET_FS_BASE, (int64_t)fs_base);
    if (res < 0) {
        return (int)(-res);
    }
    return RBT_OK;
}

int rbt_pal_init_tls(rbt_pal_tls_t *tls) {
    if (tls == NULL) {
        return RBT_EINVAL;
    }
    tls->self = tls;
    tls->err = 0;
    tls->reserved = 0;
    tls->user_data = 0;
    for (uint32_t i = 0; i < RBT_PAL_TLS_SLOTS; i++) {
        tls->slots[i] = NULL;
        tls->slot_gen[i] = 0U;
    }
    return rbt_pal_set_fs_base((uint64_t)(uintptr_t)tls);
}

void *rbt_pal_alloc_pages(uint64_t hint_va, size_t page_count, uint32_t prot) {
    if (page_count == 0 || !rbt_is_valid_prot(prot)) {
        rbt_set_errno(RBT_EINVAL);
        return NULL;
    }
    int64_t res = rbt_syscall3(
        RBT_SYS_ALLOC_PAGES,
        (int64_t)hint_va,
        (int64_t)page_count,
        (int64_t)prot);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return NULL;
    }
    return (void *)(uintptr_t)(uint64_t)res;
}

int rbt_pal_free_pages(void *addr, size_t page_count) {
    if (addr == NULL || page_count == 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_FREE_PAGES,
        (int64_t)(uintptr_t)addr,
        (int64_t)page_count));
}

int rbt_pal_protect_pages_ex(void *addr, size_t page_count, uint32_t prot, uint32_t *out_old_prot) {
    if (addr == NULL ||
        page_count == 0 ||
        !rbt_is_valid_prot(prot) ||
        (out_old_prot != NULL && (((uintptr_t)out_old_prot & 3U) != 0U))) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall4(
        RBT_SYS_PROTECT_PAGES,
        (int64_t)(uintptr_t)addr,
        (int64_t)page_count,
        (int64_t)prot,
        (int64_t)(uintptr_t)out_old_prot));
}

int rbt_pal_protect_pages(void *addr, size_t page_count, uint32_t prot) {
    return rbt_pal_protect_pages_ex(addr, page_count, prot, NULL);
}

int64_t rbt_pal_spawn_thread(rbt_pal_thread_entry_t entry, void *stack_top, uint64_t arg0) {
    if (entry == NULL || stack_top == NULL || (((uintptr_t)stack_top & 15U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall3(
        RBT_SYS_SPAWN_THREAD,
        (int64_t)(uintptr_t)entry,
        (int64_t)(uintptr_t)stack_top,
        (int64_t)arg0);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

_Noreturn void rbt_pal_exit_thread(int64_t code) {
    (void)rbt_syscall1(RBT_SYS_EXIT_THREAD, code);
    for (;;) {
        __asm__ volatile("ud2");
    }
}

int rbt_pal_futex_wait(uint32_t *word, uint32_t expected, uint64_t timeout_ns) {
    if (word == NULL || (((uintptr_t)word & 3U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall3(
        RBT_SYS_FUTEX_WAIT,
        (int64_t)(uintptr_t)word,
        (int64_t)expected,
        (int64_t)timeout_ns));
}

int64_t rbt_pal_futex_wake(uint32_t *word, uint32_t max_wake) {
    if (word == NULL || (((uintptr_t)word & 3U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall2(
        RBT_SYS_FUTEX_WAKE,
        (int64_t)(uintptr_t)word,
        (int64_t)max_wake);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_register_fault_upcall(rbt_pal_fault_upcall_t handler) {
    if (handler == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(
        RBT_SYS_REGISTER_FAULT_UPCALL,
        (int64_t)(uintptr_t)handler));
}

/* Default RX trampoline placed at the return slot of pushed signal frames.
 * On handler `ret`, %rsp points directly to the 16-byte-aligned rbt_ucontext_t.
 */
__asm__(
    ".text\n"
    ".global rbt_pal_sigreturn_trampoline\n"
    ".type rbt_pal_sigreturn_trampoline, @function\n"
    "rbt_pal_sigreturn_trampoline:\n"
    "    movq %rsp, %rdi\n"
    "    movl $0x1020, %eax\n"
    "    syscall\n"
    "    ud2\n"
    ".size rbt_pal_sigreturn_trampoline, .-rbt_pal_sigreturn_trampoline\n"
);
extern void rbt_pal_sigreturn_trampoline(void);

static inline int rbt_is_supported_signal(int32_t sig) {
    return sig == RBT_SIGILL ||
           sig == RBT_SIGTRAP ||
           sig == RBT_SIGBUS ||
           sig == RBT_SIGFPE ||
           sig == RBT_SIGUSR1 ||
           sig == RBT_SIGSEGV ||
           sig == RBT_SIGUSR2 ||
           sig == RBT_SIGALRM;
}

int rbt_pal_register_sig_handler(
    int32_t sig,
    rbt_pal_sigaction_handler_t handler,
    uint64_t flags,
    uint64_t mask,
    rbt_pal_sigrestorer_t restorer)
{
    if (!rbt_is_supported_signal(sig) || (flags & ~(uint64_t)RBT_SA_SIGINFO) != 0ULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    rbt_pal_sigrestorer_t effective_restorer = restorer;
    if (handler != NULL && effective_restorer == NULL) {
        effective_restorer = rbt_pal_sigreturn_trampoline;
    } else if (handler == NULL) {
        effective_restorer = NULL;
    }
    return rbt_finish_int(rbt_syscall5(
        RBT_SYS_REGISTER_SIG_HANDLER,
        (int64_t)sig,
        (int64_t)(uintptr_t)handler,
        (int64_t)flags,
        (int64_t)mask,
        (int64_t)(uintptr_t)effective_restorer));
}

int rbt_pal_sigreturn(const rbt_ucontext_t *uctx) {
    if (uctx == NULL || (((uintptr_t)uctx & 7U) != 0U)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(
        RBT_SYS_SIGRETURN,
        (int64_t)(uintptr_t)uctx));
}

int rbt_pal_thread_signal(int64_t target_tid, int32_t sig) {
    if (target_tid <= 0 || target_tid > (int64_t)INT32_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    if (sig != 0 && !rbt_is_supported_signal(sig)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_THREAD_SIGNAL,
        target_tid,
        (int64_t)sig));
}

int rbt_pal_pipe_map(uint64_t pipe_cap, uint64_t *out_va, uint64_t *out_bytes) {
    if (pipe_cap == 0ULL || out_va == NULL || out_bytes == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall3(
        RBT_SYS_PIPE_MAP,
        (int64_t)pipe_cap,
        (int64_t)(uintptr_t)out_va,
        (int64_t)(uintptr_t)out_bytes));
}

int rbt_pal_surface_map(uint64_t surface_cap, rbt_pal_surface_info_t *out_info) {
    if (surface_cap == 0ULL || out_info == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_SURFACE_MAP,
        (int64_t)surface_cap,
        (int64_t)(uintptr_t)out_info));
}

int64_t rbt_pal_memfd_create(size_t page_count, uint32_t flags) {
    if (page_count == 0 || page_count > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall2(
        RBT_SYS_MEMFD_CREATE,
        (int64_t)page_count,
        (int64_t)flags);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_memfd_map(
    int64_t memfd_handle,
    uint64_t hint_va,
    size_t offset_pages,
    size_t page_count,
    uint32_t prot,
    uint64_t *out_va)
{
    if (memfd_handle < 0 ||
        page_count == 0 ||
        page_count > (size_t)INT64_MAX ||
        offset_pages > (size_t)INT64_MAX ||
        !rbt_is_valid_prot(prot) ||
        out_va == NULL ||
        (hint_va != 0ULL && (hint_va & 4095ULL) != 0ULL)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall6(
        RBT_SYS_MEMFD_MAP,
        memfd_handle,
        (int64_t)hint_va,
        (int64_t)offset_pages,
        (int64_t)page_count,
        (int64_t)prot,
        (int64_t)(uintptr_t)out_va));
}

int rbt_pal_clock_now_ns(uint64_t *out_ns) {
    if (out_ns == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall1(RBT_SYS_CLOCK_NOW_NS, (int64_t)(uintptr_t)out_ns);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return 0;
}

int rbt_pal_get_random(void *buf, size_t len) {
    if (len == 0) {
        return 0;
    }
    if (buf == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_GET_RANDOM,
        (int64_t)(uintptr_t)buf,
        (int64_t)len));
}

int64_t rbt_pal_pkg_open_asset(uint64_t pkg_cap, uint64_t hash_hi, uint64_t hash_lo, uint64_t *out_size) {
    if (pkg_cap == 0 || out_size == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall4(
        RBT_SYS_PKG_OPEN_ASSET,
        (int64_t)pkg_cap,
        (int64_t)hash_hi,
        (int64_t)hash_lo,
        (int64_t)(uintptr_t)out_size);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_pkg_read_asset(int64_t asset_handle, uint64_t offset, void *dst, size_t len) {
    if (asset_handle <= 0 ||
        (len > 0 && dst == NULL) ||
        offset > (uint64_t)INT64_MAX ||
        len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall4(
        RBT_SYS_PKG_READ_ASSET,
        asset_handle,
        (int64_t)offset,
        (int64_t)(uintptr_t)dst,
        (int64_t)len);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_pkg_close_asset(int64_t asset_handle) {
    if (asset_handle <= 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(RBT_SYS_PKG_CLOSE_ASSET, asset_handle));
}

int64_t rbt_pal_alloc_dual_code(uint64_t hint_va, size_t page_count, uint64_t *out_va) {
    if (page_count == 0 || page_count > (size_t)INT64_MAX || out_va == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall3(
        RBT_SYS_ALLOC_DUAL_CODE,
        (int64_t)hint_va,
        (int64_t)page_count,
        (int64_t)(uintptr_t)out_va);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_write_dual_code(int64_t region_id, uint64_t offset, const void *src, size_t len) {
    if (region_id < 0 ||
        (len > 0 && src == NULL) ||
        offset > (uint64_t)INT64_MAX ||
        len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall4(
        RBT_SYS_WRITE_DUAL_CODE,
        region_id,
        (int64_t)offset,
        (int64_t)(uintptr_t)src,
        (int64_t)len));
}

int rbt_pal_seal_code_rx(int64_t region_id) {
    if (region_id < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(RBT_SYS_SEAL_CODE_RX, region_id));
}

int64_t rbt_pal_write_log(uint64_t log_cap, const void *buf, size_t len) {
    if ((len > 0 && buf == NULL) || len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall3(
        RBT_SYS_WRITE_LOG,
        (int64_t)log_cap,
        (int64_t)(uintptr_t)buf,
        (int64_t)len);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_vfs_open(uint64_t vfs_cap, const char *rel_path, size_t path_len, uint32_t open_rights) {
    if ((path_len > 0 && rel_path == NULL) || path_len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall4(
        RBT_SYS_VFS_OPEN,
        (int64_t)vfs_cap,
        (int64_t)(uintptr_t)rel_path,
        (int64_t)path_len,
        (int64_t)open_rights);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_vfs_read(uint64_t vfs_cap, int64_t fd, uint64_t offset, void *dst, size_t len) {
    if (offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX || (len > 0 && dst == NULL)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall5(
        RBT_SYS_VFS_READ,
        (int64_t)vfs_cap,
        fd,
        (int64_t)offset,
        (int64_t)(uintptr_t)dst,
        (int64_t)len);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_vfs_write(uint64_t vfs_cap, int64_t fd, uint64_t offset, const void *src, size_t len) {
    if (offset > (uint64_t)INT64_MAX || len > (size_t)INT64_MAX || (len > 0 && src == NULL)) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall5(
        RBT_SYS_VFS_WRITE,
        (int64_t)vfs_cap,
        fd,
        (int64_t)offset,
        (int64_t)(uintptr_t)src,
        (int64_t)len);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_vfs_stat(uint64_t vfs_cap, const char *rel_path, size_t path_len, rbt_pal_vfs_stat_t *out_stat) {
    if (out_stat == NULL || (path_len > 0 && rel_path == NULL) || path_len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall4(
        RBT_SYS_VFS_STAT,
        (int64_t)vfs_cap,
        (int64_t)(uintptr_t)rel_path,
        (int64_t)path_len,
        (int64_t)(uintptr_t)out_stat));
}

int rbt_pal_vfs_close(uint64_t vfs_cap, int64_t fd) {
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_VFS_CLOSE,
        (int64_t)vfs_cap,
        fd));
}

int rbt_pal_vfs_unlink(uint64_t vfs_cap, const char *rel_path, size_t path_len) {
    if ((path_len > 0 && rel_path == NULL) || path_len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall3(
        RBT_SYS_VFS_UNLINK,
        (int64_t)vfs_cap,
        (int64_t)(uintptr_t)rel_path,
        (int64_t)path_len));
}

int rbt_pal_vfs_mkdir(uint64_t vfs_cap, const char *rel_path, size_t path_len) {
    if ((path_len > 0 && rel_path == NULL) || path_len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall3(
        RBT_SYS_VFS_MKDIR,
        (int64_t)vfs_cap,
        (int64_t)(uintptr_t)rel_path,
        (int64_t)path_len));
}

int64_t rbt_pal_vfs_list(
    uint64_t vfs_cap,
    const char *rel_path,
    size_t path_len,
    rbt_pal_vfs_dirent_t *out_entries,
    size_t max_entries,
    uint64_t *out_total)
{
    if ((path_len > 0 && rel_path == NULL) ||
        path_len > (size_t)INT64_MAX ||
        max_entries > (size_t)INT64_MAX ||
        (max_entries > 0 && out_entries == NULL) ||
        (out_total != NULL && (((uintptr_t)out_total & 7U) != 0U))) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall6(
        RBT_SYS_VFS_LIST,
        (int64_t)vfs_cap,
        (int64_t)(uintptr_t)rel_path,
        (int64_t)path_len,
        (int64_t)(uintptr_t)out_entries,
        (int64_t)max_entries,
        (int64_t)(uintptr_t)out_total);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_vfs_revoke(uint64_t vfs_cap) {
    return rbt_finish_int(rbt_syscall1(RBT_SYS_VFS_REVOKE, (int64_t)vfs_cap));
}

int rbt_pal_vfs_rename(
    uint64_t vfs_cap,
    const char *old_rel_path,
    size_t old_path_len,
    const char *new_rel_path,
    size_t new_path_len)
{
    if ((old_path_len > 0 && old_rel_path == NULL) ||
        (new_path_len > 0 && new_rel_path == NULL) ||
        old_path_len > (size_t)INT64_MAX ||
        new_path_len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall5(
        RBT_SYS_VFS_RENAME,
        (int64_t)vfs_cap,
        (int64_t)(uintptr_t)old_rel_path,
        (int64_t)old_path_len,
        (int64_t)(uintptr_t)new_rel_path,
        (int64_t)new_path_len));
}

int rbt_pal_vfs_truncate(uint64_t vfs_cap, int64_t fd, uint64_t new_size) {
    if (fd <= 0 || new_size > (uint64_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall3(
        RBT_SYS_VFS_TRUNCATE,
        (int64_t)vfs_cap,
        fd,
        (int64_t)new_size));
}

int rbt_pal_blk_info(uint64_t blk_cap, rbt_pal_blk_info_t *out_info) {
    if (blk_cap == 0ULL || out_info == NULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(
        RBT_SYS_BLK_INFO,
        (int64_t)blk_cap,
        (int64_t)(uintptr_t)out_info));
}

int rbt_pal_blk_read(uint64_t blk_cap, uint64_t lba, uint32_t count, void *dst) {
    if (blk_cap == 0ULL || (count > 0U && dst == NULL) || lba > (uint64_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall4(
        RBT_SYS_BLK_READ,
        (int64_t)blk_cap,
        (int64_t)lba,
        (int64_t)count,
        (int64_t)(uintptr_t)dst));
}

int rbt_pal_blk_write(uint64_t blk_cap, uint64_t lba, uint32_t count, const void *src) {
    if (blk_cap == 0ULL || (count > 0U && src == NULL) || lba > (uint64_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall4(
        RBT_SYS_BLK_WRITE,
        (int64_t)blk_cap,
        (int64_t)lba,
        (int64_t)count,
        (int64_t)(uintptr_t)src));
}

int rbt_pal_blk_flush(uint64_t blk_cap) {
    if (blk_cap == 0ULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall1(RBT_SYS_BLK_FLUSH, (int64_t)blk_cap));
}

int64_t rbt_pal_net_tcp_listen(uint64_t net_cap, uint32_t port) {
    if (net_cap == 0ULL || port == 0U || port > 65535U) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall2(RBT_SYS_NET_TCP_LISTEN, (int64_t)net_cap, (int64_t)port);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_net_tcp_accept(uint64_t net_cap, int64_t listen_sock, uint32_t *out_peer_ip, uint16_t *out_peer_port) {
    if (net_cap == 0ULL || listen_sock < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall4(
        RBT_SYS_NET_TCP_ACCEPT,
        (int64_t)net_cap,
        listen_sock,
        (int64_t)(uintptr_t)out_peer_ip,
        (int64_t)(uintptr_t)out_peer_port);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_net_tcp_recv(uint64_t net_cap, int64_t sock, void *dst, size_t max_len) {
    if (net_cap == 0ULL || sock < 0 || (max_len > 0U && dst == NULL) || max_len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall4(
        RBT_SYS_NET_TCP_RECV,
        (int64_t)net_cap,
        sock,
        (int64_t)(uintptr_t)dst,
        (int64_t)max_len);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int64_t rbt_pal_net_tcp_send(uint64_t net_cap, int64_t sock, const void *src, size_t len) {
    if (net_cap == 0ULL || sock < 0 || (len > 0U && src == NULL) || len > (size_t)INT64_MAX) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall4(
        RBT_SYS_NET_TCP_SEND,
        (int64_t)net_cap,
        sock,
        (int64_t)(uintptr_t)src,
        (int64_t)len);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return res;
}

int rbt_pal_net_tcp_close(uint64_t net_cap, int64_t sock) {
    if (net_cap == 0ULL || sock < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall2(RBT_SYS_NET_TCP_CLOSE, (int64_t)net_cap, sock));
}

int rbt_pal_net_tcp_poll(uint64_t net_cap, int64_t sock, int32_t req_events) {
    if (net_cap == 0ULL || sock < 0) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    int64_t res = rbt_syscall3(RBT_SYS_NET_TCP_POLL, (int64_t)net_cap, sock, (int64_t)req_events);
    if (res < 0) {
        rbt_set_errno((int)(-res));
        return -1;
    }
    return (int)res;
}

int rbt_pal_net_status(uint64_t net_cap, uint32_t *out_local_ip, uint32_t *out_gw_ip) {
    if (net_cap == 0ULL) {
        rbt_set_errno(RBT_EINVAL);
        return -1;
    }
    return rbt_finish_int(rbt_syscall3(
        RBT_SYS_NET_STATUS,
        (int64_t)net_cap,
        (int64_t)(uintptr_t)out_local_ip,
        (int64_t)(uintptr_t)out_gw_ip));
}

_Noreturn void rbt_pal_exit(int64_t code) {
    (void)rbt_syscall1(RBT_SYS_EXIT, code);
    for (;;) {
        __asm__ volatile("ud2");
    }
}
