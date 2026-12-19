#ifndef NT_PRIVATE_HIVE_POSIX_H
#define NT_PRIVATE_HIVE_POSIX_H

#include "hive.h"

// Borrows an open regular descriptor; O_RDONLY grants query only. The caller
// owns its lifetime and must not access the backing file through another alias
// while the hive is open.
uint32_t HiveOpenFd(int fd, const uint16_t *label, int create, Hive **out);

#endif
