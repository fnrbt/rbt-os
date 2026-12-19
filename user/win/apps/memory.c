#include <stddef.h>
#include <stdint.h>

void *memset(void *dst, int byte, size_t length)
{
    unsigned char *p = dst;
    for (size_t i = 0; i < length; ++i) p[i] = (unsigned char)byte;
    return dst;
}

void *memcpy(void *dst, const void *src, size_t length)
{
    unsigned char *p = dst;
    const unsigned char *q = src;
    for (size_t i = 0; i < length; ++i) p[i] = q[i];
    return dst;
}

void *memmove(void *dst, const void *src, size_t length)
{
    if ((uintptr_t)dst - (uintptr_t)src >= length) return memcpy(dst, src, length);
    unsigned char *p = dst;
    const unsigned char *q = src;
    while (length != 0) {
        --length;
        p[length] = q[length];
    }
    return dst;
}

size_t strlen(const char *s)
{
    const char *end = s;
    while (*end) ++end;
    return (size_t)(end - s);
}
