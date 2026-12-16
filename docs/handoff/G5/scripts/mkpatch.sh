#!/bin/bash
# Rebuild render_set.patch: shared tree -> shared + G5 changes (after G5/1215-011537 landed).
set -e
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG5; cd $S
SH=/home/dave/Dev/fsc
rm -rf comp clean && mkdir -p comp/a comp/b clean
python3 strip_dbg.py tree/fakegpu/Core/Render.fs clean/Render.fs
MOD="fakegpu/Core/Render.fs fakegpu/Core/RenderSampler.fs fakegpu/Core/FakeGpu.Core.fsproj"
for f in $MOD; do mkdir -p comp/a/$(dirname $f) comp/b/$(dirname $f); cp $SH/$f comp/a/$f; done
cp clean/Render.fs comp/b/fakegpu/Core/
cp tree/fakegpu/Core/RenderSampler.fs tree/fakegpu/Core/RenderCcs.fs tree/fakegpu/Core/RenderTexc.fs tree/fakegpu/Core/FakeGpu.Core.fsproj comp/b/fakegpu/Core/
cp tree/fakegpu/RENDER_GAPS.md comp/b/fakegpu/
mkdir -p comp/b/fakegpu/harness
cp save/linux_verdict_allow_hang_test.sh comp/b/fakegpu/harness/; chmod +x comp/b/fakegpu/harness/linux_verdict_allow_hang_test.sh
for h in mesa deqp; do
    (cd tree/fakegpu/multi/$h && find . -type f ! -name '*.o' ! -name glprobe) | while read -r f; do
        mkdir -p comp/b/fakegpu/multi/$h/$(dirname $f); cp -p tree/fakegpu/multi/$h/$f comp/b/fakegpu/multi/$h/$f; done
done
if grep -q "Dbg\|DBG" comp/b/fakegpu/Core/*.fs; then echo "debug code left"; exit 1; fi
( cd comp && diff -ruN a b > ../render_set.patch ) || true
grep "^+++" render_set.patch
