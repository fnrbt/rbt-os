# Wave set X2.3/1216-052856-1398815

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:28:56
- base baseline: fe81a4ff388c960e
- --after: X2.2
- files: 1 changed

## Description

X2.3 (after X2.2): MT7922 firmware handles CE SET_MU_EDCA_PARMS (0xb0). mt7921_mcu_set_tx sends it after SET_EDCA_PARMS on every HE association (vif he_support); before this it was an unhandled command, a strict verdict error. Payload {ver, pad, len, bss_idx, qos, wmm_idx, pad, {cw_min, cw_max, aifsn, acm, timer, pad[3]} x4, pad[32]}; ECW range is linted; stored per ACI (the HE MU EDCA set applies only after the STA answers a Trigger frame, and nothing in the environment sends Triggers); cleared at WFSYS reset; mu_edca_sets in status. Must land before X's HE capability fix (X.2 chains --after this set).

## Claims (tests)

    TESTS="probe up connect" fakewifi/Mt7922/harness/run_mt7922.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
