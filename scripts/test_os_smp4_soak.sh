#!/usr/bin/env bash
# Claimed test (track L): long -smp 4 boot. The kernel heap is frozen after
# init (any later PID-0 / AP-idle allocation panics at once, naming the
# site), the scheduler loops are allocation-free and idle CPUs HLT.
# Default: an idle boot (ring-3 hello sleeping, console idle) for SOAK_S
# (600) seconds; requires no panic, the [SLEEP]/[LAT]/[KHEAP] lines and the
# ring-3 heartbeat dots still coming. CHURN=1..9 adds 2*CHURN allocating /
# yielding / sleeping procs (fw_cfg opt/fsc/churn) and requires their
# heartbeat instead.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
SOAK_S=${SOAK_S:-600}
CHURN=${CHURN:-0}
W="$ROOT/fakegpu/runs/test-os-smp4-soak-$$"
rm -rf "$W"; mkdir -p "$W"
extra=""
[ "$CHURN" != 0 ] && extra="-fw_cfg name=opt/fsc/churn,string=$CHURN"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=$((SOAK_S + 60)) SMP=4 MACHINE=q35 MEMORY=2048 \
  QEMU_EXTRA="$extra" \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
if grep -aq "KERNEL PANIC" "$log"; then grep -a -A10 "KERNEL PANIC" "$log" | clean | head -12; echo "FAIL: panic"; exit 1; fi
for pat in "\[SLEEP\] sync Never.*PASS" "\[LAT\] wake" "\[KHEAP\] kernel heap frozen" "\[SMP\] 4 CPUs online"; do
  grep -aq "$pat" "$log" || { echo "FAIL: missing $pat"; exit 1; }
done
if [ "$CHURN" != 0 ]; then
  last=$(grep -a "\[CHURN\] t=" "$log" | clean | tail -1)
  echo "$last"
  t=$(echo "$last" | sed -n 's/.*t=\([0-9]*\)s.*/\1/p')
  if [ -z "$t" ] || [ "$t" -lt $((SOAK_S / 2)) ]; then echo "FAIL: churn heartbeat stopped (last t=${t:-none})"; exit 1; fi
  echo "PASS: smp4 churn soak ${t}s"
else
  # ring-3 hello prints a '.' about once a second while sleeping
  # (runs of 5 dots: single dots also appear in addresses and versions)
  dots=$(grep -a -o '\.\.\.\.\.' "$log" | wc -l)
  echo "ring-3 heartbeat: $dots runs of 5 dots"
  if [ "$dots" -lt $((SOAK_S / 20)) ]; then echo "FAIL: ring-3 heartbeat stopped"; exit 1; fi
  echo "PASS: smp4 idle soak ${SOAK_S}s"
fi
rm -rf "$W"
