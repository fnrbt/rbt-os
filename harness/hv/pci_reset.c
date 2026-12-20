// Stock Linux drives the network queues. Only touch virtio-blk registers
// after unbinding the disk driver, with bus mastering disabled.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/ethtool.h>
#include <linux/pci_regs.h>
#include <linux/sockios.h>
#include <linux/virtio_config.h>
#include <linux/virtio_pci.h>
#include <net/if.h>
#include <sched.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <unistd.h>

#define CHECK(c) do { if (!(c)) { fprintf(stderr, "HV-PCI-RESET-FAIL %s: %s\n", #c, strerror(errno)); \
                                     exit(EXIT_FAILURE); } } while (0)

static void resize(const char *stage)
{
    int fd = socket(AF_INET, SOCK_DGRAM, 0);
    struct ethtool_ringparam ring = { .cmd = ETHTOOL_GRINGPARAM };
    struct ifreq req = { .ifr_name = "eth0" };
    req.ifr_data = (void *)&ring;
    CHECK(fd >= 0 && ioctl(fd, SIOCETHTOOL, &req) == 0);
    unsigned rx = ring.rx_pending, tx = ring.tx_pending;
    if (!strcmp(stage, "rx"))
        rx /= 2;
    else if (!strcmp(stage, "tx"))
        tx /= 2;
    else {
        CHECK(!strcmp(stage, "restore"));
        rx = ring.rx_max_pending;
        tx = ring.tx_max_pending;
    }
    CHECK(rx && tx && (rx != ring.rx_pending || tx != ring.tx_pending));
    ring.cmd = ETHTOOL_SRINGPARAM;
    ring.rx_pending = rx;
    ring.tx_pending = tx;
    CHECK(ioctl(fd, SIOCETHTOOL, &req) == 0);
    ring = (struct ethtool_ringparam){ .cmd = ETHTOOL_GRINGPARAM };
    CHECK(ioctl(fd, SIOCETHTOOL, &req) == 0);
    CHECK(ring.rx_pending == rx && ring.tx_pending == tx);
    printf("HV-PCI-RING %s cpu=%d rx=%u tx=%u\n", stage, sched_getcpu(), rx, tx);
    close(fd);
}

static void sysfs(const char *name, const char *s)
{
    int fd = open(name, O_WRONLY);
    CHECK(fd >= 0 && write(fd, s, strlen(s)) == (ssize_t)strlen(s));
    close(fd);
}

static unsigned long long rx_packets(void)
{
    FILE *f = fopen("/sys/class/net/eth0/statistics/rx_packets", "r");
    unsigned long long count;
    CHECK(f && fscanf(f, "%llu", &count) == 1);
    fclose(f);
    return count;
}

// CWD is the unbound disk's PCI function. Discover the common BAR from
// capabilities: QEMU and the nested VMM do not use the same BAR number.
static void flr(void)
{
    int cfg = open("config", O_RDWR);
    uint8_t header[256];
    CHECK(cfg >= 0 && pread(cfg, header, sizeof(header), 0) == sizeof(header));
    unsigned p = header[PCI_CAPABILITY_LIST];
    struct virtio_pci_cap cap = {0};
    for (unsigned n = 0; n < 48 && p >= 0x40 && p <= sizeof(header) - sizeof(cap); n++) {
        memcpy(&cap, header + p, sizeof(cap));
        if (cap.cap_vndr == PCI_CAP_ID_VNDR && cap.cfg_type == VIRTIO_PCI_CAP_COMMON_CFG)
            break;
        p = cap.cap_next;
    }
    CHECK(cap.cap_vndr == PCI_CAP_ID_VNDR && cap.cfg_type == VIRTIO_PCI_CAP_COMMON_CFG &&
          cap.bar < PCI_STD_NUM_BARS && cap.length >= sizeof(struct virtio_pci_common_cfg));
    // Force this method, so a fallback to bus reset cannot pass the test.
    sysfs("reset_method", "flr");
    uint16_t command = PCI_COMMAND_MEMORY;
    CHECK(pwrite(cfg, &command, 2, PCI_COMMAND) == 2);
    char name[32];
    snprintf(name, sizeof(name), "resource%u", cap.bar);
    int bar = open(name, O_RDWR | O_SYNC);
    CHECK(bar >= 0);
    size_t len = cap.offset + sizeof(struct virtio_pci_common_cfg);
    uint8_t *base = mmap(NULL, len, PROT_READ | PROT_WRITE, MAP_SHARED, bar, 0);
    CHECK(base != MAP_FAILED);
    volatile struct virtio_pci_common_cfg *common = (void *)(base + cap.offset);
    common->device_status = 0;
    CHECK(common->device_status == 0);
    common->device_status = VIRTIO_CONFIG_S_ACKNOWLEDGE;
    common->queue_select = 0;
    uint16_t max = common->queue_size;
    CHECK(max > 8);
    common->queue_size = 8;
    CHECK(common->device_status == VIRTIO_CONFIG_S_ACKNOWLEDGE && common->queue_size == 8);
    unsigned long long before = rx_packets();
    sysfs("reset", "1");
    unsigned long long after = rx_packets();
    CHECK(after > before);
    CHECK(common->device_status == 0 && !common->queue_enable && common->queue_size == max);
    CHECK(pread(cfg, &command, 2, PCI_COMMAND) == 2 && command == PCI_COMMAND_MEMORY);
    munmap(base, len);
    close(bar);
    close(cfg);
    printf("HV-PCI-FLR cpu=%d status=0 queue=%u rx=%llu\n", sched_getcpu(), max, after - before);
}

int main(int argc, char **argv)
{
    CHECK(argc == 2);
    if (!strcmp(argv[1], "flr")) flr();
    else resize(argv[1]);
    return 0;
}
