# Wave set WF2/1216-063747-4035537

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:37:47
- base baseline: 130b821f4ce6beec
- --after: WF1 X2
- files: 4 changed

## Description

WF2 RESUBMIT 3: the driver now sends EXT RADIO_ON_OFF_CTRL (0x05, mode 2) after MAC_INIT_CTRL (the model keeps the radio off after the WFSYS reset until the host turns it on; selftest-WF2-1216-062409 scanned 53 channels untuned, 0 beacons). Multi hook firmware disk is a private MBR+FAT32 image (sfdisk/mkfs.fat/mcopy) instead of a read-only vvfat node. os/files.txt as a 1-line patch: mt7922.fs right after iwl.fs, before wifitest.fs (wifiBoot there calls mt7922Boot); hook prints the EFI sha256 line / 'EFI BUILD FAILED'. WF2 (track WF, after WF1): OS Wi-Fi stack, part 2: MediaTek MT7922 (mt7921e-style), the second, dissimilar chip behind the same Wi-Fi class. New os/mt7922.fs driver proc: fw/driver own handshake, WFSYS reset, WFDMA rings (TX0 data, TX16 FWDL, TX17 MCU, RX0/RX2/RX4), MCU framing (ROM/EXT/CE/UNI), ROM patch (semaphore, sections, finish) + RAM regions (trailer) download through V7's fwsvc (ESP:/firmware/mediatek/...), NIC_CAPAB MAC, MAC_INIT_CTRL, DEV_INFO, BSS_INFO (BASIC/RLM/BCNFT), CE hardware scan (2.4/5/6 GHz), STA_REC (BASIC + WTBL hdr_trans), ROC join with grant, TXD/TXP mgmt + 802.3 TX with tokens and TXRX_NOTIFY free, RXD parsing (translated 802.3 to netdev / EAPOL to wlan, mgmt to wlan), KEY_V2 (PTK on the AP wcid, GTK on the broadcast wcid), BSS PS TLV, rfkill by polling the RF pin (no event on this chip). os/files.txt: os/mt7922.fs after os/iwl.fs; wifiBoot () also starts mt7922Boot (). New multi hook fakewifi/multi/mt7922 (slot 09.0, own user-net 10.0.9.0/24, --hw-lint, firmware from host /lib/firmware/mediatek on a FAT32 disk image at ICH9 AHCI port 4, OS mode only; Linux judge stays fakewifi/Mt7922/harness/run_mt7922.sh). Claim: multi --mode os --machine q35 mt7922: firmware running, scan lists the 4 APs, open connect, DHCP lease, gateway ping, model log free of errors/lint (exit summary protoErr=0 lint=0 when printed). Verified on an earlier dev base against X2's model: scan 4 APs + open connect PASS, protoErr=0 lint=0 (one ROC-abort-token warning fixed since).

## Claims (tests)

    harness/multi/multi.sh --mode os --machine q35 mt7922

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
