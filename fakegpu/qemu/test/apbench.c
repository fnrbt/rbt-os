/* Guest-side GMADR (BAR2) aperture benchmark for fsc-intel-gpu, derived from
 * track B's apbench.  Maps MB MiB of DSM through GGTT PTEs at aperture offset
 * 16 MiB, then times 4/8-byte and memcpy writes/reads, once before the GGTT
 * flush (slow, exact path) and once after (RAM-alias fast path), plus plain
 * RAM.  Also checks: data lands in DSM (/dev/mem), invalid PTE reads 0, and a
 * PTE rewritten *without* a flush is honoured (never stale).
 * Usage: apbench [MB] */
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include <fcntl.h>
#include <unistd.h>
#include <dirent.h>
#include <time.h>
#include <sys/mman.h>

static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec / 1e9; }
static char dev[300];
static volatile uint64_t *pte;
static volatile uint32_t *bar0;

static void *map(int bar, size_t len) {
    char p[400]; snprintf(p, sizeof p, "%s/resource%d", dev, bar);
    int fd = open(p, O_RDWR | O_SYNC);
    if (fd < 0) { perror(p); exit(1); }
    void *m = mmap(NULL, len, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (m == MAP_FAILED) { perror("mmap"); exit(1); }
    return m;
}
static void flush(void) { bar0[0x101008 / 4] = 1; (void)bar0[0x101008 / 4]; }
static void report(const char *pass, const char *what, size_t len, double t) {
    printf("[apbench] %-7s %-8s %zu MiB %.3f s %9.2f MB/s\n", pass, what, len >> 20, t, len / 1e6 / t);
}

static void run(const char *pass, char *ap, size_t len, char *src) {
    double t0; size_t bad = 0;
    t0 = now(); for (size_t i = 0; i < len / 4; i++) ((volatile uint32_t *)ap)[i] = 0x11000000u + i; report(pass, "write32", len, now() - t0);
    t0 = now(); for (size_t i = 0; i < len / 4; i++) bad += ((volatile uint32_t *)ap)[i] != 0x11000000u + i; report(pass, "read32", len, now() - t0);
    t0 = now(); for (size_t i = 0; i < len / 8; i++) ((volatile uint64_t *)ap)[i] = 0x2200000000000000ull + i; report(pass, "write64", len, now() - t0);
    t0 = now(); for (size_t i = 0; i < len / 8; i++) bad += ((volatile uint64_t *)ap)[i] != 0x2200000000000000ull + i; report(pass, "read64", len, now() - t0);
    t0 = now(); memcpy(ap, src, len); report(pass, "memcpy", len, now() - t0);
    bad += memcmp(ap, src, len) != 0;
    printf("[apbench] %-7s mismatches=%zu\n", pass, bad);
}

int main(int argc, char **argv) {
    size_t mb = argc > 1 ? strtoul(argv[1], 0, 0) : 8;
    DIR *d = opendir("/sys/bus/pci/devices"); struct dirent *e;
    while ((e = readdir(d))) {
        char p[400], v[32] = {0}; snprintf(p, sizeof p, "/sys/bus/pci/devices/%s/device", e->d_name);
        int fd = open(p, O_RDONLY); if (fd < 0) continue; read(fd, v, 31); close(fd);
        if (strstr(v, "0x4680")) snprintf(dev, sizeof dev, "/sys/bus/pci/devices/%s", e->d_name);
    }
    if (!dev[0]) { printf("[apbench] no device\n"); return 1; }
    char p[400]; snprintf(p, sizeof p, "%s/config", dev);
    int cfd = open(p, O_RDWR); uint16_t cmd; uint32_t bsm;
    pread(cfd, &cmd, 2, 4); cmd |= 0x2; cmd &= ~0x4; pwrite(cfd, &cmd, 2, 4);   /* memory decode, bus master OFF */
    pread(cfd, &bsm, 4, 0x5c);
    uint64_t base = bsm & ~0xfffffu;
    printf("[apbench] dev=%s stolen base=0x%llx size=%zu MiB (bus master off)\n", dev, (unsigned long long)base, mb);
    bar0 = map(0, 16 << 20);
    pte = (volatile uint64_t *)((char *)bar0 + 0x800000);
    size_t len = mb << 20, first = 0x1000;          /* GGTT page 0x1000 = aperture offset 16 MiB */
    char *ap = (char *)map(2, 256 << 20) + first * 4096;
    char *src = malloc(len), *ram = malloc(len);
    for (size_t i = 0; i < len; i++) src[i] = (char)(i * 7 + 3);
    double t0;

    for (size_t i = 0; i < len / 4096; i++) pte[first + i] = (base + i * 4096) | 1;
    pte[first + len / 4096] = 0;                    /* next page invalid */
    run("noflush", ap, len, src);
    flush();
    run("flush", ap, len, src);

    t0 = now(); for (size_t i = 0; i < len / 8; i++) ((volatile uint64_t *)ram)[i] = i; report("ram", "write64", len, now() - t0);
    t0 = now(); memcpy(ram, src, len); report("ram", "memcpy", len, now() - t0);

    int mfd = open("/dev/mem", O_RDWR | O_SYNC);
    volatile uint64_t *ph = mfd >= 0 ? mmap(NULL, 2 * 4096, PROT_READ | PROT_WRITE, MAP_SHARED, mfd, base + len) : MAP_FAILED;
    volatile uint64_t *ph0 = mfd >= 0 ? mmap(NULL, 4096, PROT_READ, MAP_SHARED, mfd, base) : MAP_FAILED;
    if (ph0 != MAP_FAILED) printf("[apbench] dsm[0]=0x%llx expect 0x%llx\n", (unsigned long long)ph0[0], (unsigned long long)*(uint64_t *)src);
    /* invalid PTE: write dropped, read 0 */
    ((volatile uint32_t *)(ap + len))[0] = 0xdeadbeef;
    printf("[apbench] unmapped read=0x%x\n", ((volatile uint32_t *)(ap + len))[0]);
    /* never stale: retarget aperture page 0 to DSM page base+len WITHOUT a flush */
    if (ph != MAP_FAILED) {
        ph[0] = 0;
        pte[first] = (base + len) | 1;
        ((volatile uint64_t *)ap)[0] = 0x5354414c45ull;     /* "STALE" */
        printf("[apbench] remap-without-flush: new page=0x%llx old page=0x%llx (expect 0x5354414c45 / unchanged 0x%llx)\n",
               (unsigned long long)ph[0], (unsigned long long)ph0[0], (unsigned long long)*(uint64_t *)src);
        flush();
        ((volatile uint64_t *)ap)[1] = 0x464c555348ull;     /* "FLUSH" */
        printf("[apbench] after flush: new page[1]=0x%llx (expect 0x464c555348)\n", (unsigned long long)ph[1]);
    } else perror("[apbench] /dev/mem");
    for (size_t i = 0; i <= len / 4096; i++) pte[first + i] = 0;
    flush();
    return 0;
}
