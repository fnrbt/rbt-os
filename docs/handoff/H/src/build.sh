#!/bin/bash
# Build the OS EFI from the shared tree with trackH overlay files substituted.
set -e
H=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackH
R=/home/dave/Dev/fsc
OV=${OV:-$H/ov}
cd $R
if [[ -f $OV/os/files.txt ]]; then LIST=$(grep -v '^\s*#' $OV/os/files.txt | grep -v '^\s*$')
elif [[ -f os/files.txt ]]; then LIST=$(grep -v '^\s*#' os/files.txt | grep -v '^\s*$')
else LIST=$(sed -n '/^OS_FILES=(/,/^)/p' scripts/run_fake_gpu_vfio_user.sh | grep -v 'OS_FILES\|^)' | tr -s ' \n' '\n' | grep '\.fs$'); fi
FILES=()
for f in $LIST; do if [[ -f $OV/$f ]]; then FILES+=($OV/$f); else FILES+=($R/$f); fi; done
FSC=$(tools/build/b path fsc)
OUT=${OUT:-$H/out/BOOTX64.EFI}; [[ $OUT = /* ]] || OUT=$H/$OUT
tools/build/b slot -- $FSC --emit-pe $OUT "${FILES[@]}" 2>&1 | tail -${TAILN:-15}
ls -la $OUT
