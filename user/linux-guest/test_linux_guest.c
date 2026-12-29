/*
 * test_linux_guest.c — Standalone unit + AF_UNIX loopback integration tests
 * for the rbt-os Linux guest shims (user/linux-guest/).
 *
 * Covers:
 *   1. Exact 12-byte RWL1 and RCT1 header encode/decode + malformed rejections
 *   2. rbt_wl_shim AF_UNIX loopback: wire bytes, SCM_RIGHTS memfd + pipe SHM
 *      CREATE/DATA (<= 64 KiB chunking, dirty-only resend)/RESIZE/CLOSE,
 *      pool bounds checks, maxPools=64 cap, malformed host frame rejection
 *   3. rbt_portal_shim AF_UNIX loopback: FileChooser, OpenURI, Clipboard +
 *      scheme/traversal/control-char/oversized/spoofed-host rejections
 *   4. rbt_system_linux_agent AF_UNIX loopback (dry-run argv capture): all 8
 *      allowlisted verbs + injection/traversal/dash/unknown-verb rejections
 */

#define _GNU_SOURCE

#include "rbt_vsock_proto.h"

#include <errno.h>
#include <fcntl.h>
#include <ftw.h>
#include <limits.h>
#include <pwd.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

/* Opaque/external entrypoints from the shim translation units (-DRBT_NO_MAIN) */
typedef struct rbt_wl_conn rbt_wl_conn_t;
extern rbt_wl_conn_t *rbt_wl_conn_new(int client_fd, int host_fd);
extern void rbt_wl_conn_free(rbt_wl_conn_t *c);
extern int rbt_wl_handle_client_readable(rbt_wl_conn_t *c);
extern int rbt_wl_handle_host_readable(rbt_wl_conn_t *c);
extern int rbt_wl_shim_flush_pool(rbt_wl_conn_t *c, uint32_t pool_id,
                                  uint32_t offset, uint32_t length);

extern int rbt_portal_validate_default_name(const char *name);
extern int rbt_portal_validate_uri(const char *uri);
extern int rbt_portal_validate_request(uint16_t msg_type,
                                       const uint8_t *payload, size_t len,
                                       const char **err_out);
extern int rbt_portal_validate_response(uint16_t req_type, uint16_t resp_type,
                                        const uint8_t *payload, size_t len,
                                        const char **err_out);
extern int rbt_portal_serve_one_fd(int client_fd, int host_fd);

typedef struct rbt_portal_clip_state {
    bool   has_value;
    char   mime[129];
    char  *data;
    size_t data_len;
} rbt_portal_clip_state_t;

typedef int (*rbt_portal_audio_sink_cb)(const rbt_audio_pcm_hdr_t *hdr,
                                        const uint8_t *pcm,
                                        void *ctx);

typedef struct rbt_portal_audio_state {
    uint32_t                 last_stream_id;
    uint32_t                 last_sample_rate;
    uint16_t                 last_channels;
    uint16_t                 last_format;
    uint32_t                 total_frames;
    uint32_t                 total_bytes;
    rbt_portal_audio_sink_cb sink_cb;
    void                    *sink_ctx;
} rbt_portal_audio_state_t;

extern int rbt_portal_clip_init(rbt_portal_clip_state_t *st);
extern void rbt_portal_clip_destroy(rbt_portal_clip_state_t *st);
extern void rbt_portal_audio_init(rbt_portal_audio_state_t *st,
                                  rbt_portal_audio_sink_cb sink_cb,
                                  void *sink_ctx);
extern int rbt_portal_serve_one_local(int client_fd,
                                      rbt_portal_clip_state_t *clip,
                                      rbt_portal_audio_state_t *audio);

typedef struct rbt_ck_gpu_slot {
    bool     live;
    uint32_t generation;
    uint32_t device_id;
    uint32_t target;
    uint32_t format;
    uint32_t bind;
    uint32_t width;
    uint32_t height;
    uint32_t byte_size;
    uint32_t acquire_fence;
} rbt_ck_gpu_slot_t;

typedef int (*rbt_ck_gpu_submit_cb)(const rbt_gpu_submit3d_hdr_t *hdr,
                                    uint32_t target_dev_id,
                                    uint32_t vertex_dev_id,
                                    const uint32_t *rewritten_words,
                                    size_t word_count,
                                    void *ctx);

typedef int (*rbt_ck_gpu_present_cb)(const rbt_gpu_present_req_t *req,
                                     uint32_t dev_id,
                                     uint32_t fence,
                                     void *ctx);

typedef void (*rbt_ck_gpu_destroy_cb)(uint32_t dev_id, void *ctx);

typedef struct rbt_ck_gpu_state {
    rbt_ck_gpu_slot_t     slots[RBT_GPU_SLOTS_PER_CLIENT];
    uint32_t              next_device_id;
    uint32_t              next_fence;
    uint32_t              live_resources;
    uint32_t              submit_count;
    uint32_t              last_submit_words;
    uint32_t              present_count;
    uint32_t              last_present_handle;
    uint32_t              last_fence;
    rbt_ck_gpu_submit_cb  on_submit3d;
    rbt_ck_gpu_present_cb on_present;
    rbt_ck_gpu_destroy_cb on_destroy;
    void                 *backend_ctx;
} rbt_ck_gpu_state_t;

typedef int (*rbt_ck_audio_sink_cb)(const rbt_audio_pcm_hdr_t *hdr,
                                    const uint8_t *pcm,
                                    void *ctx);

typedef struct rbt_ck_audio_state {
    uint32_t             last_stream_id;
    uint32_t             last_sample_rate;
    uint16_t             last_channels;
    uint16_t             last_format;
    uint32_t             total_frames;
    uint32_t             total_bytes;
    rbt_ck_audio_sink_cb sink_cb;
    void                *sink_ctx;
} rbt_ck_audio_state_t;

extern void rbt_ck_gpu_init(rbt_ck_gpu_state_t *st,
                            rbt_ck_gpu_submit_cb on_submit3d,
                            rbt_ck_gpu_present_cb on_present,
                            rbt_ck_gpu_destroy_cb on_destroy,
                            void *backend_ctx);
extern void rbt_ck_audio_init(rbt_ck_audio_state_t *st,
                              rbt_ck_audio_sink_cb sink_cb,
                              void *sink_ctx);
extern int rbt_ck_serve_one_fd_ctx(int fd, bool dry_run,
                                   rbt_ck_gpu_state_t *gpu,
                                   rbt_ck_audio_state_t *audio);

typedef enum rbt_ck_mode {
    RBT_CK_MODE_VSOCK_LISTEN = 0,
    RBT_CK_MODE_HOST_UNIX = 1,
    RBT_CK_MODE_VSOCK_CONNECT_HOST = 2
} rbt_ck_mode_t;

typedef struct rbt_ck_opts {
    rbt_ck_mode_t mode;
    const char *host_unix;
    uint32_t vsock_port;
    bool dry_run;
    bool once;
} rbt_ck_opts_t;

extern int rbt_ck_valid_container_name(const char *s);
extern int rbt_ck_valid_flatpak_app_id(const char *s);
extern int rbt_ck_valid_profile(const char *s);
extern int rbt_ck_valid_search_query(const char *s);
extern int rbt_ck_valid_nix_hash(const char *s);
extern int rbt_ck_valid_tail_count(const char *s);
extern int rbt_ck_parse_progress_chunk(const char *chunk, size_t len,
                                       int *percent_io, char *detail_out,
                                       size_t detail_cap);
extern int rbt_ck_handle_request_json(const uint8_t *payload, size_t len,
                                      bool dry_run, uint16_t *resp_type_out,
                                      char *resp_buf, size_t resp_cap);
extern int rbt_ck_serve_one_fd(int fd, bool dry_run);
extern int rbt_ck_serve_stream_fd(int fd, bool dry_run, bool once);
extern int rbt_ck_parse_args(int argc, char **argv, rbt_ck_opts_t *opts);

/* ---------- Minimal test harness ---------- */

static int g_pass = 0;
static int g_fail = 0;

#define CHECK(expr) do {                                                \
    if (expr) {                                                         \
        g_pass++;                                                       \
    } else {                                                            \
        fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #expr); \
        g_fail++;                                                       \
    }                                                                   \
} while (0)

/* ---------- Socket helpers ---------- */

static int t_write_all(int fd, const void *buf, size_t len) {
    const uint8_t *p = (const uint8_t *)buf;
    size_t off = 0u;
    while (off < len) {
        ssize_t n = send(fd, p + off, len - off, MSG_NOSIGNAL);
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            if (errno == ENOTSOCK) {
                n = write(fd, p + off, len - off);
                if (n < 0 && errno == EINTR) {
                    continue;
                }
            }
            if (n <= 0) {
                return -1;
            }
        }
        if (n == 0) {
            return -1;
        }
        off += (size_t)n;
    }
    return 0;
}

static int t_read_exact(int fd, void *buf, size_t len) {
    uint8_t *p = (uint8_t *)buf;
    size_t off = 0u;
    while (off < len) {
        ssize_t n = read(fd, p + off, len - off);
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            return -1;
        }
        if (n == 0) {
            return -1;
        }
        off += (size_t)n;
    }
    return 0;
}

static int t_send_with_fd(int sock, const void *buf, size_t len, int send_fd) {
    struct iovec iov;
    struct msghdr msg;
    union {
        struct cmsghdr cm;
        char control[CMSG_SPACE(sizeof(int))];
    } cmsg_buf;
    struct cmsghdr *cm;
    ssize_t n;

    iov.iov_base = (void *)(uintptr_t)buf;
    iov.iov_len = len;
    memset(&msg, 0, sizeof(msg));
    memset(&cmsg_buf, 0, sizeof(cmsg_buf));
    msg.msg_iov = &iov;
    msg.msg_iovlen = 1;
    msg.msg_control = cmsg_buf.control;
    msg.msg_controllen = sizeof(cmsg_buf.control);
    cm = CMSG_FIRSTHDR(&msg);
    cm->cmsg_level = SOL_SOCKET;
    cm->cmsg_type = SCM_RIGHTS;
    cm->cmsg_len = CMSG_LEN(sizeof(int));
    memcpy(CMSG_DATA(cm), &send_fd, sizeof(int));
    n = sendmsg(sock, &msg, MSG_NOSIGNAL);
    return (n == (ssize_t)len) ? 0 : -1;
}

static int t_recv_wl_frame(int fd, rbt_wl_header_t *hdr_out, uint8_t **payload_out) {
    uint8_t raw[RBT_WL_HEADER_SIZE];
    uint8_t *buf = NULL;
    if (t_read_exact(fd, raw, sizeof(raw)) != 0) {
        return -1;
    }
    if (rbt_wl_decode_header(raw, hdr_out) != RBT_PROTO_OK) {
        return -1;
    }
    if (hdr_out->payload_len > 0u) {
        buf = (uint8_t *)malloc(hdr_out->payload_len);
        if (!buf) {
            return -1;
        }
        if (t_read_exact(fd, buf, hdr_out->payload_len) != 0) {
            free(buf);
            return -1;
        }
    }
    *payload_out = buf;
    return 0;
}

static int t_send_ctl_frame(int fd, uint16_t msg_type, const char *json, size_t len) {
    uint8_t raw[RBT_CTL_HEADER_SIZE];
    rbt_ctl_header_t hdr;
    hdr.magic = RBT_CTL_MAGIC;
    hdr.msg_type = msg_type;
    hdr.flags = RBT_CTL_FLAG_NONE;
    hdr.payload_len = (uint32_t)len;
    if (rbt_ctl_encode_header(raw, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (t_write_all(fd, raw, sizeof(raw)) != 0) {
        return -1;
    }
    if (len > 0u && json != NULL) {
        return t_write_all(fd, json, len);
    }
    return 0;
}

static int t_recv_ctl_frame(int fd, rbt_ctl_header_t *hdr_out, char **payload_out) {
    uint8_t raw[RBT_CTL_HEADER_SIZE];
    char *buf = NULL;
    if (t_read_exact(fd, raw, sizeof(raw)) != 0) {
        return -1;
    }
    if (rbt_ctl_decode_header(raw, hdr_out) != RBT_PROTO_OK) {
        return -1;
    }
    buf = (char *)malloc(hdr_out->payload_len + 1u);
    if (!buf) {
        return -1;
    }
    if (hdr_out->payload_len > 0u) {
        if (t_read_exact(fd, buf, hdr_out->payload_len) != 0) {
            free(buf);
            return -1;
        }
    }
    buf[hdr_out->payload_len] = '\0';
    *payload_out = buf;
    return 0;
}

/* ---------- Wayland wire message builders ---------- */

static void wl_build_get_registry(uint8_t out[12], uint32_t reg_id) {
    rbt_put_le32(out + 0, 1u);                 /* wl_display */
    rbt_put_le32(out + 4, (12u << 16) | 1u);   /* size=12, op=get_registry */
    rbt_put_le32(out + 8, reg_id);
}

static size_t wl_build_registry_bind(uint8_t out[64], uint32_t reg_id,
                                     uint32_t name, const char *iface,
                                     uint32_t version, uint32_t new_id) {
    uint32_t slen = (uint32_t)strlen(iface) + 1u;
    uint32_t padded = (slen + 3u) & ~3u;
    uint32_t total = 8u + 4u + 4u + padded + 4u + 4u;
    memset(out, 0, total);
    rbt_put_le32(out + 0, reg_id);
    rbt_put_le32(out + 4, (total << 16) | 0u); /* op=bind */
    rbt_put_le32(out + 8, name);
    rbt_put_le32(out + 12, slen);
    memcpy(out + 16, iface, slen);
    rbt_put_le32(out + 16 + padded, version);
    rbt_put_le32(out + 20 + padded, new_id);
    return total;
}

static void wl_build_create_surface(uint8_t out[12], uint32_t comp_id,
                                    uint32_t surf_id) {
    rbt_put_le32(out + 0, comp_id);
    rbt_put_le32(out + 4, (12u << 16) | 0u);   /* op=create_surface */
    rbt_put_le32(out + 8, surf_id);
}

static void wl_build_surface_commit(uint8_t out[8], uint32_t surf_id) {
    rbt_put_le32(out + 0, surf_id);
    rbt_put_le32(out + 4, (8u << 16) | 6u);    /* op=commit */
}

static void wl_build_create_pool(uint8_t out[16], uint32_t shm_id,
                                 uint32_t pool_id, int32_t size) {
    rbt_put_le32(out + 0, shm_id);
    rbt_put_le32(out + 4, (16u << 16) | 0u);   /* op=create_pool */
    rbt_put_le32(out + 8, pool_id);
    rbt_put_le32(out + 12, (uint32_t)size);
}

static void wl_build_create_buffer(uint8_t out[32], uint32_t pool_id,
                                   uint32_t buf_id, int32_t offset,
                                   int32_t w, int32_t h, int32_t stride,
                                   uint32_t fmt) {
    rbt_put_le32(out + 0, pool_id);
    rbt_put_le32(out + 4, (32u << 16) | 0u);   /* op=create_buffer */
    rbt_put_le32(out + 8, buf_id);
    rbt_put_le32(out + 12, (uint32_t)offset);
    rbt_put_le32(out + 16, (uint32_t)w);
    rbt_put_le32(out + 20, (uint32_t)h);
    rbt_put_le32(out + 24, (uint32_t)stride);
    rbt_put_le32(out + 28, fmt);
}

static void wl_build_pool_destroy(uint8_t out[8], uint32_t pool_id) {
    rbt_put_le32(out + 0, pool_id);
    rbt_put_le32(out + 4, (8u << 16) | 1u);    /* op=destroy */
}

static void wl_build_pool_resize(uint8_t out[12], uint32_t pool_id,
                                 int32_t new_size) {
    rbt_put_le32(out + 0, pool_id);
    rbt_put_le32(out + 4, (12u << 16) | 2u);   /* op=resize */
    rbt_put_le32(out + 8, (uint32_t)new_size);
}

/* ---------- Test 1: RWL1 + RCT1 wire header tests ---------- */

static void test_proto_headers(void) {
    uint8_t raw[12];
    rbt_wl_header_t in, out;
    rbt_ctl_header_t cin, cout = {0};
    uint8_t p8[8], p12[12], p4[4];
    uint32_t pid = 0u, sz = 0u, off = 0u, len = 0u;

    /* Exact 12-byte RWL1 encoding */
    in.magic = RBT_WL_MAGIC;
    in.frame_type = RBT_WL_FRAME_WIRE;
    in.flags = 0u;
    in.payload_len = 0x00020304u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_OK);
    /* Verify exact little-endian wire bytes for magic 0x52574C31u */
    CHECK(raw[0] == 0x31u && raw[1] == 0x4Cu && raw[2] == 0x57u && raw[3] == 0x52u);
    CHECK(raw[4] == 0x01u && raw[5] == 0x00u);
    CHECK(raw[6] == 0x00u && raw[7] == 0x00u);
    CHECK(raw[8] == 0x04u && raw[9] == 0x03u && raw[10] == 0x02u && raw[11] == 0x00u);
    CHECK(rbt_wl_decode_header(raw, &out) == RBT_PROTO_OK);
    CHECK(out.magic == RBT_WL_MAGIC);
    CHECK(out.frame_type == RBT_WL_FRAME_WIRE);
    CHECK(out.flags == 0u);
    CHECK(out.payload_len == 0x00020304u);

    /* Reject malformed magic */
    raw[0] ^= 0xFFu;
    CHECK(rbt_wl_decode_header(raw, &out) == RBT_PROTO_ERR_BAD_MAGIC);
    raw[0] ^= 0xFFu;

    /* Reject invalid frame types 0 and 6 */
    in.frame_type = 0u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_ERR_BAD_TYPE);
    in.frame_type = 6u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_ERR_BAD_TYPE);

    /* Reject non-zero flags */
    in.frame_type = RBT_WL_FRAME_WIRE;
    in.flags = 1u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_ERR_BAD_FLAGS);
    in.flags = 0u;

    /* Reject oversized payload > 16 MiB */
    in.payload_len = RBT_WL_MAX_PAYLOAD;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_OK);
    in.payload_len = RBT_WL_MAX_PAYLOAD + 1u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_ERR_TOO_LARGE);

    /* Reject wrong SHM frame payload lengths */
    in.frame_type = RBT_WL_FRAME_SHM_CREATE;
    in.payload_len = 4u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_ERR_SHORT);
    in.payload_len = 8u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_OK);

    in.frame_type = RBT_WL_FRAME_SHM_DATA;
    in.payload_len = 11u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_ERR_SHORT);
    in.payload_len = 12u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_OK);

    in.frame_type = RBT_WL_FRAME_SHM_RESIZE;
    in.payload_len = 7u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_ERR_SHORT);
    in.payload_len = 8u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_OK);

    in.frame_type = RBT_WL_FRAME_SHM_CLOSE;
    in.payload_len = 5u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_ERR_SHORT);
    in.payload_len = 4u;
    CHECK(rbt_wl_encode_header(raw, &in) == RBT_PROTO_OK);

    /* SHM payload helpers + pool_id 0 / overflow rejection */
    CHECK(rbt_wl_encode_shm_create(p8, 0u, 4096u) == RBT_PROTO_ERR_BAD_ARG);
    CHECK(rbt_wl_encode_shm_create(p8, 7u, 4096u) == RBT_PROTO_OK);
    CHECK(rbt_wl_decode_shm_create(p8, sizeof(p8), &pid, &sz) == RBT_PROTO_OK);
    CHECK(pid == 7u && sz == 4096u);

    CHECK(rbt_wl_encode_shm_data_hdr(p12, 7u, 64u, 100u) == RBT_PROTO_OK);
    CHECK(rbt_wl_decode_shm_data_hdr(p12, 12u + 99u, &pid, &off, &len) == RBT_PROTO_ERR_SHORT);
    CHECK(rbt_wl_decode_shm_data_hdr(p12, 12u + 100u, &pid, &off, &len) == RBT_PROTO_OK);
    CHECK(pid == 7u && off == 64u && len == 100u);
    CHECK(rbt_wl_encode_shm_data_hdr(p12, 7u, 0u, RBT_WL_MAX_PAYLOAD) == RBT_PROTO_ERR_TOO_LARGE);

    CHECK(rbt_wl_encode_shm_resize(p8, 7u, 8192u) == RBT_PROTO_OK);
    CHECK(rbt_wl_decode_shm_resize(p8, sizeof(p8), &pid, &sz) == RBT_PROTO_OK);
    CHECK(pid == 7u && sz == 8192u);

    CHECK(rbt_wl_encode_shm_close(p4, 7u) == RBT_PROTO_OK);
    CHECK(rbt_wl_decode_shm_close(p4, sizeof(p4), &pid) == RBT_PROTO_OK);
    CHECK(pid == 7u);

    /* RCT1 header tests */
    cin.magic = RBT_CTL_MAGIC;
    cin.msg_type = RBT_CTL_PORTAL_OPEN_URI;
    cin.flags = 0u;
    cin.payload_len = 42u;
    CHECK(rbt_ctl_encode_header(raw, &cin) == RBT_PROTO_OK);
    CHECK(raw[0] == 0x31u && raw[1] == 0x54u && raw[2] == 0x43u && raw[3] == 0x52u);
    CHECK(rbt_ctl_decode_header(raw, &cout) == RBT_PROTO_OK);
    CHECK(cout.magic == RBT_CTL_MAGIC && cout.msg_type == RBT_CTL_PORTAL_OPEN_URI);
    CHECK(cout.payload_len == 42u);
    cin.msg_type = RBT_CTL_INSTALL_PROGRESS;
    CHECK(rbt_ctl_encode_header(raw, &cin) == RBT_PROTO_OK);
    CHECK(raw[4] == 2u && raw[5] == 2u);
    CHECK(rbt_ctl_decode_header(raw, &cout) == RBT_PROTO_OK);
    CHECK(cout.msg_type == RBT_CTL_INSTALL_PROGRESS);

    cin.magic = 0xDEADBEEFu;
    CHECK(rbt_ctl_encode_header(raw, &cin) == RBT_PROTO_ERR_BAD_MAGIC);
    cin.magic = RBT_CTL_MAGIC;
    cin.msg_type = 0x1234u;
    CHECK(rbt_ctl_encode_header(raw, &cin) == RBT_PROTO_ERR_BAD_TYPE);
    cin.msg_type = RBT_CTL_SYSTEM_LINUX_REQUEST;
    cin.payload_len = RBT_CTL_MAX_PAYLOAD + 1u;
    CHECK(rbt_ctl_encode_header(raw, &cin) == RBT_PROTO_ERR_TOO_LARGE);
}

/* ---------- Test 2: rbt_wl_shim AF_UNIX loopback ---------- */

static void test_wl_shim_memfd_and_lifecycle(void) {
    int cpair[2], hpair[2];
    rbt_wl_conn_t *conn;
    uint8_t msg[64];
    size_t mlen;
    rbt_wl_header_t hdr;
    uint8_t *payload = NULL;
    int mfd;
    const uint32_t pool_size = 100u * 1024u; /* spans 2 chunks: 64 KiB + 36 KiB */
    const uint32_t resized_size = 128u * 1024u;
    uint8_t *src;
    uint32_t i, pid = 0, sz = 0, off = 0, dlen = 0;

    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, cpair) == 0);
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, hpair) == 0);
    conn = rbt_wl_conn_new(cpair[1], hpair[0]);
    CHECK(conn != NULL);

    /* 1. wl_display.get_registry(2) */
    wl_build_get_registry(msg, 2u);
    CHECK(t_write_all(cpair[0], msg, 12u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE && hdr.payload_len == 12u);
    free(payload);

    /* 2. wl_registry.bind("wl_shm", id=3) */
    mlen = wl_build_registry_bind(msg, 2u, 1u, "wl_shm", 1u, 3u);
    CHECK(t_write_all(cpair[0], msg, mlen) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE && hdr.payload_len == mlen);
    free(payload);

    /* 3. wl_registry.bind("wl_compositor", id=4) + create_surface(5) */
    mlen = wl_build_registry_bind(msg, 2u, 2u, "wl_compositor", 4u, 4u);
    CHECK(t_write_all(cpair[0], msg, mlen) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE);
    free(payload);

    wl_build_create_surface(msg, 4u, 5u);
    CHECK(t_write_all(cpair[0], msg, 12u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE);
    free(payload);

    /* 4. Create 100 KiB memfd with deterministic pattern and send create_pool(10) */
    mfd = memfd_create("rbt_test_shm", MFD_CLOEXEC);
    CHECK(mfd >= 0);
    src = (uint8_t *)malloc(resized_size);
    CHECK(src != NULL);
    for (i = 0; i < pool_size; i++) {
        src[i] = (uint8_t)((i * 37u + 13u) & 0xFFu);
    }
    CHECK(ftruncate(mfd, (off_t)pool_size) == 0);
    CHECK(t_write_all(mfd, src, pool_size) == 0);

    wl_build_create_pool(msg, 3u, 10u, (int32_t)pool_size);
    CHECK(t_send_with_fd(cpair[0], msg, 16u, mfd) == 0);
    close(mfd); /* shim now owns its received duplicate */

    /* Reopen? Keep writing via duplicate before closing! Let's re-send a clean test below. */
    CHECK(rbt_wl_handle_client_readable(conn) == 0);

    /* Expect SHM_CREATE */
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_CREATE);
    CHECK(rbt_wl_decode_shm_create(payload, hdr.payload_len, &pid, &sz) == RBT_PROTO_OK);
    CHECK(pid == 10u && sz == pool_size);
    free(payload);

    /* Expect SHM_DATA chunk 0 (64 KiB) */
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_DATA);
    CHECK(rbt_wl_decode_shm_data_hdr(payload, hdr.payload_len, &pid, &off, &dlen) == RBT_PROTO_OK);
    CHECK(pid == 10u && off == 0u && dlen == RBT_WL_SHM_CHUNK_SIZE);
    CHECK(memcmp(payload + RBT_WL_SHM_DATA_HDR_SIZE, src, dlen) == 0);
    free(payload);

    /* Expect SHM_DATA chunk 1 (36 KiB) */
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_DATA);
    CHECK(rbt_wl_decode_shm_data_hdr(payload, hdr.payload_len, &pid, &off, &dlen) == RBT_PROTO_OK);
    CHECK(pid == 10u && off == RBT_WL_SHM_CHUNK_SIZE && dlen == 36u * 1024u);
    CHECK(memcmp(payload + RBT_WL_SHM_DATA_HDR_SIZE, src + off, dlen) == 0);
    free(payload);

    /* Expect forwarded WIRE create_pool */
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE && hdr.payload_len == 16u);
    free(payload);

    /* Bounds check: overflow flush rejected */
    CHECK(rbt_wl_shim_flush_pool(conn, 10u, pool_size, 1u) < 0);
    CHECK(rbt_wl_shim_flush_pool(conn, 999u, 0u, 16u) < 0);

    /* 5. Resize pool 100 KiB -> 128 KiB */
    wl_build_pool_resize(msg, 10u, (int32_t)resized_size);
    CHECK(t_write_all(cpair[0], msg, 12u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);

    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_RESIZE);
    CHECK(rbt_wl_decode_shm_resize(payload, hdr.payload_len, &pid, &sz) == RBT_PROTO_OK);
    CHECK(pid == 10u && sz == resized_size);
    free(payload);

    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE && hdr.payload_len == 12u);
    free(payload);

    /* 6. Host -> Client wire forwarding */
    {
        uint8_t ev[12];
        uint8_t ev_rx[12];
        uint8_t whdr[RBT_WL_HEADER_SIZE];
        rbt_wl_header_t h;
        rbt_put_le32(ev + 0, 1u);
        rbt_put_le32(ev + 4, (12u << 16) | 1u);
        rbt_put_le32(ev + 8, 0xCAFEBABEu);
        h.magic = RBT_WL_MAGIC;
        h.frame_type = RBT_WL_FRAME_WIRE;
        h.flags = 0u;
        h.payload_len = 12u;
        CHECK(rbt_wl_encode_header(whdr, &h) == RBT_PROTO_OK);
        CHECK(t_write_all(hpair[1], whdr, sizeof(whdr)) == 0);
        CHECK(t_write_all(hpair[1], ev, sizeof(ev)) == 0);
        CHECK(rbt_wl_handle_host_readable(conn) == 0);
        CHECK(t_read_exact(cpair[0], ev_rx, sizeof(ev_rx)) == 0);
        CHECK(memcmp(ev, ev_rx, sizeof(ev)) == 0);
    }

    /* 7. Xwayland drops the pool before committing its buffers. Keep the
     * mapping (and its ID) until both wl_buffers have been destroyed. */
    for (i = 20u; i <= 21u; i++) {
        wl_build_create_buffer(msg, 10u, i, 0, 10, 4, 40, 0u);
        CHECK(t_write_all(cpair[0], msg, 32u) == 0);
        CHECK(rbt_wl_handle_client_readable(conn) == 0);
        CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
        CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE && hdr.payload_len == 32u);
        free(payload);
    }
    wl_build_pool_destroy(msg, 10u);
    CHECK(t_write_all(cpair[0], msg, 8u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    for (i = 20u; i <= 21u; i++) {
        rbt_put_le32(msg, i);
        rbt_put_le32(msg + 4, 8u << 16); /* wl_buffer.destroy */
        CHECK(t_write_all(cpair[0], msg, 8u) == 0);
        CHECK(rbt_wl_handle_client_readable(conn) == 0);
        CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
        CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE && hdr.payload_len == 8u);
        CHECK(rbt_get_le32(payload) == i);
        free(payload);
    }
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE && hdr.payload_len == 8u);
    CHECK(rbt_get_le32(payload) == 10u);
    free(payload);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_CLOSE);
    CHECK(rbt_wl_decode_shm_close(payload, hdr.payload_len, &pid) == RBT_PROTO_OK);
    CHECK(pid == 10u);
    free(payload);

    /* 8. Dirty-only resend using a retained memfd handle */
    mfd = memfd_create("rbt_dirty_shm", MFD_CLOEXEC);
    CHECK(mfd >= 0);
    CHECK(ftruncate(mfd, (off_t)pool_size) == 0);
    CHECK(pwrite(mfd, src, pool_size, 0) == (ssize_t)pool_size);
    wl_build_create_pool(msg, 3u, 11u, (int32_t)pool_size);
    CHECK(t_send_with_fd(cpair[0], msg, 16u, mfd) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    /* Drain SHM_CREATE + 2 SHM_DATA + WIRE */
    for (i = 0; i < 4u; i++) {
        CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
        free(payload);
    }
    /* Mutate ONLY byte in chunk 1 (offset 70000) and send wl_surface.commit(5) */
    src[70000] ^= 0x5Au;
    CHECK(pwrite(mfd, &src[70000], 1, 70000) == 1);
    wl_build_surface_commit(msg, 5u);
    CHECK(t_write_all(cpair[0], msg, 8u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    /* Expect ONLY chunk 1 SHM_DATA, then WIRE commit (chunk 0 skipped!) */
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_DATA);
    CHECK(rbt_wl_decode_shm_data_hdr(payload, hdr.payload_len, &pid, &off, &dlen) == RBT_PROTO_OK);
    CHECK(pid == 11u && off == RBT_WL_SHM_CHUNK_SIZE && dlen == 36u * 1024u);
    CHECK(payload[RBT_WL_SHM_DATA_HDR_SIZE + (70000u - off)] == src[70000]);
    free(payload);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE && hdr.payload_len == 8u);
    free(payload);
    close(mfd);

    /* 9. Out-of-bounds create_buffer rejected */
    wl_build_create_buffer(msg, 11u, 20u, (int32_t)(pool_size - 8u), 10, 4, 40, 0u);
    CHECK(t_write_all(cpair[0], msg, 32u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) < 0);

    free(src);
    rbt_wl_conn_free(conn);
    /* conn_free emits SHM_CLOSE for active pool 11 */
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_CLOSE);
    free(payload);
    close(cpair[0]);
    close(cpair[1]);
    close(hpair[0]);
    close(hpair[1]);
}

static void test_wl_shim_pipe_and_limits(void) {
    int cpair[2], hpair[2];
    rbt_wl_conn_t *conn;
    uint8_t msg[64];
    size_t mlen;
    int pfd[2];
    const uint8_t pattern[16] = "RBT-PIPE-SHM-01";
    rbt_wl_header_t hdr;
    uint8_t *payload = NULL;
    uint32_t pid = 0, sz = 0, off = 0, dlen = 0;
    uint32_t i;

    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, cpair) == 0);
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, hpair) == 0);
    conn = rbt_wl_conn_new(cpair[1], hpair[0]);
    CHECK(conn != NULL);

    wl_build_get_registry(msg, 2u);
    CHECK(t_write_all(cpair[0], msg, 12u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    free(payload);

    mlen = wl_build_registry_bind(msg, 2u, 1u, "wl_shm", 1u, 3u);
    CHECK(t_write_all(cpair[0], msg, mlen) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    free(payload);

    /* Pipe-backed SCM_RIGHTS shm pool */
    CHECK(pipe2(pfd, O_CLOEXEC) == 0);
    CHECK(t_write_all(pfd[1], pattern, sizeof(pattern)) == 0);
    close(pfd[1]);
    wl_build_create_pool(msg, 3u, 50u, (int32_t)sizeof(pattern));
    CHECK(t_send_with_fd(cpair[0], msg, 16u, pfd[0]) == 0);
    close(pfd[0]);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);

    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_CREATE);
    CHECK(rbt_wl_decode_shm_create(payload, hdr.payload_len, &pid, &sz) == RBT_PROTO_OK);
    CHECK(pid == 50u && sz == sizeof(pattern));
    free(payload);

    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_DATA);
    CHECK(rbt_wl_decode_shm_data_hdr(payload, hdr.payload_len, &pid, &off, &dlen) == RBT_PROTO_OK);
    CHECK(pid == 50u && off == 0u && dlen == sizeof(pattern));
    CHECK(memcmp(payload + RBT_WL_SHM_DATA_HDR_SIZE, pattern, sizeof(pattern)) == 0);
    free(payload);

    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE);
    free(payload);

    /* Shrink resize must be rejected */
    wl_build_pool_resize(msg, 50u, 4);
    CHECK(t_write_all(cpair[0], msg, 12u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) < 0);

    /* Host sending invalid RWL1 magic must be rejected */
    {
        uint8_t bad[RBT_WL_HEADER_SIZE] = {0};
        CHECK(t_write_all(hpair[1], bad, sizeof(bad)) == 0);
        CHECK(rbt_wl_handle_host_readable(conn) < 0);
    }

    rbt_wl_conn_free(conn);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_CLOSE);
    free(payload);
    close(cpair[0]);
    close(cpair[1]);
    close(hpair[0]);
    close(hpair[1]);

    /* Verify maxPools = 64 cap (65th pool rejected) */
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, cpair) == 0);
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, hpair) == 0);
    conn = rbt_wl_conn_new(cpair[1], hpair[0]);
    CHECK(conn != NULL);
    wl_build_get_registry(msg, 2u);
    CHECK(t_write_all(cpair[0], msg, 12u) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    free(payload);
    mlen = wl_build_registry_bind(msg, 2u, 1u, "wl_shm", 1u, 3u);
    CHECK(t_write_all(cpair[0], msg, mlen) == 0);
    CHECK(rbt_wl_handle_client_readable(conn) == 0);
    CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
    free(payload);
    for (i = 0; i < RBT_WL_MAX_POOLS; i++) {
        int mfd = memfd_create("cap", MFD_CLOEXEC);
        CHECK(mfd >= 0);
        CHECK(ftruncate(mfd, 4) == 0);
        wl_build_create_pool(msg, 3u, 100u + i, 4);
        CHECK(t_send_with_fd(cpair[0], msg, 16u, mfd) == 0);
        close(mfd);
        CHECK(rbt_wl_handle_client_readable(conn) == 0);
        /* Drain SHM_CREATE + WIRE (data is all-zero so no SHM_DATA) */
        CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
        CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_CREATE);
        free(payload);
        CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
        CHECK(hdr.frame_type == RBT_WL_FRAME_WIRE);
        free(payload);
    }
    {
        int mfd = memfd_create("cap_overflow", MFD_CLOEXEC);
        CHECK(mfd >= 0);
        CHECK(ftruncate(mfd, 4) == 0);
        wl_build_create_pool(msg, 3u, 999u, 4);
        CHECK(t_send_with_fd(cpair[0], msg, 16u, mfd) == 0);
        close(mfd);
        CHECK(rbt_wl_handle_client_readable(conn) < 0);
    }
    rbt_wl_conn_free(conn);
    for (i = 0; i < RBT_WL_MAX_POOLS; i++) {
        CHECK(t_recv_wl_frame(hpair[1], &hdr, &payload) == 0);
        CHECK(hdr.frame_type == RBT_WL_FRAME_SHM_CLOSE);
        free(payload);
    }
    close(cpair[0]);
    close(cpair[1]);
    close(hpair[0]);
    close(hpair[1]);
}

/* ---------- Test 3: rbt_portal_shim ---------- */

#define T_OPEN      RBT_CTL_PORTAL_FILE_OPEN
#define T_SAVE      RBT_CTL_PORTAL_FILE_SAVE
#define T_OK        RBT_CTL_RESP_OK
#define T_ERR       RBT_CTL_RESP_ERR
#define T_POLL      "{\"op\":\"poll\"}"
#define T_CANCEL    "{\"op\":\"cancel\"}"
#define T_COMMIT    "{\"op\":\"commit\"}"
#define T_READ2     "{\"op\":\"read\",\"offset\":\"0\",\"count\":\"2\"}"
#define T_WRITE2    "{\"op\":\"write\",\"offset\":\"0\",\"data\":\"00ff\"}"
#define T_PENDING   "{\"state\":\"pending\"}"
#define T_DOCUMENT  "{\"state\":\"document\"}"
#define T_SAVING    "{\"state\":\"save\"}"
#define T_STAGED    "{\"state\":\"staged\"}"
#define T_COMMITTED "{\"state\":\"committed\"}"
#define T_CLOSED    "{\"state\":\"closed\"}"
#define T_BAD_START "{\"error\":\"invalid_file_chooser_request\"}"
#define T_BAD_REQ   "{\"error\":\"invalid_file_request\"}"
#define T_BAD_HOST  "{\"error\":\"invalid_host_reply\"}"
#define T_NO_HOST   "{\"error\":\"host_unavailable\"}"

typedef struct t_ctl_msg {
    uint16_t type; /* 0 terminates a list */
    const char *json;
} t_ctl_msg_t;

typedef struct t_file_session {
    const char *name;
    int rc;
    t_ctl_msg_t client[8];      /* queued by the client, then EOF */
    t_ctl_msg_t host[8];        /* queued by the host, then EOF */
    t_ctl_msg_t want_host[8];   /* everything the host must receive */
    t_ctl_msg_t want_client[8]; /* everything the client must receive */
} t_file_session_t;

static void t_queue_msgs(int fd, const t_ctl_msg_t *msgs) {
    size_t i;
    for (i = 0; i < 8u && msgs[i].type != 0u; i++) {
        CHECK(t_send_ctl_frame(fd, msgs[i].type, msgs[i].json, strlen(msgs[i].json)) == 0);
    }
    CHECK(shutdown(fd, SHUT_WR) == 0);
}

static void t_expect_msgs(int fd, const t_ctl_msg_t *msgs) {
    rbt_ctl_header_t hdr;
    char *got = NULL;
    size_t i;
    for (i = 0; i < 8u && msgs[i].type != 0u; i++) {
        int rc = t_recv_ctl_frame(fd, &hdr, &got);
        CHECK(rc == 0);
        if (rc != 0) {
            return;
        }
        CHECK(hdr.msg_type == msgs[i].type && strcmp(got, msgs[i].json) == 0);
        free(got);
        got = NULL;
    }
    /* Nothing else may have been sent. */
    CHECK(t_recv_ctl_frame(fd, &hdr, &got) != 0);
}

static void t_run_file_session(const t_file_session_t *s) {
    int cp[2], hp[2];
    int fails = g_fail;
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, cp) == 0);
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, hp) == 0);
    t_queue_msgs(cp[0], s->client);
    t_queue_msgs(hp[1], s->host);
    CHECK(rbt_portal_serve_one_fd(cp[1], hp[0]) == s->rc);
    /* Close the shim ends, as main does, so the reads below cannot block. */
    close(cp[1]);
    close(hp[0]);
    t_expect_msgs(hp[1], s->want_host);
    t_expect_msgs(cp[0], s->want_client);
    close(cp[0]);
    close(hp[1]);
    if (g_fail != fails) {
        fprintf(stderr, "  in file session: %s\n", s->name);
    }
}

/* A malformed or out-of-phase message must end the session unforwarded. */
static void t_reject_file_msg(uint16_t type, const char *bad) {
    const char *active = type == T_OPEN ? T_DOCUMENT : T_SAVING;
    t_file_session_t s = {
        .name = bad,
        .client = {{type, "{}"}, {type, T_POLL}, {type, bad}, {type, T_CANCEL}},
        .host = {{T_OK, T_PENDING}, {T_OK, active}, {T_OK, T_CLOSED}},
        .want_host = {{type, "{}"}, {type, T_POLL}},
        .want_client = {{T_OK, T_PENDING}, {T_OK, active}, {T_ERR, T_BAD_REQ}},
    };
    t_run_file_session(&s);
}

static void test_portal_file_sessions(void) {
    static const t_file_session_t sessions[] = {
        {.name = "open: hints stripped, poll, read, EOF, cancel",
         .client = {{T_OPEN, "{\"title\":\"Open\",\"default_name\":\"a.txt\"}"},
                    {T_OPEN, T_POLL}, {T_OPEN, T_POLL},
                    {T_OPEN, "{ \"count\":\"2\", \"offset\":\"0\", \"op\":\"read\" }"},
                    {T_OPEN, T_READ2}, {T_OPEN, T_CANCEL}},
         .host = {{T_OK, T_PENDING}, {T_OK, T_PENDING}, {T_OK, T_DOCUMENT},
                  {T_OK, "{\"data\":\"00ff\"}"}, {T_OK, "{\"data\":\"\"}"},
                  {T_OK, T_CLOSED}},
         .want_host = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}, {T_OPEN, T_POLL},
                       {T_OPEN, T_READ2}, {T_OPEN, T_READ2}, {T_OPEN, T_CANCEL}},
         .want_client = {{T_OK, T_PENDING}, {T_OK, T_PENDING}, {T_OK, T_DOCUMENT},
                         {T_OK, "{\"data\":\"00ff\"}"}, {T_OK, "{\"data\":\"\"}"},
                         {T_OK, T_CLOSED}}},
        {.name = "save: write, truncate, commit is terminal",
         .client = {{T_SAVE, "{\"title\":\"Save\"}"}, {T_SAVE, T_POLL},
                    {T_SAVE, T_WRITE2},
                    {T_SAVE, "{\"op\":\"truncate\",\"size\":\"1\"}"},
                    {T_SAVE, T_COMMIT}, {T_SAVE, T_WRITE2}},
         .host = {{T_OK, T_PENDING}, {T_OK, T_SAVING}, {T_OK, T_STAGED},
                  {T_OK, T_STAGED}, {T_OK, T_COMMITTED}, {T_OK, T_STAGED}},
         .want_host = {{T_SAVE, "{}"}, {T_SAVE, T_POLL}, {T_SAVE, T_WRITE2},
                       {T_SAVE, "{\"op\":\"truncate\",\"size\":\"1\"}"},
                       {T_SAVE, T_COMMIT}},
         .want_client = {{T_OK, T_PENDING}, {T_OK, T_SAVING}, {T_OK, T_STAGED},
                         {T_OK, T_STAGED}, {T_OK, T_COMMITTED}}},
        {.name = "cancel while pending",
         .client = {{T_SAVE, "{}"}, {T_SAVE, T_CANCEL}},
         .host = {{T_OK, T_PENDING}, {T_OK, T_CLOSED}},
         .want_host = {{T_SAVE, "{}"}, {T_SAVE, T_CANCEL}},
         .want_client = {{T_OK, T_PENDING}, {T_OK, T_CLOSED}}},
        {.name = "client disconnect cancels",
         .client = {{T_OPEN, "{}"}},
         .host = {{T_OK, T_PENDING}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_OK, T_PENDING}}},
        {.name = "read before grant",
         .client = {{T_OPEN, "{}"}, {T_OPEN, T_READ2}},
         .host = {{T_OK, T_PENDING}, {T_OK, "{\"data\":\"00\"}"}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_OK, T_PENDING}, {T_ERR, T_BAD_REQ}}},
        {.name = "message type switched mid-session",
         .client = {{T_OPEN, "{}"}, {T_SAVE, T_POLL}},
         .host = {{T_OK, T_PENDING}, {T_OK, T_SAVING}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_OK, T_PENDING}, {T_ERR, T_BAD_REQ}}},
        {.name = "legacy relative path reply",
         .client = {{T_OPEN, "{}"}},
         .host = {{T_OK, "{\"path\":\"shared/a.txt\"}"}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_ERR, T_BAD_HOST}}},
        {.name = "legacy path reply to poll",
         .client = {{T_SAVE, "{}"}, {T_SAVE, T_POLL}},
         .host = {{T_OK, T_PENDING}, {T_OK, "{\"path\":\"../escape\"}"}},
         .want_host = {{T_SAVE, "{}"}, {T_SAVE, T_POLL}},
         .want_client = {{T_OK, T_PENDING}, {T_ERR, T_BAD_HOST}}},
        {.name = "host grants before pending",
         .client = {{T_OPEN, "{}"}},
         .host = {{T_OK, T_DOCUMENT}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_ERR, T_BAD_HOST}}},
        {.name = "host grants save for open",
         .client = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}},
         .host = {{T_OK, T_PENDING}, {T_OK, T_SAVING}},
         .want_host = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}},
         .want_client = {{T_OK, T_PENDING}, {T_ERR, T_BAD_HOST}}},
        {.name = "host grants document for save",
         .client = {{T_SAVE, "{}"}, {T_SAVE, T_POLL}},
         .host = {{T_OK, T_PENDING}, {T_OK, T_DOCUMENT}},
         .want_host = {{T_SAVE, "{}"}, {T_SAVE, T_POLL}},
         .want_client = {{T_OK, T_PENDING}, {T_ERR, T_BAD_HOST}}},
        {.name = "host returns more than count",
         .client = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}, {T_OPEN, T_READ2}},
         .host = {{T_OK, T_PENDING}, {T_OK, T_DOCUMENT}, {T_OK, "{\"data\":\"001122\"}"}},
         .want_host = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}, {T_OPEN, T_READ2}},
         .want_client = {{T_OK, T_PENDING}, {T_OK, T_DOCUMENT}, {T_ERR, T_BAD_HOST}}},
        {.name = "host returns non-hex data",
         .client = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}, {T_OPEN, T_READ2}},
         .host = {{T_OK, T_PENDING}, {T_OK, T_DOCUMENT}, {T_OK, "{\"data\":\"0G\"}"}},
         .want_host = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}, {T_OPEN, T_READ2}},
         .want_client = {{T_OK, T_PENDING}, {T_OK, T_DOCUMENT}, {T_ERR, T_BAD_HOST}}},
        {.name = "host error code relayed and terminal",
         .client = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}},
         .host = {{T_ERR, "{\"error\":\"unsupported_stream\"}"}, {T_OK, T_PENDING}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_ERR, "{\"error\":\"unsupported_stream\"}"}}},
        {.name = "host error text not passed through",
         .client = {{T_OPEN, "{}"}},
         .host = {{T_ERR, "{\"error\":\"open /home/user/a.txt failed\"}"}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_ERR, T_BAD_HOST}}},
        {.name = "host replies with a request type",
         .client = {{T_OPEN, "{}"}},
         .host = {{T_OPEN, T_PENDING}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_ERR, T_BAD_HOST}}},
        {.name = "host disconnect",
         .rc = -1,
         .client = {{T_OPEN, "{}"}},
         .want_host = {{T_OPEN, "{}"}},
         .want_client = {{T_ERR, T_NO_HOST}}},
    };
    static const char *const bad_starts[] = {
        "{\"path\":\"welcome.txt\"}",
        "{\"op\":\"read\",\"path\":\"welcome.txt\"}",
        T_POLL,
        "{\"id\":\"1\"}",
        "{\"title\":\"a\",\"title\":\"b\"}",
        "{\"default_name\":\"../x\"}",
        "[]",
        "",
    };
    static const char *const bad_open_msgs[] = {
        T_POLL, /* only valid while pending */
        T_WRITE2,
        T_COMMIT,
        "{}",
        "{\"op\":\"stat\"}",
        "{\"op\":\"read\",\"offset\":\"0\"}",
        "{\"op\":\"read\",\"offset\":\"0\",\"count\":\"0\"}",
        "{\"op\":\"read\",\"offset\":\"0\",\"count\":\"4097\"}",
        "{\"op\":\"read\",\"offset\":\"0\",\"count\":2}",
        "{\"op\":\"read\",\"offset\":\"00\",\"count\":\"2\"}",
        "{\"op\":\"read\",\"offset\":\"-1\",\"count\":\"2\"}",
        "{\"op\":\"read\",\"offset\":\"\",\"count\":\"2\"}",
        "{\"op\":\"read\",\"offset\":\"9223372036854775808\",\"count\":\"2\"}",
        "{\"op\":\"read\",\"offset\":\"0\",\"offset\":\"0\",\"count\":\"2\"}",
        "{\"op\":\"read\",\"offset\":\"0\",\"count\":\"2\",\"path\":\"a\"}",
        "{\"op\":\"cancel\",\"size\":\"1\"}",
    };
    static const char *const bad_save_msgs[] = {
        T_READ2, /* a save grant is never readable */
        "{\"op\":\"write\",\"offset\":\"0\",\"data\":\"\"}",
        "{\"op\":\"write\",\"offset\":\"0\",\"data\":\"0\"}",
        "{\"op\":\"write\",\"offset\":\"0\",\"data\":\"FF\"}",
        "{\"op\":\"write\",\"offset\":\"9223372036854775807\",\"data\":\"00\"}",
        "{\"op\":\"truncate\",\"size\":\"9223372036854775808\"}",
        "{\"op\":\"truncate\",\"offset\":\"1\"}",
    };
    const char *err = NULL;
    size_t i;

    for (i = 0; i < sizeof(sessions) / sizeof(sessions[0]); i++) {
        t_run_file_session(&sessions[i]);
    }
    for (i = 0; i < sizeof(bad_starts) / sizeof(bad_starts[0]); i++) {
        t_file_session_t s = {
            .name = bad_starts[i],
            .client = {{T_OPEN, bad_starts[i]}},
            .host = {{T_OK, T_PENDING}},
            .want_client = {{T_ERR, T_BAD_START}},
        };
        t_run_file_session(&s);
    }
    for (i = 0; i < sizeof(bad_open_msgs) / sizeof(bad_open_msgs[0]); i++) {
        t_reject_file_msg(T_OPEN, bad_open_msgs[i]);
    }
    for (i = 0; i < sizeof(bad_save_msgs) / sizeof(bad_save_msgs[0]); i++) {
        t_reject_file_msg(T_SAVE, bad_save_msgs[i]);
    }

    /* Largest write and read fit; one byte more, or an oversized frame, does not */
    {
        char hex[8195];
        char req[8449];
        char reply[8449];
        char huge[8450];
        memset(hex, 'a', sizeof(hex));
        hex[8192] = '\0';
        (void)snprintf(req, sizeof(req),
                       "{\"op\":\"write\",\"offset\":\"0\",\"data\":\"%s\"}", hex);
        (void)snprintf(reply, sizeof(reply), "{\"data\":\"%s\"}", hex);
        memset(huge, ' ', sizeof(huge));
        huge[0] = '{';
        huge[8448] = '}';
        huge[8449] = '\0';
        {
            t_file_session_t s = {
                .name = "4096-byte write",
                .client = {{T_SAVE, "{}"}, {T_SAVE, T_POLL}, {T_SAVE, req}},
                .host = {{T_OK, T_PENDING}, {T_OK, T_SAVING}, {T_OK, T_STAGED}},
                .want_host = {{T_SAVE, "{}"}, {T_SAVE, T_POLL}, {T_SAVE, req}},
                .want_client = {{T_OK, T_PENDING}, {T_OK, T_SAVING}, {T_OK, T_STAGED}},
            };
            t_run_file_session(&s);
        }
        {
            const char *read_max = "{\"op\":\"read\",\"offset\":\"0\",\"count\":\"4096\"}";
            t_file_session_t s = {
                .name = "4096-byte read",
                .client = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}, {T_OPEN, read_max}},
                .host = {{T_OK, T_PENDING}, {T_OK, T_DOCUMENT}, {T_OK, reply}},
                .want_host = {{T_OPEN, "{}"}, {T_OPEN, T_POLL}, {T_OPEN, read_max}},
                .want_client = {{T_OK, T_PENDING}, {T_OK, T_DOCUMENT}, {T_OK, reply}},
            };
            t_run_file_session(&s);
        }
        {
            t_file_session_t s = {
                .name = "oversized start frame",
                .client = {{T_OPEN, huge}},
                .want_client = {{T_ERR, T_BAD_START}},
            };
            t_run_file_session(&s);
        }
        {
            t_file_session_t s = {
                .name = "oversized host frame",
                .client = {{T_OPEN, "{}"}},
                .host = {{T_OK, huge}},
                .want_host = {{T_OPEN, "{}"}},
                .want_client = {{T_ERR, T_BAD_HOST}},
            };
            t_run_file_session(&s);
        }
        t_reject_file_msg(T_OPEN, huge);
        hex[8192] = 'a';
        hex[8194] = '\0';
        (void)snprintf(req, sizeof(req),
                       "{\"op\":\"write\",\"offset\":\"0\",\"data\":\"%s\"}", hex);
        t_reject_file_msg(T_SAVE, req);
    }

    /* Undecodable header mid-session; both sockets get bounded I/O timeouts */
    {
        static const t_ctl_msg_t host[8] = {{T_OK, T_PENDING}};
        static const t_ctl_msg_t want_client[8] = {{T_OK, T_PENDING}, {T_ERR, T_BAD_REQ}};
        uint8_t junk[RBT_CTL_HEADER_SIZE];
        struct timeval tv = {0, 0};
        socklen_t tv_len = sizeof(tv);
        int cp[2], hp[2];
        memset(junk, 'X', sizeof(junk));
        CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, cp) == 0);
        CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, hp) == 0);
        CHECK(t_send_ctl_frame(cp[0], T_OPEN, "{}", 2u) == 0);
        CHECK(t_write_all(cp[0], junk, sizeof(junk)) == 0);
        t_queue_msgs(hp[1], host);
        CHECK(rbt_portal_serve_one_fd(cp[1], hp[0]) == 0);
        CHECK(getsockopt(cp[1], SOL_SOCKET, SO_RCVTIMEO, &tv, &tv_len) == 0 && tv.tv_sec > 0);
        tv.tv_sec = 0;
        tv_len = sizeof(tv);
        CHECK(getsockopt(hp[0], SOL_SOCKET, SO_RCVTIMEO, &tv, &tv_len) == 0 && tv.tv_sec > 0);
        close(cp[1]);
        close(hp[0]);
        t_expect_msgs(cp[0], want_client);
        close(cp[0]);
        close(hp[1]);
    }

    /* Public validators cover the session start and its reply only */
    CHECK(rbt_portal_validate_request(T_OPEN, (const uint8_t *)"{}", 2u, &err) == 0);
    CHECK(rbt_portal_validate_request(T_SAVE, (const uint8_t *)T_COMMIT,
                                      strlen(T_COMMIT), &err) < 0);
    CHECK(rbt_portal_validate_response(T_OPEN, T_OK, (const uint8_t *)T_PENDING,
                                       strlen(T_PENDING), &err) == 0);
    CHECK(rbt_portal_validate_response(T_OPEN, T_OK, (const uint8_t *)T_DOCUMENT,
                                       strlen(T_DOCUMENT), &err) < 0);
    CHECK(rbt_portal_validate_response(T_OPEN, T_ERR, (const uint8_t *)T_NO_HOST,
                                       strlen(T_NO_HOST), &err) == 0);
    CHECK(rbt_portal_validate_response(T_OPEN, T_ERR, NULL, 0u, &err) < 0);
}

#define T_CLIP_GET     RBT_CTL_PORTAL_CLIPBOARD_GET
#define T_CLIP_SET     RBT_CTL_PORTAL_CLIPBOARD_SET
#define T_CLIP_OK      "{\"ok\":true}"
#define T_CLIP_PENDING "{\"pending\":\"1\"}"
#define T_CLIP_DENIED  "{\"error\":\"clipboard_denied\"}"
#define T_CLIP_MAX_SET 32700u
/* Guest request, host wire and guest delivery forms */
#define T_CLIP_REQ(rest)      "{\"mime\":\"text/plain\"," rest "}"
#define T_CLIP_HEX(hex)       "{\"mime\":\"text/plain;charset=utf-8\",\"hex\":\"" hex "\"}"
#define T_CLIP_OFFER(hex, s)  "{\"mime\":\"text/plain;charset=utf-8\",\"hex\":\"" hex \
                              "\",\"sensitive\":\"" s "\"}"
#define T_CLIP_TEXT(data)     "{\"mime\":\"text/plain;charset=utf-8\",\"data\":\"" data "\"}"
#define T_CLIP_KDE(value)     "\"application/x-kde-passwordManagerHint\":\"" value "\""

/* Like t_run_file_session, but a client EOF would cancel, so keep it open. */
static void t_run_paste(const t_file_session_t *s) {
    int cp[2], hp[2];
    int fails = g_fail;
    size_t i;
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, cp) == 0);
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, hp) == 0);
    for (i = 0; i < 8u && s->client[i].type != 0u; i++) {
        CHECK(t_send_ctl_frame(cp[0], s->client[i].type, s->client[i].json,
                               strlen(s->client[i].json)) == 0);
    }
    t_queue_msgs(hp[1], s->host);
    CHECK(rbt_portal_serve_one_fd(cp[1], hp[0]) == s->rc);
    close(cp[1]);
    close(hp[0]);
    t_expect_msgs(hp[1], s->want_host);
    t_expect_msgs(cp[0], s->want_client);
    close(cp[0]);
    close(hp[1]);
    if (g_fail != fails) {
        fprintf(stderr, "  in clipboard transaction: %s\n", s->name);
    }
}

/* An invalid request is refused without the host hearing of it. */
static void t_reject_paste(uint16_t type, const char *bad) {
    const char *err = NULL;
    t_file_session_t s = {
        .name = bad,
        .client = {{type, bad}},
        .host = {{T_OK, T_CLIP_OK}},
        .want_client = {{T_ERR, T_CLIP_DENIED}},
    };
    CHECK(rbt_portal_validate_request(type, (const uint8_t *)bad, strlen(bad), &err) < 0);
    t_run_paste(&s);
}

static void t_repeat(char *out, const char *head, const char *unit, size_t count,
                     const char *tail) {
    size_t pos = strlen(head);
    size_t ulen = strlen(unit);
    memcpy(out, head, pos);
    for (; count > 0u; count--, pos += ulen) {
        memcpy(out + pos, unit, ulen);
    }
    memcpy(out + pos, tail, strlen(tail) + 1u);
}

static void test_portal_paste(void) {
    static const t_file_session_t cases[] = {
        {.name = "set: plain text",
         .client = {{T_CLIP_SET, T_CLIP_REQ("\"data\":\"line1\\nline2\"")}},
         .host = {{T_OK, T_CLIP_OK}},
         .want_host = {{T_CLIP_SET, T_CLIP_OFFER("6c696e65310a6c696e6532", "0")}},
         .want_client = {{T_OK, T_CLIP_OK}}},
        {.name = "set: UTF-8, explicitly sensitive",
         .client = {{T_CLIP_SET,
                     "{\"sensitive\":\"1\",\"mime\":\"text/plain;charset=utf-8\","
                     "\"data\":\"\xc3\xa9\xe2\x82\xac\xf0\x9f\x98\x80\"}"}},
         .host = {{T_OK, T_CLIP_OK}},
         .want_host = {{T_CLIP_SET, T_CLIP_OFFER("c3a9e282acf09f9880", "1")}},
         .want_client = {{T_OK, T_CLIP_OK}}},
        {.name = "set: KDE hint before sensitive 0",
         .client = {{T_CLIP_SET, T_CLIP_REQ(T_CLIP_KDE("secret")
                                            ",\"sensitive\":\"0\",\"data\":\"hi\"")}},
         .host = {{T_OK, T_CLIP_OK}},
         .want_host = {{T_CLIP_SET, T_CLIP_OFFER("6869", "1")}},
         .want_client = {{T_OK, T_CLIP_OK}}},
        {.name = "set: KDE hint of any value after sensitive 0",
         .client = {{T_CLIP_SET, T_CLIP_REQ("\"data\":\"hi\",\"sensitive\":\"0\","
                                            T_CLIP_KDE(""))}},
         .host = {{T_OK, T_CLIP_OK}},
         .want_host = {{T_CLIP_SET, T_CLIP_OFFER("6869", "1")}},
         .want_client = {{T_OK, T_CLIP_OK}}},
        {.name = "get: denied right after a sensitive set leaks nothing",
         .client = {{T_CLIP_GET, "{}"}},
         .host = {{T_OK, T_CLIP_PENDING}, {T_ERR, "{\"error\":\"hi from other app\"}"}},
         .want_host = {{T_CLIP_GET, "{}"}, {T_CLIP_GET, T_POLL}},
         .want_client = {{T_ERR, T_CLIP_DENIED}}},
        {.name = "get: pending, poll, escaped UTF-8 text",
         .client = {{T_CLIP_GET, "{}"}},
         .host = {{T_OK, T_CLIP_PENDING}, {T_OK, T_CLIP_HEX("61225c0a0d09c3a9e282ac")}},
         .want_host = {{T_CLIP_GET, "{}"}, {T_CLIP_GET, T_POLL}},
         .want_client = {{T_OK, T_CLIP_TEXT("a\\\"\\\\\\n\\r\\t\xc3\xa9\xe2\x82\xac")}}},
        {.name = "get: still pending after a poll",
         .client = {{T_CLIP_GET, "{}"}},
         .host = {{T_OK, T_CLIP_PENDING}, {T_OK, T_CLIP_PENDING}, {T_OK, T_CLIP_HEX("6869")}},
         .want_host = {{T_CLIP_GET, "{}"}, {T_CLIP_GET, T_POLL}, {T_CLIP_GET, T_POLL}},
         .want_client = {{T_OK, T_CLIP_TEXT("hi")}}},
        {.name = "get: text before pending",
         .client = {{T_CLIP_GET, "{}"}},
         .host = {{T_OK, T_CLIP_HEX("6869")}},
         .want_host = {{T_CLIP_GET, "{}"}},
         .want_client = {{T_ERR, T_CLIP_DENIED}}},
        {.name = "set: host error text not passed through",
         .client = {{T_CLIP_SET, T_CLIP_REQ("\"data\":\"hi\"")}},
         .host = {{T_ERR, "{\"error\":\"held by other app\"}"}},
         .want_host = {{T_CLIP_SET, T_CLIP_OFFER("6869", "0")}},
         .want_client = {{T_ERR, T_CLIP_DENIED}}},
        {.name = "set: inexact host success",
         .client = {{T_CLIP_SET, T_CLIP_REQ("\"data\":\"hi\"")}},
         .host = {{T_OK, "{\"ok\":true,\"hex\":\"00\"}"}},
         .want_host = {{T_CLIP_SET, T_CLIP_OFFER("6869", "0")}},
         .want_client = {{T_ERR, T_CLIP_DENIED}}},
    };
    static const t_file_session_t client_gone = {
        .name = "clipboard get: client EOF while pending",
        .rc = -1,
        .client = {{T_CLIP_GET, "{}"}},
        .host = {{T_OK, T_CLIP_PENDING}, {T_OK, T_CLIP_HEX("6869")}},
        .want_host = {{T_CLIP_GET, "{}"}},
    };
    static const char *const bad_replies[] = {
        T_CLIP_HEX(""),
        T_CLIP_HEX("686"),
        T_CLIP_HEX("6G"),
        T_CLIP_HEX("C3A9"),
        T_CLIP_HEX("c328"), /* invalid UTF-8 */
        T_CLIP_HEX("6869\",\"extra\":\"1"),
        T_CLIP_TEXT("hi"),
        "{\"mime\":\"text/html\",\"hex\":\"6869\"}",
        T_CLIP_OK,
        "",
    };
    static const char *const bad_gets[] = {"", "[]", "{ }", T_POLL, T_CLIP_REQ("\"data\":\"hi\"")};
    static const char *const bad_sets[] = {
        "",
        "{}",
        "{\"mime\":\"text/plain\"}",
        "{\"data\":\"hi\"}",
        T_CLIP_REQ("\"data\":\"\""),
        "{\"mime\":\"text/html\",\"data\":\"hi\"}",
        "{\"mime\":\"TEXT/PLAIN\",\"data\":\"hi\"}",
        "{\"mime\":\"text/plain; charset=utf-8\",\"data\":\"hi\"}",
        T_CLIP_REQ("\"data\":\"\xc3(\""),
        T_CLIP_REQ("\"data\":\"\xc3\""),
        T_CLIP_REQ("\"data\":\"\xc0\xaf\""),
        T_CLIP_REQ("\"data\":\"\xed\xa0\x80\""),
        T_CLIP_REQ("\"data\":\"\xf4\x90\x80\x80\""),
        T_CLIP_REQ("\"data\":\"hi\",\"sensitive\":\"2\""),
        T_CLIP_REQ("\"data\":\"hi\",\"sensitive\":\"\""),
        T_CLIP_REQ("\"data\":\"hi\",\"sensitive\":true"),
        T_CLIP_REQ("\"data\":\"hi\"," T_CLIP_KDE("secret") "," T_CLIP_KDE("secret")),
        T_CLIP_REQ("\"data\":\"hi\",\"data\":\"yo\""),
        T_CLIP_REQ("\"data\":\"hi\",\"mime\":\"text/plain\""),
        T_CLIP_REQ("\"data\":\"hi\",\"sensitive\":\"1\",\"sensitive\":\"0\""),
        T_CLIP_REQ("\"data\":\"hi\",\"hex\":\"6869\""),
        T_CLIP_REQ("\"data\":\"hi\",\"app\":\"other\""),
        T_CLIP_OFFER("6869", "0"),
    };
    static char req[T_CLIP_MAX_SET + 64u];
    static char offer[2u * T_CLIP_MAX_SET + 128u];
    const char *req_head = "{\"mime\":\"text/plain\",\"data\":\"";
    const char *err = NULL;
    size_t i;

    for (i = 0; i < sizeof(cases) / sizeof(cases[0]); i++) {
        t_run_paste(&cases[i]);
    }
    t_run_file_session(&client_gone);
    for (i = 0; i < sizeof(bad_replies) / sizeof(bad_replies[0]); i++) {
        t_file_session_t s = {
            .name = bad_replies[i],
            .client = {{T_CLIP_GET, "{}"}},
            .host = {{T_OK, T_CLIP_PENDING}, {T_OK, bad_replies[i]}},
            .want_host = {{T_CLIP_GET, "{}"}, {T_CLIP_GET, T_POLL}},
            .want_client = {{T_ERR, T_CLIP_DENIED}},
        };
        t_run_paste(&s);
    }
    for (i = 0; i < sizeof(bad_gets) / sizeof(bad_gets[0]); i++) {
        t_reject_paste(T_CLIP_GET, bad_gets[i]);
    }
    for (i = 0; i < sizeof(bad_sets) / sizeof(bad_sets[0]); i++) {
        t_reject_paste(T_CLIP_SET, bad_sets[i]);
    }

    /* The largest offer fits; one byte more does not */
    t_repeat(req, req_head, "A", T_CLIP_MAX_SET, "\"}");
    t_repeat(offer, "{\"mime\":\"text/plain;charset=utf-8\",\"hex\":\"", "41",
             T_CLIP_MAX_SET, "\",\"sensitive\":\"0\"}");
    CHECK(rbt_portal_validate_request(T_CLIP_GET, (const uint8_t *)"{}", 2u, &err) == 0);
    CHECK(rbt_portal_validate_request(T_CLIP_SET, (const uint8_t *)req,
                                      strlen(req), &err) == 0);
    {
        t_file_session_t s = {
            .name = "set: 32700 bytes",
            .client = {{T_CLIP_SET, req}},
            .host = {{T_OK, T_CLIP_OK}},
            .want_host = {{T_CLIP_SET, offer}},
            .want_client = {{T_OK, T_CLIP_OK}},
        };
        t_run_paste(&s);
    }
    t_repeat(req, req_head, "A", T_CLIP_MAX_SET + 1u, "\"}");
    t_reject_paste(T_CLIP_SET, req);
}

static void test_portal_shim(void) {
    int cpair[2], hpair[2];
    rbt_ctl_header_t hdr;
    char *resp = NULL;

    /* Local name hint validator */
    CHECK(rbt_portal_validate_default_name("notes.md") == 0);
    CHECK(rbt_portal_validate_default_name("../x") < 0);
    CHECK(rbt_portal_validate_default_name("a/b") < 0);
    CHECK(rbt_portal_validate_default_name("..") < 0);

    /* URI validators */
    CHECK(rbt_portal_validate_uri("https://example.com/path?a=1&b=2#top") == 0);
    CHECK(rbt_portal_validate_uri("http://localhost:8080/hello") == 0);
    CHECK(rbt_portal_validate_uri("file:///etc/passwd") < 0);
    CHECK(rbt_portal_validate_uri("javascript:alert(1)") < 0);
    CHECK(rbt_portal_validate_uri("ftp://example.com/") < 0);
    CHECK(rbt_portal_validate_uri("https://") < 0);
    CHECK(rbt_portal_validate_uri("https:///nohost") < 0);
    CHECK(rbt_portal_validate_uri("https://example.com/`id`") < 0);
    CHECK(rbt_portal_validate_uri("https://example.com/$(whoami)") < 0);
    CHECK(rbt_portal_validate_uri("https://example.com/;rm") < 0);
    CHECK(rbt_portal_validate_uri("https://example.com/|cat") < 0);
    CHECK(rbt_portal_validate_uri("https://example.com/a b") < 0);
    CHECK(rbt_portal_validate_uri("https://example.com/\r\n") < 0);
    CHECK(rbt_portal_validate_uri("https://example.com/\x7f") < 0);

    test_portal_file_sessions();
    test_portal_paste();

    /* End-to-end AF_UNIX loopback round-trips */
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, cpair) == 0);
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, hpair) == 0);

    /* OpenURI valid + invalid scheme rejected without contacting host */
    {
        const char *req = "{\"uri\":\"https://example.org/docs?p=1&q=2\"}";
        const char *ok_resp = "{\"ok\":true}";
        CHECK(t_send_ctl_frame(cpair[0], RBT_CTL_PORTAL_OPEN_URI, req, strlen(req)) == 0);
        CHECK(t_send_ctl_frame(hpair[1], RBT_CTL_RESP_OK, ok_resp, strlen(ok_resp)) == 0);
        CHECK(rbt_portal_serve_one_fd(cpair[1], hpair[0]) == 0);
        CHECK(t_recv_ctl_frame(hpair[1], &hdr, &resp) == 0);
        free(resp);
        CHECK(t_recv_ctl_frame(cpair[0], &hdr, &resp) == 0);
        CHECK(hdr.msg_type == RBT_CTL_RESP_OK);
        free(resp);

        req = "{\"uri\":\"file:///etc/passwd\"}";
        CHECK(t_send_ctl_frame(cpair[0], RBT_CTL_PORTAL_OPEN_URI, req, strlen(req)) == 0);
        CHECK(rbt_portal_serve_one_fd(cpair[1], hpair[0]) == 0);
        CHECK(t_recv_ctl_frame(cpair[0], &hdr, &resp) == 0);
        CHECK(hdr.msg_type == RBT_CTL_RESP_ERR);
        free(resp);
    }

    close(cpair[0]);
    close(cpair[1]);
    close(hpair[0]);
    close(hpair[1]);
}

/* ---------- Test 4: rbt_system_linux_agent ---------- */

static void check_ck_dry_run(int client_fd, int agent_fd, const char *req_json,
                             uint16_t expect_type, const char *expect_substr) {
    rbt_ctl_header_t hdr;
    char *resp = NULL;
    CHECK(t_send_ctl_frame(client_fd, RBT_CTL_SYSTEM_LINUX_REQUEST,
                           req_json, strlen(req_json)) == 0);
    CHECK(rbt_ck_serve_one_fd(agent_fd, true) == 0);
    CHECK(t_recv_ctl_frame(client_fd, &hdr, &resp) == 0);
    CHECK(hdr.msg_type == expect_type);
    if (expect_substr) {
        CHECK(strstr(resp, expect_substr) != NULL);
    }
    free(resp);
}

static void test_system_linux_agent(void) {
    int pair[2];
    char long_name[66];
    char long_hash[130];

    /* Direct validator checks */
    CHECK(rbt_ck_valid_container_name("web_app-1.2") == 1);
    CHECK(rbt_ck_valid_container_name("_svc") == 1);
    CHECK(rbt_ck_valid_container_name("") == 0);
    CHECK(rbt_ck_valid_container_name("-flag") == 0);
    CHECK(rbt_ck_valid_container_name(".hidden") == 0);
    CHECK(rbt_ck_valid_container_name("a..b") == 0);
    CHECK(rbt_ck_valid_container_name("a/b") == 0);
    CHECK(rbt_ck_valid_container_name("a;id") == 0);
    CHECK(rbt_ck_valid_container_name("a\nb") == 0);
    CHECK(rbt_ck_valid_container_name("a\x7f") == 0);
    memset(long_name, 'a', 65u);
    long_name[65] = '\0';
    CHECK(rbt_ck_valid_container_name(long_name) == 0);

    CHECK(rbt_ck_valid_flatpak_app_id("org.mozilla.firefox") == 1);
    CHECK(rbt_ck_valid_flatpak_app_id("io.github.foo_bar.App-2") == 1);
    CHECK(rbt_ck_valid_flatpak_app_id("a.b") == 0);
    CHECK(rbt_ck_valid_flatpak_app_id("org..App") == 0);
    CHECK(rbt_ck_valid_flatpak_app_id("org.1bad.App") == 0);
    CHECK(rbt_ck_valid_flatpak_app_id("-org.a.b") == 0);
    CHECK(rbt_ck_valid_flatpak_app_id("org.a.b/c") == 0);
    CHECK(rbt_ck_valid_flatpak_app_id("org.a.b;rm") == 0);

    CHECK(rbt_ck_valid_search_query("calc") == 1);
    CHECK(rbt_ck_valid_search_query("gnome calculator") == 1);
    CHECK(rbt_ck_valid_search_query("org.gnome.Calculator") == 1);
    CHECK(rbt_ck_valid_search_query("vs-code_2") == 1);
    CHECK(rbt_ck_valid_search_query("") == 0);
    CHECK(rbt_ck_valid_search_query("-y") == 0);
    CHECK(rbt_ck_valid_search_query("--user") == 0);
    CHECK(rbt_ck_valid_search_query(" leading") == 0);
    CHECK(rbt_ck_valid_search_query("trailing ") == 0);
    CHECK(rbt_ck_valid_search_query("a..b") == 0);
    CHECK(rbt_ck_valid_search_query("calc;id") == 0);
    CHECK(rbt_ck_valid_search_query("calc$(whoami)") == 0);
    CHECK(rbt_ck_valid_search_query("calc|sh") == 0);
    CHECK(rbt_ck_valid_search_query("calc/foo") == 0);
    CHECK(rbt_ck_valid_search_query("calc`id`") == 0);
    CHECK(rbt_ck_valid_search_query("calc&bg") == 0);

    CHECK(rbt_ck_valid_nix_hash("0123abcd_efg.9-xyz") == 1);
    CHECK(rbt_ck_valid_nix_hash("-priv") == 0);
    CHECK(rbt_ck_valid_nix_hash(".dot") == 0);
    CHECK(rbt_ck_valid_nix_hash("a..b") == 0);
    CHECK(rbt_ck_valid_nix_hash("a/b") == 0);
    CHECK(rbt_ck_valid_nix_hash("a;b") == 0);
    memset(long_hash, '0', 129u);
    long_hash[129] = '\0';
    CHECK(rbt_ck_valid_nix_hash(long_hash) == 0);

    CHECK(rbt_ck_valid_tail_count("1") == 1);
    CHECK(rbt_ck_valid_tail_count("100") == 1);
    CHECK(rbt_ck_valid_tail_count("10000") == 1);
    CHECK(rbt_ck_valid_tail_count("0") == 0);
    CHECK(rbt_ck_valid_tail_count("10001") == 0);
    CHECK(rbt_ck_valid_tail_count("-1") == 0);
    CHECK(rbt_ck_valid_tail_count("abc") == 0);

    /* End-to-end AF_UNIX loopback (dry-run argv capture) */
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, pair) == 0);

    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-build\",\"arg\":\"run\"}",
                     RBT_CTL_RESP_OK, "\"--pull=never\",\"--network=none\"");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-build\",\"arg\":\"--privileged\"}",
                     RBT_CTL_RESP_ERR, "invalid_build_operation");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-build\",\"arg\":\"run\",\"tail\":\"id\"}",
                     RBT_CTL_RESP_ERR, "invalid_build_operation");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"health\"}",
                     RBT_CTL_RESP_OK, "\"agent\":\"rbt-system-linux-agent\"");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-ps\"}",
                     RBT_CTL_RESP_OK, "[\"podman\",\"ps\",\"--format\",\"json\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-logs\",\"arg\":\"api-1\"}",
                     RBT_CTL_RESP_OK, "[\"podman\",\"logs\",\"--tail\",\"100\",\"api-1\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-logs\",\"arg\":\"api-1\",\"tail\":\"25\"}",
                     RBT_CTL_RESP_OK, "[\"podman\",\"logs\",\"--tail\",\"25\",\"api-1\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-restart\",\"arg\":\"db_0.1\"}",
                     RBT_CTL_RESP_OK, "[\"podman\",\"restart\",\"db_0.1\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-nix-fetch\",\"arg\":\"abc123def456\"}",
                     RBT_CTL_RESP_OK, "[\"podman\",\"pull\",\"abc123def456\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-list\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"list\",\"--app\",\"--columns=application,name,version\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-info\",\"arg\":\"org.gnome.Calculator\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"info\",\"org.gnome.Calculator\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-run\",\"arg\":\"org.mozilla.firefox\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"run\",\"org.mozilla.firefox\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-search\",\"arg\":\"gnome calculator\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"search\",\"--columns=application,name,description,version\",\"--\",\"gnome calculator\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-install\",\"arg\":\"org.gnome.Calculator\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"install\",\"-y\",\"--noninteractive\",\"org.gnome.Calculator\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-install-start\",\"arg\":\"org.gimp.GIMP\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"install\",\"-y\",\"--no-related\",\"flathub\",\"org.gimp.GIMP\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-install-start\",\"arg\":\"--bad\"}",
                     RBT_CTL_RESP_ERR, "invalid_flatpak_app_id");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-install-progress\"}",
                     RBT_CTL_RESP_OK, "\"verb\":\"flatpak-install-progress\"");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-uninstall\",\"arg\":\"org.gnome.Calculator\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"uninstall\",\"-y\",\"--noninteractive\",\"org.gnome.Calculator\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-update\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"update\",\"-y\",\"--noninteractive\"]");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-update\",\"arg\":\"org.gnome.Calculator\"}",
                     RBT_CTL_RESP_OK, "[\"flatpak\",\"update\",\"-y\",\"--noninteractive\",\"org.gnome.Calculator\"]");

    /* Flatpak lifecycle negative / injection rejections */
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-search\",\"arg\":\"-y\"}",
                     RBT_CTL_RESP_ERR, "invalid_search_query");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-search\",\"arg\":\"calc; rm -rf /\"}",
                     RBT_CTL_RESP_ERR, "invalid_search_query");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-search\",\"arg\":\"$(id)\"}",
                     RBT_CTL_RESP_ERR, "invalid_search_query");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-search\"}",
                     RBT_CTL_RESP_ERR, "invalid_search_query");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-search\",\"arg\":\"calc\",\"tail\":\"5\"}",
                     RBT_CTL_RESP_ERR, "invalid_search_query");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-install\",\"arg\":\"--from=evil\"}",
                     RBT_CTL_RESP_ERR, "invalid_flatpak_app_id");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-install\",\"arg\":\"org.gnome.Calculator;id\"}",
                     RBT_CTL_RESP_ERR, "invalid_flatpak_app_id");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-uninstall\",\"arg\":\"../evil\"}",
                     RBT_CTL_RESP_ERR, "invalid_flatpak_app_id");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-uninstall\",\"arg\":\"org.bad\"}",
                     RBT_CTL_RESP_ERR, "invalid_flatpak_app_id");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-update\",\"arg\":\"--force-remove\"}",
                     RBT_CTL_RESP_ERR, "invalid_flatpak_app_id");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-update\",\"tail\":\"10\"}",
                     RBT_CTL_RESP_ERR, "unexpected_argument");

    /* Injection & policy rejections */
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-restart\",\"arg\":\"app; rm -rf /\"}",
                     RBT_CTL_RESP_ERR, "invalid_container_name");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-restart\",\"arg\":\"--privileged\"}",
                     RBT_CTL_RESP_ERR, "invalid_container_name");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-restart\",\"arg\":\"../evil\"}",
                     RBT_CTL_RESP_ERR, "invalid_container_name");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-logs\",\"arg\":\"-f\"}",
                     RBT_CTL_RESP_ERR, "invalid_container_name");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-logs\",\"arg\":\"api\",\"tail\":\"99999\"}",
                     RBT_CTL_RESP_ERR, "invalid_tail_count");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"sh\",\"arg\":\"id\"}",
                     RBT_CTL_RESP_ERR, "verb_not_allowed");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-exec\",\"arg\":\"api\"}",
                     RBT_CTL_RESP_ERR, "verb_not_allowed");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-ps\",\"arg\":\"--all\"}",
                     RBT_CTL_RESP_ERR, "unexpected_argument");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"health\",\"cmd\":\"id\"}",
                     RBT_CTL_RESP_ERR, "malformed_request");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"flatpak-run\",\"arg\":\"org.bad..App\"}",
                     RBT_CTL_RESP_ERR, "invalid_flatpak_app_id");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-nix-fetch\",\"arg\":\"--storage\"}",
                     RBT_CTL_RESP_ERR, "invalid_nix_hash");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-restart\",\"arg\":\"ok\x07" "bad\"}",
                     RBT_CTL_RESP_ERR, "malformed_request");
    check_ck_dry_run(pair[0], pair[1],
                     "{\"verb\":\"podman-restart\",\"arg\":\"ok\x7f" "bad\"}",
                     RBT_CTL_RESP_ERR, "malformed_request");

    close(pair[0]);
    close(pair[1]);
}

static int t_rm_entry(const char *path, const struct stat *st, int type, struct FTW *ftw) {
    (void)st;
    (void)type;
    (void)ftw;
    return remove(path);
}

static char *t_save_env(const char *name) {
    const char *v = getenv(name);
    return v ? strdup(v) : NULL;
}

static void t_restore_env(const char *name, char *saved) {
    if (saved) {
        (void)setenv(name, saved, 1);
        free(saved);
    } else {
        (void)unsetenv(name);
    }
}

/* Send a live request; returns the response type and leaves JSON in resp. */
static uint16_t t_ck_live(const char *req, char *resp, size_t cap) {
    uint16_t type = 0u;
    int n = rbt_ck_handle_request_json((const uint8_t *)req, strlen(req), false,
                                       &type, resp, cap);
    CHECK(n > 0);
    return type;
}

/* The fake flatpak renames its dump into place, so a visible file is complete. */
static bool t_take_dump(const char *path, char *out, size_t cap) {
    out[0] = '\0';
    for (int tries = 0; tries < 250; tries++) {
        int fd = open(path, O_RDONLY | O_CLOEXEC);
        if (fd >= 0) {
            size_t used = 0u;
            ssize_t n;
            while (used + 1u < cap && (n = read(fd, out + used, cap - 1u - used)) > 0) {
                used += (size_t)n;
            }
            out[used] = '\0';
            close(fd);
            (void)unlink(path);
            return used > 0u;
        }
        usleep(20000);
    }
    return false;
}

static void test_system_linux_profiles(void) {
    static const char *const bad_values[] = {
        "\"\"", "\"default\"", "\"Default\"", "\"DEFAULT\"", "\"-work\"", "\"_work\"",
        "\".\"", "\"..\"", "\"../work\"", "\"a/b\"", "\"a.b\"", "\"a b\"", "\"work \"",
        "\"a;id\"", "\"$(id)\"", "\"a=b\"",
        "\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"", /* 33 */
        "\"w\\u006frk\"", "\"w\xC3\xB6rk\"", "null", "1", "true", "[\"work\"]", "{}"
    };
    static const char *const bad_requests[] = {
        "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":\"a\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":\"\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\"}",
        "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"Profile\":\"a\"}",
        "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile_id\":\"a\"}",
        "{\"verb\":\"flatpak-run\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"tail\":\"1\",\"profile\":\"a\"}",
        "{\"verb\":\"health\",\"profile\":\"a\"}",
        "{\"verb\":\"podman-ps\",\"profile\":\"a\"}",
        "{\"verb\":\"podman-logs\",\"arg\":\"api\",\"profile\":\"a\"}",
        "{\"verb\":\"podman-build\",\"arg\":\"begin\",\"profile\":\"a\"}",
        "{\"verb\":\"podman-build\",\"arg\":\"run\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-list\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-info\",\"arg\":\"org.a.App\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-install\",\"arg\":\"org.a.App\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-install-start\",\"arg\":\"org.a.App\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-install-progress\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-uninstall\",\"arg\":\"org.a.App\",\"profile\":\"a\"}",
        "{\"verb\":\"flatpak-update\",\"profile\":\"a\"}"
    };
    static const char script[] =
        "#!/bin/sh\n"
        "{\n"
        "  printf 'host-home %s\\nuser-dir %s\\nhost-xdg %s\\nhost-bus %s\\n' "
        "\"$HOME\" \"$FLATPAK_USER_DIR\" \"${XDG_CONFIG_HOME-unset}\" "
        "\"${DBUS_SESSION_BUS_ADDRESS-unset}\"\n"
        "  for a in \"$@\"; do\n"
        "    printf '%s\\n' \"$a\"\n"
        "    case \"$a\" in --env=HOME=*|--env=XDG_*_HOME=*)\n"
        "      d=\"${a#--env=*=}\"\n"
        "      [ ! -e \"$d/marker\" ] || echo STALE\n"
        "      echo x > \"$d/marker\" || echo UNWRITABLE ;;\n"
        "    esac\n"
        "  done\n"
        "} > \"$0.tmp\"\n"
        "mv \"$0.tmp\" \"$0.out\"\n";
    static const char fixed_x11[] =
        "run\n--share=ipc\n--filesystem=/run/rbt:rw\n--socket=wayland\n--socket=x11\n"
        "--env=XDG_RUNTIME_DIR=/run/rbt\n--env=WAYLAND_DISPLAY=wayland-0\n"
        "--env=DBUS_SESSION_BUS_ADDRESS=unix:path=/run/rbt/bus\n"
        "--env=GDK_BACKEND=wayland,x11\n--env=GSK_RENDERER=cairo\n"
        "--env=LIBGL_ALWAYS_SOFTWARE=1\n--env=GSETTINGS_BACKEND=memory\n"
        "--env=LANG=C.UTF-8\n--env=LC_ALL=C.UTF-8\n"
        "--env=GTK_USE_PORTAL=0\n--env=ADW_DISABLE_PORTAL=1\n";
    /* Named: inherited grants reset first, one socket granted, no session bus. */
    static const char named_x11[] =
        "run\n--share=ipc\n--nofilesystem=host:reset\n--filesystem=/run/rbt/wayland-0\n"
        "--socket=wayland\n--socket=x11\n--nosocket=session-bus\n--no-session-bus\n"
        "--env=XDG_RUNTIME_DIR=/run/rbt\n--env=WAYLAND_DISPLAY=wayland-0\n"
        "--env=DBUS_SESSION_BUS_ADDRESS=disabled:\n"
        "--env=GDK_BACKEND=wayland,x11\n--env=GSK_RENDERER=cairo\n"
        "--env=LIBGL_ALWAYS_SOFTWARE=1\n--env=GSETTINGS_BACKEND=memory\n"
        "--env=LANG=C.UTF-8\n--env=LC_ALL=C.UTF-8\n"
        "--env=GTK_USE_PORTAL=0\n--env=ADW_DISABLE_PORTAL=1\n";
    static const char *const names[] = {
        "HOME", "PATH", "DISPLAY", "FLATPAK_USER_DIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME"
    };
    enum { NAMES = sizeof(names) / sizeof(names[0]), CAP = 65536 };
    char *saved[NAMES];
    char tmpl[] = "/tmp/rbt_ck_profile_XXXXXX";
    char root[PATH_MAX];
    char path[PATH_MAX + 64];
    char script_path[PATH_MAX + 64];
    char out_path[PATH_MAX + 64];
    char req[256];
    char *resp = (char *)malloc(CAP);
    char *dump = (char *)malloc(CAP);
    char *want = (char *)malloc(CAP);
    char *search = (char *)malloc(CAP);
    struct stat st;
    int fd;

    CHECK(rbt_ck_valid_profile("a") == 1);
    CHECK(rbt_ck_valid_profile("0Work_two-3") == 1);
    CHECK(rbt_ck_valid_profile("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa") == 1); /* 32 */

    for (int i = 0; i < NAMES; i++) {
        saved[i] = t_save_env(names[i]);
    }
    if (!resp || !dump || !want || !search || !mkdtemp(tmpl) || !realpath(tmpl, root)) {
        CHECK(false);
        goto done;
    }
    CHECK(snprintf(script_path, sizeof(script_path), "%s/flatpak", root) < (int)sizeof(script_path));
    CHECK(snprintf(out_path, sizeof(out_path), "%s/flatpak.out", root) < (int)sizeof(out_path));
    CHECK(snprintf(search, CAP, "%s:%s", root, saved[1] ? saved[1] : "/usr/bin:/bin") < CAP);
    fd = open(script_path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0755);
    CHECK(fd >= 0 && t_write_all(fd, script, sizeof(script) - 1u) == 0);
    if (fd >= 0) {
        close(fd);
    }
    CHECK(setenv("HOME", root, 1) == 0);
    CHECK(setenv("PATH", search, 1) == 0);
    CHECK(setenv("DISPLAY", ":0", 1) == 0);
    CHECK(setenv("XDG_CONFIG_HOME", "/shared-config", 1) == 0);
    (void)unsetenv("FLATPAK_USER_DIR");
    (void)unsetenv("XDG_DATA_HOME");

    /* Rejected requests answer with an error and never touch profile state. */
    for (size_t i = 0; i < sizeof(bad_values) / sizeof(bad_values[0]); i++) {
        CHECK(snprintf(req, sizeof(req),
                       "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":%s}",
                       bad_values[i]) < (int)sizeof(req));
        CHECK(t_ck_live(req, resp, CAP) == RBT_CTL_RESP_ERR);
        CHECK(strstr(resp, "invalid_profile") || strstr(resp, "malformed_request"));
    }
    for (size_t i = 0; i < sizeof(bad_requests) / sizeof(bad_requests[0]); i++) {
        CHECK(t_ck_live(bad_requests[i], resp, CAP) == RBT_CTL_RESP_ERR);
        CHECK(strstr(resp, "\"ok\":false") != NULL);
    }
    CHECK(snprintf(path, sizeof(path), "%s/.var", root) < (int)sizeof(path));
    CHECK(lstat(path, &st) != 0 && errno == ENOENT);

    /* Dry run shows the real launch arguments without creating state. */
    {
        int sp[2];
        CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, sp) == 0);
        CHECK(snprintf(want, CAP, "\"--env=XDG_DATA_HOME=%s/.var/rbt-profiles/org.a.App/work"
                       "/.var/app/org.a.App/data\"", root) < CAP);
        check_ck_dry_run(sp[0], sp[1],
                         "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":\"work\"}",
                         RBT_CTL_RESP_OK, want);
        close(sp[0]);
        close(sp[1]);
        CHECK(lstat(path, &st) != 0 && errno == ENOENT);
    }

    /* Without X11 a named launch has no X socket, and still no shared bus or
     * broad filesystem grant. */
    {
        static const char named[] =
            "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":\"work\"}";
        uint16_t type = 0u;
        CHECK(setenv("DISPLAY", "", 1) == 0);
        CHECK(rbt_ck_handle_request_json((const uint8_t *)named, sizeof(named) - 1u, true,
                                         &type, resp, CAP) > 0);
        CHECK(type == RBT_CTL_RESP_OK);
        CHECK(strstr(resp, "\"--nofilesystem=host:reset\",\"--filesystem=/run/rbt/wayland-0\","
                     "\"--socket=wayland\",\"--nosocket=session-bus\",\"--no-session-bus\"") != NULL);
        CHECK(strstr(resp, "--socket=x11") == NULL);
        CHECK(strstr(resp, "\"--env=GDK_BACKEND=wayland\"") != NULL);
        CHECK(strstr(resp, "/run/rbt/bus") == NULL && strstr(resp, "/run/rbt:rw") == NULL);
        CHECK(setenv("DISPLAY", ":0", 1) == 0);
    }

    /* HOME unset or empty (minimal init): use this user's /etc/passwd home.
     * Dry run only, so the real home directory is never written. */
    for (int empty = 0; empty < 2; empty++) {
        static const char named[] =
            "{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":\"work\"}";
        char home[PATH_MAX] = "";
        const struct passwd *pw = NULL;
        FILE *f = fopen("/etc/passwd", "re");
        uint16_t type = 0u;
        bool found;

        while (f && (pw = fgetpwent(f)) != NULL && pw->pw_uid != geteuid()) {
        }
        found = pw && pw->pw_dir[0] == '/' && realpath(pw->pw_dir, home);
        if (f) {
            (void)fclose(f);
        }
        CHECK((empty ? setenv("HOME", "", 1) : unsetenv("HOME")) == 0);
        CHECK(rbt_ck_handle_request_json((const uint8_t *)named, sizeof(named) - 1u, true,
                                         &type, resp, CAP) > 0);
        if (found) {
            CHECK(snprintf(want, CAP, "\"--env=HOME=%s/.var/rbt-profiles/org.a.App/work"
                           "/.var/app/org.a.App\"", strcmp(home, "/") == 0 ? "" : home) < CAP);
            CHECK(type == RBT_CTL_RESP_OK && strstr(resp, want) != NULL);
        } else {
            CHECK(type == RBT_CTL_RESP_ERR && strstr(resp, "profile_state_unavailable") != NULL);
        }
        CHECK(setenv("HOME", root, 1) == 0);
    }

    /* Longest argv is X11 + GIMP + profile. Case-distinct profiles and distinct
     * apps must each get fresh, writable directories (no STALE/UNWRITABLE). */
    {
        static const char *const runs[][2] = {
            { "org.gimp.GIMP", "work" }, { "org.gimp.GIMP", "Work" },
            { "org.gimp.GIMP", "home-2" }, { "org.a.App", "work" }
        };
        for (size_t i = 0; i < sizeof(runs) / sizeof(runs[0]); i++) {
            const char *app = runs[i][0];
            char home[PATH_MAX + 256];
            char state[PATH_MAX + 512];
            CHECK(snprintf(home, sizeof(home), "%s/.var/rbt-profiles/%s/%s",
                           root, app, runs[i][1]) < (int)sizeof(home));
            CHECK(snprintf(state, sizeof(state), "%s/.var/app/%s", home, app) < (int)sizeof(state));
            CHECK(snprintf(want, CAP,
                           "host-home %s\nuser-dir %s/.local/share/flatpak\nhost-xdg unset\n"
                           "host-bus disabled:\n%s"
                           "--env=HOME=%s\n--env=XDG_CONFIG_HOME=%s/config\n"
                           "--env=XDG_CACHE_HOME=%s/cache\n--env=XDG_DATA_HOME=%s/data\n"
                           "--env=XDG_STATE_HOME=%s/.local/state\n%s\n%s",
                           home, root, named_x11, state, state, state, state, state, app,
                           strcmp(app, "org.gimp.GIMP") == 0 ? "--no-splash\n" : "") < CAP);
            CHECK(snprintf(req, sizeof(req),
                           "{\"verb\":\"flatpak-run\",\"arg\":\"%s\",\"profile\":\"%s\"}",
                           app, runs[i][1]) < (int)sizeof(req));
            CHECK(t_ck_live(req, resp, CAP) == RBT_CTL_RESP_OK);
            CHECK(snprintf(req, sizeof(req), "\"profile\":\"%s\"}", runs[i][1]) < (int)sizeof(req));
            CHECK(strstr(resp, "\"pid\":") != NULL && strstr(resp, req) != NULL);
            CHECK(t_take_dump(out_path, dump, CAP));
            CHECK(strcmp(dump, want) == 0);
            CHECK(stat(home, &st) == 0 && (st.st_mode & 0777) == 0700);
        }
    }

    /* Relaunching a profile returns to its existing state. */
    CHECK(t_ck_live("{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":\"work\"}",
                    resp, CAP) == RBT_CTL_RESP_OK);
    CHECK(t_take_dump(out_path, dump, CAP));
    CHECK(strstr(dump, "STALE\n") != NULL);

    /* No profile: the launcher environment and arguments are unchanged. */
    CHECK(t_ck_live("{\"verb\":\"flatpak-run\",\"arg\":\"org.gimp.GIMP\"}",
                    resp, CAP) == RBT_CTL_RESP_OK);
    CHECK(strstr(resp, "profile") == NULL);
    CHECK(t_take_dump(out_path, dump, CAP));
    CHECK(snprintf(want, CAP, "host-home %s\nuser-dir \nhost-xdg /shared-config\n"
                   "host-bus unix:path=/run/rbt/bus\n%s"
                   "org.gimp.GIMP\n--no-splash\n", root, fixed_x11) < CAP);
    CHECK(strcmp(dump, want) == 0);

    /* A symlinked profile would alias another profile's state. */
    CHECK(snprintf(path, sizeof(path), "%s/.var/rbt-profiles/org.a.App/alias", root) < (int)sizeof(path));
    CHECK(symlink("work", path) == 0);
    CHECK(t_ck_live("{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":\"alias\"}",
                    resp, CAP) == RBT_CTL_RESP_ERR);
    CHECK(strstr(resp, "profile_state_unavailable") != NULL);

    /* execvp failure is an error, never a PID: not executable, then missing. */
    CHECK(setenv("PATH", root, 1) == 0);
    for (int missing = 0; missing < 2; missing++) {
        CHECK((missing ? unlink(script_path) : chmod(script_path, 0644)) == 0);
        CHECK(t_ck_live("{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\"}",
                        resp, CAP) == RBT_CTL_RESP_ERR);
        CHECK(strstr(resp, "spawn_failed") != NULL && strstr(resp, "\"pid\"") == NULL);
        CHECK(t_ck_live("{\"verb\":\"flatpak-run\",\"arg\":\"org.a.App\",\"profile\":\"work\"}",
                        resp, CAP) == RBT_CTL_RESP_ERR);
        CHECK(strstr(resp, "spawn_failed") != NULL && strstr(resp, "\"pid\"") == NULL);
    }
    CHECK(access(out_path, F_OK) != 0);
    CHECK(nftw(root, t_rm_entry, 16, FTW_DEPTH | FTW_PHYS) == 0);

done:
    for (int i = 0; i < NAMES; i++) {
        t_restore_env(names[i], saved[i]);
    }
    free(resp);
    free(dump);
    free(want);
    free(search);
}

static void test_system_linux_cli_and_live_exec(void) {
    rbt_ck_opts_t opts;
    char *av_ok[] = { "rbt_system_linux_agent", "--vsock-connect-host", "5002", "--dry-run", "--once" };
    char *av_def[] = { "rbt_system_linux_agent" };
    char *av_zero[] = { "rbt_system_linux_agent", "--vsock-connect-host", "0" };
    char *av_neg[] = { "rbt_system_linux_agent", "--vsock-connect-host", "-5" };
    char *av_bad[] = { "rbt_system_linux_agent", "--vsock-connect-host", "abc" };
    char *av_miss[] = { "rbt_system_linux_agent", "--vsock-connect-host" };
    char *av_conflict1[] = { "rbt_system_linux_agent", "--host-unix", "/tmp/x", "--vsock-connect-host", "5002" };
    char *av_conflict2[] = { "rbt_system_linux_agent", "--vsock-listen", "5002", "--vsock-connect-host", "5002" };
    char *av_unknown[] = { "rbt_system_linux_agent", "--bogus" };

    /* 1. CLI parsing checks including --vsock-connect-host */
    CHECK(rbt_ck_parse_args(1, av_def, &opts) == 0);
    CHECK(opts.mode == RBT_CK_MODE_VSOCK_LISTEN && opts.vsock_port == RBT_SYSTEM_LINUX_VSOCK_PORT);
    CHECK(rbt_ck_parse_args(5, av_ok, &opts) == 0);
    CHECK(opts.mode == RBT_CK_MODE_VSOCK_CONNECT_HOST);
    CHECK(opts.vsock_port == 5002u && opts.dry_run && opts.once);
    CHECK(rbt_ck_parse_args(3, av_zero, &opts) < 0);
    CHECK(rbt_ck_parse_args(3, av_neg, &opts) < 0);
    CHECK(rbt_ck_parse_args(3, av_bad, &opts) < 0);
    CHECK(rbt_ck_parse_args(2, av_miss, &opts) < 0);
    CHECK(rbt_ck_parse_args(5, av_conflict1, &opts) < 0);
    CHECK(rbt_ck_parse_args(5, av_conflict2, &opts) < 0);
    CHECK(rbt_ck_parse_args(2, av_unknown, &opts) < 0);

    /* 2. Host-initiates-request / guest-replies AF_UNIX stream loop (dry-run) */
    {
        int sp[2];
        pid_t pid;
        rbt_ctl_header_t hdr;
        char *resp = NULL;
        int status = 0;

        CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, sp) == 0);
        pid = fork();
        CHECK(pid >= 0);
        if (pid == 0) {
            close(sp[0]);
            (void)rbt_ck_serve_stream_fd(sp[1], true, false);
            close(sp[1]);
            _exit(0);
        }
        close(sp[1]);
        CHECK(t_send_ctl_frame(sp[0], RBT_CTL_SYSTEM_LINUX_REQUEST,
                               "{\"verb\":\"health\"}", 17u) == 0);
        CHECK(t_recv_ctl_frame(sp[0], &hdr, &resp) == 0);
        CHECK(hdr.msg_type == RBT_CTL_RESP_OK && strstr(resp, "rbt-system-linux-agent") != NULL);
        free(resp);

        CHECK(t_send_ctl_frame(sp[0], RBT_CTL_SYSTEM_LINUX_REQUEST,
                               "{\"verb\":\"flatpak-search\",\"arg\":\"calc\"}", 38u) == 0);
        CHECK(t_recv_ctl_frame(sp[0], &hdr, &resp) == 0);
        CHECK(hdr.msg_type == RBT_CTL_RESP_OK &&
              strstr(resp, "--columns=application,name,description,version") != NULL);
        free(resp);

        CHECK(t_send_ctl_frame(sp[0], RBT_CTL_SYSTEM_LINUX_REQUEST,
                               "{\"verb\":\"shell\"}", 16u) == 0);
        CHECK(t_recv_ctl_frame(sp[0], &hdr, &resp) == 0);
        CHECK(hdr.msg_type == RBT_CTL_RESP_ERR && strstr(resp, "verb_not_allowed") != NULL);
        free(resp);

        close(sp[0]);
        CHECK(waitpid(pid, &status, 0) == pid);
        CHECK(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    }

    /* 3. Live execvp stdout capture, escaping, stderr separation, truncation, & detached run */
    {
        char tmpdir[] = "/tmp/rbt_ck_test_XXXXXX";
        char script_path[256];
        char env_dump_path[256];
        char *orig_path_dup = NULL;
        const char *orig_path = getenv("PATH");
        char *new_path = NULL;
        size_t new_path_cap = 0u;
        int fd;
        uint16_t rtype = 0u;
        char *resp_buf = (char *)malloc(RBT_CTL_MAX_PAYLOAD);
        int rlen;
        const char *script_fmt =
            "#!/bin/sh\n"
            "cmd=\"$1\"\n"
            "if [ \"$cmd\" = \"list\" ]; then\n"
            "  printf 'org.gnome.Calculator\\tCalculator\\t46.1\\n'\n"
            "  printf 'WARN stderr noise\\n' >&2\n"
            "  exit 0\n"
            "elif [ \"$cmd\" = \"search\" ]; then\n"
            "  printf 'org.gnome.Calculator\\tCalc \"Pro\"\\\\1\\tMath & science\\t46.1\\n'\n"
            "  exit 0\n"
            "elif [ \"$cmd\" = \"install\" ]; then\n"
            "  printf 'install-err-detail' >&2\n"
            "  exit 3\n"
            "elif [ \"$cmd\" = \"update\" ]; then\n"
            "  awk 'BEGIN{for(i=0;i<300000;i++) printf \"A\"}'\n"
            "  exit 0\n"
            "elif [ \"$cmd\" = \"run\" ]; then\n"
            "  x11=off\n"
            "  for a in \"$@\"; do [ \"$a\" != --socket=x11 ] || x11=on; app=\"$a\"; done\n"
            "  printf '%%s|%%s|%%s|%%s|%%s|%%s|%%s' \"$x11\" "
            "\"$app\" \"$WAYLAND_DISPLAY\" \"$XDG_RUNTIME_DIR\" "
            "\"$GDK_BACKEND\" \"$GSK_RENDERER\" \"$LIBGL_ALWAYS_SOFTWARE\" > '%s'\n"
            "  sleep 1\n"
            "  exit 0\n"
            "fi\n"
            "exit 2\n";
        char script_body[1024];

        CHECK(resp_buf != NULL);
        CHECK(mkdtemp(tmpdir) != NULL);
        CHECK(snprintf(script_path, sizeof(script_path), "%s/flatpak", tmpdir) < (int)sizeof(script_path));
        CHECK(snprintf(env_dump_path, sizeof(env_dump_path), "%s/env.out", tmpdir) < (int)sizeof(env_dump_path));
        CHECK(snprintf(script_body, sizeof(script_body), script_fmt, env_dump_path) < (int)sizeof(script_body));

        fd = open(script_path, O_WRONLY | O_CREAT | O_TRUNC, 0755);
        CHECK(fd >= 0);
        CHECK(t_write_all(fd, script_body, strlen(script_body)) == 0);
        close(fd);

        if (orig_path) {
            orig_path_dup = strdup(orig_path);
        }
        new_path_cap = strlen(tmpdir) + (orig_path ? strlen(orig_path) : 0u) + 16u;
        new_path = (char *)malloc(new_path_cap);
        CHECK(new_path != NULL);
        if (new_path != NULL) {
            CHECK(snprintf(new_path, new_path_cap, "%s:%s", tmpdir, orig_path ? orig_path : "/usr/bin:/bin") < (int)new_path_cap);
            CHECK(setenv("PATH", new_path, 1) == 0);
            free(new_path);
        }

        /* flatpak-list: stdout captured cleanly without stderr noise */
        rlen = rbt_ck_handle_request_json((const uint8_t *)"{\"verb\":\"flatpak-list\"}", 23u,
                                          false, &rtype, resp_buf, RBT_CTL_MAX_PAYLOAD);
        CHECK(rlen > 0 && rtype == RBT_CTL_RESP_OK);
        CHECK(strstr(resp_buf, "\"verb\":\"flatpak-list\"") != NULL);
        CHECK(strstr(resp_buf, "org.gnome.Calculator\\tCalculator\\t46.1\\n") != NULL);
        CHECK(strstr(resp_buf, "WARN stderr noise") == NULL);

        /* flatpak-search: quotes, backslashes, tabs, newlines JSON-escaped */
        rlen = rbt_ck_handle_request_json((const uint8_t *)"{\"verb\":\"flatpak-search\",\"arg\":\"calc\"}", 38u,
                                          false, &rtype, resp_buf, RBT_CTL_MAX_PAYLOAD);
        CHECK(rlen > 0 && rtype == RBT_CTL_RESP_OK);
        CHECK(strstr(resp_buf, "Calc \\\"Pro\\\"\\\\1") != NULL);

        /* A snapshot before an install is an error. */
        rlen = rbt_ck_handle_request_json((const uint8_t *)"{\"verb\":\"flatpak-install-progress\"}", 35u,
                                          false, &rtype, resp_buf, RBT_CTL_MAX_PAYLOAD);
        CHECK(rlen > 0 && rtype == RBT_CTL_RESP_ERR);
        CHECK(strstr(resp_buf, "no_active_install") != NULL);

        /* Progress parser handles ANSI escapes, UTF-8 block chars, and real MB/s */
        {
            int pct = 0;
            char detail[128];
            const char *tty1 = "\x1b[2K\rInstalling app/org.gimp.GIMP/x86_64/stable\r\n";
            const char *tty2 = "\x1b[2K\r\xE2\x96\x88\xE2\x96\x88\xE2\x96\x91\xE2\x96\x91  42%  43.1 MB/102.6 MB  18.4 MB/s\r";
            const char *tty3 = "Installing... 100%  102.6 MB/102.6 MB  21.0 MB/s\n";
            detail[0] = '\0';
            CHECK(rbt_ck_parse_progress_chunk(tty1, strlen(tty1), &pct, detail, sizeof(detail)) == 1);
            CHECK(pct == 0 && strstr(detail, "Installing") != NULL);
            CHECK(rbt_ck_parse_progress_chunk(tty2, strlen(tty2), &pct, detail, sizeof(detail)) == 1);
            CHECK(pct == 42 && strstr(detail, "43.1 MB/102.6 MB") != NULL);
            CHECK(rbt_ck_parse_progress_chunk(tty3, strlen(tty3), &pct, detail, sizeof(detail)) == 1);
            CHECK(pct == 100 && strstr(detail, "100%") != NULL);
        }

        /* flatpak-install failure: RESP_ERR includes stderr message */
        rlen = rbt_ck_handle_request_json((const uint8_t *)"{\"verb\":\"flatpak-install\",\"arg\":\"org.gnome.Calculator\"}", 55u,
                                          false, &rtype, resp_buf, RBT_CTL_MAX_PAYLOAD);
        CHECK(rlen > 0 && rtype == RBT_CTL_RESP_ERR);
        CHECK(strstr(resp_buf, "\"exit_code\":3") != NULL);
        CHECK(strstr(resp_buf, "install-err-detail") != NULL);

        /* No request after start: a short-lived PTY must still publish
         * its terminal status, including when the hangup races waitpid. */
        {
            const char *req = "{\"verb\":\"flatpak-install-start\",\"arg\":\"org.gnome.Calculator\"}";
            int sp[2], status;
            rbt_ctl_header_t hdr;
            char *frame = NULL;
            CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, sp) == 0);
            pid_t agent = fork();
            CHECK(agent >= 0);
            if (agent == 0) {
                close(sp[0]);
                alarm(5);
                (void)rbt_ck_serve_stream_fd(sp[1], false, false);
                _exit(0);
            }
            close(sp[1]);
            CHECK(t_send_ctl_frame(sp[0], RBT_CTL_SYSTEM_LINUX_REQUEST, req, strlen(req)) == 0);
            CHECK(t_recv_ctl_frame(sp[0], &hdr, &frame) == 0);
            CHECK(frame && hdr.msg_type == RBT_CTL_RESP_OK && strstr(frame, "\"progress_type\":514"));
            free(frame);
            bool done = false;
            while (!done) {
                frame = NULL;
                int rc = t_recv_ctl_frame(sp[0], &hdr, &frame);
                CHECK(rc == 0);
                if (rc != 0) break;
                CHECK(hdr.msg_type == RBT_CTL_INSTALL_PROGRESS);
                done = strstr(frame, "\"done\":1") != NULL;
                if (done) CHECK(strstr(frame, "\"exit_code\":3") != NULL);
                free(frame);
            }
            close(sp[0]);
            CHECK(waitpid(agent, &status, 0) == agent);
            CHECK(WIFEXITED(status) && WEXITSTATUS(status) == 0);
        }

        /* flatpak-update > 256 KiB stdout: bounded without deadlock */
        rlen = rbt_ck_handle_request_json((const uint8_t *)"{\"verb\":\"flatpak-update\"}", 25u,
                                          false, &rtype, resp_buf, RBT_CTL_MAX_PAYLOAD);
        CHECK(rlen > 0 && rtype == RBT_CTL_RESP_OK);
        CHECK(rlen < 270000);

        /* flatpak-run: detached non-blocking with required env vars + real pid */
        const char *saved_display = getenv("DISPLAY");
        char *old_display = saved_display ? strdup(saved_display) : NULL;
        for (int x11 = 0; x11 < 2; x11++) {
            CHECK(setenv("DISPLAY", x11 ? ":0" : "", 1) == 0);
            (void)unlink(env_dump_path);
            rlen = rbt_ck_handle_request_json((const uint8_t *)"{\"verb\":\"flatpak-run\",\"arg\":\"org.gnome.Calculator\"}", 51u,
                                              false, &rtype, resp_buf, RBT_CTL_MAX_PAYLOAD);
            CHECK(rlen > 0 && rtype == RBT_CTL_RESP_OK);
            CHECK(strstr(resp_buf, "\"ok\":true,\"verb\":\"flatpak-run\",\"app_id\":\"org.gnome.Calculator\",\"pid\":") != NULL);
            char env_buf[256] = {0};
            ssize_t n = 0;
            int tries;
            for (tries = 0; tries < 50; tries++) {
                int efd = open(env_dump_path, O_RDONLY);
                if (efd >= 0) {
                    n = read(efd, env_buf, sizeof(env_buf) - 1u);
                    close(efd);
                    if (n > 0) {
                        env_buf[n] = '\0';
                        break;
                    }
                }
                usleep(20000);
            }
            const char *pid_tag = strstr(resp_buf, "\"pid\":");
            CHECK(pid_tag != NULL);
            if (pid_tag != NULL) {
                long cpid = strtol(pid_tag + 6, NULL, 10);
                CHECK(cpid > 0);
                if (cpid > 0) {
                    (void)kill((pid_t)cpid, SIGTERM);
                }
            }
            CHECK(n > 0);
            CHECK(strcmp(env_buf, x11
                         ? "on|org.gnome.Calculator|wayland-0|/run/rbt|wayland,x11|cairo|1"
                         : "off|org.gnome.Calculator|wayland-0|/run/rbt|wayland|cairo|1") == 0);
        }
        if (old_display) {
            (void)setenv("DISPLAY", old_display, 1);
            free(old_display);
        } else {
            (void)unsetenv("DISPLAY");
        }

        if (orig_path_dup) {
            (void)setenv("PATH", orig_path_dup, 1);
            free(orig_path_dup);
        } else {
            (void)unsetenv("PATH");
        }
        (void)unlink(env_dump_path);
        (void)unlink(script_path);
        (void)rmdir(tmpdir);
        free(resp_buf);
    }
}

/* ---------- Test 5: VirGL / Gpu/1 3D submit & present forwarding ---------- */

static int t_send_ctl_bytes(int fd, uint16_t msg_type, const uint8_t *data, size_t len) {
    uint8_t raw[RBT_CTL_HEADER_SIZE];
    rbt_ctl_header_t hdr;
    hdr.magic = RBT_CTL_MAGIC;
    hdr.msg_type = msg_type;
    hdr.flags = RBT_CTL_FLAG_NONE;
    hdr.payload_len = (uint32_t)len;
    if (rbt_ctl_encode_header(raw, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (t_write_all(fd, raw, sizeof(raw)) != 0) {
        return -1;
    }
    if (len > 0u && data != NULL) {
        return t_write_all(fd, data, len);
    }
    return 0;
}

static int t_recv_ctl_bytes(int fd, rbt_ctl_header_t *hdr_out, uint8_t **payload_out) {
    uint8_t raw[RBT_CTL_HEADER_SIZE];
    uint8_t *buf = NULL;
    if (t_read_exact(fd, raw, sizeof(raw)) != 0) {
        return -1;
    }
    if (rbt_ctl_decode_header(raw, hdr_out) != RBT_PROTO_OK) {
        return -1;
    }
    if (hdr_out->payload_len > 0u) {
        buf = (uint8_t *)malloc(hdr_out->payload_len + 1u);
        if (!buf) {
            return -1;
        }
        if (t_read_exact(fd, buf, hdr_out->payload_len) != 0) {
            free(buf);
            return -1;
        }
        buf[hdr_out->payload_len] = '\0';
    }
    *payload_out = buf;
    return 0;
}

typedef struct t_gpu_capture {
    uint32_t submit_calls;
    uint32_t target_dev_id;
    uint32_t vertex_dev_id;
    uint32_t rewritten_surf_dev_id;
    uint32_t rewritten_vb_dev_id;
    uint32_t present_calls;
    uint32_t present_dev_id;
    uint32_t present_fence;
    uint32_t destroy_calls;
    uint32_t last_destroyed_dev_id;
} t_gpu_capture_t;

static int t_gpu_on_submit(const rbt_gpu_submit3d_hdr_t *hdr,
                           uint32_t target_dev_id,
                           uint32_t vertex_dev_id,
                           const uint32_t *rewritten_words,
                           size_t word_count,
                           void *ctx) {
    t_gpu_capture_t *cap = (t_gpu_capture_t *)ctx;
    (void)hdr;
    cap->submit_calls++;
    cap->target_dev_id = target_dev_id;
    cap->vertex_dev_id = vertex_dev_id;
    /* word[0]=CREATE_OBJECT(SURFACE,5), word[1]=objHandle, word[2]=rewritten devId */
    if (word_count >= 16u) {
        cap->rewritten_surf_dev_id = rewritten_words[2];
        /* After CREATE_OBJECT(6 words) + SET_FB_STATE(4 words) = offset 10:
         * word[10]=SET_VERTEX_BUFFERS(3), word[11]=stride, word[12]=offset, word[13]=devId */
        cap->rewritten_vb_dev_id = rewritten_words[13];
    }
    return 0;
}

static int t_gpu_on_present(const rbt_gpu_present_req_t *req,
                            uint32_t dev_id,
                            uint32_t fence,
                            void *ctx) {
    t_gpu_capture_t *cap = (t_gpu_capture_t *)ctx;
    (void)req;
    cap->present_calls++;
    cap->present_dev_id = dev_id;
    cap->present_fence = fence;
    return 0;
}

static void t_gpu_on_destroy(uint32_t dev_id, void *ctx) {
    t_gpu_capture_t *cap = (t_gpu_capture_t *)ctx;
    cap->destroy_calls++;
    cap->last_destroyed_dev_id = dev_id;
}

static void test_virgl_gpu_forwarding(void) {
    int sp[2];
    rbt_ck_gpu_state_t gpu;
    t_gpu_capture_t cap;
    rbt_ctl_header_t rhdr;
    uint8_t *rpay = NULL;
    rbt_gpu_create_req_t creq;
    uint8_t cbuf[RBT_GPU_RESOURCE_CREATE_SIZE];
    rbt_gpu_resp_t gresp = {0};
    uint32_t tex_handle = 0u;
    uint32_t vb_handle = 0u;
    uint32_t depth_handle = 0u;
    uint32_t i;

    memset(&cap, 0, sizeof(cap));
    rbt_ck_gpu_init(&gpu, t_gpu_on_submit, t_gpu_on_present, t_gpu_on_destroy, &cap);
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, sp) == 0);

    /* 1. Protocol-level create bounds rejections */
    creq.target = RBT_GPU_TARGET_TEX2D;
    creq.format = RBT_GPU_FMT_BGRA8_UNORM;
    creq.bind = RBT_GPU_BIND_RENDER_TARGET | RBT_GPU_BIND_SCANOUT;
    creq.width = RBT_GPU_MAX_WIDTH + 1u;
    creq.height = 64u;
    creq.byte_size = (RBT_GPU_MAX_WIDTH + 1u) * 64u * 4u;
    CHECK(rbt_gpu_validate_create_req(&creq) == RBT_PROTO_ERR_BAD_DIMS);

    creq.width = 1024u;
    creq.height = 1024u;
    creq.byte_size = 1024u * 1024u * 4u - 1u;
    CHECK(rbt_gpu_validate_create_req(&creq) == RBT_PROTO_ERR_BAD_BOUNDS);

    creq.byte_size = RBT_GPU_MAX_BYTES + 4u;
    CHECK(rbt_gpu_validate_create_req(&creq) == RBT_PROTO_ERR_BAD_BOUNDS);

    creq.format = 99u;
    creq.byte_size = 1024u * 1024u * 4u;
    CHECK(rbt_gpu_validate_create_req(&creq) == RBT_PROTO_ERR_BAD_FORMAT);

    creq.format = RBT_GPU_FMT_DEPTH32F;
    creq.bind = RBT_GPU_BIND_RENDER_TARGET;
    CHECK(rbt_gpu_validate_create_req(&creq) == RBT_PROTO_ERR_BAD_BIND);

    creq.format = RBT_GPU_FMT_BGRA8_UNORM;
    creq.bind = 0x80000u; /* disallowed bind bit */
    CHECK(rbt_gpu_validate_create_req(&creq) == RBT_PROTO_ERR_BAD_BIND);

    /* 2. Create valid TEX2D render target (64x64 BGRA8) */
    creq.target = RBT_GPU_TARGET_TEX2D;
    creq.format = RBT_GPU_FMT_BGRA8_UNORM;
    creq.bind = RBT_GPU_BIND_RENDER_TARGET | RBT_GPU_BIND_SCANOUT;
    creq.width = 64u;
    creq.height = 64u;
    creq.byte_size = 64u * 64u * 4u;
    CHECK(rbt_gpu_encode_create_req(cbuf, &creq) == RBT_PROTO_OK);
    CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_RESOURCE_CREATE, cbuf, sizeof(cbuf)) == 0);
    CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
    CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
    CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
    CHECK(rbt_gpu_decode_resp(rpay, rhdr.payload_len, &gresp) == RBT_PROTO_OK);
    CHECK(gresp.handle == 0x10u && gresp.fence == 0u);
    tex_handle = gresp.handle;
    free(rpay);

    /* 3. Create valid vertex buffer (4096 bytes) */
    creq.target = RBT_GPU_TARGET_BUFFER;
    creq.format = RBT_GPU_FMT_R8_UNORM;
    creq.bind = RBT_GPU_BIND_VERTEX_BUFFER;
    creq.width = 4096u;
    creq.height = 1u;
    creq.byte_size = 4096u;
    CHECK(rbt_gpu_encode_create_req(cbuf, &creq) == RBT_PROTO_OK);
    CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_RESOURCE_CREATE, cbuf, sizeof(cbuf)) == 0);
    CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
    CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
    CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
    CHECK(rbt_gpu_decode_resp(rpay, rhdr.payload_len, &gresp) == RBT_PROTO_OK);
    CHECK(gresp.handle == 0x11u);
    vb_handle = gresp.handle;
    free(rpay);

    /* 4. Create valid depth texture (to test present rejects DEPTH32F) */
    creq.target = RBT_GPU_TARGET_TEX2D;
    creq.format = RBT_GPU_FMT_DEPTH32F;
    creq.bind = RBT_GPU_BIND_DEPTH_STENCIL;
    creq.width = 64u;
    creq.height = 64u;
    creq.byte_size = 64u * 64u * 4u;
    CHECK(rbt_gpu_encode_create_req(cbuf, &creq) == RBT_PROTO_OK);
    CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_RESOURCE_CREATE, cbuf, sizeof(cbuf)) == 0);
    CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
    CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
    CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
    CHECK(rbt_gpu_decode_resp(rpay, rhdr.payload_len, &gresp) == RBT_PROTO_OK);
    depth_handle = gresp.handle;
    free(rpay);

    /* 5. Submit valid VirGL3D command stream and verify resource handle rewriting */
    {
        uint32_t words[41];
        uint8_t payload[RBT_GPU_SUBMIT_3D_HDR_SIZE + sizeof(words)];
        rbt_gpu_submit3d_hdr_t shdr;
        size_t w = 0u;

        /* CREATE_OBJECT SURFACE (len=5): objHandle=7, res=tex_handle, fmt=BGRA8(1) */
        words[w++] = (5u << 16) | (RBT_VIRGL_OBJ_SURFACE << 8) | RBT_VIRGL_CCMD_CREATE_OBJECT;
        words[w++] = 7u;
        words[w++] = tex_handle;
        words[w++] = 1u;
        words[w++] = 0u;
        words[w++] = 0u;
        /* SET_FRAMEBUFFER_STATE (len=3): nr_cbufs=1, zsurf=0, cbuf0=7 */
        words[w++] = (3u << 16) | RBT_VIRGL_CCMD_SET_FRAMEBUFFER_STATE;
        words[w++] = 1u;
        words[w++] = 0u;
        words[w++] = 7u;
        /* SET_VERTEX_BUFFERS (len=3): stride=16, offset=0, res=vb_handle */
        words[w++] = (3u << 16) | RBT_VIRGL_CCMD_SET_VERTEX_BUFFERS;
        words[w++] = 16u;
        words[w++] = 0u;
        words[w++] = vb_handle;
        /* SET_SCISSOR_STATE (len=3): start=0, min=(0,0), max=(64,64) */
        words[w++] = (3u << 16) | RBT_VIRGL_CCMD_SET_SCISSOR_STATE;
        words[w++] = 0u;
        words[w++] = 0u;
        words[w++] = (64u << 16) | 64u;
        /* CLEAR (len=8) */
        words[w++] = (8u << 16) | RBT_VIRGL_CCMD_CLEAR;
        for (i = 0; i < 8u; i++) {
            words[w++] = 0u;
        }
        /* DRAW_VBO (len=12) */
        words[w++] = (12u << 16) | RBT_VIRGL_CCMD_DRAW_VBO;
        for (i = 0; i < 12u; i++) {
            words[w++] = (i == 1u) ? 3u : 0u; /* count=3 */
        }
        /* END_TRANSFERS (len=0) */
        words[w++] = RBT_VIRGL_CCMD_END_TRANSFERS;
        CHECK(w == 41u);

        shdr.target_handle = tex_handle;
        shdr.vertex_handle = vb_handle;
        shdr.clear_rgb = 0x00112233u;
        shdr.stream_bytes = (uint32_t)(w * 4u);
        CHECK(rbt_gpu_encode_submit3d_hdr(payload, &shdr) == RBT_PROTO_OK);
        for (i = 0; i < w; i++) {
            rbt_put_le32(payload + RBT_GPU_SUBMIT_3D_HDR_SIZE + i * 4u, words[i]);
        }
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_SUBMIT_3D, payload, sizeof(payload)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        CHECK(rbt_gpu_decode_resp(rpay, rhdr.payload_len, &gresp) == RBT_PROTO_OK);
        CHECK(gresp.handle == tex_handle);
        CHECK(cap.submit_calls == 1u);
        CHECK(cap.target_dev_id == 3u && cap.vertex_dev_id == 4u);
        CHECK(cap.rewritten_surf_dev_id == 3u && cap.rewritten_vb_dev_id == 4u);
        free(rpay);

        /* Bad opcode rejected without calling backend */
        words[w - 1u] = 99u; /* invalid opcode */
        rbt_put_le32(payload + RBT_GPU_SUBMIT_3D_HDR_SIZE + (w - 1u) * 4u, words[w - 1u]);
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_SUBMIT_3D, payload, sizeof(payload)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
        CHECK(strstr((const char *)rpay, "invalid_virgl_opcode") != NULL);
        CHECK(cap.submit_calls == 1u);
        free(rpay);

        /* Unowned resource handle inside VirGL stream rejected */
        words[w - 1u] = RBT_VIRGL_CCMD_END_TRANSFERS;
        words[2] = 0x99u; /* bogus client handle */
        rbt_put_le32(payload + RBT_GPU_SUBMIT_3D_HDR_SIZE + (w - 1u) * 4u, words[w - 1u]);
        rbt_put_le32(payload + RBT_GPU_SUBMIT_3D_HDR_SIZE + 2u * 4u, words[2]);
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_SUBMIT_3D, payload, sizeof(payload)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
        CHECK(strstr((const char *)rpay, "unknown_gpu_handle") != NULL);
        CHECK(cap.submit_calls == 1u);
        free(rpay);

        /* Inverted scissor box rejected */
        words[2] = tex_handle;
        words[16] = 100u; /* minX=100 > maxX=64 */
        rbt_put_le32(payload + RBT_GPU_SUBMIT_3D_HDR_SIZE + 2u * 4u, words[2]);
        rbt_put_le32(payload + RBT_GPU_SUBMIT_3D_HDR_SIZE + 16u * 4u, words[16]);
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_SUBMIT_3D, payload, sizeof(payload)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
        CHECK(cap.submit_calls == 1u);
        free(rpay);

        /* Wrong bind flags (swapped target/vertex handles) rejected */
        shdr.target_handle = vb_handle;
        shdr.vertex_handle = tex_handle;
        CHECK(rbt_gpu_encode_submit3d_hdr(payload, &shdr) == RBT_PROTO_OK);
        words[16] = 0u;
        rbt_put_le32(payload + RBT_GPU_SUBMIT_3D_HDR_SIZE + 16u * 4u, 0u);
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_SUBMIT_3D, payload, sizeof(payload)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
        CHECK(strstr((const char *)rpay, "invalid_gpu_bind") != NULL);
        free(rpay);

        /* Oversized & unaligned submit3d header rejections */
        shdr.target_handle = tex_handle;
        shdr.vertex_handle = vb_handle;
        shdr.stream_bytes = RBT_GPU_MAX_SUBMIT_BYTES + 4u;
        CHECK(rbt_gpu_encode_submit3d_hdr(payload, &shdr) == RBT_PROTO_ERR_BAD_BOUNDS);
        shdr.stream_bytes = 5u;
        CHECK(rbt_gpu_encode_submit3d_hdr(payload, &shdr) == RBT_PROTO_ERR_BAD_BOUNDS);
        shdr.stream_bytes = 4u;
        shdr.clear_rgb = 0xFF000000u;
        CHECK(rbt_gpu_encode_submit3d_hdr(payload, &shdr) == RBT_PROTO_ERR_BAD_ARG);
    }

    /* 6. Present valid tex2d returns monotonic nonzero 32-bit fence cookies */
    {
        rbt_gpu_present_req_t preq;
        uint8_t pbuf[RBT_GPU_PRESENT_SIZE];
        preq.handle = tex_handle;
        preq.offset = 0u;
        preq.length = 64u * 64u * 4u;
        preq.stride = 64u * 4u;
        preq.format = RBT_GPU_FMT_BGRA8_UNORM;
        preq.flags = 0u;
        CHECK(rbt_gpu_encode_present_req(pbuf, &preq) == RBT_PROTO_OK);
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_PRESENT, pbuf, sizeof(pbuf)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        CHECK(rbt_gpu_decode_resp(rpay, rhdr.payload_len, &gresp) == RBT_PROTO_OK);
        CHECK(gresp.handle == tex_handle && gresp.fence == 1u);
        CHECK(cap.present_calls == 1u && cap.present_dev_id == 3u && cap.present_fence == 1u);
        free(rpay);

        /* Second present gets fence 2 */
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_PRESENT, pbuf, sizeof(pbuf)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rbt_gpu_decode_resp(rpay, rhdr.payload_len, &gresp) == RBT_PROTO_OK);
        CHECK(gresp.fence == 2u);
        free(rpay);

        /* Out-of-bounds present rejected */
        preq.offset = 4u;
        CHECK(rbt_gpu_encode_present_req(pbuf, &preq) == RBT_PROTO_OK);
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_PRESENT, pbuf, sizeof(pbuf)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
        CHECK(strstr((const char *)rpay, "invalid_gpu_bounds") != NULL);
        free(rpay);

        /* Depth format present rejected */
        preq.handle = depth_handle;
        preq.offset = 0u;
        preq.format = RBT_GPU_FMT_BGRA8_UNORM;
        CHECK(rbt_gpu_encode_present_req(pbuf, &preq) == RBT_PROTO_OK);
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_PRESENT, pbuf, sizeof(pbuf)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
        CHECK(strstr((const char *)rpay, "invalid_gpu_format") != NULL);
        free(rpay);
    }

    /* 7. Fill remaining 13 slots -> 17th create hits table_full */
    creq.target = RBT_GPU_TARGET_BUFFER;
    creq.format = RBT_GPU_FMT_R8_UNORM;
    creq.bind = RBT_GPU_BIND_VERTEX_BUFFER;
    creq.width = 64u;
    creq.height = 1u;
    creq.byte_size = 64u;
    CHECK(rbt_gpu_encode_create_req(cbuf, &creq) == RBT_PROTO_OK);
    for (i = 0; i < RBT_GPU_SLOTS_PER_CLIENT - 3u; i++) {
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_RESOURCE_CREATE, cbuf, sizeof(cbuf)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        free(rpay);
    }
    CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_RESOURCE_CREATE, cbuf, sizeof(cbuf)) == 0);
    CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
    CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
    CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
    CHECK(strstr((const char *)rpay, "gpu_table_full") != NULL);
    free(rpay);

    /* 8. Destroy handle advances generation; double-destroy rejected */
    {
        uint8_t dbuf[RBT_GPU_RESOURCE_DESTROY_SIZE];
        CHECK(rbt_gpu_encode_destroy_req(dbuf, tex_handle) == RBT_PROTO_OK);
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_RESOURCE_DESTROY, dbuf, sizeof(dbuf)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        CHECK(cap.destroy_calls == 1u && cap.last_destroyed_dev_id == 3u);
        free(rpay);

        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_RESOURCE_DESTROY, dbuf, sizeof(dbuf)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
        CHECK(strstr((const char *)rpay, "unknown_gpu_handle") != NULL);
        free(rpay);

        /* Re-creating in freed slot yields new generation handle (0x30: destroy 2->3, create 3->4) */
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_GPU_RESOURCE_CREATE, cbuf, sizeof(cbuf)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, &gpu, NULL) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        CHECK(rbt_gpu_decode_resp(rpay, rhdr.payload_len, &gresp) == RBT_PROTO_OK);
        CHECK(gresp.handle == 0x30u);
        free(rpay);
    }

    close(sp[0]);
    close(sp[1]);
}

/* ---------- Test 6: Clipboard roundtrip & PCM audio forwarding ---------- */

typedef struct t_audio_capture {
    uint32_t calls;
    uint32_t frames;
    uint32_t bytes;
    uint8_t  last_sample0;
    uint8_t  last_sample_end;
} t_audio_capture_t;

static int t_audio_sink_portal(const rbt_audio_pcm_hdr_t *hdr,
                               const uint8_t *pcm, void *ctx) {
    t_audio_capture_t *cap = (t_audio_capture_t *)ctx;
    cap->calls++;
    cap->frames += hdr->frame_count;
    cap->bytes += hdr->pcm_bytes;
    if (hdr->pcm_bytes > 0u) {
        cap->last_sample0 = pcm[0];
        cap->last_sample_end = pcm[hdr->pcm_bytes - 1u];
    }
    return 0;
}

static int t_audio_sink_ck(const rbt_audio_pcm_hdr_t *hdr,
                           const uint8_t *pcm, void *ctx) {
    return t_audio_sink_portal(hdr, pcm, ctx);
}

static void test_clipboard_and_audio_forwarding(void) {
    int sp[2];
    rbt_portal_clip_state_t clip;
    rbt_portal_audio_state_t paudio;
    rbt_ck_audio_state_t ckaudio;
    t_audio_capture_t pcap;
    t_audio_capture_t ckcap;
    rbt_ctl_header_t rhdr;
    uint8_t *rpay = NULL;
    rbt_audio_pcm_hdr_t ahdr;
    rbt_audio_status_resp_t astat = {0};

    memset(&pcap, 0, sizeof(pcap));
    memset(&ckcap, 0, sizeof(ckcap));
    CHECK(rbt_portal_clip_init(&clip) == 0);
    rbt_portal_audio_init(&paudio, t_audio_sink_portal, &pcap);
    rbt_ck_audio_init(&ckaudio, t_audio_sink_ck, &ckcap);
    CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, sp) == 0);

    /* 1. Clipboard local set -> get roundtrip with escapes */
    {
        const char *set_req = "{\"mime\":\"text/plain;charset=utf-8\",\"data\":\"hi \\\"rbt\\\"\\nline2\\t\\\\end\"}";
        const char *expect_get = "{\"mime\":\"text/plain;charset=utf-8\",\"data\":\"hi \\\"rbt\\\"\\nline2\\t\\\\end\"}";
        CHECK(t_send_ctl_frame(sp[0], RBT_CTL_PORTAL_CLIPBOARD_SET, set_req, strlen(set_req)) == 0);
        CHECK(rbt_portal_serve_one_local(sp[1], &clip, &paudio) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        free(rpay);

        CHECK(t_send_ctl_frame(sp[0], RBT_CTL_PORTAL_CLIPBOARD_GET, "{}", 2u) == 0);
        CHECK(rbt_portal_serve_one_local(sp[1], &clip, &paudio) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        CHECK(strcmp((const char *)rpay, expect_get) == 0);
        free(rpay);

        /* Oversized clipboard (>256 KiB) rejected without clobbering prior value
         * (write from a forked child so the 256 KiB frame cannot fill AF_UNIX send buffer). */
        {
            char *oversize = (char *)malloc(RBT_CLIPBOARD_MAX_BYTES + 32u);
            CHECK(oversize != NULL);
            if (oversize != NULL) {
                size_t olen;
                pid_t wpid;
                int wstatus = 0;
                memcpy(oversize, "{\"data\":\"", 9u);
                memset(oversize + 9u, 'Z', RBT_CLIPBOARD_MAX_BYTES + 1u);
                memcpy(oversize + 9u + RBT_CLIPBOARD_MAX_BYTES + 1u, "\"}", 3u);
                olen = strlen(oversize);
                wpid = fork();
                CHECK(wpid >= 0);
                if (wpid == 0) {
                    int rc = t_send_ctl_frame(sp[0], RBT_CTL_PORTAL_CLIPBOARD_SET, oversize, olen);
                    free(oversize);
                    _exit(rc == 0 ? 0 : 1);
                }
                CHECK(rbt_portal_serve_one_local(sp[1], &clip, &paudio) == 0);
                CHECK(waitpid(wpid, &wstatus, 0) == wpid);
                CHECK(WIFEXITED(wstatus) && WEXITSTATUS(wstatus) == 0);
                CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
                CHECK(rhdr.msg_type == RBT_CTL_RESP_ERR);
                free(rpay);
                free(oversize);
            }
        }
        CHECK(t_send_ctl_frame(sp[0], RBT_CTL_PORTAL_CLIPBOARD_GET, "", 0u) == 0);
        CHECK(rbt_portal_serve_one_local(sp[1], &clip, &paudio) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        CHECK(strcmp((const char *)rpay, expect_get) == 0);
        free(rpay);
    }

    /* 2. PCM audio submit + drain on portal local endpoint */
    {
        uint8_t frame[RBT_AUDIO_HDR_SIZE + 256u * 2u * 2u]; /* 256 frames, stereo S16LE */
        uint32_t i;
        ahdr.stream_id = 42u;
        ahdr.sample_rate = 48000u;
        ahdr.channels = 2u;
        ahdr.format = RBT_AUDIO_FMT_S16LE;
        ahdr.frame_count = 256u;
        ahdr.pcm_bytes = 256u * 2u * 2u;
        CHECK(rbt_audio_encode_pcm_hdr(frame, &ahdr) == RBT_PROTO_OK);
        for (i = 0; i < ahdr.pcm_bytes; i++) {
            frame[RBT_AUDIO_HDR_SIZE + i] = (uint8_t)((i * 17u + 5u) & 0xFFu);
        }
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_AUDIO_PCM_SUBMIT, frame, sizeof(frame)) == 0);
        CHECK(rbt_portal_serve_one_local(sp[1], &clip, &paudio) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        CHECK(rbt_audio_decode_status_resp(rpay, rhdr.payload_len, &astat) == RBT_PROTO_OK);
        CHECK(astat.stream_id == 42u && astat.total_frames == 256u && astat.total_bytes == 1024u);
        CHECK(pcap.calls == 1u && pcap.last_sample0 == 5u);
        CHECK(pcap.last_sample_end == frame[sizeof(frame) - 1u]);
        free(rpay);

        /* Drain query */
        {
            uint8_t dbuf[RBT_AUDIO_DRAIN_REQ_SIZE];
            CHECK(rbt_audio_encode_drain_req(dbuf, 42u) == RBT_PROTO_OK);
            CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_AUDIO_PCM_DRAIN, dbuf, sizeof(dbuf)) == 0);
            CHECK(rbt_portal_serve_one_local(sp[1], &clip, &paudio) == 0);
            CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
            CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
            CHECK(rbt_audio_decode_status_resp(rpay, rhdr.payload_len, &astat) == RBT_PROTO_OK);
            CHECK(astat.stream_id == 42u && astat.total_frames == 256u && astat.total_bytes == 1024u);
            free(rpay);
        }
    }

    /* 3. PCM audio submit + drain on system-linux endpoint (F32LE mono 44.1 kHz) */
    {
        uint8_t frame[RBT_AUDIO_HDR_SIZE + 64u * 1u * 4u];
        uint32_t i;
        ahdr.stream_id = 7u;
        ahdr.sample_rate = 44100u;
        ahdr.channels = 1u;
        ahdr.format = RBT_AUDIO_FMT_F32LE;
        ahdr.frame_count = 64u;
        ahdr.pcm_bytes = 64u * 4u;
        CHECK(rbt_audio_encode_pcm_hdr(frame, &ahdr) == RBT_PROTO_OK);
        for (i = 0; i < ahdr.pcm_bytes; i++) {
            frame[RBT_AUDIO_HDR_SIZE + i] = (uint8_t)(i & 0xFFu);
        }
        CHECK(t_send_ctl_bytes(sp[0], RBT_CTL_AUDIO_PCM_SUBMIT, frame, sizeof(frame)) == 0);
        CHECK(rbt_ck_serve_one_fd_ctx(sp[1], false, NULL, &ckaudio) == 0);
        CHECK(t_recv_ctl_bytes(sp[0], &rhdr, &rpay) == 0);
        CHECK(rhdr.msg_type == RBT_CTL_RESP_OK);
        CHECK(rbt_audio_decode_status_resp(rpay, rhdr.payload_len, &astat) == RBT_PROTO_OK);
        CHECK(astat.stream_id == 7u && astat.total_frames == 64u && astat.total_bytes == 256u);
        CHECK(ckcap.calls == 1u && ckcap.last_sample0 == 0u && ckcap.last_sample_end == 255u);
        free(rpay);
    }

    /* 4. Audio header bounds & overflow rejections */
    ahdr.stream_id = 0u;
    CHECK(rbt_audio_validate_pcm_hdr(&ahdr) == RBT_PROTO_ERR_BAD_HANDLE);
    ahdr.stream_id = 1u;
    ahdr.sample_rate = 4000u;
    CHECK(rbt_audio_validate_pcm_hdr(&ahdr) == RBT_PROTO_ERR_BAD_ARG);
    ahdr.sample_rate = 48000u;
    ahdr.channels = 9u;
    CHECK(rbt_audio_validate_pcm_hdr(&ahdr) == RBT_PROTO_ERR_BAD_ARG);
    ahdr.channels = 2u;
    ahdr.format = 99u;
    CHECK(rbt_audio_validate_pcm_hdr(&ahdr) == RBT_PROTO_ERR_BAD_FORMAT);
    ahdr.format = RBT_AUDIO_FMT_F32LE;
    ahdr.frame_count = 0x40000000u; /* overflows 32-bit byte count */
    ahdr.pcm_bytes = 0u;
    CHECK(rbt_audio_validate_pcm_hdr(&ahdr) == RBT_PROTO_ERR_TOO_LARGE);
    ahdr.frame_count = 64u;
    ahdr.pcm_bytes = 64u; /* mismatched byte length */
    CHECK(rbt_audio_validate_pcm_hdr(&ahdr) == RBT_PROTO_ERR_BAD_BOUNDS);

    rbt_portal_clip_destroy(&clip);
    close(sp[0]);
    close(sp[1]);
}

int main(int argc, char **argv) {
    if (argc == 2 && strcmp(argv[1], "--portal-only") == 0) {
        test_portal_shim();
    } else {
        test_proto_headers();
        test_wl_shim_memfd_and_lifecycle();
        test_wl_shim_pipe_and_limits();
        test_portal_shim();
        test_system_linux_agent();
        test_system_linux_profiles();
        test_system_linux_cli_and_live_exec();
        test_virgl_gpu_forwarding();
        test_clipboard_and_audio_forwarding();
    }

    printf("test_linux_guest: %d passed, %d failed\n", g_pass, g_fail);
    return (g_fail == 0) ? 0 : 1;
}
