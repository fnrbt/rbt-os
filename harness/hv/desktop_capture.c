/* Emit the root drawable as packed 8-bit RGB, without the X cursor. */
#include <X11/Xlib.h>
#include <X11/Xutil.h>
#include <linux/input.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
/* Xfixes runtime is available without development headers. */
extern int XFixesQueryExtension(Display *, int *, int *);
extern void XFixesHideCursor(Display *, Window);
extern void XFixesShowCursor(Display *, Window);

static Window has_terminal(Display *d, Window w, const char *title) {
    Window root, parent, *children = NULL;
    unsigned int n = 0;
    char *name = NULL;
    Window found = 0;
    XWindowAttributes a;
    if (XFetchName(d, w, &name) && name) {
        if (!strcmp(name, title) &&
            XGetWindowAttributes(d, w, &a) && a.map_state == IsViewable) found = w;
        XFree(name);
    }
    if (!found && XQueryTree(d, w, &root, &parent, &children, &n)) {
        for (unsigned int i = 0; i < n && !found; i++) found = has_terminal(d, children[i], title);
        if (children) XFree(children);
    }
    return found;
}
static unsigned char component(unsigned long pixel, unsigned long mask) {
    if (!mask) return 0;
    while (!(mask & 1)) { mask >>= 1; pixel >>= 1; }
    return (unsigned char)(((pixel & mask) * 255 + mask / 2) / mask);
}
int main(int argc, char **argv) {
    if (argc == 3 && !strcmp(argv[1], "--power")) {
        FILE *input = fopen(argv[2], "rb");
        struct input_event event;
        if (!input) return 1;
        while (fread(&event, sizeof event, 1, input) == 1) {
            if (event.type == EV_KEY && event.code == KEY_POWER && event.value == 1) {
                sync();
                execl("/bin/busybox", "busybox", "poweroff", "-f", (char *)NULL);
                return 1;
            }
        }
        fclose(input);
        return 1;
    }
    Display *d = XOpenDisplay(NULL);
    if (!d) return 1;
    Window root = DefaultRootWindow(d);
    if (argc == 2 && !strcmp(argv[1], "--freeze-cursor")) {
        int event, error;
        if (!XFixesQueryExtension(d, &event, &error)) return 1;
        XFixesHideCursor(d, root);
        XSync(d, False);
        puts("ready");
        fflush(stdout);
        sleep(3);
        XFixesShowCursor(d, root);
        XCloseDisplay(d);
        return 0;
    }
    if (argc == 2 && !strcmp(argv[1], "--background")) {
        int screen = DefaultScreen(d);
        Pixmap pix = XCreatePixmap(d, root, 800, 600, DefaultDepth(d, screen));
        GC gc = XCreateGC(d, pix, 0, NULL);
        XSetForeground(d, gc, 0x172d42);
        XFillRectangle(d, pix, gc, 0, 0, 800, 600);
        XSetForeground(d, gc, 0x24516a);
        XPoint points[] = {{250, 0}, {800, 0}, {800, 600}};
        XFillPolygon(d, pix, gc, points, 3, Convex, CoordModeOrigin);
        XSetWindowBackgroundPixmap(d, root, pix);
        XClearWindow(d, root);
        XSetCloseDownMode(d, RetainPermanent);
        XSync(d, False);
        XCloseDisplay(d);
        return 0;
    }
    if (argc == 2 && !strcmp(argv[1], "--pointer-monitor")) {
        Window rr, child;
        int x, y, wx, wy, oldx = -1, oldy = -1;
        unsigned int mask;
        FILE *serial = fopen("/dev/ttyS0", "w");
        if (!serial) return 1;
        for (;;) {
            if (XQueryPointer(d, root, &rr, &child, &x, &y, &wx, &wy, &mask)) {
                if (oldx < 0) {
                    fputs("HV-DESKTOP-READY\n", serial);
                    fflush(serial);
                } else if (x != oldx || y != oldy) {
                    fprintf(serial, "HV-DESKTOP-POINTER %d %d\n", x, y);
                    fflush(serial);
                }
                oldx = x; oldy = y;
            }
            usleep(100000);
        }
    }
    if (argc == 2 && (!strcmp(argv[1], "--ready") || !strcmp(argv[1], "--ready-second"))) {
        const char *title = !strcmp(argv[1], "--ready") ? "FSC Desktop Terminal" : "Linux guest";
        Window terminal = has_terminal(d, root, title);
        if (terminal) XSetInputFocus(d, terminal, RevertToParent, CurrentTime);
        XCloseDisplay(d);
        return !terminal;
    }
    int left = argc == 2 && !strcmp(argv[1], "--left");
    if (!left && argc != 1) return 2;
    XWindowAttributes a;
    if (!XGetWindowAttributes(d, root, &a)) return 1;
    int width = left && a.width > 320 ? 320 : a.width;
    XImage *img = XGetImage(d, root, 0, 0, width, a.height, AllPlanes, ZPixmap);
    if (!img) return 1;
    for (int y = 0; y < a.height; y++) for (int x = 0; x < width; x++) {
        unsigned long p = XGetPixel(img, x, y);
        unsigned char rgb[3] = {component(p, img->red_mask), component(p, img->green_mask), component(p, img->blue_mask)};
        if (fwrite(rgb, 1, sizeof rgb, stdout) != sizeof rgb) return 1;
    }
    XDestroyImage(img);
    XCloseDisplay(d);
    return fflush(stdout) == 0 ? 0 : 1;
}
