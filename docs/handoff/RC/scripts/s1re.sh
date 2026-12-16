#!/bin/bash
# Rebuild RB2's S1 image with rbtc from TREE, link with osimg (no minirt), boot on OVMF; expects "[S1] halt".
set -u
T=$1; P=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRC; W=$P/s1re; S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB2
cd $T && dotnet build rbtc/Rbtc.fsproj -c Release -nodeReuse:false -p:RestoreSources="https://api.nuget.org/v3/index.json" > $W/build-rbtc.log 2>&1 || { grep " error " $W/build-rbtc.log | head; echo "FAIL rbtc build"; exit 1; }
cd $W && rm -f s1*.rbo && dotnet $T/rbtc/bin/Release/net10.0/rbtc.dll -o $W/s1.rbo --kernel --entry main -d ADDR64 rbt_prelude.fs addr.fs base.fs s1_main.fs 2>&1 | tail -8
[ -s $W/s1.rbo ] || { echo "FAIL rbtc"; exit 1; }
OSIMG=(dotnet $S/osimg/art/bin/osimg/release/osimg.dll)
mkdir -p $W/run/esp/EFI/BOOT
"${OSIMG[@]}" link -o $W/run/esp/EFI/BOOT/BOOTX64.EFI $W/s1.rbo $W/s1.kernel.rbo $W/s1.runtime.rbo || { echo "FAIL link"; exit 1; }
ls -l $W/run/esp/EFI/BOOT/BOOTX64.EFI
