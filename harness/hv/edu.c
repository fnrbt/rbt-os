// Same EDU transfer on bare Linux/VFIO and in the nested guest. The guest
// receives a fixed register window, not access to the host PCI config space.
#include <fcntl.h>
#include <linux/vfio.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <unistd.h>

#define PAGE 4096
#define IOVA 0x400000000ULL
#define CHECK(c) do { if (!(c)) { perror(#c); exit(1); } } while (0)
static volatile uint32_t *bar;
static volatile uint8_t *data;
static int container, dev;
static struct vfio_region_info cfg = { .argsz = sizeof(cfg), .index = VFIO_PCI_CONFIG_REGION_INDEX };

static void *window(int fd, off_t offset, size_t size)
{
    void *p = mmap(NULL, size, PROT_READ | PROT_WRITE,
                   fd < 0 ? MAP_PRIVATE | MAP_ANONYMOUS : MAP_SHARED, fd, offset);
    CHECK(p != MAP_FAILED);
    return p;
}

static void command(uint16_t cmd)
{
    CHECK(pwrite(dev, &cmd, sizeof(cmd), cfg.offset + 4) == sizeof(cmd));
}

static void attach(const char *group)
{
    container = open("/dev/vfio/vfio", O_RDWR);
    CHECK(container >= 0 && ioctl(container, VFIO_GET_API_VERSION) == VFIO_API_VERSION);
    int g = open(group, O_RDWR);
    CHECK(g >= 0 && ioctl(g, VFIO_GROUP_SET_CONTAINER, &container) == 0);
    CHECK(ioctl(container, VFIO_SET_IOMMU, VFIO_TYPE1v2_IOMMU) == 0);
    dev = ioctl(g, VFIO_GROUP_GET_DEVICE_FD, "0000:00:06.0");
    CHECK(dev >= 0 && ioctl(dev, VFIO_DEVICE_GET_REGION_INFO, &cfg) == 0);
    uint32_t id;
    CHECK(pread(dev, &id, sizeof(id), cfg.offset) == sizeof(id) && id == 0x11e81234);
    struct vfio_region_info r = { .argsz = sizeof(r), .index = VFIO_PCI_BAR0_REGION_INDEX };
    CHECK(ioctl(dev, VFIO_DEVICE_GET_REGION_INFO, &r) == 0 && r.size == (1 << 20));
    bar = window(dev, r.offset, PAGE);
    data = window(-1, 0, 2 * PAGE);
    for (int i = 0; i < 2; i++) {
        struct vfio_iommu_type1_dma_map m = { .argsz = sizeof(m), .size = PAGE,
            .flags = i ? VFIO_DMA_MAP_FLAG_WRITE : VFIO_DMA_MAP_FLAG_READ,
            .vaddr = (uintptr_t)data + i * PAGE, .iova = IOVA + i * PAGE };
        CHECK(ioctl(container, VFIO_IOMMU_MAP_DMA, &m) == 0);
    }
    command(0x406);
}

static void dma(uint64_t from, uint64_t to, uint64_t cmd)
{
    volatile uint64_t *regs = (volatile uint64_t *)(bar + 0x80 / 4);
    regs[0] = from;
    regs[1] = to;
    regs[2] = PAGE;
    __sync_synchronize();
    regs[3] = cmd;
    for (int n = 0; n < 300 && (regs[3] & 1); n++) usleep(10000);
    CHECK(!(regs[3] & 1));
    __sync_synchronize();
}

int main(int argc, char **argv)
{
    if (argc == 2) attach(argv[1]);
    else {
        int fd = open("/dev/mem", O_RDWR | O_SYNC);
        CHECK(fd >= 0);
        bar = window(fd, 0xd1000000, PAGE);
        data = window(fd, IOVA, 2 * PAGE);
    }
    CHECK(bar[0] == 0x010000ed);
    uint32_t seed;
    int rng = open("/dev/urandom", O_RDONLY);
    CHECK(rng >= 0 && read(rng, &seed, sizeof(seed)) == sizeof(seed));
    bar[1] = seed;
    CHECK(bar[1] == ~seed);
    for (int i = 0; i < PAGE; i++) {
        data[i] = (uint8_t)(seed + 37 * i + (i >> 8));
        data[PAGE + i] = ~data[i];
    }
    dma(IOVA, 0x40000, 1);
    dma(0x40000, IOVA + PAGE, 3);
    for (int i = 0; i < PAGE; i++) CHECK(data[i] == data[PAGE + i]);
    if (argc == 2) {
        command(0x402);
        struct vfio_iommu_type1_dma_unmap u = { .argsz = sizeof(u), .iova = IOVA, .size = 2 * PAGE };
        CHECK(ioctl(container, VFIO_IOMMU_UNMAP_DMA, &u) == 0 && u.size == 2 * PAGE);
    } else {
        // Write to an address with no translation. Completion is not a
        // verdict: L1 checks the remapper's fault and the host checks QEMU.
        dma(0x40000, IOVA + 2 * PAGE, 3);
    }
    printf("EDU-DMA-OK 4096 seed=%08x\n", seed);
    return 0;
}
