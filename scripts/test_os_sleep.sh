#!/usr/bin/env bash
# Claimed test (track L): `sync evt timeout` must return NOT_READY once the
# timeout passes. The kernel's [SLEEP] self-test (os/kernel.fs) asserts it
# (it panics on failure); this boots the OS and requires both PASS lines.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
W="$ROOT/models/gpu/runs/test-os-sleep-$$"
rm -rf "$W"; mkdir -p "$W"
QEMU_EXTRA="${QEMU_EXTRA:-} -fw_cfg name=opt/fsc/boot-tests,string=1" \
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-120} \
  SEED_STATE=$ROOT/models/gpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
grep -a "\[SLEEP\] sync" "$log" | tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' | head -2
if grep -aq "KERNEL PANIC" "$log"; then grep -a -A3 "KERNEL PANIC" "$log" | head -4; echo "FAIL: panic"; exit 1; fi
n=$(grep -a -c "\[SLEEP\] sync.*PASS" "$log" || true)
if [ "$n" -lt 2 ]; then echo "FAIL: [SLEEP] PASS lines=$n (sync with a timeout never returned?)"; exit 1; fi
echo "PASS: sync timeout"
rm -rf "$W"
