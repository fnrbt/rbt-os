/* Standard POSIX <netdb.h> facade routing to bound rbt_posix_net_ctx_t. */
#ifndef RBT_LIBC_POSIX_NETDB_H
#define RBT_LIBC_POSIX_NETDB_H

#include "../rbt_posix_global.h"
#include <netinet/in.h>
#include <sys/socket.h>

/* Exact layout match with rbt_addrinfo_t (ai_addr is struct sockaddr *). */
#define addrinfo rbt_addrinfo

#ifndef AI_PASSIVE
#define AI_PASSIVE     RBT_AI_PASSIVE
#endif
#ifndef AI_CANONNAME
#define AI_CANONNAME   RBT_AI_CANONNAME
#endif
#ifndef AI_NUMERICHOST
#define AI_NUMERICHOST RBT_AI_NUMERICHOST
#endif
#ifndef AI_NUMERICSERV
#define AI_NUMERICSERV RBT_AI_NUMERICSERV
#endif

#ifndef EAI_BADFLAGS
#define EAI_BADFLAGS RBT_EAI_BADFLAGS
#endif
#ifndef EAI_NONAME
#define EAI_NONAME   RBT_EAI_NONAME
#endif
#ifndef EAI_AGAIN
#define EAI_AGAIN    RBT_EAI_AGAIN
#endif
#ifndef EAI_FAIL
#define EAI_FAIL     RBT_EAI_FAIL
#endif
#ifndef EAI_FAMILY
#define EAI_FAMILY   RBT_EAI_FAMILY
#endif
#ifndef EAI_SOCKTYPE
#define EAI_SOCKTYPE RBT_EAI_SOCKTYPE
#endif
#ifndef EAI_SERVICE
#define EAI_SERVICE  RBT_EAI_SERVICE
#endif
#ifndef EAI_MEMORY
#define EAI_MEMORY   RBT_EAI_MEMORY
#endif
#ifndef EAI_SYSTEM
#define EAI_SYSTEM   RBT_EAI_SYSTEM
#endif

static inline int getaddrinfo(const char *node, const char *service,
                              const struct addrinfo *hints,
                              struct addrinfo **res) {
    rbt_posix_net_ctx_t *net = rbt_posix_get_net_ctx();
    if (net == NULL) {
        errno = EACCES;
        return EAI_SYSTEM;
    }
    return rbt_posix_net_getaddrinfo(net, node, service, hints, res);
}

static inline void freeaddrinfo(struct addrinfo *res) {
    rbt_posix_net_freeaddrinfo(res);
}

static inline const char *gai_strerror(int errcode) {
    switch (errcode) {
        case 0:            return "Success";
        case EAI_BADFLAGS: return "Bad value for ai_flags";
        case EAI_NONAME:   return "Name or service not known";
        case EAI_AGAIN:    return "Temporary failure in name resolution";
        case EAI_FAIL:     return "Non-recoverable failure in name resolution";
        case EAI_FAMILY:   return "ai_family not supported";
        case EAI_SOCKTYPE: return "ai_socktype not supported";
        case EAI_SERVICE:  return "Servname not supported for ai_socktype";
        case EAI_MEMORY:   return "Memory allocation failure";
        case EAI_SYSTEM:   return "System error";
        default:           return "Unknown error";
    }
}

#endif /* RBT_LIBC_POSIX_NETDB_H */
