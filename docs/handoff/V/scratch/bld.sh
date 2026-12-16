#!/usr/bin/env bash
# bld.sh TREE OUT.efi
T=$1; OUT=$2; S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackV
export TMPDIR=$S/tmp/b$$; mkdir -p $TMPDIR
cd $T; mapfile -t F < <(bash scripts/os_files.sh)
cd /home/dave/Dev/fsc; FSCB=$(tools/build/b path fsc)
tools/build/b slot --pe -- "$FSCB" --emit-pe $OUT $(printf "$T/%s " "${F[@]}") > $OUT.buildlog 2>&1; rc=$?
rm -rf $TMPDIR; echo "rc=$rc"; grep -v "^   at\|func\[" $OUT.buildlog | tail -3
