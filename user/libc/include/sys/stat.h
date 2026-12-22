/* Standard POSIX <sys/stat.h> facade routing to bound rbt_posix_ctx_t. */
#ifndef RBT_LIBC_POSIX_SYS_STAT_H
#define RBT_LIBC_POSIX_SYS_STAT_H

#include "../../rbt_posix_global.h"

#include <stdint.h>

#ifndef RBT_LIBC_MODE_T_DEFINED
#define RBT_LIBC_MODE_T_DEFINED
typedef uint32_t mode_t;
#endif

#ifndef RBT_LIBC_INO_T_DEFINED
#define RBT_LIBC_INO_T_DEFINED
typedef uint64_t ino_t;
#endif

#ifndef RBT_LIBC_NLINK_T_DEFINED
#define RBT_LIBC_NLINK_T_DEFINED
typedef uint32_t nlink_t;
#endif

#ifndef RBT_LIBC_UID_T_DEFINED
#define RBT_LIBC_UID_T_DEFINED
typedef uint32_t uid_t;
#endif

#ifndef RBT_LIBC_GID_T_DEFINED
#define RBT_LIBC_GID_T_DEFINED
typedef uint32_t gid_t;
#endif

#ifndef RBT_LIBC_OFF_T_DEFINED
#define RBT_LIBC_OFF_T_DEFINED
typedef int64_t off_t;
#endif

#ifndef RBT_LIBC_TIME_T_DEFINED
#define RBT_LIBC_TIME_T_DEFINED
typedef int64_t time_t;
#endif

#ifndef RBT_LIBC_TIMESPEC_DEFINED
#define RBT_LIBC_TIMESPEC_DEFINED
struct timespec {
    time_t  tv_sec;
    int64_t tv_nsec;
};
#endif

struct stat {
    ino_t           st_ino;
    mode_t          st_mode;
    nlink_t         st_nlink;
    uid_t           st_uid;
    gid_t           st_gid;
    off_t           st_size;
    struct timespec st_mtim;
};

#ifndef st_mtime
#define st_mtime st_mtim.tv_sec
#endif

#ifndef S_IFMT
#define S_IFMT   RBT_S_IFMT
#endif
#ifndef S_IFIFO
#define S_IFIFO  RBT_S_IFIFO
#endif
#ifndef S_IFCHR
#define S_IFCHR  RBT_S_IFCHR
#endif
#ifndef S_IFDIR
#define S_IFDIR  RBT_S_IFDIR
#endif
#ifndef S_IFREG
#define S_IFREG  RBT_S_IFREG
#endif
#ifndef S_IFSOCK
#define S_IFSOCK RBT_S_IFSOCK
#endif

#ifndef S_ISFIFO
#define S_ISFIFO(m) (((m) & S_IFMT) == S_IFIFO)
#endif
#ifndef S_ISCHR
#define S_ISCHR(m)  (((m) & S_IFMT) == S_IFCHR)
#endif
#ifndef S_ISDIR
#define S_ISDIR(m)  (((m) & S_IFMT) == S_IFDIR)
#endif
#ifndef S_ISREG
#define S_ISREG(m)  (((m) & S_IFMT) == S_IFREG)
#endif
#ifndef S_ISSOCK
#define S_ISSOCK(m) (((m) & S_IFMT) == S_IFSOCK)
#endif

#ifndef S_IRWXU
#define S_IRWXU 00700U
#define S_IRUSR 00400U
#define S_IWUSR 00200U
#define S_IXUSR 00100U
#define S_IRWXG 00070U
#define S_IRGRP 00040U
#define S_IWGRP 00020U
#define S_IXGRP 00010U
#define S_IRWXO 00007U
#define S_IROTH 00004U
#define S_IWOTH 00002U
#define S_IXOTH 00001U
#endif

static inline void rbt_libc_copy_stat(struct stat *dst, const rbt_stat_t *src) {
    dst->st_ino          = (ino_t)src->st_ino;
    dst->st_mode         = (mode_t)src->st_mode;
    dst->st_nlink        = (nlink_t)src->st_nlink;
    dst->st_uid          = (uid_t)src->st_uid;
    dst->st_gid          = (gid_t)src->st_gid;
    dst->st_size         = (off_t)src->st_size;
    dst->st_mtim.tv_sec  = (time_t)(src->st_mtime_ns / 1000000000ULL);
    dst->st_mtim.tv_nsec = (int64_t)(src->st_mtime_ns % 1000000000ULL);
}

static inline int stat(const char *path, struct stat *buf) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    if (buf == NULL) {
        errno = EINVAL;
        return -1;
    }
    rbt_stat_t st;
    int rc = rbt_posix_stat(ctx, path, &st);
    if (rc != 0) {
        return rc;
    }
    rbt_libc_copy_stat(buf, &st);
    return 0;
}

static inline int fstat(int fd, struct stat *buf) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    if (buf == NULL) {
        errno = EINVAL;
        return -1;
    }
    rbt_stat_t st;
    int rc = rbt_posix_fstat(ctx, fd, &st);
    if (rc != 0) {
        return rc;
    }
    rbt_libc_copy_stat(buf, &st);
    return 0;
}

static inline int mkdir(const char *path, mode_t mode) {
    rbt_posix_ctx_t *ctx = rbt_posix_get_process_ctx();
    if (ctx == NULL) {
        errno = EACCES;
        return -1;
    }
    return rbt_posix_mkdir(ctx, path, (uint32_t)mode);
}

#endif /* RBT_LIBC_POSIX_SYS_STAT_H */
