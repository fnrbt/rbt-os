#!/usr/bin/env bash
# Claimed test (track LY): sync fairness on one CPU. fw_cfg opt/fsc/synchog
# spawns a proc that loops on an always-ready event (sync returns at once
# every time) and a victim proc that sleeps 10 ms three times. Native procs
# are cooperative: before the fix the hog never yielded and the victim (and
# every other proc on the CPU) starved. -smp 1.
set -u
ROOT=${ROOT:-$(pwd)}
W="$ROOT/fakegpu/runs/test-os-sync-fair-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-150} SMP=1 MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/synchog,string=1" \
  DONE_RE='\[HOG\] PASS|KERNEL PANIC' \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
if grep -aq "KERNEL PANIC" "$log"; then grep -a -A10 "KERNEL PANIC" "$log" | clean | head -12; echo "FAIL: panic"; exit 1; fi
grep -a "\[HOG\]" "$log" | clean | head -3
grep -aq "\[HOG\] hog pid=" "$log" || { echo "FAIL: hog test not started"; exit 1; }
grep -aq "\[HOG\] PASS victim ran 3 rounds" "$log" || { echo "FAIL: victim starved (sync fast path never yields)"; exit 1; }
echo "PASS: sync fairness"
rm -rf "$W"
