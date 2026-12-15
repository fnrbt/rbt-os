#!/bin/bash
# run.sh NAME CMD... : pinned run against the J3 tree (model .so from tree sources)
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ3
R=/home/dave/Dev/fsc
name=$1; shift
W=$R/fakegpu/runs/trackJ3-$name; rm -rf $W
T=${TREE:-$S/tree}; cd $T
env B_ROOT=$T B_STORE=$R/.cache/b B_SO=source WORKDIR=$W "$@" > $W.out 2>&1
rc=$?
echo "rc=$rc" > $W.rc
echo "$name rc=$rc"; tail -15 $W.out
