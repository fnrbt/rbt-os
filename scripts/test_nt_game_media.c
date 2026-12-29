/* Host test for the portable NT game media core, on a raw GPT image.
 *
 *   cc -std=c11 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
 *      -o /tmp/test_nt_game_media scripts/test_nt_game_media.c
 *   /tmp/test_nt_game_media IMAGE
 *
 * IMAGE must enable the private log. This writes to its profile partition: one
 * directory, removed again, and Game/Levels/island/benchmark_gpu.log, which is
 * left with exactly the bytes "fresh" for the caller to check. Use a copy if
 * the image must stay byte identical. */
#define _POSIX_C_SOURCE 200809L
#define _FILE_OFFSET_BITS 64
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/stat.h>
#include <unistd.h>
#include "../harness/nt-host/engine/game_media.h"

#define PROFILE_LBA (2048u + 33793u)
#define INSTALL_LBA (PROFILE_LBA + RGM_PROFILE_SECTORS)
#define SCRATCH "Rbt-Host-Test"
#define HUGE_SIZE ((1ull << 32) + 10)

#define CHECK(what) do { \
    if (!(what)) { fprintf(stderr, "%s:%d: failed: %s\n", __FILE__, __LINE__, #what); exit(1); } \
} while (0)

/* Overlays replace sectors on read, so malformed media never reaches the file. */
typedef struct {
    int fd;
    rgm_u32 base, capacity, overlays;
    unsigned long writes, flushes;
    struct { rgm_u32 lba; rgm_slot data; } overlay[2];
} disk;

typedef struct {
    rgm_volume volume;
    void *memory;
} mounted;

static rgm_status disk_transfer(void *context, int write, rgm_u32 lba, rgm_u32 count, void *bytes)
{
    disk *d = context;
    size_t length = (size_t)count * RGM_SECTOR, done = 0;
    off_t at = ((off_t)d->base + lba) * RGM_SECTOR;
    CHECK(count && lba < d->capacity && count <= d->capacity - lba);
    d->writes += !!write;
    while (done < length) {
        ssize_t n = write ? pwrite(d->fd, (char *)bytes + done, length - done, at + (off_t)done)
                          : pread(d->fd, (char *)bytes + done, length - done, at + (off_t)done);
        if (n <= 0) return RGM_IO;
        done += (size_t)n;
    }
    for (rgm_u32 i = 0; !write && i < d->overlays; ++i)
        if (d->overlay[i].lba >= lba && d->overlay[i].lba - lba < count)
            memcpy((char *)bytes + (size_t)(d->overlay[i].lba - lba) * RGM_SECTOR, &d->overlay[i].data, RGM_SECTOR);
    return RGM_OK;
}

static rgm_status disk_flush(void *context)
{
    disk *d = context;
    ++d->flushes;
    return fsync(d->fd) ? RGM_IO : RGM_OK;
}

static rgm_status try_mount(mounted *m, disk *d, int profile)
{
    rgm_u64 memory;
    rgm_status status = rgm_probe(&m->volume, d, disk_transfer, disk_flush, profile, d->capacity, &memory);
    m->memory = NULL;
    if (status) return status;
    CHECK(memory <= 3u << 20);
    CHECK((m->memory = malloc((size_t)memory)) != NULL);
    return rgm_mount(&m->volume, m->memory);
}

static void unmount(mounted *m)
{
    free(m->memory);
    m->memory = NULL;
}

static rgm_u32 wide(rgm_u16 *out, const char *text)
{
    rgm_u32 n = 0;
    for (; text[n]; ++n) {
        CHECK(n < 512);
        out[n] = (rgm_u8)text[n];
    }
    return n;
}

static rgm_status open_path(rgm_volume *v, rgm_u32 base, const char *path, rgm_file *file)
{
    rgm_u16 name[512];
    rgm_name last;
    rgm_u32 length = wide(name, path);
    return rgm_walk(v, base, name, length, file, &last);
}

static rgm_status make(rgm_volume *v, rgm_u32 parent, const char *text, rgm_u32 kind, rgm_file *file)
{
    rgm_u16 name[512];
    rgm_u32 length = wide(name, text);
    return rgm_create(v, parent, name, length, kind, file);
}

static int slot_is(const rgm_volume *v, const char *text)
{
    rgm_u16 name[512];
    rgm_u32 length = wide(name, text);
    return length == v->slot.length && !memcmp(name, v->slot.name, length * sizeof(*name));
}

/* Count the children of a directory with exactly this stored spelling. */
static int count_named(rgm_volume *v, rgm_u32 directory, const char *text, rgm_u32 kind)
{
    rgm_file file;
    int found = 0;
    for (rgm_u32 slot = 1; rgm_next(v, directory, &slot, &file) == RGM_OK; ++slot)
        found += file.kind == kind && slot_is(v, text);
    return found;
}

static int all_bytes(const rgm_u8 *bytes, size_t length, rgm_u8 value)
{
    while (length--) if (*bytes++ != value) return 0;
    return 1;
}

static void test_install(rgm_volume *v, disk *d)
{
    static const char *const invalid[] = {
        "..", ".", "..\\Game", "Game\\..\\Game", "Game\\.\\Huge.pak", "\\Game", "Game\\\\Levels",
        "Game/Levels", "Game\\Huge.pak:stream", "Game\\Huge.pak::$DATA", "Game:x", "Game.", "Game ",
        "Game\\*", "Game\\Huge.pa?", "Game\\a\tb",
    };
    rgm_file game, island, file, other;
    rgm_u8 bytes[4096], *snapshot;
    rgm_u32 done;
    char longName[RGM_NAME + 2];

    /* Nested, mixed case and relative lookups all reach the same slot. */
    CHECK(open_path(v, 0, "", &file) == RGM_OK && !file.slot && file.kind == RGM_DIRECTORY);
    CHECK(open_path(v, 0, "Game", &game) == RGM_OK && game.kind == RGM_DIRECTORY);
    CHECK(open_path(v, 0, "gAME\\levels\\ISLAND\\", &island) == RGM_OK && island.kind == RGM_DIRECTORY);
    CHECK(open_path(v, 0, "GAME\\Levels\\iSlAnD\\LEVEL.PAK", &file) == RGM_OK && file.kind == RGM_FILE);
    CHECK(slot_is(v, "Level.pak"));
    CHECK(open_path(v, game.slot, "levels\\island\\level.pak", &other) == RGM_OK && other.slot == file.slot);
    CHECK(open_path(v, island.slot, "Level.pak", &other) == RGM_OK && other.slot == file.slot);
    CHECK(open_path(v, 0, "Game\\Missing", &other) == RGM_NOT_FOUND);
    CHECK(open_path(v, 0, "Game\\Missing\\Level.pak", &other) == RGM_PATH_NOT_FOUND);
    CHECK(open_path(v, file.slot, "x", &other) == RGM_NOT_DIRECTORY);
    CHECK(open_path(v, 0, "Game\\Huge.pak\\x", &other) == RGM_NOT_DIRECTORY);
    CHECK(open_path(v, 0, "Game\\Huge.pak\\", &other) == RGM_NOT_DIRECTORY);

    /* Escapes, streams and malformed components. */
    for (size_t i = 0; i < sizeof(invalid) / sizeof(*invalid); ++i)
        if (open_path(v, 0, invalid[i], &other) != RGM_INVALID) {
            fprintf(stderr, "accepted invalid path: %s\n", invalid[i]);
            exit(1);
        }
    memset(longName, 'a', sizeof(longName));
    longName[RGM_NAME + 1] = 0;
    CHECK(open_path(v, 0, longName, &other) == RGM_INVALID);
    longName[RGM_NAME] = 0;
    CHECK(open_path(v, 0, longName, &other) == RGM_NOT_FOUND);

    /* Enumeration, one level at a time. */
    CHECK(count_named(v, 0, "Game", RGM_DIRECTORY) == 1);
    CHECK(count_named(v, game.slot, "Levels", RGM_DIRECTORY) == 1);
    CHECK(count_named(v, game.slot, "Huge.pak", RGM_FILE) == 1);
    CHECK(count_named(v, island.slot, "Level.pak", RGM_FILE) == 1);
    CHECK(count_named(v, island.slot, "Level.cfg", RGM_FILE) == 1);
    CHECK(count_named(v, 0, "Level.pak", RGM_FILE) == 0);

    /* Whole, unaligned, short and past-the-end reads. */
    CHECK(file.size == 3072);
    memset(bytes, 0xee, sizeof(bytes));
    CHECK(rgm_read(v, &file, 0, bytes, sizeof(bytes), &done) == RGM_OK && done == 3072);
    for (rgm_u32 i = 0; i < done; ++i) CHECK(bytes[i] == (rgm_u8)i);
    CHECK(all_bytes(bytes + done, sizeof(bytes) - done, 0xee));
    CHECK(rgm_read(v, &file, 509, bytes, 1100, &done) == RGM_OK && done == 1100);
    for (rgm_u32 i = 0; i < done; ++i) CHECK(bytes[i] == (rgm_u8)(509 + i));
    CHECK(rgm_read(v, &file, 3070, bytes, 100, &done) == RGM_OK && done == 2 && bytes[0] == 254 && bytes[1] == 255);
    CHECK(rgm_read(v, &file, 3072, bytes, 1, &done) == RGM_EOF && !done);
    CHECK(rgm_read(v, &file, ~0ull, bytes, 1, &done) == RGM_EOF && !done);
    CHECK(rgm_read(v, &file, 0, bytes, 0, &done) == RGM_OK && !done);
    CHECK(rgm_read(v, &game, 0, bytes, 1, &done) == RGM_IS_DIRECTORY);

    /* A snapshot is a private copy with a zero tail, as in nls.c. */
    CHECK((snapshot = calloc(1, 4096)) != NULL);
    CHECK(rgm_read(v, &file, 0, snapshot, (rgm_u32)file.size, &done) == RGM_OK && done == file.size);
    CHECK(all_bytes(snapshot + done, 4096 - done, 0));
    memset(snapshot, 0x55, 4096);
    CHECK(rgm_read(v, &file, 0, bytes, 256, &done) == RGM_OK && bytes[0] == 0 && bytes[255] == 255);
    free(snapshot);

    CHECK(open_path(v, 0, "Game\\Levels\\Island\\Level.cfg", &other) == RGM_OK);
    CHECK(rgm_read(v, &other, 0, bytes, sizeof(bytes), &done) == RGM_OK || !other.size);
    for (rgm_u32 i = 0; i < done; ++i) CHECK(bytes[i] < 128);

    /* Offsets beyond 32 bits. */
    CHECK(open_path(v, game.slot, "huge.PAK", &other) == RGM_OK && other.size == HUGE_SIZE);
    CHECK(rgm_read(v, &other, (1ull << 32) - 1, bytes, sizeof(bytes), &done) == RGM_OK && done == 11);
    CHECK(!memcmp(bytes, "tail-marker", 11));
    CHECK(rgm_read(v, &other, HUGE_SIZE - 1, bytes, 5, &done) == RGM_OK && done == 1 && bytes[0] == 'r');
    CHECK(rgm_read(v, &other, HUGE_SIZE, bytes, 1, &done) == RGM_EOF);

    /* The core refuses every change, before reaching the disk. */
    CHECK(make(v, 0, "New", RGM_FILE, &other) == RGM_READ_ONLY);
    CHECK(rgm_write(v, &file, 0, bytes, 1) == RGM_READ_ONLY);
    CHECK(rgm_write(v, &file, 0, bytes, 0) == RGM_READ_ONLY);
    CHECK(rgm_resize(v, &file, 0) == RGM_READ_ONLY && rgm_resize(v, &file, 9000) == RGM_READ_ONLY);
    CHECK(rgm_remove(v, file.slot) == RGM_READ_ONLY);
    CHECK(rgm_available(v) == 0 && rgm_sync(v) == RGM_OK);
    CHECK(!d->writes && !d->flushes);
}

/* Empty a directory left by an interrupted run, deepest entries first. */
static void remove_tree(rgm_volume *v, rgm_u32 top)
{
    for (;;) {
        rgm_u32 at = top, slot = 1;
        rgm_file file;
        rgm_status status;
        while ((status = rgm_next(v, at, &slot, &file)) == RGM_OK) {
            at = file.slot;
            slot = 1;
        }
        CHECK(status == RGM_NOT_FOUND && rgm_remove(v, at) == RGM_OK);
        if (at == top) return;
    }
}

/* Create and lookup share the name policy of unsafe_name in nt_game_media.py. */
static void test_names(rgm_volume *v, rgm_u32 parent)
{
    static const char *const invalid[] = {
        "con", "CON", "cOn", "Prn", "aUX", "nul", "Com1", "coM9", "lPt1", "LPT9", "conIN$", "ConOut$", "Clock$",
        "Con.txt", "nul.tar.gz", "con..x", "con. x", "CON .txt", "Com1  .log", "conout$ .x", "Clock$.x",
        "a\x01", "a\x1f" "b", "a\x7f", "\x7f", "a\x80", "caf\xe9", "a\xff" "b",
    };
    static const char *const legal[] = {
        "conx", "Console", "con1", "con$", "xcon", " con", "con x", "con x.txt", ".con", "a.con", "_nul", "null",
        "co", "com", "Com0", "com10", "com1x.txt", "lpt", "LPT0", "lpt10", "conin", "conout", "conout$x", "clock",
        "!", "~", "a b", "a~1.x",
    };
    /* Beyond Latin-1, including units whose low byte is ASCII and a surrogate. */
    static const rgm_u16 units[] = {0x100, 0x141, 0x17f, 0x212a, 0xd800, 0xff21, 0xffff};
    rgm_file file, again;
    rgm_name last;

    for (size_t i = 0; i < sizeof(invalid) / sizeof(*invalid); ++i)
        if (make(v, parent, invalid[i], RGM_FILE, &file) != RGM_INVALID ||
            open_path(v, parent, invalid[i], &file) != RGM_INVALID) {
            fprintf(stderr, "accepted invalid name: %s\n", invalid[i]);
            exit(1);
        }
    for (size_t i = 0; i < sizeof(units) / sizeof(*units); ++i) {
        rgm_u16 name[] = {'a', units[i], 'b'};
        CHECK(rgm_create(v, parent, name, 3, RGM_FILE, &file) == RGM_INVALID);
        CHECK(rgm_walk(v, parent, name, 3, &file, &last) == RGM_INVALID);
    }
    for (size_t i = 0; i < sizeof(legal) / sizeof(*legal); ++i)
        if (open_path(v, parent, legal[i], &file) != RGM_NOT_FOUND ||
            make(v, parent, legal[i], RGM_FILE, &file) != RGM_OK ||
            open_path(v, parent, legal[i], &again) != RGM_OK || again.slot != file.slot ||
            rgm_remove(v, file.slot) != RGM_OK) {
            fprintf(stderr, "refused legal name: %s\n", legal[i]);
            exit(1);
        }
}

static void test_profile(disk *d)
{
    static const char *const initial[] = {"Documents", "AppData", "Temp"};
    static mounted m;
    rgm_volume *v = &m.volume;
    rgm_file dir, nested, save, block, other;
    static rgm_u8 bytes[70000], pattern[5000];
    rgm_u32 done, space, start;

    for (rgm_u32 i = 0; i < sizeof(pattern); ++i) pattern[i] = (rgm_u8)(i * 7 + 1);
    CHECK(try_mount(&m, d, 1) == RGM_OK);
    for (size_t i = 0; i < sizeof(initial) / sizeof(*initial); ++i)
        CHECK(open_path(v, 0, initial[i], &other) == RGM_OK && other.kind == RGM_DIRECTORY);
    if (open_path(v, 0, SCRATCH, &dir) == RGM_OK) remove_tree(v, dir.slot);
    space = rgm_available(v);

    /* Create, with names unique regardless of case. */
    CHECK(make(v, 0, SCRATCH, RGM_DIRECTORY, &dir) == RGM_OK);
    CHECK(make(v, dir.slot, "Nested", RGM_DIRECTORY, &nested) == RGM_OK);
    CHECK(make(v, nested.slot, "Save.Dat", RGM_FILE, &save) == RGM_OK && !save.size && !save.start);
    CHECK(make(v, nested.slot, "SAVE.dAT", RGM_FILE, &other) == RGM_EXISTS);
    CHECK(make(v, save.slot, "x", RGM_FILE, &other) == RGM_NOT_DIRECTORY);
    CHECK(make(v, nested.slot, "..", RGM_FILE, &other) == RGM_INVALID);
    CHECK(make(v, nested.slot, "a:b", RGM_FILE, &other) == RGM_INVALID);
    CHECK(make(v, nested.slot, "a\\b", RGM_FILE, &other) == RGM_INVALID);
    test_names(v, nested.slot);
    CHECK(rgm_remove(v, nested.slot) == RGM_NOT_EMPTY && rgm_remove(v, 0) == RGM_INVALID);

    /* A second extent right behind the first one forces a relocation. */
    CHECK(rgm_write(v, &save, 700, pattern, 1000) == RGM_OK && save.size == 1700);
    CHECK(make(v, nested.slot, "Block", RGM_FILE, &block) == RGM_OK);
    CHECK(rgm_write(v, &block, 0, pattern, sizeof(pattern)) == RGM_OK);
    start = save.start;
    CHECK(rgm_write(v, &save, 60001, pattern, sizeof(pattern)) == RGM_OK && save.size == 65001);
    CHECK(save.start + save.sectors <= block.start || block.start + block.sectors <= save.start);
    CHECK(rgm_read(v, &save, 0, bytes, sizeof(bytes), &done) == RGM_OK && done == 65001);
    CHECK(all_bytes(bytes, 700, 0) && !memcmp(bytes + 700, pattern, 1000));
    CHECK(all_bytes(bytes + 1700, 60001 - 1700, 0) && !memcmp(bytes + 60001, pattern, sizeof(pattern)));
    CHECK(rgm_read(v, &block, 0, bytes, sizeof(bytes), &done) == RGM_OK && done == sizeof(pattern));
    CHECK(!memcmp(bytes, pattern, sizeof(pattern)));

    /* Small appends grow geometrically: few metadata writes, no waste beyond double. */
    CHECK(make(v, nested.slot, "Log", RGM_FILE, &other) == RGM_OK);
    for (rgm_u32 i = 0; i < 300; ++i) CHECK(rgm_write(v, &other, other.size, pattern, 100) == RGM_OK);
    CHECK(other.size == 30000 && other.sectors >= 59 && other.sectors <= 118);
    for (rgm_u32 i = 0; i < 300; ++i)
        CHECK(rgm_read(v, &other, i * 100, bytes, 100, &done) == RGM_OK && done == 100 && !memcmp(bytes, pattern, 100));
    CHECK(rgm_remove(v, other.slot) == RGM_OK);

    /* Truncated bytes must not return when the file grows again. */
    CHECK(rgm_resize(v, &save, 900) == RGM_OK && save.size == 900);
    CHECK(rgm_resize(v, &save, 5000) == RGM_OK && save.size == 5000);
    CHECK(rgm_read(v, &save, 0, bytes, sizeof(bytes), &done) == RGM_OK && done == 5000);
    CHECK(!memcmp(bytes + 700, pattern, 200) && all_bytes(bytes + 900, 4100, 0));

    /* A request that cannot fit changes nothing. */
    other = save;
    CHECK(rgm_resize(v, &save, (rgm_u64)RGM_PROFILE_SECTORS * RGM_SECTOR) == RGM_FULL);
    CHECK(rgm_write(v, &save, ~0ull - 3, pattern, 100) == RGM_FULL);
    CHECK(rgm_write(v, &save, 1ull << 40, pattern, 1) == RGM_FULL);
    CHECK(other.start == save.start && other.sectors == save.sectors && other.size == save.size);

    /* Flush, then rebuild everything from the media alone. */
    CHECK(rgm_sync(v) == RGM_OK && d->flushes == 1);
    unmount(&m);
    CHECK(try_mount(&m, d, 1) == RGM_OK);
    CHECK(open_path(v, 0, "rbt-host-test\\NESTED\\save.dat", &save) == RGM_OK && slot_is(v, "Save.Dat"));
    CHECK(save.size == 5000 && save.start == other.start && save.sectors == other.sectors);
    CHECK(rgm_read(v, &save, 0, bytes, sizeof(bytes), &done) == RGM_OK && done == 5000);
    CHECK(all_bytes(bytes, 700, 0) && !memcmp(bytes + 700, pattern, 200) && all_bytes(bytes + 900, 4100, 0));
    /* The profile has its own Game directory, without the installed files. */
    CHECK(open_path(v, 0, "Game\\Huge.pak", &other) == RGM_NOT_FOUND);
    CHECK(open_path(v, 0, "Game\\Missing\\Huge.pak", &other) == RGM_PATH_NOT_FOUND);

    /* Deleting returns the space, and first fit uses the lowest hole again. */
    CHECK(rgm_remove(v, save.slot) == RGM_OK);
    CHECK(open_path(v, 0, SCRATCH "\\Nested\\Save.Dat", &other) == RGM_NOT_FOUND);
    CHECK(open_path(v, 0, SCRATCH "\\Nested\\Block", &block) == RGM_OK);
    CHECK(open_path(v, 0, SCRATCH "\\Nested", &nested) == RGM_OK);
    CHECK(make(v, nested.slot, "Again", RGM_FILE, &other) == RGM_OK);
    CHECK(rgm_write(v, &other, 0, pattern, 1) == RGM_OK && other.start == start);
    CHECK(rgm_resize(v, &other, 0) == RGM_OK && !other.start && !other.sectors);
    CHECK(rgm_read(v, &block, 0, bytes, sizeof(bytes), &done) == RGM_OK && done == sizeof(pattern) &&
          !memcmp(bytes, pattern, sizeof(pattern)));
    CHECK(open_path(v, 0, SCRATCH, &dir) == RGM_OK);
    remove_tree(v, dir.slot);
    CHECK(rgm_available(v) == space && rgm_sync(v) == RGM_OK);
    unmount(&m);
    CHECK(try_mount(&m, d, 1) == RGM_OK);
    CHECK(open_path(v, 0, SCRATCH, &other) == RGM_NOT_FOUND && rgm_available(v) == space);
    unmount(&m);
}

static rgm_status mount_overlaid(disk *d, int profile)
{
    static mounted m;
    rgm_status status = try_mount(&m, d, profile);
    unmount(&m);
    return status;
}

static void overlay_slot(disk *d, rgm_u32 i, rgm_u32 slot, const char *name, rgm_u32 kind, rgm_u32 parent)
{
    rgm_slot *s = &d->overlay[i].data;
    memset(s, 0, sizeof(*s));
    d->overlay[i].lba = slot;
    s->parent = parent;
    s->kind = kind;
    s->length = wide(s->name, name);
}

static void test_malformed(disk *profile, disk *install)
{
    static mounted m;
    rgm_slot *a = &profile->overlay[0].data, *b = &profile->overlay[1].data;
    rgm_u32 *header = (rgm_u32 *)(void *)a;
    rgm_u32 high, low, capacity;
    unsigned long writes = profile->writes;

    /* Two free slots, and the clean header, to build on. */
    CHECK(try_mount(&m, profile, 1) == RGM_OK);
    for (high = RGM_PROFILE_SLOTS; high && m.volume.index[high].kind;) --high;
    for (low = high ? high - 1 : 0; low && m.volume.index[low].kind;) --low;
    CHECK(low);
    unmount(&m);

    profile->overlay[0].lba = 0;
#define HEADER(word, value) do { \
    profile->overlays = 0; \
    CHECK(disk_transfer(profile, 0, 0, 1, a) == RGM_OK); \
    header[word] = (value); \
    profile->overlays = 1; \
    CHECK(mount_overlaid(profile, 1) == RGM_CORRUPT); \
} while (0)
    HEADER(0, 0);
    HEADER(2, 0);
    HEADER(2, 2);
    HEADER(3, RGM_PROFILE_SLOTS - 1);
    HEADER(3, ~0u);
    HEADER(4, RGM_PROFILE_SECTORS + 1);
    HEADER(5, RGM_PROFILE_SLOTS);
    HEADER(6, 1);
    HEADER(127, 1);
#undef HEADER
    profile->overlays = 0;
    CHECK(mount_overlaid(profile, 0) == RGM_CORRUPT && mount_overlaid(install, 1) == RGM_CORRUPT);
    capacity = profile->capacity;
    profile->capacity = capacity - 1;
    CHECK(mount_overlaid(profile, 1) == RGM_CORRUPT);
    profile->capacity = capacity;

    /* Two overlaid slots, valid at first; each case then breaks one rule. */
    profile->overlays = 2;
#define SLOTS(expected, change) do { \
    overlay_slot(profile, 0, low, "Rbt-Bad-A", RGM_FILE, 0); \
    overlay_slot(profile, 1, high, "Rbt-Bad-B", RGM_FILE, 0); \
    change; \
    CHECK(mount_overlaid(profile, 1) == (expected)); \
} while (0)
    SLOTS(RGM_OK, (void)0);
    SLOTS(RGM_OK, (a->kind = RGM_DIRECTORY, a->parent = high, b->kind = RGM_DIRECTORY));
    SLOTS(RGM_CORRUPT, (a->kind = RGM_DIRECTORY, a->parent = high, b->kind = RGM_DIRECTORY, b->parent = low));
    SLOTS(RGM_CORRUPT, (a->kind = RGM_DIRECTORY, a->parent = low));
    SLOTS(RGM_CORRUPT, b->parent = low); /* The parent is a file. */
    SLOTS(RGM_CORRUPT, b->parent = RGM_PROFILE_SLOTS + 1);
    SLOTS(RGM_CORRUPT, b->parent = ~0u);
    SLOTS(RGM_CORRUPT, a->kind = 3);
    SLOTS(RGM_CORRUPT, a->reserved = 1);
    SLOTS(RGM_CORRUPT, a->length = 0);
    SLOTS(RGM_CORRUPT, a->length = RGM_NAME + 1);
    SLOTS(RGM_CORRUPT, a->length = wide(a->name, ".."));
    SLOTS(RGM_CORRUPT, a->length = wide(a->name, "a:b"));
    SLOTS(RGM_CORRUPT, a->length = wide(a->name, "a\\b"));
    SLOTS(RGM_CORRUPT, a->length = wide(a->name, "rbt-bad-b"));
    SLOTS(RGM_CORRUPT, a->size = 1);
    SLOTS(RGM_CORRUPT, a->start = RGM_PROFILE_SECTORS - 1);
    SLOTS(RGM_CORRUPT, (a->start = 1, a->sectors = 1));
    SLOTS(RGM_CORRUPT, (a->start = RGM_PROFILE_SECTORS - 1, a->sectors = 2));
    SLOTS(RGM_CORRUPT, (a->start = RGM_PROFILE_SECTORS - 1, a->sectors = ~0u));
    SLOTS(RGM_CORRUPT, (a->start = RGM_PROFILE_SECTORS, a->sectors = 1));
    SLOTS(RGM_CORRUPT, (a->start = RGM_PROFILE_SECTORS - 1, a->sectors = 1, a->size = RGM_SECTOR + 1));
    SLOTS(RGM_CORRUPT, (a->kind = RGM_DIRECTORY, a->start = RGM_PROFILE_SECTORS - 1, a->sectors = 1));
    SLOTS(RGM_CORRUPT, (a->start = b->start = RGM_PROFILE_SECTORS - 1, a->sectors = b->sectors = 1));
#undef SLOTS
    profile->overlays = 0;
    CHECK(mount_overlaid(profile, 1) == RGM_OK && profile->writes == writes);
}

#define LOG_DIRECTORY "Game\\Levels\\island"
#define LOG_NAME "benchmark_gpu.log"
#define LOG_PATH LOG_DIRECTORY "\\" LOG_NAME

static int routed(rgm_volume *v, rgm_u32 base, const char *path)
{
    rgm_u16 name[512];
    rgm_u32 length = wide(name, path);
    return rgm_is_log(v, base, name, length);
}

/* Open as the driver does: route on the installation, then use the fixed path. */
static rgm_status open_log(rgm_volume *game, rgm_volume *user, rgm_u32 base, const char *path,
                           rgm_file *file, rgm_name *last)
{
    if (!routed(game, base, path)) return RGM_READ_ONLY;
    return rgm_walk(user, 0, rgm_log, RGM_LOG_LENGTH, file, last);
}

static int log_is(rgm_volume *v, const rgm_file *file, const char *text)
{
    rgm_u8 bytes[64];
    rgm_u32 done, length = (rgm_u32)strlen(text);
    return file->size == length && rgm_read(v, file, 0, bytes, sizeof(bytes), &done) == RGM_OK &&
           done == length && !memcmp(bytes, text, length);
}

/* Mount the installation with a changed policy word in its header. */
static rgm_status mount_policy(mounted *m, disk *d, rgm_u32 policy)
{
    rgm_u32 *header = (rgm_u32 *)(void *)&d->overlay[0].data;
    d->overlays = 0;
    d->overlay[0].lba = 0;
    CHECK(disk_transfer(d, 0, 0, 1, header) == RGM_OK && header[6] == 1);
    header[6] = policy;
    d->overlays = 1;
    return try_mount(m, d, 0);
}

static void load_overlay(disk *d, rgm_u32 slot)
{
    d->overlays = 0;
    d->overlay[0].lba = slot;
    CHECK(disk_transfer(d, 0, slot, 1, &d->overlay[0].data) == RGM_OK);
    d->overlays = 1;
}

static void test_policy(disk *d)
{
    static const char *const denied[] = {
        "", LOG_NAME, "Game\\" LOG_NAME, "Game\\Levels\\" LOG_NAME, "Game\\Missing\\" LOG_NAME,
        LOG_DIRECTORY, LOG_DIRECTORY "\\benchmark_cpu.log", LOG_DIRECTORY "\\error.log",
        LOG_DIRECTORY "\\x" LOG_NAME, LOG_DIRECTORY "\\benchmark_gpu.lo", LOG_DIRECTORY "\\Level.pak",
        LOG_DIRECTORY "\\Level.pak\\" LOG_NAME, LOG_PATH "\\", LOG_PATH "\\" LOG_NAME, LOG_PATH ".",
        LOG_PATH " ", LOG_PATH ":stream", LOG_PATH "::$DATA", LOG_DIRECTORY "\\x:" LOG_NAME, "\\" LOG_PATH,
        LOG_DIRECTORY "\\\\" LOG_NAME, LOG_DIRECTORY "\\.\\" LOG_NAME, LOG_DIRECTORY "\\..\\island\\" LOG_NAME,
        "..\\" LOG_PATH, "Game/Levels/island/" LOG_NAME,
    };
    static mounted m;
    rgm_volume *v = &m.volume;
    rgm_slot *slot = &d->overlay[0].data;
    rgm_file game, island, pak, config, file;

    CHECK(try_mount(&m, d, 0) == RGM_OK && v->private_log);
    CHECK(open_path(v, 0, "Game", &game) == RGM_OK && open_path(v, 0, LOG_DIRECTORY, &island) == RGM_OK);
    CHECK(open_path(v, island.slot, "Level.pak", &pak) == RGM_OK);
    CHECK(open_path(v, island.slot, "Level.cfg", &config) == RGM_OK);
    CHECK(v->log_parent == island.slot);
    CHECK(routed(v, 0, LOG_PATH) && routed(v, 0, "gAME\\LEVELS\\Island\\Benchmark_GPU.LOG"));
    CHECK(routed(v, game.slot, "levels\\ISLAND\\" LOG_NAME) && routed(v, island.slot, "BENCHMARK_gpu.log"));
    for (size_t i = 0; i < sizeof(denied) / sizeof(*denied); ++i)
        if (routed(v, 0, denied[i])) {
            fprintf(stderr, "routed to the profile: %s\n", denied[i]);
            exit(1);
        }
    /* A valid path from the wrong directory, and one below a file. */
    CHECK(!routed(v, game.slot, LOG_PATH) && !routed(v, game.slot, LOG_NAME));
    CHECK(!routed(v, pak.slot, LOG_NAME) && !routed(v, island.slot, "benchmark_cpu.log"));
    /* Routing grants nothing on the installation itself. */
    CHECK(make(v, island.slot, LOG_NAME, RGM_FILE, &file) == RGM_READ_ONLY);
    unmount(&m);

    /* Without the policy the path is just a missing file. */
    CHECK(mount_policy(&m, d, 0) == RGM_OK && !v->private_log && !v->log_parent);
    CHECK(!routed(v, 0, LOG_PATH) && !routed(v, island.slot, LOG_NAME));
    CHECK(open_path(v, 0, LOG_PATH, &file) == RGM_NOT_FOUND);
    unmount(&m);
    CHECK(mount_policy(&m, d, 2) == RGM_CORRUPT);
    unmount(&m);
    CHECK(mount_policy(&m, d, 3) == RGM_CORRUPT);
    unmount(&m);
    CHECK(mount_policy(&m, d, ~0u) == RGM_CORRUPT);
    unmount(&m);

    /* An installed file or directory of that name is never shadowed. */
    load_overlay(d, config.slot);
    slot->length = wide(slot->name, "Benchmark_Gpu.Log");
    CHECK(try_mount(&m, d, 0) == RGM_OK && v->log_parent == island.slot);
    CHECK(!routed(v, 0, LOG_PATH) && !routed(v, island.slot, LOG_NAME));
    CHECK(open_path(v, 0, LOG_PATH, &file) == RGM_OK && file.slot == config.slot && file.kind == RGM_FILE);
    unmount(&m);
    slot->kind = RGM_DIRECTORY;
    slot->start = slot->sectors = 0;
    slot->size = 0;
    CHECK(try_mount(&m, d, 0) == RGM_OK && !routed(v, 0, LOG_PATH) && !routed(v, island.slot, LOG_NAME));
    unmount(&m);

    /* The policy needs the installed directory. */
    load_overlay(d, island.slot);
    slot->length = wide(slot->name, "elsewhere");
    CHECK(try_mount(&m, d, 0) == RGM_CORRUPT);
    unmount(&m);
    d->overlays = 0;
}

static void test_log(rgm_volume *game, disk *d)
{
    static mounted m;
    rgm_volume *v = &m.volume;
    rgm_file island, directory, file, again;
    rgm_name last;

    CHECK(open_path(game, 0, LOG_DIRECTORY, &island) == RGM_OK);
    CHECK(try_mount(&m, d, 1) == RGM_OK && !v->log_parent && !routed(v, 0, LOG_PATH));
    CHECK(open_path(v, 0, LOG_DIRECTORY, &directory) == RGM_OK && directory.kind == RGM_DIRECTORY);
    if (open_path(v, 0, LOG_PATH, &file) == RGM_OK) CHECK(rgm_remove(v, file.slot) == RGM_OK);

    /* Create through one spelling; the stored name is always the fixed one. */
    CHECK(open_log(game, v, 0, "GAME\\levels\\ISLAND\\BENCHMARK_GPU.LOG", &file, &last) == RGM_NOT_FOUND);
    CHECK(last.parent == directory.slot);
    CHECK(rgm_create(v, last.parent, last.name, last.length, RGM_FILE, &file) == RGM_OK && slot_is(v, LOG_NAME));
    CHECK(rgm_write(v, &file, 0, "one\n", 4) == RGM_OK && rgm_write(v, &file, file.size, "two\n", 4) == RGM_OK);
    CHECK(log_is(v, &file, "one\ntwo\n"));

    /* A relative alias, another spelling and the direct path share the slot. */
    CHECK(open_log(game, v, island.slot, "Benchmark_gpu.log", &again, &last) == RGM_OK && again.slot == file.slot);
    CHECK(log_is(v, &again, "one\ntwo\n"));
    CHECK(open_path(v, 0, LOG_PATH, &again) == RGM_OK && again.slot == file.slot);
    CHECK(open_log(game, v, island.slot, "benchmark_cpu.log", &again, &last) == RGM_READ_ONLY);
    CHECK(rgm_sync(v) == RGM_OK);
    unmount(&m);

    CHECK(try_mount(&m, d, 1) == RGM_OK);
    CHECK(open_log(game, v, 0, LOG_PATH, &file, &last) == RGM_OK && log_is(v, &file, "one\ntwo\n"));
    CHECK(rgm_write(v, &file, 0, "ONE", 3) == RGM_OK && log_is(v, &file, "ONE\ntwo\n"));
    CHECK(rgm_resize(v, &file, 4) == RGM_OK && log_is(v, &file, "ONE\n"));
    CHECK(rgm_resize(v, &file, 0) == RGM_OK && !file.size && !file.sectors);
    CHECK(rgm_write(v, &file, 0, "fresh", 5) == RGM_OK && rgm_sync(v) == RGM_OK);
    unmount(&m);

    CHECK(try_mount(&m, d, 1) == RGM_OK);
    CHECK(open_log(game, v, 0, LOG_PATH, &file, &last) == RGM_OK && log_is(v, &file, "fresh"));
    CHECK(count_named(v, directory.slot, LOG_NAME, RGM_FILE) == 1);
    unmount(&m);
}

int main(int argc, char **argv)
{
    static disk profile, install;
    static mounted game;
    struct stat info;
    if (argc != 2) {
        fprintf(stderr, "usage: %s IMAGE\n", argv[0]);
        return 2;
    }
    int fd = open(argv[1], O_RDWR);
    if (fd < 0 || fstat(fd, &info)) {
        perror(argv[1]);
        return 1;
    }
    CHECK(info.st_size / RGM_SECTOR > INSTALL_LBA && info.st_size / RGM_SECTOR <= 0xffffffffll);
    profile.fd = install.fd = fd;
    profile.base = PROFILE_LBA;
    profile.capacity = RGM_PROFILE_SECTORS;
    install.base = INSTALL_LBA;
    install.capacity = (rgm_u32)(info.st_size / RGM_SECTOR) - INSTALL_LBA;

    /* The private files and disk B follow the installation: use its exact sector count. */
    static rgm_u32 header[RGM_SECTOR / 4];
    CHECK(disk_transfer(&install, 0, 0, 1, header) == RGM_OK && !memcmp(header, "RBTGAME1", 8));
    CHECK(header[4] && header[4] <= install.capacity);
    install.capacity = header[4];

    CHECK(try_mount(&game, &install, 0) == RGM_OK);
    test_install(&game.volume, &install);
    /* The installation stays mounted, unchanged, across profile remounts. */
    test_profile(&profile);
    test_install(&game.volume, &install);
    test_malformed(&profile, &install);
    test_policy(&install);
    unmount(&game);
    CHECK(try_mount(&game, &install, 0) == RGM_OK);
    test_log(&game.volume, &profile);
    test_install(&game.volume, &install);
    unmount(&game);
    CHECK(!close(fd));
    puts("NT game media: PASS");
    return 0;
}
