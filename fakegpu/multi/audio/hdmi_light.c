/* hdmi_light: a minimal "compositor" for the HDMI/DP audio hotplug check.
 * Keeps every connected external connector (HDMI-A, DP) lit with its first
 * mode on a free CRTC, and turns the CRTC off when the connector goes
 * disconnected, as a desktop compositor does on a hotplug uevent.  i915
 * enables/disables display audio (and so the ELD the HDA codec sees) only
 * on those modesets.  Polls connector status (which re-runs detect) every
 * 250 ms; logs "[light] ..." lines; runs until killed (keeps DRM master).
 * usage: hdmi_light [/dev/dri/card0] */
#include <drm/drm.h>
#include <drm/drm_mode.h>
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

#ifndef DRM_MODE_CONNECTED
#define DRM_MODE_CONNECTED 1
#endif
#define MAXC 16
static int fd;

static int io(unsigned long req, void *arg)
{
    int rc;
    do rc = ioctl(fd, req, arg); while (rc < 0 && errno == EINTR);
    return rc;
}

struct out {
    uint32_t conn, crtc, fb, type;
    int lit;
};

static uint32_t crtcs[MAXC], conns[MAXC], encs[MAXC];
static struct drm_mode_card_res res;
static uint32_t crtc_busy;            /* bitmask of crtc indices we hold */

static int get_conn(uint32_t id, struct drm_mode_get_connector *c,
                    struct drm_mode_modeinfo *m, uint32_t *enc_ids)
{
    struct drm_mode_modeinfo modes[64];
    uint32_t e[MAXC];
    memset(c, 0, sizeof *c);
    c->connector_id = id;
    if (io(DRM_IOCTL_MODE_GETCONNECTOR, c) < 0) return -1;
    if (c->count_modes > 64) c->count_modes = 64;
    if (c->count_encoders > MAXC) c->count_encoders = MAXC;
    c->modes_ptr = (uintptr_t)modes;
    c->encoders_ptr = (uintptr_t)e;
    c->count_props = 0;
    if (io(DRM_IOCTL_MODE_GETCONNECTOR, c) < 0) return -1;
    if (c->count_modes) *m = modes[0];
    for (uint32_t i = 0; i < c->count_encoders && i < MAXC; i++) enc_ids[i] = e[i];
    return 0;
}

static int light(struct out *o, struct drm_mode_get_connector *c,
                 struct drm_mode_modeinfo *m, uint32_t *enc_ids)
{
    uint32_t possible = 0;
    for (uint32_t i = 0; i < c->count_encoders; i++) {
        struct drm_mode_get_encoder e = { .encoder_id = enc_ids[i] };
        if (io(DRM_IOCTL_MODE_GETENCODER, &e) == 0) possible |= e.possible_crtcs;
    }
    /* highest-index free crtc: keep pipe A for whatever drives the eDP */
    int ci = -1;
    for (int i = (int)res.count_crtcs - 1; i >= 0; i--)
        if ((possible >> i & 1) && !(crtc_busy >> i & 1)) { ci = i; break; }
    if (ci < 0) { printf("[light] conn %u: no free crtc\n", o->conn); return -1; }

    struct drm_mode_create_dumb d = { .width = m->hdisplay, .height = m->vdisplay, .bpp = 32 };
    if (io(DRM_IOCTL_MODE_CREATE_DUMB, &d) < 0) { perror("[light] create_dumb"); return -1; }
    struct drm_mode_fb_cmd f = { .width = d.width, .height = d.height, .pitch = d.pitch,
                                 .bpp = 32, .depth = 24, .handle = d.handle };
    if (io(DRM_IOCTL_MODE_ADDFB, &f) < 0) { perror("[light] addfb"); return -1; }
    struct drm_mode_crtc s = { .crtc_id = crtcs[ci], .fb_id = f.fb_id, .mode_valid = 1,
                               .set_connectors_ptr = (uintptr_t)&o->conn,
                               .count_connectors = 1, .mode = *m };
    if (io(DRM_IOCTL_MODE_SETCRTC, &s) < 0) {
        printf("[light] conn %u: setcrtc %u failed errno=%d\n", o->conn, crtcs[ci], errno);
        io(DRM_IOCTL_MODE_RMFB, &f.fb_id);
        return -1;
    }
    o->crtc = (uint32_t)ci; o->fb = f.fb_id; o->lit = 1; crtc_busy |= 1u << ci;
    printf("[light] conn %u type %u: on crtc %u %s\n", o->conn, o->type, crtcs[ci], m->name);
    return 0;
}

static void dark(struct out *o)
{
    struct drm_mode_crtc s = { .crtc_id = crtcs[o->crtc] };
    if (io(DRM_IOCTL_MODE_SETCRTC, &s) < 0)
        printf("[light] conn %u: crtc off failed errno=%d\n", o->conn, errno);
    io(DRM_IOCTL_MODE_RMFB, &o->fb);
    crtc_busy &= ~(1u << o->crtc); o->lit = 0;
    printf("[light] conn %u: off\n", o->conn);
}

int main(int argc, char **argv)
{
    fd = open(argc > 1 ? argv[1] : "/dev/dri/card0", O_RDWR | O_CLOEXEC);
    if (fd < 0) { perror("[light] open"); return 1; }
    if (io(DRM_IOCTL_SET_MASTER, NULL) < 0) printf("[light] no master errno=%d\n", errno);
    if (io(DRM_IOCTL_MODE_GETRESOURCES, &res) < 0) { perror("[light] res"); return 1; }
    if (res.count_crtcs > MAXC || res.count_connectors > MAXC || res.count_encoders > MAXC) return 1;
    res.crtc_id_ptr = (uintptr_t)crtcs;
    res.connector_id_ptr = (uintptr_t)conns;
    res.encoder_id_ptr = (uintptr_t)encs;
    res.count_fbs = 0;
    if (io(DRM_IOCTL_MODE_GETRESOURCES, &res) < 0) { perror("[light] res"); return 1; }

    struct out outs[MAXC];
    int n = 0;
    for (uint32_t i = 0; i < res.count_connectors; i++) {
        struct drm_mode_get_connector c; struct drm_mode_modeinfo m; uint32_t e[MAXC];
        if (get_conn(conns[i], &c, &m, e) < 0) continue;
        if (c.connector_type != DRM_MODE_CONNECTOR_HDMIA &&
            c.connector_type != DRM_MODE_CONNECTOR_DisplayPort) continue;
        outs[n++] = (struct out){ .conn = conns[i], .type = c.connector_type };
    }
    printf("[light] watching %d external connector(s)\n", n);
    fflush(stdout);
    for (;;) {
        for (int k = 0; k < n; k++) {
            struct drm_mode_get_connector c; struct drm_mode_modeinfo m; uint32_t e[MAXC];
            if (get_conn(outs[k].conn, &c, &m, e) < 0) continue;
            int up = c.connection == DRM_MODE_CONNECTED && c.count_modes > 0;
            if (up && !outs[k].lit) light(&outs[k], &c, &m, e);
            else if (!up && outs[k].lit) dark(&outs[k]);
        }
        fflush(stdout);
        usleep(250000);
    }
}
