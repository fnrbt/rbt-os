/*
 * rbt_portal_shim.c — Minimal xdg-desktop-portal bridge over AF_VSOCK
 * (with --host-unix fallback) using RCT1 length-prefixed JSON frames.
 *
 * Supported operations:
 *   - FileChooser (open / save -> live session on this connected socket; the
 *     socket itself is the grant, no path or ID is ever exchanged). Processes
 *     sharing this VM are not isolated from each other; the host independently
 *     decides which VM/stream may hold a session and aborts it on close.
 *   - OpenURI (http:// / https:// only, rejects shell/control chars)
 *   - Clipboard, delegated to the host (rbt_paste.h): plain UTF-8 text only,
 *     offers <= 32700 bytes, deliveries <= 65536 bytes. The guest-private
 *     clipboard (rbt_portal_serve_one_local) never reaches the host and is
 *     bounded separately, <= 256 KiB.
 *   - Audio PCM (submit / drain, bounded <= 256 KiB per frame)
 */

#define _GNU_SOURCE

#include "rbt_vsock_proto.h"

#include <errno.h>
#include <inttypes.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/un.h>
#include <unistd.h>
#include <linux/vm_sockets.h>

#define RBT_PORTAL_FILE_MAX_FRAME 8448u /* RCT1 payload cap for file sessions */
#define RBT_PORTAL_FILE_MAX_IO    4096u /* bytes per read / write */
#define RBT_PORTAL_FILE_MAX_HEX   (2u * RBT_PORTAL_FILE_MAX_IO)
#define RBT_PORTAL_MAX_ERR_CODE   64u
#define RBT_PORTAL_IO_TIMEOUT_SEC 30
#define RBT_PORTAL_MAX_NAME_LEN   255u
#define RBT_PORTAL_MAX_URI_LEN    2048u
#define RBT_PORTAL_MAX_TITLE_LEN  255u
#define RBT_PORTAL_MAX_MIME_LEN   128u

/* ---------- I/O helpers ---------- */

static int rbt_portal_write_all(int fd, const void *buf, size_t len) {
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
                if (n < 0) {
                    if (errno == EINTR) {
                        continue;
                    }
                    return -1;
                }
            } else {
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

static int rbt_portal_read_exact(int fd, void *buf, size_t len) {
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

static int rbt_portal_send_frame(int fd, uint16_t msg_type,
                                 const void *payload, uint32_t payload_len) {
    uint8_t hdr_bytes[RBT_CTL_HEADER_SIZE];
    rbt_ctl_header_t hdr;
    hdr.magic = RBT_CTL_MAGIC;
    hdr.msg_type = msg_type;
    hdr.flags = RBT_CTL_FLAG_NONE;
    hdr.payload_len = payload_len;
    if (rbt_ctl_encode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (rbt_portal_write_all(fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return -1;
    }
    if (payload_len > 0u && payload != NULL) {
        if (rbt_portal_write_all(fd, payload, payload_len) != 0) {
            return -1;
        }
    }
    return 0;
}

static bool rbt_portal_is_file_type(uint16_t msg_type) {
    return msg_type == RBT_CTL_PORTAL_FILE_OPEN ||
           msg_type == RBT_CTL_PORTAL_FILE_SAVE;
}

/* Bound every blocking read/write on a socket so an idle peer cannot wedge us. */
static int rbt_portal_set_timeouts(int fd) {
    struct timeval tv;
    memset(&tv, 0, sizeof(tv));
    tv.tv_sec = RBT_PORTAL_IO_TIMEOUT_SEC;
    if (setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv)) != 0 ||
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof(tv)) != 0) {
        return -1;
    }
    return 0;
}

#define RBT_PORTAL_RECV_IO        (-1) /* EOF, timeout or I/O error */
#define RBT_PORTAL_RECV_MALFORMED (-2) /* bad header or payload over the cap */

/*
 * Receive one frame of at most max_payload bytes. FileChooser frames are always
 * held to RBT_PORTAL_FILE_MAX_FRAME. The cap is checked before allocating;
 * *msg_type_out is set whenever the header itself decoded.
 */
static int rbt_portal_recv_frame_capped(int fd, uint32_t max_payload,
                                        uint16_t *msg_type_out,
                                        uint8_t **payload_out, uint32_t *len_out) {
    uint8_t hdr_bytes[RBT_CTL_HEADER_SIZE];
    rbt_ctl_header_t hdr;
    uint8_t *buf = NULL;

    if (rbt_portal_read_exact(fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return RBT_PORTAL_RECV_IO;
    }
    if (rbt_ctl_decode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return RBT_PORTAL_RECV_MALFORMED;
    }
    *msg_type_out = hdr.msg_type;
    if (hdr.payload_len > max_payload ||
        (rbt_portal_is_file_type(hdr.msg_type) &&
         hdr.payload_len > RBT_PORTAL_FILE_MAX_FRAME)) {
        return RBT_PORTAL_RECV_MALFORMED;
    }
    if (hdr.payload_len > 0u) {
        buf = (uint8_t *)malloc(hdr.payload_len + 1u);
        if (!buf) {
            return -1;
        }
        if (rbt_portal_read_exact(fd, buf, hdr.payload_len) != 0) {
            free(buf);
            return -1;
        }
        buf[hdr.payload_len] = '\0';
    }
    *payload_out = buf;
    *len_out = hdr.payload_len;
    return 0;
}

static int rbt_portal_recv_frame(int fd, uint16_t *msg_type_out,
                                 uint8_t **payload_out, uint32_t *len_out) {
    return rbt_portal_recv_frame_capped(fd, RBT_CTL_MAX_PAYLOAD, msg_type_out,
                                        payload_out, len_out);
}

static int rbt_portal_send_err(int fd, const char *reason) {
    char buf[256];
    int n = snprintf(buf, sizeof(buf), "{\"error\":\"%s\"}",
                     reason ? reason : "invalid_request");
    if (n < 0 || (size_t)n >= sizeof(buf)) {
        return -1;
    }
    return rbt_portal_send_frame(fd, RBT_CTL_RESP_ERR, buf, (uint32_t)n);
}

/* ---------- Strict validators ---------- */

static int rbt_portal_has_ctl_chars(const char *s, size_t len, bool allow_ws) {
    size_t i;
    for (i = 0; i < len; i++) {
        unsigned char ch = (unsigned char)s[i];
        if (ch == 0u) {
            return 1;
        }
        if (ch == 0x7Fu) {
            return 1;
        }
        if (ch < 0x20u) {
            if (allow_ws && (ch == '\t' || ch == '\n' || ch == '\r')) {
                continue;
            }
            return 1;
        }
    }
    return 0;
}

int rbt_portal_validate_default_name(const char *name) {
    size_t len;
    size_t i;
    if (!name) {
        return -1;
    }
    len = strlen(name);
    if (len == 0u || len > RBT_PORTAL_MAX_NAME_LEN) {
        return -1;
    }
    if (rbt_portal_has_ctl_chars(name, len, false)) {
        return -1;
    }
    if (strcmp(name, ".") == 0 || strcmp(name, "..") == 0) {
        return -1;
    }
    for (i = 0; i < len; i++) {
        if (name[i] == '/' || name[i] == '\\') {
            return -1;
        }
    }
    return 0;
}

int rbt_portal_validate_uri(const char *uri) {
    size_t len;
    size_t scheme_len;
    size_t i;
    char first_after;

    if (!uri) {
        return -1;
    }
    len = strlen(uri);
    if (len == 0u || len > RBT_PORTAL_MAX_URI_LEN) {
        return -1;
    }
    if (strncmp(uri, "http://", 7u) == 0) {
        scheme_len = 7u;
    } else if (strncmp(uri, "https://", 8u) == 0) {
        scheme_len = 8u;
    } else {
        return -1; /* strictly http:// or https:// */
    }
    if (len <= scheme_len) {
        return -1;
    }
    first_after = uri[scheme_len];
    if (first_after == '/' || first_after == '?' || first_after == '#' ||
        first_after == '@') {
        return -1; /* missing authority host */
    }
    for (i = 0; i < len; i++) {
        unsigned char ch = (unsigned char)uri[i];
        /* Reject whitespace, control chars, DEL, and non-ASCII unencoded bytes. */
        if (ch < 0x21u || ch >= 0x7Fu) {
            return -1;
        }
        /* Reject shell/injection metacharacters. */
        switch (ch) {
        case '`':
        case '$':
        case ';':
        case '|':
        case '<':
        case '>':
        case '"':
        case '\'':
        case '\\':
        case '(':
        case ')':
        case '{':
        case '}':
            return -1;
        default:
            break;
        }
    }
    return 0;
}

/* ---------- Minimal strict JSON object parser ---------- */

static void rbt_json_skip_ws(const char **p, const char *end) {
    while (*p < end) {
        char ch = **p;
        if (ch == ' ' || ch == '\t' || ch == '\r' || ch == '\n') {
            (*p)++;
        } else {
            break;
        }
    }
}

/*
 * Parse a JSON string starting at *p (which must point to '"').
 * Unescapes into out (up to out_cap - 1 bytes) if out != NULL.
 * Always writes decoded byte length to *out_len if out_len != NULL.
 * Rejects unescaped control chars < 0x20 and unknown escapes.
 */
static int rbt_json_parse_string(const char **p, const char *end,
                                 char *out, size_t out_cap, size_t *out_len,
                                 bool allow_ws_escapes) {
    size_t len = 0u;
    if (*p >= end || **p != '"') {
        return -1;
    }
    (*p)++;
    while (*p < end) {
        unsigned char ch = (unsigned char)**p;
        (*p)++;
        if (ch == '"') {
            if (out && out_cap > 0u) {
                if (len >= out_cap) {
                    return -1;
                }
                out[len] = '\0';
            }
            if (out_len) {
                *out_len = len;
            }
            return 0;
        }
        if (ch < 0x20u) {
            return -1; /* unescaped control char */
        }
        if (ch == '\\') {
            unsigned char esc;
            unsigned char dec;
            if (*p >= end) {
                return -1;
            }
            esc = (unsigned char)**p;
            (*p)++;
            switch (esc) {
            case '"':  dec = '"';  break;
            case '\\': dec = '\\'; break;
            case '/':  dec = '/';  break;
            case 'n':
                if (!allow_ws_escapes) {
                    return -1;
                }
                dec = '\n';
                break;
            case 'r':
                if (!allow_ws_escapes) {
                    return -1;
                }
                dec = '\r';
                break;
            case 't':
                if (!allow_ws_escapes) {
                    return -1;
                }
                dec = '\t';
                break;
            default:
                return -1;
            }
            if (out) {
                if (len + 1u >= out_cap) {
                    return -1;
                }
                out[len] = (char)dec;
            }
            len++;
        } else {
            if (out) {
                if (len + 1u >= out_cap) {
                    return -1;
                }
                out[len] = (char)ch;
            }
            len++;
        }
    }
    return -1; /* unterminated string */
}

/*
 * Parse a flat JSON object of string fields (allowlisted keys only).
 * Calls callback for each key/value pair. Rejects duplicate/malformed syntax.
 */
typedef int (*rbt_portal_kv_cb)(const char *key, const char *val, size_t val_len,
                                void *ctx);

static int rbt_portal_parse_json_obj(const uint8_t *payload, size_t len,
                                     size_t max_val_bytes,
                                     bool allow_ws_escapes,
                                     rbt_portal_kv_cb cb, void *ctx) {
    const char *p = (const char *)payload;
    const char *end;
    char key[64];
    char *val;
    bool first = true;

    if (!payload || len == 0u || len > RBT_CTL_MAX_PAYLOAD) {
        return -1;
    }
    end = p + len;
    val = (char *)malloc(max_val_bytes + 1u);
    if (!val) {
        return -1;
    }

    rbt_json_skip_ws(&p, end);
    if (p >= end || *p != '{') {
        free(val);
        return -1;
    }
    p++;
    rbt_json_skip_ws(&p, end);

    if (p < end && *p == '}') {
        p++;
        rbt_json_skip_ws(&p, end);
        free(val);
        return (p == end) ? 0 : -1;
    }

    while (p < end) {
        size_t klen = 0u;
        size_t vlen = 0u;
        if (!first) {
            if (*p != ',') {
                free(val);
                return -1;
            }
            p++;
            rbt_json_skip_ws(&p, end);
        }
        first = false;

        if (rbt_json_parse_string(&p, end, key, sizeof(key), &klen, false) != 0) {
            free(val);
            return -1;
        }
        rbt_json_skip_ws(&p, end);
        if (p >= end || *p != ':') {
            free(val);
            return -1;
        }
        p++;
        rbt_json_skip_ws(&p, end);
        if (rbt_json_parse_string(&p, end, val, max_val_bytes + 1u, &vlen,
                                  allow_ws_escapes) != 0) {
            free(val);
            return -1;
        }
        if (cb(key, val, vlen, ctx) != 0) {
            free(val);
            return -1;
        }
        rbt_json_skip_ws(&p, end);
        if (p >= end) {
            free(val);
            return -1;
        }
        if (*p == '}') {
            p++;
            rbt_json_skip_ws(&p, end);
            free(val);
            return (p == end) ? 0 : -1;
        }
    }
    free(val);
    return -1;
}

/* ---------- Per-message validation callbacks ---------- */

typedef struct rbt_portal_file_ctx {
    bool seen_title;
    bool seen_default_name;
} rbt_portal_file_ctx_t;

static int rbt_portal_file_req_cb(const char *key, const char *val,
                                  size_t val_len, void *ctx_ptr) {
    rbt_portal_file_ctx_t *ctx = (rbt_portal_file_ctx_t *)ctx_ptr;
    if (strcmp(key, "title") == 0) {
        if (ctx->seen_title || val_len > RBT_PORTAL_MAX_TITLE_LEN ||
            rbt_portal_has_ctl_chars(val, val_len, false)) {
            return -1;
        }
        ctx->seen_title = true;
        return 0;
    }
    if (strcmp(key, "default_name") == 0) {
        if (ctx->seen_default_name || rbt_portal_validate_default_name(val) != 0) {
            return -1;
        }
        ctx->seen_default_name = true;
        return 0;
    }
    return -1;
}

typedef struct rbt_portal_uri_ctx {
    bool seen_uri;
} rbt_portal_uri_ctx_t;

static int rbt_portal_uri_req_cb(const char *key, const char *val,
                                 size_t val_len, void *ctx_ptr) {
    rbt_portal_uri_ctx_t *ctx = (rbt_portal_uri_ctx_t *)ctx_ptr;
    (void)val_len;
    if (strcmp(key, "uri") == 0) {
        if (ctx->seen_uri || rbt_portal_validate_uri(val) != 0) {
            return -1;
        }
        ctx->seen_uri = true;
        return 0;
    }
    return -1;
}

typedef struct rbt_portal_clip_ctx {
    bool seen_mime;
    bool seen_data;
    char *mime_out;
    size_t mime_cap;
    char *data_out;
    size_t data_cap;
    size_t *data_len_out;
} rbt_portal_clip_ctx_t;

static int rbt_portal_clip_cb(const char *key, const char *val,
                              size_t val_len, void *ctx_ptr) {
    rbt_portal_clip_ctx_t *ctx = (rbt_portal_clip_ctx_t *)ctx_ptr;
    if (strcmp(key, "mime") == 0) {
        if (ctx->seen_mime || val_len == 0u || val_len > RBT_PORTAL_MAX_MIME_LEN ||
            rbt_portal_has_ctl_chars(val, val_len, false)) {
            return -1;
        }
        if (ctx->mime_out && val_len + 1u <= ctx->mime_cap) {
            memcpy(ctx->mime_out, val, val_len);
            ctx->mime_out[val_len] = '\0';
        }
        ctx->seen_mime = true;
        return 0;
    }
    if (strcmp(key, "data") == 0) {
        if (ctx->seen_data || val_len > RBT_CLIPBOARD_MAX_BYTES) {
            return -1;
        }
        if (rbt_portal_has_ctl_chars(val, val_len, true)) {
            return -1;
        }
        if (ctx->data_out && val_len + 1u <= ctx->data_cap) {
            memcpy(ctx->data_out, val, val_len);
            ctx->data_out[val_len] = '\0';
        }
        if (ctx->data_len_out) {
            *ctx->data_len_out = val_len;
        }
        ctx->seen_data = true;
        return 0;
    }
    return -1;
}

/* ---------- FileChooser session messages ---------- */

typedef enum rbt_portal_file_phase {
    RBT_FILE_PENDING = 1,  /* waiting for the user's choice */
    RBT_FILE_DOCUMENT = 2, /* open granted: read only */
    RBT_FILE_SAVE = 4,     /* save granted: write / truncate / commit only */
    RBT_FILE_DONE = 8      /* terminal */
} rbt_portal_file_phase_t;

typedef enum rbt_portal_file_op {
    RBT_FILE_OP_START = 0,
    RBT_FILE_OP_POLL,
    RBT_FILE_OP_READ,
    RBT_FILE_OP_WRITE,
    RBT_FILE_OP_TRUNCATE,
    RBT_FILE_OP_COMMIT,
    RBT_FILE_OP_CANCEL
} rbt_portal_file_op_t;

#define RBT_FILE_KEY_OP     0x01u
#define RBT_FILE_KEY_OFFSET 0x02u
#define RBT_FILE_KEY_COUNT  0x04u
#define RBT_FILE_KEY_DATA   0x08u
#define RBT_FILE_KEY_SIZE   0x10u

/* Exact key set and permitted phases for each client op. */
static const struct {
    const char          *name;
    rbt_portal_file_op_t op;
    unsigned             keys;
    unsigned             phases;
} rbt_portal_file_ops[] = {
    {"poll", RBT_FILE_OP_POLL, RBT_FILE_KEY_OP, RBT_FILE_PENDING},
    {"read", RBT_FILE_OP_READ,
     RBT_FILE_KEY_OP | RBT_FILE_KEY_OFFSET | RBT_FILE_KEY_COUNT, RBT_FILE_DOCUMENT},
    {"write", RBT_FILE_OP_WRITE,
     RBT_FILE_KEY_OP | RBT_FILE_KEY_OFFSET | RBT_FILE_KEY_DATA, RBT_FILE_SAVE},
    {"truncate", RBT_FILE_OP_TRUNCATE, RBT_FILE_KEY_OP | RBT_FILE_KEY_SIZE,
     RBT_FILE_SAVE},
    {"commit", RBT_FILE_OP_COMMIT, RBT_FILE_KEY_OP, RBT_FILE_SAVE},
    {"cancel", RBT_FILE_OP_CANCEL, RBT_FILE_KEY_OP,
     RBT_FILE_PENDING | RBT_FILE_DOCUMENT | RBT_FILE_SAVE},
};

typedef struct rbt_portal_file_msg {
    unsigned             seen;
    char                 name[16];
    rbt_portal_file_op_t op;
    uint64_t             offset;
    uint64_t             size;
    uint64_t             count;
    size_t               data_len; /* hex digits */
    char                 data[RBT_PORTAL_FILE_MAX_HEX + 1u];
} rbt_portal_file_msg_t;

/* Canonical nonnegative decimal, at most INT64_MAX. */
static int rbt_portal_parse_decimal(const char *s, size_t len, uint64_t *out) {
    uint64_t v = 0u;
    size_t i;
    if (len == 0u || len > 19u || (len > 1u && s[0] == '0')) {
        return -1;
    }
    for (i = 0; i < len; i++) {
        if (s[i] < '0' || s[i] > '9') {
            return -1;
        }
        v = v * 10u + (uint64_t)(s[i] - '0'); /* 19 digits always fit in 64 bits */
    }
    if (v > (uint64_t)INT64_MAX) {
        return -1;
    }
    *out = v;
    return 0;
}

/* Lowercase hex byte pairs; empty is accepted (callers bound the length). */
static bool rbt_portal_is_hex(const char *s, size_t len) {
    size_t i;
    if (len % 2u != 0u) {
        return false;
    }
    for (i = 0; i < len; i++) {
        if (!((s[i] >= '0' && s[i] <= '9') || (s[i] >= 'a' && s[i] <= 'f'))) {
            return false;
        }
    }
    return true;
}

static int rbt_portal_file_msg_cb(const char *key, const char *val,
                                  size_t val_len, void *ctx_ptr) {
    rbt_portal_file_msg_t *msg = (rbt_portal_file_msg_t *)ctx_ptr;
    unsigned bit;
    int rc = 0;

    if (strcmp(key, "op") == 0) {
        bit = RBT_FILE_KEY_OP;
        if (val_len >= sizeof(msg->name)) {
            return -1;
        }
        memcpy(msg->name, val, val_len + 1u);
    } else if (strcmp(key, "offset") == 0) {
        bit = RBT_FILE_KEY_OFFSET;
        rc = rbt_portal_parse_decimal(val, val_len, &msg->offset);
    } else if (strcmp(key, "size") == 0) {
        bit = RBT_FILE_KEY_SIZE;
        rc = rbt_portal_parse_decimal(val, val_len, &msg->size);
    } else if (strcmp(key, "count") == 0) {
        bit = RBT_FILE_KEY_COUNT;
        rc = rbt_portal_parse_decimal(val, val_len, &msg->count);
        if (rc == 0 && (msg->count == 0u || msg->count > RBT_PORTAL_FILE_MAX_IO)) {
            rc = -1;
        }
    } else if (strcmp(key, "data") == 0) {
        bit = RBT_FILE_KEY_DATA;
        if (val_len == 0u || val_len > RBT_PORTAL_FILE_MAX_HEX ||
            !rbt_portal_is_hex(val, val_len)) {
            return -1;
        }
        memcpy(msg->data, val, val_len + 1u);
        msg->data_len = val_len;
    } else {
        return -1;
    }
    if (rc != 0 || (msg->seen & bit) != 0u) {
        return -1;
    }
    msg->seen |= bit;
    return 0;
}

/* Parse a post-start client message and require that phase permits it. */
static int rbt_portal_parse_file_msg(const uint8_t *payload, size_t len,
                                     rbt_portal_file_phase_t phase,
                                     rbt_portal_file_msg_t *msg) {
    size_t i;
    memset(msg, 0, sizeof(*msg));
    if (len > RBT_PORTAL_FILE_MAX_FRAME ||
        rbt_portal_parse_json_obj(payload, len, RBT_PORTAL_FILE_MAX_HEX, false,
                                  rbt_portal_file_msg_cb, msg) != 0) {
        return -1;
    }
    for (i = 0; i < sizeof(rbt_portal_file_ops) / sizeof(rbt_portal_file_ops[0]); i++) {
        if (strcmp(msg->name, rbt_portal_file_ops[i].name) != 0) {
            continue;
        }
        if (msg->seen != rbt_portal_file_ops[i].keys ||
            (rbt_portal_file_ops[i].phases & (unsigned)phase) == 0u) {
            return -1;
        }
        msg->op = rbt_portal_file_ops[i].op;
        /* The end of a write must also be a representable file offset. */
        if (msg->op == RBT_FILE_OP_WRITE &&
            msg->data_len / 2u > (uint64_t)INT64_MAX - msg->offset) {
            return -1;
        }
        return 0;
    }
    return -1;
}

/* Re-encode a validated message, so the host never sees raw client bytes. */
static int rbt_portal_encode_file_msg(const rbt_portal_file_msg_t *msg,
                                      char *out, size_t cap) {
    int n;
    switch (msg->op) {
    case RBT_FILE_OP_START:
        n = snprintf(out, cap, "{}");
        break;
    case RBT_FILE_OP_READ:
        n = snprintf(out, cap,
                     "{\"op\":\"read\",\"offset\":\"%" PRIu64 "\",\"count\":\"%" PRIu64 "\"}",
                     msg->offset, msg->count);
        break;
    case RBT_FILE_OP_WRITE:
        n = snprintf(out, cap,
                     "{\"op\":\"write\",\"offset\":\"%" PRIu64 "\",\"data\":\"%s\"}",
                     msg->offset, msg->data);
        break;
    case RBT_FILE_OP_TRUNCATE:
        n = snprintf(out, cap, "{\"op\":\"truncate\",\"size\":\"%" PRIu64 "\"}",
                     msg->size);
        break;
    default:
        n = snprintf(out, cap, "{\"op\":\"%s\"}", msg->name);
        break;
    }
    return (n < 0 || (size_t)n >= cap) ? -1 : n;
}

static bool rbt_portal_payload_is(const uint8_t *payload, size_t len,
                                  const char *expected) {
    return payload != NULL && len == strlen(expected) &&
           memcmp(payload, expected, len) == 0;
}

/* Match the exact form prefix + value + "\"}" and return the raw value. */
static bool rbt_portal_payload_value(const uint8_t *payload, size_t len,
                                     const char *prefix,
                                     const char **val, size_t *val_len) {
    size_t plen = strlen(prefix);
    if (!payload || len < plen + 2u || memcmp(payload, prefix, plen) != 0 ||
        memcmp(payload + len - 2u, "\"}", 2u) != 0) {
        return false;
    }
    *val = (const char *)payload + plen;
    *val_len = len - plen - 2u;
    return true;
}

/* Only {"error":"code"} with a short [a-z_] code may reach the client. */
static bool rbt_portal_file_err_valid(const uint8_t *payload, size_t len) {
    const char *code;
    size_t code_len;
    size_t i;
    if (!rbt_portal_payload_value(payload, len, "{\"error\":\"", &code, &code_len) ||
        code_len == 0u || code_len > RBT_PORTAL_MAX_ERR_CODE) {
        return false;
    }
    for (i = 0; i < code_len; i++) {
        if (!((code[i] >= 'a' && code[i] <= 'z') || code[i] == '_')) {
            return false;
        }
    }
    return true;
}

/*
 * Check a host reply against the request it answers and advance *phase.
 * Success payloads are byte-exact; an ERR reply is always terminal.
 */
static int rbt_portal_accept_file_reply(uint16_t req_type,
                                        const rbt_portal_file_msg_t *msg,
                                        uint16_t resp_type,
                                        const uint8_t *payload, size_t len,
                                        rbt_portal_file_phase_t *phase) {
    const char *data;
    size_t data_len;
    bool ok = false;

    if (len > RBT_PORTAL_FILE_MAX_FRAME) {
        return -1;
    }
    if (resp_type == RBT_CTL_RESP_ERR) {
        *phase = RBT_FILE_DONE;
        return rbt_portal_file_err_valid(payload, len) ? 0 : -1;
    }
    if (resp_type != RBT_CTL_RESP_OK) {
        return -1;
    }
    switch (msg->op) {
    case RBT_FILE_OP_START:
        ok = rbt_portal_payload_is(payload, len, "{\"state\":\"pending\"}");
        *phase = RBT_FILE_PENDING;
        break;
    case RBT_FILE_OP_POLL:
        if (rbt_portal_payload_is(payload, len, "{\"state\":\"pending\"}")) {
            ok = true;
        } else if (req_type == RBT_CTL_PORTAL_FILE_OPEN) {
            ok = rbt_portal_payload_is(payload, len, "{\"state\":\"document\"}");
            *phase = RBT_FILE_DOCUMENT;
        } else {
            ok = rbt_portal_payload_is(payload, len, "{\"state\":\"save\"}");
            *phase = RBT_FILE_SAVE;
        }
        break;
    case RBT_FILE_OP_READ:
        ok = rbt_portal_payload_value(payload, len, "{\"data\":\"", &data, &data_len) &&
             data_len <= 2u * msg->count && rbt_portal_is_hex(data, data_len);
        break;
    case RBT_FILE_OP_WRITE:
    case RBT_FILE_OP_TRUNCATE:
        ok = rbt_portal_payload_is(payload, len, "{\"state\":\"staged\"}");
        break;
    case RBT_FILE_OP_COMMIT:
        ok = rbt_portal_payload_is(payload, len, "{\"state\":\"committed\"}");
        *phase = RBT_FILE_DONE;
        break;
    case RBT_FILE_OP_CANCEL:
        ok = rbt_portal_payload_is(payload, len, "{\"state\":\"closed\"}");
        *phase = RBT_FILE_DONE;
        break;
    }
    return ok ? 0 : -1;
}

/* ---------- Single-message validators ---------- */

#include "rbt_paste.h" /* uses the static helpers above */

int rbt_portal_validate_request(uint16_t msg_type, const uint8_t *payload,
                                size_t len, const char **err_out) {
    switch (msg_type) {
    case RBT_CTL_PORTAL_FILE_OPEN:
    case RBT_CTL_PORTAL_FILE_SAVE: {
        /* Session start only: {} or local hints. */
        rbt_portal_file_ctx_t ctx = {false, false};
        if (len > RBT_PORTAL_FILE_MAX_FRAME ||
            rbt_portal_parse_json_obj(payload, len, RBT_PORTAL_MAX_TITLE_LEN,
                                      false, rbt_portal_file_req_cb, &ctx) != 0) {
            if (err_out) {
                *err_out = "invalid_file_chooser_request";
            }
            return -1;
        }
        return 0;
    }
    case RBT_CTL_PORTAL_OPEN_URI: {
        rbt_portal_uri_ctx_t ctx = {false};
        if (rbt_portal_parse_json_obj(payload, len, RBT_PORTAL_MAX_URI_LEN,
                                      false, rbt_portal_uri_req_cb, &ctx) != 0 ||
            !ctx.seen_uri) {
            if (err_out) {
                *err_out = "invalid_uri";
            }
            return -1;
        }
        return 0;
    }
    case RBT_CTL_PORTAL_CLIPBOARD_GET:
    case RBT_CTL_PORTAL_CLIPBOARD_SET:
        if (!rbt_paste_valid_request(msg_type, payload, len)) {
            if (err_out) {
                *err_out = msg_type == RBT_CTL_PORTAL_CLIPBOARD_GET
                               ? "invalid_clipboard_get_request"
                               : "invalid_clipboard_set_request";
            }
            return -1;
        }
        return 0;
    case RBT_CTL_AUDIO_PCM_SUBMIT: {
        rbt_audio_pcm_hdr_t ahdr;
        if (rbt_audio_decode_pcm_hdr(payload, len, &ahdr) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_audio_pcm_submit";
            }
            return -1;
        }
        return 0;
    }
    case RBT_CTL_AUDIO_PCM_DRAIN: {
        uint32_t stream_id = 0u;
        if (rbt_audio_decode_drain_req(payload, len, &stream_id) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_audio_drain_request";
            }
            return -1;
        }
        return 0;
    }
    default:
        if (err_out) {
            *err_out = "unsupported_portal_msg_type";
        }
        return -1;
    }
}

int rbt_portal_validate_response(uint16_t req_type, uint16_t resp_type,
                                 const uint8_t *payload, size_t len,
                                 const char **err_out) {
    if (rbt_portal_is_file_type(req_type)) {
        /* Reply to a session start only: pending, or a bounded error code. */
        rbt_portal_file_phase_t phase = RBT_FILE_PENDING;
        rbt_portal_file_msg_t start;
        memset(&start, 0, sizeof(start)); /* RBT_FILE_OP_START */
        if (rbt_portal_accept_file_reply(req_type, &start, resp_type, payload,
                                         len, &phase) != 0) {
            if (err_out) {
                *err_out = "invalid_host_reply";
            }
            return -1;
        }
        return 0;
    }
    if (resp_type == RBT_CTL_RESP_ERR) {
        return 0;
    }
    if (resp_type != RBT_CTL_RESP_OK) {
        if (err_out) {
            *err_out = "invalid_response_type";
        }
        return -1;
    }
    switch (req_type) {
    /* Clipboard replies are checked in rbt_paste_forward, never accepted here. */
    case RBT_CTL_AUDIO_PCM_SUBMIT:
    case RBT_CTL_AUDIO_PCM_DRAIN: {
        rbt_audio_status_resp_t st;
        if (rbt_audio_decode_status_resp(payload, len, &st) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_audio_response";
            }
            return -1;
        }
        return 0;
    }
    case RBT_CTL_PORTAL_OPEN_URI:
        return 0;
    default:
        if (err_out) {
            *err_out = "unsupported_portal_msg_type";
        }
        return -1;
    }
}

/* ---------- Bridge request/response forwarding ---------- */

/*
 * Run one FileChooser session whose start request was already validated.
 * Strictly one request and one reply at a time over the same two sockets, until
 * a terminal reply, an error, or client EOF/idle timeout. The caller closes both
 * sockets on return, which makes the host abort anything uncommitted.
 */
static int rbt_portal_serve_file_session(int client_fd, int host_fd,
                                         uint16_t req_type) {
    rbt_portal_file_phase_t phase = RBT_FILE_PENDING;
    rbt_portal_file_msg_t msg;
    char out[RBT_PORTAL_FILE_MAX_FRAME + 1u];

    memset(&msg, 0, sizeof(msg)); /* RBT_FILE_OP_START; local hints are dropped */
    if (rbt_portal_set_timeouts(client_fd) != 0 ||
        rbt_portal_set_timeouts(host_fd) != 0) {
        (void)rbt_portal_send_err(client_fd, "session_setup_failed");
        return -1;
    }

    for (;;) {
        uint16_t type = 0u;
        uint8_t *payload = NULL;
        uint32_t len = 0u;
        int rc;
        int n = rbt_portal_encode_file_msg(&msg, out, sizeof(out));

        if (n < 0) {
            (void)rbt_portal_send_err(client_fd, "invalid_file_request");
            return 0;
        }
        if (rbt_portal_send_frame(host_fd, req_type, out, (uint32_t)n) != 0) {
            (void)rbt_portal_send_err(client_fd, "host_unavailable");
            return -1;
        }
        rc = rbt_portal_recv_frame_capped(host_fd, RBT_PORTAL_FILE_MAX_FRAME,
                                          &type, &payload, &len);
        if (rc == RBT_PORTAL_RECV_IO) {
            (void)rbt_portal_send_err(client_fd, "host_unavailable");
            return -1;
        }
        if (rc != 0 || rbt_portal_accept_file_reply(req_type, &msg, type, payload,
                                                    len, &phase) != 0) {
            (void)rbt_portal_send_err(client_fd, "invalid_host_reply");
            free(payload);
            return 0;
        }
        rc = rbt_portal_send_frame(client_fd, type, payload, len);
        free(payload);
        payload = NULL;
        if (rc != 0) {
            return -1;
        }
        if (phase == RBT_FILE_DONE) {
            return 0;
        }

        rc = rbt_portal_recv_frame_capped(client_fd, RBT_PORTAL_FILE_MAX_FRAME,
                                          &type, &payload, &len);
        if (rc == RBT_PORTAL_RECV_IO) {
            return 0; /* disconnect or idle timeout: cancelled */
        }
        if (rc != 0 || type != req_type ||
            rbt_portal_parse_file_msg(payload, len, phase, &msg) != 0) {
            (void)rbt_portal_send_err(client_fd, "invalid_file_request");
            free(payload);
            return 0;
        }
        free(payload);
    }
}

/* Serve one transaction, or one whole session for FileChooser requests. */
int rbt_portal_serve_one_fd(int client_fd, int host_fd) {
    uint16_t req_type = 0u;
    uint8_t *req_payload = NULL;
    uint32_t req_len = 0u;
    uint16_t resp_type = 0u;
    uint8_t *resp_payload = NULL;
    uint32_t resp_len = 0u;
    const char *err = NULL;
    int rc = 0;

    rc = rbt_portal_recv_frame(client_fd, &req_type, &req_payload, &req_len);
    if (rc == RBT_PORTAL_RECV_MALFORMED && rbt_portal_is_file_type(req_type)) {
        (void)rbt_portal_send_err(client_fd, "invalid_file_chooser_request");
        return 0;
    }
    if (rc != 0) {
        return -1;
    }

    if (req_type == RBT_CTL_PORTAL_CLIPBOARD_GET ||
        req_type == RBT_CTL_PORTAL_CLIPBOARD_SET) {
        rc = rbt_paste_forward(client_fd, host_fd, req_type, req_payload, req_len);
        free(req_payload);
        return rc;
    }

    if (rbt_portal_validate_request(req_type, req_payload, req_len, &err) != 0) {
        (void)rbt_portal_send_err(client_fd, err);
        free(req_payload);
        return 0; /* handled cleanly by rejecting */
    }

    if (rbt_portal_is_file_type(req_type)) {
        free(req_payload);
        return rbt_portal_serve_file_session(client_fd, host_fd, req_type);
    }

    if (rbt_portal_send_frame(host_fd, req_type, req_payload, req_len) != 0) {
        free(req_payload);
        return -1;
    }
    free(req_payload);
    req_payload = NULL;

    if (rbt_portal_recv_frame(host_fd, &resp_type, &resp_payload, &resp_len) != 0) {
        return -1;
    }

    if (rbt_portal_validate_response(req_type, resp_type, resp_payload,
                                     resp_len, &err) != 0) {
        (void)rbt_portal_send_err(client_fd, err);
        free(resp_payload);
        return 0;
    }

    rc = rbt_portal_send_frame(client_fd, resp_type, resp_payload, resp_len);
    free(resp_payload);
    return rc;
}

/* ---------- Bounded local clipboard & PCM audio forwarding state ---------- */

typedef struct rbt_portal_clip_state {
    bool   has_value;
    char   mime[RBT_PORTAL_MAX_MIME_LEN + 1u];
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

int rbt_portal_clip_init(rbt_portal_clip_state_t *st) {
    if (!st) {
        return -1;
    }
    memset(st, 0, sizeof(*st));
    st->data = (char *)malloc(RBT_CLIPBOARD_MAX_BYTES + 1u);
    if (!st->data) {
        return -1;
    }
    memcpy(st->mime, "text/plain", 11u);
    st->data[0] = '\0';
    return 0;
}

void rbt_portal_clip_destroy(rbt_portal_clip_state_t *st) {
    if (!st) {
        return;
    }
    free(st->data);
    st->data = NULL;
    st->data_len = 0u;
    st->has_value = false;
}

static int rbt_portal_json_escape_append(char *out, size_t cap, size_t *pos,
                                         const char *src, size_t src_len) {
    size_t i;
    for (i = 0; i < src_len; i++) {
        unsigned char ch = (unsigned char)src[i];
        const char *rep = NULL;
        size_t rlen = 0u;
        switch (ch) {
        case '"':  rep = "\\\""; rlen = 2u; break;
        case '\\': rep = "\\\\"; rlen = 2u; break;
        case '\n': rep = "\\n";  rlen = 2u; break;
        case '\r': rep = "\\r";  rlen = 2u; break;
        case '\t': rep = "\\t";  rlen = 2u; break;
        default: break;
        }
        if (rep) {
            if (*pos + rlen >= cap) {
                return -1;
            }
            memcpy(out + *pos, rep, rlen);
            *pos += rlen;
        } else {
            if (*pos + 1u >= cap) {
                return -1;
            }
            out[(*pos)++] = (char)ch;
        }
    }
    out[*pos] = '\0';
    return 0;
}

int rbt_portal_clip_set_from_json(rbt_portal_clip_state_t *st,
                                  const uint8_t *payload, size_t len) {
    char mime_buf[RBT_PORTAL_MAX_MIME_LEN + 1u];
    size_t data_len = 0u;
    rbt_portal_clip_ctx_t ctx;
    char *tmp;

    if (!st || !st->data || !payload) {
        return -1;
    }
    tmp = (char *)malloc(RBT_CLIPBOARD_MAX_BYTES + 1u);
    if (!tmp) {
        return -1;
    }
    memcpy(mime_buf, "text/plain", 11u);
    tmp[0] = '\0';
    memset(&ctx, 0, sizeof(ctx));
    ctx.mime_out = mime_buf;
    ctx.mime_cap = sizeof(mime_buf);
    ctx.data_out = tmp;
    ctx.data_cap = RBT_CLIPBOARD_MAX_BYTES + 1u;
    ctx.data_len_out = &data_len;

    if (rbt_portal_parse_json_obj(payload, len, RBT_CLIPBOARD_MAX_BYTES,
                                  true, rbt_portal_clip_cb, &ctx) != 0 ||
        !ctx.seen_data) {
        free(tmp);
        return -1;
    }
    memcpy(st->mime, mime_buf, strlen(mime_buf) + 1u);
    memcpy(st->data, tmp, data_len + 1u);
    st->data_len = data_len;
    st->has_value = true;
    free(tmp);
    return 0;
}

int rbt_portal_clip_get_json(const rbt_portal_clip_state_t *st,
                             char *out, size_t cap) {
    size_t pos = 0u;
    int n;
    if (!st || !st->data || !out || cap < 32u) {
        return -1;
    }
    n = snprintf(out, cap, "{\"mime\":\"");
    if (n < 0 || (size_t)n >= cap) {
        return -1;
    }
    pos = (size_t)n;
    if (rbt_portal_json_escape_append(out, cap, &pos, st->mime, strlen(st->mime)) != 0) {
        return -1;
    }
    n = snprintf(out + pos, cap - pos, "\",\"data\":\"");
    if (n < 0 || pos + (size_t)n >= cap) {
        return -1;
    }
    pos += (size_t)n;
    if (rbt_portal_json_escape_append(out, cap, &pos, st->data, st->data_len) != 0) {
        return -1;
    }
    if (pos + 2u >= cap) {
        return -1;
    }
    out[pos++] = '"';
    out[pos++] = '}';
    out[pos] = '\0';
    return (int)pos;
}

void rbt_portal_audio_init(rbt_portal_audio_state_t *st,
                           rbt_portal_audio_sink_cb sink_cb,
                           void *sink_ctx) {
    if (!st) {
        return;
    }
    memset(st, 0, sizeof(*st));
    st->sink_cb = sink_cb;
    st->sink_ctx = sink_ctx;
}

int rbt_portal_audio_handle_frame(rbt_portal_audio_state_t *st,
                                  uint16_t msg_type,
                                  const uint8_t *payload, size_t len,
                                  uint8_t out[RBT_AUDIO_STATUS_RESP_SIZE],
                                  const char **err_out) {
    rbt_audio_status_resp_t resp;
    if (!st || !out) {
        if (err_out) {
            *err_out = "invalid_audio_state";
        }
        return -1;
    }
    if (msg_type == RBT_CTL_AUDIO_PCM_SUBMIT) {
        rbt_audio_pcm_hdr_t hdr;
        if (rbt_audio_decode_pcm_hdr(payload, len, &hdr) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_audio_pcm_submit";
            }
            return -1;
        }
        if (st->sink_cb) {
            if (st->sink_cb(&hdr, payload + RBT_AUDIO_HDR_SIZE, st->sink_ctx) != 0) {
                if (err_out) {
                    *err_out = "audio_sink_error";
                }
                return -1;
            }
        }
        st->last_stream_id = hdr.stream_id;
        st->last_sample_rate = hdr.sample_rate;
        st->last_channels = hdr.channels;
        st->last_format = hdr.format;
        st->total_frames += hdr.frame_count;
        st->total_bytes += hdr.pcm_bytes;
        resp.stream_id = hdr.stream_id;
        resp.total_frames = st->total_frames;
        resp.total_bytes = st->total_bytes;
        return (rbt_audio_encode_status_resp(out, &resp) == RBT_PROTO_OK) ? 0 : -1;
    }
    if (msg_type == RBT_CTL_AUDIO_PCM_DRAIN) {
        uint32_t stream_id = 0u;
        if (rbt_audio_decode_drain_req(payload, len, &stream_id) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_audio_drain_request";
            }
            return -1;
        }
        resp.stream_id = stream_id;
        resp.total_frames = st->total_frames;
        resp.total_bytes = st->total_bytes;
        return (rbt_audio_encode_status_resp(out, &resp) == RBT_PROTO_OK) ? 0 : -1;
    }
    if (err_out) {
        *err_out = "unsupported_audio_msg_type";
    }
    return -1;
}

/* Serve clipboard get/set and PCM audio submit/drain directly on client_fd. */
int rbt_portal_serve_one_local(int client_fd,
                               rbt_portal_clip_state_t *clip,
                               rbt_portal_audio_state_t *audio) {
    uint16_t req_type = 0u;
    uint8_t *req_payload = NULL;
    uint32_t req_len = 0u;
    const char *err = NULL;
    int rc = 0;

    if (rbt_portal_recv_frame(client_fd, &req_type, &req_payload, &req_len) != 0) {
        return -1;
    }

    switch (req_type) {
    case RBT_CTL_PORTAL_CLIPBOARD_SET:
        if (!clip || rbt_portal_clip_set_from_json(clip, req_payload, req_len) != 0) {
            rc = rbt_portal_send_err(client_fd, "invalid_clipboard_set_request");
        } else {
            const char *ok = "{\"ok\":true}";
            rc = rbt_portal_send_frame(client_fd, RBT_CTL_RESP_OK, ok, (uint32_t)strlen(ok));
        }
        break;
    case RBT_CTL_PORTAL_CLIPBOARD_GET:
        /* Only the guest-private clipboard also accepts an empty GET payload. */
        if (!clip || (req_len != 0u &&
                      rbt_portal_validate_request(req_type, req_payload, req_len,
                                                  &err) != 0)) {
            rc = rbt_portal_send_err(client_fd, err ? err : "invalid_clipboard_get_request");
        } else {
            char *buf = (char *)malloc(RBT_CTL_MAX_PAYLOAD);
            int n;
            if (!buf) {
                free(req_payload);
                return -1;
            }
            n = rbt_portal_clip_get_json(clip, buf, RBT_CTL_MAX_PAYLOAD);
            if (n < 0) {
                rc = rbt_portal_send_err(client_fd, "clipboard_encode_failed");
            } else {
                rc = rbt_portal_send_frame(client_fd, RBT_CTL_RESP_OK, buf, (uint32_t)n);
            }
            free(buf);
        }
        break;
    case RBT_CTL_AUDIO_PCM_SUBMIT:
    case RBT_CTL_AUDIO_PCM_DRAIN: {
        uint8_t status_raw[RBT_AUDIO_STATUS_RESP_SIZE];
        if (!audio ||
            rbt_portal_audio_handle_frame(audio, req_type, req_payload, req_len,
                                          status_raw, &err) != 0) {
            rc = rbt_portal_send_err(client_fd, err ? err : "invalid_audio_request");
        } else {
            rc = rbt_portal_send_frame(client_fd, RBT_CTL_RESP_OK,
                                       status_raw, sizeof(status_raw));
        }
        break;
    }
    default:
        rc = rbt_portal_send_err(client_fd, "unsupported_local_msg_type");
        break;
    }

    free(req_payload);
    return rc;
}

/* ---------- Socket helpers ---------- */

#ifndef RBT_NO_MAIN
static int rbt_portal_connect_unix(const char *path) {
    struct sockaddr_un sun;
    int fd;
    if (!path || strlen(path) >= sizeof(sun.sun_path)) {
        return -1;
    }
    fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }
    memset(&sun, 0, sizeof(sun));
    sun.sun_family = AF_UNIX;
    memcpy(sun.sun_path, path, strlen(path) + 1u);
    if (connect(fd, (struct sockaddr *)&sun, sizeof(sun)) != 0) {
        close(fd);
        return -1;
    }
    return fd;
}

static int rbt_portal_connect_vsock(uint32_t cid, uint32_t port) {
    struct sockaddr_vm svm;
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }
    memset(&svm, 0, sizeof(svm));
    svm.svm_family = AF_VSOCK;
    svm.svm_cid = cid;
    svm.svm_port = port;
    if (connect(fd, (struct sockaddr *)&svm, sizeof(svm)) != 0) {
        close(fd);
        return -1;
    }
    return fd;
}

static int rbt_portal_listen_unix(const char *path) {
    struct sockaddr_un sun;
    int fd;
    if (!path || strlen(path) >= sizeof(sun.sun_path)) {
        return -1;
    }
    (void)unlink(path);
    fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }
    memset(&sun, 0, sizeof(sun));
    sun.sun_family = AF_UNIX;
    memcpy(sun.sun_path, path, strlen(path) + 1u);
    if (bind(fd, (struct sockaddr *)&sun, sizeof(sun)) != 0) {
        close(fd);
        return -1;
    }
    if (chmod(path, 0600) != 0) {
        close(fd);
        (void)unlink(path);
        return -1;
    }
    if (listen(fd, 8) != 0) {
        close(fd);
        (void)unlink(path);
        return -1;
    }
    return fd;
}

static int rbt_portal_parse_u32(const char *s, uint32_t *out) {
    char *end = NULL;
    unsigned long v;
    if (!s || *s == '\0' || *s == '-') {
        return -1;
    }
    errno = 0;
    v = strtoul(s, &end, 10);
    if (errno != 0 || !end || *end != '\0' || v > UINT32_MAX) {
        return -1;
    }
    *out = (uint32_t)v;
    return 0;
}

int main(int argc, char **argv) {
    const char *listen_path = "/tmp/rbt-portal.sock";
    const char *host_unix = NULL;
    uint32_t vsock_cid = RBT_VSOCK_CID_HOST;
    uint32_t vsock_port = RBT_PORTAL_VSOCK_PORT;
    bool once = false;
    int listen_fd;
    int i;

    for (i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--listen") == 0 && i + 1 < argc) {
            listen_path = argv[++i];
        } else if (strcmp(argv[i], "--host-unix") == 0 && i + 1 < argc) {
            host_unix = argv[++i];
        } else if (strcmp(argv[i], "--vsock-cid") == 0 && i + 1 < argc) {
            if (rbt_portal_parse_u32(argv[++i], &vsock_cid) != 0) {
                fprintf(stderr, "rbt_portal_shim: invalid --vsock-cid\n");
                return 2;
            }
        } else if (strcmp(argv[i], "--vsock-port") == 0 && i + 1 < argc) {
            if (rbt_portal_parse_u32(argv[++i], &vsock_port) != 0) {
                fprintf(stderr, "rbt_portal_shim: invalid --vsock-port\n");
                return 2;
            }
        } else if (strcmp(argv[i], "--once") == 0) {
            once = true;
        } else {
            fprintf(stderr,
                    "usage: %s [--listen PATH] [--host-unix PATH | "
                    "--vsock-cid N --vsock-port N] [--once]\n",
                    argv[0]);
            return 2;
        }
    }

    listen_fd = rbt_portal_listen_unix(listen_path);
    if (listen_fd < 0) {
        fprintf(stderr, "rbt_portal_shim: listen(%s) failed: %s\n",
                listen_path, strerror(errno));
        return 1;
    }

    for (;;) {
        int client_fd = accept4(listen_fd, NULL, NULL, SOCK_CLOEXEC);
        int host_fd;
        int rc;

        if (client_fd < 0) {
            if (errno == EINTR) {
                continue;
            }
            close(listen_fd);
            (void)unlink(listen_path);
            return 1;
        }

        /* Connections are served serially: never wait forever on an idle one. */
        if (rbt_portal_set_timeouts(client_fd) != 0) {
            close(client_fd);
            if (once) {
                close(listen_fd);
                (void)unlink(listen_path);
                return 1;
            }
            continue;
        }

        host_fd = host_unix ? rbt_portal_connect_unix(host_unix)
                            : rbt_portal_connect_vsock(vsock_cid, vsock_port);
        if (host_fd < 0) {
            (void)rbt_portal_send_err(client_fd, "host_connect_failed");
            close(client_fd);
            if (once) {
                close(listen_fd);
                (void)unlink(listen_path);
                return 1;
            }
            continue;
        }

        rc = rbt_portal_serve_one_fd(client_fd, host_fd);
        close(host_fd);
        close(client_fd);
        if (once) {
            close(listen_fd);
            (void)unlink(listen_path);
            return rc == 0 ? 0 : 1;
        }
    }
}
#endif /* RBT_NO_MAIN */
