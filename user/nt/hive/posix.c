#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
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

int HiveCreateRoShm(Hive *hive, int *out_rw_fd, int *out_ro_fd, void **out_rw_view)
{
    if (!hive || !out_rw_fd || !out_ro_fd || !out_rw_view) return 0;
    *out_rw_fd = -1;
    *out_ro_fd = -1;
    *out_rw_view = NULL;

    int rw_fd = memfd_create("rbt-hive-ro", MFD_CLOEXEC);
    if (rw_fd < 0) return 0;
    if (ftruncate(rw_fd, (off_t)HIVE_RO_VIEW_BYTES) != 0) {
        close(rw_fd);
        return 0;
    }
    void *rw_view = mmap(NULL, HIVE_RO_VIEW_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, rw_fd, 0);
    if (rw_view == MAP_FAILED) {
        close(rw_fd);
        return 0;
    }
    if (HiveAttachSharedView(hive, rw_view, HIVE_RO_VIEW_BYTES) != HIVE_SUCCESS) {
        munmap(rw_view, HIVE_RO_VIEW_BYTES);
        close(rw_fd);
        return 0;
    }
    // Open a separate kernel-enforced O_RDONLY descriptor referencing the same
    // memfd inode; clients receiving ro_fd cannot mmap PROT_WRITE | MAP_SHARED.
    char proc_path[64];
    snprintf(proc_path, sizeof(proc_path), "/proc/self/fd/%d", rw_fd);
    int ro_fd = open(proc_path, O_RDONLY | O_CLOEXEC);
    if (ro_fd < 0) {
        HiveDetachSharedView(hive);
        munmap(rw_view, HIVE_RO_VIEW_BYTES);
        close(rw_fd);
        return 0;
    }
    *out_rw_fd = rw_fd;
    *out_ro_fd = ro_fd;
    *out_rw_view = rw_view;
    return 1;
}

int HiveMapRoView(int ro_fd, const void **out_ro_view)
{
    if (ro_fd < 0 || !out_ro_view) return 0;
    void *p = mmap(NULL, HIVE_RO_VIEW_BYTES, PROT_READ, MAP_SHARED, ro_fd, 0);
    if (p == MAP_FAILED) return 0;
    *out_ro_view = p;
    return 1;
}

void HiveUnmapRoView(const void *ro_view)
{
    if (ro_view) munmap((void *)ro_view, HIVE_RO_VIEW_BYTES);
}

void HiveDestroyRoShm(Hive *hive, void *rw_view, int rw_fd)
{
    if (hive) HiveDetachSharedView(hive);
    if (rw_view) munmap(rw_view, HIVE_RO_VIEW_BYTES);
    if (rw_fd >= 0) close(rw_fd);
}
