// Runs inside Linux. VFIO attaches each emulated endpoint to a different
// Linux iommu_domain; the stock virtio-iommu driver sends the wire requests.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <linux/pci_regs.h>
#include <linux/vfio.h>
#include <linux/virtio_config.h>
#include <linux/virtio_pci.h>
#include <linux/virtio_ring.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>

#define PAGE 4096
#define Q_IOVA 0x20000000ull
#define PAYLOAD 0x20001000ull
#define FOREIGN 0x20002000ull
#define WRITE_ONLY 0x20003000ull
#define QS 8
#define AVAIL 0x100
#define USED 0x200
#define GOOD "VIOMMU-DATA-OWN\n"
#define NEW "VIOMMU-DATA-REMAP\n"
#define BAD "!\n"
#define CHECK(c) do { if (!(c)) { fprintf(stderr, "VIOMMU-FAIL line %d: %s (%s)\n", \
                                      __LINE__, #c, strerror(errno)); exit(1); } } while (0)

struct endpoint {
    int container, group, device;
    off_t config, common, notify;
    uint32_t multiplier;
};

static struct vfio_region_info region(int fd, unsigned index)
{
    struct vfio_region_info r = { .argsz = sizeof(r), .index = index };
    CHECK(ioctl(fd, VFIO_DEVICE_GET_REGION_INFO, &r) == 0);
    return r;
}

static uint32_t get(int fd, off_t at, unsigned width)
{
    uint32_t v = 0;
    CHECK(pread(fd, &v, width, at) == (ssize_t)width);
    return v;
}

static void put(int fd, off_t at, unsigned width, uint32_t v)
{
    CHECK(pwrite(fd, &v, width, at) == (ssize_t)width);
}

static struct endpoint attach(const char *group, const char *bdf, uint32_t id)
{
    struct endpoint e = {0};
    e.container = open("/dev/vfio/vfio", O_RDWR);
    CHECK(e.container >= 0 && ioctl(e.container, VFIO_GET_API_VERSION) == VFIO_API_VERSION);
    e.group = open(group, O_RDWR);
    struct vfio_group_status s = { .argsz = sizeof(s) };
    CHECK(e.group >= 0 && ioctl(e.group, VFIO_GROUP_GET_STATUS, &s) == 0);
    CHECK(s.flags & VFIO_GROUP_FLAGS_VIABLE);
    CHECK(ioctl(e.group, VFIO_GROUP_SET_CONTAINER, &e.container) == 0);
    CHECK(ioctl(e.container, VFIO_SET_IOMMU, VFIO_TYPE1v2_IOMMU) == 0);
    e.device = ioctl(e.group, VFIO_GROUP_GET_DEVICE_FD, bdf);
    CHECK(e.device >= 0);
    e.config = region(e.device, VFIO_PCI_CONFIG_REGION_INDEX).offset;
    CHECK(get(e.device, e.config, 4) == id);
    return e;
}

static void virtio_caps(struct endpoint *e)
{
    // VFIO region BAR0 at offset zero is a valid common register block.
    e->common = e->notify = -1;
    unsigned cap = get(e->device, e->config + PCI_CAPABILITY_LIST, 1) & ~3u;
    for (unsigned n = 0; n < 48 && cap >= 0x40 && cap <= 0xf0; n++) {
        const off_t p = e->config + cap;
        if (get(e->device, p, 1) == PCI_CAP_ID_VNDR && get(e->device, p + 2, 1) >= 16) {
            const unsigned type = get(e->device, p + 3, 1);
            if (type == VIRTIO_PCI_CAP_COMMON_CFG || type == VIRTIO_PCI_CAP_NOTIFY_CFG) {
                unsigned bar = get(e->device, p + 4, 1);
                unsigned off = get(e->device, p + 8, 4);
                struct vfio_region_info r = region(e->device, VFIO_PCI_BAR0_REGION_INDEX + bar);
                CHECK(bar < 6 && off < r.size);
                if (type == VIRTIO_PCI_CAP_COMMON_CFG) e->common = r.offset + off;
                else {
                    CHECK(cap <= 0xec && get(e->device, p + 2, 1) >= 20);
                    e->notify = r.offset + off;
                    e->multiplier = get(e->device, p + 16, 4);
                }
            }
        }
        cap = get(e->device, p + 1, 1) & ~3u;
    }
    CHECK(e->common != (off_t)-1 && e->notify != (off_t)-1);
    put(e->device, e->config + PCI_COMMAND, 2,
        get(e->device, e->config + PCI_COMMAND, 2) | PCI_COMMAND_MEMORY | PCI_COMMAND_MASTER);
}

static void map(struct endpoint *e, void *page, uint64_t iova, unsigned flags)
{
    struct vfio_iommu_type1_dma_map m = {
        .argsz = sizeof(m), .flags = flags, .vaddr = (uintptr_t)page, .iova = iova, .size = PAGE,
    };
    CHECK(ioctl(e->container, VFIO_IOMMU_MAP_DMA, &m) == 0);
}

static void unmap(struct endpoint *e, uint64_t iova)
{
    struct vfio_iommu_type1_dma_unmap m = { .argsz = sizeof(m), .iova = iova, .size = PAGE };
    CHECK(ioctl(e->container, VFIO_IOMMU_UNMAP_DMA, &m) == 0 && m.size == PAGE);
}

static void wr(struct endpoint *e, unsigned reg, unsigned width, uint32_t value)
{
    put(e->device, e->common + reg, width, value);
}

static uint32_t rd(struct endpoint *e, unsigned reg, unsigned width)
{
    return get(e->device, e->common + reg, width);
}

static uint64_t millis(void)
{
    struct timespec t;
    CHECK(clock_gettime(CLOCK_MONOTONIC, &t) == 0);
    return (uint64_t)t.tv_sec * 1000 + (uint64_t)t.tv_nsec / 1000000;
}

static void reset(struct endpoint *e)
{
    wr(e, VIRTIO_PCI_COMMON_STATUS, 1, 0);
    const uint64_t until = millis() + 4000;
    while (rd(e, VIRTIO_PCI_COMMON_STATUS, 1) != 0) {
        CHECK(millis() < until);
        usleep(1000);
    }
}

static void tx(struct endpoint *e, char *q, uint64_t iova, size_t len)
{
    reset(e);
    memset(q, 0, PAGE);
    struct vring_desc *d = (void *)q;
    struct vring_avail *a = (void *)(q + AVAIL);
    d[0].addr = iova;
    d[0].len = len;
    a->flags = VRING_AVAIL_F_NO_INTERRUPT;
    unsigned status = VIRTIO_CONFIG_S_ACKNOWLEDGE | VIRTIO_CONFIG_S_DRIVER;
    wr(e, VIRTIO_PCI_COMMON_STATUS, 1, status);
    wr(e, VIRTIO_PCI_COMMON_DFSELECT, 4, 1);
    const unsigned platform = (1u << (VIRTIO_F_VERSION_1 - 32)) | (1u << (VIRTIO_F_ACCESS_PLATFORM - 32));
    CHECK((rd(e, VIRTIO_PCI_COMMON_DF, 4) & platform) == platform);
    wr(e, VIRTIO_PCI_COMMON_GFSELECT, 4, 1);
    wr(e, VIRTIO_PCI_COMMON_GF, 4, platform);
    status |= VIRTIO_CONFIG_S_FEATURES_OK;
    wr(e, VIRTIO_PCI_COMMON_STATUS, 1, status);
    CHECK(rd(e, VIRTIO_PCI_COMMON_STATUS, 1) & VIRTIO_CONFIG_S_FEATURES_OK);
    wr(e, VIRTIO_PCI_COMMON_Q_SELECT, 2, 1); // console transmit queue
    CHECK(rd(e, VIRTIO_PCI_COMMON_Q_SIZE, 2) >= QS);
    wr(e, VIRTIO_PCI_COMMON_Q_SIZE, 2, QS);
    wr(e, VIRTIO_PCI_COMMON_Q_DESCLO, 4, Q_IOVA);
    wr(e, VIRTIO_PCI_COMMON_Q_AVAILLO, 4, Q_IOVA + AVAIL);
    wr(e, VIRTIO_PCI_COMMON_Q_USEDLO, 4, Q_IOVA + USED);
    unsigned notify = rd(e, VIRTIO_PCI_COMMON_Q_NOFF, 2);
    wr(e, VIRTIO_PCI_COMMON_Q_ENABLE, 2, 1);
    wr(e, VIRTIO_PCI_COMMON_STATUS, 1, status | VIRTIO_CONFIG_S_DRIVER_OK);
    __atomic_store_n(&a->idx, 1, __ATOMIC_RELEASE);
    put(e->device, e->notify + (off_t)notify * e->multiplier, 2, 1);
}

static void consumed(const char *q)
{
    const struct vring_used *u = (const void *)(q + USED);
    const uint64_t until = millis() + 4000;
    while (__atomic_load_n(&u->idx, __ATOMIC_ACQUIRE) != 1) {
        CHECK(millis() < until);
        usleep(1000);
    }
    CHECK(u->ring[0].id == 0 && u->ring[0].len == 0);
}

static void fault(int log, uint64_t iova, const char *test, int qemu)
{
    char want[100], line[2048];
    snprintf(want, sizeof(want), "page fault from EP 8 at %#" PRIx64 " ", iova);
    struct pollfd p = { .fd = log, .events = POLLIN };
    const uint64_t until = millis() + 5000;
    while (millis() < until) {
        CHECK(poll(&p, 1, 100) >= 0);
        ssize_t n = read(log, line, sizeof(line) - 1);
        if (n < 0) {
            CHECK(errno == EAGAIN);
            continue;
        }
        if (n == 0) continue;
        line[n] = '\0';
        const char *event = strstr(line, want);
        if (strstr(line, "virtio_iommu") && event) {
            const char *flags = event + strlen(want);
            // QEMU omits R/W for a missing mapping; require direction
            // on all FSC events and on both permission-fault oracles.
            if (!strncmp(flags, "[R]", 3) ||
                (qemu && iova != WRITE_ONLY && !strncmp(flags, "[]", 2))) {
                printf("VIOMMU-FAULT-OK %s %s", test, event);
                return;
            }
        }
    }
    fprintf(stderr, "VIOMMU-FAIL no Linux %s event: %s\n", test, want);
    exit(1);
}

static void close_endpoint(struct endpoint e)
{
    CHECK(close(e.device) == 0);
    CHECK(ioctl(e.group, VFIO_GROUP_UNSET_CONTAINER) == 0);
    CHECK(close(e.group) == 0 && close(e.container) == 0);
}

int main(int argc, char **argv)
{
    CHECK(argc == 4 && strcmp(argv[1], argv[2]) != 0);
    const int qemu = strcmp(argv[3], "linux") == 0;
    struct endpoint console = attach(argv[1], "0000:00:01.0", 0x10431af4);
    struct endpoint block = attach(argv[2], "0000:00:02.0", 0x10421af4);
    virtio_caps(&console);
    char *dma = mmap(NULL, 4 * PAGE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(dma != MAP_FAILED);
    char *own = dma + PAGE, *other = dma + 2 * PAGE, *remap = dma + 3 * PAGE;
    memcpy(own, GOOD, sizeof(GOOD));
    memcpy(other, BAD, sizeof(BAD));
    memcpy(remap, NEW, sizeof(NEW));
    map(&console, dma, Q_IOVA, VFIO_DMA_MAP_FLAG_READ | VFIO_DMA_MAP_FLAG_WRITE);
    map(&console, own, PAYLOAD, VFIO_DMA_MAP_FLAG_READ);
    map(&block, other, PAYLOAD, VFIO_DMA_MAP_FLAG_READ); // same IOVA, different GPA
    map(&block, other, FOREIGN, VFIO_DMA_MAP_FLAG_READ);
    map(&console, other, WRITE_ONLY, VFIO_DMA_MAP_FLAG_WRITE);
    puts("VIOMMU-ATTACH-MAP-OK");
    int log = open("/dev/kmsg", O_RDONLY | O_NONBLOCK);
    CHECK(log >= 0 && lseek(log, 0, SEEK_END) >= 0);

    tx(&console, dma, PAYLOAD, sizeof(GOOD) - 1);
    consumed(dma);
    tx(&console, dma, FOREIGN, sizeof(BAD) - 1);
    fault(log, FOREIGN, "foreign-domain", qemu);
    tx(&console, dma, WRITE_ONLY, sizeof(BAD) - 1);
    fault(log, WRITE_ONLY, "read-permission", qemu);
    reset(&console);
    unmap(&console, PAYLOAD);
    tx(&console, dma, PAYLOAD, sizeof(BAD) - 1);
    fault(log, PAYLOAD, "unmapped", qemu);
    map(&console, remap, PAYLOAD, VFIO_DMA_MAP_FLAG_READ);
    tx(&console, dma, PAYLOAD, sizeof(NEW) - 1);
    consumed(dma);
    reset(&console);
    unmap(&console, Q_IOVA);
    unmap(&console, PAYLOAD);
    unmap(&console, WRITE_ONLY);
    unmap(&block, PAYLOAD);
    unmap(&block, FOREIGN);
    CHECK(close(log) == 0);
    close_endpoint(block);
    close_endpoint(console);
    CHECK(munmap(dma, 4 * PAGE) == 0);
    puts("VIOMMU-UNMAP-DETACH-OK");
    return 0;
}
