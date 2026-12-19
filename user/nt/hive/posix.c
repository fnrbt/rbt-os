#define _POSIX_C_SOURCE 200809L
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/stat.h>
#include <unistd.h>
#include "posix.h"
#include "cmlib.h"

PVOID NTAPI CmpAllocate(SIZE_T size, BOOLEAN paged, ULONG tag)
{
    void *p;
    (void)paged;
    (void)tag;
    return posix_memalign(&p, HBLOCK_SIZE, size ? size : 1) ? NULL : p;
}

VOID NTAPI CmpFree(PVOID p, ULONG quota) { (void)quota; free(p); }

VOID NTAPI KeBugCheckEx(ULONG c, ULONG_PTR a, ULONG_PTR b, ULONG_PTR d, ULONG_PTR e)
{
    fprintf(stderr, "CMLIB bugcheck %x %lx %lx %lx %lx\n", c,
            (unsigned long)a, (unsigned long)b, (unsigned long)d, (unsigned long)e);
    abort();
}

static int read_at(uintptr_t fd, size_t offset, void *buffer, size_t bytes)
{
    unsigned char *p = buffer;
    while (bytes) {
        ssize_t n = pread((int)fd, p, bytes, (off_t)offset);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return 0;
        bytes -= (size_t)n;
        p += n;
        offset += (size_t)n;
    }
    return 1;
}

static int write_at(uintptr_t fd, size_t offset, const void *buffer, size_t bytes)
{
    const unsigned char *p = buffer;
    while (bytes) {
        ssize_t n = pwrite((int)fd, p, bytes, (off_t)offset);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return 0;
        bytes -= (size_t)n;
        p += n;
        offset += (size_t)n;
    }
    return 1;
}

static int flush(uintptr_t fd)
{
    int result;
    do {
        result = fsync((int)fd);
    } while (result < 0 && errno == EINTR);
    return result == 0;
}

uint32_t HiveOpenFd(int fd, const uint16_t *label, int create, Hive **out)
{
    *out = NULL;
    int flags = fcntl(fd, F_GETFL);
    if (flags < 0 || (flags & O_APPEND)) return HIVE_INVALID_PARAMETER;
    int mode = flags & O_ACCMODE;
    if (mode != O_RDONLY && mode != O_RDWR) return HIVE_INVALID_PARAMETER;
    struct stat info;
    if (fstat(fd, &info) < 0 || !S_ISREG(info.st_mode)) return HIVE_INVALID_PARAMETER;
    if (info.st_size > HIVE_IMAGE_BYTES) return HIVE_NOT_REGISTRY_FILE;
    HiveStorage storage = {
        (uintptr_t)fd, (size_t)info.st_size, read_at,
        mode == O_RDWR ? write_at : NULL, mode == O_RDWR ? flush : NULL
    };
    return HiveOpen(&storage, label, create, out);
}
