#!/bin/bash
# [<Shared>] (docs/globals-design.md stage 1). Usage: shared.sh [fsc]  (from repo root)
FSC=${1:-bin/Debug/net10.0/fsc}
D=$(dirname "$0"); fail=0
out=$(timeout 300 $FSC "$D/neg_shared.fsx" 2>&1); rc=$?
if [ $rc -ne 0 ] && echo "$out" | grep -a "error SHARED" | grep -aq "sharedArr"; then echo "ok neg_shared.fsx"
else echo "FAIL neg_shared.fsx (rc=$rc)"; echo "$out" | grep -a "SHARED\|xception" | head -3; fail=1; fi
exit $fail
