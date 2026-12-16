#!/usr/bin/env bash
P=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRC
cd /home/dave/Dev/fsc
D="RC.33 (after RC.32, RB2.2, RB7.10): rbt.pin 53bffa94 -> 11503d06 (rbt fsc-os, linear, CHANGES #56, RB2). [<NoAlloc>] functions stay out of line, so a bare [<NoAlloc>] body is now checked: small ones were inlined into unchecked callers before. Adds str_char_unchecked (string code unit, no bounds check, no throw path) for a NoAlloc putS. test-native ALL 23 GROUPS PASSED; rbtc --kernel nothing undefined. Per main: chained after the queued rbt claim sets and runs every rbt claim with the new pin (div-trap, rt, stubs, raw, osimg, prelude), so a NoAlloc break shows on this set. REMOVES RC.32: pin 53bffa94. RESUBMIT 11:20 (was 1216-111325-3506896, pin claim only)."
A=(- --patch $P/p33/changes.diff --replace --after RC.32,RB2.2,RB7.10 --desc "$D" --test "bash scripts/test_rbtc_pin.sh" --test "bash scripts/test_rbt_div_trap.sh" --test "bash scripts/test_rt_rbt.sh" --test "bash scripts/test_stubs_rbt.sh" --test "bash scripts/test_raw_rbt.sh" --test "bash scripts/test_osimg_rbtc.sh" --test "bash scripts/test_rbt_prelude.sh")
tools/wave/w selftest RC.33 "${A[@]}" > $P/st-RC.33b.log 2>&1; rc=$?; echo "selftest rc=$rc"; grep -v NOTE $P/st-RC.33b.log | grep -E "PASS|FAIL|REFUSED|SKIP" | tail -12
[ $rc -eq 0 ] || exit 1
tools/wave/w submit RC.33 "${A[@]}" > $P/sub-RC.33b.log 2>&1; rc=$?; echo "submit rc=$rc"; tail -3 $P/sub-RC.33b.log; exit $rc
