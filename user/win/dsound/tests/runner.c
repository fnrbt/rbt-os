// Map an image written by ../../dinput8/tests/flatten.py and call its Win64 entry with a struct
// Bridge. KERNEL32 and the device are ../../wave/tests/host/kernel32.c.
#define _GNU_SOURCE
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>
#include "bridge.h"

#if !defined(__linux__) || !defined(__x86_64__)
#error "The PE image needs native x86-64 Linux"
#endif

enum { Page = 4096, ZeroMemory = 8 };
static const char *testName;

// --- reporting --------------------------------------------------------------

static BRIDGE_ABI void fail(int line, const char *text)
{
    fprintf(stderr, "%s:%d: %s\n", testName, line, text);
    _exit(1); // Other threads may hold anything.
}

static BRIDGE_ABI void pass(const char *text)
{
    printf("PASS %s\n", text);
    fflush(stdout);
}

// --- device -----------------------------------------------------------------

static BRIDGE_ABI void hold(void) { host_hold(); }
static BRIDGE_ABI int lock_depth(void) { return host_lock_depth(); }

// --- threads ----------------------------------------------------------------

struct Start {
    DWORD (BRIDGE_ABI *entry)(LPVOID);
    LPVOID argument;
};

static DWORD enter_thread(LPVOID argument)
{
    struct Start start = *(struct Start *)argument;
    free(argument);
    return start.entry(start.argument);
}

static BRIDGE_ABI HANDLE win_CreateThread(LPSECURITY_ATTRIBUTES security, SIZE_T stack, LPTHREAD_START_ROUTINE entry,
                                          LPVOID argument, DWORD flags, LPDWORD id)
{
    struct Start *start = malloc(sizeof(*start));
    if (!start) abort();
    *start = (struct Start){(DWORD (BRIDGE_ABI *)(LPVOID))(void *)entry, argument};
    return CreateThread(security, stack, enter_thread, start, flags, id);
}

// --- heap -------------------------------------------------------------------

// Each block ends at an inaccessible page and becomes inaccessible itself when freed, so an
// overrun of 16 bytes or any use after free faults at once.
struct Block {
    uint64_t mapped, magic;
};
_Static_assert(sizeof(struct Block) == 16, "blocks are 16-byte aligned");
static const uint64_t Magic = 0x6b636f6c42627452;
static atomic_int blocks;

static BRIDGE_ABI HANDLE win_GetProcessHeap(void) { return &blocks; }

static BRIDGE_ABI LPVOID win_HeapAlloc(HANDLE heap, DWORD flags, SIZE_T bytes)
{
    if (heap != &blocks) abort();
    if (bytes > (SIZE_T)1 << 30) return NULL;
    size_t used = sizeof(struct Block) + ((bytes + 15) & ~(size_t)15);
    size_t mapped = (used + Page - 1) & ~(size_t)(Page - 1);
    char *base = mmap(NULL, mapped + Page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (base == MAP_FAILED) return NULL;
    if (mprotect(base + mapped, Page, PROT_NONE)) abort();
    struct Block *block = (struct Block *)(base + mapped - used);
    *block = (struct Block){mapped, Magic};
    if (!(flags & ZeroMemory)) memset(block + 1, 0xa5, bytes);
    ++blocks;
    return block + 1;
}

static BRIDGE_ABI BOOL win_HeapFree(HANDLE heap, DWORD flags, LPVOID memory)
{
    (void)flags;
    if (heap != &blocks) abort();
    if (!memory) return TRUE;
    struct Block *block = (struct Block *)memory - 1;
    if (block->magic != Magic) {
        fputs("HeapFree: not a block, or its header was overwritten\n", stderr);
        abort();
    }
    void *base = (void *)((uintptr_t)block & ~(uintptr_t)(Page - 1));
    if (mmap(base, block->mapped, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0) == MAP_FAILED) abort();
    --blocks;
    return TRUE;
}

// --- imports and entry ------------------------------------------------------

#define X(result, name, parameters, arguments) \
    static BRIDGE_ABI result win_##name parameters { return name arguments; }
KERNEL32_FORWARDED(X)
#undef X

static const struct Bridge table = {
    .hostBytes = sizeof(struct Host), .host = &host, .blocks = &blocks, .fail = fail, .pass = pass,
    .hold = hold, .lockDepth = lock_depth,
#define X(result, name, parameters, arguments) .name = win_##name,
    KERNEL32_IMPORTS(X)
#undef X
};

typedef int BRIDGE_ABI Entry(const struct Bridge *);

static Entry *load(const char *path)
{
    FILE *file = fopen(path, "rb");
    uint64_t header[2]; // Entry address, page count
    if (!file || fread(header, sizeof(header), 1, file) != 1) goto failed;
    for (uint64_t i = 0; i < header[1]; ++i) {
        uint64_t record[2]; // Address, protection
        if (fread(record, sizeof(record), 1, file) != 1) goto failed;
        void *wanted = (void *)(uintptr_t)record[0];
        void *page = mmap(wanted, Page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
        if (page != wanted || fread(page, Page, 1, file) != 1 || mprotect(page, Page, (int)record[1])) goto failed;
    }
    fclose(file);
    return (Entry *)(uintptr_t)header[0];

failed:
    fprintf(stderr, "%s: cannot load the image\n", path);
    exit(2);
}

int main(int argc, char **argv)
{
    if (argc != 3) {
        fputs("usage: runner IMAGE NAME\n", stderr);
        return 2;
    }
    testName = argv[2];
    return load(argv[1])(&table);
}
