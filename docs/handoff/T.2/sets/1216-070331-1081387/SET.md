# Wave set T.2/1216-070331-1081387

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 07:03:31
- base baseline: 2e95860e5ca1060f
- --after: T AP2 RC
- files: 8 changed

## Description

T.2 (after T, AP2, RC): fsc OS touchpad on AMD Ryzen (AP2's fakefch model), int32-clean against os/addr.fs. New os/amd_fch.fs: AMDI0010 DesignWare I2C as an ACPI platform device (the controller the touchpad's I2cSerialBus resource source names, MMIO from its Memory32Fixed; 150 MHz FS counts 132/239 and SDA hold as Linux i2c-designware computes them; no LPSS private space) and AMDI0030 GPIO (pinctrl-amd pin register: level/active-low, enable + deliver, W1C status, WAKE_INT_MASTER EOI) on the existing mask-in-ISR stub (no new closure stub). i2c_hid.fs: resource-source end kept for the AMD lookup; tpdInit tries the AMD controller, then LPSS; GpioInt tries AMDI0030, then the Intel PCH. input.fs: inputBackoff, bounded producer yield while an input-event (SYN) subscriber ring has room for < min(128 words, cap/2); small non-SYN rings such as the 32-word button monitor ring are ignored (they made every report yield 32 times) (fixes OS-side drops when a touchpad drains a report backlog); used by the i2c_hid and elan drain loops. os_verdict.py accepts the AMD controller line and fakefch's PASS line. fakefch/multi/amdfch/host.sh OS mode (agreed with AP): os_verdict + an amd check (I2C<uid> at the right mmio, AMDI0030 pin 9 on the GPIO line). New claim fakefch/harness/test_fch_os.sh: picasso q35 + cezanne pc, 146/146 frames each. REMOVES AP2: the amdfch OS-mode placeholder (dev_os_check returning 77, 'no OS driver yet' comment), replaced by the real OS check (AP agreed). REMOVES T: the unconditional gpioAck () in tpdIrqDone, now agAck/gpioAck by controller. tpdBuildIsr (touchpad + EC IRQ stub) saves and restores the IOAPIC IOREGSEL around its mask write, so an interrupt landing between another ioapicWrite index and data write no longer redirects that write (P does the same for the SCI ISR; I owns the ioapic.fs lock). selftest PASS (selftest-T.2-1216-065446: fch OS, Intel touchpad OS, EC Linux).

## Claims (tests)

    bash fakefch/harness/test_fch_os.sh
    fakehid/osdev/wave_test.sh
    fakehid/multi/ec/wave_test.sh

## Selftest of this exact set

PASS 2026-12-16 07:00:49 in selftest-T.2-1216-065446

## Latest selftest of this track (may be for an earlier version of the set)

selftest-T.2-1216-053132:
    05:45:27 +  835s  selftest: BUILD FAILED: (see log) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-T.2-1216-053132/selftest/build.log; every claim/item that pins a failed or different build FAILS

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
