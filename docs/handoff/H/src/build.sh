#!/bin/bash
# Build the OS EFI from the shared tree with trackH overlay files substituted.
set -e
H=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackH
R=/home/dave/Dev/fsc
OV=${OV:-$H/ov}
BASE=${BASE:-$R}
cd $R
if [[ -f $OV/os/files.txt ]]; then LIST=$(grep -v '^\s*#' $OV/os/files.txt | grep -v '^\s*$')
elif [[ -f $BASE/os/files.txt ]]; then LIST=$(grep -v '^\s*#' $BASE/os/files.txt | grep -v '^\s*$')
else LIST=$(sed -n '/^OS_FILES=(/,/^)/p' scripts/run_fake_gpu_vfio_user.sh | grep -v 'OS_FILES\|^)' | tr -s ' \n' '\n' | grep '\.fs$'); fi
FILES=()
for f in $LIST; do if [[ -f $OV/$f ]]; then FILES+=($OV/$f); elif [[ -f $BASE/$f ]]; then FILES+=($BASE/$f); else FILES+=($R/$f); fi; done
FSC=$(tools/build/b path fsc)
OUT=${OUT:-$H/efi/BOOTX64.EFI}; [[ $OUT = /* ]] || OUT=$H/$OUT; mkdir -p $(dirname $OUT)
RMT=(--remote-ok --ship $(dirname $OUT)); [[ -n ${LOCAL:-} ]] && RMT=()
tools/build/b slot "${RMT[@]}" -- $FSC --emit-pe $OUT "${FILES[@]}" 2>&1 | tail -${TAILN:-15}
ls -la $OUT
