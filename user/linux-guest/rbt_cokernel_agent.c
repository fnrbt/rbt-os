/*
 * rbt_cokernel_agent.c — Tightly scoped co-kernel daemon for the rbt-os
 * Linux guest. Strictly allowlisted to Podman + Flatpak operations only.
 *
 * Security invariants:
 *   - ZERO system(), popen(), or shell invocations.
 *   - Strict fork() + execvp() with explicit, validated argv arrays.
 *   - argv[0] is strictly restricted to "podman" or "flatpak".
 *   - Rejects leading '-', "..", '/', shell metacharacters, control chars,
 *     and DEL / non-ASCII bytes (>= 0x7F).
 *   - Supports --dry-run for deterministic argv verification.
 */

#define _GNU_SOURCE

#include "rbt_vsock_proto.h"

#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>
#include <linux/vm_sockets.h>

#define RBT_CK_MAX_ARGV       8u
#define RBT_CK_MAX_OUT_BYTES  (256u * 1024u)
#define RBT_CK_MAX_ERR_BYTES  8192u
#define RBT_CK_MAX_FIELD_LEN  256u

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

typedef struct rbt_ck_req {
    bool seen_verb;
    bool seen_arg;
    bool seen_tail;
    char verb[64];
    char arg[RBT_CK_MAX_FIELD_LEN + 1u];
    char tail[16];
} rbt_ck_req_t;

typedef struct rbt_ck_async_install {
    bool active;
    bool done;
    pid_t pid;
    int pty_fd;
    int percent;
    int exit_code;
    char app_id[RBT_CK_MAX_FIELD_LEN + 1u];
    char detail[128];
} rbt_ck_async_install_t;

static rbt_ck_async_install_t g_install = {
    false, false, -1, -1, 0, 0, {0}, {0}
};

/* ---------- Low-level I/O helpers ---------- */

static int rbt_ck_write_all(int fd, const void *buf, size_t len) {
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

static int rbt_ck_read_exact(int fd, void *buf, size_t len) {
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

static int rbt_ck_send_frame(int fd, uint16_t msg_type,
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
    if (rbt_ck_write_all(fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return -1;
    }
    if (payload_len > 0u && payload != NULL) {
        if (rbt_ck_write_all(fd, payload, payload_len) != 0) {
            return -1;
        }
    }
    return 0;
}

static int rbt_ck_recv_frame(int fd, uint16_t *msg_type_out,
                             uint8_t **payload_out, uint32_t *len_out) {
    uint8_t hdr_bytes[RBT_CTL_HEADER_SIZE];
    rbt_ctl_header_t hdr;
    uint8_t *buf = NULL;

    if (rbt_ck_read_exact(fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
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
        if (rbt_ck_read_exact(fd, buf, hdr.payload_len) != 0) {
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

/* ---------- Strict character & argument validators ---------- */

static bool rbt_ck_is_alnum(unsigned char c) {
    return (c >= 'A' && c <= 'Z') ||
           (c >= 'a' && c <= 'z') ||
           (c >= '0' && c <= '9');
}

static bool rbt_ck_is_alpha_or_us(unsigned char c) {
    return (c >= 'A' && c <= 'Z') ||
           (c >= 'a' && c <= 'z') ||
           c == '_';
}

/* Container name: ^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$ and no ".." */
int rbt_ck_valid_container_name(const char *s) {
    size_t len;
    size_t i;
    unsigned char c0;

    if (!s) {
        return 0;
    }
    len = strlen(s);
    if (len < 1u || len > 64u) {
        return 0;
    }
    c0 = (unsigned char)s[0];
    if (!rbt_ck_is_alnum(c0) && c0 != '_') {
        return 0;
    }
    for (i = 0; i < len; i++) {
        unsigned char ch = (unsigned char)s[i];
        if (!rbt_ck_is_alnum(ch) && ch != '_' && ch != '.' && ch != '-') {
            return 0;
        }
        if (i > 0u && ch == '.' && s[i - 1u] == '.') {
            return 0;
        }
    }
    return 1;
}

/* Flatpak reverse-DNS app ID: >= 3 segments, each [A-Za-z_][A-Za-z0-9_-]* */
int rbt_ck_valid_flatpak_app_id(const char *s) {
    size_t len;
    size_t i;
    size_t seg_count = 0u;
    size_t seg_len = 0u;

    if (!s) {
        return 0;
    }
    len = strlen(s);
    if (len < 5u || len > 255u) {
        return 0;
    }
    if (s[0] == '-' || s[0] == '.' || s[len - 1u] == '.') {
        return 0;
    }
    for (i = 0; i <= len; i++) {
        unsigned char ch = (unsigned char)s[i];
        if (ch == '.' || ch == '\0') {
            if (seg_len == 0u) {
                return 0; /* empty segment or ".." */
            }
            seg_count++;
            seg_len = 0u;
        } else {
            if (seg_len == 0u) {
                if (!rbt_ck_is_alpha_or_us(ch)) {
                    return 0;
                }
            } else {
                if (!rbt_ck_is_alnum(ch) && ch != '_' && ch != '-') {
                    return 0;
                }
            }
            seg_len++;
        }
    }
    return (seg_count >= 3u) ? 1 : 0;
}

/* Flatpak search query: 1..64 chars, [A-Za-z0-9._ -], starts with alnum, no ".." or trailing space */
int rbt_ck_valid_search_query(const char *s) {
    size_t len;
    size_t i;

    if (!s) {
        return 0;
    }
    len = strlen(s);
    if (len < 1u || len > 64u) {
        return 0;
    }
    if (!rbt_ck_is_alnum((unsigned char)s[0])) {
        return 0;
    }
    if (s[len - 1u] == ' ') {
        return 0;
    }
    for (i = 0; i < len; i++) {
        unsigned char ch = (unsigned char)s[i];
        if (!rbt_ck_is_alnum(ch) && ch != '_' && ch != '.' && ch != '-' && ch != ' ') {
            return 0;
        }
        if (i > 0u && ch == '.' && s[i - 1u] == '.') {
            return 0;
        }
    }
    return 1;
}

/* Nix closure hash: ^[0-9a-zA-Z._-]{1,128}$, rejecting leading '-' or '.' and ".." */
int rbt_ck_valid_nix_hash(const char *s) {
    size_t len;
    size_t i;

    if (!s) {
        return 0;
    }
    len = strlen(s);
    if (len < 1u || len > 128u) {
        return 0;
    }
    if (s[0] == '-' || s[0] == '.') {
        return 0;
    }
    for (i = 0; i < len; i++) {
        unsigned char ch = (unsigned char)s[i];
        if (!rbt_ck_is_alnum(ch) && ch != '.' && ch != '_' && ch != '-') {
            return 0;
        }
        if (i > 0u && ch == '.' && s[i - 1u] == '.') {
            return 0;
        }
    }
    return 1;
}

/* Tail count: ^[0-9]{1,5}$ in range 1..10000 */
int rbt_ck_valid_tail_count(const char *s) {
    size_t len;
    size_t i;
    unsigned long val = 0ul;

    if (!s) {
        return 0;
    }
    len = strlen(s);
    if (len < 1u || len > 5u) {
        return 0;
    }
    for (i = 0; i < len; i++) {
        unsigned char ch = (unsigned char)s[i];
        if (ch < '0' || ch > '9') {
            return 0;
        }
        val = val * 10ul + (unsigned long)(ch - '0');
    }
    return (val >= 1ul && val <= 10000ul) ? 1 : 0;
}

/* ---------- Strict minimal JSON parser (allowlisted keys only) ---------- */

static void rbt_ck_skip_ws(const char **p, const char *end) {
    while (*p < end) {
        char ch = **p;
        if (ch == ' ' || ch == '\t' || ch == '\r' || ch == '\n') {
            (*p)++;
        } else {
            break;
        }
    }
}

static int rbt_ck_parse_json_str(const char **p, const char *end,
                                 char *out, size_t out_cap) {
    size_t len = 0u;
    if (*p >= end || **p != '"') {
        return -1;
    }
    (*p)++;
    while (*p < end) {
        unsigned char ch = (unsigned char)**p;
        (*p)++;
        if (ch == '"') {
            if (len >= out_cap) {
                return -1;
            }
            out[len] = '\0';
            return 0;
        }
        /* Reject control chars, DEL, non-ASCII, and raw escapes in control verb/args. */
        if (ch < 0x20u || ch >= 0x7Fu || ch == '\\') {
            return -1;
        }
        if (len + 1u >= out_cap) {
            return -1;
        }
        out[len++] = (char)ch;
    }
    return -1;
}

static int rbt_ck_parse_request(const uint8_t *payload, size_t len,
                                rbt_ck_req_t *req) {
    const char *p = (const char *)payload;
    const char *end = p + len;
    char key[32];
    char val[RBT_CK_MAX_FIELD_LEN + 1u];
    bool first = true;

    if (!payload || !req || len == 0u || len > 4096u) {
        return -1;
    }
    memset(req, 0, sizeof(*req));

    rbt_ck_skip_ws(&p, end);
    if (p >= end || *p != '{') {
        return -1;
    }
    p++;
    rbt_ck_skip_ws(&p, end);
    if (p >= end || *p == '}') {
        return -1; /* "verb" is required */
    }

    while (p < end) {
        if (!first) {
            if (*p != ',') {
                return -1;
            }
            p++;
            rbt_ck_skip_ws(&p, end);
        }
        first = false;

        if (rbt_ck_parse_json_str(&p, end, key, sizeof(key)) != 0) {
            return -1;
        }
        rbt_ck_skip_ws(&p, end);
        if (p >= end || *p != ':') {
            return -1;
        }
        p++;
        rbt_ck_skip_ws(&p, end);
        if (rbt_ck_parse_json_str(&p, end, val, sizeof(val)) != 0) {
            return -1;
        }

        if (strcmp(key, "verb") == 0) {
            if (req->seen_verb || strlen(val) >= sizeof(req->verb)) {
                return -1;
            }
            memcpy(req->verb, val, strlen(val) + 1u);
            req->seen_verb = true;
        } else if (strcmp(key, "arg") == 0) {
            if (req->seen_arg) {
                return -1;
            }
            memcpy(req->arg, val, strlen(val) + 1u);
            req->seen_arg = true;
        } else if (strcmp(key, "tail") == 0) {
            if (req->seen_tail || strlen(val) >= sizeof(req->tail)) {
                return -1;
            }
            memcpy(req->tail, val, strlen(val) + 1u);
            req->seen_tail = true;
        } else {
            return -1; /* reject unexpected JSON keys */
        }

        rbt_ck_skip_ws(&p, end);
        if (p >= end) {
            return -1;
        }
        if (*p == '}') {
            p++;
            rbt_ck_skip_ws(&p, end);
            return (p == end && req->seen_verb) ? 0 : -1;
        }
    }
    return -1;
}

/* ---------- Allowlist argv builder ---------- */

/*
 * Build a validated argv array for req.
 * Returns:
 *   1  = built exec argv (argc elements in argv[0..argc-1], NULL-terminated)
 *   2  = internal "health" verb (no exec required)
 *  -1  = rejected (sets *err_out)
 */
int rbt_ck_build_argv(const rbt_ck_req_t *req, const char *argv_out[RBT_CK_MAX_ARGV],
                      size_t *argc_out, const char **err_out) {
    size_t i;
    for (i = 0; i < RBT_CK_MAX_ARGV; i++) {
        argv_out[i] = NULL;
    }
    *argc_out = 0u;

    if (!req || !req->seen_verb) {
        if (err_out) {
            *err_out = "missing_verb";
        }
        return -1;
    }

    if (strcmp(req->verb, "health") == 0) {
        if (req->seen_arg || req->seen_tail) {
            if (err_out) {
                *err_out = "unexpected_argument";
            }
            return -1;
        }
        return 2;
    }

    if (strcmp(req->verb, "podman-ps") == 0) {
        if (req->seen_arg || req->seen_tail) {
            if (err_out) {
                *err_out = "unexpected_argument";
            }
            return -1;
        }
        argv_out[0] = "podman";
        argv_out[1] = "ps";
        argv_out[2] = "--format";
        argv_out[3] = "json";
        *argc_out = 4u;
        return 1;
    }

    if (strcmp(req->verb, "podman-logs") == 0) {
        const char *tail = req->seen_tail ? req->tail : "100";
        if (!req->seen_arg || !rbt_ck_valid_container_name(req->arg)) {
            if (err_out) {
                *err_out = "invalid_container_name";
            }
            return -1;
        }
        if (req->seen_tail && !rbt_ck_valid_tail_count(req->tail)) {
            if (err_out) {
                *err_out = "invalid_tail_count";
            }
            return -1;
        }
        argv_out[0] = "podman";
        argv_out[1] = "logs";
        argv_out[2] = "--tail";
        argv_out[3] = tail;
        argv_out[4] = req->arg;
        *argc_out = 5u;
        return 1;
    }

    if (strcmp(req->verb, "podman-restart") == 0) {
        if (req->seen_tail || !req->seen_arg ||
            !rbt_ck_valid_container_name(req->arg)) {
            if (err_out) {
                *err_out = "invalid_container_name";
            }
            return -1;
        }
        argv_out[0] = "podman";
        argv_out[1] = "restart";
        argv_out[2] = req->arg;
        *argc_out = 3u;
        return 1;
    }

    if (strcmp(req->verb, "podman-nix-fetch") == 0) {
        if (req->seen_tail || !req->seen_arg ||
            !rbt_ck_valid_nix_hash(req->arg)) {
            if (err_out) {
                *err_out = "invalid_nix_hash";
            }
            return -1;
        }
        argv_out[0] = "podman";
        argv_out[1] = "pull";
        argv_out[2] = req->arg;
        *argc_out = 3u;
        return 1;
    }

    if (strcmp(req->verb, "flatpak-list") == 0) {
        if (req->seen_arg || req->seen_tail) {
            if (err_out) {
                *err_out = "unexpected_argument";
            }
            return -1;
        }
        argv_out[0] = "flatpak";
        argv_out[1] = "list";
        argv_out[2] = "--app";
        argv_out[3] = "--columns=application,name,version";
        *argc_out = 4u;
        return 1;
    }

    if (strcmp(req->verb, "flatpak-info") == 0) {
        if (req->seen_tail || !req->seen_arg ||
            !rbt_ck_valid_flatpak_app_id(req->arg)) {
            if (err_out) {
                *err_out = "invalid_flatpak_app_id";
            }
            return -1;
        }
        argv_out[0] = "flatpak";
        argv_out[1] = "info";
        argv_out[2] = req->arg;
        *argc_out = 3u;
        return 1;
    }

    if (strcmp(req->verb, "flatpak-run") == 0) {
        if (req->seen_tail || !req->seen_arg ||
            !rbt_ck_valid_flatpak_app_id(req->arg)) {
            if (err_out) {
                *err_out = "invalid_flatpak_app_id";
            }
            return -1;
        }
        argv_out[0] = "flatpak";
        argv_out[1] = "run";
        argv_out[2] = req->arg;
        *argc_out = 3u;
        return 1;
    }

    if (strcmp(req->verb, "flatpak-search") == 0) {
        if (req->seen_tail || !req->seen_arg ||
            !rbt_ck_valid_search_query(req->arg)) {
            if (err_out) {
                *err_out = "invalid_search_query";
            }
            return -1;
        }
        argv_out[0] = "flatpak";
        argv_out[1] = "search";
        argv_out[2] = "--columns=application,name,description,version";
        argv_out[3] = "--";
        argv_out[4] = req->arg;
        *argc_out = 5u;
        return 1;
    }

    if (strcmp(req->verb, "flatpak-install") == 0) {
        if (req->seen_tail || !req->seen_arg ||
            !rbt_ck_valid_flatpak_app_id(req->arg)) {
            if (err_out) {
                *err_out = "invalid_flatpak_app_id";
            }
            return -1;
        }
        argv_out[0] = "flatpak";
        argv_out[1] = "install";
        argv_out[2] = "-y";
        argv_out[3] = "--noninteractive";
        argv_out[4] = req->arg;
        *argc_out = 5u;
        return 1;
    }

    if (strcmp(req->verb, "flatpak-install-start") == 0) {
        if (req->seen_tail || !req->seen_arg ||
            !rbt_ck_valid_flatpak_app_id(req->arg)) {
            if (err_out) {
                *err_out = "invalid_flatpak_app_id";
            }
            return -1;
        }
        argv_out[0] = "flatpak";
        argv_out[1] = "install";
        argv_out[2] = "-y";
        argv_out[3] = "--no-related";
        argv_out[4] = "flathub";
        argv_out[5] = req->arg;
        *argc_out = 6u;
        return 3;
    }

    if (strcmp(req->verb, "flatpak-install-poll") == 0) {
        if (req->seen_arg || req->seen_tail) {
            if (err_out) {
                *err_out = "unexpected_argument";
            }
            return -1;
        }
        return 4;
    }

    if (strcmp(req->verb, "flatpak-uninstall") == 0) {
        if (req->seen_tail || !req->seen_arg ||
            !rbt_ck_valid_flatpak_app_id(req->arg)) {
            if (err_out) {
                *err_out = "invalid_flatpak_app_id";
            }
            return -1;
        }
        argv_out[0] = "flatpak";
        argv_out[1] = "uninstall";
        argv_out[2] = "-y";
        argv_out[3] = "--noninteractive";
        argv_out[4] = req->arg;
        *argc_out = 5u;
        return 1;
    }

    if (strcmp(req->verb, "flatpak-update") == 0) {
        if (req->seen_tail) {
            if (err_out) {
                *err_out = "unexpected_argument";
            }
            return -1;
        }
        if (req->seen_arg) {
            if (!rbt_ck_valid_flatpak_app_id(req->arg)) {
                if (err_out) {
                    *err_out = "invalid_flatpak_app_id";
                }
                return -1;
            }
            argv_out[0] = "flatpak";
            argv_out[1] = "update";
            argv_out[2] = "-y";
            argv_out[3] = "--noninteractive";
            argv_out[4] = req->arg;
            *argc_out = 5u;
        } else {
            argv_out[0] = "flatpak";
            argv_out[1] = "update";
            argv_out[2] = "-y";
            argv_out[3] = "--noninteractive";
            *argc_out = 4u;
        }
        return 1;
    }

    if (err_out) {
        *err_out = "verb_not_allowed";
    }
    return -1;
}

/* ---------- JSON escaping helper ---------- */

static int rbt_ck_append_json_escaped(char *out, size_t cap, size_t *pos,
                                      const char *src, size_t src_len) {
    size_t i;
    for (i = 0; i < src_len; i++) {
        unsigned char ch = (unsigned char)src[i];
        const char *rep = NULL;
        char hexbuf[7];
        size_t rlen = 0u;

        switch (ch) {
        case '"':  rep = "\\\""; rlen = 2u; break;
        case '\\': rep = "\\\\"; rlen = 2u; break;
        case '\n': rep = "\\n";  rlen = 2u; break;
        case '\r': rep = "\\r";  rlen = 2u; break;
        case '\t': rep = "\\t";  rlen = 2u; break;
        default:
            if (ch < 0x20u || ch == 0x7Fu) {
                int n = snprintf(hexbuf, sizeof(hexbuf), "\\u%04x", (unsigned)ch);
                if (n != 6) {
                    return -1;
                }
                rep = hexbuf;
                rlen = 6u;
            }
            break;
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

static int rbt_ck_format_argv_json(char *out, size_t cap,
                                   const char *const argv[], size_t argc) {
    size_t pos = 0u;
    size_t i;
    int n = snprintf(out, cap, "{\"ok\":true,\"dry_run\":true,\"argv\":[");
    if (n < 0 || (size_t)n >= cap) {
        return -1;
    }
    pos = (size_t)n;
    for (i = 0; i < argc; i++) {
        if (i > 0u) {
            if (pos + 1u >= cap) {
                return -1;
            }
            out[pos++] = ',';
        }
        if (pos + 1u >= cap) {
            return -1;
        }
        out[pos++] = '"';
        if (rbt_ck_append_json_escaped(out, cap, &pos, argv[i], strlen(argv[i])) != 0) {
            return -1;
        }
        if (pos + 1u >= cap) {
            return -1;
        }
        out[pos++] = '"';
    }
    if (pos + 2u >= cap) {
        return -1;
    }
    out[pos++] = ']';
    out[pos++] = '}';
    out[pos] = '\0';
    return (int)pos;
}

/* ---------- fork() + execvp() runner ---------- */

static void rbt_ck_prepare_exec_argv(const char *const argv_in[RBT_CK_MAX_ARGV],
                                     char *exec_argv[RBT_CK_MAX_ARGV]) {
    size_t i;
    for (i = 0; i < RBT_CK_MAX_ARGV; i++) {
        if (argv_in[i]) {
            /* Safe cast required by POSIX execvp signature; child immediately execs. */
            union { const char *c; char *m; } u;
            u.c = argv_in[i];
            exec_argv[i] = u.m;
        } else {
            exec_argv[i] = NULL;
        }
    }
    exec_argv[RBT_CK_MAX_ARGV - 1u] = NULL;
}

static int rbt_ck_set_nonblock(int fd) {
    int flags = fcntl(fd, F_GETFL, 0);
    if (flags < 0) {
        return -1;
    }
    return fcntl(fd, F_SETFL, flags | O_NONBLOCK);
}

static int rbt_ck_drain_fd(int fd, char *buf, size_t cap, size_t *total, bool *eof) {
    uint8_t sink[4096];
    for (;;) {
        ssize_t n;
        if (*total + 1u < cap) {
            n = read(fd, buf + *total, cap - 1u - *total);
            if (n > 0) {
                *total += (size_t)n;
                continue;
            }
        } else {
            n = read(fd, sink, sizeof(sink));
            if (n > 0) {
                continue;
            }
        }
        if (n == 0) {
            *eof = true;
            return 0;
        }
        if (errno == EINTR) {
            continue;
        }
        if (errno == EAGAIN || errno == EWOULDBLOCK) {
            return 0;
        }
        *eof = true;
        return -1;
    }
}

static int rbt_ck_exec_argv(const char *const argv_in[RBT_CK_MAX_ARGV],
                            char *out_buf, size_t out_cap,
                            char *err_buf, size_t err_cap,
                            size_t *err_len_out,
                            int *exit_code_out) {
    int out_pfd[2];
    int err_pfd[2];
    pid_t pid;
    char *exec_argv[RBT_CK_MAX_ARGV];
    size_t out_total = 0u;
    size_t err_total = 0u;
    bool out_eof = false;
    bool err_eof = false;
    int status = 0;

    if (err_len_out) {
        *err_len_out = 0u;
    }

    /* Defense in depth: strictly allow only podman or flatpak binaries. */
    if (!argv_in[0] ||
        (strcmp(argv_in[0], "podman") != 0 && strcmp(argv_in[0], "flatpak") != 0)) {
        return -1;
    }
    rbt_ck_prepare_exec_argv(argv_in, exec_argv);

    if (pipe2(out_pfd, O_CLOEXEC) != 0) {
        return -1;
    }
    if (pipe2(err_pfd, O_CLOEXEC) != 0) {
        close(out_pfd[0]);
        close(out_pfd[1]);
        return -1;
    }
    pid = fork();
    if (pid < 0) {
        close(out_pfd[0]);
        close(out_pfd[1]);
        close(err_pfd[0]);
        close(err_pfd[1]);
        return -1;
    }
    if (pid == 0) {
        int devnull;
        (void)close(out_pfd[0]);
        (void)close(err_pfd[0]);
        if (dup2(out_pfd[1], STDOUT_FILENO) < 0 ||
            dup2(err_pfd[1], STDERR_FILENO) < 0) {
            _exit(126);
        }
        (void)close(out_pfd[1]);
        (void)close(err_pfd[1]);
        devnull = open("/dev/null", O_RDONLY | O_CLOEXEC);
        if (devnull >= 0) {
            (void)dup2(devnull, STDIN_FILENO);
            (void)close(devnull);
        }
        execvp(exec_argv[0], exec_argv);
        _exit(127);
    }

    (void)close(out_pfd[1]);
    (void)close(err_pfd[1]);
    (void)rbt_ck_set_nonblock(out_pfd[0]);
    (void)rbt_ck_set_nonblock(err_pfd[0]);

    while (!out_eof || !err_eof) {
        struct pollfd fds[2];
        nfds_t nfds = 0u;
        int rc;

        if (!out_eof) {
            fds[nfds].fd = out_pfd[0];
            fds[nfds].events = POLLIN;
            fds[nfds].revents = 0;
            nfds++;
        }
        if (!err_eof) {
            fds[nfds].fd = err_pfd[0];
            fds[nfds].events = POLLIN;
            fds[nfds].revents = 0;
            nfds++;
        }
        rc = poll(fds, nfds, -1);
        if (rc < 0) {
            if (errno == EINTR) {
                continue;
            }
            break;
        }
        for (nfds_t k = 0; k < nfds; k++) {
            if (fds[k].revents == 0) {
                continue;
            }
            if (fds[k].fd == out_pfd[0]) {
                (void)rbt_ck_drain_fd(out_pfd[0], out_buf, out_cap, &out_total, &out_eof);
            } else if (fds[k].fd == err_pfd[0]) {
                (void)rbt_ck_drain_fd(err_pfd[0], err_buf, err_cap, &err_total, &err_eof);
            }
        }
    }

    if (out_cap > 0u) {
        out_buf[out_total] = '\0';
    }
    if (err_cap > 0u) {
        err_buf[err_total] = '\0';
    }
    if (err_len_out) {
        *err_len_out = err_total;
    }
    (void)close(out_pfd[0]);
    (void)close(err_pfd[0]);

    while (waitpid(pid, &status, 0) < 0) {
        if (errno != EINTR) {
            return -1;
        }
    }
    if (WIFEXITED(status)) {
        *exit_code_out = WEXITSTATUS(status);
    } else if (WIFSIGNALED(status)) {
        *exit_code_out = 128 + WTERMSIG(status);
    } else {
        *exit_code_out = -1;
    }
    return (int)out_total;
}

/* ---------- Real PTY progress parser & async Flatpak installer ---------- */

static void rbt_ck_copy_cstr(char *dst, size_t cap, const char *src) {
    size_t n;
    if (!dst || cap == 0u) {
        return;
    }
    if (!src) {
        dst[0] = '\0';
        return;
    }
    n = strlen(src);
    if (n >= cap) {
        n = cap - 1u;
    }
    memcpy(dst, src, n);
    dst[n] = '\0';
}

/*
 * Parse raw PTY output from `flatpak install -y --no-related flathub <app>`.
 * Strips ANSI CSI escapes (\x1b[...letter) and non-ASCII UTF-8 block chars,
 * extracts real integer percentages (0..100), and stores the latest clean
 * human-readable progress line (e.g. "42% 43.2 MB/102.6 MB 18.4 MB/s").
 */
int rbt_ck_parse_progress_chunk(const char *chunk, size_t len,
                                int *percent_io, char *detail_out,
                                size_t detail_cap) {
    char line[256];
    size_t llen = 0u;
    size_t i = 0u;
    int updated = 0;
    bool prev_space = true;

    if (!chunk || !percent_io || !detail_out || detail_cap < 2u) {
        return 0;
    }

    while (i <= len) {
        unsigned char c = (i < len) ? (unsigned char)chunk[i] : (unsigned char)'\n';
        if (i < len && c == 0x1Bu) {
            i++;
            if (i < len && chunk[i] == '[') {
                i++;
                while (i < len) {
                    unsigned char e = (unsigned char)chunk[i++];
                    if ((e >= 'A' && e <= 'Z') || (e >= 'a' && e <= 'z')) {
                        break;
                    }
                }
            }
            continue;
        }
        if (c == '\r' || c == '\n') {
            while (llen > 0u && line[llen - 1u] == ' ') {
                llen--;
            }
            line[llen] = '\0';
            if (llen > 0u) {
                int found_pct = -1;
                size_t k = 0u;
                while (k < llen) {
                    if (line[k] >= '0' && line[k] <= '9') {
                        size_t start = k;
                        int val = 0;
                        while (k < llen && line[k] >= '0' && line[k] <= '9') {
                            if (val <= 1000) {
                                val = val * 10 + (int)(line[k] - '0');
                            }
                            k++;
                        }
                        if (k < llen && line[k] == '%' && val >= 0 && val <= 100) {
                            /* Avoid matching unrelated tokens if already matched; last % wins */
                            (void)start;
                            found_pct = val;
                        }
                    } else {
                        k++;
                    }
                }
                if (found_pct >= 0) {
                    if (found_pct >= *percent_io) {
                        *percent_io = found_pct;
                    } else if (found_pct > 0 && *percent_io == 0) {
                        *percent_io = found_pct;
                    }
                    rbt_ck_copy_cstr(detail_out, detail_cap, line);
                    updated = 1;
                } else if (llen >= 6u &&
                           (strstr(line, "Installing") != NULL ||
                            strstr(line, "Updating") != NULL ||
                            strstr(line, "Looking") != NULL ||
                            strstr(line, "Download") != NULL ||
                            strstr(line, "Error") != NULL ||
                            strstr(line, "error") != NULL)) {
                    rbt_ck_copy_cstr(detail_out, detail_cap, line);
                    updated = 1;
                }
            }
            llen = 0u;
            prev_space = true;
            i++;
            continue;
        }
        i++;
        if (c < 0x20u || c >= 0x7Fu || c == (unsigned char)'?') {
            /* Strip non-ASCII UTF-8 bar glyphs / GLib LC_ALL=C '?' / control bytes */
            if (!prev_space && llen + 1u < sizeof(line)) {
                line[llen++] = ' ';
                prev_space = true;
            }
            continue;
        }
        if (c == ' ' || c == '\t') {
            if (!prev_space && llen + 1u < sizeof(line)) {
                line[llen++] = ' ';
                prev_space = true;
            }
            continue;
        }
        if (llen + 1u < sizeof(line)) {
            line[llen++] = (char)c;
            prev_space = false;
        }
    }
    return updated;
}

static void rbt_ck_drain_install_pty(void) {
    char buf[4096];
    if (g_install.pty_fd < 0) {
        return;
    }
    for (;;) {
        ssize_t n = read(g_install.pty_fd, buf, sizeof(buf));
        if (n > 0) {
            (void)rbt_ck_parse_progress_chunk(buf, (size_t)n,
                                              &g_install.percent,
                                              g_install.detail,
                                              sizeof(g_install.detail));
            continue;
        }
        if (n < 0 && errno == EINTR) {
            continue;
        }
        break;
    }
}

static int rbt_ck_start_async_install(const char *const argv_in[RBT_CK_MAX_ARGV],
                                      const char *app_id,
                                      pid_t *pid_out) {
    int master_fd;
    char *slave_name;
    pid_t pid;
    char *exec_argv[RBT_CK_MAX_ARGV];

    if (g_install.active && !g_install.done) {
        return -2; /* install_in_progress */
    }
    if (g_install.pty_fd >= 0) {
        close(g_install.pty_fd);
        g_install.pty_fd = -1;
    }
    rbt_ck_prepare_exec_argv(argv_in, exec_argv);

    master_fd = posix_openpt(O_RDWR | O_NOCTTY | O_CLOEXEC);
    if (master_fd < 0) {
        return -1;
    }
    if (grantpt(master_fd) != 0 || unlockpt(master_fd) != 0) {
        close(master_fd);
        return -1;
    }
    slave_name = ptsname(master_fd);
    if (!slave_name) {
        close(master_fd);
        return -1;
    }

    pid = fork();
    if (pid < 0) {
        close(master_fd);
        return -1;
    }
    if (pid == 0) {
        int slave_fd;
        (void)close(master_fd);
        if (setsid() < 0) {
            _exit(126);
        }
        slave_fd = open(slave_name, O_RDWR);
        if (slave_fd < 0) {
            _exit(126);
        }
        (void)ioctl(slave_fd, TIOCSCTTY, 0);
        if (dup2(slave_fd, STDIN_FILENO) < 0 ||
            dup2(slave_fd, STDOUT_FILENO) < 0 ||
            dup2(slave_fd, STDERR_FILENO) < 0) {
            _exit(126);
        }
        if (slave_fd > STDERR_FILENO) {
            (void)close(slave_fd);
        }
        (void)setenv("TERM", "dumb", 1);
        (void)setenv("COLUMNS", "120", 1);
        (void)setenv("LC_ALL", "C.UTF-8", 1);
        (void)setenv("LANG", "C.UTF-8", 1);
        execvp(exec_argv[0], exec_argv);
        _exit(127);
    }

    (void)rbt_ck_set_nonblock(master_fd);
    memset(&g_install, 0, sizeof(g_install));
    g_install.active = true;
    g_install.done = false;
    g_install.pid = pid;
    g_install.pty_fd = master_fd;
    g_install.percent = 0;
    g_install.exit_code = 0;
    rbt_ck_copy_cstr(g_install.app_id, sizeof(g_install.app_id), app_id);
    rbt_ck_copy_cstr(g_install.detail, sizeof(g_install.detail), "Connecting to Flathub...");
    if (pid_out) {
        *pid_out = pid;
    }
    return 0;
}

static int rbt_ck_poll_async_install(char *resp_buf, size_t resp_cap,
                                     uint16_t *resp_type_out) {
    int status = 0;
    size_t pos = 0u;
    int n;

    if (!g_install.active) {
        *resp_type_out = RBT_CTL_RESP_ERR;
        return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"no_active_install\"}");
    }

    rbt_ck_drain_install_pty();

    if (!g_install.done && g_install.pid > 0) {
        pid_t w = waitpid(g_install.pid, &status, WNOHANG);
        if (w == g_install.pid) {
            rbt_ck_drain_install_pty();
            if (g_install.pty_fd >= 0) {
                close(g_install.pty_fd);
                g_install.pty_fd = -1;
            }
            g_install.done = true;
            if (WIFEXITED(status)) {
                g_install.exit_code = WEXITSTATUS(status);
            } else if (WIFSIGNALED(status)) {
                g_install.exit_code = 128 + WTERMSIG(status);
            } else {
                g_install.exit_code = -1;
            }
            if (g_install.exit_code == 0) {
                g_install.percent = 100;
                rbt_ck_copy_cstr(g_install.detail, sizeof(g_install.detail), "Installed");
            } else if (g_install.detail[0] == '\0' ||
                       strcmp(g_install.detail, "Connecting to Flathub...") == 0) {
                rbt_ck_copy_cstr(g_install.detail, sizeof(g_install.detail), "Install failed");
            }
        }
    }

    n = snprintf(resp_buf, resp_cap,
                 "{\"ok\":true,\"verb\":\"flatpak-install-poll\",\"app_id\":\"");
    if (n < 0 || (size_t)n >= resp_cap) {
        return -1;
    }
    pos = (size_t)n;
    if (rbt_ck_append_json_escaped(resp_buf, resp_cap, &pos,
                                   g_install.app_id, strlen(g_install.app_id)) != 0) {
        return -1;
    }
    n = snprintf(resp_buf + pos, resp_cap - pos,
                 "\",\"percent\":%d,\"done\":%d,\"exit_code\":%d,\"detail\":\"",
                 g_install.percent, g_install.done ? 1 : 0, g_install.exit_code);
    if (n < 0 || pos + (size_t)n >= resp_cap) {
        return -1;
    }
    pos += (size_t)n;
    if (rbt_ck_append_json_escaped(resp_buf, resp_cap, &pos,
                                   g_install.detail, strlen(g_install.detail)) != 0) {
        return -1;
    }
    if (pos + 2u >= resp_cap) {
        return -1;
    }
    resp_buf[pos++] = '"';
    resp_buf[pos++] = '}';
    resp_buf[pos] = '\0';
    *resp_type_out = RBT_CTL_RESP_OK;
    return (int)pos;
}

/*
 * Detached double-fork launcher for flatpak-run:
 *   - Sets WAYLAND_DISPLAY=wayland-0, XDG_RUNTIME_DIR=/run/rbt,
 *     DBUS_SESSION_BUS_ADDRESS=unix:path=/run/rbt/bus,
 *     GDK_BACKEND=wayland, GSK_RENDERER=cairo, LIBGL_ALWAYS_SOFTWARE=1.
 *   - Detaches stdio to /dev/null and calls setsid().
 *   - Reports grandchild PID back over a pipe and immediately reaps the
 *     intermediate child so zero zombies accumulate.
 */
static int rbt_ck_spawn_detached(const char *const argv_in[RBT_CK_MAX_ARGV],
                                 pid_t *pid_out) {
    int pfd[2];
    pid_t mid;
    char *flatpak_argv[20];
    size_t fa = 0u;
    int64_t grandchild_id = -1;
    ssize_t got;
    size_t off = 0u;
    int status = 0;

    if (!pid_out || !argv_in[0] || strcmp(argv_in[0], "flatpak") != 0 ||
        !argv_in[1] || !argv_in[2]) {
        return -1;
    }
    flatpak_argv[fa++] = (char *)"flatpak";
    flatpak_argv[fa++] = (char *)"run";
    flatpak_argv[fa++] = (char *)"--share=ipc";
    flatpak_argv[fa++] = (char *)"--filesystem=/run/rbt:rw";
    flatpak_argv[fa++] = (char *)"--socket=wayland";
    flatpak_argv[fa++] = (char *)"--env=XDG_RUNTIME_DIR=/run/rbt";
    flatpak_argv[fa++] = (char *)"--env=WAYLAND_DISPLAY=wayland-0";
    flatpak_argv[fa++] = (char *)"--env=DBUS_SESSION_BUS_ADDRESS=unix:path=/run/rbt/bus";
    flatpak_argv[fa++] = (char *)"--env=GDK_BACKEND=wayland";
    flatpak_argv[fa++] = (char *)"--env=GSK_RENDERER=cairo";
    flatpak_argv[fa++] = (char *)"--env=LIBGL_ALWAYS_SOFTWARE=1";
    flatpak_argv[fa++] = (char *)"--env=GSETTINGS_BACKEND=memory";
    flatpak_argv[fa++] = (char *)"--env=LANG=C.UTF-8";
    flatpak_argv[fa++] = (char *)"--env=LC_ALL=C.UTF-8";
    flatpak_argv[fa++] = (char *)"--env=GTK_USE_PORTAL=0";
    flatpak_argv[fa++] = (char *)"--env=ADW_DISABLE_PORTAL=1";
    flatpak_argv[fa++] = (char *)argv_in[2];
    if (strcmp(argv_in[2], "org.gimp.GIMP") == 0) {
        flatpak_argv[fa++] = (char *)"--no-splash";
    }
    flatpak_argv[fa] = NULL;

    if (pipe2(pfd, O_CLOEXEC) != 0) {
        return -1;
    }
    mid = fork();
    if (mid < 0) {
        close(pfd[0]);
        close(pfd[1]);
        return -1;
    }
    if (mid == 0) {
        pid_t child;
        int64_t report;
        uint8_t *rp;
        size_t roff = 0u;

        (void)close(pfd[0]);
        child = fork();
        if (child == 0) {
            int devnull;
            (void)close(pfd[1]);
            (void)setsid();
            devnull = open("/dev/null", O_RDWR | O_CLOEXEC);
            if (devnull >= 0) {
                (void)dup2(devnull, STDIN_FILENO);
                (void)dup2(devnull, STDOUT_FILENO);
                (void)dup2(devnull, STDERR_FILENO);
                (void)close(devnull);
            }
            if (setenv("WAYLAND_DISPLAY", "wayland-0", 1) != 0 ||
                setenv("XDG_RUNTIME_DIR", "/run/rbt", 1) != 0 ||
                setenv("DBUS_SESSION_BUS_ADDRESS", "unix:path=/run/rbt/bus", 1) != 0 ||
                setenv("GDK_BACKEND", "wayland", 1) != 0 ||
                setenv("GSK_RENDERER", "cairo", 1) != 0 ||
                setenv("LIBGL_ALWAYS_SOFTWARE", "1", 1) != 0) {
                _exit(125);
            }
            execvp(flatpak_argv[0], flatpak_argv);
            _exit(127);
        }
        report = (child > 0) ? (int64_t)child : -1;
        rp = (uint8_t *)&report;
        while (roff < sizeof(report)) {
            ssize_t w = write(pfd[1], rp + roff, sizeof(report) - roff);
            if (w < 0) {
                if (errno == EINTR) {
                    continue;
                }
                break;
            }
            if (w == 0) {
                break;
            }
            roff += (size_t)w;
        }
        (void)close(pfd[1]);
        _exit(child > 0 ? 0 : 127);
    }

    (void)close(pfd[1]);
    while (off < sizeof(grandchild_id)) {
        got = read(pfd[0], ((uint8_t *)&grandchild_id) + off,
                   sizeof(grandchild_id) - off);
        if (got < 0) {
            if (errno == EINTR) {
                continue;
            }
            break;
        }
        if (got == 0) {
            break;
        }
        off += (size_t)got;
    }
    (void)close(pfd[0]);

    while (waitpid(mid, &status, 0) < 0) {
        if (errno != EINTR) {
            return -1;
        }
    }
    if (off != sizeof(grandchild_id) || grandchild_id <= 0) {
        return -1;
    }
    *pid_out = (pid_t)grandchild_id;
    return 0;
}

/* ---------- Request dispatcher ---------- */

int rbt_ck_handle_request_json(const uint8_t *payload, size_t len, bool dry_run,
                               uint16_t *resp_type_out,
                               char *resp_buf, size_t resp_cap) {
    rbt_ck_req_t req;
    const char *argv[RBT_CK_MAX_ARGV];
    size_t argc = 0u;
    const char *err = NULL;
    int kind;

    if (!resp_type_out || !resp_buf || resp_cap < 128u) {
        return -1;
    }

    if (rbt_ck_parse_request(payload, len, &req) != 0) {
        int n = snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"malformed_request\"}");
        *resp_type_out = RBT_CTL_RESP_ERR;
        return n;
    }

    kind = rbt_ck_build_argv(&req, argv, &argc, &err);
    if (kind < 0) {
        int n = snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"%s\"}",
                         err ? err : "rejected");
        *resp_type_out = RBT_CTL_RESP_ERR;
        return n;
    }

    if (kind == 2) {
        static const char health_json[] =
            "{\"ok\":true,\"agent\":\"rbt-cokernel-agent\",\"verbs\":["
            "\"health\",\"podman-ps\",\"podman-logs\",\"podman-restart\","
            "\"podman-nix-fetch\",\"flatpak-list\",\"flatpak-info\",\"flatpak-run\","
            "\"flatpak-search\",\"flatpak-install\",\"flatpak-install-start\","
            "\"flatpak-install-poll\",\"flatpak-uninstall\",\"flatpak-update\"]}";
        size_t hlen = sizeof(health_json) - 1u;
        if (hlen >= resp_cap) {
            return -1;
        }
        memcpy(resp_buf, health_json, hlen + 1u);
        *resp_type_out = RBT_CTL_RESP_OK;
        return (int)hlen;
    }

    if (kind == 4) {
        if (dry_run) {
            *resp_type_out = RBT_CTL_RESP_OK;
            return snprintf(resp_buf, resp_cap,
                            "{\"ok\":true,\"dry_run\":true,\"verb\":\"flatpak-install-poll\"}");
        }
        return rbt_ck_poll_async_install(resp_buf, resp_cap, resp_type_out);
    }

    if (dry_run) {
        int n = rbt_ck_format_argv_json(resp_buf, resp_cap, argv, argc);
        if (n < 0) {
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"format_failed\"}");
        }
        *resp_type_out = RBT_CTL_RESP_OK;
        return n;
    }

    if (kind == 3) {
        pid_t child_pid = -1;
        size_t pos = 0u;
        int rc = rbt_ck_start_async_install(argv, req.arg, &child_pid);
        int n;
        if (rc == -2) {
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"install_in_progress\"}");
        }
        if (rc != 0) {
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"install_start_failed\"}");
        }
        n = snprintf(resp_buf, resp_cap, "{\"ok\":true,\"verb\":\"flatpak-install-start\",\"app_id\":\"");
        if (n < 0 || (size_t)n >= resp_cap) {
            return -1;
        }
        pos = (size_t)n;
        if (rbt_ck_append_json_escaped(resp_buf, resp_cap, &pos,
                                       req.arg, strlen(req.arg)) != 0) {
            return -1;
        }
        n = snprintf(resp_buf + pos, resp_cap - pos, "\",\"pid\":%ld}", (long)child_pid);
        if (n < 0 || pos + (size_t)n >= resp_cap) {
            return -1;
        }
        pos += (size_t)n;
        *resp_type_out = RBT_CTL_RESP_OK;
        return (int)pos;
    }

    if (strcmp(req.verb, "flatpak-run") == 0) {
        pid_t child_pid = -1;
        size_t pos = 0u;
        int n;

        if (rbt_ck_spawn_detached(argv, &child_pid) != 0) {
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"spawn_failed\"}");
        }
        n = snprintf(resp_buf, resp_cap, "{\"ok\":true,\"verb\":\"flatpak-run\",\"app_id\":\"");
        if (n < 0 || (size_t)n >= resp_cap) {
            return -1;
        }
        pos = (size_t)n;
        if (rbt_ck_append_json_escaped(resp_buf, resp_cap, &pos,
                                       req.arg, strlen(req.arg)) != 0) {
            return -1;
        }
        n = snprintf(resp_buf + pos, resp_cap - pos, "\",\"pid\":%ld}", (long)child_pid);
        if (n < 0 || pos + (size_t)n >= resp_cap) {
            return -1;
        }
        pos += (size_t)n;
        *resp_type_out = RBT_CTL_RESP_OK;
        return (int)pos;
    }

    {
        char *cmd_out = (char *)malloc(RBT_CK_MAX_OUT_BYTES);
        char *cmd_err = (char *)malloc(RBT_CK_MAX_ERR_BYTES);
        size_t err_len = 0u;
        int exit_code = -1;
        int out_len;
        const char *report_buf;
        size_t report_len;
        size_t pos = 0u;
        int n;

        if (!cmd_out || !cmd_err) {
            free(cmd_out);
            free(cmd_err);
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"oom\"}");
        }
        out_len = rbt_ck_exec_argv(argv, cmd_out, RBT_CK_MAX_OUT_BYTES,
                                   cmd_err, RBT_CK_MAX_ERR_BYTES, &err_len,
                                   &exit_code);
        if (out_len < 0) {
            free(cmd_out);
            free(cmd_err);
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"exec_failed\"}");
        }
        if (exit_code == 0) {
            report_buf = cmd_out;
            report_len = (size_t)out_len;
        } else if (err_len > 0u) {
            report_buf = cmd_err;
            report_len = err_len;
        } else {
            report_buf = cmd_out;
            report_len = (size_t)out_len;
        }
        n = snprintf(resp_buf, resp_cap,
                     "{\"ok\":%s,\"verb\":\"%s\",\"exit_code\":%d,\"output\":\"",
                     (exit_code == 0) ? "true" : "false", req.verb, exit_code);
        if (n < 0 || (size_t)n >= resp_cap) {
            free(cmd_out);
            free(cmd_err);
            return -1;
        }
        pos = (size_t)n;
        if (rbt_ck_append_json_escaped(resp_buf, resp_cap, &pos,
                                       report_buf, report_len) != 0 ||
            pos + 2u >= resp_cap) {
            free(cmd_out);
            free(cmd_err);
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"output_too_large\"}");
        }
        resp_buf[pos++] = '"';
        resp_buf[pos++] = '}';
        resp_buf[pos] = '\0';
        free(cmd_out);
        free(cmd_err);
        *resp_type_out = (exit_code == 0) ? RBT_CTL_RESP_OK : RBT_CTL_RESP_ERR;
        return (int)pos;
    }
}

int rbt_ck_serve_one_fd(int fd, bool dry_run) {
    uint16_t req_type = 0u;
    uint8_t *req_payload = NULL;
    uint32_t req_len = 0u;
    uint16_t resp_type = RBT_CTL_RESP_ERR;
    char *resp_buf;
    int resp_len;
    int rc;

    if (rbt_ck_recv_frame(fd, &req_type, &req_payload, &req_len) != 0) {
        return -1;
    }
    resp_buf = (char *)malloc(RBT_CTL_MAX_PAYLOAD);
    if (!resp_buf) {
        free(req_payload);
        return -1;
    }

    if (req_type != RBT_CTL_COKERNEL_REQUEST) {
        resp_len = snprintf(resp_buf, RBT_CTL_MAX_PAYLOAD,
                            "{\"ok\":false,\"error\":\"invalid_msg_type\"}");
        resp_type = RBT_CTL_RESP_ERR;
    } else {
        resp_len = rbt_ck_handle_request_json(req_payload, req_len, dry_run,
                                              &resp_type, resp_buf,
                                              RBT_CTL_MAX_PAYLOAD);
    }
    free(req_payload);
    if (resp_len < 0) {
        free(resp_buf);
        return -1;
    }
    rc = rbt_ck_send_frame(fd, resp_type, resp_buf, (uint32_t)resp_len);
    free(resp_buf);
    return rc;
}

int rbt_ck_serve_stream_fd(int fd, bool dry_run, bool once) {
    for (;;) {
        int rc = rbt_ck_serve_one_fd(fd, dry_run);
        if (rc != 0) {
            return rc;
        }
        if (once) {
            return 0;
        }
    }
}

/* ---------- CLI parser & listener/connector helpers ---------- */

static int rbt_ck_parse_u32(const char *s, uint32_t *out) {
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

int rbt_ck_parse_args(int argc, char **argv, rbt_ck_opts_t *opts) {
    bool mode_set = false;
    int i;

    if (!opts) {
        return -1;
    }
    memset(opts, 0, sizeof(*opts));
    opts->mode = RBT_CK_MODE_VSOCK_LISTEN;
    opts->vsock_port = RBT_COKERNEL_VSOCK_PORT;

    for (i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--host-unix") == 0 && i + 1 < argc) {
            if (mode_set) {
                return -1;
            }
            opts->mode = RBT_CK_MODE_HOST_UNIX;
            opts->host_unix = argv[++i];
            mode_set = true;
        } else if (strcmp(argv[i], "--vsock-listen") == 0 && i + 1 < argc) {
            if (mode_set || rbt_ck_parse_u32(argv[++i], &opts->vsock_port) != 0 ||
                opts->vsock_port == 0u) {
                return -1;
            }
            opts->mode = RBT_CK_MODE_VSOCK_LISTEN;
            mode_set = true;
        } else if (strcmp(argv[i], "--vsock-connect-host") == 0 && i + 1 < argc) {
            if (mode_set || rbt_ck_parse_u32(argv[++i], &opts->vsock_port) != 0 ||
                opts->vsock_port == 0u) {
                return -1;
            }
            opts->mode = RBT_CK_MODE_VSOCK_CONNECT_HOST;
            mode_set = true;
        } else if (strcmp(argv[i], "--dry-run") == 0) {
            opts->dry_run = true;
        } else if (strcmp(argv[i], "--once") == 0) {
            opts->once = true;
        } else {
            return -1;
        }
    }
    return 0;
}

#ifndef RBT_NO_MAIN
static int rbt_ck_listen_unix(const char *path) {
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

static int rbt_ck_listen_vsock(uint32_t port) {
    struct sockaddr_vm svm;
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }
    memset(&svm, 0, sizeof(svm));
    svm.svm_family = AF_VSOCK;
    svm.svm_cid = VMADDR_CID_ANY;
    svm.svm_port = port;
    if (bind(fd, (struct sockaddr *)&svm, sizeof(svm)) != 0) {
        close(fd);
        return -1;
    }
    if (listen(fd, 8) != 0) {
        close(fd);
        return -1;
    }
    return fd;
}

static int rbt_ck_connect_vsock_host_retry(uint32_t port, bool once) {
    unsigned int delay_ms = 200u;
    unsigned int attempts = 0u;
    const unsigned int max_once_attempts = 120u;

    for (;;) {
        struct sockaddr_vm svm;
        struct timespec ts;
        int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (fd >= 0) {
            memset(&svm, 0, sizeof(svm));
            svm.svm_family = AF_VSOCK;
            svm.svm_cid = RBT_VSOCK_CID_HOST;
            svm.svm_port = port;
            if (connect(fd, (struct sockaddr *)&svm, sizeof(svm)) == 0) {
                return fd;
            }
            close(fd);
        }
        attempts++;
        if (once && attempts >= max_once_attempts) {
            return -1;
        }
        ts.tv_sec = (time_t)(delay_ms / 1000u);
        ts.tv_nsec = (long)((delay_ms % 1000u) * 1000000u);
        (void)nanosleep(&ts, NULL);
        if (delay_ms < 1000u) {
            delay_ms += 100u;
        }
    }
}

int main(int argc, char **argv) {
    rbt_ck_opts_t opts;
    int listen_fd;

    if (rbt_ck_parse_args(argc, argv, &opts) != 0) {
        fprintf(stderr,
                "usage: %s [--host-unix PATH | --vsock-listen PORT | --vsock-connect-host PORT] "
                "[--dry-run] [--once]\n",
                argv[0]);
        return 2;
    }

    if (opts.mode == RBT_CK_MODE_VSOCK_CONNECT_HOST) {
        for (;;) {
            int host_fd = rbt_ck_connect_vsock_host_retry(opts.vsock_port, opts.once);
            int rc;
            struct timespec ts;
            if (host_fd < 0) {
                fprintf(stderr, "rbt_cokernel_agent: vsock connect host:%u failed: %s\n",
                        (unsigned)opts.vsock_port, strerror(errno));
                return 1;
            }
            rc = rbt_ck_serve_stream_fd(host_fd, opts.dry_run, opts.once);
            close(host_fd);
            if (opts.once) {
                return rc == 0 ? 0 : 1;
            }
            ts.tv_sec = 0;
            ts.tv_nsec = 250000000L;
            (void)nanosleep(&ts, NULL);
        }
    }

    listen_fd = (opts.mode == RBT_CK_MODE_HOST_UNIX)
                    ? rbt_ck_listen_unix(opts.host_unix)
                    : rbt_ck_listen_vsock(opts.vsock_port);
    if (listen_fd < 0) {
        fprintf(stderr, "rbt_cokernel_agent: listen failed: %s\n", strerror(errno));
        return 1;
    }

    for (;;) {
        int client_fd = accept4(listen_fd, NULL, NULL, SOCK_CLOEXEC);
        int rc;
        if (client_fd < 0) {
            if (errno == EINTR) {
                continue;
            }
            close(listen_fd);
            if (opts.host_unix) {
                (void)unlink(opts.host_unix);
            }
            return 1;
        }
        rc = rbt_ck_serve_one_fd(client_fd, opts.dry_run);
        close(client_fd);
        if (opts.once) {
            close(listen_fd);
            if (opts.host_unix) {
                (void)unlink(opts.host_unix);
            }
            return rc == 0 ? 0 : 1;
        }
    }
}
#endif /* RBT_NO_MAIN */
