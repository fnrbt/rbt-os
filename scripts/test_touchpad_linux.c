/* Run only inside the test initrd. Feed the same scans as test_touchpad.fsx
 * to a Linux protocol-B clickpad and compare libinput's pointer semantics. */
#include <err.h>
#include <errno.h>
#include <fcntl.h>
#include <glob.h>
#include <libinput.h>
#include <linux/uinput.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/sysmacros.h>
#include <unistd.h>

static int open_input(const char *path, int flags, void *data)
{
    int fd = open(path, flags);
    return fd < 0 ? -errno : fd;
}

static void close_input(int fd, void *data) { close(fd); }
static const struct libinput_interface interface = {open_input, close_input};

static void axis(int fd, int code, int max, int res)
{
    struct uinput_abs_setup a = {.code = code, .absinfo = {.maximum = max, .resolution = res}};
    if (ioctl(fd, UI_SET_ABSBIT, code) || ioctl(fd, UI_ABS_SETUP, &a)) err(1, "axis %d", code);
}

static int pointer(struct libinput *li, int stick)
{
    int fd = open("/dev/uinput", O_WRONLY);
    if (fd < 0) err(1, "uinput");
    if (ioctl(fd, UI_SET_EVBIT, EV_KEY) || ioctl(fd, UI_SET_PROPBIT, INPUT_PROP_POINTER) ||
        ioctl(fd, UI_SET_KEYBIT, BTN_LEFT)) err(1, "pointer capabilities");
    if (stick) {
        if (ioctl(fd, UI_SET_EVBIT, EV_REL) || ioctl(fd, UI_SET_PROPBIT, INPUT_PROP_POINTING_STICK) ||
            ioctl(fd, UI_SET_RELBIT, REL_X) || ioctl(fd, UI_SET_RELBIT, REL_Y) ||
            ioctl(fd, UI_SET_KEYBIT, BTN_RIGHT) || ioctl(fd, UI_SET_KEYBIT, BTN_MIDDLE))
            err(1, "pointing stick capabilities");
    } else {
        if (ioctl(fd, UI_SET_EVBIT, EV_ABS) || ioctl(fd, UI_SET_PROPBIT, INPUT_PROP_BUTTONPAD) ||
            ioctl(fd, UI_SET_KEYBIT, BTN_TOUCH) || ioctl(fd, UI_SET_KEYBIT, BTN_TOOL_FINGER) ||
            ioctl(fd, UI_SET_KEYBIT, BTN_TOOL_DOUBLETAP)) err(1, "clickpad capabilities");
        axis(fd, ABS_X, 1216, 12);
        axis(fd, ABS_Y, 680, 12);
        axis(fd, ABS_MT_POSITION_X, 1216, 12);
        axis(fd, ABS_MT_POSITION_Y, 680, 12);
        axis(fd, ABS_MT_SLOT, 1, 0);
        axis(fd, ABS_MT_TRACKING_ID, 65535, 0);
    }
    struct uinput_setup pad = {.name = "RBT gesture comparison", .id = {.bustype = BUS_I2C}};
    char name[64], path[128];
    if (ioctl(fd, UI_DEV_SETUP, &pad) || ioctl(fd, UI_DEV_CREATE) ||
        ioctl(fd, UI_GET_SYSNAME(sizeof name), name) < 0) err(1, "create clickpad");
    snprintf(path, sizeof path, "/sys/class/input/%s/event*", name);
    glob_t nodes;
    if (glob(path, 0, NULL, &nodes) || nodes.gl_pathc != 1) errx(1, "no evdev node for %s", name);
    snprintf(path, sizeof path, "/dev/input%s", strrchr(nodes.gl_pathv[0], '/'));
    globfree(&nodes);
    /* The initrd has no udev daemon. Tag just this virtual node. */
    struct stat st;
    if (stat(path, &st)) err(1, "%s", path);
    char properties[64];
    snprintf(properties, sizeof properties, "/run/udev/data/c%u:%u", major(st.st_rdev), minor(st.st_rdev));
    FILE *db = fopen(properties, "w");
    if (!db) err(1, "udev metadata");
    fputs(stick ? "E:ID_INPUT=1\nE:ID_INPUT_MOUSE=1\nE:ID_INPUT_POINTINGSTICK=1\n" :
                  "E:ID_INPUT=1\nE:ID_INPUT_TOUCHPAD=1\n", db);
    fclose(db);
    struct libinput_device *dev = libinput_path_add_device(li, path);
    if (!dev) errx(1, "libinput did not recognize %s", path);
    if (stick) {
        if (libinput_device_config_scroll_get_method(dev) != LIBINPUT_CONFIG_SCROLL_ON_BUTTON_DOWN ||
            libinput_device_config_scroll_get_button(dev) != BTN_MIDDLE)
            errx(1, "not a middle-scroll pointing stick");
    } else if (libinput_device_config_tap_set_enabled(dev, LIBINPUT_CONFIG_TAP_ENABLED) ||
               libinput_device_config_scroll_set_method(dev, LIBINPUT_CONFIG_SCROLL_2FG))
        errx(1, "libinput did not recognize a two-finger clickpad");
    return fd;
}

static void emit(int fd, int type, int code, int value)
{
    struct input_event e = {.type = type, .code = code, .value = value};
    if (write(fd, &e, sizeof e) != sizeof e) err(1, "uinput event");
}

/* The shared scripted gestures have fixed slots and a final lift. */
static void frame(int fd)
{
    static int previous, tracking;
    int delay, button, count;
    if (scanf("%d%d%d", &delay, &button, &count) != 3 || count < 0 || count > 2) errx(1, "invalid scan");
    emit(fd, EV_KEY, BTN_TOUCH, count > 0);
    emit(fd, EV_KEY, BTN_TOOL_FINGER, count == 1);
    emit(fd, EV_KEY, BTN_TOOL_DOUBLETAP, count == 2);
    for (int i = 0; i < count || i < previous; ++i) {
        emit(fd, EV_ABS, ABS_MT_SLOT, i);
        if (i >= count) {
            emit(fd, EV_ABS, ABS_MT_TRACKING_ID, -1);
            continue;
        }
        int x, y;
        if (scanf("%d%d", &x, &y) != 2) errx(1, "missing coordinates");
        if (i >= previous) emit(fd, EV_ABS, ABS_MT_TRACKING_ID, ++tracking);
        emit(fd, EV_ABS, ABS_MT_POSITION_X, x);
        emit(fd, EV_ABS, ABS_MT_POSITION_Y, y);
        if (!i) {
            emit(fd, EV_ABS, ABS_X, x);
            emit(fd, EV_ABS, ABS_Y, y);
        }
    }
    previous = count;
    emit(fd, EV_KEY, BTN_LEFT, button);
    emit(fd, EV_SYN, SYN_REPORT, 0);
    usleep(delay * 1000);
}

static int stick_frame(int fd)
{
    int delay, buttons, dx, dy;
    if (scanf("%d%d%d%d", &delay, &buttons, &dx, &dy) != 4) errx(1, "invalid stick frame");
    for (int i = 0; i < 3; i++) emit(fd, EV_KEY, BTN_LEFT + i, (buttons >> i) & 1);
    emit(fd, EV_REL, REL_X, dx);
    emit(fd, EV_REL, REL_Y, dy);
    emit(fd, EV_SYN, SYN_REPORT, 0);
    return delay;
}

static int sign(double value) { return (value > 0) - (value < 0); }

int main(void)
{
    struct libinput *li = libinput_path_create_context(&interface, NULL);
    if (!li) errx(1, "libinput context");
    int fd = pointer(li, 0), stick = pointer(li, 1), tests = 0, failures = 0;
    char label[64], buttons[16];
    int x, y, h, v, n;
    while (scanf("%63s", label) == 1) {
        if (scanf("%d%d%d%d%15s%d", &x, &y, &h, &v, buttons, &n) != 6) errx(1, "bad case %s", label);
        double dx = 0, dy = 0, horizontal = 0, vertical = 0;
        char edges[16] = "";
        size_t used = 0;
        for (int i = 0; i <= n; ++i) {
            int delay = 0;
            if (i == n) usleep(250000); /* let the tap release timer fire */
            else if (!strncmp(label, "stick-", 6)) delay = stick_frame(stick);
            else frame(fd);
            if (libinput_dispatch(li)) errx(1, "dispatch");
            if (delay) usleep(delay * 1000);
            struct libinput_event *ev;
            while ((ev = libinput_get_event(li))) {
                enum libinput_event_type type = libinput_event_get_type(ev);
                if (type == LIBINPUT_EVENT_POINTER_MOTION) {
                    struct libinput_event_pointer *p = libinput_event_get_pointer_event(ev);
                    dx += libinput_event_pointer_get_dx(p);
                    dy += libinput_event_pointer_get_dy(p);
                } else if (type == LIBINPUT_EVENT_POINTER_SCROLL_FINGER ||
                           type == LIBINPUT_EVENT_POINTER_SCROLL_CONTINUOUS) {
                    struct libinput_event_pointer *p = libinput_event_get_pointer_event(ev);
                    if (libinput_event_pointer_has_axis(p, LIBINPUT_POINTER_AXIS_SCROLL_HORIZONTAL))
                        horizontal += libinput_event_pointer_get_scroll_value(p, LIBINPUT_POINTER_AXIS_SCROLL_HORIZONTAL);
                    if (libinput_event_pointer_has_axis(p, LIBINPUT_POINTER_AXIS_SCROLL_VERTICAL))
                        vertical += libinput_event_pointer_get_scroll_value(p, LIBINPUT_POINTER_AXIS_SCROLL_VERTICAL);
                } else if (type == LIBINPUT_EVENT_POINTER_BUTTON) {
                    struct libinput_event_pointer *p = libinput_event_get_pointer_event(ev);
                    unsigned button = libinput_event_pointer_get_button(p) - BTN_LEFT;
                    if (button > 2 || used == sizeof edges - 1) errx(1, "unexpected button in %s", label);
                    edges[used++] = libinput_event_pointer_get_button_state(p) ? "LRM"[button] : "lrm"[button];
                }
                libinput_event_destroy(ev);
            }
        }
        if (!used) strcpy(edges, "-");
        int failed = sign(dx) != x || sign(dy) != y || sign(horizontal) != h || sign(vertical) != v || strcmp(edges, buttons);
        printf("%s %s: Linux %.2f,%.2f %.2f,%.2f %s; RBT signs %d,%d %d,%d %s\n",
               failed ? "FAIL" : "ok", label, dx, dy, horizontal, vertical, edges, x, y, h, v, buttons);
        failures += failed;
        tests++;
    }
    close(stick);
    close(fd);
    libinput_unref(li);
    if (!tests || failures) return 1;
    printf("PASS: %d Linux libinput gesture comparisons\n", tests);
    return 0;
}
