/* Standard Linux/POSIX <sys/epoll.h> facade routing to bound rbt_posix_ctx_t. */
#ifndef RBT_LIBC_POSIX_SYS_EPOLL_H
#define RBT_LIBC_POSIX_SYS_EPOLL_H

#include "../../rbt_posix_global.h"

#include <stdint.h>

typedef rbt_epoll_data_t epoll_data_t;

/* Exact layout match with rbt_epoll_event_t (events, data). */
#define epoll_event rbt_epoll_event

#ifndef EPOLL_CLOEXEC
#define EPOLL_CLOEXEC ((int)RBT_EPOLL_CLOEXEC)
#endif

#ifndef EPOLL_CTL_ADD
#define EPOLL_CTL_ADD RBT_EPOLL_CTL_ADD
#endif
#ifndef EPOLL_CTL_DEL
#define EPOLL_CTL_DEL RBT_EPOLL_CTL_DEL
#endif
#ifndef EPOLL_CTL_MOD
#define EPOLL_CTL_MOD RBT_EPOLL_CTL_MOD
#endif

#ifndef EPOLLIN
#define EPOLLIN      RBT_EPOLLIN
#endif
#ifndef EPOLLOUT
#define EPOLLOUT     RBT_EPOLLOUT
#endif
#ifndef EPOLLERR
#define EPOLLERR     RBT_EPOLLERR
#endif
#ifndef EPOLLHUP
#define EPOLLHUP     RBT_EPOLLHUP
#endif
#ifndef EPOLLRDHUP
#define EPOLLRDHUP   RBT_EPOLLRDHUP
#endif
#ifndef EPOLLONESHOT
#define EPOLLONESHOT RBT_EPOLLONESHOT
#endif
#ifndef EPOLLET
#define EPOLLET      RBT_EPOLLET
#endif

static inline int epoll_create(int size) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    if (size <= 0) {
        errno = EINVAL;
        return -1;
    }
    return rbt_posix_epoll_create1(ctx, 0U);
}

static inline int epoll_create1(int flags) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_epoll_create1(ctx, (uint32_t)flags);
}

static inline int epoll_ctl(int epfd, int op, int fd, struct epoll_event *event) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_epoll_ctl(ctx, epfd, op, fd, event);
}

static inline int epoll_wait(int epfd, struct epoll_event *events, int maxevents, int timeout) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_epoll_wait(ctx, epfd, events, maxevents, timeout);
}

#endif /* RBT_LIBC_POSIX_SYS_EPOLL_H */
