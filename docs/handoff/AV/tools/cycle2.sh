#!/bin/bash
# build once, then boot two variants in parallel: $1 (rebind on), $1n (AMD_REBIND=0)
set -u
AV=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackAV
cd $AV/ov/fakeamd/Native || exit 1
/home/dave/Dev/fsc/tools/build/b slot --tag AV -- dotnet publish -c Release -r linux-x64 -o out -nodeReuse:false -v q > $AV/nativebuild.log 2>&1
if grep -q " error " $AV/nativebuild.log; then grep " error " $AV/nativebuild.log | sed 's/ \[\/.*//' | sort -u | head -30; exit 1; fi
run() {  # name extra-env
    rm -rf $AV/runs/$1
    cd $AV/tree && /home/dave/Dev/fsc/tools/build/b vm --weight 1 -- env USE_BUILD_SERVICE=0 \
        QEMU_BIN=/home/dave/Dev/fsc/.cache/b/builds/qemu/26668682d0d600363873/prefix/bin/qemu-system-x86_64 \
        WORKDIR=$AV/runs/$1 $2 harness/multi/multi.sh --mode linux vega > $AV/runs/$1.log 2>&1
}
run $1 "AMD_REBIND=1" & run ${1}n "AMD_REBIND=0" & wait
for n in $1 ${1}n; do echo "== $n"; tail -n 3 $AV/runs/$n.log; grep -a "amdgpu FAIL\|amdgpu PASS\|BAD:" $AV/runs/$n/linux/vega/check.log 2>/dev/null | head -12; done
