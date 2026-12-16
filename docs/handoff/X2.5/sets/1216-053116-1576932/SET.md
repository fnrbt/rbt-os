# Wave set X2.5/1216-053116-1576932

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:31:16
- base baseline: f4218739c7ed43f6
- --after: X2.4
- files: 3 changed

## Description

X2.5 (after X2.4): MT7922 AP-initiated deauthentication and disassociation tests on the shared Air (X's 'ap <k> deauth|disassoc [reason]'). For open and WPA3 (where the frame is a CCMP-protected robust management frame), the STA must report the AP's reason, not a locally generated one, then reconnect. Model: rx_dec_mgmt counts management frames the hardware decrypted; the verdict requires >0, i.e. the WPA3 deauth/disassoc went through hardware decryption (mt76 checks its PN in the management PN space).

## Claims (tests)

    TESTS="probe up apdeauth apdisassoc" fakewifi/Mt7922/harness/run_mt7922.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
