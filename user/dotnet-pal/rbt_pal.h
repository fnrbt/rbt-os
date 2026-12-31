/* Freestanding capability-only PAL ABI for ring-3 runtimes on rbt-os.
 *
 * Zero Linux syscalls, zero ambient filesystem paths, zero libc dependency.
 * All memory, threading, TLS, fault upcall, clock, RNG, and package-asset
 * operations go through explicit capability syscalls backed by UserProcess.
 */
#ifndef RBT_PAL_H
#define RBT_PAL_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Core ring-3 capability syscall numbers (rbt-os UserProcess ABI).
 * Per-service operations (Vfs/1, Packages/1, Log/1, Surface/1, Block/1, Net/1)
 * run as CapRpc (RVal1) services over the pre-granted synchronous OsChan
 * (RBT_PAL_CHAN_CAP_DEFAULT = 10) and zero-copy Shm/1 capabilities.
 */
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
#define RBT_SYS_EXIT                  0x100DL
#define RBT_SYS_ALLOC_DUAL_CODE       0x100EL
#define RBT_SYS_WRITE_DUAL_CODE       0x100FL
#define RBT_SYS_SEAL_CODE_RX          0x1010L
#define RBT_SYS_REGISTER_SIG_HANDLER  0x101FL
#define RBT_SYS_SIGRETURN             0x1020L
#define RBT_SYS_THREAD_SIGNAL         0x1021L
#define RBT_SYS_CHAN_CREATE           0x1031L
#define RBT_SYS_CHAN_SEND             0x1032L
#define RBT_SYS_CHAN_RECV             0x1033L
#define RBT_SYS_CHAN_POLL             0x1034L
#define RBT_SYS_SHM_CREATE            0x1035L
#define RBT_SYS_SHM_MAP               0x1036L
#define RBT_SYS_SHM_UNMAP             0x1037L
#define RBT_SYS_SHM_CLOSE             0x1038L
#define RBT_SYS_CHAN_SEND_CAP         0x1039L
#define RBT_SYS_CHAN_RECV_CAP         0x103AL
#define RBT_SYS_FUTEX_WAIT_IO         0x103BL

/* Default initial capability handles passed to the guest user process. */
#define RBT_PAL_PKG_CAP_DEFAULT       1ULL
#define RBT_PAL_LOG_CAP_DEFAULT       2ULL
#define RBT_PAL_VFS_CAP_DEFAULT       3ULL
#define RBT_PAL_VFS_CHILD_CAP_DEFAULT 4ULL
#define RBT_PAL_VFS_GC_CAP_DEFAULT    5ULL
#define RBT_PAL_PIPE_CAP_DEFAULT      6ULL
#define RBT_PAL_SURFACE_CAP_DEFAULT   7ULL
#define RBT_PAL_BLK_CAP_DEFAULT       8ULL
#define RBT_PAL_NET_CAP_DEFAULT       9ULL
#define RBT_PAL_CHAN_CAP_DEFAULT      10ULL
#define RBT_PAL_GPU_CAP_DEFAULT       11ULL
#define RBT_PAL_VFS_GEN_DEFAULT       1ULL

/* Shm/1 rights bitmask values matching os/shm.fs. */
#define RBT_SHM_RIGHT_READ            1U
#define RBT_SHM_RIGHT_WRITE           2U
#define RBT_SHM_RIGHT_SEAL            4U
#define RBT_SHM_RIGHT_DUAL_EXEC       16U
#define RBT_SHM_SEND_FLAG_MOVE        1U

/* Capability-scoped VfsScope open rights bits (matching services/storage/vfs_scope.fs). */
#define RBT_VFS_RIGHT_READ            (1U << 0)
#define RBT_VFS_RIGHT_WRITE           (1U << 1)

/* Per-page protection flags matching UserProcess.PagePerm (strictly NO RWX). */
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

/* Signal numbers (x86-64 POSIX/Linux numbering) and SA_* flags. */
#define RBT_SIGILL                    4
#define RBT_SIGTRAP                   5
#define RBT_SIGBUS                    7
#define RBT_SIGFPE                    8
#define RBT_SIGUSR1                   10
#define RBT_SIGSEGV                   11
#define RBT_SIGUSR2                   12
#define RBT_SIGALRM                   14
#define RBT_SIG_MAX                   31

#define RBT_SA_SIGINFO                0x00000004U

#define RBT_UCONTEXT_MAGIC            0x5242545543545831ULL /* "RBTUCTX1" */
#define RBT_UCONTEXT_VERSION          1U

/* Allowed ring-3 user RFLAGS bits (CF|PF|AF|ZF|SF|DF|OF) and forced bits (IF|Reserved1).
 * Privileged/system bits (IOPL, NT, VM, VIF, VIP, RF, AC, TF, ID) are stripped on restore.
 */
#define RBT_RFLAGS_USER_SAFE_MASK     0x00000CD5ULL
#define RBT_RFLAGS_FORCED_BITS        0x00000202ULL
#define RBT_USER_CS                   0x23ULL
#define RBT_USER_SS                   0x1BULL

/* Exact x86-64 ring-3 signal ucontext ABI (208 bytes, 16-byte aligned, LE).
 * Register order rax..r15, rip, rflags, cs, ss matches os/stubs.fs Ring3State
 * shifted by +0x10.
 */
typedef struct rbt_ucontext {
    uint64_t magic;        /* offset   0 (0x00) */
    uint32_t version;      /* offset   8 (0x08) */
    int32_t  signo;        /* offset  12 (0x0C) */
    uint64_t rax;          /* offset  16 (0x10) */
    uint64_t rbx;          /* offset  24 (0x18) */
    uint64_t rcx;          /* offset  32 (0x20) */
    uint64_t rdx;          /* offset  40 (0x28) */
    uint64_t rsi;          /* offset  48 (0x30) */
    uint64_t rdi;          /* offset  56 (0x38) */
    uint64_t rbp;          /* offset  64 (0x40) */
    uint64_t rsp;          /* offset  72 (0x48) */
    uint64_t r8;           /* offset  80 (0x50) */
    uint64_t r9;           /* offset  88 (0x58) */
    uint64_t r10;          /* offset  96 (0x60) */
    uint64_t r11;          /* offset 104 (0x68) */
    uint64_t r12;          /* offset 112 (0x70) */
    uint64_t r13;          /* offset 120 (0x78) */
    uint64_t r14;          /* offset 128 (0x80) */
    uint64_t r15;          /* offset 136 (0x88) */
    uint64_t rip;          /* offset 144 (0x90) */
    uint64_t rflags;       /* offset 152 (0x98) */
    uint64_t cs;           /* offset 160 (0xA0) */
    uint64_t ss;           /* offset 168 (0xA8) */
    uint64_t fault_addr;   /* offset 176 (0xB0) */
    uint64_t err_code;     /* offset 184 (0xB8) */
    uint64_t sigmask;      /* offset 192 (0xC0) */
    uint64_t reserved;     /* offset 200 (0xC8) */
} rbt_ucontext_t;

/* Exact x86-64 ring-3 signal info ABI (48 bytes, 16-byte aligned, LE). */
typedef struct rbt_siginfo {
    int32_t  si_signo;     /* offset  0 (0x00) */
    int32_t  si_errno;     /* offset  4 (0x04) */
    int32_t  si_code;      /* offset  8 (0x08) */
    int32_t  si_tid;       /* offset 12 (0x0C) */
    uint64_t si_addr;      /* offset 16 (0x10) */
    uint64_t si_err_code;  /* offset 24 (0x18) */
    uint64_t si_value;     /* offset 32 (0x20) */
    uint64_t reserved;     /* offset 40 (0x28) */
} rbt_siginfo_t;

#if !defined(__cplusplus) && defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(rbt_ucontext_t) == 208U, "rbt_ucontext_t size mismatch");
_Static_assert(offsetof(rbt_ucontext_t, magic) == 0U, "magic offset");
_Static_assert(offsetof(rbt_ucontext_t, version) == 8U, "version offset");
_Static_assert(offsetof(rbt_ucontext_t, signo) == 12U, "signo offset");
_Static_assert(offsetof(rbt_ucontext_t, rax) == 16U, "rax offset");
_Static_assert(offsetof(rbt_ucontext_t, rbx) == 24U, "rbx offset");
_Static_assert(offsetof(rbt_ucontext_t, rcx) == 32U, "rcx offset");
_Static_assert(offsetof(rbt_ucontext_t, rdx) == 40U, "rdx offset");
_Static_assert(offsetof(rbt_ucontext_t, rsi) == 48U, "rsi offset");
_Static_assert(offsetof(rbt_ucontext_t, rdi) == 56U, "rdi offset");
_Static_assert(offsetof(rbt_ucontext_t, rbp) == 64U, "rbp offset");
_Static_assert(offsetof(rbt_ucontext_t, rsp) == 72U, "rsp offset");
_Static_assert(offsetof(rbt_ucontext_t, r8) == 80U, "r8 offset");
_Static_assert(offsetof(rbt_ucontext_t, r9) == 88U, "r9 offset");
_Static_assert(offsetof(rbt_ucontext_t, r10) == 96U, "r10 offset");
_Static_assert(offsetof(rbt_ucontext_t, r11) == 104U, "r11 offset");
_Static_assert(offsetof(rbt_ucontext_t, r12) == 112U, "r12 offset");
_Static_assert(offsetof(rbt_ucontext_t, r13) == 120U, "r13 offset");
_Static_assert(offsetof(rbt_ucontext_t, r14) == 128U, "r14 offset");
_Static_assert(offsetof(rbt_ucontext_t, r15) == 136U, "r15 offset");
_Static_assert(offsetof(rbt_ucontext_t, rip) == 144U, "rip offset");
_Static_assert(offsetof(rbt_ucontext_t, rflags) == 152U, "rflags offset");
_Static_assert(offsetof(rbt_ucontext_t, cs) == 160U, "cs offset");
_Static_assert(offsetof(rbt_ucontext_t, ss) == 168U, "ss offset");
_Static_assert(offsetof(rbt_ucontext_t, fault_addr) == 176U, "fault_addr offset");
_Static_assert(offsetof(rbt_ucontext_t, err_code) == 184U, "err_code offset");
_Static_assert(offsetof(rbt_ucontext_t, sigmask) == 192U, "sigmask offset");
_Static_assert(offsetof(rbt_ucontext_t, reserved) == 200U, "reserved offset");

_Static_assert(sizeof(rbt_siginfo_t) == 48U, "rbt_siginfo_t size mismatch");
_Static_assert(offsetof(rbt_siginfo_t, si_signo) == 0U, "si_signo offset");
_Static_assert(offsetof(rbt_siginfo_t, si_errno) == 4U, "si_errno offset");
_Static_assert(offsetof(rbt_siginfo_t, si_code) == 8U, "si_code offset");
_Static_assert(offsetof(rbt_siginfo_t, si_tid) == 12U, "si_tid offset");
_Static_assert(offsetof(rbt_siginfo_t, si_addr) == 16U, "si_addr offset");
_Static_assert(offsetof(rbt_siginfo_t, si_err_code) == 24U, "si_err_code offset");
_Static_assert(offsetof(rbt_siginfo_t, si_value) == 32U, "si_value offset");
_Static_assert(offsetof(rbt_siginfo_t, reserved) == 40U, "reserved offset");
#endif

typedef void (*rbt_pal_thread_entry_t)(uint64_t arg0);
typedef void (*rbt_pal_fault_upcall_t)(uint64_t fault_va, uint64_t error_code);
typedef void (*rbt_pal_sigaction_handler_t)(int32_t sig, const rbt_siginfo_t *info, rbt_ucontext_t *uctx);
typedef void (*rbt_pal_sigrestorer_t)(void);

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
/* Snapshot before scanning socket readiness. Park only while both the local
 * futex and the delegated Net/1 session remain unchanged. */
int64_t rbt_pal_net_generation(void);
int rbt_pal_futex_wait_io(uint32_t *word, uint32_t expected, uint64_t timeout_ns, int64_t generation);
void rbt_pal_mutex_lock(uint32_t *word);
void rbt_pal_mutex_unlock(uint32_t *word);

/* Ring-3 #PF fault upcall registration (for GC write barriers / guard pages). */
int rbt_pal_register_fault_upcall(rbt_pal_fault_upcall_t handler);

/* Full x86-64 ucontext_t signal handler registration (SA_SIGINFO semantics).
 * Passing handler == NULL unregisters the handler for `sig`.
 * When handler != NULL and restorer == NULL, rbt_pal.c supplies its default
 * `.text` sigreturn trampoline (`mov %rsp, %rdi; mov $0x1020, %eax; syscall`).
 */
int rbt_pal_register_sig_handler(
    int32_t sig,
    rbt_pal_sigaction_handler_t handler,
    uint64_t flags,
    uint64_t mask,
    rbt_pal_sigrestorer_t restorer);

/* Restore execution context from a validated user-stack rbt_ucontext_t frame.
 * Does not return on success; returns -1 with errno set on validation failure.
 */
int rbt_pal_sigreturn(const rbt_ucontext_t *uctx);

/* Latch a pending signal bit on a sibling thread inside the same user process/CR3.
 * Cross-user process or unknown thread targets fail with -1 and errno = RBT_EPERM.
 * Passing sig == 0 probes liveness/ownership within the same user process.
 */
int rbt_pal_thread_signal(int64_t target_tid, int32_t sig);

/* Map a host-provisioned shared-memory pipe capability into the guest address space. */
int rbt_pal_pipe_map(uint64_t pipe_cap, uint64_t *out_va, uint64_t *out_bytes);

/* Syscall ABI surface descriptor for RBT_SYS_SURFACE_MAP (32 bytes, LE). */
typedef struct rbt_pal_surface_info {
    uint64_t fb_va;       /* offset  0 (0x00) */
    uint32_t width;       /* offset  8 (0x08) */
    uint32_t height;      /* offset 12 (0x0C) */
    uint32_t stride;      /* offset 16 (0x10) */
    uint32_t format;      /* offset 20 (0x14) */
    uint32_t size_bytes;  /* offset 24 (0x18) */
    uint32_t flags;       /* offset 28 (0x1C) */
} rbt_pal_surface_info_t;

#if !defined(__cplusplus) && defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(rbt_pal_surface_info_t) == 32U, "rbt_pal_surface_info_t size mismatch");
_Static_assert(offsetof(rbt_pal_surface_info_t, fb_va) == 0U, "fb_va offset");
_Static_assert(offsetof(rbt_pal_surface_info_t, width) == 8U, "width offset");
_Static_assert(offsetof(rbt_pal_surface_info_t, height) == 12U, "height offset");
_Static_assert(offsetof(rbt_pal_surface_info_t, stride) == 16U, "stride offset");
_Static_assert(offsetof(rbt_pal_surface_info_t, format) == 20U, "format offset");
_Static_assert(offsetof(rbt_pal_surface_info_t, size_bytes) == 24U, "size_bytes offset");
_Static_assert(offsetof(rbt_pal_surface_info_t, flags) == 28U, "flags offset");
#endif

/* Map a host-provisioned framebuffer surface capability into the guest address space. */
int rbt_pal_surface_map(uint64_t surface_cap, rbt_pal_surface_info_t *out_info);

/* Create a refcounted shared-frame backing object (memfd) for strict-W^X dual-VA mapping.
 * Returns a non-negative memfd handle on success, or -1 with errno set on error.
 */
int64_t rbt_pal_memfd_create(size_t page_count, uint32_t flags);

/* Map a subrange [offset_pages, offset_pages + page_count) of a memfd handle at
 * `hint_va` (0 lets the kernel choose) with a strict-W^X RBT_PROT_* permission.
 * Never allows RWX. Writes the mapped VA into `*out_va`.
 */
int rbt_pal_memfd_map(
    int64_t memfd_handle,
    uint64_t hint_va,
    size_t offset_pages,
    size_t page_count,
    uint32_t prot,
    uint64_t *out_va);

/* Canonical mapped Read-Only kernel clock page & per-process status page ABI.
 * Mapped read-only (USER=1, WRITE=0, NX=1) into every Ring-3 process at fixed VAs.
 * Matches os/clock_page.fs, user/nt/native.h, and user/win/win_protocol.h byte-for-byte. */
#define RBT_CLOCK_PAGE_VA             UINT64_C(0x803FFFE000)
#define RBT_PROC_STATUS_PAGE_VA       UINT64_C(0x803FFFF000)
#define RBT_CLOCK_MAGIC               UINT64_C(0x524254434C4B3031) /* "RBTCLK01" */
#define RBT_STATUS_MAGIC              UINT64_C(0x5242545354413031) /* "RBTSTA01" */
#define RBT_CLOCK_FLAG_VALID          1U
#define RBT_CLOCK_FLAG_TSC_INVARIANT  2U
#define RBT_CLOCK_FLAG_WALL_VALID     4U
#define RBT_STATUS_FLAG_WIN32_MSG_SEQ 1U

typedef struct rbt_clock_page {
    uint64_t magic;                /* offset   0 (0x00) */
    uint32_t version;              /* offset   8 (0x08): seqlock (even=stable, odd=updating) */
    uint32_t flags;                /* offset  12 (0x0C) */
    uint64_t tsc_freq_hz;          /* offset  16 (0x10) */
    uint32_t tsc_mult;             /* offset  24 (0x18) */
    uint32_t tsc_shift;            /* offset  28 (0x1C) */
    uint64_t tsc_base;             /* offset  32 (0x20) */
    uint64_t mono_ns_base;         /* offset  40 (0x28) */
    uint64_t wall_unix_ns_base;    /* offset  48 (0x30) */
    uint64_t tick_count_ms;        /* offset  56 (0x38) */
    uint64_t qpc_freq_hz;          /* offset  64 (0x40) */
    uint64_t irq_ticks;            /* offset  72 (0x48) */
    uint64_t reserved[6];          /* offset  80..127 */
    uint32_t kusd_tick_low;        /* offset 128 (0x80) */
    uint32_t kusd_reserved;        /* offset 132 (0x84) */
    uint64_t kusd_interrupt_100ns; /* offset 136 (0x88) */
    uint64_t kusd_system_100ns;    /* offset 144 (0x90) */
    uint64_t kusd_tick_count_quad; /* offset 152 (0x98) */
} rbt_clock_page_t;

typedef struct rbt_proc_status_page {
    uint64_t magic;                /* offset  0 (0x00) */
    uint32_t version;              /* offset  8 (0x08) */
    uint32_t flags;                /* offset 12 (0x0C) */
    uint32_t win32_msg_seq;        /* offset 16 (0x10) */
    uint32_t win32_pending;        /* offset 20 (0x14) */
    uint64_t process_id;           /* offset 24 (0x18) */
    uint32_t thread_msg_seq[64];   /* offset 32..287 */
} rbt_proc_status_page_t;

#if !defined(__cplusplus) && defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(offsetof(rbt_clock_page_t, magic) == 0U, "clock magic offset");
_Static_assert(offsetof(rbt_clock_page_t, version) == 8U, "clock version offset");
_Static_assert(offsetof(rbt_clock_page_t, flags) == 12U, "clock flags offset");
_Static_assert(offsetof(rbt_clock_page_t, tsc_freq_hz) == 16U, "clock tsc_freq_hz offset");
_Static_assert(offsetof(rbt_clock_page_t, tsc_mult) == 24U, "clock tsc_mult offset");
_Static_assert(offsetof(rbt_clock_page_t, tsc_shift) == 28U, "clock tsc_shift offset");
_Static_assert(offsetof(rbt_clock_page_t, tsc_base) == 32U, "clock tsc_base offset");
_Static_assert(offsetof(rbt_clock_page_t, mono_ns_base) == 40U, "clock mono_ns_base offset");
_Static_assert(offsetof(rbt_clock_page_t, wall_unix_ns_base) == 48U, "clock wall_unix_ns_base offset");
_Static_assert(offsetof(rbt_clock_page_t, tick_count_ms) == 56U, "clock tick_count_ms offset");
_Static_assert(offsetof(rbt_clock_page_t, qpc_freq_hz) == 64U, "clock qpc_freq_hz offset");
_Static_assert(offsetof(rbt_clock_page_t, irq_ticks) == 72U, "clock irq_ticks offset");
_Static_assert(offsetof(rbt_proc_status_page_t, win32_msg_seq) == 16U, "status win32_msg_seq offset");
_Static_assert(offsetof(rbt_proc_status_page_t, win32_pending) == 20U, "status win32_pending offset");
#endif

/* Monotonic clock and cryptographic entropy from host capability.
 * rbt_pal_clock_monotonic_ns and rbt_pal_clock_now_ns use the zero-syscall
 * RO mapped clock page + rdtsc seqlock, falling back to RBT_SYS_CLOCK_NOW_NS
 * only if the clock page is unmapped or invalid. */
int rbt_pal_clock_monotonic_ns(uint64_t *out_ns);
int rbt_pal_clock_wall_unix_ns(uint64_t *out_ns);
uint64_t rbt_pal_clock_tick_ms(void);
void rbt_pal_set_clock_page_override(const volatile rbt_clock_page_t *page);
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

/* Dynamic W^X JIT code generation (backed by UserProcess dual-view regions).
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

/* Existing PAL directory-entry ABI; longer scoped names cannot be listed. */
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

/* Capability-scoped Block/1 persistent block device ABI (4 KiB logical blocks). */
typedef struct rbt_pal_blk_info {
    uint64_t total_blocks; /* offset  0 */
    uint32_t block_size;   /* offset  8 (always 4096) */
    uint32_t writable;     /* offset 12 (1 = writable, 0 = read-only) */
} rbt_pal_blk_info_t;

#if !defined(__cplusplus) && defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(rbt_pal_blk_info_t) == 16U, "rbt_pal_blk_info_t size mismatch");
#endif

int rbt_pal_blk_info(uint64_t blk_cap, rbt_pal_blk_info_t *out_info);
int rbt_pal_blk_read(uint64_t blk_cap, uint64_t lba, uint32_t count, void *dst);
int rbt_pal_blk_write(uint64_t blk_cap, uint64_t lba, uint32_t count, const void *src);
int rbt_pal_blk_flush(uint64_t blk_cap);
int rbt_pal_blk_read_shm(uint64_t blk_cap, uint64_t lba, uint32_t count, int64_t shm_handle, uint64_t shm_offset);
int rbt_pal_blk_write_shm(uint64_t blk_cap, uint64_t lba, uint32_t count, int64_t shm_handle, uint64_t shm_offset);

/* Capability-scoped Net/1 passive TCP server ABI (IPv4, host byte order ip/port). */
int64_t rbt_pal_net_tcp_listen(uint64_t net_cap, uint32_t port);
int64_t rbt_pal_net_tcp_accept(uint64_t net_cap, int64_t listen_sock, uint32_t *out_peer_ip, uint16_t *out_peer_port);
int64_t rbt_pal_net_tcp_recv(uint64_t net_cap, int64_t sock, void *dst, size_t max_len);
int64_t rbt_pal_net_tcp_send(uint64_t net_cap, int64_t sock, const void *src, size_t len);
int     rbt_pal_net_tcp_close(uint64_t net_cap, int64_t sock);
int     rbt_pal_net_tcp_poll(uint64_t net_cap, int64_t sock, int32_t req_events);
int     rbt_pal_net_status(uint64_t net_cap, uint32_t *out_local_ip, uint32_t *out_gw_ip);

/* Unified OsChan (CHN1) and Shm/1 core capability syscalls. */
int rbt_pal_chan_create(uint32_t ring_bytes, uint64_t *out_a, uint64_t *out_b);
int64_t rbt_pal_chan_send(uint64_t chan_cap, uint32_t tag, const void *buf, size_t len);
int64_t rbt_pal_chan_recv(uint64_t chan_cap, uint32_t *out_tag, void *buf, size_t cap);
int64_t rbt_pal_chan_poll(uint64_t chan_cap, uint32_t ev_mask, uint64_t timeout_ns);
int64_t rbt_pal_chan_poll_futex(uint64_t chan_cap, uint32_t ev_mask, int64_t timeout_ns, uint32_t *futex_word);
int64_t rbt_pal_chan_send_cap(uint64_t chan_cap, uint32_t tag, const void *buf, size_t len, int64_t shm_handle, uint32_t flags);
int64_t rbt_pal_chan_recv_cap(uint64_t chan_cap, uint32_t *out_tag, void *buf, size_t cap, int64_t *out_shm_handle);

/* Zero-syscall Ring-3 <-> Ring-3 rbt_ring fast-path attachment for channels.
 * Once a 35-page RingLink view is attached to `chan_cap`, rbt_pal_chan_send,
 * rbt_pal_chan_recv, and rbt_pal_chan_poll execute strictly in Ring-3 memory
 * (doorbell 0x10B0 ONLY when the peer is parked). All raw `syscall` instructions
 * stay strictly inside rbt_pal_* functions.
 */
int rbt_pal_chan_attach_ring(uint64_t chan_cap, void *ring_base);
int rbt_pal_chan_detach_ring(uint64_t chan_cap);
int rbt_pal_chan_has_ring(uint64_t chan_cap);

/* Direct rbt_ring operations routed through rbt_pal_* (zero raw syscalls in callers). */
int64_t rbt_pal_ring_send(uint64_t chan_cap, uint32_t tag, const void *buf, size_t len);
int64_t rbt_pal_ring_recv(uint64_t chan_cap, uint32_t *out_tag, void *buf, size_t cap);
int64_t rbt_pal_ring_poll(uint64_t chan_cap, uint32_t ev_mask, uint64_t timeout_ns);
int64_t rbt_pal_ring_send_cap(
    uint64_t chan_cap, uint32_t tag, const void *buf, size_t len,
    const void *grant, size_t grant_len);
int64_t rbt_pal_ring_recv_cap(
    uint64_t chan_cap, uint32_t *out_tag, void *buf, size_t cap,
    void *grant, size_t grant_cap, size_t *out_grant_len);
int rbt_pal_ring_close(uint64_t chan_cap);

/* Zero-copy shared bulk memory pipe (Rbt.Pipe / Shm/1 slice + rbt_ring descriptor). */
#define RBT_PAL_BULK_TAG_SLICE        0x52425450U /* "RBTP" */

typedef struct rbt_pal_bulk_desc {
    uint32_t offset;
    uint32_t length;
    uint32_t seq;
    uint32_t flags;
} rbt_pal_bulk_desc_t;

typedef struct rbt_pal_bulk_pipe {
    uint64_t chan_cap;
    uint8_t *bulk_base;
    size_t   bulk_bytes;
    size_t   tx_cursor;
    uint32_t next_seq;
    int64_t  shm_handle;
} rbt_pal_bulk_pipe_t;

typedef struct rbt_pal_ring_stats {
    uint64_t ring_sends;
    uint64_t ring_recvs;
    uint64_t ring_polls;
    uint64_t ring_doorbell_notifies;
    uint64_t ring_doorbell_waits;
    uint64_t ring_bulk_tx;
    uint64_t ring_bulk_rx;
    uint64_t legacy_chan_syscalls;
} rbt_pal_ring_stats_t;

int rbt_pal_bulk_pipe_init(
    rbt_pal_bulk_pipe_t *pipe,
    uint64_t chan_cap,
    void *bulk_base,
    size_t bulk_bytes,
    int64_t shm_handle);
void *rbt_pal_bulk_pipe_alloc_tx(rbt_pal_bulk_pipe_t *pipe, size_t len, uint32_t *out_offset);
int64_t rbt_pal_bulk_pipe_commit_tx(
    rbt_pal_bulk_pipe_t *pipe,
    uint32_t tag,
    uint32_t offset,
    uint32_t length,
    uint32_t flags);
int64_t rbt_pal_bulk_pipe_recv_rx(
    rbt_pal_bulk_pipe_t *pipe,
    uint32_t *out_tag,
    const void **out_ptr,
    uint32_t *out_len,
    uint32_t *out_seq,
    uint32_t *out_flags);

void rbt_pal_ring_get_stats(rbt_pal_ring_stats_t *out_stats);
void rbt_pal_ring_reset_stats(void);

int64_t rbt_pal_shm_create(size_t page_count, uint32_t rights_mask);
int rbt_pal_shm_map(int64_t shm_handle, uint64_t hint_va, size_t offset_pages, size_t page_count, uint32_t prot, uint64_t *out_va);
int rbt_pal_shm_unmap(void *addr);
int rbt_pal_shm_close(int64_t shm_handle);

/* Capability-scoped Gpu/1 VirGL3D submission ABI (no shader compiler in OS driver). */
typedef struct rbt_pal_gpu_res {
    int32_t client_res_id;
    int32_t target;        /* 0 = BUFFER, 2 = TEX2D */
    int32_t format;        /* 1 = BGRA8, 2 = RGBA8, 3 = R8, 4 = DEPTH32F,
                              5 = DEPTH24_STENCIL8 (VIRGL_FORMAT_S8_UINT_Z24_UNORM, 20:
                              stencil in the low 8 bits, depth in the high 24),
                              6 = RGBA16_FLOAT (VIRGL_FORMAT_R16G16B16A16_FLOAT, 94:
                              8 bytes per texel). Offscreen TEX2D only: bind must be
                              RENDER_TARGET, optionally with SAMPLER_VIEW. No upload,
                              blit, scanout, readback or image export: draw it to a
                              BGRA8 or RGBA8 target instead */
    int32_t bind;          /* PIPE_BIND_* allowlisted bits */
    int32_t width;
    int32_t height;
    int32_t byte_size;
    int32_t upload_offset; /* offset relative to upload_offset arg passed to submit3d,
                              or -key with upload_bytes == 0: see persistent textures */
    int32_t upload_bytes;
} rbt_pal_gpu_res_t;

typedef struct rbt_pal_gpu_caps {
    uint32_t ready;
    uint32_t max_resources;
    uint32_t max_submit_bytes;
    uint32_t width;
    uint32_t height;
} rbt_pal_gpu_caps_t;

/* Interactive window input event kinds returned by Gpu/1 method 5 (poll_event). */
#define RBT_GPU_EV_NONE            0U
#define RBT_GPU_EV_KEY             1U
#define RBT_GPU_EV_POINTER_MOVE    2U
#define RBT_GPU_EV_POINTER_BTN     3U
#define RBT_GPU_EV_CLOSE_REQUESTED 4U
#define RBT_GPU_EV_FOCUS           5U
#define RBT_GPU_EV_WHEEL           6U

typedef struct rbt_pal_gpu_event {
    uint32_t kind;   /* RBT_GPU_EV_* */
    uint32_t mods;   /* modifier bitmask when kind == RBT_GPU_EV_KEY */
    int32_t  code;   /* keycode / button code / pointer x / signed wheel v */
    int32_t  value;  /* key/btn state / pointer y / focus in-out / signed wheel h */
} rbt_pal_gpu_event_t;

#if !defined(__cplusplus) && defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(rbt_pal_gpu_res_t) == 36U, "rbt_pal_gpu_res_t size mismatch");
_Static_assert(sizeof(rbt_pal_gpu_event_t) == 16U, "rbt_pal_gpu_event_t size mismatch");
#endif

int rbt_pal_gpu_caps(uint64_t gpu_cap, rbt_pal_gpu_caps_t *out_caps);
/* Open an isolated GPU context (trusted ring render workers only). Returns a new
 * capability >= 100 or -1. Pass it as gpu_cap to rbt_pal_gpu_submit3d and
 * rbt_pal_gpu_release_texture, which then see only that context's textures. */
int64_t rbt_pal_gpu_open_session(uint64_t gpu_cap);
/* Destroy the context and invalidate its capability. Returns 0, or -1 if the host did
 * not confirm it, in which case the context may still be live. */
int rbt_pal_gpu_close_session(int64_t session);
/*
 * Submit one VirGL3D stream. The readback arguments select the result:
 *   readback_res_idx == -1                      no output; returns 0.
 *   readback_res_idx >= 0, readback_len > 0     copy the resource's byte_size bytes
 *                                               to shm_handle at readback_offset;
 *                                               returns 0.
 *   readback_res_idx >= 0, readback_len == 0    export the resource as an image with
 *                                               no CPU readback; returns a ticket > 0.
 * Any failure is negative. An image ticket is local to this worker session: pass it
 * to the session's host, which redeems it. It is not a buffer or shm handle, and
 * unredeemed tickets are dropped when the session closes. An image export needs
 * shm_handle only when upload_len > 0; readback_offset is then unused (pass 0).
 *
 * Limits: TEX2D 4096x4096 and 64 MiB; buffers 4 MiB; 64 MiB of page-rounded uploads
 * plus readback per submission.
 *
 * Persistent textures (ring render workers only; an error elsewhere): a TEX2D color
 * target, DEPTH32F or DEPTH24_STENCIL8 descriptor with upload_bytes == 0 and upload_offset == -key, key
 * 1..INT32_MAX, names a GPU-only texture that outlives the submission. Keys are chosen
 * by this worker and private to gpu_cap; client_res_id is independent of them. The first
 * successful submission naming a key creates it zeroed (a failed one leaves the key
 * unused). Later ones must repeat target, format, bind, width, height and byte_size
 * exactly, and see the previous contents. At most 64 keys and 256 MiB are live. Such a
 * texture cannot be readback_res_idx: draw with -1, then copy it to an ordinary target
 * with RESOURCE_COPY_REGION in a second submission and export or read back that one.
 */
int rbt_pal_gpu_submit3d(
    uint64_t gpu_cap,
    const rbt_pal_gpu_res_t *resources,
    size_t res_count,
    const uint32_t *stream_words,
    size_t word_count,
    int64_t shm_handle,
    uint64_t upload_offset,
    uint32_t upload_len,
    int32_t readback_res_idx,
    uint64_t readback_offset,
    uint32_t readback_len);
/* Free a persistent texture. 0 on success, negative if the key is not live. Images
 * exported from it are unaffected, and the key may be used again at once. */
int rbt_pal_gpu_release_texture(uint64_t gpu_cap, uint32_t key);
int rbt_pal_gpu_present(
    uint64_t gpu_cap,
    int64_t shm_handle,
    uint64_t offset,
    uint32_t width,
    uint32_t height);
int rbt_pal_gpu_poll_event(uint64_t gpu_cap, rbt_pal_gpu_event_t *out_ev);

/* Terminate the current user process. */
_Noreturn void rbt_pal_exit(int64_t code);

#ifdef __cplusplus
}
#endif

#endif /* RBT_PAL_H */
