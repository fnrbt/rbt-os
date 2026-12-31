/* Capability-scoped Linux x86-64 syscall bridge for musl 1.2.5 on rbt-os.
 *
 * Pure C11, ZERO raw `syscall` instructions, ZERO CoW fork(), strict W^X,
 * fail-closed (-EACCES) when capability contexts are unbound.
 */
#include "rbt_musl_bridge.h"

#include <errno.h>
#include <limits.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>

/* --------------------------------------------------------------------------
 * Portable Linux x86-64 errno fallbacks (in case compiled with minimal hdrs)
 * -------------------------------------------------------------------------- */
#ifndef ENOTTY
#define ENOTTY 25
#endif
#ifndef ESRCH
#define ESRCH  3
#endif
#ifndef ECHILD
#define ECHILD 10
#endif
#ifndef EFAULT
#define EFAULT 14
#endif
#ifndef ERANGE
#define ERANGE 34
#endif
#ifndef EOVERFLOW
#define EOVERFLOW 75
#endif
#ifndef EMFILE
#define EMFILE 24
#endif

/* --------------------------------------------------------------------------
 * Linux x86-64 syscall numbers
 * -------------------------------------------------------------------------- */
#define RBT_NR_READ               0L
#define RBT_NR_WRITE              1L
#define RBT_NR_OPEN               2L
#define RBT_NR_CLOSE              3L
#define RBT_NR_STAT               4L
#define RBT_NR_FSTAT              5L
#define RBT_NR_LSTAT              6L
#define RBT_NR_POLL               7L
#define RBT_NR_LSEEK              8L
#define RBT_NR_MMAP               9L
#define RBT_NR_MPROTECT           10L
#define RBT_NR_MUNMAP             11L
#define RBT_NR_BRK                12L
#define RBT_NR_RT_SIGACTION       13L
#define RBT_NR_RT_SIGPROCMASK     14L
#define RBT_NR_RT_SIGRETURN       15L
#define RBT_NR_IOCTL              16L
#define RBT_NR_PREAD64            17L
#define RBT_NR_PWRITE64           18L
#define RBT_NR_READV              19L
#define RBT_NR_WRITEV             20L
#define RBT_NR_ACCESS             21L
#define RBT_NR_PIPE               22L
#define RBT_NR_SELECT             23L
#define RBT_NR_SCHED_YIELD        24L
#define RBT_NR_MREMAP             25L
#define RBT_NR_MSYNC              26L
#define RBT_NR_MADVISE            28L
#define RBT_NR_DUP                32L
#define RBT_NR_DUP2               33L
#define RBT_NR_NANOSLEEP          35L
#define RBT_NR_GETITIMER          36L
#define RBT_NR_ALARM              37L
#define RBT_NR_SETITIMER          38L
#define RBT_NR_GETPID             39L
#define RBT_NR_SOCKET             41L
#define RBT_NR_CONNECT            42L
#define RBT_NR_ACCEPT             43L
#define RBT_NR_SENDTO             44L
#define RBT_NR_RECVFROM           45L
#define RBT_NR_SENDMSG            46L
#define RBT_NR_RECVMSG            47L
#define RBT_NR_SHUTDOWN           48L
#define RBT_NR_BIND               49L
#define RBT_NR_LISTEN             50L
#define RBT_NR_GETSOCKNAME        51L
#define RBT_NR_GETPEERNAME        52L
#define RBT_NR_SOCKETPAIR         53L
#define RBT_NR_SETSOCKOPT         54L
#define RBT_NR_GETSOCKOPT         55L
#define RBT_NR_CLONE              56L
#define RBT_NR_FORK               57L
#define RBT_NR_VFORK              58L
#define RBT_NR_EXECVE             59L
#define RBT_NR_EXIT               60L
#define RBT_NR_KILL               62L
#define RBT_NR_UNAME              63L
#define RBT_NR_FCNTL              72L
#define RBT_NR_FLOCK              73L
#define RBT_NR_FSYNC              74L
#define RBT_NR_FDATASYNC          75L
#define RBT_NR_TRUNCATE           76L
#define RBT_NR_FTRUNCATE          77L
#define RBT_NR_GETCWD             79L
#define RBT_NR_CHDIR              80L
#define RBT_NR_FCHDIR             81L
#define RBT_NR_RENAME             82L
#define RBT_NR_MKDIR              83L
#define RBT_NR_RMDIR              84L
#define RBT_NR_LINK               86L
#define RBT_NR_UNLINK             87L
#define RBT_NR_SYMLINK            88L
#define RBT_NR_READLINK           89L
#define RBT_NR_CHMOD              90L
#define RBT_NR_FCHMOD             91L
#define RBT_NR_CHOWN              92L
#define RBT_NR_FCHOWN             93L
#define RBT_NR_LCHOWN             94L
#define RBT_NR_UMASK              95L
#define RBT_NR_GETTIMEOFDAY       96L
#define RBT_NR_GETRLIMIT          97L
#define RBT_NR_GETRUSAGE          98L
#define RBT_NR_SYSINFO            99L
#define RBT_NR_TIMES              100L
#define RBT_NR_GETUID             102L
#define RBT_NR_GETGID             104L
#define RBT_NR_GETEUID            107L
#define RBT_NR_GETEGID            108L
#define RBT_NR_GETPPID            110L
#define RBT_NR_SETSID             112L
#define RBT_NR_GETGROUPS          115L
#define RBT_NR_RT_SIGPENDING      127L
#define RBT_NR_SIGALTSTACK        131L
#define RBT_NR_STATFS             137L
#define RBT_NR_FSTATFS            138L
#define RBT_NR_MLOCK              149L
#define RBT_NR_MUNLOCK            150L
#define RBT_NR_PRCTL              157L
#define RBT_NR_ARCH_PRCTL         158L
#define RBT_NR_SETRLIMIT          160L
#define RBT_NR_GETTID             186L
#define RBT_NR_TKILL              200L
#define RBT_NR_FUTEX              202L
#define RBT_NR_SCHED_SETAFFINITY  203L
#define RBT_NR_SCHED_GETAFFINITY  204L
#define RBT_NR_SET_THREAD_AREA    205L
#define RBT_NR_EPOLL_CREATE       213L
#define RBT_NR_GETDENTS64         217L
#define RBT_NR_SET_TID_ADDRESS    218L
#define RBT_NR_CLOCK_GETTIME      228L
#define RBT_NR_CLOCK_GETRES       229L
#define RBT_NR_CLOCK_NANOSLEEP    230L
#define RBT_NR_EXIT_GROUP         231L
#define RBT_NR_EPOLL_WAIT         232L
#define RBT_NR_EPOLL_CTL          233L
#define RBT_NR_TGKILL             234L
#define RBT_NR_OPENAT             257L
#define RBT_NR_MKDIRAT            258L
#define RBT_NR_FCHOWNAT           260L
#define RBT_NR_NEWFSTATAT         262L
#define RBT_NR_UNLINKAT           263L
#define RBT_NR_RENAMEAT           264L
#define RBT_NR_LINKAT             265L
#define RBT_NR_SYMLINKAT          266L
#define RBT_NR_READLINKAT         267L
#define RBT_NR_FCHMODAT           268L
#define RBT_NR_FACCESSAT          269L
#define RBT_NR_PSELECT6           270L
#define RBT_NR_PPOLL              271L
#define RBT_NR_SET_ROBUST_LIST    273L
#define RBT_NR_SYNC_FILE_RANGE    277L
#define RBT_NR_EPOLL_PWAIT        281L
#define RBT_NR_SIGNALFD           282L
#define RBT_NR_EVENTFD            284L
#define RBT_NR_FALLOCATE          285L
#define RBT_NR_ACCEPT4            288L
#define RBT_NR_SIGNALFD4          289L
#define RBT_NR_EVENTFD2           290L
#define RBT_NR_EPOLL_CREATE1      291L
#define RBT_NR_DUP3               292L
#define RBT_NR_PIPE2              293L
#define RBT_NR_PREADV             295L
#define RBT_NR_PWRITEV            296L
#define RBT_NR_PRLIMIT64          302L
#define RBT_NR_RENAMEAT2          316L
#define RBT_NR_GETRANDOM          318L
#define RBT_NR_MEMFD_CREATE       319L
#define RBT_NR_STATX              332L
#define RBT_NR_CLONE3             435L
#define RBT_NR_FACCESSAT2         439L

/* --------------------------------------------------------------------------
 * Linux x86-64 ABI constants & structs (explicitly defined, zero host deps)
 * -------------------------------------------------------------------------- */
#define RBT_LX_AT_REMOVEDIR       0x200
#define RBT_LX_AT_EMPTY_PATH      0x1000
#define RBT_LX_W_OK               2
#define RBT_LX_X_OK               1

#define RBT_LX_PROT_NONE          0x0U
#define RBT_LX_PROT_READ          0x1U
#define RBT_LX_PROT_WRITE         0x2U
#define RBT_LX_PROT_EXEC          0x4U
#define RBT_LX_MAP_SHARED         0x01U
#define RBT_LX_MAP_PRIVATE        0x02U
#define RBT_LX_MAP_FIXED          0x10U
#define RBT_LX_MAP_FIXED_NOREPLACE 0x100000U
#define RBT_LX_MAP_ANONYMOUS      0x20U

#define RBT_LX_MFD_CLOEXEC        0x0001U
#define RBT_LX_MFD_ALLOW_SEALING  0x0002U

#define RBT_LX_SEGV_MAPERR        1
#define RBT_LX_SEGV_ACCERR        2

#define RBT_LX_S_IFLNK            0120000U
#define RBT_LX_S_IFREG            0100000U

#define RBT_LX_PROC_BUF_MAX       512U
#define RBT_LX_PROC_EXE_PATH      "/app/coreclr-host"

#define RBT_LX_MADVISE_NORMAL     0
#define RBT_LX_MADVISE_RANDOM     1
#define RBT_LX_MADVISE_SEQUENTIAL 2
#define RBT_LX_MADVISE_WILLNEED   3
#define RBT_LX_MADVISE_DONTNEED   4
#define RBT_LX_MADVISE_FREE       8
#define RBT_LX_MADVISE_DONTDUMP   16
#define RBT_LX_MADVISE_DODUMP     17

#define RBT_LX_CLONE_THREAD       0x00010000UL
#define RBT_LX_CLONE_SETTLS       0x00080000UL
#define RBT_LX_CLONE_PARENT_SETTID 0x00100000UL
#define RBT_LX_CLONE_CHILD_CLEARTID 0x00200000UL
#define RBT_LX_CLONE_CHILD_SETTID 0x01000000UL

#define RBT_LX_FUTEX_WAIT           0
#define RBT_LX_FUTEX_WAKE           1
#define RBT_LX_FUTEX_REQUEUE        3
#define RBT_LX_FUTEX_CMP_REQUEUE    4
#define RBT_LX_FUTEX_PRIVATE_FLAG   128
#define RBT_LX_FUTEX_CLOCK_REALTIME 256
#define RBT_LX_FUTEX_CMD_MASK       (~(RBT_LX_FUTEX_PRIVATE_FLAG | RBT_LX_FUTEX_CLOCK_REALTIME))

#define RBT_LX_ARCH_SET_FS        0x1002UL
#define RBT_LX_ARCH_GET_FS        0x1003UL

#define RBT_LX_PR_SET_NAME        15
#define RBT_LX_PR_GET_NAME        16

#define RBT_LX_CLOCK_REALTIME     0
#define RBT_LX_CLOCK_MONOTONIC    1
#define RBT_LX_CLOCK_MONOTONIC_RAW 4
#define RBT_LX_CLOCK_REALTIME_COARSE 5
#define RBT_LX_CLOCK_MONOTONIC_COARSE 6
#define RBT_LX_CLOCK_BOOTTIME     7
#define RBT_LX_TIMER_ABSTIME      1

#define RBT_LX_TCGETS             0x5401UL
#define RBT_LX_TIOCGWINSZ         0x5413UL
#define RBT_LX_FIONREAD           0x541BUL
#define RBT_LX_FIONBIO            0x5421UL

#define RBT_LX_F_GETLK            5
#define RBT_LX_F_SETLK            6
#define RBT_LX_F_SETLKW           7
#define RBT_LX_F_OFD_GETLK        36
#define RBT_LX_F_OFD_SETLK        37
#define RBT_LX_F_OFD_SETLKW       38
#define RBT_LX_F_UNLCK            2

#define RBT_LX_DT_DIR             4U
#define RBT_LX_DT_REG             8U

#define RBT_LX_OPEN_MASK (RBT_O_ACCMODE | RBT_O_CREAT | RBT_O_EXCL | \
                          RBT_O_TRUNC | RBT_O_APPEND | RBT_O_NONBLOCK | \
                          RBT_O_DIRECTORY | RBT_O_CLOEXEC)

#define RBT_LX_TMPFS_MAGIC        0x01021994UL
#define RBT_LX_PAGE_SIZE          4096UL
#define RBT_LX_BRK_PAGES_MAX      1024U /* 4 MiB cap on PAL-backed brk arena */
#define RBT_LX_DIR_BATCH_MAX      64U

struct rbt_kstat {
    uint64_t st_dev;
    uint64_t st_ino;
    uint64_t st_nlink;
    uint32_t st_mode;
    uint32_t st_uid;
    uint32_t st_gid;
    uint32_t __pad0;
    uint64_t st_rdev;
    int64_t  st_size;
    int64_t  st_blksize;
    int64_t  st_blocks;
    int64_t  st_atim_sec;
    int64_t  st_atim_nsec;
    int64_t  st_mtim_sec;
    int64_t  st_mtim_nsec;
    int64_t  st_ctim_sec;
    int64_t  st_ctim_nsec;
    int64_t  __unused[3];
};

struct rbt_kstatfs {
    uint64_t f_type;
    uint64_t f_bsize;
    uint64_t f_blocks;
    uint64_t f_bfree;
    uint64_t f_bavail;
    uint64_t f_files;
    uint64_t f_ffree;
    int32_t  f_fsid[2];
    uint64_t f_namelen;
    uint64_t f_frsize;
    uint64_t f_flags;
    uint64_t f_spare[4];
};

struct rbt_kiovec {
    void   *iov_base;
    size_t  iov_len;
};

struct rbt_ktimeval {
    int64_t tv_sec;
    int64_t tv_usec;
};

struct rbt_kitimerval {
    struct rbt_ktimeval it_interval;
    struct rbt_ktimeval it_value;
};

struct rbt_kwinsize {
    uint16_t ws_row;
    uint16_t ws_col;
    uint16_t ws_xpixel;
    uint16_t ws_ypixel;
};

struct rbt_kflock {
    int16_t l_type;
    int16_t l_whence;
    int64_t l_start;
    int64_t l_len;
    int32_t l_pid;
};

struct rbt_kutsname {
    char sysname[65];
    char nodename[65];
    char release[65];
    char version[65];
    char machine[65];
    char domainname[65];
};

struct rbt_ksysinfo {
    uint64_t uptime;
    uint64_t loads[3];
    uint64_t totalram;
    uint64_t freeram;
    uint64_t sharedram;
    uint64_t bufferram;
    uint64_t totalswap;
    uint64_t freeswap;
    uint16_t procs;
    uint16_t pad;
    uint32_t pad2;
    uint64_t totalhigh;
    uint64_t freehigh;
    uint32_t mem_unit;
    char     __reserved[256];
};

struct rbt_krlimit {
    uint64_t rlim_cur;
    uint64_t rlim_max;
};

struct rbt_krusage {
    struct rbt_ktimeval ru_utime;
    struct rbt_ktimeval ru_stime;
    int64_t ru_rest[14];
};

struct rbt_ktms {
    int64_t tms_utime;
    int64_t tms_stime;
    int64_t tms_cutime;
    int64_t tms_cstime;
};

struct rbt_kstack {
    void   *ss_sp;
    int32_t ss_flags;
    int32_t __pad;
    size_t  ss_size;
};

struct rbt_ksigaction {
    uintptr_t handler;
    uint64_t  flags;
    uintptr_t restorer;
    uint64_t  mask;
};

struct rbt_kmsghdr {
    void              *msg_name;
    uint32_t           msg_namelen;
    uint32_t           __pad0;
    struct rbt_kiovec *msg_iov;
    size_t             msg_iovlen;
    void              *msg_control;
    size_t             msg_controllen;
    int32_t            msg_flags;
    int32_t            __pad1;
};

#if defined(__GNUC__) || defined(__clang__)
struct __attribute__((packed)) rbt_kdirent64_hdr {
    uint64_t d_ino;
    int64_t  d_off;
    uint16_t d_reclen;
    uint8_t  d_type;
};

/* Packed x86-64 struct epoll_event (12 bytes). */
struct __attribute__((packed)) rbt_kepoll_event {
    uint32_t events;
    uint64_t data;
};
#else
#error "packed linux_dirent64/epoll_event requires GCC or Clang"
#endif

_Static_assert(sizeof(struct rbt_kstat) == 144U, "x86_64 struct stat size");
_Static_assert(sizeof(struct rbt_kepoll_event) == 12U, "x86_64 epoll_event size");
_Static_assert(sizeof(struct rbt_ksigaction) == 32U, "x86_64 k_sigaction size");
_Static_assert(sizeof(struct rbt_kstack) == 24U, "x86_64 stack_t size");
_Static_assert(sizeof(struct rbt_kutsname) == 390U, "x86_64 utsname size");
_Static_assert(sizeof(struct rbt_kdirent64_hdr) == 19U, "linux_dirent64 header");

/* --------------------------------------------------------------------------
 * Bridge-local state (process identity, umask, dir cursors, brk arena)
 * -------------------------------------------------------------------------- */
typedef struct rbt_dir_fd_state {
    bool     active;
    uint64_t cursor;
    char     path[RBT_POSIX_PATH_MAX];
} rbt_dir_fd_state_t;

typedef struct rbt_memfd_entry {
    bool     active;
    int64_t  handle;
    size_t   size_bytes;
    size_t   pages;
    uint32_t flags;
    char     name[32];
} rbt_memfd_entry_t;

typedef struct rbt_proc_fd_entry {
    bool   active;
    int    kind;
    size_t offset;
    size_t len;
    char   buf[RBT_LX_PROC_BUF_MAX];
} rbt_proc_fd_entry_t;

typedef struct rbt_musl_state {
    int64_t            pid;
    int64_t            ppid;
    int64_t            tid;
    uint32_t           uid;
    uint32_t           gid;
    uint32_t           umask;
    uint64_t           fs_base;
    uintptr_t          tid_addr;
    uintptr_t          robust_head;
    size_t             robust_len;
    char               comm[16];
    uint8_t                  *brk_base;
    size_t                    brk_mapped_pages;
    size_t                    brk_cur_off;
    const rbt_musl_mem_ops_t *mem_ops;
    int64_t                   last_exit_code;
    bool                      exited;
    uint64_t                  mempipe_va;
    uint64_t                  mempipe_bytes;
    bool                      mempipe_active;
    rbt_memfd_entry_t         memfds[RBT_MEMFD_MAX];
    rbt_proc_fd_entry_t       proc_fds[RBT_PROC_MAX_FDS];
    rbt_dir_fd_state_t        dirs[RBT_POSIX_MAX_FDS];
} rbt_musl_state_t;

static rbt_musl_state_t g_state = {
    .pid = 1,
    .ppid = 0,
    .tid = 1,
    .uid = 1000U,
    .gid = 1000U,
    .umask = 022U,
    .comm = "rbt-guest"
};

/* --------------------------------------------------------------------------
 * Ring-3 %fs:8 guard for rbt_pal.c vs musl struct pthread::dtv
 *
 * In musl x86-64, %fs:8 holds `uintptr_t *dtv`, whereas user/dotnet-pal/
 * rbt_pal.c writes its 32-bit errno to %fs:8 on failure. Saving and restoring
 * the 8-byte slot around direct ring-3 rbt_pal_* calls prevents corrupting
 * musl's TLS DTV while keeping all syscall instructions inside rbt_pal.o.
 * -------------------------------------------------------------------------- */
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
#ifdef RBT_PAL_USE_LIBC_ERRNO
static inline uint64_t rbt_musl_save_fs8(void) { return 0ULL; }
static inline int rbt_musl_restore_fs8_read_err(uint64_t saved) {
    (void)saved;
    int *ep = rbt_pal_errno();
    return (ep != NULL && *ep > 0) ? *ep : EIO;
}
static inline void rbt_musl_restore_fs8(uint64_t saved) { (void)saved; }
#else
static inline uint64_t rbt_musl_save_fs8(void) {
    uint64_t v = 0ULL;
    if (g_state.fs_base != 0ULL) {
        __asm__ volatile("movq %%fs:8, %0" : "=r"(v) : : "memory");
    }
    return v;
}

static inline int rbt_musl_restore_fs8_read_err(uint64_t saved) {
    int err = EIO;
    if (g_state.fs_base != 0ULL) {
        int32_t e = 0;
        __asm__ volatile("movl %%fs:8, %0" : "=r"(e) : : "memory");
        __asm__ volatile("movq %0, %%fs:8" : : "r"(saved) : "memory");
        if (e > 0) {
            err = (int)e;
        }
    }
    return err;
}

static inline void rbt_musl_restore_fs8(uint64_t saved) {
    if (g_state.fs_base != 0ULL) {
        __asm__ volatile("movq %0, %%fs:8" : : "r"(saved) : "memory");
    }
}
#endif
#endif

static inline long neg_err(int err) {
    return (err > 0) ? -(long)err : -(long)EIO;
}

static inline long posix_fail(const rbt_posix_ctx_t *ctx) {
    int e = rbt_posix_errno(ctx);
    return neg_err(e > 0 ? e : EIO);
}

static inline long net_fail(const rbt_posix_net_ctx_t *net) {
    int e = rbt_posix_net_errno(net);
    return neg_err(e > 0 ? e : EIO);
}

static inline int pal_last_errno(const rbt_pal_backend_t *pal, int fallback) {
    if (pal != NULL && pal->get_errno != NULL) {
        int *ep = pal->get_errno(pal->user);
        if (ep != NULL && *ep > 0) {
            return rbt_pal_err_to_posix(*ep);
        }
    }
    return fallback;
}

static inline int lx_dirfd(long dfd) {
    return (dfd == -100L) ? RBT_AT_FDCWD : (int)dfd;
}

static int resolve_abs_path(const rbt_posix_ctx_t *ctx, long dirfd, const char *path,
                            char out_abs[RBT_POSIX_PATH_MAX],
                            const rbt_mount_t **out_mnt) {
    if (path == NULL) {
        return -EFAULT;
    }
    const rbt_mount_t *mnt = NULL;
    char rel[RBT_POSIX_PATH_MAX];
    int rc = rbt_vfs_resolve_path(ctx, lx_dirfd(dirfd), path,
                                  out_abs, RBT_POSIX_PATH_MAX,
                                  &mnt, rel, sizeof(rel));
    if (rc != 0) {
        return neg_err(rc > 0 ? rc : -rc);
    }
    if (out_mnt != NULL) {
        *out_mnt = mnt;
    }
    return 0;
}

static void fill_kstat(const rbt_stat_t *src, struct rbt_kstat *dst) {
    (void)memset(dst, 0, sizeof(*dst));
    dst->st_dev = 1ULL;
    dst->st_ino = src->st_ino ? src->st_ino : 1ULL;
    dst->st_nlink = src->st_nlink ? (uint64_t)src->st_nlink : 1ULL;
    dst->st_mode = src->st_mode;
    dst->st_uid = src->st_uid;
    dst->st_gid = src->st_gid;
    dst->st_size = src->st_size;
    dst->st_blksize = 4096;
    dst->st_blocks = (src->st_size > 0) ? ((src->st_size + 511) / 512) : 0;
    int64_t sec = (int64_t)(src->st_mtime_ns / 1000000000ULL);
    int64_t nsec = (int64_t)(src->st_mtime_ns % 1000000000ULL);
    dst->st_atim_sec = sec;
    dst->st_atim_nsec = nsec;
    dst->st_mtim_sec = sec;
    dst->st_mtim_nsec = nsec;
    dst->st_ctim_sec = sec;
    dst->st_ctim_nsec = nsec;
}

static void fill_kstatfs(struct rbt_kstatfs *dst) {
    (void)memset(dst, 0, sizeof(*dst));
    dst->f_type = RBT_LX_TMPFS_MAGIC;
    dst->f_bsize = RBT_LX_PAGE_SIZE;
    dst->f_frsize = RBT_LX_PAGE_SIZE;
    dst->f_blocks = 16384ULL;
    dst->f_bfree = 8192ULL;
    dst->f_bavail = 8192ULL;
    dst->f_files = 4096ULL;
    dst->f_ffree = 2048ULL;
    dst->f_namelen = RBT_POSIX_NAME_MAX - 1U;
}

static void track_dir_if_needed(rbt_posix_ctx_t *ctx, int fd, const char *abs_path) {
    if (fd < 0 || (size_t)fd >= RBT_POSIX_MAX_FDS) {
        return;
    }
    g_state.dirs[fd].active = false;
    g_state.dirs[fd].cursor = 0ULL;
    g_state.dirs[fd].path[0] = '\0';
    if (abs_path == NULL) {
        return;
    }
    rbt_stat_t st;
    if (rbt_posix_fstat(ctx, fd, &st) == 0 &&
        (st.st_mode & RBT_S_IFMT) == RBT_S_IFDIR) {
        size_t len = strlen(abs_path);
        if (len < sizeof(g_state.dirs[fd].path)) {
            (void)memcpy(g_state.dirs[fd].path, abs_path, len + 1U);
            g_state.dirs[fd].active = true;
        }
    }
}

static void clear_dir_state(int fd) {
    if (fd >= 0 && (size_t)fd < RBT_POSIX_MAX_FDS) {
        g_state.dirs[fd].active = false;
        g_state.dirs[fd].cursor = 0ULL;
        g_state.dirs[fd].path[0] = '\0';
    }
}

static long map_lx_prot_to_rbt(uint32_t prot, uint32_t *out_rbt) {
    /* Strict W^X: reject any writable+executable mapping or transition. */
    if ((prot & (RBT_LX_PROT_WRITE | RBT_LX_PROT_EXEC)) ==
        (RBT_LX_PROT_WRITE | RBT_LX_PROT_EXEC)) {
        return -EACCES;
    }
    if ((prot & ~(RBT_LX_PROT_READ | RBT_LX_PROT_WRITE | RBT_LX_PROT_EXEC)) != 0U) {
        return -EINVAL;
    }
    if (prot == RBT_LX_PROT_NONE) {
        *out_rbt = RBT_PROT_NOACCESS;
    } else if (prot == RBT_LX_PROT_READ) {
        *out_rbt = RBT_PROT_READONLY;
    } else if ((prot & RBT_LX_PROT_WRITE) != 0U) {
        *out_rbt = RBT_PROT_READWRITE;
    } else {
        *out_rbt = RBT_PROT_EXECREAD;
    }
    return 0;
}

static void *pal_alloc_pages_safe(const rbt_pal_backend_t *pal,
                                  uint64_t hint_va, size_t pages,
                                  uint32_t prot, int *out_err) {
    *out_err = 0;
    if (g_state.mem_ops != NULL && g_state.mem_ops->alloc_pages != NULL) {
        return g_state.mem_ops->alloc_pages(g_state.mem_ops->user, hint_va, pages, prot, out_err);
    }
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    if (pal == rbt_pal_default_backend()) {
        uint64_t saved = rbt_musl_save_fs8();
        void *p = rbt_pal_alloc_pages(hint_va, pages, prot);
        if (p == NULL) {
            *out_err = rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
            return NULL;
        }
        rbt_musl_restore_fs8(saved);
        return p;
    }
#endif
    (void)pal; (void)hint_va; (void)pages; (void)prot;
    *out_err = ENOSYS;
    return NULL;
}

/* Helper: invoke rbt_pal_free_pages / protect_pages safely on ring-3. */
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
static int pal_free_pages_ring3(void *addr, size_t pages) {
    uint64_t saved = rbt_musl_save_fs8();
    int rc = rbt_pal_free_pages(addr, pages);
    if (rc < 0) {
        return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
    }
    rbt_musl_restore_fs8(saved);
    return 0;
}

static int pal_protect_pages_ring3(void *addr, size_t pages, uint32_t prot) {
    uint64_t saved = rbt_musl_save_fs8();
    int rc = rbt_pal_protect_pages(addr, pages, prot);
    if (rc < 0) {
        return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
    }
    rbt_musl_restore_fs8(saved);
    return 0;
}

static int pal_protect_pages_ex_ring3(void *addr, size_t pages, uint32_t prot, uint32_t *out_old_prot) {
    uint64_t saved = rbt_musl_save_fs8();
    int rc = rbt_pal_protect_pages_ex(addr, pages, prot, out_old_prot);
    if (rc < 0) {
        return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
    }
    rbt_musl_restore_fs8(saved);
    return 0;
}
#endif

static int bridge_clock_ns(const rbt_pal_backend_t *pal, uint64_t *out_ns) {
    if (pal == NULL || pal->clock_now_ns == NULL) {
        return -EACCES;
    }
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    if (pal == rbt_pal_default_backend()) {
        uint64_t saved = rbt_musl_save_fs8();
        int rc = rbt_pal_clock_now_ns(out_ns);
        if (rc < 0) {
            return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
        }
        rbt_musl_restore_fs8(saved);
        return 0;
    }
#endif
    int rc = pal->clock_now_ns(pal->user, out_ns);
    if (rc < 0) {
        return neg_err(pal_last_errno(pal, EIO));
    }
    return 0;
}

static long bridge_getrandom(const rbt_pal_backend_t *pal,
                             void *buf, size_t len, uint32_t flags) {
    if (pal == NULL || pal->get_random == NULL) {
        return -EACCES;
    }
    if ((flags & ~(RBT_GRND_NONBLOCK | RBT_GRND_RANDOM)) != 0U) {
        return -EINVAL;
    }
    if (len == 0U) {
        return 0;
    }
    if (buf == NULL) {
        return -EFAULT;
    }
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    if (pal == rbt_pal_default_backend()) {
        uint64_t saved = rbt_musl_save_fs8();
        int rc = rbt_pal_get_random(buf, len);
        if (rc < 0) {
            return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
        }
        rbt_musl_restore_fs8(saved);
        return (long)len;
    }
#endif
    int64_t n = rbt_pal_adapter_getrandom(pal, buf, len, flags);
    if (n < 0) {
        return neg_err(pal_last_errno(pal, EIO));
    }
    return (long)n;
}

/* --------------------------------------------------------------------------
 * Public lifecycle API
 * -------------------------------------------------------------------------- */
void rbt_musl_bridge_init(const rbt_musl_bridge_cfg_t *cfg) {
    rbt_musl_bridge_reset();
    if (cfg == NULL) {
        return;
    }
    rbt_posix_set_process_ctx(cfg->posix);
    rbt_posix_set_net_ctx(cfg->net);
    rbt_posix_set_sig_ctx(cfg->sig);
    rbt_posix_set_pal_backend(cfg->pal);
    g_state.mem_ops = cfg->mem;
    if (cfg->pid > 0) {
        g_state.pid = cfg->pid;
    }
    g_state.ppid = cfg->ppid;
    g_state.tid = (cfg->tid > 0) ? cfg->tid : g_state.pid;
    g_state.uid = cfg->uid;
    g_state.gid = cfg->gid;
    g_state.umask = cfg->umask & 0777U;
}

void rbt_musl_bridge_reset(void) {
    (void)memset(&g_state, 0, sizeof(g_state));
    g_state.pid = 1;
    g_state.ppid = 0;
    g_state.tid = 1;
    g_state.uid = 1000U;
    g_state.gid = 1000U;
    g_state.umask = 022U;
    (void)memcpy(g_state.comm, "rbt-guest", 10U);
}

void rbt_musl_bridge_bind_pipe(uint64_t va, uint64_t bytes) {
    if (va != 0ULL && bytes >= 8192ULL && (va & (RBT_LX_PAGE_SIZE - 1U)) == 0ULL &&
        (bytes & (RBT_LX_PAGE_SIZE - 1U)) == 0ULL) {
        g_state.mempipe_va = va;
        g_state.mempipe_bytes = bytes;
        g_state.mempipe_active = true;
    } else {
        g_state.mempipe_va = 0ULL;
        g_state.mempipe_bytes = 0ULL;
        g_state.mempipe_active = false;
    }
}

void rbt_musl_bridge_probe_pipe(uint64_t pipe_cap) {
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    uint64_t va = 0ULL;
    uint64_t bytes = 0ULL;
    uint64_t saved = rbt_musl_save_fs8();
    int rc = rbt_pal_pipe_map(pipe_cap, &va, &bytes);
    rbt_musl_restore_fs8(saved);
    if (rc == 0 && va != 0ULL && bytes >= 8192ULL) {
        rbt_musl_bridge_bind_pipe(va, bytes);
    }
#else
    (void)pipe_cap;
#endif
}

int rbt_musl_bridge_mempipe_fd(void) {
    return g_state.mempipe_active ? RBT_MEMPIPE_FD : -1;
}

/* --------------------------------------------------------------------------
 * #PF -> SIGSEGV ucontext_t translation helpers
 * -------------------------------------------------------------------------- */
int rbt_musl_translate_pf_to_sigsegv(
    uint64_t fault_va,
    uint64_t error_code,
    const rbt_ucontext_t *src_uctx,
    rbt_musl_sigsegv_info_t *out_info)
{
    if (out_info == NULL) {
        return -EINVAL;
    }
    (void)memset(out_info, 0, sizeof(*out_info));
    uint64_t eff_va = fault_va;
    if (src_uctx != NULL) {
        if (src_uctx->magic != RBT_UCONTEXT_MAGIC ||
            src_uctx->version != RBT_UCONTEXT_VERSION) {
            return -EINVAL;
        }
        if (eff_va == 0ULL && src_uctx->fault_addr != 0ULL) {
            eff_va = src_uctx->fault_addr;
        }
        out_info->rip = src_uctx->rip;
        out_info->rsp = src_uctx->rsp;
        out_info->rbp = src_uctx->rbp;
        out_info->rax = src_uctx->rax;
        out_info->rbx = src_uctx->rbx;
        out_info->rcx = src_uctx->rcx;
        out_info->rdx = src_uctx->rdx;
        out_info->rsi = src_uctx->rsi;
        out_info->rdi = src_uctx->rdi;
        out_info->r8  = src_uctx->r8;
        out_info->r9  = src_uctx->r9;
        out_info->r10 = src_uctx->r10;
        out_info->r11 = src_uctx->r11;
        out_info->r12 = src_uctx->r12;
        out_info->r13 = src_uctx->r13;
        out_info->r14 = src_uctx->r14;
        out_info->r15 = src_uctx->r15;
        out_info->rflags = (src_uctx->rflags & RBT_RFLAGS_USER_SAFE_MASK) |
                           RBT_RFLAGS_FORCED_BITS;
    }
    out_info->si_signo = RBT_SIGSEGV;
    out_info->si_errno = 0;
    out_info->si_code = ((error_code & 1ULL) != 0ULL) ? RBT_LX_SEGV_ACCERR : RBT_LX_SEGV_MAPERR;
    out_info->si_addr = eff_va;
    out_info->err = error_code;
    return 0;
}

int rbt_musl_dispatch_pf_sigsegv(
    uint64_t fault_va,
    uint64_t error_code,
    rbt_ucontext_t *uctx)
{
    rbt_posix_sig_ctx_t *sig = rbt_posix_get_sig_ctx();
    if (sig == NULL) {
        return -EACCES;
    }
    rbt_musl_sigsegv_info_t info_x;
    int trc = rbt_musl_translate_pf_to_sigsegv(fault_va, error_code, uctx, &info_x);
    if (trc != 0) {
        return trc;
    }
    rbt_siginfo_t si;
    (void)memset(&si, 0, sizeof(si));
    si.si_signo = info_x.si_signo;
    si.si_errno = info_x.si_errno;
    si.si_code = info_x.si_code;
    si.si_tid = (int32_t)g_state.tid;
    si.si_addr = info_x.si_addr;
    si.si_err_code = info_x.err;
    if (uctx != NULL) {
        uctx->signo = RBT_SIGSEGV;
        uctx->fault_addr = info_x.si_addr;
        uctx->err_code = info_x.err;
        uctx->rflags = info_x.rflags;
    }
    return rbt_posix_sig_dispatch(sig, RBT_SIGSEGV, &si, uctx);
}

/* --------------------------------------------------------------------------
 * Synthetic read-only /proc entries (freestanding, zero libc printf deps)
 * -------------------------------------------------------------------------- */
typedef struct rbt_strbuf {
    char  *dst;
    size_t cap;
    size_t len;
} rbt_strbuf_t;

static void sb_putc(rbt_strbuf_t *sb, char c) {
    if (sb->len + 1U < sb->cap) {
        sb->dst[sb->len] = c;
    }
    sb->len++;
}

static void sb_puts(rbt_strbuf_t *sb, const char *s) {
    if (s == NULL) {
        return;
    }
    while (*s != '\0') {
        sb_putc(sb, *s++);
    }
}

static void sb_putu(rbt_strbuf_t *sb, uint64_t v) {
    char tmp[24];
    size_t n = 0U;
    if (v == 0ULL) {
        sb_putc(sb, '0');
        return;
    }
    while (v > 0ULL && n < sizeof(tmp)) {
        tmp[n++] = (char)('0' + (v % 10ULL));
        v /= 10ULL;
    }
    while (n > 0U) {
        sb_putc(sb, tmp[--n]);
    }
}

static void sb_puti(rbt_strbuf_t *sb, int64_t v) {
    if (v < 0) {
        sb_putc(sb, '-');
        sb_putu(sb, (uint64_t)(-(v + 1)) + 1ULL);
    } else {
        sb_putu(sb, (uint64_t)v);
    }
}

static bool is_proc_fd(int fd) {
    return fd >= RBT_PROC_FD_BASE &&
           fd < RBT_PROC_FD_BASE + (int)RBT_PROC_MAX_FDS &&
           g_state.proc_fds[fd - RBT_PROC_FD_BASE].active;
}

static bool is_memfd_fd(int fd) {
    return fd >= RBT_MEMFD_FD_BASE &&
           fd < RBT_MEMFD_FD_BASE + (int)RBT_MEMFD_MAX &&
           g_state.memfds[fd - RBT_MEMFD_FD_BASE].active;
}

enum {
    RBT_PROC_NONE = 0,
    RBT_PROC_MEMINFO,
    RBT_PROC_SELF_STAT,
    RBT_PROC_SELF_STATM,
    RBT_PROC_SELF_STATUS,
    RBT_PROC_SELF_MAPS,
    RBT_PROC_SELF_EXE,
    RBT_PROC_SYS_CPU_RANGE,
    RBT_PROC_URANDOM,
    RBT_PROC_ETC_PASSWD,
    RBT_PROC_ETC_GROUP,
    RBT_PROC_MOUNTS
};

static bool match_proc_pid_prefix(const char *path, const char **out_rest) {
    if (strncmp(path, "/proc/self/", 11U) == 0) {
        *out_rest = path + 11U;
        return true;
    }
    if (strncmp(path, "/proc/", 6U) != 0) {
        return false;
    }
    const char *p = path + 6U;
    if (*p < '0' || *p > '9') {
        return false;
    }
    int64_t val = 0;
    while (*p >= '0' && *p <= '9') {
        if (val > 1000000000LL) {
            return false;
        }
        val = val * 10 + (int64_t)(*p - '0');
        p++;
    }
    if (*p != '/' || val != g_state.pid) {
        return false;
    }
    *out_rest = p + 1U;
    return true;
}

static int classify_proc_path(const char *path) {
    if (path == NULL) {
        return RBT_PROC_NONE;
    }
    if (strcmp(path, "/dev/urandom") == 0 ||
        strcmp(path, "/dev/random") == 0) {
        return RBT_PROC_URANDOM;
    }
    if (strcmp(path, "/sys/devices/system/cpu/possible") == 0 ||
        strcmp(path, "/sys/devices/system/cpu/online") == 0 ||
        strcmp(path, "/sys/devices/system/cpu/present") == 0) {
        return RBT_PROC_SYS_CPU_RANGE;
    }
    if (strcmp(path, "/etc/passwd") == 0) {
        return RBT_PROC_ETC_PASSWD;
    }
    if (strcmp(path, "/etc/group") == 0) {
        return RBT_PROC_ETC_GROUP;
    }
    if (strncmp(path, "/proc/", 6U) != 0) {
        return RBT_PROC_NONE;
    }
    if (strcmp(path, "/proc/meminfo") == 0) {
        return RBT_PROC_MEMINFO;
    }
    if (strcmp(path, "/proc/mounts") == 0 ||
        strcmp(path, "/proc/self/mounts") == 0) {
        return RBT_PROC_MOUNTS;
    }
    const char *rest = NULL;
    if (!match_proc_pid_prefix(path, &rest)) {
        return RBT_PROC_NONE;
    }
    if (strcmp(rest, "stat") == 0) return RBT_PROC_SELF_STAT;
    if (strcmp(rest, "statm") == 0) return RBT_PROC_SELF_STATM;
    if (strcmp(rest, "status") == 0) return RBT_PROC_SELF_STATUS;
    if (strcmp(rest, "maps") == 0) return RBT_PROC_SELF_MAPS;
    if (strcmp(rest, "exe") == 0) return RBT_PROC_SELF_EXE;
    return RBT_PROC_NONE;
}

static int classify_synth_path(const char *path) {
    if (path == NULL) return 0;
    if (strcmp(path, "/proc") == 0 ||
        strcmp(path, "/proc/self") == 0 ||
        strcmp(path, "/etc") == 0 ||
        strcmp(path, "/app") == 0) {
        return 1; /* synthetic directory */
    }
    if (strcmp(path, RBT_LX_PROC_EXE_PATH) == 0 ||
        strcmp(path, "/app/postgres") == 0) {
        return 2; /* synthetic executable regular file */
    }
    return 0;
}

static void fill_synth_kstat(int skind, struct rbt_kstat *kst) {
    (void)memset(kst, 0, sizeof(*kst));
    if (skind == 1) {
        kst->st_mode = 0040555U; /* S_IFDIR | 0555 */
        kst->st_nlink = 2U;
        kst->st_size = 0;
    } else {
        kst->st_mode = RBT_LX_S_IFREG | 0555U;
        kst->st_nlink = 1U;
        kst->st_size = 4096;
        kst->st_blocks = 8;
    }
    kst->st_blksize = 4096;
}

static size_t format_proc_content(int kind, char *dst, size_t cap) {
    rbt_strbuf_t sb = { dst, cap, 0U };
    const char *comm = g_state.comm[0] ? g_state.comm : "rbt-guest";
    switch (kind) {
    case RBT_PROC_MEMINFO:
        sb_puts(&sb, "MemTotal:         524288 kB\n");
        sb_puts(&sb, "MemFree:          393216 kB\n");
        sb_puts(&sb, "MemAvailable:     393216 kB\n");
        sb_puts(&sb, "Buffers:               0 kB\n");
        sb_puts(&sb, "Cached:                0 kB\n");
        sb_puts(&sb, "SwapTotal:             0 kB\n");
        sb_puts(&sb, "SwapFree:              0 kB\n");
        break;
    case RBT_PROC_SELF_STAT:
        sb_puti(&sb, g_state.pid);
        sb_puts(&sb, " (");
        sb_puts(&sb, comm);
        sb_puts(&sb, ") R ");
        sb_puti(&sb, g_state.ppid);
        sb_puts(&sb, " ");
        sb_puti(&sb, g_state.pid);
        sb_puts(&sb, " ");
        sb_puti(&sb, g_state.pid);
        sb_puts(&sb, " 0 -1 4194304 0 0 0 0 0 0 0 0 20 0 1 0 1 16777216 4096 18446744073709551615 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\n");
        break;
    case RBT_PROC_SELF_STATM:
        sb_puts(&sb, "4096 1024 0 256 0 1024 0\n");
        break;
    case RBT_PROC_SELF_STATUS:
        sb_puts(&sb, "Name:\t");
        sb_puts(&sb, comm);
        sb_puts(&sb, "\nState:\tR (running)\nTgid:\t");
        sb_puti(&sb, g_state.pid);
        sb_puts(&sb, "\nPid:\t");
        sb_puti(&sb, g_state.pid);
        sb_puts(&sb, "\nPPid:\t");
        sb_puti(&sb, g_state.ppid);
        sb_puts(&sb, "\nUid:\t");
        sb_putu(&sb, g_state.uid);
        sb_puts(&sb, "\t");
        sb_putu(&sb, g_state.uid);
        sb_puts(&sb, "\t");
        sb_putu(&sb, g_state.uid);
        sb_puts(&sb, "\t");
        sb_putu(&sb, g_state.uid);
        sb_puts(&sb, "\nGid:\t");
        sb_putu(&sb, g_state.gid);
        sb_puts(&sb, "\t");
        sb_putu(&sb, g_state.gid);
        sb_puts(&sb, "\t");
        sb_putu(&sb, g_state.gid);
        sb_puts(&sb, "\t");
        sb_putu(&sb, g_state.gid);
        sb_puts(&sb, "\nVmSize:\t   16384 kB\nVmRSS:\t    4096 kB\nThreads:\t1\n");
        break;
    case RBT_PROC_SELF_MAPS:
        sb_puts(&sb, "8000010000-8000020000 r-xp 00000000 00:00 0 ");
        sb_puts(&sb, RBT_LX_PROC_EXE_PATH);
        sb_puts(&sb, "\n8010000000-8010800000 rw-p 00000000 00:00 0 [stack]\n");
        break;
    case RBT_PROC_SELF_EXE:
        sb_puts(&sb, RBT_LX_PROC_EXE_PATH);
        break;
    case RBT_PROC_SYS_CPU_RANGE:
        sb_puts(&sb, "0\n");
        break;
    case RBT_PROC_ETC_PASSWD:
        sb_puts(&sb, "postgres:x:");
        sb_putu(&sb, g_state.uid);
        sb_puts(&sb, ":");
        sb_putu(&sb, g_state.gid);
        sb_puts(&sb, ":postgres:/pgdata:/bin/sh\nroot:x:0:0:root:/root:/bin/sh\n");
        break;
    case RBT_PROC_ETC_GROUP:
        sb_puts(&sb, "postgres:x:");
        sb_putu(&sb, g_state.gid);
        sb_puts(&sb, ":postgres\n");
        break;
    case RBT_PROC_MOUNTS:
        sb_puts(&sb, "tmpfs / tmpfs rw,relatime 0 0\n");
        sb_puts(&sb, "tmpfs /tmp tmpfs rw,relatime 0 0\n");
        sb_puts(&sb, "rpk /pkg rpk ro,relatime 0 0\n");
        break;
    default:
        break;
    }
    if (sb.len >= cap) {
        if (cap > 0U) {
            dst[cap - 1U] = '\0';
            return cap - 1U;
        }
        return 0U;
    }
    dst[sb.len] = '\0';
    return sb.len;
}

static long proc_open_synth(int kind, uint32_t flags) {
    if ((flags & RBT_O_ACCMODE) != RBT_O_RDONLY) {
        return -EACCES;
    }
    if (kind == RBT_PROC_SELF_EXE) {
        /* Opening /proc/self/exe directly is not backed by an asset fd. */
        return -EACCES;
    }
    for (size_t i = 0U; i < RBT_PROC_MAX_FDS; i++) {
        if (!g_state.proc_fds[i].active) {
            rbt_proc_fd_entry_t *e = &g_state.proc_fds[i];
            e->active = true;
            e->kind = kind;
            e->offset = 0U;
            e->len = (kind == RBT_PROC_URANDOM) ? 0U : format_proc_content(kind, e->buf, sizeof(e->buf));
            return (long)(RBT_PROC_FD_BASE + (int)i);
        }
    }
    return -EMFILE;
}

static long proc_read_slice(rbt_proc_fd_entry_t *e, void *buf, size_t count,
                            size_t off, bool advance) {
    if (buf == NULL && count > 0U) {
        return -EFAULT;
    }
    if (off >= e->len || count == 0U) {
        return 0L;
    }
    size_t avail = e->len - off;
    size_t take = (count < avail) ? count : avail;
    (void)memcpy(buf, e->buf + off, take);
    if (advance) {
        e->offset = off + take;
    }
    return (long)take;
}

static void fill_proc_kstat(int kind, size_t size_bytes, struct rbt_kstat *kst) {
    (void)memset(kst, 0, sizeof(*kst));
    kst->st_dev = 4ULL;
    kst->st_ino = (uint64_t)(1000 + kind);
    kst->st_nlink = 1ULL;
    kst->st_mode = (kind == RBT_PROC_SELF_EXE) ? (RBT_LX_S_IFLNK | 0777U)
                                               : (RBT_LX_S_IFREG | 0444U);
    kst->st_uid = g_state.uid;
    kst->st_gid = g_state.gid;
    kst->st_size = (int64_t)size_bytes;
    kst->st_blksize = 4096;
    kst->st_blocks = (size_bytes > 0U) ? (int64_t)((size_bytes + 511U) / 512U) : 0;
}

/* --------------------------------------------------------------------------
 * memfd_create + ftruncate + mmap(MAP_SHARED) helpers
 * -------------------------------------------------------------------------- */
static long sys_memfd_create_impl(const rbt_pal_backend_t *pal,
                                  const char *name, uint32_t flags) {
    if (pal == NULL) {
        return -EACCES;
    }
    if (name == NULL) {
        return -EFAULT;
    }
    if ((flags & ~(RBT_LX_MFD_CLOEXEC | RBT_LX_MFD_ALLOW_SEALING)) != 0U) {
        return -EINVAL;
    }
    for (size_t i = 0U; i < RBT_MEMFD_MAX; i++) {
        if (!g_state.memfds[i].active) {
            rbt_memfd_entry_t *e = &g_state.memfds[i];
            (void)memset(e, 0, sizeof(*e));
            e->active = true;
            e->handle = -1;
            e->flags = flags;
            size_t n = 0U;
            while (n + 1U < sizeof(e->name) && name[n] != '\0') {
                e->name[n] = name[n];
                n++;
            }
            e->name[n] = '\0';
            return (long)(RBT_MEMFD_FD_BASE + (int)i);
        }
    }
    return -EMFILE;
}

static long sys_memfd_ftruncate_impl(const rbt_pal_backend_t *pal, int fd, int64_t length) {
    if (pal == NULL) {
        return -EACCES;
    }
    if (length < 0) {
        return -EINVAL;
    }
    rbt_memfd_entry_t *e = &g_state.memfds[fd - RBT_MEMFD_FD_BASE];
    if (length == 0) {
        e->size_bytes = 0U;
        return 0L;
    }
    uint64_t ulen = (uint64_t)length;
    if (ulen > UINT64_MAX - (RBT_LX_PAGE_SIZE - 1U)) {
        return -EINVAL;
    }
    size_t need_pages = (size_t)((ulen + (RBT_LX_PAGE_SIZE - 1U)) / RBT_LX_PAGE_SIZE);
    if (e->handle < 0) {
        int64_t h = -1;
        int err = 0;
        if (g_state.mem_ops != NULL && g_state.mem_ops->memfd_create != NULL) {
            h = g_state.mem_ops->memfd_create(g_state.mem_ops->user, need_pages, e->flags, &err);
            if (h < 0) {
                return neg_err(err > 0 ? err : ENOMEM);
            }
        }
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
        else if (pal == rbt_pal_default_backend()) {
            uint64_t saved = rbt_musl_save_fs8();
            h = rbt_pal_memfd_create(need_pages, e->flags);
            if (h < 0) {
                return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
            }
            rbt_musl_restore_fs8(saved);
        }
#endif
        else {
            return -ENOSYS;
        }
        e->handle = h;
        e->pages = need_pages;
        e->size_bytes = (size_t)ulen;
        return 0L;
    }
    if (need_pages <= e->pages) {
        e->size_bytes = (size_t)ulen;
        return 0L;
    }
    return -EINVAL;
}

/* --------------------------------------------------------------------------
 * Internal syscall handlers
 * -------------------------------------------------------------------------- */
static long sys_openat_impl(rbt_posix_ctx_t *ctx, long dirfd, const char *path,
                            uint32_t flags, uint32_t mode) {
    if (path == NULL) {
        return -EFAULT;
    }
    int pkind = classify_proc_path(path);
    if (pkind != RBT_PROC_NONE) {
        return proc_open_synth(pkind, flags);
    }
    if (ctx == NULL) {
        return -EACCES;
    }
    char abs_path[RBT_POSIX_PATH_MAX];
    int rc = resolve_abs_path(ctx, dirfd, path, abs_path, NULL);
    if (rc != 0) {
        return rc;
    }
    uint32_t rbt_flags = flags & RBT_LX_OPEN_MASK;
    uint32_t eff_mode = mode & ~g_state.umask;
    int fd = rbt_posix_openat(ctx, lx_dirfd(dirfd), path, rbt_flags, eff_mode);
    if (fd < 0) {
        return posix_fail(ctx);
    }
    track_dir_if_needed(ctx, fd, abs_path);
    return (long)fd;
}

static long sys_getdents64_impl(rbt_posix_ctx_t *ctx, int fd,
                                void *dirp, size_t count) {
    if (ctx == NULL) {
        return -EACCES;
    }
    if (dirp == NULL) {
        return -EFAULT;
    }
    if (fd < 0 || (size_t)fd >= RBT_POSIX_MAX_FDS || !g_state.dirs[fd].active) {
        rbt_stat_t st;
        if (rbt_posix_fstat(ctx, fd, &st) != 0) {
            return posix_fail(ctx);
        }
        return -ENOTDIR;
    }
    rbt_dirent_t entries[RBT_LX_DIR_BATCH_MAX];
    uint64_t total = 0ULL;
    int64_t got = rbt_posix_list(ctx, g_state.dirs[fd].path,
                                 entries, RBT_LX_DIR_BATCH_MAX, &total);
    if (got < 0) {
        return posix_fail(ctx);
    }
    uint64_t idx = g_state.dirs[fd].cursor;
    if (idx >= (uint64_t)got) {
        return 0L;
    }
    unsigned char *out = (unsigned char *)dirp;
    size_t written = 0U;
    while (idx < (uint64_t)got) {
        const rbt_dirent_t *ent = &entries[idx];
        size_t name_len = (size_t)ent->name_len;
        if (name_len >= RBT_POSIX_NAME_MAX) {
            name_len = strlen(ent->name);
        }
        size_t raw_len = sizeof(struct rbt_kdirent64_hdr) + name_len + 1U;
        size_t reclen = (raw_len + 7U) & ~(size_t)7U;
        if (written + reclen > count) {
            if (written == 0U) {
                return -EINVAL;
            }
            break;
        }
        struct rbt_kdirent64_hdr hdr;
        hdr.d_ino = idx + 1ULL;
        hdr.d_off = (int64_t)(idx + 1ULL);
        hdr.d_reclen = (uint16_t)reclen;
        hdr.d_type = ent->is_dir ? (uint8_t)RBT_LX_DT_DIR : (uint8_t)RBT_LX_DT_REG;
        (void)memset(out + written, 0, reclen);
        (void)memcpy(out + written, &hdr, sizeof(hdr));
        (void)memcpy(out + written + sizeof(hdr), ent->name, name_len);
        written += reclen;
        idx++;
    }
    g_state.dirs[fd].cursor = idx;
    return (long)written;
}

static long sys_readv_impl(rbt_posix_ctx_t *ctx, int fd,
                           const struct rbt_kiovec *iov, int iovcnt) {
    if (ctx == NULL) {
        return -EACCES;
    }
    if (iovcnt < 0 || (iovcnt > 0 && iov == NULL)) {
        return -EINVAL;
    }
    long total = 0;
    for (int i = 0; i < iovcnt; i++) {
        if (iov[i].iov_len == 0U) {
            continue;
        }
        if (iov[i].iov_base == NULL) {
            return (total > 0) ? total : -EFAULT;
        }
        int64_t n = rbt_posix_read(ctx, fd, iov[i].iov_base, iov[i].iov_len);
        if (n < 0) {
            return (total > 0) ? total : posix_fail(ctx);
        }
        total += (long)n;
        if ((size_t)n < iov[i].iov_len) {
            break;
        }
    }
    return total;
}

static long sys_writev_impl(rbt_posix_ctx_t *ctx, int fd,
                            const struct rbt_kiovec *iov, int iovcnt) {
    if (ctx == NULL) {
        return -EACCES;
    }
    if (iovcnt < 0 || (iovcnt > 0 && iov == NULL)) {
        return -EINVAL;
    }
    long total = 0;
    for (int i = 0; i < iovcnt; i++) {
        if (iov[i].iov_len == 0U) {
            continue;
        }
        if (iov[i].iov_base == NULL) {
            return (total > 0) ? total : -EFAULT;
        }
        int64_t n = rbt_posix_write(ctx, fd, iov[i].iov_base, iov[i].iov_len);
        if (n < 0) {
            return (total > 0) ? total : posix_fail(ctx);
        }
        total += (long)n;
        if ((size_t)n < iov[i].iov_len) {
            break;
        }
    }
    return total;
}

static long sys_select_impl(rbt_posix_ctx_t *ctx, int nfds,
                            uint64_t *readfds, uint64_t *writefds,
                            uint64_t *exceptfds, int timeout_ms) {
    if (ctx == NULL) {
        return -EACCES;
    }
    if (nfds < 0 || nfds > (int)RBT_POSIX_MAX_FDS) {
        return -EINVAL;
    }
    rbt_pollfd_t pfds[RBT_POSIX_MAX_FDS];
    size_t count = 0U;
    for (int fd = 0; fd < nfds; fd++) {
        size_t word = (size_t)fd / 64U;
        uint64_t bit = 1ULL << ((unsigned)fd % 64U);
        int16_t ev = 0;
        if (readfds != NULL && (readfds[word] & bit) != 0ULL) {
            ev |= RBT_POLLIN;
        }
        if (writefds != NULL && (writefds[word] & bit) != 0ULL) {
            ev |= RBT_POLLOUT;
        }
        if (exceptfds != NULL && (exceptfds[word] & bit) != 0ULL) {
            ev |= RBT_POLLPRI;
        }
        if (ev != 0) {
            pfds[count].fd = fd;
            pfds[count].events = ev;
            pfds[count].revents = 0;
            count++;
        }
    }
    int prc = rbt_posix_poll(ctx, pfds, count, timeout_ms);
    if (prc < 0) {
        return posix_fail(ctx);
    }
    size_t nwords = ((size_t)nfds + 63U) / 64U;
    if (readfds != NULL) {
        (void)memset(readfds, 0, nwords * sizeof(uint64_t));
    }
    if (writefds != NULL) {
        (void)memset(writefds, 0, nwords * sizeof(uint64_t));
    }
    if (exceptfds != NULL) {
        (void)memset(exceptfds, 0, nwords * sizeof(uint64_t));
    }
    long ready = 0;
    for (size_t i = 0U; i < count; i++) {
        int fd = pfds[i].fd;
        size_t word = (size_t)fd / 64U;
        uint64_t bit = 1ULL << ((unsigned)fd % 64U);
        int16_t rev = pfds[i].revents;
        if (readfds != NULL && (rev & (RBT_POLLIN | RBT_POLLHUP | RBT_POLLERR)) != 0) {
            readfds[word] |= bit;
            ready++;
        }
        if (writefds != NULL && (rev & (RBT_POLLOUT | RBT_POLLERR)) != 0) {
            writefds[word] |= bit;
            ready++;
        }
        if (exceptfds != NULL && (rev & RBT_POLLPRI) != 0) {
            exceptfds[word] |= bit;
            ready++;
        }
    }
    return ready;
}

static int timespec_to_timeout_ms(const rbt_timespec_t *ts) {
    if (ts == NULL) {
        return -1;
    }
    if (ts->tv_sec < 0 || ts->tv_nsec < 0 || ts->tv_nsec >= 1000000000LL) {
        return -2;
    }
    int64_t ms = ts->tv_sec * 1000LL + (ts->tv_nsec + 999999LL) / 1000000LL;
    if (ms > (int64_t)INT_MAX) {
        return INT_MAX;
    }
    return (int)ms;
}

static long sys_brk_impl(const rbt_pal_backend_t *pal, uintptr_t req) {
    if (pal == NULL) {
        return -EACCES;
    }
    if (g_state.brk_base == NULL) {
        if (req == 0U) {
            return 0L;
        }
        /* Lazily allocate initial arena via ring-3 PAL when available. */
        int err = 0;
        void *p = pal_alloc_pages_safe(pal, 0ULL, 16U, RBT_PROT_READWRITE, &err);
        if (p == NULL) {
            return -ENOMEM;
        }
        g_state.brk_base = (uint8_t *)p;
        g_state.brk_mapped_pages = 16U;
        g_state.brk_cur_off = 0U;
    }
    uintptr_t base = (uintptr_t)g_state.brk_base;
    uintptr_t cur = base + g_state.brk_cur_off;
    if (req == 0U || req < base) {
        return (long)cur;
    }
    size_t want_off = (size_t)(req - base);
    size_t max_bytes = (size_t)RBT_LX_BRK_PAGES_MAX * RBT_LX_PAGE_SIZE;
    if (want_off > max_bytes) {
        return (long)cur;
    }
    size_t mapped_bytes = g_state.brk_mapped_pages * RBT_LX_PAGE_SIZE;
    if (want_off > mapped_bytes) {
        size_t need_pages = ((want_off + RBT_LX_PAGE_SIZE - 1U) / RBT_LX_PAGE_SIZE);
        size_t extra_pages = need_pages - g_state.brk_mapped_pages;
        int err = 0;
        void *p = pal_alloc_pages_safe(pal, (uint64_t)(base + mapped_bytes),
                                       extra_pages, RBT_PROT_READWRITE, &err);
        if (p == NULL || (uintptr_t)p != base + mapped_bytes) {
            return (long)cur;
        }
        g_state.brk_mapped_pages = need_pages;
    }
    g_state.brk_cur_off = want_off;
    return (long)(base + g_state.brk_cur_off);
}

static int bridge_protect_pages(const rbt_pal_backend_t *pal,
                                void *addr, size_t pages, uint32_t rbt_prot) {
    if (g_state.mem_ops != NULL && g_state.mem_ops->protect_pages != NULL) {
        int rc = g_state.mem_ops->protect_pages(g_state.mem_ops->user, addr, pages, rbt_prot);
        return (rc < 0) ? (int)neg_err(rc < -1 ? -rc : EINVAL) : 0;
    }
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    if (pal == rbt_pal_default_backend()) {
        return pal_protect_pages_ring3(addr, pages, rbt_prot);
    }
#endif
    (void)pal; (void)addr; (void)pages; (void)rbt_prot;
    return -ENOSYS;
}

#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
#define RBT_MAX_THREAD_SLOTS 128

typedef struct rbt_thread_slot {
    uint64_t fs_base;
    int64_t  tid;
    int     *clear_child_tid;
    int      in_use;
} rbt_thread_slot_t;

static rbt_thread_slot_t g_thread_slots[RBT_MAX_THREAD_SLOTS];
static uint32_t g_thread_slot_lock;
static volatile int g_fs_base_ready = 0;

static void bridge_slot_lock(void) {
    rbt_pal_mutex_lock(&g_thread_slot_lock);
}

static void bridge_slot_unlock(void) {
    rbt_pal_mutex_unlock(&g_thread_slot_lock);
}

static uint64_t bridge_cur_fs_base(void) {
    if (!__atomic_load_n(&g_fs_base_ready, __ATOMIC_ACQUIRE)) {
        return 0ULL;
    }
    uint64_t self = 0ULL;
    __asm__ volatile ("movq %%fs:0, %0" : "=r"(self));
    return self;
}

static int bridge_thread_slot_reserve(uint64_t fs_base, int *clear_tid) {
    if (fs_base == 0ULL) {
        return -1;
    }
    bridge_slot_lock();
    int found = -1;
    int free_idx = -1;
    for (int i = 0; i < RBT_MAX_THREAD_SLOTS; i++) {
        if (g_thread_slots[i].in_use) {
            if (g_thread_slots[i].fs_base == fs_base) {
                found = i;
                break;
            }
        } else if (free_idx < 0) {
            free_idx = i;
        }
    }
    int idx = (found >= 0) ? found : free_idx;
    if (idx >= 0) {
        g_thread_slots[idx].fs_base = fs_base;
        g_thread_slots[idx].tid = 0;
        g_thread_slots[idx].clear_child_tid = clear_tid;
        g_thread_slots[idx].in_use = 1;
    }
    bridge_slot_unlock();
    return idx;
}

static void bridge_thread_slot_release(uint64_t fs_base) {
    if (fs_base == 0ULL) {
        return;
    }
    bridge_slot_lock();
    for (int i = 0; i < RBT_MAX_THREAD_SLOTS; i++) {
        if (g_thread_slots[i].in_use && g_thread_slots[i].fs_base == fs_base) {
            g_thread_slots[i].fs_base = 0ULL;
            g_thread_slots[i].tid = 0;
            g_thread_slots[i].clear_child_tid = NULL;
            g_thread_slots[i].in_use = 0;
            break;
        }
    }
    bridge_slot_unlock();
}

static void bridge_thread_slot_set_tid(uint64_t fs_base, int64_t tid) {
    if (fs_base == 0ULL) {
        return;
    }
    bridge_slot_lock();
    for (int i = 0; i < RBT_MAX_THREAD_SLOTS; i++) {
        if (g_thread_slots[i].in_use && g_thread_slots[i].fs_base == fs_base) {
            g_thread_slots[i].tid = tid;
            break;
        }
    }
    bridge_slot_unlock();
}

static void bridge_thread_slot_set_ctid(uint64_t fs_base, int *ctid) {
    if (fs_base == 0ULL) {
        return;
    }
    bridge_slot_lock();
    int free_idx = -1;
    for (int i = 0; i < RBT_MAX_THREAD_SLOTS; i++) {
        if (g_thread_slots[i].in_use) {
            if (g_thread_slots[i].fs_base == fs_base) {
                g_thread_slots[i].clear_child_tid = ctid;
                bridge_slot_unlock();
                return;
            }
        } else if (free_idx < 0) {
            free_idx = i;
        }
    }
    if (free_idx >= 0) {
        g_thread_slots[free_idx].fs_base = fs_base;
        g_thread_slots[free_idx].tid = g_state.tid;
        g_thread_slots[free_idx].clear_child_tid = ctid;
        g_thread_slots[free_idx].in_use = 1;
    }
    bridge_slot_unlock();
}

static int64_t bridge_thread_slot_get_tid(uint64_t fs_base) {
    if (fs_base == 0ULL) {
        return g_state.tid;
    }
    int64_t tid = g_state.tid;
    bridge_slot_lock();
    for (int i = 0; i < RBT_MAX_THREAD_SLOTS; i++) {
        if (g_thread_slots[i].in_use && g_thread_slots[i].fs_base == fs_base) {
            if (g_thread_slots[i].tid > 0) {
                tid = g_thread_slots[i].tid;
            }
            break;
        }
    }
    bridge_slot_unlock();
    return tid;
}

static void bridge_thread_exit_clear_tid(void) {
    uint64_t fs_base = bridge_cur_fs_base();
    if (fs_base == 0ULL) {
        return;
    }
    {
        extern void rbt_musl_tls_cleanup_thread(uint64_t key);
        rbt_musl_tls_cleanup_thread(fs_base);
    }
    int *ctid = NULL;
    bridge_slot_lock();
    for (int i = 0; i < RBT_MAX_THREAD_SLOTS; i++) {
        if (g_thread_slots[i].in_use && g_thread_slots[i].fs_base == fs_base) {
            ctid = g_thread_slots[i].clear_child_tid;
            g_thread_slots[i].fs_base = 0ULL;
            g_thread_slots[i].tid = 0;
            g_thread_slots[i].clear_child_tid = NULL;
            g_thread_slots[i].in_use = 0;
            break;
        }
    }
    bridge_slot_unlock();
    if (ctid != NULL) {
        __atomic_store_n(ctid, 0, __ATOMIC_RELEASE);
        uint64_t saved = rbt_musl_save_fs8();
        (void)rbt_pal_futex_wake((uint32_t *)ctid, 1U);
        rbt_musl_restore_fs8(saved);
    }
}

typedef struct rbt_clone_frame {
    int      (*func)(void *);
    void      *arg;
    uint64_t   tls;
    uint64_t   flags;
    int       *ctid;
    uint64_t   _pad;
} rbt_clone_frame_t;

__attribute__((visibility("hidden"), used, noreturn))
void rbt_musl_clone_trampoline(uint64_t frame_arg) {
    const rbt_clone_frame_t *f = (const rbt_clone_frame_t *)(uintptr_t)frame_arg;
    int (*fn)(void *) = f->func;
    void *arg = f->arg;
    uint64_t tls = f->tls;
    uint64_t flags = f->flags;
    int *ctid = f->ctid;

    if ((flags & RBT_LX_CLONE_SETTLS) != 0ULL && tls != 0ULL) {
        (void)rbt_pal_set_fs_base(tls);
    }
    if ((flags & RBT_LX_CLONE_CHILD_SETTID) != 0ULL && ctid != NULL) {
        int64_t my_tid = bridge_thread_slot_get_tid(tls);
        *ctid = (int)my_tid;
    }
    int rc = fn(arg);
    bridge_thread_exit_clear_tid();
    rbt_pal_exit_thread((int64_t)rc);
}

extern void rbt_musl_clone_entry_stub(uint64_t frame_arg) __attribute__((visibility("hidden")));
__asm__(
    ".text\n"
    ".hidden rbt_musl_clone_entry_stub\n"
    ".type rbt_musl_clone_entry_stub, @function\n"
    "rbt_musl_clone_entry_stub:\n"
    "    andq $-16, %rsp\n"
    "    call rbt_musl_clone_trampoline\n"
    "    ud2\n");
#endif

static long sys_munmap_impl(const rbt_pal_backend_t *pal, void *addr, size_t length);
static long sys_mprotect_impl(const rbt_pal_backend_t *pal, void *addr,
                              size_t length, uint32_t prot);

/* A backend that treats the hint as advisory must not leak a substitute
 * mapping to a MAP_FIXED_NOREPLACE caller. */
static long finish_mapping(const rbt_pal_backend_t *pal, uint64_t mapped,
                           uint64_t requested, size_t length, bool no_replace) {
    if (no_replace && mapped != requested) {
        (void)sys_munmap_impl(pal, (void *)(uintptr_t)mapped, length);
        return -EEXIST;
    }
    return (long)mapped;
}

static long sys_mmap_impl(const rbt_pal_backend_t *pal, uint64_t addr,
                          size_t length, uint32_t prot, uint32_t flags,
                          int fd, uint64_t offset) {
    uint32_t rbt_prot = 0U;
    long prc = map_lx_prot_to_rbt(prot, &rbt_prot);
    if (prc != 0L) {
        return prc; /* Strict W^X: -EACCES on PROT_WRITE|PROT_EXEC */
    }
    if (pal == NULL) {
        return -EACCES;
    }
    if (length == 0U || (offset & (RBT_LX_PAGE_SIZE - 1U)) != 0ULL) {
        return -EINVAL;
    }
    bool no_replace = (flags & RBT_LX_MAP_FIXED_NOREPLACE) != 0U;
    if (no_replace) {
        /* Slots 0 and 1 are reserved for the kernel and the static PAL image.
         * Never route NOREPLACE through MAP_FIXED's protect-and-zero path. */
        if ((addr & (RBT_LX_PAGE_SIZE - 1U)) != 0ULL) return -EINVAL;
        if (addr < (2ULL << 39) || addr >= (1ULL << 47) ||
            length > (1ULL << 47) - addr) return -ENOMEM;
        if (!is_memfd_fd(fd) && (fd >= 0 || (flags & RBT_LX_MAP_ANONYMOUS) == 0U))
            return -ENOSYS;
    }
    if (fd == RBT_MEMPIPE_FD && g_state.mempipe_active) {
        if ((flags & RBT_LX_MAP_ANONYMOUS) != 0U) {
            return -EINVAL;
        }
        if (offset >= g_state.mempipe_bytes || (uint64_t)length > g_state.mempipe_bytes - offset) {
            return -EINVAL;
        }
        return (long)(g_state.mempipe_va + offset);
    }
    if (is_memfd_fd(fd)) {
        if ((flags & RBT_LX_MAP_ANONYMOUS) != 0U) {
            return -EINVAL;
        }
        if ((flags & RBT_LX_MAP_SHARED) == 0U) {
            return -EINVAL;
        }
        rbt_memfd_entry_t *e = &g_state.memfds[fd - RBT_MEMFD_FD_BASE];
        if (e->handle < 0 || e->pages == 0U) {
            return -EINVAL;
        }
        size_t off_pages = (size_t)(offset / RBT_LX_PAGE_SIZE);
        if (length > SIZE_MAX - (RBT_LX_PAGE_SIZE - 1U)) {
            return -EINVAL;
        }
        size_t map_pages = (length + (RBT_LX_PAGE_SIZE - 1U)) / RBT_LX_PAGE_SIZE;
        if (map_pages == 0U || off_pages >= e->pages || map_pages > e->pages - off_pages) {
            return -EINVAL;
        }
        if ((flags & RBT_LX_MAP_FIXED) != 0U && addr != 0ULL &&
            (addr & (RBT_LX_PAGE_SIZE - 1U)) != 0ULL) {
            return -EINVAL;
        }
        uint64_t hint_va = (no_replace || (flags & RBT_LX_MAP_FIXED) != 0U) ? addr : 0ULL;
        uint64_t mapped_va = 0ULL;
        int err = 0;
        if (g_state.mem_ops != NULL && g_state.mem_ops->memfd_map != NULL) {
            int rc = g_state.mem_ops->memfd_map(
                g_state.mem_ops->user, e->handle, hint_va,
                off_pages, map_pages, rbt_prot, &mapped_va, &err);
            if (rc < 0) {
                return neg_err(err > 0 ? err : EINVAL);
            }
            return finish_mapping(pal, mapped_va, addr, length, no_replace);
        }
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
        if (pal == rbt_pal_default_backend()) {
            uint64_t saved = rbt_musl_save_fs8();
            int rc = rbt_pal_memfd_map(
                e->handle, hint_va, off_pages, map_pages, rbt_prot, &mapped_va);
            if (rc < 0) {
                return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
            }
            rbt_musl_restore_fs8(saved);
            return finish_mapping(pal, mapped_va, addr, length, no_replace);
        }
#endif
        return -ENOSYS;
    }
    if ((flags & RBT_LX_MAP_ANONYMOUS) == 0U || fd >= 0) {
        rbt_posix_ctx_t *posix = rbt_posix_get_process_ctx();
        bool ro_shared = ((flags & RBT_LX_MAP_SHARED) != 0U) && ((prot & RBT_LX_PROT_WRITE) == 0U);
        bool rw_shared = ((flags & RBT_LX_MAP_SHARED) != 0U) && ((prot & RBT_LX_PROT_EXEC) == 0U);
        bool is_priv = (flags & RBT_LX_MAP_PRIVATE) != 0U;
        if (posix != NULL && fd >= 0 && (rw_shared || ro_shared)) {
            void *shm_base = NULL;
            size_t shm_bytes = 0U;
            int64_t shm_handle = 0;
            if (rbt_posix_fd_shm_region(posix, fd, &shm_base, &shm_bytes, &shm_handle) == 0) {
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
                if (shm_handle > 0 && pal == rbt_pal_default_backend()) {
                    size_t off_pages = (size_t)(offset / RBT_LX_PAGE_SIZE);
                    size_t map_pages = (length + (RBT_LX_PAGE_SIZE - 1U)) / RBT_LX_PAGE_SIZE;
                    uint64_t hint_va = ((flags & RBT_LX_MAP_FIXED) != 0U) ? addr : 0ULL;
                    uint64_t mapped_va = 0ULL;
                    uint64_t saved = rbt_musl_save_fs8();
                    int rc = rbt_pal_shm_map(shm_handle, hint_va, off_pages, map_pages, rbt_prot, &mapped_va);
                    if (rc == 0) {
                        rbt_musl_restore_fs8(saved);
                        return finish_mapping(pal, mapped_va, addr, length, no_replace);
                    }
                    rbt_musl_restore_fs8(saved);
                }
#endif
                /* Zero-copy direct view for shared bulk pipe / read-only virtfile mappings. */
                if (shm_base != NULL &&
                    (flags & RBT_LX_MAP_FIXED) == 0U &&
                    !no_replace &&
                    (offset <= (uint64_t)shm_bytes) &&
                    (length <= shm_bytes - (size_t)offset) &&
                    (ro_shared || shm_handle >= 0)) {
                    return (long)((uintptr_t)shm_base + (size_t)offset);
                }
            }
        }
        if (posix == NULL || fd < 0 || (!is_priv && !ro_shared)) {
            return -ENOSYS;
        }
        if ((prot & RBT_LX_PROT_EXEC) != 0U) {
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
            if (pal == rbt_pal_default_backend() && is_priv &&
                (prot & RBT_LX_PROT_WRITE) == 0U) {
                if (length > SIZE_MAX - (RBT_LX_PAGE_SIZE - 1U)) {
                    return -EINVAL;
                }
                size_t pages = (length + (RBT_LX_PAGE_SIZE - 1U)) / RBT_LX_PAGE_SIZE;
                uint64_t hint_va = ((flags & RBT_LX_MAP_FIXED) != 0U) ? addr : 0ULL;
                if (hint_va != 0ULL && (hint_va & (RBT_LX_PAGE_SIZE - 1U)) != 0ULL) {
                    return -EINVAL;
                }
                uint64_t rx_va = 0ULL;
                uint64_t saved = rbt_musl_save_fs8();
                int64_t rid = rbt_pal_alloc_dual_code(hint_va, pages, &rx_va);
                if (rid < 0) {
                    return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
                }
                rbt_musl_restore_fs8(saved);
                uint8_t chunk[32768];
                size_t done = 0U;
                while (done < length) {
                    size_t want = length - done;
                    if (want > sizeof(chunk)) {
                        want = sizeof(chunk);
                    }
                    int64_t got = rbt_posix_pread(posix, fd, chunk, want,
                                                  (int64_t)(offset + done));
                    if (got < 0) {
                        return posix_fail(posix);
                    }
                    if (got == 0) {
                        break;
                    }
                    saved = rbt_musl_save_fs8();
                    int wrc = rbt_pal_write_dual_code(rid, (uint64_t)done, chunk, (size_t)got);
                    if (wrc < 0) {
                        return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
                    }
                    rbt_musl_restore_fs8(saved);
                    done += (size_t)got;
                }
                saved = rbt_musl_save_fs8();
                int src = rbt_pal_seal_code_rx(rid);
                if (src < 0) {
                    return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
                }
                rbt_musl_restore_fs8(saved);
                return (long)rx_va;
            }
#endif
            return -ENOSYS;
        }
        long rw_va = sys_mmap_impl(
            pal, addr, length,
            RBT_LX_PROT_READ | RBT_LX_PROT_WRITE,
            RBT_LX_MAP_PRIVATE | RBT_LX_MAP_ANONYMOUS | (flags & RBT_LX_MAP_FIXED),
            -1, 0ULL);
        if (rw_va < 0L) {
            return rw_va;
        }
        uint8_t *dst = (uint8_t *)(uintptr_t)rw_va;
        size_t done = 0U;
        while (done < length) {
            size_t chunk = length - done;
            if (chunk > (1024U * 1024U)) {
                chunk = 1024U * 1024U;
            }
            int64_t got = rbt_posix_pread(posix, fd, dst + done, chunk,
                                          (int64_t)(offset + done));
            if (got < 0) {
                (void)sys_munmap_impl(pal, dst, length);
                return posix_fail(posix);
            }
            if (got == 0) {
                break;
            }
            done += (size_t)got;
        }
        if (prot != (RBT_LX_PROT_READ | RBT_LX_PROT_WRITE)) {
            long mrc = sys_mprotect_impl(pal, dst, length, prot);
            if (mrc < 0L) {
                (void)sys_munmap_impl(pal, dst, length);
                return mrc;
            }
        }
        return rw_va;
    }
    size_t pages = (length + RBT_LX_PAGE_SIZE - 1U) / RBT_LX_PAGE_SIZE;
    if (no_replace) {
        int err = 0;
        void *p = pal_alloc_pages_safe(pal, addr, pages, rbt_prot, &err);
        if (p == NULL) return neg_err(err == EINVAL ? EEXIST : (err > 0 ? err : ENOMEM));
        return finish_mapping(pal, (uint64_t)(uintptr_t)p, addr, length, true);
    }
    if ((flags & RBT_LX_MAP_FIXED) != 0U && addr != 0ULL) {
        if ((addr & (RBT_LX_PAGE_SIZE - 1U)) != 0ULL) {
            return -EINVAL;
        }
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
        if (g_state.mem_ops == NULL && pal == rbt_pal_default_backend()) {
            uint32_t old_prot = RBT_PROT_READWRITE;
            int mrc = pal_protect_pages_ex_ring3((void *)(uintptr_t)addr, pages, rbt_prot, &old_prot);
            if (mrc == 0) {
                /* Fresh PROT_NONE -> RW commits on LazyRwNx demand-zero-fill on first touch.
                 * Only memset when overwriting previously mapped RW pages. */
                if (rbt_prot == RBT_PROT_READWRITE && old_prot != RBT_PROT_NOACCESS) {
                    (void)memset((void *)(uintptr_t)addr, 0, pages * RBT_LX_PAGE_SIZE);
                }
                return (long)(uintptr_t)addr;
            }
        } else
#endif
        {
            int mrc = bridge_protect_pages(pal, (void *)(uintptr_t)addr, pages, rbt_prot);
            if (mrc == 0) {
                if (rbt_prot == RBT_PROT_READWRITE) {
                    (void)memset((void *)(uintptr_t)addr, 0, pages * RBT_LX_PAGE_SIZE);
                }
                return (long)(uintptr_t)addr;
            }
        }
        int err = 0;
        void *p = pal_alloc_pages_safe(pal, addr, pages, rbt_prot, &err);
        if (p == NULL) {
            return neg_err(err > 0 ? err : ENOMEM);
        }
        return (long)(uintptr_t)p;
    }
    int err = 0;
    void *p = pal_alloc_pages_safe(pal, 0ULL, pages, rbt_prot, &err);
    if (p == NULL) {
        return neg_err(err > 0 ? err : ENOMEM);
    }
    return (long)(uintptr_t)p;
}

static long sys_munmap_impl(const rbt_pal_backend_t *pal, void *addr, size_t length) {
    if (pal == NULL) {
        return -EACCES;
    }
    if (addr == NULL || length == 0U || (((uintptr_t)addr & (RBT_LX_PAGE_SIZE - 1U)) != 0U)) {
        return -EINVAL;
    }
    if (g_state.mempipe_active &&
        (uint64_t)(uintptr_t)addr >= g_state.mempipe_va &&
        (uint64_t)(uintptr_t)addr < g_state.mempipe_va + g_state.mempipe_bytes) {
        /* Capability pipe stays mapped for the user process lifetime. */
        return 0L;
    }
    size_t pages = (length + RBT_LX_PAGE_SIZE - 1U) / RBT_LX_PAGE_SIZE;
    if (g_state.mem_ops != NULL && g_state.mem_ops->memfd_unmap != NULL) {
        int mrc = g_state.mem_ops->memfd_unmap(g_state.mem_ops->user, addr, pages);
        if (mrc == 0) {
            return 0L;
        }
        if (mrc != -ENOENT) {
            return neg_err(mrc < -1 ? -mrc : EINVAL);
        }
    }
    if (g_state.mem_ops != NULL && g_state.mem_ops->free_pages != NULL) {
        int rc = g_state.mem_ops->free_pages(g_state.mem_ops->user, addr, pages);
        return (rc < 0) ? neg_err(rc < -1 ? -rc : EINVAL) : 0L;
    }
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    if (pal == rbt_pal_default_backend()) {
        return (long)pal_free_pages_ring3(addr, pages);
    }
#endif
    return -ENOSYS;
}

static long sys_mprotect_impl(const rbt_pal_backend_t *pal, void *addr,
                              size_t length, uint32_t prot) {
    uint32_t rbt_prot = 0U;
    long prc = map_lx_prot_to_rbt(prot, &rbt_prot);
    if (prc != 0L) {
        return prc; /* Strict W^X: -EACCES on PROT_WRITE|PROT_EXEC */
    }
    if (pal == NULL) {
        return -EACCES;
    }
    if (addr == NULL || length == 0U || (((uintptr_t)addr & (RBT_LX_PAGE_SIZE - 1U)) != 0U)) {
        return -EINVAL;
    }
    if (g_state.mempipe_active &&
        (uint64_t)(uintptr_t)addr >= g_state.mempipe_va &&
        (uint64_t)(uintptr_t)addr < g_state.mempipe_va + g_state.mempipe_bytes) {
        /* Capability pipe stays mapped for the user process lifetime. */
        return 0L;
    }
    size_t pages = (length + RBT_LX_PAGE_SIZE - 1U) / RBT_LX_PAGE_SIZE;
    int rc = bridge_protect_pages(pal, addr, pages, rbt_prot);
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    if (rc == -EACCES && rbt_prot == RBT_PROT_EXECREAD &&
        g_state.mem_ops == NULL && pal == rbt_pal_default_backend() &&
        pages > 0U && pages <= 1024U) {
        /* LazyRwNx denies direct protect(ExecRead); carve the range into a
         * strict-W^X DualCodeWx region and seal it one-way to immutable RX. */
        int err = 0;
        void *tmp = pal_alloc_pages_safe(pal, 0ULL, pages, RBT_PROT_READWRITE, &err);
        if (tmp != NULL) {
            size_t nbytes = pages * RBT_LX_PAGE_SIZE;
            (void)memcpy(tmp, addr, nbytes);
            uint64_t rx_va = 0ULL;
            uint64_t saved = rbt_musl_save_fs8();
            int64_t rid = rbt_pal_alloc_dual_code((uint64_t)(uintptr_t)addr, pages, &rx_va);
            rbt_musl_restore_fs8(saved);
            if (rid >= 0 && rx_va == (uint64_t)(uintptr_t)addr) {
                int ok = 1;
                size_t done = 0U;
                while (done < nbytes && ok) {
                    size_t chunk = nbytes - done;
                    if (chunk > 32768U) {
                        chunk = 32768U;
                    }
                    saved = rbt_musl_save_fs8();
                    int wrc = rbt_pal_write_dual_code(
                        rid, (uint64_t)done, (const uint8_t *)tmp + done, chunk);
                    rbt_musl_restore_fs8(saved);
                    if (wrc < 0) {
                        ok = 0;
                        break;
                    }
                    done += chunk;
                }
                if (ok) {
                    saved = rbt_musl_save_fs8();
                    int src = rbt_pal_seal_code_rx(rid);
                    rbt_musl_restore_fs8(saved);
                    if (src == 0) {
                        (void)pal_free_pages_ring3(tmp, pages);
                        return 0L;
                    }
                }
            }
            (void)pal_free_pages_ring3(tmp, pages);
        }
    }
#endif
    return (long)rc;
}

static long sys_rt_sigaction_impl(rbt_posix_sig_ctx_t *sig_ctx, int signo,
                                  const struct rbt_ksigaction *act,
                                  struct rbt_ksigaction *oldact,
                                  size_t sigsetsize) {
    if (sig_ctx == NULL) {
        return -EACCES;
    }
    if (sigsetsize != sizeof(uint64_t)) {
        return -EINVAL;
    }
    rbt_posix_sigaction_t ract;
    rbt_posix_sigaction_t rold;
    const rbt_posix_sigaction_t *ract_p = NULL;
    if (act != NULL) {
        (void)memset(&ract, 0, sizeof(ract));
        ract.sa_flags = (uint32_t)(act->flags & (uint64_t)RBT_SA_SUPPORTED_FLAGS_MASK);
        ract.sa_mask.bits = act->mask & RBT_SIGSET_ALL_MASK;
        if (act->handler == 0U) {
            ract.sa_handler = RBT_SIG_DFL;
        } else if (act->handler == 1U) {
            ract.sa_handler = RBT_SIG_IGN;
        } else if ((ract.sa_flags & RBT_SA_SIGINFO) != 0U) {
            /* Store handler pointer safely in sa_sigaction via union/memcpy. */
            (void)memcpy(&ract.sa_sigaction, &act->handler, sizeof(ract.sa_sigaction));
        } else {
            (void)memcpy(&ract.sa_handler, &act->handler, sizeof(ract.sa_handler));
        }
        if (act->restorer != 0U) {
            (void)memcpy(&ract.sa_restorer, &act->restorer, sizeof(ract.sa_restorer));
        }
        ract_p = &ract;
    }
    int rc = rbt_posix_sig_action(sig_ctx, signo, ract_p, oldact != NULL ? &rold : NULL);
    if (rc != 0) {
        return (long)rc;
    }
    if (oldact != NULL) {
        (void)memset(oldact, 0, sizeof(*oldact));
        oldact->flags = rold.sa_flags;
        oldact->mask = rold.sa_mask.bits;
        if (rold.sa_handler == RBT_SIG_IGN) {
            oldact->handler = 1U;
        } else if ((rold.sa_flags & RBT_SA_SIGINFO) != 0U && rold.sa_sigaction != NULL) {
            (void)memcpy(&oldact->handler, &rold.sa_sigaction, sizeof(oldact->handler));
        } else if (rold.sa_handler != RBT_SIG_DFL) {
            (void)memcpy(&oldact->handler, &rold.sa_handler, sizeof(oldact->handler));
        }
        if (rold.sa_restorer != NULL) {
            (void)memcpy(&oldact->restorer, &rold.sa_restorer, sizeof(oldact->restorer));
        }
    }
    return 0L;
}

static long sys_sigaltstack_impl(rbt_posix_sig_ctx_t *sig_ctx,
                                 const struct rbt_kstack *ss,
                                 struct rbt_kstack *old_ss) {
    if (sig_ctx == NULL) {
        return -EACCES;
    }
    rbt_stack_t rss;
    rbt_stack_t rold;
    const rbt_stack_t *rss_p = NULL;
    if (ss != NULL) {
        rss.ss_sp = ss->ss_sp;
        rss.ss_flags = (uint32_t)ss->ss_flags;
        rss.ss_size = ss->ss_size;
        rss_p = &rss;
    }
    int rc = rbt_posix_sig_altstack(sig_ctx, rss_p, old_ss != NULL ? &rold : NULL);
    if (rc != 0) {
        return (long)rc;
    }
    if (old_ss != NULL) {
        old_ss->ss_sp = rold.ss_sp;
        old_ss->ss_flags = (int32_t)rold.ss_flags;
        old_ss->__pad = 0;
        old_ss->ss_size = rold.ss_size;
    }
    return 0L;
}

static long rbt_musl_syscall_impl(long n, long a1, long a2, long a3, long a4, long a5, long a6);

long rbt_musl_syscall(long n, long a1, long a2, long a3, long a4, long a5, long a6) {
    return rbt_musl_syscall_impl(n, a1, a2, a3, a4, a5, a6);
}

static long sys_clone_impl(const rbt_pal_backend_t *pal,
                           unsigned long cflags, uintptr_t sp_raw,
                           int *ptid, void *arg, uintptr_t func_addr,
                           uint64_t tls, int *ctid) {
    if ((cflags & RBT_LX_CLONE_THREAD) == 0UL) {
        return -ENOSYS;
    }
    if (pal == NULL || pal->spawn_thread == NULL) {
        return -EACCES;
    }
    if (func_addr == 0U || sp_raw == 0U) {
        return -EINVAL;
    }
    int64_t tid = -1;
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
    if (pal == rbt_pal_default_backend()) {
        sp_raw &= ~(uintptr_t)15U;
        if (sp_raw <= sizeof(rbt_clone_frame_t) + 16U) {
            return -EINVAL;
        }
        uintptr_t frame_va = (sp_raw - sizeof(rbt_clone_frame_t)) & ~(uintptr_t)15U;
        rbt_clone_frame_t *frame = (rbt_clone_frame_t *)frame_va;
        (void)memcpy(&frame->func, &func_addr, sizeof(frame->func));
        frame->arg = arg;
        frame->tls = tls;
        frame->flags = (uint64_t)cflags;
        frame->ctid = ctid;
        int *clear_tid = ((cflags & RBT_LX_CLONE_CHILD_CLEARTID) != 0UL) ? ctid : NULL;
        if ((cflags & RBT_LX_CLONE_SETTLS) != 0UL && tls != 0ULL) {
            if (bridge_thread_slot_reserve(tls, clear_tid) < 0) {
                return -EAGAIN;
            }
        }
        uint64_t saved = rbt_musl_save_fs8();
        tid = rbt_pal_spawn_thread(rbt_musl_clone_entry_stub,
                                   (void *)frame_va,
                                   (uint64_t)frame_va);
        if (tid < 0) {
            int err = rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
            if ((cflags & RBT_LX_CLONE_SETTLS) != 0UL && tls != 0ULL) {
                bridge_thread_slot_release(tls);
            }
            return -err;
        }
        rbt_musl_restore_fs8(saved);
        if ((cflags & RBT_LX_CLONE_SETTLS) != 0UL && tls != 0ULL) {
            bridge_thread_slot_set_tid(tls, tid);
        }
    } else
#endif
    {
        (void)tls;
        (void)ctid;
        rbt_pal_thread_entry_t entry = NULL;
        (void)memcpy(&entry, &func_addr, sizeof(entry));
        if (entry == NULL) {
            return -EINVAL;
        }
        tid = pal->spawn_thread(pal->user, entry, (void *)sp_raw, (uint64_t)(uintptr_t)arg);
        if (tid < 0) {
            return neg_err(pal_last_errno(pal, EAGAIN));
        }
    }
    if ((cflags & RBT_LX_CLONE_PARENT_SETTID) != 0UL && ptid != NULL) {
        *ptid = (int)tid;
    }
    return (long)tid;
}

long rbt_musl_clone_entry(int (*func)(void *), void *stack, int flags,
                          void *arg, int *ptid, void *tls, int *ctid) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    return sys_clone_impl(pal,
                          (unsigned long)(unsigned int)flags,
                          (uintptr_t)stack,
                          ptid,
                          arg,
                          (uintptr_t)func,
                          (uint64_t)(uintptr_t)tls,
                          ctid);
}

/* --------------------------------------------------------------------------
 * Primary syscall dispatcher
 * -------------------------------------------------------------------------- */
static long rbt_musl_syscall_impl(long n, long a1, long a2, long a3, long a4, long a5, long a6) {
    rbt_posix_ctx_t *posix = rbt_posix_get_process_ctx();
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    rbt_posix_sig_ctx_t *sig = rbt_posix_get_sig_ctx();
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();

    switch (n) {
    /* ------------------------------------------------------------------
     * Strictly forbidden process cloning / replacement (ZERO CoW fork)
     * ------------------------------------------------------------------ */
    case RBT_NR_FORK:
    case RBT_NR_VFORK:
    case RBT_NR_CLONE3:
    case RBT_NR_EXECVE:
        return -ENOSYS;

    case RBT_NR_CLONE:
        return sys_clone_impl(pal, (unsigned long)a1, (uintptr_t)a2,
                              (int *)(uintptr_t)a3, (void *)(uintptr_t)a4,
                              (uintptr_t)a5, (uint64_t)a6, NULL);

    /* ------------------------------------------------------------------
     * FS / FD / Dir / IO / Pipe / Poll / Select / Epoll / Eventfd
     * ------------------------------------------------------------------ */
    case RBT_NR_READ:
        if (is_proc_fd((int)a1)) {
            rbt_proc_fd_entry_t *e = &g_state.proc_fds[(int)a1 - RBT_PROC_FD_BASE];
            if (e->kind == RBT_PROC_URANDOM) {
                uint8_t *dst = (uint8_t *)(uintptr_t)a2;
                size_t total = (size_t)a3;
                size_t done = 0U;
                while (done < total) {
                    size_t chunk = total - done;
                    if (chunk > 4096U) chunk = 4096U;
                    long got = bridge_getrandom(pal, dst + done, chunk, 0U);
                    if (got < 0) return (done > 0U) ? (long)done : got;
                    done += (size_t)got;
                    if ((size_t)got < chunk) break;
                }
                return (long)done;
            }
            return proc_read_slice(e, (void *)(uintptr_t)a2, (size_t)a3, e->offset, true);
        }
        if (posix == NULL) return -EACCES;
        {
            int64_t r = rbt_posix_read(posix, (int)a1, (void *)(uintptr_t)a2, (size_t)a3);
            return (r < 0) ? posix_fail(posix) : (long)r;
        }

    case RBT_NR_WRITE:
        if (is_proc_fd((int)a1)) return -EACCES;
        if (posix == NULL) return -EACCES;
        {
            int64_t r = rbt_posix_write(posix, (int)a1, (const void *)(uintptr_t)a2, (size_t)a3);
            return (r < 0) ? posix_fail(posix) : (long)r;
        }

    case RBT_NR_READV:
        if (is_proc_fd((int)a1)) {
            rbt_proc_fd_entry_t *e = &g_state.proc_fds[(int)a1 - RBT_PROC_FD_BASE];
            const struct rbt_kiovec *iov = (const struct rbt_kiovec *)(uintptr_t)a2;
            int iovcnt = (int)a3;
            if (iovcnt < 0 || (iovcnt > 0 && iov == NULL)) return -EINVAL;
            long total = 0;
            for (int i = 0; i < iovcnt; i++) {
                long n = proc_read_slice(e, iov[i].iov_base, iov[i].iov_len, e->offset, true);
                if (n < 0) return (total > 0) ? total : n;
                total += n;
                if ((size_t)n < iov[i].iov_len) break;
            }
            return total;
        }
        return sys_readv_impl(posix, (int)a1, (const struct rbt_kiovec *)(uintptr_t)a2, (int)a3);

    case RBT_NR_WRITEV:
        if (is_proc_fd((int)a1)) return -EACCES;
        return sys_writev_impl(posix, (int)a1, (const struct rbt_kiovec *)(uintptr_t)a2, (int)a3);

    case RBT_NR_PREADV:
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            const struct rbt_kiovec *iov = (const struct rbt_kiovec *)(uintptr_t)a2;
            int iovcnt = (int)a3;
            int64_t off = (int64_t)(((uint64_t)(uint32_t)a5 << 32) | (uint64_t)(uint32_t)a4);
            if (off < 0 || iovcnt < 0 || (iovcnt > 0 && iov == NULL)) return -EINVAL;
            long total = 0;
            for (int i = 0; i < iovcnt; i++) {
                if (iov[i].iov_len == 0U) continue;
                int64_t r = rbt_posix_pread(posix, fd, iov[i].iov_base, iov[i].iov_len, off + total);
                if (r < 0) return (total > 0) ? total : posix_fail(posix);
                total += (long)r;
                if ((size_t)r < iov[i].iov_len) break;
            }
            return total;
        }

    case RBT_NR_PWRITEV:
        if (is_proc_fd((int)a1)) return -EACCES;
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            const struct rbt_kiovec *iov = (const struct rbt_kiovec *)(uintptr_t)a2;
            int iovcnt = (int)a3;
            int64_t off = (int64_t)(((uint64_t)(uint32_t)a5 << 32) | (uint64_t)(uint32_t)a4);
            if (off < 0 || iovcnt < 0 || (iovcnt > 0 && iov == NULL)) return -EINVAL;
            long total = 0;
            for (int i = 0; i < iovcnt; i++) {
                if (iov[i].iov_len == 0U) continue;
                int64_t r = rbt_posix_pwrite(posix, fd, iov[i].iov_base, iov[i].iov_len, off + total);
                if (r < 0) return (total > 0) ? total : posix_fail(posix);
                total += (long)r;
                if ((size_t)r < iov[i].iov_len) break;
            }
            return total;
        }

    case RBT_NR_PREAD64:
        if (is_proc_fd((int)a1)) {
            if ((int64_t)a4 < 0) return -EINVAL;
            rbt_proc_fd_entry_t *e = &g_state.proc_fds[(int)a1 - RBT_PROC_FD_BASE];
            return proc_read_slice(e, (void *)(uintptr_t)a2, (size_t)a3, (size_t)a4, false);
        }
        if (posix == NULL) return -EACCES;
        {
            int64_t r = rbt_posix_pread(posix, (int)a1, (void *)(uintptr_t)a2, (size_t)a3, (int64_t)a4);
            return (r < 0) ? posix_fail(posix) : (long)r;
        }

    case RBT_NR_PWRITE64:
        if (is_proc_fd((int)a1)) return -EACCES;
        if (posix == NULL) return -EACCES;
        {
            int64_t r = rbt_posix_pwrite(posix, (int)a1, (const void *)(uintptr_t)a2, (size_t)a3, (int64_t)a4);
            return (r < 0) ? posix_fail(posix) : (long)r;
        }

    case RBT_NR_OPEN:
        return sys_openat_impl(posix, -100L, (const char *)(uintptr_t)a1, (uint32_t)a2, (uint32_t)a3);

    case RBT_NR_OPENAT:
        return sys_openat_impl(posix, a1, (const char *)(uintptr_t)a2, (uint32_t)a3, (uint32_t)a4);

    case RBT_NR_CLOSE:
        if ((int)a1 == RBT_MEMPIPE_FD && g_state.mempipe_active) {
            return 0L;
        }
        if (is_proc_fd((int)a1)) {
            rbt_proc_fd_entry_t *e = &g_state.proc_fds[(int)a1 - RBT_PROC_FD_BASE];
            (void)memset(e, 0, sizeof(*e));
            return 0L;
        }
        if (is_memfd_fd((int)a1)) {
            rbt_memfd_entry_t *e = &g_state.memfds[(int)a1 - RBT_MEMFD_FD_BASE];
            if (e->handle >= 0 && g_state.mem_ops != NULL &&
                g_state.mem_ops->memfd_close != NULL) {
                (void)g_state.mem_ops->memfd_close(g_state.mem_ops->user, e->handle);
            }
            (void)memset(e, 0, sizeof(*e));
            return 0L;
        }
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            int rc = rbt_posix_close(posix, fd);
            if (rc != 0) {
                return posix_fail(posix);
            }
            clear_dir_state(fd);
            return 0L;
        }

    case RBT_NR_LSEEK:
        if ((int)a1 == RBT_MEMPIPE_FD && g_state.mempipe_active) {
            int64_t off = (int64_t)a2;
            int whence = (int)a3;
            if (whence == 2 /* SEEK_END */ && off == 0) {
                return (long)g_state.mempipe_bytes;
            }
            if (whence == RBT_SEEK_SET && off >= 0 && (uint64_t)off <= g_state.mempipe_bytes) {
                return (long)off;
            }
            return -EINVAL;
        }
        if (is_proc_fd((int)a1)) {
            rbt_proc_fd_entry_t *e = &g_state.proc_fds[(int)a1 - RBT_PROC_FD_BASE];
            int64_t off = (int64_t)a2;
            int whence = (int)a3;
            int64_t next = -1;
            if (whence == RBT_SEEK_SET) {
                next = off;
            } else if (whence == 1 /* SEEK_CUR */) {
                next = (int64_t)e->offset + off;
            } else if (whence == 2 /* SEEK_END */) {
                next = (int64_t)e->len + off;
            } else {
                return -EINVAL;
            }
            if (next < 0) return -EINVAL;
            e->offset = (size_t)next;
            return (long)next;
        }
        if (is_memfd_fd((int)a1)) {
            rbt_memfd_entry_t *e = &g_state.memfds[(int)a1 - RBT_MEMFD_FD_BASE];
            int64_t off = (int64_t)a2;
            int whence = (int)a3;
            if (whence == 2 /* SEEK_END */ && off == 0) {
                return (long)e->size_bytes;
            }
            if (whence == RBT_SEEK_SET && off >= 0) {
                return (long)off;
            }
            return -EINVAL;
        }
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            int64_t off = (int64_t)a2;
            int whence = (int)a3;
            if (fd >= 0 && (size_t)fd < RBT_POSIX_MAX_FDS && g_state.dirs[fd].active) {
                if (whence == RBT_SEEK_SET && off >= 0) {
                    g_state.dirs[fd].cursor = (uint64_t)off;
                    return (long)off;
                }
                return -EINVAL;
            }
            int64_t r = rbt_posix_lseek(posix, fd, off, whence);
            return (r < 0) ? posix_fail(posix) : (long)r;
        }

    case RBT_NR_STAT:
    case RBT_NR_LSTAT:
        {
            const char *path = (const char *)(uintptr_t)a1;
            struct rbt_kstat *kst = (struct rbt_kstat *)(uintptr_t)a2;
            if (path == NULL || kst == NULL) return -EFAULT;
            int pkind = classify_proc_path(path);
            if (pkind != RBT_PROC_NONE) {
                char tmp[RBT_LX_PROC_BUF_MAX];
                size_t len = format_proc_content(pkind, tmp, sizeof(tmp));
                fill_proc_kstat(pkind, len, kst);
                return 0L;
            }
            int skind = classify_synth_path(path);
            if (skind != 0) {
                fill_synth_kstat(skind, kst);
                return 0L;
            }
            if (posix == NULL) return -EACCES;
            rbt_stat_t st;
            if (rbt_posix_stat(posix, path, &st) != 0) {
                return posix_fail(posix);
            }
            fill_kstat(&st, kst);
            return 0L;
        }

    case RBT_NR_FSTAT:
        if ((int)a1 == RBT_MEMPIPE_FD && g_state.mempipe_active) {
            struct rbt_kstat *kst = (struct rbt_kstat *)(uintptr_t)a2;
            if (kst == NULL) return -EFAULT;
            (void)memset(kst, 0, sizeof(*kst));
            kst->st_mode = 0100600U; /* S_IFREG | 0600 */
            kst->st_nlink = 1U;
            kst->st_size = (int64_t)g_state.mempipe_bytes;
            kst->st_blksize = 4096L;
            kst->st_blocks = (int64_t)(g_state.mempipe_bytes / 512ULL);
            return 0L;
        }
        if (is_proc_fd((int)a1)) {
            struct rbt_kstat *kst = (struct rbt_kstat *)(uintptr_t)a2;
            if (kst == NULL) return -EFAULT;
            const rbt_proc_fd_entry_t *e = &g_state.proc_fds[(int)a1 - RBT_PROC_FD_BASE];
            fill_proc_kstat(RBT_PROC_MEMINFO, e->len, kst);
            return 0L;
        }
        if (is_memfd_fd((int)a1)) {
            struct rbt_kstat *kst = (struct rbt_kstat *)(uintptr_t)a2;
            if (kst == NULL) return -EFAULT;
            const rbt_memfd_entry_t *e = &g_state.memfds[(int)a1 - RBT_MEMFD_FD_BASE];
            (void)memset(kst, 0, sizeof(*kst));
            kst->st_mode = RBT_LX_S_IFREG | 0600U;
            kst->st_nlink = 1U;
            kst->st_size = (int64_t)e->size_bytes;
            kst->st_blksize = 4096L;
            kst->st_blocks = (e->size_bytes > 0U) ? (int64_t)((e->size_bytes + 511U) / 512U) : 0;
            return 0L;
        }
        if (posix == NULL) return -EACCES;
        {
            struct rbt_kstat *kst = (struct rbt_kstat *)(uintptr_t)a2;
            if (kst == NULL) return -EFAULT;
            rbt_stat_t st;
            if (rbt_posix_fstat(posix, (int)a1, &st) != 0) {
                return posix_fail(posix);
            }
            fill_kstat(&st, kst);
            return 0L;
        }

    case RBT_NR_NEWFSTATAT:
        {
            const char *path = (const char *)(uintptr_t)a2;
            struct rbt_kstat *kst = (struct rbt_kstat *)(uintptr_t)a3;
            int flags = (int)a4;
            if (path == NULL || kst == NULL) return -EFAULT;
            if ((flags & RBT_LX_AT_EMPTY_PATH) != 0 && path[0] == '\0') {
                if (is_proc_fd((int)a1)) {
                    const rbt_proc_fd_entry_t *e = &g_state.proc_fds[(int)a1 - RBT_PROC_FD_BASE];
                    fill_proc_kstat(RBT_PROC_MEMINFO, e->len, kst);
                    return 0L;
                }
                if (is_memfd_fd((int)a1)) {
                    const rbt_memfd_entry_t *e = &g_state.memfds[(int)a1 - RBT_MEMFD_FD_BASE];
                    (void)memset(kst, 0, sizeof(*kst));
                    kst->st_mode = RBT_LX_S_IFREG | 0600U;
                    kst->st_nlink = 1U;
                    kst->st_size = (int64_t)e->size_bytes;
                    kst->st_blksize = 4096L;
                    kst->st_blocks = (e->size_bytes > 0U) ? (int64_t)((e->size_bytes + 511U) / 512U) : 0;
                    return 0L;
                }
            } else {
                int pkind = classify_proc_path(path);
                if (pkind != RBT_PROC_NONE) {
                    char tmp[RBT_LX_PROC_BUF_MAX];
                    size_t len = format_proc_content(pkind, tmp, sizeof(tmp));
                    fill_proc_kstat(pkind, len, kst);
                    return 0L;
                }
                int skind = classify_synth_path(path);
                if (skind != 0) {
                    fill_synth_kstat(skind, kst);
                    return 0L;
                }
            }
            if (posix == NULL) return -EACCES;
            rbt_stat_t st;
            if ((flags & RBT_LX_AT_EMPTY_PATH) != 0 && path[0] == '\0') {
                if (rbt_posix_fstat(posix, (int)a1, &st) != 0) {
                    return posix_fail(posix);
                }
            } else {
                char abs_path[RBT_POSIX_PATH_MAX];
                int rc = resolve_abs_path(posix, a1, path, abs_path, NULL);
                if (rc != 0) return rc;
                if (rbt_posix_stat(posix, abs_path, &st) != 0) {
                    return posix_fail(posix);
                }
            }
            fill_kstat(&st, kst);
            return 0L;
        }

    case RBT_NR_STATX:
        if (posix == NULL) return -EACCES;
        return -ENOSYS;

    case RBT_NR_ACCESS:
    case RBT_NR_FACCESSAT:
    case RBT_NR_FACCESSAT2:
        {
            long dfd = (n == RBT_NR_ACCESS) ? -100L : a1;
            const char *path = (const char *)(uintptr_t)((n == RBT_NR_ACCESS) ? a1 : a2);
            int mode = (int)((n == RBT_NR_ACCESS) ? a2 : a3);
            if (path == NULL) return -EFAULT;
            int skind = classify_synth_path(path);
            if (skind != 0) {
                /* W_OK is bit 2; read-only synthetic paths reject write checks. */
                return ((mode & 2) != 0) ? -EACCES : 0L;
            }
            if (posix == NULL) return -EACCES;
            char abs_path[RBT_POSIX_PATH_MAX];
            const rbt_mount_t *mnt = NULL;
            int rc = resolve_abs_path(posix, dfd, path, abs_path, &mnt);
            if (rc != 0) return rc;
            rbt_stat_t st;
            if (rbt_posix_stat(posix, abs_path, &st) != 0) {
                return posix_fail(posix);
            }
            if ((mode & RBT_LX_W_OK) != 0 && mnt != NULL && mnt->read_only) {
                return -EACCES;
            }
            if ((mode & RBT_LX_X_OK) != 0 && (st.st_mode & 0111U) == 0U &&
                (st.st_mode & RBT_S_IFMT) != RBT_S_IFDIR) {
                return -EACCES;
            }
            return 0L;
        }

    case RBT_NR_GETDENTS64:
        return sys_getdents64_impl(posix, (int)a1, (void *)(uintptr_t)a2, (size_t)a3);

    case RBT_NR_GETCWD:
        if (posix == NULL) return -EACCES;
        {
            char *buf = (char *)(uintptr_t)a1;
            size_t sz = (size_t)a2;
            if (buf == NULL || sz == 0U) return -EINVAL;
            if (rbt_posix_getcwd(posix, buf, sz) == NULL) {
                return posix_fail(posix);
            }
            return (long)(strlen(buf) + 1U);
        }

    case RBT_NR_CHDIR:
        if (posix == NULL) return -EACCES;
        {
            if (rbt_posix_chdir(posix, (const char *)(uintptr_t)a1) != 0) {
                return posix_fail(posix);
            }
            return 0L;
        }

    case RBT_NR_FCHDIR:
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            if (fd < 0 || (size_t)fd >= RBT_POSIX_MAX_FDS || !g_state.dirs[fd].active) {
                return -ENOTDIR;
            }
            if (rbt_posix_chdir(posix, g_state.dirs[fd].path) != 0) {
                return posix_fail(posix);
            }
            return 0L;
        }

    case RBT_NR_MKDIR:
    case RBT_NR_MKDIRAT:
        if (posix == NULL) return -EACCES;
        {
            long dfd = (n == RBT_NR_MKDIR) ? -100L : a1;
            const char *path = (const char *)(uintptr_t)((n == RBT_NR_MKDIR) ? a1 : a2);
            uint32_t mode = (uint32_t)((n == RBT_NR_MKDIR) ? a2 : a3) & ~g_state.umask;
            char abs_path[RBT_POSIX_PATH_MAX];
            int rc = resolve_abs_path(posix, dfd, path, abs_path, NULL);
            if (rc != 0) return rc;
            if (rbt_posix_mkdir(posix, abs_path, mode) != 0) {
                return posix_fail(posix);
            }
            return 0L;
        }

    case RBT_NR_RMDIR:
        if (posix == NULL) return -EACCES;
        {
            if (rbt_posix_rmdir(posix, (const char *)(uintptr_t)a1) != 0) {
                return posix_fail(posix);
            }
            return 0L;
        }

    case RBT_NR_UNLINK:
        if (posix == NULL) return -EACCES;
        {
            if (rbt_posix_unlink(posix, (const char *)(uintptr_t)a1) != 0) {
                return posix_fail(posix);
            }
            return 0L;
        }

    case RBT_NR_UNLINKAT:
        if (posix == NULL) return -EACCES;
        {
            char abs_path[RBT_POSIX_PATH_MAX];
            int rc = resolve_abs_path(posix, a1, (const char *)(uintptr_t)a2, abs_path, NULL);
            if (rc != 0) return rc;
            int urc = ((a3 & RBT_LX_AT_REMOVEDIR) != 0L)
                          ? rbt_posix_rmdir(posix, abs_path)
                          : rbt_posix_unlink(posix, abs_path);
            return (urc != 0) ? posix_fail(posix) : 0L;
        }

    case RBT_NR_RENAME:
    case RBT_NR_RENAMEAT:
    case RBT_NR_RENAMEAT2:
        if (posix == NULL) return -EACCES;
        {
            long old_dfd = (n == RBT_NR_RENAME) ? -100L : a1;
            const char *oldp = (const char *)(uintptr_t)((n == RBT_NR_RENAME) ? a1 : a2);
            long new_dfd = (n == RBT_NR_RENAME) ? -100L : a3;
            const char *newp = (const char *)(uintptr_t)((n == RBT_NR_RENAME) ? a2 : a4);
            if (n == RBT_NR_RENAMEAT2 && a5 != 0L) {
                return -EINVAL;
            }
            char old_abs[RBT_POSIX_PATH_MAX];
            char new_abs[RBT_POSIX_PATH_MAX];
            int rc = resolve_abs_path(posix, old_dfd, oldp, old_abs, NULL);
            if (rc != 0) return rc;
            rc = resolve_abs_path(posix, new_dfd, newp, new_abs, NULL);
            if (rc != 0) return rc;
            if (rbt_posix_rename(posix, old_abs, new_abs) != 0) {
                return posix_fail(posix);
            }
            return 0L;
        }

    case RBT_NR_READLINK:
    case RBT_NR_READLINKAT:
        {
            long dfd = (n == RBT_NR_READLINK) ? -100L : a1;
            const char *path = (const char *)(uintptr_t)((n == RBT_NR_READLINK) ? a1 : a2);
            char *buf = (char *)(uintptr_t)((n == RBT_NR_READLINK) ? a2 : a3);
            size_t bufsiz = (size_t)((n == RBT_NR_READLINK) ? a3 : a4);
            if (path == NULL) return -EFAULT;
            int pkind = classify_proc_path(path);
            if (pkind == RBT_PROC_SELF_EXE) {
                if (buf == NULL && bufsiz > 0U) return -EFAULT;
                const char *target = RBT_LX_PROC_EXE_PATH;
                size_t tlen = strlen(target);
                size_t copy = (tlen < bufsiz) ? tlen : bufsiz;
                if (copy > 0U) {
                    (void)memcpy(buf, target, copy);
                }
                return (long)copy;
            }
            if (pkind != RBT_PROC_NONE || classify_synth_path(path) != 0) {
                return -EINVAL;
            }
            if (posix == NULL) return -EACCES;
            char abs_path[RBT_POSIX_PATH_MAX];
            int rc = resolve_abs_path(posix, dfd, path, abs_path, NULL);
            if (rc != 0) return rc;
            rbt_stat_t st;
            if (rbt_posix_stat(posix, abs_path, &st) != 0) {
                return posix_fail(posix);
            }
            return -EINVAL; /* rbt_posix VFS has no symlinks */
        }

    case RBT_NR_SYMLINK:
    case RBT_NR_SYMLINKAT:
    case RBT_NR_LINK:
    case RBT_NR_LINKAT:
        if (posix == NULL) return -EACCES;
        return -ENOSYS;

    case RBT_NR_FTRUNCATE:
        if (is_proc_fd((int)a1)) return -EACCES;
        if (is_memfd_fd((int)a1)) {
            return sys_memfd_ftruncate_impl(pal, (int)a1, (int64_t)a2);
        }
        if (posix == NULL) return -EACCES;
        if (rbt_posix_ftruncate(posix, (int)a1, (int64_t)a2) != 0) {
            return posix_fail(posix);
        }
        return 0L;

    case RBT_NR_TRUNCATE:
        if (posix == NULL) return -EACCES;
        {
            int fd = rbt_posix_open(posix, (const char *)(uintptr_t)a1, RBT_O_WRONLY, 0U);
            if (fd < 0) return posix_fail(posix);
            int trc = rbt_posix_ftruncate(posix, fd, (int64_t)a2);
            int terr = (trc != 0) ? rbt_posix_errno(posix) : 0;
            (void)rbt_posix_close(posix, fd);
            return (trc != 0) ? neg_err(terr > 0 ? terr : EIO) : 0L;
        }

    case RBT_NR_CHMOD:
    case RBT_NR_FCHMOD:
    case RBT_NR_FCHMODAT:
    case RBT_NR_CHOWN:
    case RBT_NR_FCHOWN:
    case RBT_NR_LCHOWN:
    case RBT_NR_FCHOWNAT:
        if (posix == NULL) return -EACCES;
        {
            rbt_stat_t st;
            if (n == RBT_NR_FCHMOD || n == RBT_NR_FCHOWN) {
                if (rbt_posix_fstat(posix, (int)a1, &st) != 0) {
                    return posix_fail(posix);
                }
            } else {
                long dfd = (n == RBT_NR_CHMOD || n == RBT_NR_CHOWN || n == RBT_NR_LCHOWN) ? -100L : a1;
                const char *path = (const char *)(uintptr_t)((n == RBT_NR_CHMOD || n == RBT_NR_CHOWN || n == RBT_NR_LCHOWN) ? a1 : a2);
                if (path == NULL) return -EFAULT;
                char abs_path[RBT_POSIX_PATH_MAX];
                int rc = resolve_abs_path(posix, dfd, path, abs_path, NULL);
                if (rc != 0) return rc;
                if (rbt_posix_stat(posix, abs_path, &st) != 0) {
                    return posix_fail(posix);
                }
            }
            return 0L; /* Capability handles govern VFS permissions/ownership */
        }

    case RBT_NR_UMASK:
        if (posix == NULL) return -EACCES;
        {
            uint32_t old = g_state.umask;
            g_state.umask = (uint32_t)a1 & 0777U;
            return (long)old;
        }

    case RBT_NR_DUP:
        if (posix == NULL) return -EACCES;
        {
            int nfd = rbt_posix_dup(posix, (int)a1);
            if (nfd < 0) return posix_fail(posix);
            if ((int)a1 >= 0 && (size_t)a1 < RBT_POSIX_MAX_FDS &&
                (size_t)nfd < RBT_POSIX_MAX_FDS) {
                g_state.dirs[nfd] = g_state.dirs[a1];
            }
            return (long)nfd;
        }

    case RBT_NR_DUP2:
        if (posix == NULL) return -EACCES;
        {
            int nfd = rbt_posix_dup2(posix, (int)a1, (int)a2);
            if (nfd < 0) return posix_fail(posix);
            if ((int)a1 != (int)a2 && (int)a1 >= 0 && (size_t)a1 < RBT_POSIX_MAX_FDS &&
                (int)a2 >= 0 && (size_t)a2 < RBT_POSIX_MAX_FDS) {
                g_state.dirs[a2] = g_state.dirs[a1];
            }
            return (long)nfd;
        }

    case RBT_NR_DUP3:
        if (posix == NULL) return -EACCES;
        {
            if ((int)a1 == (int)a2) return -EINVAL;
            if (((uint32_t)a3 & ~RBT_O_CLOEXEC) != 0U) return -EINVAL;
            int nfd = rbt_posix_dup2(posix, (int)a1, (int)a2);
            if (nfd < 0) return posix_fail(posix);
            if (((uint32_t)a3 & RBT_O_CLOEXEC) != 0U) {
                (void)rbt_posix_fcntl(posix, nfd, RBT_F_SETFD, RBT_FD_CLOEXEC);
            }
            if ((int)a1 >= 0 && (size_t)a1 < RBT_POSIX_MAX_FDS &&
                (size_t)nfd < RBT_POSIX_MAX_FDS) {
                g_state.dirs[nfd] = g_state.dirs[a1];
            }
            return (long)nfd;
        }

    case RBT_NR_FCNTL:
        if (is_memfd_fd((int)a1) || is_proc_fd((int)a1)) {
            int cmd = (int)a2;
            if (cmd == RBT_F_GETFD || cmd == RBT_F_SETFD) {
                return (cmd == RBT_F_GETFD) ? (long)RBT_FD_CLOEXEC : 0L;
            }
            if (cmd == RBT_F_GETFL) {
                return is_proc_fd((int)a1) ? (long)RBT_O_RDONLY : (long)RBT_O_RDWR;
            }
            return -EINVAL;
        }
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            int cmd = (int)a2;
            if (cmd == RBT_LX_F_GETLK || cmd == RBT_LX_F_OFD_GETLK) {
                rbt_stat_t st;
                if (rbt_posix_fstat(posix, fd, &st) != 0) {
                    return posix_fail(posix);
                }
                struct rbt_kflock *fl = (struct rbt_kflock *)(uintptr_t)a3;
                if (fl == NULL) return -EFAULT;
                fl->l_type = RBT_LX_F_UNLCK;
                return 0L;
            }
            if (cmd == RBT_LX_F_SETLK || cmd == RBT_LX_F_SETLKW ||
                cmd == RBT_LX_F_OFD_SETLK || cmd == RBT_LX_F_OFD_SETLKW) {
                rbt_stat_t st;
                if (rbt_posix_fstat(posix, fd, &st) != 0) {
                    return posix_fail(posix);
                }
                if ((const void *)(uintptr_t)a3 == NULL) return -EFAULT;
                return 0L;
            }
            int r = rbt_posix_fcntl(posix, fd, cmd, (uint64_t)a3);
            return (r < 0) ? posix_fail(posix) : (long)r;
        }

    case RBT_NR_IOCTL:
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            unsigned long req = (unsigned long)a2;
            rbt_stat_t st;
            if (rbt_posix_fstat(posix, fd, &st) != 0) {
                return posix_fail(posix);
            }
            if (req == RBT_LX_TIOCGWINSZ) {
                if (rbt_posix_fd_kind(posix, fd) != RBT_FD_STDIO) {
                    return -ENOTTY;
                }
                struct rbt_kwinsize *ws = (struct rbt_kwinsize *)(uintptr_t)a3;
                if (ws == NULL) return -EFAULT;
                ws->ws_row = 24U;
                ws->ws_col = 80U;
                ws->ws_xpixel = 0U;
                ws->ws_ypixel = 0U;
                return 0L;
            }
            if (req == RBT_LX_FIONBIO) {
                int *enable = (int *)(uintptr_t)a3;
                if (enable == NULL) return -EFAULT;
                int fl = rbt_posix_fcntl(posix, fd, RBT_F_GETFL, 0ULL);
                if (fl < 0) return posix_fail(posix);
                uint32_t nfl = *enable ? ((uint32_t)fl | RBT_O_NONBLOCK)
                                       : ((uint32_t)fl & ~RBT_O_NONBLOCK);
                int sr = rbt_posix_fcntl(posix, fd, RBT_F_SETFL, (uint64_t)nfl);
                return (sr < 0) ? posix_fail(posix) : 0L;
            }
            if (req == RBT_LX_FIONREAD) {
                int *avail = (int *)(uintptr_t)a3;
                if (avail == NULL) return -EFAULT;
                *avail = 0;
                return 0L;
            }
            if (req == RBT_LX_TCGETS) {
                return -ENOTTY;
            }
            return -ENOTTY;
        }

    case RBT_NR_PIPE:
        if (posix == NULL) return -EACCES;
        {
            int *fds = (int *)(uintptr_t)a1;
            if (fds == NULL) return -EFAULT;
            return (rbt_posix_pipe(posix, fds) != 0) ? posix_fail(posix) : 0L;
        }

    case RBT_NR_PIPE2:
        if (posix == NULL) return -EACCES;
        {
            int *fds = (int *)(uintptr_t)a1;
            if (fds == NULL) return -EFAULT;
            return (rbt_posix_pipe2(posix, fds, (uint32_t)a2) != 0) ? posix_fail(posix) : 0L;
        }

    case RBT_NR_POLL:
        if (posix == NULL) return -EACCES;
        {
            int r = rbt_posix_poll(posix, (rbt_pollfd_t *)(uintptr_t)a1, (size_t)a2, (int)a3);
            return (r < 0) ? posix_fail(posix) : (long)r;
        }

    case RBT_NR_PPOLL:
        if (posix == NULL) return -EACCES;
        {
            int tmo = timespec_to_timeout_ms((const rbt_timespec_t *)(uintptr_t)a3);
            if (tmo == -2) return -EINVAL;
            int r = rbt_posix_poll(posix, (rbt_pollfd_t *)(uintptr_t)a1, (size_t)a2, tmo);
            return (r < 0) ? posix_fail(posix) : (long)r;
        }

    case RBT_NR_SELECT:
        {
            const struct rbt_ktimeval *tv = (const struct rbt_ktimeval *)(uintptr_t)a5;
            int tmo = -1;
            if (tv != NULL) {
                if (tv->tv_sec < 0 || tv->tv_usec < 0 || tv->tv_usec >= 1000000LL) {
                    return -EINVAL;
                }
                int64_t ms = tv->tv_sec * 1000LL + (tv->tv_usec + 999LL) / 1000LL;
                tmo = (ms > (int64_t)INT_MAX) ? INT_MAX : (int)ms;
            }
            return sys_select_impl(posix, (int)a1, (uint64_t *)(uintptr_t)a2,
                                   (uint64_t *)(uintptr_t)a3, (uint64_t *)(uintptr_t)a4, tmo);
        }

    case RBT_NR_PSELECT6:
        {
            int tmo = timespec_to_timeout_ms((const rbt_timespec_t *)(uintptr_t)a5);
            if (tmo == -2) return -EINVAL;
            return sys_select_impl(posix, (int)a1, (uint64_t *)(uintptr_t)a2,
                                   (uint64_t *)(uintptr_t)a3, (uint64_t *)(uintptr_t)a4, tmo);
        }

    case RBT_NR_EPOLL_CREATE:
        if (posix == NULL) return -EACCES;
        if ((int)a1 <= 0) return -EINVAL;
        {
            int epfd = rbt_posix_epoll_create1(posix, 0U);
            return (epfd < 0) ? posix_fail(posix) : (long)epfd;
        }

    case RBT_NR_EPOLL_CREATE1:
        if (posix == NULL) return -EACCES;
        {
            int epfd = rbt_posix_epoll_create1(posix, (uint32_t)a1);
            return (epfd < 0) ? posix_fail(posix) : (long)epfd;
        }

    case RBT_NR_EPOLL_CTL:
        if (posix == NULL) return -EACCES;
        {
            const struct rbt_kepoll_event *kev = (const struct rbt_kepoll_event *)(uintptr_t)a4;
            rbt_epoll_event_t rev;
            const rbt_epoll_event_t *rev_p = NULL;
            if (kev != NULL) {
                rev.events = kev->events;
                rev.data.u64 = kev->data;
                rev_p = &rev;
            }
            int rc = rbt_posix_epoll_ctl(posix, (int)a1, (int)a2, (int)a3, rev_p);
            return (rc != 0) ? posix_fail(posix) : 0L;
        }

    case RBT_NR_EPOLL_WAIT:
    case RBT_NR_EPOLL_PWAIT:
        if (posix == NULL) return -EACCES;
        {
            struct rbt_kepoll_event *kevs = (struct rbt_kepoll_event *)(uintptr_t)a2;
            int maxev = (int)a3;
            int tmo = (int)a4;
            if (maxev <= 0 || kevs == NULL) return -EINVAL;
            if (maxev > (int)RBT_POSIX_MAX_EPOLL_EV) {
                maxev = (int)RBT_POSIX_MAX_EPOLL_EV;
            }
            rbt_epoll_event_t revs[RBT_POSIX_MAX_EPOLL_EV];
            int got = rbt_posix_epoll_wait(posix, (int)a1, revs, maxev, tmo);
            if (got < 0) return posix_fail(posix);
            for (int i = 0; i < got; i++) {
                kevs[i].events = revs[i].events;
                kevs[i].data = revs[i].data.u64;
            }
            return (long)got;
        }

    case RBT_NR_EVENTFD:
    case RBT_NR_EVENTFD2:
        if (posix == NULL) return -EACCES;
        {
            uint32_t flags = (n == RBT_NR_EVENTFD) ? 0U : (uint32_t)a2;
            int efd = rbt_posix_eventfd(posix, (uint32_t)a1, flags);
            return (efd < 0) ? posix_fail(posix) : (long)efd;
        }

    case RBT_NR_SIGNALFD:
    case RBT_NR_SIGNALFD4:
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            if (fd >= 0) {
                return (long)fd; /* Mask update on existing signalfd */
            }
            uint32_t flags = (n == RBT_NR_SIGNALFD) ? 0U : (uint32_t)a4;
            int efd = rbt_posix_eventfd(posix, 0U,
                                        (flags & (RBT_O_NONBLOCK | RBT_O_CLOEXEC)));
            return (efd < 0) ? posix_fail(posix) : (long)efd;
        }

    case RBT_NR_FLOCK:
        if (posix == NULL) return -EACCES;
        {
            rbt_stat_t st;
            if (rbt_posix_fstat(posix, (int)a1, &st) != 0) {
                return posix_fail(posix);
            }
            return 0L; /* Single-owner BlockLease capability */
        }

    case RBT_NR_FSYNC:
    case RBT_NR_FDATASYNC:
    case RBT_NR_SYNC_FILE_RANGE:
        if (posix == NULL) return -EACCES;
        {
            if (rbt_posix_fsync(posix, (int)a1) != 0) {
                return posix_fail(posix);
            }
            return 0L;
        }

    case RBT_NR_FALLOCATE:
        if (posix == NULL) return -EACCES;
        {
            int fd = (int)a1;
            int mode = (int)a2;
            int64_t off = (int64_t)a3;
            int64_t len = (int64_t)a4;
            if (off < 0 || len <= 0) return -EINVAL;
            if (mode != 0) return -ENOSYS;
            rbt_stat_t st;
            if (rbt_posix_fstat(posix, fd, &st) != 0) {
                return posix_fail(posix);
            }
            if (off > INT64_MAX - len) return -EINVAL;
            int64_t end = off + len;
            if (end > st.st_size) {
                if (rbt_posix_ftruncate(posix, fd, end) != 0) {
                    return posix_fail(posix);
                }
            }
            return 0L;
        }

    case RBT_NR_STATFS:
    case RBT_NR_FSTATFS:
        if (posix == NULL) return -EACCES;
        {
            struct rbt_kstatfs *ksfs = (struct rbt_kstatfs *)(uintptr_t)a2;
            if (ksfs == NULL) return -EFAULT;
            rbt_stat_t st;
            int rc = (n == RBT_NR_STATFS)
                         ? rbt_posix_stat(posix, (const char *)(uintptr_t)a1, &st)
                         : rbt_posix_fstat(posix, (int)a1, &st);
            if (rc != 0) return posix_fail(posix);
            fill_kstatfs(ksfs);
            return 0L;
        }

    /* ------------------------------------------------------------------
     * Memory (strict W^X)
     * ------------------------------------------------------------------ */
    case RBT_NR_BRK:
        return sys_brk_impl(pal, (uintptr_t)a1);

    case RBT_NR_MMAP:
        return sys_mmap_impl(pal, (uint64_t)a1, (size_t)a2, (uint32_t)a3,
                             (uint32_t)a4, (int)a5, (uint64_t)a6);

    case RBT_NR_MUNMAP:
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
        {
            uint64_t uaddr = (uint64_t)a1;
            uint64_t ulen = (uint64_t)a2;
            uint64_t cur_sp = 0ULL;
            __asm__ volatile("movq %%rsp, %0" : "=r"(cur_sp));
            if (ulen > 0ULL && cur_sp >= uaddr && ulen <= UINT64_MAX - uaddr && cur_sp < uaddr + ulen) {
                /* __unmapself() unmaps the current thread's own stack; clear
                 * CLONE_CHILD_CLEARTID and wake waiters (e.g. musl
                 * __thread_list_lock) before exiting cleanly. */
                bridge_thread_exit_clear_tid();
                rbt_pal_exit_thread(0L);
            }
        }
#endif
        return sys_munmap_impl(pal, (void *)(uintptr_t)a1, (size_t)a2);

    case RBT_NR_MPROTECT:
        return sys_mprotect_impl(pal, (void *)(uintptr_t)a1, (size_t)a2, (uint32_t)a3);

    case RBT_NR_MREMAP:
        if (pal == NULL) return -EACCES;
        return -ENOSYS;

    case RBT_NR_MSYNC: {
        if (pal == NULL) return -EACCES;
        const int async = 1, invalidate = 2, sync = 4;
        if ((a3 & ~(async | invalidate | sync)) != 0 || ((a3 & async) && (a3 & sync)) ||
            ((uint64_t)a1 & (RBT_LX_PAGE_SIZE - 1U)) != 0U) return -EINVAL;
        if (a1 <= 0 || (uint64_t)a1 >= (1ULL << 47) ||
            (uint64_t)a2 > (1ULL << 47) - (uint64_t)a1) return -ENOMEM;
        /* Only memfd maps are writable and shared. They alias coherent RAM:
         * publish stores to other views; there is no disk cache to flush.
         * Regular files support private copies and read-only maps only. */
        __atomic_thread_fence(__ATOMIC_SEQ_CST);
        return 0L;
    }

    case RBT_NR_MLOCK:
    case RBT_NR_MUNLOCK:
        if (pal == NULL) return -EACCES;
        if (a1 == 0L) return -EINVAL;
        return 0L; /* rbt-os has no swap; guest pages are always resident */

    case RBT_NR_MADVISE:
        switch ((int)a3) {
        case RBT_LX_MADVISE_NORMAL:
        case RBT_LX_MADVISE_RANDOM:
        case RBT_LX_MADVISE_SEQUENTIAL:
        case RBT_LX_MADVISE_WILLNEED:
        case RBT_LX_MADVISE_DONTNEED:
        case RBT_LX_MADVISE_FREE:
        case RBT_LX_MADVISE_DONTDUMP:
        case RBT_LX_MADVISE_DODUMP:
            return 0L;
        default:
            return -EINVAL;
        }

    /* ------------------------------------------------------------------
     * Signals (rbt_posix_sig / syscalls 0x101F..0x1021)
     * ------------------------------------------------------------------ */
    case RBT_NR_RT_SIGACTION:
        return sys_rt_sigaction_impl(sig, (int)a1,
                                     (const struct rbt_ksigaction *)(uintptr_t)a2,
                                     (struct rbt_ksigaction *)(uintptr_t)a3,
                                     (size_t)a4);

    case RBT_NR_RT_SIGPROCMASK:
        if (sig == NULL) return -EACCES;
        if ((size_t)a4 != sizeof(uint64_t)) return -EINVAL;
        {
            rbt_sigset_t in_set;
            rbt_sigset_t out_set;
            const rbt_sigset_t *in_p = NULL;
            if (a2 != 0L) {
                in_set.bits = (*(const uint64_t *)(uintptr_t)a2) & RBT_SIGSET_ALL_MASK;
                in_p = &in_set;
            }
            int rc = rbt_posix_sig_procmask(sig, (int)a1, in_p, a3 != 0L ? &out_set : NULL);
            if (rc != 0) return (long)rc;
            if (a3 != 0L) {
                *(uint64_t *)(uintptr_t)a3 = out_set.bits;
            }
            return 0L;
        }

    case RBT_NR_RT_SIGPENDING:
        if (sig == NULL) return -EACCES;
        if ((size_t)a2 != sizeof(uint64_t) || a1 == 0L) return -EINVAL;
        {
            rbt_sigset_t pset;
            int rc = rbt_posix_sig_pending(sig, &pset);
            if (rc != 0) return (long)rc;
            *(uint64_t *)(uintptr_t)a1 = pset.bits;
            return 0L;
        }

    case RBT_NR_RT_SIGRETURN:
        if (sig == NULL) return -EACCES;
        if (sig->pal == NULL || sig->pal->sigreturn == NULL) {
            return -ENOSYS;
        }
        return (long)sig->pal->sigreturn(sig->pal->user, (const rbt_ucontext_t *)(uintptr_t)a1);

    case RBT_NR_SIGALTSTACK:
        return sys_sigaltstack_impl(sig, (const struct rbt_kstack *)(uintptr_t)a1,
                                    (struct rbt_kstack *)(uintptr_t)a2);

    case RBT_NR_KILL:
        if (sig == NULL) return -EACCES;
        if (a1 == 0L || a1 == g_state.pid || a1 == -1L) {
            if (a2 == 0L) return 0L;
            return (long)rbt_posix_sig_raise(sig, (int)a2);
        }
        return -EPERM;

    case RBT_NR_TKILL:
        if (sig == NULL) return -EACCES;
        return (long)rbt_posix_sig_thread_kill(sig, (int64_t)a1, (int)a2);

    case RBT_NR_TGKILL:
        if (sig == NULL) return -EACCES;
        if (a1 != 0L && a1 != g_state.pid) return -EPERM;
        return (long)rbt_posix_sig_thread_kill(sig, (int64_t)a2, (int)a3);

    /* ------------------------------------------------------------------
     * Threads / Sync / Identity / Early-init bookkeeping
     * ------------------------------------------------------------------ */
    case RBT_NR_SET_TID_ADDRESS:
        g_state.tid_addr = (uintptr_t)a1;
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
        {
            uint64_t fs_base = bridge_cur_fs_base();
            bridge_thread_slot_set_ctid(fs_base, (int *)(uintptr_t)a1);
            return (long)bridge_thread_slot_get_tid(fs_base);
        }
#else
        return (long)g_state.tid;
#endif

    case RBT_NR_SET_ROBUST_LIST:
        if ((size_t)a2 == 0U) return -EINVAL;
        g_state.robust_head = (uintptr_t)a1;
        g_state.robust_len = (size_t)a2;
        return 0L;

    case RBT_NR_GETTID:
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
        return (long)bridge_thread_slot_get_tid(bridge_cur_fs_base());
#else
        return (long)g_state.tid;
#endif

    case RBT_NR_GETPID:
        return (long)g_state.pid;

    case RBT_NR_GETPPID:
        return (long)g_state.ppid;

    case RBT_NR_GETUID:
    case RBT_NR_GETEUID:
        return (long)g_state.uid;

    case RBT_NR_GETGID:
    case RBT_NR_GETEGID:
        return (long)g_state.gid;

    case RBT_NR_GETGROUPS:
        if ((int)a1 < 0) return -EINVAL;
        if ((int)a1 > 0 && a2 != 0L) {
            *(uint32_t *)(uintptr_t)a2 = g_state.gid;
        }
        return 1L;

    case RBT_NR_FUTEX:
        if (pal == NULL) return -EACCES;
        {
            uint32_t *uaddr = (uint32_t *)(uintptr_t)a1;
            int op = (int)a2 & RBT_LX_FUTEX_CMD_MASK;
            uint32_t val = (uint32_t)a3;
            if (uaddr == NULL) return -EFAULT;
            if (op == RBT_LX_FUTEX_WAIT) {
                if (pal->futex_wait == NULL) return -EACCES;
                uint64_t tmo_ns = 0ULL;
                const rbt_timespec_t *ts = (const rbt_timespec_t *)(uintptr_t)a4;
                if (ts != NULL) {
                    if (ts->tv_sec < 0 || ts->tv_nsec < 0 || ts->tv_nsec >= 1000000000LL) {
                        return -EINVAL;
                    }
                    tmo_ns = (uint64_t)ts->tv_sec * 1000000000ULL + (uint64_t)ts->tv_nsec;
                    /* PAL reserves zero for an unbounded wait. */
                    if (tmo_ns == 0) tmo_ns = 1;
                }
                int rc;
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
                if (pal == rbt_pal_default_backend()) {
                    uint64_t saved = rbt_musl_save_fs8();
                    rc = rbt_pal_futex_wait(uaddr, val, tmo_ns);
                    if (rc < 0) {
                        return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
                    }
                    rbt_musl_restore_fs8(saved);
                } else
#endif
                {
                    rc = pal->futex_wait(pal->user, uaddr, val, tmo_ns);
                    if (rc < 0) return neg_err(pal_last_errno(pal, EAGAIN));
                }
                return 0L;
            }
            if (op == RBT_LX_FUTEX_WAKE) {
                if (pal->futex_wake == NULL) return -EACCES;
                int64_t woke;
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
                if (pal == rbt_pal_default_backend()) {
                    uint64_t saved = rbt_musl_save_fs8();
                    woke = rbt_pal_futex_wake(uaddr, val);
                    if (woke < 0) {
                        return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
                    }
                    rbt_musl_restore_fs8(saved);
                } else
#endif
                {
                    woke = pal->futex_wake(pal->user, uaddr, val);
                    if (woke < 0) return neg_err(pal_last_errno(pal, EINVAL));
                }
                return (long)woke;
            }
            if (op == RBT_LX_FUTEX_REQUEUE || op == RBT_LX_FUTEX_CMP_REQUEUE) {
                if (pal->futex_wake == NULL) return -EACCES;
                if (op == RBT_LX_FUTEX_CMP_REQUEUE) {
                    uint32_t cur = *(const volatile uint32_t *)uaddr;
                    if (cur != (uint32_t)a6) {
                        return -EAGAIN;
                    }
                }
                uint64_t total_wake = (uint64_t)val + (uint64_t)(uint32_t)a4;
                if (total_wake > 0x7FFFFFFFULL) {
                    total_wake = 0x7FFFFFFFULL;
                }
                uint32_t wake_n = (uint32_t)total_wake;
                int64_t woke;
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
                if (pal == rbt_pal_default_backend()) {
                    uint64_t saved = rbt_musl_save_fs8();
                    woke = rbt_pal_futex_wake(uaddr, wake_n);
                    if (woke < 0) {
                        return -rbt_pal_err_to_posix(rbt_musl_restore_fs8_read_err(saved));
                    }
                    rbt_musl_restore_fs8(saved);
                } else
#endif
                {
                    woke = pal->futex_wake(pal->user, uaddr, wake_n);
                    if (woke < 0) return neg_err(pal_last_errno(pal, EINVAL));
                }
                return (long)woke;
            }
            return -ENOSYS;
        }

    case RBT_NR_EXIT:
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
        bridge_thread_exit_clear_tid();
        rbt_pal_exit_thread((int64_t)a1);
#else
        g_state.exited = true;
        g_state.last_exit_code = (int64_t)a1;
#endif
        return 0L;

    case RBT_NR_EXIT_GROUP:
        g_state.exited = true;
        g_state.last_exit_code = (int64_t)a1;
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
        rbt_pal_exit((int64_t)a1);
#endif
        return 0L;

    case RBT_NR_SCHED_YIELD:
        return 0L;

    case RBT_NR_SCHED_SETAFFINITY:
        if ((size_t)a2 == 0U || a3 == 0L) return -EINVAL;
        return 0L;

    case RBT_NR_SCHED_GETAFFINITY:
        if ((size_t)a2 == 0U || a3 == 0L) return -EINVAL;
        (void)memset((void *)(uintptr_t)a3, 0, (size_t)a2);
        *(uint8_t *)(uintptr_t)a3 = 1U;
        return ((size_t)a2 < 8U) ? (long)a2 : 8L;

    case RBT_NR_PRCTL:
        if ((int)a1 == RBT_LX_PR_SET_NAME && a2 != 0L) {
            const char *src = (const char *)(uintptr_t)a2;
            size_t i = 0U;
            while (i < 15U && src[i] != '\0') {
                g_state.comm[i] = src[i];
                i++;
            }
            g_state.comm[i] = '\0';
            return 0L;
        }
        if ((int)a1 == RBT_LX_PR_GET_NAME && a2 != 0L) {
            (void)memcpy((char *)(uintptr_t)a2, g_state.comm, 16U);
            return 0L;
        }
        return -EINVAL;

    case RBT_NR_ARCH_PRCTL:
        if ((unsigned long)a1 == RBT_LX_ARCH_SET_FS) {
#if !defined(RBT_PAL_HOST_MOCK) && defined(__x86_64__)
            int rc = rbt_pal_set_fs_base((uint64_t)a2);
            if (rc != RBT_OK) return neg_err(rbt_pal_err_to_posix(rc));
            __atomic_store_n(&g_fs_base_ready, 1, __ATOMIC_RELEASE);
            if ((uint64_t)a2 != 0ULL) {
                if (bridge_thread_slot_reserve((uint64_t)a2, NULL) >= 0) {
                    bridge_thread_slot_set_tid((uint64_t)a2, g_state.tid);
                }
            }
#endif
            g_state.fs_base = (uint64_t)a2;
            return 0L;
        }
        if ((unsigned long)a1 == RBT_LX_ARCH_GET_FS) {
            if (a2 == 0L) return -EFAULT;
            *(uint64_t *)(uintptr_t)a2 = g_state.fs_base;
            return 0L;
        }
        return -EINVAL;

    case RBT_NR_SET_THREAD_AREA:
        return -ENOSYS;

    /* ------------------------------------------------------------------
     * Time / RNG / Misc
     * ------------------------------------------------------------------ */
    case RBT_NR_CLOCK_GETTIME:
        {
            rbt_timespec_t *tp = (rbt_timespec_t *)(uintptr_t)a2;
            if (tp == NULL) return -EFAULT;
            switch ((int)a1) {
            case RBT_LX_CLOCK_REALTIME:
            case RBT_LX_CLOCK_MONOTONIC:
            case RBT_LX_CLOCK_MONOTONIC_RAW:
            case RBT_LX_CLOCK_REALTIME_COARSE:
            case RBT_LX_CLOCK_MONOTONIC_COARSE:
            case RBT_LX_CLOCK_BOOTTIME:
                break;
            default:
                return -EINVAL;
            }
            uint64_t ns = 0ULL;
            int rc = bridge_clock_ns(pal, &ns);
            if (rc != 0) return (long)rc;
            tp->tv_sec = (int64_t)(ns / 1000000000ULL);
            tp->tv_nsec = (int64_t)(ns % 1000000000ULL);
            return 0L;
        }

    case RBT_NR_CLOCK_GETRES:
        if (pal == NULL) return -EACCES;
        {
            rbt_timespec_t *res = (rbt_timespec_t *)(uintptr_t)a2;
            if (res != NULL) {
                res->tv_sec = 0;
                res->tv_nsec = 1;
            }
            return 0L;
        }

    case RBT_NR_GETTIMEOFDAY:
        {
            struct rbt_ktimeval *tv = (struct rbt_ktimeval *)(uintptr_t)a1;
            if (tv == NULL) return 0L;
            uint64_t ns = 0ULL;
            int rc = bridge_clock_ns(pal, &ns);
            if (rc != 0) return (long)rc;
            tv->tv_sec = (int64_t)(ns / 1000000000ULL);
            tv->tv_usec = (int64_t)((ns % 1000000000ULL) / 1000ULL);
            return 0L;
        }

    case RBT_NR_NANOSLEEP:
    case RBT_NR_CLOCK_NANOSLEEP:
        if (pal == NULL) return -EACCES;
        {
            const rbt_timespec_t *req = (const rbt_timespec_t *)(uintptr_t)((n == RBT_NR_NANOSLEEP) ? a1 : a3);
            rbt_timespec_t *rem = (rbt_timespec_t *)(uintptr_t)((n == RBT_NR_NANOSLEEP) ? a2 : a4);
            if (req == NULL) return -EFAULT;
            if (req->tv_sec < 0 || req->tv_nsec < 0 || req->tv_nsec >= 1000000000LL) {
                return -EINVAL;
            }
            uint64_t dur_ns = (uint64_t)req->tv_sec * 1000000000ULL + (uint64_t)req->tv_nsec;
            if (n == RBT_NR_CLOCK_NANOSLEEP && ((int)a2 & RBT_LX_TIMER_ABSTIME) != 0) {
                uint64_t now = 0ULL;
                if (bridge_clock_ns(pal, &now) == 0 && dur_ns > now) {
                    dur_ns -= now;
                } else {
                    dur_ns = 0ULL;
                }
            }
            if (posix != NULL && posix->cfg.sleep_ns != NULL && dur_ns > 0ULL) {
                posix->cfg.sleep_ns(posix->cfg.sleep_user, dur_ns);
            }
            if (rem != NULL) {
                rem->tv_sec = 0;
                rem->tv_nsec = 0;
            }
            return 0L;
        }

    case RBT_NR_GETRANDOM:
        return bridge_getrandom(pal, (void *)(uintptr_t)a1, (size_t)a2, (uint32_t)a3);

    case RBT_NR_MEMFD_CREATE:
        return sys_memfd_create_impl(pal, (const char *)(uintptr_t)a1, (uint32_t)a2);

    case RBT_NR_UNAME:
        {
            struct rbt_kutsname *u = (struct rbt_kutsname *)(uintptr_t)a1;
            if (u == NULL) return -EFAULT;
            (void)memset(u, 0, sizeof(*u));
            (void)memcpy(u->sysname, "rbt-os", 7U);
            (void)memcpy(u->nodename, "user process", 8U);
            /* Qualify our release: it is not a Linux kernel version. A bare
             * 0.1 makes System.Native skip its memfd syscall probe entirely. */
            (void)memcpy(u->release, "rbt-os-0.1", sizeof("rbt-os-0.1"));
            (void)memcpy(u->version, "rbt-musl-1.2.5", 15U);
            (void)memcpy(u->machine, "x86_64", 7U);
            return 0L;
        }

    case RBT_NR_SYSINFO:
        {
            struct rbt_ksysinfo *si = (struct rbt_ksysinfo *)(uintptr_t)a1;
            if (si == NULL) return -EFAULT;
            (void)memset(si, 0, sizeof(*si));
            uint64_t ns = 0ULL;
            if (pal != NULL && bridge_clock_ns(pal, &ns) == 0) {
                si->uptime = ns / 1000000000ULL;
            }
            si->totalram = 512ULL * 1024ULL * 1024ULL;
            si->freeram = 384ULL * 1024ULL * 1024ULL;
            si->procs = 1U;
            si->mem_unit = 1U;
            return 0L;
        }

    case RBT_NR_GETITIMER:
        {
            struct rbt_kitimerval *curr = (struct rbt_kitimerval *)(uintptr_t)a2;
            if (curr == NULL) return -EFAULT;
            (void)memset(curr, 0, sizeof(*curr));
            return 0L;
        }

    case RBT_NR_SETITIMER:
        {
            struct rbt_kitimerval *old = (struct rbt_kitimerval *)(uintptr_t)a3;
            if (old != NULL) {
                (void)memset(old, 0, sizeof(*old));
            }
            return 0L;
        }

    case RBT_NR_ALARM:
        return 0L;

    case RBT_NR_SETSID:
        return g_state.pid;

    case 124L: /* getsid */
        return g_state.pid;

    case RBT_NR_GETRLIMIT:
        {
            struct rbt_krlimit *rl = (struct rbt_krlimit *)(uintptr_t)a2;
            if (rl == NULL) return -EFAULT;
            if (a1 == 1L) {
                /* RLIMIT_FSIZE: caps CoreCLR doublemapper memfd to PalHost maxMemfdPages (64 MiB). */
                rl->rlim_cur = 64ULL * 1024ULL * 1024ULL;
            } else if (a1 == 3L) {
                rl->rlim_cur = 8ULL * 1024ULL * 1024ULL;
            } else if (a1 == 7L) {
                rl->rlim_cur = (uint64_t)RBT_POSIX_MAX_FDS;
            } else {
                rl->rlim_cur = UINT64_MAX;
            }
            rl->rlim_max = rl->rlim_cur;
            return 0L;
        }

    case RBT_NR_SETRLIMIT:
        return 0L;

    case RBT_NR_PRLIMIT64:
        {
            if (a1 != 0L && a1 != g_state.pid) return -EPERM;
            struct rbt_krlimit *old_rl = (struct rbt_krlimit *)(uintptr_t)a4;
            if (old_rl != NULL) {
                if (a2 == 1L) {
                    old_rl->rlim_cur = 64ULL * 1024ULL * 1024ULL;
                } else if (a2 == 3L) {
                    old_rl->rlim_cur = 8ULL * 1024ULL * 1024ULL;
                } else if (a2 == 7L) {
                    old_rl->rlim_cur = (uint64_t)RBT_POSIX_MAX_FDS;
                } else {
                    old_rl->rlim_cur = UINT64_MAX;
                }
                old_rl->rlim_max = old_rl->rlim_cur;
            }
            return 0L;
        }

    case RBT_NR_GETRUSAGE:
        {
            struct rbt_krusage *ru = (struct rbt_krusage *)(uintptr_t)a2;
            if (ru == NULL) return -EFAULT;
            (void)memset(ru, 0, sizeof(*ru));
            return 0L;
        }

    case RBT_NR_TIMES:
        {
            struct rbt_ktms *t = (struct rbt_ktms *)(uintptr_t)a1;
            if (t != NULL) {
                (void)memset(t, 0, sizeof(*t));
            }
            return 0L;
        }

    /* ------------------------------------------------------------------
     * Sockets / Net (rbt_posix_net)
     * ------------------------------------------------------------------ */
    case RBT_NR_SOCKET:
        if (net == NULL) return -EACCES;
        {
            int fd = rbt_posix_net_socket(net, (int)a1, (int)a2, (int)a3);
            return (fd < 0) ? net_fail(net) : (long)fd;
        }

    case RBT_NR_SOCKETPAIR:
        if (net == NULL) return -EACCES;
        return -ENOSYS;

    case RBT_NR_BIND:
        if (net == NULL) return -EACCES;
        {
            int rc = rbt_posix_net_bind(net, (int)a1,
                                        (const rbt_sockaddr_t *)(uintptr_t)a2,
                                        (rbt_socklen_t)a3);
            return (rc < 0) ? net_fail(net) : 0L;
        }

    case RBT_NR_LISTEN:
        if (net == NULL) return -EACCES;
        {
            int rc = rbt_posix_net_listen(net, (int)a1, (int)a2);
            return (rc < 0) ? net_fail(net) : 0L;
        }

    case RBT_NR_ACCEPT:
    case RBT_NR_ACCEPT4:
        if (net == NULL) return -EACCES;
        {
            int flags = (n == RBT_NR_ACCEPT4) ? (int)a4 : 0;
            int fd = rbt_posix_net_accept(net, (int)a1,
                                          (rbt_sockaddr_t *)(uintptr_t)a2,
                                          (rbt_socklen_t *)(uintptr_t)a3,
                                          flags);
            return (fd < 0) ? net_fail(net) : (long)fd;
        }

    case RBT_NR_CONNECT:
        if (net == NULL) return -EACCES;
        {
            int rc = rbt_posix_net_connect(net, (int)a1,
                                           (const rbt_sockaddr_t *)(uintptr_t)a2,
                                           (rbt_socklen_t)a3);
            return (rc < 0) ? net_fail(net) : 0L;
        }

    case RBT_NR_SENDTO:
        if (net == NULL) return -EACCES;
        {
            int64_t r = rbt_posix_net_sendto(net, (int)a1,
                                             (const void *)(uintptr_t)a2, (size_t)a3,
                                             (int)a4,
                                             (const rbt_sockaddr_t *)(uintptr_t)a5,
                                             (rbt_socklen_t)a6);
            return (r < 0) ? net_fail(net) : (long)r;
        }

    case RBT_NR_RECVFROM:
        if (net == NULL) return -EACCES;
        {
            int64_t r = rbt_posix_net_recvfrom(net, (int)a1,
                                               (void *)(uintptr_t)a2, (size_t)a3,
                                               (int)a4,
                                               (rbt_sockaddr_t *)(uintptr_t)a5,
                                               (rbt_socklen_t *)(uintptr_t)a6);
            return (r < 0) ? net_fail(net) : (long)r;
        }

    case RBT_NR_SENDMSG:
        if (net == NULL) return -EACCES;
        {
            const struct rbt_kmsghdr *mh = (const struct rbt_kmsghdr *)(uintptr_t)a2;
            if (mh == NULL || (mh->msg_iovlen > 0U && mh->msg_iov == NULL)) {
                return -EINVAL;
            }
            long total = 0;
            for (size_t i = 0U; i < mh->msg_iovlen; i++) {
                if (mh->msg_iov[i].iov_len == 0U) continue;
                int64_t r = rbt_posix_net_sendto(
                    net, (int)a1, mh->msg_iov[i].iov_base, mh->msg_iov[i].iov_len,
                    (int)a3, (const rbt_sockaddr_t *)mh->msg_name,
                    (rbt_socklen_t)mh->msg_namelen);
                if (r < 0) return (total > 0) ? total : net_fail(net);
                total += (long)r;
            }
            return total;
        }

    case RBT_NR_RECVMSG:
        if (net == NULL) return -EACCES;
        {
            struct rbt_kmsghdr *mh = (struct rbt_kmsghdr *)(uintptr_t)a2;
            if (mh == NULL || (mh->msg_iovlen > 0U && mh->msg_iov == NULL)) {
                return -EINVAL;
            }
            long total = 0;
            for (size_t i = 0U; i < mh->msg_iovlen; i++) {
                if (mh->msg_iov[i].iov_len == 0U) continue;
                rbt_socklen_t nlen = (rbt_socklen_t)mh->msg_namelen;
                int64_t r = rbt_posix_net_recvfrom(
                    net, (int)a1, mh->msg_iov[i].iov_base, mh->msg_iov[i].iov_len,
                    (int)a3, (rbt_sockaddr_t *)mh->msg_name,
                    mh->msg_name != NULL ? &nlen : NULL);
                if (r < 0) return (total > 0) ? total : net_fail(net);
                if (mh->msg_name != NULL) mh->msg_namelen = (uint32_t)nlen;
                total += (long)r;
                if ((size_t)r < mh->msg_iov[i].iov_len) break;
            }
            return total;
        }

    case RBT_NR_SHUTDOWN:
        if (net == NULL) return -EACCES;
        {
            int rc = rbt_posix_net_shutdown(net, (int)a1, (int)a2);
            return (rc < 0) ? net_fail(net) : 0L;
        }

    case RBT_NR_GETSOCKNAME:
        if (net == NULL) return -EACCES;
        {
            int rc = rbt_posix_net_getsockname(net, (int)a1,
                                               (rbt_sockaddr_t *)(uintptr_t)a2,
                                               (rbt_socklen_t *)(uintptr_t)a3);
            return (rc < 0) ? net_fail(net) : 0L;
        }

    case RBT_NR_GETPEERNAME:
        if (net == NULL) return -EACCES;
        {
            int rc = rbt_posix_net_getpeername(net, (int)a1,
                                               (rbt_sockaddr_t *)(uintptr_t)a2,
                                               (rbt_socklen_t *)(uintptr_t)a3);
            return (rc < 0) ? net_fail(net) : 0L;
        }

    case RBT_NR_SETSOCKOPT:
        if (net == NULL) return -EACCES;
        {
            int rc = rbt_posix_net_setsockopt(net, (int)a1, (int)a2, (int)a3,
                                              (const void *)(uintptr_t)a4,
                                              (rbt_socklen_t)a5);
            return (rc < 0) ? net_fail(net) : 0L;
        }

    case RBT_NR_GETSOCKOPT:
        if (net == NULL) return -EACCES;
        {
            int rc = rbt_posix_net_getsockopt(net, (int)a1, (int)a2, (int)a3,
                                              (void *)(uintptr_t)a4,
                                              (rbt_socklen_t *)(uintptr_t)a5);
            return (rc < 0) ? net_fail(net) : 0L;
        }

    default:
        return -ENOSYS;
    }
}
