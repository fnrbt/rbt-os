#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <stdint.h>
#include <stddef.h>
#include "rbt_pal.h"

/* Standard C11 EGL + GLES2 3D demo running natively on rbt-os ring-3 VirGL3D.
 * Compiles GLSL ES vertex + fragment shaders (via libGLESv2's C GLSL->TGSI
 * compiler), renders textured triangles with depth testing and face culling,
 * verifies readback pixels via glReadPixels, and presents via eglSwapBuffers.
 */

static void demo_log(const char *s) {
    size_t n = 0;
    while (s[n]) n++;
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, s, n);
}

static void demo_log_px(const char *label, uint32_t r, uint32_t g, uint32_t b) {
    static const char hex[] = "0123456789ABCDEF";
    char buf[64];
    size_t p = 0;
    while (label[p] && p < 40) { buf[p] = label[p]; p++; }
    buf[p++] = '=';
    buf[p++] = '0'; buf[p++] = 'x';
    buf[p++] = hex[(r >> 4) & 15]; buf[p++] = hex[r & 15];
    buf[p++] = hex[(g >> 4) & 15]; buf[p++] = hex[g & 15];
    buf[p++] = hex[(b >> 4) & 15]; buf[p++] = hex[b & 15];
    buf[p++] = '\n';
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, buf, p);
}

static int near_u8(uint32_t a, uint32_t e, uint32_t tol) {
    uint32_t d = (a > e) ? (a - e) : (e - a);
    return d <= tol;
}

static const char *g_vs_src =
    "attribute vec4 aPos;\n"
    "attribute vec4 aCol;\n"
    "uniform mat4 uMvp;\n"
    "varying vec4 vCol;\n"
    "void main() {\n"
    "  gl_Position = uMvp * aPos;\n"
    "  vCol = aCol;\n"
    "}\n";

static const char *g_fs_src =
    "precision mediump float;\n"
    "varying vec4 vCol;\n"
    "uniform sampler2D uTint;\n"
    "void main() {\n"
    "  gl_FragColor = vCol * texture2D(uTint, vCol.xy);\n"
    "}\n";

typedef struct vert {
    float x, y, z, w;
    float r, g, b, a;
} vert_t;

static const vert_t g_verts[6] = {
    /* Near triangle (drawn FIRST, Z = 0.2, yellow -> * (1, 0.5, 1, 1) = orange 0xFF8000) */
    { -0.55f, -0.55f, 0.20f, 1.0f,  1.0f, 1.0f, 0.0f, 1.0f },
    {  0.55f, -0.55f, 0.20f, 1.0f,  1.0f, 1.0f, 0.0f, 1.0f },
    {  0.00f,  0.65f, 0.20f, 1.0f,  1.0f, 1.0f, 0.0f, 1.0f },
    /* Far triangle (drawn SECOND, Z = 0.8, cyan -> * (1, 0.5, 1, 1) = azure 0x0080FF) */
    { -0.85f,  0.75f, 0.80f, 1.0f,  0.0f, 1.0f, 1.0f, 1.0f },
    {  0.85f,  0.75f, 0.80f, 1.0f,  0.0f, 1.0f, 1.0f, 1.0f },
    {  0.00f, -0.85f, 0.80f, 1.0f,  0.0f, 1.0f, 1.0f, 1.0f },
};

static const uint16_t g_indices[6] = { 0, 1, 2, 3, 4, 5 };

/* Column-major slight Y-tilt / identity MVP matrix */
static const float g_mvp[16] = {
    1.0f, 0.0f, 0.0f, 0.0f,
    0.0f, 1.0f, 0.0f, 0.0f,
    0.0f, 0.0f, 1.0f, 0.0f,
    0.0f, 0.0f, 0.0f, 1.0f
};

#define DEMO_W 320
#define DEMO_H 240
static uint8_t g_readback[DEMO_W * DEMO_H * 4];

int gles_3d_demo_main(void) {
    demo_log("[GLES-3D] start\n");

    EGLDisplay dpy = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    EGLint maj = 0, min = 0;
    if (!eglInitialize(dpy, &maj, &min)) { demo_log("[GLES-3D] FAIL eglInitialize\n"); return 1; }

    static const EGLint cfg_attrs[] = {
        EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8,
        EGL_DEPTH_SIZE, 32, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_NONE
    };
    EGLConfig cfg = NULL;
    EGLint ncfg = 0;
    if (!eglChooseConfig(dpy, cfg_attrs, &cfg, 1, &ncfg) || ncfg < 1) {
        demo_log("[GLES-3D] FAIL eglChooseConfig\n");
        return 2;
    }

    static const EGLint ctx_attrs[] = { EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE };
    EGLContext ctx = eglCreateContext(dpy, cfg, EGL_NO_CONTEXT, ctx_attrs);
    static const EGLint surf_attrs[] = { EGL_WIDTH, DEMO_W, EGL_HEIGHT, DEMO_H, EGL_NONE };
    EGLSurface surf = eglCreateWindowSurface(dpy, cfg, (EGLNativeWindowType)0, surf_attrs);
    if (!ctx || !surf || !eglMakeCurrent(dpy, surf, surf, ctx)) {
        demo_log("[GLES-3D] FAIL eglCreate/MakeCurrent\n");
        return 3;
    }

    GLuint vs = glCreateShader(GL_VERTEX_SHADER);
    glShaderSource(vs, 1, &g_vs_src, NULL);
    glCompileShader(vs);
    GLint ok = 0;
    glGetShaderiv(vs, GL_COMPILE_STATUS, &ok);
    if (!ok) { demo_log("[GLES-3D] FAIL VS compile\n"); return 4; }

    GLuint fs = glCreateShader(GL_FRAGMENT_SHADER);
    glShaderSource(fs, 1, &g_fs_src, NULL);
    glCompileShader(fs);
    glGetShaderiv(fs, GL_COMPILE_STATUS, &ok);
    if (!ok) { demo_log("[GLES-3D] FAIL FS compile\n"); return 5; }

    GLuint prog = glCreateProgram();
    glAttachShader(prog, vs);
    glAttachShader(prog, fs);
    glLinkProgram(prog);
    glGetProgramiv(prog, GL_LINK_STATUS, &ok);
    if (!ok) { demo_log("[GLES-3D] FAIL link\n"); return 6; }

    GLuint vbo = 0, ibo = 0;
    glGenBuffers(1, &vbo);
    glBindBuffer(GL_ARRAY_BUFFER, vbo);
    glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)sizeof(g_verts), g_verts, GL_STATIC_DRAW);

    glGenBuffers(1, &ibo);
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, ibo);
    glBufferData(GL_ELEMENT_ARRAY_BUFFER, (GLsizeiptr)sizeof(g_indices), g_indices, GL_STATIC_DRAW);

    glViewport(0, 0, DEMO_W, DEMO_H);
    glEnable(GL_DEPTH_TEST);
    glDepthFunc(GL_LESS);
    glClearColor(0.08f, 0.12f, 0.22f, 1.0f);
    glClearDepthf(1.0f);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);

    glUseProgram(prog);
    GLint u_mvp = glGetUniformLocation(prog, "uMvp");
    GLint u_tint = glGetUniformLocation(prog, "uTint");
    glUniformMatrix4fv(u_mvp, 1, GL_FALSE, g_mvp);
    const uint8_t colors[] = { 0, 128, 255, 255, 255, 128, 0, 255 };
    GLuint palette = 0;
    glGenTextures(1, &palette);
    glBindTexture(GL_TEXTURE_2D, palette);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 2, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, colors);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glUniform1i(u_tint, 0);

    GLint a_pos = glGetAttribLocation(prog, "aPos");
    GLint a_col = glGetAttribLocation(prog, "aCol");
    glEnableVertexAttribArray((GLuint)a_pos);
    glVertexAttribPointer((GLuint)a_pos, 4, GL_FLOAT, GL_FALSE, (GLsizei)sizeof(vert_t), (const void *)0);
    glEnableVertexAttribArray((GLuint)a_col);
    glVertexAttribPointer((GLuint)a_col, 4, GL_FLOAT, GL_FALSE, (GLsizei)sizeof(vert_t), (const void *)16);

    /* The two triangles have opposite winding. The last draw would cover
     * the center if cull state were lost between record and submit. */
    glEnable(GL_CULL_FACE);
    glCullFace(GL_BACK);
    glFrontFace(GL_CCW);
    glDrawElements(GL_TRIANGLES, 3, GL_UNSIGNED_SHORT, (const void *)0);
    glFrontFace(GL_CW);
    glDrawElements(GL_TRIANGLES, 3, GL_UNSIGNED_SHORT, (const void *)(3 * sizeof(uint16_t)));
    glDisable(GL_DEPTH_TEST);
    glFrontFace(GL_CCW);
    glDrawElements(GL_TRIANGLES, 3, GL_UNSIGNED_SHORT, (const void *)(3 * sizeof(uint16_t)));

    if (!eglSwapBuffers(dpy, surf)) {
        demo_log("[GLES-3D] FAIL eglSwapBuffers\n");
        return 7;
    }

    glReadPixels(0, 0, DEMO_W, DEMO_H, GL_RGBA, GL_UNSIGNED_BYTE, g_readback);

    const uint8_t *pc = &g_readback[(10 * DEMO_W + 10) * 4];
    const uint8_t *pm = &g_readback[(120 * DEMO_W + 160) * 4];
    const uint8_t *pt = &g_readback[(70 * DEMO_W + 100) * 4];
    const uint8_t *pf = &g_readback[(190 * DEMO_W + 80) * 4];

    demo_log_px("[GLES-3D] px clear", pc[0], pc[1], pc[2]);
    demo_log_px("[GLES-3D] px center", pm[0], pm[1], pm[2]);
    demo_log_px("[GLES-3D] px nearTop", pt[0], pt[1], pt[2]);
    demo_log_px("[GLES-3D] px farL", pf[0], pf[1], pf[2]);

    int pass =
        near_u8(pc[0], 20, 4) && near_u8(pc[1], 31, 4) && near_u8(pc[2], 56, 4) &&
        near_u8(pm[0], 255, 4) && near_u8(pm[1], 128, 4) && near_u8(pm[2], 0, 4) &&
        near_u8(pt[0], 255, 4) && near_u8(pt[1], 128, 4) && near_u8(pt[2], 0, 4) &&
        near_u8(pf[0], 0, 4) && near_u8(pf[1], 128, 4) && near_u8(pf[2], 255, 4);

    glDeleteTextures(1, &palette);
    glDeleteBuffers(1, &ibo);
    glDeleteBuffers(1, &vbo);
    glDeleteProgram(prog);
    glDeleteShader(fs);
    glDeleteShader(vs);
    eglDestroySurface(dpy, surf);
    eglDestroyContext(dpy, ctx);
    eglTerminate(dpy);

    if (pass) {
        demo_log("[GLES-3D] PASS\n");
        return 0;
    }
    demo_log("[GLES-3D] FAIL pixel mismatch\n");
    return 8;
}

#ifndef RBT_GPU_DEMO_NO_MAIN
int main(void) {
    return gles_3d_demo_main();
}
#endif
