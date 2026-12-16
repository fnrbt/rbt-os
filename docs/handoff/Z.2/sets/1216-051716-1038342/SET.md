# Wave set Z.2/1216-051716-1038342

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:17:16
- base baseline: 067ccd9b3699ef01
- --after: Z
- files: 2 changed

## Description

Z.2: harness/multi/multi.sh os phase: no silent 'b path efi' fallback. Without OS_EFI and without a present B_PIN_EFI it prints 'EFI BUILD FAILED ...' (stderr + os/efi-build.log) and the os kernel item FAILs (rc 1, no boot); an OS_EFI that is missing fails the same way. Prints the standard 'EFI: <path> sha256=<16> built=<mtime>' line (os/efi-id.txt). Disjoint from AV's multi.sh hunks. Claim scripts/test_multi_efi_missing.sh (no VM).

## Claims (tests)

    bash scripts/test_multi_efi_missing.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
