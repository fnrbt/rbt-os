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
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>
#include <linux/vm_sockets.h>

#define RBT_CK_MAX_ARGV       8u
#define RBT_CK_MAX_OUT_BYTES  (256u * 1024u)
#define RBT_CK_MAX_FIELD_LEN  256u

typedef struct rbt_ck_req {
    bool seen_verb;
    bool seen_arg;
    bool seen_tail;
    char verb[64];
    char arg[RBT_CK_MAX_FIELD_LEN + 1u];
    char tail[16];
} rbt_ck_req_t;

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
        argv_out[3] = "--columns=application,version,branch";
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
        argv_out[2] = "--columns=application,name,version";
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
        argv_out[4] = "flathub";
        argv_out[5] = req->arg;
        *argc_out = 6u;
        return 1;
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

static int rbt_ck_exec_argv(const char *const argv_in[RBT_CK_MAX_ARGV],
                            char *out_buf, size_t out_cap,
                            int *exit_code_out) {
    int pfd[2];
    pid_t pid;
    char *exec_argv[RBT_CK_MAX_ARGV];
    size_t i;
    size_t total = 0u;
    int status = 0;

    /* Defense in depth: strictly allow only podman or flatpak binaries. */
    if (!argv_in[0] ||
        (strcmp(argv_in[0], "podman") != 0 && strcmp(argv_in[0], "flatpak") != 0)) {
        return -1;
    }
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

    if (pipe2(pfd, O_CLOEXEC) != 0) {
        return -1;
    }
    pid = fork();
    if (pid < 0) {
        close(pfd[0]);
        close(pfd[1]);
        return -1;
    }
    if (pid == 0) {
        int devnull;
        (void)close(pfd[0]);
        if (dup2(pfd[1], STDOUT_FILENO) < 0 || dup2(pfd[1], STDERR_FILENO) < 0) {
            _exit(126);
        }
        (void)close(pfd[1]);
        devnull = open("/dev/null", O_RDONLY | O_CLOEXEC);
        if (devnull >= 0) {
            (void)dup2(devnull, STDIN_FILENO);
            (void)close(devnull);
        }
        execvp(exec_argv[0], exec_argv);
        _exit(127);
    }

    (void)close(pfd[1]);
    while (total + 1u < out_cap) {
        ssize_t n = read(pfd[0], out_buf + total, out_cap - 1u - total);
        if (n > 0) {
            total += (size_t)n;
            continue;
        }
        if (n < 0 && errno == EINTR) {
            continue;
        }
        break;
    }
    out_buf[total] = '\0';
    (void)close(pfd[0]);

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
    return (int)total;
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
            "\"flatpak-search\",\"flatpak-install\",\"flatpak-uninstall\",\"flatpak-update\"]}";
        size_t hlen = sizeof(health_json) - 1u;
        if (hlen >= resp_cap) {
            return -1;
        }
        memcpy(resp_buf, health_json, hlen + 1u);
        *resp_type_out = RBT_CTL_RESP_OK;
        return (int)hlen;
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

    {
        char *cmd_out = (char *)malloc(RBT_CK_MAX_OUT_BYTES);
        int exit_code = -1;
        int out_len;
        size_t pos = 0u;
        int n;

        if (!cmd_out) {
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"oom\"}");
        }
        out_len = rbt_ck_exec_argv(argv, cmd_out, RBT_CK_MAX_OUT_BYTES, &exit_code);
        if (out_len < 0) {
            free(cmd_out);
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"exec_failed\"}");
        }
        n = snprintf(resp_buf, resp_cap,
                     "{\"ok\":%s,\"exit_code\":%d,\"output\":\"",
                     (exit_code == 0) ? "true" : "false", exit_code);
        if (n < 0 || (size_t)n >= resp_cap) {
            free(cmd_out);
            return -1;
        }
        pos = (size_t)n;
        if (rbt_ck_append_json_escaped(resp_buf, resp_cap, &pos,
                                       cmd_out, (size_t)out_len) != 0 ||
            pos + 2u >= resp_cap) {
            free(cmd_out);
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"output_too_large\"}");
        }
        resp_buf[pos++] = '"';
        resp_buf[pos++] = '}';
        resp_buf[pos] = '\0';
        free(cmd_out);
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

/* ---------- Listener helpers ---------- */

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

int main(int argc, char **argv) {
    const char *host_unix = NULL;
    uint32_t vsock_port = RBT_COKERNEL_VSOCK_PORT;
    bool dry_run = false;
    bool once = false;
    int listen_fd;
    int i;

    for (i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--host-unix") == 0 && i + 1 < argc) {
            host_unix = argv[++i];
        } else if (strcmp(argv[i], "--vsock-listen") == 0 && i + 1 < argc) {
            if (rbt_ck_parse_u32(argv[++i], &vsock_port) != 0) {
                fprintf(stderr, "rbt_cokernel_agent: invalid --vsock-listen\n");
                return 2;
            }
        } else if (strcmp(argv[i], "--dry-run") == 0) {
            dry_run = true;
        } else if (strcmp(argv[i], "--once") == 0) {
            once = true;
        } else {
            fprintf(stderr,
                    "usage: %s [--host-unix PATH | --vsock-listen PORT] "
                    "[--dry-run] [--once]\n",
                    argv[0]);
            return 2;
        }
    }

    listen_fd = host_unix ? rbt_ck_listen_unix(host_unix)
                          : rbt_ck_listen_vsock(vsock_port);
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
            if (host_unix) {
                (void)unlink(host_unix);
            }
            return 1;
        }
        rc = rbt_ck_serve_one_fd(client_fd, dry_run);
        close(client_fd);
        if (once) {
            close(listen_fd);
            if (host_unix) {
                (void)unlink(host_unix);
            }
            return rc == 0 ? 0 : 1;
        }
    }
}
#endif /* RBT_NO_MAIN */
