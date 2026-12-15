/* kms_matrix: modeset / hotplug exerciser for the fakegpu kms hook.
 * Raw DRM ioctls only (static, no libdrm).  Output lines start with "[km]".
 *
 *   kms_matrix list                       connectors, status, modes
 *   kms_matrix set CONN all|WxH[@R]|N...  modeset each mode from scratch on
 *                                         CONN (dumb fb + SETCRTC + flip
 *                                         event + link-status), one
 *                                         "[km] RESULT" line each
 *   kms_matrix wait CONN connected|disconnected SECS
 *   kms_matrix off                        disable every CRTC (what a desktop
 *                                         does when its output goes away)
 *   kms_matrix hold CONN [WxH]            set a mode and hold the fd forever
 *                                         (writes /kms_ready, like drm_kms_probe)
 */
#include <drm/drm.h>
#include <drm/drm_mode.h>
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/select.h>
#include <time.h>
#include <unistd.h>

static int fd;
static uint32_t crtcs[16], conns[32], ncrtc, nconn;

static int xioctl(unsigned long req, void *arg)
{
    int rc;
    do rc = ioctl(fd, req, arg); while (rc < 0 && errno == EINTR);
    return rc;
}

static const char *type_name(uint32_t t)
{
    switch (t) {
    case 10: return "DP"; case 11: return "HDMI-A"; case 12: return "HDMI-B";
    case 14: return "eDP"; case 1: return "VGA"; case 3: return "DVI-D";
    default: return "Unknown";
    }
}

struct conn_info {
    uint32_t id, status, enc, possible_crtcs, nmodes;
    char name[32];
    struct drm_mode_modeinfo modes[128];
    uint32_t link_status_prop; uint64_t link_status;
};

static int get_conn(uint32_t id, struct conn_info *ci)
{
    struct drm_mode_get_connector c;
    uint32_t encs[8], props[64]; uint64_t vals[64];
    memset(&c, 0, sizeof c); c.connector_id = id;
    if (xioctl(DRM_IOCTL_MODE_GETCONNECTOR, &c) < 0) return -1;
    if (c.count_modes > 128) c.count_modes = 128;
    if (c.count_encoders > 8) c.count_encoders = 8;
    if (c.count_props > 64) c.count_props = 64;
    c.modes_ptr = (uintptr_t)ci->modes; c.encoders_ptr = (uintptr_t)encs;
    c.props_ptr = (uintptr_t)props; c.prop_values_ptr = (uintptr_t)vals;
    if (xioctl(DRM_IOCTL_MODE_GETCONNECTOR, &c) < 0) return -1;
    ci->id = id; ci->status = c.connection; ci->nmodes = c.count_modes > 128 ? 128 : c.count_modes;
    snprintf(ci->name, sizeof ci->name, "%s-%u", type_name(c.connector_type), c.connector_type_id);
    ci->enc = c.encoder_id ? c.encoder_id : (c.count_encoders ? encs[0] : 0);
    ci->possible_crtcs = 0;
    for (uint32_t i = 0; i < c.count_encoders && i < 8; i++) {
        struct drm_mode_get_encoder e; memset(&e, 0, sizeof e); e.encoder_id = encs[i];
        if (xioctl(DRM_IOCTL_MODE_GETENCODER, &e) == 0) ci->possible_crtcs |= e.possible_crtcs;
    }
    ci->link_status_prop = 0;
    for (uint32_t i = 0; i < c.count_props && i < 64; i++) {
        struct drm_mode_get_property p; memset(&p, 0, sizeof p); p.prop_id = props[i];
        if (xioctl(DRM_IOCTL_MODE_GETPROPERTY, &p) == 0 && !strcmp(p.name, "link-status")) {
            ci->link_status_prop = props[i]; ci->link_status = vals[i];
        }
    }
    return 0;
}

static int find_conn(const char *name, struct conn_info *ci)
{
    for (uint32_t i = 0; i < nconn; i++)
        if (get_conn(conns[i], ci) == 0 && !strcmp(ci->name, name)) return 0;
    return -1;
}

static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec / 1e9; }

static void pattern(uint32_t *px, uint32_t w, uint32_t h, uint32_t pitch, uint32_t seed)
{
    for (uint32_t y = 0; y < h; y++)
        for (uint32_t x = 0; x < w; x++)
            px[y * (pitch / 4) + x] = 0xff000000u | (((x * 255u / w) ^ seed) & 0xff) << 16 | ((y * 255u / h) & 0xff) << 8 | ((x ^ y ^ seed) & 0xff);
}

struct fbuf { uint32_t fb, handle; uint64_t size; void *map; };

static int mkfb(uint32_t w, uint32_t h, uint32_t seed, struct fbuf *f)
{
    struct drm_mode_create_dumb c; memset(&c, 0, sizeof c);
    c.width = w; c.height = h; c.bpp = 32;
    if (xioctl(DRM_IOCTL_MODE_CREATE_DUMB, &c) < 0) return -1;
    struct drm_mode_fb_cmd fb; memset(&fb, 0, sizeof fb);
    fb.width = w; fb.height = h; fb.pitch = c.pitch; fb.bpp = 32; fb.depth = 24; fb.handle = c.handle;
    if (xioctl(DRM_IOCTL_MODE_ADDFB, &fb) < 0) return -1;
    struct drm_mode_map_dumb m; memset(&m, 0, sizeof m); m.handle = c.handle;
    if (xioctl(DRM_IOCTL_MODE_MAP_DUMB, &m) < 0) return -1;
    void *p = mmap(NULL, c.size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, m.offset);
    if (p == MAP_FAILED) return -1;
    pattern(p, w, h, c.pitch, seed);
    f->fb = fb.fb_id; f->handle = c.handle; f->size = c.size; f->map = p;
    return 0;
}

static void rmfb(struct fbuf *f)
{
    if (!f->fb) return;
    munmap(f->map, f->size);
    xioctl(DRM_IOCTL_MODE_RMFB, &f->fb);
    struct drm_mode_destroy_dumb d = { .handle = f->handle };
    xioctl(DRM_IOCTL_MODE_DESTROY_DUMB, &d);
    memset(f, 0, sizeof *f);
}

static uint32_t pick_crtc(struct conn_info *ci)
{
    for (uint32_t i = 0; i < ncrtc; i++) if (ci->possible_crtcs & (1u << i)) return crtcs[i];
    return 0;
}

/* Turn off every CRTC except `keep` so each modeset starts from scratch. */
static void others_off(uint32_t keep)
{
    for (uint32_t i = 0; i < ncrtc; i++) {
        if (crtcs[i] == keep) continue;
        struct drm_mode_crtc c; memset(&c, 0, sizeof c); c.crtc_id = crtcs[i];
        xioctl(DRM_IOCTL_MODE_SETCRTC, &c);
    }
}

static int wait_event(double secs)
{
    char buf[1024];
    struct timeval tv = { (time_t)secs, (suseconds_t)((secs - (int)secs) * 1e6) };
    fd_set r; FD_ZERO(&r); FD_SET(fd, &r);
    if (select(fd + 1, &r, NULL, NULL, &tv) > 0 && read(fd, buf, sizeof buf) > 0) return 0;
    return -1;
}

static int modeset(struct conn_info *ci, struct drm_mode_modeinfo *m, int hold)
{
    uint32_t crtc = pick_crtc(ci);
    struct fbuf a = {0}, b = {0};
    const char *why = "";
    double t0 = now();
    int ok = 0;
    if (!crtc) { why = "no crtc"; goto out; }
    others_off(crtc);
    /* from scratch: the target CRTC off too */
    { struct drm_mode_crtc c; memset(&c, 0, sizeof c); c.crtc_id = crtc; xioctl(DRM_IOCTL_MODE_SETCRTC, &c); }
    if (mkfb(m->hdisplay, m->vdisplay, 0x00, &a) || mkfb(m->hdisplay, m->vdisplay, 0x5a, &b)) { why = "fb"; goto out; }
    struct drm_mode_crtc c; memset(&c, 0, sizeof c);
    c.crtc_id = crtc; c.fb_id = a.fb; c.set_connectors_ptr = (uintptr_t)&ci->id; c.count_connectors = 1;
    c.mode = *m; c.mode_valid = 1;
    if (xioctl(DRM_IOCTL_MODE_SETCRTC, &c) < 0) { why = strerror(errno); goto out; }
    /* page flip with event: the pipe must be running and vblank-driven */
    struct drm_mode_crtc_page_flip f; memset(&f, 0, sizeof f);
    f.crtc_id = crtc; f.fb_id = b.fb; f.flags = DRM_MODE_PAGE_FLIP_EVENT;
    int tries = 0;
    while (xioctl(DRM_IOCTL_MODE_PAGE_FLIP, &f) < 0) {
        if (errno != EBUSY || ++tries > 50) { why = "page_flip"; goto out; }
        usleep(100000);
    }
    if (wait_event(5.0)) { why = "no flip event"; goto out; }
    /* the source's 2 s post-training link check has run by now; a BAD
     * link-status means the kernel fell back to lower link parameters and
     * wants userspace to commit again (what compositors do). */
    int retries = 0;
    for (;;) {
        sleep(3);
        struct conn_info after;
        if (get_conn(ci->id, &after) == 0 && after.link_status_prop && after.link_status != 0) {
            if (++retries > 3) { why = "link-status BAD"; goto out; }
            printf("[km] %s link-status BAD: re-commit #%d\n", ci->name, retries);
            if (xioctl(DRM_IOCTL_MODE_SETCRTC, &c) < 0) { why = "re-commit"; goto out; }
            continue;
        }
        break;
    }
    if (retries) { static char r[32]; snprintf(r, sizeof r, "after %d link retrain(s)", retries); why = r; }
    ok = 1;
out:
    printf("[km] RESULT %s %s %ux%u@%u clock=%u %s%s%s (%.1fs)\n", ci->name, m->name, m->hdisplay, m->vdisplay,
           m->vrefresh, m->clock, ok ? "PASS" : "FAIL", *why ? " " : "", why, now() - t0);
    fflush(stdout);
    if (ok && hold) {
        FILE *mk = fopen("/kms_ready", "w");
        if (mk) { fprintf(mk, "flip=delivered conn=%s mode=%s\n", ci->name, m->name); fclose(mk); }
        printf("[kms] holding display (flip=delivered)\n"); fflush(stdout);
        for (;;) pause();
    }
    rmfb(&b);
    /* keep fb a on screen until the next modeset replaces it */
    return ok ? 0 : 1;
}

static int match_mode(struct conn_info *ci, const char *spec)
{
    char *end; long n = strtol(spec, &end, 10);
    if (*end == 0 && n >= 0 && n < (long)ci->nmodes) return (int)n;
    unsigned w = 0, h = 0, r = 0;
    if (sscanf(spec, "%ux%u@%u", &w, &h, &r) < 2) return -1;
    for (uint32_t i = 0; i < ci->nmodes; i++)
        if (ci->modes[i].hdisplay == w && ci->modes[i].vdisplay == h && (!r || ci->modes[i].vrefresh == r)) return (int)i;
    return -1;
}

int main(int argc, char **argv)
{
    setvbuf(stdout, NULL, _IOLBF, 0);
    if (argc < 2) { fprintf(stderr, "usage: see source\n"); return 2; }
    fd = open("/dev/dri/card0", O_RDWR | O_CLOEXEC);
    if (fd < 0) { printf("[km] open card0 failed: %s\n", strerror(errno)); return 1; }
    xioctl(DRM_IOCTL_SET_MASTER, NULL);
    struct drm_mode_card_res res; memset(&res, 0, sizeof res);
    if (xioctl(DRM_IOCTL_MODE_GETRESOURCES, &res) < 0) return 1;
    if (res.count_crtcs > 16) res.count_crtcs = 16;
    if (res.count_connectors > 32) res.count_connectors = 32;
    res.crtc_id_ptr = (uintptr_t)crtcs; res.connector_id_ptr = (uintptr_t)conns;
    res.count_encoders = 0; res.count_fbs = 0;
    if (xioctl(DRM_IOCTL_MODE_GETRESOURCES, &res) < 0) return 1;
    ncrtc = res.count_crtcs; nconn = res.count_connectors;
    static struct conn_info ci;

    if (!strcmp(argv[1], "list")) {
        for (uint32_t i = 0; i < nconn; i++) {
            if (get_conn(conns[i], &ci)) continue;
            printf("[km] conn %s status=%s modes=%u:", ci.name,
                   ci.status == 1 ? "connected" : ci.status == 2 ? "disconnected" : "unknown", ci.nmodes);
            for (uint32_t m = 0; m < ci.nmodes; m++)
                printf(" %ux%u@%u/%u", ci.modes[m].hdisplay, ci.modes[m].vdisplay, ci.modes[m].vrefresh, ci.modes[m].clock);
            printf("\n");
        }
        return 0;
    }
    if (!strcmp(argv[1], "off")) {
        others_off(0);
        printf("[km] all crtcs off\n");
        return 0;
    }
    if (argc < 3 || find_conn(argv[2], &ci)) { printf("[km] no connector %s\n", argc > 2 ? argv[2] : "?"); return 1; }
    if (!strcmp(argv[1], "wait")) {
        int want = argc > 3 && !strcmp(argv[3], "disconnected") ? 2 : 1;
        double secs = argc > 4 ? atof(argv[4]) : 30, t0 = now();
        while (now() - t0 < secs) {
            if (get_conn(ci.id, &ci) == 0 && ci.status == (uint32_t)want) {
                printf("[km] WAIT %s %s after %.1fs modes=%u\n", ci.name, argv[3], now() - t0, ci.nmodes);
                return 0;
            }
            usleep(250000);
        }
        printf("[km] WAIT %s %s TIMEOUT (status=%u)\n", ci.name, argv[3], ci.status);
        return 1;
    }
    if (!strcmp(argv[1], "set")) {
        int fails = 0;
        if (ci.status != 1) { printf("[km] RESULT %s - FAIL not connected\n", ci.name); return 1; }
        for (int a = 3; a < argc; a++) {
            if (!strcmp(argv[a], "all")) {
                for (uint32_t m = 0; m < ci.nmodes; m++) fails += modeset(&ci, &ci.modes[m], 0);
            } else {
                int m = match_mode(&ci, argv[a]);
                if (m < 0) { printf("[km] RESULT %s %s - FAIL mode not offered\n", ci.name, argv[a]); fails++; }
                else fails += modeset(&ci, &ci.modes[m], 0);
            }
        }
        return fails ? 1 : 0;
    }
    if (!strcmp(argv[1], "hold")) {
        int m = argc > 3 ? match_mode(&ci, argv[3]) : 0;
        if (m < 0 || ci.status != 1 || !ci.nmodes) { printf("[km] hold: nothing to hold on %s\n", ci.name); return 1; }
        return modeset(&ci, &ci.modes[m], 1);
    }
    return 2;
}
