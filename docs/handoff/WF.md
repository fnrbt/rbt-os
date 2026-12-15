# Track WF: OS Wi-Fi drivers (Intel AX211 + MediaTek MT7922), 802.11 layer, supplicant

## What WF owns
- The planned OS files: os/wifi.fs (class contract), os/iwl.fs (AX211 driver proc), os/mt7922.fs (MT7922 driver
  proc), os/wlan.fs (shared 802.11 layer proc: scan cache, BSS selection, auth/assoc SM, keys, PS policy),
  os/wpa.fs (supplicant proc: WPA2-PSK 4-way, WPA3-SAE group 19 incl. H2E, PMF), os/wifitest.fs (test client),
  fakewifi/multi/iwl + fakewifi/multi/mt7922 hooks for harness/multi/multi.sh (agreed with X), scripts/wifi_fw.sh
  (fetches the pinned firmware).
- Message kind range 0x0E00-0x0EFF (registered by K in Kdoc/1215-032717-2162364): 0x0E01.. hw-ops, 0x0E40..
  driver events, 0x0E80.. wlan<->supplicant, 0x0EC0.. user API.

## Landed / pending
- Nothing landed.  No pending set.
- Unsubmitted work: handoff/WF/overlay (os/wifi.fs, os/wf_fw.fs; see overlay/NOTES.txt).  Design + first code
  only, never compiled.

## Dependencies (other tracks)
- N2 netdev v3 (os/netdev.fs, queued N2/1215-015455-1269106) and N2 set 5 (netsvc stack proc + app API, to go
  --after L).  N2 adds `ndKindWifi = 5` in set 5: do NOT add it in WF.  App API: ringCreate req/resp, netOpen,
  NetMsg nmStatus {nd} -> ip/gw/status (2 = DHCP), nmPing {ip arg=seq} -> status/RTT.  netsvc restarts DHCP on
  link down->up; for a roam within the same ESS, don't report link down.
- V fwsvc (os/fwsvc.fs, set id to come from V): fwClientOpen (); fwLoad reply "intel/iwlwifi/<file>" timeoutUs
  -> buf handle (>0) or FW_E* (<0); files at <ESP>/firmware/<linux path>, LFN, max 2 MiB until M3.
  WF told V it will use exactly this; wf_fw.fs is only the stopgap.
- M3 buf capability API (bufGive/bufTake/ringSendBuf), not landed; use bufRetain/bufRelease until then.
- L isrEmitWakeStub/isrWakeAddr (os/proc.fs, in L's queued set) for the MSI WaitFlag stub.
- Track C crypto intrinsics are ALL present (compiler/Main.fs prelude): hmac/pbkdf2 (SHA1/256), crypto_wlan_prf,
  crypto_wlan_kdf, AES-CCM/GCM/CMAC/keywrap/keyunwrap, P-256 mul/add/neg/y_from_x/reduce/scalar_add/scalar_check,
  crypto_sae_pwe_hnp, crypto_sae_pt, crypto_sae_pwe_h2e.  Nothing missing for WPA2/WPA3-SAE/PMF.

## Firmware (external inputs)
- linux-firmware pinned commit 217ca6e4deac7617b421ec62bbb43c5c8a520a59 (2026-03-18; identical to the host's
  Ubuntu package 20260319.git217ca6e4).  Fetch: https://gitlab.com/kernel-firmware/linux-firmware/-/raw/<sha>/<path>
  (git.kernel.org .../plain/<path>?id=<sha> also works).
  - intel/iwlwifi/iwlwifi-so-a0-gf-a0-89.ucode   (the model's personality; X's harness uses exactly this file)
  - intel/iwlwifi/iwlwifi-so-a0-gf-a0.pnvm       sha256 e855e1e545e76a62b2314dfbcdaf36fe12ca5e798b7d00c5e9a1d4740732ff09
  - mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin, mediatek/WIFI_RAM_CODE_MT7922_1.bin
  Record sha256 of the .ucode and MT files in scripts/wifi_fw.sh when writing it.  The model (--fw) and the OS
  (ESP) must get the SAME file: the AX211 model checks IML + every DRAM section byte for byte.

## AX211 model protocol (from fakewifi/Core, X's overlay; this is what the OS driver must do)
Model source to build against: X's newest overlay at scratchpad/trackX/overlay/fakewifi (newer than X/1215-020734;
it is X's next set).  Model strictness: model.log summary `PASS|FAIL ... errors=N ... fw_errors=N`; X's verdict
fails on lines matching `FAIL |unmodelled|failed|DMA (read|write)`.  Use --verbose / --trace-cmds / --trace-regs.
QEMU topology (as fakewifi/harness/run_iwl.sh): q35, -device qemu-xhci,addr=14.0,multifunction=on,
-device fsc-pci-model,model=<so>,netdev=n0,mac=..,log=..,addr=14.3,args=--fw <ucode> --platform adl-p,
-netdev user,id=n0 (APs' uplink, DHCP 10.0.2.x, gateway 10.0.2.2).  Runtime control: -monitor unix + 
fakewifi/Mt7922/harness/mt7922_ctl.py turns "[ctl] <cmd>" serial lines into qom-set (rfkill on|off, ap <ssid> off|on|...).
Default APs: fsc-open ch6 open; fsc-wpa2 ch36 "fsc-passphrase"; fsc-wpa3 ch149 SAE "fsc-sae-password" PMF
required; fsc-6g 6 GHz ch37 SAE H2E only.
Boot (Linux pcie/ctxt-info-v2.c, gen1_2/trans-gen2.c):
1. GP_CNTRL |= INIT_DONE, poll MAC_CLOCK_READY (~0.6 ms).  Use MSI (CSR_INT / CSR_INT_MASK legacy causes:
   ALIVE bit0, RF_KILL bit7, SW_ERR bit25, FH_TX bit27, HW_ERR bit29, FH_RX bit31) or MSI-X (IVAR).
2. RX queue 0: free RBD table (16 B: rbid u16 @0, addr u64 @8), used/completion table (32 B: rbid u16 @4),
   status word (closed count u16 & 0xFFF).  One packet per RB; packet = len_n_flags u32 (size = 4 + payload),
   cmd u8 @4, group u8 @5, seq u16 @6 (0x8000 = notification), payload @8; end marker 0x55550000.
   Model RESETS q0 Ridx/Widx at image load: re-write RFH_Q0_FRBDCB_WIDX_TRG (0x1C80) when ALIVE fires
   (Linux restocks in the ALIVE irq), else the ALIVE packet never arrives.
3. Context info v2 (104 B): prph_info @8, cr_head_idx (=q0 status addr) @16, tr_tail @24, cr_tail @32,
   mtr_base (cmd queue TFDs) @52, mcr_base (q0 used table) @60, mtr_size u16 @68 = log2(n)-3,
   mcr_size u16 @70 = log2(n), prph_scratch @88, scratch size u32 @96 (=1660).
   prph scratch: version{mac_id=hw_rev,size=len/4} @0, control_flags @8 (RB_SIZE_4K bit16 | MTR_MODE bit17 |
   MTR_FORMAT_256B), pnvm base u64 @16 / size u32 @24, free_rbd_addr @48, dram.umac_img[64] @124,
   lmac_img[64] @636, virtual_img[64] @1148.
4. ucode TLV file: magic 0 / 0x0a4c5749, TLVs from @88 (type u32, len u32, data, pad to 4).  Type 19 = SEC_RT
   (offset u32 + data); sections split by separators 0xFFFFCCCC (lmac|umac) and 0xAAAABBBB (umac|paging);
   each section's data goes in its own DMA chunk, address in the matching dram array.  Type 52 = IML.
5. Kick: CTXT_INFO_ADDR 0x118 (64-bit as 2x32), IML_DATA_ADDR 0x120, IML_SIZE 0x128, HW_IF_CONFIG |= BOOT_ENA
   (bit1), then prph write UREG_CPU_INIT_RUN (0xA05C44+0x300000) = 1 via HBUS_TARG_PRPH_WADDR 0x444 =
   (addr & 0xFFFFFF) | 3<<24, WDAT 0x44C (hold MAC_ACCESS_REQ).  IML cause ~25 ms, ALIVE ~45 ms.
6. ALIVE (grp 0 cmd 1): status u16 0xCAFE; sku_id[3] u32 at payload +116 (model: 0x610d1,0,0).
7. PNVM: parse .pnvm TLVs: 64 = SKU (3 u32), 62 = version, 58 = HW type, 19 = section (offset u32 + data);
   payload chunks of the matching SKU concatenated in one DMA buffer -> scratch pnvm base/size; prph write
   UREG_DOORBELL_TO_ISR6 (0xA05C04+0x300000) = 1<<20; wait notif grp 0xC cmd 0xFE.
8. Commands on the cmd queue (TFD 256 B: num_tbs u16 @0, tbs[] 10 B {len u16, addr u64}; doorbell
   HBUS_TARG_WRPTR 0x460 = qid<<16 | ptr, ptr is a 16-bit counter, slot = ptr & (n-1)).  Wide header: cmd,
   group, seq u16, length u16, reserved, version; legacy commands use group 1.  Response = same seq.
   Model-checked payload sizes: SYSTEM 0x03 INIT_EXTENDED_CFG 4 (then REG_NVM 0x00 NVM_ACCESS_COMPLETE 4 ->
   INIT_COMPLETE notif grp0 0x04); REG_NVM 0x02 NVM_GET_INFO 4; 0x6a PHY_CONFIGURATION 28; 0x98 TX_ANT 4;
   0xc8 MCC_UPDATE 28 (mcc 'US' = 0x5553 makes 5/6 GHz active, else passive); MAC_CONF 0x08 MAC_CONFIG 52
   (id@0 action@4 type 5@8 addr@12 filter@20 is_assoc@36 aid@40); LONG 0x08 PHY_CONTEXT v4 32 (chan u32@8,
   band u8@12 0=5G/1=2.4G/2=6G, width@13); MAC_CONF 0x09 LINK_CONFIG 208 (action, link, mac, phy, addr@16,
   modify@24, active@28, bi@136, dtim@140, bssid@168); MAC_CONF 0x0a STA_CONFIG 104 (sta_id, link, peer addr
   @16, type 0 = peer @24, aid@28, mfp@36); MAC_CONF 0x05 SESSION_PROTECTION 24 (-> notif MAC_CONF 0xfb);
   DATA_PATH 0x17 SCD_QUEUE_CONFIG 36 (op0 add: sta_mask@4 tid@8 cb_size@16 bc@20 tfd@28 -> resp qid u16);
   DATA_PATH 0x18 SEC_KEY 80 (sta_mask@4 key_id@8 flags@12: cipher CCMP 2/GCMP 5, 0x10 32-byte, 0x08 MFP,
   0x40 mcast; key@16 rx_seq@64 tx_seq@72; firmware builds the CCMP header from tx_seq);
   LONG 0x0d SCAN_REQ_UMAC v17 = 1940 bytes (general @8: flags u16, start_mac@11, active dwell@12, passive
   dwell@40; channels count@45, cfg[67] x 8 B @48: flags u32 (SSID bitmap, band<<30, 6 GHz force-passive
   bit26), chan u8@+4, iter_count@+5; probe template @596: 4 segs (off u16,len u16) + buf[512] @616;
   direct SSIDs [20] x 34 B @1132) -> SCAN_COMPLETE notif grp0 0x0f; beacons/probe resps come as RX_MPDU.
   Max 67 channels: scan 2.4+5 GHz, then 6 GHz PSC channels separately.
9. Data: TX queue from SCD_QUEUE_CONFIG; TFD TBs: TB0 = first 20 B, TB1 = rest of (cmd hdr 4 + tx_cmd_gen3 28 +
   802.11 header), TB2.. = payload starting at LLC/SNAP.  tx_cmd len = 802.11 hdr + payload.  Seq =
   qid<<8 | slot.  TX response grp0 0x1c, status u16 @40 (low byte 1 = success).  RX_MPDU grp0 0xc1:
   64-byte descriptor (mpdu_len u16 @0, band<<6|mac @7, status u32 @12 (0x800 decrypted, MIC/ICV ok), energy_a
   @40 (-dBm), channel @42) then the MPDU; decrypted frames keep the 8-byte CCMP header (strip it).

## MT7922
Not started.  Model: fakewifi/Mt7922 (X2; X2 also wrote scratchpad/trackX2/WIFI_CLASS_API.md, the hw-ops/caps
notes the class contract follows).  Linux reference sources: scratchpad/trackX2/ref (mt76/mt7921).

## Design (planned; os/wifi.fs encodes the contract)
- Per-chip driver proc: owns PCI/MMIO/DMA/firmware; registers a netdev (802.3 both ways, link up only after
  the wlan says port authorized) AND a wifi device on wfRegRing (cmd + evt rings).  Diverts EAPOL (0x888E) to
  wlan; mgmt frames go to wlan as WfRxMgmt (802.11).  iwl: 802.3<->802.11 conversion in the driver
  (non-QoS data, A1 = BSSID, LLC/SNAP); mt7921 offloads it in hardware.
- wlan proc (one, multi-device): scan cache, BSS selection, auth/assoc SM, roaming on beacon loss / AP gone,
  PS policy, user API sessions (WuOpen on wfAppRing).
- supplicant proc (one): WsStart/WsSaeRx/WsEapolRx in, WsSaeTx/WsEapolTx/WsSetKey/WsDone out.
- Driver hw-ops: scan, scan abort, join (chan + contexts + AP sta + session protection), tx mgmt, assoc state,
  set key, port, leave, ps, tx eapol.  Events: done(cookie), rx mgmt, rx eapol, scan done, tx status, beacon
  loss, rfkill.

## Open problems
- My composed dev base (shared + pending M2/N2/V3/V4/L os diffs + N2 set5 files) did not typecheck:
  netdev.fs (set5) refers to ndGw/ndArp*/ndDefault defined elsewhere in N2's set 5 (net.fs ordering vs
  files.txt), and kernel.fs still calls mprocHook (removed by M2).  Rebuild the base from whatever has landed.
- The private 8.3 loader (wf_fw.fs) can't read LFN names: use V's fwsvc.

## Next steps (in order)
1. Rebase onto the landed tree (N2 set 2 + set 5, V fwsvc, L).  Add os/wifi.fs to os/files.txt after netsvc.
2. scripts/wifi_fw.sh: fetch the 4 files at the pinned sha into a cache (sha256-checked), stage them on the
   ESP under firmware/, and hand the same .ucode to the model.
3. os/iwl.fs: boot to ALIVE + PNVM + init commands (section above); check model.log is clean.
4. fakewifi/multi/iwl hook (os mode) + claim: scan lists the 4 SSIDs.
5. os/wlan.fs + wifitest: open connect -> netsvc DHCP -> ping 10.0.2.2.  Report the milestone to main.
6. os/mt7922.fs through the same steps.
7. os/wpa.fs: WPA2 (PBKDF2 PMK, PRF-384 PTK, HMAC-SHA1 MIC, keyunwrap GTK), WPA3-SAE (C intrinsics, H2E for
   fsc-6g), PMF/IGTK.  Then roam (ap off -> beacon loss), PS + wake on inbound, rfkill on both chips.
