/*
 * mesa_init.c - one-shot PID 1 launcher for the diskless, unnetworked Linux
 * Mesa probe VM. It contains no Android.
 *
 * Runs the packaged /new/probe once, unprivileged, with only the VM's own
 * virtio-gpu render node, and relays its output to the kernel log. The host
 * judges the rendering result; nothing here interprets it. Any failure powers
 * the VM off. After success the VM idles until the host retires it.
 *
 * Build: cc -DRBT_VIRGL=1 -std=c11 -Wall -Wextra -Werror -O2 -static \
 *           mesa_init.c -o init
 */

#include "boot.h"

#ifndef RBT_VIRGL
#error "mesa_init.c requires -DRBT_VIRGL=1"
#endif

#include <grp.h>
#include <poll.h>
#include <stdbool.h>
#include <sys/prctl.h>
#include <sys/wait.h>

#define PROBE_PATH   "/probe"
#define CAPSULE_MS   90000  /* from PID 1 start to the reaped probe */
#define MAX_LINE     512    /* bytes, without the newline */
#define MAX_LINES    256
#define MAX_DEBUG    10     /* the /dev/kmsg burst of one open file */
#define KEEP_DEBUG   3      /* of those, held for two DRM and one EGL record */

static int debug_fd = -1;

static int time_left(long long deadline) {
    long long left = deadline - now_ms();
    if (left <= 0) {
        die("wait", PROBE_PATH, ETIMEDOUT);
    }
    return (int)left;
}

static void check_payload(void) {
    struct stat st = need("/new", S_IFDIR);

    if (st.st_uid != 0 || (st.st_mode & 07777) != 0755) {
        die("ownership or mode", "/new", 0);
    }
    st = need("/new" PROBE_PATH, S_IFREG);
    if (st.st_uid != 0 || st.st_size == 0 || (st.st_mode & 07022) != 0 ||
        (st.st_mode & 0001) == 0) {
        die("ownership, mode or size", "/new" PROBE_PATH, 0);
    }
}

static void setup_filesystems(void) {
    static const char private_opts[] =
        "mode=0700,uid=5900,gid=5900,size=16m,nr_inodes=1024";
    static const struct {
        const char *path;
        unsigned int minor;
    } nodes[] = {
        { "/new/dev/null", 3 }, { "/new/dev/zero", 5 }, { "/new/dev/urandom", 9 },
    };
    size_t i;

    _Static_assert(HOST_ID == 5900, "update private_opts");
    make_dir("/new/proc", 0755);
    make_dir("/new/sys", 0755);
    make_dir("/new/dev", 0755);
    make_dir("/new/tmp", 0755);
    do_mount("proc", "/new/proc", "proc", MS_RDONLY | NO_SUID_DEV_EXEC, NULL);
    do_mount("sysfs", "/new/sys", "sysfs", MS_RDONLY | NO_SUID_DEV_EXEC, NULL);
    do_mount("tmpfs", "/new/tmp", "tmpfs", NO_SUID_DEV_EXEC, private_opts);

    do_mount("tmpfs", "/new/dev", "tmpfs", MS_NOSUID | MS_NOEXEC,
             "mode=0755,size=64k,nr_inodes=32");
    for (i = 0; i < sizeof(nodes) / sizeof(nodes[0]); i++) {
        if (mknod(nodes[i].path, S_IFCHR | 0666,
                  makedev(1, nodes[i].minor)) != 0) {
            die("mknod", nodes[i].path, errno);
        }
    }
    make_dir("/new/dev/shm", 0700);
    do_mount("tmpfs", "/new/dev/shm", "tmpfs", NO_SUID_DEV_EXEC, private_opts);
    expose_render_node(0600, HOST_ID, HOST_ID);
}

/* PID 1 keeps its console and kmsg descriptors; no path leads to them. */
static void enter_root(void) {
    if (umount2("/dev", MNT_DETACH) != 0) {
        die("detach", "/dev", errno);
    }
    if (chdir("/new") != 0) {
        die("chdir", "/new", errno);
    }
    if (chroot(".") != 0) {
        die("chroot", "/new", errno);
    }
    if (chdir("/") != 0) {
        die("chdir", "/", errno);
    }
}

/*
 * Child side: must never return and never call die(), which powers off. Errors
 * go down the pipe, and the exit status makes PID 1 fail.
 */
static _Noreturn void exec_probe(int out) {
    char *const argv[] = { PROBE_PATH, NULL };
    char *const envp[] = { NULL };
    int null_fd;

    if (dup2(out, STDOUT_FILENO) < 0 || dup2(out, STDERR_FILENO) < 0) {
        _exit(126);
    }
    (void)umask(077);
    null_fd = open("/dev/null", O_RDONLY | O_CLOEXEC);
    if (null_fd >= 0 && dup2(null_fd, STDIN_FILENO) >= 0 &&
        syscall(SYS_close_range, 3U, ~0U, 0U) == 0 && setsid() >= 0 &&
        setgroups(0, NULL) == 0 &&
        setresgid(HOST_ID, HOST_ID, HOST_ID) == 0 &&
        setresuid(HOST_ID, HOST_ID, HOST_ID) == 0 &&
        prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) == 0) {
        execve(PROBE_PATH, argv, envp);
    }
    (void)dprintf(STDERR_FILENO, "launch: %s\n", strerror(errno));
    _exit(127);
}

/* One write per record. The priority is always ours, never the probe's. */
static void relay(int fd, const char *prefix, const char *line) {
    char record[MAX_LINE + 32];
    int len = snprintf(record, sizeof(record), "<4>%s%s\n", prefix, line);
    ssize_t n;

    if (len < 0 || (size_t)len >= sizeof(record)) {
        die("format", "probe record", 0);
    }
    n = write(fd, record, (size_t)len);
    if (n != (ssize_t)len) {
        die("write", "/dev/kmsg", n < 0 ? errno : EIO);
    }
}

/*
 * Relay a noncritical line, or drop it once the budget is spent. All such lines
 * share one burst on debug_fd; only preferred ones may use the last KEEP_DEBUG.
 */
static void relay_debug(const char *line, bool preferred) {
    static int total;
    static int ordinary;

    if (total >= MAX_DEBUG ||
        (!preferred && ordinary >= MAX_DEBUG - KEEP_DEBUG)) {
        return;
    }
    total++;
    if (!preferred) {
        ordinary++;
    }
    relay(debug_fd, "mesa-probe: ", line);
}

/*
 * Forward each marker at most once, and only one verdict: with the four
 * launcher gates that is at most 8 records on gate_fd, below its burst of 10.
 * The listed diagnostics may repeat, but go only to debug_fd and never count as
 * a marker. Our own tags are refused anywhere else, so no other line can
 * imitate a gate or marker. Returns true for the FAIL verdict.
 */
static bool handle_line(const char *line) {
    static const char *const markers[] = {
        "RBT-MESA GL_RENDERER=", "RBT-MESA GL_VERSION=", "RBT-MESA READBACK ",
        "RBT-MESA PASS ", "RBT-MESA FAIL ",
    };
    static const struct {
        const char *prefix;
        bool preferred;
    } diagnostics[] = {
        { "RBT-MESA DRM ", true }, { "RBT-MESA EGL version=", true },
        { "RBT-MESA STAGE ", false }, { "RBT-MESA mismatch ", false },
    };
    enum { PASS = 3, FAIL = 4 };
    static unsigned int seen;
    const char *tag = strstr(line, "RBT-MESA");
    size_t d;
    int i;

    if (strstr(line, "rbt-android:") != NULL) {
        die("probe output", "forged gate", 0);
    }
    if (tag == NULL) {
        relay_debug(line, false);
        return false;
    }
    if (tag != line || strstr(line + 1, "RBT-MESA") != NULL) {
        die("probe output", "misplaced marker", 0);
    }
    for (i = 0; i <= FAIL; i++) {
        if (strncmp(line, markers[i], strlen(markers[i])) == 0) {
            unsigned int bit = 1U << (i == FAIL ? PASS : i);
            if ((seen & bit) != 0) {
                die("probe output", "repeated marker", 0);
            }
            seen |= bit;
            relay(gate_fd, "", line);
            return i == FAIL;
        }
    }
    for (d = 0; d < sizeof(diagnostics) / sizeof(diagnostics[0]); d++) {
        if (strncmp(line, diagnostics[d].prefix,
                    strlen(diagnostics[d].prefix)) == 0) {
            relay_debug(line, diagnostics[d].preferred);
            return false;
        }
    }
    die("probe output", "unknown marker", 0);
}

/* Relay complete printable ASCII lines until every writer has closed the pipe. */
static bool drain(int fd, long long deadline) {
    struct pollfd pfd = { .fd = fd, .events = POLLIN };
    char line[MAX_LINE + 1];
    char chunk[4096];
    size_t used = 0;
    int lines = 0;
    bool failed = false;

    for (;;) {
        ssize_t n;
        ssize_t i;
        int rc = poll(&pfd, 1, time_left(deadline));

        if (rc < 0 && errno != EINTR) {
            die("poll", PROBE_PATH, errno);
        }
        if (rc <= 0) {
            continue;
        }
        n = read(fd, chunk, sizeof(chunk));
        if (n < 0) {
            die("read", PROBE_PATH, errno);
        }
        if (n == 0) {
            break;
        }
        for (i = 0; i < n; i++) {
            char c = chunk[i];

            if (c == '\n') {
                if (++lines > MAX_LINES) {
                    die("probe output", "too many lines", 0);
                }
                line[used] = '\0';
                used = 0;
                if (handle_line(line)) {
                    failed = true;
                }
            } else if (c < ' ' || c > '~') {
                die("probe output", "unprintable byte", 0);
            } else if (used == MAX_LINE) {
                die("probe output", "line too long", 0);
            } else {
                line[used++] = c;
            }
        }
    }
    if (used != 0) {
        die("probe output", "unterminated line", 0);
    }
    return failed;
}

static void reap(pid_t pid, long long deadline) {
    const struct timespec delay = { .tv_sec = 0, .tv_nsec = 20 * 1000000L };
    char what[32];
    int status = 0;
    pid_t rc;

    while ((rc = waitpid(pid, &status, WNOHANG)) == 0) {
        (void)time_left(deadline);
        (void)nanosleep(&delay, NULL);
    }
    if (rc != pid) {
        die("waitpid", PROBE_PATH, errno);
    }
    if (WIFSIGNALED(status)) {
        (void)snprintf(what, sizeof(what), "signal %d", WTERMSIG(status));
        die("/probe killed", what, 0);
    }
    if (!WIFEXITED(status) || WEXITSTATUS(status) != 0) {
        (void)snprintf(what, sizeof(what), "status %d", WEXITSTATUS(status));
        die("/probe exited", what, 0);
    }

    /* Orphans are reparented to PID 1: none may outlive the probe. */
    do {
        rc = waitpid(-1, NULL, WNOHANG);
    } while (rc > 0);
    if (rc == 0) {
        die("leftover process", PROBE_PATH, 0);
    }
    if (errno != ECHILD) {
        die("waitpid", "orphans", errno);
    }
}

static void run_probe(long long deadline) {
    bool failed;
    int fds[2];
    pid_t pid;

    if (pipe2(fds, O_CLOEXEC) != 0) {
        die("pipe2", PROBE_PATH, errno);
    }
    GATE("exec /probe");
    pid = fork();
    if (pid < 0) {
        die("fork", PROBE_PATH, errno);
    }
    if (pid == 0) {
        exec_probe(fds[1]);
    }
    /* Our copy of the write end would hide end of file. */
    if (close(fds[1]) != 0) {
        die("close", "probe pipe", errno);
    }
    failed = drain(fds[0], deadline);
    reap(pid, deadline);
    if (failed) {
        die("exit status 0 after FAIL", PROBE_PATH, 0);
    }
    GATE("/probe exited 0");
}

int main(void) {
    long long deadline;

    if (getpid() != 1) {
        LOG("refusing to run: not PID 1\n");
        return 1;
    }
    (void)umask(0);
    setup_console();
    deadline = now_ms() + CAPSULE_MS;
    open_gates();
    debug_fd = open("/dev/kmsg", O_WRONLY | O_CLOEXEC);
    if (debug_fd < 0) {
        die("open", "/dev/kmsg", errno);
    }
    do_mount(NULL, "/", NULL, MS_REC | MS_PRIVATE, NULL);

    check_payload();
    load_modules();
    setup_filesystems();
    enter_root();
    run_probe(deadline);

    for (;;) {
        (void)pause();
    }
}
