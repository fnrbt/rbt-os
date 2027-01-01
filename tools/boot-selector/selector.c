// UEFI x64 A/B boot selector.
//
// Trust model: the local disk (ESP and boot records) is trusted, and the enrolled
// OS admits signed remote material. The selector validates everything it reads,
// touches only the disk it was loaded from, and writes only the two boot records.
//
// A trial is marked "tried" durably before it starts. The guest infers that it is
// the trial from that phase, so Good starts only once a stable record is durable.
#include <stddef.h>
#include <stdint.h>

#define EFIAPI __attribute__((ms_abi))
#define EFI_ERR(n) (0x8000000000000000ull | (n))
#define EFI_LOAD_ERROR EFI_ERR(1)
#define EFI_ABORTED EFI_ERR(21)

typedef uint64_t Status;
typedef void *Handle;

typedef struct { uint32_t a; uint16_t b, c; uint8_t d[8]; } Guid;

typedef struct {
    uint32_t MediaId;
    uint8_t RemovableMedia, MediaPresent, LogicalPartition, ReadOnly, WriteCaching;
    uint32_t BlockSize, IoAlign;
    uint64_t LastBlock;
} BlockIoMedia;

typedef struct BlockIo BlockIo;
struct BlockIo {
    uint64_t Revision;
    BlockIoMedia *Media;
    void *Reset;
    Status(EFIAPI *ReadBlocks)(BlockIo *, uint32_t media, uint64_t lba, uint64_t size, void *);
    Status(EFIAPI *WriteBlocks)(BlockIo *, uint32_t media, uint64_t lba, uint64_t size, void *);
    Status(EFIAPI *FlushBlocks)(BlockIo *);
};

typedef struct {
    uint32_t Revision;
    Handle ParentHandle;
    void *SystemTable;
    Handle DeviceHandle;
} LoadedImage; // Leading fields only.

typedef struct {
    uint8_t Hdr[24];
    void *Tpl[2];
    Status(EFIAPI *AllocatePages)(uint32_t type, uint32_t memory, uint64_t pages, uint64_t *address);
    Status(EFIAPI *FreePages)(uint64_t address, uint64_t pages);
    void *MemoryAndEvents[12];
    Status(EFIAPI *HandleProtocol)(Handle, const Guid *, void **);
    void *Lookup[3];
    Status(EFIAPI *LocateDevicePath)(const Guid *, uint8_t **path, Handle *);
    void *InstallConfigurationTable;
    Status(EFIAPI *LoadImage)(uint8_t policy, Handle parent, void *path, void *source,
                              uint64_t size, Handle *image);
    Status(EFIAPI *StartImage)(Handle, uint64_t *exit_size, uint16_t **exit_data);
    void *Exit;
    Status(EFIAPI *UnloadImage)(Handle);
    void *Services[14];
    Status(EFIAPI *CalculateCrc32)(void *, uint64_t size, uint32_t *crc);
} BootServices; // Leading fields only.

typedef struct {
    uint8_t Hdr[24];
    void *FirmwareVendor;
    uint32_t FirmwareRevision;
    void *Consoles[6];
    void *RuntimeServices;
    BootServices *BootServices;
} SystemTable; // Leading fields only.

#define OFFSET(type, field, value) \
    _Static_assert(offsetof(type, field) == (value), #type "." #field)
_Static_assert(sizeof(void *) == 8 && sizeof(Guid) == 16, "UEFI x64 types");
OFFSET(BlockIoMedia, MediaPresent, 5);
OFFSET(BlockIoMedia, LogicalPartition, 6);
OFFSET(BlockIoMedia, BlockSize, 12);
OFFSET(BlockIoMedia, IoAlign, 16);
OFFSET(BlockIoMedia, LastBlock, 24);
OFFSET(BlockIo, Media, 8);
OFFSET(BlockIo, ReadBlocks, 24);
OFFSET(BlockIo, WriteBlocks, 32);
OFFSET(BlockIo, FlushBlocks, 40);
OFFSET(LoadedImage, DeviceHandle, 24);
OFFSET(BootServices, AllocatePages, 40);
OFFSET(BootServices, FreePages, 48);
OFFSET(BootServices, HandleProtocol, 152);
OFFSET(BootServices, LocateDevicePath, 184);
OFFSET(BootServices, LoadImage, 200);
OFFSET(BootServices, StartImage, 208);
OFFSET(BootServices, UnloadImage, 224);
OFFSET(BootServices, CalculateCrc32, 344);
OFFSET(SystemTable, BootServices, 96);

static const Guid loaded_image_guid =
    {0x5b1b31a1, 0x9562, 0x11d2, {0x8e, 0x3f, 0x00, 0xa0, 0xc9, 0x69, 0x72, 0x3b}};
static const Guid device_path_guid =
    {0x09576e91, 0x6d3f, 0x11d2, {0x8e, 0x39, 0x00, 0xa0, 0xc9, 0x69, 0x72, 0x3b}};
static const Guid block_io_guid =
    {0x964e5b21, 0x6459, 0x11d2, {0x8e, 0x39, 0x00, 0xa0, 0xc9, 0x69, 0x72, 0x3b}};

// hash.zig: Zig std.crypto.
void rbt_sha256(const uint8_t *data, size_t len, uint8_t *out);

// The compilers may emit calls to these even in freestanding code.
void *memcpy(void *to, const void *from, size_t n) {
    void *result = to;
    __asm__ volatile("rep movsb" : "+D"(to), "+S"(from), "+c"(n) : : "memory");
    return result;
}

void *memset(void *to, int value, size_t n) {
    void *result = to;
    __asm__ volatile("rep stosb" : "+D"(to), "+c"(n) : "a"((uint8_t)value) : "memory");
    return result;
}

void *memmove(void *to, const void *from, size_t n) {
    if ((uintptr_t)to - (uintptr_t)from >= n) return memcpy(to, from, n);
    volatile uint8_t *d = to;
    const uint8_t *s = from;
    while (n--) d[n] = s[n];
    return to;
}

int memcmp(const void *left, const void *right, size_t n) {
    const uint8_t *a = left, *b = right;
    for (; n; n--, a++, b++)
        if (*a != *b) return *a < *b ? -1 : 1;
    return 0;
}

enum {
    SECTOR = 512,
    PAGE = 4096,
    MIB_SECTORS = 2048,
    MAX_TRANSFER_SECTORS = 256, // 128 KiB, conservative for firmware disk drivers.
    SCRATCH_PAGES = 5,          // GPT header plus 32 entry sectors.

    ENTRY_SIZE = 128,
    ENTRY_COUNT = 128,
    ENTRY_SECTORS = ENTRY_SIZE * ENTRY_COUNT / SECTOR,
    PARTITIONS = 7,

    SEQUENCE = 8,
    HIGHWATER = 16,
    GOOD = 24,
    PHASE = 25,
    SLOTS = 32,
    SLOT_SIZE = 80,
    SLOTS_END = SLOTS + 2 * SLOT_SIZE,
    RECORD_HASH = 480,
    SLOT_LENGTH = 8,
    SLOT_DIGEST = 16,
    SLOT_CLOSURE = 48,

    STABLE = 0,
    PENDING = 1,
    TRIED = 2,
};
#define MAX_IMAGE (256ull << 20)

_Static_assert((1 + ENTRY_SECTORS) * SECTOR <= SCRATCH_PAGES * PAGE, "scratch holds GPT");
_Static_assert(SLOTS_END == 192, "record layout");

static const uint8_t esp_type[16] = {0x28, 0x73, 0x2a, 0xc1, 0x1f, 0xf8, 0xd2, 0x11,
                                     0xba, 0x4b, 0x00, 0xa0, 0xc9, 0x3e, 0xc9, 0x3b};
static const uint8_t data_type[16] = {0xa2, 0xa0, 0xd0, 0xeb, 0xe5, 0xb9, 0x33, 0x44,
                                      0x87, 0xc0, 0x68, 0xb6, 0xb7, 0x26, 0x99, 0xc7};
// 31425041-4252-4B54-8169-532B48613337
static const uint8_t app_type[16] = {0x41, 0x50, 0x42, 0x31, 0x52, 0x42, 0x54, 0x4b,
                                     0x81, 0x69, 0x53, 0x2b, 0x48, 0x61, 0x33, 0x37};
// 5E0C7A31-6D2F-4C83-9A17-3B64F1D20E5C
static const uint8_t package_type[16] = {0x31, 0x7a, 0x0c, 0x5e, 0x2f, 0x6d, 0x83, 0x4c,
                                         0x9a, 0x17, 0x3b, 0x64, 0xf1, 0xd2, 0x0e, 0x5c};

// Extent in MiB. A NULL type accepts any nonzero type GUID.
typedef struct { uint16_t start, end; const char *label; const uint8_t *type; } Partition;

#define COMMON_PARTITIONS \
    {1, 65, NULL, esp_type}, /* ESP: its label is not part of the contract. */ \
    {65, 66, "RBT-BOOT", data_type}, \
    {66, 322, "RBT-A", data_type}, \
    {322, 578, "RBT-B", data_type}

// The exact disk size selects one complete layout; they are never mixed.
static const struct { uint16_t disk_mib; Partition partitions[PARTITIONS]; } geometries[] = {
    {963, {COMMON_PARTITIONS, {578, 642, "FSCPKG-BLOCKS", NULL},
           {642, 898, "FSCAPP-BLOCKS", NULL}, {898, 962, "FSCPKG-BLOCKS-B", NULL}}},
    // Legacy disks with a 16 MiB app pool.
    {723, {COMMON_PARTITIONS, {578, 642, "FSCPKG-BLOCKS", NULL},
           {642, 658, "FSCAPP-BLOCKS", NULL}, {658, 722, "FSCPKG-BLOCKS-B", NULL}}},
    // Version 2: one package store shared by both slots. Every type is checked.
    {2435, {COMMON_PARTITIONS, {578, 642, "RBT-STATE", data_type},
            {642, 898, "FSCAPP-BLOCKS", app_type}, {898, 2434, "RBT-CAS", package_type}}},
};

static BootServices *bs;
static BlockIo *disk;
static uint32_t media_id;
static uint64_t disk_sectors;      // Set from the parent disk's exact size.
static const Partition *layout = geometries[0].partitions; // Used when fixed_layout != 0.
static int fixed_layout = 0;       // 1 for exact 723/963/2435 MiB single-OS disks; 0 for relocatable dual-boot.
static uint32_t esp_part_num;      // 1-based GPT partition number of the ESP we came from.
static uint64_t esp_start_lba;
static uint64_t esp_size_lba;
static uint64_t boot_lba;          // Start LBA of RBT-BOOT.
static uint64_t slot_lba[2];       // Start LBAs of RBT-A and RBT-B.
static uint64_t slot_sectors[2];   // Sector lengths of RBT-A and RBT-B.
static uint64_t log_lba;           // Optional RBT-LOG partition start LBA (sector 0 breadcrumb).
static int has_log_part = 0;
static uint8_t *scratch;           // Page aligned; every small transfer goes through it.
static uint8_t *esp_path;          // Firmware-owned path of the ESP we came from.
static uint8_t esp_guid[16];       // From that path's hard-drive node.
static uint8_t parent_path[PAGE] __attribute__((aligned(8)));
static uint8_t current[SECTOR];    // Newest durable boot record.
static uint8_t next[SECTOR];
static uint8_t boot_log_sec[SECTOR];
static size_t boot_log_len = 0;

static void boot_log_append(char c) {
    if (boot_log_len == 0) {
        const char *hdr = "RBTLOG01\n";
        while (*hdr && boot_log_len < SECTOR) boot_log_sec[boot_log_len++] = (uint8_t)*hdr++;
    }
    if (c != '\r' && boot_log_len < SECTOR)
        boot_log_sec[boot_log_len++] = (uint8_t)c;
}

static void boot_log_flush(void) {
    if (!has_log_part || !disk || !scratch || boot_log_len == 0) return;
    memset(scratch, 0, SECTOR);
    memcpy(scratch, boot_log_sec, boot_log_len);
    if (!disk->WriteBlocks(disk, media_id, log_lba, SECTOR, scratch))
        disk->FlushBlocks(disk);
}

// ---- COM1 diagnostics ----

static int serial_ok = 1;

static void put_char(char c) {
    boot_log_append(c);
    enum { COM1 = 0x3f8 };
    if (!serial_ok) return;
    for (uint32_t tries = 0; tries < 100000; tries++) {
        uint8_t status;
        __asm__ volatile("inb %1, %0" : "=a"(status) : "d"((uint16_t)(COM1 + 5)));
        if (status & 0x20) {
            __asm__ volatile("outb %0, %1" : : "a"((uint8_t)c), "d"((uint16_t)COM1));
            return;
        }
    }
    serial_ok = 0; // Pay for a stuck port once.
}

static void text(const char *s) {
    while (*s) put_char(*s++);
}

static void line(const char *s) {
    text("RBT-SELECTOR: ");
    text(s);
    text("\r\n");
}

static void line_hex(const char *s, uint64_t value) {
    text("RBT-SELECTOR: ");
    text(s);
    text("0x");
    for (int shift = 60; shift >= 0; shift -= 4) put_char("0123456789abcdef"[(value >> shift) & 15]);
    text("\r\n");
}

static int fail(const char *s) {
    text("RBT-SELECTOR: FAIL ");
    text(s);
    text("\r\n");
    boot_log_flush();
    return 0;
}

// ---- Bytes and sectors ----

static uint64_t get(const uint8_t *p, unsigned bytes) {
    uint64_t value = 0;
    while (bytes--) value = value << 8 | p[bytes];
    return value;
}

static void put64(uint8_t *p, uint64_t value) {
    for (int i = 0; i < 8; i++) p[i] = (uint8_t)(value >> (8 * i));
}

static int is_zero(const uint8_t *p, size_t n) {
    while (n--)
        if (*p++) return 0;
    return 1;
}

static int read_sectors(uint64_t lba, uint64_t count, uint8_t *to) {
    while (count) {
        uint64_t n = count < MAX_TRANSFER_SECTORS ? count : MAX_TRANSFER_SECTORS;
        Status status = disk->ReadBlocks(disk, media_id, lba, n * SECTOR, to);
        if (status) {
            line_hex("disk read status=", status);
            return fail("disk read");
        }
        lba += n;
        count -= n;
        to += n * SECTOR;
    }
    return 1;
}

// ---- Our own disk ----

static int find_disk(Handle esp) {
    if (!esp || bs->HandleProtocol(esp, &device_path_guid, (void **)&esp_path) || !esp_path)
        return fail("ESP device path missing");

    // Walk to the end node, keeping room for an end node in parent_path.
    size_t at = 0, last = 0;
    while (esp_path[at] != 0x7f) {
        size_t len = get(esp_path + at + 2, 2);
        if (len < 4 || len > sizeof parent_path - 4 - at) return fail("ESP device path malformed");
        last = at;
        at += len;
    }
    if (esp_path[at + 1] != 0xff || get(esp_path + at + 2, 2) != 4)
        return fail("ESP device path malformed");

    const uint8_t *hd = esp_path + last;
    if (last == 0 || at - last != 42 || hd[0] != 4 || hd[1] != 1 || hd[40] != 2 || hd[41] != 2)
        return fail("not loaded from a GPT ESP");
    esp_part_num = (uint32_t)get(hd + 4, 4);
    esp_start_lba = get(hd + 8, 8);
    esp_size_lba = get(hd + 16, 8);
    if (esp_part_num < 1 || esp_part_num > ENTRY_COUNT || esp_size_lba == 0)
        return fail("not loaded from a valid GPT ESP");
    memcpy(esp_guid, hd + 24, 16);

    static const uint8_t end_node[4] = {0x7f, 0xff, 4, 0};
    memcpy(parent_path, esp_path, last);
    memcpy(parent_path + last, end_node, 4);
    uint8_t *remaining = parent_path;
    Handle parent = NULL;
    if (bs->LocateDevicePath(&block_io_guid, &remaining, &parent) ||
        remaining != parent_path + last)
        return fail("parent disk not found");
    if (bs->HandleProtocol(parent, &block_io_guid, (void **)&disk) || !disk || !disk->Media)
        return fail("parent disk has no Block IO");

    const BlockIoMedia *media = disk->Media;
    if (!media->MediaPresent || media->LogicalPartition || media->BlockSize != SECTOR ||
        media->LastBlock < 2 + ENTRY_SECTORS + 34 || media->IoAlign > PAGE ||
        (media->IoAlign & (media->IoAlign - 1)))
        return fail("parent disk geometry");

    fixed_layout = 0;
    disk_sectors = 0;
    for (size_t i = 0; i < sizeof geometries / sizeof geometries[0]; i++) {
        uint64_t sectors = (uint64_t)geometries[i].disk_mib * MIB_SECTORS;
        if (media->LastBlock != sectors - 1) continue;
        if (esp_part_num != 1 ||
            esp_start_lba != (uint64_t)geometries[i].partitions[0].start * MIB_SECTORS ||
            esp_size_lba !=
                (uint64_t)(geometries[i].partitions[0].end - geometries[i].partitions[0].start) *
                    MIB_SECTORS)
            return fail("not loaded from the expected GPT ESP");
        disk_sectors = sectors;
        layout = geometries[i].partitions;
        fixed_layout = 1;
        boot_lba = (uint64_t)layout[1].start * MIB_SECTORS;
        slot_lba[0] = (uint64_t)layout[2].start * MIB_SECTORS;
        slot_sectors[0] = (uint64_t)(layout[2].end - layout[2].start) * MIB_SECTORS;
        slot_lba[1] = (uint64_t)layout[3].start * MIB_SECTORS;
        slot_sectors[1] = (uint64_t)(layout[3].end - layout[3].start) * MIB_SECTORS;
    }
    if (!fixed_layout) {
        disk_sectors = media->LastBlock + 1;
        if (esp_start_lba > disk_sectors || esp_size_lba > disk_sectors - esp_start_lba)
            return fail("ESP geometry exceeds disk");
    }
    media_id = media->MediaId;
    return 1;
}

static int label_is(const uint8_t *name, const char *want) {
    for (int i = 0; i < 36; i++) {
        uint8_t c = *want ? (uint8_t)*want++ : 0;
        if (get(name + 2 * i, 2) != c) return 0;
    }
    return 1;
}

static int check_gpt(void) {
    uint8_t *header = scratch, *entries = scratch + SECTOR;
    if (!read_sectors(1, 1 + ENTRY_SECTORS, scratch)) return 0;

    if (memcmp(header, "EFI PART", 8) || get(header + 8, 4) != 0x10000 ||
        get(header + 12, 4) != 92 || get(header + 20, 4) != 0)
        return fail("GPT header format");
    uint32_t expected = (uint32_t)get(header + 16, 4), actual = 0;
    memset(header + 16, 0, 4);
    if (bs->CalculateCrc32(header, 92, &actual) || actual != expected)
        return fail("GPT header CRC");

    uint64_t first = get(header + 40, 8), last = get(header + 48, 8);
    if (get(header + 24, 8) != 1 || get(header + 32, 8) != disk_sectors - 1 ||
        first < 2 + ENTRY_SECTORS || last > disk_sectors - 2 - ENTRY_SECTORS || first > last ||
        is_zero(header + 56, 16) || get(header + 72, 8) != 2 ||
        get(header + 80, 4) != ENTRY_COUNT || get(header + 84, 4) != ENTRY_SIZE)
        return fail("GPT header geometry");
    if (bs->CalculateCrc32(entries, ENTRY_COUNT * ENTRY_SIZE, &actual) ||
        actual != get(header + 88, 4))
        return fail("GPT entries CRC");

    if (fixed_layout) {
        if (first > (uint64_t)layout[0].start * MIB_SECTORS ||
            last < (uint64_t)layout[PARTITIONS - 1].end * MIB_SECTORS - 1)
            return fail("GPT header geometry");
        for (int i = 0; i < ENTRY_COUNT; i++) {
            const uint8_t *entry = entries + i * ENTRY_SIZE;
            if (i >= PARTITIONS) {
                if (!is_zero(entry, 16)) return fail("unexpected GPT partition");
                continue;
            }
            // The fixed extents are disjoint, so matching them also excludes overlap.
            if (get(entry + 32, 8) != (uint64_t)layout[i].start * MIB_SECTORS ||
                get(entry + 40, 8) != (uint64_t)layout[i].end * MIB_SECTORS - 1)
                return fail("GPT partition geometry");
            if (is_zero(entry, 16) || (layout[i].type && memcmp(entry, layout[i].type, 16)))
                return fail("GPT partition type");
            if (layout[i].label && !label_is(entry + 56, layout[i].label))
                return fail("GPT partition label");
            if (is_zero(entry + 16, 16)) return fail("GPT partition GUID");
            for (int j = 0; j < i; j++)
                if (!memcmp(entry + 16, entries + j * ENTRY_SIZE + 16, 16))
                    return fail("duplicate GPT partition GUID");
        }
        if (memcmp(entries + 16, esp_guid, 16)) return fail("ESP GUID differs from boot path");
        return 1;
    }

    // Relocatable dual-boot mode: discover RBT-BOOT, RBT-A, RBT-B by GPT type & label
    // anywhere on our parent disk while verifying bounds, unique GUIDs, and non-overlap
    // across all active partitions (e.g. coexisting with LVM or other OS partitions).
    int found_esp = 0, found_boot = 0, found_a = 0, found_b = 0;
    for (int i = 0; i < ENTRY_COUNT; i++) {
        const uint8_t *entry = entries + i * ENTRY_SIZE;
        if (is_zero(entry, 16)) continue;
        uint64_t p_first = get(entry + 32, 8), p_last = get(entry + 40, 8);
        if (p_first < first || p_last > last || p_first > p_last)
            return fail("GPT partition bounds");
        if (is_zero(entry + 16, 16)) return fail("GPT partition GUID");
        for (int j = 0; j < i; j++) {
            const uint8_t *other = entries + j * ENTRY_SIZE;
            if (is_zero(other, 16)) continue;
            if (!memcmp(entry + 16, other + 16, 16))
                return fail("duplicate GPT partition GUID");
            uint64_t o_first = get(other + 32, 8), o_last = get(other + 40, 8);
            if (!(p_last < o_first || p_first > o_last))
                return fail("overlapping GPT partitions");
        }
        uint64_t p_size = p_last - p_first + 1;
        if ((uint32_t)(i + 1) == esp_part_num) {
            if (memcmp(entry, esp_type, 16) || memcmp(entry + 16, esp_guid, 16) ||
                p_first != esp_start_lba || p_size != esp_size_lba)
                return fail("ESP entry differs from boot path");
            found_esp = 1;
        }
        if (!memcmp(entry, data_type, 16)) {
            if (label_is(entry + 56, "RBT-BOOT")) {
                if (found_boot || p_size < 16) return fail("invalid RBT-BOOT partition");
                boot_lba = p_first;
                found_boot = 1;
            } else if (label_is(entry + 56, "RBT-A")) {
                if (found_a || p_size < MIB_SECTORS) return fail("invalid RBT-A partition");
                slot_lba[0] = p_first;
                slot_sectors[0] = p_size;
                found_a = 1;
            } else if (label_is(entry + 56, "RBT-B")) {
                if (found_b || p_size < MIB_SECTORS) return fail("invalid RBT-B partition");
                slot_lba[1] = p_first;
                slot_sectors[1] = p_size;
                found_b = 1;
            } else if (label_is(entry + 56, "RBT-LOG")) {
                if (!has_log_part && p_size >= 16) {
                    log_lba = p_first;
                    has_log_part = 1;
                }
            }
        }
    }
    if (!found_esp) return fail("ESP entry missing");
    if (!found_boot) return fail("RBT-BOOT partition missing");
    if (!found_a || !found_b) return fail("RBT-A/RBT-B partition missing");
    line_hex("relocatable boot_lba=", boot_lba);
    if (has_log_part) line_hex("relocatable log_lba=", log_lba);
    return 1;
}

// ---- Boot records ----

static int positive(uint64_t value) {
    return value >= 1 && value <= INT64_MAX;
}

// Odd sequences live in relative sector 0, even ones in sector 8.
static unsigned record_sector(uint64_t sequence) {
    return sequence & 1 ? 0 : 8;
}

static uint8_t *slot_of(uint8_t *record, unsigned slot) {
    return record + SLOTS + slot * SLOT_SIZE;
}

static int slot_valid(const uint8_t *slot, uint64_t highwater) {
    uint64_t generation = get(slot, 8), length = get(slot + SLOT_LENGTH, 8);
    return positive(generation) && generation <= highwater &&
           length >= 1 && length <= MAX_IMAGE && !is_zero(slot + SLOT_DIGEST, 32) &&
           (generation == 1 || !is_zero(slot + SLOT_CLOSURE, 32));
}

static int record_valid(uint8_t *r, unsigned sector) {
    uint8_t digest[32];
    if (memcmp(r, "RBTBOOT1", 8)) return 0;
    rbt_sha256(r, RECORD_HASH, digest);
    if (memcmp(digest, r + RECORD_HASH, 32)) return 0;

    uint64_t sequence = get(r + SEQUENCE, 8), highwater = get(r + HIGHWATER, 8);
    if (!positive(sequence) || record_sector(sequence) != sector || !positive(highwater) ||
        r[GOOD] > 1 || r[PHASE] > TRIED || !is_zero(r + PHASE + 1, SLOTS - PHASE - 1) ||
        !is_zero(r + SLOTS_END, RECORD_HASH - SLOTS_END))
        return 0;

    const uint8_t *good = slot_of(r, r[GOOD]), *other = slot_of(r, r[GOOD] ^ 1u);
    if (!slot_valid(good, highwater)) return 0;
    if (is_zero(other, SLOT_SIZE)) return r[PHASE] == STABLE;
    return slot_valid(other, highwater) && get(good, 8) != get(other, 8);
}

// Leaves relative sectors 0..8 in scratch and returns the newest valid record.
// Torn bytes in one copy are tolerated; an I/O error is not.
static uint8_t *read_newest(void) {
    if (!read_sectors(boot_lba, 9, scratch)) return NULL;
    uint8_t *odd = scratch, *even = scratch + 8 * SECTOR;
    int odd_ok = record_valid(odd, 0), even_ok = record_valid(even, 8);
    if (!odd_ok) line("record sector 0 invalid");
    if (!even_ok) line("record sector 8 invalid");
    if (odd_ok && even_ok)
        return get(odd + SEQUENCE, 8) > get(even + SEQUENCE, 8) ? odd : even;
    if (odd_ok || even_ok) return odd_ok ? odd : even;
    fail("no valid boot record");
    return NULL;
}

// Durably replaces the older copy with `next`, then makes it current.
static int commit_next(void) {
    // A returned trial had full boot services; never overwrite a state we did not read.
    uint8_t *newest = read_newest();
    if (!newest) return 0;
    if (memcmp(newest, current, SECTOR)) return fail("boot record changed unexpectedly");

    uint64_t sequence = get(current + SEQUENCE, 8);
    if (sequence >= INT64_MAX) return fail("boot record sequence exhausted");
    sequence++;
    unsigned sector = record_sector(sequence);
    put64(next + SEQUENCE, sequence);
    rbt_sha256(next, RECORD_HASH, next + RECORD_HASH);
    if (!record_valid(next, sector)) return fail("refusing to write invalid boot record");

    memcpy(scratch, next, SECTOR);
    Status status = disk->WriteBlocks(
        disk, media_id, boot_lba + sector, SECTOR, scratch);
    if (!status) status = disk->FlushBlocks(disk);
    if (status) {
        line_hex("boot record write status=", status);
        return fail("boot record write");
    }

    newest = read_newest();
    if (!newest) return 0;
    if (memcmp(newest, next, SECTOR) ||
        memcmp(scratch + (sector ^ 8) * SECTOR, current, SECTOR))
        return fail("boot record readback");
    memcpy(current, next, SECTOR);
    line_hex(current[PHASE] == TRIED ? "durable tried seq=" : "durable stable seq=", sequence);
    return 1;
}

// ---- Images ----

// Returns only if the slot could not be started or its image came back.
static void launch(Handle self, unsigned slot) {
    const uint8_t *descriptor = slot_of(current, slot);
    uint64_t length = get(descriptor + SLOT_LENGTH, 8);
    uint64_t need_sectors = (length + SECTOR - 1) / SECTOR;
    if (need_sectors > slot_sectors[slot]) {
        fail("image exceeds slot partition");
        return;
    }
    uint64_t pages = (length + PAGE - 1) / PAGE, address = 0;
    line_hex(slot ? "loading slot B generation=" : "loading slot A generation=",
             get(descriptor, 8));

    Status status = bs->AllocatePages(0 /* any */, 2 /* EfiLoaderData */, pages, &address);
    if (status) {
        line_hex("image allocation status=", status);
        return;
    }
    // Whole sectors fit in the page-rounded buffer; only `length` bytes are used.
    uint8_t *source = (uint8_t *)(uintptr_t)address;
    Handle child = NULL;
    int verified = read_sectors(slot_lba[slot], need_sectors, source);
    if (verified) {
        uint8_t digest[32];
        rbt_sha256(source, length, digest);
        if (memcmp(digest, descriptor + SLOT_DIGEST, 32)) verified = fail("image digest");
    }
    // The ESP path gives the child the same DeviceHandle that we were given.
    if (verified) status = bs->LoadImage(0, self, esp_path, source, length, &child);
    bs->FreePages(address, pages); // LoadImage made its own copy.
    if (!verified) return;
    if (status || !child) {
        line_hex("LoadImage status=", status);
        if (child) bs->UnloadImage(child); // Loaded, but refused by security policy.
        return;
    }

    line(slot ? "starting slot B" : "starting slot A");
    boot_log_flush();
    status = bs->StartImage(child, NULL, NULL);
    line_hex("image returned status=", status);
    boot_log_flush();
}

static Status run(Handle self) {
    LoadedImage *loaded = NULL;
    if (bs->HandleProtocol(self, &loaded_image_guid, (void **)&loaded) || !loaded) {
        fail("LoadedImage missing");
        return EFI_ABORTED;
    }
    if (!find_disk(loaded->DeviceHandle) || !check_gpt()) return EFI_ABORTED;

    const uint8_t *newest = read_newest();
    if (!newest) return EFI_ABORTED;
    memcpy(current, newest, SECTOR);
    unsigned good = current[GOOD], trial = good ^ 1u, phase = current[PHASE];
    line_hex(phase == STABLE    ? "state stable seq="
             : phase == PENDING ? "state pending seq="
                                : "state tried seq=",
             get(current + SEQUENCE, 8));

    if (phase == PENDING) {
        memcpy(next, current, SECTOR);
        next[PHASE] = TRIED;
        if (!commit_next()) return EFI_ABORTED;
        launch(self, trial);
    }
    if (phase != STABLE) {
        line(trial ? "rejecting slot B" : "rejecting slot A");
        memcpy(next, current, SECTOR);
        next[PHASE] = STABLE;
        memset(slot_of(next, trial), 0, SLOT_SIZE);
        if (!commit_next()) return EFI_ABORTED;
    }
    launch(self, good);
    fail("good slot did not boot");
    return EFI_LOAD_ERROR;
}

Status EFIAPI efi_main(Handle self, SystemTable *system) {
    bs = system->BootServices;
    line("start");
    uint64_t address = 0;
    Status status = bs->AllocatePages(0 /* any */, 2 /* EfiLoaderData */, SCRATCH_PAGES, &address);
    if (status) {
        line_hex("scratch allocation status=", status);
        return status;
    }
    scratch = (uint8_t *)(uintptr_t)address;
    status = run(self);
    bs->FreePages(address, SCRATCH_PAGES);
    return status;
}
