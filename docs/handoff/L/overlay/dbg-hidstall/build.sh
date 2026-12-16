#!/usr/bin/env bash
# build.sh VARIANT(d1|d4) : debug EFI from the selftest candidate tree copy with variant xhci.fs
set -e
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackL
export TMPDIR=$S/tmp; mkdir -p $TMPDIR
ulimit -s 1048576
D=$S/dbgk
FSC=/home/dave/Dev/fsc/.cache/b/builds/fsc/80a64087912284ac9b3b/out/fsc
FILES=""
for f in $(bash $D/scripts/os_files.sh $D/os/files.txt); do
  b=$(basename $f)
  if [ "$b" = xhci.fs ]; then FILES="$FILES $D/$1/xhci.fs"; else FILES="$FILES $D/$f"; fi
done
cd /home/dave/Dev/fsc
tools/build/b slot --pe -- "$FSC" --emit-pe $D/$1.efi $FILES > $D/$1.buildlog 2>&1 || { grep -i "error" $D/$1.buildlog | head -5; tail -3 $D/$1.buildlog; exit 1; }
tail -1 $D/$1.buildlog
