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
#include <sys/time.h>
#include <unistd.h>

#ifndef DRM_MODE_CONNECTED
#define DRM_MODE_CONNECTED 1
#endif

static int do_ioctl(int fd, unsigned long request, void *arg, const char *name)
{
    int rc;

    do {
        rc = ioctl(fd, request, arg);
    } while (rc < 0 && errno == EINTR);

    if (rc < 0)
        fprintf(stderr, "[kms] %s failed: errno=%d (%s)\n", name, errno, strerror(errno));
    return rc;
}

/*
 * hold < 0: "hold the display until the harness stops the VM".  Write a
 * ready marker the init script polls for, then sleep forever with the DRM fd
 * (and therefore the framebuffer and DRM master) kept open.  Exiting would
 * close the fd, which makes drm_fb_release() remove the scanned-out fb
 * (disabling the plane) and drops master (fbdev restore).
 */
static const char *flip_status = "not-attempted";

static void hold_forever(void)
{
    FILE *marker = fopen("/kms_ready", "w");
    if (marker) {
        fprintf(marker, "flip=%s\n", flip_status);
        fclose(marker);
    }
    printf("[kms] holding display (flip=%s)\n", flip_status);
    fflush(stdout);
    for (;;)
        pause();
}

static uint32_t first_possible_crtc(const struct drm_mode_card_res *res,
                                    const uint32_t *crtcs,
                                    uint32_t possible_crtcs)
{
    for (uint32_t index = 0; index < res->count_crtcs; index++) {
        if (possible_crtcs & (1u << index))
            return crtcs[index];
    }
    return res->count_crtcs ? crtcs[0] : 0;
}

static void fill_pattern(uint32_t *pixels, uint32_t width, uint32_t height, uint32_t pitch)
{
    static const char sig0[] = "FSC-I915-KMS-PROBE-20260511\n";
    static const char sig1[] = "FSC-I915-KMS-PAGE1-20260511\n";
    uint32_t stride = pitch / 4;

    for (uint32_t y = 0; y < height; y++) {
        for (uint32_t x = 0; x < width; x++) {
            uint8_t r = (uint8_t)((x * 255u) / (width ? width : 1));
            uint8_t g = (uint8_t)((y * 255u) / (height ? height : 1));
            uint8_t b = (uint8_t)((x ^ y) & 0xff);
            pixels[y * stride + x] = 0xff000000u | ((uint32_t)r << 16) |
                                     ((uint32_t)g << 8) | b;
        }
    }

    memcpy((uint8_t *)pixels, sig0, sizeof(sig0) - 1);
    if (pitch >= 4096)
        memcpy((uint8_t *)pixels + 4096, sig1, sizeof(sig1) - 1);
}

int main(int argc, char **argv)
{
    const char *path = argc > 1 ? argv[1] : "/dev/dri/card0";
    int hold_seconds = argc > 2 ? atoi(argv[2]) : 60;
    int sync_only = argc > 3 && strcmp(argv[3], "--sync") == 0;
    int fd = open(path, O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        fprintf(stderr, "[kms] open %s failed: errno=%d (%s)\n", path, errno, strerror(errno));
        return 1;
    }

    if (do_ioctl(fd, DRM_IOCTL_SET_MASTER, NULL, "SET_MASTER") < 0 && errno != EINVAL)
        fprintf(stderr, "[kms] continuing without DRM master\n");

    struct drm_mode_card_res res;
    memset(&res, 0, sizeof(res));
    if (do_ioctl(fd, DRM_IOCTL_MODE_GETRESOURCES, &res, "GETRESOURCES(counts)") < 0)
        return 1;

    uint32_t *crtcs = calloc(res.count_crtcs ? res.count_crtcs : 1, sizeof(*crtcs));
    uint32_t *connectors = calloc(res.count_connectors ? res.count_connectors : 1, sizeof(*connectors));
    uint32_t *encoders = calloc(res.count_encoders ? res.count_encoders : 1, sizeof(*encoders));
    if (!crtcs || !connectors || !encoders) {
        fprintf(stderr, "[kms] allocation failed\n");
        return 1;
    }

    res.crtc_id_ptr = (uintptr_t)crtcs;
    res.connector_id_ptr = (uintptr_t)connectors;
    res.encoder_id_ptr = (uintptr_t)encoders;
    if (do_ioctl(fd, DRM_IOCTL_MODE_GETRESOURCES, &res, "GETRESOURCES(ids)") < 0)
        return 1;

    uint32_t connector_id = 0;
    uint32_t encoder_id = 0;
    struct drm_mode_modeinfo mode;
    memset(&mode, 0, sizeof(mode));

    for (uint32_t i = 0; i < res.count_connectors; i++) {
        struct drm_mode_get_connector conn;
        memset(&conn, 0, sizeof(conn));
        conn.connector_id = connectors[i];
        if (do_ioctl(fd, DRM_IOCTL_MODE_GETCONNECTOR, &conn, "GETCONNECTOR(counts)") < 0)
            continue;
        if (conn.connection != DRM_MODE_CONNECTED || conn.count_modes == 0)
            continue;

        struct drm_mode_modeinfo *modes = calloc(conn.count_modes, sizeof(*modes));
        uint32_t *conn_encoders = calloc(conn.count_encoders ? conn.count_encoders : 1,
                                         sizeof(*conn_encoders));
        if (!modes || !conn_encoders) {
            free(modes);
            free(conn_encoders);
            continue;
        }

        conn.modes_ptr = (uintptr_t)modes;
        conn.encoders_ptr = (uintptr_t)conn_encoders;
        conn.props_ptr = 0;
        conn.prop_values_ptr = 0;
        conn.count_props = 0;
        if (do_ioctl(fd, DRM_IOCTL_MODE_GETCONNECTOR, &conn, "GETCONNECTOR(data)") == 0 &&
            conn.connection == DRM_MODE_CONNECTED && conn.count_modes > 0) {
            connector_id = conn.connector_id;
            encoder_id = conn.encoder_id ? conn.encoder_id : conn_encoders[0];
            mode = modes[0];
            printf("[kms] connector=%u encoder=%u mode=%s %ux%u\n",
                   connector_id, encoder_id, mode.name, mode.hdisplay, mode.vdisplay);
            free(modes);
            free(conn_encoders);
            break;
        }
        free(modes);
        free(conn_encoders);
    }

    if (!connector_id || !encoder_id) {
        fprintf(stderr, "[kms] no connected connector with modes\n");
        return 1;
    }

    struct drm_mode_get_encoder enc;
    memset(&enc, 0, sizeof(enc));
    enc.encoder_id = encoder_id;
    if (do_ioctl(fd, DRM_IOCTL_MODE_GETENCODER, &enc, "GETENCODER") < 0)
        return 1;

    uint32_t crtc_id = enc.crtc_id ? enc.crtc_id : first_possible_crtc(&res, crtcs, enc.possible_crtcs);
    if (!crtc_id) {
        fprintf(stderr, "[kms] no usable crtc\n");
        return 1;
    }
    printf("[kms] encoder possible_crtcs=0x%x current_crtc=%u selected_crtc=%u\n",
           enc.possible_crtcs, enc.crtc_id, crtc_id);

    struct drm_mode_create_dumb create;
    memset(&create, 0, sizeof(create));
    create.width = mode.hdisplay;
    create.height = mode.vdisplay;
    create.bpp = 32;
    if (do_ioctl(fd, DRM_IOCTL_MODE_CREATE_DUMB, &create, "CREATE_DUMB") < 0)
        return 1;

    struct drm_mode_fb_cmd fb;
    memset(&fb, 0, sizeof(fb));
    fb.width = create.width;
    fb.height = create.height;
    fb.pitch = create.pitch;
    fb.bpp = 32;
    fb.depth = 24;
    fb.handle = create.handle;
    if (do_ioctl(fd, DRM_IOCTL_MODE_ADDFB, &fb, "ADDFB") < 0)
        return 1;

    struct drm_mode_map_dumb map;
    memset(&map, 0, sizeof(map));
    map.handle = create.handle;
    if (do_ioctl(fd, DRM_IOCTL_MODE_MAP_DUMB, &map, "MAP_DUMB") < 0)
        return 1;

    void *addr = mmap(NULL, create.size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, map.offset);
    if (addr == MAP_FAILED) {
        fprintf(stderr, "[kms] mmap dumb failed: errno=%d (%s)\n", errno, strerror(errno));
        return 1;
    }

    fill_pattern(addr, create.width, create.height, create.pitch);

    struct drm_mode_crtc crtc;
    memset(&crtc, 0, sizeof(crtc));
    crtc.set_connectors_ptr = (uintptr_t)&connector_id;
    crtc.count_connectors = 1;
    crtc.crtc_id = crtc_id;
    crtc.fb_id = fb.fb_id;
    crtc.mode_valid = 1;
    crtc.mode = mode;
    if (do_ioctl(fd, DRM_IOCTL_MODE_SETCRTC, &crtc, "SETCRTC") < 0)
        return 1;

    printf("[kms] set crtc=%u fb=%u handle=%u pitch=%u size=%llu hold=%d\n",
           crtc_id, fb.fb_id, create.handle, create.pitch,
           (unsigned long long)create.size, hold_seconds);
    fflush(stdout);

    /*
     * Allocate a second dumb buffer, fill it with a complementary pattern,
     * and issue an async page flip.  Exercises the GEN9 PLANE_FLIP_DONE
     * IRQ source: i915 records the new SURF, fires FLIP_DONE, the kernel
     * delivers the flip event via the same vblank-event pipeline.  We just
     * read the event back from the fd to confirm delivery.
     */
    struct drm_mode_create_dumb create2;
    memset(&create2, 0, sizeof(create2));
    create2.width = mode.hdisplay;
    create2.height = mode.vdisplay;
    create2.bpp = 32;
    if (do_ioctl(fd, DRM_IOCTL_MODE_CREATE_DUMB, &create2, "CREATE_DUMB(flip)") < 0)
        goto hold;

    struct drm_mode_fb_cmd fb2;
    memset(&fb2, 0, sizeof(fb2));
    fb2.width = create2.width;
    fb2.height = create2.height;
    fb2.pitch = create2.pitch;
    fb2.bpp = 32;
    fb2.depth = 24;
    fb2.handle = create2.handle;
    if (do_ioctl(fd, DRM_IOCTL_MODE_ADDFB, &fb2, "ADDFB(flip)") < 0)
        goto hold;

    struct drm_mode_map_dumb map2;
    memset(&map2, 0, sizeof(map2));
    map2.handle = create2.handle;
    if (do_ioctl(fd, DRM_IOCTL_MODE_MAP_DUMB, &map2, "MAP_DUMB(flip)") < 0)
        goto hold;

    void *addr2 = mmap(NULL, create2.size, PROT_READ | PROT_WRITE,
                       MAP_SHARED, fd, map2.offset);
    if (addr2 == MAP_FAILED) {
        fprintf(stderr, "[kms] mmap flip buffer failed: errno=%d (%s)\n",
                errno, strerror(errno));
        goto hold;
    }
    /* Invert the gradient so it's visibly distinct from the first buffer. */
    uint32_t stride2 = create2.pitch / 4;
    for (uint32_t y = 0; y < create2.height; y++)
        for (uint32_t x = 0; x < create2.width; x++)
            ((uint32_t *)addr2)[y * stride2 + x] = 0xff000000u |
                ((uint8_t)(0xff - ((x * 255u) / create2.width)) << 16) |
                ((uint8_t)(0xff - ((y * 255u) / create2.height)) << 8) |
                (uint8_t)~((x ^ y) & 0xff);

    /* Give Linux a moment for the SETCRTC commit cleanup_work to clear
     * crtc->commit; otherwise PAGE_FLIP returns EBUSY immediately. */
    sleep(2);

    struct drm_mode_crtc_page_flip flip;
    memset(&flip, 0, sizeof(flip));
    flip.crtc_id = crtc_id;
    flip.fb_id = fb2.fb_id;
    flip.flags = DRM_MODE_PAGE_FLIP_EVENT | (sync_only ? 0 : DRM_MODE_PAGE_FLIP_ASYNC);
    flip.user_data = 0xfeedbeef;
    if (do_ioctl(fd, DRM_IOCTL_MODE_PAGE_FLIP, &flip, "PAGE_FLIP") < 0) {
        if (sync_only) {
            flip_status = "failed";
            goto hold;
        }
        /* ASYNC flag isn't always supported; fall back to non-async. */
        flip.flags = DRM_MODE_PAGE_FLIP_EVENT;
        if (do_ioctl(fd, DRM_IOCTL_MODE_PAGE_FLIP, &flip, "PAGE_FLIP(sync)") < 0) {
            flip_status = "failed";
            goto hold;
        }
    }
    flip_status = "submitted";
    printf("[kms] page_flip submitted crtc=%u fb=%u\n", crtc_id, fb2.fb_id);
    fflush(stdout);

    /* Poll briefly for the flip-complete event; not fatal if it doesn't
     * arrive — async flip completion depends on backend FLIP_DONE IRQ. */
    char ev_buf[1024];
    struct timeval tv = { .tv_sec = 2, .tv_usec = 0 };
    fd_set rfds;
    FD_ZERO(&rfds);
    FD_SET(fd, &rfds);
    if (select(fd + 1, &rfds, NULL, NULL, &tv) > 0) {
        ssize_t n = read(fd, ev_buf, sizeof(ev_buf));
        if (n > 0) {
            printf("[kms] flip event delivered (%zd bytes)\n", n);
            flip_status = "delivered";
        }
        else
            printf("[kms] flip event read returned %zd errno=%d\n", n, errno);
    } else {
        printf("[kms] flip event not delivered within timeout\n");
    }
    fflush(stdout);

hold:
    if (hold_seconds < 0)
        hold_forever();
    if (hold_seconds > 0)
        sleep((unsigned int)hold_seconds);
    return 0;
}
