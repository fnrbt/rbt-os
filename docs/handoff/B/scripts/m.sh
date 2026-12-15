#!/usr/bin/env bash
# m.sh TREE NAME DEVSPEC... -- multi run from TREE (model .so from source)
T=$1; name=$2; shift 2; R=/home/dave/Dev/fsc
W=$R/fakegpu/runs/trackB-m-$name; rm -rf $W
cd $T
env B_ROOT=$T B_STORE=$R/.cache/b B_SO=source WORKDIR=$W harness/multi/multi.sh --mode linux "$@" > $W.out 2>&1
echo "== $name: $(grep -a -E '^ *linux ' $W.out | tr '\n' ' ' | cut -c1-300)"
