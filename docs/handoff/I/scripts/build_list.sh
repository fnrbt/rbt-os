#!/usr/bin/env bash
# Build the OS EFI from an os/files.txt (default: the wave2 overlay's) against the trackI os/ copy.
set -euo pipefail
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackI
R=/home/dave/Dev/fsc
L=${LIST:-$S/files.txt.mine}
export TMPDIR=$S/tmp; mkdir -p $TMPDIR
FSC=${FSC:-$(cd $R && tools/build/b path fsc | tail -1)}
A=()
while read -r f; do
  [[ -z $f || $f == \#* ]] && continue
  if [[ $f == os/* && -f ${SRC:-$S}/$f ]]; then A+=("${SRC:-$S}/$f"); else A+=("$R/$f"); fi
done < "$L"
"$R/tools/build/b" slot --remote-ok -- "$FSC" --emit-pe ${OUT:-$S/efi/BOOTX64.EFI} "${A[@]}"
