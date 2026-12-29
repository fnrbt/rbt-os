/*
 * rbt_wl_paste.h — opt-in wl_data_device text clipboard for rbt_wl_shim.c.
 *
 * Not standalone: the shim includes it under RBT_WL_PASTE, after its fd queue
 * helpers. A connection uses it only if RBT_PORTAL_SOCKET names the guest's
 * private portal socket.
 *
 * Only a host key press moves text. Ctrl+C lets the client's next set_selection
 * with that key's serial be read once and sent as a portal SET. Ctrl+V starts a
 * portal GET and announces an offer that says nothing about the clipboard; one
 * receive on it gets the text the host approved. The host still authenticates
 * focus and picks the text; the checks here only fail closed earlier.
 *
 * Data offers live entirely in the shim: the host never sees their IDs.
 */
#ifndef RBT_WL_PASTE_H
#define RBT_WL_PASTE_H

#include <time.h>

#define RBT_WL_PASTE_MIME      "text/plain;charset=utf-8"
#define RBT_WL_PASTE_PREFIX    "{\"mime\":\"" RBT_WL_PASTE_MIME "\",\"data\":\""
#define RBT_WL_PASTE_MAX_SET   32700u
#define RBT_WL_PASTE_MAX_GET   65536u
#define RBT_WL_PASTE_MAX_REPLY (6u * RBT_WL_PASTE_MAX_GET + 64u) /* all \u00xx */
#define RBT_WL_PASTE_ARM_MS    2000
#define RBT_WL_PASTE_LOCAL_MS  5000  /* client pipe I/O, or an unclaimed text */
#define RBT_WL_PASTE_SET_MS    10000
#define RBT_WL_PASTE_GET_MS    37000 /* just over the portal's own 35 s */
#define RBT_WL_PASTE_MAX_OBJS  160u
#define RBT_WL_PASTE_NFDS      3u

/* libwayland requires server IDs to be allocated in sequence, without gaps. */
#define RBT_WL_PASTE_ID_FIRST  0xFF000000u
#define RBT_WL_PASTE_ID_END    0xFFF00000u

/* Per-object flags; their meaning depends on the kind. */
#define RBT_WL_PASTE_SRC_TEXT      0x01u
#define RBT_WL_PASTE_SRC_SENSITIVE 0x02u
#define RBT_WL_PASTE_SRC_REFUSED   0x04u /* drag source, or already read once */
#define RBT_WL_PASTE_SURF_MAPPED   0x01u
#define RBT_WL_PASTE_SURF_ATTACH   0x02u /* pending buffer */
#define RBT_WL_PASTE_SURF_DETACH   0x04u /* pending null buffer */

/* Held-key bits */
#define RBT_WL_PASTE_CTRL  0x03u
#define RBT_WL_PASTE_KEY_C 0x100u
#define RBT_WL_PASTE_KEY_V 0x200u

typedef enum rbt_wl_paste_kind {
    RBT_WL_PASTE_REGISTRY,
    RBT_WL_PASTE_COMPOSITOR,
    RBT_WL_PASTE_SURFACE,
    RBT_WL_PASTE_SEAT,
    RBT_WL_PASTE_KEYBOARD,
    RBT_WL_PASTE_MANAGER,
    RBT_WL_PASTE_DEVICE,
    RBT_WL_PASTE_SOURCE
} rbt_wl_paste_kind_t;

typedef enum rbt_wl_paste_state {
    RBT_WL_PASTE_IDLE,
    RBT_WL_PASTE_COPY,  /* reading the client's source pipe */
    RBT_WL_PASTE_SEND,  /* writing the portal request */
    RBT_WL_PASTE_REPLY, /* reading the portal reply */
    RBT_WL_PASTE_TEXT   /* approved text, waiting for or writing to recv_fd */
} rbt_wl_paste_state_t;

typedef struct rbt_wl_paste_obj {
    uint32_t            id;
    rbt_wl_paste_kind_t kind;
    unsigned            flags;
} rbt_wl_paste_obj_t;

typedef struct rbt_wl_paste {
    struct sockaddr_un   addr;
    rbt_wl_paste_obj_t   objs[RBT_WL_PASTE_MAX_OBJS];
    size_t               obj_count;
    bool                 dead; /* no more gestures; offers are still consumed */

    uint32_t             focus_kbd;
    uint32_t             focus_surface; /* 0 unless entered while mapped */
    unsigned             held;

    uint32_t             arm_serial;
    int64_t              arm_until; /* 0 when not armed */

    /* The one transaction. */
    rbt_wl_paste_state_t state;
    bool                 get;
    int64_t              deadline;
    uint32_t             source_id; /* COPY */
    uint32_t             offer_id;  /* GET, until its single receive */
    int                  copy_fd;
    int                  rpc_fd;
    int                  recv_fd;
    uint8_t              hdr[RBT_CTL_HEADER_SIZE];
    size_t               hdr_len;
    uint8_t             *buf;
    size_t               cap;
    size_t               len;
    size_t               off;

    uint32_t             offer_next;
} rbt_wl_paste_t;

static int64_t rbt_wl_paste_now(void) {
    struct timespec ts;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0) {
        return -1;
    }
    return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

static void rbt_wl_paste_close(int *fd) {
    if (*fd >= 0) {
        close(*fd);
        *fd = -1;
    }
}

/* Wipe the staging buffer and take ownership of its replacement, if any. */
static void rbt_wl_paste_set_buf(rbt_wl_paste_t *p, uint8_t *buf, size_t cap) {
    if (p->buf) {
        explicit_bzero(p->buf, p->cap);
        free(p->buf);
    }
    p->buf = buf;
    p->cap = cap;
    p->len = 0u;
    p->off = 0u;
}

/* End the transaction, whether finished or refused, and drop every grant. */
static void rbt_wl_paste_cancel(rbt_wl_paste_t *p) {
    rbt_wl_paste_close(&p->copy_fd);
    rbt_wl_paste_close(&p->rpc_fd);
    rbt_wl_paste_close(&p->recv_fd);
    rbt_wl_paste_set_buf(p, NULL, 0u);
    p->state = RBT_WL_PASTE_IDLE;
    p->get = false;
    p->hdr_len = 0u;
    p->source_id = 0u;
    p->offer_id = 0u;
    p->arm_until = 0;
}

static void rbt_wl_paste_blur(rbt_wl_paste_t *p) {
    rbt_wl_paste_cancel(p);
    p->focus_kbd = 0u;
    p->focus_surface = 0u;
    p->held = 0u;
}

static rbt_wl_paste_t *rbt_wl_paste_new(void) {
    const char *path = getenv("RBT_PORTAL_SOCKET");
    rbt_wl_paste_t *p;

    if (!path || path[0] != '/' || strlen(path) >= sizeof(p->addr.sun_path)) {
        return NULL;
    }
    p = (rbt_wl_paste_t *)calloc(1u, sizeof(*p));
    if (!p) {
        return NULL;
    }
    p->addr.sun_family = AF_UNIX;
    memcpy(p->addr.sun_path, path, strlen(path) + 1u);
    p->copy_fd = -1;
    p->rpc_fd = -1;
    p->recv_fd = -1;
    p->offer_next = RBT_WL_PASTE_ID_FIRST;
    return p;
}

static void rbt_wl_paste_free(rbt_wl_paste_t *p) {
    if (p) {
        rbt_wl_paste_cancel(p);
        free(p);
    }
}

/* ---------- Object tracking ---------- */

static rbt_wl_paste_obj_t *rbt_wl_paste_find(rbt_wl_paste_t *p, uint32_t id) {
    size_t i;
    for (i = 0u; i < p->obj_count; i++) {
        if (p->objs[i].id == id) {
            return &p->objs[i];
        }
    }
    return NULL;
}

/* If the table cannot be trusted to be complete, stop accepting gestures. */
static void rbt_wl_paste_add(rbt_wl_paste_t *p, uint32_t id,
                             rbt_wl_paste_kind_t kind) {
    if (id == 0u || p->obj_count >= RBT_WL_PASTE_MAX_OBJS ||
        rbt_wl_paste_find(p, id)) {
        rbt_wl_paste_blur(p);
        p->dead = true;
        return;
    }
    p->objs[p->obj_count].id = id;
    p->objs[p->obj_count].kind = kind;
    p->objs[p->obj_count].flags = 0u;
    p->obj_count++;
}

static void rbt_wl_paste_remove(rbt_wl_paste_t *p, rbt_wl_paste_obj_t *obj) {
    *obj = p->objs[--p->obj_count];
}

/* The client's data device, or 0 if there is not exactly one. */
static uint32_t rbt_wl_paste_device(const rbt_wl_paste_t *p) {
    uint32_t id = 0u;
    size_t i;
    for (i = 0u; i < p->obj_count; i++) {
        if (p->objs[i].kind == RBT_WL_PASTE_DEVICE) {
            if (id != 0u) {
                return 0u;
            }
            id = p->objs[i].id;
        }
    }
    return id;
}

/* The string argument at pos equals s, including its length and NUL. */
static bool rbt_wl_paste_string_is(const uint8_t *msg, uint32_t size,
                                   uint32_t pos, const char *s) {
    size_t n = strlen(s) + 1u;
    return size >= pos + 4u && rbt_get_le32(msg + pos) == n &&
           size - pos - 4u >= n && memcmp(msg + pos + 4u, s, n) == 0;
}

static void rbt_wl_paste_bind(rbt_wl_paste_t *p, const uint8_t *msg, uint32_t size) {
    uint32_t id = rbt_get_le32(msg + size - 4u); /* new_id is the last argument */
    if (rbt_wl_paste_string_is(msg, size, 12u, "wl_compositor")) {
        rbt_wl_paste_add(p, id, RBT_WL_PASTE_COMPOSITOR);
    } else if (rbt_wl_paste_string_is(msg, size, 12u, "wl_seat")) {
        rbt_wl_paste_add(p, id, RBT_WL_PASTE_SEAT);
    } else if (rbt_wl_paste_string_is(msg, size, 12u, "wl_data_device_manager")) {
        rbt_wl_paste_add(p, id, RBT_WL_PASTE_MANAGER);
    }
}

/* ---------- Portal request ---------- */

/* The listener must be ours: another user's socket is not the private portal. */
static int rbt_wl_paste_connect(const rbt_wl_paste_t *p) {
    struct ucred peer;
    socklen_t len = sizeof(peer);
    int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC | SOCK_NONBLOCK, 0);
    if (fd < 0) {
        return -1;
    }
    if (connect(fd, (const struct sockaddr *)&p->addr, sizeof(p->addr)) != 0 ||
        getsockopt(fd, SOL_SOCKET, SO_PEERCRED, &peer, &len) != 0 ||
        peer.uid != geteuid()) {
        close(fd);
        return -1;
    }
    return fd;
}

/* Send the body already at buf + RBT_CTL_HEADER_SIZE. Cancels on failure. */
static void rbt_wl_paste_request(rbt_wl_paste_t *p, uint16_t type, size_t body_len,
                                 int timeout_ms) {
    rbt_ctl_header_t hdr;
    int64_t now = rbt_wl_paste_now();

    hdr.magic = RBT_CTL_MAGIC;
    hdr.msg_type = type;
    hdr.flags = RBT_CTL_FLAG_NONE;
    hdr.payload_len = (uint32_t)body_len;
    if (now < 0 || rbt_ctl_encode_header(p->buf, &hdr) != RBT_PROTO_OK ||
        (p->rpc_fd = rbt_wl_paste_connect(p)) < 0) {
        rbt_wl_paste_cancel(p);
        return;
    }
    p->len = RBT_CTL_HEADER_SIZE + body_len;
    p->off = 0u;
    p->deadline = now + timeout_ms;
    p->state = RBT_WL_PASTE_SEND;
}

/* The source reached EOF: turn its text into a SET. */
static void rbt_wl_paste_send_copy(rbt_wl_paste_t *p) {
    static const char tail[] = "\",\"sensitive\":\"0\"}";
    const size_t prefix_len = sizeof(RBT_WL_PASTE_PREFIX) - 1u;
    const size_t tail_len = sizeof(tail) - 1u;
    const rbt_wl_paste_obj_t *src = rbt_wl_paste_find(p, p->source_id);
    size_t cap = RBT_CTL_HEADER_SIZE + prefix_len + 2u * p->len + tail_len;
    size_t pos = RBT_CTL_HEADER_SIZE;
    size_t n = p->len;
    size_t i;
    bool ok = n > 0u && src != NULL;
    uint8_t *out = ok ? (uint8_t *)malloc(cap) : NULL;

    if (!out) {
        rbt_wl_paste_cancel(p);
        return;
    }
    memcpy(out + pos, RBT_WL_PASTE_PREFIX, prefix_len);
    pos += prefix_len;
    for (i = 0u; i < n && ok; i++) {
        uint8_t c = p->buf[i];
        uint8_t esc = 0u;
        switch (c) {
        case '"':
        case '\\': esc = c; break;
        case '\n': esc = 'n'; break;
        case '\r': esc = 'r'; break;
        case '\t': esc = 't'; break;
        default:
            ok = c >= 0x20u; /* the portal has no escape for the others */
            break;
        }
        if (esc != 0u) {
            out[pos++] = '\\';
            c = esc;
        }
        out[pos++] = c;
    }
    memcpy(out + pos, tail, tail_len);
    pos += tail_len;
    if ((src->flags & RBT_WL_PASTE_SRC_SENSITIVE) != 0u) {
        out[pos - 3u] = '1';
    }
    rbt_wl_paste_close(&p->copy_fd);
    p->source_id = 0u;
    rbt_wl_paste_set_buf(p, out, cap);
    if (!ok) {
        rbt_wl_paste_cancel(p);
        return;
    }
    rbt_wl_paste_request(p, RBT_CTL_PORTAL_CLIPBOARD_SET,
                         pos - RBT_CTL_HEADER_SIZE, RBT_WL_PASTE_SET_MS);
}

/* ---------- Portal reply ---------- */

static bool rbt_wl_paste_utf8_valid(const uint8_t *s, size_t n) {
    size_t i = 0u;
    while (i < n) {
        uint32_t c = s[i++];
        uint32_t min;
        unsigned more;
        if (c < 0x80u) {
            continue;
        }
        if ((c & 0xE0u) == 0xC0u) {
            more = 1u;
            min = 0x80u;
            c &= 0x1Fu;
        } else if ((c & 0xF0u) == 0xE0u) {
            more = 2u;
            min = 0x800u;
            c &= 0x0Fu;
        } else if ((c & 0xF8u) == 0xF0u) {
            more = 3u;
            min = 0x10000u;
            c &= 0x07u;
        } else {
            return false;
        }
        if (more > n - i) {
            return false;
        }
        for (; more > 0u; more--, i++) {
            if ((s[i] & 0xC0u) != 0x80u) {
                return false;
            }
            c = (c << 6) | (s[i] & 0x3Fu);
        }
        if (c < min || c > 0x10FFFFu || (c >= 0xD800u && c <= 0xDFFFu)) {
            return false;
        }
    }
    return true;
}

/* Decode a RESP_OK body in place; returns the text length, 0 if invalid. */
static size_t rbt_wl_paste_decode(uint8_t *b, size_t n) {
    const size_t prefix_len = sizeof(RBT_WL_PASTE_PREFIX) - 1u;
    const uint8_t *in;
    const uint8_t *end;
    size_t out = 0u;

    if (n < prefix_len + 2u || memcmp(b, RBT_WL_PASTE_PREFIX, prefix_len) != 0 ||
        memcmp(b + n - 2u, "\"}", 2u) != 0) {
        return 0u;
    }
    in = b + prefix_len;
    end = b + n - 2u;
    while (in < end) {
        uint8_t c = *in++;
        if (c < 0x20u || c == '"') {
            return 0u;
        }
        if (c == '\\') {
            if (in == end) {
                return 0u;
            }
            c = *in++;
            switch (c) {
            case '"':
            case '\\':
            case '/': break;
            case 'n': c = '\n'; break;
            case 'r': c = '\r'; break;
            case 't': c = '\t'; break;
            case 'u': /* only control characters are sent this way */
                if (end - in < 4 || in[0] != '0' || in[1] != '0' ||
                    (in[2] != '0' && in[2] != '1')) {
                    return 0u;
                }
                if (in[3] >= '0' && in[3] <= '9') {
                    c = (uint8_t)(in[3] - '0');
                } else if (in[3] >= 'a' && in[3] <= 'f') {
                    c = (uint8_t)(in[3] - 'a' + 10);
                } else {
                    return 0u;
                }
                c = (uint8_t)(c + (in[2] - '0') * 16);
                if (c == 0u) {
                    return 0u;
                }
                in += 4;
                break;
            default:
                return 0u;
            }
        }
        if (out == RBT_WL_PASTE_MAX_GET) {
            return 0u;
        }
        b[out++] = c;
    }
    return rbt_wl_paste_utf8_valid(b, out) ? out : 0u;
}

/* ---------- Nonblocking I/O ---------- */

/* write() to a client pipe without raising SIGPIPE or changing its handler. */
static ssize_t rbt_wl_paste_pipe_write(int fd, const uint8_t *data, size_t n) {
    const struct timespec zero = {0, 0};
    sigset_t set;
    sigset_t old;
    sigset_t pending;
    bool was_pending;
    ssize_t rc;
    int err;

    sigemptyset(&set);
    sigaddset(&set, SIGPIPE);
    if (sigprocmask(SIG_BLOCK, &set, &old) != 0) {
        return -1;
    }
    was_pending = sigpending(&pending) == 0 && sigismember(&pending, SIGPIPE) == 1;
    rc = write(fd, data, n);
    err = errno;
    if (rc < 0 && err == EPIPE && !was_pending) {
        while (sigtimedwait(&set, NULL, &zero) < 0 && errno == EINTR) {
        }
    }
    (void)sigprocmask(SIG_SETMASK, &old, NULL);
    errno = err;
    return rc;
}

/* One nonblocking step. False once there is nothing more to do for now. */
static bool rbt_wl_paste_step(rbt_wl_paste_t *p) {
    ssize_t n = 0;

    switch (p->state) {
    case RBT_WL_PASTE_COPY:
        /* One spare byte of capacity detects an oversized source. */
        n = read(p->copy_fd, p->buf + p->len, p->cap - p->len);
        if (n > 0) {
            p->len += (size_t)n;
            if (p->len <= RBT_WL_PASTE_MAX_SET) {
                return true;
            }
        } else if (n == 0) {
            rbt_wl_paste_send_copy(p);
            return p->state != RBT_WL_PASTE_IDLE;
        }
        break;
    case RBT_WL_PASTE_SEND:
        n = send(p->rpc_fd, p->buf + p->off, p->len - p->off, MSG_NOSIGNAL);
        if (n > 0) {
            p->off += (size_t)n;
            if (p->off == p->len) {
                rbt_wl_paste_set_buf(p, NULL, 0u);
                p->hdr_len = 0u;
                p->state = RBT_WL_PASTE_REPLY;
            }
            return true;
        }
        break;
    case RBT_WL_PASTE_REPLY:
        if (p->hdr_len < sizeof(p->hdr)) {
            n = read(p->rpc_fd, p->hdr + p->hdr_len, sizeof(p->hdr) - p->hdr_len);
            if (n > 0) {
                rbt_ctl_header_t hdr;
                uint8_t *body;
                p->hdr_len += (size_t)n;
                if (p->hdr_len < sizeof(p->hdr)) {
                    return true;
                }
                /* A SET is over either way: the client has no way to be told. */
                if (!p->get || rbt_ctl_decode_header(p->hdr, &hdr) != RBT_PROTO_OK ||
                    hdr.msg_type != RBT_CTL_RESP_OK || hdr.payload_len == 0u ||
                    hdr.payload_len > RBT_WL_PASTE_MAX_REPLY ||
                    !(body = (uint8_t *)malloc(hdr.payload_len))) {
                    break;
                }
                rbt_wl_paste_set_buf(p, body, hdr.payload_len);
                return true;
            }
        } else {
            n = read(p->rpc_fd, p->buf + p->len, p->cap - p->len);
            if (n > 0) {
                int64_t now;
                p->len += (size_t)n;
                if (p->len < p->cap) {
                    return true;
                }
                p->len = rbt_wl_paste_decode(p->buf, p->len);
                now = rbt_wl_paste_now();
                if (p->len == 0u || now < 0) {
                    break;
                }
                rbt_wl_paste_close(&p->rpc_fd);
                p->deadline = now + RBT_WL_PASTE_LOCAL_MS;
                p->state = RBT_WL_PASTE_TEXT;
                return true;
            }
        }
        break;
    case RBT_WL_PASTE_TEXT:
        if (p->recv_fd < 0) {
            return false;
        }
        n = rbt_wl_paste_pipe_write(p->recv_fd, p->buf + p->off, p->len - p->off);
        if (n > 0) {
            p->off += (size_t)n;
            if (p->off < p->len) {
                return true;
            }
        }
        break;
    case RBT_WL_PASTE_IDLE:
    default:
        return false;
    }
    if (n < 0 && errno == EINTR) {
        return true;
    }
    if (n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) {
        return false;
    }
    rbt_wl_paste_cancel(p); /* finished, refused or failed */
    return false;
}

/* Fill RBT_WL_PASTE_NFDS poll entries and return the poll timeout. */
static int rbt_wl_paste_poll(const rbt_wl_paste_t *p, struct pollfd *pfds) {
    int64_t now;
    size_t i;
    for (i = 0u; i < RBT_WL_PASTE_NFDS; i++) {
        pfds[i].revents = 0;
    }
    pfds[0].fd = p->copy_fd;
    pfds[0].events = POLLIN;
    pfds[1].fd = p->rpc_fd;
    pfds[1].events = p->state == RBT_WL_PASTE_SEND ? POLLOUT : POLLIN;
    pfds[2].fd = p->recv_fd; /* until there is text, only watch for its reader closing */
    pfds[2].events = p->state == RBT_WL_PASTE_TEXT ? POLLOUT : 0;
    if (p->state == RBT_WL_PASTE_IDLE) {
        return -1;
    }
    now = rbt_wl_paste_now();
    return now < 0 || now >= p->deadline ? 0 : (int)(p->deadline - now);
}

/* Advance the transaction. Call after the client and host sockets are handled. */
static void rbt_wl_paste_service(rbt_wl_conn_t *c) {
    rbt_wl_paste_t *p = c->paste;
    struct pollfd reader = {p->recv_fd, 0, 0};
    struct pollfd host = {c->host_fd, POLLIN, 0};
    int64_t now;

    if (p->state == RBT_WL_PASTE_IDLE) {
        return;
    }
    now = rbt_wl_paste_now();
    if (now < 0 || now >= p->deadline ||
        (p->recv_fd >= 0 && poll(&reader, 1, 0) > 0)) {
        rbt_wl_paste_cancel(p);
        return;
    }
    /* A queued focus change must win over the text; the caller polls again. */
    if (poll(&host, 1, 0) != 0) {
        return;
    }
    while (rbt_wl_paste_step(p)) {
    }
}

/* ---------- Client requests ---------- */

/* wl_data_source.send(mime, fd) with the write end of a fresh pipe. */
static int rbt_wl_paste_start_copy(rbt_wl_conn_t *c, uint32_t source_id) {
    rbt_wl_paste_t *p = c->paste;
    const uint32_t mime_len = (uint32_t)sizeof(RBT_WL_PASTE_MIME);
    uint8_t ev[12u + ((sizeof(RBT_WL_PASTE_MIME) + 3u) & ~(size_t)3u)];
    union {
        char buf[CMSG_SPACE(sizeof(int))];
        struct cmsghdr align;
    } ctrl;
    struct iovec iov;
    struct msghdr msg;
    struct cmsghdr *cm;
    int64_t now = rbt_wl_paste_now();
    uint8_t *buf;
    int fds[2];
    ssize_t sent;

    if (now < 0 || pipe2(fds, O_CLOEXEC) != 0) {
        return 0;
    }
    buf = (uint8_t *)malloc(RBT_WL_PASTE_MAX_SET + 1u);
    /* Only our end: the client may expect a blocking pipe. */
    if (!buf || fcntl(fds[0], F_SETFL, O_NONBLOCK) != 0) {
        free(buf);
        close(fds[0]);
        close(fds[1]);
        return 0;
    }

    memset(ev, 0, sizeof(ev));
    rbt_put_le32(ev + 0, source_id);
    rbt_put_le32(ev + 4, ((uint32_t)sizeof(ev) << 16) | 1u);
    rbt_put_le32(ev + 8, mime_len);
    memcpy(ev + 12, RBT_WL_PASTE_MIME, mime_len);
    iov.iov_base = ev;
    iov.iov_len = sizeof(ev);
    memset(&ctrl, 0, sizeof(ctrl));
    memset(&msg, 0, sizeof(msg));
    msg.msg_iov = &iov;
    msg.msg_iovlen = 1;
    msg.msg_control = ctrl.buf;
    msg.msg_controllen = sizeof(ctrl.buf);
    cm = CMSG_FIRSTHDR(&msg);
    cm->cmsg_level = SOL_SOCKET;
    cm->cmsg_type = SCM_RIGHTS;
    cm->cmsg_len = CMSG_LEN(sizeof(int));
    memcpy(CMSG_DATA(cm), &fds[1], sizeof(int));
    do {
        sent = sendmsg(c->client_fd, &msg, MSG_NOSIGNAL);
    } while (sent < 0 && errno == EINTR);
    close(fds[1]);
    if (sent <= 0 ||
        rbt_wl_write_all(c->client_fd, ev + sent, sizeof(ev) - (size_t)sent) != 0) {
        free(buf);
        close(fds[0]);
        return -1;
    }

    rbt_wl_paste_set_buf(p, buf, RBT_WL_PASTE_MAX_SET + 1u);
    p->copy_fd = fds[0];
    p->source_id = source_id;
    p->deadline = now + RBT_WL_PASTE_LOCAL_MS;
    p->state = RBT_WL_PASTE_COPY;
    return 0;
}

static int rbt_wl_paste_set_selection(rbt_wl_conn_t *c, uint32_t device_id,
                                      uint32_t source_id, uint32_t serial) {
    rbt_wl_paste_t *p = c->paste;
    int64_t now = rbt_wl_paste_now();
    bool armed = p->arm_until != 0 && now >= 0 && now < p->arm_until &&
                 serial == p->arm_serial && p->focus_surface != 0u &&
                 device_id == rbt_wl_paste_device(p);
    rbt_wl_paste_obj_t *src;

    /* Any selection uses up the grant, and replaces a copy still in progress. */
    p->arm_until = 0;
    if (p->state != RBT_WL_PASTE_IDLE && !p->get) {
        rbt_wl_paste_cancel(p);
    }
    src = rbt_wl_paste_find(p, source_id);
    if (!armed || p->state != RBT_WL_PASTE_IDLE || !src ||
        src->kind != RBT_WL_PASTE_SOURCE ||
        (src->flags & (RBT_WL_PASTE_SRC_TEXT | RBT_WL_PASTE_SRC_REFUSED)) !=
            RBT_WL_PASTE_SRC_TEXT) {
        return 0;
    }
    src->flags |= RBT_WL_PASTE_SRC_REFUSED;
    return rbt_wl_paste_start_copy(c, source_id);
}

/* A request on one of our wl_data_offer objects, live or stale. */
static int rbt_wl_paste_offer_request(rbt_wl_conn_t *c, const uint8_t *msg,
                                      uint32_t size) {
    rbt_wl_paste_t *p = c->paste;
    uint32_t id = rbt_get_le32(msg);
    uint32_t opcode = rbt_get_le32(msg + 4) & 0xFFFFu;
    struct stat st;
    int flags;
    int fd;

    if (id >= p->offer_next) {
        return -1; /* never announced */
    }
    switch (opcode) {
    case 1u: /* receive(mime, fd): always takes its fd off the shared queue */
        fd = rbt_wl_pop_fd(c);
        if (fd < 0) {
            return -1;
        }
        if (id != p->offer_id ||
            !rbt_wl_paste_string_is(msg, size, 8u, RBT_WL_PASTE_MIME) ||
            fstat(fd, &st) != 0 || !S_ISFIFO(st.st_mode) ||
            (flags = fcntl(fd, F_GETFL)) < 0 || (flags & O_ACCMODE) == O_RDONLY ||
            fcntl(fd, F_SETFL, flags | O_NONBLOCK) != 0) {
            close(fd);
            return 0;
        }
        p->recv_fd = fd;
        p->offer_id = 0u; /* a later destroy no longer affects this delivery */
        return 0;
    case 2u: /* destroy */
        if (id == p->offer_id) {
            rbt_wl_paste_cancel(p);
        }
        return 0;
    case 0u: /* accept, finish, set_actions: drag-and-drop only */
    case 3u:
    case 4u:
        return 0;
    default:
        return -1;
    }
}

/* Returns 1 if the request was consumed here, 0 to forward it, -1 on error. */
static int rbt_wl_paste_client(rbt_wl_conn_t *c, const uint8_t *msg, uint32_t size) {
    rbt_wl_paste_t *p = c->paste;
    uint32_t id = rbt_get_le32(msg);
    uint32_t opcode = rbt_get_le32(msg + 4) & 0xFFFFu;
    uint32_t arg = size >= 12u ? rbt_get_le32(msg + 8) : 0u;
    rbt_wl_paste_obj_t *obj;
    rbt_wl_paste_obj_t *other;

    if (id >= RBT_WL_PASTE_ID_FIRST) {
        return rbt_wl_paste_offer_request(c, msg, size) == 0 ? 1 : -1;
    }
    if (id == WL_DISPLAY_ID) {
        if (opcode == WL_DISPLAY_OP_GET_REGISTRY && size == 12u) {
            rbt_wl_paste_add(p, arg, RBT_WL_PASTE_REGISTRY);
        }
        return 0;
    }
    obj = rbt_wl_paste_find(p, id);
    if (!obj) {
        return 0;
    }
    switch (obj->kind) {
    case RBT_WL_PASTE_REGISTRY:
        if (opcode == WL_REGISTRY_OP_BIND && size >= 24u) {
            rbt_wl_paste_bind(p, msg, size);
        }
        break;
    case RBT_WL_PASTE_COMPOSITOR:
        if (opcode == WL_COMPOSITOR_OP_CREATE_SURF && size == 12u) {
            rbt_wl_paste_add(p, arg, RBT_WL_PASTE_SURFACE);
        }
        break;
    case RBT_WL_PASTE_SURFACE:
        if (opcode == 1u && size == 20u) { /* attach */
            obj->flags &= RBT_WL_PASTE_SURF_MAPPED;
            obj->flags |= arg != 0u ? RBT_WL_PASTE_SURF_ATTACH
                                    : RBT_WL_PASTE_SURF_DETACH;
        } else if (opcode == WL_SURFACE_OP_COMMIT) {
            if ((obj->flags & RBT_WL_PASTE_SURF_ATTACH) != 0u) {
                obj->flags = RBT_WL_PASTE_SURF_MAPPED;
            } else if ((obj->flags & RBT_WL_PASTE_SURF_DETACH) != 0u) {
                obj->flags = 0u;
                if (id == p->focus_surface) {
                    rbt_wl_paste_blur(p); /* a remap is a new generation */
                }
            }
        } else if (opcode == WL_SURFACE_OP_DESTROY) {
            if (id == p->focus_surface) {
                rbt_wl_paste_blur(p);
            }
            rbt_wl_paste_remove(p, obj);
        }
        break;
    case RBT_WL_PASTE_SEAT:
        if (opcode == WL_SEAT_OP_GET_KEYBOARD && size == 12u) {
            rbt_wl_paste_add(p, arg, RBT_WL_PASTE_KEYBOARD);
        } else if (opcode == 3u) { /* release */
            rbt_wl_paste_blur(p);
            rbt_wl_paste_remove(p, obj);
        }
        break;
    case RBT_WL_PASTE_KEYBOARD:
        if (opcode == 0u) { /* release */
            if (id == p->focus_kbd) {
                rbt_wl_paste_blur(p);
            }
            rbt_wl_paste_remove(p, obj);
        }
        break;
    case RBT_WL_PASTE_MANAGER:
        if (opcode == 0u && size == 12u) { /* create_data_source */
            rbt_wl_paste_add(p, arg, RBT_WL_PASTE_SOURCE);
        } else if (opcode == 1u && size == 16u) { /* get_data_device */
            other = rbt_wl_paste_find(p, rbt_get_le32(msg + 12));
            if (other && other->kind == RBT_WL_PASTE_SEAT) {
                rbt_wl_paste_cancel(p);
                rbt_wl_paste_add(p, arg, RBT_WL_PASTE_DEVICE);
            }
        }
        break;
    case RBT_WL_PASTE_DEVICE:
        if (opcode == 0u && size == 24u) { /* start_drag */
            other = rbt_wl_paste_find(p, arg);
            if (other && other->kind == RBT_WL_PASTE_SOURCE) {
                other->flags |= RBT_WL_PASTE_SRC_REFUSED;
            }
        } else if (opcode == 1u && size == 16u) {
            return rbt_wl_paste_set_selection(c, id, arg, rbt_get_le32(msg + 12));
        } else if (opcode == 2u) { /* release */
            rbt_wl_paste_cancel(p);
            rbt_wl_paste_remove(p, obj);
        }
        break;
    case RBT_WL_PASTE_SOURCE:
        if (opcode == 0u) { /* offer */
            if (rbt_wl_paste_string_is(msg, size, 8u, RBT_WL_PASTE_MIME)) {
                obj->flags |= RBT_WL_PASTE_SRC_TEXT;
            } else if (rbt_wl_paste_string_is(msg, size, 8u,
                                              "application/x-kde-passwordManagerHint") ||
                       rbt_wl_paste_string_is(msg, size, 8u,
                                              "x-kde-passwordManagerHint") ||
                       rbt_wl_paste_string_is(msg, size, 8u,
                                              "org.nspasteboard.ConcealedType")) {
                obj->flags |= RBT_WL_PASTE_SRC_SENSITIVE;
            }
        } else if (opcode == 1u) { /* destroy */
            if (id == p->source_id) {
                rbt_wl_paste_cancel(p);
            }
            rbt_wl_paste_remove(p, obj);
        } else if (opcode == 2u) { /* set_actions: a drag source */
            obj->flags |= RBT_WL_PASTE_SRC_REFUSED;
        }
        break;
    default:
        break;
    }
    return 0;
}

/* ---------- Host events ---------- */

/* Start the GET, then announce an offer that is the same whatever happened. */
static int rbt_wl_paste_announce(rbt_wl_conn_t *c, uint32_t device_id) {
    rbt_wl_paste_t *p = c->paste;
    const uint32_t mime_len = (uint32_t)sizeof(RBT_WL_PASTE_MIME);
    const uint32_t offer_size = 12u + ((mime_len + 3u) & ~3u);
    uint32_t id = p->offer_next;
    uint8_t ev[24u + 12u + ((sizeof(RBT_WL_PASTE_MIME) + 3u) & ~(size_t)3u)];
    uint8_t *sel = ev + 12u + offer_size;
    uint8_t *req = (uint8_t *)malloc(RBT_CTL_HEADER_SIZE + 2u);

    if (req) {
        memcpy(req + RBT_CTL_HEADER_SIZE, "{}", 2u);
        rbt_wl_paste_set_buf(p, req, RBT_CTL_HEADER_SIZE + 2u);
        p->get = true;
        p->offer_id = id;
        /* On failure this clears offer_id, so a receive just sees EOF. */
        rbt_wl_paste_request(p, RBT_CTL_PORTAL_CLIPBOARD_GET, 2u, RBT_WL_PASTE_GET_MS);
    }
    p->offer_next++;

    memset(ev, 0, sizeof(ev));
    rbt_put_le32(ev + 0, device_id); /* wl_data_device.data_offer */
    rbt_put_le32(ev + 4, (12u << 16) | 0u);
    rbt_put_le32(ev + 8, id);
    rbt_put_le32(ev + 12, id); /* wl_data_offer.offer */
    rbt_put_le32(ev + 16, (offer_size << 16) | 0u);
    rbt_put_le32(ev + 20, mime_len);
    memcpy(ev + 24, RBT_WL_PASTE_MIME, mime_len);
    rbt_put_le32(sel + 0, device_id); /* wl_data_device.selection */
    rbt_put_le32(sel + 4, (12u << 16) | 5u);
    rbt_put_le32(sel + 8, id);
    return rbt_wl_write_all(c->client_fd, ev, sizeof(ev));
}

/* Returns the device to announce a paste to before this key press, or 0. */
static uint32_t rbt_wl_paste_key(rbt_wl_paste_t *p, uint32_t serial, uint32_t key,
                                 uint32_t state) {
    uint32_t device_id;
    int64_t now;
    unsigned bit;
    bool repeated;

    switch (key) {
    case 29u:  bit = 0x01u; break; /* Control */
    case 97u:  bit = 0x02u; break;
    case 42u:  bit = 0x04u; break; /* Shift */
    case 54u:  bit = 0x08u; break;
    case 56u:  bit = 0x10u; break; /* Alt */
    case 100u: bit = 0x20u; break;
    case 125u: bit = 0x40u; break; /* Meta */
    case 126u: bit = 0x80u; break;
    case 46u:  bit = RBT_WL_PASTE_KEY_C; break;
    case 47u:  bit = RBT_WL_PASTE_KEY_V; break;
    default:
        return 0u;
    }
    if (state == 0u) {
        p->held &= ~bit;
        return 0u;
    }
    repeated = state != 1u || (p->held & bit) != 0u;
    p->held |= bit;
    if (bit < RBT_WL_PASTE_KEY_C || repeated || p->dead || p->focus_surface == 0u ||
        (p->held & RBT_WL_PASTE_CTRL) == 0u ||
        (p->held & 0xFFu & ~RBT_WL_PASTE_CTRL) != 0u) {
        return 0u;
    }

    /* A new gesture replaces whatever the last one still had pending. */
    rbt_wl_paste_cancel(p);
    device_id = rbt_wl_paste_device(p);
    now = rbt_wl_paste_now();
    if (device_id == 0u || now < 0) {
        return 0u;
    }
    if (bit == RBT_WL_PASTE_KEY_C) {
        p->arm_serial = serial;
        p->arm_until = now + RBT_WL_PASTE_ARM_MS;
        return 0u;
    }
    return p->offer_next < RBT_WL_PASTE_ID_END ? device_id : 0u;
}

static uint32_t rbt_wl_paste_host_event(rbt_wl_paste_t *p, const uint8_t *msg,
                                        uint32_t size) {
    uint32_t id = rbt_get_le32(msg);
    uint32_t opcode = rbt_get_le32(msg + 4) & 0xFFFFu;
    const rbt_wl_paste_obj_t *obj = rbt_wl_paste_find(p, id);

    if (!obj || obj->kind != RBT_WL_PASTE_KEYBOARD) {
        return 0u;
    }
    if (opcode == 1u || opcode == 2u) { /* enter, leave */
        rbt_wl_paste_blur(p);
        if (opcode == 1u && size >= 20u) {
            obj = rbt_wl_paste_find(p, rbt_get_le32(msg + 12));
            if (obj && obj->kind == RBT_WL_PASTE_SURFACE &&
                (obj->flags & RBT_WL_PASTE_SURF_MAPPED) != 0u) {
                p->focus_kbd = id;
                p->focus_surface = obj->id;
            }
        }
    } else if (opcode == WL_KEYBOARD_EV_KEY && size == 24u && id == p->focus_kbd) {
        return rbt_wl_paste_key(p, rbt_get_le32(msg + 8), rbt_get_le32(msg + 16),
                                rbt_get_le32(msg + 20));
    }
    return 0u;
}

/*
 * Forward one host WIRE payload. Unlike the default path, events added by the
 * shim go exactly where they belong in a batch: the modifiers right after their
 * key, and a paste offer right before its V press.
 */
static int rbt_wl_paste_forward_host(rbt_wl_conn_t *c, const uint8_t *data, size_t len) {
    size_t sent = 0u;
    size_t pos = 0u;

    while (len - pos >= 8u) {
        const uint8_t *msg = data + pos;
        uint32_t size = rbt_get_le32(msg + 4) >> 16;
        uint32_t device_id;

        if (size < 8u || (size & 3u) != 0u || size > len - pos) {
            break;
        }
        device_id = rbt_wl_paste_host_event(c->paste, msg, size);
        if (device_id != 0u) {
            if (rbt_wl_write_all(c->client_fd, data + sent, pos - sent) != 0 ||
                rbt_wl_paste_announce(c, device_id) != 0) {
                return -1;
            }
            sent = pos;
        }
        pos += size;

        if (c->keyboard_id != 0u && rbt_get_le32(msg) == c->keyboard_id &&
            (rbt_get_le32(msg + 4) & 0xFFFFu) == WL_KEYBOARD_EV_KEY && size == 24u) {
            uint32_t key = rbt_get_le32(msg + 16);
            uint32_t bit = 0u;
            uint8_t ev[28];
            if (key == 42u || key == 54u) {
                bit = 0x01u; /* Shift */
            } else if (key == 29u || key == 97u) {
                bit = 0x04u; /* Control */
            } else if (key == 56u || key == 100u) {
                bit = 0x08u; /* Mod1/Alt */
            }
            if (bit == 0u) {
                continue;
            }
            if (rbt_get_le32(msg + 20) != 0u) {
                c->mods_depressed |= bit;
            } else {
                c->mods_depressed &= ~bit;
            }
            memset(ev, 0, sizeof(ev));
            rbt_put_le32(ev + 0, c->keyboard_id);
            rbt_put_le32(ev + 4, (28u << 16) | WL_KEYBOARD_EV_MODIFIERS);
            rbt_put_le32(ev + 8, rbt_get_le32(msg + 8));
            rbt_put_le32(ev + 12, c->mods_depressed);
            if (rbt_wl_write_all(c->client_fd, data + sent, pos - sent) != 0 ||
                rbt_wl_write_all(c->client_fd, ev, sizeof(ev)) != 0) {
                return -1;
            }
            sent = pos;
        }
    }
    if (pos != len) {
        /* Message boundaries are lost, so no later key can be trusted. */
        rbt_wl_paste_blur(c->paste);
        c->paste->dead = true;
    }
    return rbt_wl_write_all(c->client_fd, data + sent, len - sent);
}

#endif /* RBT_WL_PASTE_H */
