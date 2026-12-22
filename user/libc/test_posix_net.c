/* Standalone host C11 test suite for user/libc/rbt_posix_net.{h,c}.
 *
 * Uses a pure in-memory loopback fake network & DNS capability provider.
 * Zero host sockets, zero ambient network authority, zero global mutable state.
 */
#include "rbt_posix_net.h"

#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define RUN_TEST(passed_counter, fn)                    \
    do {                                                \
        fn();                                           \
        (passed_counter)++;                             \
        printf("[PASS] %s\n", #fn);                     \
    } while (0)

/* --------------------------------------------------------------------------
 * Pure in-memory loopback fake network & DNS capability provider
 * -------------------------------------------------------------------------- */

#define FAKE_MAX_SOCKS    32U
#define FAKE_STREAM_CAP   2048U
#define FAKE_DGRAM_MAX    16U
#define FAKE_DGRAM_LEN    256U
#define FAKE_ACCEPT_MAX   8U

typedef struct fake_dgram {
    uint8_t                data[FAKE_DGRAM_LEN];
    size_t                 len;
    rbt_sockaddr_storage_t src;
    rbt_socklen_t          src_len;
} fake_dgram_t;

typedef struct fake_sock {
    bool                   in_use;
    int                    domain;
    int                    type;
    int                    protocol;
    bool                   bound;
    bool                   listening;
    bool                   connected;
    bool                   shut_rd;
    bool                   shut_wr;
    bool                   reuseaddr;
    int                    rcvbuf;
    int                    sndbuf;
    int                    nodelay;
    int                    pending_so_error;
    int                    peer_id; /* -1 if unconnected */
    rbt_sockaddr_storage_t local_addr;
    rbt_socklen_t          local_len;
    rbt_sockaddr_storage_t peer_addr;
    rbt_socklen_t          peer_len;

    /* TCP receive ring buffer (written by peer's send). */
    uint8_t rx_buf[FAKE_STREAM_CAP];
    size_t  rx_head;
    size_t  rx_len;

    /* Pending accepted connections (server socket indices). */
    int    accept_q[FAKE_ACCEPT_MAX];
    size_t accept_head;
    size_t accept_len;

    /* UDP datagram queue. */
    fake_dgram_t dg_q[FAKE_DGRAM_MAX];
    size_t       dg_head;
    size_t       dg_len;
} fake_sock_t;

typedef struct fake_dns_entry {
    const char *host;
    int         family;
    const char *ip_literal;
    int         socktype;
} fake_dns_entry_t;

typedef struct fake_net {
    fake_sock_t             socks[FAKE_MAX_SOCKS];
    uint16_t                next_ephemeral_port;
    bool                    revoked;
    int                     open_count;
    int                     close_count;
    int                     resolve_calls;
    int                     resolve_forced_err;
    const fake_dns_entry_t *dns_table;
    size_t                  dns_count;
} fake_net_t;

static void fake_net_init(fake_net_t *fn) {
    memset(fn, 0, sizeof(*fn));
    fn->next_ephemeral_port = 40000;
    for (size_t i = 0; i < FAKE_MAX_SOCKS; i++) {
        fn->socks[i].peer_id = -1;
    }
}

static uint16_t sa_port(const rbt_sockaddr_storage_t *ss) {
    if (ss->ss_family == RBT_AF_INET) return rbt_ntohs(ss->sin.sin_port);
    if (ss->ss_family == RBT_AF_INET6) return rbt_ntohs(ss->sin6.sin6_port);
    return 0;
}

static void sa_set_port(rbt_sockaddr_storage_t *ss, uint16_t port_host) {
    if (ss->ss_family == RBT_AF_INET) ss->sin.sin_port = rbt_htons(port_host);
    else if (ss->ss_family == RBT_AF_INET6) ss->sin6.sin6_port = rbt_htons(port_host);
}

static bool sa_same_addr_port(const rbt_sockaddr_storage_t *a,
                              const rbt_sockaddr_storage_t *b) {
    if (a->ss_family != b->ss_family) return false;
    if (a->ss_family == RBT_AF_INET) {
        return a->sin.sin_port == b->sin.sin_port &&
               memcmp(a->sin.sin_addr.s_addr, b->sin.sin_addr.s_addr, 4) == 0;
    }
    if (a->ss_family == RBT_AF_INET6) {
        return a->sin6.sin6_port == b->sin6.sin6_port &&
               memcmp(a->sin6.sin6_addr.s6_addr, b->sin6.sin6_addr.s6_addr, 16) == 0;
    }
    return false;
}

static bool sa_is_wildcard(const rbt_sockaddr_storage_t *ss) {
    static const uint8_t z16[16] = { 0 };
    if (ss->ss_family == RBT_AF_INET) {
        return memcmp(ss->sin.sin_addr.s_addr, z16, 4) == 0;
    }
    if (ss->ss_family == RBT_AF_INET6) {
        return memcmp(ss->sin6.sin6_addr.s6_addr, z16, 16) == 0;
    }
    return false;
}

static int fake_alloc_sock(fake_net_t *fn, int domain, int type, int protocol) {
    for (size_t i = 0; i < FAKE_MAX_SOCKS; i++) {
        if (!fn->socks[i].in_use) {
            fake_sock_t *s = &fn->socks[i];
            memset(s, 0, sizeof(*s));
            s->in_use = true;
            s->domain = domain;
            s->type = type;
            s->protocol = protocol;
            s->peer_id = -1;
            s->rcvbuf = 4096;
            s->sndbuf = 4096;
            fn->open_count++;
            return (int)i;
        }
    }
    return -EMFILE;
}

static fake_sock_t *fake_get(fake_net_t *fn, int64_t h) {
    if (h < 0 || (size_t)h >= FAKE_MAX_SOCKS) return NULL;
    if (!fn->socks[h].in_use) return NULL;
    return &fn->socks[h];
}

static int fake_find_target(fake_net_t *fn, int type, bool need_listen,
                            const rbt_sockaddr_storage_t *dst) {
    for (size_t i = 0; i < FAKE_MAX_SOCKS; i++) {
        const fake_sock_t *s = &fn->socks[i];
        if (!s->in_use || !s->bound || s->type != type) continue;
        if (need_listen && !s->listening) continue;
        if (s->domain != dst->ss_family) continue;
        if (sa_port(&s->local_addr) != sa_port(dst)) continue;
        if (sa_is_wildcard(&s->local_addr) || sa_same_addr_port(&s->local_addr, dst)) {
            return (int)i;
        }
    }
    return -1;
}

static void fake_autobind(fake_net_t *fn, fake_sock_t *s) {
    if (s->bound) return;
    memset(&s->local_addr, 0, sizeof(s->local_addr));
    if (s->domain == RBT_AF_INET) {
        s->local_addr.sin.sin_family = RBT_AF_INET;
        s->local_addr.sin.sin_addr.s_addr[0] = 127;
        s->local_addr.sin.sin_addr.s_addr[3] = 1;
        s->local_len = (rbt_socklen_t)sizeof(rbt_sockaddr_in_t);
    } else {
        s->local_addr.sin6.sin6_family = RBT_AF_INET6;
        s->local_addr.sin6.sin6_addr.s6_addr[15] = 1;
        s->local_len = (rbt_socklen_t)sizeof(rbt_sockaddr_in6_t);
    }
    sa_set_port(&s->local_addr, fn->next_ephemeral_port++);
    s->bound = true;
}

static int64_t fake_socket(void *ctx, int domain, int type, int protocol) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    return fake_alloc_sock(fn, domain, type, protocol);
}

static int fake_bind(void *ctx, int64_t h, const rbt_sockaddr_t *addr, rbt_socklen_t addrlen) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    rbt_sockaddr_storage_t st;
    memset(&st, 0, sizeof(st));
    memcpy(&st, addr, addrlen);
    if (st.ss_family != s->domain) return -EAFNOSUPPORT;
    if (sa_port(&st) == 0) {
        sa_set_port(&st, fn->next_ephemeral_port++);
    } else {
        for (size_t i = 0; i < FAKE_MAX_SOCKS; i++) {
            if ((int64_t)i == h || !fn->socks[i].in_use || !fn->socks[i].bound) continue;
            if (fn->socks[i].type == s->type &&
                sa_same_addr_port(&fn->socks[i].local_addr, &st) &&
                !(s->reuseaddr && fn->socks[i].reuseaddr)) {
                return -EADDRINUSE;
            }
        }
    }
    s->local_addr = st;
    s->local_len = (st.ss_family == RBT_AF_INET) ?
                   (rbt_socklen_t)sizeof(rbt_sockaddr_in_t) :
                   (rbt_socklen_t)sizeof(rbt_sockaddr_in6_t);
    s->bound = true;
    return 0;
}

static int fake_listen(void *ctx, int64_t h, int backlog) {
    fake_net_t *fn = (fake_net_t *)ctx;
    (void)backlog;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (s->type != RBT_SOCK_STREAM) return -EOPNOTSUPP;
    if (!s->bound) return -EINVAL;
    s->listening = true;
    return 0;
}

static int fake_connect(void *ctx, int64_t h, const rbt_sockaddr_t *addr,
                        rbt_socklen_t addrlen, bool nonblock) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *c = fake_get(fn, h);
    if (!c) return -EBADF;
    rbt_sockaddr_storage_t dst;
    memset(&dst, 0, sizeof(dst));
    memcpy(&dst, addr, addrlen);

    if (c->type == RBT_SOCK_DGRAM) {
        fake_autobind(fn, c);
        c->peer_addr = dst;
        c->peer_len = (dst.ss_family == RBT_AF_INET) ?
                      (rbt_socklen_t)sizeof(rbt_sockaddr_in_t) :
                      (rbt_socklen_t)sizeof(rbt_sockaddr_in6_t);
        c->connected = true;
        return 0;
    }

    int listener_id = fake_find_target(fn, RBT_SOCK_STREAM, true, &dst);
    if (listener_id < 0) return -ECONNREFUSED;
    fake_sock_t *l = &fn->socks[listener_id];
    if (l->accept_len >= FAKE_ACCEPT_MAX) return nonblock ? -EAGAIN : -ECONNREFUSED;

    int srv_id = fake_alloc_sock(fn, c->domain, c->type, c->protocol);
    if (srv_id < 0) return srv_id;

    /* Re-fetch pointers (array is fixed-size, still valid). */
    fake_sock_t *srv = &fn->socks[srv_id];
    fake_autobind(fn, c);

    c->peer_id = srv_id;
    c->peer_addr = dst;
    c->peer_len = l->local_len;
    c->connected = true;

    srv->local_addr = dst;
    srv->local_len = l->local_len;
    srv->bound = true;
    srv->peer_id = (int)h;
    srv->peer_addr = c->local_addr;
    srv->peer_len = c->local_len;
    srv->connected = true;

    size_t tail = (l->accept_head + l->accept_len) % FAKE_ACCEPT_MAX;
    l->accept_q[tail] = srv_id;
    l->accept_len++;
    return 0;
}

static int64_t fake_accept(void *ctx, int64_t h, rbt_sockaddr_storage_t *out_addr,
                           rbt_socklen_t *inout_addrlen, bool nonblock) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *l = fake_get(fn, h);
    if (!l) return -EBADF;
    if (!l->listening) return -EINVAL;
    if (l->accept_len == 0) {
        return nonblock ? -EAGAIN : -EAGAIN;
    }
    int srv_id = l->accept_q[l->accept_head];
    l->accept_head = (l->accept_head + 1) % FAKE_ACCEPT_MAX;
    l->accept_len--;
    fake_sock_t *srv = &fn->socks[srv_id];
    if (out_addr && inout_addrlen) {
        *out_addr = srv->peer_addr;
        *inout_addrlen = srv->peer_len;
    }
    return srv_id;
}

static int64_t fake_send(void *ctx, int64_t h, const void *buf, size_t len,
                         int flags, bool nonblock) {
    fake_net_t *fn = (fake_net_t *)ctx;
    (void)flags;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (s->shut_wr) return -EPIPE;
    if (!s->connected || s->peer_id < 0) return -ENOTCONN;
    fake_sock_t *peer = fake_get(fn, s->peer_id);
    if (!peer || peer->shut_rd) return -EPIPE;
    if (len == 0) return 0;

    size_t avail = FAKE_STREAM_CAP - peer->rx_len;
    if (avail == 0) return nonblock ? -EAGAIN : -EAGAIN;
    size_t put = len < avail ? len : avail;
    const uint8_t *src = (const uint8_t *)buf;
    for (size_t i = 0; i < put; i++) {
        size_t pos = (peer->rx_head + peer->rx_len + i) % FAKE_STREAM_CAP;
        peer->rx_buf[pos] = src[i];
    }
    peer->rx_len += put;
    return (int64_t)put;
}

static int64_t fake_recv(void *ctx, int64_t h, void *buf, size_t len,
                         int flags, bool nonblock) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (s->type != RBT_SOCK_STREAM) return -EOPNOTSUPP;
    if (!s->connected && s->rx_len == 0) return -ENOTCONN;
    if (len == 0) return 0;

    if (s->rx_len == 0) {
        if (s->shut_rd || s->peer_id < 0) return 0;
        fake_sock_t *peer = fake_get(fn, s->peer_id);
        if (!peer || peer->shut_wr) return 0; /* EOF */
        return nonblock ? -EAGAIN : -EAGAIN;
    }

    size_t take = len < s->rx_len ? len : s->rx_len;
    uint8_t *dst = (uint8_t *)buf;
    for (size_t i = 0; i < take; i++) {
        dst[i] = s->rx_buf[(s->rx_head + i) % FAKE_STREAM_CAP];
    }
    if (!(flags & RBT_MSG_PEEK)) {
        s->rx_head = (s->rx_head + take) % FAKE_STREAM_CAP;
        s->rx_len -= take;
    }
    return (int64_t)take;
}

static int64_t fake_sendto(void *ctx, int64_t h, const void *buf, size_t len,
                           int flags, const rbt_sockaddr_t *dest_addr,
                           rbt_socklen_t addrlen, bool nonblock) {
    fake_net_t *fn = (fake_net_t *)ctx;
    (void)flags;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (s->type != RBT_SOCK_DGRAM) return -EOPNOTSUPP;
    if (len > FAKE_DGRAM_LEN) return -EMSGSIZE;

    rbt_sockaddr_storage_t dst;
    memset(&dst, 0, sizeof(dst));
    if (dest_addr) {
        memcpy(&dst, dest_addr, addrlen);
    } else if (s->connected) {
        dst = s->peer_addr;
    } else {
        return -EDESTADDRREQ;
    }

    fake_autobind(fn, s);
    int tid = fake_find_target(fn, RBT_SOCK_DGRAM, false, &dst);
    if (tid < 0) return -ECONNREFUSED;
    fake_sock_t *t = &fn->socks[tid];
    if (t->dg_len >= FAKE_DGRAM_MAX) return nonblock ? -EAGAIN : -ENOBUFS;

    size_t idx = (t->dg_head + t->dg_len) % FAKE_DGRAM_MAX;
    fake_dgram_t *dg = &t->dg_q[idx];
    if (len > 0) memcpy(dg->data, buf, len);
    dg->len = len;
    dg->src = s->local_addr;
    dg->src_len = s->local_len;
    t->dg_len++;
    return (int64_t)len;
}

static int64_t fake_recvfrom(void *ctx, int64_t h, void *buf, size_t len,
                             int flags, rbt_sockaddr_storage_t *out_src,
                             rbt_socklen_t *inout_len, bool nonblock) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (s->type != RBT_SOCK_DGRAM) return -EOPNOTSUPP;
    if (s->dg_len == 0) return nonblock ? -EAGAIN : -EAGAIN;

    fake_dgram_t *dg = &s->dg_q[s->dg_head];
    size_t take = len < dg->len ? len : dg->len;
    if (take > 0) memcpy(buf, dg->data, take);
    if (out_src && inout_len) {
        *out_src = dg->src;
        *inout_len = dg->src_len;
    }
    if (!(flags & RBT_MSG_PEEK)) {
        s->dg_head = (s->dg_head + 1) % FAKE_DGRAM_MAX;
        s->dg_len--;
    }
    return (int64_t)take;
}

static int fake_shutdown(void *ctx, int64_t h, int how) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (how == RBT_SHUT_RD || how == RBT_SHUT_RDWR) s->shut_rd = true;
    if (how == RBT_SHUT_WR || how == RBT_SHUT_RDWR) s->shut_wr = true;
    return 0;
}

static int fake_setsockopt(void *ctx, int64_t h, int level, int optname,
                           const void *optval, rbt_socklen_t optlen) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (optlen < (rbt_socklen_t)sizeof(int)) return -EINVAL;
    int val = 0;
    memcpy(&val, optval, sizeof(val));
    if (level == RBT_SOL_SOCKET) {
        if (optname == RBT_SO_REUSEADDR) { s->reuseaddr = (val != 0); return 0; }
        if (optname == RBT_SO_RCVBUF)    { s->rcvbuf = val; return 0; }
        if (optname == RBT_SO_SNDBUF)    { s->sndbuf = val; return 0; }
    } else if (level == RBT_IPPROTO_TCP && optname == RBT_TCP_NODELAY) {
        s->nodelay = (val != 0);
        return 0;
    }
    return -ENOPROTOOPT;
}

static int fake_getsockopt(void *ctx, int64_t h, int level, int optname,
                           void *optval, rbt_socklen_t *inout_optlen) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (*inout_optlen < (rbt_socklen_t)sizeof(int)) return -EINVAL;
    int val = 0;
    if (level == RBT_SOL_SOCKET) {
        if (optname == RBT_SO_REUSEADDR) { val = s->reuseaddr ? 1 : 0; }
        else if (optname == RBT_SO_RCVBUF) { val = s->rcvbuf; }
        else if (optname == RBT_SO_SNDBUF) { val = s->sndbuf; }
        else if (optname == RBT_SO_ERROR)  { val = s->pending_so_error; s->pending_so_error = 0; }
        else if (optname == RBT_SO_TYPE)   { val = s->type; }
        else return -ENOPROTOOPT;
    } else if (level == RBT_IPPROTO_TCP && optname == RBT_TCP_NODELAY) {
        val = s->nodelay;
    } else {
        return -ENOPROTOOPT;
    }
    memcpy(optval, &val, sizeof(val));
    *inout_optlen = (rbt_socklen_t)sizeof(val);
    return 0;
}

static int fake_getsockname(void *ctx, int64_t h, rbt_sockaddr_storage_t *out_addr,
                            rbt_socklen_t *inout_addrlen) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    *out_addr = s->local_addr;
    *inout_addrlen = s->bound ? s->local_len :
                     (s->domain == RBT_AF_INET ?
                      (rbt_socklen_t)sizeof(rbt_sockaddr_in_t) :
                      (rbt_socklen_t)sizeof(rbt_sockaddr_in6_t));
    if (!s->bound) {
        memset(out_addr, 0, sizeof(*out_addr));
        out_addr->ss_family = (rbt_sa_family_t)s->domain;
    }
    return 0;
}

static int fake_getpeername(void *ctx, int64_t h, rbt_sockaddr_storage_t *out_addr,
                            rbt_socklen_t *inout_addrlen) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return -EPERM;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (!s->connected) return -ENOTCONN;
    *out_addr = s->peer_addr;
    *inout_addrlen = s->peer_len;
    return 0;
}

static int16_t fake_poll_revents(void *ctx, int64_t h, int16_t req) {
    fake_net_t *fn = (fake_net_t *)ctx;
    if (fn->revoked) return RBT_POLLERR;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return RBT_POLLNVAL;
    int16_t rev = 0;
    if (s->listening) {
        if ((req & RBT_POLLIN) && s->accept_len > 0) rev |= RBT_POLLIN;
        return rev;
    }
    if (s->type == RBT_SOCK_DGRAM) {
        if ((req & RBT_POLLIN) && s->dg_len > 0) rev |= RBT_POLLIN;
        if ((req & RBT_POLLOUT)) rev |= RBT_POLLOUT;
        return rev;
    }
    fake_sock_t *peer = (s->peer_id >= 0) ? fake_get(fn, s->peer_id) : NULL;
    if (s->pending_so_error != 0) rev |= RBT_POLLERR;
    if (req & RBT_POLLIN) {
        if (s->rx_len > 0 || s->shut_rd || (s->connected && (!peer || peer->shut_wr))) {
            rev |= RBT_POLLIN;
        }
    }
    if (req & RBT_POLLOUT) {
        if (s->connected && peer && !s->shut_wr && peer->rx_len < FAKE_STREAM_CAP) {
            rev |= RBT_POLLOUT;
        }
    }
    if (s->connected && (!peer || peer->shut_wr)) {
        rev |= RBT_POLLHUP;
    }
    return rev;
}

static int fake_close(void *ctx, int64_t h) {
    fake_net_t *fn = (fake_net_t *)ctx;
    fake_sock_t *s = fake_get(fn, h);
    if (!s) return -EBADF;
    if (s->peer_id >= 0) {
        fake_sock_t *peer = fake_get(fn, s->peer_id);
        if (peer && peer->peer_id == (int)h) {
            peer->peer_id = -1;
        }
    }
    memset(s, 0, sizeof(*s));
    s->peer_id = -1;
    fn->close_count++;
    return 0;
}

static int fake_resolve(void *ctx, const char *node, int family, int socktype,
                        int protocol, rbt_net_dns_result_t *out, size_t max_results) {
    fake_net_t *fn = (fake_net_t *)ctx;
    (void)protocol;
    fn->resolve_calls++;
    if (fn->revoked) return -EPERM;
    if (fn->resolve_forced_err != 0) return fn->resolve_forced_err;
    if (!fn->dns_table) return 0;

    int written = 0;
    for (size_t i = 0; i < fn->dns_count && (size_t)written < max_results; i++) {
        const fake_dns_entry_t *e = &fn->dns_table[i];
        if (strcmp(e->host, node) != 0) continue;
        if (family != RBT_AF_UNSPEC && e->family != family) continue;
        if (socktype != 0 && e->socktype != 0 && e->socktype != socktype) continue;

        rbt_net_dns_result_t *r = &out[written];
        memset(r, 0, sizeof(*r));
        r->family = e->family;
        r->socktype = e->socktype;
        if (e->family == RBT_AF_INET) {
            assert(rbt_posix_net_inet_pton(RBT_AF_INET, e->ip_literal,
                                           r->addr.sin.sin_addr.s_addr) == 1);
            r->addr.sin.sin_family = RBT_AF_INET;
            r->addrlen = (rbt_socklen_t)sizeof(rbt_sockaddr_in_t);
        } else {
            assert(rbt_posix_net_inet_pton(RBT_AF_INET6, e->ip_literal,
                                           r->addr.sin6.sin6_addr.s6_addr) == 1);
            r->addr.sin6.sin6_family = RBT_AF_INET6;
            r->addrlen = (rbt_socklen_t)sizeof(rbt_sockaddr_in6_t);
        }
        written++;
    }
    return written;
}

static const rbt_net_cap_ops_t k_fake_net_ops = {
    .socket       = fake_socket,
    .connect      = fake_connect,
    .bind         = fake_bind,
    .listen       = fake_listen,
    .accept       = fake_accept,
    .send         = fake_send,
    .recv         = fake_recv,
    .sendto       = fake_sendto,
    .recvfrom     = fake_recvfrom,
    .shutdown     = fake_shutdown,
    .setsockopt   = fake_setsockopt,
    .getsockopt   = fake_getsockopt,
    .getsockname  = fake_getsockname,
    .getpeername  = fake_getpeername,
    .poll_revents = fake_poll_revents,
    .close        = fake_close,
    .resolve      = fake_resolve,
};

/* Helper to build IPv4/IPv6 sockaddr_storage. */
static rbt_sockaddr_storage_t make_ipv4(const char *ip, uint16_t port) {
    rbt_sockaddr_storage_t ss;
    memset(&ss, 0, sizeof(ss));
    ss.sin.sin_family = RBT_AF_INET;
    ss.sin.sin_port = rbt_htons(port);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET, ip, ss.sin.sin_addr.s_addr) == 1);
    return ss;
}

static rbt_sockaddr_storage_t make_ipv6(const char *ip, uint16_t port) {
    rbt_sockaddr_storage_t ss;
    memset(&ss, 0, sizeof(ss));
    ss.sin6.sin6_family = RBT_AF_INET6;
    ss.sin6.sin6_port = rbt_htons(port);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, ip, ss.sin6.sin6_addr.s6_addr) == 1);
    return ss;
}

/* --------------------------------------------------------------------------
 * Tests
 * -------------------------------------------------------------------------- */

static void test_cap_denial_and_missing_ops(void) {
    rbt_posix_ctx_t posix;
    rbt_posix_net_ctx_t net;
    assert(rbt_posix_init(&posix, NULL) == 0);
    assert(rbt_posix_net_init(&net, &posix, NULL, NULL) == 0);

    /* No cap injected: socket and hostname DNS must fail closed with EACCES. */
    assert(rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EACCES);
    assert(rbt_posix_errno(&posix) == EACCES);

    rbt_addrinfo_t *res = NULL;
    assert(rbt_posix_net_getaddrinfo(&net, "example.test", "80", NULL, &res) == RBT_EAI_SYSTEM);
    assert(rbt_posix_net_errno(&net) == EACCES);
    assert(res == NULL);

    /* Numeric literal still works without any DNS capability. */
    assert(rbt_posix_net_getaddrinfo(&net, "127.0.0.1", "8080", NULL, &res) == RBT_EAI_NONE);
    assert(res != NULL);
    rbt_posix_net_freeaddrinfo(res);

    /* Partial vtable with NULL ops fails closed with ENOSYS. */
    rbt_net_cap_ops_t partial;
    memset(&partial, 0, sizeof(partial));
    assert(rbt_posix_net_set_cap(&net, &partial, NULL) == 0);
    assert(rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, 0) == -1);
    assert(rbt_posix_net_errno(&net) == ENOSYS);
    assert(rbt_posix_net_getaddrinfo(&net, "example.test", "80", NULL, &res) == RBT_EAI_SYSTEM);
    assert(rbt_posix_net_errno(&net) == ENOSYS);

    /* Socket created with only socket+close returns ENOSYS for connect/send/resolve. */
    fake_net_t fn;
    fake_net_init(&fn);
    partial.socket = fake_socket;
    partial.close = fake_close;
    assert(rbt_posix_net_set_cap(&net, &partial, &fn) == 0);
    int fd = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, 0);
    assert(fd >= 0);
    rbt_sockaddr_storage_t dst = make_ipv4("127.0.0.1", 9000);
    assert(rbt_posix_net_connect(&net, fd, &dst.sa, sizeof(rbt_sockaddr_in_t)) == -1);
    assert(rbt_posix_net_errno(&net) == ENOSYS);
    assert(rbt_posix_net_send(&net, fd, "hi", 2, 0) == -1);
    assert(rbt_posix_net_errno(&net) == ENOSYS);
    assert(rbt_posix_net_close(&net, fd) == 0);
    assert(fn.open_count == 1 && fn.close_count == 1);

    rbt_posix_net_destroy(&net);
    rbt_posix_destroy(&posix);
}

static void test_tcp_loopback_lifecycle(void) {
    fake_net_t fn;
    fake_net_init(&fn);
    rbt_posix_ctx_t posix;
    rbt_posix_net_ctx_t net;
    assert(rbt_posix_init(&posix, NULL) == 0);
    assert(rbt_posix_net_init(&net, &posix, &k_fake_net_ops, &fn) == 0);

    int srv = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, 0);
    assert(srv >= 0);
    assert(rbt_posix_fd_kind(&posix, srv) == RBT_FD_SOCKET);

    rbt_stat_t st;
    assert(rbt_posix_fstat(&posix, srv, &st) == 0);
    assert((st.st_mode & RBT_S_IFMT) == RBT_S_IFSOCK);

    int one = 1;
    assert(rbt_posix_net_setsockopt(&net, srv, RBT_SOL_SOCKET, RBT_SO_REUSEADDR,
                                    &one, sizeof(one)) == 0);

    rbt_sockaddr_storage_t bind_addr = make_ipv4("127.0.0.1", 0);
    assert(rbt_posix_net_bind(&net, srv, &bind_addr.sa, sizeof(rbt_sockaddr_in_t)) == 0);

    rbt_sockaddr_storage_t local;
    memset(&local, 0, sizeof(local));
    rbt_socklen_t local_len = sizeof(local);
    assert(rbt_posix_net_getsockname(&net, srv, &local.sa, &local_len) == 0);
    assert(local_len == sizeof(rbt_sockaddr_in_t));
    assert(local.sin.sin_family == RBT_AF_INET);
    uint16_t bound_port = rbt_ntohs(local.sin.sin_port);
    assert(bound_port >= 40000);

    assert(rbt_posix_net_listen(&net, srv, 4) == 0);

    int cli = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, RBT_IPPROTO_TCP);
    assert(cli >= 0);
    assert(rbt_posix_net_connect(&net, cli, &local.sa, sizeof(rbt_sockaddr_in_t)) == 0);

    rbt_sockaddr_storage_t peer;
    memset(&peer, 0, sizeof(peer));
    rbt_socklen_t peer_len = sizeof(peer);
    int acc = rbt_posix_net_accept(&net, srv, &peer.sa, &peer_len, RBT_SOCK_CLOEXEC);
    assert(acc >= 0);
    assert(peer_len == sizeof(rbt_sockaddr_in_t));
    assert(rbt_posix_fcntl(&posix, acc, RBT_F_GETFD, 0) == (int)RBT_FD_CLOEXEC);

    /* Verify getpeername on both sides. */
    rbt_sockaddr_storage_t cli_peer;
    rbt_socklen_t cp_len = sizeof(cli_peer);
    assert(rbt_posix_net_getpeername(&net, cli, &cli_peer.sa, &cp_len) == 0);
    assert(rbt_ntohs(cli_peer.sin.sin_port) == bound_port);

    /* Client send -> server MSG_PEEK -> server recv. */
    const char *msg = "hello rbt-os";
    assert(rbt_posix_net_send(&net, cli, msg, strlen(msg), RBT_MSG_NOSIGNAL) == (int64_t)strlen(msg));
    char buf[64];
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_net_recv(&net, acc, buf, 5, RBT_MSG_PEEK) == 5);
    assert(memcmp(buf, "hello", 5) == 0);
    assert(rbt_posix_net_recv(&net, acc, buf, sizeof(buf), 0) == (int64_t)strlen(msg));
    assert(strcmp(buf, msg) == 0);

    /* Also verify rbt_posix_write / rbt_posix_read bridge on socket FDs. */
    const char *reply = "pong!";
    assert(rbt_posix_write(&posix, acc, reply, 5) == 5);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_read(&posix, cli, buf, sizeof(buf)) == 5);
    assert(strcmp(buf, reply) == 0);

    /* Zero-length send/recv. */
    assert(rbt_posix_net_send(&net, cli, NULL, 0, 0) == 0);
    assert(rbt_posix_net_recv(&net, acc, NULL, 0, 0) == 0);

    /* shutdown(SHUT_WR) sends EOF to peer. */
    assert(rbt_posix_net_shutdown(&net, cli, RBT_SHUT_WR) == 0);
    assert(rbt_posix_net_recv(&net, acc, buf, sizeof(buf), 0) == 0);
    assert(rbt_posix_net_send(&net, cli, "x", 1, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EPIPE);

    assert(rbt_posix_net_close(&net, acc) == 0);
    assert(rbt_posix_net_close(&net, cli) == 0);
    assert(rbt_posix_net_close(&net, srv) == 0);
    assert(fn.open_count == fn.close_count);

    rbt_posix_net_destroy(&net);
    rbt_posix_destroy(&posix);
}

static void test_tcp_ipv6_loopback(void) {
    fake_net_t fn;
    fake_net_init(&fn);
    rbt_posix_ctx_t posix;
    rbt_posix_net_ctx_t net;
    assert(rbt_posix_init(&posix, NULL) == 0);
    assert(rbt_posix_net_init(&net, &posix, &k_fake_net_ops, &fn) == 0);

    int srv = rbt_posix_net_socket(&net, RBT_AF_INET6, RBT_SOCK_STREAM, 0);
    assert(srv >= 0);
    rbt_sockaddr_storage_t addr = make_ipv6("::1", 12345);
    assert(rbt_posix_net_bind(&net, srv, &addr.sa, sizeof(rbt_sockaddr_in6_t)) == 0);
    assert(rbt_posix_net_listen(&net, srv, 2) == 0);

    int cli = rbt_posix_net_socket(&net, RBT_AF_INET6, RBT_SOCK_STREAM, 0);
    assert(cli >= 0);
    assert(rbt_posix_net_connect(&net, cli, &addr.sa, sizeof(rbt_sockaddr_in6_t)) == 0);
    int acc = rbt_posix_net_accept(&net, srv, NULL, NULL, 0);
    assert(acc >= 0);

    assert(rbt_posix_net_send(&net, cli, "v6ok", 4, 0) == 4);
    char buf[16];
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_net_recv(&net, acc, buf, sizeof(buf), 0) == 4);
    assert(strcmp(buf, "v6ok") == 0);

    rbt_posix_net_destroy(&net);
    assert(fn.open_count == fn.close_count);
    rbt_posix_destroy(&posix);
}

static void test_udp_sendto_recvfrom(void) {
    fake_net_t fn;
    fake_net_init(&fn);
    rbt_posix_ctx_t posix;
    rbt_posix_net_ctx_t net;
    assert(rbt_posix_init(&posix, NULL) == 0);
    assert(rbt_posix_net_init(&net, &posix, &k_fake_net_ops, &fn) == 0);

    int s1 = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_DGRAM, RBT_IPPROTO_UDP);
    int s2 = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_DGRAM, 0);
    assert(s1 >= 0 && s2 >= 0);

    rbt_sockaddr_storage_t a1 = make_ipv4("127.0.0.1", 5001);
    rbt_sockaddr_storage_t a2 = make_ipv4("127.0.0.1", 5002);
    assert(rbt_posix_net_bind(&net, s1, &a1.sa, sizeof(rbt_sockaddr_in_t)) == 0);
    assert(rbt_posix_net_bind(&net, s2, &a2.sa, sizeof(rbt_sockaddr_in_t)) == 0);

    assert(rbt_posix_net_sendto(&net, s1, "dgram1", 6, 0,
                                &a2.sa, sizeof(rbt_sockaddr_in_t)) == 6);

    char buf[32];
    memset(buf, 0, sizeof(buf));
    rbt_sockaddr_storage_t from;
    memset(&from, 0, sizeof(from));
    rbt_socklen_t from_len = sizeof(from);
    assert(rbt_posix_net_recvfrom(&net, s2, buf, sizeof(buf), 0,
                                  &from.sa, &from_len) == 6);
    assert(strcmp(buf, "dgram1") == 0);
    assert(from_len == sizeof(rbt_sockaddr_in_t));
    assert(rbt_ntohs(from.sin.sin_port) == 5001);

    /* Reply back with truncated addrlen buffer: must copy safely & return full len. */
    assert(rbt_posix_net_sendto(&net, s2, "reply", 5, 0,
                                &from.sa, from_len) == 5);
    rbt_sockaddr_in_t small_from;
    memset(&small_from, 0, sizeof(small_from));
    rbt_socklen_t small_len = sizeof(rbt_sa_family_t);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_net_recvfrom(&net, s1, buf, sizeof(buf), 0,
                                  (rbt_sockaddr_t *)&small_from, &small_len) == 5);
    assert(strcmp(buf, "reply") == 0);
    assert(small_from.sin_family == RBT_AF_INET);
    assert(small_len == sizeof(rbt_sockaddr_in_t));

    /* IPv6 UDP round-trip. */
    int u6a = rbt_posix_net_socket(&net, RBT_AF_INET6, RBT_SOCK_DGRAM, 0);
    int u6b = rbt_posix_net_socket(&net, RBT_AF_INET6, RBT_SOCK_DGRAM, 0);
    assert(u6a >= 0 && u6b >= 0);
    rbt_sockaddr_storage_t v6a = make_ipv6("::1", 6001);
    rbt_sockaddr_storage_t v6b = make_ipv6("::1", 6002);
    assert(rbt_posix_net_bind(&net, u6a, &v6a.sa, sizeof(rbt_sockaddr_in6_t)) == 0);
    assert(rbt_posix_net_bind(&net, u6b, &v6b.sa, sizeof(rbt_sockaddr_in6_t)) == 0);
    assert(rbt_posix_net_sendto(&net, u6a, "v6udp", 5, 0,
                                &v6b.sa, sizeof(rbt_sockaddr_in6_t)) == 5);
    from_len = sizeof(from);
    memset(buf, 0, sizeof(buf));
    assert(rbt_posix_net_recvfrom(&net, u6b, buf, sizeof(buf), 0,
                                  &from.sa, &from_len) == 5);
    assert(strcmp(buf, "v6udp") == 0);
    assert(from.sin6.sin6_family == RBT_AF_INET6);
    assert(rbt_ntohs(from.sin6.sin6_port) == 6001);

    /* Unbound sendto with NULL dest returns EDESTADDRREQ. */
    assert(rbt_posix_net_sendto(&net, s1, "x", 1, 0, NULL, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EDESTADDRREQ);

    rbt_posix_net_destroy(&net);
    assert(fn.open_count == fn.close_count);
    rbt_posix_destroy(&posix);
}

static void test_nonblock_poll_epoll_and_so_error(void) {
    fake_net_t fn;
    fake_net_init(&fn);
    rbt_posix_ctx_t posix;
    rbt_posix_net_ctx_t net;
    assert(rbt_posix_init(&posix, NULL) == 0);
    assert(rbt_posix_net_init(&net, &posix, &k_fake_net_ops, &fn) == 0);

    int srv = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM | RBT_SOCK_NONBLOCK, 0);
    assert(srv >= 0);
    assert((rbt_posix_fcntl(&posix, srv, RBT_F_GETFL, 0) & (int)RBT_O_NONBLOCK) != 0);

    rbt_sockaddr_storage_t addr = make_ipv4("127.0.0.1", 7001);
    assert(rbt_posix_net_bind(&net, srv, &addr.sa, sizeof(rbt_sockaddr_in_t)) == 0);
    assert(rbt_posix_net_listen(&net, srv, 4) == 0);

    /* Nonblocking accept with empty backlog -> EAGAIN. */
    assert(rbt_posix_net_accept(&net, srv, NULL, NULL, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EAGAIN);

    /* poll reports not ready yet. */
    rbt_pollfd_t pfd = { .fd = srv, .events = RBT_POLLIN, .revents = 0 };
    assert(rbt_posix_poll(&posix, &pfd, 1, 0) == 0);

    /* Register listener with epoll (edge-triggered). */
    int ep = rbt_posix_epoll_create1(&posix, RBT_EPOLL_CLOEXEC);
    assert(ep >= 0);
    rbt_epoll_event_t ev;
    memset(&ev, 0, sizeof(ev));
    ev.events = RBT_EPOLLIN | RBT_EPOLLET;
    ev.data.fd = srv;
    assert(rbt_posix_epoll_ctl(&posix, ep, RBT_EPOLL_CTL_ADD, srv, &ev) == 0);

    rbt_epoll_event_t out_ev[4];
    assert(rbt_posix_epoll_wait(&posix, ep, out_ev, 4, 0) == 0);

    /* Connect client -> listener becomes POLLIN / EPOLLIN ready. */
    int cli = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, 0);
    assert(cli >= 0);
    assert(rbt_posix_net_connect(&net, cli, &addr.sa, sizeof(rbt_sockaddr_in_t)) == 0);

    assert(rbt_posix_poll(&posix, &pfd, 1, 0) == 1);
    assert((pfd.revents & RBT_POLLIN) != 0);

    assert(rbt_posix_epoll_wait(&posix, ep, out_ev, 4, 0) == 1);
    assert(out_ev[0].data.fd == srv && (out_ev[0].events & RBT_EPOLLIN) != 0);
    /* Edge-triggered: second wait without state change returns 0. */
    assert(rbt_posix_epoll_wait(&posix, ep, out_ev, 4, 0) == 0);

    int acc = rbt_posix_net_accept(&net, srv, NULL, NULL, RBT_SOCK_NONBLOCK);
    assert(acc >= 0);
    assert(rbt_posix_net_recv(&net, acc, out_ev, 4, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EAGAIN);

    /* Toggle O_NONBLOCK via fcntl on client and verify rbt_posix_read sees EAGAIN. */
    assert(rbt_posix_fcntl(&posix, cli, RBT_F_SETFL, RBT_O_NONBLOCK) == 0);
    char b;
    assert(rbt_posix_read(&posix, cli, &b, 1) == -1);
    assert(rbt_posix_errno(&posix) == EAGAIN);
    assert(rbt_posix_net_recv(&net, cli, &b, 1, RBT_MSG_DONTWAIT) == -1);
    assert(rbt_posix_net_errno(&net) == EAGAIN);

    /* Verify SO_ERROR read-and-clear semantics. */
    int64_t bh = -1;
    assert(rbt_posix_socket_handle(&posix, cli, &bh) == 0);
    uint32_t slot_idx = (uint32_t)((uint64_t)bh & 0xFFFFFFFFU);
    int64_t cap_h = net.slots[slot_idx].cap_handle;
    fn.socks[cap_h].pending_so_error = ECONNRESET;

    int so_err = 0;
    rbt_socklen_t len = sizeof(so_err);
    assert(rbt_posix_net_getsockopt(&net, cli, RBT_SOL_SOCKET, RBT_SO_ERROR,
                                    &so_err, &len) == 0);
    assert(so_err == ECONNRESET);
    assert(len == sizeof(so_err));
    /* Second read returns 0. */
    assert(rbt_posix_net_getsockopt(&net, cli, RBT_SOL_SOCKET, RBT_SO_ERROR,
                                    &so_err, &len) == 0);
    assert(so_err == 0);

    /* Verify adapter-level slot so_error fallback too. */
    net.slots[slot_idx].so_error = ETIMEDOUT;
    assert(rbt_posix_net_getsockopt(&net, cli, RBT_SOL_SOCKET, RBT_SO_ERROR,
                                    &so_err, &len) == 0);
    assert(so_err == ETIMEDOUT);

    /* SO_TYPE and setsockopt/getsockopt round-trip. */
    int socktype = 0;
    len = sizeof(socktype);
    assert(rbt_posix_net_getsockopt(&net, cli, RBT_SOL_SOCKET, RBT_SO_TYPE,
                                    &socktype, &len) == 0);
    assert(socktype == RBT_SOCK_STREAM);
    int rcvbuf = 16384;
    assert(rbt_posix_net_setsockopt(&net, cli, RBT_SOL_SOCKET, RBT_SO_RCVBUF,
                                    &rcvbuf, sizeof(rcvbuf)) == 0);
    rcvbuf = 0;
    len = sizeof(rcvbuf);
    assert(rbt_posix_net_getsockopt(&net, cli, RBT_SOL_SOCKET, RBT_SO_RCVBUF,
                                    &rcvbuf, &len) == 0);
    assert(rcvbuf == 16384);
    int nodelay = 1;
    assert(rbt_posix_net_setsockopt(&net, cli, RBT_IPPROTO_TCP, RBT_TCP_NODELAY,
                                    &nodelay, sizeof(nodelay)) == 0);
    nodelay = 0;
    len = sizeof(nodelay);
    assert(rbt_posix_net_getsockopt(&net, cli, RBT_IPPROTO_TCP, RBT_TCP_NODELAY,
                                    &nodelay, &len) == 0);
    assert(nodelay == 1);

    /* poll reports POLLOUT on writable connected socket and POLLIN after send. */
    rbt_pollfd_t pfds[2] = {
        { .fd = cli, .events = RBT_POLLOUT, .revents = 0 },
        { .fd = acc, .events = RBT_POLLIN,  .revents = 0 },
    };
    assert(rbt_posix_poll(&posix, pfds, 2, 0) == 1);
    assert((pfds[0].revents & RBT_POLLOUT) != 0);
    assert(pfds[1].revents == 0);

    assert(rbt_posix_net_send(&net, cli, "ok", 2, 0) == 2);
    assert(rbt_posix_poll(&posix, pfds, 2, 0) == 2);
    assert((pfds[1].revents & RBT_POLLIN) != 0);

    assert(rbt_posix_close(&posix, ep) == 0);
    rbt_posix_net_destroy(&net);
    assert(fn.open_count == fn.close_count);
    rbt_posix_destroy(&posix);
}

static void test_inet_pton_ntop_and_getaddrinfo(void) {
    uint8_t b4[4];
    uint8_t b6[16];
    char str[64];

    assert(rbt_posix_net_inet_pton(RBT_AF_INET, "192.0.2.42", b4) == 1);
    assert(b4[0] == 192 && b4[1] == 0 && b4[2] == 2 && b4[3] == 42);
    assert(rbt_posix_net_inet_ntop(RBT_AF_INET, b4, str, sizeof(str)) == 0);
    assert(strcmp(str, "192.0.2.42") == 0);

    /* Reject malformed IPv4 literals. */
    assert(rbt_posix_net_inet_pton(RBT_AF_INET, "01.2.3.4", b4) == 0);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET, "256.0.0.1", b4) == 0);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET, "1.2.3", b4) == 0);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET, "1.2.3.4.5", b4) == 0);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET, "1.2.3.x", b4) == 0);

    /* IPv6 literals: compression, full, embedded IPv4, reject bad forms. */
    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, "::", b6) == 1);
    assert(rbt_posix_net_inet_ntop(RBT_AF_INET6, b6, str, sizeof(str)) == 0);
    assert(strcmp(str, "::") == 0);

    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, "::1", b6) == 1);
    assert(b6[15] == 1);
    assert(rbt_posix_net_inet_ntop(RBT_AF_INET6, b6, str, sizeof(str)) == 0);
    assert(strcmp(str, "::1") == 0);

    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, "2001:db8::1", b6) == 1);
    assert(rbt_posix_net_inet_ntop(RBT_AF_INET6, b6, str, sizeof(str)) == 0);
    assert(strcmp(str, "2001:db8::1") == 0);

    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, "::ffff:192.0.2.1", b6) == 1);
    assert(b6[10] == 0xFF && b6[11] == 0xFF && b6[12] == 192 && b6[15] == 1);

    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, "2001::db8::1", b6) == 0);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, "2001:db8:1:", b6) == 0);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, ":::1", b6) == 0);
    assert(rbt_posix_net_inet_pton(RBT_AF_INET6, "1:2:3:4:5:6:7:1.2.3.4", b6) == 0);

    static const fake_dns_entry_t k_dns[] = {
        { "dual.rbt.local", RBT_AF_INET,  "10.0.0.7",      0 },
        { "dual.rbt.local", RBT_AF_INET6, "2001:db8::7",   0 },
        { "udp.rbt.local",  RBT_AF_INET,  "10.0.0.9",      RBT_SOCK_DGRAM },
    };
    fake_net_t fn;
    fake_net_init(&fn);
    fn.dns_table = k_dns;
    fn.dns_count = sizeof(k_dns) / sizeof(k_dns[0]);

    rbt_posix_ctx_t posix;
    rbt_posix_net_ctx_t net;
    assert(rbt_posix_init(&posix, NULL) == 0);
    assert(rbt_posix_net_init(&net, &posix, &k_fake_net_ops, &fn) == 0);

    /* Numeric IPv4 literal must NOT hit DNS resolve. */
    rbt_addrinfo_t hints, *res = NULL;
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = RBT_AF_INET;
    hints.ai_socktype = RBT_SOCK_STREAM;
    hints.ai_flags = RBT_AI_CANONNAME | RBT_AI_NUMERICHOST | RBT_AI_NUMERICSERV;
    assert(rbt_posix_net_getaddrinfo(&net, "127.0.0.1", "8080", &hints, &res) == RBT_EAI_NONE);
    assert(fn.resolve_calls == 0);
    assert(res && res->ai_next == NULL);
    assert(res->ai_family == RBT_AF_INET);
    assert(res->ai_socktype == RBT_SOCK_STREAM);
    assert(res->ai_protocol == RBT_IPPROTO_TCP);
    assert(res->ai_addr == &res->ai_addr_storage.sa);
    assert(rbt_ntohs(res->ai_addr_storage.sin.sin_port) == 8080);
    assert(res->ai_canonname && strcmp(res->ai_canonname, "127.0.0.1") == 0);
    rbt_posix_net_freeaddrinfo(res);

    /* Numeric IPv6 literal with %scope_id. */
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = RBT_AF_INET6;
    hints.ai_socktype = RBT_SOCK_DGRAM;
    assert(rbt_posix_net_getaddrinfo(&net, "fe80::1%3", "5353", &hints, &res) == RBT_EAI_NONE);
    assert(fn.resolve_calls == 0);
    assert(res && res->ai_family == RBT_AF_INET6 && res->ai_socktype == RBT_SOCK_DGRAM);
    assert(res->ai_addr_storage.sin6.sin6_scope_id == 3);
    assert(rbt_ntohs(res->ai_addr_storage.sin6.sin6_port) == 5353);
    rbt_posix_net_freeaddrinfo(res);

    /* Hostname rejected under AI_NUMERICHOST. */
    memset(&hints, 0, sizeof(hints));
    hints.ai_flags = RBT_AI_NUMERICHOST;
    assert(rbt_posix_net_getaddrinfo(&net, "dual.rbt.local", "443", &hints, &res) == RBT_EAI_NONAME);
    assert(fn.resolve_calls == 0);

    /* Injected DNS: AF_UNSPEC + SOCK_STREAM returns both IPv4 and IPv6. */
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = RBT_AF_UNSPEC;
    hints.ai_socktype = RBT_SOCK_STREAM;
    hints.ai_flags = RBT_AI_CANONNAME;
    assert(rbt_posix_net_getaddrinfo(&net, "dual.rbt.local", "443", &hints, &res) == RBT_EAI_NONE);
    assert(fn.resolve_calls == 1);
    assert(res && res->ai_family == RBT_AF_INET && res->ai_protocol == RBT_IPPROTO_TCP);
    assert(res->ai_canonname && strcmp(res->ai_canonname, "dual.rbt.local") == 0);
    assert(res->ai_next && res->ai_next->ai_family == RBT_AF_INET6);
    assert(rbt_ntohs(res->ai_next->ai_addr_storage.sin6.sin6_port) == 443);
    assert(res->ai_next->ai_next == NULL);
    rbt_posix_net_freeaddrinfo(res);

    /* Injected DNS: AF_INET6 only. */
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = RBT_AF_INET6;
    hints.ai_socktype = RBT_SOCK_DGRAM;
    assert(rbt_posix_net_getaddrinfo(&net, "dual.rbt.local", "53", &hints, &res) == RBT_EAI_NONE);
    assert(res && res->ai_family == RBT_AF_INET6 && res->ai_socktype == RBT_SOCK_DGRAM);
    assert(res->ai_next == NULL);
    rbt_posix_net_freeaddrinfo(res);

    /* Injected DNS: socktype filtering (udp-only host queried as SOCK_STREAM). */
    memset(&hints, 0, sizeof(hints));
    hints.ai_socktype = RBT_SOCK_STREAM;
    assert(rbt_posix_net_getaddrinfo(&net, "udp.rbt.local", "53", &hints, &res) == RBT_EAI_NONAME);

    /* NULL node + AI_PASSIVE yields wildcard 0.0.0.0 and ::. */
    memset(&hints, 0, sizeof(hints));
    hints.ai_flags = RBT_AI_PASSIVE;
    hints.ai_socktype = RBT_SOCK_STREAM;
    assert(rbt_posix_net_getaddrinfo(&net, NULL, "9000", &hints, &res) == RBT_EAI_NONE);
    assert(res && res->ai_family == RBT_AF_INET && res->ai_addr_storage.sin.sin_addr.s_addr[0] == 0);
    assert(res->ai_next && res->ai_next->ai_family == RBT_AF_INET6);
    assert(res->ai_next->ai_addr_storage.sin6.sin6_addr.s6_addr[15] == 0);
    rbt_posix_net_freeaddrinfo(res);

    /* Bad service / hints / unknown host. */
    assert(rbt_posix_net_getaddrinfo(&net, "127.0.0.1", "99999", NULL, &res) == RBT_EAI_SERVICE);
    assert(rbt_posix_net_getaddrinfo(&net, "127.0.0.1", "http", NULL, &res) == RBT_EAI_SERVICE);
    assert(rbt_posix_net_getaddrinfo(&net, "missing.rbt.local", "80", NULL, &res) == RBT_EAI_NONAME);
    assert(rbt_posix_net_getaddrinfo(&net, NULL, NULL, NULL, &res) == RBT_EAI_NONAME);

    /* Provider forced -EAGAIN maps to RBT_EAI_AGAIN. */
    fn.resolve_forced_err = -EAGAIN;
    assert(rbt_posix_net_getaddrinfo(&net, "dual.rbt.local", "80", NULL, &res) == RBT_EAI_AGAIN);
    fn.resolve_forced_err = 0;

    rbt_posix_net_freeaddrinfo(NULL);
    rbt_posix_net_destroy(&net);
    rbt_posix_destroy(&posix);
}

static void test_dup_bad_fd_bounds_and_revocation(void) {
    fake_net_t fn;
    fake_net_init(&fn);
    rbt_posix_ctx_t posix;
    rbt_posix_net_ctx_t net;
    assert(rbt_posix_init(&posix, NULL) == 0);
    assert(rbt_posix_net_init(&net, &posix, &k_fake_net_ops, &fn) == 0);

    /* Bad FD and non-socket FD rejection. */
    assert(rbt_posix_net_close(&net, 99) == -1);
    assert(rbt_posix_net_errno(&net) == EBADF);
    int pfds[2];
    assert(rbt_posix_pipe(&posix, pfds) == 0);
    assert(rbt_posix_net_listen(&net, pfds[0], 1) == -1);
    assert(rbt_posix_net_errno(&net) == ENOTSOCK);
    assert(rbt_posix_close(&posix, pfds[0]) == 0);
    assert(rbt_posix_close(&posix, pfds[1]) == 0);

    /* Bad socket creation args. */
    assert(rbt_posix_net_socket(&net, 999, RBT_SOCK_STREAM, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EAFNOSUPPORT);
    assert(rbt_posix_net_socket(&net, RBT_AF_INET, 9, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EPROTONOSUPPORT);
    assert(rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, RBT_IPPROTO_UDP) == -1);
    assert(rbt_posix_net_errno(&net) == EPROTONOSUPPORT);
    assert(rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM | 0x100, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EINVAL);

    /* dup/dup2 share underlying socket handle and refcount close. */
    int s = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, 0);
    assert(s >= 0);
    int s_dup = rbt_posix_dup(&posix, s);
    assert(s_dup >= 0 && s_dup != s);
    assert(rbt_posix_net_close(&net, s) == 0);
    assert(fn.close_count == 0); /* s_dup still holds ref */

    /* Bad addrlen / bounds rejection. */
    rbt_sockaddr_storage_t addr = make_ipv4("127.0.0.1", 8080);
    assert(rbt_posix_net_bind(&net, s_dup, &addr.sa, 4) == -1);
    assert(rbt_posix_net_errno(&net) == EINVAL);
    assert(rbt_posix_net_bind(&net, s_dup, &addr.sa, (rbt_socklen_t)(sizeof(addr) + 1)) == -1);
    assert(rbt_posix_net_errno(&net) == EINVAL);
    assert(rbt_posix_net_shutdown(&net, s_dup, 99) == -1);
    assert(rbt_posix_net_errno(&net) == EINVAL);

    /* Provider-side cap revocation fails closed with EPERM and poll wakes POLLERR. */
    fn.revoked = true;
    assert(rbt_posix_net_bind(&net, s_dup, &addr.sa, sizeof(rbt_sockaddr_in_t)) == -1);
    assert(rbt_posix_net_errno(&net) == EPERM);
    rbt_pollfd_t pfd = { .fd = s_dup, .events = RBT_POLLIN, .revents = 0 };
    assert(rbt_posix_poll(&posix, &pfd, 1, 0) == 1);
    assert((pfd.revents & RBT_POLLERR) != 0);

    rbt_addrinfo_t *res = NULL;
    assert(rbt_posix_net_getaddrinfo(&net, "revoked.test", "80", NULL, &res) == RBT_EAI_SYSTEM);
    assert(rbt_posix_net_errno(&net) == EPERM);
    fn.revoked = false;

    /* Closing last dup closes provider handle cleanly. */
    assert(rbt_posix_net_close(&net, s_dup) == 0);
    assert(fn.open_count == 1 && fn.close_count == 1);

    /* Dynamic cap revocation via rbt_posix_net_set_cap(NULL) while FD stays open. */
    int s2 = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, 0);
    assert(s2 >= 0);
    assert(rbt_posix_net_set_cap(&net, NULL, NULL) == 0);
    assert(rbt_posix_net_send(&net, s2, "x", 1, 0) == -1);
    assert(rbt_posix_net_errno(&net) == EACCES);
    assert(rbt_posix_write(&posix, s2, "x", 1) == -1);
    assert(rbt_posix_errno(&posix) == EACCES);
    assert(rbt_posix_net_close(&net, s2) == 0);

    /* Destroy posix BEFORE net: must not UAF or leak. */
    assert(rbt_posix_net_set_cap(&net, &k_fake_net_ops, &fn) == 0);
    int s3 = rbt_posix_net_socket(&net, RBT_AF_INET, RBT_SOCK_STREAM, 0);
    assert(s3 >= 0);
    rbt_posix_destroy(&posix);
    rbt_posix_net_destroy(&net);
}

int main(void) {
    int passed = 0;
    RUN_TEST(passed, test_cap_denial_and_missing_ops);
    RUN_TEST(passed, test_tcp_loopback_lifecycle);
    RUN_TEST(passed, test_tcp_ipv6_loopback);
    RUN_TEST(passed, test_udp_sendto_recvfrom);
    RUN_TEST(passed, test_nonblock_poll_epoll_and_so_error);
    RUN_TEST(passed, test_inet_pton_ntop_and_getaddrinfo);
    RUN_TEST(passed, test_dup_bad_fd_bounds_and_revocation);
    printf("All %d rbt_posix_net tests passed.\n", passed);
    return 0;
}
