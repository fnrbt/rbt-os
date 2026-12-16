# Wave set V5/1215-212214-2661031

- status: PENDING (queued); never gated
- submitted: 2026-12-15 21:22:14
- base baseline: 6165b0b6d9453c4d
- --after: V4
- files: 4 changed

## Description

Track V5 (after V4): writable VM disks for H. bdev.fs: GPT partitions named FSCVM-* get kind PART_VM (9), registered read-write (partWritableKind = test kinds or PART_VM); GPT partition names kept (partNames page, 64 B each) and partFindName (s: string) returns the partition index or -1; partScanDone flag set (after mfence) once storageScanAll finishes, so clients (H's VMM blk backend, fwsvc) wait for it instead of racing the scan. storage.fs: [STOR] vm-disk <name> found pi=N self-check. scripts/storage/mkimg.sh adds an 8 MiB FSCVM-selftest partition (random seed 9); verify.py checks it is registered FSCVM rw, found by name, and unchanged (protected-region hash). selftest PASS selftest-V5-1215-205454 on bb5b678 + M2 + V3 + V4.

## Claims (tests)

    bash scripts/storage/test_storage.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
