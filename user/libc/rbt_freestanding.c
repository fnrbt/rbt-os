/* Minimal freestanding C11 runtime helpers for rbt-os ring-3 POSIX guests.
 *
 * Provides only the symbols referenced by user/libc/ when compiled with
 * -ffreestanding -fno-builtin -D_FORTIFY_SOURCE=0 (zero hosted libc):
 *   - __errno_location() backed by rbt_pal_errno() (%fs:8 TLS slot)
 *   - mem* / str* byte routines
 *   - Bounded coalescing freelist allocator in BSS (default 1 MiB)
 */
#include "../dotnet-pal/rbt_pal.h"

#include <stddef.h>
#include <stdint.h>

#ifndef RBT_FREESTANDING_HEAP_SIZE
#define RBT_FREESTANDING_HEAP_SIZE (1024U * 1024U)
#endif

/* --------------------------------------------------------------------------
 * Thread-local errno hook (glibc / musl <errno.h> ABI spelling)
 * -------------------------------------------------------------------------- */

int *__errno_location(void);

int *__errno_location(void) {
    return rbt_pal_errno();
}

/* --------------------------------------------------------------------------
 * Minimal memory and string routines (strict ISO C11, no builtins)
 * -------------------------------------------------------------------------- */

void *memcpy(void *dst, const void *src, size_t n);
void *memmove(void *dst, const void *src, size_t n);
void *memset(void *dst, int c, size_t n);
int memcmp(const void *a, const void *b, size_t n);
size_t strlen(const char *s);
int strcmp(const char *a, const char *b);
int strncmp(const char *a, const char *b, size_t n);
char *strchr(const char *s, int c);
char *strrchr(const char *s, int c);

void *memcpy(void *dst, const void *src, size_t n) {
    unsigned char *d = (unsigned char *)dst;
    const unsigned char *s = (const unsigned char *)src;
    for (size_t i = 0U; i < n; i++) {
        d[i] = s[i];
    }
    return dst;
}

void *memmove(void *dst, const void *src, size_t n) {
    unsigned char *d = (unsigned char *)dst;
    const unsigned char *s = (const unsigned char *)src;
    if (d == s || n == 0U) {
        return dst;
    }
    if ((uintptr_t)d < (uintptr_t)s || (uintptr_t)d >= (uintptr_t)s + n) {
        for (size_t i = 0U; i < n; i++) {
            d[i] = s[i];
        }
    } else {
        for (size_t i = n; i > 0U; i--) {
            d[i - 1U] = s[i - 1U];
        }
    }
    return dst;
}

void *memset(void *dst, int c, size_t n) {
    unsigned char *d = (unsigned char *)dst;
    unsigned char v = (unsigned char)c;
    for (size_t i = 0U; i < n; i++) {
        d[i] = v;
    }
    return dst;
}

int memcmp(const void *a, const void *b, size_t n) {
    const unsigned char *pa = (const unsigned char *)a;
    const unsigned char *pb = (const unsigned char *)b;
    for (size_t i = 0U; i < n; i++) {
        if (pa[i] != pb[i]) {
            return (int)pa[i] - (int)pb[i];
        }
    }
    return 0;
}

size_t strlen(const char *s) {
    size_t n = 0U;
    while (s[n] != '\0') {
        n++;
    }
    return n;
}

int strcmp(const char *a, const char *b) {
    size_t i = 0U;
    while (a[i] != '\0' && a[i] == b[i]) {
        i++;
    }
    return (int)(unsigned char)a[i] - (int)(unsigned char)b[i];
}

int strncmp(const char *a, const char *b, size_t n) {
    for (size_t i = 0U; i < n; i++) {
        if (a[i] != b[i]) {
            return (int)(unsigned char)a[i] - (int)(unsigned char)b[i];
        }
        if (a[i] == '\0') {
            return 0;
        }
    }
    return 0;
}

char *strchr(const char *s, int c) {
    unsigned char target = (unsigned char)c;
    for (;;) {
        if ((unsigned char)*s == target) {
            return (char *)s;
        }
        if (*s == '\0') {
            return NULL;
        }
        s++;
    }
}

char *strrchr(const char *s, int c) {
    unsigned char target = (unsigned char)c;
    const char *last = NULL;
    for (;;) {
        if ((unsigned char)*s == target) {
            last = s;
        }
        if (*s == '\0') {
            return (char *)last;
        }
        s++;
    }
}

/* --------------------------------------------------------------------------
 * Bounded address-ordered coalescing freelist allocator backed by .bss
 * -------------------------------------------------------------------------- */

typedef struct rbt_heap_block {
    size_t size;
    struct rbt_heap_block *next;
} rbt_heap_block_t;

#define RBT_HEAP_ALIGN sizeof(rbt_heap_block_t)

_Static_assert(RBT_HEAP_ALIGN == 16U, "expected 16-byte heap block header");
_Static_assert(RBT_FREESTANDING_HEAP_SIZE >= 4096U, "heap arena too small");

_Alignas(4096) static unsigned char g_rbt_heap[RBT_FREESTANDING_HEAP_SIZE];
static rbt_heap_block_t *g_rbt_freelist;
static int g_rbt_heap_init;

void *malloc(size_t n);
void *calloc(size_t n, size_t size);
void *realloc(void *p, size_t n);
void free(void *p);

static void heap_release(rbt_heap_block_t *b) {
    rbt_heap_block_t **at = &g_rbt_freelist;
    rbt_heap_block_t *prev = NULL;
    while (*at != NULL && (uintptr_t)*at < (uintptr_t)b) {
        prev = *at;
        at = &prev->next;
    }
    b->next = *at;
    if (b->next != NULL &&
        (unsigned char *)b + b->size == (unsigned char *)b->next) {
        b->size += b->next->size;
        b->next = b->next->next;
    }
    if (prev != NULL &&
        (unsigned char *)prev + prev->size == (unsigned char *)b) {
        prev->size += b->size;
        prev->next = b->next;
    } else {
        *at = b;
    }
}

static size_t heap_rounded(size_t n) {
    if (n > sizeof(g_rbt_heap) - RBT_HEAP_ALIGN) {
        return 0U;
    }
    if (n == 0U) {
        n = 1U;
    }
    size_t aligned = (n + RBT_HEAP_ALIGN - 1U) & ~(RBT_HEAP_ALIGN - 1U);
    if (aligned > sizeof(g_rbt_heap) - RBT_HEAP_ALIGN) {
        return 0U;
    }
    return RBT_HEAP_ALIGN + aligned;
}

static void heap_split(rbt_heap_block_t *b, size_t need) {
    if (b->size - need >= 2U * RBT_HEAP_ALIGN) {
        rbt_heap_block_t *tail = (rbt_heap_block_t *)((unsigned char *)b + need);
        tail->size = b->size - need;
        b->size = need;
        heap_release(tail);
    }
}

void *malloc(size_t n) {
    size_t need = heap_rounded(n);
    if (need == 0U) {
        *rbt_pal_errno() = RBT_ENOMEM;
        return NULL;
    }
    if (!g_rbt_heap_init) {
        g_rbt_freelist = (rbt_heap_block_t *)g_rbt_heap;
        g_rbt_freelist->size = sizeof(g_rbt_heap);
        g_rbt_freelist->next = NULL;
        g_rbt_heap_init = 1;
    }
    for (rbt_heap_block_t **at = &g_rbt_freelist; *at != NULL; at = &(*at)->next) {
        rbt_heap_block_t *b = *at;
        if (b->size < need) {
            continue;
        }
        *at = b->next;
        heap_split(b, need);
        return (void *)(b + 1);
    }
    *rbt_pal_errno() = RBT_ENOMEM;
    return NULL;
}

void free(void *p) {
    if (p == NULL) {
        return;
    }
    heap_release((rbt_heap_block_t *)p - 1);
}

void *calloc(size_t n, size_t size) {
    if (n != 0U && size > SIZE_MAX / n) {
        *rbt_pal_errno() = RBT_ENOMEM;
        return NULL;
    }
    size_t bytes = n * size;
    void *p = malloc(bytes);
    if (p != NULL) {
        (void)memset(p, 0, bytes);
    }
    return p;
}

void *realloc(void *p, size_t n) {
    if (p == NULL) {
        return malloc(n);
    }
    if (n == 0U) {
        free(p);
        return NULL;
    }
    rbt_heap_block_t *b = (rbt_heap_block_t *)p - 1;
    size_t need = heap_rounded(n);
    if (need == 0U) {
        *rbt_pal_errno() = RBT_ENOMEM;
        return NULL;
    }
    if (need > b->size) {
        rbt_heap_block_t *next = (rbt_heap_block_t *)((unsigned char *)b + b->size);
        rbt_heap_block_t **at = &g_rbt_freelist;
        while (*at != NULL && (uintptr_t)*at < (uintptr_t)next) {
            at = &(*at)->next;
        }
        if (*at == next && next->size >= need - b->size) {
            b->size += next->size;
            *at = next->next;
        }
    }
    if (need <= b->size) {
        heap_split(b, need);
        return p;
    }
    void *q = malloc(n);
    if (q != NULL) {
        size_t copy_len = b->size - RBT_HEAP_ALIGN;
        if (n < copy_len) {
            copy_len = n;
        }
        (void)memcpy(q, p, copy_len);
        free(p);
    }
    return q;
}
