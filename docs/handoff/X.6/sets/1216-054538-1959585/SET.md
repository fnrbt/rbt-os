# Wave set X.6/1216-054538-1959585

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:45:38
- base baseline: bb196637c4a278ac
- --after: X.5
- files: 4 changed

## Description

X.6 (after X.5): AX211 MCC_UPDATE response advertises the channel-width capabilities + HE link test. The response 'cap' field was 0, so iwlwifi's iwl_parse_nvm_mcc_info built a self-managed regdomain with every 5/6 GHz rule NO-HT40/NO-80MHZ/NO-160MHZ; mac80211 then capped every 5 GHz connection at HT 20 MHz even with a VHT/HE AP. Now cap = 40/80/160 allowed in the bit layout iwl_get_reg_capa expects for the response version the driver negotiated (v8+: BIT4|BIT3, 40 implicit; v6-7: 40 BIT8, 80 BIT4, 160 BIT3, MCS8/9 BIT5/6; older: 160 BIT2, 80 BIT3, MCS8/9 BIT4/5). DERIVED.md records the value as derived. Harness: new 'he' test (WPA2 on 5 GHz, DHCP, ping) passes only if 'iw link' shows HE-MCS for both rx and tx and wpa_supplicant reports wifi_generation=6. Claim: claim_he.sh (probe up he).

## Claims (tests)

    bash fakewifi/harness/claim_he.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
