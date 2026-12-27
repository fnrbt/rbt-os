// The managed graphical guest has one local X server. The agent owns
// CLIPBOARD on imports, and reads the current selection on exports.
#include <X11/Xatom.h>
#include <X11/Xlib.h>
#include <X11/Xproto.h>
#include <time.h>

// The guest image includes the XFixes runtime, not the development headers.
extern Bool XFixesQueryExtension(Display *, int *, int *);
extern void XFixesSelectSelectionInput(Display *, Window, Atom, unsigned long);

struct xclipboard {
    Display *display;
    Window owner;
    Atom selection, utf8, targets, result;
    int selection_event, changed;
};

static int utf8_valid(const unsigned char *s, size_t n)
{
    for (size_t i = 0; i < n;) {
        unsigned c = s[i++], count, low = 0x80, high = 0xbf;
        if (c < 0x80) continue;
        if (c >= 0xc2 && c <= 0xdf) count = 1;
        else if (c >= 0xe0 && c <= 0xef) {
            count = 2;
            if (c == 0xe0) low = 0xa0;
            if (c == 0xed) high = 0x9f;
        } else if (c >= 0xf0 && c <= 0xf4) {
            count = 3;
            if (c == 0xf0) low = 0x90;
            if (c == 0xf4) high = 0x8f;
        } else return 0;
        if (count > n - i || s[i] < low || s[i] > high) return 0;
        for (++i; --count; ++i)
            if (s[i] < 0x80 || s[i] > 0xbf) return 0;
    }
    return 1;
}

static XErrorHandler clipboard_x11_default_error;

static int clipboard_x11_error(Display *d, XErrorEvent *e)
{
    // A client can close its request window while we send its reply.
    if (e->error_code == BadWindow && (e->request_code == X_ChangeProperty || e->request_code == X_SendEvent))
        return 0;
    return clipboard_x11_default_error(d, e);
}

static int clipboard_x11_open(struct xclipboard *x)
{
    Display *d = XOpenDisplay(":0");
    if (!d) return 0;
    if (fcntl(ConnectionNumber(d), F_SETFD, FD_CLOEXEC) < 0) {
        XCloseDisplay(d);
        return 0;
    }
    clipboard_x11_default_error = XSetErrorHandler(clipboard_x11_error);
    *x = (struct xclipboard){
        .display = d,
        .owner = XCreateSimpleWindow(d, DefaultRootWindow(d), 0, 0, 1, 1, 0, 0, 0),
        .selection = XInternAtom(d, "CLIPBOARD", False),
        .utf8 = XInternAtom(d, "UTF8_STRING", False),
        .targets = XInternAtom(d, "TARGETS", False),
        .result = XInternAtom(d, "_FSC_AGENT_CLIPBOARD", False),
    };
    int error;
    if (!XFixesQueryExtension(d, &x->selection_event, &error)) return 0;
    XFixesSelectSelectionInput(d, x->owner, x->selection, 1UL); // SetSelectionOwner
    return 1;
}

static int clipboard_x11_own(const struct xclipboard *x, const unsigned char *data, size_t n)
{
    if (!utf8_valid(data, n)) return INVALID;
    XSetSelectionOwner(x->display, x->selection, x->owner, CurrentTime);
    return XGetSelectionOwner(x->display, x->selection) == x->owner ? OK : IO;
}

static void clipboard_x11_reply(const struct xclipboard *x, const XSelectionRequestEvent *r,
                                const unsigned char *data, size_t n)
{
    if (r->owner != x->owner || r->selection != x->selection) return;
    Display *d = x->display;
    Atom property = r->property == None ? r->target : r->property;
    if (r->target == x->utf8) {
        XChangeProperty(d, r->requestor, property, x->utf8, 8, PropModeReplace, data, (int)n);
    } else if (r->target == x->targets) {
        Atom targets[] = { x->targets, x->utf8 };
        XChangeProperty(d, r->requestor, property, XA_ATOM, 32, PropModeReplace,
                        (const unsigned char *)targets, 2);
    } else property = None;
    XEvent reply = { .xselection = { .type = SelectionNotify, .display = d,
        .requestor = r->requestor, .selection = r->selection, .target = r->target,
        .property = property, .time = r->time } };
    XSendEvent(d, r->requestor, False, 0, &reply);
    XFlush(d);
}

static void clipboard_x11_dispatch(struct xclipboard *x, const unsigned char *data, size_t n)
{
    for (int left = 16; left && XPending(x->display); --left) {
        XEvent event;
        XNextEvent(x->display, &event);
        if (event.type == x->selection_event) x->changed = 1;
        if (event.type == SelectionRequest) clipboard_x11_reply(x, &event.xselectionrequest, data, n);
    }
}

static int64_t clipboard_ms(void)
{
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (int64_t)t.tv_sec * 1000 + t.tv_nsec / 1000000;
}

static int clipboard_x11_get(struct xclipboard *x, const unsigned char *data, size_t n,
                             unsigned char *out, size_t bound, size_t *size)
{
    Display *d = x->display;
    Window owner = XGetSelectionOwner(d, x->selection);
    if (owner == None) return IO;
    if (owner == x->owner) {
        if (n > bound) return DENIED;
        memcpy(out, data, n);
        *size = n;
        return OK;
    }
    // Each conversion has a new requestor. A timed-out owner's late reply
    // cannot be mistaken for the next selection. INCR is deliberately not accepted.
    Window w = XCreateSimpleWindow(d, DefaultRootWindow(d), 0, 0, 1, 1, 0, 0, 0);
    XConvertSelection(d, x->selection, x->utf8, x->result, w, CurrentTime);
    XFlush(d);
    int code = IO, pending = 1;
    struct pollfd p = { .fd = ConnectionNumber(d), .events = POLLIN };
    int64_t end = clipboard_ms() + 1000;
    while (pending) {
        int64_t left = end - clipboard_ms();
        if (left <= 0) break;
        if (!XPending(d)) {
            if (poll(&p, 1, (int)left) < 0 && errno != EINTR) break;
            if (p.revents & (POLLHUP | POLLERR | POLLNVAL)) break;
            continue;
        }
        XEvent event;
        XNextEvent(d, &event);
        if (event.type == x->selection_event) x->changed = 1;
        if (event.type == SelectionRequest) clipboard_x11_reply(x, &event.xselectionrequest, data, n);
        if (event.type != SelectionNotify || event.xselection.requestor != w ||
            event.xselection.selection != x->selection || event.xselection.target != x->utf8) continue;
        pending = 0;
        if (event.xselection.property != x->result) break;
        Atom type;
        int format;
        unsigned long count, remain;
        unsigned char *result;
        if (XGetWindowProperty(d, w, x->result, 0, (long)((bound + 3) / 4), False, x->utf8,
                               &type, &format, &count, &remain, &result) != Success) break;
        if (type == x->utf8 && format == 8) {
            if (remain || count > bound) code = DENIED;
            else if (!utf8_valid(result, count)) code = INVALID;
            else {
                if (count) memcpy(out, result, count);
                *size = count;
                code = OK;
            }
        }
        XFree(result);
    }
    XDestroyWindow(d, w);
    XFlush(d);
    return code;
}
