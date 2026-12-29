/* The few CRT services upstream Nuklear needs, for the CRT-less host. Include
 * once, after HostFail and before upstream's main.c. The host itself supplies
 * memcpy, memset, memmove and memcmp, plus VirtualAlloc and VirtualFree.
 *
 * The CRT headers come first so that the renames below cannot touch their
 * declarations. The renames are object-like on purpose: Nuklear's allocator
 * struct has a member called free, which must be renamed consistently. */
#ifndef NUKLEAR_HOST_H
#define NUKLEAR_HOST_H

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* First-fit heap in one VirtualAlloc arena. The free list is kept in address
 * order so that freed neighbours merge. Single-threaded. */
#define HOST_HEAP_SIZE ((size_t)8 << 20)

typedef struct HostBlock {
    size_t size; /* Whole block in bytes, including this header. */
    struct HostBlock *next; /* Meaningful only while the block is free. */
} HostBlock;

_Static_assert(sizeof(HostBlock) == 16, "the header must preserve 16-byte alignment");

static void *host_arena;
static HostBlock *host_free_list;

/* Nuklear quietly drops output when allocation fails, so exhaustion is fatal
 * here rather than producing a plausible but incomplete frame. */
static void *HostMalloc(size_t size)
{
    HostBlock **link;

    if (!host_arena) {
        host_arena = VirtualAlloc(NULL, HOST_HEAP_SIZE, MEM_RESERVE | MEM_COMMIT,
                                  PAGE_READWRITE);
        if (!host_arena)
            HostFail("VirtualAlloc for the host heap", E_OUTOFMEMORY);
        host_free_list = (HostBlock *)host_arena;
        host_free_list->size = HOST_HEAP_SIZE;
        host_free_list->next = NULL;
    }
    if (size > HOST_HEAP_SIZE - sizeof(HostBlock))
        HostFail("host heap request too large", E_OUTOFMEMORY);
    size = (size + sizeof(HostBlock) + 15) & ~(size_t)15;

    for (link = &host_free_list; *link; link = &(*link)->next) {
        HostBlock *block = *link;
        if (block->size < size)
            continue;
        if (block->size - size >= 2 * sizeof(HostBlock)) {
            HostBlock *rest = (HostBlock *)((char *)block + size);
            rest->size = block->size - size;
            rest->next = block->next;
            block->size = size;
            *link = rest;
        } else {
            *link = block->next;
        }
        return block + 1;
    }
    HostFail("host heap exhausted", E_OUTOFMEMORY);
}

static void HostFree(void *memory)
{
    HostBlock *block, *previous = NULL, *next = host_free_list;

    if (!memory)
        return;
    block = (HostBlock *)memory - 1;
    while (next && (UINT_PTR)next < (UINT_PTR)block) {
        previous = next;
        next = next->next;
    }

    block->next = next;
    if (next && (char *)block + block->size == (char *)next) {
        block->size += next->size;
        block->next = next->next;
    }
    if (!previous) {
        host_free_list = block;
    } else if ((char *)previous + previous->size == (char *)block) {
        previous->size += block->size;
        previous->next = block->next;
    } else {
        previous->next = block;
    }
}

/* Returns the arena to the host; every outstanding pointer becomes invalid. */
static void HostHeapRelease(void)
{
    if (host_arena && !VirtualFree(host_arena, 0, MEM_RELEASE))
        HostFail("VirtualFree for the host heap", E_FAIL);
    host_arena = NULL;
    host_free_list = NULL;
}

/* Insertion sort with qsort's interface, for the few hundred glyph rectangles
 * of a font atlas. It is stable; qsort need not be, so rectangles that compare
 * equal may land elsewhere in the atlas than they do in the guest. */
static void HostSort(void *base, size_t count, size_t size,
                     int (*compare)(const void *, const void *))
{
    size_t i;
    for (i = 1; i < count; ++i) {
        char *item = (char *)base + i * size;
        while (item != (char *)base && compare(item - size, item) > 0) {
            char *prev = item - size;
            size_t byte;
            for (byte = 0; byte < size; ++byte) {
                char saved = item[byte];
                item[byte] = prev[byte];
                prev[byte] = saved;
            }
            item = prev;
        }
    }
}

/* Build with -fno-builtin-strlen, or Clang may turn this loop, and Nuklear's
 * own nk_strlen, into calls to the CRT's strlen. */
static size_t HostStrlen(const char *text)
{
    size_t length = 0;
    while (text[length])
        ++length;
    return length;
}

/* Writes to stderr, alongside the trace diagnostics. */
static void HostWrite(const char *text, size_t length)
{
#ifdef REFERENCE_DEMO
    DWORD written;
    WriteFile(GetStdHandle(STD_ERROR_HANDLE), text, (DWORD)length, &written, NULL);
#else
    long long result = 1; /* SYS_write */
    __asm__ volatile("syscall"
                     : "+a"(result)
                     : "D"(2LL), "S"(text), "d"(length)
                     : "rcx", "r11", "memory");
#endif
}

#define malloc HostMalloc
#define free HostFree
#define strlen HostStrlen
#define STBRP_SORT HostSort

#endif
