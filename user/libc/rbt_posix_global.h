/* Explicit per-process capability context bindings for the POSIX facade.
 *
 * Design constraints:
 *   - Zero ambient authority: every binding defaults to NULL, and every
 *     standard POSIX header wrapper under user/libc/include/ fails closed
 *     (-1 with errno = EACCES, or ENOSYS for fork(), or dlerror() for dl*)
 *     until the host/crt explicitly binds a capability context.
 *   - Zero heap allocations, pure C11, compiles cleanly both hosted and
 *     freestanding (-ffreestanding -fno-builtin -Wall -Wextra -Werror -pedantic).
 */
#ifndef RBT_POSIX_GLOBAL_H
#define RBT_POSIX_GLOBAL_H

#include "rbt_dl.h"
#include "rbt_posix.h"
#include "rbt_posix_net.h"
#include "rbt_posix_pal_adapter.h"
#include "rbt_posix_sig.h"

#ifdef __cplusplus
extern "C" {
#endif

/* Process filesystem / FD / pipe / poll / epoll context binding. */
void             rbt_posix_set_process_ctx(rbt_posix_ctx_t *ctx);
rbt_posix_ctx_t *rbt_posix_get_process_ctx(void);

/* Socket & DNS capability context binding. */
void                 rbt_posix_set_net_ctx(rbt_posix_net_ctx_t *ctx);
rbt_posix_net_ctx_t *rbt_posix_get_net_ctx(void);

/* Signal capability context binding. */
void                 rbt_posix_set_sig_ctx(rbt_posix_sig_ctx_t *ctx);
rbt_posix_sig_ctx_t *rbt_posix_get_sig_ctx(void);

/* Dynamic loader capability context binding. */
void          rbt_posix_set_dl_ctx(rbt_dl_ctx_t *ctx);
rbt_dl_ctx_t *rbt_posix_get_dl_ctx(void);

/* PAL backend & TLS key table bindings (for pthread.h / getentropy). */
void                     rbt_posix_set_pal_backend(const rbt_pal_backend_t *pal);
const rbt_pal_backend_t *rbt_posix_get_pal_backend(void);

void                   rbt_posix_set_tls_table(rbt_posix_tls_table_t *table);
rbt_posix_tls_table_t *rbt_posix_get_tls_table(void);

/* Unbound dlerror() message slot (used only when no rbt_dl_ctx_t is bound). */
void        rbt_posix_dl_set_unbound_error(const char *msg);
const char *rbt_posix_dl_take_unbound_error(void);

/* ISO C11-clean SIG_ERR sentinel (distinct from SIG_DFL and SIG_IGN). */
void rbt_posix_sig_err_sentinel(int signo);

/* Unbind all contexts (restores default fail-closed state). */
void rbt_posix_global_reset(void);

#ifdef __cplusplus
}
#endif

#endif /* RBT_POSIX_GLOBAL_H */
