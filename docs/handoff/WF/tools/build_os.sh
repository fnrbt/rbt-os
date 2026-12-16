#!/usr/bin/env bash
# Build the OS EFI from the WF dev tree (base = shared + pending deps; WF files on top).
set -euo pipefail
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackWF
R=/home/dave/Dev/fsc
T=${TREE:-$S/dev}
EFI=${EFI:-$S/efi/BOOTX64.EFI}
mapfile -t F < <(grep -v '^\s*#' $T/os/files.txt | sed '/^\s*$/d')
export TMPDIR=$S/tmp/fsc; mkdir -p $TMPDIR
FSC=${FSC:-$(cd $R && tools/build/b path fsc | tail -1)}
cd $T
"$R/tools/build/b" slot --pe -- "$FSC" --emit-pe $EFI "${F[@]}" 2>&1 | grep -v "func\[" | tail -${TAILN:-15}
ls -la $EFI
