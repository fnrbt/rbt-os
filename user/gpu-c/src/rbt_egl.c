#include <EGL/egl.h>
#include "rbt_virgl_proto.h"
#include "rbt_pal.h"

#define MAX_SURFACES 4
#define MAX_CONTEXTS 4

typedef struct rbt_egl_display_obj {
    int inited;
} rbt_egl_display_obj_t;

typedef struct rbt_egl_config_obj {
    int r, g, b, a, depth;
} rbt_egl_config_obj_t;

typedef struct rbt_egl_ctx_obj {
    int used;
    int version;
} rbt_egl_ctx_obj_t;

typedef struct rbt_egl_surf_obj {
    int      used;
    uint32_t width;
    uint32_t height;
    int64_t  shm_handle;
    uint8_t *shm_ptr;
    uint64_t shm_bytes;
} rbt_egl_surf_obj_t;

static EGLint                g_egl_err = EGL_SUCCESS;
static rbt_egl_display_obj_t g_egl_dpy;
static rbt_egl_config_obj_t  g_egl_cfg = { 8, 8, 8, 8, 32 };
static rbt_egl_ctx_obj_t     g_egl_ctxs[MAX_CONTEXTS];
static rbt_egl_surf_obj_t    g_egl_surfs[MAX_SURFACES];
static rbt_egl_surf_obj_t   *g_cur_surf = NULL;
static rbt_egl_ctx_obj_t    *g_cur_ctx = NULL;

EGLint eglGetError(void) {
    EGLint e = g_egl_err;
    g_egl_err = EGL_SUCCESS;
    return e;
}

EGLDisplay eglGetDisplay(EGLNativeDisplayType display_id) {
    (void)display_id;
    return (EGLDisplay)&g_egl_dpy;
}

EGLBoolean eglInitialize(EGLDisplay dpy, EGLint *major, EGLint *minor) {
    if (dpy != (EGLDisplay)&g_egl_dpy) { g_egl_err = EGL_BAD_DISPLAY; return EGL_FALSE; }
    g_egl_dpy.inited = 1;
    if (major) *major = 1;
    if (minor) *minor = 5;
    return EGL_TRUE;
}

EGLBoolean eglTerminate(EGLDisplay dpy) {
    if (dpy != (EGLDisplay)&g_egl_dpy) { g_egl_err = EGL_BAD_DISPLAY; return EGL_FALSE; }
    for (int i = 0; i < MAX_SURFACES; i++) {
        if (g_egl_surfs[i].used) {
            if (g_egl_surfs[i].shm_ptr) (void)rbt_pal_shm_unmap(g_egl_surfs[i].shm_ptr);
            if (g_egl_surfs[i].shm_handle > 0) (void)rbt_pal_shm_close(g_egl_surfs[i].shm_handle);
            g_egl_surfs[i].used = 0;
        }
    }
    g_cur_surf = NULL;
    g_cur_ctx = NULL;
    g_egl_dpy.inited = 0;
    return EGL_TRUE;
}

EGLBoolean eglBindAPI(EGLenum api) {
    if (api != EGL_OPENGL_ES_API) { g_egl_err = EGL_BAD_PARAMETER; return EGL_FALSE; }
    return EGL_TRUE;
}

EGLBoolean eglChooseConfig(EGLDisplay dpy, const EGLint *attrib_list, EGLConfig *configs, EGLint config_size, EGLint *num_config) {
    (void)attrib_list;
    if (!g_egl_dpy.inited || dpy != (EGLDisplay)&g_egl_dpy) { g_egl_err = EGL_NOT_INITIALIZED; return EGL_FALSE; }
    if (!num_config) { g_egl_err = EGL_BAD_PARAMETER; return EGL_FALSE; }
    if (configs && config_size > 0) configs[0] = (EGLConfig)&g_egl_cfg;
    *num_config = 1;
    return EGL_TRUE;
}

EGLBoolean eglGetConfigAttrib(EGLDisplay dpy, EGLConfig config, EGLint attribute, EGLint *value) {
    (void)dpy; (void)config;
    if (!value) { g_egl_err = EGL_BAD_PARAMETER; return EGL_FALSE; }
    switch (attribute) {
        case EGL_RED_SIZE: *value = g_egl_cfg.r; break;
        case EGL_GREEN_SIZE: *value = g_egl_cfg.g; break;
        case EGL_BLUE_SIZE: *value = g_egl_cfg.b; break;
        case EGL_ALPHA_SIZE: *value = g_egl_cfg.a; break;
        case EGL_DEPTH_SIZE: *value = g_egl_cfg.depth; break;
        case EGL_BUFFER_SIZE: *value = 32; break;
        case EGL_SURFACE_TYPE: *value = EGL_WINDOW_BIT | EGL_PBUFFER_BIT; break;
        case EGL_RENDERABLE_TYPE: *value = EGL_OPENGL_ES2_BIT | EGL_OPENGL_ES3_BIT; break;
        default: *value = 0; break;
    }
    return EGL_TRUE;
}

EGLContext eglCreateContext(EGLDisplay dpy, EGLConfig config, EGLContext share_context, const EGLint *attrib_list) {
    (void)config; (void)share_context;
    if (!g_egl_dpy.inited || dpy != (EGLDisplay)&g_egl_dpy) { g_egl_err = EGL_NOT_INITIALIZED; return EGL_NO_CONTEXT; }
    int ver = 2;
    if (attrib_list) {
        for (int i = 0; attrib_list[i] != EGL_NONE; i += 2) {
            if (attrib_list[i] == EGL_CONTEXT_CLIENT_VERSION) ver = attrib_list[i + 1];
        }
    }
    for (int i = 0; i < MAX_CONTEXTS; i++) {
        if (!g_egl_ctxs[i].used) {
            g_egl_ctxs[i].used = 1;
            g_egl_ctxs[i].version = ver;
            return (EGLContext)&g_egl_ctxs[i];
        }
    }
    g_egl_err = EGL_BAD_ALLOC;
    return EGL_NO_CONTEXT;
}

EGLBoolean eglDestroyContext(EGLDisplay dpy, EGLContext ctx) {
    (void)dpy;
    if (!ctx) return EGL_FALSE;
    rbt_egl_ctx_obj_t *c = (rbt_egl_ctx_obj_t *)ctx;
    if (g_cur_ctx == c) g_cur_ctx = NULL;
    c->used = 0;
    return EGL_TRUE;
}

static EGLSurface alloc_surface(uint32_t w, uint32_t h) {
    if (w == 0 || h == 0 || w > 1024 || h > 1024) { g_egl_err = EGL_BAD_ATTRIBUTE; return EGL_NO_SURFACE; }
    /* Reserve color readback + 256 KiB upload staging in one Shm/1 region */
    uint64_t total_bytes = (uint64_t)w * (uint64_t)h * 4ULL + 262144ULL;
    size_t pages = (size_t)((total_bytes + 4095ULL) / 4096ULL);
    int64_t shm_h = rbt_pal_shm_create(pages, RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE);
    if (shm_h <= 0) { g_egl_err = EGL_BAD_ALLOC; return EGL_NO_SURFACE; }
    uint64_t va = 0ULL;
    if (rbt_pal_shm_map(shm_h, 0ULL, 0U, pages, RBT_PROT_READWRITE, &va) != 0 || va == 0ULL) {
        (void)rbt_pal_shm_close(shm_h);
        g_egl_err = EGL_BAD_ALLOC;
        return EGL_NO_SURFACE;
    }
    for (int i = 0; i < MAX_SURFACES; i++) {
        if (!g_egl_surfs[i].used) {
            g_egl_surfs[i].used = 1;
            g_egl_surfs[i].width = w;
            g_egl_surfs[i].height = h;
            g_egl_surfs[i].shm_handle = shm_h;
            g_egl_surfs[i].shm_ptr = (uint8_t *)(uintptr_t)va;
            g_egl_surfs[i].shm_bytes = (uint64_t)pages * 4096ULL;
            return (EGLSurface)&g_egl_surfs[i];
        }
    }
    (void)rbt_pal_shm_unmap((void *)(uintptr_t)va);
    (void)rbt_pal_shm_close(shm_h);
    g_egl_err = EGL_BAD_ALLOC;
    return EGL_NO_SURFACE;
}

EGLSurface eglCreateWindowSurface(EGLDisplay dpy, EGLConfig config, EGLNativeWindowType win, const EGLint *attrib_list) {
    (void)config; (void)win;
    if (!g_egl_dpy.inited || dpy != (EGLDisplay)&g_egl_dpy) { g_egl_err = EGL_NOT_INITIALIZED; return EGL_NO_SURFACE; }
    uint32_t w = 320U, h = 240U;
    if (attrib_list) {
        for (int i = 0; attrib_list[i] != EGL_NONE; i += 2) {
            if (attrib_list[i] == EGL_WIDTH && attrib_list[i + 1] > 0) w = (uint32_t)attrib_list[i + 1];
            else if (attrib_list[i] == EGL_HEIGHT && attrib_list[i + 1] > 0) h = (uint32_t)attrib_list[i + 1];
        }
    }
    return alloc_surface(w, h);
}

EGLSurface eglCreatePbufferSurface(EGLDisplay dpy, EGLConfig config, const EGLint *attrib_list) {
    return eglCreateWindowSurface(dpy, config, (EGLNativeWindowType)0, attrib_list);
}

EGLBoolean eglDestroySurface(EGLDisplay dpy, EGLSurface surface) {
    (void)dpy;
    if (!surface) return EGL_FALSE;
    rbt_egl_surf_obj_t *s = (rbt_egl_surf_obj_t *)surface;
    if (g_cur_surf == s) {
        g_cur_surf = NULL;
        rbt_gles_set_surface(NULL);
    }
    if (s->shm_ptr) (void)rbt_pal_shm_unmap(s->shm_ptr);
    if (s->shm_handle > 0) (void)rbt_pal_shm_close(s->shm_handle);
    s->used = 0;
    return EGL_TRUE;
}

EGLBoolean eglMakeCurrent(EGLDisplay dpy, EGLSurface draw, EGLSurface read, EGLContext ctx) {
    (void)read;
    if (!g_egl_dpy.inited || dpy != (EGLDisplay)&g_egl_dpy) { g_egl_err = EGL_NOT_INITIALIZED; return EGL_FALSE; }
    g_cur_ctx = (rbt_egl_ctx_obj_t *)ctx;
    g_cur_surf = (rbt_egl_surf_obj_t *)draw;
    if (g_cur_surf) {
        rbt_gles_surface_desc_t d;
        d.width = g_cur_surf->width;
        d.height = g_cur_surf->height;
        d.shm_handle = g_cur_surf->shm_handle;
        d.shm_ptr = g_cur_surf->shm_ptr;
        d.shm_bytes = g_cur_surf->shm_bytes;
        rbt_gles_set_surface(&d);
    } else {
        rbt_gles_set_surface(NULL);
    }
    return EGL_TRUE;
}

EGLBoolean eglSwapBuffers(EGLDisplay dpy, EGLSurface surface) {
    (void)dpy; (void)surface;
    if (!g_cur_surf) { g_egl_err = EGL_BAD_SURFACE; return EGL_FALSE; }
    return (rbt_gles_swap_buffers() == 0) ? EGL_TRUE : EGL_FALSE;
}

EGLBoolean eglQuerySurface(EGLDisplay dpy, EGLSurface surface, EGLint attribute, EGLint *value) {
    (void)dpy;
    if (!surface || !value) { g_egl_err = EGL_BAD_PARAMETER; return EGL_FALSE; }
    rbt_egl_surf_obj_t *s = (rbt_egl_surf_obj_t *)surface;
    if (attribute == EGL_WIDTH) *value = (EGLint)s->width;
    else if (attribute == EGL_HEIGHT) *value = (EGLint)s->height;
    else *value = 0;
    return EGL_TRUE;
}
