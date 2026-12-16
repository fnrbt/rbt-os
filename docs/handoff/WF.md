# Track WF: OS Wi-Fi (Intel AX211 + MediaTek MT7922 drivers, 802.11 layer, supplicant). Handoff 2026-12-16

## What WF owns
- os/wifi.fs (class contract: typed [<Struct; RawOverlay>] messages, kinds 0x0E00-0x0EFF: 0x0E01.. hw-ops,
  0x0E40.. driver events, 0x0E80.. wlan<->supplicant, 0x0EC0.. user API), os/wlan.fs (shared 802.11 layer proc:
  scan cache, BSS select, auth/assoc SM, keys, roam, PS policy), os/iwl.fs (AX211 driver proc), os/mt7922.fs
  (MT7922 driver proc), os/wpa.fs (supplicant proc: WPA2-PSK, WPA3-SAE group 19 + H2E, PMF/IGTK),
  os/wifitest.fs (test client), fakewifi/multi/iwl/host.sh + fakewifi/multi/mt7922/host.sh (multi hooks),
  scripts/test_crypto_k.sh (JIT check of the crypto*K twins). The crypto*K twins section of os/crypto.fs is
  owned by track C since C.4.
- Architecture: driver procs own PCI/MMIO/DMA/firmware, register an N2 netdev (802.3) and a wifi device on
  wfRegRing; EAPOL and mgmt go to wlan; wlan <-> wpa by ring messages only. No cross-proc closures.

## Landed today
- Nothing landed yet.

## Pending sets (R exports them to docs/handoff/WF/sets/)
- WF1/1216-062216-3466785  --after N2,V7,X   claim: fakewifi/multi iwl hook (os mode). AX211 boot (ALIVE, PNVM),
  scan 4 APs, open connect, DHCP, ping 3/3, model errors 0. Selftest PASS (selftest-WF1-1216-062404).
  Files: os/wifi.fs wlan.fs iwl.fs wifitest.fs files.txt, kernel.fs hook (wifiBoot () after fwsvcInit, 3/3
  context patch), fakewifi/multi/iwl/host.sh (builds a private MBR+FAT32 fw.img at test time).
- WF2/1216-063747-4035537  --after WF1,X2    claim: multi mt7922 hook. MT7922 fw, scan, open connect, DHCP,
  ping 3/3, protoErr 0. Selftest PASS (selftest-WF2-1216-063750). The driver sends EXT RADIO_ON_OFF_CTRL (0x05)
  mode 2 as Linux does (the model keeps the radio off until then).
- WFk/1216-104625-2534438  --after RC.28     claim: scripts/test_crypto_k.sh (CRYPTO_K PASS). crypto*K twins
  (int<bytes> offsets after RC.22), test scratch via RC.28 kScratch. C.3/C.4 chain --after WFk.

## Unsubmitted work: handoff/WF/overlay (see overlay/NOTES.txt)
- INT32 PORT SET of wifi/wlan/iwl/mt7922/wifitest: builds (pre-RC.22 base), tested on both chips; HELD for
  RC layer v1, needs the RC.22 retype + layer/IRQ/units work.
- SUPPLICANT SET os/wpa.fs + wifitest wpaBoot + patches/wf4-files.patch. Int32-clean.
  Verified (KVM, dev2 EFI): WPA2 on both chips; WPA3-SAE on AX211 (SAE commit H2E -> confirm -> 4-way ->
  GTK id 1 + IGTK id 4 -> DHCP -> ping 3/3, model errors=0). MT7922 WPA3 not run yet.
- scripts/wifi_fw.sh (pinned fetcher, sha256) in overlay/scripts.

## Verdict matrix so far (both chips via the OS drivers, emulated models)
| test                | AX211 | MT7922 |
|---------------------|-------|--------|
| fw boot + scan      | PASS  | PASS   |
| open + DHCP + ping  | PASS  | PASS   |
| WPA2-PSK            | PASS  | PASS   |
| WPA3-SAE + PMF      | PASS  | not run|
| roam / PS / rfkill  | not run | not run |
| model log clean     | PASS  | PASS   |

## Coordination with C (crypto)
- C's unsubmitted replacement C.3 (handoff/C) absorbs C.4; then chain the supplicant set --after that C.3
  instead of C.4. C plans to make the crypto*K length/key-length args int<bytes>: that changes the calls in
  os/wpa.fs, so do it as one coordinated set with C.

## Open bugs
- None known open. Fixed en route: kernel hook patch fuzz-placed inside a lambda (fixed by 3/3 anchored patch),
  readonly vvfat firmware disk (fixed: private fw.img), files.txt 3-way misplacement (fixed: symmetric patch),
  MT7922 radio off / 0 beacons (fixed: RADIO_ON_OFF_CTRL).

## Next steps (in order)
1. Watch WF1, WF2, WFk land; if a WF selftest goes red, fix or withdraw at once.
2. Run MT7922 WPA3: `KVM=1 EFI=<dev EFI> NAME=s_mt CHIP=mt SECS=300 WIFITEST="scan connect:fsc-wpa3:fsc-sae-password status dhcp ping:3" tools/run_iwl_os.sh`
   (handoff/WF/tools). Expect [WPA] SAE ... handshake complete, done ok=5 fail=0.
3. Submit the supplicant set: overlay os/wpa.fs + os/wifitest.fs, --patch patches/wf4-files.patch, --after WF2,C.4,
   test = a multi claim running the WPA2 + WPA3 steps on both chips (extend the hooks' WIFITEST cmdline).
4. When RC layer v1 lands: port set = retype_offsets.py; replace the local helpers in wifi.fs with hw/dma/time
   layer calls; RB8 IRQ API (irqWaitAlloc, msiProgram with LAPIC id, sync WaitIrq) instead of fixed vectors,
   iwlWriteStub, idtSetEntry, MSI cap pokes; delete dev.fs lyrVectorReserved 0x78/0x79 in the same set with
   "REMOVES RB8: ..." in --desc; units on all dimensioned numbers; hw lint 0, no certain/likely --int32-report rows.
5. Roam (ctl `ap <ssid> off` -> beacon loss -> reconnect in-ESS without link down), PS + wake on inbound, rfkill,
   on both chips. Then the final verdict matrix to main.

## Rulings from main to keep
- Layer rules (LAYER_NOTICE): abstract hardware; no compiler/runtime knowledge outside rt.fs/stubs.fs; F# units on
  every dimensioned number; an int->int64 widening alone is rejected. Don't invent local helpers: ask RC.
- Port DONE = hw lint 0 + no certain/likely --int32-report rows + regs/DMA/time via the layer + units.
- No new fixed IRQ vectors (0x78/0x79 reserved for WF only until the port; bdev pool 0x60-0x7F).
- New leaf files int32-clean. GC heap only for data structures; bulk data out of heap (ref-counted bufs).
- Processes talk only by ring messages + buf handles; ISRs only wake. Wraps pure.
- Fidelity: never shape a model to suit the OS.
- Claims print the EFI line and fail loudly with "EFI BUILD FAILED" if the EFI is missing.
- Firmware disk is built at test time, never in the overlay. Firmware never in git.
- Builds only via tools/build/b; VM runs via b vm; changes only via tools/wave/w sets (--patch needs 3/3 context,
  refused on fuzz); a pending set re-submit needs --replace.

## External inputs
- linux-firmware pinned commit 217ca6e4deac7617b421ec62bbb43c5c8a520a59 (2026-03-18; = Ubuntu package
  20260319.git217ca6e4, which the hooks read from /lib/firmware/*.zst):
  a68167801e24ac5c03f594f23ca7c0c1b151c7cfbe97da45ee22206dc2d970bf intel/iwlwifi/iwlwifi-so-a0-gf-a0-89.ucode
  e855e1e545e76a62b2314dfbcdaf36fe12ca5e798b7d00c5e9a1d4740732ff09 intel/iwlwifi/iwlwifi-so-a0-gf-a0.pnvm
  6d04988f5f44fc41e9404a492291a7a519b38e6aea6369b2f939cd0c70765f5a mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin
  1226f5b30531b2f027897a4a499fb77c31f4a39025c98e5a9896769aaa781fda mediatek/WIFI_RAM_CODE_MT7922_1.bin
  Fetch: overlay/scripts/wifi_fw.sh (sha256-checked cache outside the tree).
- Models: fakewifi (X, AX211) and fakewifi/Mt7922 (X2). Test APs are the models' built-in synthetic ones
  (open / WPA2 / WPA3-SAE / 6 GHz SAE-H2E); the test passphrases are model defaults.

## Files in handoff/WF
- overlay/ (see NOTES.txt), patches/wf4-files.patch, tools/run_iwl_os.sh (KVM=1 option; MAC is a placeholder),
  tools/assemble.sh + build_os.sh (dev-tree build via b slot --pe), tools/port_iwl.py + port_mt.py (the
  mechanical int32 rewrite scripts used for the port), notes/port_notes.txt (RB8/RC IRQ + REMOVES notes),
  notes/mt7922_key.txt (MT7922 model register/command digest), notes/wifitest.port-only.fs.
