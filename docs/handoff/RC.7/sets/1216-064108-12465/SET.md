# Wave set RC.7/1216-064108-12465

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 06:41:08
- base baseline: 2ac89072eefcc0b2
- --after: RC.6
- files: 2 changed

## Description

RC.7: bump tools/build/rbt.pin to rbt-compiler fsc-os 51b01f63 (rbtc --kernel: OUT.kernel.rbo stubs incl. rt_kernel_start reading the UEFI boot window, OUT.runtime.rbo with the Cheney collector + F# runtime; native-host pack for obj_addr/ctx_*/process_switch/call_*; intrinsic int-arg widening fix). Claim scripts/test_rbtc_pin.sh now uses --kernel and requires nothing undefined. REMOVES RC.6:the old pin line and the rt_*-only undefined check (superseded).

## Claims (tests)

    bash scripts/test_rbtc_pin.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
