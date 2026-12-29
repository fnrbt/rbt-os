#include <GLES2/gl2.h>
#include <GLES3/gl3.h>
#include "rbt_virgl_proto.h"
#include "glsl_tgsi.h"
#include "rbt_pal.h"

#define MAX_BUFS       32
#define MAX_BUF_BYTES  65536U
#define MAX_SHADERS    32
#define MAX_PROGS      16
#define MAX_TEXTURES   16
#define MAX_FBOS       8
#define MAX_FBO_DRAWS  8
#define MAX_ATTRIBS    8
#define MAX_UNIFORMS   16
#define MAX_DRAWS      32

typedef struct gl_buf {
    int      used;
    uint32_t size;
    uint8_t  data[MAX_BUF_BYTES];
} gl_buf_t;

typedef struct gl_shader {
    int                     used;
    GLenum                  type;
    int                     compiled;
    char                    src[4096];
    char                    tgsi[4096];
    char                    log[256];
    rbt_glsl_program_info_t info;
} gl_shader_t;

typedef struct gl_prog {
    int    used;
    GLuint vs;
    GLuint fs;
    int    linked;
    char   log[256];
    char   attrib_binds[MAX_ATTRIBS][RBT_GLSL_NAME_MAX];
    int    attrib_bound[MAX_ATTRIBS];
    float  vs_consts[64];
    float  fs_consts[64];
    uint32_t vs_const_floats;
    uint32_t fs_const_floats;
} gl_prog_t;

typedef struct gl_attrib {
    int     enabled;
    GLint   size;
    GLenum  type;
    GLsizei stride;
    size_t  offset;
    GLuint  vbo;
} gl_attrib_t;

typedef struct gl_tex {
    int      used;
    uint32_t width;
    uint32_t height;
    int      min_linear, mag_linear;
    int      clamp_s, clamp_t;
    int      bgra;
    uint8_t  pixels[64 * 64 * 4];
} gl_tex_t;

typedef struct gl_draw_rec {
    int      valid;
    int      indexed;
    GLenum   mode;
    GLint    first;
    GLsizei  count;
    GLenum   index_type;
    size_t   index_offset;
    GLuint   texture;
    GLuint   vbo;
    GLuint   ibo;
    GLuint   prog;
    int      depth_test;
    int      depth_write;
    GLenum   depth_func;
    int      cull_face;
    GLenum   cull_mode;
    GLenum   front_face;
    int      blend_en;
    GLenum   blend_src;
    GLenum   blend_dst;
    int      scissor_en;
    GLint    sx, sy;
    GLsizei  sw, sh;
    GLint    vx, vy;
    GLsizei  vw, vh;
    gl_attrib_t attribs[MAX_ATTRIBS];
    float    vs_consts[64];
    float    fs_consts[64];
    uint32_t vs_const_floats;
    uint32_t fs_const_floats;
} gl_draw_rec_t;

typedef struct gl_state {
    GLenum      err;
    rbt_gles_surface_desc_t surf;
    int         has_surf;
    GLfloat     clear_r, clear_g, clear_b, clear_a;
    GLfloat     clear_depth;
    int         cleared_color;
    int         cleared_depth;
    int         depth_test;
    int         depth_write;
    GLenum      depth_func;
    int         cull_face;
    GLenum      cull_mode;
    GLenum      front_face;
    int         scissor_en;
    GLint       sx, sy;
    GLsizei     sw, sh;
    GLint       vx, vy;
    GLsizei     vw, vh;
    GLuint      bound_vbo;
    GLuint      bound_ibo;
    GLuint      bound_tex;
    GLuint      cur_prog;
    gl_attrib_t attribs[MAX_ATTRIBS];
    gl_buf_t    bufs[MAX_BUFS];
    gl_shader_t shaders[MAX_SHADERS];
    gl_prog_t   progs[MAX_PROGS];
    gl_tex_t    textures[MAX_TEXTURES];
    gl_draw_rec_t draws[MAX_DRAWS];
    uint32_t    num_draws;
    int         frame_dirty;
    int         blend_en;
    GLenum      blend_src;
    GLenum      blend_dst;
    GLuint      bound_fbo;
    struct {
        int           used;
        GLuint        color_tex;
        GLuint        depth_tex;
        GLfloat       clear_r, clear_g, clear_b, clear_a;
        GLfloat       clear_depth;
        int           cleared_color;
        int           cleared_depth;
        int           frame_dirty;
        gl_draw_rec_t draws[MAX_FBO_DRAWS];
        uint32_t      num_draws;
    } fbos[MAX_FBOS];
    uint32_t    stream_words[RBT_VIRGL_MAX_WORDS];
    uint8_t     cached_pixels[640 * 480 * 4];
    uint32_t    cached_w, cached_h;
    uint32_t    cached_fbo;
    int         cached_valid;
} gl_state_t;

static gl_state_t g_gl;

static void gl_init_defaults(void) {
    static int inited = 0;
    if (inited) return;
    inited = 1;
    rbt_gpu_memset(&g_gl, 0, sizeof(g_gl));
    g_gl.clear_a = 1.0f;
    g_gl.clear_depth = 1.0f;
    g_gl.depth_write = 1;
    g_gl.depth_func = GL_LESS;
    g_gl.cull_mode = GL_BACK;
    g_gl.front_face = GL_CCW;
    g_gl.blend_en = 0;
    g_gl.blend_src = GL_ONE;
    g_gl.blend_dst = GL_ZERO;
}

static int gl_blend_factor_valid(GLenum factor) {
    return factor == GL_ZERO ||
           factor == GL_ONE ||
           factor == GL_SRC_ALPHA ||
           factor == GL_ONE_MINUS_SRC_ALPHA ||
           factor == GL_DST_ALPHA ||
           factor == GL_ONE_MINUS_DST_ALPHA;
}

static uint32_t gl_to_pipe_blend_factor(GLenum factor) {
    switch (factor) {
        case GL_ZERO:                return RBT_PIPE_BLENDFACTOR_ZERO;
        case GL_ONE:                 return RBT_PIPE_BLENDFACTOR_ONE;
        case GL_SRC_ALPHA:           return RBT_PIPE_BLENDFACTOR_SRC_ALPHA;
        case GL_ONE_MINUS_SRC_ALPHA: return RBT_PIPE_BLENDFACTOR_INV_SRC_ALPHA;
        case GL_DST_ALPHA:           return RBT_PIPE_BLENDFACTOR_DST_ALPHA;
        case GL_ONE_MINUS_DST_ALPHA: return RBT_PIPE_BLENDFACTOR_INV_DST_ALPHA;
        default:                     return RBT_PIPE_BLENDFACTOR_ONE;
    }
}

static uint32_t gl_to_pipe_func(GLenum func) {
    switch (func) {
        case GL_NEVER:    return 0U;
        case GL_LESS:     return 1U;
        case GL_EQUAL:    return 2U;
        case GL_LEQUAL:   return 3U;
        case GL_GREATER:  return 4U;
        case GL_NOTEQUAL: return 5U;
        case GL_GEQUAL:   return 6U;
        case GL_ALWAYS:   return 7U;
        default:          return 1U;
    }
}

static uint32_t gl_to_pipe_prim(GLenum mode) {
    switch (mode) {
        case GL_POINTS:         return RBT_PIPE_PRIM_POINTS;
        case GL_LINES:          return RBT_PIPE_PRIM_LINES;
        case GL_LINE_LOOP:      return RBT_PIPE_PRIM_LINE_LOOP;
        case GL_LINE_STRIP:     return RBT_PIPE_PRIM_LINE_STRIP;
        case GL_TRIANGLES:      return RBT_PIPE_PRIM_TRIANGLES;
        case GL_TRIANGLE_STRIP: return RBT_PIPE_PRIM_TRIANGLE_STRIP;
        case GL_TRIANGLE_FAN:   return RBT_PIPE_PRIM_TRIANGLE_FAN;
        default:                return RBT_PIPE_PRIM_TRIANGLES;
    }
}

static uint32_t gl_attrib_pipe_fmt(GLint size) {
    switch (size) {
        case 1:  return RBT_VIRGL_FMT_R32_FLOAT;
        case 2:  return RBT_VIRGL_FMT_R32G32_FLOAT;
        case 3:  return RBT_VIRGL_FMT_R32G32B32_FLOAT;
        default: return RBT_VIRGL_FMT_R32G32B32A32_FLOAT;
    }
}

void rbt_gles_set_surface(const rbt_gles_surface_desc_t *desc) {
    gl_init_defaults();
    if (!desc) {
        g_gl.has_surf = 0;
        return;
    }
    g_gl.surf = *desc;
    g_gl.has_surf = 1;
    g_gl.vw = (GLsizei)desc->width;
    g_gl.vh = (GLsizei)desc->height;
    g_gl.sw = (GLsizei)desc->width;
    g_gl.sh = (GLsizei)desc->height;
    g_gl.num_draws = 0;
    g_gl.cleared_color = 0;
    g_gl.cleared_depth = 0;
    g_gl.cached_valid = 0;
}

static int gl_submit_frame(int do_present) {
    gl_init_defaults();
    if (!g_gl.has_surf || g_gl.surf.width == 0 || g_gl.surf.height == 0) {
        g_gl.err = GL_INVALID_OPERATION;
        return -1;
    }
    GLuint fbo_id = g_gl.bound_fbo;
    if (fbo_id != 0U) do_present = 0;

    uint32_t w, h;
    uint32_t color_bind;
    gl_draw_rec_t *draw_list;
    uint32_t draw_count;
    float clear_r, clear_g, clear_b, clear_a, clear_depth;
    int cleared_color, cleared_depth;

    if (fbo_id == 0U) {
        w = g_gl.surf.width;
        h = g_gl.surf.height;
        color_bind = RBT_RENDER_BIND_RENDER_TARGET | RBT_RENDER_BIND_SCANOUT;
        draw_list = g_gl.draws;
        draw_count = g_gl.num_draws;
        clear_r = g_gl.clear_r; clear_g = g_gl.clear_g;
        clear_b = g_gl.clear_b; clear_a = g_gl.clear_a;
        clear_depth = g_gl.clear_depth;
        cleared_color = g_gl.cleared_color;
        cleared_depth = g_gl.cleared_depth;
    } else {
        if (fbo_id >= MAX_FBOS || !g_gl.fbos[fbo_id].used) {
            g_gl.err = GL_INVALID_OPERATION;
            return -1;
        }
        GLuint ctex = g_gl.fbos[fbo_id].color_tex;
        if (ctex == 0U || ctex >= MAX_TEXTURES || !g_gl.textures[ctex].used ||
            g_gl.textures[ctex].width == 0U || g_gl.textures[ctex].height == 0U) {
            g_gl.err = GL_INVALID_OPERATION;
            return -1;
        }
        w = g_gl.textures[ctex].width;
        h = g_gl.textures[ctex].height;
        color_bind = RBT_RENDER_BIND_RENDER_TARGET | RBT_RENDER_BIND_SAMPLER_VIEW;
        draw_list = g_gl.fbos[fbo_id].draws;
        draw_count = g_gl.fbos[fbo_id].num_draws;
        clear_r = g_gl.fbos[fbo_id].clear_r; clear_g = g_gl.fbos[fbo_id].clear_g;
        clear_b = g_gl.fbos[fbo_id].clear_b; clear_a = g_gl.fbos[fbo_id].clear_a;
        clear_depth = g_gl.fbos[fbo_id].clear_depth;
        cleared_color = g_gl.fbos[fbo_id].cleared_color;
        cleared_depth = g_gl.fbos[fbo_id].cleared_depth;
    }

    uint32_t color_bytes = w * h * 4U;
    if (color_bytes > sizeof(g_gl.cached_pixels) || (uint64_t)color_bytes > g_gl.surf.shm_bytes) {
        g_gl.err = GL_OUT_OF_MEMORY;
        return -1;
    }

    rbt_pal_gpu_res_t res[16];
    uint32_t nres = 0U;

    /* Resource 1 = color target (BGRA8), Resource 2 = depth target (Z32F) */
    uint32_t color_res_id = 1U;
    uint32_t depth_res_id = 2U;
    res[nres++] = (rbt_pal_gpu_res_t){
        (int32_t)color_res_id, RBT_RENDER_TARGET_TEX2D, RBT_RENDER_FMT_BGRA8_UNORM,
        (int32_t)color_bind,
        (int32_t)w, (int32_t)h, (int32_t)color_bytes, 0, 0
    };
    res[nres++] = (rbt_pal_gpu_res_t){
        (int32_t)depth_res_id, RBT_RENDER_TARGET_TEX2D, RBT_RENDER_FMT_DEPTH32F,
        RBT_RENDER_BIND_DEPTH_STENCIL,
        (int32_t)w, (int32_t)h, (int32_t)color_bytes, 0, 0
    };

    /* Map used VBOs/IBOs to logical resource IDs (3..15) */
    uint32_t buf_res_id[MAX_BUFS];
    uint32_t tex_res_id[MAX_TEXTURES] = {0};
    rbt_gpu_memset(buf_res_id, 0, sizeof(buf_res_id));
    uint32_t next_res_id = 3U;
    uint32_t upload_cur = color_bytes; /* upload staging lives after readback region in SHM */
    uint32_t upload_start = color_bytes;

    for (uint32_t d = 0; d < draw_count; d++) {
        gl_draw_rec_t *dr = &draw_list[d];
        if (dr->texture && !tex_res_id[dr->texture]) {
            const gl_tex_t *t = &g_gl.textures[dr->texture];
            uint32_t sz = t->width * t->height * 4U;
            if (nres >= 16U || (uint64_t)upload_cur + sz > g_gl.surf.shm_bytes) {
                g_gl.err = GL_OUT_OF_MEMORY;
                return -1;
            }
            uint32_t id = next_res_id++;
            tex_res_id[dr->texture] = id;
            rbt_gpu_memcpy(g_gl.surf.shm_ptr + upload_cur, t->pixels, sz);
            res[nres++] = (rbt_pal_gpu_res_t){
                (int32_t)id, RBT_RENDER_TARGET_TEX2D, t->bgra ? RBT_RENDER_FMT_BGRA8_UNORM : RBT_RENDER_FMT_RGBA8_UNORM,
                RBT_RENDER_BIND_SAMPLER_VIEW, (int32_t)t->width, (int32_t)t->height, (int32_t)sz,
                (int32_t)(upload_cur - upload_start), (int32_t)sz
            };
            upload_cur += (sz + 15U) & ~15U;
        }
        if (dr->vbo > 0 && dr->vbo < MAX_BUFS && buf_res_id[dr->vbo] == 0U && nres < 16U) {
            uint32_t sz = g_gl.bufs[dr->vbo].size;
            if (sz < 4U) sz = 4U;
            if ((uint64_t)upload_cur + sz <= g_gl.surf.shm_bytes) {
                uint32_t id = next_res_id++;
                buf_res_id[dr->vbo] = id;
                rbt_gpu_memcpy(g_gl.surf.shm_ptr + upload_cur, g_gl.bufs[dr->vbo].data, sz);
                res[nres++] = (rbt_pal_gpu_res_t){
                    (int32_t)id, RBT_RENDER_TARGET_BUFFER, RBT_RENDER_FMT_R8_UNORM,
                    RBT_RENDER_BIND_VERTEX_BUFFER,
                    (int32_t)sz, 1, (int32_t)sz, (int32_t)(upload_cur - upload_start), (int32_t)sz
                };
                upload_cur += (sz + 15U) & ~15U;
            }
        }
        if (dr->indexed && dr->ibo > 0 && dr->ibo < MAX_BUFS && buf_res_id[dr->ibo] == 0U && nres < 16U) {
            uint32_t sz = g_gl.bufs[dr->ibo].size;
            if (sz < 4U) sz = 4U;
            if ((uint64_t)upload_cur + sz <= g_gl.surf.shm_bytes) {
                uint32_t id = next_res_id++;
                buf_res_id[dr->ibo] = id;
                rbt_gpu_memcpy(g_gl.surf.shm_ptr + upload_cur, g_gl.bufs[dr->ibo].data, sz);
                res[nres++] = (rbt_pal_gpu_res_t){
                    (int32_t)id, RBT_RENDER_TARGET_BUFFER, RBT_RENDER_FMT_R8_UNORM,
                    RBT_RENDER_BIND_INDEX_BUFFER,
                    (int32_t)sz, 1, (int32_t)sz, (int32_t)(upload_cur - upload_start), (int32_t)sz
                };
                upload_cur += (sz + 15U) & ~15U;
            }
        }
    }

    rbt_vbuf_t vb = { g_gl.stream_words, RBT_VIRGL_MAX_WORDS, 0U, 0 };
    uint32_t next_obj = 1U;
    uint32_t csurf = next_obj++;
    uint32_t zsurf = next_obj++;
    rbt_vb_create_surface(&vb, csurf, color_res_id, RBT_VIRGL_FMT_B8G8R8A8_UNORM);
    rbt_vb_create_surface(&vb, zsurf, depth_res_id, RBT_VIRGL_FMT_Z32_FLOAT);
    rbt_vb_set_fb(&vb, zsurf, csurf);

    uint32_t blend_h = next_obj++;
    rbt_vb_blend_opaque(&vb, blend_h);
    int cur_blend_en = 0;
    uint32_t cur_blend_sf = RBT_PIPE_BLENDFACTOR_ONE;
    uint32_t cur_blend_df = RBT_PIPE_BLENDFACTOR_ZERO;

    /* Initial clear state */
    uint32_t clear_mask = 0U;
    if (cleared_color) clear_mask |= RBT_PIPE_CLEAR_COLOR0;
    if (cleared_depth) clear_mask |= RBT_PIPE_CLEAR_DEPTH;
    if (clear_mask == 0U) clear_mask = RBT_PIPE_CLEAR_COLOR0 | RBT_PIPE_CLEAR_DEPTH;

    uint32_t init_dsa = next_obj++;
    rbt_vb_dsa(&vb, init_dsa, 1, 1, 1U);
    uint32_t init_rast = next_obj++;
    rbt_vb_rasterizer(&vb, init_rast, 0, 0, 0);
    rbt_vb_viewport(&vb, 0.0f, 0.0f, (float)w, (float)h, 0.0f, 1.0f, 0);
    rbt_vb_scissor(&vb, 0U, 0U, w, h);
    rbt_vb_clear(&vb, clear_mask, clear_r, clear_g, clear_b, clear_a, (double)clear_depth);

    /* VBOs and IBOs are uploaded via Shm/1 + TRANSFER_TO_HOST_3D above (keeps command stream compact). */

    uint32_t prog_vs_h[MAX_PROGS];
    uint32_t prog_fs_h[MAX_PROGS];
    rbt_gpu_memset(prog_vs_h, 0, sizeof(prog_vs_h));
    rbt_gpu_memset(prog_fs_h, 0, sizeof(prog_fs_h));
    uint32_t cur_prog_bound = 0U;
    uint32_t views[MAX_TEXTURES] = {0}, states[MAX_TEXTURES] = {0};

    for (uint32_t d = 0; d < draw_count; d++) {
        gl_draw_rec_t *dr = &draw_list[d];
        if (dr->prog == 0 || dr->prog >= MAX_PROGS || !g_gl.progs[dr->prog].linked) continue;
        gl_prog_t *pr = &g_gl.progs[dr->prog];
        gl_shader_t *vs = &g_gl.shaders[pr->vs];
        gl_shader_t *fs = &g_gl.shaders[pr->fs];

        uint32_t dsf = gl_to_pipe_blend_factor(dr->blend_src);
        uint32_t ddf = gl_to_pipe_blend_factor(dr->blend_dst);
        if (dr->blend_en != cur_blend_en || (dr->blend_en && (dsf != cur_blend_sf || ddf != cur_blend_df))) {
            uint32_t bh = next_obj++;
            rbt_vb_blend(&vb, bh, dr->blend_en, dsf, ddf);
            cur_blend_en = dr->blend_en;
            cur_blend_sf = dsf;
            cur_blend_df = ddf;
        }

        uint32_t dsa_h = next_obj++;
        rbt_vb_dsa(&vb, dsa_h, dr->depth_test, dr->depth_write, gl_to_pipe_func(dr->depth_func));
        int cm = 0;
        if (dr->cull_face) cm = dr->cull_mode == GL_FRONT_AND_BACK ? 3 : dr->cull_mode == GL_FRONT ? 1 : 2;
        uint32_t rast_h = next_obj++;
        /* Under positive viewport Y-scale (top-down scanout), NDC CCW maps to screen CW. */
        rbt_vb_rasterizer(&vb, rast_h, cm, dr->front_face == GL_CW, 0);

        rbt_vb_viewport(&vb, (float)dr->vx, (float)dr->vy, (float)dr->vw, (float)dr->vh, 0.0f, 1.0f, 0);
        if (dr->scissor_en) {
            uint32_t mx = (dr->sx > 0) ? (uint32_t)dr->sx : 0U;
            uint32_t my = (dr->sy > 0) ? (uint32_t)dr->sy : 0U;
            uint32_t xx = (dr->sx + dr->sw > 0) ? (uint32_t)(dr->sx + dr->sw) : 0U;
            uint32_t xy = (dr->sy + dr->sh > 0) ? (uint32_t)(dr->sy + dr->sh) : 0U;
            rbt_vb_scissor(&vb, mx, my, xx, xy);
        } else {
            rbt_vb_scissor(&vb, 0U, 0U, w, h);
        }

        if (cur_prog_bound != dr->prog) {
            if (prog_vs_h[dr->prog] == 0U) {
                prog_vs_h[dr->prog] = next_obj++;
                prog_fs_h[dr->prog] = next_obj++;
                rbt_vb_shader_tgsi(&vb, prog_vs_h[dr->prog], 0U, vs->tgsi);
                rbt_vb_shader_tgsi(&vb, prog_fs_h[dr->prog], 1U, fs->tgsi);
            } else {
                rbt_vb_bind_shader(&vb, prog_vs_h[dr->prog], 0U);
                rbt_vb_bind_shader(&vb, prog_fs_h[dr->prog], 1U);
            }
            cur_prog_bound = dr->prog;
        }

        if (dr->texture) {
            GLuint id = dr->texture;
            if (!views[id]) {
                const gl_tex_t *t = &g_gl.textures[id];
                views[id] = next_obj++;
                states[id] = next_obj++;
                rbt_vb_sampler_view_2d(&vb, views[id], tex_res_id[id],
                                       t->bgra ? RBT_VIRGL_FMT_B8G8R8A8_UNORM : RBT_VIRGL_FMT_R8G8B8A8_UNORM);
                rbt_vb_sampler_state(&vb, states[id], t->min_linear, t->mag_linear, t->clamp_s, t->clamp_t);
            }
            for (uint32_t stage = 0; stage < 2; ++stage) {
                uint32_t n = (stage ? fs : vs)->info.num_samplers;
                for (uint32_t slot = 0; slot < n; ++slot) {
                    rbt_vb_set_sampler_views(&vb, stage, slot, 1U, &views[id]);
                    rbt_vb_bind_sampler_states(&vb, stage, slot, 1U, &states[id]);
                }
            }
        }

        /* Vertex elements */
        uint32_t nattr = 0U;
        uint32_t stride = 32U;
        uint32_t vbo_res = buf_res_id[dr->vbo];
        for (uint32_t a = 0; a < MAX_ATTRIBS; a++) {
            if (dr->attribs[a].enabled) {
                nattr++;
                if (dr->attribs[a].stride > 0) stride = (uint32_t)dr->attribs[a].stride;
            }
        }
        if (nattr > 0U && vbo_res != 0U) {
            uint32_t ve_h = next_obj++;
            rbt_vb_create_obj(&vb, RBT_VIRGL_OBJ_VERTEX_ELEMENTS, 1U + nattr * 4U);
            rbt_vb_emit(&vb, ve_h);
            for (uint32_t a = 0; a < MAX_ATTRIBS; a++) {
                if (dr->attribs[a].enabled) {
                    rbt_vb_emit(&vb, (uint32_t)dr->attribs[a].offset);
                    rbt_vb_emit(&vb, 0U);
                    rbt_vb_emit(&vb, 0U);
                    rbt_vb_emit(&vb, gl_attrib_pipe_fmt(dr->attribs[a].size));
                }
            }
            rbt_vb_bind_obj(&vb, RBT_VIRGL_OBJ_VERTEX_ELEMENTS, ve_h);
            rbt_vb_pkt(&vb, RBT_VIRGL_CCMD_SET_VERTEX_BUFFERS, 0U, 3U);
            rbt_vb_emit(&vb, stride);
            rbt_vb_emit(&vb, 0U);
            rbt_vb_emit(&vb, vbo_res);
        }

        if (dr->vs_const_floats > 0U) rbt_vb_constbuf(&vb, 0U, dr->vs_consts, dr->vs_const_floats);
        if (dr->fs_const_floats > 0U) rbt_vb_constbuf(&vb, 1U, dr->fs_consts, dr->fs_const_floats);

        if (dr->indexed) {
            uint32_t isz = dr->index_type == GL_UNSIGNED_INT ? 4U : dr->index_type == GL_UNSIGNED_SHORT ? 2U : 1U;
            if (dr->ibo >= MAX_BUFS || rbt_vb_index_buffer(&vb, buf_res_id[dr->ibo], g_gl.bufs[dr->ibo].size,
                                                            isz, dr->index_offset, 0U, dr->count) != 0) {
                g_gl.err = GL_INVALID_OPERATION;
                return -1;
            }
        }
        rbt_vb_draw_vbo(&vb, dr->first, dr->count, gl_to_pipe_prim(dr->mode), dr->indexed, 1U, 0, 0U);
    }

    if (vb.overflow) {
        g_gl.err = GL_OUT_OF_MEMORY;
        return -1;
    }

    int rc = rbt_pal_gpu_submit3d(
        RBT_PAL_GPU_CAP_DEFAULT,
        res, nres,
        g_gl.stream_words, vb.len,
        g_gl.surf.shm_handle,
        (uint64_t)upload_start, upload_cur - upload_start,
        0, 0ULL, color_bytes);
    if (rc != 0) {
        g_gl.err = GL_INVALID_OPERATION;
        return -1;
    }
    rbt_gpu_memcpy(g_gl.cached_pixels, g_gl.surf.shm_ptr, color_bytes);
    g_gl.cached_w = w;
    g_gl.cached_h = h;
    g_gl.cached_fbo = fbo_id;
    g_gl.cached_valid = 1;
    if (fbo_id == 0U) {
        g_gl.frame_dirty = 0;
    } else {
        g_gl.fbos[fbo_id].frame_dirty = 0;
        GLuint ctex = g_gl.fbos[fbo_id].color_tex;
        if (ctex > 0U && ctex < MAX_TEXTURES && color_bytes <= sizeof(g_gl.textures[ctex].pixels)) {
            rbt_gpu_memcpy(g_gl.textures[ctex].pixels, g_gl.surf.shm_ptr, color_bytes);
            g_gl.textures[ctex].bgra = 1;
        }
    }

    if (do_present) {
        (void)rbt_pal_gpu_present(RBT_PAL_GPU_CAP_DEFAULT, g_gl.surf.shm_handle, 0ULL, w, h);
    }
    return 0;
}

int rbt_gles_swap_buffers(void) {
    return gl_submit_frame(1);
}

GLenum glGetError(void) {
    gl_init_defaults();
    GLenum e = g_gl.err;
    g_gl.err = GL_NO_ERROR;
    return e;
}

void glViewport(GLint x, GLint y, GLsizei width, GLsizei height) {
    gl_init_defaults();
    g_gl.vx = x; g_gl.vy = y; g_gl.vw = width; g_gl.vh = height;
}

void glScissor(GLint x, GLint y, GLsizei width, GLsizei height) {
    gl_init_defaults();
    g_gl.sx = x; g_gl.sy = y; g_gl.sw = width; g_gl.sh = height;
}

void glClearColor(GLfloat r, GLfloat g, GLfloat b, GLfloat a) {
    gl_init_defaults();
    g_gl.clear_r = r; g_gl.clear_g = g; g_gl.clear_b = b; g_gl.clear_a = a;
}

void glClearDepthf(GLfloat d) {
    gl_init_defaults();
    g_gl.clear_depth = d;
}

void glClear(GLbitfield mask) {
    gl_init_defaults();
    if (g_gl.bound_fbo == 0U) {
        if (mask & GL_COLOR_BUFFER_BIT) { g_gl.cleared_color = 1; g_gl.num_draws = 0; }
        if (mask & GL_DEPTH_BUFFER_BIT) g_gl.cleared_depth = 1;
        g_gl.frame_dirty = 1;
    } else if (g_gl.bound_fbo < MAX_FBOS && g_gl.fbos[g_gl.bound_fbo].used) {
        if (mask & GL_COLOR_BUFFER_BIT) {
            g_gl.fbos[g_gl.bound_fbo].clear_r = g_gl.clear_r;
            g_gl.fbos[g_gl.bound_fbo].clear_g = g_gl.clear_g;
            g_gl.fbos[g_gl.bound_fbo].clear_b = g_gl.clear_b;
            g_gl.fbos[g_gl.bound_fbo].clear_a = g_gl.clear_a;
            g_gl.fbos[g_gl.bound_fbo].cleared_color = 1;
            g_gl.fbos[g_gl.bound_fbo].num_draws = 0;
        }
        if (mask & GL_DEPTH_BUFFER_BIT) {
            g_gl.fbos[g_gl.bound_fbo].clear_depth = g_gl.clear_depth;
            g_gl.fbos[g_gl.bound_fbo].cleared_depth = 1;
        }
        g_gl.fbos[g_gl.bound_fbo].frame_dirty = 1;
    } else {
        g_gl.err = GL_INVALID_OPERATION;
    }
}

void glEnable(GLenum cap) {
    gl_init_defaults();
    if (cap == GL_DEPTH_TEST) g_gl.depth_test = 1;
    else if (cap == GL_CULL_FACE) g_gl.cull_face = 1;
    else if (cap == GL_SCISSOR_TEST) g_gl.scissor_en = 1;
    else if (cap == GL_BLEND) g_gl.blend_en = 1;
}

void glDisable(GLenum cap) {
    gl_init_defaults();
    if (cap == GL_DEPTH_TEST) g_gl.depth_test = 0;
    else if (cap == GL_CULL_FACE) g_gl.cull_face = 0;
    else if (cap == GL_SCISSOR_TEST) g_gl.scissor_en = 0;
    else if (cap == GL_BLEND) g_gl.blend_en = 0;
}

void glDepthFunc(GLenum func) { gl_init_defaults(); g_gl.depth_func = func; }
void glDepthMask(GLboolean flag) { gl_init_defaults(); g_gl.depth_write = flag ? 1 : 0; }
void glCullFace(GLenum mode) { gl_init_defaults(); g_gl.cull_mode = mode; }
void glFrontFace(GLenum mode) { gl_init_defaults(); g_gl.front_face = mode; }

void glBlendFunc(GLenum sfactor, GLenum dfactor) {
    gl_init_defaults();
    if (!gl_blend_factor_valid(sfactor) || !gl_blend_factor_valid(dfactor)) {
        g_gl.err = GL_INVALID_ENUM;
        return;
    }
    g_gl.blend_src = sfactor;
    g_gl.blend_dst = dfactor;
}

void glGenBuffers(GLsizei n, GLuint *buffers) {
    gl_init_defaults();
    if (!buffers || n <= 0) return;
    for (GLsizei i = 0; i < n; i++) {
        GLuint id = 0;
        for (GLuint s = 1; s < MAX_BUFS; s++) {
            if (!g_gl.bufs[s].used) { g_gl.bufs[s].used = 1; g_gl.bufs[s].size = 0; id = s; break; }
        }
        buffers[i] = id;
    }
}

void glDeleteBuffers(GLsizei n, const GLuint *buffers) {
    gl_init_defaults();
    if (!buffers) return;
    for (GLsizei i = 0; i < n; i++) {
        if (buffers[i] > 0 && buffers[i] < MAX_BUFS) g_gl.bufs[buffers[i]].used = 0;
    }
}

void glBindBuffer(GLenum target, GLuint buffer) {
    gl_init_defaults();
    if (target == GL_ARRAY_BUFFER) g_gl.bound_vbo = buffer;
    else if (target == GL_ELEMENT_ARRAY_BUFFER) g_gl.bound_ibo = buffer;
}

void glBufferData(GLenum target, GLsizeiptr size, const void *data, GLenum usage) {
    gl_init_defaults();
    (void)usage;
    GLuint id = (target == GL_ARRAY_BUFFER) ? g_gl.bound_vbo : g_gl.bound_ibo;
    if (id == 0 || id >= MAX_BUFS || size < 0 || (uint32_t)size > MAX_BUF_BYTES) {
        g_gl.err = GL_INVALID_VALUE;
        return;
    }
    g_gl.bufs[id].size = (uint32_t)size;
    if (data && size > 0) rbt_gpu_memcpy(g_gl.bufs[id].data, data, (size_t)size);
}

GLuint glCreateShader(GLenum type) {
    gl_init_defaults();
    for (GLuint s = 1; s < MAX_SHADERS; s++) {
        if (!g_gl.shaders[s].used) {
            rbt_gpu_memset(&g_gl.shaders[s], 0, sizeof(gl_shader_t));
            g_gl.shaders[s].used = 1;
            g_gl.shaders[s].type = type;
            return s;
        }
    }
    return 0;
}

void glDeleteShader(GLuint shader) {
    gl_init_defaults();
    if (shader > 0 && shader < MAX_SHADERS) g_gl.shaders[shader].used = 0;
}

void glShaderSource(GLuint shader, GLsizei count, const GLchar *const *string, const GLint *length) {
    gl_init_defaults();
    if (shader == 0 || shader >= MAX_SHADERS || !string) return;
    gl_shader_t *sh = &g_gl.shaders[shader];
    size_t pos = 0;
    for (GLsizei i = 0; i < count; i++) {
        const char *s = string[i];
        if (!s) continue;
        size_t len = (length && length[i] >= 0) ? (size_t)length[i] : rbt_gpu_strlen(s);
        for (size_t j = 0; j < len && pos + 1 < sizeof(sh->src); j++) sh->src[pos++] = s[j];
    }
    sh->src[pos] = '\0';
}

void glCompileShader(GLuint shader) {
    gl_init_defaults();
    if (shader == 0 || shader >= MAX_SHADERS) return;
    gl_shader_t *sh = &g_gl.shaders[shader];
    int is_frag = (sh->type == GL_FRAGMENT_SHADER) ? 1 : 0;
    sh->log[0] = '\0';
    int rc = rbt_glsl_compile_to_tgsi(
        sh->src, is_frag, sh->tgsi, sizeof(sh->tgsi), &sh->info, sh->log, sizeof(sh->log));
    sh->compiled = (rc == 0) ? 1 : 0;
}

void glGetShaderiv(GLuint shader, GLenum pname, GLint *params) {
    gl_init_defaults();
    if (!params || shader == 0 || shader >= MAX_SHADERS) return;
    if (pname == GL_COMPILE_STATUS) *params = g_gl.shaders[shader].compiled ? GL_TRUE : GL_FALSE;
    else if (pname == GL_INFO_LOG_LENGTH) *params = (GLint)rbt_gpu_strlen(g_gl.shaders[shader].log);
}

void glGetShaderInfoLog(GLuint shader, GLsizei bufSize, GLsizei *length, GLchar *infoLog) {
    gl_init_defaults();
    if (shader == 0 || shader >= MAX_SHADERS || !infoLog || bufSize <= 0) return;
    rbt_gpu_strcpy_lim(infoLog, (size_t)bufSize, g_gl.shaders[shader].log);
    if (length) *length = (GLsizei)rbt_gpu_strlen(infoLog);
}

GLuint glCreateProgram(void) {
    gl_init_defaults();
    for (GLuint p = 1; p < MAX_PROGS; p++) {
        if (!g_gl.progs[p].used) {
            rbt_gpu_memset(&g_gl.progs[p], 0, sizeof(gl_prog_t));
            g_gl.progs[p].used = 1;
            return p;
        }
    }
    return 0;
}

void glDeleteProgram(GLuint program) {
    gl_init_defaults();
    if (program > 0 && program < MAX_PROGS) g_gl.progs[program].used = 0;
}

void glAttachShader(GLuint program, GLuint shader) {
    gl_init_defaults();
    if (program == 0 || program >= MAX_PROGS || shader == 0 || shader >= MAX_SHADERS) return;
    if (g_gl.shaders[shader].type == GL_VERTEX_SHADER) g_gl.progs[program].vs = shader;
    else if (g_gl.shaders[shader].type == GL_FRAGMENT_SHADER) g_gl.progs[program].fs = shader;
}

void glLinkProgram(GLuint program) {
    gl_init_defaults();
    if (program == 0 || program >= MAX_PROGS) return;
    gl_prog_t *pr = &g_gl.progs[program];
    if (pr->vs && pr->fs && g_gl.shaders[pr->vs].compiled && g_gl.shaders[pr->fs].compiled) {
        pr->linked = 1;
        pr->log[0] = '\0';
    } else {
        pr->linked = 0;
        rbt_gpu_strcpy_lim(pr->log, sizeof(pr->log), "shader compile failed or missing stage");
    }
}

void glGetProgramiv(GLuint program, GLenum pname, GLint *params) {
    gl_init_defaults();
    if (!params || program == 0 || program >= MAX_PROGS) return;
    if (pname == GL_LINK_STATUS) *params = g_gl.progs[program].linked ? GL_TRUE : GL_FALSE;
    else if (pname == GL_INFO_LOG_LENGTH) *params = (GLint)rbt_gpu_strlen(g_gl.progs[program].log);
}

void glGetProgramInfoLog(GLuint program, GLsizei bufSize, GLsizei *length, GLchar *infoLog) {
    gl_init_defaults();
    if (program == 0 || program >= MAX_PROGS || !infoLog || bufSize <= 0) return;
    rbt_gpu_strcpy_lim(infoLog, (size_t)bufSize, g_gl.progs[program].log);
    if (length) *length = (GLsizei)rbt_gpu_strlen(infoLog);
}

void glUseProgram(GLuint program) {
    gl_init_defaults();
    g_gl.cur_prog = program;
}

/* Uniform location encoding: sampler bit 17 | stage bit 16 | slot */
GLint glGetUniformLocation(GLuint program, const GLchar *name) {
    gl_init_defaults();
    if (program == 0 || program >= MAX_PROGS || !name) return -1;
    gl_prog_t *pr = &g_gl.progs[program];
    if (pr->vs) {
        const rbt_glsl_program_info_t *vi = &g_gl.shaders[pr->vs].info;
        for (uint32_t i = 0; i < vi->num_consts; i++) {
            if (rbt_gpu_streq(vi->uniforms[i].name, name)) return (GLint)vi->uniforms[i].slot;
        }
        for (uint32_t i = 0; i < vi->num_samplers; i++)
            if (rbt_gpu_streq(vi->samplers[i].name, name)) return (GLint)(0x20000U | vi->samplers[i].slot);
    }
    if (pr->fs) {
        const rbt_glsl_program_info_t *fi = &g_gl.shaders[pr->fs].info;
        for (uint32_t i = 0; i < fi->num_consts; i++) {
            if (rbt_gpu_streq(fi->uniforms[i].name, name)) return (GLint)(0x10000U | fi->uniforms[i].slot);
        }
        for (uint32_t i = 0; i < fi->num_samplers; i++)
            if (rbt_gpu_streq(fi->samplers[i].name, name)) return (GLint)(0x30000U | fi->samplers[i].slot);
    }
    return -1;
}

GLint glGetAttribLocation(GLuint program, const GLchar *name) {
    gl_init_defaults();
    if (program == 0 || program >= MAX_PROGS || !name) return -1;
    gl_prog_t *pr = &g_gl.progs[program];
    for (uint32_t i = 0; i < MAX_ATTRIBS; i++) {
        if (pr->attrib_bound[i] && rbt_gpu_streq(pr->attrib_binds[i], name)) return (GLint)i;
    }
    if (pr->vs) {
        const rbt_glsl_program_info_t *vi = &g_gl.shaders[pr->vs].info;
        for (uint32_t i = 0; i < vi->num_inputs; i++) {
            if (rbt_gpu_streq(vi->inputs[i].name, name)) return (GLint)vi->inputs[i].slot;
        }
    }
    return -1;
}

void glBindAttribLocation(GLuint program, GLuint index, const GLchar *name) {
    gl_init_defaults();
    if (program == 0 || program >= MAX_PROGS || index >= MAX_ATTRIBS || !name) return;
    rbt_gpu_strcpy_lim(g_gl.progs[program].attrib_binds[index], RBT_GLSL_NAME_MAX, name);
    g_gl.progs[program].attrib_bound[index] = 1;
}

static void set_uniform_vec4(GLint loc, float x, float y, float z, float w) {
    if (loc < 0 || g_gl.cur_prog == 0 || g_gl.cur_prog >= MAX_PROGS) return;
    gl_prog_t *pr = &g_gl.progs[g_gl.cur_prog];
    int is_fs = ((uint32_t)loc & 0x10000U) != 0U;
    uint32_t slot = (uint32_t)loc & 0xFFFFU;
    uint32_t base = slot * 4U;
    if (base + 4U > 64U) return;
    float *arr = is_fs ? pr->fs_consts : pr->vs_consts;
    arr[base + 0] = x; arr[base + 1] = y; arr[base + 2] = z; arr[base + 3] = w;
    if (is_fs) { if (base + 4U > pr->fs_const_floats) pr->fs_const_floats = base + 4U; }
    else { if (base + 4U > pr->vs_const_floats) pr->vs_const_floats = base + 4U; }
}

void glUniform1f(GLint loc, GLfloat v0) { set_uniform_vec4(loc, v0, 0.0f, 0.0f, 0.0f); }
void glUniform2f(GLint loc, GLfloat v0, GLfloat v1) { set_uniform_vec4(loc, v0, v1, 0.0f, 0.0f); }
void glUniform3f(GLint loc, GLfloat v0, GLfloat v1, GLfloat v2) { set_uniform_vec4(loc, v0, v1, v2, 0.0f); }
void glUniform4f(GLint loc, GLfloat v0, GLfloat v1, GLfloat v2, GLfloat v3) { set_uniform_vec4(loc, v0, v1, v2, v3); }
void glUniform1fv(GLint loc, GLsizei count, const GLfloat *value) { if (value && count > 0) set_uniform_vec4(loc, value[0], 0.0f, 0.0f, 0.0f); }
void glUniform2fv(GLint loc, GLsizei count, const GLfloat *value) { if (value && count > 0) set_uniform_vec4(loc, value[0], value[1], 0.0f, 0.0f); }
void glUniform3fv(GLint loc, GLsizei count, const GLfloat *value) { if (value && count > 0) set_uniform_vec4(loc, value[0], value[1], value[2], 0.0f); }
void glUniform4fv(GLint loc, GLsizei count, const GLfloat *value) { if (value && count > 0) set_uniform_vec4(loc, value[0], value[1], value[2], value[3]); }
void glUniform1i(GLint loc, GLint v0) {
    /* This GLES ABI exposes one texture unit, unit zero. */
    if (loc == -1) return;
    if (loc < 0 || !g_gl.cur_prog || !(loc & 0x20000)) g_gl.err = GL_INVALID_OPERATION;
    else if (v0 != 0) g_gl.err = GL_INVALID_VALUE;
}

void glUniformMatrix4fv(GLint loc, GLsizei count, GLboolean transpose, const GLfloat *value) {
    if (loc < 0 || !value || count <= 0 || g_gl.cur_prog == 0 || g_gl.cur_prog >= MAX_PROGS) return;
    gl_prog_t *pr = &g_gl.progs[g_gl.cur_prog];
    int is_fs = ((uint32_t)loc & 0x10000U) != 0U;
    uint32_t slot = (uint32_t)loc & 0xFFFFU;
    uint32_t base = slot * 4U;
    if (base + 16U > 64U) return;
    float *arr = is_fs ? pr->fs_consts : pr->vs_consts;
    /* TGSI DP4 multiplies rows CONST[0..3] with vec4: transpose column-major GL matrix to row-major. */
    for (int r = 0; r < 4; r++) {
        for (int c = 0; c < 4; c++) {
            arr[base + (uint32_t)(r * 4 + c)] = transpose ? value[r * 4 + c] : value[c * 4 + r];
        }
    }
    if (is_fs) { if (base + 16U > pr->fs_const_floats) pr->fs_const_floats = base + 16U; }
    else { if (base + 16U > pr->vs_const_floats) pr->vs_const_floats = base + 16U; }
}

void glEnableVertexAttribArray(GLuint index) {
    gl_init_defaults();
    if (index < MAX_ATTRIBS) g_gl.attribs[index].enabled = 1;
}

void glDisableVertexAttribArray(GLuint index) {
    gl_init_defaults();
    if (index < MAX_ATTRIBS) g_gl.attribs[index].enabled = 0;
}

void glVertexAttribPointer(GLuint index, GLint size, GLenum type, GLboolean normalized, GLsizei stride, const void *pointer) {
    gl_init_defaults();
    (void)normalized;
    if (index >= MAX_ATTRIBS) return;
    g_gl.attribs[index].size = size;
    g_gl.attribs[index].type = type;
    g_gl.attribs[index].stride = stride;
    g_gl.attribs[index].offset = (size_t)pointer;
    g_gl.attribs[index].vbo = g_gl.bound_vbo;
}

void glGenTextures(GLsizei n, GLuint *textures) {
    gl_init_defaults();
    if (!textures || n <= 0) return;
    for (GLsizei i = 0; i < n; i++) {
        GLuint id = 0;
        for (GLuint s = 1; s < MAX_TEXTURES; s++) {
            if (!g_gl.textures[s].used) {
                rbt_gpu_memset(&g_gl.textures[s], 0, offsetof(gl_tex_t, pixels));
                g_gl.textures[s].used = 1;
                g_gl.textures[s].mag_linear = 1;
                id = s;
                break;
            }
        }
        textures[i] = id;
    }
}

void glDeleteTextures(GLsizei n, const GLuint *textures) {
    gl_init_defaults();
    if (!textures) return;
    for (GLsizei i = 0; i < n; i++) {
        if (textures[i] > 0 && textures[i] < MAX_TEXTURES) {
            if (g_gl.bound_tex == textures[i]) g_gl.bound_tex = 0;
            g_gl.textures[textures[i]].used = 0;
        }
    }
}

void glBindTexture(GLenum target, GLuint texture) {
    gl_init_defaults();
    if (target == GL_TEXTURE_2D) g_gl.bound_tex = texture;
}

void glTexImage2D(GLenum target, GLint level, GLint internalformat, GLsizei width, GLsizei height, GLint border, GLenum format, GLenum type, const void *pixels) {
    gl_init_defaults();
    (void)internalformat;
    if (target != GL_TEXTURE_2D || type != GL_UNSIGNED_BYTE || (format != GL_RGBA && format != GL_BGRA_EXT)) {
        g_gl.err = GL_INVALID_ENUM;
        return;
    }
    if (level || border || width < 0 || height < 0 || width > 64 || height > 64) {
        g_gl.err = GL_INVALID_VALUE;
        return;
    }
    if (g_gl.bound_tex == 0 || g_gl.bound_tex >= MAX_TEXTURES) return;
    gl_tex_t *t = &g_gl.textures[g_gl.bound_tex];
    t->width = (uint32_t)width;
    t->height = (uint32_t)height;
    t->bgra = format == GL_BGRA_EXT;
    uint32_t sz = t->width * t->height * 4U;
    if (pixels) rbt_gpu_memcpy(t->pixels, pixels, sz);
    else rbt_gpu_memset(t->pixels, 0, sz);
}

void glTexParameteri(GLenum target, GLenum pname, GLint param) {
    gl_init_defaults();
    if (!g_gl.bound_tex || g_gl.bound_tex >= MAX_TEXTURES) return;
    gl_tex_t *t = &g_gl.textures[g_gl.bound_tex];
    if (target != GL_TEXTURE_2D) g_gl.err = GL_INVALID_ENUM;
    else if (pname == GL_TEXTURE_MIN_FILTER || pname == GL_TEXTURE_MAG_FILTER) {
        if (param != GL_LINEAR && param != GL_NEAREST) g_gl.err = GL_INVALID_ENUM;
        else if (pname == GL_TEXTURE_MIN_FILTER) t->min_linear = param == GL_LINEAR;
        else t->mag_linear = param == GL_LINEAR;
    } else if (pname == GL_TEXTURE_WRAP_S || pname == GL_TEXTURE_WRAP_T) {
        if (param != GL_CLAMP_TO_EDGE && param != GL_REPEAT) g_gl.err = GL_INVALID_ENUM;
        else if (pname == GL_TEXTURE_WRAP_S) t->clamp_s = param == GL_CLAMP_TO_EDGE;
        else t->clamp_t = param == GL_CLAMP_TO_EDGE;
    } else g_gl.err = GL_INVALID_ENUM;
}

void glGenFramebuffers(GLsizei n, GLuint *framebuffers) {
    gl_init_defaults();
    if (!framebuffers || n <= 0) return;
    for (GLsizei i = 0; i < n; i++) {
        GLuint id = 0;
        for (GLuint s = 1; s < MAX_FBOS; s++) {
            if (!g_gl.fbos[s].used) {
                rbt_gpu_memset(&g_gl.fbos[s], 0, sizeof(g_gl.fbos[s]));
                g_gl.fbos[s].used = 1;
                g_gl.fbos[s].clear_a = 1.0f;
                g_gl.fbos[s].clear_depth = 1.0f;
                id = s;
                break;
            }
        }
        framebuffers[i] = id;
    }
}

void glDeleteFramebuffers(GLsizei n, const GLuint *framebuffers) {
    gl_init_defaults();
    if (!framebuffers) return;
    for (GLsizei i = 0; i < n; i++) {
        GLuint id = framebuffers[i];
        if (id > 0 && id < MAX_FBOS) {
            if (g_gl.bound_fbo == id) g_gl.bound_fbo = 0U;
            if (g_gl.cached_fbo == id) g_gl.cached_valid = 0;
            g_gl.fbos[id].used = 0;
        }
    }
}

void glBindFramebuffer(GLenum target, GLuint framebuffer) {
    gl_init_defaults();
    if (target != GL_FRAMEBUFFER) {
        g_gl.err = GL_INVALID_ENUM;
        return;
    }
    if (framebuffer != 0U && (framebuffer >= MAX_FBOS || !g_gl.fbos[framebuffer].used)) {
        g_gl.err = GL_INVALID_VALUE;
        return;
    }
    g_gl.bound_fbo = framebuffer;
}

void glFramebufferTexture2D(GLenum target, GLenum attachment, GLenum textarget, GLuint texture, GLint level) {
    gl_init_defaults();
    if (target != GL_FRAMEBUFFER || textarget != GL_TEXTURE_2D || level != 0) {
        g_gl.err = GL_INVALID_ENUM;
        return;
    }
    if (g_gl.bound_fbo == 0U || g_gl.bound_fbo >= MAX_FBOS || !g_gl.fbos[g_gl.bound_fbo].used) {
        g_gl.err = GL_INVALID_OPERATION;
        return;
    }
    if (texture != 0U && (texture >= MAX_TEXTURES || !g_gl.textures[texture].used)) {
        g_gl.err = GL_INVALID_VALUE;
        return;
    }
    if (attachment == GL_COLOR_ATTACHMENT0) {
        g_gl.fbos[g_gl.bound_fbo].color_tex = texture;
        g_gl.fbos[g_gl.bound_fbo].frame_dirty = 1;
    } else if (attachment == GL_DEPTH_ATTACHMENT) {
        g_gl.fbos[g_gl.bound_fbo].depth_tex = texture;
        g_gl.fbos[g_gl.bound_fbo].frame_dirty = 1;
    } else {
        g_gl.err = GL_INVALID_ENUM;
    }
}

GLenum glCheckFramebufferStatus(GLenum target) {
    gl_init_defaults();
    if (target != GL_FRAMEBUFFER) {
        g_gl.err = GL_INVALID_ENUM;
        return 0U;
    }
    if (g_gl.bound_fbo == 0U) return GL_FRAMEBUFFER_COMPLETE;
    if (g_gl.bound_fbo >= MAX_FBOS || !g_gl.fbos[g_gl.bound_fbo].used) return 0U;
    GLuint ctex = g_gl.fbos[g_gl.bound_fbo].color_tex;
    if (ctex == 0U || ctex >= MAX_TEXTURES || !g_gl.textures[ctex].used ||
        g_gl.textures[ctex].width == 0U || g_gl.textures[ctex].height == 0U) {
        return 0U;
    }
    return GL_FRAMEBUFFER_COMPLETE;
}

static void record_draw(int indexed, GLenum mode, GLint first, GLsizei count, GLenum index_type, size_t index_offset) {
    if (first < 0 || count < 0) { g_gl.err = GL_INVALID_VALUE; return; }
    if (!count) return;
    GLuint texture = 0;
    if (g_gl.cur_prog && g_gl.cur_prog < MAX_PROGS) {
        const gl_prog_t *p = &g_gl.progs[g_gl.cur_prog];
        if (g_gl.shaders[p->vs].info.num_samplers || g_gl.shaders[p->fs].info.num_samplers) {
            texture = g_gl.bound_tex;
            if (!texture || texture >= MAX_TEXTURES || !g_gl.textures[texture].used ||
                !g_gl.textures[texture].width || !g_gl.textures[texture].height) {
                g_gl.err = GL_INVALID_OPERATION;
                return;
            }
        }
    }
    gl_draw_rec_t *dr;
    if (g_gl.bound_fbo == 0U) {
        if (g_gl.num_draws >= MAX_DRAWS) { g_gl.err = GL_OUT_OF_MEMORY; return; }
        dr = &g_gl.draws[g_gl.num_draws++];
        g_gl.frame_dirty = 1;
    } else if (g_gl.bound_fbo < MAX_FBOS && g_gl.fbos[g_gl.bound_fbo].used) {
        if (g_gl.fbos[g_gl.bound_fbo].num_draws >= MAX_FBO_DRAWS) { g_gl.err = GL_OUT_OF_MEMORY; return; }
        dr = &g_gl.fbos[g_gl.bound_fbo].draws[g_gl.fbos[g_gl.bound_fbo].num_draws++];
        g_gl.fbos[g_gl.bound_fbo].frame_dirty = 1;
    } else {
        g_gl.err = GL_INVALID_OPERATION;
        return;
    }
    rbt_gpu_memset(dr, 0, sizeof(*dr));
    dr->valid = 1;
    dr->indexed = indexed;
    dr->mode = mode;
    dr->first = first;
    dr->count = count;
    dr->index_type = index_type;
    dr->index_offset = index_offset;
    dr->texture = texture;
    dr->vbo = g_gl.bound_vbo;
    dr->ibo = g_gl.bound_ibo;
    dr->prog = g_gl.cur_prog;
    dr->depth_test = g_gl.depth_test;
    dr->depth_write = g_gl.depth_write;
    dr->depth_func = g_gl.depth_func;
    dr->cull_face = g_gl.cull_face;
    dr->cull_mode = g_gl.cull_mode;
    dr->front_face = g_gl.front_face;
    dr->blend_en = g_gl.blend_en;
    dr->blend_src = g_gl.blend_src;
    dr->blend_dst = g_gl.blend_dst;
    dr->scissor_en = g_gl.scissor_en;
    dr->sx = g_gl.sx; dr->sy = g_gl.sy; dr->sw = g_gl.sw; dr->sh = g_gl.sh;
    dr->vx = g_gl.vx; dr->vy = g_gl.vy; dr->vw = g_gl.vw; dr->vh = g_gl.vh;
    rbt_gpu_memcpy(dr->attribs, g_gl.attribs, sizeof(dr->attribs));
    if (dr->prog > 0 && dr->prog < MAX_PROGS) {
        rbt_gpu_memcpy(dr->vs_consts, g_gl.progs[dr->prog].vs_consts, sizeof(dr->vs_consts));
        rbt_gpu_memcpy(dr->fs_consts, g_gl.progs[dr->prog].fs_consts, sizeof(dr->fs_consts));
        dr->vs_const_floats = g_gl.progs[dr->prog].vs_const_floats;
        dr->fs_const_floats = g_gl.progs[dr->prog].fs_const_floats;
    }
}

void glDrawArrays(GLenum mode, GLint first, GLsizei count) {
    gl_init_defaults();
    record_draw(0, mode, first, count, 0, 0);
}

void glDrawElements(GLenum mode, GLsizei count, GLenum type, const void *indices) {
    gl_init_defaults();
    if (type != GL_UNSIGNED_BYTE && type != GL_UNSIGNED_SHORT && type != GL_UNSIGNED_INT) {
        g_gl.err = GL_INVALID_ENUM;
        return;
    }
    record_draw(1, mode, 0, count, type, (size_t)indices);
}

void glReadPixels(GLint x, GLint y, GLsizei width, GLsizei height, GLenum format, GLenum type, void *pixels) {
    gl_init_defaults();
    (void)type;
    if (!pixels || width <= 0 || height <= 0) return;
    int is_dirty = (g_gl.bound_fbo == 0U)
        ? g_gl.frame_dirty
        : ((g_gl.bound_fbo < MAX_FBOS && g_gl.fbos[g_gl.bound_fbo].used) ? g_gl.fbos[g_gl.bound_fbo].frame_dirty : 1);
    if (is_dirty || !g_gl.cached_valid || g_gl.cached_fbo != g_gl.bound_fbo) {
        if (gl_submit_frame(0) != 0) return;
    }
    uint8_t *dst = (uint8_t *)pixels;
    for (GLsizei row = 0; row < height; row++) {
        GLint sy = y + row;
        if (sy < 0 || (uint32_t)sy >= g_gl.cached_h) continue;
        for (GLsizei col = 0; col < width; col++) {
            GLint sx = x + col;
            if (sx < 0 || (uint32_t)sx >= g_gl.cached_w) continue;
            const uint8_t *sp = &g_gl.cached_pixels[((uint32_t)sy * g_gl.cached_w + (uint32_t)sx) * 4U];
            uint8_t *dp = &dst[((uint32_t)row * (uint32_t)width + (uint32_t)col) * 4U];
            if (format == GL_RGBA) {
                /* Convert BGRA8 surface readback to RGBA */
                dp[0] = sp[2]; dp[1] = sp[1]; dp[2] = sp[0]; dp[3] = sp[3];
            } else {
                dp[0] = sp[0]; dp[1] = sp[1]; dp[2] = sp[2]; dp[3] = sp[3];
            }
        }
    }
}

void glFinish(void) {
    gl_init_defaults();
    int is_dirty = (g_gl.bound_fbo == 0U)
        ? g_gl.frame_dirty
        : ((g_gl.bound_fbo < MAX_FBOS && g_gl.fbos[g_gl.bound_fbo].used) ? g_gl.fbos[g_gl.bound_fbo].frame_dirty : 0);
    if (is_dirty) (void)gl_submit_frame(0);
}

void glFlush(void) {
    gl_init_defaults();
}
