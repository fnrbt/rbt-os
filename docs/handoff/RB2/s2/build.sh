#!/bin/bash
# usage: build.sh TREE RUNDIR : build rbtc in TREE, compile s2 -> RUNDIR/s2*.rbo, link with osimg -> RUNDIR/esp
set -u
T=$1; W=$2; S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB2; O=$S/s2
mkdir -p $W/esp/EFI/BOOT
cd $T
[[ -n ${NOBUILD:-} ]] || dotnet build rbtc/Rbtc.fsproj -c Release -nodeReuse:false -p:RestoreSources="https://api.nuget.org/v3/index.json" > $W/build-rbtc.log 2>&1 || { grep -E " error " $W/build-rbtc.log | sort -u | head; echo "FAIL: rbtc build"; exit 1; }
cd $O && dotnet $T/rbtc/bin/Release/net10.0/rbtc.dll -o $W/s2.rbo --kernel --entry main -d ADDR64 rbt_prelude.fs addr.fs base.fs s2_main.fs 2>&1 | tail -30
[[ -f $W/s2.rbo ]] || { echo "FAIL: rbtc"; exit 1; }
dotnet $S/osimg/art/bin/osimg/release/osimg.dll link -o $W/esp/EFI/BOOT/BOOTX64.EFI --map $W/s2.map $W/s2.rbo $W/s2.kernel.rbo $W/s2.runtime.rbo || { echo "FAIL: link"; exit 1; }
echo "BUILD OK"; sha256sum $W/esp/EFI/BOOT/BOOTX64.EFI | cut -c1-16
