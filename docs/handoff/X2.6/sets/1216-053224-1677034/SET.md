# Wave set X2.6/1216-053224-1677034

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:32:24
- base baseline: f4218739c7ed43f6
- --after: X2.5
- files: 12 changed

## Description

X2.6 (after X2.5): MT7922 WoWLAN across s2idle, plus firmware offloads that work under WPA2.
Firmware: UNI SUSPEND (WOW_CTRL triggers magic/any/disconnect/GTK-fail/beacon-lost; wakeup via PCIe; WOW_PATTERN) and UNI HIF_CTRL suspend/resume, with unsolicited events held while the HIF sleeps. EXT RADIO_ON_OFF_CTRL is LED-only; EXT MAC_INIT_CTRL switches the MAC. While suspended, the firmware matches triggers on the decrypted 802.3 view and asserts PME# (PMCSR bit 15 when PME_En is set); other frames are held back (rx_held).
OFFLOAD: ARP/NS lists for runtime and suspend, and the GTK rekey tlv.
Offload responders see frames after the hardware decryptor. The GTK is found through the transmitting BSS's bmc_wcid (where mt7921 installs it), so group-addressed frames are now hardware-decrypted. The firmware's ARP reply is CCMP-sealed with the pairwise key.
Harness: a wired host on the Air uplink (ARP / ping / magic packet, plus 'wired wow-arm', which fires after the next HIF suspend). The ctl bridge relays the model's PME# as an i8042 key event (QEMU pc has no PME->GPE route).
Test 'wowlan': link kept across suspend, firmware ARP answer while asleep, frames held, magic-packet wake through PME# (wakeup_irq 1), same BSSID without reassociation, ping.
REMOVES X2: Device.fs 'radio.RxIntercept <- (fun f -> pm.RxIntercept f)'. The intercept now takes wcid and addrType and runs on the decrypted view (data.Plain), sealing replies with data.Protect.

## Claims (tests)

    TESTS="probe up wpa2 wowlan" fakewifi/Mt7922/harness/run_mt7922.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
