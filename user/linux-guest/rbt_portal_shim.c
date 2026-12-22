/*
 * rbt_portal_shim.c — Minimal xdg-desktop-portal bridge over AF_VSOCK
 * (with --host-unix fallback) using RCT1 length-prefixed JSON frames.
 *
 * Supported operations:
 *   - FileChooser (open / save -> returns granted virtio-fs relative path)
 *   - OpenURI (http:// / https:// only, rejects shell/control chars)
 *   - Clipboard (get / set, bounded <= 256 KiB)
 */

#define _GNU_SOURCE

#include "rbt_vsock_proto.h"

#include <errno.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>
#include <linux/vm_sockets.h>

#define RBT_PORTAL_MAX_PATH_LEN   4096u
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

static int rbt_portal_recv_frame(int fd, uint16_t *msg_type_out,
                                 uint8_t **payload_out, uint32_t *len_out) {
    uint8_t hdr_bytes[RBT_CTL_HEADER_SIZE];
    rbt_ctl_header_t hdr;
    uint8_t *buf = NULL;

    if (rbt_portal_read_exact(fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return -1;
    }
    if (rbt_ctl_decode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return -1;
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
    *msg_type_out = hdr.msg_type;
    *payload_out = buf;
    *len_out = hdr.payload_len;
    return 0;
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

int rbt_portal_validate_rel_path(const char *path) {
    size_t len;
    size_t seg_start = 0u;
    size_t i;

    if (!path) {
        return -1;
    }
    len = strlen(path);
    if (len == 0u || len > RBT_PORTAL_MAX_PATH_LEN) {
        return -1;
    }
    if (path[0] == '/') {
        return -1; /* must be relative to virtio-fs share root */
    }
    if (rbt_portal_has_ctl_chars(path, len, false)) {
        return -1;
    }
    for (i = 0; i <= len; i++) {
        char ch = path[i];
        if (ch == '\\') {
            return -1;
        }
        if (ch == '/' || ch == '\0') {
            size_t seg_len = i - seg_start;
            if (seg_len == 0u) {
                return -1; /* reject empty segment ("//" or trailing "/") */
            }
            if (seg_len == 2u && path[seg_start] == '.' && path[seg_start + 1u] == '.') {
                return -1; /* reject ".." traversal segment */
            }
            seg_start = i + 1u;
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
    const char *end = p + len;
    char key[64];
    char *val;
    bool first = true;

    if (!payload || len == 0u || len > RBT_CTL_MAX_PAYLOAD) {
        return -1;
    }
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
} rbt_portal_clip_ctx_t;

static int rbt_portal_clip_cb(const char *key, const char *val,
                              size_t val_len, void *ctx_ptr) {
    rbt_portal_clip_ctx_t *ctx = (rbt_portal_clip_ctx_t *)ctx_ptr;
    if (strcmp(key, "mime") == 0) {
        if (ctx->seen_mime || val_len == 0u || val_len > RBT_PORTAL_MAX_MIME_LEN ||
            rbt_portal_has_ctl_chars(val, val_len, false)) {
            return -1;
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
        ctx->seen_data = true;
        return 0;
    }
    return -1;
}

typedef struct rbt_portal_path_resp_ctx {
    bool seen_path;
} rbt_portal_path_resp_ctx_t;

static int rbt_portal_path_resp_cb(const char *key, const char *val,
                                   size_t val_len, void *ctx_ptr) {
    rbt_portal_path_resp_ctx_t *ctx = (rbt_portal_path_resp_ctx_t *)ctx_ptr;
    (void)val_len;
    if (strcmp(key, "path") == 0) {
        if (ctx->seen_path || rbt_portal_validate_rel_path(val) != 0) {
            return -1;
        }
        ctx->seen_path = true;
        return 0;
    }
    return -1;
}

int rbt_portal_validate_request(uint16_t msg_type, const uint8_t *payload,
                                size_t len, const char **err_out) {
    switch (msg_type) {
    case RBT_CTL_PORTAL_FILE_OPEN:
    case RBT_CTL_PORTAL_FILE_SAVE: {
        rbt_portal_file_ctx_t ctx = {false, false};
        if (rbt_portal_parse_json_obj(payload, len, RBT_PORTAL_MAX_TITLE_LEN,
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
    case RBT_CTL_PORTAL_CLIPBOARD_GET: {
        if (len == 0u) {
            return 0;
        }
        if (len == 2u && payload && payload[0] == '{' && payload[1] == '}') {
            return 0;
        }
        if (err_out) {
            *err_out = "invalid_clipboard_get_request";
        }
        return -1;
    }
    case RBT_CTL_PORTAL_CLIPBOARD_SET: {
        rbt_portal_clip_ctx_t ctx = {false, false};
        if (rbt_portal_parse_json_obj(payload, len, RBT_CLIPBOARD_MAX_BYTES,
                                      true, rbt_portal_clip_cb, &ctx) != 0 ||
            !ctx.seen_data) {
            if (err_out) {
                *err_out = "invalid_clipboard_set_request";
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
    case RBT_CTL_PORTAL_FILE_OPEN:
    case RBT_CTL_PORTAL_FILE_SAVE: {
        rbt_portal_path_resp_ctx_t ctx = {false};
        if (rbt_portal_parse_json_obj(payload, len, RBT_PORTAL_MAX_PATH_LEN,
                                      false, rbt_portal_path_resp_cb, &ctx) != 0 ||
            !ctx.seen_path) {
            if (err_out) {
                *err_out = "invalid_granted_path";
            }
            return -1;
        }
        return 0;
    }
    case RBT_CTL_PORTAL_CLIPBOARD_GET: {
        rbt_portal_clip_ctx_t ctx = {false, false};
        if (rbt_portal_parse_json_obj(payload, len, RBT_CLIPBOARD_MAX_BYTES,
                                      true, rbt_portal_clip_cb, &ctx) != 0 ||
            !ctx.seen_data) {
            if (err_out) {
                *err_out = "invalid_clipboard_response";
            }
            return -1;
        }
        return 0;
    }
    case RBT_CTL_PORTAL_OPEN_URI:
    case RBT_CTL_PORTAL_CLIPBOARD_SET:
        return 0;
    default:
        if (err_out) {
            *err_out = "unsupported_portal_msg_type";
        }
        return -1;
    }
}

/* ---------- Bridge request/response forwarding ---------- */

int rbt_portal_serve_one_fd(int client_fd, int host_fd) {
    uint16_t req_type = 0u;
    uint8_t *req_payload = NULL;
    uint32_t req_len = 0u;
    uint16_t resp_type = 0u;
    uint8_t *resp_payload = NULL;
    uint32_t resp_len = 0u;
    const char *err = NULL;
    int rc = 0;

    if (rbt_portal_recv_frame(client_fd, &req_type, &req_payload, &req_len) != 0) {
        return -1;
    }

    if (rbt_portal_validate_request(req_type, req_payload, req_len, &err) != 0) {
        (void)rbt_portal_send_err(client_fd, err);
        free(req_payload);
        return 0; /* handled cleanly by rejecting */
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
