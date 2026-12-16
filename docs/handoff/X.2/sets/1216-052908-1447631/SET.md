# Wave set X.2/1216-052908-1447631

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:29:08
- base baseline: 296cc387b9bdeda3
- --after: X2.3 X
- files: 1 changed

## Description

X.2 (after X + X2.3): Air AP HE capability element fix. HE PHY capabilities byte 6 had bit 7 (PPE Thresholds Present) set while the element carries no PPE field, so mac80211's ieee80211_he_capa_size_ok() dropped the AP's whole HE capability on every band: 2.4/5 GHz silently fell back to VHT/HT, and 6 GHz associations were refused ('HE 6 GHz AP is missing HE/HE 6 GHz band capability', 'Rejecting non-HE 6/7 GHz connection'). Byte 6 0x95 -> 0x15. After X2.3 because with HE the MT7922 driver sends CE SET_MU_EDCA_PARMS, which X2.3 models. Claim: claim_cd.sh (open/WPA2/WPA3 assoc, DHCP, ping, TCP 4 MB/2 MB; AX211 now negotiates HE on 2.4 GHz).

## Claims (tests)

    bash fakewifi/harness/claim_cd.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
