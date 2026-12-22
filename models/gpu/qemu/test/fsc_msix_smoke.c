// SPDX-License-Identifier: GPL-2.0
/*
 * Guest-side test for fsc-pci-model + stub_msix_model.so: PCIe capability
 * (link status via pcie_capability_read_word), PM capability, MSI-X on all
 * vectors incl. masking/PBA, MSI, level-triggered INTx, the NIC path (ARP
 * to QEMU user-net's gateway: TX, RX, flow control, no re-entrancy), the
 * auxiliary GSI line, and library isolation.  Handles several devices.
 * Prints "fsc_msix_smoke: RESULT PASS" / "RESULT FAIL".
 */
#include <linux/module.h>
#include <linux/pci.h>
#include <linux/interrupt.h>
#include <linux/delay.h>
#include <linux/io.h>
#include <linux/acpi.h>
#include <linux/etherdevice.h>
#include <asm/msr.h>
#include <asm/tsc.h>

#define VID 0x1b36
#define DID 0x00fc
#define NVEC 8

static int fails;     /* per device: reset in probe (probes are serialized) */
#define CHECK(c, ...) do { if (!(c)) { fails++; pr_err("fsc_msix_smoke: FAIL " __VA_ARGS__); } } while (0)

struct ctx {
	struct pci_dev *pdev;
	void __iomem *r, *t;	/* BAR0 regs, BAR3 MSI-X table/PBA */
	atomic_t cnt[NVEC];
	atomic_t intx;
	atomic_t aux;
	u32 aux_line;		/* the line test_aux_line drives */
};

static int wait_cnt(atomic_t *a, int want);

static ulong aux_mmio = 0xfed50000;
module_param(aux_mmio, ulong, 0444);

/* fixed windows outside any BAR, decoded even with PCI memory decode off */
static void test_aux_mmio(struct pci_dev *pdev, void __iomem *r)
{
	u32 n = ioread32(r + 0x58), i;
	u16 cmd;

	for (i = 0; i < n; i++) {
		void __iomem *w = ioremap(aux_mmio + i * 0x10000, 0x10000);
		u32 magic;

		CHECK(w, "ioremap aux window %u\n", i);
		if (!w)
			return;
		pci_read_config_word(pdev, PCI_COMMAND, &cmd);
		pci_write_config_word(pdev, PCI_COMMAND, cmd & ~PCI_COMMAND_MEMORY);
		magic = ioread32(w);
		iowrite32(0xa5a50000 | i, w + 0x100);
		iowrite8(0x5a, w + 0x105);
		CHECK(magic == 0x47504930 + i, "aux window %u magic %#x (decode off)\n", i, magic);
		CHECK(ioread32(w + 0x100) == (0xa5a50000 | i), "aux window %u readback %#x\n", i,
		      ioread32(w + 0x100));
		CHECK(ioread8(w + 0x105) == 0x5a && ioread16(w + 0x104) == 0x5a00,
		      "aux window %u byte/word access\n", i);
		pci_write_config_word(pdev, PCI_COMMAND, cmd);
		iounmap(w);
	}
	if (n)
		pr_info("fsc_msix_smoke: %s aux MMIO %u window(s) at %#lx ok (PCI decode off)\n",
			pci_name(pdev), n, aux_mmio);
}
static irqreturn_t vec_irq(int irq, void *data);

static irqreturn_t aux_irq(int irq, void *data)
{
	struct ctx *c = data;

	iowrite32(c->aux_line << 8, c->r + 0x40);	/* deassert the aux line */
	atomic_inc(&c->aux);
	return IRQ_HANDLED;
}

/* aux line `line` (stub reg 0x40 bits 9:8) wired to GSI gsi */
static void test_aux_line(struct ctx *c, u32 gsi, u32 line)
{
	int irq, err;

	if (!gsi)
		return;
	irq = acpi_register_gsi(NULL, gsi, ACPI_LEVEL_SENSITIVE, ACPI_ACTIVE_LOW);
	CHECK(irq > 0, "acpi_register_gsi(%u) = %d\n", gsi, irq);
	if (irq <= 0)
		return;
	atomic_set(&c->aux, 0);
	c->aux_line = line;
	err = request_irq(irq, aux_irq, 0, "fsc_msix_smoke-aux", c);	/* not shared */
	CHECK(!err, "aux request_irq %d\n", err);
	if (err)
		return;
	iowrite32(line << 8 | 1, c->r + 0x40);
	CHECK(wait_cnt(&c->aux, 1) == 1, "aux GSI %u not delivered\n", gsi);
	msleep(20);
	CHECK(atomic_read(&c->aux) == 1, "aux GSI count %d (storm?)\n", atomic_read(&c->aux));
	iowrite32(line << 8 | 1, c->r + 0x40);
	CHECK(wait_cnt(&c->aux, 2) == 2, "aux GSI second assert not delivered\n");
	pr_info("fsc_msix_smoke: %s aux line %u GSI %u (irq %d) level ok\n", pci_name(c->pdev),
		line, gsi, irq);
	free_irq(irq, c);
}

static void test_aux(struct ctx *c)
{
	u32 v = ioread32(c->r + 0x48);

	test_aux_line(c, v & 0xff, 0);
	test_aux_line(c, (v >> 8) & 0xff, 1);
}

/* ARP who-has 10.0.2.2 (QEMU user-net gateway) from 10.0.2.15 */
static int build_arp(u8 *f, const u8 *mac)
{
	static const u8 ip_src[4] = { 10, 0, 2, 15 }, ip_dst[4] = { 10, 0, 2, 2 };

	memset(f, 0xff, 6);
	memcpy(f + 6, mac, 6);
	f[12] = 0x08; f[13] = 0x06;
	f[14] = 0; f[15] = 1; f[16] = 8; f[17] = 0; f[18] = 6; f[19] = 4;
	f[20] = 0; f[21] = 1;
	memcpy(f + 22, mac, 6);
	memcpy(f + 28, ip_src, 4);
	memset(f + 32, 0, 6);
	memcpy(f + 38, ip_dst, 4);
	memset(f + 42, 0, 18);
	return 60;
}

static void test_nic(struct ctx *c)
{
	struct pci_dev *pdev = c->pdev;
	u8 mac[6], f[64];
	u32 lo, hi;
	int n, i, got = 0, arp_ok = 0, len;

	if (!ioread32(c->r + 0x4c))
		return;
	lo = ioread32(c->r + 0x28);
	hi = ioread32(c->r + 0x2c);
	for (i = 0; i < 4; i++)
		mac[i] = lo >> (8 * i);
	mac[4] = hi;
	mac[5] = hi >> 8;
	pr_info("fsc_msix_smoke: %s NIC mac %pM link %u\n", pci_name(pdev), mac, ioread32(c->r + 0x38));
	CHECK(is_valid_ether_addr(mac), "bad mac %pM\n", mac);

	n = pci_alloc_irq_vectors(pdev, NVEC, NVEC, PCI_IRQ_MSIX);
	CHECK(n == NVEC, "nic msix alloc %d\n", n);
	if (n != NVEC)
		return;
	atomic_set(&c->cnt[1], 0);
	CHECK(!request_irq(pci_irq_vector(pdev, 1), vec_irq, 0, "fsc_msix_smoke-rx", &c->cnt[1]), "rx irq\n");

	/* 4 requests; the RX ring has 2 slots: 2 frames must wait (refused,
	 * queued by QEMU) until we free slots -> rx_ready -> bottom half */
	len = build_arp(f, mac);
	for (i = 0; i < 4; i++) {
		memcpy_toio(c->r + 0x1000, f, len);
		iowrite32(len, c->r + 0x20);
		CHECK(ioread32(c->r + 0x24) == 1, "tx %d not accepted\n", i);
	}
	for (i = 0; i < 200 && got < 4; i++) {
		int slot;

		for (slot = 0; slot < 2; slot++) {
			u32 l = ioread32(c->r + 0x30 + 4 * slot);
			u8 rx[64];

			if (!l)
				continue;
			memcpy_fromio(rx, c->r + 0x2000 + 0x800 * slot, min_t(u32, l, sizeof(rx)));
			if (l >= 42 && rx[12] == 0x08 && rx[13] == 0x06 && rx[21] == 2 &&
			    rx[28] == 10 && rx[29] == 0 && rx[30] == 2 && rx[31] == 2 &&
			    ether_addr_equal(rx, mac))
				arp_ok++;
			got++;
			iowrite32(0, c->r + 0x30 + 4 * slot);	/* free: may call rx_ready */
		}
		msleep(5);
	}
	pr_info("fsc_msix_smoke: %s NIC rx %d frames, %d ARP replies from 10.0.2.2, refused %u, rx irqs %d, re-entries %u\n",
		pci_name(pdev), got, arp_ok, ioread32(c->r + 0x54), atomic_read(&c->cnt[1]),
		ioread32(c->r + 0x3c));
	CHECK(arp_ok == 4, "ARP replies %d of 4\n", arp_ok);
	CHECK(ioread32(c->r + 0x54) >= 1, "flow control not exercised (nothing refused)\n");
	CHECK(ioread32(c->r + 0x3c) == 0, "net_receive re-entered %u times\n", ioread32(c->r + 0x3c));
	free_irq(pci_irq_vector(pdev, 1), &c->cnt[1]);
	pci_free_irq_vectors(pdev);
}

static irqreturn_t vec_irq(int irq, void *data)
{
	atomic_t *c = data;

	atomic_inc(c);
	return IRQ_HANDLED;
}

static irqreturn_t intx_irq(int irq, void *data)
{
	struct ctx *c = data;
	u32 st = ioread32(c->r + 0x1c);

	if (!st)
		return IRQ_NONE;
	if (st & 1)
		iowrite32(0, c->r + 0x08);	/* deassert the level */
	atomic_inc(&c->intx);
	return IRQ_HANDLED;
}

static int wait_cnt(atomic_t *a, int want)
{
	int i;

	for (i = 0; i < 200 && atomic_read(a) < want; i++)
		msleep(5);
	return atomic_read(a);
}

static void test_msix(struct ctx *c)
{
	struct pci_dev *pdev = c->pdev;
	int n, v;

	n = pci_alloc_irq_vectors(pdev, NVEC, NVEC, PCI_IRQ_MSIX);
	CHECK(n == NVEC, "msix alloc %d\n", n);
	if (n != NVEC)
		return;
	CHECK(ioread32(c->r + 0x0c) == 2, "irq mode %u, want MSI-X\n", ioread32(c->r + 0x0c));
	for (v = 0; v < NVEC; v++) {
		atomic_set(&c->cnt[v], 0);
		CHECK(!request_irq(pci_irq_vector(pdev, v), vec_irq, 0, "fsc_msix_smoke", &c->cnt[v]),
		      "request_irq vec %d\n", v);
	}
	for (v = 0; v < NVEC; v++) {
		iowrite32(v, c->r + 0x04);
		CHECK(wait_cnt(&c->cnt[v], 1) == 1, "msix vector %d count %d\n", v, atomic_read(&c->cnt[v]));
	}
	pr_info("fsc_msix_smoke: msix %d vectors delivered\n", NVEC);

	/* mask entry 5 in the table: raise -> PBA bit, no irq; unmask -> irq */
	iowrite32(5, c->r + 0x10);
	CHECK(ioread32(c->r + 0x14) == 0, "vector 5 masked before test\n");
	iowrite32(ioread32(c->t + 5 * 16 + 12) | 1, c->t + 5 * 16 + 12);
	CHECK(ioread32(c->r + 0x14) == 1, "host does not report vector 5 masked\n");
	iowrite32(5, c->r + 0x04);
	msleep(50);
	CHECK(atomic_read(&c->cnt[5]) == 1, "masked vector delivered\n");
	CHECK(ioread32(c->t + 0x2000) & (1u << 5), "PBA bit 5 not set (PBA=%#x)\n", ioread32(c->t + 0x2000));
	iowrite32(ioread32(c->t + 5 * 16 + 12) & ~1u, c->t + 5 * 16 + 12);
	CHECK(wait_cnt(&c->cnt[5], 2) == 2, "pending vector not delivered on unmask\n");
	CHECK(!(ioread32(c->t + 0x2000) & (1u << 5)), "PBA bit 5 still set\n");
	pr_info("fsc_msix_smoke: msix mask/pending ok\n");

	for (v = 0; v < NVEC; v++)
		free_irq(pci_irq_vector(pdev, v), &c->cnt[v]);
	pci_free_irq_vectors(pdev);
}

static void test_msi(struct ctx *c)
{
	struct pci_dev *pdev = c->pdev;
	int n = pci_alloc_irq_vectors(pdev, 1, 1, PCI_IRQ_MSI);

	CHECK(n == 1, "msi alloc %d\n", n);
	if (n != 1)
		return;
	CHECK(ioread32(c->r + 0x0c) == 1, "irq mode %u, want MSI\n", ioread32(c->r + 0x0c));
	atomic_set(&c->cnt[0], 0);
	CHECK(!request_irq(pci_irq_vector(pdev, 0), vec_irq, 0, "fsc_msix_smoke", &c->cnt[0]), "msi request_irq\n");
	iowrite32(0, c->r + 0x04);
	CHECK(wait_cnt(&c->cnt[0], 1) == 1, "msi not delivered\n");
	pr_info("fsc_msix_smoke: msi ok\n");
	free_irq(pci_irq_vector(pdev, 0), &c->cnt[0]);
	pci_free_irq_vectors(pdev);
}

static void test_intx(struct ctx *c)
{
	struct pci_dev *pdev = c->pdev;
	int n = pci_alloc_irq_vectors(pdev, 1, 1, PCI_IRQ_INTX);

	CHECK(n == 1, "intx alloc %d\n", n);
	if (n != 1)
		return;
	CHECK(ioread32(c->r + 0x0c) == 0, "irq mode %u, want INTx\n", ioread32(c->r + 0x0c));
	atomic_set(&c->intx, 0);
	CHECK(!request_irq(pci_irq_vector(pdev, 0), intx_irq, IRQF_SHARED, "fsc_msix_smoke", c), "intx request_irq\n");
	iowrite32(1, c->r + 0x08);		/* level: handler deasserts */
	CHECK(wait_cnt(&c->intx, 1) >= 1, "intx level not delivered\n");
	msleep(20);
	CHECK(atomic_read(&c->intx) == 1, "intx level count %d (storm?)\n", atomic_read(&c->intx));
	iowrite32(0, c->r + 0x04);		/* pulse */
	CHECK(wait_cnt(&c->intx, 2) == 2, "intx pulse not delivered\n");
	pr_info("fsc_msix_smoke: intx level+pulse ok (%d)\n", atomic_read(&c->intx));
	free_irq(pci_irq_vector(pdev, 0), c);
	pci_free_irq_vectors(pdev);
}

static ulong lmem_bar_mib;	/* expected BAR2 size (MiB); 0 = no check */
module_param(lmem_bar_mib, ulong, 0444);

static u32 lmem_model_rd(void __iomem *r, u64 off)
{
	iowrite32((u32)off, r + 0x60);
	iowrite32((u32)(off >> 32), r + 0x64);
	return ioread32(r + 0x68);
}

static void lmem_model_wr(void __iomem *r, u64 off, u32 v)
{
	iowrite32((u32)off, r + 0x60);
	iowrite32((u32)(off >> 32), r + 0x64);
	iowrite32(v, r + 0x68);
}

/* LMEM (draft 9): the LMEM BAR (reg 0x7c) is plain RAM shared with the model's pointer */
static void test_lmem(struct pci_dev *pdev, void __iomem *r)
{
	u64 lmem = (u64)ioread32(r + 0x70) << 20;
	int bi = ioread32(r + 0x7c);
	u64 bar = pci_resource_len(pdev, bi);
	u64 win = min(lmem, bar), offs[3] = { 0, win / 2 + 0x1234, win - 4 };
	void __iomem *b;
	int i;

	if (!lmem)
		return;
	pr_info("fsc_msix_smoke: lmem %llu MiB, BAR%d %llu MiB at %pR, rebar cap at %#x, resizes seen by the model %u (last %u MiB)\n",
		lmem >> 20, bi, bar >> 20, &pdev->resource[bi],
		pci_find_ext_capability(pdev, PCI_EXT_CAP_ID_REBAR),
		ioread32(r + 0x78), ioread32(r + 0x74));
	if (lmem_bar_mib)
		CHECK(bar == (u64)lmem_bar_mib << 20, "LMEM BAR is %llu MiB, want %lu\n",
		      bar >> 20, lmem_bar_mib);
	CHECK(pdev->resource[bi].flags & IORESOURCE_PREFETCH, "BAR2 not prefetchable\n");
	for (i = 0; i < 3; i++) {
		u64 o = offs[i] & ~3ull;

		b = ioremap(pci_resource_start(pdev, bi) + o, 4);
		if (!b) {
			CHECK(0, "ioremap BAR2+%#llx\n", o);
			continue;
		}
		iowrite32(0xa5000000 | i, b);
		CHECK(lmem_model_rd(r, o) == (0xa5000000 | i), "BAR2+%#llx: model sees %#x\n",
		      o, lmem_model_rd(r, o));
		lmem_model_wr(r, o, 0x5a000000 | i);
		CHECK(ioread32(b) == (0x5a000000 | i), "BAR2+%#llx: CPU sees %#x after model write\n",
		      o, ioread32(b));
		iowrite32((u32)o & ~0xffffu, r + 0x60);	/* discard its 64 KiB page */
		iowrite32((u32)(o >> 32), r + 0x64);
		iowrite32(1, r + 0x6c);
		CHECK(ioread32(b) == 0, "BAR2+%#llx: %#x after discard\n", o, ioread32(b));
		iounmap(b);
	}
	if (bar > lmem) {	/* past LMEM: all-ones, writes dropped */
		b = ioremap(pci_resource_start(pdev, bi) + lmem, 4);
		if (b) {
			iowrite32(0, b);
			CHECK(ioread32(b) == 0xffffffff, "BAR2 past LMEM reads %#x\n", ioread32(b));
			iounmap(b);
		}
	}
}

/*
 * Package C-states: the host lets the package go as deep as the shallowest
 * fakegpu_pkg_cstate_limit allows (stub reg 0x5c; other stub devices stay
 * at their default 10), only while every vCPU is halted.  While this CPU
 * sleeps, exactly one PCn residency counter (TSC ticks) must advance, by
 * at most the TSC delta (+3%: the host samples every millisecond).
 */
static void test_pkgcst(struct ctx *c)
{
	static const u32 msr[3] = { 0x60d, 0x630, 0x632 };	/* PC2, PC8, PC10 */
	static const char *const name[3] = { "PC2", "PC8", "PC10" };
	static const u32 lim[3] = { 0, 8, 10 };
	u64 cfg = 0, a[3], b[3], t0, t1, v = 0;
	int i, k;

	if (rdmsrq_safe(0xe2, &cfg)) {
		pr_info("fsc_msix_smoke: pkgcst: no PKG_CST_CONFIG_CONTROL, skipped\n");
		return;
	}
	CHECK(cfg == 0x8008, "PKG_CST_CONFIG_CONTROL %#llx\n", cfg);
	for (i = 0x3f8; i <= 0x3fa; i++)
		CHECK(!rdmsrq_safe(i, &v) && v == 0, "MSR %#x reads %#llx\n", i, v);
	for (k = 0; k < 3; k++) {
		iowrite32(lim[k], c->r + 0x5c);
		CHECK(ioread32(c->r + 0x5c) == lim[k], "reg 0x5c %u\n", ioread32(c->r + 0x5c));
		msleep(5);	/* a sample with the new limit */
		for (i = 0; i < 3; i++)
			CHECK(!rdmsrq_safe(msr[i], &a[i]), "rdmsr %#x\n", msr[i]);
		t0 = rdtsc();
		msleep(100);
		t1 = rdtsc();
		for (i = 0; i < 3; i++)
			CHECK(!rdmsrq_safe(msr[i], &b[i]), "rdmsr %#x\n", msr[i]);
		pr_info("fsc_msix_smoke: pkgcst limit %u: PC2 +%llu PC8 +%llu PC10 +%llu of %llu TSC\n",
			lim[k], b[0] - a[0], b[1] - a[1], b[2] - a[2], t1 - t0);
		for (i = 0; i < 3; i++) {
			if (i == k)
				CHECK(b[i] - a[i] > (t1 - t0) / 2 &&
				      b[i] - a[i] <= t1 - t0 + (t1 - t0) / 33,
				      "limit %u: %s +%llu of %llu TSC\n", lim[k], name[i],
				      b[i] - a[i], t1 - t0);
			else
				CHECK(b[i] == a[i], "limit %u: %s moved +%llu\n", lim[k],
				      name[i], b[i] - a[i]);
		}
	}
	iowrite32(10, c->r + 0x5c);
}

/*
 * Draft 10, stolen range (stub --stolen-mib): the same guest RAM seen three
 * ways -- BAR0 [0x8000, 0x10000) (host RAM alias), the model's attached
 * pointer (reg 0x60 select, 0x8c data) and the CPU's own mapping of it.
 */
static void test_stolen(struct pci_dev *pdev, void __iomem *r)
{
	u32 mib = ioread32(r + 0x88), i;
	u64 base = ioread32(r + 0x80) | (u64)ioread32(r + 0x84) << 32;
	u32 *ram;

	if (!mib)
		return;
	ram = memremap(base, 0x8000, MEMREMAP_WB);
	CHECK(ram, "memremap stolen %#llx\n", base);
	if (!ram)
		return;
	for (i = 0; i < 0x8000; i += 0x1004) {
		iowrite32(0x51000000 | i, r + 0x8000 + i);
		iowrite32(i, r + 0x60);
		iowrite32(0, r + 0x64);
		CHECK(ioread32(r + 0x8c) == (0x51000000 | i), "stolen+%#x: model sees %#x\n",
		      i, ioread32(r + 0x8c));
		CHECK(ram[i / 4] == (0x51000000 | i), "stolen+%#x: CPU sees %#x\n", i, ram[i / 4]);
		iowrite32(0x52000000 | i, r + 0x8c);
		CHECK(ioread32(r + 0x8000 + i) == (0x52000000 | i),
		      "BAR0+%#x: %#x after model write\n", 0x8000 + i, ioread32(r + 0x8000 + i));
	}
	memunmap(ram);
	pr_info("fsc_msix_smoke: %s stolen ok: %u MiB at %#llx, BAR0 RAM alias + model pointer\n",
		pci_name(pdev), mib, base);
}

/*
 * Draft 10, alternate host bridge identity: this device is mch.x-alt-model
 * iff switching changes 00:00.0's vendor (smoke.sh checks the PASS line).
 */
static void test_hostbr(struct pci_dev *pdev, void __iomem *r)
{
	struct pci_dev *hb = pci_get_domain_bus_and_slot(0, 0, PCI_DEVFN(0, 0));
	u32 pciexbar = 0, d5c = 0, cls = 0, v = 0;
	u16 vid = 0, did = 0;
	u8 b = 0;

	if (!hb)
		return;
	pci_read_config_dword(hb, 0x60, &pciexbar);
	pci_read_config_dword(hb, 0x5c, &d5c);
	iowrite32(1, r + 0x58);
	pci_read_config_word(hb, PCI_VENDOR_ID, &vid);
	if (vid == PCI_VENDOR_ID_INTEL)
		goto out;	/* not the x-alt-model device */
	pci_read_config_word(hb, PCI_DEVICE_ID, &did);
	pci_read_config_dword(hb, PCI_CLASS_REVISION, &cls);
	CHECK(vid == 0x1022 && did == 0x1630, "alt identity %04x:%04x\n", vid, did);
	CHECK(cls >> 8 == 0x060000, "alt class %#x\n", cls >> 8);
	pci_write_config_dword(hb, 0x60, 0x13b102e8);
	pci_read_config_dword(hb, 0x64, &v);
	CHECK(v == (0x13b102e8 ^ 0x5a5a5a5a), "SMN data %#x\n", v);
	pci_read_config_dword(hb, 0x60, &v);
	CHECK(v == 0x13b102e8, "SMN index %#x\n", v);
	pci_write_config_byte(hb, 0xb9, 0xa7);
	pci_read_config_byte(hb, 0xb9, &b);
	CHECK(b == 0xa7, "0xb9 byte %#x\n", b);
	pci_read_config_dword(hb, 0x5c, &v);
	CHECK(v == d5c, "0x5c (not forwarded) %#x, was %#x\n", v, d5c);
	iowrite32(0, r + 0x58);
	pci_read_config_word(hb, PCI_VENDOR_ID, &vid);
	pci_read_config_dword(hb, 0x60, &v);
	CHECK(vid == PCI_VENDOR_ID_INTEL && v == pciexbar,
	      "back to Q35: vendor %#x PCIEXBAR %#x (was %#x)\n", vid, v, pciexbar);
	pr_info("fsc_msix_smoke: %s hostbr ok: 00:00.0 1022:1630 with SMN at 0x60/0x64, back to Q35\n",
		pci_name(pdev));
out:
	iowrite32(0, r + 0x58);
	pci_dev_put(hb);
}

static int fsc_probe(struct pci_dev *pdev, const struct pci_device_id *id)
{
	struct ctx *c;
	u16 lnksta = 0, devctl = 0, pmcsr = 0;
	int err;

	fails = 0;
	c = devm_kzalloc(&pdev->dev, sizeof(*c), GFP_KERNEL);
	if (!c)
		return -ENOMEM;
	c->pdev = pdev;
	err = pcim_enable_device(pdev);
	if (err)
		return err;
	pci_set_master(pdev);
	c->r = pcim_iomap(pdev, 0, 0);
	/* MSI-X table/PBA BAR from the capability (BIR): BAR3, or BAR4 when
	 * the stub's LMEM BAR takes BAR2+3 */
	if (pdev->msix_cap) {
		u32 tbl = 0;

		pci_read_config_dword(pdev, pdev->msix_cap + PCI_MSIX_TABLE, &tbl);
		c->t = pcim_iomap(pdev, tbl & PCI_MSIX_TABLE_BIR, 0);
	}
	if (!c->r || !c->t)
		return -ENOMEM;
	CHECK(ioread32(c->r) == 0x5853494d, "magic %#x\n", ioread32(c->r));

	CHECK(pci_is_pcie(pdev), "not PCIe (no PCI_CAP_ID_EXP)\n");
	pcie_capability_read_word(pdev, PCI_EXP_LNKSTA, &lnksta);
	pcie_capability_read_word(pdev, PCI_EXP_DEVCTL, &devctl);
	pr_info("fsc_msix_smoke: pcie type %d, LNKSTA %#06x (speed %u width x%u), DEVCTL %#06x, cfg size %d\n",
		pci_pcie_type(pdev), lnksta, lnksta & PCI_EXP_LNKSTA_CLS,
		(lnksta & PCI_EXP_LNKSTA_NLW) >> 4, devctl, pdev->cfg_size);
	CHECK((lnksta & PCI_EXP_LNKSTA_CLS) == 2 && ((lnksta & PCI_EXP_LNKSTA_NLW) >> 4) == 1,
	      "link status %#x\n", lnksta);
	CHECK(pdev->pm_cap == 0x40, "pm cap at %#x\n", pdev->pm_cap);
	pci_read_config_word(pdev, pdev->pm_cap + PCI_PM_CTRL, &pmcsr);
	CHECK((pmcsr & 3) == 0, "not in D0 (pmcsr %#x)\n", pmcsr);
	CHECK(pdev->msix_cap == 0x70 && pdev->msi_cap == 0x50, "msix cap %#x msi cap %#x\n",
	      pdev->msix_cap, pdev->msi_cap);
	if (pdev->cfg_size > PCI_CFG_SPACE_SIZE)
		CHECK(pci_find_ext_capability(pdev, PCI_EXT_CAP_ID_DSN) == 0x100,
		      "DSN ext cap not found\n");

	CHECK(ioread32(c->r + 0x44) == 1, "library shared: %u instances in this copy\n",
	      ioread32(c->r + 0x44));
	test_msix(c);
	test_msi(c);
	test_intx(c);
	test_nic(c);
	test_aux(c);
	test_aux_mmio(pdev, c->r);
	test_lmem(pdev, c->r);
	test_pkgcst(c);
	test_stolen(pdev, c->r);
	test_hostbr(pdev, c->r);
	pr_info("fsc_msix_smoke: %s RESULT %s (%d failure(s))\n", pci_name(pdev),
		fails ? "FAIL" : "PASS", fails);
	return 0;
}

static const struct pci_device_id fsc_ids[] = {
	{ PCI_DEVICE(VID, DID) },
	{ }
};
MODULE_DEVICE_TABLE(pci, fsc_ids);

static struct pci_driver fsc_driver = {
	.name = "fsc_msix_smoke",
	.id_table = fsc_ids,
	.probe = fsc_probe,
};
module_pci_driver(fsc_driver);
MODULE_LICENSE("GPL");
MODULE_DESCRIPTION("fsc-pci-model MSI-X/MSI/INTx/PCIe smoke test");
