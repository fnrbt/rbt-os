#!/usr/bin/env bash
# build-ov.sh OUT.EFI : canonical OS file list with my overlay files (ov/), compiler from the build service
set -e
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackL
export TMPDIR=$S/tmp; mkdir -p $TMPDIR
ulimit -s 1048576
cd /home/dave/Dev/fsc
FSC=$(tools/build/b path fsc 2>/dev/null | tail -1)
FILES=$(bash scripts/os_files.sh | tr '\n' ' ')
# AFTER_PROC="a.fs b.fs": new files (in the overlay dir) inserted after os/proc.fs
for n in ${AFTER_PROC:-}; do FILES=${FILES/os\/proc.fs/os\/proc.fs os\/$n}; done
for f in ${TESTOV:+$S/ovtest/*.fs} $S/${OVDIR:-ov}/*.fs; do b=$(basename $f); FILES=${FILES/os\/$b/$f}; done
tools/build/b slot -- "$FSC" --emit-pe "$1" $FILES > "$1.buildlog" 2>&1 || { grep -i "error" "$1.buildlog" | head -5; tail -3 "$1.buildlog"; exit 1; }
tail -1 "$1.buildlog"
