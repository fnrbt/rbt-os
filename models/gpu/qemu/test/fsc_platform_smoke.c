// SPDX-License-Identifier: GPL-2.0
/*
 * Guest test for fsc-platform-model + stub_platform_model.so (draft 6):
 * EC-like fixed ports 0x62/0x66, a GPE input line handled by the per-run
 * SSDT's \_GPE._Lxx (writes 0x20 to port 0x66), and an aux MMIO window.
 */
#include <linux/module.h>
#include <linux/io.h>
#include <linux/delay.h>

static unsigned long mmio = 0xfed50000;
module_param(mmio, ulong, 0444);
static int gpe = -1;
module_param(gpe, int, 0444);

#define DATA 0x62
#define CMD  0x66
static int failures;

#define CHECK(c, ...) do { if (!(c)) { failures++; \
    pr_err("fsc_platform_smoke: FAIL " __VA_ARGS__); } } while (0)

static unsigned ctr(int k)
{
    outb(0x10 + k, CMD);
    return inb(DATA);
}

/* wait until the model reports the GPE line low (the _Lxx method ran) */
static bool wait_low(void)
{
    for (int i = 0; i < 300; i++) {
        if (!(inb(CMD) & 1))
            return true;
        msleep(10);
    }
    return false;
}

static void gpe_round(u8 cmd, unsigned expect_runs)
{
    unsigned r0 = ctr(3), a0 = ctr(1), d0 = ctr(2), r1, a1, d1;
    bool low;

    outb(cmd, CMD);
    low = wait_low();
    msleep(50);                 /* no stray extra runs afterwards */
    r1 = ctr(3); a1 = ctr(1); d1 = ctr(2);
    pr_info("fsc_platform_smoke: gpe cmd 0x%02x: line low=%d, method runs "
            "+%u (expect %u), asserts +%u, deasserts +%u\n", cmd, low,
            (r1 - r0) & 0xff, expect_runs, (a1 - a0) & 0xff, (d1 - d0) & 0xff);
    CHECK(low, "GPE line still asserted after 3 s (no SCI / _Lxx?)\n");
    CHECK(((r1 - r0) & 0xff) == expect_runs, "method runs %u != %u\n",
          (r1 - r0) & 0xff, expect_runs);
    CHECK(((a1 - a0) & 0xff) == 1 && ((d1 - d0) & 0xff) == 1,
          "assert/deassert counts\n");
}

static int __init fsc_platform_smoke_init(void)
{
    u8 magic;

    magic = ctr(0);
    pr_info("fsc_platform_smoke: port 0x62 magic 0x%02x, status 0x%02x\n",
            magic, inb(CMD));
    CHECK(magic == 0xEC, "magic 0x%02x\n", magic);
    outb(0x5a, DATA);
    CHECK(inb(DATA) == 0x5a, "data port readback\n");
    outb(0xa5, DATA);
    CHECK(inb(DATA) == 0xa5, "data port readback 2\n");

    if (gpe >= 0) {
        gpe_round(0x01, 1);     /* plain: method deasserts */
        gpe_round(0x03, 2);     /* level: STS re-latches after the clear */
        gpe_round(0x01, 1);
    }
    if (mmio) {
        void __iomem *p = ioremap(mmio, 0x1000);
        u32 v = p ? readl(p) : 0;

        pr_info("fsc_platform_smoke: aux MMIO 0x%lx = 0x%08x\n", mmio, v);
        CHECK(v == 0x45433030, "aux MMIO magic 0x%08x\n", v);
        if (p)
            iounmap(p);
    }
    pr_info("fsc_platform_smoke: RESULT %s (%d failures)\n",
            failures ? "FAIL" : "PASS", failures);
    return 0;
}

static void __exit fsc_platform_smoke_exit(void) { }
module_init(fsc_platform_smoke_init);
module_exit(fsc_platform_smoke_exit);
MODULE_LICENSE("GPL");
