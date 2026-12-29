#ifndef RBT_VSOCK_PROTO_H
#define RBT_VSOCK_PROTO_H

/*
 * rbt_vsock_proto.h — Shared little-endian framing protocol between the
 * rbt-os Linux guest shims (user/linux-guest/) and the host compositor /
 * control endpoints (e.g., ../rbt-composit/src/VsockWaylandTransport.fs).
 *
 * Pure C11, zero external dependencies.
 */

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* ---------- Wire constants ---------- */

#define RBT_WL_MAGIC             0x52574C31u /* "RWL1" uint32 LE */
#define RBT_WL_HEADER_SIZE       12u
#define RBT_WL_MAX_PAYLOAD       (16u * 1024u * 1024u)
#define RBT_WL_SHM_CHUNK_SIZE    (64u * 1024u)
#define RBT_WL_MAX_POOLS         64u
#define RBT_WL_MAX_POOL_SIZE     (256u * 1024u * 1024u)

#define RBT_WL_FRAME_WIRE        1u /* raw Wayland protocol bytes */
#define RBT_WL_FRAME_SHM_CREATE  2u /* u32 pool_id, u32 size */
#define RBT_WL_FRAME_SHM_DATA    3u /* u32 pool_id, u32 offset, u32 length, bytes */
#define RBT_WL_FRAME_SHM_RESIZE  4u /* u32 pool_id, u32 new_size */
#define RBT_WL_FRAME_SHM_CLOSE   5u /* u32 pool_id */

#define RBT_WL_SHM_CREATE_SIZE   8u
#define RBT_WL_SHM_DATA_HDR_SIZE 12u
#define RBT_WL_SHM_RESIZE_SIZE   8u
#define RBT_WL_SHM_CLOSE_SIZE    4u

/* ---------- Control RPC constants (portal + system-linux agent) ---------- */

#define RBT_CTL_MAGIC            0x52435431u /* "RCT1" uint32 LE */
#define RBT_CTL_HEADER_SIZE      12u
#define RBT_CTL_MAX_PAYLOAD      (1024u * 1024u)
#define RBT_CLIPBOARD_MAX_BYTES  (256u * 1024u)

#define RBT_CTL_FLAG_NONE        0u

/* Portal RPC message types */
#define RBT_CTL_PORTAL_FILE_OPEN     0x0101u
#define RBT_CTL_PORTAL_FILE_SAVE     0x0102u
#define RBT_CTL_PORTAL_OPEN_URI      0x0103u
#define RBT_CTL_PORTAL_CLIPBOARD_GET 0x0104u
#define RBT_CTL_PORTAL_CLIPBOARD_SET 0x0105u

/* System Linux agent RPC message types */
#define RBT_CTL_SYSTEM_LINUX_REQUEST     0x0201u
#define RBT_CTL_INSTALL_PROGRESS     0x0202u

/* VirGL / Gpu/1 3D command forwarding RPC message types */
#define RBT_CTL_GPU_RESOURCE_CREATE  0x0301u
#define RBT_CTL_GPU_RESOURCE_DESTROY 0x0302u
#define RBT_CTL_GPU_SUBMIT_3D        0x0303u
#define RBT_CTL_GPU_PRESENT          0x0304u

/* PCM audio forwarding RPC message types */
#define RBT_CTL_AUDIO_PCM_SUBMIT     0x0401u
#define RBT_CTL_AUDIO_PCM_DRAIN      0x0402u

/* Common RPC response message types */
#define RBT_CTL_RESP_OK              0x8001u
#define RBT_CTL_RESP_ERR             0x8002u

/* Default AF_VSOCK ports */
#define RBT_VSOCK_CID_HOST           2u
#define RBT_WL_VSOCK_PORT            5000u
#define RBT_PORTAL_VSOCK_PORT        5001u
#define RBT_SYSTEM_LINUX_VSOCK_PORT      5002u

/* ---------- VirGL / Gpu/1 3D bounds & constants (matching GpuRenderSeam) ---------- */

#define RBT_GPU_SLOTS_PER_CLIENT       16u
#define RBT_GPU_MAX_GENERATION         0x00FFFFFFu
#define RBT_GPU_MAX_WIDTH              1024u
#define RBT_GPU_MAX_HEIGHT             1024u
#define RBT_GPU_MAX_BYTES              (4u * 1024u * 1024u)
#define RBT_GPU_MAX_VERTEX_BYTES       65536u
#define RBT_GPU_MAX_BUFFER_BYTES       262144u
#define RBT_GPU_MAX_SUBMIT_BYTES       65504u /* 65536 - 32B VirtIO-GPU SUBMIT_3D hdr */
#define RBT_GPU_MAX_OBJECTS_PER_SUBMIT 128u

#define RBT_GPU_RESOURCE_CREATE_SIZE   24u
#define RBT_GPU_RESOURCE_DESTROY_SIZE  4u
#define RBT_GPU_SUBMIT_3D_HDR_SIZE     16u
#define RBT_GPU_PRESENT_SIZE           24u
#define RBT_GPU_RESP_SIZE              8u

/* Resource targets */
#define RBT_GPU_TARGET_BUFFER          0u
#define RBT_GPU_TARGET_TEX2D           2u

/* Resource formats */
#define RBT_GPU_FMT_BGRA8_UNORM        1u
#define RBT_GPU_FMT_RGBA8_UNORM        2u
#define RBT_GPU_FMT_R8_UNORM           3u
#define RBT_GPU_FMT_DEPTH32F           4u

/* Bind flags (Gallium PIPE_BIND_* allowlist) */
#define RBT_GPU_BIND_DEPTH_STENCIL     0x00001u
#define RBT_GPU_BIND_RENDER_TARGET     0x00002u
#define RBT_GPU_BIND_SAMPLER_VIEW      0x00008u
#define RBT_GPU_BIND_VERTEX_BUFFER     0x00010u
#define RBT_GPU_BIND_INDEX_BUFFER      0x00020u
#define RBT_GPU_BIND_CONSTANT_BUFFER   0x00040u
#define RBT_GPU_BIND_SCANOUT           0x40000u
#define RBT_GPU_BIND_BUFFER_MASK       0x00070u
#define RBT_GPU_BIND_DEPTH_MASK        0x00009u
#define RBT_GPU_BIND_COLOR_MASK        0x4000Au
#define RBT_GPU_BIND_ALLOWED_MASK      0x4007Bu

/* VirGL3D command opcodes (virgl_protocol.h / GpuRenderSeam) */
#define RBT_VIRGL_CCMD_NOP                   0u
#define RBT_VIRGL_CCMD_CREATE_OBJECT         1u
#define RBT_VIRGL_CCMD_BIND_OBJECT           2u
#define RBT_VIRGL_CCMD_DESTROY_OBJECT        3u
#define RBT_VIRGL_CCMD_SET_VIEWPORT_STATE    4u
#define RBT_VIRGL_CCMD_SET_FRAMEBUFFER_STATE 5u
#define RBT_VIRGL_CCMD_SET_VERTEX_BUFFERS    6u
#define RBT_VIRGL_CCMD_CLEAR                 7u
#define RBT_VIRGL_CCMD_DRAW_VBO              8u
#define RBT_VIRGL_CCMD_RESOURCE_INLINE_WRITE 9u
#define RBT_VIRGL_CCMD_SET_SAMPLER_VIEWS     10u
#define RBT_VIRGL_CCMD_SET_INDEX_BUFFER      11u
#define RBT_VIRGL_CCMD_SET_CONSTANT_BUFFER   12u
#define RBT_VIRGL_CCMD_SET_STENCIL_REF       13u
#define RBT_VIRGL_CCMD_SET_BLEND_COLOR       14u
#define RBT_VIRGL_CCMD_SET_SCISSOR_STATE     15u
#define RBT_VIRGL_CCMD_BLIT                  16u
#define RBT_VIRGL_CCMD_RESOURCE_COPY_REGION  17u
#define RBT_VIRGL_CCMD_BIND_SAMPLER_STATES   18u
#define RBT_VIRGL_CCMD_SET_CLIP_STATE        23u
#define RBT_VIRGL_CCMD_SET_SAMPLE_MASK       24u
#define RBT_VIRGL_CCMD_SET_UNIFORM_BUFFER    27u
#define RBT_VIRGL_CCMD_BIND_SHADER           31u
#define RBT_VIRGL_CCMD_SET_MIN_SAMPLES       33u
#define RBT_VIRGL_CCMD_END_TRANSFERS         44u

/* VirGL3D object types */
#define RBT_VIRGL_OBJ_BLEND                  1u
#define RBT_VIRGL_OBJ_RASTERIZER             2u
#define RBT_VIRGL_OBJ_DSA                    3u
#define RBT_VIRGL_OBJ_SHADER                 4u
#define RBT_VIRGL_OBJ_VERTEX_ELEMENTS        5u
#define RBT_VIRGL_OBJ_SAMPLER_VIEW           6u
#define RBT_VIRGL_OBJ_SAMPLER_STATE          7u
#define RBT_VIRGL_OBJ_SURFACE                8u
#define RBT_VIRGL_OBJ_QUERY                  9u
#define RBT_VIRGL_OBJ_STREAMOUT_TARGET       10u
#define RBT_VIRGL_OBJ_MSAA_SURFACE           11u
#define RBT_VIRGL_OBJ_MAX                    11u
#define RBT_VIRGL_MAX_COLOR_BUFS             8u

/* ---------- PCM audio bounds & constants ---------- */

#define RBT_AUDIO_HDR_SIZE           20u
#define RBT_AUDIO_DRAIN_REQ_SIZE     4u
#define RBT_AUDIO_STATUS_RESP_SIZE   12u
#define RBT_AUDIO_FMT_S16LE          1u
#define RBT_AUDIO_FMT_F32LE          2u
#define RBT_AUDIO_MIN_RATE_HZ        8000u
#define RBT_AUDIO_MAX_RATE_HZ        192000u
#define RBT_AUDIO_MAX_CHANNELS       8u
#define RBT_AUDIO_MAX_PCM_BYTES      (256u * 1024u)

/* ---------- Error codes ---------- */

#define RBT_PROTO_OK             0
#define RBT_PROTO_ERR_BAD_MAGIC  (-1)
#define RBT_PROTO_ERR_BAD_TYPE   (-2)
#define RBT_PROTO_ERR_TOO_LARGE  (-3)
#define RBT_PROTO_ERR_SHORT      (-4)
#define RBT_PROTO_ERR_BAD_ARG    (-5)
#define RBT_PROTO_ERR_BAD_FLAGS  (-6)
#define RBT_PROTO_ERR_BAD_HANDLE (-7)
#define RBT_PROTO_ERR_BAD_FORMAT (-8)
#define RBT_PROTO_ERR_BAD_DIMS   (-9)
#define RBT_PROTO_ERR_BAD_BOUNDS (-10)
#define RBT_PROTO_ERR_BAD_BIND   (-11)
#define RBT_PROTO_ERR_TABLE_FULL (-12)
#define RBT_PROTO_ERR_BAD_STREAM (-13)
#define RBT_PROTO_ERR_BAD_OPCODE (-14)
#define RBT_PROTO_ERR_BAD_OBJECT (-15)

/* ---------- Header structs ---------- */

typedef struct rbt_wl_header {
    uint32_t magic;
    uint16_t frame_type;
    uint16_t flags;
    uint32_t payload_len;
} rbt_wl_header_t;

typedef struct rbt_ctl_header {
    uint32_t magic;
    uint16_t msg_type;
    uint16_t flags;
    uint32_t payload_len;
} rbt_ctl_header_t;

_Static_assert(RBT_WL_HEADER_SIZE == 12u, "RWL1 header must be 12 bytes");
_Static_assert(RBT_CTL_HEADER_SIZE == 12u, "RCT1 header must be 12 bytes");
_Static_assert(RBT_WL_MAX_PAYLOAD == 16u * 1024u * 1024u, "max payload must be 16 MiB");
_Static_assert(RBT_WL_SHM_CHUNK_SIZE == 64u * 1024u, "SHM chunk must be 64 KiB");

/* ---------- Explicit little-endian helpers ---------- */

static inline void rbt_put_le16(uint8_t out[2], uint16_t v) {
    out[0] = (uint8_t)(v & 0xFFu);
    out[1] = (uint8_t)((v >> 8) & 0xFFu);
}

static inline void rbt_put_le32(uint8_t out[4], uint32_t v) {
    out[0] = (uint8_t)(v & 0xFFu);
    out[1] = (uint8_t)((v >> 8) & 0xFFu);
    out[2] = (uint8_t)((v >> 16) & 0xFFu);
    out[3] = (uint8_t)((v >> 24) & 0xFFu);
}

static inline uint16_t rbt_get_le16(const uint8_t in[2]) {
    return (uint16_t)((uint16_t)in[0] | ((uint16_t)in[1] << 8));
}

static inline uint32_t rbt_get_le32(const uint8_t in[4]) {
    return (uint32_t)in[0] |
           ((uint32_t)in[1] << 8) |
           ((uint32_t)in[2] << 16) |
           ((uint32_t)in[3] << 24);
}

/* ---------- RWL1 framing ---------- */

static inline int rbt_wl_frame_type_valid(uint16_t t) {
    return (t >= RBT_WL_FRAME_WIRE && t <= RBT_WL_FRAME_SHM_CLOSE);
}

static inline int rbt_wl_validate_header(const rbt_wl_header_t *hdr) {
    if (!hdr) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (hdr->magic != RBT_WL_MAGIC) {
        return RBT_PROTO_ERR_BAD_MAGIC;
    }
    if (!rbt_wl_frame_type_valid(hdr->frame_type)) {
        return RBT_PROTO_ERR_BAD_TYPE;
    }
    if (hdr->flags != 0u) {
        return RBT_PROTO_ERR_BAD_FLAGS;
    }
    if (hdr->payload_len > RBT_WL_MAX_PAYLOAD) {
        return RBT_PROTO_ERR_TOO_LARGE;
    }
    switch (hdr->frame_type) {
    case RBT_WL_FRAME_SHM_CREATE:
        if (hdr->payload_len != RBT_WL_SHM_CREATE_SIZE) {
            return RBT_PROTO_ERR_SHORT;
        }
        break;
    case RBT_WL_FRAME_SHM_DATA:
        if (hdr->payload_len < RBT_WL_SHM_DATA_HDR_SIZE) {
            return RBT_PROTO_ERR_SHORT;
        }
        break;
    case RBT_WL_FRAME_SHM_RESIZE:
        if (hdr->payload_len != RBT_WL_SHM_RESIZE_SIZE) {
            return RBT_PROTO_ERR_SHORT;
        }
        break;
    case RBT_WL_FRAME_SHM_CLOSE:
        if (hdr->payload_len != RBT_WL_SHM_CLOSE_SIZE) {
            return RBT_PROTO_ERR_SHORT;
        }
        break;
    case RBT_WL_FRAME_WIRE:
    default:
        break;
    }
    return RBT_PROTO_OK;
}

static inline int rbt_wl_encode_header(uint8_t out[RBT_WL_HEADER_SIZE],
                                       const rbt_wl_header_t *hdr) {
    int rc;
    if (!out || !hdr) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rc = rbt_wl_validate_header(hdr);
    if (rc != RBT_PROTO_OK) {
        return rc;
    }
    rbt_put_le32(out + 0, hdr->magic);
    rbt_put_le16(out + 4, hdr->frame_type);
    rbt_put_le16(out + 6, hdr->flags);
    rbt_put_le32(out + 8, hdr->payload_len);
    return RBT_PROTO_OK;
}

static inline int rbt_wl_decode_header(const uint8_t in[RBT_WL_HEADER_SIZE],
                                       rbt_wl_header_t *out) {
    rbt_wl_header_t hdr;
    int rc;
    if (!in || !out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    hdr.magic = rbt_get_le32(in + 0);
    hdr.frame_type = rbt_get_le16(in + 4);
    hdr.flags = rbt_get_le16(in + 6);
    hdr.payload_len = rbt_get_le32(in + 8);
    rc = rbt_wl_validate_header(&hdr);
    if (rc != RBT_PROTO_OK) {
        return rc;
    }
    *out = hdr;
    return RBT_PROTO_OK;
}

/* ---------- RWL1 SHM payload helpers ---------- */

static inline int rbt_wl_encode_shm_create(uint8_t out[RBT_WL_SHM_CREATE_SIZE],
                                           uint32_t pool_id,
                                           uint32_t size) {
    if (!out || pool_id == 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rbt_put_le32(out + 0, pool_id);
    rbt_put_le32(out + 4, size);
    return RBT_PROTO_OK;
}

static inline int rbt_wl_decode_shm_create(const uint8_t *in, size_t len,
                                           uint32_t *pool_id, uint32_t *size) {
    uint32_t pid;
    if (!in || !pool_id || !size) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_WL_SHM_CREATE_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    pid = rbt_get_le32(in + 0);
    if (pid == 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    *pool_id = pid;
    *size = rbt_get_le32(in + 4);
    return RBT_PROTO_OK;
}

static inline int rbt_wl_encode_shm_data_hdr(uint8_t out[RBT_WL_SHM_DATA_HDR_SIZE],
                                             uint32_t pool_id,
                                             uint32_t offset,
                                             uint32_t length) {
    if (!out || pool_id == 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (length > RBT_WL_MAX_PAYLOAD - RBT_WL_SHM_DATA_HDR_SIZE) {
        return RBT_PROTO_ERR_TOO_LARGE;
    }
    rbt_put_le32(out + 0, pool_id);
    rbt_put_le32(out + 4, offset);
    rbt_put_le32(out + 8, length);
    return RBT_PROTO_OK;
}

static inline int rbt_wl_decode_shm_data_hdr(const uint8_t *in, size_t len,
                                             uint32_t *pool_id,
                                             uint32_t *offset,
                                             uint32_t *length) {
    uint32_t pid;
    uint32_t dlen;
    if (!in || !pool_id || !offset || !length) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len < RBT_WL_SHM_DATA_HDR_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    pid = rbt_get_le32(in + 0);
    dlen = rbt_get_le32(in + 8);
    if (pid == 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (dlen > RBT_WL_MAX_PAYLOAD - RBT_WL_SHM_DATA_HDR_SIZE) {
        return RBT_PROTO_ERR_TOO_LARGE;
    }
    if (len != (size_t)RBT_WL_SHM_DATA_HDR_SIZE + (size_t)dlen) {
        return RBT_PROTO_ERR_SHORT;
    }
    *pool_id = pid;
    *offset = rbt_get_le32(in + 4);
    *length = dlen;
    return RBT_PROTO_OK;
}

static inline int rbt_wl_encode_shm_resize(uint8_t out[RBT_WL_SHM_RESIZE_SIZE],
                                           uint32_t pool_id,
                                           uint32_t new_size) {
    if (!out || pool_id == 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rbt_put_le32(out + 0, pool_id);
    rbt_put_le32(out + 4, new_size);
    return RBT_PROTO_OK;
}

static inline int rbt_wl_decode_shm_resize(const uint8_t *in, size_t len,
                                           uint32_t *pool_id, uint32_t *new_size) {
    uint32_t pid;
    if (!in || !pool_id || !new_size) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_WL_SHM_RESIZE_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    pid = rbt_get_le32(in + 0);
    if (pid == 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    *pool_id = pid;
    *new_size = rbt_get_le32(in + 4);
    return RBT_PROTO_OK;
}

static inline int rbt_wl_encode_shm_close(uint8_t out[RBT_WL_SHM_CLOSE_SIZE],
                                          uint32_t pool_id) {
    if (!out || pool_id == 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rbt_put_le32(out + 0, pool_id);
    return RBT_PROTO_OK;
}

static inline int rbt_wl_decode_shm_close(const uint8_t *in, size_t len,
                                          uint32_t *pool_id) {
    uint32_t pid;
    if (!in || !pool_id) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_WL_SHM_CLOSE_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    pid = rbt_get_le32(in + 0);
    if (pid == 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    *pool_id = pid;
    return RBT_PROTO_OK;
}

/* ---------- RCT1 control RPC framing ---------- */

static inline int rbt_ctl_msg_type_valid(uint16_t t) {
    switch (t) {
    case RBT_CTL_PORTAL_FILE_OPEN:
    case RBT_CTL_PORTAL_FILE_SAVE:
    case RBT_CTL_PORTAL_OPEN_URI:
    case RBT_CTL_PORTAL_CLIPBOARD_GET:
    case RBT_CTL_PORTAL_CLIPBOARD_SET:
    case RBT_CTL_SYSTEM_LINUX_REQUEST:
    case RBT_CTL_INSTALL_PROGRESS:
    case RBT_CTL_GPU_RESOURCE_CREATE:
    case RBT_CTL_GPU_RESOURCE_DESTROY:
    case RBT_CTL_GPU_SUBMIT_3D:
    case RBT_CTL_GPU_PRESENT:
    case RBT_CTL_AUDIO_PCM_SUBMIT:
    case RBT_CTL_AUDIO_PCM_DRAIN:
    case RBT_CTL_RESP_OK:
    case RBT_CTL_RESP_ERR:
        return 1;
    default:
        return 0;
    }
}

static inline int rbt_ctl_validate_header(const rbt_ctl_header_t *hdr) {
    if (!hdr) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (hdr->magic != RBT_CTL_MAGIC) {
        return RBT_PROTO_ERR_BAD_MAGIC;
    }
    if (!rbt_ctl_msg_type_valid(hdr->msg_type)) {
        return RBT_PROTO_ERR_BAD_TYPE;
    }
    if (hdr->flags != RBT_CTL_FLAG_NONE) {
        return RBT_PROTO_ERR_BAD_FLAGS;
    }
    if (hdr->payload_len > RBT_CTL_MAX_PAYLOAD) {
        return RBT_PROTO_ERR_TOO_LARGE;
    }
    return RBT_PROTO_OK;
}

static inline int rbt_ctl_encode_header(uint8_t out[RBT_CTL_HEADER_SIZE],
                                        const rbt_ctl_header_t *hdr) {
    int rc;
    if (!out || !hdr) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rc = rbt_ctl_validate_header(hdr);
    if (rc != RBT_PROTO_OK) {
        return rc;
    }
    rbt_put_le32(out + 0, hdr->magic);
    rbt_put_le16(out + 4, hdr->msg_type);
    rbt_put_le16(out + 6, hdr->flags);
    rbt_put_le32(out + 8, hdr->payload_len);
    return RBT_PROTO_OK;
}

static inline int rbt_ctl_decode_header(const uint8_t in[RBT_CTL_HEADER_SIZE],
                                        rbt_ctl_header_t *out) {
    rbt_ctl_header_t hdr;
    int rc;
    if (!in || !out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    hdr.magic = rbt_get_le32(in + 0);
    hdr.msg_type = rbt_get_le16(in + 4);
    hdr.flags = rbt_get_le16(in + 6);
    hdr.payload_len = rbt_get_le32(in + 8);
    rc = rbt_ctl_validate_header(&hdr);
    if (rc != RBT_PROTO_OK) {
        return rc;
    }
    *out = hdr;
    return RBT_PROTO_OK;
}

/* ---------- VirGL / Gpu/1 3D wire structs & validators ---------- */

typedef struct rbt_gpu_create_req {
    uint32_t target;
    uint32_t format;
    uint32_t bind;
    uint32_t width;
    uint32_t height;
    uint32_t byte_size;
} rbt_gpu_create_req_t;

typedef struct rbt_gpu_submit3d_hdr {
    uint32_t target_handle;
    uint32_t vertex_handle;
    uint32_t clear_rgb;
    uint32_t stream_bytes;
} rbt_gpu_submit3d_hdr_t;

typedef struct rbt_gpu_present_req {
    uint32_t handle;
    uint32_t offset;
    uint32_t length;
    uint32_t stride;
    uint32_t format;
    uint32_t flags;
} rbt_gpu_present_req_t;

typedef struct rbt_gpu_resp {
    uint32_t handle;
    uint32_t fence;
} rbt_gpu_resp_t;

_Static_assert(RBT_GPU_RESOURCE_CREATE_SIZE == 24u, "GPU create req must be 24 bytes");
_Static_assert(RBT_GPU_SUBMIT_3D_HDR_SIZE == 16u, "GPU submit3d hdr must be 16 bytes");
_Static_assert(RBT_GPU_PRESENT_SIZE == 24u, "GPU present req must be 24 bytes");
_Static_assert(RBT_GPU_RESP_SIZE == 8u, "GPU resp must be 8 bytes");
_Static_assert(RBT_GPU_MAX_SUBMIT_BYTES == 65504u, "GPU submit3d max must match GpuRenderSeam");
_Static_assert(RBT_AUDIO_HDR_SIZE == 20u, "Audio PCM header must be 20 bytes");
_Static_assert(RBT_AUDIO_STATUS_RESP_SIZE == 12u, "Audio status resp must be 12 bytes");

static inline uint32_t rbt_gpu_format_bpp(uint32_t format) {
    if (format == RBT_GPU_FMT_BGRA8_UNORM ||
        format == RBT_GPU_FMT_RGBA8_UNORM ||
        format == RBT_GPU_FMT_DEPTH32F) {
        return 4u;
    }
    if (format == RBT_GPU_FMT_R8_UNORM) {
        return 1u;
    }
    return 0u;
}

static inline int rbt_gpu_virgl_format_valid(uint32_t vfmt) {
    return vfmt == 1u || vfmt == 2u || vfmt == 18u ||
           vfmt == 64u || vfmt == 67u || vfmt == 134u;
}

static inline uint32_t rbt_gpu_handle_of(uint32_t slot_idx, uint32_t generation) {
    return ((generation - 1u) << 4) | (slot_idx & (RBT_GPU_SLOTS_PER_CLIENT - 1u));
}

static inline int rbt_gpu_validate_create_req(const rbt_gpu_create_req_t *req) {
    uint32_t bpp;
    if (!req) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    bpp = rbt_gpu_format_bpp(req->format);
    if (bpp == 0u) {
        return RBT_PROTO_ERR_BAD_FORMAT;
    }
    if (req->bind == 0u || (req->bind & ~RBT_GPU_BIND_ALLOWED_MASK) != 0u) {
        return RBT_PROTO_ERR_BAD_BIND;
    }
    if (req->target == RBT_GPU_TARGET_BUFFER) {
        uint32_t max_bytes;
        if (req->format != RBT_GPU_FMT_R8_UNORM) {
            return RBT_PROTO_ERR_BAD_FORMAT;
        }
        if ((req->bind & ~RBT_GPU_BIND_BUFFER_MASK) != 0u) {
            return RBT_PROTO_ERR_BAD_BIND;
        }
        max_bytes = ((req->bind & RBT_GPU_BIND_VERTEX_BUFFER) != 0u)
                        ? RBT_GPU_MAX_VERTEX_BYTES
                        : RBT_GPU_MAX_BUFFER_BYTES;
        if (req->width < 1u || req->width > max_bytes || req->height != 1u) {
            return RBT_PROTO_ERR_BAD_DIMS;
        }
        if (req->byte_size < req->width || req->byte_size > max_bytes) {
            return RBT_PROTO_ERR_BAD_BOUNDS;
        }
        return RBT_PROTO_OK;
    }
    if (req->target == RBT_GPU_TARGET_TEX2D) {
        uint64_t needed;
        if (bpp != 4u) {
            return RBT_PROTO_ERR_BAD_FORMAT;
        }
        if (req->format == RBT_GPU_FMT_DEPTH32F) {
            if ((req->bind & RBT_GPU_BIND_DEPTH_STENCIL) == 0u ||
                (req->bind & ~RBT_GPU_BIND_DEPTH_MASK) != 0u) {
                return RBT_PROTO_ERR_BAD_BIND;
            }
        } else if ((req->bind & ~RBT_GPU_BIND_COLOR_MASK) != 0u) {
            return RBT_PROTO_ERR_BAD_BIND;
        }
        if (req->width < 1u || req->width > RBT_GPU_MAX_WIDTH ||
            req->height < 1u || req->height > RBT_GPU_MAX_HEIGHT) {
            return RBT_PROTO_ERR_BAD_DIMS;
        }
        needed = (uint64_t)req->width * (uint64_t)req->height * (uint64_t)bpp;
        if (needed > (uint64_t)RBT_GPU_MAX_BYTES) {
            return RBT_PROTO_ERR_BAD_DIMS;
        }
        if ((uint64_t)req->byte_size < needed || req->byte_size > RBT_GPU_MAX_BYTES) {
            return RBT_PROTO_ERR_BAD_BOUNDS;
        }
        return RBT_PROTO_OK;
    }
    return RBT_PROTO_ERR_BAD_ARG;
}

static inline int rbt_gpu_encode_create_req(uint8_t out[RBT_GPU_RESOURCE_CREATE_SIZE],
                                            const rbt_gpu_create_req_t *req) {
    int rc;
    if (!out || !req) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rc = rbt_gpu_validate_create_req(req);
    if (rc != RBT_PROTO_OK) {
        return rc;
    }
    rbt_put_le32(out + 0, req->target);
    rbt_put_le32(out + 4, req->format);
    rbt_put_le32(out + 8, req->bind);
    rbt_put_le32(out + 12, req->width);
    rbt_put_le32(out + 16, req->height);
    rbt_put_le32(out + 20, req->byte_size);
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_decode_create_req(const uint8_t *in, size_t len,
                                            rbt_gpu_create_req_t *out) {
    rbt_gpu_create_req_t req;
    int rc;
    if (!in || !out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_GPU_RESOURCE_CREATE_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    req.target = rbt_get_le32(in + 0);
    req.format = rbt_get_le32(in + 4);
    req.bind = rbt_get_le32(in + 8);
    req.width = rbt_get_le32(in + 12);
    req.height = rbt_get_le32(in + 16);
    req.byte_size = rbt_get_le32(in + 20);
    rc = rbt_gpu_validate_create_req(&req);
    if (rc != RBT_PROTO_OK) {
        return rc;
    }
    *out = req;
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_encode_destroy_req(uint8_t out[RBT_GPU_RESOURCE_DESTROY_SIZE],
                                             uint32_t handle) {
    if (!out || handle == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    rbt_put_le32(out + 0, handle);
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_decode_destroy_req(const uint8_t *in, size_t len,
                                             uint32_t *handle_out) {
    uint32_t h;
    if (!in || !handle_out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_GPU_RESOURCE_DESTROY_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    h = rbt_get_le32(in + 0);
    if (h == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    *handle_out = h;
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_encode_submit3d_hdr(uint8_t out[RBT_GPU_SUBMIT_3D_HDR_SIZE],
                                              const rbt_gpu_submit3d_hdr_t *hdr) {
    if (!out || !hdr) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (hdr->target_handle == 0u || hdr->vertex_handle == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    if ((hdr->clear_rgb >> 24) != 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (hdr->stream_bytes < 4u || hdr->stream_bytes > RBT_GPU_MAX_SUBMIT_BYTES ||
        (hdr->stream_bytes & 3u) != 0u) {
        return RBT_PROTO_ERR_BAD_BOUNDS;
    }
    rbt_put_le32(out + 0, hdr->target_handle);
    rbt_put_le32(out + 4, hdr->vertex_handle);
    rbt_put_le32(out + 8, hdr->clear_rgb);
    rbt_put_le32(out + 12, hdr->stream_bytes);
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_decode_submit3d_hdr(const uint8_t *in, size_t len,
                                              rbt_gpu_submit3d_hdr_t *out) {
    rbt_gpu_submit3d_hdr_t hdr;
    if (!in || !out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len < RBT_GPU_SUBMIT_3D_HDR_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    hdr.target_handle = rbt_get_le32(in + 0);
    hdr.vertex_handle = rbt_get_le32(in + 4);
    hdr.clear_rgb = rbt_get_le32(in + 8);
    hdr.stream_bytes = rbt_get_le32(in + 12);
    if (hdr.target_handle == 0u || hdr.vertex_handle == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    if ((hdr.clear_rgb >> 24) != 0u) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (hdr.stream_bytes < 4u || hdr.stream_bytes > RBT_GPU_MAX_SUBMIT_BYTES ||
        (hdr.stream_bytes & 3u) != 0u) {
        return RBT_PROTO_ERR_BAD_BOUNDS;
    }
    if (len != (size_t)RBT_GPU_SUBMIT_3D_HDR_SIZE + (size_t)hdr.stream_bytes) {
        return RBT_PROTO_ERR_SHORT;
    }
    *out = hdr;
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_encode_present_req(uint8_t out[RBT_GPU_PRESENT_SIZE],
                                             const rbt_gpu_present_req_t *req) {
    if (!out || !req) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (req->handle == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    if (req->flags != 0u) {
        return RBT_PROTO_ERR_BAD_FLAGS;
    }
    if (rbt_gpu_format_bpp(req->format) != 4u || req->format == RBT_GPU_FMT_DEPTH32F) {
        return RBT_PROTO_ERR_BAD_FORMAT;
    }
    if (req->length == 0u || (req->stride & 3u) != 0u || req->stride == 0u) {
        return RBT_PROTO_ERR_BAD_BOUNDS;
    }
    rbt_put_le32(out + 0, req->handle);
    rbt_put_le32(out + 4, req->offset);
    rbt_put_le32(out + 8, req->length);
    rbt_put_le32(out + 12, req->stride);
    rbt_put_le32(out + 16, req->format);
    rbt_put_le32(out + 20, req->flags);
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_decode_present_req(const uint8_t *in, size_t len,
                                             rbt_gpu_present_req_t *out) {
    rbt_gpu_present_req_t req;
    if (!in || !out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_GPU_PRESENT_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    req.handle = rbt_get_le32(in + 0);
    req.offset = rbt_get_le32(in + 4);
    req.length = rbt_get_le32(in + 8);
    req.stride = rbt_get_le32(in + 12);
    req.format = rbt_get_le32(in + 16);
    req.flags = rbt_get_le32(in + 20);
    if (req.handle == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    if (req.flags != 0u) {
        return RBT_PROTO_ERR_BAD_FLAGS;
    }
    if (rbt_gpu_format_bpp(req.format) != 4u || req.format == RBT_GPU_FMT_DEPTH32F) {
        return RBT_PROTO_ERR_BAD_FORMAT;
    }
    if (req.length == 0u || (req.stride & 3u) != 0u || req.stride == 0u) {
        return RBT_PROTO_ERR_BAD_BOUNDS;
    }
    *out = req;
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_encode_resp(uint8_t out[RBT_GPU_RESP_SIZE],
                                      uint32_t handle, uint32_t fence) {
    if (!out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rbt_put_le32(out + 0, handle);
    rbt_put_le32(out + 4, fence);
    return RBT_PROTO_OK;
}

static inline int rbt_gpu_decode_resp(const uint8_t *in, size_t len,
                                      rbt_gpu_resp_t *out) {
    if (!in || !out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_GPU_RESP_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    out->handle = rbt_get_le32(in + 0);
    out->fence = rbt_get_le32(in + 4);
    return RBT_PROTO_OK;
}

static inline uint32_t rbt_gpu_map_res_id(const uint32_t *client_ids,
                                          const uint32_t *device_ids,
                                          size_t res_count,
                                          uint32_t client_id) {
    size_t i;
    if (client_id == 0u) {
        return 0u;
    }
    for (i = 0; i < res_count; i++) {
        if (client_ids[i] == client_id) {
            return device_ids[i];
        }
    }
    return 0u;
}

static inline int rbt_gpu_find_obj(const uint32_t *obj_handles, uint32_t handle) {
    size_t i;
    for (i = 0; i < RBT_GPU_MAX_OBJECTS_PER_SUBMIT; i++) {
        if (obj_handles[i] == handle) {
            return (int)i;
        }
    }
    return -1;
}

static inline int rbt_gpu_check_obj(const uint32_t *obj_handles,
                                    const uint32_t *obj_types,
                                    uint32_t handle, uint32_t expected_type) {
    int idx;
    if (handle == 0u) {
        return 1;
    }
    idx = rbt_gpu_find_obj(obj_handles, handle);
    return (idx >= 0 && obj_types[idx] == expected_type) ? 1 : 0;
}

/*
 * Validate and rewrite a VirGL3D dword command stream (parity with
 * GpuRenderSeam.renderValidateAndRewriteStream). Every client resource handle
 * is rewritten into out_words as its corresponding private device ID.
 */
static inline int rbt_gpu_validate_virgl_stream(const uint32_t *words,
                                                size_t word_count,
                                                const uint32_t *client_res_ids,
                                                const uint32_t *device_res_ids,
                                                size_t res_count,
                                                uint32_t *out_words) {
    uint32_t obj_handles[RBT_GPU_MAX_OBJECTS_PER_SUBMIT];
    uint32_t obj_types[RBT_GPU_MAX_OBJECTS_PER_SUBMIT];
    size_t pos = 0u;
    size_t k;

    if (!words || !out_words) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (res_count > 0u && (!client_res_ids || !device_res_ids)) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (word_count < 1u || word_count > (RBT_GPU_MAX_SUBMIT_BYTES / 4u)) {
        return RBT_PROTO_ERR_BAD_BOUNDS;
    }
    for (k = 0; k < RBT_GPU_MAX_OBJECTS_PER_SUBMIT; k++) {
        obj_handles[k] = 0u;
        obj_types[k] = 0u;
    }

    while (pos < word_count) {
        uint32_t cmd0 = words[pos];
        uint32_t ccmd = cmd0 & 0xFFu;
        uint32_t obj_type = (cmd0 >> 8) & 0xFFu;
        uint32_t plen = (cmd0 >> 16) & 0xFFFFu;
        size_t remaining = word_count - pos - 1u;
        size_t p = pos + 1u;
        uint32_t i;

        if ((size_t)plen > remaining) {
            return RBT_PROTO_ERR_BAD_STREAM;
        }
        out_words[pos] = cmd0;
        for (i = 0; i < plen; i++) {
            out_words[p + i] = words[p + i];
        }

        switch (ccmd) {
        case RBT_VIRGL_CCMD_NOP:
            break;

        case RBT_VIRGL_CCMD_CREATE_OBJECT: {
            uint32_t handle;
            int free_idx;
            if (obj_type < 1u || obj_type > RBT_VIRGL_OBJ_MAX || plen < 1u) {
                return RBT_PROTO_ERR_BAD_OBJECT;
            }
            handle = words[p];
            if (handle == 0u || rbt_gpu_find_obj(obj_handles, handle) >= 0) {
                return RBT_PROTO_ERR_BAD_OBJECT;
            }
            free_idx = rbt_gpu_find_obj(obj_handles, 0u);
            if (free_idx < 0) {
                return RBT_PROTO_ERR_TABLE_FULL;
            }
            if (obj_type == RBT_VIRGL_OBJ_SURFACE) {
                uint32_t dev_id;
                if (plen != 5u) {
                    return RBT_PROTO_ERR_BAD_STREAM;
                }
                dev_id = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                            res_count, words[p + 1u]);
                if (dev_id == 0u) {
                    return RBT_PROTO_ERR_BAD_HANDLE;
                }
                if (!rbt_gpu_virgl_format_valid(words[p + 2u])) {
                    return RBT_PROTO_ERR_BAD_FORMAT;
                }
                out_words[p + 1u] = dev_id;
            } else if (obj_type == RBT_VIRGL_OBJ_SAMPLER_VIEW) {
                uint32_t dev_id;
                if (plen < 2u) {
                    return RBT_PROTO_ERR_BAD_STREAM;
                }
                dev_id = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                            res_count, words[p + 1u]);
                if (dev_id == 0u) {
                    return RBT_PROTO_ERR_BAD_HANDLE;
                }
                if (plen >= 3u && !rbt_gpu_virgl_format_valid(words[p + 2u] & 0x00FFFFFFu)) {
                    return RBT_PROTO_ERR_BAD_FORMAT;
                }
                out_words[p + 1u] = dev_id;
            } else if (obj_type == RBT_VIRGL_OBJ_SHADER) {
                uint32_t stage;
                uint32_t text_len;
                if (plen < 5u) {
                    return RBT_PROTO_ERR_BAD_STREAM;
                }
                stage = words[p + 1u];
                text_len = words[p + 2u];
                if (stage != 0u && stage != 1u) {
                    return RBT_PROTO_ERR_BAD_ARG;
                }
                if ((text_len & 0x80000000u) == 0u &&
                    (text_len < 1u || text_len > (plen - 5u) * 4u)) {
                    return RBT_PROTO_ERR_BAD_STREAM;
                }
            }
            obj_handles[free_idx] = handle;
            obj_types[free_idx] = obj_type;
            break;
        }

        case RBT_VIRGL_CCMD_BIND_OBJECT:
            if (obj_type < 1u || obj_type > RBT_VIRGL_OBJ_MAX || plen != 1u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            if (!rbt_gpu_check_obj(obj_handles, obj_types, words[p], obj_type)) {
                return RBT_PROTO_ERR_BAD_OBJECT;
            }
            break;

        case RBT_VIRGL_CCMD_DESTROY_OBJECT: {
            int idx;
            if (plen != 1u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            idx = rbt_gpu_find_obj(obj_handles, words[p]);
            if (idx < 0) {
                return RBT_PROTO_ERR_BAD_OBJECT;
            }
            obj_handles[idx] = 0u;
            obj_types[idx] = 0u;
            break;
        }

        case RBT_VIRGL_CCMD_SET_VIEWPORT_STATE:
            if (plen < 7u || ((plen - 1u) % 6u) != 0u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            break;

        case RBT_VIRGL_CCMD_SET_FRAMEBUFFER_STATE: {
            uint32_t nr_cbufs;
            if (plen < 2u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            nr_cbufs = words[p];
            if (nr_cbufs > RBT_VIRGL_MAX_COLOR_BUFS || plen != 2u + nr_cbufs) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            if (!rbt_gpu_check_obj(obj_handles, obj_types, words[p + 1u], RBT_VIRGL_OBJ_SURFACE)) {
                return RBT_PROTO_ERR_BAD_OBJECT;
            }
            for (i = 0; i < nr_cbufs; i++) {
                if (!rbt_gpu_check_obj(obj_handles, obj_types, words[p + 2u + i], RBT_VIRGL_OBJ_SURFACE)) {
                    return RBT_PROTO_ERR_BAD_OBJECT;
                }
            }
            break;
        }

        case RBT_VIRGL_CCMD_SET_VERTEX_BUFFERS:
            if (plen < 3u || (plen % 3u) != 0u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            for (i = 0; i < plen; i += 3u) {
                uint32_t res_id = words[p + i + 2u];
                if (res_id != 0u) {
                    uint32_t dev_id = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                                         res_count, res_id);
                    if (dev_id == 0u) {
                        return RBT_PROTO_ERR_BAD_HANDLE;
                    }
                    out_words[p + i + 2u] = dev_id;
                }
            }
            break;

        case RBT_VIRGL_CCMD_CLEAR:
            if (plen != 8u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            break;

        case RBT_VIRGL_CCMD_DRAW_VBO:
            if (plen != 12u && plen != 14u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            break;

        case RBT_VIRGL_CCMD_RESOURCE_INLINE_WRITE: {
            uint32_t dev_id;
            if (plen < 11u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            dev_id = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                        res_count, words[p]);
            if (dev_id == 0u) {
                return RBT_PROTO_ERR_BAD_HANDLE;
            }
            out_words[p] = dev_id;
            break;
        }

        case RBT_VIRGL_CCMD_SET_SAMPLER_VIEWS:
            if (plen < 2u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            for (i = 2u; i < plen; i++) {
                if (!rbt_gpu_check_obj(obj_handles, obj_types, words[p + i], RBT_VIRGL_OBJ_SAMPLER_VIEW)) {
                    return RBT_PROTO_ERR_BAD_OBJECT;
                }
            }
            break;

        case RBT_VIRGL_CCMD_SET_INDEX_BUFFER:
            if (plen != 1u && plen != 3u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            if (words[p] != 0u) {
                uint32_t dev_id = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                                     res_count, words[p]);
                if (dev_id == 0u) {
                    return RBT_PROTO_ERR_BAD_HANDLE;
                }
                out_words[p] = dev_id;
            }
            break;

        case RBT_VIRGL_CCMD_SET_CONSTANT_BUFFER:
            if (plen < 2u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            if (words[p] != 0u && words[p] != 1u) {
                return RBT_PROTO_ERR_BAD_ARG;
            }
            break;

        case RBT_VIRGL_CCMD_SET_STENCIL_REF:
            if (plen != 1u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            break;

        case RBT_VIRGL_CCMD_SET_BLEND_COLOR:
            if (plen != 4u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            break;

        case RBT_VIRGL_CCMD_SET_SCISSOR_STATE:
            if (plen < 3u || ((plen - 1u) % 2u) != 0u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            for (i = 1u; i < plen; i += 2u) {
                uint32_t min_xy = words[p + i];
                uint32_t max_xy = words[p + i + 1u];
                if ((min_xy & 0xFFFFu) > (max_xy & 0xFFFFu) ||
                    ((min_xy >> 16) & 0xFFFFu) > ((max_xy >> 16) & 0xFFFFu)) {
                    return RBT_PROTO_ERR_BAD_BOUNDS;
                }
            }
            break;

        case RBT_VIRGL_CCMD_BLIT: {
            uint32_t dst_dev;
            uint32_t src_dev;
            if (plen != 21u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            dst_dev = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                         res_count, words[p + 3u]);
            src_dev = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                         res_count, words[p + 12u]);
            if (dst_dev == 0u || src_dev == 0u) {
                return RBT_PROTO_ERR_BAD_HANDLE;
            }
            if (!rbt_gpu_virgl_format_valid(words[p + 5u]) ||
                !rbt_gpu_virgl_format_valid(words[p + 14u])) {
                return RBT_PROTO_ERR_BAD_FORMAT;
            }
            out_words[p + 3u] = dst_dev;
            out_words[p + 12u] = src_dev;
            break;
        }

        case RBT_VIRGL_CCMD_RESOURCE_COPY_REGION: {
            uint32_t dst_dev;
            uint32_t src_dev;
            if (plen != 13u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            dst_dev = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                         res_count, words[p]);
            src_dev = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                         res_count, words[p + 5u]);
            if (dst_dev == 0u || src_dev == 0u) {
                return RBT_PROTO_ERR_BAD_HANDLE;
            }
            out_words[p] = dst_dev;
            out_words[p + 5u] = src_dev;
            break;
        }

        case RBT_VIRGL_CCMD_BIND_SAMPLER_STATES:
            if (plen < 2u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            for (i = 2u; i < plen; i++) {
                if (!rbt_gpu_check_obj(obj_handles, obj_types, words[p + i], RBT_VIRGL_OBJ_SAMPLER_STATE)) {
                    return RBT_PROTO_ERR_BAD_OBJECT;
                }
            }
            break;

        case RBT_VIRGL_CCMD_SET_CLIP_STATE:
            if (plen != 32u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            break;

        case RBT_VIRGL_CCMD_SET_SAMPLE_MASK:
        case RBT_VIRGL_CCMD_SET_MIN_SAMPLES:
            if (plen != 1u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            break;

        case RBT_VIRGL_CCMD_SET_UNIFORM_BUFFER:
            if (plen != 5u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            if (words[p] != 0u && words[p] != 1u) {
                return RBT_PROTO_ERR_BAD_ARG;
            }
            if (words[p + 4u] != 0u) {
                uint32_t dev_id = rbt_gpu_map_res_id(client_res_ids, device_res_ids,
                                                     res_count, words[p + 4u]);
                if (dev_id == 0u) {
                    return RBT_PROTO_ERR_BAD_HANDLE;
                }
                out_words[p + 4u] = dev_id;
            }
            break;

        case RBT_VIRGL_CCMD_BIND_SHADER:
            if (plen != 2u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            if (words[p + 1u] != 0u && words[p + 1u] != 1u) {
                return RBT_PROTO_ERR_BAD_ARG;
            }
            if (!rbt_gpu_check_obj(obj_handles, obj_types, words[p], RBT_VIRGL_OBJ_SHADER)) {
                return RBT_PROTO_ERR_BAD_OBJECT;
            }
            break;

        case RBT_VIRGL_CCMD_END_TRANSFERS:
            if (plen != 0u) {
                return RBT_PROTO_ERR_BAD_STREAM;
            }
            break;

        default:
            return RBT_PROTO_ERR_BAD_OPCODE;
        }

        pos += 1u + (size_t)plen;
    }

    return RBT_PROTO_OK;
}

/* ---------- PCM audio wire structs & validators ---------- */

typedef struct rbt_audio_pcm_hdr {
    uint32_t stream_id;
    uint32_t sample_rate;
    uint16_t channels;
    uint16_t format;
    uint32_t frame_count;
    uint32_t pcm_bytes;
} rbt_audio_pcm_hdr_t;

typedef struct rbt_audio_status_resp {
    uint32_t stream_id;
    uint32_t total_frames;
    uint32_t total_bytes;
} rbt_audio_status_resp_t;

static inline uint32_t rbt_audio_sample_bytes(uint16_t format) {
    if (format == RBT_AUDIO_FMT_S16LE) {
        return 2u;
    }
    if (format == RBT_AUDIO_FMT_F32LE) {
        return 4u;
    }
    return 0u;
}

static inline int rbt_audio_validate_pcm_hdr(const rbt_audio_pcm_hdr_t *hdr) {
    uint32_t bps;
    uint64_t expected;
    if (!hdr) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (hdr->stream_id == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    if (hdr->sample_rate < RBT_AUDIO_MIN_RATE_HZ ||
        hdr->sample_rate > RBT_AUDIO_MAX_RATE_HZ) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (hdr->channels == 0u || hdr->channels > RBT_AUDIO_MAX_CHANNELS) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    bps = rbt_audio_sample_bytes(hdr->format);
    if (bps == 0u) {
        return RBT_PROTO_ERR_BAD_FORMAT;
    }
    if (hdr->frame_count == 0u) {
        return RBT_PROTO_ERR_BAD_BOUNDS;
    }
    expected = (uint64_t)hdr->frame_count * (uint64_t)hdr->channels * (uint64_t)bps;
    if (expected > (uint64_t)RBT_AUDIO_MAX_PCM_BYTES) {
        return RBT_PROTO_ERR_TOO_LARGE;
    }
    if (expected != (uint64_t)hdr->pcm_bytes) {
        return RBT_PROTO_ERR_BAD_BOUNDS;
    }
    return RBT_PROTO_OK;
}

static inline int rbt_audio_encode_pcm_hdr(uint8_t out[RBT_AUDIO_HDR_SIZE],
                                           const rbt_audio_pcm_hdr_t *hdr) {
    int rc;
    if (!out || !hdr) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rc = rbt_audio_validate_pcm_hdr(hdr);
    if (rc != RBT_PROTO_OK) {
        return rc;
    }
    rbt_put_le32(out + 0, hdr->stream_id);
    rbt_put_le32(out + 4, hdr->sample_rate);
    rbt_put_le16(out + 8, hdr->channels);
    rbt_put_le16(out + 10, hdr->format);
    rbt_put_le32(out + 12, hdr->frame_count);
    rbt_put_le32(out + 16, hdr->pcm_bytes);
    return RBT_PROTO_OK;
}

static inline int rbt_audio_decode_pcm_hdr(const uint8_t *in, size_t len,
                                           rbt_audio_pcm_hdr_t *out) {
    rbt_audio_pcm_hdr_t hdr;
    int rc;
    if (!in || !out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len < RBT_AUDIO_HDR_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    hdr.stream_id = rbt_get_le32(in + 0);
    hdr.sample_rate = rbt_get_le32(in + 4);
    hdr.channels = rbt_get_le16(in + 8);
    hdr.format = rbt_get_le16(in + 10);
    hdr.frame_count = rbt_get_le32(in + 12);
    hdr.pcm_bytes = rbt_get_le32(in + 16);
    rc = rbt_audio_validate_pcm_hdr(&hdr);
    if (rc != RBT_PROTO_OK) {
        return rc;
    }
    if (len != (size_t)RBT_AUDIO_HDR_SIZE + (size_t)hdr.pcm_bytes) {
        return RBT_PROTO_ERR_SHORT;
    }
    *out = hdr;
    return RBT_PROTO_OK;
}

static inline int rbt_audio_encode_drain_req(uint8_t out[RBT_AUDIO_DRAIN_REQ_SIZE],
                                             uint32_t stream_id) {
    if (!out || stream_id == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    rbt_put_le32(out + 0, stream_id);
    return RBT_PROTO_OK;
}

static inline int rbt_audio_decode_drain_req(const uint8_t *in, size_t len,
                                             uint32_t *stream_id_out) {
    uint32_t sid;
    if (!in || !stream_id_out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_AUDIO_DRAIN_REQ_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    sid = rbt_get_le32(in + 0);
    if (sid == 0u) {
        return RBT_PROTO_ERR_BAD_HANDLE;
    }
    *stream_id_out = sid;
    return RBT_PROTO_OK;
}

static inline int rbt_audio_encode_status_resp(uint8_t out[RBT_AUDIO_STATUS_RESP_SIZE],
                                               const rbt_audio_status_resp_t *st) {
    if (!out || !st) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    rbt_put_le32(out + 0, st->stream_id);
    rbt_put_le32(out + 4, st->total_frames);
    rbt_put_le32(out + 8, st->total_bytes);
    return RBT_PROTO_OK;
}

static inline int rbt_audio_decode_status_resp(const uint8_t *in, size_t len,
                                               rbt_audio_status_resp_t *out) {
    if (!in || !out) {
        return RBT_PROTO_ERR_BAD_ARG;
    }
    if (len != RBT_AUDIO_STATUS_RESP_SIZE) {
        return RBT_PROTO_ERR_SHORT;
    }
    out->stream_id = rbt_get_le32(in + 0);
    out->total_frames = rbt_get_le32(in + 4);
    out->total_bytes = rbt_get_le32(in + 8);
    return RBT_PROTO_OK;
}

#ifdef __cplusplus
}
#endif

#endif /* RBT_VSOCK_PROTO_H */
