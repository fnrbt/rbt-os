/* Standard POSIX <arpa/inet.h> facade for rbt-os. */
#ifndef RBT_LIBC_POSIX_ARPA_INET_H
#define RBT_LIBC_POSIX_ARPA_INET_H

#include "../../rbt_posix_global.h"
#include <netinet/in.h>

#include <stddef.h>

static inline int inet_pton(int af, const char *src, void *dst) {
    return rbt_posix_net_inet_pton(af, src, dst);
}

static inline const char *inet_ntop(int af, const void *src, char *dst, socklen_t size) {
    if (rbt_posix_net_inet_ntop(af, src, dst, (size_t)size) != 0) {
        return NULL;
    }
    return dst;
}

#endif /* RBT_LIBC_POSIX_ARPA_INET_H */
