#!/usr/bin/env bash
# Claimed test (track L): sync with a waking Wrap at -smp 4. fw_cfg
# opt/fsc/syncwrap=2: two producer -> consumer -> sink chains; the consumer
# blocks in sync on Wrap(Recv a, fun v -> ringTryWriteWake b v). syncBlock's
# double-check used to run trySync (so the Wrap, which takes schedLock to
# wake the sink) under schedLock: the CPU deadlocked on itself and all others
# piled up behind it. Now the double-check is a pure probe (evtReady), and a
# CPU re-taking a spinlock it holds panics ("spinlock self-deadlock") instead
# of hanging. Requires the [SYNCWRAP] heartbeat to reach SW_S/2 seconds with
# forwarded messages, and no panic.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
SW_S=${SW_S:-90}
W="$ROOT/fakegpu/runs/test-os-sync-wrap-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=$((SW_S + 60)) SMP=4 MACHINE=q35 MEMORY=2048 \
  FW_CFG="name=opt/fsc/syncwrap,string=2" \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
if grep -aq "KERNEL PANIC" "$log"; then grep -a -A10 "KERNEL PANIC" "$log" | clean | head -12; echo "FAIL: panic"; exit 1; fi
grep -aq "\[SMP\] 4 CPUs online" "$log" || { echo "FAIL: missing [SMP] 4 CPUs online"; exit 1; }
grep -aq "\[SYNCWRAP\] pairs=2" "$log" || { echo "FAIL: syncwrap hook not started"; exit 1; }
last=$(grep -a "\[SYNCWRAP\] t=" "$log" | clean | tail -1)
echo "$last"
t=$(echo "$last" | sed -n 's/.*t=\([0-9]*\)s.*/\1/p')
f=$(echo "$last" | sed -n 's/.*fwd=\([0-9]*\).*/\1/p')
if [ -z "$t" ] || [ "$t" -lt $((SW_S / 2)) ]; then echo "FAIL: heartbeat stopped (last t=${t:-none})"; exit 1; fi
if [ -z "$f" ] || [ "$f" -lt 1000 ]; then echo "FAIL: too few forwarded messages (fwd=${f:-none})"; exit 1; fi
echo "PASS: smp4 sync+waking Wrap ${t}s fwd=$f"
rm -rf "$W"
