#include "ft-private.h"
#include <freetype/internal/ftobjs.h>

static void *allocate(FT_Memory memory, long size)
{
    (void)memory;
    return malloc((size_t)size);
}

static void deallocate(FT_Memory memory, void *block)
{
    (void)memory;
    free(block);
}

static void *resize(FT_Memory memory, long old_size, long new_size, void *block)
{
    (void)memory;
    /* FT only uses the retained prefix after a shrink. */
    if (new_size <= old_size) return block;
    void *new_block = malloc((size_t)new_size);
    if (new_block) {
        memcpy(new_block, block, (size_t)old_size);
        free(block);
    }
    return new_block;
}

/* Upstream FT_Init_FreeType/FT_Done_FreeType use these in place of ftsystem.c. */
FT_Memory FT_New_Memory(void)
{
    FT_Memory memory = malloc(sizeof(*memory));
    if (memory) *memory = (struct FT_MemoryRec_){NULL, allocate, deallocate, resize};
    return memory;
}

void FT_Done_Memory(FT_Memory memory)
{
    free(memory);
}

void *AppFtMemChr(const void *data, int value, size_t length)
{
    const unsigned char *p = data;
    for (; length; --length, ++p)
        if (*p == (unsigned char)value) return (void *)p;
    return NULL;
}

int AppFtMemCmp(const void *left, const void *right, size_t length)
{
    const unsigned char *a = left, *b = right;
    for (; length; --length, ++a, ++b)
        if (*a != *b) return *a - *b;
    return 0;
}

int AppFtStrCmp(const char *left, const char *right)
{
    while (*left && *left == *right) { ++left; ++right; }
    return (unsigned char)*left - (unsigned char)*right;
}

char *AppFtStrCpy(char *dst, const char *src)
{
    char *p = dst;
    while ((*p++ = *src++) != '\0') {}
    return dst;
}

int AppFtStrNCmp(const char *left, const char *right, size_t length)
{
    for (; length; --length, ++left, ++right)
        if (!*left || *left != *right)
            return (unsigned char)*left - (unsigned char)*right;
    return 0;
}

char *AppFtStrStr(const char *haystack, const char *needle)
{
    if (!*needle) return (char *)haystack;
    const size_t rest = strlen(needle + 1);
    for (; *haystack; ++haystack)
        if (*haystack == *needle && !AppFtStrNCmp(haystack + 1, needle + 1, rest))
            return (char *)haystack;
    return NULL;
}
