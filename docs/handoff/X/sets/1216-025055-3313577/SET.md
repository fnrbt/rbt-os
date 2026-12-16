# Wave set X/1216-025055-3313577

- status: PENDING (queued); never gated
- submitted: 2026-12-16 02:50:55
- base baseline: 0cefc3c3edd8b752
- --after: (none)
- files: 27 changed

## Description

X superset (replaces X/1215-020734): AX211 Wi-Fi checkpoints (c)-(e) + matrix, on top of the Air/datapath/hwtrace set.
Includes everything of X/1215-020734 (EAPOL length, PMKSA/SAE open-auth/PMKID, TIM + DTIM group buffering; RX queues draw RBDs from the default queue; firmware TX PN; TX checksum offload; trace-derived CSR timing; ALIVE timing; DERIVED.md; harness/hwtrace kit + scrubbed AX200 trace + selftest).
New:
- Air/Medium: serial medium per channel (fixes out-of-order delivery -> replayed PN and iwl_pcie_reclaim out-of-range under bulk TX). X2 checked MT7922 with it.
- Air/Ap+Env: AP disassoc ("ap <k> disassoc [r]", CCMP under MFP, STA back to state 1) and unprotected deauth ("ap <k> deauth-unprot [r]"; PMF STA keeps the association via an SA Query, which the AP answers).
- Model: missed-beacon notification (MAC_CONF 0xF6 v5 / legacy 0xa2 v4 per the ucode table) -> mac80211 beacon loss / roam; firmware state (stations, links, keys, queues, session protection) cleared on firmware stop; SESSION_PROTECTION REMOVE cancels with no end notif; ICT interrupt cause table (CSR_DRAM_INT_TBL: entries (inta&0xff)|((inta>>16)&0xff00) written before signalling, so the legacy INTx/MSI path works; before, Linux saw "irq nobody cared"); causes latched while masked are signalled on unmask; --env-file; --trace-cmds fix.
- Harness: ctl bridge (HMP monitor + X2's mt7922_ctl.py), roam env pair, tests roam/reconnect/disassoc/unprot/ps/rfkill/reload; verdict allows Linux's genuine RF_KILL warnings, the pci=nomsi MSI refusal and the swcrypto refusal; claim_cd.sh, claim_e.sh; sink.sh is obsolete.
- DERIVED.md: MSI-only is not covered on purpose (the real AX211 has MSI-X; hiding it would break the fidelity rule).
Verdict matrix (Linux 7.0.0-48 iwlwifi/iwlmvm, fw 89 so-a0-gf-a0, strict dmesg + model log):
  pc smp2 MSI-X: (a) (b) (c) (d: WPA2, WPA3-SAE+PMF) (e: roam, reconnect, disassoc, unprot, ps, rfkill, reload) PASS
  q35 smp4: probe scan wpa2 wpa3 roam reload PASS
  pc smp1 pci=nomsi (INTx): probe open wpa2 ps rfkill PASS
  swcrypto=1: iwlmvm refuses it (HW crypto stays); open/wpa2/wpa3/unprot PASS
Claims: claim_ab.sh, hwtrace selftest.sh, claim_cd.sh, claim_e.sh.

## Claims (tests)

    bash fakewifi/harness/claim_ab.sh
    bash harness/hwtrace/selftest.sh
    bash fakewifi/harness/claim_cd.sh
    bash fakewifi/harness/claim_e.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
