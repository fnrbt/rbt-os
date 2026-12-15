#!/bin/bash
# repro.sh <qemu prefix> <label> [extra multi args...]: G2's waitboost hang repro
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackQ/bis
P=$1; L=$2; shift 2
cd /home/dave/Dev/fsc
out=$(QEMU_BIN=$P/bin/qemu-system-x86_64 GPU_MODEL_SO=$S/model.so MEMORY=2048 TMPDIR=$S timeout 1200 harness/multi/multi.sh --mode linux "${@:-igt:i915_pm_rps@waitboost,platform=adl-s,timeout=150}" 2>&1 | grep "^MULTI:")
run=$(echo "$out" | grep -o "/home/dave/Dev/fsc/fakegpu/runs/multi-[0-9-]*")
echo "$L: $out"
[ -n "$run" ] && grep -a "Fence expiration\|SUBTEST\|Subtest\|subtest .*:" $run/linux/serial.log | head -5 | sed "s/^/  $L: /"
