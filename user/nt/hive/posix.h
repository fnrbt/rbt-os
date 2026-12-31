#ifndef NT_PRIVATE_HIVE_POSIX_H
#define NT_PRIVATE_HIVE_POSIX_H

#include "hive.h"

// Borrows an open regular descriptor; O_RDONLY grants query only. The caller
// owns its lifetime and must not access the backing file through another alias
// while the hive is open.
uint32_t HiveOpenFd(int fd, const uint16_t *label, int create, Hive **out);

// Allocate a shared-memory backing for the hive's read-only Ring-3 view.
// Produces a writable fd + RW mapping for the hive service, and a separate
// kernel-enforced O_RDONLY descriptor (`*out_ro_fd`) that clients can only
// map PROT_READ | MAP_SHARED. Returns 1 on success, 0 on failure.
int HiveCreateRoShm(Hive *hive, int *out_rw_fd, int *out_ro_fd, void **out_rw_view);

// Map a read-only hive view descriptor into the caller's address space (PROT_READ).
int HiveMapRoView(int ro_fd, const void **out_ro_view);
void HiveUnmapRoView(const void *ro_view);

// Detach and release the hive service's RW shared-memory mapping and fd.
void HiveDestroyRoShm(Hive *hive, void *rw_view, int rw_fd);

#endif
