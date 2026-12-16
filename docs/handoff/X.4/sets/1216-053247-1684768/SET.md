# Wave set X.4/1216-053247-1684768

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:32:47
- base baseline: 296cc387b9bdeda3
- --after: X.3
- files: 1 changed

## Description

X.4 (after X.3): AX211 firmware rate scaling (TLC). iwlmvm on fw 89 delegates rate selection to firmware: it sends TLC_MNG_CONFIG_CMD v4 (DATA_PATH 0x0f) per station and reports TX bitrate only from TLC_MNG_UPDATE_NOTIF (DATA_PATH 0xF7). The model ignored the command, so 'iw link' showed tx 1.0 MBit/s forever and data TX used the lowest legacy rate. Now: parse the v4 config (sta_id, max_ch_width, mode non-HT/HT/VHT/HE, chains, SGI, non-HT/HT/VHT/HE rate masks), pick the top allowed rate, use it for that station's data TX and answer with TLC_MNG_UPDATE_NOTIF (flags RATE, rate_n_flags v2). Cleared on STA_REMOVE and firmware stop. Claim: claim_cd.sh (open/WPA2/WPA3 + TCP; tx bitrate now HT/HE MCS).

## Claims (tests)

    bash fakewifi/harness/claim_cd.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
