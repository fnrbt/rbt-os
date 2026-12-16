#!/usr/bin/env bash
# s9wait.sh: after set 7 is submitted (s7wait.out) and J3j is queued: overlay s9 = s7 gpu_intel + e_dropbar0 + intel_disp comment;
# selftest J2f s9 --next --after J3j (s7_claims.txt) -> submit on 4/4 PASS.
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ2; cd /home/dave/Dev/fsc
until grep -q submitted $S/sFwait.out 2>/dev/null && tools/wave/w status 2>&1 | grep -aq '^  J3j '; do sleep 120; done
echo "deps ready $(date +%H:%M)"
rm -rf $S/s9; mkdir -p $S/s9/os; cp $S/sF/os/gpu_intel.fs $S/sF/os/intel_disp.fs $S/s9/os/
python3 -I $S/s2tools/apply.py $S/s9/os/gpu_intel.fs $S/s2tools/e_dropbar0.py || exit 1
sed -i 's|Uses intelRd/intelWr/intelBar0 from gpu_intel.fs.|Uses intelRd/intelWr (intelMmio) from gpu_intel.fs.|' $S/s9/os/intel_disp.fs
D="J2 int32 port, set 9 (after the folded J2f.5, --after J3j): drop the raw intelBar0 mirror. J3j moved the last outside readers (gt_*) to intelMmio. The raw intelSetBar0 (no callers since set 7) goes too; the Bound bar0= log prints intelMmio in the same 16-digit format. intel_disp.fs: header comment only. Behaviour-neutral."
args=(); while IFS= read -r l; do [ -n "$l" ] && args+=(--test "$l"); done < $S/s7_claims.txt
tools/wave/w selftest J2f $S/s9 --next --after J3j --desc "$D" "${args[@]}" > $S/s9_selftest.log 2>&1; echo "rc=$?" >> $S/s9_selftest.log
np=$(grep -ac '^PASS' $S/s9_selftest.log)
if ! grep -q '^rc=0' $S/s9_selftest.log || [ "$np" -ne 4 ]; then echo "s9 selftest NOT green (pass=$np)"; exit 1; fi
tools/wave/w submit J2f $S/s9 --next --after J3j --desc "$D" "${args[@]}" 2>&1 | grep -a "submitted\|REFUSED\|queued" | cut -c1-200
