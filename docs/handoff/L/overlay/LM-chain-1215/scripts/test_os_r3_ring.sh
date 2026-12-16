#!/usr/bin/env bash
# Claimed test (track L): an isolated (ring-3) proc spawned from an ELF in a
# page buffer, handed two rings as handles 0/1, talks to a native service
# through them. fw_cfg opt/fsc/r3ring: the echo service sends back 3v for
# each request v (1..1000); the ring-3 client checks every reply and that an
# unset (7) and an out-of-range (200) handle read as -1, then prints "D".
# Pass: "[R3R] echo done n=1000", the client's "D", no "E"/"B", no panic.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
SMP=${SMP:-1}
W="$ROOT/fakegpu/runs/test-os-r3-ring-$SMP-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-150} SMP=$SMP MEMORY=2048 \
  QEMU_EXTRA="-fw_cfg name=opt/fsc/r3ring,string=1 ${QEMU_EXTRA_ADD:-}" \
  DONE_RE="\\[R3R\\] echo done|KERNEL PANIC" \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
tr -d '\r' < "$log" | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' > "$W/serial.txt"
if grep -aq "KERNEL PANIC" "$W/serial.txt"; then grep -a -A12 "KERNEL PANIC" "$W/serial.txt" | head -14; echo "FAIL: panic"; exit 1; fi
grep -a "\[R3R\]" "$W/serial.txt"
rc=0
grep -aq "\[R3R\] echo done n=1000$" "$W/serial.txt" || { echo "FAIL: echo did not complete 1000 round trips"; rc=1; }
grep -aqE '(^|[^A-Za-z])D$' "$W/serial.txt" || { echo "FAIL: client did not print D"; rc=1; }
if grep -aqE '(^|[^A-Za-z])[EB]$' "$W/serial.txt"; then echo "FAIL: client saw a wrong reply (E) or an unrefused bad handle (B)"; rc=1; fi
[ $rc -eq 0 ] && { echo "PASS: ring-3 proc spawned from an ELF buffer, 1000 echoes over handed-off rings, bad handles refused"; rm -rf "$W"; }
exit $rc
