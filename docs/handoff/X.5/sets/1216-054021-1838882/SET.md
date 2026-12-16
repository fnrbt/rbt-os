# Wave set X.5/1216-054021-1838882

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:40:21
- base baseline: 86047df794bced14
- --after: X.4
- files: 1 changed

## Description

X.5 (after X.4): Air AP advertises VHT on 5 GHz and sends HE-rate downlink to HE stations. Beacons, probe and association responses on 5 GHz BSSes now carry VHT Capabilities (MCS 0-9, 1-2 SS) and VHT Operation (20/40 MHz, cf. HT operation) as every 802.11ac/ax 5 GHz AP does; without them mac80211 caps a 5 GHz connection at HT and never negotiates HE there. At association the AP records the station's HE MCS support (HE cap MCS map) and sends data at HE MCS 7/9/11 to HE stations; legacy/HT stations keep the band's rate. REMOVES X:Ap.sendData fixed dataRate() (replaced by HE rate for HE stations). MT7922 (X2) cleared: its c16 regression passed on this Air. Claim: claim_cd.sh.

## Claims (tests)

    bash fakewifi/harness/claim_cd.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
