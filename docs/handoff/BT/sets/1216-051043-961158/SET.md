# Wave set BT/1216-051043-961158

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:10:43
- base baseline: a22a2aaefe98c27d
- --after: (none)
- files: 28 changed

## Description

BT set 1: fakebt, an emulated Bluetooth controller model (new dir fakebt/, touches nothing else). Core: HCI controller (BR/EDR inquiry/page/connect, SSP Just Works/numeric comparison with P-256 + f/g/h functions, encryption, role/sniff; LE legacy+extended advertising, scanning, connect, LL feature/version/encryption/conn-update/PHY/data-length procedures, accept/resolving lists, event masks honoured), an Air medium (links with latency, RSSI), vendor personalities as btintel/btmtk (Linux v7.0) drive them: Intel AX211 8087:0033 (bootloader/operational TLV version, Secure Send on bulk, Secure Send Result + bootup events, DDC, fseq, MSFT) and MediaTek MT7922 13d3:3584 (id/uhw registers, WMT over EP0 with control-IN event poll, patch download section check, FUNC_CTRL, MSFT/AOSP), USB HCI transport device (chapter 9 from verbatim descriptors), a simulated peer (SSP, L2CAP echo/SDP, GATT, SMP LE SC responder), NativeAOT glue for QEMU's fsc-usb-model (Native/, copied from fakeusb). Deterministic: no wall time, PRNG seeded from BD_ADDR. Assumed values listed in fakebt/DERIVED.md. Claim: unit tests (crypto vs Linux net/bluetooth/smp.c + selftest.c vectors extracted by harness/kvectors2fs.py; two controllers: inquiry, BR/EDR connect, LE scan/connect, data length). The Linux oracle (run_bt.sh) follows in a later set once it passes.

## Claims (tests)

    bash fakebt/harness/wave_test.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
