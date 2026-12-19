#ifndef APP_PRIVATE_HIVE_H
#define APP_PRIVATE_HIVE_H

#include "../../nt/hive/hive.h"

enum { AppHivePageBytes = 4096, AppHiveBytes = 8 * AppHivePageBytes };

// Bind a private, contiguous grant or drop the previous binding. Fresh grants
// start with the rights DWORD and are otherwise zero; only the first three
// pages need to be retained to reopen a hive. A grantee owns all eight pages.
int AppHiveBind(void *base, unsigned bytes, int writable);
uint32_t AppHiveOpen(const uint16_t *label, int create, int *created, Hive **out);

#endif
