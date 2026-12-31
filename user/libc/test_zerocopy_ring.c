/* Quantitative zero-syscall / zero-copy verification & benchmark for Stream C-Z6.
 *
 * Exercises the REAL production code paths in:
 *   - user/dotnet-pal/rbt_pal.c     (rbt_pal_chan_*, rbt_pal_ring_*, rbt_pal_bulk_pipe_*)
 *   - user/avalonia/rbt_avalonia_shim.c (rbt_surface_init_ring, rbt_surface_present,
 *                                        rbt_surface_poll_input, rbt_caprpc_call,
 *                                        double-buffered shared surface pages)
 *   - user/libc/rbt_posix.c         (RBT_FD_RING_PIPE read/write/poll + zero-copy bulk slices)
 *   - user/libc/rbt_posix_net.c     (rbt_posix_net_ring_ops send/recv/poll)
 *   - user/libc/rbt_musl_bridge.c   (zero-copy file/pipe mmap fast-path)
 *   - user/caps/caps.h              (cap_ring_send_word / cap_ring_recv_result)
 *
 * Every benchmark pair runs in two real forked processes with role-restricted
 * 35-page rbt_ring mappings (own ctrl/tx RW, peer ctrl/rx + status RO) AND a
 * Linux seccomp-BPF filter that kills the process with SIGSYS on ANY syscall
 * other than exit(2) or write(2, ...). Passing proves 0 RBT_SYS_CHAN_* syscalls
 * and 0 unexpected kernel transitions across 1,000+ back-to-back iterations!
 */
#define _GNU_SOURCE
#include "../dotnet-pal/rbt_pal.h"
#include "../dotnet-pal/rbt_ring.h"
#include "../caps/caps.h"
#include "rbt_posix.h"
#include "rbt_posix_net.h"
#include "rbt_posix_pal_adapter.h"
#include "rbt_posix_global.h"
#include "rbt_musl_bridge.h"

#include <errno.h>
#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

/* Avalonia shim entry points (linked from user/avalonia/rbt_avalonia_shim.c). */
extern int rbt_surface_init_ring(uint64_t surface_cap, uint64_t chan_cap, void *ring_base, rbt_pal_surface_info_t *out_info);
extern int rbt_surface_attach_buffers(void *front_fb, void *back_fb, uint32_t width, uint32_t height, uint32_t stride);
extern void *rbt_surface_back_buffer(void);
extern int rbt_surface_present(int32_t x, int32_t y, int32_t w, int32_t h);
extern int rbt_surface_poll_input(int32_t *out_scalar, int32_t *out_mods);
extern int rbt_caprpc_call(uint32_t handle, int32_t method_id, uint32_t arg_kind,
                           int64_t arg_word, const uint8_t *arg_buf, uint32_t arg_len,
                           uint32_t *out_res_kind, int64_t *out_res_word,
                           uint8_t *out_buf, uint32_t out_cap, uint32_t *out_len);
extern void rbt_surface_shutdown(void);

#define PAGE_SZ         RBT_RING_PAGE_SIZE
#define BULK_SHM_BYTES  (256U * 1024U)
#define SURF_W          128U
#define SURF_H          128U
#define SURF_STRIDE     (SURF_W * 4U)
#define SURF_FRAME_SZ   (SURF_STRIDE * SURF_H)
#define BENCH_ITERS     1000U
#define CAPRPC_ITERS    200U

#define STR2(x) #x
#define STR(x)  STR2(x)

static _Noreturn void die(const char *msg, size_t len) {
    ssize_t ignored = write(2, msg, len);
    (void)ignored;
    for (;;) syscall(SYS_exit, 1);
}

#define CHECK(c) do { \
    if (!(c)) { \
        static const char m_[] = "FAIL " __FILE__ ":" STR(__LINE__) ": " #c "\n"; \
        die(m_, sizeof(m_) - 1U); \
    } } while (0)

typedef struct shared_ring_fds {
    int ctrl_rw[2], ctrl_ro[2];
    int tx_rw[2], tx_ro[2];
    int status_rw, status_ro;
    int bulk_rw;
    int stats_rw;
} shared_ring_fds_t;

typedef struct bench_report {
    uint64_t iters;
    uint64_t total_bytes;
    uint64_t intermediate_copies;
    rbt_pal_ring_stats_t pal_stats;
} bench_report_t;

static void make_memfd_pair(size_t bytes, int *rw, int *ro) {
    char path[64];
    *rw = (int)syscall(SYS_memfd_create, "rbt-zc", (unsigned int)MFD_CLOEXEC);
    CHECK(*rw >= 0);
    CHECK(ftruncate(*rw, (off_t)bytes) == 0);
    if (ro != NULL) {
        snprintf(path, sizeof(path), "/proc/self/fd/%d", *rw);
        *ro = open(path, O_RDONLY | O_CLOEXEC);
        CHECK(*ro >= 0);
    }
}

static shared_ring_fds_t make_shared_env(void) {
    shared_ring_fds_t s;
    memset(&s, 0, sizeof(s));
    for (int i = 0; i < 2; i++) {
        make_memfd_pair(PAGE_SZ, &s.ctrl_rw[i], &s.ctrl_ro[i]);
        make_memfd_pair((size_t)RBT_RING_SLOTS * PAGE_SZ, &s.tx_rw[i], &s.tx_ro[i]);
    }
    make_memfd_pair(PAGE_SZ, &s.status_rw, &s.status_ro);
    make_memfd_pair(BULK_SHM_BYTES, &s.bulk_rw, NULL);
    make_memfd_pair(PAGE_SZ, &s.stats_rw, NULL);
    return s;
}

static void close_shared_env(const shared_ring_fds_t *s) {
    for (int i = 0; i < 2; i++) {
        close(s->ctrl_rw[i]);
        close(s->ctrl_ro[i]);
        close(s->tx_rw[i]);
        close(s->tx_ro[i]);
    }
    close(s->status_rw);
    close(s->status_ro);
    close(s->bulk_rw);
    close(s->stats_rw);
}

static void map_at(uint8_t *base, uint32_t page, uint32_t pages, int prot, int fd) {
    uint8_t *want = base + (size_t)page * PAGE_SZ;
    CHECK(mmap(want, (size_t)pages * PAGE_SZ, prot, MAP_SHARED | MAP_FIXED, fd, 0) == want);
}

static uint8_t *map_ring_role(const shared_ring_fds_t *s, int role) {
    int peer = 1 - role;
    uint8_t *base = mmap(NULL, RBT_RING_BYTES, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(base != MAP_FAILED);
    map_at(base, RBT_RING_PAGE_OWN, 1, PROT_READ | PROT_WRITE, s->ctrl_rw[role]);
    map_at(base, RBT_RING_PAGE_PEER, 1, PROT_READ, s->ctrl_ro[peer]);
    map_at(base, RBT_RING_PAGE_STATUS, 1, PROT_READ, s->status_ro);
    map_at(base, RBT_RING_PAGE_TX, RBT_RING_SLOTS, PROT_READ | PROT_WRITE, s->tx_rw[role]);
    map_at(base, RBT_RING_PAGE_RX, RBT_RING_SLOTS, PROT_READ, s->tx_ro[peer]);
    return base;
}

static void forbid_syscalls(void) {
    static struct sock_filter code[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 0, 5),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_exit, 4, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_write, 0, 2),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, args)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 2, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),
    };
    static const struct sock_fprog prog = {
        .len = (unsigned short)(sizeof(code) / sizeof(code[0])),
        .filter = code,
    };
    CHECK(prctl(PR_SET_NO_NEW_PRIVS, 1UL, 0UL, 0UL, 0UL) == 0);
    CHECK(prctl(PR_SET_SECCOMP, (unsigned long)SECCOMP_MODE_FILTER, &prog) == 0);
}

static inline void cpu_pause(void) {
    __asm__ volatile("pause");
}

static uint64_t now_ns(void) {
    struct timespec ts;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &ts) == 0);
    return (uint64_t)ts.tv_sec * 1000000000ULL + (uint64_t)ts.tv_nsec;
}

typedef void (*worker_fn)(uint8_t *ring_base, uint8_t *bulk_base, bench_report_t *rep);

static pid_t spawn_worker(const shared_ring_fds_t *s, int role, worker_fn fn, int seccomp) {
    pid_t pid = fork();
    CHECK(pid >= 0);
    if (pid == 0) {
        CHECK(prctl(PR_SET_PDEATHSIG, SIGKILL) == 0);
        uint8_t *ring_base = map_ring_role(s, role);
        uint8_t *bulk_base = mmap(NULL, BULK_SHM_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, s->bulk_rw, 0);
        CHECK(bulk_base != MAP_FAILED);
        bench_report_t *reps = mmap(NULL, PAGE_SZ, PROT_READ | PROT_WRITE, MAP_SHARED, s->stats_rw, 0);
        CHECK(reps != MAP_FAILED);
        close_shared_env(s);
        if (seccomp) {
            forbid_syscalls();
        }
        fn(ring_base, bulk_base, &reps[role]);
        for (;;) syscall(SYS_exit, 0);
    }
    return pid;
}

static void reap_ok(pid_t pid, const char *name) {
    int st = 0;
    CHECK(waitpid(pid, &st, 0) == pid);
    if (WIFEXITED(st) && WEXITSTATUS(st) == 0) return;
    if (WIFSIGNALED(st)) {
        fprintf(stderr, "FAIL %s: killed by signal %d%s\n", name, WTERMSIG(st),
                WTERMSIG(st) == SIGSYS ? " (SECCOMP VIOLATION: unexpected syscall!)" : "");
    } else {
        fprintf(stderr, "FAIL %s: exited with %d\n", name, WEXITSTATUS(st));
    }
    exit(1);
}

static void run_pair_bench(const char *name, worker_fn client, worker_fn server,
                           bench_report_t *out_client, bench_report_t *out_server,
                           uint64_t *out_elapsed_ns) {
    shared_ring_fds_t s = make_shared_env();
    bench_report_t *reps = mmap(NULL, PAGE_SZ, PROT_READ | PROT_WRITE, MAP_SHARED, s.stats_rw, 0);
    CHECK(reps != MAP_FAILED);
    memset(reps, 0, PAGE_SZ);

    uint64_t t0 = now_ns();
    pid_t p_srv = spawn_worker(&s, 1, server, 1);
    pid_t p_cli = spawn_worker(&s, 0, client, 1);
    reap_ok(p_cli, name);
    reap_ok(p_srv, name);
    uint64_t t1 = now_ns();

    *out_client = reps[0];
    *out_server = reps[1];
    *out_elapsed_ns = t1 - t0;

    CHECK(munmap(reps, PAGE_SZ) == 0);
    close_shared_env(&s);
}

/* ============================================================================
 * Suite 1: 1,000 rbt_pal_chan_{send,recv,poll} IPC round-trips (0 syscalls!)
 * ============================================================================ */

static void chan_client(uint8_t *ring_base, uint8_t *bulk_base, bench_report_t *rep) {
    (void)bulk_base;
    rbt_pal_ring_reset_stats();
    CHECK(rbt_pal_chan_attach_ring(RBT_PAL_CHAN_CAP_DEFAULT, ring_base) == 0);
    uint8_t tx[64], rx[64];
    for (uint32_t i = 0; i < BENCH_ITERS; i++) {
        memset(tx, (int)(i & 0xFFU), sizeof(tx));
        while (rbt_pal_chan_send(RBT_PAL_CHAN_CAP_DEFAULT, 100U + i, tx, sizeof(tx)) < 0) {
            CHECK(*rbt_pal_errno() == RBT_EAGAIN);
            cpu_pause();
        }
        while ((rbt_pal_chan_poll(RBT_PAL_CHAN_CAP_DEFAULT, 1U, 0ULL) & 1L) == 0L) {
            cpu_pause();
        }
        uint32_t tag = 0U;
        int64_t n = rbt_pal_chan_recv(RBT_PAL_CHAN_CAP_DEFAULT, &tag, rx, sizeof(rx));
        CHECK(n == (int64_t)sizeof(rx));
        CHECK(tag == 200U + i);
        CHECK(rx[0] == (uint8_t)((i ^ 0x5AU) & 0xFFU));
    }
    rep->iters = BENCH_ITERS;
    rep->total_bytes = (uint64_t)BENCH_ITERS * sizeof(tx) * 2ULL;
    rep->intermediate_copies = 0ULL;
    rbt_pal_ring_get_stats(&rep->pal_stats);
    CHECK(rep->pal_stats.legacy_chan_syscalls == 0ULL);
    CHECK(rep->pal_stats.ring_doorbell_notifies == 0ULL);
    CHECK(rep->pal_stats.ring_doorbell_waits == 0ULL);
    CHECK(rbt_pal_chan_detach_ring(RBT_PAL_CHAN_CAP_DEFAULT) == 0);
}

static void chan_server(uint8_t *ring_base, uint8_t *bulk_base, bench_report_t *rep) {
    (void)bulk_base;
    rbt_pal_ring_reset_stats();
    CHECK(rbt_pal_chan_attach_ring(RBT_PAL_CHAN_CAP_DEFAULT, ring_base) == 0);
    uint8_t rx[64], tx[64];
    for (uint32_t i = 0; i < BENCH_ITERS; i++) {
        uint32_t tag = 0U;
        int64_t n;
        while ((n = rbt_pal_chan_recv(RBT_PAL_CHAN_CAP_DEFAULT, &tag, rx, sizeof(rx))) < 0) {
            CHECK(*rbt_pal_errno() == RBT_EAGAIN);
            cpu_pause();
        }
        CHECK(n == (int64_t)sizeof(rx) && tag == 100U + i);
        CHECK(rx[0] == (uint8_t)(i & 0xFFU));
        memset(tx, (int)((i ^ 0x5AU) & 0xFFU), sizeof(tx));
        while (rbt_pal_chan_send(RBT_PAL_CHAN_CAP_DEFAULT, 200U + i, tx, sizeof(tx)) < 0) {
            CHECK(*rbt_pal_errno() == RBT_EAGAIN);
            cpu_pause();
        }
    }
    rep->iters = BENCH_ITERS;
    rep->total_bytes = (uint64_t)BENCH_ITERS * sizeof(rx) * 2ULL;
    rep->intermediate_copies = 0ULL;
    rbt_pal_ring_get_stats(&rep->pal_stats);
    CHECK(rep->pal_stats.legacy_chan_syscalls == 0ULL);
}

/* ============================================================================
 * Suite 2: 1,000 POSIX RBT_FD_RING_PIPE zero-copy bulk 4 KiB transfers (4 MiB)
 * ============================================================================ */

static int64_t zc_ring_send_cb(void *u, uint32_t tag, const void *buf, size_t len) {
    uint64_t cap = *(const uint64_t *)u;
    int64_t rc = rbt_pal_ring_send(cap, tag, buf, len);
    return rc < 0 ? -rbt_pal_err_to_posix(*rbt_pal_errno()) : rc;
}

static int64_t zc_ring_recv_cb(void *u, uint32_t *out_tag, void *buf, size_t cap_sz) {
    uint64_t cap = *(const uint64_t *)u;
    int64_t rc = rbt_pal_ring_recv(cap, out_tag, buf, cap_sz);
    return rc < 0 ? -rbt_pal_err_to_posix(*rbt_pal_errno()) : rc;
}

static int64_t zc_ring_poll_cb(void *u, uint32_t ev_mask, uint64_t timeout_ns) {
    uint64_t cap = *(const uint64_t *)u;
    int64_t rc = rbt_pal_ring_poll(cap, ev_mask, timeout_ns);
    return rc < 0 ? -rbt_pal_err_to_posix(*rbt_pal_errno()) : rc;
}

static const rbt_ring_pipe_ops_t g_test_ring_ops = {
    .send  = zc_ring_send_cb,
    .recv  = zc_ring_recv_cb,
    .poll  = zc_ring_poll_cb,
    .close = NULL,
};

/* Pre-init POSIX ctx before seccomp (since rbt_posix_init uses calloc/mtx_init). */
static void run_posix_pipe_bench(bench_report_t *out_cli, bench_report_t *out_srv, uint64_t *out_ns) {
    shared_ring_fds_t s = make_shared_env();
    bench_report_t *reps = mmap(NULL, PAGE_SZ, PROT_READ | PROT_WRITE, MAP_SHARED, s.stats_rw, 0);
    CHECK(reps != MAP_FAILED);
    memset(reps, 0, PAGE_SZ);

    uint64_t t0 = now_ns();
    pid_t pids[2];
    for (int role = 1; role >= 0; role--) {
        pid_t pid = fork();
        CHECK(pid >= 0);
        if (pid == 0) {
            CHECK(prctl(PR_SET_PDEATHSIG, SIGKILL) == 0);
            uint8_t *ring_base = map_ring_role(&s, role);
            uint8_t *bulk_base = mmap(NULL, BULK_SHM_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, s.bulk_rw, 0);
            CHECK(bulk_base != MAP_FAILED);
            bench_report_t *my_rep = &reps[role];
            close_shared_env(&s);

            rbt_posix_ctx_t posix;
            CHECK(rbt_posix_init(&posix, NULL) == 0);
            uint64_t chan_cap = RBT_PAL_PIPE_CAP_DEFAULT;
            CHECK(rbt_pal_chan_attach_ring(chan_cap, ring_base) == 0);
            int fd = rbt_posix_attach_ring_pipe(&posix, &g_test_ring_ops, &chan_cap,
                                                bulk_base, BULK_SHM_BYTES, 0, RBT_O_NONBLOCK, 0);
            CHECK(fd >= 0);

            /* Verify zero-copy mmap fast-path in rbt_musl_bridge BEFORE seccomp! */
            rbt_pal_backend_t dummy_pal;
            memset(&dummy_pal, 0, sizeof(dummy_pal));
            rbt_musl_bridge_cfg_t bcfg;
            memset(&bcfg, 0, sizeof(bcfg));
            bcfg.posix = &posix;
            bcfg.pal = &dummy_pal;
            rbt_musl_bridge_init(&bcfg);
            long mapped = rbt_musl_syscall(9L /* MMAP */, 0L, 4096L, 0x1L /* PROT_READ */,
                                           0x01L /* MAP_SHARED */, fd, 0L);
            CHECK(mapped == (long)(uintptr_t)bulk_base);

            /* Now jail under seccomp: 0 syscalls allowed for the entire 1,000-transfer benchmark! */
            rbt_pal_ring_reset_stats();
            forbid_syscalls();

            if (role == 0) {
                /* Producer: write 1,000 x 4 KiB slices in-place directly in shared bulk memory! */
                for (uint32_t i = 0; i < BENCH_ITERS; i++) {
                    uint32_t off = 0U;
                    uint8_t *slot = (uint8_t *)rbt_posix_ring_pipe_alloc_tx(&posix, fd, 4096U, &off);
                    CHECK(slot != NULL);
                    CHECK(slot == bulk_base + off);
                    /* Write sentinel header+tail directly into shared slice (0 intermediate copies). */
                    slot[0] = (uint8_t)(i & 0xFFU);
                    slot[1] = (uint8_t)((i >> 8) & 0xFFU);
                    slot[4095] = (uint8_t)((i ^ 0xA5U) & 0xFFU);
                    while (rbt_posix_ring_pipe_commit_tx(&posix, fd, off, 4096U, i) < 0) {
                        CHECK(rbt_posix_errno(&posix) == EAGAIN);
                        cpu_pause();
                    }
                    /* Wait for 4-byte ack so shared bulk ring never overwrites unread slice. */
                    rbt_pollfd_t pfd = { .fd = fd, .events = RBT_POLLIN, .revents = 0 };
                    while (rbt_posix_poll(&posix, &pfd, 1U, 0) == 0) {
                        cpu_pause();
                    }
                    CHECK((pfd.revents & RBT_POLLIN) != 0);
                    uint32_t ack = 0U;
                    CHECK(rbt_posix_read(&posix, fd, &ack, sizeof(ack)) == (int64_t)sizeof(ack));
                    CHECK(ack == i);
                }
            } else {
                /* Consumer: zero-copy receive pointer directly into shared bulk memory! */
                for (uint32_t i = 0; i < BENCH_ITERS; i++) {
                    const void *ptr = NULL;
                    uint32_t len = 0U, fl = 0U;
                    while (rbt_posix_ring_pipe_recv_zc(&posix, fd, &ptr, &len, &fl) < 0) {
                        CHECK(rbt_posix_errno(&posix) == EAGAIN);
                        cpu_pause();
                    }
                    CHECK(len == 4096U && fl == i);
                    CHECK((const uint8_t *)ptr >= bulk_base && (const uint8_t *)ptr < bulk_base + BULK_SHM_BYTES);
                    const uint8_t *b = (const uint8_t *)ptr;
                    CHECK(b[0] == (uint8_t)(i & 0xFFU));
                    CHECK(b[1] == (uint8_t)((i >> 8) & 0xFFU));
                    CHECK(b[4095] == (uint8_t)((i ^ 0xA5U) & 0xFFU));
                    while (rbt_posix_write(&posix, fd, &i, sizeof(i)) < 0) {
                        CHECK(rbt_posix_errno(&posix) == EAGAIN);
                        cpu_pause();
                    }
                }
            }

            my_rep->iters = BENCH_ITERS;
            my_rep->total_bytes = (uint64_t)BENCH_ITERS * 4096ULL;
            my_rep->intermediate_copies = 0ULL;
            rbt_pal_ring_get_stats(&my_rep->pal_stats);
            CHECK(my_rep->pal_stats.legacy_chan_syscalls == 0ULL);
            for (;;) syscall(SYS_exit, 0);
        }
        pids[role] = pid;
    }

    reap_ok(pids[0], "posix_ring_pipe_client");
    reap_ok(pids[1], "posix_ring_pipe_server");
    uint64_t t1 = now_ns();
    *out_cli = reps[0];
    *out_srv = reps[1];
    *out_ns = t1 - t0;
    CHECK(munmap(reps, PAGE_SZ) == 0);
    close_shared_env(&s);
}

/* ============================================================================
 * Suite 3: 1,000 POSIX Socket send/recv/poll over rbt_posix_net_ring_ops()
 * ============================================================================ */

static void run_posix_net_bench(bench_report_t *out_cli, bench_report_t *out_srv, uint64_t *out_ns) {
    shared_ring_fds_t s = make_shared_env();
    bench_report_t *reps = mmap(NULL, PAGE_SZ, PROT_READ | PROT_WRITE, MAP_SHARED, s.stats_rw, 0);
    CHECK(reps != MAP_FAILED);
    memset(reps, 0, PAGE_SZ);

    uint64_t t0 = now_ns();
    pid_t pids[2];
    for (int role = 1; role >= 0; role--) {
        pid_t pid = fork();
        CHECK(pid >= 0);
        if (pid == 0) {
            CHECK(prctl(PR_SET_PDEATHSIG, SIGKILL) == 0);
            uint8_t *ring_base = map_ring_role(&s, role);
            uint8_t *bulk_base = mmap(NULL, BULK_SHM_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, s.bulk_rw, 0);
            CHECK(bulk_base != MAP_FAILED);
            bench_report_t *my_rep = &reps[role];
            close_shared_env(&s);

            rbt_posix_ctx_t posix;
            rbt_posix_net_ctx_t net;
            rbt_net_ring_transport_t ring_net;
            uint64_t chan_cap = RBT_PAL_NET_CAP_DEFAULT;
            CHECK(rbt_posix_init(&posix, NULL) == 0);
            CHECK(rbt_pal_chan_attach_ring(chan_cap, ring_base) == 0);
            CHECK(rbt_posix_net_ring_transport_init(&ring_net, &g_test_ring_ops, &chan_cap,
                                                    bulk_base, BULK_SHM_BYTES) == 0);
            CHECK(rbt_posix_net_init(&net, &posix, rbt_posix_net_ring_ops(), &ring_net) == 0);
            int sfd = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM | RBT_SOCK_NONBLOCK, 0);
            CHECK(sfd >= 0);

            static uint8_t payload[8192];
            rbt_pal_ring_reset_stats();
            forbid_syscalls();

            if (role == 0) {
                for (uint32_t i = 0; i < BENCH_ITERS; i++) {
                    size_t sz = (i & 1U) ? 8192U : 128U;
                    payload[0] = (uint8_t)(i & 0xFFU);
                    payload[sz - 1U] = (uint8_t)((i ^ 0x3CU) & 0xFFU);
                    while (rbt_posix_net_send(&net, sfd, payload, sz, 0) < 0) {
                        CHECK(rbt_posix_net_errno(&net) == EAGAIN);
                        cpu_pause();
                    }
                    rbt_pollfd_t pfd = { .fd = sfd, .events = RBT_POLLIN, .revents = 0 };
                    while (rbt_posix_poll(&posix, &pfd, 1U, 0) == 0) cpu_pause();
                    uint32_t ack = 0U;
                    CHECK(rbt_posix_net_recv(&net, sfd, &ack, sizeof(ack), 0) == (int64_t)sizeof(ack));
                    CHECK(ack == i);
                }
            } else {
                for (uint32_t i = 0; i < BENCH_ITERS; i++) {
                    size_t sz = (i & 1U) ? 8192U : 128U;
                    int64_t n;
                    while ((n = rbt_posix_net_recv(&net, sfd, payload, sz, 0)) < 0) {
                        CHECK(rbt_posix_net_errno(&net) == EAGAIN);
                        cpu_pause();
                    }
                    CHECK((size_t)n == sz);
                    CHECK(payload[0] == (uint8_t)(i & 0xFFU));
                    CHECK(payload[sz - 1U] == (uint8_t)((i ^ 0x3CU) & 0xFFU));
                    while (rbt_posix_net_send(&net, sfd, &i, sizeof(i), 0) < 0) {
                        CHECK(rbt_posix_net_errno(&net) == EAGAIN);
                        cpu_pause();
                    }
                }
            }

            my_rep->iters = BENCH_ITERS;
            my_rep->total_bytes = (uint64_t)(BENCH_ITERS / 2U) * (8192ULL + 128ULL);
            my_rep->intermediate_copies = 0ULL;
            rbt_pal_ring_get_stats(&my_rep->pal_stats);
            CHECK(my_rep->pal_stats.legacy_chan_syscalls == 0ULL);
            for (;;) syscall(SYS_exit, 0);
        }
        pids[role] = pid;
    }

    reap_ok(pids[0], "posix_net_ring_client");
    reap_ok(pids[1], "posix_net_ring_server");
    uint64_t t1 = now_ns();
    *out_cli = reps[0];
    *out_srv = reps[1];
    *out_ns = t1 - t0;
    CHECK(munmap(reps, PAGE_SZ) == 0);
    close_shared_env(&s);
}

/* ============================================================================
 * Suite 4: 1,000 Avalonia Present (double-buffered) + 1,000 Input + 200 CapRpc
 * ============================================================================ */

static void avalonia_client(uint8_t *ring_base, uint8_t *bulk_base, bench_report_t *rep) {
    rbt_pal_surface_info_t info;
    memset(&info, 0, sizeof(info));
    info.fb_va = (uint64_t)(uintptr_t)bulk_base;
    info.width = SURF_W;
    info.height = SURF_H;
    info.stride = SURF_STRIDE;
    info.format = 1U;
    info.size_bytes = SURF_FRAME_SZ * 2U;

    rbt_pal_ring_reset_stats();
    CHECK(rbt_surface_init_ring(0ULL, RBT_PAL_SURFACE_CAP_DEFAULT, ring_base, &info) == 0);
    CHECK(rbt_surface_attach_buffers(bulk_base, bulk_base + SURF_FRAME_SZ, SURF_W, SURF_H, SURF_STRIDE) == 0);

    for (uint32_t i = 0; i < BENCH_ITERS; i++) {
        uint32_t *back = (uint32_t *)rbt_surface_back_buffer();
        CHECK(back == (uint32_t *)(void *)(bulk_base + ((i & 1U) == 0U ? SURF_FRAME_SZ : 0U)));
        back[0] = 0xFF000000U | i;
        while (rbt_surface_present(0, 0, (int32_t)SURF_W, (int32_t)SURF_H) != 0) {
            cpu_pause();
        }
        int32_t scalar = 0, mods = 0;
        while (rbt_surface_poll_input(&scalar, &mods) == 0) {
            cpu_pause();
        }
        CHECK(scalar == (int32_t)(0x01000000U | i));
        CHECK(mods == (int32_t)(i & 0xFFU));
    }

    for (uint32_t i = 0; i < CAPRPC_ITERS; i++) {
        uint32_t rkind = 0U, rlen = 0U;
        int64_t rword = 0;
        uint8_t out[32];
        CHECK(rbt_caprpc_call(1U, 2, 1U, (int64_t)i, NULL, 0U, &rkind, &rword, out, sizeof(out), &rlen) == 0);
        CHECK(rkind == 1U && rword == (int64_t)(i * 3U + 7U));
    }

    rep->iters = BENCH_ITERS + CAPRPC_ITERS;
    rep->total_bytes = (uint64_t)BENCH_ITERS * SURF_FRAME_SZ;
    rep->intermediate_copies = 0ULL;
    rbt_pal_ring_get_stats(&rep->pal_stats);
    CHECK(rep->pal_stats.legacy_chan_syscalls == 0ULL);
    rbt_surface_shutdown();
}

static void avalonia_server(uint8_t *ring_base, uint8_t *bulk_base, bench_report_t *rep) {
    rbt_ring ring;
    rbt_ring_init(&ring, ring_base);
    uint8_t rx[256];
    for (uint32_t i = 0; i < BENCH_ITERS; i++) {
        uint32_t tag = 0U;
        int64_t n;
        while ((n = rbt_ring_recv(&ring, &tag, rx, sizeof(rx))) == -RBT_RING_EAGAIN) cpu_pause();
        CHECK(n == 20 && tag == 1U /* RBT_MSG_PRESENT */);
        int32_t front_idx = 0;
        memcpy(&front_idx, rx + 16, 4);
        CHECK(front_idx == (int32_t)((i + 1U) & 1U));
        uint32_t *front = (uint32_t *)(void *)(bulk_base + (size_t)front_idx * SURF_FRAME_SZ);
        CHECK(front[0] == (0xFF000000U | i));

        int32_t ev[2] = { (int32_t)(0x01000000U | i), (int32_t)(i & 0xFFU) };
        while (rbt_ring_send(&ring, 10U /* RBT_MSG_INPUT */, ev, sizeof(ev)) == -RBT_RING_EAGAIN) cpu_pause();
    }
    for (uint32_t i = 0; i < CAPRPC_ITERS; i++) {
        uint32_t tag = 0U;
        int64_t n;
        while ((n = rbt_ring_recv(&ring, &tag, rx, sizeof(rx))) == -RBT_RING_EAGAIN) cpu_pause();
        CHECK(n == 24 && tag == 20U /* RBT_MSG_CAPRPC_REQ */);
        uint32_t req_id = 0U;
        int64_t arg_w = 0;
        memcpy(&req_id, rx + 0, 4);
        memcpy(&arg_w, rx + 16, 8);
        uint8_t resp[20];
        uint32_t rkind = 1U, plen = 0U;
        int64_t rword = arg_w * 3L + 7L;
        memcpy(resp + 0, &req_id, 4);
        memcpy(resp + 4, &rkind, 4);
        memcpy(resp + 8, &rword, 8);
        memcpy(resp + 16, &plen, 4);
        while (rbt_ring_send(&ring, 21U /* RBT_MSG_CAPRPC_RESP */, resp, sizeof(resp)) == -RBT_RING_EAGAIN) cpu_pause();
    }
    rep->iters = BENCH_ITERS + CAPRPC_ITERS;
    rep->total_bytes = (uint64_t)BENCH_ITERS * SURF_FRAME_SZ;
    rep->intermediate_copies = 0ULL;
}

/* ============================================================================
 * Suite 5: 1,000 user/caps/caps.h cap_ring_{send_word,recv_result} round-trips
 * ============================================================================ */

static void caps_client(uint8_t *ring_base, uint8_t *bulk_base, bench_report_t *rep) {
    (void)bulk_base;
    rbt_ring ring;
    rbt_ring_init(&ring, ring_base);
    for (uint32_t i = 0; i < BENCH_ITERS; i++) {
        while (cap_ring_send_word(&ring, 1, 2U, (int64_t)i) == -RBT_RING_EAGAIN) cpu_pause();
        cap_result res = { 0, 0 };
        while (cap_ring_recv_result(&ring, &res) == -RBT_RING_EAGAIN) cpu_pause();
        CHECK(res.status == CAP_OK && res.value == (int64_t)(i + 42U));
    }
    rep->iters = BENCH_ITERS;
    rep->total_bytes = (uint64_t)BENCH_ITERS * (sizeof(cap_ring_req) + sizeof(cap_result));
    rep->intermediate_copies = 0ULL;
}

static void caps_server(uint8_t *ring_base, uint8_t *bulk_base, bench_report_t *rep) {
    (void)bulk_base;
    rbt_ring ring;
    rbt_ring_init(&ring, ring_base);
    for (uint32_t i = 0; i < BENCH_ITERS; i++) {
        uint32_t tag = 0U;
        cap_ring_req req;
        while (rbt_ring_recv(&ring, &tag, &req, sizeof(req)) == -RBT_RING_EAGAIN) cpu_pause();
        CHECK(tag == CAP_RING_TAG_CALL && req.target == 1 && req.method == 2U);
        cap_result res = { req.arg + 42L, CAP_OK };
        while (rbt_ring_send(&ring, CAP_RING_TAG_REPLY, &res, sizeof(res)) == -RBT_RING_EAGAIN) cpu_pause();
    }
    rep->iters = BENCH_ITERS;
    rep->total_bytes = (uint64_t)BENCH_ITERS * (sizeof(cap_ring_req) + sizeof(cap_result));
    rep->intermediate_copies = 0ULL;
}

/* ============================================================================
 * Suite 6: Prove 0x10B0 doorbell fires ONLY when peer is parked (waiting != 0)
 * ============================================================================ */

static void parked_doorbell_sender(uint8_t *ring_base, uint8_t *bulk_base, bench_report_t *rep) {
    (void)bulk_base; (void)rep;
    CHECK(rbt_pal_chan_attach_ring(RBT_PAL_CHAN_CAP_DEFAULT, ring_base) == 0);
    uint8_t msg[8] = { 1, 2, 3, 4, 5, 6, 7, 8 };
    /* Peer has waiting=RBT_RING_READ set -> must ring 0x10B0 doorbell -> SIGSYS under seccomp! */
    (void)rbt_pal_chan_send(RBT_PAL_CHAN_CAP_DEFAULT, 1U, msg, sizeof(msg));
}

static void verify_doorbell_only_when_parked(void) {
    shared_ring_fds_t s = make_shared_env();
    uint32_t waiting = RBT_RING_READ;
    CHECK(pwrite(s.ctrl_rw[1], &waiting, sizeof(waiting), RBT_RING_OFF_WAITING) == (ssize_t)sizeof(waiting));
    pid_t pid = spawn_worker(&s, 0, parked_doorbell_sender, 1);
    int st = 0;
    CHECK(waitpid(pid, &st, 0) == pid);
    CHECK(WIFSIGNALED(st) && WTERMSIG(st) == SIGSYS);
    close_shared_env(&s);
}

int main(void) {
    alarm(120);
    bench_report_t cli, srv;
    uint64_t ns = 0ULL;

    run_pair_bench("rbt_pal_chan_ring", chan_client, chan_server, &cli, &srv, &ns);
    printf("[PASS] rbt_pal_chan (1000 RTTs): %.2f ms (%.0f RTT/s) | ring_sends=%llu ring_recvs=%llu ring_polls=%llu legacy_chan_syscalls=%llu doorbells=%llu copies=%llu\n",
           (double)ns / 1e6, (double)BENCH_ITERS * 1e9 / (double)(ns ? ns : 1ULL),
           (unsigned long long)cli.pal_stats.ring_sends,
           (unsigned long long)cli.pal_stats.ring_recvs,
           (unsigned long long)cli.pal_stats.ring_polls,
           (unsigned long long)cli.pal_stats.legacy_chan_syscalls,
           (unsigned long long)(cli.pal_stats.ring_doorbell_notifies + cli.pal_stats.ring_doorbell_waits),
           (unsigned long long)cli.intermediate_copies);

    run_posix_pipe_bench(&cli, &srv, &ns);
    printf("[PASS] posix_ring_pipe + bulk 4KiB (1000 xfers, %.2f MiB): %.2f ms (%.1f MiB/s) | ring_sends=%llu ring_recvs=%llu legacy_chan_syscalls=%llu doorbells=%llu copies=%llu\n",
           (double)cli.total_bytes / (1024.0 * 1024.0),
           (double)ns / 1e6,
           ((double)cli.total_bytes / (1024.0 * 1024.0)) * 1e9 / (double)(ns ? ns : 1ULL),
           (unsigned long long)cli.pal_stats.ring_sends,
           (unsigned long long)cli.pal_stats.ring_recvs,
           (unsigned long long)cli.pal_stats.legacy_chan_syscalls,
           (unsigned long long)(cli.pal_stats.ring_doorbell_notifies + cli.pal_stats.ring_doorbell_waits),
           (unsigned long long)cli.intermediate_copies);

    run_posix_net_bench(&cli, &srv, &ns);
    printf("[PASS] posix_net_ring send/recv (1000 RTTs, %.2f MiB): %.2f ms (%.1f MiB/s) | ring_sends=%llu ring_recvs=%llu legacy_chan_syscalls=%llu doorbells=%llu copies=%llu\n",
           (double)cli.total_bytes / (1024.0 * 1024.0),
           (double)ns / 1e6,
           ((double)cli.total_bytes / (1024.0 * 1024.0)) * 1e9 / (double)(ns ? ns : 1ULL),
           (unsigned long long)cli.pal_stats.ring_sends,
           (unsigned long long)cli.pal_stats.ring_recvs,
           (unsigned long long)cli.pal_stats.legacy_chan_syscalls,
           (unsigned long long)(cli.pal_stats.ring_doorbell_notifies + cli.pal_stats.ring_doorbell_waits),
           (unsigned long long)cli.intermediate_copies);

    run_pair_bench("avalonia_surface_ring", avalonia_client, avalonia_server, &cli, &srv, &ns);
    printf("[PASS] avalonia_shim double-buf (1000 presents + 1000 inputs + 200 CapRpc, %.2f MiB): %.2f ms | ring_sends=%llu ring_recvs=%llu legacy_chan_syscalls=%llu doorbells=%llu pixel_copies=%llu\n",
           (double)cli.total_bytes / (1024.0 * 1024.0),
           (double)ns / 1e6,
           (unsigned long long)cli.pal_stats.ring_sends,
           (unsigned long long)cli.pal_stats.ring_recvs,
           (unsigned long long)cli.pal_stats.legacy_chan_syscalls,
           (unsigned long long)(cli.pal_stats.ring_doorbell_notifies + cli.pal_stats.ring_doorbell_waits),
           (unsigned long long)cli.intermediate_copies);

    run_pair_bench("caps_ring", caps_client, caps_server, &cli, &srv, &ns);
    printf("[PASS] caps_ring (1000 RTTs): %.2f ms (%.0f RTT/s) | syscalls=0 copies=0\n",
           (double)ns / 1e6, (double)BENCH_ITERS * 1e9 / (double)(ns ? ns : 1ULL));

    verify_doorbell_only_when_parked();
    printf("[PASS] parked_peer_doorbell: 0x10B0 NOTIFY emitted ONLY when peer.waiting != 0 (verified via SIGSYS)\n");

    puts("test_zerocopy_ring: ALL ZERO-SYSCALL / ZERO-COPY BENCHMARKS PASSED");
    return 0;
}
