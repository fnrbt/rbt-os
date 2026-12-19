/* Follow changes to an output's preferred mode, not our own mode changes. */
#include <X11/Xlib.h>
#include <X11/extensions/randr.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/wait.h>
#include <unistd.h>

/* The runtime Xrandr library is installed even on hosts without its dev package. */
extern void XRRSelectInput(Display *, Window, int);
extern int XRRUpdateConfiguration(XEvent *);

typedef struct {
    int type;
    unsigned long serial;
    Bool send_event;
    Display *display;
    Window window;
    int subtype;
} RandRNotify;

static int preferred(char *output, size_t outsz, char *mode, size_t modesz) {
    FILE *p = popen("xrandr --query", "r");
    char line[1024], current[128] = "";
    int found = 0;
    if (!p) return 0;
    while (fgets(line, sizeof line, p)) {
        if (line[0] != ' ' && line[0] != '\t') {
            char name[128], state[32];
            current[0] = 0;
            if (sscanf(line, "%127s %31s", name, state) == 2 && !strcmp(state, "connected"))
                snprintf(current, sizeof current, "%s", name);
        } else if (!found && *current && strchr(line, '+')) {
            char name[128];
            if (sscanf(line, "%127s", name) == 1) {
                snprintf(output, outsz, "%s", current);
                snprintf(mode, modesz, "%s", name);
                found = 1;
            }
        }
    }
    return pclose(p) == 0 && found;
}

int main(int argc, char **argv) {
    int kmsg = argc == 2 && !strcmp(argv[1], "--kmsg");
    if (argc != 1 && !kmsg) return 2;
    Display *d = XOpenDisplay(NULL);
    int event, error, opcode;
    char output[128] = "", mode[128] = "";
    if (!d || !XQueryExtension(d, "RANDR", &opcode, &event, &error)) return 1;
    Window root = DefaultRootWindow(d);
    FILE *serial = fopen(kmsg ? "/dev/kmsg" : "/dev/ttyS0", "w");
    if (!serial) return 1;
    XRRSelectInput(d, root, RRScreenChangeNotifyMask | RROutputChangeNotifyMask |
                    RRCrtcChangeNotifyMask | RROutputPropertyNotifyMask);
    XSync(d, False);
    XWindowAttributes attrs;
    if (!XGetWindowAttributes(d, root, &attrs)) return 1;
    int width = attrs.width, height = attrs.height;
    if (!preferred(output, sizeof output, mode, sizeof mode)) return 1;
    puts("ready");
    fflush(stdout);
    for (;;) {
        XEvent e;
        XNextEvent(d, &e);
        if (e.type != event + RRScreenChangeNotify && e.type != event + RRNotify) continue;
        if (e.type == event + RRScreenChangeNotify) XRRUpdateConfiguration(&e);
        if (XGetWindowAttributes(d, root, &attrs) && (attrs.width != width || attrs.height != height)) {
            width = attrs.width; height = attrs.height;
            fprintf(serial, "%sHV-DESKTOP-SIZE %d %d\n", kmsg ? "<6>" : "", width, height);
            fflush(serial);
        }
        if (e.type != event + RRNotify) continue;
        RandRNotify notify;
        memcpy(&notify, &e, sizeof notify);
        if (notify.subtype != RRNotify_OutputChange &&
            notify.subtype != RRNotify_OutputProperty) continue;
        char next_output[128] = "", next_mode[128] = "";
        if (!preferred(next_output, sizeof next_output, next_mode, sizeof next_mode)) continue;
        if (!strcmp(output, next_output) && !strcmp(mode, next_mode)) continue;
        int had_mode = *output && *mode;
        snprintf(output, sizeof output, "%s", next_output);
        snprintf(mode, sizeof mode, "%s", next_mode);
        if (had_mode) {
            pid_t pid = fork();
            if (pid == 0) {
                execl("/usr/bin/xrandr", "xrandr", "--output", output, "--mode", mode, (char *)NULL);
                _exit(127);
            }
            if (pid > 0) waitpid(pid, NULL, 0);
        }
    }
}
