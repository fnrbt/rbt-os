#!/usr/bin/env bash
# Claimed test (track L): wake->run latency of a native proc while an
# isolated (ring-3) proc spins, -smp 1. The OS's [LAT] boot self-test sleeps
# 20 x 200 us in a native proc under a busy ring-3 proc and prints the wake
# lateness in guest TSC time (report-only at boot). Here it's asserted:
# median < 1 ms and p90 < 5 ms (load-tolerant: TCG on a busy host). Before
# the fix a wake waited out the whole ring-3 quantum (~20 ms).
# LAT_MED_MAX / LAT_P90_MAX (us) override the bounds (set La: the quantum
# cut is off, so this only asserts native procs still run under ring 3).
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
W="$ROOT/models/gpu/runs/test-os-ring3-latency-$$"
rm -rf "$W"; mkdir -p "$W"
QEMU_EXTRA="${QEMU_EXTRA:-} -fw_cfg name=opt/fsc/boot-tests,string=1" \
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-150} SMP=1 MEMORY=2048 \
  DONE_RE='\[LAT\] wake|KERNEL PANIC' \
  SEED_STATE=$ROOT/models/gpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
if grep -aq "KERNEL PANIC" "$log"; then grep -a -A10 "KERNEL PANIC" "$log" | clean | head -12; echo "FAIL: panic"; exit 1; fi
line=$(grep -a "\[LAT\] wake" "$log" | clean | head -1)
echo "$line"
med=$(echo "$line" | sed -n 's/.*median-us=\([0-9]*\).*/\1/p')
p90=$(echo "$line" | sed -n 's/.*p90-us=\([0-9]*\).*/\1/p')
if [ -z "$med" ] || [ -z "$p90" ]; then echo "FAIL: no [LAT] result"; exit 1; fi
MED_MAX=${LAT_MED_MAX:-1000}; P90_MAX=${LAT_P90_MAX:-5000}
if [ "$med" -ge "$MED_MAX" ] || [ "$p90" -ge "$P90_MAX" ]; then echo "FAIL: median ${med} us (< $MED_MAX), p90 ${p90} us (< $P90_MAX)"; exit 1; fi
echo "PASS: ring-3 wake latency median ${med} us, p90 ${p90} us"
rm -rf "$W"
