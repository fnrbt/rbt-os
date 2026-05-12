// fscp_sum: drive the LLVM-emitted sum-reduce kernel through our FSCP
// device from inside the Linux guest. Validates the end-to-end path for
// kernels using LDS + s_barrier + a SCC-driven uniform loop. Lane 0
// accumulates a[0..63] via LDS and writes the sum to c[0].

#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

#define FSCP_MAGIC          0x46534350u
#define FSCP_REG_MAGIC      0x00
#define FSCP_REG_VERSION    0x04
#define FSCP_REG_SHADER_OFF 0x10
#define FSCP_REG_SHADER_SZ  0x14
#define FSCP_REG_KERNARG    0x18
#define FSCP_REG_LANES      0x20
#define FSCP_REG_DISPATCH   0x40
#define FSCP_REG_STATUS     0x44
#define FSCP_REG_STEPS      0x4C
#define STATUS_DONE 1

#define BAR0_SIZE       (4u * 1024u * 1024u)
#define SHADER_OFFSET   0x01000
#define KERNARG_OFFSET  0x02000
#define A_OFFSET        0x010000
#define C_OFFSET        0x010100   // +256 (after the 64 a-values)

#define N_LANES 64

// Copied verbatim from tests/sum_reduce_gfx803.bin (LLVM 20 -O2 gfx803).
static const uint32_t SHADER_BYTES[] = {
    0xC00A0004, 0x00000000,
    0x24060082,
    0xBEFC00C1,
    0xBF8C007F,
    0x7E040201,
    0x32020600,
    0x38040480,
    0xDC500000, 0x01000001,
    0xBE800080,
    0x7D940080,
    0xBF8C0F70,
    0xD81A0000, 0x00000103,
    0xBF8C007F,
    0xBF8A0000,
    0xBE84206A,
    0xBF88000D,
    0x7E000280,
    0x7E020200,
    0xD86C0000, 0x01000001,
    0x81008400,
    0xB1800100,
    0xBF8C007F,
    0x32000300,
    0xBF85FFF8,
    0x7E020202,
    0x7E040203,
    0xDC700000, 0x00000001,
    0xBF810000,
};
#define SHADER_BYTES_LEN sizeof(SHADER_BYTES)

static volatile uint32_t *bar0;
static void     poke32(uint32_t off, uint32_t v) { bar0[off >> 2] = v; }
static uint32_t peek32(uint32_t off)             { return bar0[off >> 2]; }
static void     poke64(uint32_t off, uint64_t v) {
    bar0[(off >> 2) + 0] = (uint32_t)(v & 0xFFFFFFFFu);
    bar0[(off >> 2) + 1] = (uint32_t)(v >> 32);
}

static int find_device(char *path_out, size_t cap) {
    char buf[512], target[256];
    FILE *f = popen("ls /sys/bus/pci/devices 2>/dev/null", "r");
    if (!f) return -1;
    while (fgets(buf, sizeof(buf), f)) {
        size_t n = strlen(buf);
        while (n > 0 && (buf[n-1] == '\n' || buf[n-1] == ' ')) buf[--n] = 0;
        if (n == 0) continue;
        snprintf(target, sizeof(target), "/sys/bus/pci/devices/%s/vendor", buf);
        FILE *vf = fopen(target, "r"); if (!vf) continue;
        unsigned v = 0; if (fscanf(vf, "%x", &v) != 1) { fclose(vf); continue; }
        fclose(vf);
        if (v != 0x1002) continue;
        snprintf(target, sizeof(target), "/sys/bus/pci/devices/%s/device", buf);
        vf = fopen(target, "r"); if (!vf) continue;
        unsigned dv = 0; if (fscanf(vf, "%x", &dv) != 1) { fclose(vf); continue; }
        fclose(vf);
        if (dv != 0x67df) continue;
        snprintf(path_out, cap, "/sys/bus/pci/devices/%s/resource0", buf);
        pclose(f);
        return 0;
    }
    pclose(f);
    return -1;
}

int main(void) {
    char res_path[512];
    if (find_device(res_path, sizeof(res_path)) < 0) {
        fprintf(stderr, "[sum] no FSCP device\n"); return 2;
    }
    int fd = open(res_path, O_RDWR | O_SYNC);
    if (fd < 0) { perror("open"); return 2; }
    bar0 = (volatile uint32_t *)mmap(NULL, BAR0_SIZE, PROT_READ | PROT_WRITE,
                                     MAP_SHARED, fd, 0);
    if (bar0 == MAP_FAILED) { perror("mmap"); return 2; }
    if (peek32(FSCP_REG_MAGIC) != FSCP_MAGIC) {
        fprintf(stderr, "[sum] bad magic\n"); return 3;
    }

    for (size_t i = 0; i < SHADER_BYTES_LEN / 4; i++)
        poke32((uint32_t)(SHADER_OFFSET + i * 4), SHADER_BYTES[i]);

    // Inputs: a[i] = i+1, expected sum = 64*65/2 = 2080.
    uint32_t expected = 0;
    for (uint32_t i = 0; i < N_LANES; i++) {
        uint32_t v = i + 1;
        poke32(A_OFFSET + i * 4, v);
        expected += v;
    }
    poke32(C_OFFSET, 0);   // clear

    poke64(KERNARG_OFFSET + 0, (uint64_t)A_OFFSET);
    poke64(KERNARG_OFFSET + 8, (uint64_t)C_OFFSET);

    poke32(FSCP_REG_SHADER_OFF, SHADER_OFFSET);
    poke32(FSCP_REG_SHADER_SZ,  (uint32_t)SHADER_BYTES_LEN);
    poke32(FSCP_REG_KERNARG,    KERNARG_OFFSET);
    poke32(FSCP_REG_LANES,      N_LANES);
    poke32(FSCP_REG_DISPATCH,   1);

    for (int i = 0; i < 600; i++) {
        if (peek32(FSCP_REG_STATUS) == STATUS_DONE) break;
        usleep(100 * 1000);
    }
    uint32_t status = peek32(FSCP_REG_STATUS);
    uint32_t steps  = peek32(FSCP_REG_STEPS);
    if (status != STATUS_DONE) {
        fprintf(stderr, "[sum] never completed status=%u\n", status);
        return 5;
    }

    uint32_t got = peek32(C_OFFSET);
    if (got == expected) {
        printf("FSCP-SUM: ok lanes=%u steps=%u sum=%u\n",
               (unsigned)N_LANES, steps, got);
        return 0;
    } else {
        printf("FSCP-SUM: FAIL expected=%u got=%u\n", expected, got);
        return 6;
    }
}
