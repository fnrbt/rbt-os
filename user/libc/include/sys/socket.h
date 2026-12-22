/* Standard POSIX <sys/socket.h> facade routing to bound rbt_posix_net_ctx_t. */
#ifndef RBT_LIBC_POSIX_SYS_SOCKET_H
#define RBT_LIBC_POSIX_SYS_SOCKET_H

#include "../../rbt_posix_global.h"

#include <stddef.h>
#include <stdint.h>

#ifndef RBT_LIBC_SSIZE_T_DEFINED
#define RBT_LIBC_SSIZE_T_DEFINED
typedef int64_t ssize_t;
#endif

typedef rbt_sa_family_t sa_family_t;
typedef rbt_socklen_t   socklen_t;

/* Exact layout match with rbt_sockaddr_t (sa_family, sa_data[14]). */
#define sockaddr rbt_sockaddr

struct sockaddr_storage {
    sa_family_t ss_family;
    uint8_t     __ss_padding[128U - sizeof(sa_family_t) - sizeof(uint64_t)];
    uint64_t    __ss_align;
};

#ifndef AF_UNSPEC
#define AF_UNSPEC RBT_AF_UNSPEC
#endif
#ifndef AF_INET
#define AF_INET   RBT_AF_INET
#endif
#ifndef AF_INET6
#define AF_INET6  RBT_AF_INET6
#endif

#ifndef PF_UNSPEC
#define PF_UNSPEC AF_UNSPEC
#endif
#ifndef PF_INET
#define PF_INET   AF_INET
#endif
#ifndef PF_INET6
#define PF_INET6  AF_INET6
#endif

#ifndef SOCK_STREAM
#define SOCK_STREAM   RBT_SOCK_STREAM
#endif
#ifndef SOCK_DGRAM
#define SOCK_DGRAM    RBT_SOCK_DGRAM
#endif
#ifndef SOCK_NONBLOCK
#define SOCK_NONBLOCK ((int)RBT_SOCK_NONBLOCK)
#endif
#ifndef SOCK_CLOEXEC
#define SOCK_CLOEXEC  ((int)RBT_SOCK_CLOEXEC)
#endif

#ifndef SHUT_RD
#define SHUT_RD   RBT_SHUT_RD
#endif
#ifndef SHUT_WR
#define SHUT_WR   RBT_SHUT_WR
#endif
#ifndef SHUT_RDWR
#define SHUT_RDWR RBT_SHUT_RDWR
#endif

#ifndef MSG_PEEK
#define MSG_PEEK     RBT_MSG_PEEK
#endif
#ifndef MSG_DONTWAIT
#define MSG_DONTWAIT RBT_MSG_DONTWAIT
#endif
#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL RBT_MSG_NOSIGNAL
#endif

#ifndef SOL_SOCKET
#define SOL_SOCKET   RBT_SOL_SOCKET
#endif
#ifndef SO_REUSEADDR
#define SO_REUSEADDR RBT_SO_REUSEADDR
#endif
#ifndef SO_TYPE
#define SO_TYPE      RBT_SO_TYPE
#endif
#ifndef SO_ERROR
#define SO_ERROR     RBT_SO_ERROR
#endif
#ifndef SO_SNDBUF
#define SO_SNDBUF    RBT_SO_SNDBUF
#endif
#ifndef SO_RCVBUF
#define SO_RCVBUF    RBT_SO_RCVBUF
#endif
#ifndef SO_KEEPALIVE
#define SO_KEEPALIVE RBT_SO_KEEPALIVE
#endif
#ifndef SO_REUSEPORT
#define SO_REUSEPORT RBT_SO_REUSEPORT
#endif
#ifndef SO_RCVTIMEO
#define SO_RCVTIMEO  RBT_SO_RCVTIMEO
#endif
#ifndef SO_SNDTIMEO
#define SO_SNDTIMEO  RBT_SO_SNDTIMEO
#endif

static inline int socket(int domain, int type, int protocol) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_socket(net, domain, type, protocol);
}

static inline int connect(int sockfd, const struct sockaddr *addr, socklen_t addrlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_connect(net, sockfd, addr, addrlen);
}

static inline int bind(int sockfd, const struct sockaddr *addr, socklen_t addrlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_bind(net, sockfd, addr, addrlen);
}

static inline int listen(int sockfd, int backlog) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_listen(net, sockfd, backlog);
}

static inline int accept(int sockfd, struct sockaddr *addr, socklen_t *addrlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_accept(net, sockfd, addr, addrlen, 0);
}

static inline int accept4(int sockfd, struct sockaddr *addr, socklen_t *addrlen, int flags) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_accept(net, sockfd, addr, addrlen, flags);
}

static inline ssize_t send(int sockfd, const void *buf, size_t len, int flags) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return (ssize_t)rbt_posix_net_send(net, sockfd, buf, len, flags);
}

static inline ssize_t recv(int sockfd, void *buf, size_t len, int flags) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return (ssize_t)rbt_posix_net_recv(net, sockfd, buf, len, flags);
}

static inline ssize_t sendto(int sockfd, const void *buf, size_t len, int flags,
                             const struct sockaddr *dest_addr, socklen_t addrlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return (ssize_t)rbt_posix_net_sendto(net, sockfd, buf, len, flags, dest_addr, addrlen);
}

static inline ssize_t recvfrom(int sockfd, void *buf, size_t len, int flags,
                               struct sockaddr *src_addr, socklen_t *addrlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return (ssize_t)rbt_posix_net_recvfrom(net, sockfd, buf, len, flags, src_addr, addrlen);
}

static inline int shutdown(int sockfd, int how) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_shutdown(net, sockfd, how);
}

static inline int setsockopt(int sockfd, int level, int optname,
                             const void *optval, socklen_t optlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_setsockopt(net, sockfd, level, optname, optval, optlen);
}

static inline int getsockopt(int sockfd, int level, int optname,
                             void *optval, socklen_t *optlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_getsockopt(net, sockfd, level, optname, optval, optlen);
}

static inline int getsockname(int sockfd, struct sockaddr *addr, socklen_t *addrlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_getsockname(net, sockfd, addr, addrlen);
}

static inline int getpeername(int sockfd, struct sockaddr *addr, socklen_t *addrlen) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_net_getpeername(net, sockfd, addr, addrlen);
}

#endif /* RBT_LIBC_POSIX_SYS_SOCKET_H */
