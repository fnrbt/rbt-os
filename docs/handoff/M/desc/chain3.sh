#!/usr/bin/env bash
# M2 (culprit in 084121: literal OVMF path) -> fixed scripts; selftest+submit M2, M3, M4.
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackM
cd /home/dave/Dev/fsc
log() { echo "[$(date +%T)] $*" >> $S/run/chain.log; }
FIX=" Scripts boot with scripts/hostfiles.sh's \$OVMF_CODE (no literal /usr/share/OVMF path; wave 1216-084121 culprit fix)."
D2="$(sed 's/Rebased onto L only (--after L; LX is on hold): usermode.fs 3-way merged;/Independent of L and LX (--after M, landed); usermode.fs diff byte-identical to the pre-L M2;/' $S/run/m2desc.txt)$FIX"
T2=(--test 'bash scripts/mbench_check.sh' --test 'bash scripts/smp_yield_stress.sh')
tools/wave/w selftest M2 $S/wave2s --after M --desc "$D2" "${T2[@]}" > $S/run/selftestM2s.out 2>&1; r=$?; log "M2 selftest rc=$r"
[ $r = 0 ] || exit 1
tools/wave/w submit M2 $S/wave2s --replace --after M --desc "$D2" "${T2[@]}" > $S/run/submitM2.out 2>&1; log "M2 submit rc=$?: $(grep -o 'submitted [^ ]*' $S/run/submitM2.out)"
D3="$(cat $S/run/m3desc.txt) (Rebased off L: delta identical to M3/1216-023816.)$FIX"
tools/wave/w selftest M3 $S/wave4s --after M2 --desc "$D3" --test 'bash scripts/mbench_check.sh' > $S/run/selftestM3s.out 2>&1; r=$?; log "M3 selftest rc=$r"
[ $r = 0 ] || exit 1
tools/wave/w submit M3 $S/wave4s --replace --after M2 --desc "$D3" --test 'bash scripts/mbench_check.sh' > $S/run/submitM3.out 2>&1; log "M3 submit rc=$?: $(grep -o 'submitted [^ ]*' $S/run/submitM3.out)"
D4="$(cat $S/run/m4desc.txt) (Rebased off L: delta identical to M4/1216-031712.)$FIX"
T4=(--test 'bash scripts/blkfs_check.sh' --test 'BFC_SMP=4 bash scripts/blkfs_check.sh' --test 'bash scripts/storage/test_storage.sh q35-jfs')
tools/wave/w selftest M4 $S/wave5s --after M3,U4 --desc "$D4" "${T4[@]}" > $S/run/selftestM4s.out 2>&1; r=$?; log "M4 selftest rc=$r"
[ $r = 0 ] && { tools/wave/w submit M4 $S/wave5s --replace --after M3,U4 --desc "$D4" "${T4[@]}" > $S/run/submitM4.out 2>&1; log "M4 submit rc=$?: $(grep -o 'submitted [^ ]*' $S/run/submitM4.out)"; }
log "chain3 done"
