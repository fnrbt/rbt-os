#!/usr/bin/env bash
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackM
cd /home/dave/Dev/fsc
log() { echo "[$(date +%T)] $*" >> $S/run/chain.log; }
until grep -q "M3 submit rc=0\|M3 selftest rc=[1-9]\|M2 selftest FAILED" $S/run/chain.log 2>/dev/null; do sleep 30; done
grep -q "M3 submit rc=0" $S/run/chain.log || { log "M6a: M3 not submitted, stop"; exit 1; }
D6="$(cat $S/run/m6desc.txt)"
T6=(--test 'MCC_KVM=1 bash scripts/msgcap_check.sh' --test 'bash scripts/mbench_check.sh')
tools/wave/w selftest M6 $S/wave7 --after M3 --desc "$D6" "${T6[@]}" > $S/run/selftestM6.out 2>&1; r=$?; log "M6a selftest rc=$r"
[ $r = 0 ] && { tools/wave/w submit M6 $S/wave7 --after M3 --desc "$D6" "${T6[@]}" > $S/run/submitM6.out 2>&1; log "M6a submit rc=$?: $(grep -o 'submitted [^ ]*' $S/run/submitM6.out)"; }
