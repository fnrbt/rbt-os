// host CONSUMER.exe MODE OWN_DIR OTHER_DIR
//
// Maps the import-free, fixed-base image that check.sh links from crypt32.dll's own objects and a
// consumer, and runs it natively. KERNEL32 is implemented here. RbtResourceCall is a pipe on
// standard input and output to service.fsx, which runs the real NtResources and NtTrustProvider.
// For that trusted image only: the checks catch build mistakes and are no sandbox.
// Exit status: 0 passed, 1 a check failed, 2 the test could not run.
#define _GNU_SOURCE
#include <pthread.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>
#include "host.h"

#if !defined __linux__ || !defined __x86_64__
#error "This test runs Win64 code natively and needs x86-64 Linux."
#endif

#define REQUIRE(condition) do { if (!(condition)) broken(#condition); } while (0)

enum { PageSize = 4096, MaxFile = 16 << 20 };
#define IMAGE_BASE 0x8000000000ull

static const char *directories[2]; // own, other
static pthread_mutex_t hostLock = PTHREAD_MUTEX_INITIALIZER;

static _Noreturn void broken(const char *what)
{
    fprintf(stderr, "host: failed: %s\n", what);
    _exit(2);
}

static void WINAPI_ABI hostFail(int32_t line, const char *what)
{
    fprintf(stderr, "line %d: CHECK failed: %s\n", line, what);
    _exit(1);
}

static void WINAPI_ABI hostExit(uint32_t code)
{
    if (code) fprintf(stderr, "ExitProcess(0x%x): stage %u, error 0x%x\n", code, code >> 24, code & 0xffffff);
    _exit(code != 0);
}

// --- the service ---------------------------------------------------------------

static void transfer(bool write_, void *data, size_t size)
{
    for (char *at = data; size;) {
        const ssize_t n = write_ ? write(1, at, size) : read(0, at, size);
        REQUIRE(n > 0);
        at += n;
        size -= (size_t)n;
    }
}

static int64_t WINAPI_ABI hostResource(int64_t service, int64_t op, void *buffer, int64_t length)
{
    int64_t request[3] = {service, op, length}, result;
    REQUIRE(length >= 0 && length <= PageSize);
    pthread_mutex_lock(&hostLock);
    transfer(true, request, sizeof request);
    transfer(true, buffer, (size_t)length);
    transfer(false, &result, sizeof result);
    REQUIRE(result <= length);
    if (result > 0) transfer(false, buffer, (size_t)result);
    pthread_mutex_unlock(&hostLock);
    return result;
}

static void WINAPI_ABI hostRevoke(void) { hostResource(-1, 0, NULL, 0); } // See service.fsx.

// --- memory --------------------------------------------------------------------

static size_t pages(size_t size) { return (size + PageSize - 1) & ~(size_t)(PageSize - 1); }

// `size` bytes that end right before an unmapped page.
static uint8_t *guarded(size_t size)
{
    uint8_t *base = mmap(NULL, pages(size) + PageSize, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    REQUIRE(base != MAP_FAILED && mprotect(base + pages(size), PageSize, PROT_NONE) == 0);
    return base + pages(size) - size;
}

static uint8_t *WINAPI_ABI hostExact(uint32_t size) { return guarded(size); }
static void WINAPI_ABI hostUnmap(const void *at, uint32_t size)
{
    REQUIRE(munmap((uint8_t *)at + size - pages(size), pages(size) + PageSize) == 0);
}

struct Block { uint8_t *at; size_t size; struct Block *next; };
static struct Block *blocks;
static int64_t blockCount;
enum { Canary = 0xa5 };

static size_t rounded(size_t size) { return (size + 15) & ~(size_t)15; }

static void *WINAPI_ABI hostAlloc(uint64_t size)
{
    struct Block *block = malloc(sizeof *block);
    REQUIRE(block && size > 0 && size < MaxFile);
    block->size = size;
    block->at = guarded(rounded(size));
    memset(block->at + size, Canary, rounded(size) - size);
    pthread_mutex_lock(&hostLock);
    block->next = blocks;
    blocks = block;
    ++blockCount;
    pthread_mutex_unlock(&hostLock);
    return block->at;
}

static int32_t WINAPI_ABI hostFree(void *at)
{
    pthread_mutex_lock(&hostLock);
    struct Block **link = &blocks;
    while (*link && (*link)->at != at) link = &(*link)->next;
    struct Block *block = *link;
    if (!block) hostFail(0, "HeapFree of memory that is not allocated");
    *link = block->next;
    --blockCount;
    pthread_mutex_unlock(&hostLock);
    const size_t size = rounded(block->size);
    for (size_t i = block->size; i < size; ++i)
        if (block->at[i] != Canary) hostFail(0, "write past the end of an allocation");
    // Never reused, so that every stale pointer faults.
    REQUIRE(mprotect(block->at + size - pages(size), pages(size), PROT_NONE) == 0);
    free(block);
    return 1;
}

static int64_t WINAPI_ABI hostAllocations(void) { return blockCount; }

static uint8_t *readFile(const char *path, size_t *size, bool guard)
{
    FILE *file = fopen(path, "rb");
    if (!file) {
        perror(path);
        _exit(2);
    }
    REQUIRE(fseek(file, 0, SEEK_END) == 0);
    const long length = ftell(file);
    REQUIRE(length > 0 && length <= MaxFile);
    rewind(file);
    uint8_t *data = guard ? guarded((size_t)length) : malloc((size_t)length);
    REQUIRE(data && fread(data, 1, (size_t)length, file) == (size_t)length);
    fclose(file);
    *size = (size_t)length;
    return data;
}

static const uint8_t *WINAPI_ABI hostFile(const char *name, uint32_t *size)
{
    char path[4096];
    const bool own = !strncmp(name, "own/", 4);
    REQUIRE(own || !strncmp(name, "other/", 6));
    REQUIRE(snprintf(path, sizeof path, "%s/%s", directories[!own], strchr(name, '/') + 1) < (int)sizeof path);
    size_t length;
    const uint8_t *data = readFile(path, &length, true);
    *size = (uint32_t)length;
    return data;
}

// --- the rest of KERNEL32 --------------------------------------------------------

static _Thread_local uint32_t lastError;
static void WINAPI_ABI hostSetError(uint32_t error) { lastError = error; }
static uint32_t WINAPI_ABI hostGetError(void) { return lastError; }

static void WINAPI_ABI hostSection(int32_t what, void **section)
{
    pthread_mutex_t *mutex = *section;
    if (what == SectionCreate) {
        REQUIRE((mutex = malloc(sizeof *mutex)));
        pthread_mutexattr_t attributes;
        REQUIRE(pthread_mutexattr_init(&attributes) == 0);
        // Crypt32.fs is not reentrant, so a nested entry is an error although Windows allows it.
        REQUIRE(pthread_mutexattr_settype(&attributes, PTHREAD_MUTEX_ERRORCHECK) == 0);
        REQUIRE(pthread_mutex_init(mutex, &attributes) == 0);
        *section = mutex;
    } else if (!mutex || (what == SectionEnter ? pthread_mutex_lock : what == SectionLeave ? pthread_mutex_unlock
                                                                                             : pthread_mutex_destroy)(mutex)) {
        hostFail(0, "wrong use of a critical section");
    } else if (what == SectionDelete) {
        free(mutex);
        *section = NULL;
    }
}

struct Thread { pthread_t thread; ThreadEntry *entry; void *argument; };

static void *runThread(void *thread)
{
    const struct Thread *self = thread;
    self->entry(self->argument);
    return NULL;
}

static int64_t WINAPI_ABI hostThread(ThreadEntry *entry, void *argument)
{
    struct Thread *thread = malloc(sizeof *thread);
    REQUIRE(thread);
    thread->entry = entry;
    thread->argument = argument;
    REQUIRE(pthread_create(&thread->thread, NULL, runThread, thread) == 0);
    return (intptr_t)thread;
}

static void WINAPI_ABI hostJoin(int64_t handle)
{
    struct Thread *thread = (struct Thread *)(intptr_t)handle;
    REQUIRE(pthread_join(thread->thread, NULL) == 0);
    free(thread);
}

// --- the image -------------------------------------------------------------------

static uint32_t read32(const uint8_t *at) { uint32_t value; memcpy(&value, at, sizeof value); return value; }
static uint64_t read64(const uint8_t *at) { uint64_t value; memcpy(&value, at, sizeof value); return value; }

static TestEntry *load(const char *path)
{
    size_t size;
    const uint8_t *file = readFile(path, &size, false);
    REQUIRE(size >= 64 && file[0] == 'M' && file[1] == 'Z');
    const size_t pe = read32(file + 60), optional = pe + 24;
    REQUIRE(optional + 128 <= size && read32(file + pe) == 0x4550);
    const uint32_t count = read32(file + pe + 6) & 0xffff;
    const size_t table = optional + (read32(file + pe + 20) & 0xffff);
    const uint32_t entry = read32(file + optional + 16), imageSize = read32(file + optional + 56);
    REQUIRE(table + count * 40ull <= size && read64(file + optional + 24) == IMAGE_BASE && imageSize <= MaxFile);
    REQUIRE(read32(file + optional + 120) == 0 && read32(file + optional + 124) == 0); // No imports.
    uint8_t *image = mmap((void *)IMAGE_BASE, imageSize, PROT_READ | PROT_WRITE,
                          MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    REQUIRE(image == (uint8_t *)IMAGE_BASE);
    for (uint32_t i = 0; i < count; ++i) {
        const uint8_t *section = file + table + i * 40ull;
        const uint32_t virtualSize = read32(section + 8), address = read32(section + 12);
        const uint32_t rawSize = read32(section + 16), raw = read32(section + 20), flags = read32(section + 36);
        REQUIRE((uint64_t)address + virtualSize <= imageSize && (uint64_t)raw + rawSize <= size);
        memcpy(image + address, file + raw, rawSize < virtualSize ? rawSize : virtualSize);
        REQUIRE(mprotect(image + address, pages(virtualSize), (flags >> 30 & 1 ? PROT_READ : 0) |
                         (flags >> 31 ? PROT_WRITE : 0) | (flags >> 29 & 1 ? PROT_EXEC : 0)) == 0);
    }
    return (TestEntry *)(uintptr_t)(image + entry);
}

int main(int argc, char **argv)
{
    if (argc != 5) {
        fputs("usage: host CONSUMER.exe MODE OWN_DIR OTHER_DIR\n", stderr);
        return 2;
    }
    directories[0] = argv[3];
    directories[1] = argv[4];
    const struct Host host = {
        .mode = argv[2], .resource = hostResource, .revoke = hostRevoke, .file = hostFile, .exact = hostExact,
        .unmap = hostUnmap, .alloc = hostAlloc, .free = hostFree, .allocations = hostAllocations,
        .section = hostSection, .setError = hostSetError, .getError = hostGetError, .thread = hostThread,
        .join = hostJoin, .fail = hostFail, .exit = hostExit};
    load(argv[1])(&host);
    return 0;
}
