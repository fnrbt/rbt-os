#!/usr/bin/env bash
# build_os.sh OUT.EFI : EFI from trackW/tree (os/ overlay = master + L + LU + W), other files from the repo
set -e
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackW
T=${TREE:-$S/tree}
export TMPDIR=$S/tmp; mkdir -p $TMPDIR
ulimit -s 1048576 2>/dev/null || true
cd /home/dave/Dev/fsc
FSC=$(tools/build/b path fsc 2>/dev/null | tail -1)
FILES=""
for f in $(bash scripts/os_files.sh $T/os/files.txt); do
  if [[ -e $T/$f ]]; then FILES+=" $T/$f"; else FILES+=" $f"; fi
done
tools/build/b slot --pe -- "$FSC" --emit-pe "$1" $FILES > "$1.buildlog" 2>&1 || { grep -i "error" "$1.buildlog" | head -8; tail -3 "$1.buildlog"; exit 1; }
tail -1 "$1.buildlog"
