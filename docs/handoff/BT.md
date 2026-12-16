# Track BT (Bluetooth: emulated Intel AX211 + MediaTek MT7922 BT dongles, then the OS driver). Handoff 2026-12-16

## Owned
- `fakebt/` (new dir, touches nothing else): Core (F# model), Native (NativeAOT glue for QEMU's fsc-usb-model, copied
  from fakeusb), Tests (unit tests), harness (Linux oracle), refs (descriptor dumps), DERIVED.md (every assumed value).
- Future OS side: a new leaf file for the USB-BT transport + host stack proc (not started; see the rules below).

## Sets
- Landed today: none.
- Pending (R exports these into docs/handoff/BT/sets/):
  - BT/1216-051043-961158: 28 files, the whole fakebt/ model plus unit tests. Claim `bash fakebt/harness/wave_test.sh`
    (Linux smp.c/selftest.c crypto vectors + a two-controller radio test; 28/28 ALL PASS). No --after.
  - BT.2/1216-080959-2794799, --after BT (via --next): the Linux oracle harness (run_bt.sh, bt_guest.sh, bt_verdict.py)
    plus AX211 fixes (cnvi_bt 0x00183700, bootloader timestamp order, 0xfca6/0xfca1, no printf-reflection on DUs).
    Claim: same unit-test script (selftest PASS). The Linux run is evidence only (needs a VM + host firmware).
- Unsubmitted: handoff/BT/overlay/ (see its NOTES.txt). Five files on top of BT.2: MT7922 0xfd98 fix, verdict allow-list
  for the MTK eSCO quirk warning, guest `ssp/le/bondable on`, new guest tests, RTC on the VM clock, per-step watchdog.
  Builds; harness parts not yet run end-to-end. Submit as `w submit BT <overlay> --next` after a passing `w selftest ... --next`.

## Linux verdict status (host kernel 7.0.0-48-generic guest, q35 + qemu-xhci + fsc-usb-model, TCG icount shift=1)
- ax211-3: VERDICT PASS. Strict dmesg clean; btusb+btintel: TLV read, bootloader, sfi download (720024 B payload),
  boot, DDC, fseq; mgmt power on and off/on. (setup power cycle.)
- ax211-4 (longer test list, pre-fix): setup/power/cycle/scan/rfkill PASS; lescan/pair/l2ping FAIL because the kernel
  leaves SSP and LE off until mgmt Set SSP/LE (bluetoothd does it; btmgmt-only tests did not) -> legacy PIN request and
  "Unable to start discovery 0x0b". Fixed in the overlay (guest runs ssp/le/bondable on). suspend hung (default RTC on host
  clock never woke the icount guest) -> fixed with -rtc clock=vm + watchdog; ctl never ran (was after suspend; now before).
- mt7922-1: probe/setup/power/cycle PASS, model PASS; dmesg FAIL on "Failed to apply iso setting (-56)" (model bug, 0xfd98,
  fixed in overlay) and the eSCO quirk warning (real-hardware behaviour, allow-listed in overlay).
- Not yet seen passing: lescan, pair (SSP), l2ping, ctl (bluetoothctl scan/pair), suspend, on both chips.

## Open bugs / unknowns
- None known in the model beyond the above. Unverified against real hardware: everything in fakebt/DERIVED.md
  (e.g. MT7922 BOS, MTK register values, Intel build numbers, timings, the 0xfd98 reply, debug-features page bits).
- l2ping failure in ax211-4 is believed to follow from the failed pairing/connection; recheck after the SSP fix.
- The decoder `handoff/BT/tools/hcipcap.py` turns the run's usb.pcap (usbmon, linktype 220) into an HCI trace;
  it was how the SSP/LE cause was found. The model's own log (model.log) does not include controller traces.

## Next steps, in order
1. Rebuild nothing in the model unless needed; run `run_bt.sh` for both profiles with the overlay harness:
   `FSC_ROOT=<repo> NAME=ax211-5 PROFILE=ax211 TESTS="setup power cycle scan lescan pair l2ping rfkill ctl suspend" TIMEOUT=2400 bash fakebt/harness/run_bt.sh`
   (and PROFILE=mt7922). The model .so is built by `dotnet publish fakebt/Native/FakeBt.Native.fsproj -c Release -r linux-x64 -o fakebt/Native/out` via `b slot` (local only; NativeAOT).
2. Fix what the runs show (use hcipcap.py on usb.pcap). Submit overlay + fixes as BT.3 (--next).
3. Move `start=` after `b vm hold` in run_bt.sh (RESULT elapsed currently includes queue wait).
4. OS side, after both chips pass Linux: write the BT driver as a NEW leaf file against RC's v1 layer only
   (units, hw/dev, dma, time, rt); no raw ptr*/cpuRdtsc. Transport = W's usbCls protocol (notes/usbcls_api.txt):
   usbClassRegisterIf 0xE0 0x01 0x01 ring; CTRL(10) for HCI commands (bmRequestType 0x20) and MTK vendor EP0 (0xC0/0x40);
   INTR_IN(13) events and BULK_IN(12) ACL with >= 4 requests in flight, each its own buf (L's LU lesson); BULK_OUT(16) for ACL
   and the Intel .sfi download (8 x 64 KiB in flight OK). Chain the OS set --after W.4 (W's set; it was called "W.5"
   earlier; not yet submitted at wind-down: ask W for its id). Firmware via V's fwsvc (fwClientOpen, fwLoad reply
   "intel/ibt-0040-0041.sfi" timeoutUs -> buf or -2/-19/-27/-110; files from ESP:/firmware/<path>, max 2 MiB).
   Crypto from track C (cryptoLeF4/F5/F6/G2/Ah, crypto_p256_*, AES-CMAC for h6/h7; all big-endian).
5. Host stack proc (HCI, L2CAP, SMP LE SC, GAP) and claims: scan, pair, l2ping on both chips.
6. Later: a cross-VM radio bridge; SCO (needs W's ISO_OUT).

## Rulings to keep
- Fidelity: the model does what the real hardware does, as judged by Linux (strict dmesg, BlueZ tools). Never shape it for our OS.
- Processes interact only by ring messages + refcounted buf handles; no cross-proc closures; ISRs only set a WaitFlag.
- GC heaps for data structures only; bulk data in out-of-heap bufs; no proc-heap pointers in module mutables.
- rbt switch: new OS files are int32-clean, against RC's layer only (v1: units, hw/dev, dma, time, rt); hw lint + host build enforce it.
  Don't edit xhci.fs (L/W own it). Don't edit docs/handoff/ in the repo.
- Model determinism: no wall time, PRNG seeded from BD_ADDR. No F# printf/sprintf, and no interpolating DU/record values
  in $"..." (printf reflection crashes NativeAOT); format DUs via an explicit match.
- Build/VM etiquette: b slot / dn for builds, b vm for VMs, <=3 queued slots, no mdai/--remote-ok since 09:00 on 12-16
  without asking the user. Firmware never in git. No real MACs/SSIDs/hostnames in anything committed.
- Every guest step has a host-side deadline; watchdogs start only after the VM slot is held.

## External inputs
- Linux v7.0 sources: `https://git.kernel.org/pub/scm/linux/kernel/git/torvalds/linux.git/plain/<path>?h=v7.0`
  (drivers/bluetooth/{btintel,btmtk,btusb}.[ch], net/bluetooth/*, include/net/bluetooth/*). Guest kernel 7.0.0-48-generic.
- BlueZ 5.85 from the host (bluetoothd, bluetoothctl, btmgmt, l2ping, hciconfig, dbus-daemon).
- Firmware from host /lib/firmware (linux-firmware; never in git), sha256 of the decompressed files:
  - intel/ibt-0040-0041.sfi 8dcfb3a7c1592c11c3e80505d21ee78dbde3de0c830d8e3e856371c37717b62c
  - intel/ibt-0040-0041.ddc fe272982577efdc289cfe3e8bedafca607c0b7d6c9df1aab1880e22ef930d077
  - mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin b5dbcf0d27439db36a797203cabeb46220a8557ac488ecf69a0cfcb473b2dfa1
- Still wanted from real hardware: btmon of init for both chips (local version/features/commands, 0xfd98, 0xfca6),
  MT7922 lsusb -v (BOS), real MT7922 dmesg.

## Files in handoff/BT/
- overlay/ (unsubmitted delta + NOTES.txt + delta-vs-BT.2.patch)
- notes/usbcls_api.txt (W's usbCls contract for the OS driver), notes/rules.txt
- tools/hcipcap.py (usbmon pcap -> HCI trace)
