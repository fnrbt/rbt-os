// SPDX-License-Identifier: GPL-2.0
/*
 * Guest-side smoke test for fsc-intel-gpu + stub_model.so: BAR roundtrips,
 * delegated config space, MSI, DMA both ways, virtual-clock timer IRQs.
 * Prints "fsc_smoke: ..." lines; the final line is "fsc_smoke: RESULT PASS|FAIL".
 */
#include <linux/module.h>
#include <linux/pci.h>
#include <linux/interrupt.h>
#include <linux/dma-mapping.h>
#include <linux/delay.h>
#include <linux/io.h>
#include <linux/ktime.h>

#define CTRL_MAGIC     0x00
#define CTRL_DMA_ADDR  0x08
#define CTRL_DMA_LEN   0x10
#define CTRL_DMA_CMD   0x14
#define CTRL_DMA_RC    0x18
#define CTRL_DMA_HASH  0x20
#define CTRL_PERIOD    0x30
#define CTRL_TICKS     0x38
#define CTRL_IRQS      0x3c
#define CTRL_IRQ_EN    0x40
#define CTRL_LAST_TICK 0x48
#define CTRL_NOW       0x50

static atomic_t irq_count = ATOMIC_INIT(0);
static void *dma_buf;          /* deliberately kept on remove: read at QEMU exit */
static dma_addr_t dma_handle;
static int failures;

#define CHECK(cond, fmt, ...) do { \
	if (cond) pr_info("fsc_smoke: ok   " fmt "\n", ##__VA_ARGS__); \
	else { failures++; pr_info("fsc_smoke: FAIL " fmt "\n", ##__VA_ARGS__); } \
} while (0)

static void __iomem *irq_bar0;  /* CTRL_IRQS: tells our interrupts from a shared line's */
static u32 irq_seen;

static irqreturn_t fsc_irq(int irq, void *dev)
{
	/* The INTx line can be shared (pci=nomsi; under KVM other devices'
	 * interrupts arrive here too).  Count only calls where the device's
	 * raised counter moved, so "handled <= raised" holds. */
	u32 n = ioread32(irq_bar0 + CTRL_IRQS);

	if (n == irq_seen)
		return IRQ_NONE;
	irq_seen = n;
	atomic_inc(&irq_count);
	return IRQ_HANDLED;
}

static u64 fnv1a(const u8 *p, size_t n)
{
	u64 h = 0xcbf29ce484222325ull;
	while (n--) { h ^= *p++; h *= 0x100000001b3ull; }
	return h;
}

static int fsc_probe(struct pci_dev *pdev, const struct pci_device_id *id)
{
	void __iomem *bar0, *bar2;
	u32 v32, ticks0, ticks1, irqs_dev;
	u64 v64, now0, now1, h;
	ktime_t k0, k1;
	int rc, nvec, irqs;
	u16 msi_ctl;

	rc = pcim_enable_device(pdev);
	if (rc)
		return rc;
	pci_set_master(pdev);
	bar0 = pcim_iomap(pdev, 0, 0);
	bar2 = pcim_iomap(pdev, 2, 0);
	if (!bar0 || !bar2)
		return -ENOMEM;
	pr_info("fsc_smoke: bar0 %pR\n", &pdev->resource[0]);
	pr_info("fsc_smoke: bar2 %pR\n", &pdev->resource[2]);

	CHECK(ioread32(bar0 + CTRL_MAGIC) == 0x51435346, "bar0 magic 0x%08x",
	      ioread32(bar0 + CTRL_MAGIC));

	/* BAR roundtrips, all access sizes */
	writeq(0xdeadbeefcafef00dull, bar0 + 0x1000);
	v64 = readq(bar0 + 0x1000);
	CHECK(v64 == 0xdeadbeefcafef00dull, "bar0 64-bit roundtrip @0x1000 = 0x%llx", v64);
	iowrite32(0x12345678, bar0 + 0x2004);
	v32 = ioread32(bar0 + 0x2004);
	CHECK(v32 == 0x12345678, "bar0 32-bit roundtrip @0x2004 = 0x%08x", v32);
	iowrite16(0xbeef, bar0 + 0x3002);
	iowrite8(0x5a, bar0 + 0x3001);
	v32 = ioread32(bar0 + 0x3000);
	CHECK(v32 == 0xbeef5a00, "bar0 16+8-bit writes read back as dword 0x%08x", v32);
	writeq(0x0123456789abcdefull, bar2 + 0x0ff00000);
	v64 = readq(bar2 + 0x0ff00000);
	CHECK(v64 == 0x0123456789abcdefull, "bar2 64-bit roundtrip @0xff00000 = 0x%llx", v64);

	/* config space delegated to the model */
	pci_read_config_dword(pdev, 0x40, &v32);
	CHECK(v32 == 0xf5c0f5c0, "config 0x40 (model-claimed) = 0x%08x", v32);
	pci_write_config_dword(pdev, 0x60, 0xa5a5f00d);
	pci_read_config_dword(pdev, 0x60, &v32);
	CHECK(v32 == 0xa5a5f00d, "config 0x60 write/readback via model = 0x%08x", v32);
	pci_read_config_dword(pdev, 0x44, &v32);
	pr_info("fsc_smoke: model has seen %u config writes\n", v32);

	/* MSI */
	nvec = pci_alloc_irq_vectors(pdev, 1, 1, PCI_IRQ_MSI | PCI_IRQ_INTX);
	CHECK(nvec == 1, "pci_alloc_irq_vectors(MSI|INTX) = %d (msi=%d)", nvec, pdev->msi_enabled);
	if (nvec < 1)
		return -ENODEV;
	irq_bar0 = bar0;
	irq_seen = ioread32(bar0 + CTRL_IRQS);
	rc = request_irq(pci_irq_vector(pdev, 0), fsc_irq, IRQF_SHARED, "fsc_smoke", pdev);
	CHECK(rc == 0, "request_irq(%d) rc=%d", pci_irq_vector(pdev, 0), rc);
	pci_read_config_word(pdev, pdev->msi_cap + PCI_MSI_FLAGS, &msi_ctl);
	pr_info("fsc_smoke: msi cap at 0x%x flags 0x%04x (enabled=%d)\n",
		pdev->msi_cap, msi_ctl, !!(msi_ctl & PCI_MSI_FLAGS_ENABLE));

	/* DMA: device reads a string the guest wrote */
	dma_buf = dma_alloc_coherent(&pdev->dev, 4096, &dma_handle, GFP_KERNEL);
	if (!dma_buf)
		return -ENOMEM;
	memset(dma_buf, 0, 4096);
	snprintf(dma_buf, 64, "FSC-GUEST-DMA phys=0x%llx", (u64)dma_handle);
	h = fnv1a(dma_buf, 64);
	writeq(dma_handle, bar0 + CTRL_DMA_ADDR);
	iowrite32(64, bar0 + CTRL_DMA_LEN);
	iowrite32(1, bar0 + CTRL_DMA_CMD);
	CHECK(ioread32(bar0 + CTRL_DMA_RC) == 0 && readq(bar0 + CTRL_DMA_HASH) == h,
	      "device DMA read of guest buffer @0x%llx: rc=%u hash=0x%llx (guest 0x%llx)",
	      (u64)dma_handle, ioread32(bar0 + CTRL_DMA_RC), readq(bar0 + CTRL_DMA_HASH), h);
	/* DMA: device writes into guest memory */
	writeq(dma_handle + 2048, bar0 + CTRL_DMA_ADDR);
	iowrite32(32, bar0 + CTRL_DMA_LEN);
	iowrite32(2, bar0 + CTRL_DMA_CMD);
	CHECK(!memcmp(dma_buf + 2048, "FSC-STUB-DMA-WRITE", 18),
	      "device DMA write into guest @0x%llx: \"%.18s\"", (u64)dma_handle + 2048,
	      (char *)dma_buf + 2048);
	/* leave DMA_ADDR pointing at the guest string for the exit-time read */
	writeq(dma_handle, bar0 + CTRL_DMA_ADDR);
	iowrite32(64, bar0 + CTRL_DMA_LEN);
	iowrite32(1, bar0 + CTRL_DMA_CMD);

	/* timer on the virtual clock, raising MSI */
	iowrite32(1000000, bar0 + CTRL_PERIOD);       /* 1 ms */
	ticks0 = ioread32(bar0 + CTRL_TICKS);
	now0 = readq(bar0 + CTRL_NOW);
	k0 = ktime_get();
	atomic_set(&irq_count, 0);
	iowrite32(1, bar0 + CTRL_IRQ_EN);
	msleep(500);
	iowrite32(0, bar0 + CTRL_IRQ_EN);
	k1 = ktime_get();
	now1 = readq(bar0 + CTRL_NOW);
	ticks1 = ioread32(bar0 + CTRL_TICKS);
	irqs_dev = ioread32(bar0 + CTRL_IRQS);
	irqs = atomic_read(&irq_count);
	pr_info("fsc_smoke: timer: ticks %u -> %u over %lld ns virtual (guest ktime %lld ns)\n",
		ticks0, ticks1, now1 - now0, ktime_to_ns(ktime_sub(k1, k0)));
	CHECK(ticks1 - ticks0 >= 100, "timer ticks in 500 ms at 1 ms period: %u", ticks1 - ticks0);
	CHECK(irqs >= 100 && irqs <= irqs_dev, "%s interrupts handled %d (device raised %u)", pdev->msi_enabled ? "MSI" : "INTx",
	      irqs, irqs_dev);
	iowrite32(10000000, bar0 + CTRL_PERIOD);      /* back to 10 ms */

	pr_info("fsc_smoke: RESULT %s (%d failures)\n", failures ? "FAIL" : "PASS", failures);
	return 0;
}

static const struct pci_device_id fsc_ids[] = {
	{ PCI_DEVICE(0x8086, 0x4680) },
	{ }
};
MODULE_DEVICE_TABLE(pci, fsc_ids);

static struct pci_driver fsc_driver = {
	.name = "fsc_smoke",
	.id_table = fsc_ids,
	.probe = fsc_probe,
};
module_pci_driver(fsc_driver);
MODULE_LICENSE("GPL");
MODULE_DESCRIPTION("fsc-intel-gpu smoke test");
