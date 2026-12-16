# Wave set X2.4/1216-052904-1432970

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:29:04
- base baseline: 296cc387b9bdeda3
- --after: X2.3
- files: 4 changed

## Description

X2.4 (after X2.3): MT7922 6 GHz preferred scanning channels. Firmware scan: on 6 GHz, probe requests only on PSC channels (ch % 16 = 5) and only after the 20 TU probe delay; non-PSC 6 GHz channels are scanned passively. The scan request's 6 GHz list is logged with PSC/non-PSC counts; probes6g/passive6g in status. Test 'psc' (adds fsc-6g-np, a 6 GHz AP on non-PSC ch 9 / 5995 MHz): coloc and plain scans (mt792x WIPHY_FLAG_SPLIT_SCAN_6GHZ) find PSC 6135 and not 5995; 'scan freq 5995' finds it passively. Verdict checks that a PSC-only list and a non-PSC request reached the firmware, with at least one passive non-PSC visit. Harness: per-test AP extras on a shared base environment; ctl() defined at the top of the guest script.

## Claims (tests)

    TESTS="probe up psc" fakewifi/Mt7922/harness/run_mt7922.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
