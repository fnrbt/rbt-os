/*
 * test_wl_dmabuf.c — tests for rbt_wl_shim.c's opt-in dma-buf transport.
 *
 *   cc -std=c11 -O2 -Wall -Wextra -Werror -pedantic test_wl_dmabuf.c \
 *       -o test_wl_dmabuf && ./test_wl_dmabuf
 *
 * Requests go through the production parser over real AF_UNIX socketpairs. No
 * DRM node is opened: every fd sent here is refused by the dma-buf filesystem
 * check that precedes the open. A successful import therefore cannot be tested
 * without a virtio-gpu guest, and is not simulated. Tests of what follows an
 * import start at rbt_wl_dma_set_plane(), passing the resource ID and size
 * themselves, with an ordinary fd standing in for the plane and no GEM handle.
 * Host events arrive as real frames over the host socketpair. A successful
 * GEM_CLOSE is likewise untested; see test_shared_handle().
 */

#ifndef RBT_NO_MAIN
#define RBT_NO_MAIN
#endif
#include "rbt_wl_shim.c"

#include <sys/time.h>

static int g_pass;
static int g_fail;

#define CHECK(expr) do {                                                \
    if (expr) {                                                         \
        g_pass++;                                                       \
    } else {                                                            \
        fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #expr); \
        g_fail++;                                                       \
    }                                                                   \
} while (0)

/* Object IDs made by t_open(). */
enum { REG = 2, COMP = 3, SHM = 4, FACTORY = 5, SURF = 6 };

#define T_ACCEL_OBJS 5u
#define T_RES        0x01020304u

typedef struct t_link {
    int            client; /* the Wayland client's end */
    int            host;   /* the host's end */
    int            shim_client;
    int            shim_host;
    int            fds_before;
    rbt_wl_conn_t *c;
} t_link_t;

/* ---------- Helpers ---------- */

static int t_open_fds(void) {
    int n = 0;
    int fd;
    for (fd = 0; fd < 4096; fd++) {
        if (fcntl(fd, F_GETFD) != -1) {
            n++;
        }
    }
    return n;
}

static int t_memfd(size_t size) {
    int fd = memfd_create("rbt-dmabuf-test", MFD_CLOEXEC);
    if (fd < 0 || ftruncate(fd, (off_t)size) != 0) {
        perror("memfd");
        exit(1);
    }
    return fd;
}

static size_t t_msg(uint8_t *out, uint32_t id, uint32_t opcode,
                    const uint32_t *args, size_t n) {
    size_t size = 8u + 4u * n;
    size_t i;
    rbt_put_le32(out, id);
    rbt_put_le32(out + 4, ((uint32_t)size << 16) | opcode);
    for (i = 0u; i < n; i++) {
        rbt_put_le32(out + 8u + 4u * i, args[i]);
    }
    return size;
}

#define ARGS(...) (const uint32_t[]){__VA_ARGS__}, \
    sizeof((const uint32_t[]){__VA_ARGS__}) / sizeof(uint32_t)
#define NOARGS NULL, 0u

static size_t t_bind(uint8_t *out, uint32_t registry, const char *iface,
                     uint32_t version, uint32_t id) {
    uint32_t slen = (uint32_t)strlen(iface) + 1u;
    uint32_t padded = (slen + 3u) & ~3u;
    uint32_t size = 24u + padded;
    memset(out, 0, size);
    rbt_put_le32(out, registry);
    rbt_put_le32(out + 4, size << 16);
    rbt_put_le32(out + 8, 1u);
    rbt_put_le32(out + 12, slen);
    memcpy(out + 16, iface, slen);
    rbt_put_le32(out + 16 + padded, version);
    rbt_put_le32(out + 20 + padded, id);
    return size;
}

static size_t t_add(uint8_t *out, uint32_t params, uint32_t stride) {
    return t_msg(out, params, 1u, ARGS(0u, 0u, stride, 0u, 0u));
}

static size_t t_immed(uint8_t *out, uint32_t params, uint32_t buffer,
                      uint32_t width, uint32_t height) {
    return t_msg(out, params, 3u,
                 ARGS(buffer, width, height, RBT_WL_DMA_FMT_AB24, 0u));
}

/* Send bytes, and optionally fds, then let the shim read once. */
static int t_feed(t_link_t *l, const uint8_t *buf, size_t len,
                  const int *fds, size_t nfds) {
    union {
        struct cmsghdr align;
        char buf[CMSG_SPACE(sizeof(int) * 32u)];
    } ctrl;
    struct iovec iov;
    struct msghdr msg;

    iov.iov_base = (void *)(uintptr_t)buf;
    iov.iov_len = len;
    memset(&msg, 0, sizeof(msg));
    memset(&ctrl, 0, sizeof(ctrl));
    msg.msg_iov = &iov;
    msg.msg_iovlen = 1;
    if (nfds > 0u) {
        struct cmsghdr *cm;
        msg.msg_control = ctrl.buf;
        msg.msg_controllen = CMSG_SPACE(sizeof(int) * nfds);
        cm = CMSG_FIRSTHDR(&msg);
        cm->cmsg_level = SOL_SOCKET;
        cm->cmsg_type = SCM_RIGHTS;
        cm->cmsg_len = CMSG_LEN(sizeof(int) * nfds);
        memcpy(CMSG_DATA(cm), fds, sizeof(int) * nfds);
    }
    if (sendmsg(l->client, &msg, MSG_NOSIGNAL) != (ssize_t)len) {
        perror("sendmsg");
        exit(1);
    }
    return rbt_wl_handle_client_readable(l->c);
}

/* Take exactly len bytes already queued for the host; never blocks. */
static bool t_take(t_link_t *l, void *buf, size_t len) {
    return len == 0u || recv(l->host, buf, len, MSG_DONTWAIT) == (ssize_t)len;
}

/* Next frame to the host. Returns its payload length, or -1. */
static int t_frame(t_link_t *l, uint16_t *type, uint8_t *payload, size_t cap) {
    uint8_t raw[RBT_WL_HEADER_SIZE];
    rbt_wl_header_t hdr;
    if (!t_take(l, raw, sizeof(raw)) ||
        rbt_wl_decode_header(raw, &hdr) != RBT_PROTO_OK ||
        hdr.payload_len > cap || !t_take(l, payload, hdr.payload_len)) {
        return -1;
    }
    *type = hdr.frame_type;
    return (int)hdr.payload_len;
}

static bool t_wire(t_link_t *l, const uint8_t *want, size_t len) {
    uint8_t got[512];
    uint16_t type = 0u;
    return t_frame(l, &type, got, sizeof(got)) == (int)len &&
           type == RBT_WL_FRAME_WIRE && memcmp(got, want, len) == 0;
}

static bool t_quiet(t_link_t *l) {
    uint8_t b;
    return recv(l->host, &b, 1u, MSG_DONTWAIT | MSG_PEEK) < 0 &&
           (errno == EAGAIN || errno == EWOULDBLOCK);
}

/* Every message in buf is accepted, and reaches the host unchanged. */
static bool t_pass(t_link_t *l, const uint8_t *buf, size_t len) {
    size_t off = 0u;
    if (t_feed(l, buf, len, NULL, 0u) != 0) {
        return false;
    }
    while (off < len) {
        size_t size = rbt_get_le32(buf + off + 4u) >> 16;
        if (!t_wire(l, buf + off, size)) {
            return false;
        }
        off += size;
    }
    return t_quiet(l);
}

/* The message ends the connection and nothing about it reaches the host. */
static bool t_refused(t_link_t *l, const uint8_t *buf, size_t len) {
    return t_feed(l, buf, len, NULL, 0u) < 0 && t_quiet(l);
}

/* Send one WIRE frame from the host, then let the shim read it. */
static int t_host(t_link_t *l, const uint8_t *buf, size_t len) {
    if (rbt_wl_send_frame(l->host, RBT_WL_FRAME_WIRE, buf, (uint32_t)len) != 0) {
        perror("host send");
        exit(1);
    }
    return rbt_wl_handle_host_readable(l->c);
}

/* The host's events are accepted, and reach the client unchanged. */
static bool t_event(t_link_t *l, const uint8_t *buf, size_t len) {
    uint8_t got[128];
    return t_host(l, buf, len) == 0 &&
           recv(l->client, got, sizeof(got), MSG_DONTWAIT) == (ssize_t)len &&
           memcmp(got, buf, len) == 0;
}

/* The host's events end the connection, and the client sees none of them. */
static bool t_event_refused(t_link_t *l, const uint8_t *buf, size_t len) {
    uint8_t b;
    return t_host(l, buf, len) < 0 &&
           recv(l->client, &b, 1u, MSG_DONTWAIT) < 0 &&
           (errno == EAGAIN || errno == EWOULDBLOCK);
}

static size_t t_delete_id(uint8_t *out, uint32_t id) {
    return t_msg(out, WL_DISPLAY_ID, 1u, ARGS(id));
}

static void t_ack(t_link_t *l, uint32_t id) {
    uint8_t buf[16];
    CHECK(t_event(l, buf, t_delete_id(buf, id)));
}

static void t_open_bare(t_link_t *l, bool accel) {
    int cp[2];
    int hp[2];
    l->fds_before = t_open_fds();
    if (socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, cp) != 0 ||
        socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, hp) != 0) {
        perror("socketpair");
        exit(1);
    }
    l->client = cp[0];
    l->shim_client = cp[1];
    l->host = hp[0];
    l->shim_host = hp[1];
    l->c = rbt_wl_conn_new(l->shim_client, l->shim_host);
    if (!l->c || (accel && rbt_wl_conn_enable_dmabuf(l->c) != 0)) {
        fprintf(stderr, "connection setup failed\n");
        exit(1);
    }
}

/* Bind everything with one coalesced write. */
static void t_open(t_link_t *l, bool accel) {
    uint8_t buf[512];
    size_t n;
    t_open_bare(l, accel);
    n = t_msg(buf, WL_DISPLAY_ID, WL_DISPLAY_OP_GET_REGISTRY, ARGS(REG));
    n += t_bind(buf + n, REG, "wl_compositor", 4u, COMP);
    n += t_bind(buf + n, REG, "wl_shm", 1u, SHM);
    n += t_bind(buf + n, REG, "zwp_linux_dmabuf_v1", 3u, FACTORY);
    n += t_msg(buf + n, COMP, WL_COMPOSITOR_OP_CREATE_SURF, ARGS(SURF));
    CHECK(t_pass(l, buf, n));
    CHECK(!accel || l->c->dma->count == T_ACCEL_OBJS);
}

/* Tear down; the shim must not have leaked an fd. */
static void t_close(t_link_t *l) {
    rbt_wl_conn_free(l->c);
    close(l->client);
    close(l->host);
    close(l->shim_client);
    close(l->shim_host);
    CHECK(t_open_fds() == l->fds_before);
}

static void t_params(t_link_t *l, uint32_t id) {
    uint8_t buf[16];
    CHECK(t_pass(l, buf, t_msg(buf, FACTORY, 1u, ARGS(id))));
}

/* Enter just after a successful import; see the top of this file. Takes fd. */
static void t_plane(t_link_t *l, uint32_t id, const uint8_t *add, int fd,
                    uint32_t bytes) {
    rbt_wl_dma_obj_t *params = rbt_wl_dma_find(l->c->dma, id);
    uint8_t want[RBT_WL_DMA_ADD_OUT];
    CHECK(params != NULL && rbt_wl_dma_add_valid(params, add, 28u));
    if (!params) {
        close(fd);
        return;
    }
    CHECK(rbt_wl_dma_set_plane(l->c, params, add, fd, 0u, T_RES, bytes) == 0);
    memcpy(want, add, 28u);
    want[4] = 1u; /* opcode 1, size 32 */
    want[5] = 0u;
    want[6] = 32u;
    want[7] = 0u;
    want[28] = 0x04u;
    want[29] = 0x03u;
    want[30] = 0x02u;
    want[31] = 0x01u;
    CHECK(t_wire(l, want, sizeof(want)));
}

/* A 16x8 buffer whose fences are fd's POLLIN. Takes fd. */
static void t_buffer(t_link_t *l, uint32_t params, uint32_t buffer, int fd) {
    uint8_t buf[64];
    size_t n;
    t_params(l, params);
    (void)t_add(buf, params, 64u);
    t_plane(l, params, buf, fd, 4096u);
    n = t_immed(buf, params, buffer, 16u, 8u);
    n += t_msg(buf + n, params, 0u, NOARGS);
    CHECK(t_pass(l, buf, n));
    t_ack(l, params);
}

static size_t t_attach(uint8_t *out, uint32_t buffer) {
    return t_msg(out, SURF, 1u, ARGS(buffer, 0u, 0u));
}

static size_t t_commit(uint8_t *out) {
    return t_msg(out, SURF, WL_SURFACE_OP_COMMIT, NOARGS);
}

/* ---------- Tests ---------- */

static void test_opt_in(void) {
    t_link_t l;

    CHECK(rbt_wl_virgl_allowed(NULL));
    CHECK(!rbt_wl_virgl_allowed("/tmp/host"));

    t_open(&l, true);
    CHECK(rbt_wl_conn_enable_dmabuf(l.c) < 0);
    t_close(&l);
    CHECK(rbt_wl_conn_enable_dmabuf(NULL) < 0);
}

/* Without the opt-in, dmabuf requests are opaque bytes, as before. */
static void test_not_enabled(void) {
    t_link_t l;
    uint8_t buf[128];
    size_t n;
    int fd = t_memfd(4096u);

    t_open(&l, false);
    CHECK(l.c->dma == NULL);
    CHECK(rbt_wl_is_surface(l.c, SURF));
    n = t_msg(buf, FACTORY, 1u, ARGS(10u));
    n += t_add(buf + n, 10u, 64u);
    CHECK(t_feed(&l, buf, n, &fd, 1u) == 0);
    CHECK(t_wire(&l, buf, 12u));
    CHECK(t_wire(&l, buf + 12, 28u));
    CHECK(t_quiet(&l));
    CHECK(l.c->pending_count == 1u);
    CHECK(t_event(&l, buf, 5u)); /* host payloads are not parsed either */
    t_close(&l);
    close(fd);
}

static void test_bind(void) {
    static const struct { uint32_t version; bool ok; } versions[] = {
        {0u, false}, {1u, false}, {2u, true}, {3u, true}, {4u, false},
    };
    t_link_t l;
    uint8_t buf[256];
    size_t n;
    size_t i;

    for (i = 0u; i < sizeof(versions) / sizeof(versions[0]); i++) {
        t_open_bare(&l, true);
        CHECK(t_pass(&l, buf, t_msg(buf, 1u, 1u, ARGS(REG))));
        n = t_bind(buf, REG, "zwp_linux_dmabuf_v1", versions[i].version, FACTORY);
        CHECK(versions[i].ok ? t_pass(&l, buf, n) : t_refused(&l, buf, n));
        t_close(&l);
    }

    /* Malformed strings: too long for the message, unterminated, embedded NUL. */
    for (i = 0u; i < 3u; i++) {
        t_open(&l, true);
        n = t_bind(buf, REG, "zwp_linux_dmabuf_v1", 3u, 20u);
        if (i == 0u) {
            rbt_put_le32(buf + 12, 200u);
        } else {
            buf[i == 1u ? 16u + 19u : 16u + 4u] = i == 1u ? 'x' : 0u;
        }
        CHECK(t_refused(&l, buf, n));
        t_close(&l);
    }

    /* A client library may use a registry, compositor and factory of its own,
     * and the first ones must stay tracked. */
    t_open(&l, true);
    n = t_msg(buf, 1u, 1u, ARGS(20u));
    n += t_bind(buf + n, 20u, "wl_compositor", 4u, 21u);
    n += t_bind(buf + n, 20u, "zwp_linux_dmabuf_v1", 2u, 22u);
    n += t_msg(buf + n, 22u, 1u, ARGS(23u));
    n += t_msg(buf + n, COMP, 0u, ARGS(24u));
    n += t_msg(buf + n, 21u, 0u, ARGS(25u));
    CHECK(t_pass(&l, buf, n));
    CHECK(rbt_wl_dma_find(l.c->dma, 23u) != NULL);
    CHECK(rbt_wl_dma_find(l.c->dma, 24u) != NULL);
    CHECK(rbt_wl_dma_find(l.c->dma, 25u) != NULL);
    t_close(&l);
}

static void test_ids(void) {
    static const uint32_t bad[] = {0u, 1u, REG, FACTORY, SURF, 0xFF000000u, UINT32_MAX};
    t_link_t l;
    uint8_t buf[16];
    size_t i;
    for (i = 0u; i < sizeof(bad) / sizeof(bad[0]); i++) {
        t_open(&l, true);
        CHECK(t_refused(&l, buf, t_msg(buf, FACTORY, 1u, ARGS(bad[i]))));
        t_close(&l);
    }
}

/* The same IDs over and over, for each format and modifier. */
static void test_lifecycle_and_reuse(void) {
    t_link_t l;
    uint8_t buf[256];
    size_t n;
    unsigned i;
    int fds;

    t_open(&l, true);
    fds = t_open_fds();
    for (i = 0u; i < 4u; i++) {
        uint32_t format = (i & 1u) != 0u ? 0x34324258u : 0x34324241u;
        bool implicit = (i & 2u) != 0u;

        t_params(&l, 10u);
        (void)t_msg(buf, 10u, 1u, ARGS(0u, 0u, 1280u * 4u,
                                       implicit ? 0x00FFFFFFu : 0u,
                                       implicit ? 0xFFFFFFFFu : 0u));
        t_plane(&l, 10u, buf, t_memfd(4096u), 1280u * 4u * 800u);

        n = t_msg(buf, 10u, 3u, ARGS(11u, 1280u, 800u, format, 0u));
        n += t_msg(buf + n, 10u, 0u, NOARGS);
        n += t_attach(buf + n, 11u);
        n += t_commit(buf + n);
        CHECK(t_pass(&l, buf, n)); /* a memfd always polls readable */
        t_ack(&l, 10u);
        CHECK(l.c->dma->count == T_ACCEL_OBJS + 1u);
        CHECK(t_open_fds() == fds + 1);

        CHECK(t_pass(&l, buf, t_msg(buf, 11u, 0u, NOARGS)));
        CHECK(l.c->dma->count == T_ACCEL_OBJS + 1u); /* held until the ack */
        CHECK(t_open_fds() == fds + 1);
        t_ack(&l, 11u);
        CHECK(l.c->dma->count == T_ACCEL_OBJS);
        CHECK(t_open_fds() == fds);
    }

    /* Params destroyed with a plane that never became a buffer. */
    t_params(&l, 10u);
    (void)t_add(buf, 10u, 64u);
    t_plane(&l, 10u, buf, t_memfd(4096u), 4096u);
    CHECK(t_open_fds() == fds + 1);
    CHECK(t_pass(&l, buf, t_msg(buf, 10u, 0u, NOARGS)));
    CHECK(t_open_fds() == fds + 1);
    t_ack(&l, 10u);
    CHECK(t_open_fds() == fds);
    t_close(&l);
}

static void test_delete_id(void) {
    t_link_t l;
    uint8_t buf[128];
    size_t n;
    unsigned i;
    int fds;

    /* Only the matching ack, here coalesced after other events, releases a
     * destroyed buffer. Its ID then works again. */
    t_open(&l, true);
    fds = t_open_fds();
    t_buffer(&l, 10u, 11u, t_memfd(4096u));
    CHECK(t_pass(&l, buf, t_msg(buf, 11u, 0u, NOARGS)));
    n = t_msg(buf, 11u, 0u, NOARGS);              /* wl_buffer.release */
    n += t_delete_id(buf + n, 12u);
    n += t_msg(buf + n, 12u, 1u, ARGS(11u));      /* not wl_display's */
    n += t_msg(buf + n, WL_DISPLAY_ID, 0u, ARGS(11u, 0u, 0u)); /* error */
    CHECK(t_event(&l, buf, n));
    CHECK(rbt_wl_dma_find(l.c->dma, 11u) != NULL);
    CHECK(t_open_fds() == fds + 1);
    n = t_msg(buf, 12u, 0u, ARGS(0u));
    n += t_delete_id(buf + n, 11u);
    CHECK(t_event(&l, buf, n));
    CHECK(rbt_wl_dma_find(l.c->dma, 11u) == NULL);
    CHECK(t_open_fds() == fds);
    t_ack(&l, 11u); /* a repeat matches nothing */
    t_buffer(&l, 10u, 11u, t_memfd(4096u));
    n = t_attach(buf, 11u);
    n += t_commit(buf + n);
    CHECK(t_pass(&l, buf, n));
    t_close(&l);

    /* An ack for a live buffer. */
    t_open(&l, true);
    fds = t_open_fds();
    t_buffer(&l, 10u, 11u, t_memfd(4096u));
    CHECK(t_event_refused(&l, buf, t_delete_id(buf, 11u)));
    CHECK(t_open_fds() == fds + 1);
    t_close(&l);

    /* Using or reallocating the ID before the ack. */
    for (i = 0u; i < 7u; i++) {
        t_open(&l, true);
        t_buffer(&l, 10u, 11u, t_memfd(4096u));
        CHECK(t_pass(&l, buf, t_msg(buf, 11u, 0u, NOARGS)));
        switch (i) {
        case 0u: n = t_msg(buf, 11u, 0u, NOARGS); break; /* second destroy */
        case 1u: n = t_attach(buf, 11u); break;
        case 2u: n = t_msg(buf, FACTORY, 1u, ARGS(11u)); break;
        case 3u: n = t_msg(buf, WL_DISPLAY_ID, WL_DISPLAY_OP_SYNC, ARGS(11u)); break;
        case 4u: n = t_msg(buf, SURF, 3u, ARGS(11u)); break; /* frame */
        case 5u: n = t_msg(buf, COMP, 1u, ARGS(11u)); break; /* create_region */
        default:
            t_params(&l, 12u);
            (void)t_add(buf, 12u, 64u);
            t_plane(&l, 12u, buf, t_memfd(4096u), 4096u);
            n = t_immed(buf, 12u, 11u, 16u, 8u);
            break;
        }
        CHECK(t_refused(&l, buf, n));
        t_close(&l);
    }

    /* Payloads that are not whole messages, after a good event. */
    for (i = 0u; i < 5u; i++) {
        t_open(&l, true);
        n = t_msg(buf, 12u, 0u, NOARGS);
        switch (i) {
        case 0u: memset(buf + n, 0, 4u); n += 4u; break;        /* half a header */
        case 1u: n += t_delete_id(buf + n, 11u) - 4u; break;    /* cut short */
        case 2u: rbt_put_le32(buf + 4, 4u << 16); break;        /* too small */
        case 3u: rbt_put_le32(buf + 4, 10u << 16); n += 2u; break; /* unaligned */
        default: n += t_msg(buf + n, WL_DISPLAY_ID, 1u, NOARGS); break; /* no ID */
        }
        CHECK(t_event_refused(&l, buf, n));
        t_close(&l);
    }
}

/*
 * One GEM handle in a params and two buffers, as repeated imports of a dma-buf
 * give. There is no render node here, so an attempt to close the handle fails
 * with EBADF: events pass while another entry holds it, and the last release
 * tries to close it and, failing, ends the connection.
 */
static void test_shared_handle(void) {
    t_link_t l;
    rbt_wl_dma_obj_t *params;
    rbt_wl_dma_obj_t *buffer;
    uint8_t buf[64];
    uint32_t id;
    int fds;

    t_open(&l, true);
    CHECK(l.c->dma->node == -1);
    fds = t_open_fds();
    for (id = 10u; id < 13u; id++) {
        t_params(&l, id);
        (void)t_add(buf, id, 64u);
        t_plane(&l, id, buf, t_memfd(4096u), 4096u);
        params = rbt_wl_dma_find(l.c->dma, id);
        CHECK(params != NULL);
        if (!params) {
            break;
        }
        params->handle = 7u;
        if (id < 12u) { /* the handle moves to the buffer, 20 or 21 */
            CHECK(t_pass(&l, buf, t_immed(buf, id, id + 10u, 16u, 8u)));
            buffer = rbt_wl_dma_find(l.c->dma, id + 10u);
            CHECK(params->handle == 0u && buffer && buffer->handle == 7u);
        }
    }
    CHECK(t_open_fds() == fds + 3);

    CHECK(t_pass(&l, buf, t_msg(buf, 20u, 0u, NOARGS)));
    CHECK(t_pass(&l, buf, t_msg(buf, 21u, 0u, NOARGS)));
    CHECK(t_pass(&l, buf, t_msg(buf, 12u, 0u, NOARGS)));
    t_ack(&l, 20u);
    t_ack(&l, 12u); /* 21 is destroyed too, but still holds the handle */
    CHECK(t_open_fds() == fds + 1);
    CHECK(t_event_refused(&l, buf, t_delete_id(buf, 21u)));
    CHECK(rbt_wl_dma_find(l.c->dma, 21u) == NULL); /* no second close */
    CHECK(t_open_fds() == fds);
    t_close(&l);
}

static void test_add_shape(void) {
    static const uint32_t bad[][5] = {
        {1u, 0u, 64u, 0u, 0u},                   /* plane index */
        {0u, 4u, 64u, 0u, 0u},                   /* offset */
        {0u, 0u, 0u, 0u, 0u},                    /* stride */
        {0u, 0u, 66u, 0u, 0u},
        {0u, 0u, 1280u * 4u + 4u, 0u, 0u},
        {0u, 0u, 0x80000000u, 0u, 0u},
        {0u, 0u, 64u, 0u, 1u},                   /* modifier */
        {0u, 0u, 64u, 0x00FFFFFFu, 0u},
        {0u, 0u, 64u, 0u, 0xFFFFFFFFu},
        {0u, 0u, 64u, 0xFFFFFFFFu, 0xFFFFFFFFu},
    };
    rbt_wl_dma_obj_t params;
    uint8_t buf[64];
    size_t i;

    memset(&params, 0, sizeof(params));
    params.kind = RBT_WL_DMA_PARAMS;
    params.fd = -1;
    for (i = 0u; i < sizeof(bad) / sizeof(bad[0]); i++) {
        CHECK(!rbt_wl_dma_add_valid(&params, buf, (uint32_t)t_msg(buf, 10u, 1u, bad[i], 5u)));
    }
    CHECK(t_add(buf, 10u, 64u) == 28u);
    CHECK(rbt_wl_dma_add_valid(&params, buf, 28u));
    CHECK(!rbt_wl_dma_add_valid(&params, buf, 24u));
    CHECK(!rbt_wl_dma_add_valid(&params, buf, 32u));
    params.fd = 0; /* already has a plane */
    CHECK(!rbt_wl_dma_add_valid(&params, buf, 28u));
    params.fd = -1;
    params.used = true;
    CHECK(!rbt_wl_dma_add_valid(&params, buf, 28u));
}

/* Real adds over the socket, all of which must fail. */
static void test_add_refused(void) {
    t_link_t l;
    uint8_t buf[128];
    size_t n;
    int fd = t_memfd(4096u);
    int pfd[2];
    unsigned i;

    /* Well-formed, but the fd is not a dma-buf: a memfd, a pipe, a device. */
    CHECK(pipe2(pfd, O_CLOEXEC) == 0);
    for (i = 0u; i < 3u; i++) {
        int null_fd = open("/dev/null", O_RDWR | O_CLOEXEC);
        int send_fd = i == 0u ? fd : i == 1u ? pfd[0] : null_fd;
        uint32_t handle = 0u;
        uint32_t res = 0u;
        uint32_t bytes = 0u;
        CHECK(null_fd >= 0);
        t_open(&l, true);
        CHECK(rbt_wl_dma_import(l.c->dma, send_fd, &handle, &res, &bytes) < 0);
        CHECK(handle == 0u && res == 0u && bytes == 0u);
        t_params(&l, 10u);
        CHECK(t_feed(&l, buf, t_add(buf, 10u, 64u), &send_fd, 1u) < 0);
        CHECK(l.c->dma->node == -1); /* never opened */
        CHECK(t_quiet(&l));
        CHECK(l.c->pending_count == 0u);
        t_close(&l);
        close(null_fd);
    }
    close(pfd[0]);
    close(pfd[1]);

    /* No fd. */
    t_open(&l, true);
    t_params(&l, 10u);
    CHECK(t_refused(&l, buf, t_add(buf, 10u, 64u)));
    t_close(&l);

    /* The host's 32-byte form, forged by the client. */
    t_open(&l, true);
    t_params(&l, 10u);
    n = t_msg(buf, 10u, 1u, ARGS(0u, 0u, 64u, 0u, 0u, 7u));
    CHECK(n == 32u);
    CHECK(t_feed(&l, buf, n, &fd, 1u) < 0);
    CHECK(t_quiet(&l));
    t_close(&l);

    /* Either form on an ID that is not a params, or no longer is one. */
    for (i = 0u; i < 4u; i++) {
        t_open(&l, true);
        if ((i & 1u) != 0u) {
            t_params(&l, 10u);
            CHECK(t_pass(&l, buf, t_msg(buf, 10u, 0u, NOARGS)));
        }
        n = (i & 2u) != 0u ? t_msg(buf, 10u, 1u, ARGS(0u, 0u, 64u, 0u, 0u, 7u))
                           : t_add(buf, 10u, 64u);
        CHECK(t_feed(&l, buf, n, &fd, 1u) < 0);
        CHECK(t_quiet(&l));
        t_close(&l);
    }

    /* A second plane. */
    t_open(&l, true);
    t_params(&l, 10u);
    (void)t_add(buf, 10u, 64u);
    t_plane(&l, 10u, buf, t_memfd(4096u), 4096u);
    CHECK(t_feed(&l, buf, t_add(buf, 10u, 64u), &fd, 1u) < 0);
    CHECK(t_quiet(&l));
    t_close(&l);
    close(fd);
}

static void test_create_immed(void) {
    /* The plane has a stride of 64 and 512 bytes: exactly 16x8. */
    static const struct { uint32_t args[5]; bool ok; } cases[] = {
        {{11u, 16u, 8u, 0x34324241u, 0u}, true},
        {{11u, 16u, 9u, 0x34324241u, 0u}, false},          /* past the resource */
        {{11u, 16u, 0u, 0x34324241u, 0u}, false},
        {{11u, 0u, 8u, 0x34324241u, 0u}, false},
        {{11u, 15u, 8u, 0x34324241u, 0u}, false},          /* not tight */
        {{11u, 17u, 8u, 0x34324241u, 0u}, false},
        {{11u, 0x40000010u, 8u, 0x34324241u, 0u}, false},  /* width * 4 wraps */
        {{11u, 16u, 0x04000000u, 0x34324241u, 0u}, false}, /* span wraps to 0 */
        {{11u, 16u, 0xFFFFFFFFu, 0x34324241u, 0u}, false},
        {{11u, 16u, 8u, 0x34325241u, 0u}, false},          /* AR24 */
        {{11u, 16u, 8u, 0u, 0u}, false},
        {{11u, 16u, 8u, 0x34324241u, 1u}, false},          /* flags */
        {{0u, 16u, 8u, 0x34324241u, 0u}, false},           /* buffer ID */
        {{10u, 16u, 8u, 0x34324241u, 0u}, false},
        {{SURF, 16u, 8u, 0x34324241u, 0u}, false},
    };
    t_link_t l;
    uint8_t buf[64];
    size_t n;
    size_t i;

    for (i = 0u; i < sizeof(cases) / sizeof(cases[0]); i++) {
        t_open(&l, true);
        t_params(&l, 10u);
        (void)t_add(buf, 10u, 64u);
        t_plane(&l, 10u, buf, t_memfd(4096u), 512u);
        n = t_msg(buf, 10u, 3u, cases[i].args, 5u);
        CHECK(cases[i].ok ? t_pass(&l, buf, n) : t_refused(&l, buf, n));
        t_close(&l);
    }

    /* One row over the limit, though the resource is large enough. */
    t_open(&l, true);
    t_params(&l, 10u);
    (void)t_add(buf, 10u, 64u);
    t_plane(&l, 10u, buf, t_memfd(4096u), 1u << 20);
    CHECK(t_refused(&l, buf, t_immed(buf, 10u, 11u, 16u, 801u)));
    t_close(&l);

    /* No plane. */
    t_open(&l, true);
    t_params(&l, 10u);
    CHECK(t_refused(&l, buf, t_immed(buf, 10u, 11u, 16u, 8u)));
    t_close(&l);

    /* The asynchronous create, a short create_immed, then a used params. */
    for (i = 0u; i < 3u; i++) {
        t_open(&l, true);
        t_params(&l, 10u);
        (void)t_add(buf, 10u, 64u);
        t_plane(&l, 10u, buf, t_memfd(4096u), 512u);
        if (i == 0u) {
            n = t_msg(buf, 10u, 2u, ARGS(16u, 8u, 0x34324241u, 0u));
        } else if (i == 1u) {
            n = t_msg(buf, 10u, 3u, ARGS(11u, 16u, 8u, 0x34324241u));
        } else {
            CHECK(t_pass(&l, buf, t_immed(buf, 10u, 11u, 16u, 8u)));
            n = t_immed(buf, 10u, 12u, 16u, 8u);
        }
        CHECK(t_refused(&l, buf, n));
        t_close(&l);
    }
}

static void test_fragments_and_fd_order(void) {
    t_link_t l;
    uint8_t buf[128];
    uint8_t got[128];
    uint16_t type = 0u;
    size_t n;
    size_t i;
    int fds[2];

    /* One byte at a time: nothing is forwarded until a message is whole. */
    fds[0] = t_memfd(4096u);
    fds[1] = t_memfd(4096u);
    t_open(&l, true);
    n = t_msg(buf, FACTORY, 1u, ARGS(10u));
    for (i = 0u; i < n; i++) {
        CHECK(t_quiet(&l));
        CHECK(t_feed(&l, buf + i, 1u, NULL, 0u) == 0);
    }
    CHECK(t_wire(&l, buf, n));

    /* An add split in three keeps the fd that came with its first bytes. */
    n = t_add(buf, 10u, 64u);
    CHECK(t_feed(&l, buf, 5u, fds, 1u) == 0);
    CHECK(t_feed(&l, buf + 5, 15u, NULL, 0u) == 0);
    CHECK(l.c->pending_count == 1u);
    CHECK(t_feed(&l, buf + 20, n - 20u, NULL, 0u) < 0); /* a memfd */
    CHECK(l.c->pending_count == 0u);
    CHECK(t_quiet(&l));
    t_close(&l);

    /* Coalesced, each request takes its own fd: the pool the first, whose
     * contents prove it, and the add the second. */
    CHECK(pwrite(fds[0], "first", 5u, 0) == 5);
    CHECK(pwrite(fds[1], "other", 5u, 0) == 5);
    t_open(&l, true);
    n = t_msg(buf, FACTORY, 1u, ARGS(10u));
    n += t_msg(buf + n, SHM, WL_SHM_OP_CREATE_POOL, ARGS(30u, 8u));
    n += t_add(buf + n, 10u, 64u);
    CHECK(t_feed(&l, buf, n, fds, 2u) < 0);
    CHECK(t_wire(&l, buf, 12u));
    CHECK(t_frame(&l, &type, got, sizeof(got)) == 8 && type == RBT_WL_FRAME_SHM_CREATE);
    CHECK(t_frame(&l, &type, got, sizeof(got)) == 20 && type == RBT_WL_FRAME_SHM_DATA);
    CHECK(memcmp(got + RBT_WL_SHM_DATA_HDR_SIZE, "first\0\0\0", 8u) == 0);
    CHECK(t_wire(&l, buf + 12, 16u));
    CHECK(t_quiet(&l));
    CHECK(l.c->pending_count == 0u);
    t_close(&l);
    close(fds[0]);
    close(fds[1]);

    /* Impossible sizes, after a good message in the same write. */
    for (i = 0u; i < 2u; i++) {
        t_open(&l, true);
        n = t_msg(buf, FACTORY, 1u, ARGS(10u));
        (void)t_msg(buf + n, 10u, 0u, NOARGS);
        rbt_put_le32(buf + n + 4, (i == 0u ? 4u : 10u) << 16);
        CHECK(t_feed(&l, buf, n + 8u, NULL, 0u) < 0);
        CHECK(t_wire(&l, buf, n));
        CHECK(t_quiet(&l));
        t_close(&l);
    }
}

/* More fds than fit in one read, or in the queue, must all be closed. */
static void test_fd_floods(void) {
    t_link_t l;
    uint8_t buf[64];
    int fds[20];
    size_t i;
    int fd = t_memfd(16u);

    for (i = 0u; i < 20u; i++) {
        fds[i] = fd;
    }
    (void)t_add(buf, 10u, 64u);

    t_open(&l, true);
    CHECK(t_feed(&l, buf, 1u, fds, 20u) < 0); /* truncated */
    t_close(&l);

    t_open(&l, true);
    CHECK(t_feed(&l, buf, 1u, fds, 16u) == 0);
    CHECK((fcntl(l.c->pending_fds[0], F_GETFD) & FD_CLOEXEC) != 0);
    CHECK(t_feed(&l, buf + 1, 1u, fds, 10u) == 0);
    CHECK(l.c->pending_count == 26u);
    CHECK(t_feed(&l, buf + 2, 1u, fds, 16u) < 0); /* 10 too many */
    CHECK(l.c->pending_count == RBT_WL_MAX_PENDING_FDS);
    t_close(&l);
    close(fd);
}

static void test_disconnect(void) {
    t_link_t l;
    uint8_t buf[64];
    int fd = t_memfd(16u);

    t_open(&l, true);
    t_buffer(&l, 10u, 11u, t_memfd(4096u)); /* a buffer */
    t_buffer(&l, 10u, 14u, t_memfd(4096u)); /* one awaiting its delete_id */
    CHECK(t_pass(&l, buf, t_msg(buf, 14u, 0u, NOARGS)));
    t_params(&l, 12u);
    (void)t_add(buf, 12u, 64u);
    t_plane(&l, 12u, buf, t_memfd(4096u), 4096u); /* a params with a plane */
    t_params(&l, 13u);
    CHECK(t_feed(&l, buf, 8u, &fd, 1u) == 0); /* half an add */
    CHECK(shutdown(l.client, SHUT_WR) == 0);
    CHECK(rbt_wl_handle_client_readable(l.c) == 1);
    t_close(&l);
    close(fd);
}

static void t_on_alarm(int sig) {
    (void)sig;
}

static void test_wait(void) {
    struct sigaction sa;
    struct sigaction old;
    struct itimerval timer;
    struct timespec a;
    struct timespec b;
    int64_t ms;
    int pfd[2];

    CHECK(pipe2(pfd, O_CLOEXEC) == 0);
    CHECK(rbt_wl_dma_wait(pfd[0], 20) < 0);

    /* Constant interruptions end the wait early instead of extending it. */
    memset(&sa, 0, sizeof(sa));
    sa.sa_handler = t_on_alarm;
    CHECK(sigaction(SIGALRM, &sa, &old) == 0);
    memset(&timer, 0, sizeof(timer));
    timer.it_value.tv_usec = 5000;
    timer.it_interval.tv_usec = 5000;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &a) == 0);
    CHECK(setitimer(ITIMER_REAL, &timer, NULL) == 0);
    CHECK(rbt_wl_dma_wait(pfd[0], 10000) < 0);
    memset(&timer, 0, sizeof(timer));
    CHECK(setitimer(ITIMER_REAL, &timer, NULL) == 0);
    CHECK(clock_gettime(CLOCK_MONOTONIC, &b) == 0);
    CHECK(sigaction(SIGALRM, &old, NULL) == 0);
    ms = ((int64_t)b.tv_sec - (int64_t)a.tv_sec) * 1000 +
         ((int64_t)b.tv_nsec - (int64_t)a.tv_nsec) / 1000000;
    CHECK(ms < 5000);

    CHECK(write(pfd[1], "x", 1u) == 1);
    CHECK(rbt_wl_dma_wait(pfd[0], 0) == 0);
    close(pfd[1]);
    CHECK(rbt_wl_dma_wait(pfd[0], 1000) < 0); /* readable, but hung up */
    close(pfd[0]);
    CHECK(rbt_wl_dma_wait(pfd[0], 1000) < 0); /* POLLNVAL */
}

/* A pipe's read end stands in for the fences: readable is signalled. */
static void test_commit_sync(void) {
    t_link_t l;
    uint8_t buf[128];
    uint8_t byte;
    size_t n;
    unsigned i;
    int pfd[2];

    t_open(&l, true);
    CHECK(pipe2(pfd, O_CLOEXEC) == 0);
    CHECK(write(pfd[1], "x", 1u) == 1);
    t_buffer(&l, 10u, 11u, pfd[0]);
    n = t_attach(buf, 11u);
    n += t_commit(buf + n);
    CHECK(t_pass(&l, buf, n));

    /* Never signalled from here on, so only a commit that has no reason to
     * wait succeeds: no new attach, an attach since replaced, another buffer. */
    CHECK(read(pfd[0], &byte, 1u) == 1);
    close(pfd[1]);
    CHECK(t_pass(&l, buf, t_commit(buf)));
    n = t_attach(buf, 11u);
    n += t_attach(buf + n, 0u);
    n += t_commit(buf + n);
    n += t_attach(buf + n, 99u);
    n += t_commit(buf + n);
    CHECK(t_pass(&l, buf, n));

    /* Each attach waits again. The attach passes; its commit must not. */
    n = t_attach(buf, 11u);
    n += t_commit(buf + n);
    CHECK(t_feed(&l, buf, n, NULL, 0u) < 0);
    CHECK(t_wire(&l, buf, 20u));
    CHECK(t_quiet(&l));
    t_close(&l);

    /* The buffer is destroyed between attach and commit. The commit is refused
     * before the ack, and after it even if the ID names a new buffer, whose
     * memfd would pass the wait. A new attach is what makes that one usable. */
    for (i = 0u; i < 3u; i++) {
        t_open(&l, true);
        t_buffer(&l, 10u, 11u, t_memfd(4096u));
        n = t_attach(buf, 11u);
        n += t_msg(buf + n, 11u, 0u, NOARGS);
        CHECK(t_pass(&l, buf, n));
        if (i > 0u) {
            t_ack(&l, 11u);
            t_buffer(&l, 10u, 11u, t_memfd(4096u));
        }
        if (i == 2u) {
            n = t_attach(buf, 11u);
            n += t_commit(buf + n);
            CHECK(t_pass(&l, buf, n));
        } else {
            CHECK(t_refused(&l, buf, t_commit(buf)));
        }
        t_close(&l);
    }

    /* Attaching something that is not a buffer. */
    t_open(&l, true);
    CHECK(t_refused(&l, buf, t_attach(buf, FACTORY)));
    t_close(&l);
}

/* A surface that cannot be tracked could be committed without a wait. */
static void test_table_full(void) {
    t_link_t l;
    uint8_t buf[16];
    uint32_t id;
    bool ok = true;

    t_open(&l, true);
    for (id = 1000u; ok && id < 1000u + RBT_WL_DMA_MAX_OBJS - T_ACCEL_OBJS; id++) {
        ok = t_pass(&l, buf, t_msg(buf, COMP, 0u, ARGS(id)));
    }
    CHECK(ok);
    CHECK(l.c->dma->count == RBT_WL_DMA_MAX_OBJS);

    /* Destroyed objects count until their ack. */
    CHECK(t_pass(&l, buf, t_msg(buf, 1000u, 0u, NOARGS)));
    CHECK(l.c->dma->count == RBT_WL_DMA_MAX_OBJS);
    t_ack(&l, 1000u);
    CHECK(t_pass(&l, buf, t_msg(buf, COMP, 0u, ARGS(1000u))));
    CHECK(t_pass(&l, buf, t_msg(buf, 1001u, 0u, NOARGS)));
    CHECK(t_refused(&l, buf, t_msg(buf, COMP, 0u, ARGS(id))));
    t_close(&l);
}

static void t_shm(bool accel) {
    t_link_t l;
    uint8_t buf[128];
    uint8_t got[1024];
    uint16_t type = 0u;
    uint32_t pool = 0u;
    uint32_t off = 0u;
    uint32_t len = 0u;
    size_t n;
    int fd = t_memfd(512u);

    t_open(&l, accel);
    n = t_msg(buf, SHM, WL_SHM_OP_CREATE_POOL, ARGS(30u, 512u));
    CHECK(t_feed(&l, buf, n, &fd, 1u) == 0);
    CHECK(t_frame(&l, &type, got, sizeof(got)) == 8 && type == RBT_WL_FRAME_SHM_CREATE);
    CHECK(t_wire(&l, buf, n)); /* all zero, so no data yet */

    n = t_msg(buf, 30u, 0u, ARGS(31u, 0u, 16u, 8u, 64u, 0u));
    n += t_attach(buf + n, 31u);
    CHECK(t_pass(&l, buf, n));

    /* A commit mirrors what the client drew, before the commit itself. */
    CHECK(pwrite(fd, "pixels", 6u, 100) == 6);
    n = t_commit(buf);
    CHECK(t_feed(&l, buf, n, NULL, 0u) == 0);
    CHECK(t_frame(&l, &type, got, sizeof(got)) == 12 + 512 && type == RBT_WL_FRAME_SHM_DATA);
    CHECK(rbt_wl_decode_shm_data_hdr(got, 12u + 512u, &pool, &off, &len) == RBT_PROTO_OK);
    CHECK(pool == 30u && off == 0u && len == 512u);
    CHECK(memcmp(got + 12 + 100, "pixels", 6u) == 0);
    CHECK(t_wire(&l, buf, n));
    CHECK(t_quiet(&l));

    /* The pool outlives its destroy until its last buffer goes. */
    n = t_msg(buf, 30u, 1u, NOARGS);
    CHECK(t_feed(&l, buf, n, NULL, 0u) == 0);
    CHECK(t_quiet(&l));
    CHECK(t_feed(&l, buf + n, t_msg(buf + n, 31u, 0u, NOARGS), NULL, 0u) == 0);
    CHECK(t_wire(&l, buf + n, 8u));
    CHECK(t_wire(&l, buf, 8u));
    CHECK(t_frame(&l, &type, got, sizeof(got)) == 4 && type == RBT_WL_FRAME_SHM_CLOSE);
    CHECK(t_quiet(&l));
    t_close(&l);
    close(fd);
}

/* An ID names a SHM object or a dma-buf one, never both. */
static void test_shm_id_collisions(void) {
    t_link_t l;
    uint8_t buf[64];
    uint8_t got[16];
    uint16_t type = 0u;
    unsigned i;
    int fd = t_memfd(512u);

    for (i = 0u; i < 4u; i++) {
        t_open(&l, true);
        if (i == 0u) {
            t_params(&l, 30u);
            CHECK(t_feed(&l, buf, t_msg(buf, SHM, 0u, ARGS(30u, 512u)), &fd, 1u) < 0);
        } else {
            CHECK(t_feed(&l, buf, t_msg(buf, SHM, 0u, ARGS(30u, 512u)), &fd, 1u) == 0);
            CHECK(t_frame(&l, &type, got, sizeof(got)) == 8);
            CHECK(t_wire(&l, buf, 16u));
            if (i == 1u) {
                CHECK(t_refused(&l, buf, t_msg(buf, FACTORY, 1u, ARGS(30u))));
            } else if (i == 2u) {
                CHECK(t_pass(&l, buf, t_msg(buf, 30u, 0u,
                                            ARGS(31u, 0u, 16u, 8u, 64u, 0u))));
                CHECK(t_refused(&l, buf, t_msg(buf, FACTORY, 1u, ARGS(31u))));
            } else {
                t_params(&l, 31u);
                CHECK(t_refused(&l, buf, t_msg(buf, 30u, 0u,
                                               ARGS(31u, 0u, 16u, 8u, 64u, 0u))));
            }
        }
        CHECK(t_quiet(&l));
        t_close(&l);
    }
    close(fd);
}

int main(void) {
    test_opt_in();
    test_not_enabled();
    test_bind();
    test_ids();
    test_lifecycle_and_reuse();
    test_delete_id();
    test_shared_handle();
    test_add_shape();
    test_add_refused();
    test_create_immed();
    test_fragments_and_fd_order();
    test_fd_floods();
    test_disconnect();
    test_wait();
    test_commit_sync();
    test_table_full();
    t_shm(false);
    t_shm(true);
    test_shm_id_collisions();
    printf("test_wl_dmabuf: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}
