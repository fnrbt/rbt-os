#!/bin/bash
# A type name defined in two modules must fail to compile with "error DUPTYPE"
# naming both sites. Usage: duptype.sh [fsc]   (from repo root)
FSC=${1:-bin/Debug/net10.0/fsc}
D=$(dirname "$0")
out=$(timeout 300 $FSC "$D/neg_duptype.fsx" 2>&1); rc=$?
if [ $rc -ne 0 ] && echo "$out" | grep -a "error DUPTYPE" | grep -aq "'Cfg'"; then
    echo "ok neg_duptype.fsx"; exit 0
fi
echo "FAIL neg_duptype.fsx (rc=$rc)"; echo "$out" | grep -a "DUPTYPE\|xception" | head -3; exit 1
