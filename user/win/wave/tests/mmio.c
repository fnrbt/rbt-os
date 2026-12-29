// mmio.exe builtin|custom: read RIFF files from memory and from disk as comctl32's animate.c does.
// Both winmm.dlls must pass the same checks on valid input. Only ours is held to rejecting bad input.
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#include <mmsystem.h>

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "mmio.c:%d: %s\n", __LINE__, #condition); \
        exit(1); \
    } \
} while (0)
#define OK(call) CHECK((call) == MMSYSERR_NOERROR)
#define COUNT(array) (sizeof(array) / sizeof((array)[0]))
#define ID(text) mmioFOURCC((text)[0], (text)[1], (text)[2], (text)[3])

enum { Canary = 0xa5, Total = 9354, ReadMode = MMIO_READ | MMIO_ALLOCBUF | MMIO_DENYWRITE };

static BOOL custom;
static BYTE avi[Total];

// --- inputs -----------------------------------------------------------------

struct Input {
    HMMIO io;
    const BYTE *data;
    DWORD size;
    BYTE *memory;         // NULL if on disk.
    WCHAR path[MAX_PATH];
};

static void write_file(WCHAR *path, const BYTE *data, DWORD size)
{
    WCHAR directory[MAX_PATH];
    DWORD written;
    CHECK(GetTempPathW(MAX_PATH, directory) && GetTempFileNameW(directory, L"mio", 0, path));
    HANDLE file = CreateFileW(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, 0, NULL);
    CHECK(file != INVALID_HANDLE_VALUE);
    CHECK(WriteFile(file, data, size, &written, NULL) && written == size);
    CloseHandle(file);
}

// Check that the file is unchanged, then delete it, which fails if it is still open.
static void remove_file(const WCHAR *path, const BYTE *data, DWORD size)
{
    static BYTE actual[Total + 1];
    DWORD bytes;
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    CHECK(file != INVALID_HANDLE_VALUE);
    CHECK(ReadFile(file, actual, sizeof(actual), &bytes, NULL) && bytes == size && !memcmp(actual, data, size));
    CloseHandle(file);
    CHECK(DeleteFileW(path));
}

static HMMIO open_memory(void *data, DWORD size, DWORD flags)
{
    MMIOINFO info = {0};
    info.fccIOProc = FOURCC_MEM;
    info.pchBuffer = data;
    info.cchBuffer = (LONG)size;
    return mmioOpenW(NULL, &info, flags);
}

static struct Input open_input(BOOL disk, const BYTE *data, DWORD size)
{
    struct Input input = {.data = data, .size = size};
    if (disk) {
        write_file(input.path, data, size);
        input.io = mmioOpenW(input.path, NULL, ReadMode);
        CHECK(CreateFileW(input.path, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                          OPEN_EXISTING, 0, NULL) == INVALID_HANDLE_VALUE);
    } else {
        CHECK((input.memory = malloc(size)));
        memcpy(input.memory, data, size);
        input.io = open_memory(input.memory, size, MMIO_READ);
    }
    CHECK(input.io);
    return input;
}

static void close_input(struct Input *input)
{
    OK(mmioClose(input->io, 0));
    if (input->memory) {
        CHECK(!memcmp(input->memory, input->data, input->size));
        free(input->memory);
    } else {
        remove_file(input->path, input->data, input->size);
    }
}

// --- valid input ------------------------------------------------------------

static void put(BYTE *at, DWORD value) { memcpy(at, &value, sizeof(value)); }

// Every offset and size is written out, here and in check_walk, rather than derived.
static void make_avi(void)
{
    static const struct { DWORD at; char id[5]; DWORD size; char type[5]; } chunks[] = {
        {0, "RIFF", 9334, "AVI "},
        {12, "LIST", 206, "hdrl"},
        {24, "avih", 56, ""},
        {88, "LIST", 130, "strl"},
        {100, "strh", 56, ""},
        {164, "strf", 40, ""},
        {212, "JUNK", 5, ""},
        {226, "JUNK", 7, ""},
        {242, "LIST", 9036, "movi"},
        {254, "00db", 9001, ""}, // Larger than the default buffer.
        {9264, "00db", 0, ""},
        {9272, "00db", 6, ""},
        {9286, "idx1", 48, ""},
        {9342, "more", 4, ""},   // After the RIFF chunk.
    };
    for (DWORD i = 0; i < Total; ++i) avi[i] = (BYTE)(i * 37 + i / 256 + 11);
    for (size_t i = 0; i < COUNT(chunks); ++i) {
        put(avi + chunks[i].at, ID(chunks[i].id));
        put(avi + chunks[i].at + 4, chunks[i].size);
        if (chunks[i].type[0]) put(avi + chunks[i].at + 8, ID(chunks[i].type));
    }
    put(avi + 32, 100000);       // avih.dwMicroSecPerFrame
    put(avi + 48, 3);            // avih.dwTotalFrames
    put(avi + 108, ID("vids"));  // strh.fccType
    put(avi + 172, 40);          // strf.biSize
}

static LONG position(HMMIO io) { return mmioSeek(io, 0, SEEK_CUR); }

// Only the search key is initialized.
static MMRESULT descend(HMMIO io, MMCKINFO *chunk, const MMCKINFO *parent, UINT flags, const char *key)
{
    memset(chunk, Canary, sizeof(*chunk));
    if (flags == MMIO_FINDCHUNK) chunk->ckid = ID(key);
    else if (flags) chunk->fccType = ID(key);
    return mmioDescend(io, chunk, parent, flags);
}

static MMCKINFO enter(HMMIO io, const MMCKINFO *parent, UINT flags, const char *id, const char *type,
                      DWORD offset, DWORD size)
{
    MMCKINFO chunk;
    OK(descend(io, &chunk, parent, flags, type ? type : id));
    CHECK(chunk.ckid == ID(id) && chunk.cksize == size && chunk.dwDataOffset == offset && chunk.dwFlags == 0);
    CHECK(chunk.fccType == (type ? ID(type) : 0));
    CHECK(position(io) == (LONG)offset + (type ? 4 : 0));
    return chunk;
}

static void leave(HMMIO io, const MMCKINFO *chunk, LONG end)
{
    MMCKINFO copy = *chunk;
    OK(mmioAscend(io, &copy, 0));
    CHECK(position(io) == end);
}

static void read_at(HMMIO io, LONG offset, LONG bytes)
{
    static BYTE buffer[Total + 1];
    memset(buffer, Canary, sizeof(buffer));
    CHECK(mmioRead(io, (HPSTR)buffer, bytes) == bytes);
    CHECK(!memcmp(buffer, avi + offset, (size_t)bytes) && buffer[bytes] == Canary);
}

static void check_walk(HMMIO io)
{
    MMCKINFO riff = enter(io, NULL, MMIO_FINDRIFF, "RIFF", "AVI ", 8, 9334);
    MMCKINFO header = enter(io, &riff, MMIO_FINDLIST, "LIST", "hdrl", 20, 206);
    MMCKINFO chunk = enter(io, &header, MMIO_FINDCHUNK, "avih", NULL, 32, 56);
    read_at(io, 32, 56);
    leave(io, &chunk, 88);
    MMCKINFO list = enter(io, &header, MMIO_FINDLIST, "LIST", "strl", 96, 130);
    chunk = enter(io, &list, MMIO_FINDCHUNK, "strh", NULL, 108, 56);
    read_at(io, 108, 10);
    leave(io, &chunk, 164);
    chunk = enter(io, &list, MMIO_FINDCHUNK, "strf", NULL, 172, 40);
    read_at(io, 172, 40);
    leave(io, &chunk, 212);
    chunk = enter(io, &list, 0, "JUNK", NULL, 220, 5);
    read_at(io, 220, 5);
    leave(io, &chunk, 226);
    leave(io, &list, 226);
    leave(io, &header, 226);
    chunk = enter(io, &riff, 0, "JUNK", NULL, 234, 7);
    leave(io, &chunk, 242);

    // Again from the header, so that the search must skip the odd chunk.
    leave(io, &header, 226);
    list = enter(io, &riff, MMIO_FINDLIST, "LIST", "movi", 250, 9036);
    static const DWORD offsets[] = {262, 9272, 9280}, sizes[] = {9001, 0, 6};
    static const LONG ends[] = {9264, 9272, 9286};
    MMCKINFO frames[3];
    for (int i = 0; i < 3; ++i) {
        frames[i] = enter(io, &list, 0, "00db", NULL, offsets[i], sizes[i]);
        if (sizes[i]) read_at(io, (LONG)offsets[i], 5);
        leave(io, &frames[i], ends[i]);
    }
    CHECK(descend(io, &chunk, &list, 0, NULL) == MMIOERR_CHUNKNOTFOUND);
    static const int order[] = {2, 0, 1, 0};
    for (size_t i = 0; i < COUNT(order); ++i) {
        LONG offset = (LONG)frames[order[i]].dwDataOffset;
        CHECK(mmioSeek(io, offset, SEEK_SET) == offset);
        read_at(io, offset, (LONG)frames[order[i]].cksize);
    }

    leave(io, &list, 9286);
    chunk = enter(io, &riff, MMIO_FINDCHUNK, "idx1", NULL, 9294, 48);
    read_at(io, 9294, 48);
    leave(io, &chunk, 9342);
    CHECK(mmioSeek(io, 300, SEEK_SET) == 300);
    leave(io, &riff, 9342);
    enter(io, NULL, 0, "more", NULL, 9350, 4);
    read_at(io, 9350, 4);

    // Without a parent, a failed search ends at EOF.
    static const LONG starts[] = {0, 12};
    for (size_t i = 0; i < COUNT(starts); ++i) {
        CHECK(mmioSeek(io, starts[i], SEEK_SET) == starts[i]);
        CHECK(descend(io, &chunk, NULL, MMIO_FINDCHUNK, "none") == MMIOERR_CHUNKNOTFOUND);
        CHECK(position(io) == Total);
    }
}

// RIFF(8190) "TEST" { JUNK(8165), LIST(4) "movi" }. The LIST header, at 8186, crosses the end of the
// default buffer, so the search must refill it.
static void check_refill(BOOL disk)
{
    static BYTE image[8198];
    memset(image, Canary, sizeof(image));
    const DWORD head[] = {ID("RIFF"), 8190, ID("TEST"), ID("JUNK"), 8165}, list[] = {ID("LIST"), 4, ID("movi")};
    memcpy(image, head, sizeof(head));
    memcpy(image + 8186, list, sizeof(list));
    struct Input input = open_input(disk, image, sizeof(image));
    MMCKINFO riff = enter(input.io, NULL, MMIO_FINDRIFF, "RIFF", "TEST", 8, 8190);
    enter(input.io, &riff, MMIO_FINDLIST, "LIST", "movi", 8194, 4);
    close_input(&input);
}

static void check_reads(HMMIO io)
{
    static const LONG sizes[] = {1, 0, 7, 4096, 2, 333};
    BYTE tail[8];
    CHECK(mmioSeek(io, 0, SEEK_SET) == 0);
    LONG at = 0;
    for (size_t i = 0; at < Total - 3; ++i) {
        LONG bytes = min(sizes[i % COUNT(sizes)], Total - 3 - at);
        read_at(io, at, bytes);
        at += bytes;
        CHECK(position(io) == at);
    }
    memset(tail, Canary, sizeof(tail));
    CHECK(mmioRead(io, (HPSTR)tail, sizeof(tail)) == 3);
    CHECK(!memcmp(tail, avi + Total - 3, 3) && tail[3] == Canary && tail[7] == Canary);
    CHECK(mmioRead(io, (HPSTR)tail, sizeof(tail)) == 0 && mmioRead(io, (HPSTR)tail, 0) == 0);

    CHECK(mmioSeek(io, 9000, SEEK_SET) == 9000);
    read_at(io, 9000, 100);
    CHECK(mmioSeek(io, -9050, SEEK_CUR) == 50);
    read_at(io, 50, 20);
    CHECK(mmioSeek(io, 8130, SEEK_CUR) == 8200);
    CHECK(mmioSeek(io, -10, SEEK_CUR) == 8190);
    read_at(io, 8190, 4);

    CHECK(mmioSeek(io, 2, SEEK_END) == Total - 2); // Counts back from the end.
    read_at(io, Total - 2, 2);
    CHECK(mmioSeek(io, 0, SEEK_SET) == 0 && mmioSeek(io, Total, SEEK_SET) == Total);
    CHECK(mmioSeek(io, 0, SEEK_END) == Total && position(io) == Total);
    CHECK(mmioRead(io, (HPSTR)tail, 1) == 0);
    CHECK(mmioSeek(io, -4, SEEK_CUR) == Total - 4);
    read_at(io, Total - 4, 4);
    CHECK(position(io) == Total);
}

// --- invalid input, custom only ---------------------------------------------

enum { SmallSize = 32 };

// RIFF(16) "TEST" { data(4) }, more(0). The RIFF chunk ends at 24.
static void make_small(BYTE *image)
{
    const DWORD words[] = {ID("RIFF"), 16, ID("TEST"), ID("data"), 4, 0x04030201, ID("more"), 0};
    memcpy(image, words, SmallSize);
}

// Entering the chunk must fail, or, if `late`, either entering or leaving it.
static void reject(HMMIO io, const MMCKINFO *parent, UINT flags, const char *key, BOOL late)
{
    MMCKINFO chunk;
    MMRESULT result = descend(io, &chunk, parent, flags, key);
    if (late && !result) result = mmioAscend(io, &chunk, 0);
    CHECK(result != MMSYSERR_NOERROR);
}

static void check_corrupt(BOOL disk)
{
    static const struct { DWORD at, value, size; BOOL inner; } cases[] = {
        {4, 25, SmallSize, FALSE},         // The RIFF chunk crosses EOF,
        {4, 16, 23, FALSE},                // also when truncated.
        {4, 0xffffffff, SmallSize, FALSE}, // Its end, or padded end, wraps.
        {4, 0xfffffff8, SmallSize, FALSE},
        {4, 0xfffffff7, SmallSize, FALSE},
        {4, 3, SmallSize, FALSE},          // No room for its type.
        {4, 0, SmallSize, FALSE},
        {4, 16, 11, FALSE},                // Truncated headers.
        {4, 16, 7, FALSE},
        {4, 8, SmallSize, TRUE},           // The child's header crosses its parent,
        {16, 5, SmallSize, TRUE},          // or its data does,
        {16, 13, SmallSize, TRUE},         // and EOF.
        {16, 0xffffffff, SmallSize, TRUE},
        {16, 0xfffffff0, SmallSize, TRUE},
    };
    BYTE image[SmallSize];
    for (size_t i = 0; i < COUNT(cases); ++i) {
        make_small(image);
        put(image + cases[i].at, cases[i].value);
        struct Input input = open_input(disk, image, cases[i].size);
        MMCKINFO riff;
        if (cases[i].inner) {
            OK(descend(input.io, &riff, NULL, MMIO_FINDRIFF, "TEST"));
            reject(input.io, &riff, 0, NULL, FALSE);
        } else {
            reject(input.io, NULL, MMIO_FINDRIFF, "TEST", FALSE);
        }
        close_input(&input);
    }

    for (DWORD size = 0; size < 4; ++size) { // A LIST with no room for its type.
        make_small(image);
        put(image + 12, ID("LIST"));
        put(image + 16, size);
        struct Input input = open_input(disk, image, SmallSize);
        MMCKINFO riff = enter(input.io, NULL, MMIO_FINDRIFF, "RIFF", "TEST", 8, 16);
        reject(input.io, &riff, 0, NULL, FALSE);
        close_input(&input);
    }

    // An odd child with no pad byte in its parent. The odd RIFF chunk is itself invalid, so describe it by hand.
    make_small(image);
    put(image + 4, 15);
    put(image + 16, 3);
    struct Input input = open_input(disk, image, SmallSize);
    reject(input.io, NULL, MMIO_FINDRIFF, "TEST", FALSE);
    const MMCKINFO riff = {.ckid = ID("RIFF"), .cksize = 15, .fccType = ID("TEST"), .dwDataOffset = 8};
    CHECK(mmioSeek(input.io, 12, SEEK_SET) == 12);
    reject(input.io, &riff, 0, NULL, FALSE);
    close_input(&input);

    // An odd chunk with no pad byte in the file.
    input = open_input(disk, image + 12, 11);
    reject(input.io, NULL, 0, NULL, TRUE);
    close_input(&input);
}

static void check_misuse(BOOL disk)
{
    BYTE image[SmallSize], byte;
    make_small(image);
    struct Input input = open_input(disk, image, SmallSize);
    HMMIO io = input.io;
    MMCKINFO riff = enter(io, NULL, MMIO_FINDRIFF, "RIFF", "TEST", 8, 16), chunk;
    reject(io, &riff, MMIO_FINDCHUNK, "more", FALSE); // Exists, but beyond the parent.
    leave(io, &riff, 24);
    CHECK(descend(io, &chunk, &riff, 0, NULL) != MMSYSERR_NOERROR);
    enter(io, NULL, MMIO_FINDCHUNK, "more", NULL, 32, 0);

    CHECK(mmioSeek(io, 8, SEEK_SET) == 8);
    static const struct { DWORD offset, size; } bad[] = {
        {8, 0xffffffff}, {8, 0xfffffff8}, {8, 25}, {33, 0}, {0xfffffffe, 4},
    };
    for (size_t i = 0; i < COUNT(bad); ++i) {
        chunk = riff;
        chunk.dwDataOffset = bad[i].offset;
        chunk.cksize = bad[i].size;
        CHECK(mmioAscend(io, &chunk, 0) != MMSYSERR_NOERROR && position(io) == 8);
    }
    CHECK(mmioAscend(io, NULL, 0) != MMSYSERR_NOERROR && mmioDescend(io, NULL, NULL, 0) != MMSYSERR_NOERROR);
    CHECK(mmioAscend(NULL, &riff, 0) != MMSYSERR_NOERROR && mmioClose(NULL, 0) != MMSYSERR_NOERROR);

    CHECK(mmioSeek(io, -1, SEEK_SET) == -1 && mmioSeek(io, LONG_MIN, SEEK_SET) == -1);
    CHECK(mmioSeek(io, -9, SEEK_CUR) == -1 && mmioSeek(io, LONG_MAX, SEEK_CUR) == -1);
    CHECK(mmioSeek(io, 0, 3) == -1 && mmioRead(io, (HPSTR)&byte, -1) == -1);
    CHECK(position(io) == 8);
    close_input(&input);
}

// A closed handle stays invalid when its slot, the lowest free one, is reused.
static void check_stale(BOOL disk)
{
    BYTE image[SmallSize], byte;
    make_small(image);
    struct Input input = open_input(disk, image, SmallSize);
    HMMIO stale = input.io;
    MMCKINFO riff = enter(stale, NULL, MMIO_FINDRIFF, "RIFF", "TEST", 8, 16), chunk;
    close_input(&input);
    input = open_input(disk, image, SmallSize);
    CHECK(input.io != stale);
    CHECK(position(stale) == -1 && mmioRead(stale, (HPSTR)&byte, 1) == -1);
    CHECK(descend(stale, &chunk, NULL, 0, NULL) == MMSYSERR_INVALHANDLE);
    CHECK(mmioAscend(stale, &riff, 0) == MMSYSERR_INVALHANDLE && mmioClose(stale, 0) == MMSYSERR_INVALHANDLE);
    CHECK(position(input.io) == 0);
    close_input(&input);
}

static void check_modes(void)
{
    static const DWORD modes[] = {
        MMIO_WRITE, MMIO_READWRITE, MMIO_CREATE, MMIO_CREATE | MMIO_WRITE, MMIO_CREATE | MMIO_READWRITE,
        MMIO_DELETE, ReadMode | MMIO_WRITE, ReadMode | MMIO_CREATE, ReadMode | MMIO_DELETE,
    };
    BYTE image[SmallSize];
    WCHAR present[MAX_PATH], absent[MAX_PATH];
    make_small(image);
    write_file(present, image, SmallSize);
    write_file(absent, image, SmallSize);
    CHECK(DeleteFileW(absent));
    for (size_t i = 0; i < COUNT(modes); ++i) {
        CHECK(!mmioOpenW(present, NULL, modes[i]) && !mmioOpenW(absent, NULL, modes[i]));
        CHECK(GetFileAttributesW(absent) == INVALID_FILE_ATTRIBUTES);
        CHECK(!open_memory(image, SmallSize, modes[i]));
    }
    CHECK(!mmioOpenW(NULL, NULL, ReadMode));
    remove_file(present, image, SmallSize);
}

// --- module -----------------------------------------------------------------

static void check_module(void)
{
    WCHAR actual[MAX_PATH], expected[MAX_PATH];
    DWORD length = GetModuleFileNameW(GetModuleHandleW(L"winmm.dll"), actual, MAX_PATH);
    CHECK(length && length < MAX_PATH);
    if (custom) { // Next to this program.
        length = GetModuleFileNameW(NULL, expected, MAX_PATH);
        CHECK(length && length < MAX_PATH);
        while (length && expected[length - 1] != '\\') --length;
        CHECK(length);
        --length;
    } else {
        length = GetSystemDirectoryW(expected, MAX_PATH);
    }
    CHECK(length && length + sizeof("\\winmm.dll") <= MAX_PATH);
    lstrcpyW(expected + length, L"\\winmm.dll");
    printf("winmm: %ls\n", actual);
    CHECK(!lstrcmpiW(actual, expected));
}

int main(int count, char **arguments)
{
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    CHECK(count == 2 && (!strcmp(arguments[1], "builtin") || !strcmp(arguments[1], "custom")));
    custom = !strcmp(arguments[1], "custom");
    check_module();
    make_avi();
    for (int disk = 0; disk < 2; ++disk) {
        struct Input input = open_input(disk, avi, Total);
        check_walk(input.io);
        check_reads(input.io);
        close_input(&input);
        check_refill(disk);
        if (custom) {
            check_corrupt(disk);
            check_misuse(disk);
            check_stale(disk);
        }
        printf("PASS %s\n", disk ? "disk" : "memory");
    }
    if (custom) {
        check_modes();
        puts("PASS modes");
    }
    return 0;
}
