/* Verification program exercising the standard POSIX header facade under
 * user/libc/include/ in both hosted (-O2 / ASan+UBSan) and freestanding
 * (tools/rbt-posix-sdk/rbt-cc) builds.
 *
 * Uses zero <stdio.h> / <stdlib.h> / <assert.h> so the exact same source
 * cross-compiles to a strict-W^X ring-3 ET_EXEC ELF64 via rbt-cc.
 */
#include <arpa/inet.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <netdb.h>
#include <netinet/in.h>
#include <poll.h>
#include <pthread.h>
#include <signal.h>
#include <sys/epoll.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>

/* Large contexts live in .bss to stay well within ring-3 stack limits. */
static rbt_posix_ctx_t     g_posix_ctx;
static rbt_posix_sig_ctx_t g_sig_ctx;
static rbt_dl_ctx_t        g_dl_ctx;

static volatile int g_sig_caught;
static volatile int g_sig_last;

/* --------------------------------------------------------------------------
 * Minimal mock PAL signal ops (works identically hosted & freestanding).
 * -------------------------------------------------------------------------- */
static int mock_reg_sig(void *user, int32_t sig, rbt_pal_sigaction_handler_t handler,
                        uint64_t flags, uint64_t mask, rbt_pal_sigrestorer_t restorer) {
    (void)user;
    (void)sig;
    (void)handler;
    (void)flags;
    (void)mask;
    (void)restorer;
    return 0;
}

static int mock_sigreturn(void *user, const rbt_ucontext_t *uctx) {
    (void)user;
    (void)uctx;
    return 0;
}

static int mock_thread_sig(void *user, int64_t target_tid, int32_t sig) {
    (void)user;
    (void)target_tid;
    (void)sig;
    return 0;
}

static int *mock_get_errno(void *user) {
    (void)user;
    return &errno;
}

static const rbt_sig_pal_ops_t g_mock_sig_ops = {
    .user                 = NULL,
    .register_sig_handler = mock_reg_sig,
    .sigreturn            = mock_sigreturn,
    .thread_signal        = mock_thread_sig,
    .get_errno            = mock_get_errno,
};

/* --------------------------------------------------------------------------
 * Minimal stub rbt_dl_ops_t so traversal rejection runs with zero host FS.
 * -------------------------------------------------------------------------- */
static int stub_open_lib(void *ctx, const char *soname,
                         uint64_t *out_size, uint64_t *out_handle) {
    (void)ctx;
    (void)soname;
    (void)out_size;
    (void)out_handle;
    return RBT_DL_ERR_NOENT;
}

static int stub_read_lib(void *ctx, uint64_t handle, uint64_t offset,
                         void *dst, size_t len) {
    (void)ctx;
    (void)handle;
    (void)offset;
    (void)dst;
    (void)len;
    return RBT_DL_ERR_NOENT;
}

static int stub_close_lib(void *ctx, uint64_t handle) {
    (void)ctx;
    (void)handle;
    return 0;
}

static int stub_alloc_dual(void *ctx, uint64_t page_count,
                           uint64_t *out_region_id, uint64_t *out_rx_va) {
    (void)ctx;
    (void)page_count;
    (void)out_region_id;
    (void)out_rx_va;
    return RBT_DL_ERR_NOMEM;
}

static int stub_write_dual(void *ctx, uint64_t region_id, uint64_t offset,
                           const void *src, size_t len) {
    (void)ctx;
    (void)region_id;
    (void)offset;
    (void)src;
    (void)len;
    return RBT_DL_ERR_INVAL;
}

static int stub_seal_rx(void *ctx, uint64_t region_id) {
    (void)ctx;
    (void)region_id;
    return RBT_DL_ERR_INVAL;
}

static int stub_alloc_data(void *ctx, uint64_t page_count, uint64_t *out_va) {
    (void)ctx;
    (void)page_count;
    (void)out_va;
    return RBT_DL_ERR_NOMEM;
}

static int stub_free_data(void *ctx, uint64_t va, uint64_t page_count) {
    (void)ctx;
    (void)va;
    (void)page_count;
    return 0;
}

static void on_sigusr1(int signo) {
    g_sig_last = signo;
    g_sig_caught++;
}

static int str_eq(const char *a, const char *b) {
    size_t i = 0U;
    while (a[i] != '\0' && b[i] != '\0') {
        if (a[i] != b[i]) {
            return 0;
        }
        i++;
    }
    return a[i] == b[i];
}

static int test_unbound_fail_closed(void) {
    char buf[16];
    struct stat st;
    int pfd[2];
    struct pollfd pf;
    struct addrinfo *res = NULL;
    struct sigaction sa;
    sigset_t ss;
    pthread_mutex_t mtx = PTHREAD_MUTEX_INITIALIZER;
    pthread_t thr;

    rbt_posix_global_reset();

    errno = 0;
    if (open("/tmp/nope", O_CREAT | O_RDWR, 0644) != -1 || errno != EACCES) return 10;
    errno = 0;
    if (write(STDOUT_FILENO, "x", 1) != -1 || errno != EACCES) return 11;
    errno = 0;
    if (read(STDIN_FILENO, buf, sizeof(buf)) != -1 || errno != EACCES) return 12;
    errno = 0;
    if (lseek(0, 0, SEEK_SET) != (off_t)-1 || errno != EACCES) return 13;
    errno = 0;
    if (fstat(0, &st) != -1 || errno != EACCES) return 14;
    errno = 0;
    if (close(0) != -1 || errno != EACCES) return 15;
    errno = 0;
    if (pipe(pfd) != -1 || errno != EACCES) return 16;
    pf.fd = 0;
    pf.events = POLLIN;
    pf.revents = 0;
    errno = 0;
    if (poll(&pf, 1, 0) != -1 || errno != EACCES) return 17;
    errno = 0;
    if (epoll_create1(0) != -1 || errno != EACCES) return 18;
    errno = 0;
    if (fork() != -1 || errno != ENOSYS) return 19;

    errno = 0;
    if (socket(AF_INET, SOCK_STREAM, IPPROTO_TCP) != -1 || errno != EACCES) return 20;
    errno = 0;
    if (getaddrinfo("example.com", "80", NULL, &res) != EAI_SYSTEM || errno != EACCES) return 21;

    sa.sa_handler = on_sigusr1;
    sa.sa_sigaction = NULL;
    (void)sigemptyset(&sa.sa_mask);
    sa.sa_flags = 0;
    sa.sa_restorer = NULL;
    errno = 0;
    if (sigaction(SIGUSR1, &sa, NULL) != -1 || errno != EACCES) return 22;
    (void)sigemptyset(&ss);
    errno = 0;
    if (sigprocmask(SIG_BLOCK, &ss, NULL) != -1 || errno != EACCES) return 23;
    errno = 0;
    if (raise(SIGUSR1) != -1 || errno != EACCES) return 24;

    errno = 0;
    if (dlopen("libfoo.so", RTLD_NOW) != NULL || errno != EACCES) return 25;
    if (dlerror() == NULL) return 26;
    if (dlerror() != NULL) return 27;

    errno = 0;
    if (dlsym(NULL, "sym") != NULL || errno != EACCES) return 28;
    if (dlerror() == NULL) return 29;

    errno = 0;
    if (dlclose(NULL) != -1 || errno != EACCES) return 30;
    if (dlerror() == NULL) return 31;

    if (pthread_mutex_lock(&mtx) != EACCES) return 32;
    if (pthread_create(&thr, NULL, NULL, NULL) != EACCES) return 33;

    return 0;
}

static int test_net_helpers_and_fail_closed(void) {
    struct in_addr in4;
    struct in6_addr in6;
    char text[INET6_ADDRSTRLEN];

    if (inet_pton(AF_INET, "127.0.0.1", &in4) != 1) return 40;
    if (ntohl(in4.s_addr) != INADDR_LOOPBACK) return 41;
    if (inet_ntop(AF_INET, &in4, text, (socklen_t)sizeof(text)) != text) return 42;
    if (!str_eq(text, "127.0.0.1")) return 43;
    if (inet_pton(AF_INET, "999.0.0.1", &in4) != 0) return 44;

    if (inet_pton(AF_INET6, "::1", &in6) != 1) return 45;
    if (inet_ntop(AF_INET6, &in6, text, (socklen_t)sizeof(text)) != text) return 46;
    if (!str_eq(text, "::1")) return 47;

    if (ntohs(htons(0x1234U)) != 0x1234U) return 48;

    errno = 0;
    if (socket(AF_INET, SOCK_STREAM, 0) != -1 || errno != EACCES) return 49;
    return 0;
}

static int test_fs_pipe_poll_epoll(void) {
    if (rbt_posix_init(&g_posix_ctx, NULL) != 0) return 50;
    if (rbt_vfs_mount_tmpfs(&g_posix_ctx, "/tmp", 64U * 1024U) != 0) return 51;
    rbt_posix_set_process_ctx(&g_posix_ctx);

    /* fork() must remain -1/ENOSYS even when process context is bound. */
    errno = 0;
    if (fork() != -1 || errno != ENOSYS) return 52;

    int fd = open("/tmp/hello.txt", O_CREAT | O_RDWR | O_TRUNC, 0644);
    if (fd < 0) return 53;

    static const char msg[] = "posix-facade-ok";
    const size_t msg_len = sizeof(msg) - 1U;
    if (write(fd, msg, msg_len) != (ssize_t)msg_len) return 54;
    if (lseek(fd, 0, SEEK_SET) != 0) return 55;

    char buf[32];
    if (read(fd, buf, sizeof(buf)) != (ssize_t)msg_len) return 56;
    if (memcmp(buf, msg, msg_len) != 0) return 57;

    struct stat st;
    if (fstat(fd, &st) != 0) return 58;
    if (!S_ISREG(st.st_mode) || st.st_size != (off_t)msg_len) return 59;
    if (stat("/tmp/hello.txt", &st) != 0) return 60;
    if (!S_ISREG(st.st_mode) || st.st_size != (off_t)msg_len) return 61;
    if (fcntl(fd, F_GETFL) < 0) return 62;
    if (close(fd) != 0) return 63;
    if (unlink("/tmp/hello.txt") != 0) return 64;

    int pfd[2];
    if (pipe(pfd) != 0) return 65;
    if (write(pfd[1], "ping", 4) != 4) return 66;

    struct pollfd pf;
    pf.fd = pfd[0];
    pf.events = POLLIN;
    pf.revents = 0;
    if (poll(&pf, 1, 0) != 1 || (pf.revents & POLLIN) == 0) return 67;

    int epfd = epoll_create1(EPOLL_CLOEXEC);
    if (epfd < 0) return 68;
    struct epoll_event ev;
    ev.events = EPOLLIN;
    ev.data.fd = pfd[0];
    if (epoll_ctl(epfd, EPOLL_CTL_ADD, pfd[0], &ev) != 0) return 69;

    struct epoll_event out_ev;
    if (epoll_wait(epfd, &out_ev, 1, 0) != 1) return 70;
    if ((out_ev.events & EPOLLIN) == 0 || out_ev.data.fd != pfd[0]) return 71;

    char pbuf[8];
    if (read(pfd[0], pbuf, 4) != 4 || memcmp(pbuf, "ping", 4) != 0) return 72;
    if (close(epfd) != 0 || close(pfd[0]) != 0 || close(pfd[1]) != 0) return 73;

    return 0;
}

static int test_signals(void) {
    rbt_posix_sig_cfg_t cfg = {
        .pal               = &g_mock_sig_ops,
        .kernel_trampoline = NULL,
        .self_tid          = 1,
        .auto_sigreturn    = false,
    };
    if (rbt_posix_sig_init(&g_sig_ctx, &cfg) != 0) return 80;
    rbt_posix_set_sig_ctx(&g_sig_ctx);

    sigset_t set;
    sigset_t pend;
    if (sigemptyset(&set) != 0) return 81;
    if (sigaddset(&set, SIGUSR1) != 0) return 82;
    if (sigismember(&set, SIGUSR1) != 1) return 83;

    struct sigaction act;
    act.sa_handler = on_sigusr1;
    act.sa_sigaction = NULL;
    (void)sigemptyset(&act.sa_mask);
    act.sa_flags = SA_RESTART;
    act.sa_restorer = NULL;
    if (sigaction(SIGUSR1, &act, NULL) != 0) return 84;

    errno = 0;
    if (sigaction(SIGKILL, &act, NULL) != -1 || errno != EINVAL) return 85;

    g_sig_caught = 0;
    g_sig_last = 0;
    if (sigprocmask(SIG_BLOCK, &set, NULL) != 0) return 86;
    if (raise(SIGUSR1) != 0) return 87;
    if (g_sig_caught != 0) return 88;
    if (sigpending(&pend) != 0 || sigismember(&pend, SIGUSR1) != 1) return 89;

    if (sigprocmask(SIG_UNBLOCK, &set, NULL) != 0) return 90;
    if (g_sig_caught != 1 || g_sig_last != SIGUSR1) return 91;
    if (sigpending(&pend) != 0 || sigismember(&pend, SIGUSR1) != 0) return 92;

    return 0;
}

static int test_dl_traversal_rejection(void) {
    rbt_dl_ops_t ops;
    (void)memset(&ops, 0, sizeof(ops));
    ops.open_lib        = stub_open_lib;
    ops.read_lib        = stub_read_lib;
    ops.close_lib       = stub_close_lib;
    ops.alloc_dual_code = stub_alloc_dual;
    ops.write_dual_code = stub_write_dual;
    ops.seal_code_rx    = stub_seal_rx;
    ops.alloc_data      = stub_alloc_data;
    ops.free_data       = stub_free_data;

    if (rbt_dl_init(&g_dl_ctx, &ops, NULL, 0U) != RBT_DL_OK) return 100;
    rbt_posix_set_dl_ctx(&g_dl_ctx);

    static const char *const bad_names[] = {
        "../escape.so",
        "/etc/passwd",
        "sub//dup.so",
        "./dot.so",
        "",
        NULL,
    };
    for (size_t i = 0U; i < sizeof(bad_names) / sizeof(bad_names[0]); i++) {
        if (dlopen(bad_names[i], RTLD_NOW) != NULL) return 101;
        if (dlerror() == NULL) return 102;
        if (dlerror() != NULL) return 103;
    }
    return 0;
}

int main(void) {
    int rc = test_unbound_fail_closed();
    if (rc != 0) return rc;

    rc = test_net_helpers_and_fail_closed();
    if (rc != 0) return rc;

    rc = test_fs_pipe_poll_epoll();
    if (rc != 0) return rc;

    rc = test_signals();
    if (rc != 0) return rc;

    rc = test_dl_traversal_rejection();
    if (rc != 0) return rc;

    /* Ensure net remains fail-closed even when other contexts are bound. */
    errno = 0;
    if (socket(AF_INET, SOCK_STREAM, IPPROTO_TCP) != -1 || errno != EACCES) {
        return 110;
    }

    rbt_posix_global_reset();
    rbt_posix_destroy(&g_posix_ctx);
    return 0;
}
