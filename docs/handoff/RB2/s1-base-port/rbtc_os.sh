#!/bin/bash
# usage: rbtc_os.sh TREE : build rbtc in TREE, compile the S1 base set in s1/os -> s1/os/s1.rbo (+ .kernel/.runtime)
set -u
T=$1; S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB2/s1; O=$S/os
cd $T
dotnet build rbtc/Rbtc.fsproj -c Release -nodeReuse:false -p:RestoreSources="https://api.nuget.org/v3/index.json" > $O/build-rbtc.log 2>&1 || { grep -E " error " $O/build-rbtc.log | sort -u | head; echo "FAIL: rbtc build"; exit 1; }
rm -f $O/s1.rbo $O/s1.runtime.rbo $O/s1.kernel.rbo
cd $O && dotnet $T/rbtc/bin/Release/net10.0/rbtc.dll -o $O/s1.rbo --kernel --entry main -d ADDR64 -d RBT rbt_prelude.fs addr.fs base.fs s1_main.fs 2>&1 | tail -30; echo "rbtc rc=${PIPESTATUS[0]}"
