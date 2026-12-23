/* Host unit tests for user/libc/rbt_musl_bridge.{h,c}.
 *
 * Exercises:
 *   - Unbound fail-closed (-EACCES) behavior for FS/FD/Net/Sig/Mem/Clock/RNG/
 *     Futex/Thread syscalls.
 *   - Hard -ENOSYS for fork(), vfork(), non-thread clone(), clone3(), execve().
 *   - Strict W^X rejection (PROT_WRITE|PROT_EXEC -> -EACCES) on mmap/mprotect.
 *   - FS/FD/dir/stat/getdents64/iovec/pipe/poll/select/epoll/eventfd/ioctl
 *     round-trips over an in-memory rbt_posix tmpfs context.
 *   - Signal routing over rbt_posix_sig (rt_sigaction, rt_sigprocmask,
 *     rt_sigpending, sigaltstack, kill, tkill, tgkill, rt_sigreturn).
 *   - Socket routing over rbt_posix_net (socket, bind, listen, accept4,
 *     connect, sendto, recvfrom, sendmsg, recvmsg, shutdown, getsockname,
 *     getpeername, setsockopt, getsockopt).
 *   - Memory/time/RNG/thread/sync/identity/misc syscalls.
 */
#include "rbt_musl_bridge.h"

#include <assert.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* Local ABI mirrors matching rbt_musl_bridge.c */
struct t_kstat {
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

struct t_kstatfs {
    uint64_t f_type, f_bsize, f_blocks, f_bfree, f_bavail, f_files, f_ffree;
    int32_t  f_fsid[2];
    uint64_t f_namelen, f_frsize, f_flags, f_spare[4];
};

struct t_kiovec {
    void   *iov_base;
    size_t  iov_len;
};

struct t_ktimeval {
    int64_t tv_sec;
    int64_t tv_usec;
};

struct t_kwinsize {
    uint16_t ws_row, ws_col, ws_xpixel, ws_ypixel;
};

struct t_kutsname {
    char sysname[65], nodename[65], release[65], version[65], machine[65], domainname[65];
};

struct t_ksigaction {
    uintptr_t handler;
    uint64_t  flags;
    uintptr_t restorer;
    uint64_t  mask;
};

struct t_kstack {
    void   *ss_sp;
    int32_t ss_flags;
    int32_t __pad;
    size_t  ss_size;
};

struct t_kmsghdr {
    void            *msg_name;
    uint32_t         msg_namelen;
    uint32_t         __pad0;
    struct t_kiovec *msg_iov;
    size_t           msg_iovlen;
    void            *msg_control;
    size_t           msg_controllen;
    int32_t          msg_flags;
    int32_t          __pad1;
};

struct __attribute__((packed)) t_kepoll_event {
    uint32_t events;
    uint64_t data;
};

struct __attribute__((packed)) t_kdirent64_hdr {
    uint64_t d_ino;
    int64_t  d_off;
    uint16_t d_reclen;
    uint8_t  d_type;
};

/* Syscall helpers */
static long sc(long n, long a1, long a2, long a3, long a4, long a5, long a6) {
    return rbt_musl_syscall(n, a1, a2, a3, a4, a5, a6);
}

/* Mock PAL + memory ops */
typedef struct mock_pal_state {
    int      err;
    uint64_t now_ns;
    uint64_t sleep_total_ns;
    int      futex_waits;
    int      futex_wakes;
    int      spawn_calls;
    uint64_t last_arg0;
    int      alloc_calls;
    uint64_t last_alloc_hint;
    int      free_calls;
    int      protect_calls;
    uint32_t last_prot;
    _Alignas(4096) unsigned char arena[128U * 4096U];
    size_t   arena_pages_used;
    unsigned char sig_buf[256];
    int      sig_reg_calls;
    int      sigreturn_calls;
    int      thread_sig_calls;
    int32_t  last_thread_sig;
    int64_t  last_thread_tid;
    int      stdio_len;
    char     stdio_out[256];
} mock_pal_state_t;

static int *mp_errno(void *u) { return &((mock_pal_state_t *)u)->err; }
static int mp_clock(void *u, uint64_t *out) {
    *out = ((mock_pal_state_t *)u)->now_ns;
    return 0;
}
static void mp_sleep(void *u, uint64_t ns) {
    ((mock_pal_state_t *)u)->sleep_total_ns += ns;
}
static int mp_rand(void *u, void *buf, size_t len) {
    (void)u;
    unsigned char *b = (unsigned char *)buf;
    for (size_t i = 0; i < len; i++) {
        b[i] = (unsigned char)(0xA5U ^ (unsigned char)i);
    }
    return 0;
}
static int mp_futex_wait(void *u, uint32_t *word, uint32_t expected, uint64_t tmo) {
    (void)word; (void)expected; (void)tmo;
    ((mock_pal_state_t *)u)->futex_waits++;
    return 0;
}
static int64_t mp_futex_wake(void *u, uint32_t *word, uint32_t max_wake) {
    (void)word;
    ((mock_pal_state_t *)u)->futex_wakes++;
    return (int64_t)max_wake;
}
static int64_t mp_spawn(void *u, rbt_pal_thread_entry_t entry, void *stack, uint64_t arg0) {
    (void)entry; (void)stack;
    mock_pal_state_t *s = (mock_pal_state_t *)u;
    s->spawn_calls++;
    s->last_arg0 = arg0;
    return 42;
}
static void *mp_alloc(void *u, uint64_t hint, size_t pages, uint32_t prot, int *out_err) {
    mock_pal_state_t *s = (mock_pal_state_t *)u;
    s->alloc_calls++;
    s->last_alloc_hint = hint;
    s->last_prot = prot;
    if (s->arena_pages_used + pages > 128U) {
        *out_err = ENOMEM;
        return NULL;
    }
    void *p = s->arena + s->arena_pages_used * 4096U;
    s->arena_pages_used += pages;
    return p;
}
static int mp_free(void *u, void *addr, size_t pages) {
    (void)addr; (void)pages;
    ((mock_pal_state_t *)u)->free_calls++;
    return 0;
}
static int mp_protect(void *u, void *addr, size_t pages, uint32_t prot) {
    (void)addr; (void)pages;
    mock_pal_state_t *s = (mock_pal_state_t *)u;
    s->protect_calls++;
    s->last_prot = prot;
    return 0;
}
static int mp_sig_reg(void *u, int32_t sig, rbt_pal_sigaction_handler_t h,
                      uint64_t flags, uint64_t mask, rbt_pal_sigrestorer_t rest) {
    (void)sig; (void)h; (void)flags; (void)mask; (void)rest;
    ((mock_pal_state_t *)u)->sig_reg_calls++;
    return 0;
}
static int mp_sigreturn(void *u, const rbt_ucontext_t *uctx) {
    (void)uctx;
    ((mock_pal_state_t *)u)->sigreturn_calls++;
    return 0;
}
static int mp_thread_sig(void *u, int64_t tid, int32_t sig) {
    mock_pal_state_t *s = (mock_pal_state_t *)u;
    s->thread_sig_calls++;
    s->last_thread_tid = tid;
    s->last_thread_sig = sig;
    return 0;
}
static int64_t mp_stdio_write(void *u, int fd, const void *src, size_t len) {
    (void)fd;
    mock_pal_state_t *s = (mock_pal_state_t *)u;
    size_t copy = len;
    if (s->stdio_len + (int)copy > (int)sizeof(s->stdio_out)) {
        copy = sizeof(s->stdio_out) - (size_t)s->stdio_len;
    }
    memcpy(s->stdio_out + s->stdio_len, src, copy);
    s->stdio_len += (int)copy;
    return (int64_t)len;
}
static int16_t mp_stdio_poll(void *u, int fd, int16_t req) {
    (void)u; (void)fd;
    return (int16_t)(req & RBT_POLLOUT);
}

/* Mock network ops */
typedef struct mock_net_state {
    int64_t next_handle;
    char    last_tx[128];
    size_t  last_tx_len;
    int     bound;
    int     listening;
    int     connected;
    int     shutdown_how;
    int     last_opt;
} mock_net_state_t;

static int64_t mn_socket(void *u, int domain, int type, int proto) {
    (void)domain; (void)type; (void)proto;
    return ++((mock_net_state_t *)u)->next_handle;
}
static int mn_bind(void *u, int64_t h, const rbt_sockaddr_t *a, rbt_socklen_t l) {
    (void)h; (void)a; (void)l;
    ((mock_net_state_t *)u)->bound = 1;
    return 0;
}
static int mn_listen(void *u, int64_t h, int backlog) {
    (void)h; (void)backlog;
    ((mock_net_state_t *)u)->listening = 1;
    return 0;
}
static int64_t mn_accept(void *u, int64_t h, rbt_sockaddr_storage_t *out, rbt_socklen_t *len, bool nb) {
    (void)h; (void)nb;
    if (out != NULL && len != NULL) {
        rbt_sockaddr_in_t sin;
        memset(&sin, 0, sizeof(sin));
        sin.sin_family = RBT_AF_INET;
        sin.sin_port = rbt_htons(4321U);
        sin.sin_addr.s_addr[0] = 127U;
        sin.sin_addr.s_addr[3] = 1U;
        memcpy(out, &sin, sizeof(sin));
        *len = (rbt_socklen_t)sizeof(sin);
    }
    return ++((mock_net_state_t *)u)->next_handle;
}
static int mn_connect(void *u, int64_t h, const rbt_sockaddr_t *a, rbt_socklen_t l, bool nb) {
    (void)h; (void)a; (void)l; (void)nb;
    ((mock_net_state_t *)u)->connected = 1;
    return 0;
}
static int64_t mn_sendto(void *u, int64_t h, const void *buf, size_t len, int flags,
                         const rbt_sockaddr_t *dest, rbt_socklen_t dlen, bool nb) {
    (void)h; (void)flags; (void)dest; (void)dlen; (void)nb;
    mock_net_state_t *s = (mock_net_state_t *)u;
    size_t c = len < sizeof(s->last_tx) ? len : sizeof(s->last_tx);
    memcpy(s->last_tx, buf, c);
    s->last_tx_len = c;
    return (int64_t)len;
}
static int64_t mn_recvfrom(void *u, int64_t h, void *buf, size_t len, int flags,
                           rbt_sockaddr_storage_t *src, rbt_socklen_t *slen, bool nb) {
    (void)h; (void)flags; (void)src; (void)slen; (void)nb;
    mock_net_state_t *s = (mock_net_state_t *)u;
    size_t c = s->last_tx_len < len ? s->last_tx_len : len;
    memcpy(buf, s->last_tx, c);
    return (int64_t)c;
}
static int mn_shutdown(void *u, int64_t h, int how) {
    (void)h;
    ((mock_net_state_t *)u)->shutdown_how = how;
    return 0;
}
static int mn_setsockopt(void *u, int64_t h, int lvl, int opt, const void *v, rbt_socklen_t l) {
    (void)h; (void)lvl; (void)l;
    if (v != NULL && l >= sizeof(int)) {
        memcpy(&((mock_net_state_t *)u)->last_opt, v, sizeof(int));
    }
    (void)opt;
    return 0;
}
static int mn_getsockopt(void *u, int64_t h, int lvl, int opt, void *v, rbt_socklen_t *l) {
    (void)h; (void)lvl; (void)opt;
    if (v != NULL && l != NULL && *l >= sizeof(int)) {
        memcpy(v, &((mock_net_state_t *)u)->last_opt, sizeof(int));
        *l = (rbt_socklen_t)sizeof(int);
    }
    return 0;
}
static int mn_getaddr(void *u, int64_t h, rbt_sockaddr_storage_t *out, rbt_socklen_t *len) {
    (void)u; (void)h;
    if (out != NULL && len != NULL) {
        rbt_sockaddr_in_t sin;
        memset(&sin, 0, sizeof(sin));
        sin.sin_family = RBT_AF_INET;
        sin.sin_port = rbt_htons(8080U);
        sin.sin_addr.s_addr[0] = 127U;
        sin.sin_addr.s_addr[3] = 1U;
        memcpy(out, &sin, sizeof(sin));
        *len = (rbt_socklen_t)sizeof(sin);
    }
    return 0;
}
static int16_t mn_poll(void *u, int64_t h, int16_t req) {
    (void)u; (void)h;
    return (int16_t)(req & (RBT_POLLIN | RBT_POLLOUT));
}
static int mn_close(void *u, int64_t h) { (void)u; (void)h; return 0; }

static void dummy_thread_entry(uint64_t arg0) { (void)arg0; }
static int g_sig_hits;
static void test_sig_handler(int signo) {
    if (signo == RBT_SIGUSR1) {
        g_sig_hits++;
    }
}

static void test_unbound_fail_closed(void) {
    rbt_posix_global_reset();
    rbt_musl_bridge_reset();

    char buf[64];
    struct t_kstat st;
    struct t_kstatfs sfs;
    struct t_ksigaction ksa;
    struct t_kstack kss;
    rbt_timespec_t ts;
    uint64_t mask = 0ULL;
    int fds[2];

    /* Hard -ENOSYS for fork/vfork/clone3/execve/non-thread clone */
    assert(sc(57, 0, 0, 0, 0, 0, 0) == -ENOSYS);            /* fork */
    assert(sc(58, 0, 0, 0, 0, 0, 0) == -ENOSYS);            /* vfork */
    assert(sc(435, 0, 0, 0, 0, 0, 0) == -ENOSYS);           /* clone3 */
    assert(sc(59, 0, 0, 0, 0, 0, 0) == -ENOSYS);            /* execve */
    assert(sc(56, 0x11, 0, 0, 0, 0, 0) == -ENOSYS);         /* clone without CLONE_THREAD */

    /* Capability-gated FS/FD/Dir/IO -> -EACCES when unbound */
    assert(sc(0, 0, (long)buf, 4, 0, 0, 0) == -EACCES);     /* read */
    assert(sc(1, 1, (long)"hi", 2, 0, 0, 0) == -EACCES);    /* write */
    assert(sc(2, (long)"/tmp/x", 0, 0, 0, 0, 0) == -EACCES);/* open */
    assert(sc(257, -100, (long)"/tmp/x", 0, 0, 0, 0) == -EACCES); /* openat */
    assert(sc(3, 3, 0, 0, 0, 0, 0) == -EACCES);             /* close */
    assert(sc(4, (long)"/x", (long)&st, 0, 0, 0, 0) == -EACCES);  /* stat */
    assert(sc(5, 3, (long)&st, 0, 0, 0, 0) == -EACCES);     /* fstat */
    assert(sc(217, 3, (long)buf, 64, 0, 0, 0) == -EACCES);  /* getdents64 */
    assert(sc(79, (long)buf, 64, 0, 0, 0, 0) == -EACCES);   /* getcwd */
    assert(sc(22, (long)fds, 0, 0, 0, 0, 0) == -EACCES);    /* pipe */
    assert(sc(293, (long)fds, 0, 0, 0, 0, 0) == -EACCES);   /* pipe2 */
    assert(sc(291, 0, 0, 0, 0, 0, 0) == -EACCES);           /* epoll_create1 */
    assert(sc(290, 0, 0, 0, 0, 0, 0) == -EACCES);           /* eventfd2 */
    assert(sc(137, (long)"/", (long)&sfs, 0, 0, 0, 0) == -EACCES); /* statfs */

    /* Net -> -EACCES when unbound */
    assert(sc(41, RBT_AF_INET, RBT_SOCK_STREAM, 0, 0, 0, 0) == -EACCES);
    assert(sc(49, 3, 0, 0, 0, 0, 0) == -EACCES);
    assert(sc(42, 3, 0, 0, 0, 0, 0) == -EACCES);
    assert(sc(44, 3, (long)"x", 1, 0, 0, 0) == -EACCES);
    assert(sc(45, 3, (long)buf, 1, 0, 0, 0) == -EACCES);

    /* Signals -> -EACCES when unbound */
    assert(sc(13, RBT_SIGUSR1, (long)&ksa, 0, 8, 0, 0) == -EACCES);
    assert(sc(14, RBT_SIG_BLOCK, (long)&mask, 0, 8, 0, 0) == -EACCES);
    assert(sc(127, (long)&mask, 8, 0, 0, 0, 0) == -EACCES);
    assert(sc(131, (long)&kss, 0, 0, 0, 0, 0) == -EACCES);
    assert(sc(62, 1, RBT_SIGUSR1, 0, 0, 0, 0) == -EACCES);
    assert(sc(200, 1, RBT_SIGUSR1, 0, 0, 0, 0) == -EACCES);
    assert(sc(234, 1, 1, RBT_SIGUSR1, 0, 0, 0) == -EACCES);

    /* Mem/Clock/RNG/Futex/Thread clone -> -EACCES when unbound */
    assert(sc(12, 0, 0, 0, 0, 0, 0) == -EACCES);            /* brk */
    assert(sc(9, 0, 4096, 3, 0x22, -1, 0) == -EACCES);      /* mmap RW */
    assert(sc(9, 0, 4096, 6, 0x22, -1, 0) == -EACCES);      /* mmap WX -> -EACCES */
    assert(sc(9, 0, 4096, 7, 0x22, -1, 0) == -EACCES);      /* mmap RWX -> -EACCES */
    assert(sc(10, 0x1000, 4096, 7, 0, 0, 0) == -EACCES);    /* mprotect RWX -> -EACCES */
    assert(sc(11, 0x1000, 4096, 0, 0, 0, 0) == -EACCES);    /* munmap */
    assert(sc(149, 0x1000, 4096, 0, 0, 0, 0) == -EACCES);   /* mlock */
    assert(sc(150, 0x1000, 4096, 0, 0, 0, 0) == -EACCES);   /* munlock */
    assert(sc(228, 1, (long)&ts, 0, 0, 0, 0) == -EACCES);   /* clock_gettime */
    assert(sc(318, (long)buf, 16, 0, 0, 0, 0) == -EACCES);  /* getrandom */
    assert(sc(202, (long)&mask, 0, 0, 0, 0, 0) == -EACCES); /* futex */
    assert(sc(56, 0x10000, 0x10000, 0, 0, 0, 0) == -EACCES);/* clone CLONE_THREAD */

    /* Process-local early-init queries work without ambient authority */
    struct t_kutsname u;
    assert(sc(63, (long)&u, 0, 0, 0, 0, 0) == 0);
    assert(strcmp(u.sysname, "rbt-os") == 0);
    assert(sc(39, 0, 0, 0, 0, 0, 0) == 1);                  /* getpid */
    assert(sc(186, 0, 0, 0, 0, 0, 0) == 1);                 /* gettid */
    assert(sc(218, 0, 0, 0, 0, 0, 0) == 1);                 /* set_tid_address */
    uint64_t fs_val = 0;
    assert(sc(158, 0x1002, 0x12345678L, 0, 0, 0, 0) == 0);  /* ARCH_SET_FS */
    assert(sc(158, 0x1003, (long)&fs_val, 0, 0, 0, 0) == 0);/* ARCH_GET_FS */
    assert(fs_val == 0x12345678ULL);
}

static void test_bound_fs_io_mux(rbt_posix_ctx_t *posix, mock_pal_state_t *mp) {
    /* Stdio write + ioctl */
    assert(sc(1, 1, (long)"hello", 5, 0, 0, 0) == 5);
    assert(strncmp(mp->stdio_out, "hello", 5) == 0);
    struct t_kwinsize ws;
    assert(sc(16, 1, 0x5413, (long)&ws, 0, 0, 0) == 0);
    assert(ws.ws_col == 80U && ws.ws_row == 24U);
    assert(sc(16, 1, 0x5401, 0, 0, 0, 0) == -ENOTTY);

    /* mkdirat / openat / writev / lseek / readv / pread64 / pwrite64 / stat */
    assert(sc(258, -100, (long)"/tmp/sub", 0755, 0, 0, 0) == 0);
    long fd = sc(257, -100, (long)"/tmp/sub/data.txt", RBT_O_RDWR | RBT_O_CREAT, 0644, 0, 0);
    assert(fd >= 3);

    char p1[] = "abc";
    char p2[] = "defgh";
    struct t_kiovec iov_w[2] = { { p1, 3U }, { p2, 5U } };
    assert(sc(20, fd, (long)iov_w, 2, 0, 0, 0) == 8);       /* writev */
    assert(sc(8, fd, 0, RBT_SEEK_SET, 0, 0, 0) == 0);       /* lseek */

    char r1[4] = {0}, r2[6] = {0};
    struct t_kiovec iov_r[2] = { { r1, 3U }, { r2, 5U } };
    assert(sc(19, fd, (long)iov_r, 2, 0, 0, 0) == 8);       /* readv */
    assert(strcmp(r1, "abc") == 0 && strcmp(r2, "defgh") == 0);

    assert(sc(18, fd, (long)"XY", 2, 2, 0, 0) == 2);        /* pwrite64 */
    char pr[4] = {0};
    assert(sc(17, fd, (long)pr, 3, 1, 0, 0) == 3);          /* pread64 */
    assert(strcmp(pr, "bXY") == 0);

    struct t_kstat kst;
    assert(sc(5, fd, (long)&kst, 0, 0, 0, 0) == 0);         /* fstat */
    assert(kst.st_size == 8);
    assert(sc(262, -100, (long)"/tmp/sub/data.txt", (long)&kst, 0, 0, 0) == 0);
    assert(kst.st_size == 8);
    assert(sc(262, fd, (long)"", (long)&kst, 0x1000, 0, 0) == 0); /* AT_EMPTY_PATH */
    assert(kst.st_size == 8);
    assert(sc(77, fd, 4, 0, 0, 0, 0) == 0);                 /* ftruncate */
    assert(sc(5, fd, (long)&kst, 0, 0, 0, 0) == 0);
    assert(kst.st_size == 4);
    assert(sc(74, fd, 0, 0, 0, 0, 0) == 0);                 /* fsync */
    assert(sc(75, fd, 0, 0, 0, 0, 0) == 0);                 /* fdatasync */
    assert(sc(91, fd, 0600, 0, 0, 0, 0) == 0);              /* fchmod */
    assert(sc(93, fd, 1000, 1000, 0, 0, 0) == 0);           /* fchown */
    assert(sc(93, 999, 1000, 1000, 0, 0, 0) == -EBADF);     /* fchown bad fd */
    assert(sc(92, (long)"/tmp/sub/data.txt", 1000, 1000, 0, 0, 0) == 0); /* chown */
    assert(sc(92, (long)"/tmp/sub/missing", 1000, 1000, 0, 0, 0) == -ENOENT);
    assert(sc(260, -100, (long)"/tmp/sub/data.txt", 1000, 1000, 0, 0) == 0); /* fchownat */
    assert(sc(260, -100, (long)"/tmp/sub/missing", 1000, 1000, 0, 0) == -ENOENT);
    assert(sc(21, (long)"/tmp/sub/data.txt", 2, 0, 0, 0, 0) == 0); /* access W_OK */
    assert(sc(332, -100, (long)"/tmp/sub/data.txt", 0, 0, 0, 0) == -ENOSYS); /* statx */
    assert(sc(89, (long)"/tmp/sub/data.txt", (long)pr, 4, 0, 0, 0) == -EINVAL); /* readlink */
    assert(sc(88, (long)"a", (long)"b", 0, 0, 0, 0) == -ENOSYS); /* symlink */
    assert(sc(86, (long)"a", (long)"b", 0, 0, 0, 0) == -ENOSYS); /* link */

    /* statfs / fstatfs */
    struct t_kstatfs sfs;
    assert(sc(138, fd, (long)&sfs, 0, 0, 0, 0) == 0);
    assert(sfs.f_bsize == 4096ULL);

    /* dup / dup2 / dup3 / fcntl */
    long fd2 = sc(32, fd, 0, 0, 0, 0, 0);
    assert(fd2 >= 3);
    long fd3 = 20;
    assert(sc(292, fd2, fd3, RBT_O_CLOEXEC, 0, 0, 0) == fd3);
    assert((sc(72, fd3, RBT_F_GETFD, 0, 0, 0, 0) & RBT_FD_CLOEXEC) != 0);
    assert(sc(3, fd3, 0, 0, 0, 0, 0) == 0);
    assert(sc(3, fd2, 0, 0, 0, 0, 0) == 0);
    assert(sc(3, fd, 0, 0, 0, 0, 0) == 0);

    /* getdents64 + fchdir + getcwd + umask + renameat2 + unlinkat */
    long dfd = sc(257, -100, (long)"/tmp/sub", RBT_O_RDONLY | RBT_O_DIRECTORY, 0, 0, 0);
    assert(dfd >= 3);
    unsigned char dbuf[256];
    long dbytes = sc(217, dfd, (long)dbuf, sizeof(dbuf), 0, 0, 0);
    assert(dbytes > (long)sizeof(struct t_kdirent64_hdr));
    struct t_kdirent64_hdr dhdr;
    memcpy(&dhdr, dbuf, sizeof(dhdr));
    assert(strcmp((char *)(dbuf + sizeof(dhdr)), "data.txt") == 0);
    assert(sc(217, dfd, (long)dbuf, sizeof(dbuf), 0, 0, 0) == 0); /* EOF */
    assert(sc(8, dfd, 0, RBT_SEEK_SET, 0, 0, 0) == 0);
    assert(sc(217, dfd, (long)dbuf, sizeof(dbuf), 0, 0, 0) > 0);
    assert(sc(81, dfd, 0, 0, 0, 0, 0) == 0);                /* fchdir */
    char cwd[128];
    assert(sc(79, (long)cwd, sizeof(cwd), 0, 0, 0, 0) > 0);
    assert(strcmp(cwd, "/tmp/sub") == 0);
    assert(sc(3, dfd, 0, 0, 0, 0, 0) == 0);
    assert(sc(95, 0077, 0, 0, 0, 0, 0) == 022);             /* umask */
    assert(sc(316, -100, (long)"/tmp/sub/data.txt", -100, (long)"/tmp/sub/data2.txt", 0, 0) == 0);
    assert(sc(263, -100, (long)"/tmp/sub/data2.txt", 0, 0, 0, 0) == 0);
    assert(sc(80, (long)"/tmp", 0, 0, 0, 0, 0) == 0);
    assert(sc(263, -100, (long)"/tmp/sub", 0x200, 0, 0, 0) == 0); /* AT_REMOVEDIR */

    /* pipe2 + poll + ppoll + select + epoll + eventfd2 */
    int pfds[2] = { -1, -1 };
    assert(sc(293, (long)pfds, RBT_O_NONBLOCK | RBT_O_CLOEXEC, 0, 0, 0, 0) == 0);
    assert(sc(1, pfds[1], (long)"ping", 4, 0, 0, 0) == 4);
    rbt_pollfd_t pfd = { pfds[0], RBT_POLLIN, 0 };
    assert(sc(7, (long)&pfd, 1, 0, 0, 0, 0) == 1);
    assert((pfd.revents & RBT_POLLIN) != 0);
    rbt_timespec_t ptmo = { 0, 0 };
    pfd.revents = 0;
    assert(sc(271, (long)&pfd, 1, (long)&ptmo, 0, 8, 0) == 1);
    uint64_t rfds[4] = {0};
    rfds[0] = 1ULL << (unsigned)pfds[0];
    struct t_ktimeval stv = { 0, 0 };
    assert(sc(23, pfds[0] + 1, (long)rfds, 0, 0, (long)&stv, 0) == 1);
    assert((rfds[0] & (1ULL << (unsigned)pfds[0])) != 0ULL);

    long epfd = sc(291, RBT_EPOLL_CLOEXEC, 0, 0, 0, 0, 0);
    assert(epfd >= 3);
    struct t_kepoll_event kev = { RBT_EPOLLIN, 0xCAFEBABEULL };
    assert(sc(233, epfd, RBT_EPOLL_CTL_ADD, pfds[0], (long)&kev, 0, 0) == 0);
    struct t_kepoll_event out_ev[4];
    assert(sc(232, epfd, (long)out_ev, 4, 0, 0, 0) == 1);
    assert(out_ev[0].data == 0xCAFEBABEULL);
    assert((out_ev[0].events & RBT_EPOLLIN) != 0U);
    assert(sc(3, epfd, 0, 0, 0, 0, 0) == 0);
    assert(sc(3, pfds[0], 0, 0, 0, 0, 0) == 0);
    assert(sc(3, pfds[1], 0, 0, 0, 0, 0) == 0);

    long efd = sc(290, 5, RBT_EFD_NONBLOCK, 0, 0, 0, 0);
    assert(efd >= 3);
    uint64_t eval = 0;
    assert(sc(0, efd, (long)&eval, 8, 0, 0, 0) == 8);
    assert(eval == 5ULL);
    assert(sc(3, efd, 0, 0, 0, 0, 0) == 0);
    (void)posix;
}

static void test_bound_mem_time_sig_net(mock_pal_state_t *mp, mock_net_state_t *mn) {
    /* Strict W^X even when bound */
    assert(sc(9, 0, 4096, 6, 0x22, -1, 0) == -EACCES);      /* PROT_WRITE|PROT_EXEC */
    assert(sc(9, 0, 4096, 7, 0x22, -1, 0) == -EACCES);      /* PROT_READ|WRITE|EXEC */
    long p = sc(9, 0, 8192, 3, 0x22, -1, 0);                /* PROT_READ|PROT_WRITE anon */
    assert(p > 0);
    assert(sc(10, p, 4096, 7, 0, 0, 0) == -EACCES);         /* mprotect RWX rejected */
    assert(sc(10, p, 4096, 5, 0, 0, 0) == 0);               /* mprotect RX ok */
    assert(sc(28, p, 4096, 4, 0, 0, 0) == 0);               /* madvise DONTNEED ok */
    assert(sc(149, 0, 4096, 0, 0, 0, 0) == -EINVAL);        /* mlock NULL -> -EINVAL */
    assert(sc(149, p, 4096, 0, 0, 0, 0) == 0);              /* mlock non-swapping ok */
    assert(sc(150, 0, 4096, 0, 0, 0, 0) == -EINVAL);        /* munlock NULL -> -EINVAL */
    assert(sc(150, p, 4096, 0, 0, 0, 0) == 0);              /* munlock non-swapping ok */
    assert(sc(25, p, 4096, 8192, 0, 0, 0) == -ENOSYS);      /* mremap fallback */
    assert(sc(11, p, 8192, 0, 0, 0, 0) == 0);               /* munmap ok */
    assert(mp->alloc_calls >= 1 && mp->protect_calls == 1 && mp->free_calls == 1);

    /* Non-MAP_FIXED advisory hint is ignored; MAP_FIXED decommit/recommit uses protect_pages. */
    long p_hint = sc(9, 0x12345000L, 4096, 3, 0x22, -1, 0);
    assert(p_hint > 0 && mp->last_alloc_hint == 0ULL);
    memset((void *)(uintptr_t)p_hint, 0x5A, 4096U);
    int allocs_before = mp->alloc_calls;
    int prots_before = mp->protect_calls;
    assert(sc(9, p_hint, 4096, 0, 0x32, -1, 0) == p_hint);  /* PROT_NONE|MAP_FIXED|ANON */
    assert(mp->alloc_calls == allocs_before && mp->protect_calls == prots_before + 1);
    assert(sc(9, p_hint, 4096, 3, 0x32, -1, 0) == p_hint);  /* RW|MAP_FIXED|ANON zero-fills */
    assert(mp->alloc_calls == allocs_before && mp->protect_calls == prots_before + 2);
    assert(((unsigned char *)(uintptr_t)p_hint)[0] == 0U &&
           ((unsigned char *)(uintptr_t)p_hint)[4095] == 0U);
    assert(sc(9, p_hint + 16, 4096, 0, 0x32, -1, 0) == -EINVAL); /* unaligned MAP_FIXED */

    /* brk */
    long b0 = sc(12, 0, 0, 0, 0, 0, 0);
    assert(b0 == 0);
    long b1 = sc(12, 1, 0, 0, 0, 0, 0);
    assert(b1 > 0);
    long b2 = sc(12, b1 + 4096, 0, 0, 0, 0, 0);
    assert(b2 == b1 + 4096);

    /* clock / gettimeofday / nanosleep / getrandom */
    rbt_timespec_t ts = {0, 0};
    assert(sc(228, 1, (long)&ts, 0, 0, 0, 0) == 0);
    assert(ts.tv_sec == 12 && ts.tv_nsec == 345000000L);
    assert(sc(229, 1, (long)&ts, 0, 0, 0, 0) == 0);
    struct t_ktimeval tv = {0, 0};
    assert(sc(96, (long)&tv, 0, 0, 0, 0, 0) == 0);
    assert(tv.tv_sec == 12 && tv.tv_usec == 345000L);
    rbt_timespec_t req = {0, 5000000L}, rem = {9, 9};
    assert(sc(35, (long)&req, (long)&rem, 0, 0, 0, 0) == 0);
    assert(mp->sleep_total_ns == 5000000ULL && rem.tv_sec == 0 && rem.tv_nsec == 0);
    unsigned char rnd[16] = {0};
    assert(sc(318, (long)rnd, sizeof(rnd), 0, 0, 0, 0) == 16);
    assert(rnd[0] == 0xA5U && rnd[1] == 0xA4U);

    /* futex + clone(CLONE_THREAD) */
    uint32_t fword = 0U;
    assert(sc(202, (long)&fword, 128, 0, 0, 0, 0) == 0);
    assert(sc(202, (long)&fword, 129, 2, 0, 0, 0) == 2);
    assert(sc(202, (long)&fword, 131, 0, 1, 0, 0) == 1);      /* FUTEX_REQUEUE|PRIVATE */
    fword = 7U;
    assert(sc(202, (long)&fword, 132, 1, 2, 0, 9) == -EAGAIN);/* FUTEX_CMP_REQUEUE mismatch */
    assert(sc(202, (long)&fword, 132, 1, 2, 0, 7) == 3);      /* FUTEX_CMP_REQUEUE match */
    assert(mp->futex_waits == 1 && mp->futex_wakes == 3);
    uintptr_t fn_addr = 0;
    void (*fn)(uint64_t) = dummy_thread_entry;
    memcpy(&fn_addr, &fn, sizeof(fn_addr));
    int ptid_val = -1;
    assert(sc(56, 0x10000 | 0x100000, 0x20000, (long)&ptid_val, 0xBEEF, (long)fn_addr, 0) == 42);
    assert(mp->spawn_calls == 1 && mp->last_arg0 == 0xBEEFULL && ptid_val == 42);

    /* Signals */
    g_sig_hits = 0;
    struct t_ksigaction act, old;
    memset(&act, 0, sizeof(act));
    rbt_posix_sighandler_t h = test_sig_handler;
    memcpy(&act.handler, &h, sizeof(act.handler));
    assert(sc(13, RBT_SIGUSR1, (long)&act, (long)&old, 8, 0, 0) == 0);
    assert(mp->sig_reg_calls == 1);
    /* RT signal (musl SIGRTMIN = 35) succeeds in user space without PAL reg. */
    assert(sc(13, 35, (long)&act, 0, 8, 0, 0) == 0);
    assert(mp->sig_reg_calls == 1);
    assert(sc(62, 1, RBT_SIGUSR1, 0, 0, 0, 0) == 0);
    assert(g_sig_hits == 1);
    uint64_t block_m = 1ULL << (unsigned)(RBT_SIGUSR1 - 1);
    assert(sc(14, RBT_SIG_BLOCK, (long)&block_m, 0, 8, 0, 0) == 0);
    assert(sc(62, 1, RBT_SIGUSR1, 0, 0, 0, 0) == 0);
    assert(g_sig_hits == 1); /* blocked -> pending */
    uint64_t pend = 0;
    assert(sc(127, (long)&pend, 8, 0, 0, 0, 0) == 0);
    assert((pend & block_m) != 0ULL);
    assert(sc(200, 7, RBT_SIGUSR2, 0, 0, 0, 0) == 0);
    assert(sc(234, 1, 8, RBT_SIGALRM, 0, 0, 0) == 0);
    assert(mp->thread_sig_calls == 2 && mp->last_thread_tid == 8);
    static unsigned char alt[RBT_SIGSTKSZ];
    struct t_kstack ss = { alt, 0, 0, sizeof(alt) };
    assert(sc(131, (long)&ss, 0, 0, 0, 0, 0) == 0);
    rbt_ucontext_t uctx;
    memset(&uctx, 0, sizeof(uctx));
    assert(sc(15, (long)&uctx, 0, 0, 0, 0, 0) == 0);
    assert(mp->sigreturn_calls == 1);

    /* Sockets / Net */
    long sfd = sc(41, RBT_AF_INET, RBT_SOCK_STREAM | RBT_SOCK_CLOEXEC, RBT_IPPROTO_TCP, 0, 0, 0);
    assert(sfd >= 3);
    assert(sc(53, RBT_AF_INET, RBT_SOCK_STREAM, 0, 0, 0, 0) == -ENOSYS);
    rbt_sockaddr_in_t sin;
    memset(&sin, 0, sizeof(sin));
    sin.sin_family = RBT_AF_INET;
    sin.sin_port = rbt_htons(8080U);
    sin.sin_addr.s_addr[0] = 127U;
    sin.sin_addr.s_addr[3] = 1U;
    assert(sc(49, sfd, (long)&sin, (long)sizeof(sin), 0, 0, 0) == 0);
    assert(sc(50, sfd, 16, 0, 0, 0, 0) == 0);
    rbt_socklen_t slen = (rbt_socklen_t)sizeof(sin);
    long afd = sc(288, sfd, (long)&sin, (long)&slen, RBT_SOCK_NONBLOCK, 0, 0);
    assert(afd >= 3);
    assert(sc(42, afd, (long)&sin, (long)sizeof(sin), 0, 0, 0) == 0);
    int opt = 1;
    assert(sc(54, afd, RBT_SOL_SOCKET, RBT_SO_REUSEADDR, (long)&opt, (long)sizeof(opt), 0) == 0);
    int got_opt = 0;
    rbt_socklen_t olen = (rbt_socklen_t)sizeof(got_opt);
    assert(sc(55, afd, RBT_SOL_SOCKET, RBT_SO_REUSEADDR, (long)&got_opt, (long)&olen, 0) == 0);
    assert(got_opt == 1);
    assert(sc(51, afd, (long)&sin, (long)&slen, 0, 0, 0) == 0);
    assert(sc(52, afd, (long)&sin, (long)&slen, 0, 0, 0) == 0);
    assert(sc(44, afd, (long)"msg1", 4, 0, 0, 0) == 4);
    char rbuf[16] = {0};
    assert(sc(45, afd, (long)rbuf, sizeof(rbuf), 0, 0, 0) == 4);
    assert(strcmp(rbuf, "msg1") == 0);
    char mp1[] = "hi";
    char mp2[] = "!";
    struct t_kiovec miov[2] = { { mp1, 2U }, { mp2, 1U } };
    struct t_kmsghdr mh;
    memset(&mh, 0, sizeof(mh));
    mh.msg_iov = miov;
    mh.msg_iovlen = 2U;
    assert(sc(46, afd, (long)&mh, 0, 0, 0, 0) == 3);
    memset(rbuf, 0, sizeof(rbuf));
    struct t_kiovec riov = { rbuf, sizeof(rbuf) };
    mh.msg_iov = &riov;
    mh.msg_iovlen = 1U;
    assert(sc(47, afd, (long)&mh, 0, 0, 0, 0) == 1);
    assert(sc(48, afd, RBT_SHUT_RDWR, 0, 0, 0, 0) == 0);
    assert(mn->bound && mn->listening && mn->connected && mn->shutdown_how == RBT_SHUT_RDWR);
    assert(sc(3, afd, 0, 0, 0, 0, 0) == 0);
    assert(sc(3, sfd, 0, 0, 0, 0, 0) == 0);

    /* Misc identity / prctl / rlimit / exit_group (mock records only) */
    assert(sc(157, 15, (long)"py-user process", 0, 0, 0, 0) == 0);
    char comm[16] = {0};
    assert(sc(157, 16, (long)comm, 0, 0, 0, 0) == 0);
    assert(strcmp(comm, "py-user process") == 0);
    assert(sc(231, 0, 0, 0, 0, 0, 0) == 0);
}

int main(void) {
    test_unbound_fail_closed();

    static mock_pal_state_t mp;
    memset(&mp, 0, sizeof(mp));
    mp.now_ns = 12345000000ULL;

    rbt_pal_backend_t pal;
    memset(&pal, 0, sizeof(pal));
    pal.user = &mp;
    pal.get_errno = mp_errno;
    pal.clock_now_ns = mp_clock;
    pal.get_random = mp_rand;
    pal.futex_wait = mp_futex_wait;
    pal.futex_wake = mp_futex_wake;
    pal.spawn_thread = mp_spawn;

    rbt_musl_mem_ops_t mem;
    mem.user = &mp;
    mem.alloc_pages = mp_alloc;
    mem.free_pages = mp_free;
    mem.protect_pages = mp_protect;

    rbt_stdio_ops_t stdio_ops = { NULL, mp_stdio_write, mp_stdio_poll, NULL };
    rbt_posix_cfg_t pcfg;
    memset(&pcfg, 0, sizeof(pcfg));
    pcfg.stdio_ops = &stdio_ops;
    pcfg.stdio_user = &mp;
    pcfg.clock_now_ns = mp_clock;
    pcfg.clock_user = &mp;
    pcfg.sleep_ns = mp_sleep;
    pcfg.sleep_user = &mp;

    rbt_posix_ctx_t posix;
    assert(rbt_posix_init(&posix, &pcfg) == 0);
    assert(rbt_posix_attach_stdio(&posix, 0, RBT_O_RDONLY) == 0);
    assert(rbt_posix_attach_stdio(&posix, 1, RBT_O_WRONLY) == 1);
    assert(rbt_posix_attach_stdio(&posix, 2, RBT_O_WRONLY) == 2);
    assert(rbt_vfs_mount_tmpfs(&posix, "/tmp", 64U * 1024U) == 0);

    mock_net_state_t mn;
    memset(&mn, 0, sizeof(mn));
    rbt_net_cap_ops_t nops;
    memset(&nops, 0, sizeof(nops));
    nops.socket = mn_socket;
    nops.bind = mn_bind;
    nops.listen = mn_listen;
    nops.accept = mn_accept;
    nops.connect = mn_connect;
    nops.sendto = mn_sendto;
    nops.recvfrom = mn_recvfrom;
    nops.shutdown = mn_shutdown;
    nops.setsockopt = mn_setsockopt;
    nops.getsockopt = mn_getsockopt;
    nops.getsockname = mn_getaddr;
    nops.getpeername = mn_getaddr;
    nops.poll_revents = mn_poll;
    nops.close = mn_close;

    rbt_posix_net_ctx_t net;
    assert(rbt_posix_net_init(&net, &posix, &nops, &mn) == 0);

    rbt_sig_pal_ops_t sops = { &mp, mp_sig_reg, mp_sigreturn, mp_thread_sig, mp_errno };
    rbt_posix_sig_cfg_t scfg;
    memset(&scfg, 0, sizeof(scfg));
    scfg.pal = &sops;
    scfg.self_tid = 1;
    rbt_posix_sig_ctx_t sig;
    assert(rbt_posix_sig_init(&sig, &scfg) == 0);

    rbt_musl_bridge_cfg_t bcfg;
    memset(&bcfg, 0, sizeof(bcfg));
    bcfg.posix = &posix;
    bcfg.net = &net;
    bcfg.sig = &sig;
    bcfg.pal = &pal;
    bcfg.mem = &mem;
    bcfg.pid = 1;
    bcfg.tid = 1;
    bcfg.uid = 1000U;
    bcfg.gid = 1000U;
    bcfg.umask = 022U;
    rbt_musl_bridge_init(&bcfg);

    test_bound_fs_io_mux(&posix, &mp);
    test_bound_mem_time_sig_net(&mp, &mn);

    rbt_musl_bridge_reset();
    rbt_posix_global_reset();
    rbt_posix_net_destroy(&net);
    rbt_posix_destroy(&posix);

    printf("test_musl_bridge: ALL PASSED\n");
    return 0;
}
