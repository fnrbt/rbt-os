# Wave set AP2/1216-045935-874299

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:59:35
- base baseline: c0f703ed283278a7
- --after: Q5
- files: 14 changed

## Description

AP2 (after Q5): fakefch, the AMD FCH platform model, judged by Linux. New fakefch/ tree in fsc-platform-model (no PCI function). (1) AMD GPIO AMDI0030 at 0xFED81500: per-pin registers, W1C status, edge/level trigger, debounce, WAKE_INT_MASTER EOI and WAKE_INT_STATUS words, output driving the pad (Core/AmdGpio.fs). (2) DesignWare I2C AMDI0010, reusing track T's fakehid DwI2c/I2cHid/Ptp, with a SYNA7E7E precision touchpad whose interrupt is GPIO pin 9 (GpioInt). (3) SoC profiles taken from coreboot's AMD SoC ASL: picasso = I2C2/I2C3 at 0xFEDC4000/5000, _UID 2/3; cezanne = I2C0..2 at 0xFEDC2000+. (4) Real DSDT interrupt flags, default 'separate': GPIO Level/ActiveLow/Shared on its own line, each AMDI0010 Edge/ActiveHigh/Exclusive on its own line, using Q5's aux-gsi1..3. 'shared' is only a labelled debug stopgap. Sources and unverified items are in fakefch/DERIVED.md. Linux verdict (fakefch/harness/verdict_fch.py, multi hook 'amdfch'): pinctrl-amd and i2c_designware bound; i2c_hid_acpi and hid-multitouch; Touchpad evdev with the descriptor's ranges; per-device IRQ lines with the right trigger; 146 gesture frames reproduced exactly; two controller unbind/bind cycles; strict dmesg; model HWLINT 0. Claim fakefch/harness/test_fch_linux.sh runs picasso on q35 and cezanne on pc; selftest with --after Q5: PASS. OS mode skips (no OS FCH driver yet). Resubmit: fakefch/Core/Tests/Tests.fs test-helper fixes (IC_CON programmed as Linux does; W1C check order). Core unit tests now PASS with 0 failures (run locally; not claimed, to keep the claim cheap). Claim script unchanged.

## Claims (tests)

    bash fakefch/harness/test_fch_linux.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
