#!/usr/bin/env bash
# Claimed test (track Z): all-CPU TLB shootdown on -smp 4. fw_cfg opt/fsc/tlbtest=1 makes
# ap.fs, once the APs are up, remap a free page uncached (splitting its large page or
# rewriting its 4K PTE) and back to write-back: two attribute changes of a present mapping,
# each followed by page.fs lyrPageShootdown (IPI to all other CPUs, ISR = PGE toggle + CR3
# reload + ack). Every other CPU must ack both, and the boot must go on to the AP schedulers.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
W="$ROOT/fakegpu/runs/test-os-tlb-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-150} SMP=4 MACHINE=q35 MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/tlbtest,string=1" \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
tr -d '\r' < "$log" | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' > "$W/clean.log"
c=$W/clean.log
if grep -aq "KERNEL PANIC" "$c"; then grep -a -B3 -A10 "KERNEL PANIC" "$c" | head -16; echo "FAIL: panic"; exit 1; fi
grep -aq "\[SMP\] 4 CPUs online" "$c" || { grep -a '\[SMP\]' "$c" | head -3; echo "FAIL: not 4 CPUs"; exit 1; }
grep -aE '^\[TLB\]' "$c" | head -3
grep -aqE '^\[TLB\] shootdown vector=[0-9a-fx]+$' "$c" || { echo "FAIL: no shootdown vector registered"; exit 1; }
grep -aqE '^\[TLB\] shootdown test: cpus=4 maps=2 acks=6/6 PASS$' "$c" || { echo "FAIL: shootdown not acked by all 3 APs (twice)"; exit 1; }
aps=$(grep -ac '^\[AP\] sched start cpu=' "$c")
[ "$aps" -eq 3 ] || { echo "FAIL: $aps of 3 APs reached their schedulers after the shootdowns"; exit 1; }
echo "PASS: TLB shootdown acked by all CPUs on smp4 (2 shootdowns, 6 acks), boot continued"
