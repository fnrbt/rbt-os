# Wave set BT.2/1216-080959-2794799

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:09:59
- base baseline: 3834595f9ad448ed
- --after: BT
- files: 7 changed

## Description

BT set 2: fakebt Linux oracle + AX211 fixes found by it. Model: Intel cnvi_bt was platform/variant swapped (now 0x00183700 = platform 0x37, GfP2 variant 0x18, per btintel.h INTEL_HW_PLATFORM/VARIANT); bootloader timestamp fields in the order btintel prints them; 0xfca6 Read Supported (debug) Features + 0xfca1 trace enable (btintel_register_devcoredump_support/set_quality_report); no printf-reflection interpolation of DU values (crashed the NativeAOT model at stop). Harness: fakebt/harness/run_bt.sh (host kernel + busybox initrd, btusb/btintel|btmtk + cmac, linux-firmware from the host, never committed; q35 qemu-xhci + fsc-usb-model), bt_guest.sh (setup power cycle scan lescan pair l2ping rfkill suspend + bluetoothctl via private dbus/bluetoothd), bt_verdict.py (strict dmesg, per-profile probe lines, guest OK lines, model PASS w/o HWLINT). Evidence: run_bt.sh PROFILE=ax211 TESTS='setup power cycle' -> VERDICT PASS, dmesg clean (sfi download, boot, DDC, fseq). Claim stays the unit tests (the oracle needs a VM + host firmware).

## Claims (tests)

    bash fakebt/harness/wave_test.sh

## Selftest of this exact set

PASS 2026-12-16 08:08:19 in selftest-BT.2-1216-080755

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
