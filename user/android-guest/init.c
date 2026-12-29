/*
 * init.c - one-shot PID 1 initramfs launcher for the dedicated, unnetworked
 * Waydroid Android 13 Component VM.
 *
 * Prepares the mount tree Waydroid's patched Android init expects from its
 * container host, starts the Wayland transport shim, then execs Android's own
 * /init as PID 1. There is no shell, configuration, or supervisor: any failed
 * requirement is reported on the console and powers the VM off.
 *
 * Build: cc -std=c11 -O2 -Wall -Wextra -Werror -static init.c -o init
 */

#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif

#include <elf.h>
#include <errno.h>
#include <fcntl.h>
#include <grp.h>
#include <linux/android/binderfs.h>
#include <linux/loop.h>
#include <poll.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mount.h>
#include <sys/prctl.h>
#include <sys/reboot.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/sysmacros.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <termios.h>
#include <time.h>
#include <unistd.h>

#if defined(__x86_64__)
#define GUEST_MACHINE EM_X86_64
#elif defined(__aarch64__)
#define GUEST_MACHINE EM_AARCH64
#else
#error "unsupported guest architecture"
#endif

#define HOST_ID          5900  /* waydroid.host.uid / waydroid.host.gid */
#define AID_SYSTEM       1000
#define DEVICE_WAIT_MS   10000
#define SHIM_WAIT_MS     5000

#define SHIM_PATH        "/run/rbt_wl_shim"
#define WAYLAND_SOCKET   "/run/xdg/wayland-0"

#define NO_SUID_DEV      (MS_NOSUID | MS_NODEV)
#define NO_SUID_DEV_EXEC (MS_NOSUID | MS_NODEV | MS_NOEXEC)

/* Exceptional diagnostics only: normal startup records must use GATE. */
#define LOG(...) ((void)dprintf(STDERR_FILENO, "rbt-android: " __VA_ARGS__))

/* err is an errno value, or 0 when an input is present but unacceptable. */
static _Noreturn void die(const char *op, const char *what, int err) {
    LOG("FATAL: %s %s: %s\n", op, what, err ? strerror(err) : "invalid");
    (void)tcdrain(STDERR_FILENO);
    sync();
    (void)reboot(RB_POWER_OFF);
    for (;;) {
        (void)pause();
    }
}

static long long now_ms(void) {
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
 * per burst); a boot writes at most 7 here, including the native bridge record.
 */
static int gate_fd = -1;

static void open_gates(void) {
    gate_fd = open("/dev/kmsg", O_WRONLY | O_CLOEXEC);
    if (gate_fd < 0) {
        die("open", "/dev/kmsg", errno);
    }
}

static void write_gate(const char *record, size_t len) {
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
static struct stat need(const char *path, mode_t type) {
    struct stat st;
    if (lstat(path, &st) != 0) {
        die("require", path, errno);
    }
    if ((st.st_mode & S_IFMT) != type) {
        die("file type", path, 0);
    }
    return st;
}

static void own(const char *path, mode_t mode, uid_t uid, gid_t gid) {
    if (chown(path, uid, gid) != 0) {
        die("chown", path, errno);
    }
    if (chmod(path, mode) != 0) {
        die("chmod", path, errno);
    }
}

static void make_dir(const char *path, mode_t mode) {
    if (mkdir(path, mode) != 0 && errno != EEXIST) {
        die("mkdir", path, errno);
    }
    (void)need(path, S_IFDIR);
}

static void make_file(const char *path, mode_t mode) {
    int fd = open(path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, mode);
    if (fd < 0) {
        die("create", path, errno);
    }
    close(fd);
}

/*
 * Until switch_root, an absolute symlink in an image would resolve against the
 * initramfs, so a mount target must never itself be a symlink.
 */
static void do_mount(const char *src, const char *dst, const char *type,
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

/* The remount replaces the per-mount flags inherited from the source. */
static void bind_mount(const char *src, const char *dst, unsigned long flags) {
    do_mount(src, dst, NULL, MS_BIND, NULL);
    do_mount(NULL, dst, NULL, MS_BIND | MS_REMOUNT | flags, NULL);
}

static void detach(const char *path) {
    if (umount2(path, MNT_DETACH) != 0) {
        die("detach", path, errno);
    }
}

static void setup_console(void) {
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
static void load_modules(void) {
    static const char *const modules[] = {
        "/modules/00-vsock.ko",
        "/modules/01-vmw_vsock_virtio_transport_common.ko",
        "/modules/02-vmw_vsock_virtio_transport.ko",
        "/modules/03-binder_linux.ko",
        "/modules/04-overlay.ko",
        "/modules/05-nfnetlink.ko",
        "/modules/06-nfnetlink_log.ko",
    };
    const int count = (int)(sizeof(modules) / sizeof(modules[0]));
    _Static_assert(sizeof(modules) / sizeof(modules[0]) == 7,
                   "update the modules loaded gate");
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
    GATE("modules loaded: 7");
}

static void wait_device(const char *path, mode_t type) {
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

/* Autoclear releases the loop device with its last user, i.e. the mount. */
static void mount_image(const char *image, const char *target) {
    struct loop_config cfg;
    struct stat st;
    char dev[32];
    int file;
    int ctl;
    int loop;
    int n;

    file = open(image, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    if (file < 0) {
        die("open", image, errno);
    }
    if (fstat(file, &st) != 0) {
        die("stat", image, errno);
    }
    if (!S_ISREG(st.st_mode)) {
        die("file type", image, 0);
    }
    ctl = open("/dev/loop-control", O_RDWR | O_CLOEXEC);
    if (ctl < 0) {
        die("open", "/dev/loop-control", errno);
    }
    n = ioctl(ctl, LOOP_CTL_GET_FREE);
    if (n < 0) {
        die("LOOP_CTL_GET_FREE", image, errno);
    }
    (void)snprintf(dev, sizeof(dev), "/dev/loop%d", n);
    wait_device(dev, S_IFBLK);
    loop = open(dev, O_RDONLY | O_CLOEXEC);
    if (loop < 0) {
        die("open", dev, errno);
    }
    memset(&cfg, 0, sizeof(cfg));
    cfg.fd = (__u32)file;
    cfg.info.lo_flags = LO_FLAGS_READ_ONLY | LO_FLAGS_AUTOCLEAR;
    if (ioctl(loop, LOOP_CONFIGURE, &cfg) != 0) {
        die("LOOP_CONFIGURE", image, errno);
    }
    (void)need(target, S_IFDIR);
    do_mount(dev, target, "ext4", MS_RDONLY | MS_NODEV, "noload");
    close(loop);
    close(ctl);
    close(file);
}

static void check_elf(const char *path) {
    Elf64_Ehdr eh;
    ssize_t n;
    int fd = open(path, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);

    if (fd < 0) {
        die("open", path, errno);
    }
    n = pread(fd, &eh, sizeof(eh), 0);
    if (n < 0) {
        die("read", path, errno);
    }
    if (n != (ssize_t)sizeof(eh) ||
        memcmp(eh.e_ident, ELFMAG, SELFMAG) != 0 ||
        eh.e_ident[EI_CLASS] != ELFCLASS64 ||
        eh.e_ident[EI_DATA] != ELFDATA2LSB ||
        eh.e_machine != GUEST_MACHINE) {
        die("guest architecture", path, 0);
    }
    close(fd);
}

static void mount_media(void) {
    make_dir("/media", 0700);
    make_dir("/new", 0755);
    do_mount("/dev/vda", "/media", "ext4", NO_SUID_DEV_EXEC, NULL);

    mount_image("/media/system.img", "/new");
    mount_image("/media/vendor.img", "/new/vendor");
    check_elf("/new/system/bin/init");
    check_elf("/new/vendor/lib64/hw/hwcomposer.waydroid.so");

    /* Android runs app code from /data, so this deliberately drops noexec. */
    (void)need("/media/data", S_IFDIR);
    (void)need("/new/data", S_IFDIR);
    bind_mount("/media/data", "/new/data", NO_SUID_DEV);
    own("/new/data", 0771, AID_SYSTEM, AID_SYSTEM);
    GATE("images mounted");
}

/*
 * Stock images auto-start adbd from the flattened APEX. Shadow it in /system
 * itself, so that Android's later /apex bind mounts expose the masked files
 * too. The initramfs supplies /mask: empty ADB files plus our own rbt.rc. The
 * overlay has no upper layer; the images are never modified.
 */
static void mask_adb(void) {
    static const char *const files[] = {
        "/new/system/apex/com.android.adbd/bin/adbd",
        "/new/system/apex/com.android.adbd/etc/init.rc",
        "/new/system/etc/init/hw/init.usb.rc",
    };
    const char *rc = "/new/system/etc/init/rbt.rc";
    const char *lower = "lowerdir=/mask:/new/system";
    struct stat st;
    size_t i;

    /* An unfamiliar image layout could leave adbd unmasked: refuse to boot. */
    for (i = 0; i < sizeof(files) / sizeof(files[0]); i++) {
        st = need(files[i], S_IFREG);
        if (st.st_size == 0) {
            die("adb layout", files[i], 0);
        }
    }

#if defined(__x86_64__)
    if (lstat("/bridge/system", &st) == 0) {
        (void)need("/bridge/system", S_IFDIR);
        lower = "lowerdir=/mask:/bridge/system:/new/system";
        GATE("native bridge layer enabled");
    } else if (errno != ENOENT) {
        die("stat", "/bridge/system", errno);
    }
#endif
    do_mount("overlay", "/new/system", "overlay", MS_RDONLY | MS_NODEV, lower);

    for (i = 0; i < sizeof(files) / sizeof(files[0]); i++) {
        st = need(files[i], S_IFREG);
        if (st.st_size != 0 || (st.st_mode & 0111) != 0) {
            die("adb mask", files[i], 0);
        }
    }
    /* Android init silently skips group- or world-writable files. */
    st = need(rc, S_IFREG);
    if (st.st_uid != 0 || st.st_size == 0 || (st.st_mode & 022) != 0) {
        die("ownership, mode or size", rc, 0);
    }
    GATE("adb masked");
}

static void setup_binder(void) {
    static const char *const names[] = { "binder", "hwbinder", "vndbinder" };
    const char *control = "/new/dev/binderfs/binder-control";
    size_t i;
    int fd;

    make_dir("/new/dev/binderfs", 0755);
    do_mount("binder", "/new/dev/binderfs", "binder", MS_NOSUID | MS_NOEXEC,
             NULL);
    fd = open(control, O_RDONLY | O_CLOEXEC);
    if (fd < 0) {
        die("open", control, errno);
    }
    for (i = 0; i < sizeof(names) / sizeof(names[0]); i++) {
        struct binderfs_device dev;
        char node[64];
        char path[64];

        memset(&dev, 0, sizeof(dev));
        memcpy(dev.name, names[i], strlen(names[i]));
        if (ioctl(fd, BINDER_CTL_ADD, &dev) != 0) {
            die("BINDER_CTL_ADD", names[i], errno);
        }
        (void)snprintf(node, sizeof(node), "/new/dev/binderfs/%s", names[i]);
        (void)snprintf(path, sizeof(path), "/new/dev/%s", names[i]);
        (void)need(node, S_IFCHR);
        own(node, 0666, 0, 0);
        /*
         * Only the binderfs inode is a usable device: its number has no
         * registered cdev, so a mknod copy cannot be opened. Bind it instead.
         */
        make_file(path, 0666);
        bind_mount(node, path, MS_NOSUID | MS_NOEXEC);
    }
    close(fd);
    own(control, 0600, 0, 0);
    GATE("binder ready");
}

/* Expose the single sw_sync file, never the rest of debugfs. */
static void setup_sw_sync(void) {
    make_dir("/debug", 0700);
    do_mount("debugfs", "/debug", "debugfs", NO_SUID_DEV_EXEC, NULL);
    (void)need("/debug/sync/sw_sync", S_IFREG);
    make_file("/new/dev/sw_sync", 0600);
    bind_mount("/debug/sync/sw_sync", "/new/dev/sw_sync", NO_SUID_DEV_EXEC);
    own("/new/dev/sw_sync", 0600, HOST_ID, HOST_ID);
    if (umount2("/debug", 0) != 0) {
        die("umount", "/debug", errno);
    }
}

/*
 * Android's first stage creates /dev/{kmsg,random,urandom,socket} and mounts
 * /mnt, /debug_ramdisk and /second_stage_resources itself, and aborts if they
 * already exist, so none of them are prepared here.
 */
static void setup_dev(void) {
    static const struct {
        const char *path;
        unsigned int major;
        unsigned int minor;
    } nodes[] = {
        { "/new/dev/null", 1, 3 },  { "/new/dev/zero", 1, 5 },
        { "/new/dev/full", 1, 7 },  { "/new/dev/tty", 5, 0 },
        { "/new/dev/fuse", 10, 229 },
    };
    size_t i;

    do_mount("tmpfs", "/new/dev", "tmpfs", MS_NOSUID, "mode=0755");
    for (i = 0; i < sizeof(nodes) / sizeof(nodes[0]); i++) {
        if (mknod(nodes[i].path, S_IFCHR | 0666,
                  makedev(nodes[i].major, nodes[i].minor)) != 0) {
            die("mknod", nodes[i].path, errno);
        }
    }
    make_dir("/new/dev/pts", 0755);
    do_mount("devpts", "/new/dev/pts", "devpts", MS_NOSUID | MS_NOEXEC,
             "newinstance,ptmxmode=0666,mode=0620,gid=5");
    if (symlink("pts/ptmx", "/new/dev/ptmx") != 0) {
        die("symlink", "/new/dev/ptmx", errno);
    }
    /*
     * Do not create /dev/input here: LineageOS keychords watches any such
     * directory at KeychordInit and blocks PID 1 opening Waydroid's FIFOs
     * before InputFlinger starts. rbt.rc creates it in the later init trigger.
     */
    setup_sw_sync();
    setup_binder();
}

static void setup_filesystems(void) {
    do_mount("proc", "/new/proc", "proc", NO_SUID_DEV_EXEC,
             "hidepid=2,gid=3009");
    do_mount("sysfs", "/new/sys", "sysfs", NO_SUID_DEV_EXEC, NULL);
    /*
     * Android's SetupCgroupsAction mounts cgroup v2 on /sys/fs/cgroup and the
     * v1 controllers on /dev/{cpuctl,cpuset,blkio,memcg}. Check only that the
     * kernel offers the v2 mountpoint; leave it and those /dev paths alone.
     */
    (void)need("/new/sys/fs/cgroup", S_IFDIR);

    do_mount("tmpfs", "/new/run", "tmpfs", NO_SUID_DEV, "mode=0755");
    do_mount("tmpfs", "/new/var", "tmpfs", NO_SUID_DEV, "mode=0755");
    do_mount("tmpfs", "/new/tmp", "tmpfs", NO_SUID_DEV, "mode=1777");
    do_mount("tmpfs", "/new/mnt_extra", "tmpfs", NO_SUID_DEV, "mode=0755");
    setup_dev();
}

static void bind_inputs(void) {
    const char *prop = "/rbt/waydroid.prop";
    struct stat st;

    st = need("/rbt", S_IFDIR);
    if (st.st_uid != 0 || (st.st_mode & 07777) != 0700) {
        die("ownership or mode", "/rbt", 0);
    }
    (void)need("/rbt/app", S_IFREG);
    make_dir("/new/run/rbt", 0700);
    bind_mount("/rbt", "/new/run/rbt", MS_RDONLY | NO_SUID_DEV_EXEC);

    st = need(prop, S_IFREG);
    if (st.st_uid != 0 || (st.st_mode & 022) != 0) {
        die("ownership or mode", prop, 0);
    }
    (void)need("/new/vendor/waydroid.prop", S_IFREG);
    bind_mount(prop, "/new/vendor/waydroid.prop", MS_RDONLY | NO_SUID_DEV_EXEC);

    st = need("/rbt_wl_shim", S_IFREG);
    if ((st.st_mode & 0001) == 0) {
        die("not executable by the shim user", "/rbt_wl_shim", 0);
    }
    make_file("/new" SHIM_PATH, 0555);
    bind_mount("/rbt_wl_shim", "/new" SHIM_PATH, MS_RDONLY | NO_SUID_DEV);
    make_dir("/new/run/xdg", 0700);
    own("/new/run/xdg", 0700, HOST_ID, HOST_ID);
}

/*
 * Lazy detach is required: the loop devices pin /media and stdio pins the old
 * /dev. Afterwards neither is reachable by path from any process.
 */
static void switch_root(void) {
    detach("/media");
    detach("/dev");
    if (chdir("/new") != 0) {
        die("chdir", "/new", errno);
    }
    if (mount(".", "/", NULL, MS_MOVE, NULL) != 0) {
        die("move", "/new", errno);
    }
    if (chroot(".") != 0) {
        die("chroot", "/new", errno);
    }
    if (chdir("/") != 0) {
        die("chdir", "/", errno);
    }
    if (access("/init", X_OK) != 0) {
        die("access", "/init", errno);
    }
}

/* Child side: must never return, and must never power off the VM itself. */
static _Noreturn void exec_shim(int ready_fd) {
    char *const argv[] = { "rbt_wl_shim", "--listen", WAYLAND_SOCKET,
                           "--ready-stdout", NULL };
    char *const envp[] = { NULL };
    int null_fd;

    close(gate_fd);
    null_fd = open("/dev/null", O_RDONLY | O_CLOEXEC);
    if (null_fd >= 0 && dup2(null_fd, STDIN_FILENO) >= 0 &&
        dup2(ready_fd, STDOUT_FILENO) >= 0 && setsid() >= 0 &&
        setgroups(0, NULL) == 0 && setgid(HOST_ID) == 0 &&
        setuid(HOST_ID) == 0 && prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) == 0) {
        execve(SHIM_PATH, argv, envp);
    }
    LOG("wayland shim launch: %s\n", strerror(errno));
    _exit(127);
}

static void start_shim(void) {
    long long deadline;
    struct pollfd pfd;
    struct stat st;
    char ready = 0;
    int fds[2];
    ssize_t n;
    pid_t pid;

    if (pipe2(fds, O_CLOEXEC) != 0) {
        die("pipe2", "wayland shim", errno);
    }
    pid = fork();
    if (pid < 0) {
        die("fork", "wayland shim", errno);
    }
    if (pid == 0) {
        exec_shim(fds[1]);
    }
    close(fds[1]);

    pfd.fd = fds[0];
    pfd.events = POLLIN;
    deadline = now_ms() + SHIM_WAIT_MS;
    for (;;) {
        long long left = deadline - now_ms();
        int rc;

        if (left <= 0) {
            die("wait", "wayland shim", ETIMEDOUT);
        }
        rc = poll(&pfd, 1, (int)left);
        if (rc > 0) {
            break;
        }
        if (rc < 0 && errno != EINTR) {
            die("poll", "wayland shim", errno);
        }
    }
    n = read(fds[0], &ready, 1);
    if (n < 0) {
        die("read", "wayland shim", errno);
    }
    if (n != 1 || ready != '1') {
        die("readiness", "wayland shim", 0);
    }
    close(fds[0]);
    if (waitpid(pid, NULL, WNOHANG) != 0) {
        die("exited early", "wayland shim", 0);
    }
    st = need(WAYLAND_SOCKET, S_IFSOCK);
    if (st.st_uid != HOST_ID || (st.st_mode & 07777) != 0600) {
        die("ownership or mode", WAYLAND_SOCKET, 0);
    }
    GATE("wayland ready");
}

int main(void) {
    char *const argv[] = { "/init", NULL };
    char *const envp[] = { NULL };

    if (getpid() != 1) {
        LOG("refusing to run: not PID 1\n");
        return 1;
    }
    (void)umask(0);
    setup_console();
    open_gates();
    do_mount(NULL, "/", NULL, MS_REC | MS_PRIVATE, NULL);

    load_modules();
    wait_device("/dev/vda", S_IFBLK);
    wait_device("/dev/loop-control", S_IFCHR);
    mount_media();
    mask_adb();
    setup_filesystems();
    bind_inputs();
    switch_root();
    start_shim();

    GATE("exec /init pid=1");
    execve("/init", argv, envp);
    die("exec", "/init", errno);
}
