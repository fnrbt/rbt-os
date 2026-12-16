#!/bin/bash
# usage: build.sh TREE(rbt) RUNDIR  (os files from the materialized candidate)
set -u
T=$1; W=$2; S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB2; D=$S/divtrap2; O=$S/cand/os
mkdir -p $W/esp/EFI/BOOT
cd $T
[[ -n ${NOBUILD:-} ]] || dotnet build rbtc/Rbtc.fsproj -c Release -nodeReuse:false -p:RestoreSources="https://api.nuget.org/v3/index.json" > $W/build-rbtc.log 2>&1 || { grep -E " error " $W/build-rbtc.log | sort -u | head; echo "FAIL: rbtc build"; exit 1; }
cd $W && dotnet $T/rbtc/bin/Release/net10.0/rbtc.dll -o $W/k.rbo --kernel --entry main --define ADDR64 --define RBT \
  $O/rbt_prelude.fs $O/rc_attrs.fs $O/units.fs $O/raw.fs $O/addr.fs $O/time.fs $O/hw.fs $O/stubs.fs \
  $O/rt_str.fs $O/rt_boot.fs $D/standin.fs $O/rt.fs $D/rbt_div_trap_main.fs 2>&1 | grep -v jit-codegen | tail -30
[[ -f $W/k.rbo ]] || { echo "FAIL: rbtc"; exit 1; }
dotnet $S/osimg/art/bin/osimg/release/osimg.dll link -o $W/esp/EFI/BOOT/BOOTX64.EFI --map $W/k.map $W/k.rbo $W/k.kernel.rbo $W/k.runtime.rbo || { echo "FAIL: link"; exit 1; }
echo "BUILD OK"; sha256sum $W/esp/EFI/BOOT/BOOTX64.EFI | cut -c1-16
