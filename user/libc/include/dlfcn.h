/* Standard POSIX <dlfcn.h> facade routing to bound rbt_dl_ctx_t. */
#ifndef RBT_LIBC_POSIX_DLFCN_H
#define RBT_LIBC_POSIX_DLFCN_H

#include "../rbt_posix_global.h"

#include <stddef.h>
#include <stdint.h>

#ifndef RTLD_LAZY
#define RTLD_LAZY     0x0001
#endif
#ifndef RTLD_NOW
#define RTLD_NOW      0x0002
#endif
#ifndef RTLD_LOCAL
#define RTLD_LOCAL    0x0000
#endif
#ifndef RTLD_NOLOAD
#define RTLD_NOLOAD   0x0004
#endif
#ifndef RTLD_GLOBAL
#define RTLD_GLOBAL   0x0100
#endif
#ifndef RTLD_NODELETE
#define RTLD_NODELETE 0x1000
#endif
#ifndef RTLD_DEFAULT
#define RTLD_DEFAULT  ((void *)0)
#endif
#ifndef RTLD_NEXT
#define RTLD_NEXT     ((void *)(intptr_t)-1)
#endif

static inline void *dlopen(const char *filename, int flags) {
    (void)flags;
    rbt_dl_ctx_t *ctx = rbt_posix_get_dl_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        rbt_posix_dl_set_unbound_error("dlopen: no rbt_dl_ctx_t bound");
        return NULL;
    }
    return (void *)rbt_dl_open(ctx, filename);
}

static inline void *dlsym(void *handle, const char *symbol) {
    rbt_dl_ctx_t *ctx = rbt_posix_get_dl_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        rbt_posix_dl_set_unbound_error("dlsym: no rbt_dl_ctx_t bound");
        return NULL;
    }
    return rbt_dl_sym(ctx, (rbt_dl_handle_t)handle, symbol);
}

static inline int dlclose(void *handle) {
    rbt_dl_ctx_t *ctx = rbt_posix_get_dl_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        rbt_posix_dl_set_unbound_error("dlclose: no rbt_dl_ctx_t bound");
        return -1;
    }
    int rc = rbt_dl_close(ctx, (rbt_dl_handle_t)handle);
    if (rc < 0) {
        errno = -rc;
        return -1;
    }
    return 0;
}

static inline char *dlerror(void) {
    const char *unbound = rbt_posix_dl_take_unbound_error();
    if (unbound != NULL) {
        return (char *)(uintptr_t)unbound;
    }
    rbt_dl_ctx_t *ctx = rbt_posix_get_dl_ctx();
    if (ctx == NULL) {
        return NULL;
    }
    return (char *)(uintptr_t)rbt_dl_error(ctx);
}

#endif /* RBT_LIBC_POSIX_DLFCN_H */
