/*
 * test_wl_paste_client.c — an ordinary Wayland application, for
 * scripts/test_wl_paste.fsx. It copies on Ctrl+C and pastes on Ctrl+V using only
 * the system libwayland-client and core protocol; it knows nothing of rbt-os.
 *
 *   cc -std=c11 -Wall -Wextra -Werror -pedantic test_wl_paste_client.c \
 *      -l:libwayland-client.so.0 -o test_wl_paste_client
 *
 * Usage: test_wl_paste_client /absolute/private/socket
 *
 * Stdout carries one status word per line, never clipboard text:
 *   ready SURFACE KEYBOARD | focused | ctrl | idle | copy | sent | paste |
 *   pasted (first paste, exact bytes) | empty (second paste, no bytes) |
 *   synced (teardown complete) | fail WHY
 * "ready" means that SURFACE is mapped: its first buffer has been committed.
 * After "empty", closing stdin starts teardown. After "synced", the program stays
 * connected until the compositor closes the display, then ends with status 0.
 */
#define _GNU_SOURCE

#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <time.h>
#include <unistd.h>

/* ---------- libwayland-client ABI (no development headers needed) ---------- */

struct wl_display;
struct wl_proxy;
struct wl_interface;
typedef void (*handler)(void);

extern const struct wl_interface wl_registry_interface;
extern const struct wl_interface wl_callback_interface;
extern const struct wl_interface wl_compositor_interface;
extern const struct wl_interface wl_surface_interface;
extern const struct wl_interface wl_shm_interface;
extern const struct wl_interface wl_shm_pool_interface;
extern const struct wl_interface wl_buffer_interface;
extern const struct wl_interface wl_seat_interface;
extern const struct wl_interface wl_keyboard_interface;
extern const struct wl_interface wl_data_device_manager_interface;
extern const struct wl_interface wl_data_device_interface;
extern const struct wl_interface wl_data_source_interface;

struct wl_display *wl_display_connect_to_fd(int fd);
void wl_display_disconnect(struct wl_display *display);
int wl_display_get_fd(struct wl_display *display);
int wl_display_flush(struct wl_display *display);
int wl_display_prepare_read(struct wl_display *display);
void wl_display_cancel_read(struct wl_display *display);
int wl_display_read_events(struct wl_display *display);
int wl_display_dispatch_pending(struct wl_display *display);
struct wl_proxy *wl_proxy_marshal_flags(struct wl_proxy *proxy, uint32_t opcode,
                                        const struct wl_interface *interface,
                                        uint32_t version, uint32_t flags, ...);
int wl_proxy_add_listener(struct wl_proxy *proxy, handler *implementation, void *data);
uint32_t wl_proxy_get_id(struct wl_proxy *proxy);
uint32_t wl_proxy_get_version(struct wl_proxy *proxy);
void wl_proxy_destroy(struct wl_proxy *proxy);

#define MARSHAL_DESTROY 1u

/* Request opcodes from wayland.xml. */
enum {
    DISPLAY_SYNC = 0, DISPLAY_GET_REGISTRY = 1,
    REGISTRY_BIND = 0,
    COMPOSITOR_CREATE_SURFACE = 0,
    SURFACE_DESTROY = 0, SURFACE_ATTACH = 1, SURFACE_COMMIT = 6, SURFACE_DAMAGE_BUFFER = 9,
    SHM_CREATE_POOL = 0,
    POOL_CREATE_BUFFER = 0, POOL_DESTROY = 1,
    BUFFER_DESTROY = 0,
    SEAT_GET_KEYBOARD = 1,
    MANAGER_CREATE_SOURCE = 0, MANAGER_GET_DEVICE = 1,
    DEVICE_SET_SELECTION = 1,
    SOURCE_OFFER = 0, SOURCE_DESTROY = 1,
    OFFER_RECEIVE = 1, OFFER_DESTROY = 2
};

/* ---------- Application state ---------- */

#define TIMEOUT_MS   15000
#define SEAT_KEYBOARD 2u
#define MOD_CONTROL   4u
#define KEY_C        46u
#define KEY_V        47u
#define SHM_ARGB8888 0u
/* Must match `surfaceSize` in scripts/test_wl_paste.fsx. */
#define SURFACE_SIZE 32

static const char text_mime[] = "text/plain;charset=utf-8";
static const char hint_mime[] = "application/x-kde-passwordManagerHint";
static const char hint[] = "secret";
/* Synthetic. Must match `text` in scripts/test_wl_paste.fsx. */
static const char text[] = "Zażółć 日本語 🦀 \"q\" \\ \tend\n";
#define TEXT_LEN (sizeof(text) - 1u)

typedef struct global {
    uint32_t name;
    uint32_t version;
} global;

static struct {
    struct wl_display *display;
    struct wl_proxy *registry, *compositor, *shm, *seat, *manager;
    struct wl_proxy *surface, *buffer, *keyboard, *device;
    struct wl_proxy *source;   /* our selection */
    struct wl_proxy *incoming; /* announced, not yet the selection */
    struct wl_proxy *offer;    /* the current selection */
    global compositor_global, shm_global, seat_global, manager_global;
    bool incoming_text, offer_text;
    bool has_argb;
    bool has_keyboard, has_keymap, focused, ctrl, synced;
    bool down[256];
    bool copied, sent, hinted;
    int pastes;   /* started */
    int finished; /* reached EOF */
    int paste_fd; /* -1 when idle */
    size_t got;   /* bytes of `text` matched so far */
    int64_t deadline;
} app;

static void say(const char *word) {
    if (puts(word) < 0 || fflush(stdout) != 0) exit(1);
}

static _Noreturn void fail(const char *why) {
    (void)printf("fail %s\n", why);
    (void)fflush(stdout);
    exit(1);
}

static void need(bool condition, const char *why) {
    if (!condition) fail(why);
}

static int64_t now_ms(void) {
    struct timespec ts;
    need(clock_gettime(CLOCK_MONOTONIC, &ts) == 0, "clock");
    return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

static void flush(void) {
    need(wl_display_flush(app.display) >= 0, "flush");
}

static void listen_to(struct wl_proxy *proxy, handler *events) {
    need(proxy != NULL && wl_proxy_add_listener(proxy, events, NULL) == 0, "listener");
}

static void destroy(struct wl_proxy *proxy, uint32_t opcode) {
    (void)wl_proxy_marshal_flags(proxy, opcode, NULL, wl_proxy_get_version(proxy),
                                 MARSHAL_DESTROY);
}

/* ---------- Copy ---------- */

static void source_target(void *data, struct wl_proxy *source, const char *mime) {
    (void)data; (void)source; (void)mime;
}

static void source_send(void *data, struct wl_proxy *source, const char *mime, int fd) {
    const char *body = text;
    size_t length = TEXT_LEN;
    int flags = fcntl(fd, F_GETFL);
    (void)data;

    need(source == app.source, "send from a stale source");
    if (strcmp(mime, hint_mime) == 0) {
        need(!app.hinted, "hint requested twice");
        app.hinted = true;
        body = hint;
        length = sizeof(hint) - 1u;
    } else {
        need(strcmp(mime, text_mime) == 0, "send of an unoffered type");
        need(!app.sent, "text requested twice");
        app.sent = true;
    }
    /* Far below PIPE_BUF, so an empty pipe takes it whole or not at all. */
    need(flags >= 0 && fcntl(fd, F_SETFL, flags | O_NONBLOCK) == 0, "source pipe");
    need(write(fd, body, length) == (ssize_t)length, "source write");
    need(close(fd) == 0, "source close");
    if (body == text) say("sent");
}

static void source_cancelled(void *data, struct wl_proxy *source) {
    (void)data;
    need(source == app.source && app.sent, "source cancelled before it was read");
    destroy(source, SOURCE_DESTROY);
    app.source = NULL;
}

static void source_drag(void *data, struct wl_proxy *source) {
    (void)data; (void)source;
    fail("unexpected drag event");
}

static void source_action(void *data, struct wl_proxy *source, uint32_t action) {
    (void)data; (void)source; (void)action;
    fail("unexpected drag event");
}

static handler source_events[] = {
    (handler)source_target, (handler)source_send, (handler)source_cancelled,
    (handler)source_drag, (handler)source_drag, (handler)source_action
};

static void copy(uint32_t serial) {
    need(!app.copied, "second copy");
    app.copied = true;
    app.source = wl_proxy_marshal_flags(app.manager, MANAGER_CREATE_SOURCE,
                                        &wl_data_source_interface,
                                        wl_proxy_get_version(app.manager), 0u, NULL);
    listen_to(app.source, source_events);
    (void)wl_proxy_marshal_flags(app.source, SOURCE_OFFER, NULL,
                                 wl_proxy_get_version(app.source), 0u, text_mime);
    (void)wl_proxy_marshal_flags(app.source, SOURCE_OFFER, NULL,
                                 wl_proxy_get_version(app.source), 0u, hint_mime);
    (void)wl_proxy_marshal_flags(app.device, DEVICE_SET_SELECTION, NULL,
                                 wl_proxy_get_version(app.device), 0u, app.source, serial);
    flush();
    say("copy");
}

/* ---------- Paste ---------- */

static void paste(void) {
    int fds[2];
    need(app.pastes < 2 && app.paste_fd < 0, "unexpected paste");
    need(app.offer != NULL && app.offer_text, "no text offer at Ctrl+V");
    need(pipe2(fds, O_CLOEXEC) == 0, "pipe");
    need(fcntl(fds[0], F_SETFL, O_NONBLOCK) == 0, "pipe flags");
    app.pastes++;
    app.paste_fd = fds[0];
    app.got = 0u;
    (void)wl_proxy_marshal_flags(app.offer, OFFER_RECEIVE, NULL,
                                 wl_proxy_get_version(app.offer), 0u, text_mime, fds[1]);
    flush();
    /* Now only the other side can hold the write end open. */
    need(close(fds[1]) == 0, "pipe close");
    say("paste");
}

static void read_paste(void) {
    char chunk[256];
    ssize_t n = read(app.paste_fd, chunk, sizeof(chunk));
    if (n < 0 && (errno == EAGAIN || errno == EINTR)) return;
    need(n >= 0, "paste read");
    if (n > 0) {
        size_t length = (size_t)n;
        size_t got = app.got;
        need(app.pastes == 1, "cancelled paste got bytes");
        need(got <= TEXT_LEN && length <= TEXT_LEN - got, "paste is too long");
        need(memcmp(chunk, text + got, length) == 0, "paste is not exact");
        app.got = got + length;
        return;
    }
    need(close(app.paste_fd) == 0, "paste close");
    app.paste_fd = -1;
    app.finished++;
    if (app.finished == 1) {
        need(app.got == TEXT_LEN, "paste is not exact");
        say("pasted");
    } else {
        need(app.got == 0u, "cancelled paste got bytes");
        say("empty");
    }
}

static void offer_type(void *data, struct wl_proxy *offer, const char *mime) {
    (void)data;
    if (strcmp(mime, text_mime) != 0) return;
    if (offer == app.incoming) app.incoming_text = true;
    else if (offer == app.offer) app.offer_text = true;
    else fail("type for an unknown offer");
}

static void offer_actions(void *data, struct wl_proxy *offer, uint32_t actions) {
    (void)data; (void)offer; (void)actions;
}

static handler offer_events[] = {
    (handler)offer_type, (handler)offer_actions, (handler)offer_actions
};

static void device_offer(void *data, struct wl_proxy *device, struct wl_proxy *offer) {
    (void)data; (void)device;
    need(app.incoming == NULL, "offer announced twice");
    app.incoming = offer;
    app.incoming_text = false;
    listen_to(offer, offer_events);
}

static void device_enter(void *data, struct wl_proxy *device, uint32_t serial,
                         struct wl_proxy *surface, int32_t x, int32_t y,
                         struct wl_proxy *offer) {
    (void)data; (void)device; (void)serial; (void)surface; (void)x; (void)y; (void)offer;
    fail("unexpected drag event");
}

static void device_drag(void *data, struct wl_proxy *device) {
    (void)data; (void)device;
    fail("unexpected drag event");
}

static void device_motion(void *data, struct wl_proxy *device, uint32_t time,
                          int32_t x, int32_t y) {
    (void)data; (void)device; (void)time; (void)x; (void)y;
    fail("unexpected drag event");
}

static void device_selection(void *data, struct wl_proxy *device, struct wl_proxy *offer) {
    (void)data; (void)device;
    need(offer == app.incoming, "selection is not the announced offer");
    if (app.offer != NULL) destroy(app.offer, OFFER_DESTROY);
    app.offer = offer;
    app.offer_text = offer != NULL && app.incoming_text;
    app.incoming = NULL;
}

static handler device_events[] = {
    (handler)device_offer, (handler)device_enter, (handler)device_drag,
    (handler)device_motion, (handler)device_drag, (handler)device_selection
};

/* ---------- Keyboard ---------- */

static void keyboard_keymap(void *data, struct wl_proxy *keyboard, uint32_t format,
                            int fd, uint32_t size) {
    struct stat st;
    char *map;
    (void)data; (void)keyboard;
    need(format == 1u && size > 1u, "keymap format");
    need(fstat(fd, &st) == 0 && st.st_size >= (off_t)size, "keymap size");
    map = mmap(NULL, size, PROT_READ, MAP_PRIVATE, fd, 0);
    need(map != MAP_FAILED, "keymap map");
    need(map[size - 1u] == '\0' && strncmp(map, "xkb_keymap", 10u) == 0, "keymap text");
    need(munmap(map, size) == 0 && close(fd) == 0, "keymap close");
    app.has_keymap = true;
}

static void keyboard_enter(void *data, struct wl_proxy *keyboard, uint32_t serial,
                           struct wl_proxy *surface, void *keys) {
    (void)data; (void)keyboard; (void)serial; (void)keys;
    need(!app.focused && surface == app.surface, "keyboard enter");
    app.focused = true;
    say("focused");
}

static void keyboard_leave(void *data, struct wl_proxy *keyboard, uint32_t serial,
                           struct wl_proxy *surface) {
    (void)data; (void)keyboard; (void)serial;
    need(app.focused && surface == app.surface, "keyboard leave");
    app.focused = false;
    app.ctrl = false;
    memset(app.down, 0, sizeof(app.down));
}

static void keyboard_key(void *data, struct wl_proxy *keyboard, uint32_t serial,
                         uint32_t time, uint32_t key, uint32_t state) {
    (void)data; (void)keyboard; (void)time;
    need(app.focused && key < 256u && state <= 1u, "key event");
    need(app.down[key] != (state == 1u), "repeated key event");
    app.down[key] = state == 1u;
    if (state != 1u || !app.ctrl) return;
    if (key == KEY_C) copy(serial);
    else if (key == KEY_V) paste();
}

static void keyboard_modifiers(void *data, struct wl_proxy *keyboard, uint32_t serial,
                               uint32_t depressed, uint32_t latched, uint32_t locked,
                               uint32_t group) {
    bool ctrl = (depressed & MOD_CONTROL) != 0u;
    (void)data; (void)keyboard; (void)serial; (void)latched; (void)locked; (void)group;
    if (ctrl == app.ctrl) return;
    app.ctrl = ctrl;
    say(ctrl ? "ctrl" : "idle");
}

static void keyboard_repeat(void *data, struct wl_proxy *keyboard, int32_t rate,
                            int32_t delay) {
    (void)data; (void)keyboard; (void)rate; (void)delay;
}

static handler keyboard_events[] = {
    (handler)keyboard_keymap, (handler)keyboard_enter, (handler)keyboard_leave,
    (handler)keyboard_key, (handler)keyboard_modifiers, (handler)keyboard_repeat
};

/* ---------- Surface ---------- */

static void shm_format(void *data, struct wl_proxy *shm, uint32_t format) {
    (void)data; (void)shm;
    if (format == SHM_ARGB8888) app.has_argb = true;
}

static handler shm_events[] = { (handler)shm_format };

/* The one buffer is never redrawn, so there is nothing to do once it is free. */
static void buffer_release(void *data, struct wl_proxy *buffer) {
    (void)data;
    need(buffer == app.buffer, "release of an unknown buffer");
}

static handler buffer_events[] = { (handler)buffer_release };

/* Map the surface: only a surface with a committed buffer can take focus. */
static void map_surface(void) {
    uint32_t pixels[SURFACE_SIZE * SURFACE_SIZE];
    const int32_t stride = SURFACE_SIZE * (int32_t)sizeof(pixels[0]);
    struct wl_proxy *pool;
    size_t i;
    int fd = memfd_create("test-wl-paste", MFD_CLOEXEC);

    need(fd >= 0, "memfd");
    for (i = 0u; i < sizeof(pixels) / sizeof(pixels[0]); i++) pixels[i] = 0xFF3A82F6u;
    need(write(fd, pixels, sizeof(pixels)) == (ssize_t)sizeof(pixels), "memfd write");

    pool = wl_proxy_marshal_flags(app.shm, SHM_CREATE_POOL, &wl_shm_pool_interface,
                                  wl_proxy_get_version(app.shm), 0u, NULL, fd,
                                  (int32_t)sizeof(pixels));
    need(pool != NULL, "pool");
    /* libwayland queued its own duplicate. */
    need(close(fd) == 0, "memfd close");
    app.buffer = wl_proxy_marshal_flags(pool, POOL_CREATE_BUFFER, &wl_buffer_interface,
                                        wl_proxy_get_version(pool), 0u, NULL, (int32_t)0,
                                        (int32_t)SURFACE_SIZE, (int32_t)SURFACE_SIZE,
                                        stride, SHM_ARGB8888);
    listen_to(app.buffer, buffer_events);
    destroy(pool, POOL_DESTROY); /* the buffer keeps the memory alive */

    (void)wl_proxy_marshal_flags(app.surface, SURFACE_ATTACH, NULL,
                                 wl_proxy_get_version(app.surface), 0u, app.buffer,
                                 (int32_t)0, (int32_t)0);
    (void)wl_proxy_marshal_flags(app.surface, SURFACE_DAMAGE_BUFFER, NULL,
                                 wl_proxy_get_version(app.surface), 0u, (int32_t)0,
                                 (int32_t)0, (int32_t)SURFACE_SIZE, (int32_t)SURFACE_SIZE);
    (void)wl_proxy_marshal_flags(app.surface, SURFACE_COMMIT, NULL,
                                 wl_proxy_get_version(app.surface), 0u);
}

/* ---------- Setup ---------- */

static void seat_capabilities(void *data, struct wl_proxy *seat, uint32_t capabilities) {
    (void)data; (void)seat;
    app.has_keyboard = (capabilities & SEAT_KEYBOARD) != 0u;
}

static void seat_name(void *data, struct wl_proxy *seat, const char *name) {
    (void)data; (void)seat; (void)name;
}

static handler seat_events[] = { (handler)seat_capabilities, (handler)seat_name };

static void registry_global(void *data, struct wl_proxy *registry, uint32_t name,
                            const char *interface, uint32_t version) {
    global found = { name, version };
    (void)data; (void)registry;
    if (strcmp(interface, "wl_compositor") == 0) app.compositor_global = found;
    else if (strcmp(interface, "wl_shm") == 0) app.shm_global = found;
    else if (strcmp(interface, "wl_seat") == 0) app.seat_global = found;
    else if (strcmp(interface, "wl_data_device_manager") == 0) app.manager_global = found;
}

static void registry_remove(void *data, struct wl_proxy *registry, uint32_t name) {
    (void)data; (void)registry; (void)name;
}

static handler registry_events[] = { (handler)registry_global, (handler)registry_remove };

static struct wl_proxy *bind_global(global found, const struct wl_interface *interface,
                                    const char *name, uint32_t version) {
    struct wl_proxy *proxy;
    need(found.version >= version, "missing global");
    proxy = wl_proxy_marshal_flags(app.registry, REGISTRY_BIND, interface, version, 0u,
                                   found.name, name, version, NULL);
    need(proxy != NULL, "bind");
    return proxy;
}

static void sync_done(void *data, struct wl_proxy *callback, uint32_t serial) {
    (void)data; (void)serial;
    wl_proxy_destroy(callback);
    app.synced = true;
}

static handler sync_events[] = { (handler)sync_done };

/* Wait for one batch of events. Returns false once stdin has been closed. */
static bool pump(bool watch_stdin) {
    struct pollfd fds[3];
    int64_t left = app.deadline - now_ms();
    int ready;

    need(left > 0, "timeout");
    while (wl_display_prepare_read(app.display) != 0) {
        need(wl_display_dispatch_pending(app.display) >= 0, "dispatch");
    }
    flush();
    fds[0] = (struct pollfd){ wl_display_get_fd(app.display), POLLIN, 0 };
    fds[1] = (struct pollfd){ app.paste_fd, POLLIN, 0 };
    fds[2] = (struct pollfd){ watch_stdin ? STDIN_FILENO : -1, POLLIN, 0 };
    ready = poll(fds, 3u, (int)left);
    if (ready <= 0) {
        wl_display_cancel_read(app.display);
        need(ready < 0 && errno == EINTR, "timeout");
        return true;
    }
    if (fds[0].revents != 0) {
        need(wl_display_read_events(app.display) == 0, "display closed");
    } else {
        wl_display_cancel_read(app.display);
    }
    need(wl_display_dispatch_pending(app.display) >= 0, "dispatch");
    if (fds[1].revents != 0) read_paste();
    if (fds[2].revents != 0) {
        char byte;
        need(read(STDIN_FILENO, &byte, 1u) == 0, "unexpected input");
        return false;
    }
    return true;
}

static void roundtrip(void) {
    struct wl_proxy *display = (struct wl_proxy *)app.display;
    app.synced = false;
    listen_to(wl_proxy_marshal_flags(display, DISPLAY_SYNC, &wl_callback_interface,
                                     wl_proxy_get_version(display), 0u, NULL),
              sync_events);
    while (!app.synced) (void)pump(false);
}

/* Dispatch events until the peer closes in good order. libwayland reports EOF and
 * errors alike, so peek to tell them apart; it alone consumes the bytes. */
static void drain_to_eof(void) {
    struct pollfd fd = { wl_display_get_fd(app.display), POLLIN, 0 };
    for (;;) {
        int64_t left = app.deadline - now_ms();
        ssize_t n = -1;
        int ready, error;
        char byte;

        need(left > 0, "timeout");
        while (wl_display_prepare_read(app.display) != 0) {
            need(wl_display_dispatch_pending(app.display) >= 0, "dispatch");
        }
        ready = poll(&fd, 1u, (int)left);
        if (ready > 0) n = recv(fd.fd, &byte, 1u, MSG_PEEK | MSG_DONTWAIT);
        error = errno;
        if (n > 0) {
            need(wl_display_read_events(app.display) == 0, "display read");
            need(wl_display_dispatch_pending(app.display) >= 0, "dispatch");
            continue;
        }
        wl_display_cancel_read(app.display);
        if (n == 0) return;
        need(ready != 0, "timeout");
        need(error == EINTR || (ready > 0 && error == EAGAIN), "display closed badly");
    }
}

static void connect_to(const char *path) {
    struct sockaddr_un address;
    int fd;
    memset(&address, 0, sizeof(address));
    address.sun_family = AF_UNIX;
    need(path[0] == '/' && strlen(path) < sizeof(address.sun_path), "socket path");
    memcpy(address.sun_path, path, strlen(path) + 1u);
    fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    need(fd >= 0 && connect(fd, (struct sockaddr *)&address, sizeof(address)) == 0,
         "connect");
    app.display = wl_display_connect_to_fd(fd);
    need(app.display != NULL, "display");
}

int main(int argc, char **argv) {
    struct wl_proxy *display;

    if (argc != 2) {
        (void)fprintf(stderr, "usage: test_wl_paste_client /absolute/socket\n");
        return 2;
    }
    /* Never the ambient session, and never libwayland's message log. */
    (void)unsetenv("WAYLAND_DISPLAY");
    (void)unsetenv("WAYLAND_SOCKET");
    (void)unsetenv("WAYLAND_DEBUG");
    (void)unsetenv("DISPLAY");
    need(signal(SIGPIPE, SIG_IGN) != SIG_ERR, "signal");
    app.paste_fd = -1;
    app.deadline = now_ms() + TIMEOUT_MS;
    connect_to(argv[1]);

    display = (struct wl_proxy *)app.display;
    app.registry = wl_proxy_marshal_flags(display, DISPLAY_GET_REGISTRY,
                                          &wl_registry_interface,
                                          wl_proxy_get_version(display), 0u, NULL);
    listen_to(app.registry, registry_events);
    roundtrip();

    app.compositor = bind_global(app.compositor_global, &wl_compositor_interface,
                                 "wl_compositor", 4u);
    app.shm = bind_global(app.shm_global, &wl_shm_interface, "wl_shm", 1u);
    listen_to(app.shm, shm_events);
    app.seat = bind_global(app.seat_global, &wl_seat_interface, "wl_seat", 5u);
    listen_to(app.seat, seat_events);
    app.manager = bind_global(app.manager_global, &wl_data_device_manager_interface,
                              "wl_data_device_manager", 3u);
    roundtrip();
    need(app.has_keyboard, "seat has no keyboard");
    need(app.has_argb, "no ARGB8888 buffers");

    app.surface = wl_proxy_marshal_flags(app.compositor, COMPOSITOR_CREATE_SURFACE,
                                         &wl_surface_interface, 4u, 0u, NULL);
    need(app.surface != NULL, "surface");
    app.keyboard = wl_proxy_marshal_flags(app.seat, SEAT_GET_KEYBOARD,
                                          &wl_keyboard_interface, 5u, 0u, NULL);
    listen_to(app.keyboard, keyboard_events);
    app.device = wl_proxy_marshal_flags(app.manager, MANAGER_GET_DEVICE,
                                        &wl_data_device_interface, 3u, 0u, NULL, app.seat);
    listen_to(app.device, device_events);
    map_surface();
    roundtrip();
    need(app.has_keymap, "no keymap");
    (void)printf("ready %u %u\n", (unsigned)wl_proxy_get_id(app.surface),
                 (unsigned)wl_proxy_get_id(app.keyboard));
    need(fflush(stdout) == 0, "stdout");

    while (pump(true)) {}
    need(app.sent && app.finished == 2, "input closed early");
    destroy(app.surface, SURFACE_DESTROY);
    destroy(app.buffer, BUFFER_DESTROY);
    roundtrip();
    say("synced");
    /* More events may follow the sync, so let the other side hang up first. */
    drain_to_eof();
    wl_display_disconnect(app.display);
    return 0;
}
