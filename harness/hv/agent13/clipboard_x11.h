// The managed graphical guest has one local X server. The agent owns
// CLIPBOARD on imports, and reads the current selection on exports.
//
// After the host opts in, Ctrl+C and Ctrl+V are passively grabbed. Ctrl+C is
// replayed at once and lets the next new selection be captured. Ctrl+V stays
// frozen until the host answers, then is replayed or discarded.
#include <X11/Xatom.h>
#include <X11/Xlib.h>
#include <X11/Xproto.h>
#include <X11/keysym.h>
#include <time.h>

// The guest image includes the XFixes runtime, not the development headers.
extern Bool XFixesQueryExtension(Display *, int *, int *);
extern void XFixesSelectSelectionInput(Display *, Window, Atom, unsigned long);

struct xfixes_selection_event {
    int type;
    unsigned long serial;
    Bool send_event;
    Display *display;
    Window window;
    int subtype;
    Window owner;
    Atom selection;
    Time timestamp, selection_timestamp;
};

// COPY awaits a new selection, PASTE awaits a host watch, ASKED awaits the
// host's answer, and SERVING owns the selection for one transfer.
enum { IDLE, COPY, PASTE, ASKED, SERVING };
enum { EVENT_FILES, EVENT_TEXT, EVENT_SECRET, EVENT_PASTE };
enum { CONVERT_MS = 1000, SHORT_MS = 2000, ASK_MS = 30000, REPEAT_MS = 100 };
enum { MAX_TARGETS = 256, SECRETS = 4 };

struct xclipboard {
    Display *display;
    Window owner;
    Atom selection, utf8, targets, result, secrets[SECRETS];
    int selection_event, grabbed;
    unsigned copy_key, paste_key;
    int phase;
    int64_t deadline;       // Of the phase, or of an unreported copy; 0 is none.
    Window focus;           // The input focus this phase is bound to.
    Window copied;          // New selection owner seen during COPY.
    Window once;            // One-shot selection owner during SERVING.
    Time pressed, stamp;    // Ctrl+C press; end of the last keyboard freeze.
    uint32_t token;         // Request that reported the paste.
    int kind;               // Unreported copy: EVENT_TEXT or EVENT_SECRET.
    size_t size;
    unsigned char text[MAX_BYTES];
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

static int text_valid(const unsigned char *s, size_t n)
{
    return n && n <= MAX_BYTES && !memchr(s, 0, n) && utf8_valid(s, n);
}

static int64_t clipboard_ms(void)
{
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (int64_t)t.tv_sec * 1000 + t.tv_nsec / 1000000;
}

static XErrorHandler clipboard_x11_default_error;
static int clipboard_x11_failed;

static int clipboard_x11_error(Display *d, XErrorEvent *e)
{
    // A client can close its request or focus window while we use it, and
    // another client can already hold a key grab.
    if ((e->error_code == BadWindow && (e->request_code == X_ChangeProperty || e->request_code == X_SendEvent ||
                                        e->request_code == X_ChangeWindowAttributes)) ||
        (e->error_code == BadAccess && e->request_code == X_GrabKey)) {
        clipboard_x11_failed = 1;
        return 0;
    }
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
    char *secrets[SECRETS] = { "x-kde-passwordManagerHint", "application/x-kde-passwordManagerHint",
        "org.nspasteboard.ConcealedType", "application/x-nspasteboard-concealed-type" };
    if (!XInternAtoms(d, secrets, SECRETS, False, x->secrets)) return 0;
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

static Time clipboard_x11_time(const struct xclipboard *x)
{
    // An empty append changes nothing but reports the server's clock.
    XEvent event;
    XChangeProperty(x->display, x->owner, x->result, XA_INTEGER, 8, PropModeAppend,
                    (const unsigned char *)"", 0);
    XWindowEvent(x->display, x->owner, PropertyChangeMask, &event);
    return event.xproperty.time;
}

static void clipboard_x11_discard_key(struct xclipboard *x)
{
    // Drops the frozen press. Presses queued behind it predate the stamp.
    XUngrabKeyboard(x->display, CurrentTime);
    x->stamp = clipboard_x11_time(x);
}

static void clipboard_x11_unbind(struct xclipboard *x)
{
    if (x->focus) XSelectInput(x->display, x->focus, NoEventMask);
    x->focus = None;
}

static void clipboard_x11_wipe(struct xclipboard *x)
{
    explicit_bzero(x->text, sizeof x->text);
    x->size = 0;
    x->kind = 0;
}

// Ends any phase. A pending paste is discarded without replay.
static void clipboard_x11_drop(struct xclipboard *x)
{
    if (x->phase == PASTE || x->phase == ASKED) clipboard_x11_discard_key(x);
    // Destroying the owner releases the selection only if it is still ours.
    if (x->once) XDestroyWindow(x->display, x->once);
    clipboard_x11_unbind(x);
    clipboard_x11_wipe(x);
    x->once = x->copied = None;
    x->token = 0;
    x->deadline = 0;
    x->phase = IDLE;
    XFlush(x->display);
}

static int clipboard_x11_bind(struct xclipboard *x, int phase, int ms)
{
    Display *d = x->display;
    Window focus, now;
    int revert;
    XGetInputFocus(d, &focus, &revert);
    if (focus == None || focus == PointerRoot) return 0;
    clipboard_x11_failed = 0;
    XSelectInput(d, focus, FocusChangeMask | StructureNotifyMask);
    XGetInputFocus(d, &now, &revert);   // Also collects a BadWindow error.
    if (clipboard_x11_failed || now != focus) {
        XSelectInput(d, focus, NoEventMask);
        return 0;
    }
    x->focus = focus;
    x->phase = phase;
    x->deadline = clipboard_ms() + ms;
    return 1;
}

static int clipboard_x11_left(const struct xclipboard *x, const XEvent *e)
{
    if (!x->focus || e->xany.window != x->focus) return 0;
    // Our own key grab reports NotifyGrab and NotifyUngrab, not a focus change.
    return e->type == DestroyNotify || e->type == UnmapNotify ||
           (e->type == FocusOut && e->xfocus.mode != NotifyGrab && e->xfocus.mode != NotifyUngrab);
}

static int clipboard_x11_focused(const struct xclipboard *x)
{
    Window focus;
    int revert;
    XEvent event;
    // The round trip queues every earlier event, so leaving and returning shows.
    XGetInputFocus(x->display, &focus, &revert);
    int same = focus == x->focus;
    while (XCheckWindowEvent(x->display, x->focus, FocusChangeMask | StructureNotifyMask, &event))
        if (clipboard_x11_left(x, &event)) same = 0;
    return same;
}

static int clipboard_x11_grab(struct xclipboard *x)
{
    // Caps Lock and Num Lock (Mod2 in the guest's XKB rules) do not matter.
    static const unsigned locks[] = { 0, LockMask, Mod2Mask, LockMask | Mod2Mask };
    Display *d = x->display;
    Window root = DefaultRootWindow(d);
    XUngrabKey(d, AnyKey, AnyModifier, root);
    x->copy_key = XKeysymToKeycode(d, XK_c);
    x->paste_key = XKeysymToKeycode(d, XK_v);
    if (!x->copy_key || !x->paste_key) return 0;
    XSync(d, False);
    clipboard_x11_failed = 0;
    for (size_t i = 0; i < sizeof locks / sizeof locks[0]; i++) {
        XGrabKey(d, (int)x->copy_key, ControlMask | locks[i], root, False, GrabModeAsync, GrabModeSync);
        XGrabKey(d, (int)x->paste_key, ControlMask | locks[i], root, False, GrabModeAsync, GrabModeSync);
    }
    XSync(d, False);
    if (!clipboard_x11_failed) return 1;
    XUngrabKey(d, AnyKey, AnyModifier, root);
    return 0;
}

// The first desktop watch opts in. Watching again abandons a reported paste.
static int clipboard_x11_watch(struct xclipboard *x)
{
    if (x->phase == ASKED) clipboard_x11_drop(x);
    if (!x->grabbed) {
        XSelectInput(x->display, x->owner, PropertyChangeMask);
        x->stamp = clipboard_x11_time(x);
        x->grabbed = clipboard_x11_grab(x);
    }
    return x->grabbed;
}

static void clipboard_x11_key(struct xclipboard *x, const XKeyEvent *e)
{
    Display *d = x->display;
    if (e->send_event || x->phase == PASTE || x->phase == ASKED) return;
    if (e->keycode != x->paste_key) {
        if (e->keycode == x->copy_key) {
            clipboard_x11_drop(x);
            if (clipboard_x11_bind(x, COPY, SHORT_MS)) x->pressed = e->time;
        }
        XAllowEvents(d, ReplayKeyboard, CurrentTime);
    } else if ((int32_t)(e->time - x->stamp) <= REPEAT_MS) {
        clipboard_x11_discard_key(x);   // Typed or repeated during the last request.
    } else {
        if (!x->kind) clipboard_x11_drop(x);    // An unreported copy goes first.
        if (!clipboard_x11_bind(x, PASTE, ASK_MS)) clipboard_x11_discard_key(x);
    }
    XFlush(d);
}

static void clipboard_x11_reply(struct xclipboard *x, const XSelectionRequestEvent *r,
                                const unsigned char *data, size_t n)
{
    int once = x->once && r->owner == x->once;
    if (r->send_event || (r->owner != x->owner && !once) || r->selection != x->selection) return;
    if (once) {
        data = x->text;
        n = x->size;
    }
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
    if (once && r->target == x->utf8) clipboard_x11_drop(x);
}

static Bool clipboard_x11_wanted(Display *d, XEvent *e, XPointer requestor)
{
    (void)d;
    return e->type == SelectionRequest ||
           (e->type == SelectionNotify && e->xselection.requestor == *(Window *)requestor);
}

// Reads TARGETS as atoms or UTF8_STRING as bytes; bound and size count items.
// Key, focus and ownership events stay queued for the dispatcher.
static int clipboard_x11_convert(struct xclipboard *x, Atom target, void *out, size_t bound, size_t *size,
                                 int64_t end, const unsigned char *data, size_t n)
{
    Display *d = x->display;
    int atoms = target == x->targets, bits = atoms ? 32 : 8;
    size_t unit = atoms ? sizeof(Atom) : 1;
    Atom want = atoms ? XA_ATOM : x->utf8;
    // Each conversion has a new requestor. A timed-out owner's late reply
    // cannot be mistaken for the next selection. INCR is deliberately not accepted.
    Window w = XCreateSimpleWindow(d, DefaultRootWindow(d), 0, 0, 1, 1, 0, 0, 0);
    XConvertSelection(d, x->selection, target, x->result, w, CurrentTime);
    XFlush(d);
    int code = IO;
    struct pollfd p = { .fd = ConnectionNumber(d), .events = POLLIN };
    for (;;) {
        int64_t left = end - clipboard_ms();
        if (left <= 0) break;
        XEvent event;
        if (!XCheckIfEvent(d, &event, clipboard_x11_wanted, (XPointer)&w)) {
            if (poll(&p, 1, (int)left) < 0 && errno != EINTR) break;
            if (p.revents & (POLLHUP | POLLERR | POLLNVAL)) break;
            continue;
        }
        if (event.type == SelectionRequest) {
            clipboard_x11_reply(x, &event.xselectionrequest, data, n);
            continue;
        }
        if (event.xselection.selection != x->selection || event.xselection.target != target) continue;
        if (event.xselection.property != x->result) break;
        Atom type;
        int format;
        unsigned long count, remain;
        unsigned char *result;
        if (XGetWindowProperty(d, w, x->result, 0, (long)(atoms ? bound : (bound + 3) / 4), False, want,
                               &type, &format, &count, &remain, &result) != Success) break;
        if (type == want && format == bits) {
            if (remain || count > bound) code = DENIED;
            else {
                if (count) memcpy(out, result, count * unit);
                *size = count;
                code = OK;
            }
            explicit_bzero(result, count * unit);
        }
        if (result) XFree(result);
        break;
    }
    XDestroyWindow(d, w);
    XFlush(d);
    return code;
}

static int clipboard_x11_get(struct xclipboard *x, const unsigned char *data, size_t n,
                             unsigned char *out, size_t bound, size_t *size)
{
    Window owner = XGetSelectionOwner(x->display, x->selection);
    if (owner == None) return IO;
    if (owner == x->once) return DENIED;
    if (owner == x->owner) {
        if (n > bound) return DENIED;
        memcpy(out, data, n);
        *size = n;
        return OK;
    }
    size_t count = 0;
    int code = clipboard_x11_convert(x, x->utf8, out, bound, &count, clipboard_ms() + CONVERT_MS, data, n);
    if (code == OK && !utf8_valid(out, count)) code = INVALID;
    if (code == OK) *size = count;
    return code;
}

// Snapshots the selection made by an explicit Ctrl+C, or drops the attempt.
static void clipboard_x11_capture(struct xclipboard *x, const unsigned char *data, size_t n)
{
    Atom targets[MAX_TARGETS];
    size_t count = 0;
    int text = 0, kind = EVENT_TEXT;
    int64_t end = clipboard_ms() + CONVERT_MS;
    XEvent event;
    if (clipboard_x11_convert(x, x->targets, targets, MAX_TARGETS, &count, end, data, n) != OK) count = 0;
    for (size_t i = 0; i < count; i++) {
        if (targets[i] == x->utf8) text = 1;
        for (int j = 0; j < SECRETS; j++)
            if (targets[i] == x->secrets[j]) kind = EVENT_SECRET;
    }
    // The last round trip queues any notice that the selection was replaced.
    if (!text || clipboard_x11_convert(x, x->utf8, x->text, MAX_BYTES, &x->size, end, data, n) != OK ||
        !text_valid(x->text, x->size) || !clipboard_x11_focused(x) ||
        XGetSelectionOwner(x->display, x->selection) != x->copied ||
        XCheckTypedEvent(x->display, x->selection_event, &event)) {
        clipboard_x11_drop(x);
        return;
    }
    clipboard_x11_unbind(x);
    x->copied = None;
    x->phase = IDLE;
    x->kind = kind;
    x->deadline = clipboard_ms() + ASK_MS;
}

static void clipboard_x11_owner_changed(struct xclipboard *x, const XEvent *event)
{
    struct xfixes_selection_event e;
    memcpy(&e, event, sizeof e);
    if (x->phase != COPY || e.send_event || e.selection != x->selection || e.owner == x->owner) return;
    // Ignore a selection that was claimed for something before this Ctrl+C.
    if (e.owner != None && (int32_t)(e.selection_timestamp - x->pressed) >= 0) x->copied = e.owner;
}

static void clipboard_x11_dispatch(struct xclipboard *x, const unsigned char *data, size_t n)
{
    if (x->deadline && clipboard_ms() >= x->deadline) clipboard_x11_drop(x);
    for (int left = 16; left && XPending(x->display); --left) {
        XEvent event;
        XNextEvent(x->display, &event);
        if (event.type == SelectionRequest) clipboard_x11_reply(x, &event.xselectionrequest, data, n);
        else if (event.type == KeyPress) clipboard_x11_key(x, &event.xkey);
        else if (event.type == x->selection_event) clipboard_x11_owner_changed(x, &event);
        else if (event.type == MappingNotify) {
            XRefreshKeyboardMapping(&event.xmapping);
            if (x->grabbed && event.xmapping.request != MappingPointer) x->grabbed = clipboard_x11_grab(x);
        } else if (clipboard_x11_left(x, &event) ||
                   (event.type == SelectionClear && x->once && event.xselectionclear.window == x->once))
            clipboard_x11_drop(x);
    }
    if (x->copied) clipboard_x11_capture(x, data, n);
}

static int clipboard_x11_timeout(const struct xclipboard *x)
{
    if (XPending(x->display)) return 0;
    if (!x->deadline) return -1;
    int64_t left = x->deadline - clipboard_ms();
    return left > 0 ? (int)left : 0;
}

static int clipboard_x11_ready(const struct xclipboard *x)
{
    return x->kind || x->phase == PASTE;
}

// Writes one desktop event and returns its size, or 0 if there is none.
static size_t clipboard_x11_report(struct xclipboard *x, uint32_t request, unsigned char *out)
{
    if (x->kind) {
        size_t n = x->size;
        out[0] = (unsigned char)x->kind;
        memcpy(out + 1, x->text, n);
        clipboard_x11_wipe(x);
        if (x->phase == IDLE) x->deadline = 0;
        return 1 + n;
    }
    if (x->phase != PASTE) return 0;
    x->phase = ASKED;
    x->token = request;
    out[0] = EVENT_PASTE;
    return 1;
}

static int clipboard_x11_deliver(struct xclipboard *x, uint32_t token, const unsigned char *data, size_t n)
{
    if (x->phase != ASKED || token != x->token) return DENIED;
    if (!n) {
        clipboard_x11_drop(x);
        return OK;
    }
    Display *d = x->display;
    int code = DENIED;
    if (clipboard_ms() < x->deadline && text_valid(data, n)) {
        // No client can move the focus between this check and the replay.
        XGrabServer(d);
        if (clipboard_x11_focused(x)) {
            x->once = XCreateSimpleWindow(d, DefaultRootWindow(d), 0, 0, 1, 1, 0, 0, 0);
            XSetSelectionOwner(d, x->selection, x->once, CurrentTime);
            if (XGetSelectionOwner(d, x->selection) == x->once) {
                memcpy(x->text, data, n);
                x->size = n;
                x->stamp = clipboard_x11_time(x);
                XAllowEvents(d, ReplayKeyboard, CurrentTime);
                x->phase = SERVING;
                x->token = 0;
                x->deadline = clipboard_ms() + SHORT_MS;
                code = OK;
            }
        }
        XUngrabServer(d);
    }
    if (code != OK) clipboard_x11_drop(x);
    XFlush(d);
    return code;
}
