# Track X (Wi-Fi: Intel AX211 CNVi model + shared Air) - handoff

## What X owns
- `fakewifi/Air/` - the shared, device-independent air medium. It is shared with X2 (MT7922, `fakewifi/Mt7922`). It contains:
  - Medium/channels/PHY airtime;
  - 802.11 helpers;
  - CCMP/GCMP/BIP/keywrap/KDF;
  - EAPOL;
  - SAE (P-256 HnP + H2E);
  - the AP simulation: beacons, probe responses, auth, assoc, WPA2/3 4-way + group key, PMF/SA Query, PS buffering, TIM, uplink bridge;
  - the env spec and its controls.
- `fakewifi/Core/` and `fakewifi/Native/` - the AX211 model (8086:51f0 at 00:14.3, fw 89 so-a0-gf-a0), built as the NativeAOT `libfakewifi_iwl.so` for fsc-pci-model.
- `fakewifi/harness/` - the Linux iwlwifi/iwlmvm oracle harness: `run_iwl.sh`, `iwl_guest.sh`, `iwl_verdict.py`, and the claim scripts.
- `fakewifi/DERIVED.md` - where each model value comes from: measured, derived, or unknown.
- `harness/hwtrace/` - the generic vfio-pci real-hardware trace kit, plus the scrubbed AX200 reference trace.

## Landed
- `X/1214-233513-3985853`, in wave 1215-005724. Contents: Air + the AX211 model.
- Claim: `bash fakewifi/harness/claim_ab.sh`, checkpoints (a) and (b): probe, fw 89 + PNVM, ALIVE, wlan0 up, and a scan that finds all 4 APs (2.4 / 5 / 6 GHz).

## Pending sets (R exports these)
- `X/1215-020734-1427076` (20 files, no `--after`).
  - Air:
    - EAPOL length fix (77-byte descriptor);
    - PMKSA cache, open auth on SAE, PMKID check at assoc (status 53 on mismatch);
    - TIM partial virtual bitmap and group frames buffered until DTIM.
  - Model:
    - RX queues 1..N draw RBDs from the default queue;
    - the firmware builds the CCMP/GCMP header from a per-key TX PN (seeded by tx_seq);
    - TX checksum offload (TX_CMD v10 `offload_assist` at +8);
    - fixes derived from the trace: FH_INT_MASK bits 0x2bffff, MAC_CLOCK_READY after 0.6 ms, MASTER_DISABLED after 30 us;
    - ALIVE timing (IML 25 ms, ALIVE about 45 ms after start);
    - DERIVED.md;
    - `--verbose` uplink TCP trace.
  - Harness: TCP host peer (`wifi_peer.py`).
  - Also includes `harness/hwtrace/`.
  - Claims: `bash fakewifi/harness/claim_ab.sh` and `bash harness/hwtrace/selftest.sh`. Both passed `w selftest`.
  - Submitted with `--force`: the shared-tree fakewifi files only looked newer because of mtimes. I diffed each one and the only extra lines were my own earlier versions.
- `X2/1215-032112-2044456` is X2's set, with `--after X/1215-020734`.

## Unsubmitted work
Location: `handoff/X/overlay/`. That copy is the full overlay source, and `NOTES.txt` there lists exactly what goes beyond the pending set. In short:
- Serial medium per channel (Air/Medium.fs).
- AP disassoc and unprotected deauth, with their controls (X2 asked for these).
- Missed-beacon notifications (roaming depends on them).
- Firmware state cleared when the firmware stops.
- SESSION_PROTECTION REMOVE cancels the session.
- `--env-file`.
- `--trace-cmds` bug fix.
- (e) tests in the guest harness: roam, reconnect, ps, rfkill, reload, disassoc, unprot.
- `claim_cd.sh`.

Tested with the strict verdict:
- open, wpa2 and wpa3 (assoc, DHCP, ping, 4 MB rx and 2 MB tx over TCP): PASS.
- roam, reconnect, ps, rfkill, reload: PASS.
- The disassoc and unprot tests and the Ap.fs/Env.fs disassoc code: never built or run, because the last build was killed by the wind-down.

## Checkpoint status (AX211 under Linux 7.0.0-48 iwlwifi/iwlmvm; pc machine, TCG, smp 2, MSI-X)
| step | status |
|---|---|
| (a) probe / fw / ALIVE / up / clean dmesg | PASS (landed claim) |
| (b) scan 2.4 / 5 / 6 GHz | PASS (landed claim) |
| (c) open: assoc, DHCP, ping, TCP both ways | PASS (unsubmitted claim_cd) |
| (d) WPA2-PSK | PASS |
| (d) WPA3-SAE (HnP) + PMF=2 | PASS |
| (d) SAE H2E on the AX211 | not tested (the AP code exists; X2 exercised it on 6 GHz) |
| (e) roam, reconnect, ps, rfkill, reload | PASS |
| (e) disassoc, unprot (PMF SA Query) | not run |
| (e) matrix: q35, smp 1/4, MSI (non-MSI-X), swcrypto=1 | NOT DONE |
| hostapd interop cross-check | NOT DONE |

## Open bugs, gaps and evidence
- Reset values of CSR registers are unknown for so-a0. The model uses 0. The 22000-family values from the AX200 trace are listed in DERIVED.md. A real AX211 (CNVi) trace is needed; the hwtrace kit can capture one if hardware is available.
- The missed-beacon threshold (notification from the 4th missed beacon onward) is derived, not measured.
- SESSION_PROTECTION MODIFY (action 2) fails loudly. Linux has not been seen sending it.
- A-MSDU TX with checksum offload fails loudly ("not modelled"). Linux has not triggered it because there are no BA sessions on TX.
- The OS-side driver is not X's job. WF (agent a95c861b3c0a6677e) is writing an OS AX211 driver against the model and plans `fakewifi/multi/iwl`; I answered their questions.

## Exact next steps
1. Build `handoff/X/overlay/fakewifi/Native` with `tools/build/dn publish -c Release -r linux-x64 -o out -nodeReuse:false`, then fix any compile error in the Ap.fs/Env.fs disassoc additions.
2. Run `cd fakewifi/harness && TESTS="probe up disassoc unprot" ./run_iwl.sh`, with `FSC_ROOT` set to the repo.
3. Re-run `TESTS="probe up open wpa2 wpa3"` and `TESTS="probe up roam reconnect ps rfkill reload"`. Both must give VERDICT PASS.
4. Submit as track X with `--after X/1215-020734`. Claims: `claim_ab.sh` and `claim_cd.sh`, plus a new `claim_e.sh` that runs `TESTS="probe up roam reconnect ps rfkill reload disassoc unprot"`. Run `w selftest` first. Tell X2 the set id, since they gate their disassoc claim after it.
5. Matrix: `MACHINE=q35`, `SMP=1/4`, MSI instead of MSI-X (needs a fsc-pci-model msix=off knob or `pci=nomsi`), and `MODPARAMS=swcrypto=1`.
6. hostapd interop cross-check of the Air AP (wpa2 / wpa3 / H2E).
7. Final report: verdict matrix, coverage, gaps.

## External inputs
- Kernel 7.0.0-48-generic. The harness copies `/boot/vmlinuz` and takes modules from the host's `/lib/modules`.
- Firmware comes from the Ubuntu package linux-firmware 20260319.git217ca6e4:
  - `iwlwifi-so-a0-gf-a0-89.ucode.zst`: sha256 86130f25e6669be5ff7e512ff95bb87a8328af76e1515dadd3789cc402703a6a. Decompressed: a68167801e24ac5c03f594f23ca7c0c1b151c7cfbe97da45ee22206dc2d970bf.
  - `iwlwifi-so-a0-gf-a0.pnvm.zst`: sha256 dd766b164ddfc8a39606a2c5dc57e5b51220faf4f8c6c112c1f2c8a783df68e5.
  - `iwlwifi-cc-a0-77.ucode.zst` (AX200, hwtrace only): sha256 6a1ffebd719c636870f9fc65f03c5f155121c3bc65876e57a982a6af17d24c5b.
- Guest userland: busybox, iw and wpa_supplicant from the host (copied into the initrd by `run_iwl.sh`).
- QEMU: `fakegpu/qemu` prefix with fsc-pci-model; the `ctl` qom property is used for runtime control.
- Real-hardware trace host: used once, user-approved, for the AX200 trace.
  - The AX200 was restored to iwlwifi and verified by me and by main.
  - The work dir and modules it loaded were removed.
  - Nothing of X's remains there.
  - The method and safety checklist are in `harness/hwtrace/README.md`.
- Privacy: raw traces were never committed. The checked-in `.hwt` has its SSIDs and BSSIDs removed and the device MAC scrubbed.
