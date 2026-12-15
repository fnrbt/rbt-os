#!/bin/bash
# NoAlloc negative cases: each must fail to compile with "error NOALLOC" and
# the kind named on its "// expect:" line. Usage: run.sh [fsc]   (from repo root)
FSC=${1:-bin/Debug/net10.0/fsc}
D=$(dirname "$0"); fail=0
for f in "$D"/neg_*.fsx; do
    want=$(sed -n '1s#^// expect: ##p' "$f")
    out=$(timeout 300 $FSC "$f" 2>&1); rc=$?
    if [ $rc -ne 0 ] && echo "$out" | grep -a "error NOALLOC" | grep -aqF "$want"; then
        echo "ok $(basename $f)"
    else
        echo "FAIL $(basename $f) (rc=$rc, want '$want')"; echo "$out" | grep -a "NOALLOC\|xception" | head -3; fail=1
    fi
done
exit $fail
