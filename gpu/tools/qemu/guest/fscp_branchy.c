// fscp_branchy: same wiring as fscp_vadd but runs the *divergent* LLVM
// branchy kernel through our backend's emulator. Half the wave's lanes
// take the "yes" branch (a[i] > 0 → cyes[i] = a[i]*2), the other half
// take the "no" branch (a[i] <= 0 → cno[i] = -a[i]). Lanes never
// taken in a given branch should leave the other buffer's slot untouched.
//
// Proves the M2 EXEC-divergence work flows end-to-end: Linux → backend
// → emulator (with VOPC + SOP1/SOP2/SOPP branches) → results back.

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
#define CYES_OFFSET     0x010200    // +512
#define CNO_OFFSET      0x010400    // +1024

#define N_LANES 64

// LLVM 20 vi (gfx803) bytes for tests/branchy.ll. Copied verbatim from
// `xxd tests/branchy_gfx803.bin` so the host and guest agree without
// the guest needing filesystem access to the host fixture.
static const uint32_t SHADER_BYTES[] = {
    0xC00A0004, 0x00000000,
    0xC0060104, 0x00000010,
    0x24000082,
    0xBF8C007F,
    0x7E040201,
    0x32020000,
    0x38040480,
    0xDC500000, 0x01000001,
    0xBF8C0F70,
    0x7D880281,
    0xBE80206A,
    0x8880007E,
    0xBF890003,
    0xBE802300,
    0xBF890009,
    0xBF810000,
    0x34040280,
    0x7E020205,
    0x32000004,
    0x38020280,
    0xDC700000, 0x00000200,
    0xBE802300,
    0xBF88FFF7,
    0x24040281,
    0x7E020203,
    0x32000002,
    0x38020280,
    0xDC700000, 0x00000200,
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
        fprintf(stderr, "[branchy] no FSCP device on PCI bus\n");
        return 2;
    }
    int fd = open(res_path, O_RDWR | O_SYNC);
    if (fd < 0) { perror("open resource0"); return 2; }
    bar0 = (volatile uint32_t *)mmap(NULL, BAR0_SIZE, PROT_READ | PROT_WRITE,
                                     MAP_SHARED, fd, 0);
    if (bar0 == MAP_FAILED) { perror("mmap"); return 2; }

    if (peek32(FSCP_REG_MAGIC) != FSCP_MAGIC) {
        fprintf(stderr, "[branchy] bad magic\n"); return 3;
    }

    for (size_t i = 0; i < SHADER_BYTES_LEN / 4; i++)
        poke32((uint32_t)(SHADER_OFFSET + i * 4), SHADER_BYTES[i]);

    // Inputs: 32 negative-or-zero followed by 32 positive. None equal to 0
    // so the branch is deterministic.
    int32_t expected_yes[N_LANES];
    int32_t expected_no[N_LANES];
    for (uint32_t i = 0; i < N_LANES; i++) {
        int32_t v = (int32_t)i - 32;
        if (v <= 0) v = v - 1;   // shift so 32 lanes are <= -1
        // else v already >= 1
        poke32(A_OFFSET + i * 4, (uint32_t)v);
        poke32(CYES_OFFSET + i * 4, 0xDEADBEEFu);
        poke32(CNO_OFFSET  + i * 4, 0xDEADBEEFu);
        if (v > 0) {
            expected_yes[i] = v * 2;
            expected_no[i]  = (int32_t)0xDEADBEEF;
        } else {
            expected_yes[i] = (int32_t)0xDEADBEEF;
            expected_no[i]  = -v;
        }
    }

    poke64(KERNARG_OFFSET +  0, (uint64_t)A_OFFSET);
    poke64(KERNARG_OFFSET +  8, (uint64_t)CYES_OFFSET);
    poke64(KERNARG_OFFSET + 16, (uint64_t)CNO_OFFSET);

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
        fprintf(stderr, "[branchy] never completed status=%u\n", status);
        return 5;
    }

    int mismatches = 0;
    for (uint32_t i = 0; i < N_LANES; i++) {
        int32_t y = (int32_t)peek32(CYES_OFFSET + i * 4);
        int32_t n = (int32_t)peek32(CNO_OFFSET  + i * 4);
        if (y != expected_yes[i] || n != expected_no[i]) {
            if (mismatches < 4)
                fprintf(stderr, "[branchy] lane=%u exp(yes=%d no=%d) got(yes=%d no=%d)\n",
                        i, expected_yes[i], expected_no[i], y, n);
            mismatches++;
        }
    }
    if (mismatches == 0) {
        printf("FSCP-BRANCHY: ok lanes=%u steps=%u\n", (unsigned)N_LANES, steps);
        return 0;
    } else {
        printf("FSCP-BRANCHY: FAIL mismatches=%d\n", mismatches);
        return 6;
    }
}
