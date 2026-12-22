/* ecmon: guest-side observer for the fakehid ACPI EC (static, busybox initrd).
 *
 *   ecmon [TIMEOUT_S]
 *
 * 1. enables the ec.c query debug lines (dynamic debug), prints a power
 *    supply / switch snapshot ("PS ..."),
 * 2. opens the evdev nodes the ACPI drivers create ("Lid Switch",
 *    "Power Button" of PNP0C0C, "Video Bus") and the ACPI netlink family
 *    (genetlink "acpi_event", what acpid/acpi_listen read),
 * 3. starts the EC model's script by writing 0xA5 to EC RAM 0xF0 through
 *    ec_sys (/sys/kernel/debug/ec/ec0/io, write_support=1),
 * 4. prints every input event ("EV ...") and ACPI event ("NL ...", followed
 *    by a fresh "PS ..." snapshot) until the model reports the script done
 *    (EC RAM 0xF2 = 0x5A) plus a settle time, or TIMEOUT_S,
 * 5. dumps the EC RAM as the OS sees it ("RAM <hex>").
 * Laptop session (when a DRM eDP connector and /sys/class/backlight exist,
 * i.e. i915 on the fake ADL-P GPU): ecmon also plays the desktop session's
 * part, as logind/gsd-power/a compositor do on a real laptop -- the kernel
 * itself does neither: lid close -> DPMS off on the eDP connector, lid open
 * -> DPMS on ("LIDACT ..."); KEY_BRIGHTNESSUP/DOWN -> backlight +-10% of max
 * ("BL ...").
 * Lines start with "[ecmon] " so verdict scripts can pick them out of the
 * serial log.
 */
#define _GNU_SOURCE
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <drm/drm.h>
#include <drm/drm_mode.h>
#include <linux/genetlink.h>
#include <linux/input.h>
#include <linux/netlink.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

#define P(...) do { printf("[ecmon] " __VA_ARGS__); fflush(stdout); } while (0)
#define ECIO "/sys/kernel/debug/ec/ec0/io"

static double now_s(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return ts.tv_sec + ts.tv_nsec / 1e9;
}

static int read_line(const char *path, char *buf, size_t n)
{
    FILE *f = fopen(path, "r");
    if (!f) return -1;
    if (!fgets(buf, (int)n, f)) { fclose(f); return -1; }
    fclose(f);
    buf[strcspn(buf, "\n")] = 0;
    return 0;
}

static void snapshot(void)
{
    static const char *keys[] = { "type", "online", "present", "status", "capacity",
        "capacity_level", "energy_now", "energy_full", "energy_full_design", "power_now",
        "voltage_now", "cycle_count", "technology", "model_name", "manufacturer", 0 };
    char line[2048] = "", val[128], path[512];
    DIR *d = opendir("/sys/class/power_supply");
    struct dirent *e;
    size_t o = 0;
    if (d) {
        while ((e = readdir(d))) {
            if (e->d_name[0] == '.') continue;
            o += snprintf(line + o, sizeof line - o, " | %s", e->d_name);
            for (int k = 0; keys[k]; k++) {
                snprintf(path, sizeof path, "/sys/class/power_supply/%s/%s", e->d_name, keys[k]);
                if (read_line(path, val, sizeof val) == 0) {
                    for (char *c = val; *c; c++) if (*c == ' ') *c = '_';
                    o += snprintf(line + o, sizeof line - o, " %s=%s", keys[k], val);
                }
            }
        }
        closedir(d);
    }
    P("PS t=%.3f%s\n", now_s(), line);
}

/* ------------------------------------------------------------ evdev */
struct evd { int fd; char name[80]; char phys[80]; };
static struct evd evs[16];
static int nevs;

static void open_inputs(void)
{
    char path[64], name[80], phys[80];
    for (int i = 0; i < 32 && nevs < 16; i++) {
        snprintf(path, sizeof path, "/dev/input/event%d", i);
        int fd = open(path, O_RDONLY | O_NONBLOCK);
        if (fd < 0) continue;
        memset(name, 0, sizeof name); memset(phys, 0, sizeof phys);
        ioctl(fd, EVIOCGNAME(sizeof name - 1), name);
        ioctl(fd, EVIOCGPHYS(sizeof phys - 1), phys);
        if (!strcmp(name, "Lid Switch") || !strcmp(name, "Power Button") ||
            !strcmp(name, "Sleep Button") || !strcmp(name, "Video Bus") ||
            !strcmp(name, "Intel HID events")) {
            evs[nevs].fd = fd;
            strcpy(evs[nevs].name, name);
            strcpy(evs[nevs].phys, phys);
            P("input event%d name=\"%s\" phys=%s\n", i, name, phys);
            if (!strcmp(name, "Lid Switch")) {
                unsigned long sw[1] = { 0 };
                ioctl(fd, EVIOCGSW(sizeof sw), sw);
                P("LID initial sw_lid=%lu\n", sw[0] & 1);
            }
            nevs++;
        } else close(fd);
    }
}


/* ------------------------------------------------------------ laptop session */
static int drm_fd = -1, drm_conn = -1, drm_dpms_prop = -1;
static char bl_dir[300];

static void laptop_init(void)
{
    DIR *d = opendir("/sys/class/backlight");
    struct dirent *e;
    if (d) {
        while ((e = readdir(d))) {
            if (e->d_name[0] == '.') continue;
            /* prefer the native (GPU) interface, as userspace does */
            if (!bl_dir[0] || !strcmp(e->d_name, "intel_backlight"))
                snprintf(bl_dir, sizeof bl_dir, "/sys/class/backlight/%s", e->d_name);
            P("backlight %s\n", e->d_name);
        }
        closedir(d);
    }
    drm_fd = open("/dev/dri/card0", O_RDWR);
    if (drm_fd < 0) return;
    struct drm_mode_card_res res = { 0 };
    if (ioctl(drm_fd, DRM_IOCTL_MODE_GETRESOURCES, &res) < 0 || !res.count_connectors) goto fail;
    uint32_t conns[16];
    res.count_connectors = res.count_connectors > 16 ? 16 : res.count_connectors;
    struct drm_mode_card_res r2 = { .connector_id_ptr = (uintptr_t)conns, .count_connectors = res.count_connectors };
    if (ioctl(drm_fd, DRM_IOCTL_MODE_GETRESOURCES, &r2) < 0) goto fail;
    for (unsigned i = 0; i < r2.count_connectors && drm_conn < 0; i++) {
        struct drm_mode_get_connector c = { .connector_id = conns[i] };
        if (ioctl(drm_fd, DRM_IOCTL_MODE_GETCONNECTOR, &c) < 0) continue;
        if (c.connector_type != DRM_MODE_CONNECTOR_eDP) continue;
        uint32_t props[64]; uint64_t vals[64];
        unsigned np = c.count_props > 64 ? 64 : c.count_props;
        struct drm_mode_get_connector c2 = { .connector_id = conns[i], .props_ptr = (uintptr_t)props,
                                             .prop_values_ptr = (uintptr_t)vals, .count_props = np };
        if (ioctl(drm_fd, DRM_IOCTL_MODE_GETCONNECTOR, &c2) < 0) continue;
        for (unsigned k = 0; k < np; k++) {
            struct drm_mode_get_property gp = { .prop_id = props[k] };
            if (ioctl(drm_fd, DRM_IOCTL_MODE_GETPROPERTY, &gp) == 0 && !strcmp(gp.name, "DPMS")) {
                drm_conn = conns[i];
                drm_dpms_prop = props[k];
                P("drm eDP connector=%d dpms=%llu status=%u\n", drm_conn, (unsigned long long)vals[k], c2.connection);
            }
        }
    }
    if (drm_conn >= 0) return;
fail:
    P("drm: no eDP connector with DPMS\n");
    close(drm_fd);
    drm_fd = -1;
}

static void laptop_lid(int closed)
{
    if (drm_fd < 0) return;
    struct drm_mode_obj_set_property sp = { .value = closed ? DRM_MODE_DPMS_OFF : DRM_MODE_DPMS_ON,
        .prop_id = drm_dpms_prop, .obj_id = drm_conn, .obj_type = DRM_MODE_OBJECT_CONNECTOR };
    int r = ioctl(drm_fd, DRM_IOCTL_MODE_OBJ_SETPROPERTY, &sp);
    P("LIDACT t=%.3f lid=%s dpms=%s rc=%d%s%s\n", now_s(), closed ? "closed" : "open", closed ? "off" : "on",
      r, r ? " " : "", r ? strerror(errno) : "");
}

static int sys_int(const char *dir, const char *f)
{
    char p[340], v[32];
    snprintf(p, sizeof p, "%s/%s", dir, f);
    return read_line(p, v, sizeof v) == 0 ? atoi(v) : -1;
}

static void laptop_brightness(int up)
{
    if (!bl_dir[0]) return;
    int max = sys_int(bl_dir, "max_brightness"), cur = sys_int(bl_dir, "brightness");
    if (max <= 0 || cur < 0) return;
    int step = max / 10, want = cur + (up ? step : -step);
    if (want > max) want = max;
    if (want < step) want = step;     /* never fully dark, as desktops do */
    char p[340], v[32];
    snprintf(p, sizeof p, "%s/brightness", bl_dir);
    int fd = open(p, O_WRONLY), ok = -1;
    if (fd >= 0) { snprintf(v, sizeof v, "%d", want); ok = write(fd, v, strlen(v)) > 0 ? 0 : -1; close(fd); }
    int actual = sys_int(bl_dir, "actual_brightness");
    P("BL t=%.3f key=%s dev=%s brightness=%d->%d actual=%d max=%d pct=%.1f rc=%d\n", now_s(), up ? "up" : "down",
      strrchr(bl_dir, '/') + 1, cur, want, actual, max, 100.0 * want / max, ok);
}

static void read_input(struct evd *e)
{
    struct input_event ev[16];
    ssize_t n;
    while ((n = read(e->fd, ev, sizeof ev)) > 0) {
        for (int i = 0; i < n / (ssize_t)sizeof ev[0]; i++) {
            if (ev[i].type == EV_SYN || ev[i].type == EV_MSC) continue;
            P("EV t=%.3f dev=\"%s\" phys=%s type=%u code=%u value=%d\n", now_s(), e->name, e->phys,
              ev[i].type, ev[i].code, ev[i].value);
            if (ev[i].type == EV_SW && ev[i].code == SW_LID) laptop_lid(ev[i].value);
            if (ev[i].type == EV_KEY && ev[i].value == 1 && !strcmp(e->name, "Video Bus") &&
                (ev[i].code == KEY_BRIGHTNESSUP || ev[i].code == KEY_BRIGHTNESSDOWN))
                laptop_brightness(ev[i].code == KEY_BRIGHTNESSUP);
        }
    }
}

/* ------------------------------------------------------------ genetlink */
struct acpi_genl_event { char device_class[20]; char bus_id[15]; uint32_t type; uint32_t data; };
#define NLA_DATA(na) ((void *)((char *)(na) + NLA_HDRLEN))
#define GENLMSG_DATA(glh) ((void *)((char *)NLMSG_DATA(glh) + GENL_HDRLEN))

static int genl_family(int fd, int *family, int *group)
{
    struct { struct nlmsghdr n; struct genlmsghdr g; char buf[256]; } req = { 0 };
    req.n.nlmsg_len = NLMSG_LENGTH(GENL_HDRLEN);
    req.n.nlmsg_type = GENL_ID_CTRL;
    req.n.nlmsg_flags = NLM_F_REQUEST;
    req.g.cmd = CTRL_CMD_GETFAMILY;
    req.g.version = 1;
    struct nlattr *na = (struct nlattr *)((char *)&req + req.n.nlmsg_len);
    na->nla_type = CTRL_ATTR_FAMILY_NAME;
    const char *fam = "acpi_event";
    na->nla_len = NLA_HDRLEN + strlen(fam) + 1;
    strcpy(NLA_DATA(na), fam);
    req.n.nlmsg_len += NLA_ALIGN(na->nla_len);
    struct sockaddr_nl to = { .nl_family = AF_NETLINK };
    if (sendto(fd, &req, req.n.nlmsg_len, 0, (struct sockaddr *)&to, sizeof to) < 0) return -1;
    char buf[4096];
    ssize_t n = recv(fd, buf, sizeof buf, 0);
    if (n < 0) return -1;
    struct nlmsghdr *h = (struct nlmsghdr *)buf;
    if (h->nlmsg_type == NLMSG_ERROR) return -1;
    int len = h->nlmsg_len - NLMSG_LENGTH(GENL_HDRLEN);
    na = (struct nlattr *)GENLMSG_DATA(h);
    *family = -1; *group = -1;
    while (len > 0 && na->nla_len >= NLA_HDRLEN) {
        if (na->nla_type == CTRL_ATTR_FAMILY_ID) *family = *(uint16_t *)NLA_DATA(na);
        if (na->nla_type == CTRL_ATTR_MCAST_GROUPS) {
            struct nlattr *grp = NLA_DATA(na);
            int glen = na->nla_len - NLA_HDRLEN;
            while (glen > 0 && grp->nla_len >= NLA_HDRLEN) {
                struct nlattr *a = NLA_DATA(grp);
                int alen = grp->nla_len - NLA_HDRLEN, id = -1;
                const char *gname = "";
                while (alen > 0 && a->nla_len >= NLA_HDRLEN) {
                    if (a->nla_type == CTRL_ATTR_MCAST_GRP_ID) id = *(uint32_t *)NLA_DATA(a);
                    if (a->nla_type == CTRL_ATTR_MCAST_GRP_NAME) gname = NLA_DATA(a);
                    alen -= NLA_ALIGN(a->nla_len);
                    a = (struct nlattr *)((char *)a + NLA_ALIGN(a->nla_len));
                }
                if (!strcmp(gname, "acpi_mc_group")) *group = id;
                glen -= NLA_ALIGN(grp->nla_len);
                grp = (struct nlattr *)((char *)grp + NLA_ALIGN(grp->nla_len));
            }
        }
        len -= NLA_ALIGN(na->nla_len);
        na = (struct nlattr *)((char *)na + NLA_ALIGN(na->nla_len));
    }
    return (*family >= 0 && *group >= 0) ? 0 : -1;
}

static int open_acpi_netlink(void)
{
    int fd = socket(AF_NETLINK, SOCK_RAW, NETLINK_GENERIC);
    if (fd < 0) { P("netlink: socket: %s\n", strerror(errno)); return -1; }
    struct sockaddr_nl me = { .nl_family = AF_NETLINK };
    if (bind(fd, (struct sockaddr *)&me, sizeof me) < 0) { close(fd); return -1; }
    int fam, grp;
    if (genl_family(fd, &fam, &grp) < 0) { P("netlink: no acpi_event family\n"); close(fd); return -1; }
    if (setsockopt(fd, SOL_NETLINK, NETLINK_ADD_MEMBERSHIP, &grp, sizeof grp) < 0) {
        P("netlink: join: %s\n", strerror(errno)); close(fd); return -1;
    }
    P("netlink acpi_event family=%d group=%d\n", fam, grp);
    return fd;
}

static int read_netlink(int fd)
{
    char buf[4096];
    ssize_t n = recv(fd, buf, sizeof buf, MSG_DONTWAIT);
    int got = 0;
    if (n <= 0) return 0;
    for (struct nlmsghdr *h = (struct nlmsghdr *)buf; NLMSG_OK(h, n); h = NLMSG_NEXT(h, n)) {
        int len = h->nlmsg_len - NLMSG_LENGTH(GENL_HDRLEN);
        struct nlattr *na = (struct nlattr *)GENLMSG_DATA(h);
        while (len > 0 && na->nla_len >= NLA_HDRLEN) {
            if (na->nla_type == 1 /* ACPI_GENL_ATTR_EVENT */) {
                struct acpi_genl_event *e = NLA_DATA(na);
                P("NL t=%.3f %s %s %08x %08x\n", now_s(), e->device_class, e->bus_id, e->type, e->data);
                got = 1;
            }
            len -= NLA_ALIGN(na->nla_len);
            na = (struct nlattr *)((char *)na + NLA_ALIGN(na->nla_len));
        }
    }
    return got;
}

/* ------------------------------------------------------------ EC RAM via ec_sys */
static int ec_rd(int off)
{
    unsigned char b;
    int fd = open(ECIO, O_RDONLY);
    if (fd < 0) return -1;
    int r = pread(fd, &b, 1, off) == 1 ? b : -1;
    close(fd);
    return r;
}

static int ec_wr(int off, unsigned char v)
{
    int fd = open(ECIO, O_WRONLY);
    if (fd < 0) return -1;
    int r = pwrite(fd, &v, 1, off) == 1 ? 0 : -1;
    close(fd);
    return r;
}

int main(int argc, char **argv)
{
    int timeout = argc > 1 ? atoi(argv[1]) : 60;
    mkdir("/sys/kernel/debug", 0755);
    if (access("/sys/kernel/debug/dynamic_debug", F_OK) != 0 &&
        mount("debugfs", "/sys/kernel/debug", "debugfs", 0, NULL) != 0)
        P("debugfs: mount: %s\n", strerror(errno));
    int fd = open("/sys/kernel/debug/dynamic_debug/control", O_WRONLY);
    if (fd >= 0) {
        const char *q = "file ec.c format Query +p\n";
        if (write(fd, q, strlen(q)) < 0) P("dyndbg: %s\n", strerror(errno));
        close(fd);
    } else P("dyndbg: no control file\n");
    snapshot();
    open_inputs();
    laptop_init();
    int nl = open_acpi_netlink();
    if (ec_wr(0xf0, 0xa5) < 0) { P("trigger: cannot write " ECIO ": %s\n", strerror(errno)); return 1; }
    P("trigger t=%.3f\n", now_s());
    double t0 = now_s(), done_at = 0, next_poll = 0;
    for (;;) {
        struct pollfd pf[17];
        int np = 0;
        for (int i = 0; i < nevs; i++) pf[np++] = (struct pollfd){ .fd = evs[i].fd, .events = POLLIN };
        if (nl >= 0) pf[np++] = (struct pollfd){ .fd = nl, .events = POLLIN };
        poll(pf, np, 100);
        for (int i = 0; i < nevs; i++) if (pf[i].revents & POLLIN) read_input(&evs[i]);
        if (nl >= 0 && (pf[nevs].revents & POLLIN) && read_netlink(nl)) snapshot();
        double t = now_s();
        if (!done_at && t >= next_poll) {
            next_poll = t + 0.5;
            if (ec_rd(0xf2) == 0x5a) { done_at = t; P("script done seen t=%.3f\n", t); }
        }
        if (done_at && t - done_at > 2.0) break;
        if (t - t0 > timeout) { P("timeout after %d s\n", timeout); break; }
    }
    snapshot();
    unsigned char ram[256];
    int rf = open(ECIO, O_RDONLY);
    if (rf >= 0 && pread(rf, ram, 256, 0) == 256) {
        char hex[513];
        for (int i = 0; i < 256; i++) sprintf(hex + 2 * i, "%02x", ram[i]);
        P("RAM %s\n", hex);
    } else P("RAM unreadable\n");
    if (rf >= 0) close(rf);
    return 0;
}
