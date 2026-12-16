#!/bin/bash
# build the model .so, then boot Linux with the vega hook; $1 = run name
set -u
AV=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackAV
cd $AV/ov/fakeamd/Native || exit 1
/home/dave/Dev/fsc/tools/build/b slot --tag AV -- dotnet publish -c Release -r linux-x64 -o out -nodeReuse:false -v q > $AV/nativebuild.log 2>&1
if grep -q " error " $AV/nativebuild.log; then grep " error " $AV/nativebuild.log | sed 's/ \[\/.*//' | sort -u | head -30; exit 1; fi
rm -rf $AV/runs/$1
cd $AV/tree && /home/dave/Dev/fsc/tools/build/b vm --weight 1 -- env USE_BUILD_SERVICE=0 \
    QEMU_BIN=/home/dave/Dev/fsc/.cache/b/builds/qemu/26668682d0d600363873/prefix/bin/qemu-system-x86_64 \
    WORKDIR=$AV/runs/$1 ${EXTRA_ENV:-} harness/multi/multi.sh --mode linux vega${DEVARG:-} > $AV/runs/$1.log 2>&1
tail -n 4 $AV/runs/$1.log
R=$AV/runs/$1/linux
grep -a "amdgpu\|\[drm\]\|BUG\|Call Trace\|WARNING" $R/serial.log | grep -v "detected ip block\|register mmio" | sed -n '/initializing kernel/,$p' | tail -n 60
grep -a HWLINT $R/vega/model.log | sed 's/.*HWLINT/HWLINT/' | head -40
grep -a "FAIL\|PASS" $R/vega/model.log | tail -n 2
tail -n 25 $R/vega/check.log 2>/dev/null
