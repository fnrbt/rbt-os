/* Exercise the CPU-visible Navi 22 apertures before amdgpu owns them. */
#include <stdint.h>
#include <stdio.h>
#include <fcntl.h>
#include <sys/mman.h>
#include <unistd.h>
#include <string.h>

enum { DISCOVERY_SIZE = 10 * 1024, TMR_FROM_END = 64 * 1024,
       BINARY_HEADER_SIZE = 60, IP_HEADER_SIZE = 80, HARVEST_SIZE = 8 + 32 * 4 };

static unsigned le16(const uint8_t *p)
{
    return p[0] | (unsigned)p[1] << 8;
}

static uint32_t le32(const uint8_t *p)
{
    return le16(p) | (uint32_t)le16(p + 2) << 16;
}

static unsigned checksum(const uint8_t *p, unsigned size)
{
    unsigned sum = 0;
    for (unsigned i = 0; i < size; i++)
        sum += p[i];
    return sum & 0xffff;
}

static int discovery_contains(unsigned limit, unsigned offset, unsigned size)
{
    return offset >= BINARY_HEADER_SIZE && offset <= limit && size <= limit - offset;
}

static int check_discovery(volatile uint32_t *r, uint32_t mib)
{
    uint8_t data[DISCOVERY_SIZE];
    /* amdgpu_discovery_read_binary_from_mem and amdgpu_device_mm_access:
       C2PMSG_33 indicates readiness, then read 10 KiB at VRAM end - 64 KiB. */
    if (!(r[0x16061] & 0x80000000u)) {
        puts("NAVI22 discovery not ready");
        return 1;
    }
    /* nv_need_reset_on_init: a ready discovery table must not imply PSP
       sOS is running. The first post-ROM probe must see a cold device. */
    uint32_t sos = r[0x16091];
    if (sos) {
        printf("NAVI22 discovery signalled a running PSP sOS: %08x\n", sos);
        return 1;
    }
    puts("NAVI22 discovery ready with PSP sOS cold");
    uint64_t pos = ((uint64_t)mib << 20) - TMR_FROM_END;
    uint32_t saved_index = r[0], saved_hi = r[6], hi = UINT32_MAX;
    for (unsigned i = 0; i < sizeof(data); i += 4, pos += 4) {
        r[0] = (uint32_t)pos | 0x80000000u;
        uint32_t next_hi = (uint32_t)(pos >> 31);
        if (hi != next_hi) {
            r[6] = next_hi;
            hi = next_hi;
        }
        uint32_t word = r[1];
        memcpy(data + i, &word, sizeof(word));
    }
    r[0] = saved_index;
    r[6] = saved_hi;

    /* discovery.h: binary/IP checksums plus the fixed-size HARV table. */
    unsigned size = le16(data + 10);
    unsigned ip = le16(data + 12);
    unsigned harvest = le16(data + 28);
    if (le32(data) != 0x28211407u || size < BINARY_HEADER_SIZE || size > sizeof(data) ||
        le16(data + 8) != checksum(data + 10, size - 10) ||
        !discovery_contains(size, ip, IP_HEADER_SIZE) || le32(data + ip) != 0x53445049u) {
        puts("NAVI22 discovery binary header or IP signature invalid");
        return 1;
    }
    unsigned ip_size = le16(data + ip + 6);
    if (ip_size < IP_HEADER_SIZE + 4 || !discovery_contains(size, ip, ip_size) ||
        le16(data + 14) != checksum(data + ip, ip_size)) {
        puts("NAVI22 discovery IP table bounds or checksum invalid");
        return 1;
    }
    const char *harvest_state = "absent";
    if (harvest) {
        if (!discovery_contains(size, harvest, HARVEST_SIZE) ||
            !(harvest + HARVEST_SIZE <= ip || harvest >= ip + ip_size) ||
            le32(data + harvest) != 0x56524148u ||
            le16(data + 30) != checksum(data + harvest, HARVEST_SIZE)) {
            puts("NAVI22 discovery harvest table bounds, signature or checksum invalid");
            return 1;
        }
        /* Zero in all 32 slots is the model's empty list, not a board fuse claim. */
        harvest_state = "empty";
        for (unsigned i = 8; i < HARVEST_SIZE; i++) {
            if (data[harvest + i]) {
                harvest_state = "present";
                break;
            }
        }
    }
    printf("NAVI22 VRAM discovery verified; harvest=%s\n", harvest_state);
    return 0;
}

static int check_bios_scratch(volatile uint32_t *r)
{
    /* sienna_cichlid_ip_offset.h + nbio_2_3_offset.h: segment 1,
       BIOS_SCRATCH_0..15. */
    volatile uint32_t *scratch = r + 0x14 + 0x38;
    uint32_t saved[16];
    const uint32_t acc_mode = 0x10, critical = 0x100, init_complete = 0x200;
    int ok = 1;

    for (unsigned int i = 0; i < 16; i++)
        saved[i] = scratch[i];
    for (unsigned int i = 0; i < 16; i++)
        scratch[i] = 0xa5a50010u | i;
    for (unsigned int i = 0; i < 16; i++) {
        uint32_t actual = scratch[i];
        if (actual != (0xa5a50010u | i)) {
            printf("NAVI22 BIOS_SCRATCH_%u FAIL read=%08x\n", i, actual);
            ok = 0;
        }
    }

    /* Linux amdgpu_atombios_scratch_regs_lock: lock then release without
       disturbing unrelated bits or asserting ASIC_INIT_COMPLETE in scratch 7. */
    scratch[6] = (scratch[6] | critical) & ~acc_mode;
    uint32_t locked = scratch[6];
    scratch[6] = (scratch[6] & ~critical) | acc_mode;
    uint32_t released = scratch[6];
    uint32_t posted = scratch[7] & init_complete;
    for (unsigned int i = 0; i < 16; i++)
        scratch[i] = saved[i];

    if (locked != 0xa5a50106u || released != 0xa5a50016u ||
        posted || (saved[7] & init_complete)) {
        printf("NAVI22 BIOS lock FAIL locked=%08x released=%08x scratch7=%08x\n",
               locked, released, saved[7]);
        return 1;
    }
    if (!ok)
        return 1;

    puts("NAVI22 BIOS scratch bank and lock transitions verified");
    return 0;
}

/* amdgpu_read_bios_from_rom first reads the 60-byte AMD signature header,
   then rewinds ROM_INDEX to stream header[2] * 512 bytes of legacy image.
   Write the raw stream only into the caller's digest pipe. */
static int emit_rom(volatile uint32_t *r)
{
    volatile uint32_t *index = r + 0x168e4, *data = r + 0x168e5;
    uint32_t saved = *index, header[15];
    int rc = 1;

    *index = 0;
    for (unsigned i = 0; i < sizeof(header) / sizeof(header[0]); i++)
        header[i] = *data;

    /* The optional host image is at most 1 MiB, so the last dword of the
       24-bit window is erased. The subsequent read must restart at zero. */
    *index = 0xfffffcu;
    if (*data != UINT32_MAX || *data != header[0]) {
        fputs("NAVI22 SMUIO ROM seek or wrap failed\n", stderr);
        goto out;
    }
    if (header[0] == UINT32_MAX) {
        for (unsigned i = 1; i < sizeof(header) / sizeof(header[0]); i++)
            if (header[i] != UINT32_MAX) {
                fputs("NAVI22 SMUIO ROM partial erased header\n", stderr);
                goto out;
            }
        if (fwrite(header, 1, sizeof(header), stdout) != sizeof(header) || fflush(stdout))
            goto out;
        fputs("NAVI22 SMUIO ROM erased\n", stderr);
    } else {
        const uint8_t *bytes = (const uint8_t *)header;
        unsigned size = 512u * bytes[2];
        if (le16(bytes) != 0xaa55 || !size || memcmp(bytes + 0x30, " 761295520", 10)) {
            fputs("NAVI22 SMUIO ROM AMD signature or length invalid\n", stderr);
            goto out;
        }
        *index = 0;
        uint32_t chunk[256];
        for (unsigned left = size; left;) {
            unsigned n = left < sizeof(chunk) ? left : sizeof(chunk);
            for (unsigned i = 0; i < n / sizeof(chunk[0]); i++)
                chunk[i] = *data;
            if (fwrite(chunk, 1, n, stdout) != n)
                goto out;
            left -= n;
        }
        if (fflush(stdout))
            goto out;
        fprintf(stderr, "NAVI22 SMUIO ROM legacy bytes=%u\n", size);
    }
    rc = 0;
out:
    *index = saved;
    return rc;
}

int main(int argc, char **argv)
{
    char path[256];
    int rom_only = argc == 3 && !strcmp(argv[2], "--rom");
    if (argc != 2 && !rom_only) return 2;
    snprintf(path, sizeof(path), "/sys/bus/pci/devices/%s/resource5", argv[1]);
    int mm = open(path, O_RDWR | O_SYNC);
    if (mm < 0) { perror("open PCI resource5"); return 1; }
    volatile uint32_t *r = mmap(0, 0x5B000, PROT_READ | PROT_WRITE, MAP_SHARED, mm, 0);
    if (r == MAP_FAILED) { perror("mmap PCI resource5"); return 1; }
    if (rom_only)
        return emit_rom(r);
    snprintf(path, sizeof(path), "/sys/bus/pci/devices/%s/resource0", argv[1]);
    int fb = open(path, O_RDWR | O_SYNC);
    if (fb < 0) { perror("open PCI resource0"); return 1; }
    volatile uint32_t *v = mmap(0, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fb, 0);
    if (v == MAP_FAILED) { perror("mmap PCI resource0"); return 1; }
    /* NBIO reports MiB; the GC framebuffer location is an inclusive range
       in 16 MiB units. BAR0 maps offset zero of this backing. */
    uint32_t mib = r[0xde3];
    uint32_t base = r[0x295c], top = r[0x295d], offset = r[0x2947];
    if (mib != 12288 || base != 0 || offset != 0 || top != mib / 16u - 1u) {
        printf("NAVI22 FB FAIL MiB=%u base=%x top=%x offset=%x\n", mib, base, top, offset);
        return 1;
    }
    uint32_t original = v[64], saved_index = r[0], saved_hi = r[6];
    v[64] = 0x1234abcdu;
    r[0] = 0x80000100u;
    r[6] = 0;
    uint32_t indirect = r[1];
    r[1] = 0x98765432u;
    uint32_t direct = v[64];
    v[64] = original;
    /* A different page above 4 GiB exercises MM_INDEX_HI and must not alias
       BAR0. Save/restore because local memory survives a function reset. */
    r[0] = 0x80000100u;
    r[6] = 2;
    uint32_t high_original = r[1];
    r[1] = 0x76543210u;
    uint32_t high = r[1];
    uint32_t low_during_high = v[64];
    r[1] = high_original;
    r[0] = saved_index;
    r[6] = saved_hi;
    if (indirect != 0x1234abcdu || direct != 0x98765432u ||
        high != 0x76543210u || low_during_high != original || v[64] != original) {
        printf("NAVI22 VRAM FAIL indirect=%08x direct=%08x high=%08x low=%08x\n",
               indirect, direct, high, low_during_high);
        return 1;
    }
    puts("NAVI22 VRAM BAR0/indirect coherent");
    if (check_bios_scratch(r))
        return 1;
    return check_discovery(r, mib);
}
