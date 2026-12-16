#!/usr/bin/env bash
# rep.sh TREE FILES(comma) -> TREE/int32.tsv
T=$1; FL=$2; K=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackK/int32rep-fsc
cd $T
/home/dave/Dev/fsc/tools/build/b slot --remote-ok --ship $K --ship $PWD -- bash -c \
 "mapfile -t F < <(bash scripts/os_files.sh); mkdir -p .cache/i32; TMPDIR=\$PWD/.cache/i32 dotnet $K/fsc.dll --int32-report \$PWD/int32.tsv --int32-report-files $FL --emit-pe .cache/i32/os.efi \"\${F[@]}\" 2>&1 | grep -v '^  func\[' | tail -5"
echo rc=$?
