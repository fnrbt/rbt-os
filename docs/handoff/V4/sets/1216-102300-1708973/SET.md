# Wave set V4/1216-102300-1708973

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:23:00
- base baseline: a26be21a6c7911b1
- --after: M2 V3
- files: 5 changed

## Description

Track V: NVMe/AHCI lost-interrupt watchdog (I's pattern): in IRQ mode only the IRQ wake reaps; a fixed 100 ms deadline tick sees visible work (NVMe CQ phase / AHCI PxCI,TFES) on two ticks with no ISR count change -> 'warn: lost interrupt', counted and serviced; [STOR] lost-interrupts=N and verify.py fails on N>0; fault knob fw_cfg opt/fsc/stor_fault=1 drops the 20th IRQ wake (gives lost=1, FAIL, I/O recovered). bdevComplete replies only to a live ring owner (M2's ringOwnerAlive), else frees the request.
 REMOVES V3:the reap-until-empty loop and its edge-triggered MSI-X comment move into a helper above (same behaviour, comment kept there). Resubmitted with a fresh selftest on the current base (queue prune).

## Claims (tests)

    bash scripts/storage/test_storage.sh

## Selftest of this exact set

PASS 2026-12-16 10:22:48 in selftest-V4-1216-084847

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
