# Wave set X2.2/1216-042804-364961

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:28:04
- base baseline: 3e13058f4fc96a47
- --after: X2
- files: 3 changed

## Description

X2.2 (after X2): MT7922 RAM firmware answers legacy commands it doesn't know with a generic event, as it does for any unknown legacy command, and logs them loudly (a 'model unknowns' note in the verdict). Before this the model answered nothing and printed a misleading 'ROM: unsupported' even while Running. Known source: mt7921_mcu_set_ipv6_ns_filter sends bare MCU_UNI_CMD_OFFLOAD (legacy cid 0x06) at suspend; the missing reply made it time out and reset the chip (WFSYS reset) on every WoWLAN suspend. Harness: 1 s console drain before the sysrq reboot, because the kernel's 'sysrq: Resetting' line could split the [probe] dmesg-end marker (seen as dmesg-captured FAIL).

## Claims (tests)

    TESTS="probe up connect" fakewifi/Mt7922/harness/run_mt7922.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
