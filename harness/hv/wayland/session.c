// The same application in each VM, first native, then via Xwayland.
#define _GNU_SOURCE
#include <X11/Xlib.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>
#include "xdg-shell.h"

static struct wl_compositor *compositor;
static struct wl_shm *shm;
static struct xdg_wm_base *shell;
static int configured, pressed;

static void keymap(void *data, struct wl_keyboard *keyboard, uint32_t format, int fd, uint32_t size) { close(fd); }
static void enter(void *data, struct wl_keyboard *keyboard, uint32_t serial, struct wl_surface *surface, struct wl_array *keys) {}
static void leave(void *data, struct wl_keyboard *keyboard, uint32_t serial, struct wl_surface *surface) {}
static void modifiers(void *data, struct wl_keyboard *keyboard, uint32_t serial, uint32_t depressed, uint32_t latched, uint32_t locked, uint32_t group) {}
static void key(void *data, struct wl_keyboard *keyboard, uint32_t serial, uint32_t time, uint32_t code, uint32_t state) {
    if (code == 30 && state == WL_KEYBOARD_KEY_STATE_PRESSED) pressed = 1;
}
static const struct wl_keyboard_listener keys = { .keymap=keymap, .enter=enter, .leave=leave, .key=key, .modifiers=modifiers };
static void caps(void *data, struct wl_seat *seat, uint32_t capabilities) {
    if (capabilities & WL_SEAT_CAPABILITY_KEYBOARD)
        wl_keyboard_add_listener(wl_seat_get_keyboard(seat), &keys, NULL);
}
static const struct wl_seat_listener seats = { .capabilities=caps };
static void ping(void *data, struct xdg_wm_base *base, uint32_t serial) { xdg_wm_base_pong(base, serial); }
static const struct xdg_wm_base_listener pings = { .ping=ping };
static void global(void *data, struct wl_registry *registry, uint32_t name, const char *iface, uint32_t version) {
    if (!strcmp(iface, "wl_compositor")) compositor = wl_registry_bind(registry, name, &wl_compositor_interface, 1);
    if (!strcmp(iface, "wl_shm")) shm = wl_registry_bind(registry, name, &wl_shm_interface, 1);
    if (!strcmp(iface, "wl_seat")) wl_seat_add_listener(wl_registry_bind(registry, name, &wl_seat_interface, 1), &seats, NULL);
    if (!strcmp(iface, "xdg_wm_base")) {
        shell = wl_registry_bind(registry, name, &xdg_wm_base_interface, 1);
        xdg_wm_base_add_listener(shell, &pings, NULL);
    }
}
static void removed(void *data, struct wl_registry *registry, uint32_t name) {}
static const struct wl_registry_listener globals = { .global=global, .global_remove=removed };
static void configure(void *data, struct xdg_surface *surface, uint32_t serial) {
    xdg_surface_ack_configure(surface, serial);
    configured = 1;
}
static const struct xdg_surface_listener configs = { .configure=configure };
static void size(void *data, struct xdg_toplevel *top, int32_t width, int32_t height, struct wl_array *states) {}
static void closed(void *data, struct xdg_toplevel *top) { exit(2); }
static const struct xdg_toplevel_listener tops = { .configure=size, .close=closed };

enum { WIDTH = 320, HEIGHT = 140, BYTES = WIDTH * HEIGHT * 4 };
static int native(void) {
    struct wl_display *display = wl_display_connect(NULL);
    if (!display) return 3;
    wl_registry_add_listener(wl_display_get_registry(display), &globals, NULL);
    if (wl_display_roundtrip(display) < 0 || !shell || !shm || !compositor) return 4;
    struct wl_surface *surface = wl_compositor_create_surface(compositor);
    struct xdg_surface *xdg = xdg_wm_base_get_xdg_surface(shell, surface);
    xdg_surface_add_listener(xdg, &configs, NULL);
    struct xdg_toplevel *top = xdg_surface_get_toplevel(xdg);
    xdg_toplevel_add_listener(top, &tops, NULL);
    xdg_toplevel_set_title(top, "rbt-native");
    wl_surface_commit(surface);
    while (!configured) if (wl_display_dispatch(display) < 0) return 5;
    int fd = memfd_create("proof", MFD_CLOEXEC);
    if (fd < 0 || ftruncate(fd, BYTES)) return 6;
    uint32_t *pixels = mmap(NULL, BYTES, PROT_WRITE, MAP_SHARED, fd, 0);
    if (pixels == MAP_FAILED) return 7;
    for (int i = 0; i < WIDTH * HEIGHT; i++) pixels[i] = 0xff19af93;
    struct wl_shm_pool *pool = wl_shm_create_pool(shm, fd, BYTES);
    struct wl_buffer *buffer = wl_shm_pool_create_buffer(pool, 0, WIDTH, HEIGHT, WIDTH * 4, WL_SHM_FORMAT_XRGB8888);
    wl_surface_attach(surface, buffer, 0, 0);
    wl_surface_damage(surface, 0, 0, WIDTH, HEIGHT);
    wl_surface_commit(surface);
    while (!pressed) if (wl_display_dispatch(display) < 0) return 8;
    wl_display_disconnect(display);
    munmap(pixels, BYTES);
    close(fd);
    puts("SESSION native key=a");
    fflush(stdout);
    return 0;
}

int main(void) {
    if (!access("/.flatpak-info", R_OK)) puts("SESSION inside Flatpak");
    int result = native();
    if (result) return result;
    Display *display = XOpenDisplay(NULL);
    if (!display) return 9;
    Window window = XCreateSimpleWindow(display, DefaultRootWindow(display), 0, 0, WIDTH, HEIGHT, 0, 0, 0xcb4567);
    XStoreName(display, window, "rbt-X11");
    XSelectInput(display, window, KeyPressMask);
    XMapWindow(display, window);
    XEvent event;
    do XNextEvent(display, &event); while (event.type != KeyPress || event.xkey.keycode != 56);
    XCloseDisplay(display);
    puts("SESSION X11 key=b");
    return 0;
}
