#!/usr/bin/env bash
# Claimed test (track Z): putx/putx32/putx16/putx8 print without a per-call
# digit table (PID 0's heap never collects, so an array literal leaked on
# every hex print). Static check: no array literal or mutable in the putx*
# bodies. Boot check (smp1): the boot lines that print hex are well formed:
#   [LAPIC] Init base=0x<8 hex> firmware-base=0x<16 hex>
#   [PANIC] area=0x<8> stack top=0x<8> ctx=0x<8> gc-trampoline=0x<16> code-base=0x<16>
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
body=$(awk '/^let putxDigit /,/^let nl \(\)/' "$ROOT/os/base.fs")
[ -n "$body" ] || { echo "FAIL: putx block not found in os/base.fs"; exit 1; }
if printf '%s\n' "$body" | grep -qE '\[\||let mutable'; then
  echo "FAIL: putx* allocates (array literal or mutable local):"
  printf '%s\n' "$body" | grep -nE '\[\||let mutable'; exit 1
fi
W="$ROOT/fakegpu/runs/test-os-putx-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W BACKEND_MODE=inqemu TRACE=0 TIMEOUT=${TIMEOUT:-120} SMP=1 MACHINE=q35 MEMORY=2048 \
  SEED_STATE=$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json \
  bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" > "$W/run.out" 2>&1 || true
log=$W/fsc-fakegpu-vfio-qemu.log
if [ ! -s "$log" ]; then tail -5 "$W/run.out"; echo "FAIL: no OS log"; exit 1; fi
tr -d '\r' < "$log" | sed 's/\x1b\[[0-9;]*[a-zA-Z]//g' > "$W/clean.log"
c=$W/clean.log
if grep -aq "KERNEL PANIC" "$c"; then grep -a -A10 "KERNEL PANIC" "$c" | head -12; echo "FAIL: panic"; exit 1; fi
h8='0x[0-9a-f]{8}'; h16='0x[0-9a-f]{16}'
grep -aqE "^\[LAPIC\] Init base=$h8 firmware-base=$h16 " "$c" \
  || { grep -a '^\[LAPIC\] Init' "$c" | head -2; echo "FAIL: [LAPIC] hex line malformed"; exit 1; }
grep -aqE "^\[PANIC\] area=$h8 stack top=$h8 ctx=$h8 gc-trampoline=$h16 code-base=$h16$" "$c" \
  || { grep -a '^\[PANIC\] area' "$c" | head -2; echo "FAIL: [PANIC] hex line malformed"; exit 1; }
grep -aqE "^\[LAPIC\] Init base=0xfee00000 " "$c" || { echo "FAIL: LAPIC base is not 0xfee00000"; exit 1; }
grep -aE "^\[(LAPIC\] Init|PANIC\] area)" "$c" | head -2
echo "PASS: putx* allocation-free, boot hex lines well formed"
