/*
 * Guest Mesa virgl proof: renders one triangle offscreen through
 * /dev/dri/renderD128 and verifies every byte of the readback.
 * Build and stage with: bash stage.sh /absolute/scratch-dir
 * Run in the staged root, as uid 5900: /probe
 */
#define _GNU_SOURCE
#define EGL_NO_X11 1
#define MESA_EGL_NO_X11_HEADERS 1

#include <errno.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/sysmacros.h>
#include <unistd.h>

#include <xf86drm.h>
#include <virtgpu_drm.h>
#include <gbm.h>
#include <EGL/egl.h>
#include <EGL/eglext.h>

/* Minimal GLES2 ABI (no GLES2 development headers available). */
typedef unsigned int GLenum;
typedef unsigned int GLuint;
typedef unsigned int GLbitfield;
typedef int GLint;
typedef int GLsizei;
typedef unsigned char GLboolean;
typedef unsigned char GLubyte;
typedef float GLfloat;
typedef char GLchar;
typedef ptrdiff_t GLsizeiptr;

#define GL_FALSE 0
#define GL_NO_ERROR 0
#define GL_TRIANGLES 0x0004
#define GL_DITHER 0x0BD0
#define GL_PACK_ALIGNMENT 0x0D05
#define GL_TEXTURE_2D 0x0DE1
#define GL_UNSIGNED_BYTE 0x1401
#define GL_FLOAT 0x1406
#define GL_RGBA 0x1908
#define GL_RENDERER 0x1F01
#define GL_VERSION 0x1F02
#define GL_NEAREST 0x2600
#define GL_TEXTURE_MAG_FILTER 0x2800
#define GL_TEXTURE_MIN_FILTER 0x2801
#define GL_TEXTURE_WRAP_S 0x2802
#define GL_TEXTURE_WRAP_T 0x2803
#define GL_COLOR_BUFFER_BIT 0x4000
#define GL_CLAMP_TO_EDGE 0x812F
#define GL_ARRAY_BUFFER 0x8892
#define GL_STATIC_DRAW 0x88E4
#define GL_FRAGMENT_SHADER 0x8B30
#define GL_VERTEX_SHADER 0x8B31
#define GL_COMPILE_STATUS 0x8B81
#define GL_LINK_STATUS 0x8B82
#define GL_FRAMEBUFFER_COMPLETE 0x8CD5
#define GL_COLOR_ATTACHMENT0 0x8CE0
#define GL_FRAMEBUFFER 0x8D40

extern GLenum glGetError(void);
extern const GLubyte *glGetString(GLenum name);
extern GLuint glCreateShader(GLenum type);
extern void glShaderSource(GLuint shader, GLsizei count,
                           const GLchar *const *string, const GLint *length);
extern void glCompileShader(GLuint shader);
extern void glGetShaderiv(GLuint shader, GLenum pname, GLint *params);
extern void glGetShaderInfoLog(GLuint shader, GLsizei size, GLsizei *length,
                               GLchar *log);
extern void glDeleteShader(GLuint shader);
extern GLuint glCreateProgram(void);
extern void glAttachShader(GLuint program, GLuint shader);
extern void glBindAttribLocation(GLuint program, GLuint index,
                                 const GLchar *name);
extern void glLinkProgram(GLuint program);
extern void glGetProgramiv(GLuint program, GLenum pname, GLint *params);
extern void glGetProgramInfoLog(GLuint program, GLsizei size, GLsizei *length,
                                GLchar *log);
extern void glUseProgram(GLuint program);
extern void glDeleteProgram(GLuint program);
extern void glGenTextures(GLsizei n, GLuint *textures);
extern void glBindTexture(GLenum target, GLuint texture);
extern void glTexParameteri(GLenum target, GLenum pname, GLint param);
extern void glTexImage2D(GLenum target, GLint level, GLint internalformat,
                         GLsizei width, GLsizei height, GLint border,
                         GLenum format, GLenum type, const void *pixels);
extern void glDeleteTextures(GLsizei n, const GLuint *textures);
extern void glGenFramebuffers(GLsizei n, GLuint *framebuffers);
extern void glBindFramebuffer(GLenum target, GLuint framebuffer);
extern void glFramebufferTexture2D(GLenum target, GLenum attachment,
                                   GLenum textarget, GLuint texture,
                                   GLint level);
extern GLenum glCheckFramebufferStatus(GLenum target);
extern void glDeleteFramebuffers(GLsizei n, const GLuint *framebuffers);
extern void glGenBuffers(GLsizei n, GLuint *buffers);
extern void glBindBuffer(GLenum target, GLuint buffer);
extern void glBufferData(GLenum target, GLsizeiptr size, const void *data,
                         GLenum usage);
extern void glDeleteBuffers(GLsizei n, const GLuint *buffers);
extern void glVertexAttribPointer(GLuint index, GLint size, GLenum type,
                                  GLboolean normalized, GLsizei stride,
                                  const void *pointer);
extern void glEnableVertexAttribArray(GLuint index);
extern void glDisableVertexAttribArray(GLuint index);
extern void glViewport(GLint x, GLint y, GLsizei width, GLsizei height);
extern void glDisable(GLenum cap);
extern void glClearColor(GLfloat r, GLfloat g, GLfloat b, GLfloat a);
extern void glClear(GLbitfield mask);
extern void glDrawArrays(GLenum mode, GLint first, GLsizei count);
extern void glPixelStorei(GLenum pname, GLint param);
extern void glReadPixels(GLint x, GLint y, GLsizei width, GLsizei height,
                         GLenum format, GLenum type, void *pixels);

#define NODE "/dev/dri/renderD128"
#define DRM_CHAR_MAJOR 226
#define RENDER_MINOR 128
#define PROBE_UID 5900          /* AndroidBoot isolated launcher uid */
#define LINE_SIZE 512           /* every line, LF included, is shorter */
#define GL_STRING_SIZE 256      /* GL_RENDERER/GL_VERSION must be shorter */

enum { W = 32, H = 24, WANT_RED = 210, WANT_BLUE = 558 };

_Static_assert(sizeof(GLfloat) == 4 && sizeof(GLint) == 4 &&
               sizeof(GLsizeiptr) == 8, "unexpected GLES2 ABI");

/* Writes one bounded, printable ASCII, LF-terminated line in one piece.
 * The prefix must be a short literal. Returns 0 on success. */
__attribute__((format(printf, 3, 0)))
static int emit(FILE *out, const char *prefix, const char *fmt, va_list ap)
{
    char line[LINE_SIZE];
    size_t used = strlen(prefix);
    int formatted;

    memcpy(line, prefix, used);
    /* Reserve one byte for LF; the total then stays below LINE_SIZE. */
    formatted = vsnprintf(line + used, sizeof(line) - 1 - used, fmt, ap);
    if (formatted < 0)
        line[used] = '\0';
    used += strlen(line + used);
    for (size_t i = 0; i < used; i++)
        if (line[i] < 0x20 || line[i] > 0x7e)
            line[i] = line[i] == '\n' ? ' ' : '?';
    line[used++] = '\n';
    if (fwrite(line, 1, used, out) != used || fflush(out) != 0 || ferror(out))
        return -1;
    return formatted < 0 ? -1 : 0;
}

/* Exits immediately: the kernel reclaims the fd and GPU context, and no
 * driver exit handler can block or obscure the failure. */
__attribute__((noreturn, format(printf, 1, 2)))
static void fail(const char *fmt, ...)
{
    va_list ap;

    fflush(stdout);
    va_start(ap, fmt);
    (void)emit(stderr, "RBT-MESA FAIL ", fmt, ap);
    va_end(ap);
    _exit(1);
}

__attribute__((format(printf, 1, 2)))
static void say(const char *fmt, ...)
{
    va_list ap;
    int status;

    va_start(ap, fmt);
    status = emit(stdout, "RBT-MESA ", fmt, ap);
    va_end(ap);
    if (status != 0)
        fail("stdout write failed");
}

__attribute__((format(printf, 1, 2)))
static void say_mismatch(const char *fmt, ...)
{
    va_list ap;

    va_start(ap, fmt);
    (void)emit(stderr, "RBT-MESA mismatch ", fmt, ap);
    va_end(ap);
}

__attribute__((noreturn))
static void fail_egl(const char *what)
{
    fail("%s: EGL error 0x%04x", what, (unsigned)eglGetError());
}

static void check_gl(const char *what)
{
    GLenum err = glGetError();

    if (err != GL_NO_ERROR)
        fail("%s: GL error 0x%04x", what, err);
}

static int has_extension(const char *list, const char *name)
{
    size_t len = strlen(name);

    while (list && *list) {
        size_t n = strcspn(list, " ");
        if (n == len && memcmp(list, name, len) == 0)
            return 1;
        list += n;
        list += strspn(list, " ");
    }
    return 0;
}

static void check_identity(void)
{
    uid_t real, effective, saved;

    if (getresuid(&real, &effective, &saved) != 0)
        fail("getresuid: %s", strerror(errno));
    if (real != PROBE_UID || effective != PROBE_UID || saved != PROBE_UID)
        fail("uid is %u/%u/%u, want %d", (unsigned)real, (unsigned)effective,
             (unsigned)saved, PROBE_UID);
}

static void setup_environment(void)
{
    /* Drop any inherited driver, version or software-rendering override. */
    if (clearenv() != 0 ||
        setenv("MESA_SHADER_CACHE_DISABLE", "true", 1) != 0 ||
        setenv("__EGL_VENDOR_LIBRARY_FILENAMES", "/lib/mesa.json", 1) != 0)
        fail("environment setup failed");
}

static void check_node(const struct stat *st)
{
    if (!S_ISCHR(st->st_mode) || major(st->st_rdev) != DRM_CHAR_MAJOR ||
        minor(st->st_rdev) != RENDER_MINOR)
        fail("%s is not DRM char device %d:%d (mode 0%o, rdev %u:%u)", NODE,
             DRM_CHAR_MAJOR, RENDER_MINOR, (unsigned)st->st_mode,
             major(st->st_rdev), minor(st->st_rdev));
}

static int open_virtio_gpu(void)
{
    struct stat st;
    int features = 0;
    struct drm_virtgpu_getparam gp = {
        .param = VIRTGPU_PARAM_3D_FEATURES,
        .value = (uint64_t)(uintptr_t)&features,
    };

    /* Check the node before opening it, then the object actually opened. */
    if (lstat(NODE, &st) != 0)
        fail("lstat %s: %s", NODE, strerror(errno));
    check_node(&st);

    int fd = open(NODE, O_RDWR | O_CLOEXEC | O_NOFOLLOW);
    if (fd < 0)
        fail("open %s: %s", NODE, strerror(errno));
    if (fstat(fd, &st) != 0)
        fail("fstat %s: %s", NODE, strerror(errno));
    check_node(&st);

    drmVersionPtr v = drmGetVersion(fd);
    if (!v)
        fail("drmGetVersion failed");
    if (!v->name || strcmp(v->name, "virtio_gpu") != 0)
        fail("DRM driver is '%s', want virtio_gpu", v->name ? v->name : "");
    say("DRM driver=%s version=%d.%d.%d", v->name, v->version_major,
        v->version_minor, v->version_patchlevel);
    drmFreeVersion(v);

    if (drmIoctl(fd, DRM_IOCTL_VIRTGPU_GETPARAM, &gp) != 0)
        fail("VIRTGPU_GETPARAM 3D_FEATURES: %s", strerror(errno));
    if (features != 1)
        fail("VIRTGPU_PARAM_3D_FEATURES=%d, want 1", features);
    say("DRM 3D_FEATURES=1");
    return fd;
}

/* Returns the driver's string unaltered; one that could not be reported
 * exactly on a single bounded line is rejected, not rewritten. */
static const char *get_gl_string(GLenum name, const char *label)
{
    const char *s = (const char *)glGetString(name);

    check_gl(label);
    if (!s)
        fail("missing %s", label);
    if (strnlen(s, GL_STRING_SIZE) == GL_STRING_SIZE)
        fail("%s is %d bytes or longer", label, GL_STRING_SIZE);
    for (const char *p = s; *p; p++)
        if (*p < 0x20 || *p > 0x7e)
            fail("%s is not printable ASCII: %s", label, s);
    return s;
}

static void check_strings(void)
{
    static const char *const software[] = {
        "llvmpipe", "softpipe", "swrast", "lavapipe", "swiftshader",
        "openswr", "swr", "software",
    };
    const char *r = get_gl_string(GL_RENDERER, "GL_RENDERER");
    say("GL_RENDERER=%s", r);
    const char *v = get_gl_string(GL_VERSION, "GL_VERSION");
    say("GL_VERSION=%s", v);

    /* Accept only "virgl" or "virgl (...)". */
    if (strcmp(r, "virgl") != 0 &&
        (strncmp(r, "virgl (", 7) != 0 || r[strlen(r) - 1] != ')'))
        fail("renderer is not virgl: %s", r);
    for (size_t i = 0; i < sizeof(software) / sizeof(software[0]); i++)
        if (strcasestr(r, software[i]))
            fail("software renderer '%s' in: %s", software[i], r);
    if (strncmp(v, "OpenGL ES ", 10) != 0)
        fail("GL_VERSION is not OpenGL ES: %s", v);
}

static GLuint compile_shader(GLenum type, const char *name, const char *src)
{
    GLint ok = 0;
    GLuint shader = glCreateShader(type);

    if (!shader) {
        check_gl(name);
        fail("glCreateShader(%s) returned 0", name);
    }
    glShaderSource(shader, 1, &src, NULL);
    glCompileShader(shader);
    glGetShaderiv(shader, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        GLchar log[1024] = "";
        glGetShaderInfoLog(shader, sizeof(log), NULL, log);
        fail("%s shader compile: %s", name, log);
    }
    check_gl(name);
    return shader;
}

static GLuint build_program(void)
{
    GLint ok = 0;
    GLuint vs = compile_shader(GL_VERTEX_SHADER, "vertex",
        "attribute vec4 p; void main(){gl_Position=p;}");
    GLuint fs = compile_shader(GL_FRAGMENT_SHADER, "fragment",
        "precision highp float; void main(){gl_FragColor=vec4(1.,0.,0.,1.);}");
    GLuint program = glCreateProgram();

    if (!program) {
        check_gl("glCreateProgram");
        fail("glCreateProgram returned 0");
    }
    glAttachShader(program, vs);
    glAttachShader(program, fs);
    glBindAttribLocation(program, 0, "p");
    glLinkProgram(program);
    glGetProgramiv(program, GL_LINK_STATUS, &ok);
    if (!ok) {
        GLchar log[1024] = "";
        glGetProgramInfoLog(program, sizeof(log), NULL, log);
        fail("program link: %s", log);
    }
    glDeleteShader(vs);
    glDeleteShader(fs);
    check_gl("program");
    return program;
}

static void render(unsigned char *pixels, size_t size)
{
    static const GLfloat vertices[12] = {
        -0.875f, -0.75f, 0.0f, 1.0f,
         0.625f, -0.5f,  0.0f, 1.0f,
        -0.625f,  0.75f, 0.0f, 1.0f,
    };
    GLuint tex = 0, fbo = 0, vbo = 0;

    say("STAGE shaders");
    GLuint program = build_program();

    say("STAGE framebuffer");
    glGenTextures(1, &tex);
    glBindTexture(GL_TEXTURE_2D, tex);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, W, H, 0, GL_RGBA,
                 GL_UNSIGNED_BYTE, NULL);
    check_gl("texture");
    glGenFramebuffers(1, &fbo);
    glBindFramebuffer(GL_FRAMEBUFFER, fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0,
                           GL_TEXTURE_2D, tex, 0);
    GLenum status = glCheckFramebufferStatus(GL_FRAMEBUFFER);
    check_gl("framebuffer");
    if (status != GL_FRAMEBUFFER_COMPLETE)
        fail("framebuffer incomplete: 0x%04x", status);

    say("STAGE draw");
    glViewport(0, 0, W, H);
    glDisable(GL_DITHER);
    glClearColor(0.0f, 0.0f, 1.0f, 1.0f);
    glClear(GL_COLOR_BUFFER_BIT);
    check_gl("clear");
    glGenBuffers(1, &vbo);
    glBindBuffer(GL_ARRAY_BUFFER, vbo);
    glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)sizeof(vertices), vertices,
                 GL_STATIC_DRAW);
    glVertexAttribPointer(0, 4, GL_FLOAT, GL_FALSE, 16, NULL);
    glEnableVertexAttribArray(0);
    check_gl("vertex buffer");
    glUseProgram(program);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    check_gl("draw");

    say("STAGE readback");
    /* Poison with a value that is neither expected colour. */
    memset(pixels, 0xA5, size);
    glPixelStorei(GL_PACK_ALIGNMENT, 4);
    glReadPixels(0, 0, W, H, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    check_gl("glReadPixels");

    say("STAGE gl-teardown");
    glDisableVertexAttribArray(0);
    glUseProgram(0);
    glBindBuffer(GL_ARRAY_BUFFER, 0);
    glBindFramebuffer(GL_FRAMEBUFFER, 0);
    glBindTexture(GL_TEXTURE_2D, 0);
    glDeleteBuffers(1, &vbo);
    glDeleteFramebuffers(1, &fbo);
    glDeleteTextures(1, &tex);
    glDeleteProgram(program);
    check_gl("GL teardown");
}

/* Integer edge test at the centre of pixel (x,y), in half-pixel units. */
static int inside_triangle(int x, int y)
{
    static const int c[3][2] = { {2, 3}, {26, 6}, {6, 21} }; /* CCW */
    int px = 2 * x + 1, py = 2 * y + 1, inside = 1;

    for (int i = 0; i < 3; i++) {
        int ax = 2 * c[i][0], ay = 2 * c[i][1];
        int bx = 2 * c[(i + 1) % 3][0], by = 2 * c[(i + 1) % 3][1];
        int e = (bx - ax) * (py - ay) - (by - ay) * (px - ax);
        if (e == 0)
            fail("reference tie at pixel %d,%d", x, y);
        if (e < 0)
            inside = 0;
    }
    return inside;
}

static void verify(const unsigned char *pixels)
{
    static const unsigned char red[4] = { 255, 0, 0, 255 };
    static const unsigned char blue[4] = { 0, 0, 255, 255 };
    int want_red = 0, got_red = 0, got_blue = 0, mismatches = 0;

    for (int y = 0; y < H; y++) {           /* bottom row first */
        for (int x = 0; x < W; x++) {
            const unsigned char *p = pixels + (y * W + x) * 4;
            int in = inside_triangle(x, y);
            const unsigned char *want = in ? red : blue;

            want_red += in;
            got_red += memcmp(p, red, 4) == 0;
            got_blue += memcmp(p, blue, 4) == 0;
            if (memcmp(p, want, 4) != 0 && mismatches++ < 8)
                say_mismatch("x=%d y=%d "
                        "got=%02x%02x%02x%02x want=%02x%02x%02x%02x", x, y,
                        p[0], p[1], p[2], p[3],
                        want[0], want[1], want[2], want[3]);
        }
    }
    if (want_red != WANT_RED || W * H - want_red != WANT_BLUE)
        fail("reference has red=%d blue=%d", want_red, W * H - want_red);
    if (mismatches || got_red != WANT_RED || got_blue != WANT_BLUE)
        fail("pixels red=%d blue=%d mismatches=%d", got_red, got_blue,
             mismatches);
}

static uint32_t fnv1a32(const unsigned char *bytes, size_t size)
{
    uint32_t hash = 2166136261u;

    for (size_t i = 0; i < size; i++) {
        hash ^= bytes[i];
        hash *= 16777619u;
    }
    return hash;
}

int main(void)
{
    static const EGLint config_attribs[] = {
        EGL_SURFACE_TYPE, 0,
        EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT,
        EGL_NONE
    };
    static const EGLint context_attribs[] = {
        EGL_CONTEXT_CLIENT_VERSION, 2,
        EGL_NONE
    };
    static unsigned char pixels[W * H * 4];
    EGLint egl_major = 0, egl_minor = 0, count = 0;
    EGLConfig config;

    _Static_assert(sizeof(pixels) == 3072, "readback size");
    check_identity();
    setup_environment();

    say("STAGE drm-open %s", NODE);
    int fd = open_virtio_gpu();

    say("STAGE gbm-create");
    struct gbm_device *gbm = gbm_create_device(fd);
    if (!gbm)
        fail("gbm_create_device: %s", strerror(errno));

    say("STAGE egl-initialize");
    EGLDisplay dpy = eglGetPlatformDisplay(EGL_PLATFORM_GBM_KHR, gbm, NULL);
    if (dpy == EGL_NO_DISPLAY)
        fail_egl("eglGetPlatformDisplay");
    if (!eglInitialize(dpy, &egl_major, &egl_minor))
        fail_egl("eglInitialize");
    say("EGL version=%d.%d", egl_major, egl_minor);
    if (!has_extension(eglQueryString(dpy, EGL_EXTENSIONS),
                       "EGL_KHR_surfaceless_context"))
        fail("EGL_KHR_surfaceless_context not supported");

    say("STAGE egl-context");
    if (!eglBindAPI(EGL_OPENGL_ES_API))
        fail_egl("eglBindAPI");
    if (!eglChooseConfig(dpy, config_attribs, &config, 1, &count))
        fail_egl("eglChooseConfig");
    if (count < 1)
        fail("no GLES2 EGL config");
    EGLContext ctx = eglCreateContext(dpy, config, EGL_NO_CONTEXT,
                                      context_attribs);
    if (ctx == EGL_NO_CONTEXT)
        fail_egl("eglCreateContext");
    if (!eglMakeCurrent(dpy, EGL_NO_SURFACE, EGL_NO_SURFACE, ctx))
        fail_egl("eglMakeCurrent");

    say("STAGE gl-strings");
    check_strings();
    render(pixels, sizeof(pixels));

    say("STAGE verify");
    verify(pixels);
    say("READBACK frame=1 bytes=%zu fnv1a32=%08x", sizeof(pixels),
        (unsigned)fnv1a32(pixels, sizeof(pixels)));

    say("STAGE egl-teardown");
    if (!eglMakeCurrent(dpy, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT))
        fail_egl("eglMakeCurrent(none)");
    if (!eglDestroyContext(dpy, ctx))
        fail_egl("eglDestroyContext");
    if (!eglTerminate(dpy))
        fail_egl("eglTerminate");
    if (!eglReleaseThread())
        fail("eglReleaseThread failed");
    gbm_device_destroy(gbm);
    if (close(fd) != 0)
        fail("close %s: %s", NODE, strerror(errno));

    say("PASS %dx%d rgba8 red=%d blue=%d mismatches=0", W, H, WANT_RED,
        WANT_BLUE);
    return 0;
}
