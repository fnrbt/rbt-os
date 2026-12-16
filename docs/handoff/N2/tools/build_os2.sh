#!/usr/bin/env bash
# Build the OS EFI from shared tree + an overlay (default set2), list from the overlay's os/files.txt.
set -euo pipefail
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackN2
R=/home/dave/Dev/fsc
O=${OV:-$S/set2}
B=${BDIR:-$S/osbuild}
EFI=${EFI:-$S/efi/BOOTX64.EFI}
rm -rf $B; mkdir -p $B $(dirname $EFI)
mapfile -t F < <(grep -v '^\s*#' $O/os/files.txt | sed '/^\s*$/d')
for f in "${F[@]}"; do
    mkdir -p $B/$(dirname $f)
    if [ -e $O/$f ]; then cp $O/$f $B/$f; else cp $R/$f $B/$f; fi
done
export TMPDIR=$S/tmp/fsc; mkdir -p $TMPDIR
FSC=${FSC:-$(cd $R && tools/build/b path fsc | tail -1)}
cd $B
"$R/tools/build/b" slot --pe -- "$FSC" --emit-pe $EFI "${F[@]}" 2>&1 | grep -v "func\[" | tail -8
ls -la $EFI
