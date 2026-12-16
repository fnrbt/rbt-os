# Wave set N2.4/1216-102652-1875334

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:26:52
- base baseline: 6c02ba795da56f6d
- --after: (none)
- files: 1 changed

## Description

N2.4 (independent, small): fakenic/rtl8125/harness/run_r8125.sh only. Fixes the r8125 keep claims holding VM slots for 30 min.
- Run dir is unique per run: fakenic/runs/<NAME>.<pid>. Concurrent runs with the same NAME (wave gates, spec waves, selftests: claim-r8125-msix etc.) shared one dir, and each start wiped it. Guests then read each other's logs or stalled (found by R; wave 1216-062117: qemu_rc=124 at 1800 s).
- Host safety timeout drops to 300 s (1800 s only when TESTS includes soak). A normal run takes 40-90 s.
REMOVES N:fixed run dir runs/$NAME and TIMEOUT default 1800 (own lines; replaced as above).

## Claims (tests)

    env NAME=claim-r8125-msix BULK_MB=4 tools/build/b run bash fakenic/rtl8125/harness/run_r8125.sh

## Selftest of this exact set

PASS 2026-12-16 10:26:42 in selftest-N2.4-1216-095933

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
