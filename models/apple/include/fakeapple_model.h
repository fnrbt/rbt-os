#ifndef FAKEAPPLE_MODEL_H
#define FAKEAPPLE_MODEL_H

#include <stdint.h>

#define FAKEAPPLE_ABI_VERSION 1

/* Device IDs for MMIO dispatch */
enum fakeapple_dev_id {
    FA_DEV_UART0      = 0,  /* 0x235200000: apple,s5l-uart */
    FA_DEV_AIC        = 1,  /* 0x23b100000 (M1 AICv1) or 0x23b0c0000 (M2 AICv2 core) */
    FA_DEV_AIC2_EVENT = 2,  /* 0x23b0c8000 (M2 AICv2 event) */
    FA_DEV_PMGR       = 3,  /* 0x23b700000: apple,pmgr + CPU RVBAR/START */
    FA_DEV_WDT        = 4,  /* 0x23d2b0000: apple,wdt */
    FA_DEV_SMC        = 5,  /* 0x23e400000: apple,smc reg0 */
    FA_DEV_SMC_SRAM   = 6,  /* 0x23fe00000: apple,smc sram (1 MiB) */
    FA_DEV_SMC_MBOX   = 7,  /* 0x23e408000: apple,asc-mailbox-v4 (SMC) */
    FA_DEV_ANS_COPROC = 8,  /* 0x277400000: apple,nvme-ans2 "ans" */
    FA_DEV_ANS_MBOX   = 9,  /* 0x277408000: apple,asc-mailbox-v4 (ANS2) */
    FA_DEV_SART       = 10, /* 0x27bc50000: apple,sart */
    FA_DEV_ANS_NVME   = 11, /* 0x27bcc0000: apple,nvme-ans2 "nvme" */
    FA_DEV_DART       = 12, /* 0x235004000: apple,t8103-dart / apple,t8110-dart */
    FA_DEV_PMGR_MINI  = 13, /* 0x23d280000: mini pmgr */
};

/* Apple IMP-DEF system register IDs */
enum fakeapple_sysreg_id {
    FA_SYSREG_IPI_RR_LOCAL  = 1, /* S3_5_C15_C0_0 */
    FA_SYSREG_IPI_RR_GLOBAL = 2, /* S3_5_C15_C0_1 */
    FA_SYSREG_IPI_SR        = 3, /* S3_5_C15_C1_1 */
    FA_SYSREG_VM_TMR_FIQ    = 4, /* S3_5_C15_C1_3 */
    FA_SYSREG_IPI_CR        = 5, /* S3_5_C15_C3_1 */
    FA_SYSREG_PMCR0         = 6, /* S3_1_C15_C0_0 */
    FA_SYSREG_UPMCR0        = 7, /* S3_7_C15_C0_4 */
    FA_SYSREG_UPMSR         = 8, /* S3_7_C15_C6_4 */
};

/* SoC profiles */
#define FA_SOC_M1_T8103  0
#define FA_SOC_M2_T8112  1

typedef struct fakeapple_host {
    void *opaque;
    int      (*dma_read)(void *opaque, uint64_t paddr, void *buf, uint64_t len);
    int      (*dma_write)(void *opaque, uint64_t paddr, const void *buf, uint64_t len);
    void     (*set_cpu_irq)(void *opaque, int cpu, int level);
    void     (*set_cpu_fiq)(void *opaque, int cpu, int level);
    void     (*uart_tx)(void *opaque, uint8_t ch);
    void     (*power_off)(void *opaque, int is_reboot);
    void     (*start_cpu)(void *opaque, int cpu, uint64_t rvbar);
    int      (*current_cpu)(void *opaque);
    int      (*disk_read)(void *opaque, uint64_t offset, void *buf, uint64_t len);
    int      (*disk_write)(void *opaque, uint64_t offset, const void *buf, uint64_t len);
    uint64_t disk_size;
    int      num_cpus;
    int      soc_profile;
} fakeapple_host;

uint32_t fakeapple_abi_version(void);
void    *fakeapple_create(const fakeapple_host *host);
void     fakeapple_destroy(void *m);
uint64_t fakeapple_mmio_read(void *m, int dev_id, uint64_t off, uint32_t size);
void     fakeapple_mmio_write(void *m, int dev_id, uint64_t off, uint64_t val, uint32_t size);
uint64_t fakeapple_sysreg_read(void *m, int cpu, uint32_t reg_id);
void     fakeapple_sysreg_write(void *m, int cpu, uint32_t reg_id, uint64_t val);
void     fakeapple_uart_rx_push(void *m, uint8_t ch);
void     fakeapple_set_hw_irq(void *m, int die, int irq, int level);
int      fakeapple_get_stats(void *m, char *buf, int buflen);

#endif
