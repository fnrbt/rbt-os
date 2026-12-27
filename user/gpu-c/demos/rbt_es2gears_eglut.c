/* Thin rbt-os freestanding eglut + deterministic frame-capture harness
 * for the UNMODIFIED upstream Mesa Demos es2gears.c & matrix.c.
 *
 * Compiles upstream/es2gears.c with -Dmain=es2gears_upstream_main, drives
 * 80 deterministic animated frames (~4.5 deg/frame for gear1), logs
 * "[FRAME %03d]" to serial after each eglSwapBuffers, and paces frames
 * to ~300ms so the host captures every frame cleanly at 30fps encoding.
 */
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <stdint.h>
#include <stddef.h>
#include "eglut.h"
#include "rbt_pal.h"

#define DEMO_W 384
#define DEMO_H 384
#define DEMO_FRAMES 80
#define FRAME_PACE_MS 450ULL /* 450ms static hold for spotless deterministic host capture */
#define WARMUP_MS     4000ULL /* wait briefly after boot gfx overlay finishes */

extern int es2gears_upstream_main(int argc, char *argv[]);
extern void __real_mat4_frustum_gl(float m[4][4], float l, float r, float b, float t, float n, float f);

/* Flip frustum Y so unmodified upstream es2gears renders right-side-up on top-down VirGL scanout
 * (blue gear top-left, red bottom-left, green bottom-right). */
void __wrap_mat4_frustum_gl(float m[4][4], float l, float r, float b, float t, float n, float f) {
    __real_mat4_frustum_gl(m, l, r, t, b, n, f);
}

/* Tiny static bump allocator for upstream create_gear() (3 gears ~46 KiB total) */
static uint8_t g_arena[131072];
static size_t  g_arena_pos = 0;

void *malloc(size_t n) {
    n = (n + 15U) & ~15U;
    if (g_arena_pos + n > sizeof(g_arena)) return NULL;
    void *p = &g_arena[g_arena_pos];
    g_arena_pos += n;
    return p;
}

void *calloc(size_t count, size_t size) {
    size_t total = count * size;
    uint8_t *p = (uint8_t *)malloc(total);
    if (!p) return NULL;
    for (size_t i = 0; i < total; i++) p[i] = 0;
    return p;
}

void free(void *p) { (void)p; }

static void demo_log(const char *s) {
    size_t n = 0;
    while (s[n]) n++;
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, s, n);
}

static void demo_log_frame(int idx) {
    char buf[32];
    buf[0] = '['; buf[1] = 'F'; buf[2] = 'R'; buf[3] = 'A'; buf[4] = 'M'; buf[5] = 'E'; buf[6] = ' ';
    buf[7] = (char)('0' + (idx / 100) % 10);
    buf[8] = (char)('0' + (idx / 10) % 10);
    buf[9] = (char)('0' + idx % 10);
    buf[10] = ']'; buf[11] = '\n';
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, buf, 12);
}

static uint64_t g_spins_per_ms = 200000ULL;

static void calibrate_spin(void) {
    uint64_t t0 = 0ULL, t1 = 0ULL;
    if (rbt_pal_clock_now_ns(&t0) != 0) return;
    for (volatile uint64_t i = 0; i < 20000000ULL; i++) {}
    if (rbt_pal_clock_now_ns(&t1) != 0 || t1 <= t0) return;
    uint64_t dt_ns = t1 - t0;
    uint64_t spm = (20000000ULL * 1000000ULL) / dt_ns;
    if (spm < 20000ULL) spm = 20000ULL;
    if (spm > 5000000ULL) spm = 5000000ULL;
    g_spins_per_ms = spm;
}

static void sleep_ms(uint64_t ms) {
    uint64_t n = ms * g_spins_per_ms;
    for (volatile uint64_t i = 0; i < n; i++) {}
}

static EGLDisplay g_dpy = NULL;
static EGLSurface g_surf = NULL;
static EGLContext g_ctx = NULL;
static void (*g_idle_fn)(void) = NULL;
static void (*g_reshape_fn)(int, int) = NULL;
static void (*g_display_fn)(void) = NULL;
static void (*g_special_fn)(int) = NULL;
static int g_frame_idx = 0;
static int g_win_w = DEMO_W;
static int g_win_h = DEMO_H;

void eglutInitWindowSize(int width, int height) { (void)width; (void)height; g_win_w = DEMO_W; g_win_h = DEMO_H; }
void eglutInitAPIMask(int mask) { (void)mask; }
void eglutInit(int argc, char **argv) { (void)argc; (void)argv; }
void eglutIdleFunc(void (*func)(void)) { g_idle_fn = func; }
void eglutReshapeFunc(void (*func)(int width, int height)) { g_reshape_fn = func; }
void eglutDisplayFunc(void (*func)(void)) { g_display_fn = func; }
void eglutSpecialFunc(void (*func)(int special)) { g_special_fn = func; }
void eglutPostRedisplay(void) {}

/* Deterministic virtual elapsed time in milliseconds: 64ms per frame => 4.48 deg/frame. */
int eglutGet(int state) {
    if (state == EGLUT_ELAPSED_TIME) return g_frame_idx * 64;
    return 0;
}

int eglutCreateWindow(const char *title) {
    (void)title;
    g_dpy = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    EGLint maj = 0, min = 0;
    if (!eglInitialize(g_dpy, &maj, &min)) { demo_log("[ES2GEARS] FAIL eglInitialize\n"); return -1; }
    static const EGLint cfg_attrs[] = {
        EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8,
        EGL_DEPTH_SIZE, 32, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE
    };
    EGLConfig cfg = NULL;
    EGLint ncfg = 0;
    if (!eglChooseConfig(g_dpy, cfg_attrs, &cfg, 1, &ncfg) || ncfg < 1) {
        demo_log("[ES2GEARS] FAIL eglChooseConfig\n"); return -1;
    }
    static const EGLint ctx_attrs[] = { EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE };
    g_ctx = eglCreateContext(g_dpy, cfg, EGL_NO_CONTEXT, ctx_attrs);
    static const EGLint surf_attrs[] = { EGL_WIDTH, DEMO_W, EGL_HEIGHT, DEMO_H, EGL_NONE };
    g_surf = eglCreateWindowSurface(g_dpy, cfg, (EGLNativeWindowType)0, surf_attrs);
    if (!g_ctx || !g_surf || !eglMakeCurrent(g_dpy, g_surf, g_surf, g_ctx)) {
        demo_log("[ES2GEARS] FAIL eglMakeCurrent\n"); return -1;
    }
    return 1;
}

void eglutMainLoop(void) {
    demo_log("[ES2GEARS] start\n");
    if (g_reshape_fn) g_reshape_fn(g_win_w, g_win_h);
    /* Match flipped Y frustum winding so front faces remain visible under GL_CULL_FACE. */
    glFrontFace(GL_CW);

    /* Let boot-time gfxDemoAnimate finish before frame capture begins. */
    calibrate_spin();
    sleep_ms(WARMUP_MS);

    for (g_frame_idx = 0; g_frame_idx < DEMO_FRAMES; g_frame_idx++) {
        if (g_idle_fn) g_idle_fn();
        if (g_display_fn) g_display_fn();
        /* Log BEFORE present so the kernel console band mirror flushes first,
         * then eglSwapBuffers overwrites the entire scanout cleanly. */
        demo_log_frame(g_frame_idx);
        sleep_ms(25);
        if (!eglSwapBuffers(g_dpy, g_surf)) {
            demo_log("[ES2GEARS] FAIL eglSwapBuffers\n");
            return;
        }
        sleep_ms(FRAME_PACE_MS);
    }

    demo_log("[ES2GEARS] DONE PASS\n");
    eglDestroySurface(g_dpy, g_surf);
    eglDestroyContext(g_dpy, g_ctx);
    eglTerminate(g_dpy);
}

int main(void) {
    char *argv[] = { "es2gears", NULL };
    (void)g_special_fn;
    return es2gears_upstream_main(1, argv);
}
