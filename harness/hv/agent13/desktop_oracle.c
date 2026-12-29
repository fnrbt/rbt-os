// Independent X client, packaged only in the explicit oracle images.
#include <X11/Xlib.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

static int file_is(const char *path, const char *expected)
{
    FILE *file = fopen(path, "r");
    if (!file) return 0;
    char data[64];
    size_t n = fread(data, 1, sizeof data, file);
    int matches = !ferror(file) && n == strlen(expected) && !memcmp(data, expected, n);
    fclose(file);
    return matches;
}

static int clipboard_is(Display *d, Window window, Atom clipboard, Atom utf8, Atom property,
                        const char *expected)
{
    XConvertSelection(d, clipboard, utf8, property, window, CurrentTime);
    XEvent event;
    do XNextEvent(d, &event); while (event.type != SelectionNotify);
    if (event.xselection.property != property) return 0;
    Atom type;
    int format;
    unsigned long n, remains;
    unsigned char *data;
    if (XGetWindowProperty(d, window, property, 0, 16, True, utf8,
                           &type, &format, &n, &remains, &data) != Success) return 0;
    int matches = type == utf8 && format == 8 && !remains && n == strlen(expected) && !memcmp(data, expected, n);
    XFree(data);
    return matches;
}

int main(int argc, char **argv)
{
    // Home grants at most a document, never the clipboard in either direction.
    int private_file = argc == 3 && !strcmp(argv[2], "--home-private");
    int home = private_file || (argc == 3 && !strcmp(argv[2], "--home"));
    if ((!home && argc != 2) || (strcmp(argv[1], "0") && strcmp(argv[1], "1"))) return 2;
    const char *guest = argv[1];
    const char *exchange = "/run/fsc-share/exchange", *readme = "/run/fsc-share/readme";
    char text[64];
    snprintf(text, sizeof text, private_file ? "agent13-guest-%s-file\n" : "host file %s\n", guest);
    int tries = 0;
    while (!file_is(exchange, text)) {
        if (++tries == 750) return 1;
        usleep(100000);
    }
    struct stat st;
    snprintf(text, sizeof text, "agent13-guest-%s-share\n", guest);
    if (stat(readme, &st) < 0 || !S_ISREG(st.st_mode) || (st.st_mode & 0777) != 0444 || !file_is(readme, text)) return 1;

    Display *d = XOpenDisplay(":0");
    if (!d) return 1;
    Atom clipboard = XInternAtom(d, "CLIPBOARD", False), utf8 = XInternAtom(d, "UTF8_STRING", False);
    Atom property = XInternAtom(d, "_FSC_ORACLE_SELECTION", False);
    Window window = XCreateSimpleWindow(d, DefaultRootWindow(d), 0, 0, 1, 1, 0, 0, 0);
    // The agent writes its private file before it owns CLIPBOARD. Wait for an
    // owner, then accept only its exact seed: other bytes are never retried.
    tries = 0;
    while (home && XGetSelectionOwner(d, clipboard) == None) {
        if (++tries == 300) return 1;
        usleep(100000);
    }
    snprintf(text, sizeof text, home ? "agent13-guest-%s-clipboard\n" : "host clipboard λ %s\n", guest);
    if (!clipboard_is(d, window, clipboard, utf8, property, text)) return 1;
    XSetSelectionOwner(d, clipboard, window, CurrentTime);
    if (XGetSelectionOwner(d, clipboard) != window) return 1;
    if (private_file) {
        snprintf(text, sizeof text, "agent13-guest-%s-file\n", guest);
        if (!file_is(exchange, text)) return 1;
    }
    int len = snprintf(text, sizeof text, "Linux clipboard π %s\n", guest);
    FILE *file = fopen(exchange, "w");
    if (!file || fprintf(file, "Linux file %s\n", guest) < 0 || fclose(file) != 0) return 1;
    file = fopen("/dev/kmsg", "w");
    if (!file || fprintf(file, home ? "<6>HV-HOME-LINUX guest=%s private clipboard and directory PASS\n"
                                    : "<6>HV-AGENT-LINUX guest=%s clipboard and directory PASS\n", guest) < 0 ||
        fclose(file) != 0) return 1;

    for (;;) {
        XEvent event;
        XNextEvent(d, &event);
        // Both events can only postdate our ownership: a request is an
        // ambient export, a clear is an ambient import.
        if (home && ((event.type == SelectionRequest && event.xselectionrequest.selection == clipboard) ||
                     (event.type == SelectionClear && event.xselectionclear.selection == clipboard))) return 1;
        if (home || event.type != SelectionRequest) continue;
        XSelectionRequestEvent r = event.xselectionrequest;
        Atom dest = r.property;
        if (r.selection == clipboard && r.target == utf8 && dest != None)
            XChangeProperty(d, r.requestor, dest, utf8, 8, PropModeReplace, (const unsigned char *)text, len);
        else dest = None;
        XEvent reply = { .xselection = { .type = SelectionNotify, .display = d,
            .requestor = r.requestor, .selection = r.selection, .target = r.target,
            .property = dest, .time = r.time } };
        XSendEvent(d, r.requestor, False, 0, &reply);
        XFlush(d);
    }
}
