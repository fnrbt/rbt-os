#ifndef RBT_COMPAT_STDLIB_H
#define RBT_COMPAT_STDLIB_H
#include <stddef.h>
void *malloc(size_t n);
void *calloc(size_t count, size_t size);
void  free(void *p);
#endif
