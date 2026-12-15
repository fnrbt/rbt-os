# Track BT (Bluetooth: emulated AX211 + MT7922 BT dongles, then the OS driver). Handoff 2026-12-15

## Owned
- New dir `fakebt/` (model Core, Native, harness). Nothing has landed. No wave sets are pending or landed.
- Unsubmitted code: `handoff/BT/overlay/fakebt/` (see NOTES.txt there). It is unbuilt and incomplete.

## Done so far (design + code skeleton)
- `Core/Crypto.fs`: AES-CMAC, LE SC f4/f5/f6/g2, legacy c1/s1/ah, BR/EDR SSP P-256 f1/g/f2/f3/h4/h5,
  and deterministic P-256 keys. .NET ECDH import from the private scalar alone was verified to work.
  The test vectors from Core 5.3 Vol 3 Part H App. D still need to be checked in a unit test.
- `Core/Hci.fs`: opcodes, events, status codes, packet builders.
- `Core/Identity.fs`: the supported-commands bitmap table (opcode -> octet/bit, Vol 4 Part E 6.27). The bits
  Linux checks were cross-checked against hci_sync.c/hci_core.h. Also the list of opcodes the model implements.
- `Core/Air.fs`: BT medium (inquiry, paging, LE advertisers pulled by scanners, LE connect, links that carry
  abstracted LMP/LL PDUs plus L2CAP fragments, per-direction FIFO with latency on the device clock).
- `Core/Controller.fs` (about 70%): HCI dispatcher, BR/EDR inquiry/page/accept/reject/disconnect/name/features/
  version/role/sniff, SSP state machine (numeric comparison / just works, real f1/g/f2/f3), SC auth via h4/h5,
  encryption, ACL plus Number of Completed Packets, event masks (page 1/2/LE).
- Still missing in Controller.fs: the whole LE part. That is LeDispatch (adv legacy/ext, scan legacy/ext with
  a 50 ms tick and dup filter, create conn/ext create conn/cancel, accept/resolv lists, data len, PHY,
  conn update, LE start enc/LTK reply), OnLlPdu, OnIncomingLeConn, StopScan, ResumeAdvAfterConn, plus
  `Conn.PendingName : (byte[]->unit) option` and `Conn.LocalRand : byte[]`.

## Next steps, in order
1. Finish Controller.fs (the LE part above). Add `FakeBt.Core.fsproj` (net10.0, IsAotCompatible, InvariantGlobalization).
2. `Intel.fs` (IVendorExt, AX211 8087:0033, FS speed). Bootloader mode answers 0xfc05 (param 0xff) with TLVs:
   - cnvi_top 0x00080400 (same as track X's CNVI_AUX_MISC_CHIP, ADL-P) and cnvr_top 0x410. These give fw name ibt-0040-0041.
   - cnvi_bt 0x00370018 or 0x19 (platform 0x37; the variant is a guess: GfP2/Slr), img_type 1, limited_cce 0, sbe_type 0 (RSA).
   - Real dmesg values: "Device revision is 0", secure boot/OTP/API lock enabled, debug lock disabled,
     "Minimum firmware build 1 week 10 2014", "Bootloader timestamp 2019.40 buildtype 1 build 38".
   - Secure send 0xfc09 arrives on bulk OUT. CC and vendor events go on bulk IN.
   - Expected payload = CSS size*4 - header_len*4 (offset 0x18 / 0x04). For ibt-0040-0041 that is 720024 bytes,
     sent after 128+256+256 bytes of RSA header.
   - When the payload is complete, send vendor event FF 05 06 00 09 fc 00 (secure send result).
   - 0xfc01 Intel reset: no CC (btusb injects one). After the boot delay, send the bootup event FF 07 02 00 01 ... (struct intel_bootup, 6 bytes).
   - Op mode then reports img_type 3, timestamp = (ww 5, yy 26) and build_num with low byte 202. These must match the sfi
     boot params (boot addr 0x100800, ver 202-5.26), or the next setup says "Firmware already loaded".
   - Also needed: 0xfc8b DDC write, 0xfc52 event mask, 0xfcb3 fseq (>= 66 bytes, status 0), 0xfc1e MSFT read
     features, 0xfc3f, 0xfc0d.
3. `Mtk.fs` (MT7922). Use btusb id 0489:e0d8 or 0e8d:0608. The real lsusb -v dump is still needed (linux-hardware.org
   rate-limits with 429: wait and retry, extract the device block and strip serials). It has interface 2 (MTK_ISO_IFNUM).
   - Vendor ctrl reads: 0x63/0xC0 (0x80000008 -> not 0x7663, 0x70010200 -> 0x7922, 0x80021004 -> fw_ver low byte 0, 0x70010020 flavor).
   - uhw read 0x01/0xDE and uhw write 0x02/0x5E (0x70002610 subsys rst, 0x74011890, 0x70002510 bit8 = reset done).
   - WMT: 0xfc6f over control gets no CC. The event 0xE4 (hdr dir/op/dlen/flag) is returned to vendor IN polls 0xC0/bRequest 1/wValue 48/len 64,
     and is 0 bytes when none is pending.
   - PATCH_DWNLD: flag 0 = section header (answer whdr.flag 0 = undone, 2 = done on a warm reboot), then 1/2/3 data blocks of up to 250 bytes.
   - FW: 3 sections, the third has dlsize 0. Check each section's dlsize and CRC (dlmodecrctype 0x101).
   - FUNC_CTRL op 6, 0xfc7a is unused on the 79xx path. MSFT 0xFD30, AOSP 0xfd53 (v1.00, BQR supported).
4. UsbDevice.fs: chapter 9, plus EP0 class req 0x20/0 = HCI cmd, 0x81 int = events (<= len per transfer, remainder
   next), 0x02 bulk out = ACL stream parser, 0x82 bulk in = ACL, iso alts accepted with 0-length data.
   Copy fakeusb/Native (Host.fs/Exports.fs) for the fsc-usb-model ABI (fakegpu/qemu/abi/fsc_usb_model.h).
5. Peer.fs: a scripted remote device = Controller + mini host over in-process HCI. Events are delivered async via clock.Schedule.
   It needs: page/inquiry scan, EIR + name, auto IO-cap/confirm, L2CAP signalling (info, echo for l2ping, conn/config),
   a minimal SDP server, LE adv, an ATT/GAP server and an SMP LE SC responder (this validates f4/f5/f6/g2 against Linux).
   Env spec like fakewifi's Air/Env.fs.
6. Harness `fakebt/harness/run_bt.sh`, modelled on fakeusb/harness/run_uvc.sh.
   - initrd: modules btusb (deps: bluetooth btintel btmtk btbcm btrtl, ecdh_generic, rfkill), firmware,
     plus host bluez 5.85 (bluetoothd, bluetoothctl, btmgmt, l2ping, dbus-daemon) with their libs.
   - Verdict: strict dmesg, power on, scan sees the peer, pair, l2ping, LE scan, rfkill, suspend (Q's RTC wake).
7. Then the OS side: USB-BT transport on os/xhci.fs, fw loaders via V's fwsvc (fwClientOpen/fwLoad, ESP:/firmware/),
   host stack proc, claims.
8. Later: a cross-VM medium bridge (two controllers in two VMs).

## External inputs
- Linux v7.0 sources (guest kernel 7.0.0-48-generic). Fetch with
  `curl https://git.kernel.org/pub/scm/linux/kernel/git/torvalds/linux.git/plain/<path>?h=v7.0`.
  Used: drivers/bluetooth/{btintel,btmtk,btusb}.[ch], net/bluetooth/{hci_sync,hci_event,hci_core,hci_conn,l2cap_core,smp,mgmt,msft,aosp}.c, include/net/bluetooth/*.h
- Firmware (host linux-firmware, never in git), sha256 of the decompressed files:
  - intel/ibt-0040-0041.sfi 8dcfb3a7c1592c11c3e80505d21ee78dbde3de0c830d8e3e856371c37717b62c (.zst e60cedcf...a673)
  - intel/ibt-0040-0041.ddc fe272982577efdc289cfe3e8bedafca607c0b7d6c9df1aab1880e22ef930d077
  - mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin b5dbcf0d27439db36a797203cabeb46220a8557ac488ecf69a0cfcb473b2dfa1 (.zst 8e937f8e...72c7)
    Header: build 20260224103448, hw/sw ver 0x008a008a.
- Still needed: real `hciconfig -a` / btmon Read Local Version/Features/Commands for both chips (features in Identity are
  currently educated guesses, e.g. page0 bf fe 0f fe db ff 7b 87). Also the MT7922 lsusb -v and a real MT7922 dmesg.
- Coordination: V's firmware API was agreed (os/fwsvc.fs, msgs 0x0F01/0x0F80). X/X2 (combo rfkill/coex) not contacted yet.

## Open bugs
None. Nothing has run yet.
