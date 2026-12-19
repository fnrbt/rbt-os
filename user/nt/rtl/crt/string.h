#pragma once
#include <stddef.h>

#ifndef _WIN32
/* Keep the pinned code distinct from libc, which serves as the host oracle. */
#define memset rtl_memset
#define memmove rtl_memmove
#endif
void *memset(void *, int, size_t);
void *memmove(void *, const void *, size_t);
