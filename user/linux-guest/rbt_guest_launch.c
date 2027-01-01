/* One guest session, independent of VM role. The X socket is an activation
 * socket: only satellite's Xwayland child accepts the queued connection. */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/signalfd.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

static sigset_t original_mask;

static pid_t spawn(char *const argv[], int ready, int listener) {
    pid_t pid = fork();
    if (pid == 0) {
        if (setpgid(0, 0) < 0 || sigprocmask(SIG_SETMASK, &original_mask, NULL) < 0 ||
            (ready >= 0 && dup2(ready, STDOUT_FILENO) < 0) ||
            (listener >= 0 && fcntl(listener, F_SETFD, 0) < 0)) {
            perror("rbt-guest-launch: child setup");
            _exit(126);
        }
        execvp(argv[0], argv);
        perror(argv[0]);
        _exit(127);
    }
    if (pid < 0) perror("fork");
    else (void)setpgid(pid, pid);
    return pid;
}

static int listen_x11(struct sockaddr_un *addr) {
    if (mkdir("/tmp/.X11-unix", 01777) < 0 && errno != EEXIST) return -1;
    int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return -1;
    /* Never remove somebody else's display, even on startup failure. */
    if (bind(fd, (struct sockaddr *)addr, sizeof(*addr)) < 0) {
        close(fd);
        return -1;
    }
    if (chmod(addr->sun_path, 0600) < 0 || listen(fd, 32) < 0) {
        unlink(addr->sun_path);
        close(fd);
        return -1;
    }
    return fd;
}

int main(int argc, char **argv) {
    const char *runtime = getenv("XDG_RUNTIME_DIR");
    const char *host = NULL;
    const char *number = NULL;
    int i = 1;
    while (i < argc && strcmp(argv[i], "--") != 0) {
        if (!strcmp(argv[i], "--x11")) number = "0";
        else if (!strcmp(argv[i], "--display") && i + 1 < argc) number = argv[++i];
        else if (!strcmp(argv[i], "--host-unix") && i + 1 < argc) host = argv[++i];
        else break;
        i++;
    }
    if (i + 1 >= argc || strcmp(argv[i], "--") ||
        (number && (!*number || (*number == '0' && number[1]) || strlen(number) > 5 ||
                    strspn(number, "0123456789") != strlen(number)))) {
        fprintf(stderr, "usage: %s [--x11 | --display N] [--host-unix PATH] -- COMMAND [ARG...]\n", argv[0]);
        return 2;
    }
    if (!runtime) runtime = "/run/rbt";
    char path[sizeof(((struct sockaddr_un *)0)->sun_path)];
    struct stat st;
    if (*runtime != '/' || snprintf(path, sizeof(path), "%s/wayland-0", runtime) >= (int)sizeof(path) ||
        (mkdir(runtime, 0700) < 0 && errno != EEXIST) || lstat(runtime, &st) < 0 ||
        !S_ISDIR(st.st_mode) || st.st_uid != geteuid() || (st.st_mode & 0077)) {
        fprintf(stderr, "rbt-guest-launch: need a private runtime directory: %s\n", runtime);
        return 1;
    }
    if (setenv("XDG_RUNTIME_DIR", runtime, 1) || setenv("WAYLAND_DISPLAY", "wayland-0", 1) ||
        unsetenv("WAYLAND_SOCKET") || unsetenv("DISPLAY")) return 1;
    /* Wave M6 Crostini default: Mesa Venus (Vulkan capset=4) + Zink + cross-domain Wayland. */
    const char *gpu_profile = getenv("RBT_GPU_PROFILE");
    if (!gpu_profile || strcmp(gpu_profile, "virgl-compat") != 0) {
        (void)setenv("VK_ICD_FILENAMES", "/usr/share/vulkan/icd.d/virtio_icd.json", 0);
        (void)setenv("MESA_LOADER_DRIVER_OVERRIDE", "zink", 0);
        (void)setenv("GALLIUM_DRIVER", "zink", 0);
        (void)setenv("SOMMELIER_DRM_DEVICE", "/dev/dri/renderD128", 0);
    }

    sigset_t mask;
    sigemptyset(&mask);
    sigaddset(&mask, SIGCHLD);
    sigaddset(&mask, SIGINT);
    sigaddset(&mask, SIGTERM);
    sigaddset(&mask, SIGHUP);
    if (sigprocmask(SIG_BLOCK, &mask, &original_mask)) return 1;
    int signals = signalfd(-1, &mask, SFD_CLOEXEC);
    int ready[2];
    if (signals < 0 || pipe2(ready, O_CLOEXEC)) {
        perror("rbt-guest-launch");
        return 1;
    }
    char *transport[] = {"rbt-wl-shim", "--listen", path, "--ready-stdout",
                         host ? "--host-unix" : NULL, (char *)host, NULL};
    pid_t shim = spawn(transport, ready[1], -1);
    close(ready[1]);
    char ack;
    if (shim < 0 || read(ready[0], &ack, 1) != 1 || ack != '1') {
        if (shim > 0) waitpid(shim, NULL, 0);
        return 1;
    }
    close(ready[0]);
    int result = 1, listener = -1;
    pid_t app = -1, satellite = -1;
    char display[8];
    struct sockaddr_un addr = {.sun_family = AF_UNIX};
    if (number) {
        snprintf(display, sizeof(display), ":%s", number);
        snprintf(addr.sun_path, sizeof(addr.sun_path), "/tmp/.X11-unix/X%s", number);
        listener = listen_x11(&addr);
        if (listener < 0 || setenv("DISPLAY", display, 1)) {
            perror("rbt-guest-launch: X display");
            goto done;
        }
    }
    app = spawn(argv + i + 1, -1, -1);
    if (app < 0) goto done;
    for (;;) {
        struct pollfd fds[] = {{signals, POLLIN, 0}, {listener, POLLIN, 0}};
        if (poll(fds, 2, -1) < 0) {
            if (errno == EINTR) continue;
            perror("poll");
            break;
        }
        if (fds[0].revents) {
            struct signalfd_siginfo info;
            if (read(signals, &info, sizeof(info)) != sizeof(info)) break;
            if (info.ssi_signo != SIGCHLD) {
                result = 128 + (int)info.ssi_signo;
                break;
            }
            int status;
            pid_t child;
            while ((child = waitpid(-1, &status, WNOHANG)) > 0) {
                if (child == app) {
                    result = WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
                    goto done;
                }
                if (child == shim) {
                    fprintf(stderr, "rbt-guest-launch: Wayland transport exited\n");
                    goto done;
                }
                if (child == satellite) {
                    fprintf(stderr, "rbt-guest-launch: X11 unavailable; Wayland session continues\n");
                    kill(-satellite, SIGTERM);
                    satellite = -1;
                    unlink(addr.sun_path);
                }
            }
        }
        if (fds[1].revents) {
            char fd_arg[16];
            snprintf(fd_arg, sizeof(fd_arg), "%d", listener);
            char *xargv[] = {"xwayland-satellite", display, "-listenfd", fd_arg,
                             "-nolisten", "tcp", "-glamor", "none", NULL};
            satellite = spawn(xargv, -1, listener);
            close(listener);
            listener = -1;
            if (satellite < 0) break;
        }
    }
done:
    if (listener >= 0) close(listener);
    if (app > 0) kill(-app, SIGTERM);
    if (satellite > 0) kill(-satellite, SIGTERM);
    kill(-shim, SIGTERM);
    if (listener >= 0 || satellite > 0) unlink(addr.sun_path);
    unlink(path);
    /* Bound shutdown if the foreground program ignores SIGTERM. */
    const struct timespec grace = {.tv_sec = 1};
    for (;;) {
        pid_t reaped = waitpid(-1, NULL, WNOHANG);
        if (reaped < 0) break;
        if (reaped > 0) continue;
        if (sigtimedwait(&mask, NULL, &grace) < 0) {
            if (app > 0) kill(-app, SIGKILL);
            if (satellite > 0) kill(-satellite, SIGKILL);
            kill(-shim, SIGKILL);
            while (waitpid(-1, NULL, 0) > 0) {}
            break;
        }
    }
    return result;
}
