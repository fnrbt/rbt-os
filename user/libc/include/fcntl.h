/* Standard POSIX <fcntl.h> facade routing to bound rbt_posix_ctx_t. */
#ifndef RBT_LIBC_POSIX_FCNTL_H
#define RBT_LIBC_POSIX_FCNTL_H

#include "../rbt_posix_global.h"

#include <stdarg.h>
#include <stdint.h>

#ifndef RBT_LIBC_MODE_T_DEFINED
#define RBT_LIBC_MODE_T_DEFINED
typedef uint32_t mode_t;
#endif

#ifndef AT_FDCWD
#define AT_FDCWD RBT_AT_FDCWD
#endif

#ifndef O_RDONLY
#define O_RDONLY    ((int)RBT_O_RDONLY)
#endif
#ifndef O_WRONLY
#define O_WRONLY    ((int)RBT_O_WRONLY)
#endif
#ifndef O_RDWR
#define O_RDWR      ((int)RBT_O_RDWR)
#endif
#ifndef O_ACCMODE
#define O_ACCMODE   ((int)RBT_O_ACCMODE)
#endif
#ifndef O_CREAT
#define O_CREAT     ((int)RBT_O_CREAT)
#endif
#ifndef O_EXCL
#define O_EXCL      ((int)RBT_O_EXCL)
#endif
#ifndef O_TRUNC
#define O_TRUNC     ((int)RBT_O_TRUNC)
#endif
#ifndef O_APPEND
#define O_APPEND    ((int)RBT_O_APPEND)
#endif
#ifndef O_NONBLOCK
#define O_NONBLOCK  ((int)RBT_O_NONBLOCK)
#endif
#ifndef O_DIRECTORY
#define O_DIRECTORY ((int)RBT_O_DIRECTORY)
#endif
#ifndef O_CLOEXEC
#define O_CLOEXEC   ((int)RBT_O_CLOEXEC)
#endif

#ifndef F_DUPFD
#define F_DUPFD         RBT_F_DUPFD
#endif
#ifndef F_GETFD
#define F_GETFD         RBT_F_GETFD
#endif
#ifndef F_SETFD
#define F_SETFD         RBT_F_SETFD
#endif
#ifndef F_GETFL
#define F_GETFL         RBT_F_GETFL
#endif
#ifndef F_SETFL
#define F_SETFL         RBT_F_SETFL
#endif
#ifndef F_DUPFD_CLOEXEC
#define F_DUPFD_CLOEXEC RBT_F_DUPFD_CLOEXEC
#endif
#ifndef FD_CLOEXEC
#define FD_CLOEXEC      ((int)RBT_FD_CLOEXEC)
#endif

static inline int open(const char *path, int oflag, ...) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    mode_t mode = 0U;
    if ((oflag & O_CREAT) != 0) {
        va_list ap;
        va_start(ap, oflag);
        mode = (mode_t)va_arg(ap, unsigned int);
        va_end(ap);
    }
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_open(ctx, path, (uint32_t)oflag, (uint32_t)mode);
}

static inline int openat(int dirfd, const char *path, int oflag, ...) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    mode_t mode = 0U;
    if ((oflag & O_CREAT) != 0) {
        va_list ap;
        va_start(ap, oflag);
        mode = (mode_t)va_arg(ap, unsigned int);
        va_end(ap);
    }
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_openat(ctx, dirfd, path, (uint32_t)oflag, (uint32_t)mode);
}

static inline int creat(const char *path, mode_t mode) {
    return open(path, O_WRONLY | O_CREAT | O_TRUNC, mode);
}

static inline int fcntl(int fd, int cmd, ...) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    uint64_t arg = 0U;
    if (cmd == F_DUPFD || cmd == F_DUPFD_CLOEXEC || cmd == F_SETFD || cmd == F_SETFL) {
        va_list ap;
        va_start(ap, cmd);
        arg = (uint64_t)(unsigned long)va_arg(ap, int);
        va_end(ap);
    }
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_fcntl(ctx, fd, cmd, arg);
}

#endif /* RBT_LIBC_POSIX_FCNTL_H */
