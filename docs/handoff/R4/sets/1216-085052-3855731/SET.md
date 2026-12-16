# Wave set R4/1216-085052-3855731

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:50:52
- base baseline: df0bed338facb270
- --after: (none)
- files: 1 changed

## Description

R4: retire the os-kvm-mdai-smp4 gate item (full tier): the mdai pool is off since 12-16 09:00 (user); after the cutoff b runs B_REMOTE jobs locally, so the item only duplicated os-kvm-smp4. Coordinator-approved 12-16.

## Claims (tests)

    bash -n fakegpu/harness/check_all.sh && ! grep -q "os-kvm-mdai-smp4" fakegpu/harness/check_all.sh

## Selftest of this exact set

PASS 2026-12-16 08:50:51 in selftest-R4-1216-085045

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
