#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <inttypes.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/io.h>
#include <sys/mman.h>
#include <unistd.h>

#define ECAM UINT64_C(0xe0000000)
#define APERTURE UINT64_C(0xd0000000)
#define MOVED UINT64_C(0xdd000000)
#define BRIDGE 9u
#define CF8 0xcf8
#define CFC 0xcfc
#define XHCI_ID UINT32_C(0x00141b36)

static void check(bool ok, const char *what)
{
    if (!ok) {
        fprintf(stderr, "HV-PCI-FAIL %s\n", what);
        exit(EXIT_FAILURE);
    }
}

static volatile void *map_page(int mem, uint64_t addr)
{
    void *p = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, mem, (off_t)addr);
    if (p == MAP_FAILED) {
        fprintf(stderr, "HV-PCI-FAIL mmap %#" PRIx64 ": %s\n", addr, strerror(errno));
        exit(EXIT_FAILURE);
    }
    return p;
}

static uint32_t cf8(unsigned bus, unsigned dev, unsigned fn, unsigned off)
{
    return UINT32_C(0x80000000) | bus << 16 | dev << 11 | fn << 8 | (off & 0xfc);
}

static uint32_t cfg(unsigned bus, unsigned dev, unsigned fn, unsigned off)
{
    outl(cf8(bus, dev, fn, off), CF8);
    return inl(CFC);
}

static void path_for(char *p, size_t n, unsigned bus, unsigned dev, const char *file)
{
    snprintf(p, n, "/sys/bus/pci/devices/0000:%02x:%02x.0/%s", bus, dev, file);
}

int main(void)
{
    char p[160], bdf[16], link[256];
    unsigned bus = 0, dev = 7;
    path_for(p, sizeof p, bus, dev, "config");
    int config = open(p, O_RDONLY);
    if (config < 0 && errno == ENOENT) {
        bus = 1;
        dev = 0;
        path_for(p, sizeof p, bus, dev, "config");
        config = open(p, O_RDONLY);
    }
    check(config >= 0, "Linux did not enumerate xHCI");
    uint32_t id = 0, ext = UINT32_MAX;
    check(pread(config, &id, sizeof id, 0) == (ssize_t)sizeof id && id == XHCI_ID,
          "Linux xHCI PCI identity");
    check(pread(config, &ext, sizeof ext, 0x100) == (ssize_t)sizeof ext && ext == 0,
          "Linux extended ECAM config access");
    close(config);
    path_for(p, sizeof p, bus, dev, "resource");
    FILE *resources = fopen(p, "r");
    uint64_t first, last, flags;
    check(resources && fscanf(resources, "%" SCNx64 " %" SCNx64 " %" SCNx64,
                              &first, &last, &flags) == 3 &&
          last - first == 0xffff && first >= APERTURE && last < ECAM &&
          (flags & 0x200) != 0,
          "Linux did not assign 64 KiB memory BAR");
    fclose(resources);
    path_for(p, sizeof p, 0, 1, "resource");
    resources = fopen(p, "r");
    uint64_t console_first, console_last;
    check(resources && fscanf(resources, "%" SCNx64 " %" SCNx64,
                              &console_first, &console_last) == 2 &&
          console_last - console_first == 0xffff && console_first >= APERTURE &&
          console_last < ECAM,
          "Linux did not size and assign console's 32-bit memory BAR");
    fclose(resources);

    // Unbind before editing configuration behind the PCI core's back.
    path_for(p, sizeof p, bus, dev, "driver");
    ssize_t n = readlink(p, link, sizeof link - 1);
    if (n >= 0) {
        link[n] = '\0';
        check(strstr(link, "/xhci_hcd") != NULL, "unexpected driver for xHCI");
        path_for(p, sizeof p, bus, dev, "driver/unbind");
        int unbind = open(p, O_WRONLY);
        n = snprintf(bdf, sizeof bdf, "0000:%02x:%02x.0", bus, dev);
        check(unbind >= 0 && write(unbind, bdf, (size_t)n) == n, "unbind xHCI");
        close(unbind);
    }

    check(ioperm(CF8, 8, 1) == 0, "enable configuration PIO");
    outl(0, CF8);
    check(inl(CFC) == UINT32_MAX, "disabled CONFIG_ADDRESS decoded");
    check(cfg(0, 0, 0, 8) >> 16 == 0x0600, "host bridge missing");
    check(cfg(0, BRIDGE, 0, 8) >> 8 == 0x060400, "PCIe bridge missing");
    check(cfg(bus, dev, 1, 0) == UINT32_MAX && cfg(255, 0, 0, 0) == UINT32_MAX,
          "absent function or bus responded to PIO");
    check(cfg(bus, dev, 0, 0) == XHCI_ID && inl(CF8) == cf8(bus, dev, 0, 0) &&
          cfg(bus, dev, 0, 8) >> 8 == 0x0c0330,
          "CONFIG_ADDRESS/DATA dword access");
    check(cfg(0, 1, 0, 0x10) == console_first, "virtio console BAR is not 32-bit memory");
    outl(cf8(bus, dev, 0, 0), CF8);
    check(inw(CFC) == 0x1b36 && inw(CFC + 2) == 0x0014 && inb(CFC + 1) == 0x1b,
          "CONFIG_DATA byte/word lanes");

    int mem = open("/dev/mem", O_RDWR | O_SYNC);
    check(mem >= 0, "open /dev/mem");
    volatile uint32_t *function = map_page(mem, ECAM + ((uint64_t)bus << 20) + ((uint64_t)dev << 15));
    volatile uint32_t *absent = map_page(mem, ECAM + ((uint64_t)bus << 20) + ((uint64_t)dev << 15) + 0x1000);
    check(function[0] == XHCI_ID && absent[0] == UINT32_MAX && function[0x100 / 4] == 0,
          "direct ECAM identity, absence, or extended register");
    function[0] = 0;
    check(cfg(bus, dev, 0, 0) == XHCI_ID, "writable vendor/device identity");
    volatile uint16_t *command = (volatile uint16_t *)(function + 1);
    uint16_t saved_cmd = *command;
    outl(cf8(bus, dev, 0, 4), CF8);
    outw(0, CFC);
    check(*command == 0, "PIO command write not visible through ECAM");
    uint32_t low = function[4], high = function[5];
    check((low & 15) == 4 && ((uint64_t)high << 32 | (low & ~15u)) == first,
          "Linux BAR0 assignment disagrees with config");
    function[4] = UINT32_MAX;
    function[5] = UINT32_MAX;
    check(cfg(bus, dev, 0, 0x10) == 0xffff0004 && cfg(bus, dev, 0, 0x14) == UINT32_MAX,
          "64-bit BAR sizing mask read across transports");
    function[4] = low;
    function[5] = high;

    volatile uint32_t *bridge = NULL;
    volatile uint16_t *bridge_command = NULL;
    uint16_t saved_bridge_command = 0;
    if (bus != 0) {
        bridge = map_page(mem, ECAM + ((uint64_t)BRIDGE << 15));
        bridge_command = (volatile uint16_t *)(bridge + 1);
        saved_bridge_command = *bridge_command;
        *bridge_command = saved_bridge_command | 2;
    }
    volatile uint32_t *old_mmio = map_page(mem, first);
    volatile uint32_t *new_mmio = map_page(mem, MOVED);
    check(*old_mmio == UINT32_MAX, "memory decoder active while command disabled");
    *command = 2;
    uint32_t caplen_version = *old_mmio;
    check(caplen_version != UINT32_MAX && (caplen_version >> 16) >= 0x0100 &&
          (caplen_version & 0xff) >= 0x20,
          "BAR does not expose xHCI capability registers");

    // A byte write to the upper Device Control lane via CONFIG_DATA must
    // reset only the endpoint. The port, bus number and sibling BAR survive.
    check((function[0x74 / 4] & (1u << 28)) && !(cfg(0, BRIDGE, 0, 0x74) & (1u << 28)),
          "PCIe FLR capability");
    old_mmio[0x78 / 4] = 1;
    outl(cf8(bus, dev, 0, 0x78), CF8);
    outb(0x80, CFC);
    check(old_mmio[0x78 / 4] == 1, "low Device Control lane triggered FLR");
    outb(0x80, CFC + 1);
    check(function[0] == XHCI_ID && *command == 0 && !(function[0x78 / 4] & 0x8000) &&
          *old_mmio == UINT32_MAX && cfg(0, 1, 0, 0x10) == console_first,
          "FLR left active decoding or changed topology");
    function[4] = low;
    function[5] = high;
    *command = 2;
    check(*old_mmio == caplen_version && old_mmio[0x78 / 4] == 0 && (old_mmio[0x44 / 4] & 1),
          "xHCI not reset after FLR");
    *command = 0;
    function[4] = (uint32_t)MOVED;
    *command = 2;
    check(*old_mmio == UINT32_MAX, "BAR retained stale GPA alias");
    if (bus == 0) {
        check(*new_mmio == caplen_version, "relocated root endpoint has no MMIO");
    } else {
        uint32_t windows = bridge[0x20 / 4];
        uint32_t buses = bridge[0x18 / 4];
        volatile uint16_t *control = (volatile uint16_t *)bridge + 0x3e / 2;
        check(*new_mmio == UINT32_MAX, "BAR outside bridge window routed");
        bridge[0x20 / 4] = ((uint32_t)MOVED & 0xfff00000) | ((uint32_t)MOVED >> 16);
        check(*new_mmio == caplen_version, "bridge window failed to route relocated BAR");
        *bridge_command = saved_bridge_command & (uint16_t)~2;
        check(*new_mmio == UINT32_MAX, "bridge memory-disable did not close window");
        *bridge_command = saved_bridge_command | 2;
        bridge[0x18 / 4] = (buses & 0xff0000ff) | 0x00010200;
        check(cfg(2, dev, 0, 0) == UINT32_MAX, "secondary beyond subordinate was forwarded");
        bridge[0x18 / 4] = (buses & 0xff0000ff) | 0x00020200;
        check(function[0] == UINT32_MAX && cfg(2, dev, 0, 0) == XHCI_ID,
              "secondary bus renumbering routed the wrong BDF");
        bridge[0x18 / 4] = buses;
        uint16_t saved_ctl = *control;
        *control = saved_ctl | 0x40;
        check(function[0] == UINT32_MAX && *new_mmio == UINT32_MAX,
              "secondary reset continued to forward transactions");
        *control = saved_ctl;
        check(function[0] == XHCI_ID && *command == 0 && *new_mmio == UINT32_MAX &&
              function[4] == 0xd0060004 && function[5] == 0,
              "secondary reset did not reset endpoint decoding");
        bridge[0x20 / 4] = windows;
    }
    *command = 0;
    function[4] = low;
    function[5] = high;
    *command = saved_cmd;
    if (bridge_command) *bridge_command = saved_bridge_command;
    outl(0, CF8);
    printf("HV-PCI-OK %s BAR32 BAR64 bridge-config ECAM CF8 MEM-decode\n", bus ? "bridge" : "flat");
    return 0;
}
