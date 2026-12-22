/*
 * evcap: a tiny static evtest for the fakehid Linux oracle (busybox initrd).
 *
 *   evcap list
 *       every /dev/input/event*: name, id, properties, key/abs capabilities
 *       and the ABS ranges/resolutions.
 *   evcap capture MATCH [trigger] [idle_ms] [timeout_s]
 *       grab the first event device whose name contains MATCH, then (if
 *       trigger is "trigger") ask the touchpad to start its gesture script:
 *       HIDIOCSFEATURE on its hidraw node with vendor feature report 0x0f =
 *       "GS" (fakehid test trigger), and print every event until idle_ms
 *       pass without one (after the first) or timeout_s expires.
 *
 * Output lines start with "EVCAP " for the host-side verdict.
 */
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/hidraw.h>
#include <linux/input.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <time.h>
#include <unistd.h>

#define NBITS(x) ((((x) - 1) / (8 * sizeof(long))) + 1)
#define TEST(bit, arr) ((arr[(bit) / (8 * sizeof(long))] >> ((bit) % (8 * sizeof(long)))) & 1)

static int describe(const char *path)
{
    int fd = open(path, O_RDONLY | O_NONBLOCK);
    if (fd < 0)
        return -1;
    char name[256] = "";
    char phys[256] = "";
    struct input_id id;
    unsigned long props[NBITS(INPUT_PROP_CNT)] = {0};
    unsigned long ev[NBITS(EV_CNT)] = {0};
    unsigned long keys[NBITS(KEY_CNT)] = {0};
    unsigned long abs[NBITS(ABS_CNT)] = {0};
    ioctl(fd, EVIOCGNAME(sizeof name), name);
    ioctl(fd, EVIOCGPHYS(sizeof phys), phys);
    ioctl(fd, EVIOCGID, &id);
    ioctl(fd, EVIOCGPROP(sizeof props), props);
    ioctl(fd, EVIOCGBIT(0, sizeof ev), ev);
    ioctl(fd, EVIOCGBIT(EV_KEY, sizeof keys), keys);
    ioctl(fd, EVIOCGBIT(EV_ABS, sizeof abs), abs);
    printf("EVCAP dev %s name=\"%s\" phys=\"%s\" bus=%04x vendor=%04x product=%04x version=%04x props=",
           path, name, phys, id.bustype, id.vendor, id.product, id.version);
    for (int i = 0; i < INPUT_PROP_CNT; i++)
        if (TEST(i, props))
            printf("%d,", i);
    printf(" ev=");
    for (int i = 0; i < EV_CNT; i++)
        if (TEST(i, ev))
            printf("%d,", i);
    printf(" keys=");
    for (int i = 0; i < KEY_CNT; i++)
        if (TEST(i, keys))
            printf("%d,", i);
    printf("\n");
    for (int i = 0; i < ABS_CNT; i++) {
        if (!TEST(i, abs))
            continue;
        struct input_absinfo ai;
        if (ioctl(fd, EVIOCGABS(i), &ai) == 0)
            printf("EVCAP abs %s code=%d min=%d max=%d fuzz=%d flat=%d res=%d\n",
                   path, i, ai.minimum, ai.maximum, ai.fuzz, ai.flat, ai.resolution);
    }
    close(fd);
    return 0;
}

static int list(void)
{
    char path[64];
    int n = 0;
    for (int i = 0; i < 64; i++) {
        snprintf(path, sizeof path, "/dev/input/event%d", i);
        if (describe(path) == 0)
            n++;
    }
    printf("EVCAP devices=%d\n", n);
    return n ? 0 : 1;
}

static int find(const char *match, char *out, size_t outlen, struct input_id *idout)
{
    char path[64];
    for (int i = 0; i < 64; i++) {
        snprintf(path, sizeof path, "/dev/input/event%d", i);
        int fd = open(path, O_RDONLY | O_NONBLOCK);
        if (fd < 0)
            continue;
        char name[256] = "";
        ioctl(fd, EVIOCGNAME(sizeof name), name);
        ioctl(fd, EVIOCGID, idout);
        close(fd);
        if (strstr(name, match)) {
            snprintf(out, outlen, "%s", path);
            return 0;
        }
    }
    return -1;
}

static int trigger(const struct input_id *id)
{
    char path[64];
    for (int i = 0; i < 16; i++) {
        snprintf(path, sizeof path, "/dev/hidraw%d", i);
        int fd = open(path, O_RDWR);
        if (fd < 0)
            continue;
        struct hidraw_devinfo info;
        if (ioctl(fd, HIDIOCGRAWINFO, &info) == 0 &&
            (unsigned short)info.vendor == id->vendor && (unsigned short)info.product == id->product) {
            unsigned char buf[4] = {0x0f, 'G', 'S', 0x01};
            int r = ioctl(fd, HIDIOCSFEATURE(sizeof buf), buf);
            printf("EVCAP trigger %s rc=%d errno=%d\n", path, r, r < 0 ? errno : 0);
            close(fd);
            return r < 0 ? -1 : 0;
        }
        close(fd);
    }
    printf("EVCAP trigger none: no hidraw for %04x:%04x\n", id->vendor, id->product);
    return -1;
}

static long long now_ms(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return ts.tv_sec * 1000LL + ts.tv_nsec / 1000000;
}

static int capture(const char *match, int do_trigger, int idle_ms, int timeout_s)
{
    char path[64];
    struct input_id id;
    long long t0 = now_ms();
    while (find(match, path, sizeof path, &id) != 0) {
        if (now_ms() - t0 > timeout_s * 1000LL) {
            printf("EVCAP capture none: no event device matching \"%s\"\n", match);
            return 1;
        }
        usleep(200000);
    }
    describe(path);
    int fd = open(path, O_RDONLY);
    if (fd < 0) {
        printf("EVCAP capture open %s failed errno=%d\n", path, errno);
        return 1;
    }
    /* EVIOCGRAB: nothing else reads it anyway; keeps the stream ours */
    ioctl(fd, EVIOCGRAB, 1);
    if (do_trigger)
        trigger(&id);
    printf("EVCAP capture start %s\n", path);
    fflush(stdout);
    long long last = 0;
    int count = 0;
    for (;;) {
        long long t = now_ms();
        if (t - t0 > timeout_s * 1000LL)
            break;
        if (count && t - last > idle_ms)
            break;
        struct pollfd p = {fd, POLLIN, 0};
        int r = poll(&p, 1, 100);
        if (r <= 0)
            continue;
        struct input_event e[64];
        ssize_t n = read(fd, e, sizeof e);
        if (n <= 0)
            break;
        for (size_t i = 0; i < n / sizeof e[0]; i++)
            printf("EVCAP E %ld.%06ld %d %d %d\n", (long)e[i].input_event_sec, (long)e[i].input_event_usec,
                   e[i].type, e[i].code, e[i].value);
        count += n / sizeof e[0];
        last = now_ms();
        fflush(stdout);
    }
    printf("EVCAP capture end events=%d\n", count);
    close(fd);
    return count ? 0 : 1;
}

int main(int argc, char **argv)
{
    setvbuf(stdout, NULL, _IOLBF, 0);
    if (argc >= 2 && !strcmp(argv[1], "list"))
        return list();
    if (argc >= 3 && !strcmp(argv[1], "capture"))
        return capture(argv[2], argc > 3 && !strcmp(argv[3], "trigger"),
                       argc > 4 ? atoi(argv[4]) : 1500, argc > 5 ? atoi(argv[5]) : 60);
    fprintf(stderr, "usage: evcap list | capture MATCH [trigger] [idle_ms] [timeout_s]\n");
    return 2;
}
