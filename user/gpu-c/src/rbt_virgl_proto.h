#ifndef RBT_VIRGL_PROTO_H
#define RBT_VIRGL_PROTO_H

#include <stdint.h>
#include <stddef.h>

/* Allowlisted render seam enums matching services/graphics/gpu_render_seam.fs. */
#define RBT_RENDER_TARGET_BUFFER       0
#define RBT_RENDER_TARGET_TEX2D        2

#define RBT_RENDER_FMT_BGRA8_UNORM     1
#define RBT_RENDER_FMT_RGBA8_UNORM     2
#define RBT_RENDER_FMT_R8_UNORM        3
#define RBT_RENDER_FMT_DEPTH32F        4

#define RBT_RENDER_BIND_DEPTH_STENCIL  0x00001
#define RBT_RENDER_BIND_RENDER_TARGET  0x00002
#define RBT_RENDER_BIND_SAMPLER_VIEW   0x00008
#define RBT_RENDER_BIND_VERTEX_BUFFER  0x00010
#define RBT_RENDER_BIND_INDEX_BUFFER   0x00020
#define RBT_RENDER_BIND_CONSTANT_BUF   0x00040
#define RBT_RENDER_BIND_SCANOUT        0x40000

/* VirGL wire formats (virgl_hw.h, allowlisted in services/graphics/gpu_render_seam.fs). */
#define RBT_VIRGL_FMT_B8G8R8A8_UNORM   1
#define RBT_VIRGL_FMT_B8G8R8X8_UNORM   2
#define RBT_VIRGL_FMT_Z32_FLOAT        18
#define RBT_VIRGL_FMT_R8_UNORM         64
#define RBT_VIRGL_FMT_R8G8B8A8_UNORM   67
#define RBT_VIRGL_FMT_R32_FLOAT        28
#define RBT_VIRGL_FMT_R32G32_FLOAT     29
#define RBT_VIRGL_FMT_R32G32B32_FLOAT  30
#define RBT_VIRGL_FMT_R32G32B32A32_FLOAT 31

/* VirGL3D context command opcodes (matching upstream virglrenderer & gpu_render_seam.fs). */
#define RBT_VIRGL_CCMD_NOP                   0U
#define RBT_VIRGL_CCMD_CREATE_OBJECT         1U
#define RBT_VIRGL_CCMD_BIND_OBJECT           2U
#define RBT_VIRGL_CCMD_DESTROY_OBJECT        3U
#define RBT_VIRGL_CCMD_SET_VIEWPORT_STATE    4U
#define RBT_VIRGL_CCMD_SET_FRAMEBUFFER_STATE 5U
#define RBT_VIRGL_CCMD_SET_VERTEX_BUFFERS    6U
#define RBT_VIRGL_CCMD_CLEAR                 7U
#define RBT_VIRGL_CCMD_DRAW_VBO              8U
#define RBT_VIRGL_CCMD_RESOURCE_INLINE_WRITE 9U
#define RBT_VIRGL_CCMD_SET_SAMPLER_VIEWS     10U
#define RBT_VIRGL_CCMD_SET_INDEX_BUFFER      11U
#define RBT_VIRGL_CCMD_SET_CONSTANT_BUFFER   12U
#define RBT_VIRGL_CCMD_SET_STENCIL_REF       13U
#define RBT_VIRGL_CCMD_SET_BLEND_COLOR       14U
#define RBT_VIRGL_CCMD_SET_SCISSOR_STATE     15U
#define RBT_VIRGL_CCMD_BLIT                  16U
#define RBT_VIRGL_CCMD_RESOURCE_COPY_REGION  17U
#define RBT_VIRGL_CCMD_BIND_SAMPLER_STATES   18U
#define RBT_VIRGL_CCMD_SET_UNIFORM_BUFFER    27U
#define RBT_VIRGL_CCMD_BIND_SHADER           31U

/* VirGL3D object types. */
#define RBT_VIRGL_OBJ_BLEND            1U
#define RBT_VIRGL_OBJ_RASTERIZER       2U
#define RBT_VIRGL_OBJ_DSA              3U
#define RBT_VIRGL_OBJ_SHADER           4U
#define RBT_VIRGL_OBJ_VERTEX_ELEMENTS  5U
#define RBT_VIRGL_OBJ_SAMPLER_VIEW     6U
#define RBT_VIRGL_OBJ_SAMPLER_STATE    7U
#define RBT_VIRGL_OBJ_SURFACE          8U

#define RBT_PIPE_CLEAR_DEPTH           1U
#define RBT_PIPE_CLEAR_STENCIL         2U
#define RBT_PIPE_CLEAR_COLOR0          4U

#define RBT_PIPE_PRIM_POINTS           0U
#define RBT_PIPE_PRIM_LINES            1U
#define RBT_PIPE_PRIM_LINE_LOOP        2U
#define RBT_PIPE_PRIM_LINE_STRIP       3U
#define RBT_PIPE_PRIM_TRIANGLES        4U
#define RBT_PIPE_PRIM_TRIANGLE_STRIP   5U
#define RBT_PIPE_PRIM_TRIANGLE_FAN     6U

#define RBT_VIRGL_MAX_WORDS            16376U

typedef struct rbt_vbuf {
    uint32_t *words;
    uint32_t cap;
    uint32_t len;
    int overflow;
} rbt_vbuf_t;

static inline uint32_t rbt_f32_bits(float f) {
    union { float f; uint32_t u; } u;
    u.f = f;
    return u.u;
}

static inline void rbt_vb_emit(rbt_vbuf_t *vb, uint32_t w) {
    if (vb->len >= vb->cap) {
        vb->overflow = 1;
        return;
    }
    vb->words[vb->len++] = w;
}

static inline void rbt_vb_pkt(rbt_vbuf_t *vb, uint32_t ccmd, uint32_t obj, uint32_t plen) {
    rbt_vb_emit(vb, (ccmd & 0xFFU) | ((obj & 0xFFU) << 8) | ((plen & 0xFFFFU) << 16));
}

static inline void rbt_vb_create_obj(rbt_vbuf_t *vb, uint32_t obj, uint32_t plen) {
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_CREATE_OBJECT, obj, plen);
}

static inline void rbt_vb_bind_obj(rbt_vbuf_t *vb, uint32_t obj, uint32_t handle) {
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_BIND_OBJECT, obj, 1U);
    rbt_vb_emit(vb, handle);
}

static inline void rbt_vb_create_surface(rbt_vbuf_t *vb, uint32_t handle, uint32_t res_id, uint32_t virgl_fmt) {
    rbt_vb_create_obj(vb, RBT_VIRGL_OBJ_SURFACE, 5U);
    rbt_vb_emit(vb, handle);
    rbt_vb_emit(vb, res_id);
    rbt_vb_emit(vb, virgl_fmt);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, 0U);
}

static inline void rbt_vb_set_fb(rbt_vbuf_t *vb, uint32_t zsurf, uint32_t csurf) {
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_SET_FRAMEBUFFER_STATE, 0U, 3U);
    rbt_vb_emit(vb, 1U);
    rbt_vb_emit(vb, zsurf);
    rbt_vb_emit(vb, csurf);
}

/* Gallium PIPE_BLENDFACTOR_* values (pipe_defines.h / virgl_protocol.h). */
#define RBT_PIPE_BLENDFACTOR_ONE           0x01U
#define RBT_PIPE_BLENDFACTOR_SRC_ALPHA     0x04U
#define RBT_PIPE_BLENDFACTOR_DST_ALPHA     0x05U
#define RBT_PIPE_BLENDFACTOR_ZERO          0x11U
#define RBT_PIPE_BLENDFACTOR_INV_SRC_ALPHA 0x14U
#define RBT_PIPE_BLENDFACTOR_INV_DST_ALPHA 0x15U

/* VIRGL_OBJECT_BLEND S2[0] layout:
 *   bit 0: blend_enable
 *   bits 1..3: rgb_func (0 = ADD)
 *   bits 4..8: rgb_src_factor
 *   bits 9..13: rgb_dst_factor
 *   bits 14..16: alpha_func (0 = ADD)
 *   bits 17..21: alpha_src_factor
 *   bits 22..26: alpha_dst_factor
 *   bits 27..30: colormask (0xF = RGBA)
 */
static inline void rbt_vb_blend(rbt_vbuf_t *vb, uint32_t handle, int blend_en, uint32_t src_factor, uint32_t dst_factor) {
    uint32_t s2 = (15U << 27);
    if (blend_en) {
        uint32_t sf = src_factor & 0x1FU;
        uint32_t df = dst_factor & 0x1FU;
        s2 |= 1U | (sf << 4) | (df << 9) | (sf << 17) | (df << 22);
    }
    rbt_vb_create_obj(vb, RBT_VIRGL_OBJ_BLEND, 11U);
    rbt_vb_emit(vb, handle);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, s2);
    for (int i = 0; i < 7; i++) rbt_vb_emit(vb, 0U);
    rbt_vb_bind_obj(vb, RBT_VIRGL_OBJ_BLEND, handle);
}

static inline void rbt_vb_blend_opaque(rbt_vbuf_t *vb, uint32_t handle) {
    rbt_vb_blend(vb, handle, 0, RBT_PIPE_BLENDFACTOR_ONE, RBT_PIPE_BLENDFACTOR_ZERO);
}

static inline void rbt_vb_dsa(rbt_vbuf_t *vb, uint32_t handle, int depth_en, int depth_write, uint32_t func) {
    uint32_t s0 = 0U;
    if (depth_en) s0 |= 1U;
    if (depth_write) s0 |= 2U;
    s0 |= (func & 7U) << 2;
    rbt_vb_create_obj(vb, RBT_VIRGL_OBJ_DSA, 5U);
    rbt_vb_emit(vb, handle);
    rbt_vb_emit(vb, s0);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, 0U);
    rbt_vb_bind_obj(vb, RBT_VIRGL_OBJ_DSA, handle);
}

static inline void rbt_vb_rasterizer(rbt_vbuf_t *vb, uint32_t handle, uint32_t cull_mode, int front_ccw, int clip_halfz) {
    /* VIRGL_OBJ_RS_S0: depth_clip, scissor, half_pixel_center, bottom_edge_rule. */
    uint32_t s0 = 0x60004002U | ((cull_mode & 3U) << 8);
    if (front_ccw) s0 |= (1U << 15);
    if (clip_halfz) s0 |= (1U << 2);
    rbt_vb_create_obj(vb, RBT_VIRGL_OBJ_RASTERIZER, 9U);
    rbt_vb_emit(vb, handle);
    rbt_vb_emit(vb, s0);
    rbt_vb_emit(vb, rbt_f32_bits(1.0f));
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, rbt_f32_bits(1.0f));
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, 0U);
    rbt_vb_bind_obj(vb, RBT_VIRGL_OBJ_RASTERIZER, handle);
}

static inline void rbt_vb_sampler_state(rbt_vbuf_t *vb, uint32_t handle, int min_linear, int mag_linear,
                                         int clamp_s, int clamp_t) {
    uint32_t s0 = (clamp_s ? 2U : 0U) | (clamp_t ? 2U << 3 : 0U) |
                  (min_linear ? 1U << 9 : 0U) | (2U << 11) | /* PIPE_TEX_MIPFILTER_NONE */
                  (mag_linear ? 1U << 13 : 0U);
    rbt_vb_create_obj(vb, RBT_VIRGL_OBJ_SAMPLER_STATE, 9U);
    rbt_vb_emit(vb, handle);
    rbt_vb_emit(vb, s0);
    rbt_vb_emit(vb, rbt_f32_bits(0.0f)); /* lod_bias */
    rbt_vb_emit(vb, rbt_f32_bits(0.0f)); /* min_lod */
    rbt_vb_emit(vb, rbt_f32_bits(0.0f)); /* max_lod */
    rbt_vb_emit(vb, 0U); /* border color r */
    rbt_vb_emit(vb, 0U); /* g */
    rbt_vb_emit(vb, 0U); /* b */
    rbt_vb_emit(vb, 0U); /* a */
}

static inline void rbt_vb_bind_sampler_states(rbt_vbuf_t *vb, uint32_t stage, uint32_t start_slot, uint32_t count, const uint32_t *handles) {
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_BIND_SAMPLER_STATES, 0U, 2U + count);
    rbt_vb_emit(vb, stage);
    rbt_vb_emit(vb, start_slot);
    for (uint32_t i = 0; i < count; i++) rbt_vb_emit(vb, handles[i]);
}

static inline void rbt_vb_sampler_view_2d(rbt_vbuf_t *vb, uint32_t handle, uint32_t res_id, uint32_t virgl_fmt) {
    /* PIPE_TEXTURE_2D = 2 in bits 24..31; PIPE_SWIZZLE_X=0, Y=1, Z=2, W=3 */
    uint32_t fmt_target = (virgl_fmt & 0x00FFFFFFU) | (2U << 24);
    uint32_t swiz = 0U | (1U << 3) | (2U << 6) | (3U << 9);
    rbt_vb_create_obj(vb, RBT_VIRGL_OBJ_SAMPLER_VIEW, 6U);
    rbt_vb_emit(vb, handle);
    rbt_vb_emit(vb, res_id);
    rbt_vb_emit(vb, fmt_target);
    rbt_vb_emit(vb, 0U); /* first_level | last_level << 8 */
    rbt_vb_emit(vb, 0U); /* first_layer | last_layer << 16 */
    rbt_vb_emit(vb, swiz);
}

static inline void rbt_vb_set_sampler_views(rbt_vbuf_t *vb, uint32_t stage, uint32_t start_slot, uint32_t count, const uint32_t *handles) {
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_SET_SAMPLER_VIEWS, 0U, 2U + count);
    rbt_vb_emit(vb, stage);
    rbt_vb_emit(vb, start_slot);
    for (uint32_t i = 0; i < count; i++) rbt_vb_emit(vb, handles[i]);
}

static inline void rbt_vb_viewport(rbt_vbuf_t *vb, float x, float y, float w, float h, float zmin, float zmax, int clip_halfz) {
    float sx = w * 0.5f;
    float sy = h * 0.5f;
    float sz = (zmax - zmin) * (clip_halfz ? 1.0f : 0.5f);
    float tx = x + w * 0.5f;
    float ty = y + h * 0.5f;
    float tz = clip_halfz ? zmin : (zmax + zmin) * 0.5f;
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_SET_VIEWPORT_STATE, 0U, 7U);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, rbt_f32_bits(sx));
    rbt_vb_emit(vb, rbt_f32_bits(sy));
    rbt_vb_emit(vb, rbt_f32_bits(sz));
    rbt_vb_emit(vb, rbt_f32_bits(tx));
    rbt_vb_emit(vb, rbt_f32_bits(ty));
    rbt_vb_emit(vb, rbt_f32_bits(tz));
}

static inline void rbt_vb_scissor(rbt_vbuf_t *vb, uint32_t minx, uint32_t miny, uint32_t maxx, uint32_t maxy) {
    if (minx > maxx) minx = maxx;
    if (miny > maxy) miny = maxy;
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_SET_SCISSOR_STATE, 0U, 3U);
    rbt_vb_emit(vb, 0U);
    rbt_vb_emit(vb, (minx & 0xFFFFU) | ((miny & 0xFFFFU) << 16));
    rbt_vb_emit(vb, (maxx & 0xFFFFU) | ((maxy & 0xFFFFU) << 16));
}

static inline void rbt_vb_clear(rbt_vbuf_t *vb, uint32_t buffers, float r, float g, float b, float a, double depth) {
    union { double d; uint32_t u[2]; } dd;
    dd.d = depth;
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_CLEAR, 0U, 8U);
    rbt_vb_emit(vb, buffers);
    rbt_vb_emit(vb, rbt_f32_bits(r));
    rbt_vb_emit(vb, rbt_f32_bits(g));
    rbt_vb_emit(vb, rbt_f32_bits(b));
    rbt_vb_emit(vb, rbt_f32_bits(a));
    rbt_vb_emit(vb, dd.u[0]);
    rbt_vb_emit(vb, dd.u[1]);
    rbt_vb_emit(vb, 0U);
}

static inline void rbt_vb_inline_write_buf(rbt_vbuf_t *vb, uint32_t res_id, const void *data, uint32_t byte_len) {
    uint32_t dwords = (byte_len + 3U) / 4U;
    const uint8_t *src = (const uint8_t *)data;
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_RESOURCE_INLINE_WRITE, 0U, 11U + dwords);
    rbt_vb_emit(vb, res_id);
    rbt_vb_emit(vb, 0U); /* level */
    rbt_vb_emit(vb, 0U); /* usage */
    rbt_vb_emit(vb, byte_len); /* stride */
    rbt_vb_emit(vb, 0U); /* layer_stride */
    rbt_vb_emit(vb, 0U); /* x */
    rbt_vb_emit(vb, 0U); /* y */
    rbt_vb_emit(vb, 0U); /* z */
    rbt_vb_emit(vb, byte_len); /* w */
    rbt_vb_emit(vb, 1U); /* h */
    rbt_vb_emit(vb, 1U); /* d */
    for (uint32_t i = 0; i < dwords; i++) {
        uint32_t w = 0U;
        for (uint32_t j = 0; j < 4U; j++) {
            uint32_t idx = i * 4U + j;
            if (idx < byte_len) w |= ((uint32_t)src[idx]) << (j * 8U);
        }
        rbt_vb_emit(vb, w);
    }
}

static inline void rbt_vb_bind_shader(rbt_vbuf_t *vb, uint32_t handle, uint32_t stage) {
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_BIND_SHADER, 0U, 2U);
    rbt_vb_emit(vb, handle);
    rbt_vb_emit(vb, stage);
}

static inline void rbt_vb_shader_tgsi(rbt_vbuf_t *vb, uint32_t handle, uint32_t stage, const char *tgsi) {
    uint32_t slen = 0U;
    while (tgsi[slen] != '\0') slen++;
    uint32_t text_len = slen + 1U;
    uint32_t dwords = (text_len + 3U) / 4U;
    rbt_vb_create_obj(vb, RBT_VIRGL_OBJ_SHADER, 5U + dwords);
    rbt_vb_emit(vb, handle);
    rbt_vb_emit(vb, stage);
    rbt_vb_emit(vb, text_len);
    rbt_vb_emit(vb, (slen + 512U)); /* num_tokens (safe upper bound) */
    rbt_vb_emit(vb, 0U);   /* so_info */
    for (uint32_t i = 0; i < dwords; i++) {
        uint32_t w = 0U;
        for (uint32_t j = 0; j < 4U; j++) {
            uint32_t idx = i * 4U + j;
            if (idx < slen) w |= ((uint32_t)(uint8_t)tgsi[idx]) << (j * 8U);
        }
        rbt_vb_emit(vb, w);
    }
    rbt_vb_bind_shader(vb, handle, stage);
}

static inline void rbt_vb_constbuf(rbt_vbuf_t *vb, uint32_t stage, const float *vals, uint32_t float_count) {
    if (float_count == 0U) return;
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_SET_CONSTANT_BUFFER, 0U, 2U + float_count);
    rbt_vb_emit(vb, stage);
    rbt_vb_emit(vb, 0U);
    for (uint32_t i = 0; i < float_count; i++) {
        rbt_vb_emit(vb, rbt_f32_bits(vals[i]));
    }
}

/* VirGL consumes firstIndex through the byte offset, not DRAW_VBO.start. */
static inline int rbt_vb_index_buffer(rbt_vbuf_t *vb, uint32_t resource, uint64_t bytes,
                                      uint32_t stride, uint64_t offset, uint32_t first, uint32_t count) {
    if (!resource || bytes > UINT32_MAX || offset > bytes || offset % stride ||
        ((uint64_t)first + count) * stride > bytes - offset) return -1;
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_SET_INDEX_BUFFER, 0U, 3U);
    rbt_vb_emit(vb, resource);
    rbt_vb_emit(vb, stride);
    rbt_vb_emit(vb, (uint32_t)offset + first * stride);
    return 0;
}

static inline void rbt_vb_draw_vbo(
    rbt_vbuf_t *vb, uint32_t start, uint32_t count, uint32_t mode,
    uint32_t indexed, uint32_t instances, int32_t bias, uint32_t first_instance)
{
    rbt_vb_pkt(vb, RBT_VIRGL_CCMD_DRAW_VBO, 0U, 12U);
    rbt_vb_emit(vb, start);
    rbt_vb_emit(vb, count);
    rbt_vb_emit(vb, mode);
    rbt_vb_emit(vb, indexed);
    rbt_vb_emit(vb, instances);
    rbt_vb_emit(vb, (uint32_t)bias);
    rbt_vb_emit(vb, first_instance);
    rbt_vb_emit(vb, 0U); /* primitive_restart */
    rbt_vb_emit(vb, 0U); /* restart_index */
    rbt_vb_emit(vb, indexed ? 0U : start);
    rbt_vb_emit(vb, indexed ? UINT32_MAX : start + count - 1U);
    rbt_vb_emit(vb, 0U); /* cso */
}

/* Freestanding tiny libc-free helpers shared by GPU C libraries. */
static inline void rbt_gpu_memset(void *dst, int val, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    for (size_t i = 0; i < n; i++) d[i] = (uint8_t)val;
}

static inline void rbt_gpu_memcpy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0; i < n; i++) d[i] = s[i];
}

static inline size_t rbt_gpu_strlen(const char *s) {
    size_t n = 0;
    if (!s) return 0;
    while (s[n] != '\0') n++;
    return n;
}

static inline int rbt_gpu_streq(const char *a, const char *b) {
    size_t i = 0;
    if (!a || !b) return 0;
    while (a[i] && b[i]) {
        if (a[i] != b[i]) return 0;
        i++;
    }
    return a[i] == b[i];
}

static inline void rbt_gpu_strcpy_lim(char *dst, size_t cap, const char *src) {
    size_t i = 0;
    if (cap == 0) return;
    while (src && src[i] && i + 1 < cap) {
        dst[i] = src[i];
        i++;
    }
    dst[i] = '\0';
}

/* Shared EGL <-> GLES2 internal bridge exported by libGLESv2.so.2 */
typedef struct rbt_gles_surface_desc {
    uint32_t width;
    uint32_t height;
    int64_t  shm_handle;
    uint8_t *shm_ptr;
    uint64_t shm_bytes;
} rbt_gles_surface_desc_t;

void rbt_gles_set_surface(const rbt_gles_surface_desc_t *desc);
int  rbt_gles_swap_buffers(void);

#endif /* RBT_VIRGL_PROTO_H */
