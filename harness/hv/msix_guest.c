// Linux owns the virtio-blk queues and IRQs. Change only PCI MSI-X state;
// a direct read must complete through the driver's interrupt handler.
#define _GNU_SOURCE
#include <fcntl.h>
#include <inttypes.h>
#include <poll.h>
#include <sched.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <unistd.h>

#define PCI_BLK "/sys/bus/pci/devices/0000:00:02.0/"
#define CAP 0x50
#define FUNCTION_MASK 0x4000
#define ENABLE 0x8000
#define MAX_VECTORS 32
#define MAX_CPUS 8

struct msix {
    int cfg;
    int disk;
    uint16_t control;
    unsigned entries;
    volatile uint32_t *table;
    volatile uint64_t *pba;
};

static void fail(const char *stage)
{
    fprintf(stderr, "HV-MSIX-FAIL %s\n", stage);
    exit(1);
}

static void control(const struct msix *x, uint16_t value)
{
    if (pwrite(x->cfg, &value, sizeof(value), CAP + 2) != (ssize_t)sizeof(value))
        fail("PCI control write");
}

static bool wait_pending(const struct msix *x)
{
    // Allow a slow nested CPU to issue the request. The driver must not
    // complete it until the virtual device releases the pending edge.
    for (int i = 0; i < 500 && *x->pba == 0; ++i)
        usleep(2000);
    return *x->pba != 0;
}

static int interrupt_counts(uint64_t *counts)
{
    FILE *f = fopen("/proc/interrupts", "r");
    int irqdir = open(PCI_BLK "msi_irqs", O_RDONLY | O_DIRECTORY);
    if (f == NULL || irqdir < 0)
        fail("read Linux MSI-X interrupt counts");
    char line[1024];
    if (fgets(line, sizeof(line), f) == NULL)
        fail("interrupt count header");
    int n = 0;
    for (const char *p = line; *p != '\0'; ++p) {
        if (p[0] == 'C' && p[1] == 'P' && p[2] == 'U')
            ++n;
    }
    if (n < 1 || n > MAX_CPUS)
        fail("interrupt CPU count");
    while (fgets(line, sizeof(line), f) != NULL) {
        char *p;
        unsigned long irq = strtoul(line, &p, 10);
        if (p == line || *p != ':')
            continue;
        char name[32];
        snprintf(name, sizeof(name), "%lu", irq);
        if (faccessat(irqdir, name, F_OK, 0) != 0)
            continue;
        ++p;
        for (int i = 0; i < n; ++i) {
            char *end;
            counts[i] += strtoull(p, &end, 10);
            if (end == p)
                fail("parse interrupt counter");
            p = end;
        }
    }
    close(irqdir);
    fclose(f);
    return n;
}

struct read_request {
    struct pollfd done;
    pid_t worker;
};

static struct read_request start_read(const struct msix *x)
{
    int ready[2];
    if (pipe(ready) != 0)
        fail("pipe");
    pid_t worker = fork();
    if (worker < 0)
        fail("fork");
    if (worker == 0) {
        static char data[4096] __attribute__((aligned(4096)));
        close(ready[0]);
        char ok = pread(x->disk, data, sizeof(data), 0) == (ssize_t)sizeof(data);
        _exit(write(ready[1], &ok, 1) == 1 && ok ? 0 : 1);
    }
    close(ready[1]);
    return (struct read_request){ .done = { .fd = ready[0], .events = POLLIN }, .worker = worker };
}

static bool finish_read(struct read_request *req)
{
    char ok = 0;
    if (poll(&req->done, 1, 1000) == 1 && read(req->done.fd, &ok, 1) == 1) {
        int status;
        if (waitpid(req->worker, &status, 0) != req->worker || status != 0)
            ok = 0;
    }
    close(req->done.fd);
    return ok;
}

static unsigned read_masked(const struct msix *x, int entry)
{
    uint64_t before[MAX_CPUS] = {0}, after[MAX_CPUS] = {0};
    int cpus = interrupt_counts(before);
    if (*x->pba != 0)
        fail("disk was not idle before masking");
    if (entry < 0) {
        control(x, x->control | FUNCTION_MASK);
        // Unimplemented control bits in the table must read zero. Preserve
        // the entry mask so the function mask is the only gate this round.
        const uint32_t mask = x->table[3];
        x->table[3] = mask | UINT32_C(0xfffffffe);
        if (x->table[3] != mask)
            fail("reserved vector control bits became writable");
    } else {
        x->table[entry * 4 + 3] = 1;
    }
    *x->pba = UINT64_MAX;
    if (*x->pba != 0)
        fail("PBA is not read-only");

    struct read_request req = start_read(x);
    bool pending = wait_pending(x);
    uint64_t bits = *x->pba;
    int premature = poll(&req.done, 1, 0);
    // PBA writes cannot remove the edge, either.
    *x->pba = 0;
    bool kept = *x->pba == bits;
    if (entry < 0)
        control(x, x->control);
    else
        x->table[entry * 4 + 3] = 0;
    bool ok = finish_read(&req);
    if (!pending || premature != 0 || !kept || !ok || *x->pba != 0 ||
        (bits & (bits - 1)) != 0 || bits >= (UINT64_C(1) << x->entries)) {
        fprintf(stderr, "mask entry=%d pba=%" PRIx64 " early=%d kept=%d ok=%d\n",
                entry, bits, premature, kept, ok);
        fail("masked edge did not wait and replay exactly once");
    }
    unsigned index = (unsigned)__builtin_ctzll(bits);
    if (entry >= 0 && index != (unsigned)entry)
        fail("pending bit selected the wrong table entry");
    unsigned apic = (x->table[index * 4] >> 12) & 0xff;
    if ((x->table[index * 4] & 4) != 0 || apic >= (unsigned)cpus || interrupt_counts(after) != cpus)
        fail("unexpected APIC route for Linux MSI-X");
    for (int i = 0; i < cpus; ++i)
        if (after[i] != before[i] + ((unsigned)i == apic))
            fail("edge was duplicated or delivered to the wrong vCPU");
    return index;
}

static void read_bad_destination(const struct msix *x, unsigned index)
{
    uint64_t bit = UINT64_C(1) << index;
    volatile uint32_t *addr = &x->table[index * 4];
    uint32_t good = *addr;
    uint64_t before[MAX_CPUS] = {0}, bad[MAX_CPUS] = {0}, after[MAX_CPUS] = {0};
    int cpus = interrupt_counts(before);
    control(x, x->control | FUNCTION_MASK);
    struct read_request old = start_read(x);
    if (!wait_pending(x) || *x->pba != bit)
        fail("invalid-route test did not reach the selected entry");
    *addr = (good & ~UINT32_C(0xff000)) | UINT32_C(0xfe000);
    control(x, x->control);
    int premature = poll(&old.done, 1, 40);
    bool drained = *x->pba == 0;
    if (interrupt_counts(bad) != cpus)
        fail("interrupt CPU count changed");
    // A new valid edge completes both requests. The incorrect edge must
    // neither be delivered to CPU 0 nor remain queued after address repair.
    control(x, x->control | FUNCTION_MASK);
    *addr = good;
    struct read_request next = start_read(x);
    bool pending = wait_pending(x) && *x->pba == bit;
    control(x, x->control);
    bool old_done = finish_read(&old);
    bool next_done = finish_read(&next);
    if (premature != 0 || !drained || !pending || !old_done || !next_done)
        fail("bad destination was replayed or blocked a later valid edge");
    unsigned apic = (good >> 12) & 0xff;
    if (interrupt_counts(after) != cpus)
        fail("interrupt CPU count changed");
    for (int i = 0; i < cpus; ++i)
        if (bad[i] != before[i] || after[i] != before[i] + ((unsigned)i == apic))
            fail("bad destination generated a guest interrupt");
}

int main(void)
{
    struct msix x = { .cfg = open(PCI_BLK "config", O_RDWR), .disk = open("/dev/vda", O_RDONLY | O_DIRECT) };
    uint8_t cap[12];
    if (x.cfg < 0 || x.disk < 0 || pread(x.cfg, cap, sizeof(cap), CAP) != (ssize_t)sizeof(cap) || cap[0] != 0x11)
        fail("Linux virtio-blk PCI MSI-X capability unavailable");
    x.control = cap[2] | (cap[3] << 8);
    x.entries = (x.control & 0x7ff) + 1;
    if ((x.control & (FUNCTION_MASK | ENABLE)) != ENABLE || x.entries > MAX_VECTORS ||
        cap[4] != 0 || cap[5] != 0x80 || cap[6] != 0 || cap[7] != 0 ||
        cap[8] != 0 || cap[9] != 0x90 || cap[10] != 0 || cap[11] != 0)
        fail("Linux did not enable the expected MSI-X capability");
    int bar = open(PCI_BLK "resource0", O_RDWR | O_SYNC);
    void *view = bar < 0 ? MAP_FAILED : mmap(NULL, 0x2000, PROT_READ | PROT_WRITE, MAP_SHARED, bar, 0x8000);
    if (view == MAP_FAILED)
        fail("table/PBA mmap");
    x.table = view;
    x.pba = (volatile uint64_t *)((char *)view + 0x1000);
    cpu_set_t cpu;
    CPU_ZERO(&cpu);
    CPU_SET(0, &cpu);
    if (sched_setaffinity(0, sizeof(cpu), &cpu) != 0)
        fail("pin block submissions to the same CPU");
    unsigned index = read_masked(&x, -1);
    if (x.table[index * 4 + 3] != 0)
        fail("pending entry was already masked before entry-mask test");
    read_masked(&x, (int)index);
    read_bad_destination(&x, index);
    printf("HV-MSIX-OK entry=%u apic=%u vector=%u\n", index,
           (x.table[index * 4] >> 12) & 0xff, x.table[index * 4 + 2] & 0xff);
    return 0;
}
