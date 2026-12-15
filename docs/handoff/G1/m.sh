#!/usr/bin/env bash
# m.sh NAME DEVSPEC... -- multi run from my tree (model .so from my sources)
T=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG1/${TREE:-tree2}
R=/home/dave/Dev/fsc
name=$1; shift
W=$R/fakegpu/runs/trackG1-m-$name; rm -rf $W
cd $T
env B_ROOT=$T B_STORE=$R/.cache/b B_SO=source WORKDIR=$W TIMEOUT=${TIMEOUT:-400} GUEST_TIMEOUT=${GUEST_TIMEOUT:-300} harness/multi/multi.sh --mode linux "$@" > $W.out 2>&1
echo "== $name: $(grep -a -E '^ *(linux/|PASS|FAIL)' $W.out | tr '\n' ' ' | cut -c1-400)"
