#!/bin/bash
# usage: run.sh NAME DEV...   (linux mode, my QEMU + G1's .so)
A=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackA
n=$1; shift
rm -rf $A/runs/$n
cd $A/root && USE_BUILD_SERVICE=0 QEMU_BIN=${QEMU_BIN:-$A/q/build/qemu-system-x86_64} \
  GPU_MODEL_SO=${GPU_MODEL_SO:-$(/home/dave/Dev/fsc/tools/build/b path so)} \
  WORKDIR=$A/runs/$n timeout 1500 bash harness/multi/multi.sh --mode ${MMODE:-linux} "$@" > $A/runs/$n.out 2>&1
echo rc=$?; tail -8 $A/runs/$n.out
