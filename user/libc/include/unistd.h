/* Standard POSIX <unistd.h> facade routing to bound rbt_posix_ctx_t. */
#ifndef RBT_LIBC_POSIX_UNISTD_H
#define RBT_LIBC_POSIX_UNISTD_H

#include "../rbt_posix_global.h"

#include <stddef.h>
#include <stdint.h>

#ifndef RBT_LIBC_SSIZE_T_DEFINED
#define RBT_LIBC_SSIZE_T_DEFINED
typedef int64_t ssize_t;
#endif

#ifndef RBT_LIBC_OFF_T_DEFINED
#define RBT_LIBC_OFF_T_DEFINED
typedef int64_t off_t;
#endif

#ifndef RBT_LIBC_PID_T_DEFINED
#define RBT_LIBC_PID_T_DEFINED
typedef int32_t pid_t;
#endif

#ifndef RBT_LIBC_UID_T_DEFINED
#define RBT_LIBC_UID_T_DEFINED
typedef uint32_t uid_t;
#endif

#ifndef RBT_LIBC_GID_T_DEFINED
#define RBT_LIBC_GID_T_DEFINED
typedef uint32_t gid_t;
#endif

#ifndef STDIN_FILENO
#define STDIN_FILENO  0
#endif
#ifndef STDOUT_FILENO
#define STDOUT_FILENO 1
#endif
#ifndef STDERR_FILENO
#define STDERR_FILENO 2
#endif

#ifndef SEEK_SET
#define SEEK_SET RBT_SEEK_SET
#endif
#ifndef SEEK_CUR
#define SEEK_CUR RBT_SEEK_CUR
#endif
#ifndef SEEK_END
#define SEEK_END RBT_SEEK_END
#endif

#ifndef F_OK
#define F_OK 0
#endif
#ifndef X_OK
#define X_OK 1
#endif
#ifndef W_OK
#define W_OK 2
#endif
#ifndef R_OK
#define R_OK 4
#endif

static inline ssize_t read(int fd, void *buf, size_t count) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return (ssize_t)rbt_posix_read(ctx, fd, buf, count);
}

static inline ssize_t write(int fd, const void *buf, size_t count) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return (ssize_t)rbt_posix_write(ctx, fd, buf, count);
}

static inline ssize_t pread(int fd, void *buf, size_t count, off_t offset) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return (ssize_t)rbt_posix_pread(ctx, fd, buf, count, (int64_t)offset);
}

static inline ssize_t pwrite(int fd, const void *buf, size_t count, off_t offset) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return (ssize_t)rbt_posix_pwrite(ctx, fd, buf, count, (int64_t)offset);
}

static inline off_t lseek(int fd, off_t offset, int whence) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return (off_t)-1;
    }
    return (off_t)rbt_posix_lseek(ctx, fd, (int64_t)offset, whence);
}

static inline int close(int fd) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_close(ctx, fd);
}

static inline int dup(int oldfd) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_dup(ctx, oldfd);
}

static inline int dup2(int oldfd, int newfd) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_dup2(ctx, oldfd, newfd);
}

static inline int pipe(int pipefd[2]) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_pipe(ctx, pipefd);
}

static inline int pipe2(int pipefd[2], int flags) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_pipe2(ctx, pipefd, (uint32_t)flags);
}

static inline int unlink(const char *pathname) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_unlink(ctx, pathname);
}

static inline int rmdir(const char *pathname) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_rmdir(ctx, pathname);
}

static inline int ftruncate(int fd, off_t length) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_ftruncate(ctx, fd, (int64_t)length);
}

static inline int chdir(const char *path) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_chdir(ctx, path);
}

static inline char *getcwd(char *buf, size_t size) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return NULL;
    }
    return (char *)(uintptr_t)rbt_posix_getcwd(ctx, buf, size);
}

/* fork() is intentionally unsupported (no CoW address-space cloning). */
static inline pid_t fork(void) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx != NULL) {
        return (pid_t)rbt_posix_fork(ctx);
    }
    errno = ENOSYS;
    return -1;
}

static inline int getentropy(void *buf, size_t len) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_pal_adapter_getentropy(pal, buf, len);
}

#endif /* RBT_LIBC_POSIX_UNISTD_H */
