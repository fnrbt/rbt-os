/*
 * boot.h - internal helpers shared by the one-shot PID 1 adapters of the
 * unnetworked Component VMs. Include it from exactly one .c file per binary.
 *
 * Every helper fails closed: die() reports the operation and powers off.
 * Functions are static inline so an adapter may use only some of them.
 *
 * -DRBT_VIRGL=1 (x86_64 only) adds the virtio-gpu modules and
 * expose_render_node(). Without it there is no GPU code or header dependency.
 */

#ifndef RBT_ANDROID_GUEST_BOOT_H
#define RBT_ANDROID_GUEST_BOOT_H

#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif

#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <sys/mount.h>
#include <sys/reboot.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/types.h>
#include <termios.h>
#include <time.h>
#include <unistd.h>

#ifdef RBT_VIRGL
#if !defined(__x86_64__) || RBT_VIRGL != 1
#error "RBT_VIRGL must be 1 and is supported only on x86_64"
#endif
#include <libdrm/virtgpu_drm.h>
#include <stdint.h>
#include <sys/ioctl.h>
#include <sys/sysmacros.h>
#endif

#define HOST_ID          5900  /* waydroid.host.uid / waydroid.host.gid */
#define DEVICE_WAIT_MS   10000

#define NO_SUID_DEV      (MS_NOSUID | MS_NODEV)
#define NO_SUID_DEV_EXEC (MS_NOSUID | MS_NODEV | MS_NOEXEC)

/* Exceptional diagnostics only: normal startup records must use GATE. */
#define LOG(...) ((void)dprintf(STDERR_FILENO, "rbt-android: " __VA_ARGS__))

/* err is an errno value, or 0 when an input is present but unacceptable. */
static inline _Noreturn void die(const char *op, const char *what, int err) {
    LOG("FATAL: %s %s: %s\n", op, what, err ? strerror(err) : "invalid");
    (void)tcdrain(STDERR_FILENO);
    sync();
    (void)reboot(RB_POWER_OFF);
    for (;;) {
        (void)pause();
    }
}

static inline long long now_ms(void) {
    struct timespec ts;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0) {
        die("clock", "monotonic", errno);
    }
    return (long long)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

/*
 * All normal startup records go through printk, one write(2) per record, because
 * direct console writes interleave with kernel messages on the UART and can
 * split an adjacent gate. /dev/kmsg is rate-limited per open file (10 records
 * per burst); an Android boot writes at most 7 here, including the native
 * bridge record, or 8 with RBT_VIRGL.
 */
static int gate_fd = -1;

static inline void open_gates(void) {
    gate_fd = open("/dev/kmsg", O_WRONLY | O_CLOEXEC);
    if (gate_fd < 0) {
        die("open", "/dev/kmsg", errno);
    }
}

static inline void write_gate(const char *record, size_t len) {
    ssize_t n = write(gate_fd, record, len);
    if (n != (ssize_t)len) {
        die("write", "/dev/kmsg", n < 0 ? errno : EIO);
    }
}

/* text must be a string literal; <4> is KERN_WARNING. */
#define GATE(text) \
    write_gate("<4>rbt-android: " text "\n", \
               sizeof("<4>rbt-android: " text "\n") - 1)

/* Require a real object of the given S_IFMT type, never a symlink. */
static inline struct stat need(const char *path, mode_t type) {
    struct stat st;
    if (lstat(path, &st) != 0) {
        die("require", path, errno);
    }
    if ((st.st_mode & S_IFMT) != type) {
        die("file type", path, 0);
    }
    return st;
}

static inline void own(const char *path, mode_t mode, uid_t uid, gid_t gid) {
    if (chown(path, uid, gid) != 0) {
        die("chown", path, errno);
    }
    if (chmod(path, mode) != 0) {
        die("chmod", path, errno);
    }
}

static inline void make_dir(const char *path, mode_t mode) {
    if (mkdir(path, mode) != 0 && errno != EEXIST) {
        die("mkdir", path, errno);
    }
    (void)need(path, S_IFDIR);
}

/*
 * Until switch_root, an absolute symlink in an image would resolve against the
 * initramfs, so a mount target must never itself be a symlink.
 */
static inline void do_mount(const char *src, const char *dst, const char *type,
                            unsigned long flags, const char *data) {
    struct stat st;
    if (lstat(dst, &st) != 0) {
        die("mountpoint", dst, errno);
    }
    if (S_ISLNK(st.st_mode)) {
        die("mountpoint is a symlink", dst, 0);
    }
    if (mount(src, dst, type, flags, data) != 0) {
        die("mount", dst, errno);
    }
}

static inline void setup_console(void) {
    int fd;
    int i;

    do_mount("devtmpfs", "/dev", "devtmpfs", MS_NOSUID | MS_NOEXEC,
             "mode=0755");
    fd = open("/dev/console", O_RDWR | O_NOCTTY);
    if (fd < 0) {
        die("open", "/dev/console", errno);
    }
    for (i = 0; i <= 2; i++) {
        if (dup2(fd, i) < 0) {
            die("dup2", "/dev/console", errno);
        }
    }
    if (fd > 2) {
        close(fd);
    }
}

/*
 * The explicit dependency order mirrors scripts/waydroid_kernel.py. Android
 * netd requires NETLINK_NETFILTER (nfnetlink, nfnetlink_log) for its local
 * diagnostics even though this VM has no network interface.
 */
static inline void load_modules(void) {
    static const char *const modules[] = {
        "/modules/00-vsock.ko",
        "/modules/01-vmw_vsock_virtio_transport_common.ko",
        "/modules/02-vmw_vsock_virtio_transport.ko",
        "/modules/03-binder_linux.ko",
        "/modules/04-overlay.ko",
        "/modules/05-nfnetlink.ko",
        "/modules/06-nfnetlink_log.ko",
#ifdef RBT_VIRGL
        "/modules/07-virtio_dma_buf.ko",
        "/modules/08-virtio-gpu.ko",
#endif
    };
    const int count = (int)(sizeof(modules) / sizeof(modules[0]));
#ifdef RBT_VIRGL
    _Static_assert(sizeof(modules) / sizeof(modules[0]) == 9,
                   "update the modules loaded gate");
#else
    _Static_assert(sizeof(modules) / sizeof(modules[0]) == 7,
                   "update the modules loaded gate");
#endif
    int i;

    for (i = 0; i < count; i++) {
        const char *path = modules[i];
        int fd;

        (void)need(path, S_IFREG);
        fd = open(path, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
        if (fd < 0) {
            die("open", path, errno);
        }
        if (syscall(SYS_finit_module, fd, "", 0) != 0) {
            die("finit_module", path, errno);
        }
        close(fd);
    }
#ifdef RBT_VIRGL
    GATE("modules loaded: 9");
#else
    GATE("modules loaded: 7");
#endif
}

static inline void wait_device(const char *path, mode_t type) {
    const struct timespec delay = { .tv_sec = 0, .tv_nsec = 20 * 1000000L };
    long long deadline = now_ms() + DEVICE_WAIT_MS;
    struct stat st;

    while (lstat(path, &st) != 0) {
        if (errno != ENOENT) {
            die("wait", path, errno);
        }
        if (now_ms() >= deadline) {
            die("wait", path, ETIMEDOUT);
        }
        (void)nanosleep(&delay, NULL);
    }
    (void)need(path, type);
}

#ifdef RBT_VIRGL
/*
 * Expose the VM's own virtio-gpu render node, and nothing else from /dev/dri,
 * in the guest's fresh /dev. Requires open_gates(), the original devtmpfs on
 * /dev, sysfs on /new/sys and a tmpfs without nodev on /new/dev. The node is
 * created only once the device has proved to be virtio_gpu with 3D support.
 */
static inline void expose_render_node(mode_t mode, uid_t uid, gid_t gid) {
    static const char source[] = "/dev/dri/renderD128";
    static const char sysdev[] = "/new/sys/class/drm/renderD128/dev";
    static const char dir[] = "/new/dev/dri";
    static const char target[] = "/new/dev/dri/renderD128";
    static const char number[] = "226:128\n";
    static const char driver[] = "virtio_gpu";
    const dev_t rdev = makedev(226, 128);
    struct drm_version version;
    struct drm_virtgpu_getparam param;
    struct stat st;
    uint64_t features = 0;
    char text[32];
    char name[32];
    ssize_t n;
    int fd;

    wait_device(source, S_IFCHR);

    fd = open(sysdev, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    if (fd < 0) {
        die("open", sysdev, errno);
    }
    n = read(fd, text, sizeof(text));
    if (n < 0) {
        die("read", sysdev, errno);
    }
    if (n != (ssize_t)(sizeof(number) - 1) ||
        memcmp(text, number, sizeof(number) - 1) != 0) {
        die("device number", sysdev, 0);
    }
    close(fd);

    fd = open(source, O_RDWR | O_CLOEXEC | O_NOFOLLOW);
    if (fd < 0) {
        die("open", source, errno);
    }
    if (fstat(fd, &st) != 0) {
        die("stat", source, errno);
    }
    if (!S_ISCHR(st.st_mode) || st.st_rdev != rdev) {
        die("device number", source, 0);
    }

    /* The kernel returns the full name length and does not terminate it. */
    memset(&version, 0, sizeof(version));
    memset(name, 0, sizeof(name));
    version.name = name;
    version.name_len = sizeof(name);
    if (ioctl(fd, DRM_IOCTL_VERSION, &version) != 0) {
        die("DRM_IOCTL_VERSION", source, errno);
    }
    if (version.name_len != sizeof(driver) - 1 ||
        memcmp(name, driver, sizeof(driver) - 1) != 0) {
        die("DRM driver name", source, 0);
    }

    memset(&param, 0, sizeof(param));
    param.param = VIRTGPU_PARAM_3D_FEATURES;
    param.value = (uintptr_t)&features;
    if (ioctl(fd, DRM_IOCTL_VIRTGPU_GETPARAM, &param) != 0) {
        die("DRM_IOCTL_VIRTGPU_GETPARAM", source, errno);
    }
    if (features != 1) {
        die("virtio-gpu 3D features", source, 0);
    }
    close(fd);

    /* Unlike make_dir, refuse a directory that already exists. */
    if (mkdir(dir, 0755) != 0) {
        die("mkdir", dir, errno);
    }
    own(dir, 0755, 0, 0);
    if (mknod(target, S_IFCHR | 0600, st.st_rdev) != 0) {
        die("mknod", target, errno);
    }
    own(target, mode, uid, gid);
    GATE("virtio-gpu render node ready");
}
#endif /* RBT_VIRGL */

#endif /* RBT_ANDROID_GUEST_BOOT_H */
