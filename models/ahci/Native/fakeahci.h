#ifndef FAKEAHCI_H
#define FAKEAHCI_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define FAKEAHCI_ABI_VERSION 1u

/*
 * Host platform callbacks for DMA, level-triggered IRQ, clock, and logging.
 * Return 0 from dma_read/dma_write on success, non-zero on DMA fault.
 */
typedef struct fakeahci_host {
    void *opaque;
    int (*dma_read)(void *opaque, uint64_t addr, void *dst, uint64_t len);
    int (*dma_write)(void *opaque, uint64_t addr, const void *src, uint64_t len);
    void (*irq_set_level)(void *opaque, int asserted);
    int64_t (*clock_now_ns)(void *opaque);
    void (*log)(void *opaque, const char *message);
} fakeahci_host;

/*
 * Controller creation parameters. Set struct_size = sizeof(fakeahci_config).
 * Strings may be NULL to use defaults.
 */
typedef struct fakeahci_config {
    uint32_t struct_size;
    uint32_t port_count;          /* 1..32 (default 2) */
    uint32_t command_slots;       /* 1..32 (default 32) */
    uint32_t supports_64bit;      /* non-zero for CAP.S64A=1 */
    uint32_t bios_owned;          /* non-zero for BOHC.BOS=1 at power-on */
    uint64_t default_disk_sectors;/* 0 leaves ports empty */
    const char *serial_prefix;
    const char *model;
    const char *firmware;
} fakeahci_config;

/*
 * Execution counters snapshot. Set struct_size = sizeof(fakeahci_stats).
 */
typedef struct fakeahci_stats {
    uint32_t struct_size;
    uint32_t reserved;
    uint64_t commands_completed;
    uint64_t commands_errored;
    uint64_t flushes;
    uint64_t bytes_read;
    uint64_t bytes_written;
    uint64_t hba_resets;
    uint64_t com_resets;
} fakeahci_stats;

typedef void *fakeahci_handle;

uint32_t fakeahci_abi_version(void);

fakeahci_handle fakeahci_create(const fakeahci_host *host,
                                const fakeahci_config *config);
void fakeahci_destroy(fakeahci_handle handle);

uint64_t fakeahci_bar_size(fakeahci_handle handle);
uint32_t fakeahci_port_count(fakeahci_handle handle);

void fakeahci_reset(fakeahci_handle handle);

uint32_t fakeahci_mmio_read32(fakeahci_handle handle, uint64_t offset);
void fakeahci_mmio_write32(fakeahci_handle handle, uint64_t offset, uint32_t value);

void fakeahci_mmio_read(fakeahci_handle handle, uint64_t offset, void *buf, uint32_t len);
void fakeahci_mmio_write(fakeahci_handle handle, uint64_t offset, const void *buf, uint32_t len);

int fakeahci_irq_asserted(fakeahci_handle handle);

int fakeahci_attach_disk(fakeahci_handle handle,
                         uint32_t port,
                         uint64_t sector_count,
                         const char *serial,
                         const char *model,
                         const char *firmware,
                         uint64_t wwn);
int fakeahci_detach_disk(fakeahci_handle handle, uint32_t port);

int fakeahci_get_stats(fakeahci_handle handle, fakeahci_stats *out);

#ifdef __cplusplus
}
#endif

#endif /* FAKEAHCI_H */
