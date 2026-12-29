/* glprobe: render a fixed set of small GLES 3.0 scenes off-screen (EGL
 * surfaceless, FBO) and dump the pixels; or compare two dumps.
 *
 *   glprobe render OUT [SCENE...]   OUT = raw dump: per scene "name\0" + W*H*4 RGBA
 *   glprobe cmp REF TEST            per scene: max channel diff, pixels over tolerance
 *   glprobe list
 *
 * Used by models/gpu/multi/mesa: the same binary and the same Mesa build render
 * every scene on the emulated GPU (iris) and on llvmpipe (the reference).
 * Prints "[mesa] RESULT <scene> PASS|FAIL ..." lines in cmp mode.
 */
#define _GNU_SOURCE
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>

#define W 128
#define H 128

static void die(const char *m) { fprintf(stderr, "glprobe: %s\n", m); exit(2); }

/* Minimal GLES 3.0 subset: no GLES headers/libGLESv2 needed; entry points
 * come from eglGetProcAddress (EGL 1.5 / Mesa: core functions too). */
typedef unsigned int GLenum, GLuint; typedef int GLint; typedef unsigned char GLboolean;
#define GL_ALWAYS 0x207
#define GL_BACK 0x405
#define GL_BLEND 0xbe2
#define GL_CCW 0x901
#define GL_CLAMP_TO_EDGE 0x812f
#define GL_COLOR_ATTACHMENT0 0x8ce0
#define GL_COLOR_BUFFER_BIT 0x4000
#define GL_COMPILE_STATUS 0x8b81
#define GL_CULL_FACE 0xb44
#define GL_DEPTH24_STENCIL8 0x88f0
#define GL_DEPTH_BUFFER_BIT 0x100
#define GL_DEPTH_STENCIL_ATTACHMENT 0x821a
#define GL_DEPTH_TEST 0xb71
#define GL_ELEMENT_ARRAY_BUFFER 0x8893
#define GL_EQUAL 0x202
#define GL_FALSE 0x0
#define GL_FLOAT 0x1406
#define GL_FRAGMENT_SHADER 0x8b30
#define GL_FRAMEBUFFER 0x8d40
#define GL_FRAMEBUFFER_COMPLETE 0x8cd5
#define GL_FUNC_ADD 0x8006
#define GL_KEEP 0x1e00
#define GL_LESS 0x201
#define GL_LINEAR 0x2601
#define GL_LINEAR_MIPMAP_LINEAR 0x2703
#define GL_LINK_STATUS 0x8b82
#define GL_NEAREST 0x2600
#define GL_NOTEQUAL 0x205
#define GL_ONE 0x1
#define GL_ONE_MINUS_SRC_ALPHA 0x303
#define GL_RENDERBUFFER 0x8d41
#define GL_RENDERER 0x1f01
#define GL_REPLACE 0x1e01
#define GL_RGBA 0x1908
#define GL_RGBA8 0x8058
#define GL_SCISSOR_TEST 0xc11
#define GL_SRC_ALPHA 0x302
#define GL_STATIC_DRAW 0x88e4
#define GL_STENCIL_BUFFER_BIT 0x400
#define GL_STENCIL_TEST 0xb90
#define GL_TEXTURE0 0x84c0
#define GL_TEXTURE_2D 0xde1
#define GL_TEXTURE_MAG_FILTER 0x2800
#define GL_TEXTURE_MIN_FILTER 0x2801
#define GL_TEXTURE_WRAP_S 0x2802
#define GL_TEXTURE_WRAP_T 0x2803
#define GL_TRIANGLES 0x4
#define GL_TRIANGLE_FAN 0x6
#define GL_TRIANGLE_STRIP 0x5
#define GL_TRUE 0x1
#define GL_UNSIGNED_BYTE 0x1401
#define GL_UNSIGNED_SHORT 0x1403
#define GL_VERSION 0x1f02
#define GL_VERTEX_SHADER 0x8b31
#define GL_ZERO 0x0
static void (*p_glActiveTexture)(GLenum);
#define glActiveTexture p_glActiveTexture
static void (*p_glAttachShader)(GLuint, GLuint);
#define glAttachShader p_glAttachShader
static void (*p_glBindAttribLocation)(GLuint, GLuint, const char *);
#define glBindAttribLocation p_glBindAttribLocation
static void (*p_glBindBuffer)(GLenum, GLuint);
#define glBindBuffer p_glBindBuffer
static void (*p_glBindFramebuffer)(GLenum, GLuint);
#define glBindFramebuffer p_glBindFramebuffer
static void (*p_glBindRenderbuffer)(GLenum, GLuint);
#define glBindRenderbuffer p_glBindRenderbuffer
static void (*p_glBindTexture)(GLenum, GLuint);
#define glBindTexture p_glBindTexture
static void (*p_glBlendEquation)(GLenum);
#define glBlendEquation p_glBlendEquation
static void (*p_glBlendFunc)(GLenum, GLenum);
#define glBlendFunc p_glBlendFunc
static void (*p_glBlendFuncSeparate)(GLenum, GLenum, GLenum, GLenum);
#define glBlendFuncSeparate p_glBlendFuncSeparate
static void (*p_glBufferData)(GLenum, ptrdiff_t, const void *, GLenum);
#define glBufferData p_glBufferData
static GLenum (*p_glCheckFramebufferStatus)(GLenum);
#define glCheckFramebufferStatus p_glCheckFramebufferStatus
static void (*p_glClear)(GLuint);
#define glClear p_glClear
static void (*p_glClearColor)(float, float, float, float);
#define glClearColor p_glClearColor
static void (*p_glClearDepthf)(float);
#define glClearDepthf p_glClearDepthf
static void (*p_glClearStencil)(GLint);
#define glClearStencil p_glClearStencil
static void (*p_glColorMask)(GLboolean, GLboolean, GLboolean, GLboolean);
#define glColorMask p_glColorMask
static void (*p_glCompileShader)(GLuint);
#define glCompileShader p_glCompileShader
static GLuint (*p_glCreateProgram)(void);
#define glCreateProgram p_glCreateProgram
static GLuint (*p_glCreateShader)(GLenum);
#define glCreateShader p_glCreateShader
static void (*p_glCullFace)(GLenum);
#define glCullFace p_glCullFace
static void (*p_glDeleteBuffers)(GLint, const GLuint *);
#define glDeleteBuffers p_glDeleteBuffers
static void (*p_glDeleteFramebuffers)(GLint, const GLuint *);
#define glDeleteFramebuffers p_glDeleteFramebuffers
static void (*p_glDeleteRenderbuffers)(GLint, const GLuint *);
#define glDeleteRenderbuffers p_glDeleteRenderbuffers
static void (*p_glDeleteTextures)(GLint, const GLuint *);
#define glDeleteTextures p_glDeleteTextures
static void (*p_glDepthFunc)(GLenum);
#define glDepthFunc p_glDepthFunc
static void (*p_glDisable)(GLenum);
#define glDisable p_glDisable
static void (*p_glDrawArrays)(GLenum, GLint, GLint);
#define glDrawArrays p_glDrawArrays
static void (*p_glDrawElements)(GLenum, GLint, GLenum, const void *);
#define glDrawElements p_glDrawElements
static void (*p_glEnable)(GLenum);
#define glEnable p_glEnable
static void (*p_glEnableVertexAttribArray)(GLuint);
#define glEnableVertexAttribArray p_glEnableVertexAttribArray
static void (*p_glFramebufferRenderbuffer)(GLenum, GLenum, GLenum, GLuint);
#define glFramebufferRenderbuffer p_glFramebufferRenderbuffer
static void (*p_glFramebufferTexture2D)(GLenum, GLenum, GLenum, GLuint, GLint);
#define glFramebufferTexture2D p_glFramebufferTexture2D
static void (*p_glFrontFace)(GLenum);
#define glFrontFace p_glFrontFace
static void (*p_glGenBuffers)(GLint, GLuint *);
#define glGenBuffers p_glGenBuffers
static void (*p_glGenFramebuffers)(GLint, GLuint *);
#define glGenFramebuffers p_glGenFramebuffers
static void (*p_glGenRenderbuffers)(GLint, GLuint *);
#define glGenRenderbuffers p_glGenRenderbuffers
static void (*p_glGenTextures)(GLint, GLuint *);
#define glGenTextures p_glGenTextures
static void (*p_glGenerateMipmap)(GLenum);
#define glGenerateMipmap p_glGenerateMipmap
static GLenum (*p_glGetError)(void);
#define glGetError p_glGetError
static void (*p_glGetProgramiv)(GLuint, GLenum, GLint *);
#define glGetProgramiv p_glGetProgramiv
static void (*p_glGetShaderInfoLog)(GLuint, GLint, GLint *, char *);
#define glGetShaderInfoLog p_glGetShaderInfoLog
static void (*p_glGetShaderiv)(GLuint, GLenum, GLint *);
#define glGetShaderiv p_glGetShaderiv
static const unsigned char * (*p_glGetString)(GLenum);
#define glGetString p_glGetString
static GLint (*p_glGetUniformLocation)(GLuint, const char *);
#define glGetUniformLocation p_glGetUniformLocation
static void (*p_glLinkProgram)(GLuint);
#define glLinkProgram p_glLinkProgram
static void (*p_glReadPixels)(GLint, GLint, GLint, GLint, GLenum, GLenum, void *);
#define glReadPixels p_glReadPixels
static void (*p_glRenderbufferStorage)(GLenum, GLenum, GLint, GLint);
#define glRenderbufferStorage p_glRenderbufferStorage
static void (*p_glScissor)(GLint, GLint, GLint, GLint);
#define glScissor p_glScissor
static void (*p_glShaderSource)(GLuint, GLint, const char *const *, const GLint *);
#define glShaderSource p_glShaderSource
static void (*p_glStencilFunc)(GLenum, GLint, GLuint);
#define glStencilFunc p_glStencilFunc
static void (*p_glStencilOp)(GLenum, GLenum, GLenum);
#define glStencilOp p_glStencilOp
static void (*p_glTexImage2D)(GLenum, GLint, GLint, GLint, GLint, GLint, GLenum, GLenum, const void *);
#define glTexImage2D p_glTexImage2D
static void (*p_glTexParameteri)(GLenum, GLenum, GLint);
#define glTexParameteri p_glTexParameteri
static void (*p_glUniform1f)(GLint, float);
#define glUniform1f p_glUniform1f
static void (*p_glUniform4f)(GLint, float, float, float, float);
#define glUniform4f p_glUniform4f
static void (*p_glUseProgram)(GLuint);
#define glUseProgram p_glUseProgram
static void (*p_glVertexAttribPointer)(GLuint, GLint, GLenum, GLboolean, GLint, const void *);
#define glVertexAttribPointer p_glVertexAttribPointer
static void (*p_glViewport)(GLint, GLint, GLint, GLint);
#define glViewport p_glViewport
static void gl_load(void) {
    if (!(*(void **)&p_glActiveTexture = (void *)eglGetProcAddress("glActiveTexture"))) die("missing glActiveTexture");
    if (!(*(void **)&p_glAttachShader = (void *)eglGetProcAddress("glAttachShader"))) die("missing glAttachShader");
    if (!(*(void **)&p_glBindAttribLocation = (void *)eglGetProcAddress("glBindAttribLocation"))) die("missing glBindAttribLocation");
    if (!(*(void **)&p_glBindBuffer = (void *)eglGetProcAddress("glBindBuffer"))) die("missing glBindBuffer");
    if (!(*(void **)&p_glBindFramebuffer = (void *)eglGetProcAddress("glBindFramebuffer"))) die("missing glBindFramebuffer");
    if (!(*(void **)&p_glBindRenderbuffer = (void *)eglGetProcAddress("glBindRenderbuffer"))) die("missing glBindRenderbuffer");
    if (!(*(void **)&p_glBindTexture = (void *)eglGetProcAddress("glBindTexture"))) die("missing glBindTexture");
    if (!(*(void **)&p_glBlendEquation = (void *)eglGetProcAddress("glBlendEquation"))) die("missing glBlendEquation");
    if (!(*(void **)&p_glBlendFunc = (void *)eglGetProcAddress("glBlendFunc"))) die("missing glBlendFunc");
    if (!(*(void **)&p_glBlendFuncSeparate = (void *)eglGetProcAddress("glBlendFuncSeparate"))) die("missing glBlendFuncSeparate");
    if (!(*(void **)&p_glBufferData = (void *)eglGetProcAddress("glBufferData"))) die("missing glBufferData");
    if (!(*(void **)&p_glCheckFramebufferStatus = (void *)eglGetProcAddress("glCheckFramebufferStatus"))) die("missing glCheckFramebufferStatus");
    if (!(*(void **)&p_glClear = (void *)eglGetProcAddress("glClear"))) die("missing glClear");
    if (!(*(void **)&p_glClearColor = (void *)eglGetProcAddress("glClearColor"))) die("missing glClearColor");
    if (!(*(void **)&p_glClearDepthf = (void *)eglGetProcAddress("glClearDepthf"))) die("missing glClearDepthf");
    if (!(*(void **)&p_glClearStencil = (void *)eglGetProcAddress("glClearStencil"))) die("missing glClearStencil");
    if (!(*(void **)&p_glColorMask = (void *)eglGetProcAddress("glColorMask"))) die("missing glColorMask");
    if (!(*(void **)&p_glCompileShader = (void *)eglGetProcAddress("glCompileShader"))) die("missing glCompileShader");
    if (!(*(void **)&p_glCreateProgram = (void *)eglGetProcAddress("glCreateProgram"))) die("missing glCreateProgram");
    if (!(*(void **)&p_glCreateShader = (void *)eglGetProcAddress("glCreateShader"))) die("missing glCreateShader");
    if (!(*(void **)&p_glCullFace = (void *)eglGetProcAddress("glCullFace"))) die("missing glCullFace");
    if (!(*(void **)&p_glDeleteBuffers = (void *)eglGetProcAddress("glDeleteBuffers"))) die("missing glDeleteBuffers");
    if (!(*(void **)&p_glDeleteFramebuffers = (void *)eglGetProcAddress("glDeleteFramebuffers"))) die("missing glDeleteFramebuffers");
    if (!(*(void **)&p_glDeleteRenderbuffers = (void *)eglGetProcAddress("glDeleteRenderbuffers"))) die("missing glDeleteRenderbuffers");
    if (!(*(void **)&p_glDeleteTextures = (void *)eglGetProcAddress("glDeleteTextures"))) die("missing glDeleteTextures");
    if (!(*(void **)&p_glDepthFunc = (void *)eglGetProcAddress("glDepthFunc"))) die("missing glDepthFunc");
    if (!(*(void **)&p_glDisable = (void *)eglGetProcAddress("glDisable"))) die("missing glDisable");
    if (!(*(void **)&p_glDrawArrays = (void *)eglGetProcAddress("glDrawArrays"))) die("missing glDrawArrays");
    if (!(*(void **)&p_glDrawElements = (void *)eglGetProcAddress("glDrawElements"))) die("missing glDrawElements");
    if (!(*(void **)&p_glEnable = (void *)eglGetProcAddress("glEnable"))) die("missing glEnable");
    if (!(*(void **)&p_glEnableVertexAttribArray = (void *)eglGetProcAddress("glEnableVertexAttribArray"))) die("missing glEnableVertexAttribArray");
    if (!(*(void **)&p_glFramebufferRenderbuffer = (void *)eglGetProcAddress("glFramebufferRenderbuffer"))) die("missing glFramebufferRenderbuffer");
    if (!(*(void **)&p_glFramebufferTexture2D = (void *)eglGetProcAddress("glFramebufferTexture2D"))) die("missing glFramebufferTexture2D");
    if (!(*(void **)&p_glFrontFace = (void *)eglGetProcAddress("glFrontFace"))) die("missing glFrontFace");
    if (!(*(void **)&p_glGenBuffers = (void *)eglGetProcAddress("glGenBuffers"))) die("missing glGenBuffers");
    if (!(*(void **)&p_glGenFramebuffers = (void *)eglGetProcAddress("glGenFramebuffers"))) die("missing glGenFramebuffers");
    if (!(*(void **)&p_glGenRenderbuffers = (void *)eglGetProcAddress("glGenRenderbuffers"))) die("missing glGenRenderbuffers");
    if (!(*(void **)&p_glGenTextures = (void *)eglGetProcAddress("glGenTextures"))) die("missing glGenTextures");
    if (!(*(void **)&p_glGenerateMipmap = (void *)eglGetProcAddress("glGenerateMipmap"))) die("missing glGenerateMipmap");
    if (!(*(void **)&p_glGetError = (void *)eglGetProcAddress("glGetError"))) die("missing glGetError");
    if (!(*(void **)&p_glGetProgramiv = (void *)eglGetProcAddress("glGetProgramiv"))) die("missing glGetProgramiv");
    if (!(*(void **)&p_glGetShaderInfoLog = (void *)eglGetProcAddress("glGetShaderInfoLog"))) die("missing glGetShaderInfoLog");
    if (!(*(void **)&p_glGetShaderiv = (void *)eglGetProcAddress("glGetShaderiv"))) die("missing glGetShaderiv");
    if (!(*(void **)&p_glGetString = (void *)eglGetProcAddress("glGetString"))) die("missing glGetString");
    if (!(*(void **)&p_glGetUniformLocation = (void *)eglGetProcAddress("glGetUniformLocation"))) die("missing glGetUniformLocation");
    if (!(*(void **)&p_glLinkProgram = (void *)eglGetProcAddress("glLinkProgram"))) die("missing glLinkProgram");
    if (!(*(void **)&p_glReadPixels = (void *)eglGetProcAddress("glReadPixels"))) die("missing glReadPixels");
    if (!(*(void **)&p_glRenderbufferStorage = (void *)eglGetProcAddress("glRenderbufferStorage"))) die("missing glRenderbufferStorage");
    if (!(*(void **)&p_glScissor = (void *)eglGetProcAddress("glScissor"))) die("missing glScissor");
    if (!(*(void **)&p_glShaderSource = (void *)eglGetProcAddress("glShaderSource"))) die("missing glShaderSource");
    if (!(*(void **)&p_glStencilFunc = (void *)eglGetProcAddress("glStencilFunc"))) die("missing glStencilFunc");
    if (!(*(void **)&p_glStencilOp = (void *)eglGetProcAddress("glStencilOp"))) die("missing glStencilOp");
    if (!(*(void **)&p_glTexImage2D = (void *)eglGetProcAddress("glTexImage2D"))) die("missing glTexImage2D");
    if (!(*(void **)&p_glTexParameteri = (void *)eglGetProcAddress("glTexParameteri"))) die("missing glTexParameteri");
    if (!(*(void **)&p_glUniform1f = (void *)eglGetProcAddress("glUniform1f"))) die("missing glUniform1f");
    if (!(*(void **)&p_glUniform4f = (void *)eglGetProcAddress("glUniform4f"))) die("missing glUniform4f");
    if (!(*(void **)&p_glUseProgram = (void *)eglGetProcAddress("glUseProgram"))) die("missing glUseProgram");
    if (!(*(void **)&p_glVertexAttribPointer = (void *)eglGetProcAddress("glVertexAttribPointer"))) die("missing glVertexAttribPointer");
    if (!(*(void **)&p_glViewport = (void *)eglGetProcAddress("glViewport"))) die("missing glViewport");
}

static GLuint shader(GLenum type, const char *src) {
    GLuint s = glCreateShader(type);
    glShaderSource(s, 1, &src, NULL);
    glCompileShader(s);
    GLint ok; glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    if (!ok) { char log[2048]; glGetShaderInfoLog(s, sizeof log, NULL, log); fprintf(stderr, "%s\n", log); die("compile"); }
    return s;
}

static GLuint program(const char *vs, const char *fs) {
    GLuint p = glCreateProgram();
    glAttachShader(p, shader(GL_VERTEX_SHADER, vs));
    glAttachShader(p, shader(GL_FRAGMENT_SHADER, fs));
    glBindAttribLocation(p, 0, "pos");
    glBindAttribLocation(p, 1, "attr");
    glLinkProgram(p);
    GLint ok; glGetProgramiv(p, GL_LINK_STATUS, &ok);
    if (!ok) die("link");
    glUseProgram(p);
    return p;
}

static const char *VS_COLOR =
    "#version 300 es\n"
    "in vec4 pos; in vec4 attr; out vec4 v;\n"
    "void main() { gl_Position = pos; v = attr; }\n";
static const char *FS_COLOR =
    "#version 300 es\nprecision highp float;\n"
    "in vec4 v; out vec4 o;\n"
    "void main() { o = v; }\n";
static const char *VS_FLAT =
    "#version 300 es\n"
    "in vec4 pos; in vec4 attr; flat out vec4 v;\n"
    "void main() { gl_Position = pos; v = attr; }\n";
static const char *FS_FLAT =
    "#version 300 es\nprecision highp float;\n"
    "flat in vec4 v; out vec4 o;\n"
    "void main() { o = v; }\n";
static const char *FS_UNIFORM =
    "#version 300 es\nprecision highp float;\n"
    "uniform vec4 col; uniform float k; in vec4 v; out vec4 o;\n"
    "void main() { o = col * k + v * (1.0 - k); }\n";
static const char *FS_TEX =
    "#version 300 es\nprecision highp float;\n"
    "uniform sampler2D t; in vec4 v; out vec4 o;\n"
    "void main() { o = texture(t, v.xy); }\n";
static const char *FS_DISCARD =
    "#version 300 es\nprecision highp float;\n"
    "in vec4 v; out vec4 o;\n"
    "void main() { if (fract(v.x * 8.0) < 0.5) discard; o = vec4(v.x, v.y, 0.5, 1.0); }\n";

/* attribute arrays: pos (x,y,z,w) + attr (4 floats) per vertex */
static void vertices(const float *v) {
    glEnableVertexAttribArray(0);
    glEnableVertexAttribArray(1);
    glVertexAttribPointer(0, 4, GL_FLOAT, GL_FALSE, 32, v);
    glVertexAttribPointer(1, 4, GL_FLOAT, GL_FALSE, 32, v + 4);
}

static void draw(GLenum mode, const float *v, int n) {
    vertices(v);
    glDrawArrays(mode, 0, n);
}

static void quad(float x0, float y0, float x1, float y1, float z, const float c[4]) {
    float v[] = {
        x0, y0, z, 1, c[0], c[1], c[2], c[3],
        x1, y0, z, 1, c[0], c[1], c[2], c[3],
        x0, y1, z, 1, c[0], c[1], c[2], c[3],
        x1, y1, z, 1, c[0], c[1], c[2], c[3],
    };
    draw(GL_TRIANGLE_STRIP, v, 4);
}

static void tquad(float x0, float y0, float x1, float y1, float s0, float t0, float s1, float t1) {
    float v[] = {
        x0, y0, 0, 1, s0, t0, 0, 1,
        x1, y0, 0, 1, s1, t0, 0, 1,
        x0, y1, 0, 1, s0, t1, 0, 1,
        x1, y1, 0, 1, s1, t1, 0, 1,
    };
    draw(GL_TRIANGLE_STRIP, v, 4);
}

static GLuint checker_tex(int n, int mips) {
    GLuint t; glGenTextures(1, &t); glBindTexture(GL_TEXTURE_2D, t);
    unsigned char *p = malloc(n * n * 4);
    for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++) {
            int on = ((x / (n / 8)) + (y / (n / 8))) & 1;
            unsigned char *q = p + 4 * (y * n + x);
            q[0] = on ? 255 : (unsigned char)(x * 255 / (n - 1));
            q[1] = on ? 200 : 20;
            q[2] = (unsigned char)(y * 255 / (n - 1));
            q[3] = 255;
        }
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, n, n, 0, GL_RGBA, GL_UNSIGNED_BYTE, p);
    free(p);
    if (mips) glGenerateMipmap(GL_TEXTURE_2D);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    return t;
}

static void nearest_tex(GLuint tex, int w, int h, const unsigned char *px) {
    glBindTexture(GL_TEXTURE_2D, tex);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, px);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
}

/* --- scenes ------------------------------------------------------------- */

static void s_clear(void) { glClearColor(0.2f, 0.4f, 0.6f, 1.0f); glClear(GL_COLOR_BUFFER_BIT); }

static void s_triangle(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    float v[] = { -0.8f, -0.7f, 0, 1, 1, 0, 0, 1,  0.9f, -0.5f, 0, 1, 1, 0, 0, 1,  -0.1f, 0.85f, 0, 1, 1, 0, 0, 1 };
    draw(GL_TRIANGLES, v, 3);
}

/* Same coverage as the native GT probe. The first 64x48 pixels of the
 * readback, in BGRA order, are its complete linear render target. */
static void s_native_triangle(void) {
    glClearColor(0, 0, 1, 1); glClear(GL_COLOR_BUFFER_BIT);
    glViewport(0, 0, 64, 48);
    program(VS_COLOR, FS_COLOR);
    const float v[] = {
        -0.75f, -2.f/3, 0, 1, 1, 0, 0, 1,
         0.75f, -2.f/3, 0, 1, 1, 0, 0, 1,
        -0.75f,  1.f/3, 0, 1, 1, 0, 0, 1,
    };
    draw(GL_TRIANGLES, v, 3);
}

/* Draw a whole 16x12 texture with texel (0,0) at pixel (x,y). Texel centers
 * coincide with pixel centers; the scissor selects the visible part. */
static void desktop_layer(GLuint tex, int x, int y, int cx, int cy, int cw, int ch) {
    glBindTexture(GL_TEXTURE_2D, tex);
    glScissor(cx, cy, cw, ch);
    tquad(2.f * x / W - 1, 2.f * y / H - 1, 2.f * (x + 16) / W - 1, 2.f * (y + 12) / H - 1, 0, 0, 1, 1);
}

/* Same image as gttDesktop in harness/probes/gt_test.fs, in the first 13x11
 * pixels of the readback: an opaque texture translated over blue, then a
 * premultiplied half-red checkerboard. Both layers are clipped. */
static void s_native_desktop(void) {
    unsigned char px[2][12 * 16 * 4];
    for (int y = 0; y < 12; y++)
        for (int x = 0; x < 16; x++) {
            unsigned char *p = px[0] + 4 * (y * 16 + x), *q = px[1] + 4 * (y * 16 + x);
            p[0] = 0; p[1] = (unsigned char)(x + y * 16); p[2] = 255; p[3] = 255;
            q[0] = q[3] = (x + y) & 1 ? 0x80 : 0;
            q[1] = q[2] = 0;
        }
    GLuint tex[2];
    glGenTextures(2, tex);
    for (int i = 0; i < 2; i++) nearest_tex(tex[i], 16, 12, px[i]);
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    glEnable(GL_SCISSOR_TEST);
    const float blue[] = { 0, 0, 1, 1 };
    program(VS_COLOR, FS_COLOR);
    glScissor(0, 0, 13, 11);
    quad(-1, -1, 1, 1, 0, blue);
    program(VS_COLOR, FS_TEX);
    desktop_layer(tex[0], -1, -1, 1, 2, 11, 8);
    glEnable(GL_BLEND);
    glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
    desktop_layer(tex[1], 3, 1, 3, 1, 9, 8);
    glBlendFunc(GL_ONE, GL_ZERO);
    glDisable(GL_BLEND);
    glScissor(0, 0, W, H);
    glDisable(GL_SCISSOR_TEST);
    glBindTexture(GL_TEXTURE_2D, 0);
    glDeleteTextures(2, tex);
}

/* Same draw as gttIndexedDraw in harness/probes/gt_test.fs, in the first 8x8
 * pixels of the readback. The near triangle covers x+y<7 and samples red then
 * green; the far one covers the same pixels and must fail the depth test.
 * Pixels with x+y==7 lie exactly on their edge. */
static void s_native_indexed(void) {
    const unsigned char px[] = { 255, 0, 0, 128,  0, 255, 0, 128 };
    /* native z 0.25 and 0.75 in [0,1] are -0.5 and 0.5 in GL clip space */
    const float v[] = {
        1, -1, -0.5f, 1, 1, 0.5f, 0, 1,  -1, 1, -0.5f, 1, 0, 0.5f, 0, 1,  -1, -1, -0.5f, 1, 0, 0.5f, 0, 1,
        1, -1,  0.5f, 1, 1, 0.5f, 0, 1,  -1, 1,  0.5f, 1, 1, 0.5f, 0, 1,  -1, -1,  0.5f, 1, 1, 0.5f, 0, 1,
    };
    const unsigned short idx[] = { 99, 2, 0, 1, 5, 3, 4, 99 };   /* 99: guards, never drawn */
    GLuint tex, ib;
    glClearColor(0, 0, 1, 1); glClearDepthf(1);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
    glViewport(0, 0, 8, 8);
    program(VS_COLOR, FS_TEX);
    glGenTextures(1, &tex);
    nearest_tex(tex, 2, 1, px);
    glGenBuffers(1, &ib); glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, ib);
    glBufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof idx, idx, GL_STATIC_DRAW);
    glEnable(GL_DEPTH_TEST); glDepthFunc(GL_LESS);
    glEnable(GL_BLEND); glBlendEquation(GL_FUNC_ADD);
    glBlendFuncSeparate(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA, GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
    vertices(v);
    glDrawElements(GL_TRIANGLES, 6, GL_UNSIGNED_SHORT, (const void *)sizeof idx[0]);
    glBlendFunc(GL_ONE, GL_ZERO);
    glDisable(GL_BLEND);
    glDisable(GL_DEPTH_TEST);
    glViewport(0, 0, W, H);
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, 0); glDeleteBuffers(1, &ib);
    glBindTexture(GL_TEXTURE_2D, 0); glDeleteTextures(1, &tex);
}

static void s_smooth(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    float v[] = { -0.9f, -0.9f, 0, 1, 1, 0, 0, 1,  0.9f, -0.8f, 0, 1, 0, 1, 0, 1,  0.0f, 0.9f, 0, 1, 0, 0, 1, 1 };
    draw(GL_TRIANGLES, v, 3);
}

static void s_perspective(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    /* w varies: perspective-correct interpolation */
    float v[] = { -0.9f, -0.9f, 0, 1, 1, 0, 0, 1,  1.8f, -1.6f, 0, 2, 0, 1, 0, 1,  0.0f, 3.6f, 0, 4, 0, 0, 1, 1 };
    draw(GL_TRIANGLES, v, 3);
}

static void s_flat(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_FLAT, FS_FLAT);
    float v[] = { -0.9f, -0.9f, 0, 1, 1, 0, 0, 1,  0.9f, -0.9f, 0, 1, 0, 1, 0, 1,  -0.9f, 0.9f, 0, 1, 0, 0, 1, 1,
                  0.9f, 0.9f, 0, 1, 1, 1, 0, 1 };
    draw(GL_TRIANGLE_STRIP, v, 4);   /* provoking = last vertex of each triangle */
}

static void s_uniform(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    GLuint p = program(VS_COLOR, FS_UNIFORM);
    glUniform4f(glGetUniformLocation(p, "col"), 0.25f, 0.5f, 0.75f, 1.0f);
    glUniform1f(glGetUniformLocation(p, "k"), 0.6f);
    float c[4] = { 1, 0, 1, 1 };
    quad(-0.7f, -0.7f, 0.7f, 0.7f, 0, c);
}

static void s_tex_nearest(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_TEX);
    checker_tex(32, 0);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    tquad(-0.9f, -0.9f, 0.9f, 0.9f, 0, 0, 1, 1);
}

static void s_tex_linear(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_TEX);
    checker_tex(16, 0);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    tquad(-0.9f, -0.9f, 0.9f, 0.9f, 0, 0, 1, 1);
}

static void s_tex_mip(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_TEX);
    checker_tex(256, 1);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    tquad(-0.9f, -0.9f, 0.1f, 0.1f, 0, 0, 1, 1);   /* 64x64 px of a 256 texture: LOD 2 */
}

static void s_blend(void) {
    glClearColor(0.1f, 0.1f, 0.1f, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    float a[4] = { 1, 0, 0, 0.5f }, b[4] = { 0, 0, 1, 0.75f };
    quad(-0.8f, -0.8f, 0.4f, 0.4f, 0, a);
    quad(-0.4f, -0.4f, 0.8f, 0.8f, 0, b);
    glBlendEquation(GL_FUNC_ADD);
    glBlendFunc(GL_ONE, GL_ONE);
    float c[4] = { 0, 0.3f, 0, 1 };
    quad(-0.2f, -0.9f, 0.2f, 0.9f, 0, c);
    glDisable(GL_BLEND);
}

static void s_depth(void) {
    glClearColor(0, 0, 0, 1); glClearDepthf(1.0f);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    glEnable(GL_DEPTH_TEST); glDepthFunc(GL_LESS);
    float v1[] = { -0.9f, -0.9f, -0.5f, 1, 1, 0, 0, 1,  0.9f, -0.9f, 0.5f, 1, 1, 0, 0, 1,  0.0f, 0.9f, 0.5f, 1, 1, 0, 0, 1 };
    float v2[] = { -0.9f, 0.9f, 0.0f, 1, 0, 1, 0, 1,  0.9f, 0.9f, 0.0f, 1, 0, 1, 0, 1,  0.0f, -0.9f, 0.0f, 1, 0, 1, 0, 1 };
    draw(GL_TRIANGLES, v1, 3);
    draw(GL_TRIANGLES, v2, 3);
    glDisable(GL_DEPTH_TEST);
}

/* Exercise both initially cleared HiZ and explicit re-clear after writes.
 * A missing clear, stale clear value or failure to materialize a partly
 * overwritten block produces different colors in the outer bands. */
static void s_depth_reclear(void) {
    const float red[] = {1, 0, 0, 1}, green[] = {0, 1, 0, 1}, blue[] = {0, 0, 1, 1};
    glClearColor(0, 0, 0, 1); glClearDepthf(1);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    glEnable(GL_DEPTH_TEST); glDepthFunc(GL_LESS);
    quad(-1, -1, 1, 1, -0.75f, red);
    glClearDepthf(0.5f); glClear(GL_DEPTH_BUFFER_BIT);
    quad(-1, -1, 1, 1, 0.5f, blue);
    quad(-0.73f, -0.67f, 0.73f, 0.67f, -0.5f, green);
    glClearDepthf(1); glDisable(GL_DEPTH_TEST);
}

static void s_stencil(void) {
    glClearColor(0, 0, 0, 1); glClearStencil(0);
    glClear(GL_COLOR_BUFFER_BIT | GL_STENCIL_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    glEnable(GL_STENCIL_TEST);
    glStencilFunc(GL_ALWAYS, 1, 0xFF); glStencilOp(GL_KEEP, GL_KEEP, GL_REPLACE);
    glColorMask(GL_FALSE, GL_FALSE, GL_FALSE, GL_FALSE);
    float z[4] = { 0, 0, 0, 1 };
    quad(-0.5f, -0.5f, 0.5f, 0.5f, 0, z);
    glColorMask(GL_TRUE, GL_TRUE, GL_TRUE, GL_TRUE);
    glStencilFunc(GL_EQUAL, 1, 0xFF); glStencilOp(GL_KEEP, GL_KEEP, GL_KEEP);
    float c[4] = { 1, 1, 0, 1 };
    quad(-0.9f, -0.9f, 0.9f, 0.9f, 0, c);
    glStencilFunc(GL_NOTEQUAL, 1, 0xFF);
    float d[4] = { 0, 0.5f, 1, 1 };
    quad(-0.9f, -0.2f, 0.9f, 0.2f, 0, d);
    glDisable(GL_STENCIL_TEST);
}

static void s_cull(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    glEnable(GL_CULL_FACE); glCullFace(GL_BACK); glFrontFace(GL_CCW);
    float ccw[] = { -0.9f, -0.9f, 0, 1, 0, 1, 0, 1,  -0.1f, -0.9f, 0, 1, 0, 1, 0, 1,  -0.5f, 0.9f, 0, 1, 0, 1, 0, 1 };
    float cw[] = { 0.1f, -0.9f, 0, 1, 1, 0, 0, 1,  0.5f, 0.9f, 0, 1, 1, 0, 0, 1,  0.9f, -0.9f, 0, 1, 1, 0, 0, 1 };
    draw(GL_TRIANGLES, ccw, 3);   /* kept */
    draw(GL_TRIANGLES, cw, 3);    /* culled */
    glDisable(GL_CULL_FACE);
}

static void s_fan_scissor(void) {
    glClearColor(0, 0, 0.2f, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    glEnable(GL_SCISSOR_TEST); glScissor(16, 24, 80, 64);
    float v[8 * 8];
    for (int i = 0; i < 8; i++) {
        float a = i * 6.2831853f / 6.0f;
        float *p = v + 8 * i;
        if (i == 0) { p[0] = 0; p[1] = 0; } else { p[0] = 0.95f * cosf(a); p[1] = 0.95f * sinf(a); }
        p[2] = 0; p[3] = 1; p[4] = (float)(i & 1); p[5] = (float)((i >> 1) & 1); p[6] = 0.5f; p[7] = 1;
    }
    draw(GL_TRIANGLE_FAN, v, 8);
    glDisable(GL_SCISSOR_TEST);
}

static void s_discard(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_DISCARD);
    float v[] = { -0.9f, -0.9f, 0, 1, 0, 0, 0, 1,  0.9f, -0.9f, 0, 1, 1, 0, 0, 1,
                  -0.9f, 0.9f, 0, 1, 0, 1, 0, 1,  0.9f, 0.9f, 0, 1, 1, 1, 0, 1 };
    draw(GL_TRIANGLE_STRIP, v, 4);
}

static void s_clip(void) {
    glClearColor(0, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    /* triangle crossing the viewport edges and the near plane */
    float v[] = { -1.6f, -0.5f, 0.0f, 1, 1, 0, 0, 1,  1.4f, -1.3f, 0.5f, 1, 0, 1, 0, 1,  0.2f, 1.7f, -1.5f, 1, 0, 0, 1, 1 };
    draw(GL_TRIANGLES, v, 3);
}

static void s_viewport(void) {
    glClearColor(0.3f, 0, 0, 1); glClear(GL_COLOR_BUFFER_BIT);
    program(VS_COLOR, FS_COLOR);
    glViewport(20, 10, 64, 96);
    float v[] = { -1, -1, 0, 1, 1, 1, 1, 1,  1, -1, 0, 1, 0, 1, 1, 1,  0, 1, 0, 1, 1, 0, 1, 1 };
    draw(GL_TRIANGLES, v, 3);
    glViewport(0, 0, W, H);
}

struct scene { const char *name; void (*fn)(void); };
static const struct scene scenes[] = {
    { "clear", s_clear }, { "triangle", s_triangle }, { "smooth", s_smooth }, { "perspective", s_perspective },
    { "flat", s_flat }, { "uniform", s_uniform }, { "tex-nearest", s_tex_nearest }, { "tex-linear", s_tex_linear },
    { "tex-mip", s_tex_mip }, { "blend", s_blend }, { "depth", s_depth }, { "stencil", s_stencil },
    { "cull", s_cull }, { "fan-scissor", s_fan_scissor }, { "discard", s_discard }, { "clip", s_clip },
    { "viewport", s_viewport }, { "native-triangle", s_native_triangle },
    { "depth-reclear", s_depth_reclear }, { "native-desktop", s_native_desktop },
    { "native-indexed", s_native_indexed },
};
#define NSCENES ((int)(sizeof scenes / sizeof scenes[0]))

static int render(const char *out, int argc, char **argv) {
    EGLDisplay d = EGL_NO_DISPLAY;
    PFNEGLGETPLATFORMDISPLAYEXTPROC gpd = (void *)eglGetProcAddress("eglGetPlatformDisplayEXT");
    if (gpd) d = gpd(EGL_PLATFORM_SURFACELESS_MESA, EGL_DEFAULT_DISPLAY, NULL);
    if (d == EGL_NO_DISPLAY) die("no surfaceless display");
    EGLint maj, min;
    if (!eglInitialize(d, &maj, &min)) die("eglInitialize");
    eglBindAPI(EGL_OPENGL_ES_API);
    EGLint cattr[] = { EGL_RENDERABLE_TYPE, EGL_OPENGL_ES3_BIT, EGL_SURFACE_TYPE, 0, EGL_NONE };
    EGLConfig cfg; EGLint n = 0;
    if (!eglChooseConfig(d, cattr, &cfg, 1, &n) || n < 1) {
        /* configless */
        cfg = (EGLConfig)0;
    }
    EGLint ctxattr[] = { EGL_CONTEXT_MAJOR_VERSION, 3, EGL_CONTEXT_MINOR_VERSION, 0, EGL_NONE };
    EGLContext c = eglCreateContext(d, cfg, EGL_NO_CONTEXT, ctxattr);
    if (c == EGL_NO_CONTEXT) die("eglCreateContext");
    if (!eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, c)) die("eglMakeCurrent");
    gl_load();
    fprintf(stderr, "[mesa] renderer: %s | %s\n", glGetString(GL_RENDERER), glGetString(GL_VERSION));

    FILE *f = fopen(out, "wb");
    if (!f) die("open out");
    unsigned char *px = malloc(W * H * 4);
    for (int i = 0; i < NSCENES; i++) {
        int want = argc == 0;
        for (int k = 0; k < argc; k++) if (!strcmp(argv[k], scenes[i].name)) want = 1;
        if (!want) continue;
        GLuint fb, tex, ds;
        glGenFramebuffers(1, &fb); glBindFramebuffer(GL_FRAMEBUFFER, fb);
        glGenTextures(1, &tex); glBindTexture(GL_TEXTURE_2D, tex);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, W, H, 0, GL_RGBA, GL_UNSIGNED_BYTE, NULL);
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
        glGenRenderbuffers(1, &ds); glBindRenderbuffer(GL_RENDERBUFFER, ds);
        glRenderbufferStorage(GL_RENDERBUFFER, GL_DEPTH24_STENCIL8, W, H);
        glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_DEPTH_STENCIL_ATTACHMENT, GL_RENDERBUFFER, ds);
        if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) die("fbo incomplete");
        glViewport(0, 0, W, H);
        glActiveTexture(GL_TEXTURE0);
        scenes[i].fn();
        memset(px, 0xEE, W * H * 4);
        glReadPixels(0, 0, W, H, GL_RGBA, GL_UNSIGNED_BYTE, px);
        GLenum e = glGetError();
        if (e) { fprintf(stderr, "%s: GL error 0x%x\n", scenes[i].name, e); exit(2); }
        if (fputs(scenes[i].name, f) == EOF || fputc(0, f) == EOF ||
            fwrite(px, 1, W * H * 4, f) != W * H * 4 || fflush(f)) die("write scene");
        fprintf(stderr, "[mesa] rendered %s\n", scenes[i].name);
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
        glDeleteFramebuffers(1, &fb); glDeleteTextures(1, &tex); glDeleteRenderbuffers(1, &ds);
        glUseProgram(0);
    }
    fclose(f);
    free(px);
    eglMakeCurrent(d, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    eglTerminate(d);
    return 0;
}

/* load a dump: returns count, fills names / images */
static int load(const char *path, char names[][32], unsigned char **img) {
    FILE *f = fopen(path, "rb");
    if (!f) return 0;
    int n = 0;
    for (;;) {
        int k = 0, ch;
        while ((ch = fgetc(f)) != EOF && ch != 0) {
            if (n == 64 || k == 31) die("invalid scene header");
            names[n][k++] = (char)ch;
        }
        if (ch == EOF && !k && !ferror(f)) break;
        if (ch == EOF || !k) die("truncated or empty scene name");
        names[n][k] = 0;
        for (int i = 0; i < n; i++) if (!strcmp(names[i], names[n])) die("duplicate scene");
        img[n] = malloc(W * H * 4);
        if (!img[n] || fread(img[n], 1, W * H * 4, f) != W * H * 4) die("truncated image");
        n++;
    }
    fclose(f);
    return n;
}

/* Tolerance: 8-bit channels may differ by TOL (rounding / filtering
 * precision); a pixel that differs by more is an error unless it lies on a
 * primitive edge in the reference (a neighbour differs from it by more than
 * TOL there), where up to EDGE_FRAC of the edge pixels may differ (different
 * but conformant clipping / snapping).  Interior errors always fail. */
#define TOL 3
#define EDGE_FRAC 0.10

static int pixdiff(const unsigned char *a, const unsigned char *b) {
    int m = 0;
    for (int c = 0; c < 4; c++) { int d = abs(a[c] - b[c]); if (d > m) m = d; }
    return m;
}

static int cmp(const char *refp, const char *testp) {
    static char rn[64][32], tn[64][32];
    unsigned char *ri[64], *ti[64];
    int nr = load(refp, rn, ri), nt = load(testp, tn, ti), bad = 0;
    if (nr == 0) die("empty reference");
    if (nr != nt) bad++;
    for (int i = 0; i < nr; i++) {
        int j = -1;
        for (int k = 0; k < nt; k++) if (!strcmp(rn[i], tn[k])) j = k;
        if (j < 0) { printf("[mesa] RESULT %s FAIL missing\n", rn[i]); bad++; continue; }
        int maxd = 0, interior = 0, edge = 0, edges = 0, fx = -1, fy = -1;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++) {
                const unsigned char *r = ri[i] + 4 * (y * W + x), *t = ti[j] + 4 * (y * W + x);
                int isedge = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++) {
                        int xx = x + dx, yy = y + dy;
                        if (xx < 0 || yy < 0 || xx >= W || yy >= H) continue;
                        if (pixdiff(r, ri[i] + 4 * (yy * W + xx)) > TOL) isedge = 1;
                    }
                edges += isedge;
                int d = pixdiff(r, t);
                if (d > maxd) maxd = d;
                if (d > TOL) {
                    if (isedge) edge++;
                    else { if (!interior) { fx = x; fy = y; } interior++; }
                }
            }
        int ok = interior == 0 && edge <= (int)(EDGE_FRAC * edges + 0.5);
        if (!ok) bad++;
        printf("[mesa] RESULT %s %s maxdiff=%d interior=%d edge=%d/%d", rn[i], ok ? "PASS" : "FAIL", maxd, interior, edge, edges);
        if (fx >= 0) {
            const unsigned char *r = ri[i] + 4 * (fy * W + fx), *t = ti[j] + 4 * (fy * W + fx);
            printf(" first=(%d,%d) ref=%02x%02x%02x%02x got=%02x%02x%02x%02x", fx, fy, r[0], r[1], r[2], r[3], t[0], t[1], t[2], t[3]);
        }
        printf("\n");
    }
    return bad ? 1 : 0;
}

/* every EGL config of the surfaceless display, and what a deqp-style
   rgba8888d24s8 pbuffer request matches */
static int configs(void) {
    EGLDisplay d = EGL_NO_DISPLAY;
    PFNEGLGETPLATFORMDISPLAYEXTPROC gpd = (void *)eglGetProcAddress("eglGetPlatformDisplayEXT");
    if (gpd) d = gpd(EGL_PLATFORM_SURFACELESS_MESA, EGL_DEFAULT_DISPLAY, NULL);
    if (d == EGL_NO_DISPLAY) die("no surfaceless display");
    EGLint maj, min;
    if (!eglInitialize(d, &maj, &min)) die("eglInitialize");
    EGLint n = 0;
    eglGetConfigs(d, NULL, 0, &n);
    printf("configs %d\n", n);
    EGLConfig *all = calloc(n ? n : 1, sizeof *all);
    eglGetConfigs(d, all, n, &n);
    static const EGLint at[] = { EGL_RED_SIZE, EGL_GREEN_SIZE, EGL_BLUE_SIZE, EGL_ALPHA_SIZE, EGL_DEPTH_SIZE,
        EGL_STENCIL_SIZE, EGL_SAMPLES, EGL_SURFACE_TYPE, EGL_RENDERABLE_TYPE, EGL_CONFIG_CAVEAT };
    static const char *an[] = { "r", "g", "b", "a", "d", "s", "ms", "surf", "api", "caveat" };
    for (int i = 0; i < n; i++) {
        printf("cfg %d:", i);
        for (int k = 0; k < 10; k++) { EGLint v = -1; eglGetConfigAttrib(d, all[i], at[k], &v); printf(" %s=%#x", an[k], v); }
        printf("\n");
    }
    EGLint want[] = { EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RED_SIZE, 8,
        EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8, EGL_DEPTH_SIZE, 24, EGL_STENCIL_SIZE, 8,
        EGL_SAMPLES, 0, EGL_NONE };
    EGLint m = 0;
    eglChooseConfig(d, want, NULL, 0, &m);
    printf("deqp rgba8888d24s8ms0 pbuffer matches %d\n", m);
    return 0;
}

int main(int argc, char **argv) {
    if (argc >= 3 && !strcmp(argv[1], "render")) return render(argv[2], argc - 3, argv + 3);
    if (argc == 4 && !strcmp(argv[1], "cmp")) return cmp(argv[2], argv[3]);
    if (argc == 2 && !strcmp(argv[1], "configs")) return configs();
    if (argc == 2 && !strcmp(argv[1], "list")) { for (int i = 0; i < NSCENES; i++) puts(scenes[i].name); return 0; }
    fprintf(stderr, "usage: glprobe render OUT [SCENE...] | cmp REF TEST | list\n");
    return 2;
}
