#!/bin/bash
# runset.sh LABEL PATCH AFTER DESC LOG test...
cd /home/dave/Dev/fsc
L=$1; P=$2; AF=$3; D=$4; LOG=$5; shift 5
A=($L - --patch $P --after $AF --desc "$D")
for t in "$@"; do A+=(--test "$t"); done
tools/wave/w selftest "${A[@]}" > $LOG 2>&1
rc=$?; echo "selftest exit=$rc" >> $LOG
if [ $rc -eq 0 ] && grep -q "selftest PASS recorded" $LOG; then
  tools/wave/w submit "${A[@]}" >> $LOG 2>&1; rc=$?; echo "submit exit=$rc" >> $LOG; exit $rc
fi
exit 1
