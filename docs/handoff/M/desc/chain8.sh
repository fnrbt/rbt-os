#!/usr/bin/env bash
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackM
cd /home/dave/Dev/fsc
log() { echo "[$(date +%T)] $*" >> $S/run/chain.log; }
until grep -q "M6a submit rc=0\|M6a selftest rc=[1-9]\|M6a: M3 not submitted" $S/run/chain.log 2>/dev/null; do sleep 30; done
grep -q "M6a submit rc=0" $S/run/chain.log || { log "M8: M6a not submitted, stop"; exit 1; }
D="$(cat $S/run/mvdesc.txt)"
T=(--test 'MCC_KVM=1 bash scripts/msgcap_check.sh' --test 'bash scripts/mbench_check.sh')
tools/wave/w selftest M8 $S/wave8 --after M6 --desc "$D" "${T[@]}" > $S/run/selftestM8.out 2>&1; r=$?; log "M8 selftest rc=$r"
[ $r = 0 ] && { tools/wave/w submit M8 $S/wave8 --after M6 --desc "$D" "${T[@]}" > $S/run/submitM8.out 2>&1; log "M8 submit rc=$?: $(grep -o 'submitted [^ ]*' $S/run/submitM8.out)"; }
