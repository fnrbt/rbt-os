/* Standard POSIX <poll.h> facade routing to bound rbt_posix_ctx_t. */
#ifndef RBT_LIBC_POSIX_POLL_H
#define RBT_LIBC_POSIX_POLL_H

#include "../rbt_posix_global.h"

#include <stddef.h>
#include <stdint.h>

#ifndef RBT_LIBC_NFDS_T_DEFINED
#define RBT_LIBC_NFDS_T_DEFINED
typedef size_t nfds_t;
#endif

/* Exact layout match with rbt_pollfd_t (fd, events, revents). */
#define pollfd rbt_pollfd

#ifndef POLLIN
#define POLLIN    RBT_POLLIN
#endif
#ifndef POLLPRI
#define POLLPRI   RBT_POLLPRI
#endif
#ifndef POLLOUT
#define POLLOUT   RBT_POLLOUT
#endif
#ifndef POLLERR
#define POLLERR   RBT_POLLERR
#endif
#ifndef POLLHUP
#define POLLHUP   RBT_POLLHUP
#endif
#ifndef POLLNVAL
#define POLLNVAL  RBT_POLLNVAL
#endif
#ifndef POLLRDHUP
#define POLLRDHUP RBT_POLLRDHUP
#endif

static inline int poll(struct pollfd *fds, nfds_t nfds, int timeout) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_poll(ctx, fds, (size_t)nfds, timeout);
}

#endif /* RBT_LIBC_POSIX_POLL_H */
