// fscp_vadd: drive the FSCP fake-GPU device from inside the Linux guest to
// run a single vadd kernel through the host backend's emulator.
//
// Steps:
//   1. mmap /sys/bus/pci/devices/<pci_addr>/resource0 (BAR0 of our device).
//   2. Verify the FSCP magic + version are visible.
//   3. Copy the shader bytes into BAR0 at SHADER_OFF.
//   4. Lay out input/output arrays and kernargs inside BAR0's scratch arena.
//   5. Program SHADER_OFF/SIZE, KERNARG_OFF, LANES.
//   6. Write 1 to DISPATCH and poll STATUS.
//   7. Read c[] back and validate c[i] == a[i] + b[i] for all 64 lanes.
//   8. Print a stable proof line over stdout (the harness greps for it).
//
// The shader bytecode is the LLVM 20 vadd_gfx803 kernel; we embed it as
// a static byte array so the guest doesn't need to read any files. The
// kernarg layout matches what that kernel expects: three 8-byte flat
// pointers, all pointing into BAR0 (Memory.Base = 0 in the emulator).

#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

// FSCP register offsets (must match tools/qemu/fake_gpu/server.py).
#define FSCP_MAGIC          0x46534350u  // 'FSCP'
#define FSCP_REG_MAGIC      0x00
#define FSCP_REG_VERSION    0x04
#define FSCP_REG_SHADER_OFF 0x10
#define FSCP_REG_SHADER_SZ  0x14
#define FSCP_REG_KERNARG    0x18
#define FSCP_REG_LANES      0x20
#define FSCP_REG_DISPATCH   0x40
#define FSCP_REG_STATUS     0x44
#define FSCP_REG_ERROR      0x48
#define FSCP_REG_STEPS      0x4C

#define STATUS_IDLE    0
#define STATUS_DONE    1
#define STATUS_RUNNING 2

#define BAR0_SIZE       (4u * 1024u * 1024u)
#define ARENA_OFFSET    0x10000
#define SHADER_OFFSET   0x01000       // shader lives below the arena
#define KERNARG_OFFSET  0x02000

// vadd_gfx803.bin contents — the LLVM 20-emitted Polaris kernel. We commit
// these as a static literal so the C side is hermetic; tests/vadd_gfx803.bin
// in the host repo is the same bytes (run scripts/check_all.sh to verify).
static const uint32_t SHADER_BYTES[] = {
    0xC00A0004, 0x00000000,   // s_load_dwordx4 s[0:3], s[8:9], 0x0
    0xC0060104, 0x00000010,   // s_load_dwordx2 s[4:5], s[8:9], 0x10
    0x24080082,               // v_lshlrev_b32_e32 v4, 2, v0
    0xBF8C007F,               // s_waitcnt lgkmcnt(0)
    0x7E020201,               // v_mov_b32_e32 v1, s1
    0x32000800,               // v_add_u32_e32 v0, vcc, s0, v4
    0x38020280,               // v_addc_u32_e32 v1, vcc, 0, v1, vcc
    0x7E060203,               // v_mov_b32_e32 v3, s3
    0x32040802,               // v_add_u32_e32 v2, vcc, s2, v4
    0x38060680,               // v_addc_u32_e32 v3, vcc, 0, v3, vcc
    0xDC500000, 0x05000000,   // flat_load_dword v5, v[0:1]
    0xDC500000, 0x02000002,   // flat_load_dword v2, v[2:3]
    0x7E020205,               // v_mov_b32_e32 v1, s5
    0x32000804,               // v_add_u32_e32 v0, vcc, s4, v4
    0x38020280,               // v_addc_u32_e32 v1, vcc, 0, v1, vcc
    0xBF8C0F70,               // s_waitcnt vmcnt(0)
    0x32040505,               // v_add_u32_e32 v2, vcc, v5, v2
    0xDC700000, 0x00000200,   // flat_store_dword v[0:1], v2
    0xBF810000,               // s_endpgm
};
#define SHADER_BYTES_LEN sizeof(SHADER_BYTES)

#define N_LANES   64
#define A_OFFSET  0x010000  // arena base
#define B_OFFSET  0x010100  // +256
#define C_OFFSET  0x010200  // +512

static volatile uint32_t *bar0;

static void poke32(uint32_t off, uint32_t v) {
    bar0[off >> 2] = v;
}
static uint32_t peek32(uint32_t off) {
    return bar0[off >> 2];
}

static void poke64(uint32_t off, uint64_t v) {
    bar0[(off >> 2) + 0] = (uint32_t)(v & 0xFFFFFFFFu);
    bar0[(off >> 2) + 1] = (uint32_t)(v >> 32);
}

static int find_device(char *path_out, size_t cap) {
    // Walk /sys/bus/pci/devices to find a device whose vendor is 0x1002 and
    // device is 0x67df. This avoids hard-coding the BDF.
    const char *base = "/sys/bus/pci/devices";
    char buf[512];
    char target[256];
    FILE *f = popen("ls /sys/bus/pci/devices 2>/dev/null", "r");
    if (!f) return -1;
    while (fgets(buf, sizeof(buf), f)) {
        size_t n = strlen(buf);
        while (n > 0 && (buf[n-1] == '\n' || buf[n-1] == ' ')) buf[--n] = 0;
        if (n == 0) continue;
        snprintf(target, sizeof(target), "%s/%s/vendor", base, buf);
        FILE *vf = fopen(target, "r"); if (!vf) continue;
        unsigned v = 0; if (fscanf(vf, "%x", &v) != 1) { fclose(vf); continue; }
        fclose(vf);
        if (v != 0x1002) continue;
        snprintf(target, sizeof(target), "%s/%s/device", base, buf);
        vf = fopen(target, "r"); if (!vf) continue;
        unsigned dv = 0; if (fscanf(vf, "%x", &dv) != 1) { fclose(vf); continue; }
        fclose(vf);
        if (dv != 0x67df) continue;
        snprintf(path_out, cap, "%s/%s/resource0", base, buf);
        pclose(f);
        return 0;
    }
    pclose(f);
    return -1;
}

int main(void) {
    char res_path[512];
    if (find_device(res_path, sizeof(res_path)) < 0) {
        fprintf(stderr, "[fscp] could not find FSCP device on PCI bus\n");
        return 2;
    }
    fprintf(stderr, "[fscp] device resource0 = %s\n", res_path);

    int fd = open(res_path, O_RDWR | O_SYNC);
    if (fd < 0) { perror("open resource0"); return 2; }
    bar0 = (volatile uint32_t *)mmap(NULL, BAR0_SIZE, PROT_READ | PROT_WRITE,
                                     MAP_SHARED, fd, 0);
    if (bar0 == MAP_FAILED) { perror("mmap"); return 2; }

    uint32_t magic = peek32(FSCP_REG_MAGIC);
    uint32_t ver   = peek32(FSCP_REG_VERSION);
    fprintf(stderr, "[fscp] magic=0x%08x version=%u\n", magic, ver);
    if (magic != FSCP_MAGIC) {
        fprintf(stderr, "[fscp] bad magic\n");
        return 3;
    }

    // 1. Copy shader bytes into BAR0 at SHADER_OFFSET.
    for (size_t i = 0; i < SHADER_BYTES_LEN / 4; i++) {
        poke32((uint32_t)(SHADER_OFFSET + i * 4), SHADER_BYTES[i]);
    }

    // 2. Initialise input arrays a, b; zero c.
    for (uint32_t i = 0; i < N_LANES; i++) {
        poke32(A_OFFSET + i * 4, i * 2 + 1);
        poke32(B_OFFSET + i * 4, i * 3 + 5);
        poke32(C_OFFSET + i * 4, 0);
    }

    // 3. Lay out kernargs at KERNARG_OFFSET: three 8-byte flat pointers
    //    pointing to A, B, C respectively. Since Memory.Base=0 in the
    //    emulator and BAR0 is the flat memory, the pointers are just the
    //    BAR0 offsets.
    poke64(KERNARG_OFFSET +  0, (uint64_t)A_OFFSET);
    poke64(KERNARG_OFFSET +  8, (uint64_t)B_OFFSET);
    poke64(KERNARG_OFFSET + 16, (uint64_t)C_OFFSET);

    // 4. Program FSCP registers.
    poke32(FSCP_REG_SHADER_OFF, SHADER_OFFSET);
    poke32(FSCP_REG_SHADER_SZ,  (uint32_t)SHADER_BYTES_LEN);
    poke32(FSCP_REG_KERNARG,    KERNARG_OFFSET);
    poke32(FSCP_REG_LANES,      N_LANES);

    // 5. Fire dispatch and poll status.
    fprintf(stderr, "[fscp] dispatch\n");
    poke32(FSCP_REG_DISPATCH, 1);

    for (int i = 0; i < 600; i++) {  // ~60s budget
        uint32_t s = peek32(FSCP_REG_STATUS);
        if (s == STATUS_DONE) break;
        if (s == 0xFFFFFFFFu) {
            uint32_t e = peek32(FSCP_REG_ERROR);
            fprintf(stderr, "[fscp] dispatch error code=%u\n", e);
            return 4;
        }
        usleep(100 * 1000);
    }
    uint32_t status = peek32(FSCP_REG_STATUS);
    uint32_t steps  = peek32(FSCP_REG_STEPS);
    fprintf(stderr, "[fscp] status=%u steps=%u\n", status, steps);
    if (status != STATUS_DONE) {
        fprintf(stderr, "[fscp] dispatch never completed\n");
        return 5;
    }

    // 6. Validate.
    int mismatches = 0;
    for (uint32_t i = 0; i < N_LANES; i++) {
        uint32_t got = peek32(C_OFFSET + i * 4);
        uint32_t exp = (i * 2 + 1) + (i * 3 + 5);
        if (got != exp) {
            if (mismatches < 4)
                fprintf(stderr, "[fscp] mismatch lane=%u exp=%u got=%u\n",
                        i, exp, got);
            mismatches++;
        }
    }
    if (mismatches == 0) {
        // Stable proof line for the host harness to grep.
        printf("FSCP-VADD: ok lanes=%u steps=%u\n", (unsigned)N_LANES, steps);
        return 0;
    } else {
        printf("FSCP-VADD: FAIL mismatches=%d\n", mismatches);
        return 6;
    }
}
