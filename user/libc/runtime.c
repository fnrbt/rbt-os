// Process-local state for a single-threaded, freestanding x86-64 worker.
#include <errno.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

int *__errno_location(void) {
    static int error;
    return &error;
}
// musl's internal, hidden spelling of the same accessor.
extern __typeof(__errno_location) ___errno_location __attribute__((alias("__errno_location")));

_Noreturn void abort(void) {
    __asm__ volatile("syscall" : : "a"(60L), "D"(134L) : "rcx", "r11", "memory");
    __builtin_trap();
}

// musl gmtime and strftime use these from the timezone module. This ABI has
// UTC timestamps, not a zone database or a process timezone setting.
const char __utc[] = "UTC";
const char *__tm_to_tzname(const struct tm *tm) {
    return tm->tm_zone == __utc ? __utc : "";
}

// The loader reserves the arena as zero-fill memory, not file bytes. Keep
// free blocks in address order and merge both neighbours on release. Sizes
// include the header; a split never leaves an unusable fragment.
typedef struct Block {
    size_t size;
    struct Block *next;
} Block;

#define ALIGN sizeof(Block)
_Alignas(4096) static unsigned char heap[192u << 20];
static Block *available;
static int initialized;

static void release(Block *b) {
    Block **at = &available;
    Block *prev = NULL;
    while (*at && (uintptr_t)*at < (uintptr_t)b) {
        prev = *at;
        at = &prev->next;
    }
    b->next = *at;
    if (b->next && (unsigned char *)b + b->size == (unsigned char *)b->next) {
        b->size += b->next->size;
        b->next = b->next->next;
    }
    if (prev && (unsigned char *)prev + prev->size == (unsigned char *)b) {
        prev->size += b->size;
        prev->next = b->next;
    } else {
        *at = b;
    }
}

static size_t rounded(size_t n) {
    if (n > sizeof heap - ALIGN) return 0;
    if (!n) n = 1;
    return ALIGN + ((n + ALIGN - 1) & -ALIGN);
}

static void split(Block *b, size_t need) {
    if (b->size - need >= 2 * ALIGN) {
        Block *tail = (Block *)((unsigned char *)b + need);
        tail->size = b->size - need;
        b->size = need;
        release(tail);
    }
}

void *aligned_alloc(size_t align, size_t size) {
    if (!align || (align & (align - 1))) {
        errno = EINVAL;
        return NULL;
    }
    if (align < ALIGN) align = ALIGN;
    size_t need = rounded(size);
    if (!need || align > sizeof heap) goto exhausted;
    if (!initialized) {
        available = (Block *)heap;
        available->size = sizeof heap;
        initialized = 1;
    }
    for (Block **at = &available; *at; at = &(*at)->next) {
        Block *b = *at;
        size_t skip = -(uintptr_t)(b + 1) & (align - 1);
        if (skip == ALIGN) skip += align;
        if (b->size < need + skip) continue;
        if (skip) {
            Block *aligned = (Block *)((unsigned char *)b + skip);
            aligned->size = b->size - skip;
            b->size = skip;
            b = aligned;
        } else {
            *at = b->next;
        }
        split(b, need);
        return b + 1;
    }
exhausted:
    errno = ENOMEM;
    return NULL;
}

int posix_memalign(void **out, size_t align, size_t size) {
    if (align < sizeof(void *) || (align & (align - 1))) return EINVAL;
    int saved = errno;
    void *p = aligned_alloc(align, size);
    errno = saved;
    if (!p) return ENOMEM;
    *out = p;
    return 0;
}

void *malloc(size_t n) { return aligned_alloc(ALIGN, n); }

void free(void *p) {
    if (p) release((Block *)p - 1);
}

void *calloc(size_t n, size_t size) {
    size_t bytes;
    if (__builtin_mul_overflow(n, size, &bytes)) {
        errno = ENOMEM;
        return NULL;
    }
    void *p = malloc(bytes);
    return p ? memset(p, 0, bytes) : NULL;
}

void *realloc(void *p, size_t n) {
    if (!p) return malloc(n);
    if (!n) {
        free(p);
        return NULL;
    }
    Block *b = (Block *)p - 1;
    size_t need = rounded(n);
    if (!need) {
        errno = ENOMEM;
        return NULL;
    }
    // A decoder growing a packet buffer should not need a second copy
    // of that buffer when the next block is available.
    if (need > b->size) {
        Block *next = (Block *)((unsigned char *)b + b->size);
        Block **at = &available;
        while (*at && (uintptr_t)*at < (uintptr_t)next) at = &(*at)->next;
        if (*at == next && next->size >= need - b->size) {
            b->size += next->size;
            *at = next->next;
        }
    }
    if (need <= b->size) {
        split(b, need);
        return p;
    }
    void *q = malloc(n);
    if (q) {
        memcpy(q, p, b->size - ALIGN);
        free(p);
    }
    return q;
}
