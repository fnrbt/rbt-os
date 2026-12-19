# fakefch: derived and unverified behaviour

This file lists what the AMD FCH model (AMD GPIO AMDI0030, DesignWare I2C AMDI0010,
touchpad wiring) takes from sources other than Linux's acceptance of it.
**[unverified]** marks behaviour that Linux does not observe, so the verdict
can't catch it if it is wrong.

## Firmware description (SSDT, `harness/gen_ssdt_fch.py`)

| Item | Model | Source |
|---|---|---|
| GPIO `_CRS` interrupt flags | Level, ActiveLow, Shared | coreboot `src/soc/amd/picasso/acpi/mmio.asl` and `src/soc/amd/cezanne/acpi/mmio.asl`. A shipping OEM DSDT (Launchpad bug 2034477, comment 103) has `Interrupt (ResourceConsumer, Level, ActiveLow, Shared) {7}` for AMDI0030. |
| I2C `_CRS` interrupt flags | Edge, ActiveHigh, Exclusive | coreboot picasso and cezanne `mmio.asl`, all AMDI0010 instances |
| GPIO MMIO | 0xFED81500, 0x400 | coreboot `ACPIMMIO_GPIO0_BASE`; pinctrl-amd |
| I2C instances, picasso | I2C2 and I2C3 (`_UID` 2 and 3) at 0xFEDC4000 and 0xFEDC5000. On Picasso, I2C0 and I2C1 are AMDI0011 (MP2), not modelled. | coreboot `src/soc/amd/picasso/include/soc/iomap.h`, `mmio.asl` |
| I2C instances, cezanne | I2C0..I2C3 (`_UID` 0..3) at 0xFEDC2000 + n*0x1000 | coreboot cezanne `mmio.asl` |
| Real IRQ numbers | not used on QEMU (see below) | coreboot google/zork (Picasso): GPIO 7, I2C2 10, I2C3 11. coreboot google/guybrush (Cezanne): GPIO 11, I2C0 10, I2C1 7, I2C2 6, I2C3 5. They are board-specific, routed by the FCH IRQ map. |

**GSI numbers (deviation).** On QEMU the model's interrupts use the free IO-APIC
inputs: 17-19 on q35, 20-23 on pc. Real boards use legacy IRQs 5-11. On QEMU
those clash with QEMU's MADT overrides (5, 9, 10 and 11 are declared level/high
for the PCI links), and the ICH9 PIRQ router drives the same pins. Linux sees
the same resource types and flags, so only the pin numbers differ.

**`separate` vs `shared`.**
- `separate` (DEV_ARG `separate`) gives every block its own line with the real
  flags above. It needs `fsc-platform-model` aux-gsi1..3 (QEMU ABI draft 10).
- `shared` is a stopgap for one aux line: every block is on one GSI and
  declared Level, ActiveHigh, Shared. An IO-APIC pin has only one trigger mode
  and polarity. When GPIO (ActiveLow) and I2C (ActiveHigh) were declared on the
  same pin, Linux failed the i2c_designware probe with -EINVAL (run multi1,
  2026-12-16). Once draft 10 lands, `separate` becomes the default.
- **[unverified]** QEMU's IO-APIC ignores the polarity bit, so ActiveLow and
  ActiveHigh are not distinguishable here.

## GPIO (`Core/AmdGpio.fs`)

- Register layout, W1C status, WAKE_INT_MASTER EOI and the WAKE_INT_STATUS
  words come from Linux `pinctrl-amd.h` / `pinctrl-amd.c`. Linux exercises them
  (interrupt delivery, EOI, status scan). The unit tests check them directly.
- **[unverified]** Debounce timer units (61 us, 244 us, 15.6 ms, 62.5 ms) and
  the remove-glitch filtering direction follow pinctrl-amd's
  `amd_gpio_set_debounce` encoding. Linux programs them only when firmware asks
  for debounce, and nothing in the verdict times them.
- **[unverified]** The reset value of the touchpad pad (pull-up, bit 20) is
  board firmware's choice. A real BIOS programs it.

## DesignWare I2C

- COMP_TYPE 0x44570140 and COMP_VERSION 0x3132302a: Linux checks both.
- **[unverified]** FIFO depth 32 (COMP_PARAM_1). AMD does not publish it.
  Track T and this track both believe it is 32. Linux sizes its transfers from
  this register, so any depth works for acceptance.
- The 150 MHz input clock comes from Linux `acpi_apd` (`wt_i2c_desc`), not from
  the model. SSCN/FMCN are not provided, as on real AMD firmware.

## PMC / SMU (`Core/AmdPmc.fs`, `--pmc`)

Sources: Linux v7.0 `drivers/platform/x86/amd/pmc/{pmc.c,pmc.h,mp1_stb.c}`,
`arch/x86/kernel/amd_node.c`, `drivers/acpi/x86/s2idle.c`; coreboot
`src/soc/amd/common/acpi/upep.asl` (uPEP device, DEVL constraints package).

Linux checks (verdict `pmc-*`, both SoCs, q35): 00:00.0 reads as the AMD root
complex; amd_pmc binds AMDI0005/AMDI0006 after reading the mailbox base through
SMN; SMU version through the mailbox (Cezanne); two s2idle cycles with the
model's S0i3 residency reported back by Linux in `s0ix_stats` (FCH 48 MHz
timestamps) and, on Cezanne, the `smu_fw_info` SMU metrics; the LPS0 _DSM /
SMU hint order; the STB markers amd_pmc writes through SMN. Unit tests
cover the mailbox busy window, unknown messages (0xFE) and protocol lint.
The Linux claim is not an fsc OS power claim. The fsc OS can exercise the
existing AMD GPIO/I2C touchpad path but has no AMD PMC s2idle path; it
does not run the uPEP AML used by this harness.

- **Harness, not firmware.** Real firmware has no host-bridge switch. QEMU's
  firmware needs the Q35 MCH, so the uPEP device's `_INI` writes the
  harness I/O port (0xEF0) and the model calls `host_bridge_switch`. This
  happens before Linux scans PCI. The LPS0 functions 2-5 also write their
  number to port 0xEF1 so that the model can log their order. Real `_DSM`
  bodies notify the EC instead.
- **S0i3 window.** S0i3 residency runs from the entry OS hint to the exit OS
  hint. Real silicon enters S0i3 only after every core reaches CC6, and leaves
  it at the wake event. The model cannot see core idle states. The Linux
  test verifies guest suspend/resume and the modeled hint interval, not
  silicon C-state entry or power savings.
- **[unverified]** The mailbox base (SMN 0x13B102E8 = 0xFED00000, so the mailbox
  sits at 0xFED10000) and the SMU log window (0xFED70000) were chosen from
  the addresses free on QEMU pc/q35. On real boards the log window is
  firmware-reserved DRAM. Here it is an MMIO window, so `/proc/iomem` has no
  reserved entry for it. Linux ioremaps it either way.
- **[unverified]** SMU version 64.45.0 (program 0). It was picked below 64.53,
  where amd_pmc hands the RTC wake to the SMU (OS hint argument bits 31:16).
  That handoff is not modelled.
- **[unverified]** Exact firmware values: the LPS0 function mask (Picasso
  0x1F, Cezanne 0x3F; the off-by-one Picasso mask is Linux's
  `check_off_by_one`, the raw value is not published), GET_SUP_CONSTRAINTS
  0xFBF, idle mask 0x3FFFFEFC, metrics `table_version` 2, TEST returning
  arg + 1, the 20 us response time, the STB reading 0 when empty and reading
  in FIFO order, and SMN 0xB8/0xBC acting as a second index/data pair.
- Picasso answers only TEST and OS_HINT (2). The logging messages return 0xFE.
  amd_pmc does not use them on Picasso, and Linux reads the FCH timestamps
  instead of getting residency from an SMU metrics table.
- **Platform gap outside the model.** QEMU's Q35 FADT leaves LOW_POWER_S0
  clear in the tested configuration, so Linux hides
  `/sys/power/suspend_stats/{last,total,max}_hw_sleep`. The guest explicitly
  selects s2idle and the verdict reads the FADT bit rather than treating
  missing counters as success. With the bit set, all three counters must
  agree with the expected SMU residency (zero on Picasso).
- **RTC and residency checks.** Under icount the RTC uses the VM clock so a
  +5 s alarm is timed in guest seconds, not host seconds. The verdict
  requires Linux's s2idle entry/exit trace and incrementing suspend success
  counts, checks the +5 s alarm against elapsed guest boottime, then checks
  that the 48 MHz FCH timestamps and (on Cezanne) SMU metrics account for
  that interval. Guest logs include the kernel wake diagnostics.
- **Not modelled:** the data fabric functions at 00:18.0-7. Real SoCs have
  them, and Linux sees that they are missing: amd_nb caches no northbridges,
  and k10temp and amd_pmf have nothing to bind. amd_pmc does not need them.
