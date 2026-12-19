#define _XOPEN_SOURCE 700
#include <ctype.h>
#include <fcntl.h>
#include <glob.h>
#include <limits.h>
#include <linux/input.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <time.h>
#include <unistd.h>

static int keyboard(void)
{
    glob_t paths;
    int fd = -1;
    if (glob("/sys/class/input/event*", 0, NULL, &paths))
        return -1;
    for (size_t n = 0; n < paths.gl_pathc; ++n) {
        char target[PATH_MAX], dev[64];
        struct input_id id;
        unsigned char keys[(KEY_MAX + 8) / 8] = {0};
        const char *path = paths.gl_pathv[n];
        if (!realpath(path, target) || !strstr(target, "/0000:00:07.0/usb"))
            continue;
        snprintf(dev, sizeof(dev), "/dev/input/%s", strrchr(path, '/') + 1);
        fd = open(dev, O_RDONLY | O_CLOEXEC);
        if (fd < 0)
            continue;
        if (ioctl(fd, EVIOCGID, &id) >= 0 && id.bustype == BUS_USB &&
            ioctl(fd, EVIOCGBIT(EV_KEY, sizeof(keys)), keys) >= 0 &&
            (keys[KEY_A / 8] & (1 << (KEY_A % 8))))
            break;
        close(fd);
        fd = -1;
    }
    globfree(&paths);
    return fd;
}

static long long msi_count(void)
{
    glob_t paths;
    const char *irqs = "/sys/bus/pci/devices/0000:00:07.0/msi_irqs/*";
    if (glob(irqs, 0, NULL, &paths))
        return -1;
    long long count = 0;
    for (size_t n = 0; n < paths.gl_pathc; ++n) {
        char mode[16], line[1024];
        const char *path = paths.gl_pathv[n];
        FILE *kind = fopen(path, "r");
        int msi = kind && fgets(mode, sizeof(mode), kind) && !strcmp(mode, "msi\n");
        if (kind)
            fclose(kind);
        if (!msi) {
            count = -1;
            break;
        }
        FILE *interrupts = fopen("/proc/interrupts", "r");
        if (!interrupts) {
            count = -1;
            break;
        }
        int irq = atoi(strrchr(path, '/') + 1);
        int found = 0;
        while (fgets(line, sizeof(line), interrupts)) {
            char *p;
            long number = strtol(line, &p, 10);
            if (number != irq || *p++ != ':')
                continue;
            while (isspace((unsigned char)*p))
                ++p;
            while (isdigit((unsigned char)*p)) {
                count += strtoll(p, &p, 10);
                while (isspace((unsigned char)*p))
                    ++p;
            }
            found = 1;
            break;
        }
        fclose(interrupts);
        if (!found) {
            count = -1;
            break;
        }
    }
    globfree(&paths);
    return count;
}

int main(int argc, char **argv)
{
    int fd = -1;
    for (int n = 0; n < 200 && fd < 0; ++n) {
        struct timespec step = { .tv_nsec = 100000000 };
        fd = keyboard();
        if (fd < 0)
            nanosleep(&step, NULL);
    }
    if (fd < 0) {
        fputs("HV-XHCI-FAIL missing USB keyboard under PCI 00:07.0\n", stderr);
        return 1;
    }
    long long before = msi_count();
    if (before <= 0) {
        close(fd);
        fputs("HV-XHCI-FAIL USB enumeration used no MSI interrupts\n", stderr);
        return 1;
    }
    puts("HV-XHCI-READY");
    fflush(stdout);
    struct pollfd p = { .fd = fd, .events = POLLIN };
    if (argc == 2 && !strcmp(argv[1], "enumerate")) {
        int quiet = poll(&p, 1, 500) == 0;
        close(fd);
        puts(quiet ? "HV-XHCI-ENUM-OK" : "HV-XHCI-FAIL unexpected input without a source");
        return !quiet;
    }
    int down = 0, up = 0;
    alarm(20);
    while (poll(&p, 1, 15000) > 0) {
        struct input_event ev;
        if (read(fd, &ev, sizeof(ev)) != sizeof(ev))
            break;
        if (ev.type == EV_SYN && ev.code == SYN_DROPPED)
            break;
        if (ev.type == EV_KEY && ev.code == KEY_A) {
            if (!down && ev.value == 1)
                down = 1;
            else if (down && ev.value == 0)
                up = 1;
            else
                break;
        }
        if (up && ev.type == EV_SYN && ev.code == SYN_REPORT) {
            close(fd);
            long long after = msi_count();
            if (after <= before) {
                fputs("HV-XHCI-FAIL no MSI interrupt for USB input\n", stderr);
                return 1;
            }
            printf("HV-XHCI-MSI-OK %lld -> %lld\n", before, after);
            puts("HV-XHCI-INPUT-OK");
            return 0;
        }
    }
    close(fd);
    fputs("HV-XHCI-FAIL expected KEY_A press and release from USB evdev\n", stderr);
    return 1;
}
