#!/bin/bash
cd /home/dave/Dev/fsc
for k in $(seq 1 $2); do
  d=/home/dave/Dev/fsc/fakegpu/runs/G3-f2-$1-$k; rm -rf $d
  QEMU_BIN=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackQ/bis/f2a31d/bin/qemu-system-x86_64 GPU_MODEL_SO=${SO:-/home/dave/Dev/fsc/.cache/b/builds/so/12d64df955bb9cd98650/libfakegpu_model.so} MEMORY=2048 TMPDIR=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/tmp WORKDIR=$d timeout 1200 harness/multi/multi.sh --mode linux "igt:i915_pm_rps@waitboost,platform=adl-s,timeout=150" > $d.out 2>&1
  echo "$1 $d $(grep -a 'igt:' $d/summary.txt | awk '{print $3, $4, $5}') $(grep -a -o 'irq raised=[0-9]*' $d/linux/qemu-stderr.log | tail -n 1) fence=$(grep -a -c 'Fence expiration' $d/linux/serial.log)" >> /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/f2loop.res
done
