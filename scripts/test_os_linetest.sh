#!/usr/bin/env bash
# Claimed test (track Z): line-atomic console on -smp 4. fw_cfg
# opt/fsc/linetest=N spawns 2N procs that build lines from pieces with busy
# waits in between (harness/probes/linetest.fs) while ring-3 hello prints A/B/C and its
# heartbeat dots. Every [LT..] line must arrive whole and alone:
#   [LTi] n=<k> a=i b=i c=i end
# and no line may hold a piece of another proc's output (an [LT, [SCHED],
# [LINETEST] tag anywhere but at the line start, or dots/letters glued in
# front of a tag).
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
N=${N:-3}
W="$ROOT/models/gpu/runs/test-os-linetest-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-150} SMP=4 MACHINE=q35 MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/linetest,string=$N" \
  SEED_STATE=$ROOT/models/gpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
tr -d '\r' < "$log" | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' > "$W/clean.log"
c=$W/clean.log
if grep -aq "KERNEL PANIC" "$c"; then grep -a -A10 "KERNEL PANIC" "$c" | head -12; echo "FAIL: panic"; exit 1; fi
grep -aq "\[SMP\] 4 CPUs online" "$c" || { echo "FAIL: not 4 CPUs"; exit 1; }
procs=$((N * 2))
done_n=$(grep -ac '^\[LINETEST\] proc [0-9]* done$' "$c")
[ "$done_n" -eq "$procs" ] || { echo "FAIL: $done_n of $procs linetest procs finished"; exit 1; }
total=$(grep -ac '\[LT[0-9]' "$c")
good=$(grep -acE '^\[LT([0-9])\] n=[0-9]+ a=\1 b=\1 c=\1 end$' "$c")
want=$((procs * 40))
bad=$(grep -aE '\[LT[0-9]' "$c" | grep -avE '^\[LT([0-9])\] n=[0-9]+ a=\1 b=\1 c=\1 end$' | head -5)
glued=$(grep -aE '.\[(LT[0-9]|SCHED\]|LINETEST\]|SMP\]|HEAP\])' "$c" | head -5)
echo "linetest: $good whole [LT] lines of $want, $total lines with an [LT tag"
if [ -n "$bad" ]; then echo "FAIL: broken [LT] lines:"; echo "$bad"; exit 1; fi
if [ -n "$glued" ]; then echo "FAIL: a tag not at the line start (glued output):"; echo "$glued"; exit 1; fi
[ "$good" -eq "$want" ] || { echo "FAIL: expected $want whole lines"; exit 1; }
# ring-3 heartbeat dots (newer ring-3 hello builds print '.' without a
# newline while sleeping): informational here; the smp4 soak requires them.
dots=$(grep -a -o '\.\.\.\.\.' "$c" | wc -l)
echo "ring-3 heartbeat: $dots runs of 5 dots"
echo "PASS: line-atomic console, $procs procs x 40 lines on smp4"
