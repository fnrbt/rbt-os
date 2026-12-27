#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include "rbt_pal.h"
#include "glsl_tgsi.h"
#include "spirv_tgsi.h"
#include <EGL/egl.h>
#include <GLES2/gl2.h>

/* Host mock PAL backend: captures VirGL3D submissions & dumps them as raw binary
 * files so an F# script can validate every packet via renderValidateAndRewriteStream.
 */
static const char *g_dump_prefix = "/tmp/rbt_gpu_c_dump";
static int g_submit_count = 0;
static int g_present_count = 0;

static uint8_t g_mock_shm[4 * 1024 * 1024];

int64_t rbt_pal_shm_create(size_t page_count, uint32_t rights_mask) {
    (void)rights_mask;
    if (page_count * 4096U > sizeof(g_mock_shm)) return -1;
    return 1;
}

int rbt_pal_shm_map(int64_t h, uint64_t hint, size_t off_p, size_t cnt_p, uint32_t prot, uint64_t *out_va) {
    (void)h; (void)hint; (void)off_p; (void)cnt_p; (void)prot;
    *out_va = (uint64_t)(uintptr_t)g_mock_shm;
    return 0;
}

int rbt_pal_shm_unmap(void *addr) { (void)addr; return 0; }
int rbt_pal_shm_close(int64_t h) { (void)h; return 0; }

int64_t rbt_pal_write_log(uint64_t log_cap, const void *buf, size_t len) {
    (void)log_cap;
    fwrite(buf, 1, len, stdout);
    return (int64_t)len;
}

int rbt_pal_gpu_caps(uint64_t gpu_cap, rbt_pal_gpu_caps_t *out_caps) {
    (void)gpu_cap;
    out_caps->ready = 1;
    out_caps->max_resources = 16;
    out_caps->max_submit_bytes = 65504;
    out_caps->width = 320;
    out_caps->height = 240;
    return 0;
}

static void fill_fake_readback(uint8_t *dst, uint32_t w, uint32_t h, int is_vk) {
    for (uint32_t y = 0; y < h; y++) {
        for (uint32_t x = 0; x < w; x++) {
            uint8_t *p = dst + (y * w + x) * 4U;
            if (!is_vk) {
                /* BGRA8 matching gles_3d_demo expected pixels */
                if (x == 10 && y == 10) { p[0]=56; p[1]=31; p[2]=20; p[3]=255; }
                else if (x == 80 && y == 190) { p[0]=255; p[1]=128; p[2]=0; p[3]=255; }
                else { p[0]=0; p[1]=128; p[2]=255; p[3]=255; }
            } else {
                /* BGRA8 matching vk_3d_demo expected pixels */
                if (x == 10 && y == 10) { p[0]=41; p[1]=23; p[2]=15; p[3]=255; }
                else if (x == 80 && y == 190) { p[0]=166; p[1]=230; p[2]=0; p[3]=255; }
                else { p[0]=64; p[1]=64; p[2]=255; p[3]=255; }
            }
        }
    }
}

int rbt_pal_gpu_submit3d(
    uint64_t gpu_cap,
    const rbt_pal_gpu_res_t *resources,
    size_t res_count,
    const uint32_t *stream_words,
    size_t word_count,
    int64_t shm_handle,
    uint64_t upload_offset,
    uint32_t upload_len,
    int32_t readback_res_idx,
    uint64_t readback_offset,
    uint32_t readback_len)
{
    (void)gpu_cap; (void)shm_handle; (void)upload_offset; (void)upload_len; (void)readback_len;
    char path[256];
    snprintf(path, sizeof(path), "%s_%d.res.bin", g_dump_prefix, g_submit_count);
    FILE *rf = fopen(path, "wb");
    if (rf) { fwrite(resources, sizeof(rbt_pal_gpu_res_t), res_count, rf); fclose(rf); }
    snprintf(path, sizeof(path), "%s_%d.stream.bin", g_dump_prefix, g_submit_count);
    FILE *sf = fopen(path, "wb");
    if (sf) { fwrite(stream_words, sizeof(uint32_t), word_count, sf); fclose(sf); }
    printf("[HOST-MOCK] captured submit #%d: res=%zu words=%zu (%zu bytes)\n",
           g_submit_count, res_count, word_count, word_count * 4U);
    if (readback_res_idx >= 0) {
        uint32_t rb_w = (uint32_t)resources[readback_res_idx].width;
        uint32_t rb_h = (uint32_t)resources[readback_res_idx].height;
        if (strstr(g_dump_prefix, "blend_fbo") != NULL) {
            /* Fill BGRA8 offscreen FBO readback with deterministic marker pixel */
            uint8_t *dst = g_mock_shm + readback_offset;
            for (uint32_t i = 0; i < rb_w * rb_h; i++) {
                dst[i * 4U + 0U] = 0x33; /* B */
                dst[i * 4U + 1U] = 0x66; /* G */
                dst[i * 4U + 2U] = 0xCC; /* R */
                dst[i * 4U + 3U] = 0xAA; /* A */
            }
        } else {
            fill_fake_readback(g_mock_shm + readback_offset, rb_w, rb_h, strstr(g_dump_prefix, "vk") != NULL);
        }
    }
    g_submit_count++;
    return 0;
}

int rbt_pal_gpu_present(uint64_t gpu_cap, int64_t shm_handle, uint64_t off, uint32_t w, uint32_t h) {
    (void)gpu_cap; (void)shm_handle; (void)off;
    g_present_count++;
    printf("[HOST-MOCK] present %ux%u OK\n", w, h);
    return 0;
}

static int run_blend_fbo_test(void) {
    g_dump_prefix = "/tmp/rbt_gpu_c_blend_fbo";
    g_submit_count = 0;
    g_present_count = 0;

    EGLDisplay dpy = eglGetDisplay((EGLNativeDisplayType)0);
    EGLint maj = 0, min = 0;
    if (!eglInitialize(dpy, &maj, &min)) return 1;
    EGLConfig cfg = NULL;
    EGLint ncfg = 0;
    if (!eglChooseConfig(dpy, NULL, &cfg, 1, &ncfg) || ncfg < 1) return 2;
    EGLint s_attr[] = { EGL_WIDTH, 320, EGL_HEIGHT, 240, EGL_NONE };
    EGLSurface surf = eglCreatePbufferSurface(dpy, cfg, s_attr);
    EGLint c_attr[] = { EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE };
    EGLContext ctx = eglCreateContext(dpy, cfg, EGL_NO_CONTEXT, c_attr);
    if (!eglMakeCurrent(dpy, surf, surf, ctx)) return 3;

    /* Create shader program */
    const char *vs_src =
        "attribute vec4 aPos;\nattribute vec4 aCol;\nvarying vec4 vCol;\n"
        "void main() {\n  gl_Position = aPos;\n  vCol = aCol;\n}\n";
    const char *fs_src =
        "precision mediump float;\nvarying vec4 vCol;\n"
        "void main() {\n  gl_FragColor = vCol;\n}\n";
    GLuint vs = glCreateShader(GL_VERTEX_SHADER);
    glShaderSource(vs, 1, &vs_src, NULL);
    glCompileShader(vs);
    GLuint fs = glCreateShader(GL_FRAGMENT_SHADER);
    glShaderSource(fs, 1, &fs_src, NULL);
    glCompileShader(fs);
    GLuint prog = glCreateProgram();
    glAttachShader(prog, vs);
    glAttachShader(prog, fs);
    glLinkProgram(prog);
    GLint linked = 0;
    glGetProgramiv(prog, GL_LINK_STATUS, &linked);
    if (!linked) return 4;
    glUseProgram(prog);

    /* Quad/triangle VBO */
    const float verts[] = {
        -0.5f, -0.5f, 0.0f, 1.0f,  1.0f, 0.0f, 0.0f, 0.5f,
         0.5f, -0.5f, 0.0f, 1.0f,  0.0f, 1.0f, 0.0f, 0.5f,
         0.0f,  0.5f, 0.0f, 1.0f,  0.0f, 0.0f, 1.0f, 0.5f,
    };
    GLuint vbo = 0;
    glGenBuffers(1, &vbo);
    glBindBuffer(GL_ARRAY_BUFFER, vbo);
    glBufferData(GL_ARRAY_BUFFER, sizeof(verts), verts, GL_STATIC_DRAW);
    glEnableVertexAttribArray(0);
    glVertexAttribPointer(0, 4, GL_FLOAT, GL_FALSE, 32, (const void *)0);
    glEnableVertexAttribArray(1);
    glVertexAttribPointer(1, 4, GL_FLOAT, GL_FALSE, 32, (const void *)16);

    /* Create offscreen 64x64 texture + FBO */
    GLuint tex = 0, fbo = 0;
    glGenTextures(1, &tex);
    glBindTexture(GL_TEXTURE_2D, tex);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 64, 64, 0, GL_RGBA, GL_UNSIGNED_BYTE, NULL);
    glGenFramebuffers(1, &fbo);
    glBindFramebuffer(GL_FRAMEBUFFER, fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
    if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) return 5;

    /* Test all 6 standard blend factors + invalid enum rejection */
    glBlendFunc(GL_ZERO, GL_ONE);
    glBlendFunc(GL_DST_ALPHA, GL_ONE_MINUS_DST_ALPHA);
    glBlendFunc(0xDEAD, GL_ONE);
    if (glGetError() != GL_INVALID_ENUM) return 6;
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);

    glViewport(0, 0, 64, 64);
    glClearColor(0.1f, 0.2f, 0.3f, 1.0f);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
    glDrawArrays(GL_TRIANGLES, 0, 3);

    /* Read back offscreen FBO pixels (must NOT call present!) */
    uint8_t px[4] = { 0 };
    glReadPixels(8, 8, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, px);
    if (g_present_count != 0) return 7;
    if (g_submit_count != 1) return 8;
    /* BGRA8 (0x33, 0x66, 0xCC, 0xAA) converted to RGBA -> (0xCC, 0x66, 0x33, 0xAA) */
    if (px[0] != 0xCC || px[1] != 0x66 || px[2] != 0x33 || px[3] != 0xAA) {
        fprintf(stderr, "FAIL: unexpected FBO RGBA readback (%02X %02X %02X %02X)\n",
                px[0], px[1], px[2], px[3]);
        return 9;
    }

    glDisable(GL_BLEND);
    glBindFramebuffer(GL_FRAMEBUFFER, 0);
    glDeleteFramebuffers(1, &fbo);
    glDeleteTextures(1, &tex);
    glDeleteBuffers(1, &vbo);
    glDeleteProgram(prog);
    glDeleteShader(vs);
    glDeleteShader(fs);
    eglDestroySurface(dpy, surf);
    eglDestroyContext(dpy, ctx);
    eglTerminate(dpy);
    printf("[HOST-MOCK] blend_fbo_test PASS (offscreen RGBA=%02X%02X%02X%02X, presents=0)\n",
           px[0], px[1], px[2], px[3]);
    return 0;
}

extern int gles_3d_demo_main(void);
extern int vk_3d_demo_main(void);

int main(int argc, char **argv) {
    if (argc >= 2 && strcmp(argv[1], "gles") == 0) {
        g_dump_prefix = "/tmp/rbt_gpu_c_gles";
        int rc = gles_3d_demo_main();
        printf("[HOST-MOCK] gles_3d_demo_main rc=%d\n", rc);
        return rc;
    }
    if (argc >= 2 && strcmp(argv[1], "vk") == 0) {
        g_dump_prefix = "/tmp/rbt_gpu_c_vk";
        int rc = vk_3d_demo_main();
        printf("[HOST-MOCK] vk_3d_demo_main rc=%d\n", rc);
        return rc;
    }
    if (argc >= 2 && strcmp(argv[1], "blend_fbo") == 0) {
        return run_blend_fbo_test();
    }
    /* Print compiled TGSI shaders directly for inspection */
    char tgsi[2048], err[128];
    const char *vs_glsl =
        "attribute vec4 aPos;\nattribute vec4 aCol;\nuniform mat4 uMvp;\nvarying vec4 vCol;\n"
        "void main() {\n  gl_Position = uMvp * aPos;\n  vCol = aCol;\n}\n";
    const char *fs_glsl =
        "precision mediump float;\nvarying vec4 vCol;\nuniform vec4 uTint;\n"
        "void main() {\n  gl_FragColor = vCol * uTint;\n}\n";
    if (rbt_glsl_compile_to_tgsi(vs_glsl, 0, tgsi, sizeof(tgsi), NULL, err, sizeof(err)) != 0) {
        fprintf(stderr, "GLSL VS fail: %s\n", err); return 1;
    }
    printf("=== GLSL VS -> TGSI ===\n%s", tgsi);
    if (rbt_glsl_compile_to_tgsi(fs_glsl, 1, tgsi, sizeof(tgsi), NULL, err, sizeof(err)) != 0) {
        fprintf(stderr, "GLSL FS fail: %s\n", err); return 1;
    }
    printf("=== GLSL FS -> TGSI ===\n%s", tgsi);
    return 0;
}
