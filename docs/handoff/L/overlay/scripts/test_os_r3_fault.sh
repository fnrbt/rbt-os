#!/usr/bin/env bash
# Claimed test (track L): a CPU exception in an isolated (ring-3) proc kills
# only that proc, gives all its pages back, and ring 3 can't touch kernel
# memory. fw_cfg opt/fsc/r3fault=<rounds> runs 2 ring-3 counter procs (+ the
# "[R3] round=" monitor) while a native proc starts faulting procs one at a
# time, kinds 1..8 per round: 1 read kernel low memory (PML4[0], supervisor-
# only in the user page table), 2 read the unmapped 0x100_0000_0000, 3 HLT
# (#GP), 4 UD2 (#UD), 5 divide by zero (#DE), 6 jump into kernel code (#PF),
# 7 write its own code (#PF: code is mapped read-only), 8 execute its stack
# (#PF: user data/stack are no-execute).
# Each prints "F<kind>" first; "S<kind>" would mean it survived. Pass: no
# panic, no "S", every kill has the expected vector, every reclaim returned
# the same page count, the free page count is flat across rounds (no leak),
# and both counter procs kept running through the churn.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
SMP=${SMP:-1}
ROUNDS=${ROUNDS:-4}
W="$ROOT/fakegpu/runs/test-os-r3-fault-$SMP-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-180} SMP=$SMP MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/r3fault,string=$ROUNDS ${QEMU_EXTRA_ADD:-}" \
  DONE_RE="\\[R3F\\] round=$ROUNDS |KERNEL PANIC" \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
tr -d '\r' < "$log" | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' > "$W/serial.txt"
if grep -aq "KERNEL PANIC" "$W/serial.txt"; then grep -a -A12 "KERNEL PANIC" "$W/serial.txt" | head -14; echo "FAIL: panic"; exit 1; fi
grep -a "hardening\|killed:\|\[R3F\]" "$W/serial.txt" | head -8
python3 - "$W/serial.txt" "$ROUNDS" <<'PY'
import re, sys
path, rounds = sys.argv[1], int(sys.argv[2])
txt = open(path, errors='replace').read()
expect = {1: 14, 2: 14, 3: 13, 4: 6, 5: 0, 6: 14, 7: 14, 8: 14}
nk = len(expect)
bad = []
surv = re.findall(r'(?m)(?<![A-Za-z])S([1-8])$', txt)
if surv: bad.append("a faulting proc survived: kinds " + ",".join(surv))
kinds = [int(k) for k in re.findall(r'(?m)(?<![A-Za-z])F([1-8])$', txt)]
kills = [int(v) for v in re.findall(r'killed: vector=(\d+)', txt)]
recl = [int(n) for n in re.findall(r'reclaimed pages=(\d+)', txt)]
free = [int(f) for f in re.findall(r'\[R3F\] round=\d+ free=(\d+)', txt)]
if len(free) < rounds: bad.append("only %d of %d rounds" % (len(free), rounds))
if len(kills) < nk * rounds or len(kinds) < nk * rounds: bad.append("kills=%d starts=%d (want %d)" % (len(kills), len(kinds), nk * rounds))
for k, v in zip(kinds, kills):
    if expect[k] != v: bad.append("kind %d killed with vector %d (want %d)" % (k, v, expect[k])); break
if recl and len(set(recl)) != 1: bad.append("reclaim counts differ: %s" % sorted(set(recl)))
# round 1 warms up (first host proc slots, cached stacks): compare 2..last
if len(free) >= 3 and free[-1] < free[1] - 8: bad.append("free pages fell: %s" % free)
rows = [[int(x) for x in m.split()] for m in re.findall(r'\[R3\] round=\d+ d=((?: -?\d+)+)', txt)]
rows = [r for r in rows[2:] if len(r) == 2]
if len(rows) < 2 or min(sum(r[0] for r in rows), sum(r[1] for r in rows)) <= 0: bad.append("counter procs stalled")
print("kills=%d reclaim=%s free=%s monitor rounds=%d" % (len(kills), sorted(set(recl)), free, len(rows)))
if bad: print("FAIL: " + "; ".join(bad)); sys.exit(1)
print("PASS: %d ring-3 faults killed + reclaimed, kernel memory unreachable" % len(kills))
PY
rc=$?
[ $rc -eq 0 ] && rm -rf "$W"
exit $rc
