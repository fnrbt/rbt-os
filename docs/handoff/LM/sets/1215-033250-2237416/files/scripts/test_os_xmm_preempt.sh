#!/usr/bin/env bash
# Claimed test (track L): SIMD register state of an isolated (ring-3) proc
# survives preemption and syscalls. fw_cfg opt/fsc/xmmtest loads a ring-3
# checker that fills XMM0-15 with distinct 128-bit patterns and re-checks
# them in a loop (prints "." per 200k rounds, "X<a..p>" on a foreign value),
# and spawns a native proc that overwrites XMM0-15 and yields in a loop, so
# every return to ring 3 follows kernel code that trashed the registers.
# Pass: >= MIN_DOTS checker dots, >= 64 timer preemptions, the smasher ran,
# no "X". XMM_NOSAVE=1 turns the save/restore off (the test must then FAIL).
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
NCHK=${NCHK:-4}
NOSAVE=""
[ -n "${XMM_NOSAVE:-}" ] && NOSAVE="-fw_cfg name=opt/fsc/xmmnosave,string=1"
MIN_DOTS=${MIN_DOTS:-20}
W="$ROOT/fakegpu/runs/test-os-xmm-preempt-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-120} SMP=${SMP:-1} MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/xmmtest,string=$NCHK $NOSAVE" \
  DONE_RE='KERNEL PANIC' \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
clean < "$log" > "$W/serial.txt"
if grep -aq "KERNEL PANIC" "$W/serial.txt"; then grep -a -A10 "KERNEL PANIC" "$W/serial.txt" | head -12; echo "FAIL: panic"; exit 1; fi
grep -a "simd state\|\[XMM\] test on" "$W/serial.txt" | head -2
if ! grep -aq "\[XMM\] test on" "$W/serial.txt"; then echo "FAIL: xmm test did not start"; exit 1; fi
bad=$(grep -aoE 'X[a-p][0-9]$' "$W/serial.txt" | head -3 | tr '\n' ' ')
dots=$(grep -ao '\.' "$W/serial.txt" | wc -l)
pre=$(grep -ao 'isolated proc preempted n=[0-9]*' "$W/serial.txt" | tail -1 | sed 's/.*n=//')
smash=$(grep -a '\[XMM\] smasher rounds=' "$W/serial.txt" | tail -1 | sed 's/.*rounds=//')
echo "checker dots=$dots preemptions>=${pre:-0} smasher rounds>=${smash:-0} mismatches: ${bad:-none}"
if [ -n "$bad" ]; then echo "FAIL: ring-3 XMM state corrupted (${bad})"; exit 1; fi
if [ "${pre:-0}" -lt 64 ]; then echo "FAIL: too few preemptions"; exit 1; fi
if [ "${smash:-0}" -lt 4096 ]; then echo "FAIL: smasher did not run"; exit 1; fi
if [ "$dots" -lt "$MIN_DOTS" ]; then echo "FAIL: checker made too little progress"; exit 1; fi
echo "PASS: ring-3 XMM state intact under preemption"
rm -rf "$W"
