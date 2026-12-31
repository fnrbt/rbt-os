/* Capability-scoped POSIX socket & DNS adapter layered over rbt_posix_ctx_t.
 *
 * Pure C11 implementation: zero host socket headers, zero ambient network
 * authority, zero global mutable state.
 */
#include "rbt_posix_net.h"

#include <stdlib.h>
#include <string.h>

/* --------------------------------------------------------------------------
 * Error helpers & handle packing
 * -------------------------------------------------------------------------- */

static int net_set_err(rbt_posix_net_ctx_t *net, int err) {
    if (err < 0) err = -err;
    if (err == 0) err = EIO;
    if (net) {
        net->last_errno = err;
        if (net->posix) net->posix->last_errno = err;
    }
    errno = err;
    return -1;
}

static int64_t net_set_err64(rbt_posix_net_ctx_t *net, int err) {
    (void)net_set_err(net, err);
    return -1;
}

static void net_clear_err(rbt_posix_net_ctx_t *net) {
    if (net) {
        net->last_errno = 0;
        if (net->posix) net->posix->last_errno = 0;
    }
}

static int64_t pack_handle(uint32_t slot_idx, uint32_t gen) {
    return (int64_t)(((uint64_t)(gen & 0x7FFFFFFFU) << 32) | (uint64_t)(slot_idx & 0xFFFFFFFFU));
}

static bool unpack_handle(int64_t bh, uint32_t *out_idx, uint32_t *out_gen) {
    if (bh < 0) return false;
    uint64_t u = (uint64_t)bh;
    uint32_t idx = (uint32_t)(u & 0xFFFFFFFFU);
    uint32_t gen = (uint32_t)((u >> 32) & 0x7FFFFFFFU);
    if (idx >= RBT_NET_MAX_SOCKETS || gen == 0) return false;
    *out_idx = idx;
    *out_gen = gen;
    return true;
}

static int slot_alloc(rbt_posix_net_ctx_t *net, uint32_t *out_idx, uint32_t *out_gen) {
    for (uint32_t i = 0; i < RBT_NET_MAX_SOCKETS; i++) {
        if (!net->slots[i].in_use) {
            uint32_t gen = net->next_gen++;
            if (gen == 0 || gen > 0x7FFFFFFFU) {
                gen = 1;
                net->next_gen = 2;
            }
            memset(&net->slots[i], 0, sizeof(net->slots[i]));
            net->slots[i].in_use = true;
            net->slots[i].gen = gen;
            net->slots[i].cap_handle = -1;
            *out_idx = i;
            *out_gen = gen;
            return 0;
        }
    }
    return EMFILE;
}

static bool slot_has_free(const rbt_posix_net_ctx_t *net) {
    for (uint32_t i = 0; i < RBT_NET_MAX_SOCKETS; i++) {
        if (!net->slots[i].in_use) return true;
    }
    return false;
}

static rbt_net_sock_slot_t *slot_lookup_bh(rbt_posix_net_ctx_t *net, int64_t bh) {
    if (!net || !net->initialized) return NULL;
    uint32_t idx = 0, gen = 0;
    if (!unpack_handle(bh, &idx, &gen)) return NULL;
    rbt_net_sock_slot_t *s = &net->slots[idx];
    if (!s->in_use || s->gen != gen) return NULL;
    return s;
}

static rbt_net_sock_slot_t *slot_lookup_fd(rbt_posix_net_ctx_t *net, int fd, int *out_err) {
    if (!net || !net->initialized || !net->posix || !net->posix->initialized) {
        if (out_err) *out_err = EINVAL;
        return NULL;
    }
    rbt_fd_kind_t kind = rbt_posix_fd_kind(net->posix, fd);
    if (kind == RBT_FD_NONE) {
        if (out_err) *out_err = EBADF;
        return NULL;
    }
    if (kind != RBT_FD_SOCKET) {
        if (out_err) *out_err = ENOTSOCK;
        return NULL;
    }
    int64_t bh = -1;
    int rc = rbt_posix_socket_handle(net->posix, fd, &bh);
    if (rc != 0) {
        if (out_err) *out_err = rc;
        return NULL;
    }
    rbt_net_sock_slot_t *s = slot_lookup_bh(net, bh);
    if (!s) {
        if (out_err) *out_err = EBADF;
        return NULL;
    }
    return s;
}

static bool fd_is_nonblock(rbt_posix_net_ctx_t *net, int fd) {
    int fl = rbt_posix_fcntl(net->posix, fd, RBT_F_GETFL, 0);
    if (fl < 0) return false;
    return ((uint32_t)fl & RBT_O_NONBLOCK) != 0;
}

static int validate_sockaddr(const rbt_sockaddr_t *addr, rbt_socklen_t addrlen) {
    if (!addr) return EINVAL;
    if (addrlen < sizeof(rbt_sa_family_t) || addrlen > sizeof(rbt_sockaddr_storage_t)) {
        return EINVAL;
    }
    rbt_sa_family_t fam = 0;
    memcpy(&fam, addr, sizeof(fam));
    if (fam == RBT_AF_INET) {
        if (addrlen < sizeof(rbt_sockaddr_in_t)) return EINVAL;
        return 0;
    }
    if (fam == RBT_AF_INET6) {
        if (addrlen < sizeof(rbt_sockaddr_in6_t)) return EINVAL;
        return 0;
    }
    return EAFNOSUPPORT;
}

static void copy_out_addr(const rbt_sockaddr_storage_t *src, rbt_socklen_t src_len,
                          rbt_sockaddr_t *dst, rbt_socklen_t *inout_len) {
    if (!dst || !inout_len) return;
    rbt_socklen_t cap = *inout_len;
    rbt_socklen_t copy_len = src_len < cap ? src_len : cap;
    if (copy_len > 0) memcpy(dst, src, copy_len);
    *inout_len = src_len;
}

static int normalize_socket_args(int domain, int type, int protocol,
                                 int *out_base_type, int *out_proto,
                                 uint32_t *out_status_flags, uint32_t *out_fd_flags) {
    if (domain != RBT_AF_INET && domain != RBT_AF_INET6) {
        return EAFNOSUPPORT;
    }
    uint32_t raw_type = (uint32_t)type;
    uint32_t flags = raw_type & ~RBT_SOCK_TYPE_MASK;
    int base_type = (int)(raw_type & RBT_SOCK_TYPE_MASK);
    if (flags & ~(RBT_SOCK_NONBLOCK | RBT_SOCK_CLOEXEC)) {
        return EINVAL;
    }
    if (base_type != RBT_SOCK_STREAM && base_type != RBT_SOCK_DGRAM) {
        return EPROTONOSUPPORT;
    }
    int proto = protocol;
    if (proto == 0) {
        proto = (base_type == RBT_SOCK_STREAM) ? RBT_IPPROTO_TCP : RBT_IPPROTO_UDP;
    } else if (base_type == RBT_SOCK_STREAM && proto != RBT_IPPROTO_TCP) {
        return EPROTONOSUPPORT;
    } else if (base_type == RBT_SOCK_DGRAM && proto != RBT_IPPROTO_UDP) {
        return EPROTONOSUPPORT;
    }
    *out_base_type = base_type;
    *out_proto = proto;
    *out_status_flags = (flags & RBT_SOCK_NONBLOCK) ? RBT_O_NONBLOCK : 0U;
    *out_fd_flags = (flags & RBT_SOCK_CLOEXEC) ? RBT_FD_CLOEXEC : 0U;
    return 0;
}

/* --------------------------------------------------------------------------
 * Bridge callbacks installed into rbt_posix_ctx_t.cfg.socket_ops
 * -------------------------------------------------------------------------- */

static int64_t net_bridge_read(void *user, int64_t bh, void *dst, size_t len, bool nonblock) {
    rbt_posix_net_ctx_t *net = (rbt_posix_net_ctx_t *)user;
    rbt_net_sock_slot_t *s = slot_lookup_bh(net, bh);
    if (!s) return -EBADF;
    if (!net->cap_ops) return -EACCES;
    if (!net->cap_ops->recv) return -ENOSYS;
    return net->cap_ops->recv(net->cap_ctx, s->cap_handle, dst, len, 0, nonblock);
}

static int64_t net_bridge_write(void *user, int64_t bh, const void *src, size_t len, bool nonblock) {
    rbt_posix_net_ctx_t *net = (rbt_posix_net_ctx_t *)user;
    rbt_net_sock_slot_t *s = slot_lookup_bh(net, bh);
    if (!s) return -EBADF;
    if (!net->cap_ops) return -EACCES;
    if (!net->cap_ops->send) return -ENOSYS;
    return net->cap_ops->send(net->cap_ctx, s->cap_handle, src, len, 0, nonblock);
}

static int16_t net_bridge_poll(void *user, int64_t bh, int16_t requested_events) {
    rbt_posix_net_ctx_t *net = (rbt_posix_net_ctx_t *)user;
    rbt_net_sock_slot_t *s = slot_lookup_bh(net, bh);
    if (!s) return RBT_POLLNVAL;
    if (!net->cap_ops || !net->cap_ops->poll_revents) return RBT_POLLERR;
    return net->cap_ops->poll_revents(net->cap_ctx, s->cap_handle, requested_events);
}

static int net_bridge_close(void *user, int64_t bh) {
    rbt_posix_net_ctx_t *net = (rbt_posix_net_ctx_t *)user;
    rbt_net_sock_slot_t *s = slot_lookup_bh(net, bh);
    if (!s) return -EBADF;
    int64_t cap_h = s->cap_handle;
    const rbt_net_cap_ops_t *ops = net->cap_ops;
    void *cap_ctx = net->cap_ctx;
    memset(s, 0, sizeof(*s));
    if (ops && ops->close && cap_h >= 0) {
        return ops->close(cap_ctx, cap_h);
    }
    return 0;
}

static const rbt_socket_ops_t k_net_socket_ops = {
    .read  = net_bridge_read,
    .write = net_bridge_write,
    .poll  = net_bridge_poll,
    .close = net_bridge_close,
};

/* --------------------------------------------------------------------------
 * Lifecycle & capability management
 * -------------------------------------------------------------------------- */

int rbt_posix_net_init(rbt_posix_net_ctx_t *net, rbt_posix_ctx_t *posix,
                       const rbt_net_cap_ops_t *cap_ops, void *cap_ctx) {
    if (!net || !posix || !posix->initialized) {
        return net_set_err(net, EINVAL);
    }
    memset(net, 0, sizeof(*net));
    net->posix = posix;
    net->cap_ops = cap_ops;
    net->cap_ctx = cap_ctx;
    net->prev_socket_ops = posix->cfg.socket_ops;
    net->prev_socket_user = posix->cfg.socket_user;
    net->next_gen = 1;
    net->initialized = true;

    posix->cfg.socket_ops = &k_net_socket_ops;
    posix->cfg.socket_user = net;
    net_clear_err(net);
    return 0;
}

void rbt_posix_net_destroy(rbt_posix_net_ctx_t *net) {
    if (!net || !net->initialized) return;

    if (net->posix && net->posix->initialized) {
        for (int fd = 0; (size_t)fd < RBT_POSIX_MAX_FDS; fd++) {
            int64_t bh = -1;
            if (rbt_posix_socket_handle(net->posix, fd, &bh) == 0 &&
                slot_lookup_bh(net, bh) != NULL) {
                (void)rbt_posix_close(net->posix, fd);
            }
        }
        if (net->posix->cfg.socket_user == net &&
            net->posix->cfg.socket_ops == &k_net_socket_ops) {
            net->posix->cfg.socket_ops = net->prev_socket_ops;
            net->posix->cfg.socket_user = net->prev_socket_user;
        }
    }

    for (uint32_t i = 0; i < RBT_NET_MAX_SOCKETS; i++) {
        if (net->slots[i].in_use) {
            if (net->cap_ops && net->cap_ops->close && net->slots[i].cap_handle >= 0) {
                (void)net->cap_ops->close(net->cap_ctx, net->slots[i].cap_handle);
            }
            memset(&net->slots[i], 0, sizeof(net->slots[i]));
        }
    }
    net->cap_ops = NULL;
    net->cap_ctx = NULL;
    net->initialized = false;
}

int rbt_posix_net_set_cap(rbt_posix_net_ctx_t *net,
                          const rbt_net_cap_ops_t *cap_ops, void *cap_ctx) {
    if (!net || !net->initialized) return net_set_err(net, EINVAL);
    net->cap_ops = cap_ops;
    net->cap_ctx = cap_ctx;
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_errno(const rbt_posix_net_ctx_t *net) {
    return net ? net->last_errno : errno;
}

/* --------------------------------------------------------------------------
 * Socket operations
 * -------------------------------------------------------------------------- */

int rbt_posix_net_socket(rbt_posix_net_ctx_t *net, int domain, int type, int protocol) {
    if (!net || !net->initialized || !net->posix || !net->posix->initialized) {
        return net_set_err(net, EINVAL);
    }
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->socket) return net_set_err(net, ENOSYS);

    int base_type = 0, norm_proto = 0;
    uint32_t status_flags = 0, fd_flags = 0;
    int rc = normalize_socket_args(domain, type, protocol,
                                   &base_type, &norm_proto,
                                   &status_flags, &fd_flags);
    if (rc != 0) return net_set_err(net, rc);

    if (!slot_has_free(net)) return net_set_err(net, EMFILE);

    int64_t cap_h = net->cap_ops->socket(net->cap_ctx, domain, base_type, norm_proto);
    if (cap_h < 0) return net_set_err(net, (int)(-cap_h));

    uint32_t idx = 0, gen = 0;
    rc = slot_alloc(net, &idx, &gen);
    if (rc != 0) {
        if (net->cap_ops->close) (void)net->cap_ops->close(net->cap_ctx, cap_h);
        return net_set_err(net, rc);
    }
    net->slots[idx].cap_handle = cap_h;
    net->slots[idx].domain = domain;
    net->slots[idx].type = base_type;
    net->slots[idx].protocol = norm_proto;

    int fd = rbt_posix_register_socket(net->posix, pack_handle(idx, gen), status_flags, fd_flags);
    if (fd < 0) {
        int saved_err = rbt_posix_errno(net->posix);
        memset(&net->slots[idx], 0, sizeof(net->slots[idx]));
        if (net->cap_ops->close) (void)net->cap_ops->close(net->cap_ctx, cap_h);
        return net_set_err(net, saved_err);
    }
    net_clear_err(net);
    return fd;
}

int rbt_posix_net_connect(rbt_posix_net_ctx_t *net, int fd,
                          const rbt_sockaddr_t *addr, rbt_socklen_t addrlen) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->connect) return net_set_err(net, ENOSYS);
    err = validate_sockaddr(addr, addrlen);
    if (err != 0) return net_set_err(net, err);

    bool nb = fd_is_nonblock(net, fd);
    int rc = net->cap_ops->connect(net->cap_ctx, s->cap_handle, addr, addrlen, nb);
    if (rc < 0) return net_set_err(net, -rc);
    if (rc > 0) return net_set_err(net, rc);
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_bind(rbt_posix_net_ctx_t *net, int fd,
                       const rbt_sockaddr_t *addr, rbt_socklen_t addrlen) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->bind) return net_set_err(net, ENOSYS);
    err = validate_sockaddr(addr, addrlen);
    if (err != 0) return net_set_err(net, err);

    int rc = net->cap_ops->bind(net->cap_ctx, s->cap_handle, addr, addrlen);
    if (rc < 0) return net_set_err(net, -rc);
    if (rc > 0) return net_set_err(net, rc);
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_listen(rbt_posix_net_ctx_t *net, int fd, int backlog) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->listen) return net_set_err(net, ENOSYS);
    if (backlog < 0) backlog = 0;

    int rc = net->cap_ops->listen(net->cap_ctx, s->cap_handle, backlog);
    if (rc < 0) return net_set_err(net, -rc);
    if (rc > 0) return net_set_err(net, rc);
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_accept(rbt_posix_net_ctx_t *net, int fd,
                         rbt_sockaddr_t *addr, rbt_socklen_t *addrlen,
                         int flags) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->accept) return net_set_err(net, ENOSYS);
    if ((uint32_t)flags & ~(RBT_SOCK_NONBLOCK | RBT_SOCK_CLOEXEC)) {
        return net_set_err(net, EINVAL);
    }
    if (addr && !addrlen) return net_set_err(net, EINVAL);
    if (!slot_has_free(net)) return net_set_err(net, EMFILE);

    rbt_sockaddr_storage_t peer;
    memset(&peer, 0, sizeof(peer));
    rbt_socklen_t peer_len = (rbt_socklen_t)sizeof(peer);
    bool nb = fd_is_nonblock(net, fd);

    int64_t new_cap_h = net->cap_ops->accept(net->cap_ctx, s->cap_handle,
                                             addr ? &peer : NULL,
                                             addr ? &peer_len : NULL,
                                             nb);
    if (new_cap_h < 0) return net_set_err(net, (int)(-new_cap_h));

    uint32_t idx = 0, gen = 0;
    int rc = slot_alloc(net, &idx, &gen);
    if (rc != 0) {
        if (net->cap_ops->close) (void)net->cap_ops->close(net->cap_ctx, new_cap_h);
        return net_set_err(net, rc);
    }
    net->slots[idx].cap_handle = new_cap_h;
    net->slots[idx].domain = s->domain;
    net->slots[idx].type = s->type;
    net->slots[idx].protocol = s->protocol;

    uint32_t status_flags = ((uint32_t)flags & RBT_SOCK_NONBLOCK) ? RBT_O_NONBLOCK : 0U;
    uint32_t fd_flags = ((uint32_t)flags & RBT_SOCK_CLOEXEC) ? RBT_FD_CLOEXEC : 0U;
    int new_fd = rbt_posix_register_socket(net->posix, pack_handle(idx, gen),
                                           status_flags, fd_flags);
    if (new_fd < 0) {
        int saved_err = rbt_posix_errno(net->posix);
        memset(&net->slots[idx], 0, sizeof(net->slots[idx]));
        if (net->cap_ops->close) (void)net->cap_ops->close(net->cap_ctx, new_cap_h);
        return net_set_err(net, saved_err);
    }
    if (addr && addrlen) {
        copy_out_addr(&peer, peer_len, addr, addrlen);
    }
    net_clear_err(net);
    return new_fd;
}

int64_t rbt_posix_net_send(rbt_posix_net_ctx_t *net, int fd,
                           const void *buf, size_t len, int flags) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err64(net, err);
    if (!net->cap_ops) return net_set_err64(net, EACCES);
    if (!net->cap_ops->send) return net_set_err64(net, ENOSYS);
    if (len > 0 && !buf) return net_set_err64(net, EINVAL);
    if (flags & ~RBT_MSG_SUPPORTED_MASK) return net_set_err64(net, EINVAL);

    bool nb = fd_is_nonblock(net, fd) || ((flags & RBT_MSG_DONTWAIT) != 0);
    int64_t n = net->cap_ops->send(net->cap_ctx, s->cap_handle, buf, len, flags, nb);
    if (n < 0) return net_set_err64(net, (int)(-n));
    net_clear_err(net);
    return n;
}

int64_t rbt_posix_net_recv(rbt_posix_net_ctx_t *net, int fd,
                           void *buf, size_t len, int flags) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err64(net, err);
    if (!net->cap_ops) return net_set_err64(net, EACCES);
    if (!net->cap_ops->recv) return net_set_err64(net, ENOSYS);
    if (len > 0 && !buf) return net_set_err64(net, EINVAL);
    if (flags & ~RBT_MSG_SUPPORTED_MASK) return net_set_err64(net, EINVAL);

    bool nb = fd_is_nonblock(net, fd) || ((flags & RBT_MSG_DONTWAIT) != 0);
    int64_t n = net->cap_ops->recv(net->cap_ctx, s->cap_handle, buf, len, flags, nb);
    if (n < 0) return net_set_err64(net, (int)(-n));
    net_clear_err(net);
    return n;
}

int64_t rbt_posix_net_sendto(rbt_posix_net_ctx_t *net, int fd,
                             const void *buf, size_t len, int flags,
                             const rbt_sockaddr_t *dest_addr, rbt_socklen_t addrlen) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err64(net, err);
    if (!net->cap_ops) return net_set_err64(net, EACCES);
    if (!net->cap_ops->sendto) return net_set_err64(net, ENOSYS);
    if (len > 0 && !buf) return net_set_err64(net, EINVAL);
    if (flags & ~RBT_MSG_SUPPORTED_MASK) return net_set_err64(net, EINVAL);
    if (dest_addr) {
        err = validate_sockaddr(dest_addr, addrlen);
        if (err != 0) return net_set_err64(net, err);
    } else if (addrlen != 0) {
        return net_set_err64(net, EINVAL);
    }

    bool nb = fd_is_nonblock(net, fd) || ((flags & RBT_MSG_DONTWAIT) != 0);
    int64_t n = net->cap_ops->sendto(net->cap_ctx, s->cap_handle, buf, len, flags,
                                     dest_addr, addrlen, nb);
    if (n < 0) return net_set_err64(net, (int)(-n));
    net_clear_err(net);
    return n;
}

int64_t rbt_posix_net_recvfrom(rbt_posix_net_ctx_t *net, int fd,
                               void *buf, size_t len, int flags,
                               rbt_sockaddr_t *src_addr, rbt_socklen_t *addrlen) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err64(net, err);
    if (!net->cap_ops) return net_set_err64(net, EACCES);
    if (!net->cap_ops->recvfrom) return net_set_err64(net, ENOSYS);
    if (len > 0 && !buf) return net_set_err64(net, EINVAL);
    if (flags & ~RBT_MSG_SUPPORTED_MASK) return net_set_err64(net, EINVAL);
    if (src_addr && !addrlen) return net_set_err64(net, EINVAL);

    rbt_sockaddr_storage_t src;
    memset(&src, 0, sizeof(src));
    rbt_socklen_t src_len = (rbt_socklen_t)sizeof(src);
    bool nb = fd_is_nonblock(net, fd) || ((flags & RBT_MSG_DONTWAIT) != 0);

    int64_t n = net->cap_ops->recvfrom(net->cap_ctx, s->cap_handle, buf, len, flags,
                                       src_addr ? &src : NULL,
                                       src_addr ? &src_len : NULL,
                                       nb);
    if (n < 0) return net_set_err64(net, (int)(-n));
    if (src_addr && addrlen) {
        copy_out_addr(&src, src_len, src_addr, addrlen);
    }
    net_clear_err(net);
    return n;
}

int rbt_posix_net_shutdown(rbt_posix_net_ctx_t *net, int fd, int how) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->shutdown) return net_set_err(net, ENOSYS);
    if (how != RBT_SHUT_RD && how != RBT_SHUT_WR && how != RBT_SHUT_RDWR) {
        return net_set_err(net, EINVAL);
    }

    int rc = net->cap_ops->shutdown(net->cap_ctx, s->cap_handle, how);
    if (rc < 0) return net_set_err(net, -rc);
    if (rc > 0) return net_set_err(net, rc);
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_setsockopt(rbt_posix_net_ctx_t *net, int fd,
                             int level, int optname,
                             const void *optval, rbt_socklen_t optlen) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->setsockopt) return net_set_err(net, ENOSYS);
    if (!optval || optlen == 0) return net_set_err(net, EINVAL);

    int rc = net->cap_ops->setsockopt(net->cap_ctx, s->cap_handle,
                                      level, optname, optval, optlen);
    if (rc < 0) return net_set_err(net, -rc);
    if (rc > 0) return net_set_err(net, rc);
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_getsockopt(rbt_posix_net_ctx_t *net, int fd,
                             int level, int optname,
                             void *optval, rbt_socklen_t *optlen) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!optval || !optlen || *optlen == 0) return net_set_err(net, EINVAL);

    /* SO_ERROR: surface pending adapter error first, otherwise query provider. */
    if (level == RBT_SOL_SOCKET && optname == RBT_SO_ERROR) {
        if (*optlen < (rbt_socklen_t)sizeof(int)) return net_set_err(net, EINVAL);
        if (s->so_error != 0) {
            int val = s->so_error;
            s->so_error = 0;
            memcpy(optval, &val, sizeof(val));
            *optlen = (rbt_socklen_t)sizeof(val);
            net_clear_err(net);
            return 0;
        }
        if (net->cap_ops->getsockopt) {
            int rc = net->cap_ops->getsockopt(net->cap_ctx, s->cap_handle,
                                              level, optname, optval, optlen);
            if (rc == 0) {
                net_clear_err(net);
                return 0;
            }
            if (rc != -ENOSYS && rc != -ENOPROTOOPT) {
                return net_set_err(net, rc < 0 ? -rc : rc);
            }
        }
        int zero = 0;
        memcpy(optval, &zero, sizeof(zero));
        *optlen = (rbt_socklen_t)sizeof(zero);
        net_clear_err(net);
        return 0;
    }

    if (level == RBT_SOL_SOCKET && optname == RBT_SO_TYPE) {
        if (*optlen < (rbt_socklen_t)sizeof(int)) return net_set_err(net, EINVAL);
        if (net->cap_ops->getsockopt) {
            int rc = net->cap_ops->getsockopt(net->cap_ctx, s->cap_handle,
                                              level, optname, optval, optlen);
            if (rc == 0) {
                net_clear_err(net);
                return 0;
            }
            if (rc != -ENOSYS && rc != -ENOPROTOOPT) {
                return net_set_err(net, rc < 0 ? -rc : rc);
            }
        }
        int t = s->type;
        memcpy(optval, &t, sizeof(t));
        *optlen = (rbt_socklen_t)sizeof(t);
        net_clear_err(net);
        return 0;
    }

    if (!net->cap_ops->getsockopt) return net_set_err(net, ENOSYS);
    int rc = net->cap_ops->getsockopt(net->cap_ctx, s->cap_handle,
                                      level, optname, optval, optlen);
    if (rc < 0) return net_set_err(net, -rc);
    if (rc > 0) return net_set_err(net, rc);
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_getsockname(rbt_posix_net_ctx_t *net, int fd,
                              rbt_sockaddr_t *addr, rbt_socklen_t *addrlen) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->getsockname) return net_set_err(net, ENOSYS);
    if (!addr || !addrlen) return net_set_err(net, EINVAL);

    rbt_sockaddr_storage_t out;
    memset(&out, 0, sizeof(out));
    rbt_socklen_t out_len = (rbt_socklen_t)sizeof(out);
    int rc = net->cap_ops->getsockname(net->cap_ctx, s->cap_handle, &out, &out_len);
    if (rc < 0) return net_set_err(net, -rc);
    if (rc > 0) return net_set_err(net, rc);
    copy_out_addr(&out, out_len, addr, addrlen);
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_getpeername(rbt_posix_net_ctx_t *net, int fd,
                              rbt_sockaddr_t *addr, rbt_socklen_t *addrlen) {
    int err = 0;
    rbt_net_sock_slot_t *s = slot_lookup_fd(net, fd, &err);
    if (!s) return net_set_err(net, err);
    if (!net->cap_ops) return net_set_err(net, EACCES);
    if (!net->cap_ops->getpeername) return net_set_err(net, ENOSYS);
    if (!addr || !addrlen) return net_set_err(net, EINVAL);

    rbt_sockaddr_storage_t out;
    memset(&out, 0, sizeof(out));
    rbt_socklen_t out_len = (rbt_socklen_t)sizeof(out);
    int rc = net->cap_ops->getpeername(net->cap_ctx, s->cap_handle, &out, &out_len);
    if (rc < 0) return net_set_err(net, -rc);
    if (rc > 0) return net_set_err(net, rc);
    copy_out_addr(&out, out_len, addr, addrlen);
    net_clear_err(net);
    return 0;
}

int rbt_posix_net_close(rbt_posix_net_ctx_t *net, int fd) {
    int err = 0;
    if (!slot_lookup_fd(net, fd, &err)) {
        return net_set_err(net, err);
    }
    int rc = rbt_posix_close(net->posix, fd);
    if (rc < 0) {
        return net_set_err(net, rbt_posix_errno(net->posix));
    }
    net_clear_err(net);
    return 0;
}

/* --------------------------------------------------------------------------
 * Pure C11 IPv4 / IPv6 literal parsing & formatting
 * -------------------------------------------------------------------------- */

static int hex_val(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return 10 + (c - 'a');
    if (c >= 'A' && c <= 'F') return 10 + (c - 'A');
    return -1;
}

static bool parse_ipv4(const char *s, uint8_t out[4]) {
    if (!s || !s[0]) return false;
    const char *p = s;
    for (int oct = 0; oct < 4; oct++) {
        if (*p < '0' || *p > '9') return false;
        if (*p == '0' && p[1] >= '0' && p[1] <= '9') return false; /* reject leading zero */
        unsigned int val = 0;
        int digits = 0;
        while (*p >= '0' && *p <= '9') {
            val = val * 10U + (unsigned int)(*p - '0');
            if (val > 255U || ++digits > 3) return false;
            p++;
        }
        out[oct] = (uint8_t)val;
        if (oct < 3) {
            if (*p != '.') return false;
            p++;
        }
    }
    return *p == '\0';
}

static bool parse_ipv6_with_scope(const char *s, uint8_t out[16],
                                  bool allow_scope, uint32_t *out_scope_id) {
    if (out_scope_id) *out_scope_id = 0;
    if (!s || !s[0]) return false;

    char addr_buf[RBT_NET_HOST_MAX];
    const char *pct = strchr(s, '%');
    if (pct) {
        if (!allow_scope) return false;
        size_t alen = (size_t)(pct - s);
        if (alen == 0 || alen >= sizeof(addr_buf)) return false;
        memcpy(addr_buf, s, alen);
        addr_buf[alen] = '\0';
        const char *sc = pct + 1;
        if (!sc[0]) return false;
        uint64_t sid = 0;
        while (*sc) {
            if (*sc < '0' || *sc > '9') return false;
            sid = sid * 10ULL + (uint64_t)(*sc - '0');
            if (sid > UINT32_MAX) return false;
            sc++;
        }
        if (out_scope_id) *out_scope_id = (uint32_t)sid;
        s = addr_buf;
    }

    uint16_t words[8];
    memset(words, 0, sizeof(words));
    int count = 0;
    int compress_pos = -1;
    const char *p = s;

    if (*p == ':') {
        if (p[1] != ':') return false;
        compress_pos = 0;
        p += 2;
        if (*p == '\0') {
            memset(out, 0, 16);
            return true;
        }
    }

    while (*p != '\0') {
        if (count >= 8) return false;

        /* Check for embedded IPv4 tail (e.g. ::ffff:192.0.2.1). */
        const char *dot = strchr(p, '.');
        const char *colon = strchr(p, ':');
        if (dot && (!colon || dot < colon)) {
            if (count > 6) return false;
            uint8_t v4[4];
            if (!parse_ipv4(p, v4)) return false;
            words[count++] = (uint16_t)(((uint16_t)v4[0] << 8) | v4[1]);
            words[count++] = (uint16_t)(((uint16_t)v4[2] << 8) | v4[3]);
            break;
        }

        unsigned int val = 0;
        int digits = 0;
        while (*p != '\0' && *p != ':') {
            int hv = hex_val(*p);
            if (hv < 0 || ++digits > 4) return false;
            val = (val << 4) | (unsigned int)hv;
            p++;
        }
        if (digits == 0) return false;
        words[count++] = (uint16_t)val;

        if (*p == '\0') break;
        if (*p != ':') return false;
        p++;
        if (*p == ':') {
            if (compress_pos != -1) return false; /* multiple :: */
            compress_pos = count;
            p++;
            if (*p == '\0') break;
        } else if (*p == '\0') {
            return false; /* trailing single ':' */
        }
    }

    uint16_t final_words[8];
    memset(final_words, 0, sizeof(final_words));
    if (compress_pos == -1) {
        if (count != 8) return false;
        memcpy(final_words, words, sizeof(final_words));
    } else {
        if (count >= 8) return false;
        int tail = count - compress_pos;
        for (int i = 0; i < compress_pos; i++) {
            final_words[i] = words[i];
        }
        for (int i = 0; i < tail; i++) {
            final_words[8 - tail + i] = words[compress_pos + i];
        }
    }

    for (int i = 0; i < 8; i++) {
        out[i * 2]     = (uint8_t)((final_words[i] >> 8) & 0xFFU);
        out[i * 2 + 1] = (uint8_t)(final_words[i] & 0xFFU);
    }
    return true;
}

int rbt_posix_net_inet_pton(int af, const char *src, void *dst) {
    if (!src || !dst) return -1;
    if (af == RBT_AF_INET) {
        uint8_t b[4];
        if (!parse_ipv4(src, b)) return 0;
        memcpy(dst, b, sizeof(b));
        return 1;
    }
    if (af == RBT_AF_INET6) {
        uint8_t b[16];
        if (!parse_ipv6_with_scope(src, b, false, NULL)) return 0;
        memcpy(dst, b, sizeof(b));
        return 1;
    }
    errno = EAFNOSUPPORT;
    return -1;
}

static size_t append_dec(char *buf, size_t cap, size_t pos, unsigned int val) {
    char tmp[4];
    size_t n = 0;
    do {
        tmp[n++] = (char)('0' + (val % 10U));
        val /= 10U;
    } while (val > 0);
    while (n > 0) {
        if (pos + 1 >= cap) return cap;
        buf[pos++] = tmp[--n];
    }
    return pos;
}

static size_t append_hex(char *buf, size_t cap, size_t pos, uint16_t val) {
    static const char k_hex[] = "0123456789abcdef";
    char tmp[4];
    size_t n = 0;
    do {
        tmp[n++] = k_hex[val & 0xFU];
        val >>= 4;
    } while (val > 0);
    while (n > 0) {
        if (pos + 1 >= cap) return cap;
        buf[pos++] = tmp[--n];
    }
    return pos;
}

int rbt_posix_net_inet_ntop(int af, const void *src, char *dst, size_t size) {
    if (!src || !dst || size == 0) {
        errno = EINVAL;
        return -1;
    }
    if (af == RBT_AF_INET) {
        const uint8_t *b = (const uint8_t *)src;
        size_t pos = 0;
        for (int i = 0; i < 4; i++) {
            if (i > 0) {
                if (pos + 1 >= size) { errno = ENOSPC; return -1; }
                dst[pos++] = '.';
            }
            pos = append_dec(dst, size, pos, b[i]);
            if (pos >= size) { errno = ENOSPC; return -1; }
        }
        dst[pos] = '\0';
        return 0;
    }
    if (af == RBT_AF_INET6) {
        const uint8_t *b = (const uint8_t *)src;
        uint16_t w[8];
        for (int i = 0; i < 8; i++) {
            w[i] = (uint16_t)(((uint16_t)b[i * 2] << 8) | b[i * 2 + 1]);
        }
        /* Find longest run of zeros (length >= 2) per RFC 5952. */
        int best_start = -1, best_len = 0;
        for (int i = 0; i < 8; ) {
            if (w[i] != 0) { i++; continue; }
            int j = i;
            while (j < 8 && w[j] == 0) j++;
            if (j - i > best_len && j - i >= 2) {
                best_start = i;
                best_len = j - i;
            }
            i = j;
        }
        size_t pos = 0;
        for (int i = 0; i < 8; ) {
            if (i == best_start) {
                if (pos + 2 >= size) { errno = ENOSPC; return -1; }
                dst[pos++] = ':';
                dst[pos++] = ':';
                i += best_len;
                continue;
            }
            if (i > 0 && i != best_start + best_len) {
                if (pos + 1 >= size) { errno = ENOSPC; return -1; }
                dst[pos++] = ':';
            }
            pos = append_hex(dst, size, pos, w[i]);
            if (pos >= size) { errno = ENOSPC; return -1; }
            i++;
        }
        dst[pos] = '\0';
        return 0;
    }
    errno = EAFNOSUPPORT;
    return -1;
}

/* --------------------------------------------------------------------------
 * getaddrinfo / freeaddrinfo
 * -------------------------------------------------------------------------- */

static int parse_service_port(const char *service, uint16_t *out_port) {
    if (!service || service[0] == '\0') {
        *out_port = 0;
        return RBT_EAI_NONE;
    }
    uint32_t port = 0;
    const char *p = service;
    while (*p) {
        if (*p < '0' || *p > '9') return RBT_EAI_SERVICE;
        port = port * 10U + (uint32_t)(*p - '0');
        if (port > 65535U) return RBT_EAI_SERVICE;
        p++;
    }
    *out_port = (uint16_t)port;
    return RBT_EAI_NONE;
}

static rbt_addrinfo_t *ai_alloc_node(int family, int socktype, int protocol,
                                     const rbt_sockaddr_storage_t *addr,
                                     rbt_socklen_t addrlen) {
    rbt_addrinfo_t *ai = (rbt_addrinfo_t *)calloc(1, sizeof(*ai));
    if (!ai) return NULL;
    ai->ai_family = family;
    ai->ai_socktype = socktype;
    ai->ai_protocol = protocol;
    ai->ai_addrlen = addrlen;
    ai->ai_addr_storage = *addr;
    ai->ai_addr = &ai->ai_addr_storage.sa;
    ai->ai_canonname = NULL;
    ai->ai_next = NULL;
    return ai;
}

static char *dup_cstr(const char *s) {
    if (!s) return NULL;
    size_t n = strlen(s) + 1;
    char *copy = (char *)malloc(n);
    if (!copy) return NULL;
    memcpy(copy, s, n);
    return copy;
}

static int ai_set_canonname(rbt_addrinfo_t *head, const char *name) {
    if (!head || !name) return RBT_EAI_NONE;
    head->ai_canonname = dup_cstr(name);
    return head->ai_canonname ? RBT_EAI_NONE : RBT_EAI_MEMORY;
}

static void ai_append(rbt_addrinfo_t **head, rbt_addrinfo_t **tail, rbt_addrinfo_t *node) {
    if (!*head) {
        *head = node;
        *tail = node;
    } else {
        (*tail)->ai_next = node;
        *tail = node;
    }
}

static int ai_emit_addr(rbt_addrinfo_t **head, rbt_addrinfo_t **tail,
                        int family, const uint8_t *ip_bytes, uint32_t scope_id,
                        uint16_t port_host, int hint_socktype, int hint_proto) {
    int types[2];
    int protos[2];
    int n = 0;

    if (hint_socktype == 0) {
        if (hint_proto == 0 || hint_proto == RBT_IPPROTO_TCP) {
            types[n] = RBT_SOCK_STREAM;
            protos[n] = RBT_IPPROTO_TCP;
            n++;
        }
        if (hint_proto == 0 || hint_proto == RBT_IPPROTO_UDP) {
            types[n] = RBT_SOCK_DGRAM;
            protos[n] = RBT_IPPROTO_UDP;
            n++;
        }
    } else if (hint_socktype == RBT_SOCK_STREAM) {
        types[n] = RBT_SOCK_STREAM;
        protos[n] = RBT_IPPROTO_TCP;
        n++;
    } else if (hint_socktype == RBT_SOCK_DGRAM) {
        types[n] = RBT_SOCK_DGRAM;
        protos[n] = RBT_IPPROTO_UDP;
        n++;
    }

    rbt_sockaddr_storage_t st;
    memset(&st, 0, sizeof(st));
    rbt_socklen_t addrlen = 0;
    if (family == RBT_AF_INET) {
        st.sin.sin_family = RBT_AF_INET;
        st.sin.sin_port = rbt_htons(port_host);
        memcpy(st.sin.sin_addr.s_addr, ip_bytes, 4);
        addrlen = (rbt_socklen_t)sizeof(rbt_sockaddr_in_t);
    } else {
        st.sin6.sin6_family = RBT_AF_INET6;
        st.sin6.sin6_port = rbt_htons(port_host);
        memcpy(st.sin6.sin6_addr.s6_addr, ip_bytes, 16);
        st.sin6.sin6_scope_id = scope_id;
        addrlen = (rbt_socklen_t)sizeof(rbt_sockaddr_in6_t);
    }

    for (int i = 0; i < n; i++) {
        rbt_addrinfo_t *node = ai_alloc_node(family, types[i], protos[i], &st, addrlen);
        if (!node) return RBT_EAI_MEMORY;
        ai_append(head, tail, node);
    }
    return RBT_EAI_NONE;
}

int rbt_posix_net_getaddrinfo(rbt_posix_net_ctx_t *net,
                              const char *node, const char *service,
                              const rbt_addrinfo_t *hints,
                              rbt_addrinfo_t **out_res) {
    if (!net || !net->initialized || !out_res) return RBT_EAI_FAIL;
    *out_res = NULL;

    int flags = 0;
    int family = RBT_AF_UNSPEC;
    int socktype = 0;
    int protocol = 0;

    if (hints) {
        if (hints->ai_flags & ~RBT_AI_SUPPORTED_MASK) return RBT_EAI_BADFLAGS;
        flags = hints->ai_flags;
        family = hints->ai_family;
        socktype = hints->ai_socktype;
        protocol = hints->ai_protocol;

        if (family != RBT_AF_UNSPEC && family != RBT_AF_INET && family != RBT_AF_INET6) {
            return RBT_EAI_FAMILY;
        }
        if (socktype != 0 && socktype != RBT_SOCK_STREAM && socktype != RBT_SOCK_DGRAM) {
            return RBT_EAI_SOCKTYPE;
        }
        if (protocol != 0 && protocol != RBT_IPPROTO_TCP && protocol != RBT_IPPROTO_UDP) {
            return RBT_EAI_SOCKTYPE;
        }
        if ((socktype == RBT_SOCK_STREAM && protocol == RBT_IPPROTO_UDP) ||
            (socktype == RBT_SOCK_DGRAM && protocol == RBT_IPPROTO_TCP)) {
            return RBT_EAI_SOCKTYPE;
        }
    }

    if (!node && !service) return RBT_EAI_NONAME;

    uint16_t port_host = 0;
    int rc = parse_service_port(service, &port_host);
    if (rc != RBT_EAI_NONE) return rc;

    rbt_addrinfo_t *head = NULL;
    rbt_addrinfo_t *tail = NULL;

    /* NULL node: wildcard (AI_PASSIVE) or loopback. */
    if (!node) {
        bool passive = (flags & RBT_AI_PASSIVE) != 0;
        if (family == RBT_AF_UNSPEC || family == RBT_AF_INET) {
            uint8_t ip4[4] = { 127, 0, 0, 1 };
            if (passive) memset(ip4, 0, sizeof(ip4));
            rc = ai_emit_addr(&head, &tail, RBT_AF_INET, ip4, 0,
                              port_host, socktype, protocol);
            if (rc != RBT_EAI_NONE) goto fail;
        }
        if (family == RBT_AF_UNSPEC || family == RBT_AF_INET6) {
            uint8_t ip6[16];
            memset(ip6, 0, sizeof(ip6));
            if (!passive) ip6[15] = 1;
            rc = ai_emit_addr(&head, &tail, RBT_AF_INET6, ip6, 0,
                              port_host, socktype, protocol);
            if (rc != RBT_EAI_NONE) goto fail;
        }
        *out_res = head;
        net_clear_err(net);
        return RBT_EAI_NONE;
    }

    if (node[0] == '\0' || strlen(node) >= RBT_NET_HOST_MAX) {
        return RBT_EAI_NONAME;
    }

    /* Numeric IPv4 literal. */
    uint8_t ip4[4];
    if (parse_ipv4(node, ip4)) {
        if (family == RBT_AF_INET6) return RBT_EAI_NONAME;
        rc = ai_emit_addr(&head, &tail, RBT_AF_INET, ip4, 0,
                          port_host, socktype, protocol);
        if (rc != RBT_EAI_NONE) goto fail;
        if (flags & RBT_AI_CANONNAME) {
            rc = ai_set_canonname(head, node);
            if (rc != RBT_EAI_NONE) goto fail;
        }
        *out_res = head;
        net_clear_err(net);
        return RBT_EAI_NONE;
    }

    /* Numeric IPv6 literal (with optional numeric %scope_id). */
    uint8_t ip6[16];
    uint32_t scope_id = 0;
    if (parse_ipv6_with_scope(node, ip6, true, &scope_id)) {
        if (family == RBT_AF_INET) return RBT_EAI_NONAME;
        rc = ai_emit_addr(&head, &tail, RBT_AF_INET6, ip6, scope_id,
                          port_host, socktype, protocol);
        if (rc != RBT_EAI_NONE) goto fail;
        if (flags & RBT_AI_CANONNAME) {
            rc = ai_set_canonname(head, node);
            if (rc != RBT_EAI_NONE) goto fail;
        }
        *out_res = head;
        net_clear_err(net);
        return RBT_EAI_NONE;
    }

    /* Hostname: reject under AI_NUMERICHOST, otherwise require injected resolve cap. */
    if (flags & RBT_AI_NUMERICHOST) return RBT_EAI_NONAME;
    if (!net->cap_ops) {
        (void)net_set_err(net, EACCES);
        return RBT_EAI_SYSTEM;
    }
    if (!net->cap_ops->resolve) {
        (void)net_set_err(net, ENOSYS);
        return RBT_EAI_SYSTEM;
    }

    rbt_net_dns_result_t results[RBT_NET_MAX_ADDRS];
    memset(results, 0, sizeof(results));
    int count = net->cap_ops->resolve(net->cap_ctx, node, family, socktype, protocol,
                                      results, RBT_NET_MAX_ADDRS);
    if (count < 0) {
        int e = -count;
        (void)net_set_err(net, e);
        if (e == EACCES || e == EPERM || e == ENOSYS) return RBT_EAI_SYSTEM;
        if (e == ENOENT) return RBT_EAI_NONAME;
        if (e == EAGAIN) return RBT_EAI_AGAIN;
        if (e == ENOMEM) return RBT_EAI_MEMORY;
        return RBT_EAI_FAIL;
    }
    if (count == 0) return RBT_EAI_NONAME;
    if ((size_t)count > RBT_NET_MAX_ADDRS) count = (int)RBT_NET_MAX_ADDRS;

    for (int i = 0; i < count; i++) {
        const rbt_net_dns_result_t *r = &results[i];
        if (r->family != RBT_AF_INET && r->family != RBT_AF_INET6) continue;
        if (family != RBT_AF_UNSPEC && r->family != family) continue;
        if (r->family == RBT_AF_INET && r->addrlen < sizeof(rbt_sockaddr_in_t)) continue;
        if (r->family == RBT_AF_INET6 && r->addrlen < sizeof(rbt_sockaddr_in6_t)) continue;

        /* Filter socktype/protocol if provider specified them. */
        int eff_socktype = socktype;
        int eff_proto = protocol;
        if (r->socktype != 0) {
            if (socktype != 0 && r->socktype != socktype) continue;
            eff_socktype = r->socktype;
            eff_proto = r->protocol ? r->protocol :
                        (eff_socktype == RBT_SOCK_STREAM ? RBT_IPPROTO_TCP : RBT_IPPROTO_UDP);
            if (protocol != 0 && eff_proto != protocol) continue;
        }

        if (r->family == RBT_AF_INET) {
            rc = ai_emit_addr(&head, &tail, RBT_AF_INET,
                              r->addr.sin.sin_addr.s_addr, 0,
                              port_host, eff_socktype, eff_proto);
        } else {
            rc = ai_emit_addr(&head, &tail, RBT_AF_INET6,
                              r->addr.sin6.sin6_addr.s6_addr,
                              r->addr.sin6.sin6_scope_id,
                              port_host, eff_socktype, eff_proto);
        }
        if (rc != RBT_EAI_NONE) goto fail;
    }

    if (!head) return RBT_EAI_NONAME;
    if (flags & RBT_AI_CANONNAME) {
        rc = ai_set_canonname(head, node);
        if (rc != RBT_EAI_NONE) goto fail;
    }
    *out_res = head;
    net_clear_err(net);
    return RBT_EAI_NONE;

fail:
    rbt_posix_net_freeaddrinfo(head);
    return rc;
}

void rbt_posix_net_freeaddrinfo(rbt_addrinfo_t *res) {
    while (res) {
        rbt_addrinfo_t *next = res->ai_next;
        free(res->ai_canonname);
        free(res);
        res = next;
    }
}

/* --------------------------------------------------------------------------
 * Zero-syscall rbt_ring + shared bulk-memory socket capability ops
 * -------------------------------------------------------------------------- */

static int64_t ring_net_socket(void *cap_ctx, int domain, int type, int protocol) {
    (void)domain; (void)type; (void)protocol;
    rbt_net_ring_transport_t *t = (rbt_net_ring_transport_t *)cap_ctx;
    if (!t || !t->ops) return -EINVAL;
    int64_t h = t->next_handle++;
    if (h <= 0) {
        t->next_handle = 2;
        h = 1;
    }
    return h;
}

static int64_t ring_net_send(void *cap_ctx, int64_t handle,
                             const void *buf, size_t len, int flags, bool nonblock) {
    (void)handle; (void)flags; (void)nonblock;
    rbt_net_ring_transport_t *t = (rbt_net_ring_transport_t *)cap_ctx;
    if (!t || !t->ops || !t->ops->send) return -ENOSYS;
    if (len == 0U) return 0;
    if (len <= RBT_RING_PIPE_INLINE_MAX) {
        int64_t rc = t->ops->send(t->ops_user, RBT_RING_PIPE_TAG_INLINE, buf, len);
        if (rc >= 0) t->tx_count++;
        return rc;
    }
    if (!t->bulk_base || len > t->bulk_bytes) return -EMSGSIZE;
    size_t aligned = (len + 63U) & ~(size_t)63U;
    if (aligned > t->bulk_bytes) aligned = len;
    if (t->tx_cursor > t->bulk_bytes - aligned) t->tx_cursor = 0U;
    uint32_t off = (uint32_t)t->tx_cursor;
    t->tx_cursor += aligned;
    if (t->tx_cursor >= t->bulk_bytes) t->tx_cursor = 0U;
    memcpy(t->bulk_base + off, buf, len);
    rbt_ring_pipe_bulk_desc_t desc;
    desc.offset = off;
    desc.length = (uint32_t)len;
    desc.seq = t->next_seq++;
    desc.flags = (uint32_t)flags;
    __atomic_thread_fence(__ATOMIC_RELEASE);
    int64_t rc = t->ops->send(t->ops_user, RBT_RING_PIPE_TAG_BULK, &desc, sizeof(desc));
    if (rc < 0) return rc;
    t->tx_count++;
    t->bulk_tx_count++;
    return (int64_t)len;
}

static int64_t ring_net_recv(void *cap_ctx, int64_t handle,
                             void *buf, size_t len, int flags, bool nonblock) {
    (void)handle; (void)flags; (void)nonblock;
    rbt_net_ring_transport_t *t = (rbt_net_ring_transport_t *)cap_ctx;
    if (!t || !t->ops || !t->ops->recv) return -ENOSYS;
    if (len == 0U) return 0;
    uint32_t tag = 0U;
    uint8_t desc_buf[sizeof(rbt_ring_pipe_bulk_desc_t)];
    void *dst = buf;
    size_t cap = len;
    if (t->bulk_base != NULL && len > RBT_RING_PIPE_INLINE_MAX) {
        dst = desc_buf;
        cap = sizeof(desc_buf);
    }
    int64_t rc = t->ops->recv(t->ops_user, &tag, dst, cap);
    if (rc < 0) return rc;
    if (tag == RBT_RING_PIPE_TAG_BULK && t->bulk_base != NULL &&
        (size_t)rc == sizeof(rbt_ring_pipe_bulk_desc_t)) {
        rbt_ring_pipe_bulk_desc_t d;
        memcpy(&d, dst, sizeof(d));
        if ((size_t)d.offset > t->bulk_bytes ||
            (size_t)d.length > t->bulk_bytes - (size_t)d.offset) {
            return -EIO;
        }
        size_t take = (size_t)d.length < len ? (size_t)d.length : len;
        if (take > 0U) memcpy(buf, t->bulk_base + d.offset, take);
        t->rx_count++;
        t->bulk_rx_count++;
        return (int64_t)take;
    }
    if (dst == desc_buf && rc > 0) {
        size_t take = (size_t)rc < len ? (size_t)rc : len;
        memcpy(buf, desc_buf, take);
        t->rx_count++;
        return (int64_t)take;
    }
    t->rx_count++;
    return rc;
}

static int64_t ring_net_sendto(void *cap_ctx, int64_t handle,
                               const void *buf, size_t len, int flags,
                               const rbt_sockaddr_t *dest_addr, rbt_socklen_t addrlen,
                               bool nonblock) {
    (void)dest_addr; (void)addrlen;
    return ring_net_send(cap_ctx, handle, buf, len, flags, nonblock);
}

static int64_t ring_net_recvfrom(void *cap_ctx, int64_t handle,
                                 void *buf, size_t len, int flags,
                                 rbt_sockaddr_storage_t *out_src_addr, rbt_socklen_t *inout_addrlen,
                                 bool nonblock) {
    if (out_src_addr && inout_addrlen) *inout_addrlen = 0;
    return ring_net_recv(cap_ctx, handle, buf, len, flags, nonblock);
}

static int16_t ring_net_poll(void *cap_ctx, int64_t handle, int16_t requested_events) {
    (void)handle;
    rbt_net_ring_transport_t *t = (rbt_net_ring_transport_t *)cap_ctx;
    if (!t || !t->ops || !t->ops->poll) return RBT_POLLERR;
    uint32_t mask = 0U;
    if (requested_events & RBT_POLLIN) mask |= 1U;
    if (requested_events & RBT_POLLOUT) mask |= 2U;
    int64_t pr = t->ops->poll(t->ops_user, mask, 0ULL);
    if (pr < 0) return RBT_POLLERR;
    int16_t rev = 0;
    if ((pr & 1L) && (requested_events & RBT_POLLIN)) rev |= RBT_POLLIN;
    if ((pr & 2L) && (requested_events & RBT_POLLOUT)) rev |= RBT_POLLOUT;
    if (pr & 4L) rev |= RBT_POLLHUP;
    return rev;
}

static int ring_net_close(void *cap_ctx, int64_t handle) {
    (void)cap_ctx; (void)handle;
    return 0;
}

static const rbt_net_cap_ops_t k_ring_net_ops = {
    .socket       = ring_net_socket,
    .send         = ring_net_send,
    .recv         = ring_net_recv,
    .sendto       = ring_net_sendto,
    .recvfrom     = ring_net_recvfrom,
    .poll_revents = ring_net_poll,
    .close        = ring_net_close,
};

int rbt_posix_net_ring_transport_init(rbt_net_ring_transport_t *t,
                                      const rbt_ring_pipe_ops_t *ops,
                                      void *ops_user,
                                      void *bulk_base,
                                      size_t bulk_bytes) {
    if (!t || !ops || !ops->send || !ops->recv) return -EINVAL;
    if (bulk_bytes > 0U && bulk_base == NULL) return -EINVAL;
    memset(t, 0, sizeof(*t));
    t->ops = ops;
    t->ops_user = ops_user;
    t->bulk_base = (uint8_t *)bulk_base;
    t->bulk_bytes = bulk_bytes;
    t->next_seq = 1U;
    t->next_handle = 1;
    return 0;
}

const rbt_net_cap_ops_t *rbt_posix_net_ring_ops(void) {
    return &k_ring_net_ops;
}
