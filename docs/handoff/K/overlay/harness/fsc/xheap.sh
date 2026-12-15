#!/bin/bash
# FSC_XHEAP=1 global-store check. Usage: xheap.sh [fsc]   (from repo root)
FSC=${1:-bin/Debug/net10.0/fsc}
D=$(dirname "$0")/xheap; fail=0
want() { # label expected-substring output
    if echo "$3" | grep -aq "$2"; then echo "ok $1"; else echo "FAIL $1: want '$2'"; echo "$3" | grep -a "^hits\|^before\|^after\|rror" | head -3; fail=1; fi; }
out=$(FSC_XHEAP=1 timeout 300 $FSC "$D/test_xheap_check.fsx" 2>&1)
want "check (FSC_XHEAP=1)" "^hits 2 2 .*gArr" "$out"
out=$(timeout 300 $FSC "$D/test_xheap_check.fsx" 2>&1)
want "check (off)" "^hits 0 0 -" "$out"
out=$(FSC_XHEAP=1 timeout 300 $FSC "$D/test_xheap_trap.fsx" 2>&1); rc=$?
if [ $rc -ne 0 ] && echo "$out" | grep -aq "^before" && ! echo "$out" | grep -aq "^after"; then echo "ok trap (rc=$rc)"; else echo "FAIL trap (rc=$rc)"; fail=1; fi
out=$(timeout 300 $FSC "$D/test_xheap_trap.fsx" 2>&1)
want "trap (off)" "^after" "$out"
exit $fail
