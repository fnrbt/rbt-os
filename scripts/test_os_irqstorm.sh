#!/usr/bin/env bash
# Claimed test (track L): ring-3 dispatch under an interrupt storm. PIT IRQ 0
# at 45 kHz (fw_cfg opt/fsc/irqstorm=9) + a tight yield_ proc + churn procs,
# with the ring-3 proc kept busy so it's preempted every quantum (thousands
# of dispatches). Before the fix an interrupt between processSwitch's RET
# and the trampoline's cli clobbered the RET slot (-> #UD at 0xE0000); the
# dispatcher now panics on a clobbered slot. -smp 1 on pc, like the soak.
set -u
ROOT=${ROOT:-$(pwd)}
W="$ROOT/models/gpu/runs/test-os-irqstorm-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${STORM_S:-240} SMP=1 MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/irqstorm,string=9 -fw_cfg name=opt/fsc/churn,string=1" \
  SEED_STATE=$ROOT/models/gpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
if grep -aq "KERNEL PANIC" "$log"; then grep -a -A10 "KERNEL PANIC" "$log" | clean | head -12; echo "FAIL: panic"; exit 1; fi
grep -aq "\[STORM\] PIT irq0 at 45 kHz routed=1" "$log" || { echo "FAIL: storm not started"; exit 1; }
grep -a "\[LAT\] wake" "$log" | clean | head -1
n=$(grep -a "isolated proc preempted n=" "$log" | clean | tail -1 | sed -n 's/.*n=\([0-9]*\).*/\1/p')
echo "ring-3 preemptions: ${n:-0}"
if [ "${n:-0}" -lt 1000 ]; then echo "FAIL: too few ring-3 dispatches"; exit 1; fi
echo "PASS: irqstorm"
rm -rf "$W"
