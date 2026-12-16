#!/usr/bin/env bash
# Claimed test (track L): N isolated (ring-3) procs run concurrently with
# fair progress. fw_cfg opt/fsc/r3multi=4 starts 4 ring-3 counter procs
# (each spins incrementing a counter in its own IPC page; no syscalls, so
# only the timer preempts them) plus a native monitor printing every second
# "[R3] round=<r> d= <delta0> <delta1> <delta2> <delta3>". Pass: every proc
# advances, and over the measured rounds the slowest proc got at least half
# the mean (SMP=1 or 4).
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
N=${N:-4}
SMP=${SMP:-1}
ROUNDS=${ROUNDS:-8}
W="$ROOT/fakegpu/runs/test-os-r3-multi-$SMP-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-150} SMP=$SMP MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/r3multi,string=$N ${QEMU_EXTRA_ADD:-}" \
  DONE_RE="\\[R3\\] round=$((ROUNDS + 2)) |KERNEL PANIC" \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
clean() { tr -d '\r' | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g'; }
clean < "$log" > "$W/serial.txt"
if grep -aq "KERNEL PANIC" "$W/serial.txt"; then grep -a -A12 "KERNEL PANIC" "$W/serial.txt" | head -14; echo "FAIL: panic"; exit 1; fi
grep -a "\[R3\] round=" "$W/serial.txt" | tail -3
python3 - "$W/serial.txt" "$N" "$ROUNDS" <<'PY'
import re, sys
path, n, rounds = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
rows = []
for line in open(path, errors='replace'):
    m = re.search(r'\[R3\] round=(\d+) d=((?: -?\d+)+)', line)
    if m: rows.append((int(m.group(1)), [int(x) for x in m.group(2).split()]))
rows = [r for r in rows if r[0] >= 3 and len(r[1]) == n]   # skip boot rounds
if len(rows) < rounds:
    print("FAIL: only %d measured rounds (need %d)" % (len(rows), rounds)); sys.exit(1)
tot = [sum(r[1][i] for r in rows) for i in range(n)]
mean = sum(tot) / n
print("totals over %d rounds: %s (min/mean %.2f)" % (len(rows), tot, min(tot) / mean if mean else 0))
if min(tot) <= 0: print("FAIL: a proc made no progress"); sys.exit(1)
if min(tot) < mean / 2: print("FAIL: unfair (slowest < half the mean)"); sys.exit(1)
print("PASS: %d ring-3 procs, fair progress" % n)
PY
rc=$?
[ $rc -eq 0 ] && rm -rf "$W"
exit $rc
