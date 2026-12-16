#!/usr/bin/env bash
# mk_c1_overlay.sh AFTERS OUT: compose baseline + AFTERS chain into $OUT.base, then
# 3-way my C1 edits (from .cache/J-c3, made against .cache/J-c3base [+ local LU merge])
# onto it -> overlay $OUT (only my files).  Conflicts are reported.
set -u
cd /home/dave/Dev/fsc
T=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ
AFT=$1; OUT=$2
rm -rf "$OUT" "$OUT.base"; mkdir -p "$OUT/os" "$OUT/scripts" "$OUT/fakegpu/harness/reference"
python3 -I $T/tools/compose_chain.py "$OUT.base" "$AFT" os/ scripts/ || exit 1
rc=0
for n in gpu_comp gpu_main i2c_hid files.txt; do
  f=$n; [[ $n = files.txt ]] || f=$n.fs
  git merge-file -p .cache/J-c3/os/$f .cache/J-c3base/os/$f "$OUT.base/os/$f" > "$OUT/os/$f"; c=$?
  [[ $c = 0 ]] || { echo "CONFLICT os/$f ($c)"; rc=1; }
done
# kernel.fs: my two lines on top of whatever kernel.fs the chain has (LU's real one)
git merge-file -p .cache/J-c3/os/kernel.fs $T/lu/os/kernel.fs "$OUT.base/os/kernel.fs" > "$OUT/os/kernel.fs"; c=$?
[[ $c = 0 ]] || { echo "CONFLICT os/kernel.fs ($c)"; rc=1; }
cp .cache/J-c3/os/ps2_mouse.fs "$OUT/os/"
cp .cache/J-c1s/scripts/test_os_windows.sh .cache/J-c1s/scripts/qmp_drive.py "$OUT/scripts/"
for d in virtio bochs; do [[ -f .cache/J-c1s/ref-final/os_windows_$d.png ]] && cp .cache/J-c1s/ref-final/os_windows_$d.png "$OUT/fakegpu/harness/reference/"; done
# files equal to the chain are dropped by w submit anyway
for f in $(cd "$OUT" && find . -type f); do cmp -s "$OUT/$f" "$OUT.base/$f" 2>/dev/null && echo "same as chain: $f"; done
exit $rc
