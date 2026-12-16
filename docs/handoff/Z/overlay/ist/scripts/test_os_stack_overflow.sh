#!/usr/bin/env bash
# Claimed test (track Z): a native proc that recurses past its stack ends the boot in the [PANIC]
# line, not a reset. fw_cfg opt/fsc/stackovf=1 makes ap.fs (after the APs are up) spawn a proc that
# recurses without bound; it runs through its canary page into the unmapped guard page below the
# stack (proc.fs spawn, pageGuardP + all-CPU shootdown). The #PF runs on its IST2 stack (#DF/NMI/#MC
# on IST1) and the exception path prints [PANIC]; without IST the push of the fault frame on the dead
# stack would #DF -> triple fault -> reset (QEMU -no-reboot: the log just stops).
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
W="$ROOT/fakegpu/runs/test-os-stackovf-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-120} SMP=4 MACHINE=q35 MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/stackovf,string=1" \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
tr -d '\r' < "$log" | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' > "$W/clean.log"
c=$W/clean.log
grep -aq '^\[IST\] stack overflow test: recursing' "$c" || { tail -5 "$c"; echo "FAIL: test proc not started"; exit 1; }
grep -aq 'recursion returned' "$c" && { echo "FAIL: recursion returned (no fault)"; exit 1; }
boots=$(grep -ac '^\[SMP\] trampoline=' "$c")
[ "$boots" -le 1 ] || { echo "FAIL: the OS booted $boots times (reset)"; exit 1; }
grep -aE '\[PANIC\]|KERNEL PANIC' "$c" | head -3
grep -aqE '^\[PANIC\] #(PF|DF) ' "$c" || { grep -aE 'PANIC|STACK OVERFLOW' "$c" | head -3; tail -3 "$c"; echo "FAIL: no [PANIC] #PF/#DF line"; exit 1; }
echo "PASS: native proc stack overflow -> [PANIC] line on its IST stack, no reset"
