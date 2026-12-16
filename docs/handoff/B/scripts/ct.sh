#!/usr/bin/env bash
# ct.sh OVERLAY -- core tests on shared fakegpu/Core + overlay files
O=$1; R=/home/dave/Dev/fsc; T=$O.tree; rm -rf $T; mkdir -p $T/fakegpu
cp -r ${CT_BASE:-$R}/fakegpu/Core $T/fakegpu/; rm -rf $T/fakegpu/Core/{bin,obj} $T/fakegpu/Core/Tests/{bin,obj}
(cd $O && find fakegpu -type f) | while read f; do mkdir -p $T/$(dirname $f); cp $O/$f $T/$f; done
ln -sfn $R/gpu $T/gpu; cd $R; P=$(B_ROOT=$T B_STORE=$R/.cache/b tools/build/b path coretests 2>&1 | grep "\.dll$" | tail -1)
case $P in *.dll) tools/build/b lease $(dirname $(dirname $P)) -- tools/build/b slot -- dotnet $P 2>&1 | tail -3;; *) echo "BUILD FAIL $P"; grep -h " error " $(ls -t $R/.cache/b/builds/coretests/.failed/*.log | head -1) 2>/dev/null | sort -u | tail -8;; esac
