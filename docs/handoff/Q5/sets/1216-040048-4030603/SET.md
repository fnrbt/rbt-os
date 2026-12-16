# Wave set Q5/1216-040048-4030603

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:00:48
- base baseline: 470ab75238b84a7a
- --after: A2
- files: 14 changed

## Description

Q5 (after A2; contains Q4's draft 9 files): (1) PKG C-state MSRs (TCG): target/i386 misc_helper rdmsr asks the device (weak fsc_pkg_msr_read) for PKG_CST_CONFIG_CONTROL (0x8008: PC10 limit, locked) and PKG_C2/C3/C6/C7/C8/C9/C10_RESIDENCY. Residency accrues in TSC ticks (cpus_get_elapsed_ticks = TCG RDTSC) while every vCPU is halted, in PC2/PC8/PC10 by the shallowest fakegpu_pkg_cstate_limit (G2's export) over the models; sampled every 1 ms of virtual time, caught up on read (not under icount: RDMSR is no I/O point). Without such a model the MSRs read 0 as before. (2) ABI draft 10: aux-gsi1..aux-gsi3 (aux lines 1-3, same rules; for AP's FCH); alternate host-bridge identity: hw/pci-host/q35 mch.x-alt-id/x-alt-model, fsc_host_ext v10 host_bridge_switch, fakegpu_hostcfg_read/_write serve 0x60-0x6f/0xb8-0xbf (AMD root complex SMN for amd_nb/amd_pmc; firmware sees Q35; reset restores; s2idle only); fakegpu_bar_ram_alias (guest RAM overlaid on a BAR, e.g. APU carve-out via BAR0, AV) and fakegpu_stolen_attach (host pointer to the stolen range). (3) build.sh: a non-numeric JOBS fails loudly. (4) gate: s2idle q35-icount forces ACCEL=tcg (it broke once /dev/kvm became usable); new default variant multi-tcg. Tests: stub covers all of it (pkgcst per limit with residency <= TSC delta; hostbr switch/SMN/0x5c untouched/back to Q35 with PCIEXBAR intact; stolen seen identically through BAR0 alias, model pointer and CPU memremap; aux line 1). Verified on this tree: gate default/rr/s2idle/hda/dgpu PASS; TCG MULTI q35/pc/icount PASS; multi linux gpu+nvme+ahci+xhci-kbd+nic+touchpad PASS.

## Claims (tests)

    bash fakegpu/qemu/test/gate_smokes.sh
    bash fakegpu/qemu/test/gate_smokes.sh s2idle
    bash fakegpu/qemu/test/gate_smokes.sh rr

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
