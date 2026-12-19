/* Real Linux DRM/KMS scanout and evdev for the headless focus test. */
#include <drm/drm.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/input.h>
#include <poll.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>

static int kmsg, guest;

static void fail(const char *what)
{
    dprintf(kmsg, "<3>HV-FOCUS-FAIL %s: %s\n", what, strerror(errno));
    exit(1);
}

static void drm_ioctl(int fd, unsigned long op, void *arg, const char *what)
{
    if (ioctl(fd, op, arg) < 0)
        fail(what);
}

struct scanout {
    struct drm_mode_modeinfo mode;
    struct drm_mode_create_dumb mem;
    uint32_t fb;
    char *pixels;
};

static void fill(struct scanout *s, struct drm_clip_rect r, uint32_t color)
{
    for (int y = r.y1; y < r.y2; y++) {
        uint32_t *row = (uint32_t *)(s->pixels + y * s->mem.pitch);
        for (int x = r.x1; x < r.x2; x++)
            row[x] = color;
    }
}

static void damage(int fd, struct scanout *s, int patch)
{
    struct drm_clip_rect rect = patch == 1 ? (struct drm_clip_rect){24, 36, 61, 59}
                                          : (struct drm_clip_rect){189, 154, 217, 185};
    fill(s, rect, patch == 1 ? 0x2c79e5 : 0xf0bb26);
    struct drm_mode_fb_dirty_cmd cmd = {
        .fb_id = s->fb, .num_clips = 1, .clips_ptr = (uintptr_t)&rect,
    };
    drm_ioctl(fd, DRM_IOCTL_MODE_DIRTYFB, &cmd, "dirty clip");
    dprintf(kmsg, "<6>HV-FOCUS-DAMAGE %d %d\n", guest, patch);
}

static void modeset(int fd, uint32_t connector, uint32_t crtc,
                    struct scanout *old, struct drm_mode_modeinfo mode)
{
    struct scanout s = { .mode = mode,
        .mem = { .width = mode.hdisplay, .height = mode.vdisplay, .bpp = 32 } };
    drm_ioctl(fd, DRM_IOCTL_MODE_CREATE_DUMB, &s.mem, "create dumb");
    struct drm_mode_map_dumb map = { .handle = s.mem.handle };
    drm_ioctl(fd, DRM_IOCTL_MODE_MAP_DUMB, &map, "map dumb");
    s.pixels = mmap(NULL, s.mem.size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, map.offset);
    if (s.pixels == MAP_FAILED)
        fail("mmap scanout");
    struct drm_mode_fb_cmd fb = { .width = s.mem.width, .height = s.mem.height,
        .pitch = s.mem.pitch, .bpp = 32, .depth = 24, .handle = s.mem.handle };
    drm_ioctl(fd, DRM_IOCTL_MODE_ADDFB, &fb, "add framebuffer");
    s.fb = fb.fb_id;
    fill(&s, (struct drm_clip_rect){0, 0, mode.hdisplay, mode.vdisplay},
         guest == 0 ? 0xe94327 : 0x4dc27a);
    struct drm_mode_crtc cfg = { .set_connectors_ptr = (uintptr_t)&connector,
        .count_connectors = 1, .crtc_id = crtc, .fb_id = s.fb, .mode_valid = 1, .mode = mode };
    drm_ioctl(fd, DRM_IOCTL_MODE_SETCRTC, &cfg, "set crtc");
    if (old->fb) {
        drm_ioctl(fd, DRM_IOCTL_MODE_RMFB, &old->fb, "remove framebuffer");
        munmap(old->pixels, old->mem.size);
        struct drm_mode_destroy_dumb drop = { .handle = old->mem.handle };
        drm_ioctl(fd, DRM_IOCTL_MODE_DESTROY_DUMB, &drop, "destroy dumb");
    }
    *old = s;
    dprintf(kmsg, "<6>HV-FOCUS-MODE %d %u %u\n", guest, mode.hdisplay, mode.vdisplay);
}

static void refresh(int fd, uint32_t connector, uint32_t crtc, struct scanout *s)
{
    struct drm_mode_modeinfo modes[128];
    struct drm_mode_get_connector info = { .connector_id = connector };
    /* A zero-count GETCONNECTOR forces detection. Reuse the returned count
       to retrieve modes; a concurrent hotplug can change it again. */
    drm_ioctl(fd, DRM_IOCTL_MODE_GETCONNECTOR, &info, "detect connector");
    if (!info.count_modes || info.count_modes > sizeof modes / sizeof *modes)
        return;
    unsigned capacity = info.count_modes;
    info.modes_ptr = (uintptr_t)modes;
    info.count_props = info.count_encoders = 0;
    drm_ioctl(fd, DRM_IOCTL_MODE_GETCONNECTOR, &info, "read modes");
    if (info.count_modes > capacity)
        return;
    for (unsigned i = 0; i < info.count_modes; i++) {
        struct drm_mode_modeinfo m = modes[i];
        if (!(m.type & DRM_MODE_TYPE_PREFERRED))
            continue;
        if (m.hdisplay != s->mode.hdisplay || m.vdisplay != s->mode.vdisplay)
            modeset(fd, connector, crtc, s, m);
        return;
    }
}

static int open_role(int role)
{
    for (int i = 0; i < 32; i++) {
        char path[32], name[80];
        snprintf(path, sizeof path, "/dev/input/event%d", i);
        int fd = open(path, O_RDONLY | O_NONBLOCK);
        if (fd < 0)
            continue;
        if (ioctl(fd, EVIOCGNAME(sizeof name), name) >= 0 &&
            ((role == 0 && (!strcmp(name, "FSC VM keyboard") || !strcmp(name, "QEMU Virtio Keyboard"))) ||
             (role == 1 && (!strcmp(name, "FSC VM tablet") || !strcmp(name, "QEMU Virtio Tablet")))))
            return fd;
        close(fd);
    }
    errno = ENODEV;
    fail("input device absent");
    return -1;
}

static long milliseconds(void)
{
    struct timespec now;
    if (clock_gettime(CLOCK_MONOTONIC, &now) < 0)
        fail("clock");
    return now.tv_sec * 1000L + now.tv_nsec / 1000000;
}

int main(int argc, char **argv)
{
    if (argc != 3 || (strcmp(argv[1], "0") && strcmp(argv[1], "1")))
        return 2;
    guest = atoi(argv[1]);
    bool managed = !strcmp(argv[2], "managed"), heartbeat = true;
    kmsg = open("/dev/kmsg", O_WRONLY);
    if (kmsg < 0)
        return 1;
    struct pollfd inputs[] = {
        { open_role(0), POLLIN, 0 }, { open_role(1), POLLIN, 0 },
    };
    int fd = open("/dev/dri/card0", O_RDWR);
    if (fd < 0)
        fail("open DRM card");
    uint32_t connectors[16], crtcs[16];
    struct drm_mode_card_res res = { .connector_id_ptr = (uintptr_t)connectors,
        .crtc_id_ptr = (uintptr_t)crtcs, .count_connectors = 16, .count_crtcs = 16 };
    drm_ioctl(fd, DRM_IOCTL_MODE_GETRESOURCES, &res, "DRM resources");
    if (res.count_connectors != 1 || res.count_crtcs != 1) {
        errno = EINVAL;
        fail("expected one scanout");
    }
    struct scanout s = {0};
    refresh(fd, connectors[0], crtcs[0], &s);
    if (!s.fb) {
        errno = ENODEV;
        fail("no preferred mode");
    }
    dprintf(kmsg, "<6>HV-FOCUS-READY %d\n", guest);
    int beat = 0, x = -1, y = -1;
    bool moved = false;
    long next_mode = 0, next_beat = 0;
    for (;;) {
        long now = milliseconds();
        if (now >= next_mode) {
            refresh(fd, connectors[0], crtcs[0], &s);
            next_mode = now + 250;
        }
        if (managed && heartbeat && now >= next_beat) {
            dprintf(kmsg, "<6>HV-HEARTBEAT %d\n", ++beat);
            next_beat = now + 750;
        }
        if (poll(inputs, sizeof inputs / sizeof *inputs, 100) < 0 && errno != EINTR)
            fail("poll evdev");
        for (unsigned i = 0; i < sizeof inputs / sizeof *inputs; i++) {
            if (!(inputs[i].revents & POLLIN))
                continue;
            struct input_event events[32];
            ssize_t n = read(inputs[i].fd, events, sizeof events);
            if (n < 0 && errno != EAGAIN && errno != EINTR)
                fail("read evdev");
            for (ssize_t j = 0; j < n / (ssize_t)sizeof *events; j++) {
                struct input_event e = events[j];
                if (e.type == EV_KEY) {
                    dprintf(kmsg, "<6>HV-FOCUS-KEY %d %d %d\n", guest, e.code, e.value);
                    if (i == 0 && e.value == 1) {
                        if (e.code == KEY_A || e.code == KEY_B)
                            damage(fd, &s, e.code == KEY_A ? 1 : 2);
                        else if (managed && guest == 1 && (e.code == KEY_F11 || e.code == KEY_F12))
                            heartbeat = e.code == KEY_F12;
                    }
                } else if (e.type == EV_ABS && e.code == ABS_X) {
                    x = e.value;
                    moved = true;
                } else if (e.type == EV_ABS && e.code == ABS_Y) {
                    y = e.value;
                    moved = true;
                } else if (e.type == EV_SYN && e.code == SYN_REPORT && moved && x >= 0 && y >= 0) {
                    dprintf(kmsg, "<6>HV-FOCUS-POINTER %d %d %d\n", guest, x, y);
                    moved = false;
                }
            }
        }
    }
}
