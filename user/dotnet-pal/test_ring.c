/* Linux host test for rbt_ring.h.
 *
 *   cc -std=c11 -O2 -Wall -Wextra -Werror test_ring.c -o test_ring && ./test_ring
 *
 * Every endpoint is a real forked process that maps only its own role: own
 * control/tx pages RW, everything else through read-only descriptors. Endpoints
 * then install a seccomp filter, so any syscall other than exit(2) or a
 * diagnostic write to stderr kills them with SIGSYS: a pass proves the exercised
 * paths never enter the kernel. A filter, unlike strict mode, also stacks under
 * a sandbox that already filters this process.
 *
 * Not covered, because Linux has no 0x10B0: blocking wait, notify, close, and
 * sidecar grant/peek/consume/cancel. Those need an rbt-os guest test. Only
 * their argument checks and syscall-free paths are tested here.
 */
#define _GNU_SOURCE
#include "rbt_ring.h"

#include <errno.h>
#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

#define PAGE     RBT_RING_PAGE_SIZE
#define STREAM_N 50000U
#define RACE_N   20000U
#define CANARY   0xA5U

#define STR2(x) #x
#define STR(x)  STR2(x)

/* Usable under the endpoint filter: write to stderr and exit(2) only. */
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

/* ---- Shared objects and role-restricted mappings ---- */

typedef struct {
    int ctrl_rw[2], ctrl_ro[2];
    int tx_rw[2], tx_ro[2];
    int status_rw, status_ro;
} shared;

static void make_object(size_t bytes, int *rw, int *ro) {
    char path[64];
    *rw = memfd_create("rbt-ring", MFD_CLOEXEC);
    CHECK(*rw >= 0);
    CHECK(ftruncate(*rw, (off_t)bytes) == 0);
    /* A read-only description also forbids mprotect back to writable. */
    snprintf(path, sizeof(path), "/proc/self/fd/%d", *rw);
    *ro = open(path, O_RDONLY | O_CLOEXEC);
    CHECK(*ro >= 0);
}

static void set_word(int fd, off_t off, uint32_t v) {
    CHECK(pwrite(fd, &v, sizeof(v), off) == (ssize_t)sizeof(v));
}

/* Fresh ring whose four cursors all start at `cursor`. */
static shared make_ring(uint32_t cursor) {
    shared s;
    for (int i = 0; i < 2; i++) {
        make_object(PAGE, &s.ctrl_rw[i], &s.ctrl_ro[i]);
        make_object((size_t)RBT_RING_SLOTS * PAGE, &s.tx_rw[i], &s.tx_ro[i]);
        set_word(s.ctrl_rw[i], RBT_RING_OFF_HEAD, cursor);
        set_word(s.ctrl_rw[i], RBT_RING_OFF_TAIL, cursor);
    }
    make_object(PAGE, &s.status_rw, &s.status_ro);
    return s;
}

static void close_fds(const shared *s) {
    for (int i = 0; i < 2; i++) {
        close(s->ctrl_rw[i]);
        close(s->ctrl_ro[i]);
        close(s->tx_rw[i]);
        close(s->tx_ro[i]);
    }
    close(s->status_rw);
    close(s->status_ro);
}

static void map_at(uint8_t *base, uint32_t page, uint32_t pages, int prot, int fd) {
    uint8_t *want = base + (size_t)page * PAGE;
    CHECK(mmap(want, (size_t)pages * PAGE, prot, MAP_SHARED | MAP_FIXED, fd, 0) == want);
}

static uint8_t *map_role(const shared *s, int role) {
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

/* ---- Process control ---- */

typedef void (*endpoint_fn)(uint8_t *base);

/* Allow exit(2) and write(2, ...); kill the process on anything else. Exact
 * number matches also reject x32 calls, which share the x86-64 audit arch. */
static void forbid_syscalls(void) {
    static struct sock_filter code[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 0, 5),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_exit, 4, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_write, 0, 2),
        /* Low half of the fd argument; the kernel ignores the high half. */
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

static pid_t start(const shared *s, int role, endpoint_fn fn) {
    pid_t pid = fork();
    CHECK(pid >= 0);
    if (pid == 0) {
        CHECK(prctl(PR_SET_PDEATHSIG, SIGKILL) == 0);
        uint8_t *base = map_role(s, role);
        close_fds(s);
        forbid_syscalls();
        fn(base);
        for (;;) syscall(SYS_exit, 0);
    }
    return pid;
}

static void reap(pid_t pid, const char *name) {
    int st = 0;
    CHECK(waitpid(pid, &st, 0) == pid);
    if (WIFEXITED(st) && WEXITSTATUS(st) == 0) return;
    if (WIFSIGNALED(st))
        fprintf(stderr, "FAIL %s: signal %d%s\n", name, WTERMSIG(st),
                WTERMSIG(st) == SIGSYS ? " (seccomp: unexpected syscall)" : "");
    else
        fprintf(stderr, "FAIL %s: exit %d\n", name, WEXITSTATUS(st));
    exit(1); /* PDEATHSIG takes down any remaining endpoint */
}

static void run(const shared *s, int role, endpoint_fn fn, const char *name) {
    reap(start(s, role, fn), name);
}

static void run_pair(const shared *s, endpoint_fn a, endpoint_fn b, const char *name) {
    pid_t pa = start(s, 0, a);
    pid_t pb = start(s, 1, b);
    reap(pa, name);
    reap(pb, name);
}

static void passed(const char *name) {
    printf("ok %s\n", name);
    fflush(stdout); /* keep forked children from inheriting buffered output */
}

/* ---- Endpoint helpers ---- */

static rbt_ring ring;
static uint8_t out_buf[RBT_RING_MAX_DATA];
static uint8_t in_buf[RBT_RING_MAX_DATA + 64U];

static void cpu_pause(void) { __asm__ volatile("pause"); }

static uint32_t *word(uint8_t *base, uint32_t page, uint32_t off) {
    return (uint32_t *)(void *)(base + (size_t)page * PAGE + off);
}

static uint32_t get(uint8_t *base, uint32_t page, uint32_t off) {
    return __atomic_load_n(word(base, page, off), __ATOMIC_SEQ_CST);
}

static void put(uint8_t *base, uint32_t page, uint32_t off, uint32_t v) {
    __atomic_store_n(word(base, page, off), v, __ATOMIC_SEQ_CST);
}

static uint8_t pattern(uint32_t seq, uint32_t j) {
    return (uint8_t)(seq * 31U + j * 7U + (j >> 8));
}

static uint32_t length_of(uint32_t seq) {
    if (seq % 64U == 0) return 0;
    if (seq % 64U == 1) return RBT_RING_MAX_DATA;
    return (seq * 1103U) % (RBT_RING_MAX_DATA + 1U);
}

static int64_t send_seq(uint32_t seq) {
    uint32_t len = length_of(seq);
    for (uint32_t j = 0; j < len; j++) out_buf[j] = pattern(seq, j);
    return rbt_ring_send(&ring, seq, out_buf, len);
}

/* 1 = message `seq` received intact, 0 = empty. */
static int recv_seq(uint32_t seq) {
    uint32_t tag = ~seq;
    int64_t n = rbt_ring_recv(&ring, &tag, in_buf, RBT_RING_MAX_DATA);
    if (n == -RBT_RING_EAGAIN) return 0;
    CHECK(n == (int64_t)length_of(seq));
    CHECK(tag == seq);
    for (uint32_t j = 0; j < (uint32_t)n; j++) CHECK(in_buf[j] == pattern(seq, j));
    return 1;
}

static void check_untouched(size_t from) {
    for (size_t j = from; j < sizeof(in_buf); j++) CHECK(in_buf[j] == CANARY);
}

/* ---- The filter itself: without it the zero-syscall claim is vacuous ---- */

static void call_ring(uint8_t *base) {
    (void)base;
    (void)rbt_pal_ring_syscall(RBT_RING_OP_NOTIFY, 0, 0);
}
static void call_getpid(uint8_t *base) {
    (void)base;
    (void)syscall(SYS_getpid);
}
static void call_write_stdout(uint8_t *base) {
    (void)base;
    (void)syscall(SYS_write, 1, "", 0);
}

static void test_filter(void) {
    static const endpoint_fn calls[] = { call_ring, call_getpid, call_write_stdout };
    shared s = make_ring(0);
    for (size_t i = 0; i < sizeof(calls) / sizeof(calls[0]); i++) {
        int st = 0;
        pid_t pid = start(&s, 0, calls[i]);
        CHECK(waitpid(pid, &st, 0) == pid);
        CHECK(WIFSIGNALED(st) && WTERMSIG(st) == SIGSYS);
    }
    close_fds(&s);
    passed("unexpected syscalls are fatal");
}

/* ---- Role restriction ---- */

static void write_peer_control(uint8_t *base) { put(base, RBT_RING_PAGE_PEER, 0, 1); }
static void write_status(uint8_t *base) { put(base, RBT_RING_PAGE_STATUS, 0, 1); }
static void write_rx_slot(uint8_t *base) { put(base, RBT_RING_PAGE_RX, 0, 1); }

static void test_roles(void) {
    static const endpoint_fn writes[] = { write_peer_control, write_status, write_rx_slot };
    shared s = make_ring(0);
    for (size_t i = 0; i < sizeof(writes) / sizeof(writes[0]); i++) {
        int st = 0;
        pid_t pid = start(&s, 0, writes[i]);
        CHECK(waitpid(pid, &st, 0) == pid);
        CHECK(WIFSIGNALED(st) && WTERMSIG(st) == SIGSEGV);
    }
    uint8_t *base = map_role(&s, 0);
    errno = 0;
    CHECK(mprotect(base + PAGE, PAGE, PROT_READ | PROT_WRITE) == -1 && errno == EACCES);
    CHECK(munmap(base, RBT_RING_BYTES) == 0);
    close_fds(&s);
    passed("role-restricted mappings");
}

/* ---- Concurrent stream across cursor wrap, both directions ---- */

static void stream_endpoint(uint8_t *base) {
    uint32_t sent = 0, received = 0;
    rbt_ring_init(&ring, base);
    while (sent < STREAM_N || received < STREAM_N) {
        int progress = 0;
        if (sent < STREAM_N) {
            int64_t n = send_seq(sent);
            if (n != -RBT_RING_EAGAIN) {
                CHECK(n == (int64_t)length_of(sent));
                sent++;
                progress = 1;
            }
        }
        if (received < STREAM_N && recv_seq(received)) {
            received++;
            progress = 1;
        }
        if (!progress) cpu_pause();
    }
}

static void test_stream(void) {
    shared s = make_ring(0xFFFFFFF0U);
    run_pair(&s, stream_endpoint, stream_endpoint, "stream");
    close_fds(&s);
    passed("bidirectional stream, order, wrap, zero syscalls");
}

/* ---- Full ring and backpressure, stepped deterministically ---- */

static void fill_ring(uint8_t *base) {
    rbt_ring_init(&ring, base);
    CHECK(rbt_ring_wait(&ring, RBT_RING_WRITE) == RBT_RING_WRITE);
    for (uint32_t i = 0; i < RBT_RING_SLOTS; i++) CHECK(send_seq(i) == (int64_t)length_of(i));
    CHECK(send_seq(16) == -RBT_RING_EAGAIN);
    /* A full ring is reported before any grant syscall is made. */
    CHECK(rbt_ring_send_cap(&ring, 0, NULL, 0, out_buf, 16) == -RBT_RING_EAGAIN);
    /* The largest grant passes every argument check; one more byte does not. */
    const uint8_t *below = base - RBT_RING_MAX_GRANT; /* only compared, never read */
    CHECK(rbt_ring_send_cap(&ring, 0, NULL, 0, below, RBT_RING_MAX_GRANT) == -RBT_RING_EAGAIN);
    CHECK(rbt_ring_send_cap(&ring, 0, NULL, 0, below - 1, RBT_RING_MAX_GRANT + 1U)
          == -RBT_RING_EMSGSIZE);
    CHECK(get(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD) == 0xFFFFFFF8U + 16U);
}

static void drain_three(uint8_t *base) {
    rbt_ring_init(&ring, base);
    CHECK(rbt_ring_wait(&ring, RBT_RING_READ | RBT_RING_WRITE)
          == (RBT_RING_READ | RBT_RING_WRITE));
    for (uint32_t i = 0; i < 3; i++) CHECK(recv_seq(i) == 1);
    CHECK(get(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_TAIL) == 0xFFFFFFF8U + 3U);
}

static void refill_three(uint8_t *base) {
    rbt_ring_init(&ring, base);
    for (uint32_t i = 16; i < 19; i++) CHECK(send_seq(i) == (int64_t)length_of(i));
    CHECK(send_seq(19) == -RBT_RING_EAGAIN);
}

static void drain_rest(uint8_t *base) {
    rbt_ring_init(&ring, base);
    for (uint32_t i = 3; i < 19; i++) CHECK(recv_seq(i) == 1);
    CHECK(recv_seq(19) == 0);
}

static void test_backpressure(void) {
    shared s = make_ring(0xFFFFFFF8U);
    run(&s, 0, fill_ring, "fill");
    run(&s, 1, drain_three, "drain three");
    run(&s, 0, refill_three, "refill three");
    run(&s, 1, drain_rest, "drain rest");
    close_fds(&s);
    passed("full, backpressure, resume");
}

/* ---- Arguments, aliasing, undersized buffers ---- */

static void bad_arguments(uint8_t *base) {
    uint32_t tag = 0;
    size_t glen = 0;
    uint8_t *tx = base + (size_t)RBT_RING_PAGE_TX * PAGE;
    uint8_t *rx = base + (size_t)RBT_RING_PAGE_RX * PAGE;
    uint8_t *end = base + RBT_RING_BYTES;

    rbt_ring_init(&ring, base + 8);
    CHECK(rbt_ring_send(&ring, 0, NULL, 0) == -RBT_RING_EINVAL);
    rbt_ring_init(&ring, NULL);
    CHECK(rbt_ring_recv(&ring, &tag, in_buf, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_close(&ring) == -RBT_RING_EINVAL);

    rbt_ring_init(&ring, base);
    CHECK(rbt_ring_send(&ring, 0, out_buf, RBT_RING_MAX_DATA + 1U) == -RBT_RING_EMSGSIZE);
    CHECK(rbt_ring_send(&ring, 0, NULL, 1) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send(&ring, 0, (const void *)(UINTPTR_MAX - 3U), 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send(&ring, 0, tx, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send(&ring, 0, rx, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send(&ring, 0, base - 8, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send(&ring, 0, end - 1, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send(&ring, 0, &ring, 4) == -RBT_RING_EINVAL);

    CHECK(rbt_ring_recv(&ring, NULL, in_buf, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_recv(&ring, (uint32_t *)(void *)tx, in_buf, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_recv(&ring, &tag, tx, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_recv(&ring, &tag, base - 8, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_recv(&ring, &tag, &ring, 16) == -RBT_RING_EINVAL);

    CHECK(rbt_ring_send_cap(&ring, 0, NULL, 0, NULL, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send_cap(&ring, 0, NULL, 0, out_buf, 0) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send_cap(&ring, 0, NULL, 0, tx, 16) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_send_cap(&ring, 0, NULL, 0, out_buf, RBT_RING_MAX_GRANT + 1U)
          == -RBT_RING_EMSGSIZE);
    /* The larger receive limit does not apply to sending. */
    CHECK(rbt_ring_send_cap(&ring, 0, NULL, 0, out_buf, RBT_RING_MAX_RECV_GRANT)
          == -RBT_RING_EMSGSIZE);
    CHECK(rbt_ring_recv_cap(&ring, &tag, in_buf, 16, tx, 16, &glen) == -RBT_RING_EINVAL);
    /* The whole receivable range is checked, not only its first 4 MiB. The
     * addresses are only compared: an empty ring stores no grant. */
    uint8_t *room = base - RBT_RING_MAX_RECV_GRANT;
    CHECK(rbt_ring_recv_cap(&ring, &tag, in_buf, 16, room, RBT_RING_MAX_RECV_GRANT, &glen)
          == -RBT_RING_EAGAIN);
    CHECK(rbt_ring_recv_cap(&ring, &tag, in_buf, 16, room + 1, RBT_RING_MAX_RECV_GRANT, &glen)
          == -RBT_RING_EINVAL);
    CHECK(rbt_ring_recv_cap(&ring, &tag, in_buf, 16, NULL, 0, NULL) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_recv_cap(&ring, &tag, in_buf, 16, NULL, 0, (size_t *)(void *)tx)
          == -RBT_RING_EINVAL);

    CHECK(rbt_ring_wait(&ring, 0) == -RBT_RING_EINVAL);
    CHECK(rbt_ring_wait(&ring, 4) == -RBT_RING_EINVAL);

    /* Nothing above published anything or poisoned the ring. */
    CHECK(get(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD) == 0);
    CHECK(rbt_ring_send(&ring, 7, "twelve bytes", 12) == 12);
    CHECK(rbt_ring_send(&ring, 8, "plain", 5) == 5);
    CHECK(rbt_ring_send(&ring, 9, NULL, 0) == 0);
}

static void small_buffers(uint8_t *base) {
    uint32_t tag = 0;
    size_t glen = 99;
    rbt_ring_init(&ring, base);
    memset(in_buf, CANARY, sizeof(in_buf));
    CHECK(rbt_ring_recv(&ring, &tag, in_buf, 11) == -RBT_RING_EMSGSIZE);
    check_untouched(0);
    CHECK(get(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_TAIL) == 0);
    CHECK(rbt_ring_recv(&ring, &tag, in_buf, 12) == 12 && tag == 7);
    CHECK(memcmp(in_buf, "twelve bytes", 12) == 0);
    check_untouched(12);
    /* recv_cap on a message without a sidecar needs no kernel help. */
    CHECK(rbt_ring_recv_cap(&ring, &tag, in_buf, 16, NULL, 0, &glen) == 5);
    CHECK(tag == 8 && glen == 0 && memcmp(in_buf, "plain", 5) == 0);
    CHECK(rbt_ring_recv(&ring, &tag, NULL, 0) == 0 && tag == 9);
    CHECK(rbt_ring_recv(&ring, &tag, NULL, 0) == -RBT_RING_EAGAIN);
}

static void test_arguments(void) {
    shared s = make_ring(0);
    run(&s, 0, bad_arguments, "bad arguments");
    run(&s, 1, small_buffers, "small buffers");
    close_fds(&s);
    passed("arguments, aliasing, undersized buffers");
}

/* ---- Hostile peers: role 0 writes raw pages, role 1 must survive ---- */

static void evil_head_jump(uint8_t *base) { put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD, 17); }
static void evil_head_back(uint8_t *base) { put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD, UINT32_MAX); }
static void evil_tail_ahead(uint8_t *base) { put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_TAIL, 1); }

static void evil_length(uint8_t *base) {
    put(base, RBT_RING_PAGE_TX, RBT_RING_SLOT_LEN, RBT_RING_MAX_DATA + 1U);
    put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD, 1);
}

static void evil_reserved(uint8_t *base) {
    put(base, RBT_RING_PAGE_TX, RBT_RING_SLOT_RESERVED, 1);
    put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD, 1);
}

static void evil_ticket(uint8_t *base) {
    put(base, RBT_RING_PAGE_TX, RBT_RING_SLOT_TICKET, 0xDEADU);
    put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD, 1);
}

static void victim_fatal(uint8_t *base) {
    uint32_t tag = 0;
    rbt_ring_init(&ring, base);
    memset(in_buf, CANARY, sizeof(in_buf));
    CHECK(rbt_ring_recv(&ring, &tag, in_buf, sizeof(in_buf)) == -RBT_RING_EPROTO);
    check_untouched(0);
    /* Sticky on every operation, and nothing was consumed. */
    CHECK(rbt_ring_recv(&ring, &tag, in_buf, sizeof(in_buf)) == -RBT_RING_EPROTO);
    CHECK(rbt_ring_send(&ring, 0, NULL, 0) == -RBT_RING_EPROTO);
    CHECK(rbt_ring_wait(&ring, RBT_RING_READ) == -RBT_RING_EPROTO);
    CHECK(get(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_TAIL) == 0);
}

static void victim_ticket(uint8_t *base) {
    uint32_t tag = 0;
    rbt_ring_init(&ring, base);
    CHECK(rbt_ring_recv(&ring, &tag, in_buf, 16) == -RBT_RING_EHASCAP);
    CHECK(get(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_TAIL) == 0);
}

/* Cursor attacks against an endpoint that already holds validated cursors. */
static void evil_live_head(uint8_t *base) {
    rbt_ring_init(&ring, base);
    CHECK(send_seq(1) == (int64_t)length_of(1));
    while (get(base, RBT_RING_PAGE_PEER, RBT_RING_OFF_TAIL) != 1) cpu_pause();
    put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD, 0);
}

static void victim_live_head(uint8_t *base) {
    uint32_t tag = 0;
    int64_t n;
    rbt_ring_init(&ring, base);
    while (!recv_seq(1)) cpu_pause();
    while ((n = rbt_ring_recv(&ring, &tag, in_buf, sizeof(in_buf))) == -RBT_RING_EAGAIN)
        cpu_pause();
    CHECK(n == -RBT_RING_EPROTO);
}

static void evil_live_tail(uint8_t *base, uint32_t tail) {
    while (get(base, RBT_RING_PAGE_PEER, RBT_RING_OFF_HEAD) != 16) cpu_pause();
    put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_TAIL, tail);
}
static void evil_live_tail_back(uint8_t *base) { evil_live_tail(base, UINT32_MAX); }
static void evil_live_tail_ahead(uint8_t *base) { evil_live_tail(base, 17); }

static void victim_live_tail(uint8_t *base) {
    int64_t n;
    rbt_ring_init(&ring, base);
    for (uint32_t i = 0; i < RBT_RING_SLOTS; i++)
        CHECK(rbt_ring_send(&ring, i, NULL, 0) == 0);
    while ((n = rbt_ring_send(&ring, 16, NULL, 0)) == -RBT_RING_EAGAIN) cpu_pause();
    CHECK(n == -RBT_RING_EPROTO);
    CHECK(get(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD) == 16);
}

static void test_malicious(void) {
    static const struct { endpoint_fn evil, victim; const char *name; } steps[] = {
        { evil_head_jump, victim_fatal, "head jump" },
        { evil_head_back, victim_fatal, "head regression" },
        { evil_tail_ahead, victim_fatal, "tail past head" },
        { evil_length, victim_fatal, "oversized length" },
        { evil_reserved, victim_fatal, "reserved word" },
        { evil_ticket, victim_ticket, "unexpected ticket" },
    };
    static const struct { endpoint_fn evil, victim; const char *name; } live[] = {
        { evil_live_head, victim_live_head, "live head regression" },
        { evil_live_tail_back, victim_live_tail, "live tail regression" },
        { evil_live_tail_ahead, victim_live_tail, "live tail jump" },
    };
    for (size_t i = 0; i < sizeof(steps) / sizeof(steps[0]); i++) {
        shared s = make_ring(0);
        run(&s, 0, steps[i].evil, steps[i].name);
        run(&s, 1, steps[i].victim, steps[i].name);
        close_fds(&s);
    }
    for (size_t i = 0; i < sizeof(live) / sizeof(live[0]); i++) {
        shared s = make_ring(0);
        run_pair(&s, live[i].evil, live[i].victim, live[i].name);
        close_fds(&s);
    }
    passed("malicious cursors and headers");
}

/* ---- Header rewritten while it is being received ---- */

static void evil_flip_length(uint8_t *base) {
    for (;;) {
        uint32_t t = get(base, RBT_RING_PAGE_PEER, RBT_RING_OFF_TAIL);
        uint32_t page = RBT_RING_PAGE_TX + (t & (RBT_RING_SLOTS - 1U));
        put(base, page, RBT_RING_SLOT_LEN, 8);
        put(base, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD, t + 1U);
        put(base, page, RBT_RING_SLOT_LEN, 0xFFFFU);
    }
}

static void victim_flip_length(uint8_t *base) {
    uint32_t outcomes = 0;
    rbt_ring_init(&ring, base);
    memset(in_buf, CANARY, sizeof(in_buf));
    while (outcomes < RACE_N) {
        uint32_t tag = 0;
        int64_t n = rbt_ring_recv(&ring, &tag, in_buf, sizeof(in_buf));
        if (n == -RBT_RING_EAGAIN) {
            cpu_pause();
            continue;
        }
        /* Either length may win the race, but it is never mixed. */
        CHECK(n == 8 || n == -RBT_RING_EPROTO);
        check_untouched(8);
        if (n < 0) rbt_ring_init(&ring, base);
        outcomes++;
    }
}

static void test_header_race(void) {
    int st = 0;
    shared s = make_ring(0);
    pid_t evil = start(&s, 0, evil_flip_length);
    run(&s, 1, victim_flip_length, "header race");
    CHECK(kill(evil, SIGKILL) == 0);
    CHECK(waitpid(evil, &st, 0) == evil);
    CHECK(WIFSIGNALED(st) && WTERMSIG(st) == SIGKILL);
    close_fds(&s);
    passed("concurrent header rewrite");
}

/* ---- Disconnect: queued messages drain, then -32 ---- */

static void send_three(uint8_t *base) {
    rbt_ring_init(&ring, base);
    for (uint32_t i = 0; i < 3; i++) CHECK(send_seq(i) == (int64_t)length_of(i));
}

static void after_disconnect(uint8_t *base) {
    uint32_t tag = 0;
    rbt_ring_init(&ring, base);
    CHECK(send_seq(0) == -RBT_RING_EPIPE);
    CHECK(rbt_ring_wait(&ring, RBT_RING_WRITE) == -RBT_RING_EPIPE);
    CHECK(rbt_ring_wait(&ring, RBT_RING_READ | RBT_RING_WRITE) == RBT_RING_READ);
    for (uint32_t i = 0; i < 3; i++) CHECK(recv_seq(i) == 1);
    CHECK(rbt_ring_recv(&ring, &tag, in_buf, 16) == -RBT_RING_EPIPE);
    CHECK(rbt_ring_wait(&ring, RBT_RING_READ) == -RBT_RING_EPIPE);
}

static void test_disconnect(void) {
    shared s = make_ring(0);
    run(&s, 0, send_three, "send before disconnect");
    set_word(s.status_rw, 0, 1); /* the kernel's side of the status page */
    run(&s, 1, after_disconnect, "after disconnect");
    close_fds(&s);
    passed("disconnect drains then reports closed");
}

int main(void) {
    alarm(180); /* a hang kills the parent, and PDEATHSIG the endpoints */
    test_filter();
    test_roles();
    test_stream();
    test_backpressure();
    test_arguments();
    test_malicious();
    test_header_race();
    test_disconnect();
    puts("rbt_ring: all host tests passed");
    return 0;
}
