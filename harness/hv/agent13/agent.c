#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <grp.h>
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/inotify.h>
#include <sys/prctl.h>
#include <sys/signalfd.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <termios.h>
#include <unistd.h>

// Dedicated raw hvc0 stream, one request in flight, all integers LE.
// Frame: u32 payload size, then u8 opcode, u32 request ID, optional body.
// READY is just opcode 0, ID 0. Replies set bit 7 and add u8 status before
// the response body. Invalid framing ends the session rather than resyncing.
// GRANT body: u32 token, u8 slot, u8 direction, u16 maximum bytes. Tokens
// are strictly increasing per boot; PUT/GET/REVOKE name that exact token.
// PUT carries bytes, GET returns bytes. Transfer or revoke consumes a token.
// Reaping the app revokes any remaining grants without resetting the token
// high-water mark or modifying the clipboard or shared entries.
// STATUS/STOP return u8 state, u32 completed ticks, u8 exit, u8 reaped.
enum { MAX_BYTES = 1016, MAX_FRAME = 1029, HEADER = 4, REQUEST = 5, REPLY = 6 };
// WATCH, WAIT_PROGRESS (u32 previous count) and WATCH_DESKTOP are deferred
// replies. WATCH reports only the exchange file, never the clipboard.
// WATCH_DESKTOP returns u8 event: 1 text or 2 sensitive text from an explicit
// Ctrl+C, followed by its bytes, or 3 for Ctrl+V. DELIVER body: u32 request ID
// that returned event 3, then the approved text, or nothing to cancel. That ID
// works once and expires.
// With --paste (X11 only) those two are the only opcodes, and the agent has no
// shared files, app, or clipboard seed. Without it, those two are INVALID.
enum { LAUNCH = 1, STATUS, STOP, GRANT, PUT, GET, REVOKE, WATCH, WAIT_PROGRESS, WATCH_DESKTOP, DELIVER };
enum { OK, INVALID, DENIED, BUSY, NOT_RUNNING, IO };
enum { CLIPBOARD = 1, EXCHANGE, README };
enum { IN = 1, OUT };

#ifdef AGENT13_X11
#include "clipboard_x11.h"
#endif

struct grant {
    uint32_t token;
    uint16_t bound;
};

struct job {
    pid_t pid;
    int progress_fd;
    uint32_t progress;
    unsigned char exit_code;
    int reaped;
};

struct agent {
    struct grant grants[README][2];     // [slot - 1][direction - 1]
    uint32_t last_token;
    unsigned char clipboard[MAX_BYTES];
    size_t clipboard_size;
#ifdef AGENT13_X11
    struct xclipboard x;
#endif
    int shared[README - EXCHANGE + 1];
    int changes;
    int dirty;
    int null_fd;
    int paste;      // 1 with --paste, otherwise 0.
    struct job job;
};

static uint32_t get32(const unsigned char *p)
{
    return p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24;
}

static void put32(unsigned char *p, uint32_t word)
{
    for (int i = 0; i < 4; i++) {
        p[i] = (unsigned char)word;
        word >>= 8;
    }
}

static void collect_progress(struct job *j)
{
    uint32_t count;
    if (j->progress_fd < 0) return;
    for (;;) {
        ssize_t n = read(j->progress_fd, &count, sizeof count);
        if (n == sizeof count) j->progress = count;
        else if (n < 0 && (errno == EAGAIN || errno == EINTR)) {
            if (errno == EAGAIN) return;
        } else {
            close(j->progress_fd);
            j->progress_fd = -1;
            return;
        }
    }
}

static int collect_child(struct agent *a, int options)
{
    struct job *j = &a->job;
    collect_progress(j);
    if (!j->pid) return 0;
    int status;
    pid_t pid;
    do pid = waitpid(j->pid, &status, options); while (pid < 0 && errno == EINTR);
    if (pid < 0) return -1;
    if (!pid) return 0;
    collect_progress(j);
    j->pid = 0;
    j->reaped = 1;
    j->exit_code = WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
    memset(a->grants, 0, sizeof a->grants);
    return 0;
}

static int launch(struct agent *a)
{
    struct job *j = &a->job;
    if (j->pid) return BUSY;
    int pipefd[2];
    if (pipe2(pipefd, O_CLOEXEC) < 0) return IO;
    if (fcntl(pipefd[0], F_SETFL, O_NONBLOCK) < 0) {
        close(pipefd[0]);
        close(pipefd[1]);
        return IO;
    }
    pid_t pid = fork();
    if (pid == 0) {
        char *const argv[] = { "/agent13-app", NULL };
        char *const env[] = { NULL };
        sigset_t empty;
        sigemptyset(&empty);
        // No command, arguments, environment, tty, or file handle from the port.
        if (sigprocmask(SIG_SETMASK, &empty, NULL) == 0 &&
            dup2(a->null_fd, STDIN_FILENO) >= 0 && dup2(pipefd[1], STDOUT_FILENO) >= 0 &&
            dup2(a->null_fd, STDERR_FILENO) >= 0 &&
            setgroups(0, NULL) == 0 && setgid(65534) == 0 && setuid(65534) == 0 &&
            prctl(PR_SET_NO_NEW_PRIVS, 1L, 0L, 0L, 0L) == 0)
            execve(argv[0], argv, env);
        _exit(127);
    }
    close(pipefd[1]);
    if (pid < 0) {
        close(pipefd[0]);
        return IO;
    }
    *j = (struct job){ .pid = pid, .progress_fd = pipefd[0] };
    return OK;
}

static int stop(struct agent *a)
{
    pid_t pid = a->job.pid;
    if (!pid) return NOT_RUNNING;
    // The single allowlisted, unprivileged app has no handlers or descendants.
    if (kill(pid, SIGTERM) < 0 && errno != ESRCH) return IO;
    return collect_child(a, 0) == 0 ? OK : IO;
}

static int install_grant(struct agent *a, const unsigned char *p)
{
    uint32_t token = get32(p);
    unsigned slot = p[4], dir = p[5], bound = p[6] | p[7] << 8;
    if (slot < CLIPBOARD || slot > README || dir < IN || dir > OUT || !bound || bound > MAX_BYTES)
        return INVALID;
    if ((slot == README && dir == IN) || token <= a->last_token) return DENIED;
    struct grant *g = &a->grants[slot - 1][dir - 1];
    if (g->token) return BUSY;
    *g = (struct grant){ .token = token, .bound = bound };
    a->last_token = token;
    return OK;
}

static int write_file(int fd, const void *data, size_t len)
{
    return pwrite(fd, data, len, 0) == (ssize_t)len && ftruncate(fd, (off_t)len) == 0 ? OK : IO;
}

static int clipboard_put(struct agent *a, const unsigned char *data, size_t size)
{
#ifdef AGENT13_X11
    int code = clipboard_x11_own(&a->x, data, size);
    if (code != OK) return code;
#endif
    memcpy(a->clipboard, data, size);
    a->clipboard_size = size;
    return OK;
}

static int clipboard_get(struct agent *a, unsigned char *out, size_t bound, size_t *size)
{
#ifdef AGENT13_X11
    return clipboard_x11_get(&a->x, a->clipboard, a->clipboard_size, out, bound, size);
#else
    if (a->clipboard_size > bound) return DENIED;
    memcpy(out, a->clipboard, a->clipboard_size);
    *size = a->clipboard_size;
    return OK;
#endif
}

static int read_file(int fd, unsigned char *out, size_t bound, size_t *size)
{
    // One extra byte detects an oversized file even if a local client is
    // changing its length. The frame buffer reserves that byte.
    ssize_t count = pread(fd, out, bound + 1, 0);
    if (count < 0) return IO;
    if ((size_t)count > bound) return DENIED;
    *size = (size_t)count;
    return OK;
}

static int open_share(struct agent *a, const char *guest)
{
    // The directory and its two fixed entries live in this guest's initramfs.
    // No input frame can name a path or replace one of these descriptors.
    if (mkdir("/run/fsc-share", 0755) < 0) return -1;
    int root = open("/run/fsc-share", O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (root < 0) return -1;
    int flags = O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC;
    int exchange = openat(root, "exchange", flags | O_RDWR, 0666);
    int seed = openat(root, "readme", flags | O_WRONLY, 0444);
    char data[64];
    size_t len = snprintf(data, sizeof data, "agent13-guest-%s-file\n", guest);
    int ok = exchange >= 0 && seed >= 0 && fchmod(exchange, 0666) == 0 &&
             write_file(exchange, data, len) == OK;
    len = snprintf(data, sizeof data, "agent13-guest-%s-share\n", guest);
    if (ok) ok = write_file(seed, data, len) == OK;
    if (seed >= 0) close(seed);
    int readme = ok ? openat(root, "readme", O_RDONLY | O_NOFOLLOW | O_CLOEXEC) : -1;
    close(root);
    a->shared[0] = exchange;
    a->shared[README - EXCHANGE] = readme;
    return readme < 0 ? -1 : 0;
}

static int transfer(struct agent *a, unsigned op, const unsigned char *p, size_t n,
                    unsigned char *result, size_t *size)
{
    uint32_t token = get32(p);
    if (!token) return DENIED;
    for (int slot = CLIPBOARD; slot <= README; slot++) {
        for (int dir = IN; dir <= OUT; dir++) {
            struct grant *g = &a->grants[slot - 1][dir - 1];
            if (g->token != token) continue;
            int code = OK;
            if (op == PUT) {
                if (dir != IN || n > g->bound) return DENIED;
                code = slot == CLIPBOARD ? clipboard_put(a, p + 4, n)
                                         : write_file(a->shared[slot - EXCHANGE], p + 4, n);
            } else if (op == GET) {
                if (dir != OUT) return DENIED;
                code = slot == CLIPBOARD ? clipboard_get(a, result, g->bound, size)
                                         : read_file(a->shared[slot - EXCHANGE], result, g->bound, size);
            }
            if (code != OK) return code;
            g->token = 0;   // A successful operation consumes this grant.
            return OK;
        }
    }
    return DENIED;
}

// Each mode has its own opcodes; neither accepts the other's.
static int accepts(const struct agent *a, unsigned op)
{
    return a->paste == (op == WATCH_DESKTOP || op == DELIVER);
}

static size_t command(struct agent *a, const unsigned char *request, size_t len, unsigned char *out)
{
    const unsigned char *p = request + REQUEST;
    unsigned char *data = out + HEADER + REPLY;
    size_t n = len - REQUEST, size = 0;
    unsigned op = request[0];
    int code = INVALID;
    if (get32(request + 1) != 0 && accepts(a, op)) {
        switch (op) {
        case LAUNCH:
            if (n == 1) code = p[0] == 1 ? launch(a) : DENIED;
            break;
        case WATCH:
            if (n == 0) {
                a->dirty = 0;
                code = OK;
            }
            break;
        case STOP:
        case STATUS:
        case WAIT_PROGRESS:
            if (n != (op == WAIT_PROGRESS ? 4U : 0U)) break;
            code = op == STOP ? stop(a) : OK;
            if (code == OK) {
                struct job *j = &a->job;
                data[0] = j->pid ? 1 : j->reaped ? 2 : 0;
                put32(data + 1, j->progress);
                data[5] = j->exit_code;
                data[6] = j->reaped;
                size = 7;
            }
            break;
        case GRANT:
            if (n == 8) code = install_grant(a, p);
            break;
        case PUT:
            if (n >= 4 && n <= 4 + MAX_BYTES) code = transfer(a, op, p, n - 4, data, &size);
            break;
        case GET:
        case REVOKE:
            if (n == 4) code = transfer(a, op, p, 0, data, &size);
            break;
#ifdef AGENT13_X11
        case WATCH_DESKTOP:
            if (n != 0) break;
            code = a->x.grabbed ? OK : IO;
            if (code != OK) break;
            size = clipboard_x11_report(&a->x, get32(request + 1), data);
            if (!size) code = IO;   // There is no file event in this mode.
            break;
        case DELIVER:
            if (n >= 4 && n <= 4 + MAX_BYTES) code = clipboard_x11_deliver(&a->x, get32(p), p + 4, n - 4);
            break;
#endif
        }
    }
    put32(out, REPLY + size);
    out[HEADER] = op | 0x80;
    memcpy(out + HEADER + 1, request + 1, 4);
    out[HEADER + REQUEST] = code;
    return HEADER + REPLY + size;
}

static int defers(struct agent *a, const unsigned char *request, size_t len)
{
    if (!get32(request + 1) || !accepts(a, request[0])) return 0;
    switch (request[0]) {
    case WATCH: return len == REQUEST;
    case WAIT_PROGRESS: return len == REQUEST + 4;
#ifdef AGENT13_X11
    case WATCH_DESKTOP: return len == REQUEST && clipboard_x11_watch(&a->x);
#endif
    }
    return 0;
}

static int serve(struct agent *a, int tty, int signals)
{
    unsigned char in[HEADER + MAX_FRAME], out[HEADER + REPLY + MAX_BYTES + 1] = { REQUEST };
    size_t have = 0, need = HEADER, sent = 0, pending = HEADER + REQUEST;
    int deferred = 0;
    for (;;) {
        if (collect_child(a, WNOHANG) < 0) return -1;
        int wait = -1;
#ifdef AGENT13_X11
        clipboard_x11_dispatch(&a->x, a->clipboard, a->clipboard_size);
        wait = clipboard_x11_timeout(&a->x);
#endif
        int ready = deferred && a->dirty;
        if (deferred == WAIT_PROGRESS)
            ready = !a->job.pid || a->job.progress > get32(in + HEADER + REQUEST);
#ifdef AGENT13_X11
        if (deferred == WATCH_DESKTOP) ready |= clipboard_x11_ready(&a->x);
#endif
        if (ready) {
            pending = command(a, in + HEADER, deferred == WAIT_PROGRESS ? REQUEST + 4 : REQUEST, out);
            deferred = 0;
        }
        struct pollfd fds[] = {
            { .fd = tty, .events = deferred ? 0 : pending ? POLLOUT : POLLIN },
            { .fd = signals, .events = POLLIN },
            { .fd = a->job.progress_fd, .events = POLLIN },
            { .fd = a->changes, .events = POLLIN },
#ifdef AGENT13_X11
            { .fd = ConnectionNumber(a->x.display), .events = POLLIN },
#endif
        };
        if (poll(fds, sizeof fds / sizeof fds[0], wait) < 0) {
            if (errno == EINTR) continue;
            return -1;
        }
        if (fds[1].revents & POLLIN) {
            struct signalfd_siginfo s;
            if (read(signals, &s, sizeof s) != sizeof s) return -1;
            if (s.ssi_signo != SIGCHLD) return 0;
            // Reap before honoring a request from the same poll wakeup.
            continue;
        }
        if (fds[3].revents & POLLIN) {
            unsigned char events[4096];
            ssize_t n = read(a->changes, events, sizeof events);
            if (n < 0 && errno != EINTR && errno != EAGAIN) return -1;
            if (n > 0) a->dirty = 1;
        }
        if (fds[0].revents & (POLLHUP | POLLERR | POLLNVAL)) return -1;
        if (fds[0].revents & POLLOUT) {
            ssize_t n = write(tty, out + sent, pending - sent);
            if (n < 0 && errno != EINTR && errno != EAGAIN) return -1;
            if (n > 0 && (sent += n) == pending) {
                sent = pending = 0;
                explicit_bzero(out, sizeof out);    // May hold clipboard text.
            }
        } else if (fds[0].revents & POLLIN) {
            ssize_t n = read(tty, in + have, need - have);
            if (n <= 0) {
                if (n < 0 && (errno == EINTR || errno == EAGAIN)) continue;
                return -1;
            }
            have += n;
            if (have < need) continue;
            if (need == HEADER) {
                uint32_t payload = get32(in);
                if (payload < REQUEST || payload > MAX_FRAME) return -1;
                need += payload;
            } else {
                if (defers(a, in + HEADER, need - HEADER)) deferred = in[HEADER];
                else {
                    pending = command(a, in + HEADER, need - HEADER, out);
                    explicit_bzero(in, sizeof in);
                }
                have = 0;
                need = HEADER;
            }
        }
    }
}

int main(int argc, char **argv)
{
    int paste = 0;
#ifdef AGENT13_X11
    paste = argc == 3 && !strcmp(argv[2], "--paste");
#endif
    if (argc != 2 + paste || (strcmp(argv[1], "0") && strcmp(argv[1], "1"))) return 2;
    sigset_t mask;
    sigemptyset(&mask);
    sigaddset(&mask, SIGCHLD);
    sigaddset(&mask, SIGTERM);
    sigaddset(&mask, SIGHUP);
    if (sigprocmask(SIG_BLOCK, &mask, NULL) < 0) return 1;
    int signals = signalfd(-1, &mask, SFD_CLOEXEC | SFD_NONBLOCK);
    int tty = open("/dev/hvc0", O_RDWR | O_NONBLOCK | O_NOCTTY | O_CLOEXEC);
    // Unused descriptors stay -1: poll ignores them, where 0 would be stdin.
    struct agent a = {
        .shared = { -1, -1 },
        .changes = -1,
        .null_fd = paste ? -1 : open("/dev/null", O_RDWR | O_CLOEXEC),
        .paste = paste,
        .job = { .progress_fd = -1 },
    };
    struct termios attrs;
    if (signals < 0 || tty < 0 || tcgetattr(tty, &attrs) < 0) return 1;
    if (!paste && (a.null_fd < 0 || open_share(&a, argv[1]) < 0)) return 1;
#ifdef AGENT13_X11
    if (!clipboard_x11_open(&a.x)) return 1;
#endif
    cfmakeraw(&attrs);
    attrs.c_cc[VMIN] = 1;
    attrs.c_cc[VTIME] = 0;
    if (tcsetattr(tty, TCSAFLUSH, &attrs) < 0) return 1;
    if (!paste) {
        char seed[32];
        size_t len = snprintf(seed, sizeof seed, "agent13-guest-%s-clipboard\n", argv[1]);
        if (clipboard_put(&a, (const unsigned char *)seed, len) != OK) return 1;
        a.changes = inotify_init1(IN_CLOEXEC | IN_NONBLOCK);
        if (a.changes < 0 || inotify_add_watch(a.changes, "/run/fsc-share/exchange", IN_MODIFY | IN_CLOSE_WRITE) < 0)
            return 1;
        a.dirty = 1; // Initial synchronization after the host subscribes.
    }
    int rc = serve(&a, tty, signals);
#ifdef AGENT13_X11
    clipboard_x11_drop(&a.x);   // Do not leave the guest keyboard frozen.
#endif
    if (a.job.pid && stop(&a) != OK) return 1;
    return rc != 0;
}
