#!/bin/bash
# usage: storm.sh <tag> <iterations>
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3; cd $S/dtree
for i in $(seq 1 $2); do
  d=/home/dave/Dev/fsc/fakegpu/runs/G3-$1-$i; rm -rf $d
  env MEMORY=2048 B_ROOT=$S/dtree B_STORE=/home/dave/Dev/fsc/.cache/b B_SO=source TMPDIR=$S/tmp WORKDIR=$d TIMEOUT=1500 GUEST_TIMEOUT=1400 bash harness/multi/multi.sh --mode linux "igt:fakegpu/multi/gem/${LIST:-igt_hangx6.txt},platform=adl-s,timeout=150" > $d.out 2>&1
  st=$(grep -a -c 'irq #' $d/linux/qemu-stderr.log 2>/dev/null)
  echo "$1-$i: storm_lines=$st $(grep -a 'igt:' $d/summary.txt 2>/dev/null | cut -c1-160)" >> $S/storm.res
  [ "${st:-0}" -gt 0 ] && break
  rm -rf $d/linux/initrd $d/linux/*.img 2>/dev/null
done
