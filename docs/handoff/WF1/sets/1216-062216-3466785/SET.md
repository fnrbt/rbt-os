# Wave set WF1/1216-062216-3466785

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:22:16
- base baseline: 582ef65193a00086
- --after: N2 V7 X
- files: 7 changed

## Description

WF1 RESUBMIT 2: multi hook firmware disk is a private MBR+FAT32 image (sfdisk/mkfs.fat/mcopy) instead of a read-only vvfat node (QEMU refused it on ide-hd: 'Block node is read-only'; selftest-WF1-1216-060304). Kernel hook after V7's fwsvcInit (before bootAPs); hook prints the EFI sha256 line / 'EFI BUILD FAILED'. WF1 (track WF): OS Wi-Fi stack, part 1: Intel AX211. New os/wifi.fs (Wi-Fi class contract: typed [<Struct>] ring messages in WF's kind range 0x0E00-0x0EFF, chip driver <-> 802.11 layer <-> supplicant <-> client rings, helpers; wfFwGet = firmware through V7's fwsvc), os/wlan.fs (802.11 layer proc, mac80211-lite: device/BSS tables, scan, auth/assoc state machine, roam on beacon loss, client protocol), os/iwl.fs (AX211 / iwlmvm-style driver proc: ucode TLV + IML, ctxt-info v2, ALIVE, PNVM by SKU, NVM, init commands sized by the firmware's cmd-version table, scan v17, PHY/LINK/STA/MAC config, session protection, SCD queues, TX/RX, SEC_KEY; registers with wlan + N2's netdev as ndKindWifi), os/wifitest.fs (test client driven by fw_cfg opt/fsc/wifitest: scan, connect, dhcp, ping via the N2 netsvc app API, status, ...; idle without the fw_cfg file) and wifiBoot (). kernel.fs: one WF hook line wifiBoot () after fwsvcInit (before bootAPs). os/files.txt: the 4 files after os/ap.fs. All procs talk only over rings + buf handles; Wraps only stash the handle (work after sync). New multi hook fakewifi/multi/iwl (slot 08.0, own user-net 10.0.8.0/24, firmware from host /lib/firmware on a FAT32 disk image at ICH9 AHCI port 3, OS mode only; Linux judge stays fakewifi/harness/run_iwl.sh). Claim: multi --mode os --machine q35 iwl: fw ALIVE, scan lists the 4 Air APs, open connect, DHCP lease, ping the gateway, model log free of errors. Verified on an earlier dev base (scan + open connect PASS, model errors 0 after the PHY_CONFIGURATION size fix); DHCP/ping first run in this gate/selftest. MT7922 follows as WF2, WPA2/WPA3 (supplicant) as WF3.

## Claims (tests)

    harness/multi/multi.sh --mode os --machine q35 iwl

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
