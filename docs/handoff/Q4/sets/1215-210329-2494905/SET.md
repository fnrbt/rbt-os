# Wave set Q4/1215-210329-2494905

- status: PENDING (queued); never gated
- submitted: 2026-12-15 21:03:29
- base baseline: 6165b0b6d9453c4d
- --after: Q3
- files: 7 changed

## Description

Q4 (after Q3): ABI draft 9, local memory + Resizable BAR (G6, dGPU). fsc_pci_model.h: optional fakegpu_lmem_info/_attach/_bar_resized, fsc_host_ext v9 (80 B) lmem_discard. Host: LMEM as RAM_NORESERVE RAM behind a host-owned 64-bit prefetchable BAR (all-ones past LMEM), PCIe REBAR CAP/CTRL overlay (model owns the ext-cap header), CTRL write resizes like HW (address cleared, sizing mask follows), reset restores the reset size, discard via ram_block_discard_range. New realize check: any BAR register-slot collision (a 64-bit BAR takes two slots; LMEM or model BARs) fails instead of silently aliasing -- this was the 'garbage BAR4 on SeaBIOS': the stub's 64-bit MSI-X BAR3 shared slot 4 with LMEM. Stub: --lmem puts LMEM on BAR2 (as real DG2: G6's CI 56a0 BAR2 64-bit pref), MSI-X moves to BAR4; BAR0 register window fixed to 0x80. Guest test: test_lmem (CPU<->model through the BAR, discard, all-ones tail, size after sysfs resize), MSI-X BAR from the capability BIR. smoke.sh DGPU=1 (RP=0|1, FW, REBAR_TO); gate_smokes.sh dgpu mode. Verified: dgpu (SeaBIOS root 1G, SeaBIOS root port 8G, OVMF root port 1G) PASS, hda PASS, default PASS, multi linux gpu+nvme+ahci+xhci-kbd+nic+touchpad PASS on this QEMU (no existing model trips the slot check).

## Claims (tests)

    bash fakegpu/qemu/test/gate_smokes.sh dgpu
    bash fakegpu/qemu/test/gate_smokes.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
