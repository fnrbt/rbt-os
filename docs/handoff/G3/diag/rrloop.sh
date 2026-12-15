#!/bin/bash
cd /home/dave/Dev/fsc
for k in $(seq 1 $2); do
  d=/home/dave/Dev/fsc/fakegpu/runs/G3-rr$1-$k; rm -rf $d $d.out
  env FSC_RR=record MEMORY=2048 GPU_MODEL_SO=/home/dave/Dev/fsc/.cache/b/builds/so/1607d5dbf8dd62a57614/libfakegpu_model.so TMPDIR=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/tmp WORKDIR=$d timeout 1500 bash harness/multi/multi.sh --mode linux "igt:i915_pm_rps@waitboost,platform=adl-s,timeout=150" > $d.out 2>&1
  r="$1 $d $(grep -a 'igt:' $d/summary.txt | awk '{print $3, $4, $5}') $(grep -a -o 'irq raised=[0-9]*' $d/linux/qemu-stderr.log | tail -n 1) watch=$(grep -a -c 'watch ' $d/linux/qemu-stderr.log)"
  echo "$r" >> /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/rrloop.res
  case "$r" in *FAIL*) touch /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/rr-hang-found;; esac
  [ -e /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/rr-hang-found ] && exit 0
done
