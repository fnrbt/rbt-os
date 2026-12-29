/*
 * rbt_system_linux_agent.c — Tightly scoped System Linux daemon for the rbt-os
 * Linux guest. Strictly allowlisted to Podman + Flatpak operations only.
 *
 * Security invariants:
 *   - ZERO system(), popen(), or shell invocations.
 *   - Strict fork() + execvp() with explicit, validated argv arrays.
 *   - argv[0] is strictly restricted to "podman" or "flatpak".
 *   - Rejects leading '-', "..", shell metacharacters, control chars,
 *     and DEL / non-ASCII bytes. Only project members may contain '/'.
 *   - Supports --dry-run for deterministic argv verification.
 */

#define _GNU_SOURCE

#include "rbt_vsock_proto.h"

#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <pwd.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>
#include <linux/vm_sockets.h>

#define RBT_CK_MAX_ARGV       24u
#define RBT_BUILD_CHUNK       7168u
#define RBT_BUILD_LIMIT       (16u * 1024u * 1024u)
#define RBT_CK_MAX_OUT_BYTES  (256u * 1024u)
#define RBT_CK_MAX_ERR_BYTES  8192u
#define RBT_CK_MAX_FIELD_LEN  256u
#define RBT_CK_MAX_PROFILE    32u
#define RBT_CK_RUN_ARGV       32u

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
    bool seen_profile;
    char verb[64];
    char arg[RBT_BUILD_CHUNK + 6u];
    char tail[16];
    char profile[RBT_CK_MAX_PROFILE + 1u];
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

/*
 * Named launch profile: ^[A-Za-z0-9][A-Za-z0-9_-]{0,31}$. The default profile
 * is spelled only by omitting the field, so "default" in any case is refused.
 */
int rbt_ck_valid_profile(const char *s) {
    size_t len;
    size_t i;

    if (!s) {
        return 0;
    }
    len = strlen(s);
    if (len < 1u || len > RBT_CK_MAX_PROFILE || !rbt_ck_is_alnum((unsigned char)s[0])) {
        return 0;
    }
    for (i = 1u; i < len; i++) {
        unsigned char ch = (unsigned char)s[i];
        if (!rbt_ck_is_alnum(ch) && ch != '_' && ch != '-') {
            return 0;
        }
    }
    return strcasecmp(s, "default") != 0;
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
    char val[sizeof(req->arg)];
    bool first = true;

    if (!payload || !req || len == 0u || len > 8192u) {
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
        } else if (strcmp(key, "profile") == 0) {
            if (req->seen_profile || strlen(val) >= sizeof(req->profile)) {
                return -1;
            }
            memcpy(req->profile, val, strlen(val) + 1u);
            req->seen_profile = true;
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
            if (strlen(req->arg) > RBT_CK_MAX_FIELD_LEN && strcmp(req->verb, "podman-build") != 0)
                return -1;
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
 *   3  = async install, 4 = latest installation snapshot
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

    if (req->seen_profile && strcmp(req->verb, "flatpak-run") != 0) {
        if (err_out) {
            *err_out = "unexpected_argument";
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

    if (strcmp(req->verb, "podman-build") == 0) {
        static const char *const cmd[] = {
            "podman", "run", "--rm", "--interactive", "--pull=never",
            "--network=none", "--http-proxy=false", "--read-only",
            "--cap-drop=all", "--security-opt=no-new-privileges",
            "--pids-limit=128", "--timeout=120", "--log-driver=none",
            "--user=65534:65534", "--tmpfs=/tmp:rw,nosuid,nodev,size=256m,mode=1777",
            "localhost/rbt-posix-sdk:system-linux-v1", "/opt/rbt-posix-sdk/bin/rbt-build-project"
        };
        _Static_assert(sizeof(cmd) / sizeof(cmd[0]) < RBT_CK_MAX_ARGV, "build argv too long");
        if (!req->seen_arg || req->seen_tail || strcmp(req->arg, "run") != 0) {
            if (err_out) *err_out = "invalid_build_operation";
            return -1;
        }
        memcpy(argv_out, cmd, sizeof(cmd));
        *argc_out = sizeof(cmd) / sizeof(cmd[0]);
        return 1;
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
        if (req->seen_profile && !rbt_ck_valid_profile(req->profile)) {
            if (err_out) {
                *err_out = "invalid_profile";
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

    if (strcmp(req->verb, "flatpak-install-progress") == 0) {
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
                            int input_fd,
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
        devnull = input_fd >= 0 ? input_fd : open("/dev/null", O_RDONLY | O_CLOEXEC);
        if (devnull < 0 || dup2(devnull, STDIN_FILENO) < 0) _exit(126);
        if (devnull != STDIN_FILENO) (void)close(devnull);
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

static int rbt_ck_start_async_install(const char *const argv_in[RBT_CK_MAX_ARGV],
                                      const char *app_id,
                                      pid_t *pid_out) {
    int master_fd, slave_fd;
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
    /* Open before fork: even an exec/setup failure must cause a hangup. */
    slave_name = ptsname(master_fd);
    if (!slave_name || rbt_ck_set_nonblock(master_fd) != 0 ||
        (slave_fd = open(slave_name, O_RDWR | O_NOCTTY)) < 0) {
        close(master_fd);
        return -1;
    }

    pid = fork();
    if (pid < 0) {
        close(slave_fd);
        close(master_fd);
        return -1;
    }
    if (pid == 0) {
        (void)close(master_fd);
        if (setsid() < 0) {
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

    close(slave_fd);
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

static int rbt_ck_install_snapshot(char *resp_buf, size_t resp_cap,
                                   uint16_t *resp_type_out) {
    size_t pos = 0u;
    int n;

    if (!g_install.active) {
        *resp_type_out = RBT_CTL_RESP_ERR;
        return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"no_active_install\"}");
    }

    n = snprintf(resp_buf, resp_cap,
                 "{\"ok\":true,\"verb\":\"flatpak-install-progress\",\"app_id\":\"");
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

/* Service the installer alongside regular RPCs. A burst only publishes its
 * most recent status; a still-readable PTY will wake the next turn. */
static int rbt_ck_install_ready(int stream) {
    char buf[4096];
    int changed = 0;
    for (unsigned i = 0; i < 16; ++i) {
        ssize_t n = read(g_install.pty_fd, buf, sizeof(buf));
        if (n > 0) {
            changed |= rbt_ck_parse_progress_chunk(buf, (size_t)n, &g_install.percent,
                                                    g_install.detail, sizeof(g_install.detail));
            continue;
        }
        if (n < 0 && errno == EINTR) continue;
        if (n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) break;
        /* Linux PTYs report EIO after the last slave closes. Reap here
         * rather than racing exit with a single WNOHANG and losing EOF. */
        close(g_install.pty_fd);
        g_install.pty_fd = -1;
        int status;
        pid_t child;
        do {
            child = waitpid(g_install.pid, &status, 0);
        } while (child < 0 && errno == EINTR);
        g_install.done = true;
        g_install.exit_code = -1;
        if (child == g_install.pid) {
            if (WIFEXITED(status)) g_install.exit_code = WEXITSTATUS(status);
            else if (WIFSIGNALED(status)) g_install.exit_code = 128 + WTERMSIG(status);
        }
        if (g_install.exit_code == 0) {
            g_install.percent = 100;
            rbt_ck_copy_cstr(g_install.detail, sizeof(g_install.detail), "Installed");
        } else if (!g_install.detail[0] || strcmp(g_install.detail, "Connecting to Flathub...") == 0) {
            rbt_ck_copy_cstr(g_install.detail, sizeof(g_install.detail), "Install failed");
        }
        changed = 1;
        break;
    }
    if (changed && stream >= 0) {
        uint16_t type;
        int n = rbt_ck_install_snapshot(buf, sizeof(buf), &type);
        if (n <= 0 || type != RBT_CTL_RESP_OK) return -1;
        return rbt_ck_send_frame(stream, RBT_CTL_INSTALL_PROGRESS, buf, (uint32_t)n);
    }
    return 0;
}

/* Listener clients have one request per connection and can ask for a
 * snapshot. Persistent host streams also receive unsolicited updates. */
static int rbt_ck_wait_input(int fd, bool stream) {
    while (g_install.pty_fd >= 0) {
        struct pollfd fds[2] = {{fd, POLLIN, 0}, {g_install.pty_fd, POLLIN, 0}};
        int rc = poll(fds, 2, -1);
        if (rc < 0) {
            if (errno == EINTR) continue;
            return -1;
        }
        if (fds[1].revents && rbt_ck_install_ready(stream ? fd : -1) != 0) return -1;
        if (fds[0].revents) break;
    }
    return 0;
}

/* ---------- flatpak-run launch plan & detached launcher ---------- */

/*
 * Complete launch description, shared by dry-run and live execution.
 *
 * A named profile gets its own launcher HOME:
 *     $HOME/.var/rbt-profiles/<app>/<profile>
 * Flatpak derives the writable per-app directory from the launcher's HOME and
 * binds it at the same path inside the sandbox, so state lives in
 *     <profile home>/.var/app/<app>
 * without any --filesystem grant. The --env values name that same directory's
 * standard children, so they agree with the XDG paths Flatpak itself assigns.
 *
 * All profiles of an app share one app ID, so a session bus shared between them
 * (even Flatpak's filtered proxy) would let a single-instance app hand a launch
 * to another profile. Named launches therefore get no session bus, and none of
 * the manifest's filesystem grants: only the Wayland socket is exposed.
 */
/* Unset would be weaker: clients would then try $XDG_RUNTIME_DIR/bus or X11
 * autolaunch. No D-Bus transport is called "disabled", so connecting fails. */
#define RBT_CK_NO_BUS     "disabled:"
#define RBT_CK_SHARED_BUS "unix:path=/run/rbt/bus"

typedef struct rbt_ck_run_plan {
    const char *app_id;
    const char *profile; /* NULL for the default profile */
    bool x11;
    size_t argc;
    const char *argv[RBT_CK_RUN_ARGV];
    char base[PATH_MAX];
    char home[PATH_MAX];
    char user_dir[PATH_MAX];
    char env[5][PATH_MAX + 32];
} rbt_ck_run_plan_t;

static int rbt_ck_plan_push(rbt_ck_run_plan_t *plan, const char *arg) {
    if (plan->argc + 1u >= RBT_CK_RUN_ARGV) {
        return -1;
    }
    plan->argv[plan->argc++] = arg;
    plan->argv[plan->argc] = NULL;
    return 0;
}

/*
 * Canonical home directory: $HOME, or this user's /etc/passwd entry when a
 * minimal init left HOME unset. Reads the file directly because the agent may
 * be linked statically, where getpwuid() depends on loadable NSS modules.
 */
static int rbt_ck_home(char out[PATH_MAX]) {
    const char *home = getenv("HOME");
    const struct passwd *pw;
    FILE *f;
    int rc = -1;

    if (home && home[0]) {
        return home[0] == '/' && realpath(home, out) ? 0 : -1;
    }
    f = fopen("/etc/passwd", "re");
    if (!f) {
        return -1;
    }
    while ((pw = fgetpwent(f)) != NULL) {
        if (pw->pw_uid == geteuid()) {
            rc = pw->pw_dir && pw->pw_dir[0] == '/' && realpath(pw->pw_dir, out) ? 0 : -1;
            break;
        }
    }
    (void)fclose(f);
    return rc;
}

static int rbt_ck_plan_profile(rbt_ck_run_plan_t *plan) {
    static const char *const vars[5][2] = {
        { "HOME", "" },
        { "XDG_CONFIG_HOME", "/config" },
        { "XDG_CACHE_HOME", "/cache" },
        { "XDG_DATA_HOME", "/data" },
        { "XDG_STATE_HOME", "/.local/state" }
    };
    const char *user_dir = getenv("FLATPAK_USER_DIR");
    const char *data = getenv("XDG_DATA_HOME");
    const char *root;
    char base[PATH_MAX];
    char home[PATH_MAX];
    size_t i;
    int n;

    if (rbt_ck_home(base) != 0) {
        return -1;
    }
    root = strcmp(base, "/") == 0 ? "" : base;
    n = snprintf(home, sizeof(home), "%s/.var/rbt-profiles/%s/%s",
                 root, plan->app_id, plan->profile);
    if (n < 0 || (size_t)n >= sizeof(home)) {
        return -1;
    }

    /* Changing HOME must not hide the user's installed applications. */
    if (user_dir && user_dir[0]) {
        n = snprintf(plan->user_dir, sizeof(plan->user_dir), "%s", user_dir);
    } else if (data && data[0] == '/') {
        n = snprintf(plan->user_dir, sizeof(plan->user_dir), "%s/flatpak", data);
    } else {
        n = snprintf(plan->user_dir, sizeof(plan->user_dir), "%s/.local/share/flatpak", root);
    }
    if (n < 0 || (size_t)n >= sizeof(plan->user_dir)) {
        return -1;
    }

    for (i = 0; i < 5u; i++) {
        n = snprintf(plan->env[i], sizeof(plan->env[i]), "--env=%s=%s/.var/app/%s%s",
                     vars[i][0], home, plan->app_id, vars[i][1]);
        if (n < 0 || (size_t)n >= sizeof(plan->env[i]) ||
            rbt_ck_plan_push(plan, plan->env[i]) != 0) {
            return -1;
        }
    }
    memcpy(plan->base, base, strlen(base) + 1u);
    memcpy(plan->home, home, strlen(home) + 1u);
    return 0;
}

/* Computes paths and argv only; creates nothing. */
static int rbt_ck_plan_run(rbt_ck_run_plan_t *plan, const char *app_id,
                           const char *profile) {
    const char *display = getenv("DISPLAY");
    const bool x11 = display && strcmp(display, ":0") == 0;
    const char *const fixed[] = {
        "flatpak", "run", "--share=ipc",
        /* The reset drops every inherited grant, so it must precede ours. */
        profile ? "--nofilesystem=host:reset" : NULL,
        profile ? "--filesystem=/run/rbt/wayland-0" : "--filesystem=/run/rbt:rw",
        "--socket=wayland",
        x11 ? "--socket=x11" : NULL,
        /* The first refuses a manifest's direct bus, the second the proxy. */
        profile ? "--nosocket=session-bus" : NULL,
        profile ? "--no-session-bus" : NULL,
        "--env=XDG_RUNTIME_DIR=/run/rbt",
        "--env=WAYLAND_DISPLAY=wayland-0",
        profile ? "--env=DBUS_SESSION_BUS_ADDRESS=" RBT_CK_NO_BUS
                : "--env=DBUS_SESSION_BUS_ADDRESS=" RBT_CK_SHARED_BUS,
        x11 ? "--env=GDK_BACKEND=wayland,x11" : "--env=GDK_BACKEND=wayland",
        "--env=GSK_RENDERER=cairo",
        "--env=LIBGL_ALWAYS_SOFTWARE=1",
        "--env=GSETTINGS_BACKEND=memory",
        "--env=LANG=C.UTF-8",
        "--env=LC_ALL=C.UTF-8",
        "--env=GTK_USE_PORTAL=0",
        "--env=ADW_DISABLE_PORTAL=1"
    };
    size_t i;

    memset(plan, 0, sizeof(*plan));
    plan->app_id = app_id;
    plan->profile = profile;
    plan->x11 = x11;
    for (i = 0; i < sizeof(fixed) / sizeof(fixed[0]); i++) {
        if (fixed[i] && rbt_ck_plan_push(plan, fixed[i]) != 0) {
            return -1;
        }
    }
    if (profile && rbt_ck_plan_profile(plan) != 0) {
        return -1;
    }
    if (rbt_ck_plan_push(plan, app_id) != 0) {
        return -1;
    }
    if (strcmp(app_id, "org.gimp.GIMP") == 0 &&
        rbt_ck_plan_push(plan, "--no-splash") != 0) {
        return -1;
    }
    return 0;
}

/* Open or create one directory, refusing symlinks and paths others can alter. */
static int rbt_ck_private_dir(int parent, const char *name) {
    struct stat st;
    int fd;

    if (mkdirat(parent, name, 0700) != 0 && errno != EEXIST) {
        return -1;
    }
    fd = openat(parent, name, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (fd < 0) {
        return -1;
    }
    if (fstat(fd, &st) != 0 || st.st_uid != geteuid() || (st.st_mode & 0022) != 0) {
        close(fd);
        return -1;
    }
    return fd;
}

static int rbt_ck_create_profile(const rbt_ck_run_plan_t *plan) {
    const char *const chain[] = {
        ".var", "rbt-profiles", plan->app_id, plan->profile, ".var", "app", plan->app_id
    };
    static const char *const leaves[] = { "config", "cache", "data" };
    size_t i;
    int next;
    int fd = open(plan->base, O_RDONLY | O_DIRECTORY | O_CLOEXEC);

    for (i = 0; fd >= 0 && i < sizeof(chain) / sizeof(chain[0]); i++) {
        next = rbt_ck_private_dir(fd, chain[i]);
        close(fd);
        fd = next;
    }
    if (fd < 0) {
        return -1;
    }
    for (i = 0; i < sizeof(leaves) / sizeof(leaves[0]); i++) {
        next = rbt_ck_private_dir(fd, leaves[i]);
        if (next < 0) {
            close(fd);
            return -1;
        }
        close(next);
    }
    next = rbt_ck_private_dir(fd, ".local");
    close(fd);
    if (next < 0) {
        return -1;
    }
    fd = rbt_ck_private_dir(next, "state");
    close(next);
    if (fd < 0) {
        return -1;
    }
    close(fd);
    return 0;
}

static int rbt_ck_report(int fd, int64_t value) {
    ssize_t n;
    /* Smaller than PIPE_BUF, so a pipe write is all or nothing. */
    do {
        n = write(fd, &value, sizeof(value));
    } while (n < 0 && errno == EINTR);
    return n == (ssize_t)sizeof(value) ? 0 : -1;
}

/* Grandchild stdio, environment and exec. Returns only on failure. */
static void rbt_ck_exec_plan(const rbt_ck_run_plan_t *plan) {
    int devnull;

    if (setsid() < 0) {
        return;
    }
    devnull = open("/dev/null", O_RDWR);
    if (devnull < 0 ||
        dup2(devnull, STDIN_FILENO) < 0 ||
        dup2(devnull, STDOUT_FILENO) < 0 ||
        dup2(devnull, STDERR_FILENO) < 0) {
        return;
    }
    if (devnull > STDERR_FILENO) {
        (void)close(devnull);
    }
    if (setenv("WAYLAND_DISPLAY", "wayland-0", 1) != 0 ||
        setenv("XDG_RUNTIME_DIR", "/run/rbt", 1) != 0 ||
        setenv("DBUS_SESSION_BUS_ADDRESS",
               plan->profile ? RBT_CK_NO_BUS : RBT_CK_SHARED_BUS, 1) != 0 ||
        setenv("GDK_BACKEND", plan->x11 ? "wayland,x11" : "wayland", 1) != 0 ||
        setenv("GSK_RENDERER", "cairo", 1) != 0 ||
        setenv("LIBGL_ALWAYS_SOFTWARE", "1", 1) != 0) {
        return;
    }
    /* Inherited XDG homes would point an app's xdg-* grants at shared state. */
    if (plan->profile &&
        (setenv("HOME", plan->home, 1) != 0 ||
         setenv("FLATPAK_USER_DIR", plan->user_dir, 1) != 0 ||
         unsetenv("XDG_CONFIG_HOME") != 0 ||
         unsetenv("XDG_CACHE_HOME") != 0 ||
         unsetenv("XDG_DATA_HOME") != 0 ||
         unsetenv("XDG_STATE_HOME") != 0)) {
        return;
    }
    /* Safe cast required by POSIX execvp signature. */
    (void)execvp(plan->argv[0], (char *const *)plan->argv);
}

/*
 * Detached double-fork launcher for flatpak-run:
 *   - Detaches stdio to /dev/null and calls setsid().
 *   - The grandchild reports its PID over a CLOEXEC pipe, then an errno if
 *     setup or execvp() fails. EOF after exactly one record means exec worked.
 *   - Immediately reaps the intermediate child so zero zombies accumulate.
 */
static int rbt_ck_spawn_detached(const rbt_ck_run_plan_t *plan, pid_t *pid_out) {
    int pfd[2];
    pid_t mid;
    int64_t records[2] = { -1, 0 };
    size_t off = 0u;
    bool read_ok = true;

    if (!pid_out || !plan->argv[0] || strcmp(plan->argv[0], "flatpak") != 0) {
        return -1;
    }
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

        (void)close(pfd[0]);
        child = fork();
        if (child == 0) {
            /* Keep the report pipe clear of the stdio descriptors. */
            int report = fcntl(pfd[1], F_DUPFD_CLOEXEC, STDERR_FILENO + 1);
            if (report < 0) {
                _exit(125);
            }
            (void)close(pfd[1]);
            if (rbt_ck_report(report, (int64_t)getpid()) != 0) {
                _exit(125);
            }
            rbt_ck_exec_plan(plan);
            (void)rbt_ck_report(report, (int64_t)errno);
            _exit(127);
        }
        _exit(child > 0 ? 0 : 127);
    }

    (void)close(pfd[1]);
    while (off < sizeof(records)) {
        ssize_t got = read(pfd[0], (uint8_t *)records + off, sizeof(records) - off);
        if (got < 0 && errno == EINTR) {
            continue;
        }
        if (got < 0) {
            read_ok = false;
        }
        if (got <= 0) {
            break;
        }
        off += (size_t)got;
    }
    (void)close(pfd[0]);

    while (waitpid(mid, NULL, 0) < 0) {
        if (errno != EINTR) {
            return -1;
        }
    }
    if (!read_ok || off != sizeof(records[0]) || records[0] <= 0) {
        return -1;
    }
    *pid_out = (pid_t)records[0];
    return 0;
}

/* ---------- Request dispatcher ---------- */

/* A build belongs to one persistent host connection. Only stdin and stdout
 * cross the container boundary. No source name becomes a guest filesystem
 * path, a mount option, an environment value or part of Podman's argv. */
typedef struct {
    FILE *source;
    unsigned files;
    char *artifact;
    size_t remaining;
    size_t offset;
} rbt_build_t;

static void rbt_build_close(rbt_build_t *b) {
    if (b->source) fclose(b->source);
    free(b->artifact);
    *b = (rbt_build_t){0};
}

static int rbt_build_error(rbt_build_t *b, uint16_t *type, char *buf, size_t cap,
                           const char *reason) {
    if (b) rbt_build_close(b);
    *type = RBT_CTL_RESP_ERR;
    return snprintf(buf, cap, "{\"ok\":false,\"error\":\"%s\"}", reason);
}

static bool rbt_build_name(const char *name) {
    bool first = true;
    if (strlen(name) > 250u || strstr(name, "..") || strcmp(name, "app.elf") == 0)
        return false;
    for (; *name; name++) {
        if (!rbt_ck_is_alnum((unsigned char)*name) && *name != '_' &&
            (first || (*name != '/' && *name != '-' && *name != '.'))) return false;
        first = *name == '/';
    }
    return !first;
}

static int rbt_build_transfer(rbt_build_t *b, const rbt_ck_req_t *req,
                              uint16_t *type, char *buf, size_t cap) {
    const char *op = req->arg;
    if (!b || req->seen_tail || req->seen_profile)
        return rbt_build_error(b, type, buf, cap, "invalid_build_operation");
    *type = RBT_CTL_RESP_OK;
    if (strcmp(op, "begin") == 0) {
        rbt_build_close(b);
        b->source = tmpfile();
        if (!b->source || fcntl(fileno(b->source), F_SETFD, FD_CLOEXEC) < 0)
            return rbt_build_error(b, type, buf, cap, "build_storage_error");
    } else if (strcmp(op, "end") == 0) {
        rbt_build_close(b);
    } else if (b->source && strncmp(op, "file:", 5u) == 0 && rbt_build_name(op + 5)) {
        if (b->files >= 4096u || fprintf(b->source, "%s%s\n", b->files ? "\n" : "", op + 5) < 0)
            return rbt_build_error(b, type, buf, cap, "build_file_limit");
        b->files++;
    } else if (b->source && b->files && strncmp(op, "data:", 5u) == 0) {
        size_t n = strlen(op + 5);
        if (!n || n % 2u || strspn(op + 5, "0123456789abcdef") != n ||
            n / 2u > RBT_BUILD_LIMIT - b->offset)
            return rbt_build_error(b, type, buf, cap, "invalid_build_data");
        if (fwrite(op + 5, 1u, n, b->source) != n)
            return rbt_build_error(b, type, buf, cap, "build_storage_error");
        b->offset += n / 2u;
    } else if (b->remaining && strcmp(op, "read") == 0) {
        static const char hex[] = "0123456789abcdef";
        size_t n = b->remaining < 16384u ? b->remaining : 16384u;
        size_t pos = (size_t)snprintf(buf, cap, "{\"ok\":true,\"output\":\"");
        if (pos + n * 2u + 3u > cap)
            return rbt_build_error(b, type, buf, cap, "output_too_large");
        for (size_t i = 0; i < n; i++) {
            unsigned char v = (unsigned char)b->artifact[b->offset++];
            buf[pos++] = hex[v >> 4];
            buf[pos++] = hex[v & 15u];
        }
        b->remaining -= n;
        if (!b->remaining) rbt_build_close(b);
        memcpy(buf + pos, "\"}", 3u);
        return (int)pos + 2;
    } else {
        return rbt_build_error(b, type, buf, cap, "invalid_build_operation");
    }
    return snprintf(buf, cap, "{\"ok\":true}");
}

static int rbt_ck_dispatch(rbt_build_t *build, const uint8_t *payload, size_t len, bool dry_run,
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

    bool building = strcmp(req.verb, "podman-build") == 0;
    if (building && !dry_run && strcmp(req.arg, "run") != 0)
        return rbt_build_transfer(build, &req, resp_type_out, resp_buf, resp_cap);

    kind = rbt_ck_build_argv(&req, argv, &argc, &err);
    if (kind < 0) {
        int n = snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"%s\"}",
                         err ? err : "rejected");
        *resp_type_out = RBT_CTL_RESP_ERR;
        return n;
    }

    if (kind == 2) {
        static const char health_json[] =
            "{\"ok\":true,\"agent\":\"rbt-system-linux-agent\",\"verbs\":["
            "\"podman-build\","
            "\"health\",\"podman-ps\",\"podman-logs\",\"podman-restart\","
            "\"podman-nix-fetch\",\"flatpak-list\",\"flatpak-info\",\"flatpak-run\","
            "\"flatpak-search\",\"flatpak-install\",\"flatpak-install-start\","
            "\"flatpak-install-progress\",\"flatpak-uninstall\",\"flatpak-update\"]}";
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
                            "{\"ok\":true,\"dry_run\":true,\"verb\":\"flatpak-install-progress\"}");
        }
        return rbt_ck_install_snapshot(resp_buf, resp_cap, resp_type_out);
    }

    /* A default-profile dry run keeps reporting the short validated argv. */
    if (strcmp(req.verb, "flatpak-run") == 0 && (!dry_run || req.seen_profile)) {
        rbt_ck_run_plan_t plan;
        pid_t child_pid = -1;
        size_t pos;
        int n;

        if (rbt_ck_plan_run(&plan, req.arg, req.seen_profile ? req.profile : NULL) != 0 ||
            (!dry_run && req.seen_profile && rbt_ck_create_profile(&plan) != 0)) {
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"%s\"}",
                            req.seen_profile ? "profile_state_unavailable" : "spawn_failed");
        }
        if (dry_run) {
            n = rbt_ck_format_argv_json(resp_buf, resp_cap, plan.argv, plan.argc);
            if (n < 0) {
                *resp_type_out = RBT_CTL_RESP_ERR;
                return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"format_failed\"}");
            }
            *resp_type_out = RBT_CTL_RESP_OK;
            return n;
        }
        if (rbt_ck_spawn_detached(&plan, &child_pid) != 0) {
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
        /* The validated profile alphabet needs no JSON escaping. */
        n = snprintf(resp_buf + pos, resp_cap - pos, "\",\"pid\":%ld%s%s%s}", (long)child_pid,
                     req.seen_profile ? ",\"profile\":\"" : "", req.profile,
                     req.seen_profile ? "\"" : "");
        if (n < 0 || pos + (size_t)n >= resp_cap) {
            return -1;
        }
        pos += (size_t)n;
        *resp_type_out = RBT_CTL_RESP_OK;
        return (int)pos;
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
        n = snprintf(resp_buf, resp_cap, "{\"ok\":true,\"verb\":\"flatpak-install-start\",\"progress_type\":%u,\"app_id\":\"",
                     RBT_CTL_INSTALL_PROGRESS);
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
        if (building && (!build || !build->source || !build->files ||
                         fputc('\n', build->source) == EOF || fseek(build->source, 0, SEEK_SET) != 0))
            return rbt_build_error(build, resp_type_out, resp_buf, resp_cap, "build_not_ready");
        size_t out_cap = building ? RBT_BUILD_LIMIT + 2u : RBT_CK_MAX_OUT_BYTES;
        char *cmd_out = (char *)malloc(out_cap);
        char *cmd_err = (char *)malloc(RBT_CK_MAX_ERR_BYTES);
        size_t err_len = 0u;
        int exit_code = -1;
        int out_len;
        const char *report_buf;
        size_t report_len;
        size_t pos = 0u;
        int n;

        if (!cmd_out || !cmd_err) {
            if (building) rbt_build_close(build);
            free(cmd_out);
            free(cmd_err);
            *resp_type_out = RBT_CTL_RESP_ERR;
            return snprintf(resp_buf, resp_cap, "{\"ok\":false,\"error\":\"oom\"}");
        }
        out_len = rbt_ck_exec_argv(argv, building ? fileno(build->source) : -1,
                                   cmd_out, out_cap, cmd_err, RBT_CK_MAX_ERR_BYTES,
                                   &err_len, &exit_code);
        if (building) {
            rbt_build_close(build);
            if (out_len >= 0 && exit_code == 0) {
                free(cmd_err);
                if (out_len < 64 || (size_t)out_len > RBT_BUILD_LIMIT ||
                    memcmp(cmd_out, "\177ELF\2\1\1", 7u) != 0) {
                    free(cmd_out);
                    return rbt_build_error(build, resp_type_out, resp_buf, resp_cap, "invalid_artifact");
                }
                build->artifact = cmd_out;
                build->remaining = (size_t)out_len;
                *resp_type_out = RBT_CTL_RESP_OK;
                return snprintf(resp_buf, resp_cap, "{\"ok\":true,\"size\":%d}", out_len);
            }
            /* Never serialize partial binary stdout into a diagnostic. */
            if (out_len > 0) out_len = 0;
        }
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

int rbt_ck_handle_request_json(const uint8_t *payload, size_t len, bool dry_run,
                               uint16_t *resp_type_out, char *resp_buf, size_t resp_cap) {
    return rbt_ck_dispatch(NULL, payload, len, dry_run, resp_type_out, resp_buf, resp_cap);
}

/* ---------- VirGL / Gpu/1 3D forwarding & PCM audio state ---------- */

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

void rbt_ck_gpu_init(rbt_ck_gpu_state_t *st,
                     rbt_ck_gpu_submit_cb on_submit3d,
                     rbt_ck_gpu_present_cb on_present,
                     rbt_ck_gpu_destroy_cb on_destroy,
                     void *backend_ctx) {
    size_t i;
    if (!st) {
        return;
    }
    memset(st, 0, sizeof(*st));
    for (i = 0; i < RBT_GPU_SLOTS_PER_CLIENT; i++) {
        /* Start generation at 1 so first allocated handle is 0x10+slot (always nonzero). */
        st->slots[i].generation = 1u;
    }
    st->next_device_id = 3u;
    st->on_submit3d = on_submit3d;
    st->on_present = on_present;
    st->on_destroy = on_destroy;
    st->backend_ctx = backend_ctx;
}

static rbt_ck_gpu_slot_t *rbt_ck_gpu_resolve(rbt_ck_gpu_state_t *st, uint32_t handle) {
    uint32_t idx;
    rbt_ck_gpu_slot_t *slot;
    if (!st || handle == 0u || (handle >> 28) != 0u) {
        return NULL;
    }
    idx = handle & (RBT_GPU_SLOTS_PER_CLIENT - 1u);
    slot = &st->slots[idx];
    if (!slot->live || slot->generation == 0u) {
        return NULL;
    }
    if (rbt_gpu_handle_of(idx, slot->generation) != handle) {
        return NULL;
    }
    return slot;
}

static uint32_t rbt_ck_gpu_next_fence(rbt_ck_gpu_state_t *st) {
    uint32_t next = (st->next_fence >= 0xFFFFFFFFu) ? 1u : (st->next_fence + 1u);
    st->next_fence = next;
    return next;
}

static int rbt_ck_gpu_handle_frame(rbt_ck_gpu_state_t *st,
                                   uint16_t msg_type,
                                   const uint8_t *payload, size_t len,
                                   uint8_t out[RBT_GPU_RESP_SIZE],
                                   const char **err_out) {
    if (!st || !out) {
        if (err_out) {
            *err_out = "invalid_gpu_state";
        }
        return -1;
    }

    switch (msg_type) {
    case RBT_CTL_GPU_RESOURCE_CREATE: {
        rbt_gpu_create_req_t req;
        size_t i;
        size_t free_idx = RBT_GPU_SLOTS_PER_CLIENT;
        size_t exhausted = 0u;
        rbt_ck_gpu_slot_t *slot;
        uint32_t gen;
        uint32_t handle;

        if (rbt_gpu_decode_create_req(payload, len, &req) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_gpu_create_req";
            }
            return -1;
        }
        if (st->next_device_id >= 0x7FFFFFFFu) {
            if (err_out) {
                *err_out = "gpu_gen_exhausted";
            }
            return -1;
        }
        for (i = 0; i < RBT_GPU_SLOTS_PER_CLIENT; i++) {
            if (!st->slots[i].live) {
                if (st->slots[i].generation >= RBT_GPU_MAX_GENERATION) {
                    exhausted++;
                } else if (free_idx == RBT_GPU_SLOTS_PER_CLIENT) {
                    free_idx = i;
                }
            }
        }
        if (free_idx == RBT_GPU_SLOTS_PER_CLIENT) {
            if (err_out) {
                *err_out = (exhausted == RBT_GPU_SLOTS_PER_CLIENT)
                               ? "gpu_gen_exhausted"
                               : "gpu_table_full";
            }
            return -1;
        }
        slot = &st->slots[free_idx];
        gen = slot->generation + 1u;
        slot->live = true;
        slot->generation = gen;
        slot->device_id = st->next_device_id++;
        slot->target = req.target;
        slot->format = req.format;
        slot->bind = req.bind;
        slot->width = req.width;
        slot->height = req.height;
        slot->byte_size = req.byte_size;
        slot->acquire_fence = 0u;
        st->live_resources++;
        handle = rbt_gpu_handle_of((uint32_t)free_idx, gen);
        return (rbt_gpu_encode_resp(out, handle, 0u) == RBT_PROTO_OK) ? 0 : -1;
    }

    case RBT_CTL_GPU_RESOURCE_DESTROY: {
        uint32_t handle = 0u;
        rbt_ck_gpu_slot_t *slot;
        uint32_t dev_id;
        uint32_t next_gen;

        if (rbt_gpu_decode_destroy_req(payload, len, &handle) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_gpu_handle";
            }
            return -1;
        }
        slot = rbt_ck_gpu_resolve(st, handle);
        if (!slot) {
            if (err_out) {
                *err_out = "unknown_gpu_handle";
            }
            return -1;
        }
        dev_id = slot->device_id;
        next_gen = (slot->generation < RBT_GPU_MAX_GENERATION)
                       ? (slot->generation + 1u)
                       : slot->generation;
        slot->live = false;
        slot->generation = next_gen;
        slot->device_id = 0u;
        slot->target = 0u;
        slot->format = 0u;
        slot->bind = 0u;
        slot->width = 0u;
        slot->height = 0u;
        slot->byte_size = 0u;
        slot->acquire_fence = 0u;
        st->live_resources--;
        if (st->on_destroy) {
            st->on_destroy(dev_id, st->backend_ctx);
        }
        return (rbt_gpu_encode_resp(out, handle, 0u) == RBT_PROTO_OK) ? 0 : -1;
    }

    case RBT_CTL_GPU_SUBMIT_3D: {
        rbt_gpu_submit3d_hdr_t hdr;
        rbt_ck_gpu_slot_t *target;
        rbt_ck_gpu_slot_t *verts;
        size_t word_count;
        uint32_t *in_words;
        uint32_t *out_words;
        uint32_t client_ids[RBT_GPU_SLOTS_PER_CLIENT];
        uint32_t device_ids[RBT_GPU_SLOTS_PER_CLIENT];
        size_t res_count = 0u;
        size_t i;
        int rc;

        if (rbt_gpu_decode_submit3d_hdr(payload, len, &hdr) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_gpu_submit3d";
            }
            return -1;
        }
        target = rbt_ck_gpu_resolve(st, hdr.target_handle);
        verts = rbt_ck_gpu_resolve(st, hdr.vertex_handle);
        if (!target || !verts) {
            if (err_out) {
                *err_out = "unknown_gpu_handle";
            }
            return -1;
        }
        if (target->target != RBT_GPU_TARGET_TEX2D ||
            (target->bind & RBT_GPU_BIND_RENDER_TARGET) == 0u ||
            verts->target != RBT_GPU_TARGET_BUFFER ||
            (verts->bind & RBT_GPU_BIND_VERTEX_BUFFER) == 0u) {
            if (err_out) {
                *err_out = "invalid_gpu_bind";
            }
            return -1;
        }

        word_count = (size_t)hdr.stream_bytes / 4u;
        in_words = (uint32_t *)malloc(word_count * sizeof(uint32_t));
        out_words = (uint32_t *)malloc(word_count * sizeof(uint32_t));
        if (!in_words || !out_words) {
            free(in_words);
            free(out_words);
            if (err_out) {
                *err_out = "oom";
            }
            return -1;
        }
        for (i = 0; i < word_count; i++) {
            in_words[i] = rbt_get_le32(payload + RBT_GPU_SUBMIT_3D_HDR_SIZE + i * 4u);
        }
        for (i = 0; i < RBT_GPU_SLOTS_PER_CLIENT; i++) {
            if (st->slots[i].live) {
                client_ids[res_count] = rbt_gpu_handle_of((uint32_t)i, st->slots[i].generation);
                device_ids[res_count] = st->slots[i].device_id;
                res_count++;
            }
        }
        rc = rbt_gpu_validate_virgl_stream(in_words, word_count,
                                           client_ids, device_ids, res_count,
                                           out_words);
        free(in_words);
        if (rc != RBT_PROTO_OK) {
            free(out_words);
            if (err_out) {
                *err_out = (rc == RBT_PROTO_ERR_BAD_OPCODE) ? "invalid_virgl_opcode" :
                           (rc == RBT_PROTO_ERR_BAD_HANDLE) ? "unknown_gpu_handle" :
                           (rc == RBT_PROTO_ERR_BAD_OBJECT) ? "invalid_virgl_object" :
                           (rc == RBT_PROTO_ERR_BAD_BOUNDS) ? "invalid_virgl_bounds" :
                           "invalid_virgl_stream";
            }
            return -1;
        }
        if (st->on_submit3d) {
            if (st->on_submit3d(&hdr, target->device_id, verts->device_id,
                                out_words, word_count, st->backend_ctx) != 0) {
                free(out_words);
                if (err_out) {
                    *err_out = "gpu_backend_error";
                }
                return -1;
            }
        }
        free(out_words);
        st->submit_count++;
        st->last_submit_words = (uint32_t)word_count;
        return (rbt_gpu_encode_resp(out, hdr.target_handle, 0u) == RBT_PROTO_OK) ? 0 : -1;
    }

    case RBT_CTL_GPU_PRESENT: {
        rbt_gpu_present_req_t req;
        rbt_ck_gpu_slot_t *slot;
        uint32_t fence;

        if (rbt_gpu_decode_present_req(payload, len, &req) != RBT_PROTO_OK) {
            if (err_out) {
                *err_out = "invalid_gpu_present_req";
            }
            return -1;
        }
        slot = rbt_ck_gpu_resolve(st, req.handle);
        if (!slot) {
            if (err_out) {
                *err_out = "unknown_gpu_handle";
            }
            return -1;
        }
        if (slot->target != RBT_GPU_TARGET_TEX2D) {
            if (err_out) {
                *err_out = "invalid_gpu_bind";
            }
            return -1;
        }
        if (req.format != slot->format || slot->format == RBT_GPU_FMT_DEPTH32F) {
            if (err_out) {
                *err_out = "invalid_gpu_format";
            }
            return -1;
        }
        if ((uint64_t)req.offset + (uint64_t)req.length > (uint64_t)slot->byte_size ||
            (uint64_t)req.stride < (uint64_t)slot->width * 4u ||
            (uint64_t)req.stride * (uint64_t)slot->height > (uint64_t)req.length) {
            if (err_out) {
                *err_out = "invalid_gpu_bounds";
            }
            return -1;
        }
        fence = rbt_ck_gpu_next_fence(st);
        if (st->on_present) {
            if (st->on_present(&req, slot->device_id, fence, st->backend_ctx) != 0) {
                if (err_out) {
                    *err_out = "gpu_backend_error";
                }
                return -1;
            }
        }
        slot->acquire_fence = fence;
        st->present_count++;
        st->last_present_handle = req.handle;
        st->last_fence = fence;
        return (rbt_gpu_encode_resp(out, req.handle, fence) == RBT_PROTO_OK) ? 0 : -1;
    }

    default:
        if (err_out) {
            *err_out = "unsupported_gpu_msg_type";
        }
        return -1;
    }
}

void rbt_ck_audio_init(rbt_ck_audio_state_t *st,
                       rbt_ck_audio_sink_cb sink_cb,
                       void *sink_ctx) {
    if (!st) {
        return;
    }
    memset(st, 0, sizeof(*st));
    st->sink_cb = sink_cb;
    st->sink_ctx = sink_ctx;
}

static int rbt_ck_audio_handle_frame(rbt_ck_audio_state_t *st,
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

static int rbt_ck_serve_frame(rbt_build_t *build, int fd, bool dry_run,
                            rbt_ck_gpu_state_t *gpu,
                            rbt_ck_audio_state_t *audio) {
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

    if (req_type == RBT_CTL_GPU_RESOURCE_CREATE ||
        req_type == RBT_CTL_GPU_RESOURCE_DESTROY ||
        req_type == RBT_CTL_GPU_SUBMIT_3D ||
        req_type == RBT_CTL_GPU_PRESENT) {
        uint8_t gpu_resp[RBT_GPU_RESP_SIZE];
        const char *err = NULL;
        if (!gpu || rbt_ck_gpu_handle_frame(gpu, req_type, req_payload, req_len,
                                            gpu_resp, &err) != 0) {
            char err_buf[128];
            int n = snprintf(err_buf, sizeof(err_buf), "{\"ok\":false,\"error\":\"%s\"}",
                             err ? err : "gpu_unavailable");
            free(req_payload);
            return (n > 0) ? rbt_ck_send_frame(fd, RBT_CTL_RESP_ERR, err_buf, (uint32_t)n) : -1;
        }
        free(req_payload);
        return rbt_ck_send_frame(fd, RBT_CTL_RESP_OK, gpu_resp, sizeof(gpu_resp));
    }

    if (req_type == RBT_CTL_AUDIO_PCM_SUBMIT ||
        req_type == RBT_CTL_AUDIO_PCM_DRAIN) {
        uint8_t audio_resp[RBT_AUDIO_STATUS_RESP_SIZE];
        const char *err = NULL;
        if (!audio || rbt_ck_audio_handle_frame(audio, req_type, req_payload, req_len,
                                                audio_resp, &err) != 0) {
            char err_buf[128];
            int n = snprintf(err_buf, sizeof(err_buf), "{\"ok\":false,\"error\":\"%s\"}",
                             err ? err : "audio_unavailable");
            free(req_payload);
            return (n > 0) ? rbt_ck_send_frame(fd, RBT_CTL_RESP_ERR, err_buf, (uint32_t)n) : -1;
        }
        free(req_payload);
        return rbt_ck_send_frame(fd, RBT_CTL_RESP_OK, audio_resp, sizeof(audio_resp));
    }

    resp_buf = (char *)malloc(RBT_CTL_MAX_PAYLOAD);
    if (!resp_buf) {
        free(req_payload);
        return -1;
    }

    if (req_type != RBT_CTL_SYSTEM_LINUX_REQUEST) {
        resp_len = snprintf(resp_buf, RBT_CTL_MAX_PAYLOAD,
                            "{\"ok\":false,\"error\":\"invalid_msg_type\"}");
        resp_type = RBT_CTL_RESP_ERR;
    } else {
        resp_len = rbt_ck_dispatch(build, req_payload, req_len, dry_run,
                                   &resp_type, resp_buf, RBT_CTL_MAX_PAYLOAD);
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

int rbt_ck_serve_one_fd_ctx(int fd, bool dry_run,
                            rbt_ck_gpu_state_t *gpu, rbt_ck_audio_state_t *audio) {
    return rbt_ck_serve_frame(NULL, fd, dry_run, gpu, audio);
}

int rbt_ck_serve_one_fd(int fd, bool dry_run) {
    return rbt_ck_serve_one_fd_ctx(fd, dry_run, NULL, NULL);
}

int rbt_ck_serve_stream_fd_ctx(int fd, bool dry_run, bool once,
                               rbt_ck_gpu_state_t *gpu,
                               rbt_ck_audio_state_t *audio) {
    rbt_build_t build = {0};
    int rc;
    do {
        rc = rbt_ck_wait_input(fd, true);
        if (rc == 0) rc = rbt_ck_serve_frame(&build, fd, dry_run, gpu, audio);
    } while (rc == 0 && !once);
    rbt_build_close(&build);
    return rc;
}

int rbt_ck_serve_stream_fd(int fd, bool dry_run, bool once) {
    rbt_ck_gpu_state_t gpu;
    rbt_ck_audio_state_t audio;
    rbt_ck_gpu_init(&gpu, NULL, NULL, NULL, NULL);
    rbt_ck_audio_init(&audio, NULL, NULL);
    return rbt_ck_serve_stream_fd_ctx(fd, dry_run, once, &gpu, &audio);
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
    opts->vsock_port = RBT_SYSTEM_LINUX_VSOCK_PORT;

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
                fprintf(stderr, "rbt-system-linux-agent: vsock connect host:%u failed: %s\n",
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
        fprintf(stderr, "rbt-system-linux-agent: listen failed: %s\n", strerror(errno));
        return 1;
    }

    for (;;) {
        if (rbt_ck_wait_input(listen_fd, false) != 0) {
            close(listen_fd);
            if (opts.host_unix) (void)unlink(opts.host_unix);
            return 1;
        }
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
        rc = opts.host_unix && !opts.once
                 ? rbt_ck_serve_stream_fd(client_fd, opts.dry_run, false)
                 : rbt_ck_serve_one_fd(client_fd, opts.dry_run);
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
