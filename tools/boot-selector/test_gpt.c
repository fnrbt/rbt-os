// Host harness for the selector's own check_gpt(); driven by scripts/storage/test_generation_gpt.py.
//
//   test_gpt DISK_MIB < first-34-sectors
//
// Exits 0 if the GPT is accepted, 1 if it is rejected and 2 on a harness error.
// Build with -ffunction-sections and --gc-sections: that drops efi_main and with it
// the only users of rbt_sha256.
#include "selector.c"

#include <stdio.h>
#include <zlib.h>

enum { IMAGE_SECTORS = 2 + ENTRY_SECTORS, MEDIA = 7 }; // Protective MBR, header, entries.

static uint8_t image[IMAGE_SECTORS * SECTOR];
static uint8_t pages[SCRATCH_PAGES * PAGE] __attribute__((aligned(PAGE)));

static Status EFIAPI read_image(BlockIo *self, uint32_t media, uint64_t lba, uint64_t size,
                                void *to) {
    if (self != disk || media != MEDIA || size % SECTOR || lba > IMAGE_SECTORS ||
        size / SECTOR > IMAGE_SECTORS - lba)
        return EFI_ERR(2);
    memcpy(to, image + lba * SECTOR, size);
    return 0;
}

static Status EFIAPI zlib_crc32(void *data, uint64_t size, uint32_t *crc) {
    *crc = (uint32_t)crc32(0, data, (uInt)size);
    return 0;
}

int main(int argc, char **argv) {
    unsigned mib;
    char extra;
    if (argc != 2 || sscanf(argv[1], "%u%c", &mib, &extra) != 1 ||
        fread(image, 1, sizeof image, stdin) != sizeof image || getchar() != EOF) {
        fputs("usage: test_gpt DISK_MIB < first-34-sectors\n", stderr);
        return 2;
    }

    // Same exact-size selection as find_disk().
    for (size_t i = 0; i < sizeof geometries / sizeof geometries[0]; i++) {
        if (geometries[i].disk_mib != mib) continue;
        disk_sectors = (uint64_t)mib * MIB_SECTORS;
        layout = geometries[i].partitions;
    }
    if (!disk_sectors) {
        fprintf(stderr, "test_gpt: selector.c has no %u MiB geometry\n", mib);
        return 2;
    }

    static BlockIo block_io = {.ReadBlocks = read_image}; // No write or flush.
    static BootServices services = {.CalculateCrc32 = zlib_crc32};
    serial_ok = 0; // No port I/O in user space.
    bs = &services;
    disk = &block_io;
    media_id = MEDIA;
    scratch = pages;
    memcpy(esp_guid, image + 2 * SECTOR + 16, 16); // As if booted from entry 1.
    return check_gpt() ? 0 : 1;
}
