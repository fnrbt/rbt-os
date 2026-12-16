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
