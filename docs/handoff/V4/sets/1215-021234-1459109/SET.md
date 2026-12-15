# Wave set V4/1215-021234-1459109

- status: PENDING (queued); never gated
- submitted: 2026-12-15 02:12:34
- base baseline: c8747ce786037d98
- --after: M2 V3
- files: 5 changed

## Description

Track V: NVMe/AHCI lost-interrupt watchdog (I's pattern): in IRQ mode only the IRQ wake reaps; a fixed 100 ms deadline tick sees visible work (NVMe CQ phase / AHCI PxCI,TFES) on two ticks with no ISR count change -> 'warn: lost interrupt', counted and serviced; [STOR] lost-interrupts=N and verify.py fails on N>0; fault knob fw_cfg opt/fsc/stor_fault=1 drops the 20th IRQ wake (gives lost=1, FAIL, I/O recovered). bdevComplete replies only to a live ring owner (M2's ringOwnerAlive), else frees the request.

## Claims (tests)

    bash scripts/storage/test_storage.sh

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
