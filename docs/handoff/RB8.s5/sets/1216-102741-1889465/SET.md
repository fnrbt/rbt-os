# Wave set RB8.s5/1216-102741-1889465

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:27:41
- base baseline: 6c02ba795da56f6d
- --after: RB7.13
- files: 1 changed

## Description

RB8.s5 (pci.fs step 5, from RB7's approved plan): pci.fs port I/O (PIC mask, fw_cfg, reset/poweroff) goes through the hw.fs layer (ioPortOf/ioRd*/ioWr*), and the reset-register MMIO write goes through mmioWr8. No behavior change. Config-space 0xCF8/0xCFC access was already moved by RB7.13 (S1).

## Claims (tests)

    bash -c "tools/build/b path efi"
    bash scripts/test_boot_pci.sh

## Selftest of this exact set

PASS 2026-12-16 10:27:35 in selftest-RB8.s5-1216-101223 (note: tested with since-landed dep(s) )

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
