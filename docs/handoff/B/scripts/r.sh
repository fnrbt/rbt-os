#!/usr/bin/env bash
# r.sh TREE NAME [env...] -- pinned accept_linux run from TREE (model .so from source)
T=$1; name=$2; shift 2; R=/home/dave/Dev/fsc
W=$R/fakegpu/runs/trackB-$name; rm -rf $W
cd $T
env B_ROOT=$T B_STORE=$R/.cache/b B_SO=source BACKEND_MODE=inqemu WORKDIR=$W HW_LINT=1 "$@" $R/tools/build/b run bash fakegpu/harness/accept_linux.sh > $W.out 2>&1
echo "$name $(python3 $R/fakegpu/harness/linux_verdict.py $W 2>/dev/null | grep -m1 VERDICT) HWLINT=$(grep -c HWLINT $W/backend.log 2>/dev/null)"
