/* Standard POSIX <netinet/in.h> facade for rbt-os. */
#ifndef RBT_LIBC_POSIX_NETINET_IN_H
#define RBT_LIBC_POSIX_NETINET_IN_H

#include "../../rbt_posix_global.h"
#include <sys/socket.h>

#include <stdint.h>

typedef rbt_in_port_t in_port_t;
typedef uint32_t      in_addr_t;

struct in_addr {
    in_addr_t s_addr;
};

struct in6_addr {
    uint8_t s6_addr[16];
};

struct sockaddr_in {
    sa_family_t    sin_family;
    in_port_t      sin_port;
    struct in_addr sin_addr;
    uint8_t        sin_zero[8];
};

struct sockaddr_in6 {
    sa_family_t     sin6_family;
    in_port_t       sin6_port;
    uint32_t        sin6_flowinfo;
    struct in6_addr sin6_addr;
    uint32_t        sin6_scope_id;
};

#ifndef IPPROTO_IP
#define IPPROTO_IP   RBT_IPPROTO_IP
#endif
#ifndef IPPROTO_TCP
#define IPPROTO_TCP  RBT_IPPROTO_TCP
#endif
#ifndef IPPROTO_UDP
#define IPPROTO_UDP  RBT_IPPROTO_UDP
#endif
#ifndef IPPROTO_IPV6
#define IPPROTO_IPV6 RBT_IPPROTO_IPV6
#endif

#ifndef TCP_NODELAY
#define TCP_NODELAY RBT_TCP_NODELAY
#endif
#ifndef IPV6_V6ONLY
#define IPV6_V6ONLY RBT_IPV6_V6ONLY
#endif

#ifndef INADDR_ANY
#define INADDR_ANY       ((in_addr_t)0x00000000U)
#endif
#ifndef INADDR_LOOPBACK
#define INADDR_LOOPBACK  ((in_addr_t)0x7f000001U)
#endif
#ifndef INADDR_BROADCAST
#define INADDR_BROADCAST ((in_addr_t)0xffffffffU)
#endif
#ifndef INADDR_NONE
#define INADDR_NONE      ((in_addr_t)0xffffffffU)
#endif

#ifndef INET_ADDRSTRLEN
#define INET_ADDRSTRLEN  16
#endif
#ifndef INET6_ADDRSTRLEN
#define INET6_ADDRSTRLEN 46
#endif

static inline uint16_t htons(uint16_t hostshort) {
    return rbt_htons(hostshort);
}

static inline uint16_t ntohs(uint16_t netshort) {
    return rbt_ntohs(netshort);
}

static inline uint32_t htonl(uint32_t hostlong) {
    return rbt_htonl(hostlong);
}

static inline uint32_t ntohl(uint32_t netlong) {
    return rbt_ntohl(netlong);
}

#endif /* RBT_LIBC_POSIX_NETINET_IN_H */
