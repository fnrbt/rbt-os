# Wave set AP2.2/1216-051520-1002602

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:15:20
- base baseline: af575ef42b571049
- --after: AP2
- files: 1 changed

## Description

AP2 follow-up: gate the fakefch Core unit tests (AMD GPIO register semantics, wire-OR, i2c-hid probe through the AMDI0010 window) in check_all's full tier (item fch-core-tests; dn build with --artifacts-path under the check dir, so the tree's obj/bin are untouched; SKIP without fakefch/). Kept out of AP2's quick claim to keep that claim cheap. Main asked for this. Additive only.

## Claims (tests)

    bash -n fakegpu/harness/check_all.sh && grep -q "run_item fch-core-tests item_fch_core_tests" fakegpu/harness/check_all.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
