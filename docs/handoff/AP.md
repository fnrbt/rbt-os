# Track AP handoff (2026-12-16 wind-down)

Track AP owns the AMD Ryzen laptop platform, everything except the GPU (the GPU is track AV).

## What AP owns
- `docs/amd/vega-apu-inventory.md`: the Raven/Picasso and Renoir/Cezanne IP-block and firmware inventory. AV depends on it.
- `os/cpuinfo.fs`, plus AMD paths in `os/proc.fs` (`tscCpuidProbe` uses CPUID leaves 0x15/0x16 only on GenuineIntel) and the `[CPU]` boot lines in `os/kernel.fs`. Claim: `scripts/test_os_cpuinfo.sh`.
- `fakefch/`, the AMD FCH platform model inside fsc-platform-model, judged by Linux:
  - `Core/AmdGpio.fs`: AMDI0030 GPIO (pinctrl-amd).
  - DesignWare I2C AMDI0010, reusing track T's fakehid DwI2c/I2cHid/Ptp, with a SYNA7E7E touchpad.
  - `Core/AmdPmc.fs` (AP2.3, unsubmitted): SMU mailbox, SMN, STB, metrics table, FCH S0i3 timestamps, and the host-bridge switch.
  - SoC profiles picasso/cezanne, taken from coreboot ASL.
  - `harness/` (gen_ssdt_fch.py, verdict_fch.py, test_fch_*.sh) and `multi/amdfch/{host,guest}.sh`. T owns the `dev_os_*` block in host.sh, so leave it alone.
  - `DERIVED.md`: every behaviour Linux cannot observe, marked [unverified].
- The `fakegpu/harness/check_all.sh` item `fch-core-tests` (AP2.2).

## Landed today
Nothing. All AP sets are still pending.

## Pending sets (R exports them into docs/handoff/AP/sets/)
- **AP/1216-025725-3398332**: no --after. Inventory doc plus OS cpuinfo.
  - Claims: `bash scripts/test_os_cpuinfo.sh` and `grep -q "Renoir / Cezanne" docs/amd/vega-apu-inventory.md`.
  - Selftest PASS (selftest-AP-1216-024839).
  - Main ruled that this set lands as it is, despite the rbt int32 move.
- **AP2/1216-045935-874299**: --after Q5. The fakefch model (GPIO, I2C, i2c-hid touchpad, SSDT, verdict, multi hook).
  - Claim: `bash fakefch/harness/test_fch_linux.sh`.
  - Q5 is still pending, and Q5.2 is chained after it.
- **AP2.2/1216-051520-1002602**: --after AP2. Adds fch-core-tests to check_all's full tier.
  - Claim: `bash -n fakegpu/harness/check_all.sh && grep -q "run_item fch-core-tests item_fch_core_tests" fakegpu/harness/check_all.sh`.

## Unsubmitted work
`handoff/AP/overlay/` holds AP2.3 (amd_pmc). `overlay/NOTES.txt` gives the state, the files changed, the claims and the chain (--after AP2.2).

In short:
- Core and Native build, and the unit tests pass.
- The Linux selftest (selftest-AP2.3-1216-084035) failed only `pmc-residency`. Both causes are fixed in the overlay, but the fixes have not been selftested.
- Selftest 4 was queued when wind-down came and was killed before it ran.

## Open bugs and evidence
1. **pmc-residency failure (fixed, not yet selftested).**
   - Cause (a): multi.sh's default `-icount shift=1,sleep=off` left the RTC on the host clock. A +5 s wakealarm then woke the guest 47-88 s later in guest time, because idle guest time warps ahead.
     - Fix: host.sh adds `-rtc base=utc,clock=vm` under icount when PMC is on.
     - multi.sh itself still lacks it, so any multi test that waits on an RTC alarm is affected. That is for the harness owner; I told main.
   - Cause (b): QEMU's FADT lacks LOW_POWER_S0, so Linux hides `last_hw_sleep`.
     - Q built `-machine q35,fadt-low-power-s0=on` (an opt-in pc/q35 property that sets FADT flags bit 21) and planned to submit it chained after Q5.2. Get the set id from Q's handoff.
     - Follow-up for AP: once Q's set lands, add that machine property in host.sh when PMC is on, and make the verdict require `last_hw_sleep` equal to the SMU S0i3 time on Cezanne and 0 on Picasso. The code for that check is already there; it is skipped while the file is absent.
   - Ruled out: the model's own timing. The SMU and s0ix residency matched the guest's measured suspend time to within 0.2%.
2. **NativeAOT crash, fixed in the overlay.** Interpolating an F# union (`$"{o.Profile}"`) crashes in `fakegpu_create` with a KeyNotFoundException in GetUnionFields. Use `PmcOptions.name`. Never interpolate unions or use sprintf/%A in model code.
3. **Known model limits, recorded in DERIVED.md.**
   - The S0i3 window runs from the entry hint to the exit hint; the model cannot see whether the cores really idled.
   - The data fabric functions at 00:18.x are not modelled.
   - SMU version 64.45.0 was picked to stay below 64.53, where amd_pmc hands the RTC wake to the SMU; that handoff is not modelled.

## Next steps, in order
1. Wait for Q5 and then AP2/AP2.2 to land. If either goes red in a gate, read its log first.
2. Copy `handoff/AP/overlay/fakefch` into a fresh overlay whose base is the then-current baseline. Run:
   `w selftest AP2.3 <ov> --after AP2.2 --test "bash fakefch/harness/test_fch_pmc.sh" --test "bash fakefch/harness/test_fch_linux.sh"`
   Look at the guest.log lines `[fakefch] pmc N slept uptime` and `pmc N wake:`. With clock=vm the cycles should now take about 5 s.
3. Only when both claims pass: `w submit AP2 <ov> --next` (it becomes AP2.N after AP2.2), and tell main.
4. After Q's fadt-low-power-s0 set lands: a follow-up set (--after that set and AP2.3) that turns the property on for PMC runs and requires `last_hw_sleep`.
5. Remaining brief items:
   - AMD laptop ACPI with AV (VFCT, GFX0 ATIF/ATCS).
   - Possibly ask Q for a PKG C-state residency query, so S0i3 entry can depend on real core idle.
   - OS drivers for the FCH pieces (GPIO, I2C, PMC). They must be int32-clean against os/addr.fs and the RC layer (hw.fs/dev.fs/units.fs), and submitted --after RC/1216-044233-644669 or later RC layer sets.

## Rulings to keep
- Submit only after the set's own claims pass in `w selftest`. Withdraw any set whose Linux claims have never run.
- Fidelity: behave like real hardware as Linux judges it. Every emulated behaviour needs a Linux-observable test; anything Linux cannot observe goes in DERIVED.md marked [unverified].
- Firmware is high-level emulation (HLE) by default. Never commit firmware blobs. ../gpu is read-only.
- Two dissimilar devices per class (here the Picasso and Cezanne profiles).
- Architecture: message passing on rings plus buf handles; ISRs only set a WaitFlag.
- rbt/int32 move: new OS files must be int32-clean against os/addr.fs, use the RC hardware-abstraction layer (no raw ptrRead/ptrWrite outside the layer files; check_hw_abstraction.sh ratchet), and use F# units.
- Freeze on fsc intrinsics, the process/GC/ctx model, boot handoff and object layout.
- Builds and VMs go through `b`. No /tmp, no DISPLAY=:1, no mdai.

## External inputs
- Linux v7.0 sources (read-only reference):
  - drivers/platform/x86/amd/pmc/*, arch/x86/kernel/amd_node.c, drivers/acpi/x86/s2idle.c, drivers/pinctrl/pinctrl-amd.c, drivers/i2c/busses/i2c-designware-*.
  - drivers/rtc/rtc-cmos.c (fetched from https://raw.githubusercontent.com/torvalds/linux/v7.0/drivers/rtc/rtc-cmos.c); see its use_acpi_alarm_quirks.
- coreboot src/soc/amd/{picasso,cezanne}/acpi and src/soc/amd/common/acpi/upep.asl (models for \_SB.PEP and the I2C/GPIO ASL).
- The guest kernel and initrd come from the multi harness (KVER default). amd-pmc is loaded as a module with `enable_stb=1`.
- QEMU must be Q5 or later: `mch.x-alt-id`/`x-alt-model`, host_ext v10 `host_bridge_switch` at offset 80, aux I/O ports, `fakegpu_hostcfg_*`.
- No firmware is used by fakefch.
- Scratch scripts are copied to handoff/AP/scripts:
  - mktree.py: builds a full tree from shared + overlay.
  - build_fch.sh / fch_cycle.sh: local build and test loop.
  - os_tcg_amd.sh: OS boot under TCG with an AMD CPU.
  - fwinfo.py / psphdr.py: firmware header readers used for the inventory.
- handoff/AP/pmc_plan.txt: the original amd_pmc plan notes.
