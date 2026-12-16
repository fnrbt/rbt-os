# Wave set V9/1216-043549-529935

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:35:49
- base baseline: ad9f53c5ce699508
- --after: (none)
- files: 1 changed

## Description

V9 (track V): scripts/storage/test_storage.sh never falls back to another EFI. With B_PIN_EFI set, a missing/empty file is "FAIL: EFI BUILD FAILED" rc 2 (it used to fall back silently to `b path efi`, so a failed candidate build tested the baseline image). Without B_PIN_EFI, a failed `b path efi` is the same loud FAIL. The log prints the tested image: "EFI: <path> sha256=<16 hex> built=<mtime>".

## Claims (tests)

    bash scripts/storage/test_storage.sh q35-nvme

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
