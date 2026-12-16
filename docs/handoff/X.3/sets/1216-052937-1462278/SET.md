# Wave set X.3/1216-052937-1462278

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:29:37
- base baseline: 296cc387b9bdeda3
- --after: X.2
- files: 4 changed

## Description

X.3 (after X.2): AX211 AP_TX_POWER_CONSTRAINTS_CMD + 6 GHz H2E test. iwlmvm sends PHY_OPS 0x0c (iwl_txpower_constraints_cmd v1: link_id, ap_type LPI/SP/VLP, eirp[5], psd[16]) on every 6 GHz association because fw 89 lists the command; the model now validates it (28 bytes, known link, ap_type <= 2), keeps the limits per link and clears them on firmware stop (was: 'unmodelled host command'). Harness: h2e test = WPA3-SAE hash-to-element only (sae_pwe=1) + PMF on the 6 GHz BSS, assoc/DHCP/ping/TCP, passes only when wpa_supplicant derives keys with H2E=1 at >= 5925 MHz; wpa.log is truncated per association (it appended across tests before, so evidence could come from an earlier test); verdict knows the h2e sub-steps. Claim: claim_h2e.sh (probe up h2e).

## Claims (tests)

    bash fakewifi/harness/claim_h2e.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
