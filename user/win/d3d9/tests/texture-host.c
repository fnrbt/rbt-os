// Usage: texture-host CONSUMER.exe TRACE
// Maps the import-free, fixed-base image that textures.sh links, calls its TestMain
// natively and saves the trace it writes. For that trusted image only: the checks
// catch build mistakes and are no sandbox.
// Exit status: 0 passed, 1 a CHECK failed, 2 the test could not run.
#define _GNU_SOURCE
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

#if !defined __linux__ || !defined __x86_64__
#error "This test runs Win64 code natively and needs x86-64 Linux."
#endif

#define WINAPI __attribute__((ms_abi))
#define REQUIRE(condition) do { if (!(condition)) fail(#condition); } while (0)

enum {
    PageSize = 4096, MaxFile = 64 << 20, MaxImage = 256 << 20,
    MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000,
    SectionExecute = 0x20000000, SectionRead = 0x40000000
};
#define SECTION_WRITE 0x80000000u
#define IMAGE_BASE 0x8000000000ull

// The same layout as in texture-consumer.c.
struct Callbacks {
    void *(WINAPI *alloc)(void *, uint64_t, uint32_t, uint32_t);
    int32_t (WINAPI *release)(void *, uint64_t, uint32_t);
    int32_t (WINAPI *write)(const void *, uint32_t);
};
typedef int32_t (WINAPI *TestMain)(const struct Callbacks *);

static FILE *trace;

static _Noreturn void fail(const char *what)
{
    fprintf(stderr, "texture-host: failed: %s\n", what);
    exit(2);
}

// VirtualAlloc for new, committed memory, which is all that textures.c needs.
static void *WINAPI hostAlloc(void *address, uint64_t size, uint32_t type, uint32_t protect)
{
    (void)protect;
    if (address || !size || !(type & MemCommit) || (type & ~(uint32_t)(MemCommit | MemReserve))) return NULL;
    return calloc(1, size);
}

static int32_t WINAPI hostFree(void *address, uint64_t size, uint32_t type)
{
    if (!address || size || type != MemRelease) return 0;
    free(address);
    return 1;
}

static int32_t WINAPI hostWrite(const void *data, uint32_t bytes)
{
    return fwrite(data, 1, bytes, trace) == bytes;
}

static uint16_t read16(const uint8_t *at) { uint16_t value; memcpy(&value, at, sizeof value); return value; }
static uint32_t read32(const uint8_t *at) { uint32_t value; memcpy(&value, at, sizeof value); return value; }
static uint64_t read64(const uint8_t *at) { uint64_t value; memcpy(&value, at, sizeof value); return value; }
static uint64_t pages(uint64_t size) { return (size + PageSize - 1) & ~(uint64_t)(PageSize - 1); }

static uint8_t *readFile(const char *path, uint64_t *size)
{
    FILE *file = fopen(path, "rb");
    if (!file) {
        perror(path);
        exit(2);
    }
    REQUIRE(fseek(file, 0, SEEK_END) == 0);
    const long length = ftell(file);
    REQUIRE(length > 0 && length <= MaxFile);
    rewind(file);
    uint8_t *data = malloc((size_t)length);
    REQUIRE(data);
    REQUIRE(fread(data, 1, (size_t)length, file) == (size_t)length);
    fclose(file);
    *size = (uint64_t)length;
    return data;
}

static TestMain load(const char *path)
{
    uint64_t size;
    uint8_t *file = readFile(path, &size);
    REQUIRE(sysconf(_SC_PAGESIZE) == PageSize);
    REQUIRE(size >= 64 && read16(file) == 0x5a4d);
    const uint64_t pe = read32(file + 60);
    REQUIRE(pe + 24 <= size && read32(file + pe) == 0x4550);
    REQUIRE(read16(file + pe + 4) == 0x8664);
    const uint32_t count = read16(file + pe + 6), optionalSize = read16(file + pe + 20);
    const uint64_t optional = pe + 24, table = optional + optionalSize;
    REQUIRE(count > 0 && count <= 96 && optionalSize >= 112 + 2 * 8);
    REQUIRE(table + count * 40ull <= size);

    const uint8_t *header = file + optional;
    REQUIRE(read16(header) == 0x20b);
    const uint32_t entry = read32(header + 16), imageSize = read32(header + 56), headers = read32(header + 60);
    REQUIRE(read64(header + 24) == IMAGE_BASE);
    REQUIRE(read32(header + 32) == PageSize);
    REQUIRE(imageSize <= MaxImage && imageSize % PageSize == 0);
    REQUIRE(headers > 0 && headers <= size && headers <= imageSize);
    REQUIRE(read32(header + 108) >= 2);
    REQUIRE(read32(header + 112 + 8) == 0 && read32(header + 112 + 12) == 0); // No imports.

    uint8_t *image = mmap((void *)IMAGE_BASE, imageSize, PROT_READ | PROT_WRITE,
                          MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    if (image == MAP_FAILED) {
        perror("texture-host: mmap");
        exit(2);
    }
    REQUIRE(image == (uint8_t *)IMAGE_BASE); // Old kernels take the address as a hint.
    memcpy(image, file, headers);
    REQUIRE(mprotect(image, pages(headers), PROT_READ) == 0);

    uint64_t next = pages(headers);
    int entryFound = 0;
    for (uint32_t i = 0; i < count; ++i) {
        const uint8_t *section = file + table + i * 40ull;
        const uint32_t virtualSize = read32(section + 8), address = read32(section + 12);
        const uint32_t rawSize = read32(section + 16), raw = read32(section + 20), flags = read32(section + 36);
        REQUIRE(virtualSize > 0 && address == next);
        REQUIRE((uint64_t)address + virtualSize <= imageSize);
        REQUIRE((uint64_t)raw + rawSize <= size);
        REQUIRE(!((flags & SECTION_WRITE) && (flags & SectionExecute)));
        next = address + pages(virtualSize);
        memcpy(image + address, file + raw, rawSize < virtualSize ? rawSize : virtualSize);
        const int protection = (flags & SectionRead ? PROT_READ : 0) | (flags & SECTION_WRITE ? PROT_WRITE : 0) |
                               (flags & SectionExecute ? PROT_EXEC : 0);
        REQUIRE(mprotect(image + address, pages(virtualSize), protection) == 0);
        if ((flags & SectionExecute) && entry >= address && entry - address < virtualSize) entryFound = 1;
    }
    REQUIRE(next == imageSize);
    REQUIRE(entryFound);
    free(file);
    return (TestMain)(uintptr_t)(image + entry);
}

int main(int argc, char **argv)
{
    if (argc != 3) {
        fputs("usage: texture-host CONSUMER.exe TRACE\n", stderr);
        return 2;
    }
    const TestMain testMain = load(argv[1]);
    trace = fopen(argv[2], "wb");
    if (!trace) {
        perror(argv[2]);
        return 2;
    }
    const struct Callbacks callbacks = {hostAlloc, hostFree, hostWrite};
    const int32_t line = testMain(&callbacks);
    REQUIRE(fclose(trace) == 0);
    if (line) {
        // TestMain adds 10000 to the lines of texture-formats.c.
        const int formats = line > 10000;
        fprintf(stderr, "%s:%d: CHECK failed\n", formats ? "texture-formats.c" : "texture-consumer.c",
                formats ? line - 10000 : line);
        return 1;
    }
    return 0;
}
