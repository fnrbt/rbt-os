/* Capability-scoped POSIX socket & DNS adapter layered over rbt_posix_ctx_t.
 *
 * Design constraints:
 *   - Pure C11, zero Linux/host socket headers, zero ambient network authority.
 *   - Zero global mutable state: every entry point takes an explicit
 *     rbt_posix_net_ctx_t *.
 *   - Every socket and hostname DNS operation goes strictly through the
 *     explicitly injected rbt_net_cap_ops_t vtable + cap_ctx. NULL/missing
 *     capability operations fail closed (-EACCES / -ENOSYS).
 *   - Integrates cleanly with rbt_posix_ctx_t's FD table (RBT_FD_SOCKET),
 *     supporting read/write, close, dup/dup2, fcntl(O_NONBLOCK), poll, and epoll.
 */
#ifndef RBT_POSIX_NET_H
#define RBT_POSIX_NET_H

#include "rbt_posix.h"

#include <string.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Ensure portable socket errno values exist on minimal headers. */
#ifndef ENOTSOCK
#define ENOTSOCK        88
#endif
#ifndef EDESTADDRREQ
#define EDESTADDRREQ    89
#endif
#ifndef EMSGSIZE
#define EMSGSIZE        90
#endif
#ifndef EPROTOTYPE
#define EPROTOTYPE      91
#endif
#ifndef ENOPROTOOPT
#define ENOPROTOOPT     92
#endif
#ifndef EPROTONOSUPPORT
#define EPROTONOSUPPORT 93
#endif
#ifndef EOPNOTSUPP
#define EOPNOTSUPP      95
#endif
#ifndef EAFNOSUPPORT
#define EAFNOSUPPORT    97
#endif
#ifndef EADDRINUSE
#define EADDRINUSE      98
#endif
#ifndef EADDRNOTAVAIL
#define EADDRNOTAVAIL   99
#endif
#ifndef ENETDOWN
#define ENETDOWN        100
#endif
#ifndef ENETUNREACH
#define ENETUNREACH     101
#endif
#ifndef ECONNABORTED
#define ECONNABORTED    103
#endif
#ifndef ECONNRESET
#define ECONNRESET      104
#endif
#ifndef ENOBUFS
#define ENOBUFS         105
#endif
#ifndef EISCONN
#define EISCONN         106
#endif
#ifndef ENOTCONN
#define ENOTCONN        107
#endif
#ifndef ESHUTDOWN
#define ESHUTDOWN       108
#endif
#ifndef ETIMEDOUT
#define ETIMEDOUT       110
#endif
#ifndef ECONNREFUSED
#define ECONNREFUSED    111
#endif
#ifndef EALREADY
#define EALREADY        114
#endif
#ifndef EINPROGRESS
#define EINPROGRESS     115
#endif
#ifndef EWOULDBLOCK
#define EWOULDBLOCK     EAGAIN
#endif

/* Limits */
#define RBT_NET_MAX_SOCKETS       RBT_POSIX_MAX_FDS
#define RBT_NET_HOST_MAX          256U
#define RBT_NET_MAX_ADDRS         16U

/* Address families */
#define RBT_AF_UNSPEC             0
#define RBT_AF_INET               2
#define RBT_AF_INET6              10

/* Socket types & creation flags */
#define RBT_SOCK_STREAM           1
#define RBT_SOCK_DGRAM            2
#define RBT_SOCK_TYPE_MASK        0x0000000FU
#define RBT_SOCK_NONBLOCK         RBT_O_NONBLOCK
#define RBT_SOCK_CLOEXEC          RBT_O_CLOEXEC

/* Protocols */
#define RBT_IPPROTO_IP            0
#define RBT_IPPROTO_TCP           6
#define RBT_IPPROTO_UDP           17
#define RBT_IPPROTO_IPV6          41

/* Shutdown modes */
#define RBT_SHUT_RD               0
#define RBT_SHUT_WR               1
#define RBT_SHUT_RDWR             2

/* send/recv flags */
#define RBT_MSG_PEEK              0x0002
#define RBT_MSG_DONTWAIT          0x0040
#define RBT_MSG_NOSIGNAL          0x4000
#define RBT_MSG_SUPPORTED_MASK    (RBT_MSG_PEEK | RBT_MSG_DONTWAIT | RBT_MSG_NOSIGNAL)

/* setsockopt / getsockopt levels and options */
#define RBT_SOL_SOCKET            1
#define RBT_SO_REUSEADDR          2
#define RBT_SO_TYPE               3
#define RBT_SO_ERROR              4
#define RBT_SO_SNDBUF             7
#define RBT_SO_RCVBUF             8
#define RBT_SO_KEEPALIVE          9
#define RBT_SO_REUSEPORT          15
#define RBT_SO_RCVTIMEO           20
#define RBT_SO_SNDTIMEO           21
#define RBT_TCP_NODELAY           1
#define RBT_IPV6_V6ONLY           26

/* getaddrinfo flags */
#define RBT_AI_PASSIVE            0x0001
#define RBT_AI_CANONNAME          0x0002
#define RBT_AI_NUMERICHOST        0x0004
#define RBT_AI_NUMERICSERV        0x0400
#define RBT_AI_SUPPORTED_MASK     (RBT_AI_PASSIVE | RBT_AI_CANONNAME | \
                                   RBT_AI_NUMERICHOST | RBT_AI_NUMERICSERV)

/* getaddrinfo error codes */
#define RBT_EAI_NONE              0
#define RBT_EAI_BADFLAGS          (-1)
#define RBT_EAI_NONAME            (-2)
#define RBT_EAI_AGAIN             (-3)
#define RBT_EAI_FAIL              (-4)
#define RBT_EAI_FAMILY            (-6)
#define RBT_EAI_SOCKTYPE          (-7)
#define RBT_EAI_SERVICE           (-8)
#define RBT_EAI_MEMORY            (-10)
#define RBT_EAI_SYSTEM            (-11)

/* --------------------------------------------------------------------------
 * Portable address & addrinfo structures (no host socket headers required)
 * -------------------------------------------------------------------------- */

typedef uint16_t rbt_sa_family_t;
typedef uint16_t rbt_in_port_t;
typedef uint32_t rbt_socklen_t;

typedef struct rbt_in_addr {
    uint8_t s_addr[4]; /* network byte order */
} rbt_in_addr_t;

typedef struct rbt_in6_addr {
    uint8_t s6_addr[16]; /* network byte order */
} rbt_in6_addr_t;

typedef struct rbt_sockaddr {
    rbt_sa_family_t sa_family;
    uint8_t         sa_data[14];
} rbt_sockaddr_t;

typedef struct rbt_sockaddr_in {
    rbt_sa_family_t sin_family; /* RBT_AF_INET */
    rbt_in_port_t   sin_port;   /* network byte order */
    rbt_in_addr_t   sin_addr;   /* network byte order */
    uint8_t         sin_zero[8];
} rbt_sockaddr_in_t;

typedef struct rbt_sockaddr_in6 {
    rbt_sa_family_t sin6_family;   /* RBT_AF_INET6 */
    rbt_in_port_t   sin6_port;     /* network byte order */
    uint32_t        sin6_flowinfo; /* network byte order */
    rbt_in6_addr_t  sin6_addr;     /* network byte order */
    uint32_t        sin6_scope_id;
} rbt_sockaddr_in6_t;

typedef union rbt_sockaddr_storage {
    rbt_sa_family_t    ss_family;
    rbt_sockaddr_t     sa;
    rbt_sockaddr_in_t  sin;
    rbt_sockaddr_in6_t sin6;
    uint64_t           ss_align;
    uint8_t            ss_raw[128];
} rbt_sockaddr_storage_t;

typedef struct rbt_addrinfo {
    int                    ai_flags;
    int                    ai_family;
    int                    ai_socktype;
    int                    ai_protocol;
    rbt_socklen_t          ai_addrlen;
    rbt_sockaddr_storage_t ai_addr_storage;
    rbt_sockaddr_t        *ai_addr; /* points to &ai_addr_storage.sa */
    char                  *ai_canonname;
    struct rbt_addrinfo   *ai_next;
} rbt_addrinfo_t;

/* Endian-independent network byte-order helpers. */
static inline uint16_t rbt_htons(uint16_t v) {
    uint16_t out = 0;
    uint8_t b[2];
    b[0] = (uint8_t)((v >> 8) & 0xFFU);
    b[1] = (uint8_t)(v & 0xFFU);
    memcpy(&out, b, sizeof(out));
    return out;
}

static inline uint16_t rbt_ntohs(uint16_t v) {
    uint8_t b[2];
    memcpy(b, &v, sizeof(b));
    return (uint16_t)(((uint16_t)b[0] << 8) | (uint16_t)b[1]);
}

static inline uint32_t rbt_htonl(uint32_t v) {
    uint32_t out = 0;
    uint8_t b[4];
    b[0] = (uint8_t)((v >> 24) & 0xFFU);
    b[1] = (uint8_t)((v >> 16) & 0xFFU);
    b[2] = (uint8_t)((v >> 8) & 0xFFU);
    b[3] = (uint8_t)(v & 0xFFU);
    memcpy(&out, b, sizeof(out));
    return out;
}

static inline uint32_t rbt_ntohl(uint32_t v) {
    uint8_t b[4];
    memcpy(b, &v, sizeof(b));
    return ((uint32_t)b[0] << 24) |
           ((uint32_t)b[1] << 16) |
           ((uint32_t)b[2] << 8)  |
           (uint32_t)b[3];
}

/* --------------------------------------------------------------------------
 * Injected network & DNS capability vtable
 *
 * Conventions:
 *   - socket/accept return >= 0 provider handle or negative -errno.
 *   - send/recv/sendto/recvfrom return >= 0 byte count or negative -errno.
 *   - resolve returns >= 0 number of entries written or negative -errno.
 *   - poll_revents returns bitmask of RBT_POLL* events.
 *   - Other ops return 0 on success or negative -errno.
 * -------------------------------------------------------------------------- */

typedef struct rbt_net_dns_result {
    int                    family;   /* RBT_AF_INET or RBT_AF_INET6 */
    int                    socktype; /* RBT_SOCK_STREAM or RBT_SOCK_DGRAM (or 0 = any) */
    int                    protocol; /* RBT_IPPROTO_TCP or RBT_IPPROTO_UDP (or 0 = default) */
    rbt_socklen_t          addrlen;
    rbt_sockaddr_storage_t addr;
} rbt_net_dns_result_t;

typedef struct rbt_net_cap_ops {
    int64_t (*socket)(void *cap_ctx, int domain, int type, int protocol);
    int     (*connect)(void *cap_ctx, int64_t handle,
                       const rbt_sockaddr_t *addr, rbt_socklen_t addrlen,
                       bool nonblock);
    int     (*bind)(void *cap_ctx, int64_t handle,
                    const rbt_sockaddr_t *addr, rbt_socklen_t addrlen);
    int     (*listen)(void *cap_ctx, int64_t handle, int backlog);
    int64_t (*accept)(void *cap_ctx, int64_t handle,
                      rbt_sockaddr_storage_t *out_addr, rbt_socklen_t *inout_addrlen,
                      bool nonblock);
    int64_t (*send)(void *cap_ctx, int64_t handle,
                    const void *buf, size_t len, int flags, bool nonblock);
    int64_t (*recv)(void *cap_ctx, int64_t handle,
                    void *buf, size_t len, int flags, bool nonblock);
    int64_t (*sendto)(void *cap_ctx, int64_t handle,
                      const void *buf, size_t len, int flags,
                      const rbt_sockaddr_t *dest_addr, rbt_socklen_t addrlen,
                      bool nonblock);
    int64_t (*recvfrom)(void *cap_ctx, int64_t handle,
                        void *buf, size_t len, int flags,
                        rbt_sockaddr_storage_t *out_src_addr, rbt_socklen_t *inout_addrlen,
                        bool nonblock);
    int     (*shutdown)(void *cap_ctx, int64_t handle, int how);
    int     (*setsockopt)(void *cap_ctx, int64_t handle,
                          int level, int optname,
                          const void *optval, rbt_socklen_t optlen);
    int     (*getsockopt)(void *cap_ctx, int64_t handle,
                          int level, int optname,
                          void *optval, rbt_socklen_t *inout_optlen);
    int     (*getsockname)(void *cap_ctx, int64_t handle,
                           rbt_sockaddr_storage_t *out_addr, rbt_socklen_t *inout_addrlen);
    int     (*getpeername)(void *cap_ctx, int64_t handle,
                           rbt_sockaddr_storage_t *out_addr, rbt_socklen_t *inout_addrlen);
    int16_t (*poll_revents)(void *cap_ctx, int64_t handle, int16_t requested_events);
    int     (*close)(void *cap_ctx, int64_t handle);
    int     (*resolve)(void *cap_ctx, const char *node,
                       int family, int socktype, int protocol,
                       rbt_net_dns_result_t *out_results, size_t max_results);
} rbt_net_cap_ops_t;

/* --------------------------------------------------------------------------
 * Per-context socket adapter state layered over rbt_posix_ctx_t
 * -------------------------------------------------------------------------- */

typedef struct rbt_net_sock_slot {
    bool     in_use;
    uint32_t gen;
    int64_t  cap_handle;
    int      domain;
    int      type;
    int      protocol;
    int      so_error;
} rbt_net_sock_slot_t;

typedef struct rbt_posix_net_ctx {
    rbt_posix_ctx_t         *posix;
    const rbt_net_cap_ops_t *cap_ops;
    void                    *cap_ctx;
    const rbt_socket_ops_t  *prev_socket_ops;
    void                    *prev_socket_user;
    rbt_net_sock_slot_t      slots[RBT_NET_MAX_SOCKETS];
    uint32_t                 next_gen;
    int                      last_errno;
    bool                     initialized;
} rbt_posix_net_ctx_t;

/* Lifecycle & capability management */
int  rbt_posix_net_init(rbt_posix_net_ctx_t *net, rbt_posix_ctx_t *posix,
                        const rbt_net_cap_ops_t *cap_ops, void *cap_ctx);
void rbt_posix_net_destroy(rbt_posix_net_ctx_t *net);
int  rbt_posix_net_set_cap(rbt_posix_net_ctx_t *net,
                           const rbt_net_cap_ops_t *cap_ops, void *cap_ctx);
int  rbt_posix_net_errno(const rbt_posix_net_ctx_t *net);

/* POSIX socket operations (return >= 0 on success or -1 with errno set) */
int     rbt_posix_net_socket(rbt_posix_net_ctx_t *net, int domain, int type, int protocol);
int     rbt_posix_net_connect(rbt_posix_net_ctx_t *net, int fd,
                              const rbt_sockaddr_t *addr, rbt_socklen_t addrlen);
int     rbt_posix_net_bind(rbt_posix_net_ctx_t *net, int fd,
                           const rbt_sockaddr_t *addr, rbt_socklen_t addrlen);
int     rbt_posix_net_listen(rbt_posix_net_ctx_t *net, int fd, int backlog);
int     rbt_posix_net_accept(rbt_posix_net_ctx_t *net, int fd,
                             rbt_sockaddr_t *addr, rbt_socklen_t *addrlen,
                             int flags);
int64_t rbt_posix_net_send(rbt_posix_net_ctx_t *net, int fd,
                           const void *buf, size_t len, int flags);
int64_t rbt_posix_net_recv(rbt_posix_net_ctx_t *net, int fd,
                           void *buf, size_t len, int flags);
int64_t rbt_posix_net_sendto(rbt_posix_net_ctx_t *net, int fd,
                             const void *buf, size_t len, int flags,
                             const rbt_sockaddr_t *dest_addr, rbt_socklen_t addrlen);
int64_t rbt_posix_net_recvfrom(rbt_posix_net_ctx_t *net, int fd,
                               void *buf, size_t len, int flags,
                               rbt_sockaddr_t *src_addr, rbt_socklen_t *addrlen);
int     rbt_posix_net_shutdown(rbt_posix_net_ctx_t *net, int fd, int how);
int     rbt_posix_net_setsockopt(rbt_posix_net_ctx_t *net, int fd,
                                 int level, int optname,
                                 const void *optval, rbt_socklen_t optlen);
int     rbt_posix_net_getsockopt(rbt_posix_net_ctx_t *net, int fd,
                                 int level, int optname,
                                 void *optval, rbt_socklen_t *optlen);
int     rbt_posix_net_getsockname(rbt_posix_net_ctx_t *net, int fd,
                                  rbt_sockaddr_t *addr, rbt_socklen_t *addrlen);
int     rbt_posix_net_getpeername(rbt_posix_net_ctx_t *net, int fd,
                                  rbt_sockaddr_t *addr, rbt_socklen_t *addrlen);
int     rbt_posix_net_close(rbt_posix_net_ctx_t *net, int fd);

/* Address conversion helpers (pure C11, no DNS/ambient authority) */
int rbt_posix_net_inet_pton(int af, const char *src, void *dst);
int rbt_posix_net_inet_ntop(int af, const void *src, char *dst, size_t size);

/* DNS / address resolution (returns RBT_EAI_NONE == 0 or negative RBT_EAI_*) */
int  rbt_posix_net_getaddrinfo(rbt_posix_net_ctx_t *net,
                               const char *node, const char *service,
                               const rbt_addrinfo_t *hints,
                               rbt_addrinfo_t **out_res);
void rbt_posix_net_freeaddrinfo(rbt_addrinfo_t *res);

/* Zero-syscall Ring-3 <-> Ring-3 rbt_ring + shared bulk-memory socket transport.
 * Routes POSIX send/recv/sendto/recvfrom/poll directly over rbt_ring_pipe_ops_t
 * + pinned shared bulk pages with ZERO per-call syscalls when uncontended.
 */
typedef struct rbt_net_ring_transport {
    const rbt_ring_pipe_ops_t *ops;
    void                      *ops_user;
    uint8_t                   *bulk_base;
    size_t                     bulk_bytes;
    size_t                     tx_cursor;
    uint32_t                   next_seq;
    int64_t                    next_handle;
    uint64_t                   tx_count;
    uint64_t                   rx_count;
    uint64_t                   bulk_tx_count;
    uint64_t                   bulk_rx_count;
} rbt_net_ring_transport_t;

int rbt_posix_net_ring_transport_init(rbt_net_ring_transport_t *t,
                                      const rbt_ring_pipe_ops_t *ops,
                                      void *ops_user,
                                      void *bulk_base,
                                      size_t bulk_bytes);
const rbt_net_cap_ops_t *rbt_posix_net_ring_ops(void);

#ifdef __cplusplus
}
#endif

#endif /* RBT_POSIX_NET_H */
