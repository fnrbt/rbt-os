# Wave set X2/1216-101053-1217150

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:10:53
- base baseline: b36d3179292dca37
- --after: X
- files: 8 changed

## Description

X2 (c)-(e), after X/1215-020734 (replaces X2/1215-020009): MT7922 association, data, security, PM and rfkill on the shared Air. Firmware: CE SET commands are not acked (ext_cid_ack=0), which fixes stale acks aliasing the 4-bit seq. FwState is printed without reflection (NativeAOT-safe status). Radio: operating channel follows BSS RLM; BSS media state conn_state 0 = connected; RFCR DROP_OTHER_BEACON; beacon CRC reset on rejoin. Pm.fs: firmware beacon loss (EV_BSS_BEACON_LOSS), PS doze/wake with PM null frames, unicast TIM wake vs DTIM group listen without leaving PS (802.11-2020 11.2.3.6), RSSI monitor, SET_BSS_CONNECTED/ABORT, UNI OFFLOAD ARP/NS + firmware ARP responder while dozing (PM=1 kept). Device: 'wired arp|ping' controls inject traffic from a wired host behind the APs (slirp never starts inbound traffic), with pings delayed in model time; counts the replies. Harness: ccm/cmac in the initrd (mac80211 key alloc -ENOENT otherwise), HMP ctl bridge, roam/ps/rfkill/wpa tests; ps requires dozes>0, tim_wakes>0, fw_arp>0 and inbound echo replies; the verdict excuses only the auth timeout to the AP that the roam test powers off. Claims: probe up connect(dhcp/ping) wpa2 wpa3 roam ps rfkill reload; w selftest --after X PASS (strict dmesg, model-protocol/commands/errors clean).

## Claims (tests)

    TESTS="probe up connect wpa2 wpa3 roam ps rfkill reload" fakewifi/Mt7922/harness/run_mt7922.sh

## Selftest of this exact set

PASS 2026-12-16 10:10:44 in selftest-X2-1216-084550

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
