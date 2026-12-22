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

/* ---------- Control RPC constants (portal + cokernel agent) ---------- */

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

/* Co-kernel agent RPC message types */
#define RBT_CTL_COKERNEL_REQUEST     0x0201u

/* Common RPC response message types */
#define RBT_CTL_RESP_OK              0x8001u
#define RBT_CTL_RESP_ERR             0x8002u

/* Default AF_VSOCK ports */
#define RBT_VSOCK_CID_HOST           2u
#define RBT_WL_VSOCK_PORT            5000u
#define RBT_PORTAL_VSOCK_PORT        5001u
#define RBT_COKERNEL_VSOCK_PORT      5002u

/* ---------- Error codes ---------- */

#define RBT_PROTO_OK             0
#define RBT_PROTO_ERR_BAD_MAGIC  (-1)
#define RBT_PROTO_ERR_BAD_TYPE   (-2)
#define RBT_PROTO_ERR_TOO_LARGE  (-3)
#define RBT_PROTO_ERR_SHORT      (-4)
#define RBT_PROTO_ERR_BAD_ARG    (-5)
#define RBT_PROTO_ERR_BAD_FLAGS  (-6)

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
    case RBT_CTL_COKERNEL_REQUEST:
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

#ifdef __cplusplus
}
#endif

#endif /* RBT_VSOCK_PROTO_H */
