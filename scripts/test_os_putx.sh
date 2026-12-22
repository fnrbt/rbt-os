#!/usr/bin/env bash
# Claimed test (track Z): putx/putx32/putx16/putx8 print without a per-call
# digit table (PID 0's heap never collects, so an array literal leaked on
# every hex print). Static check: no array literal or mutable in the putx*
# bodies. Boot check (smp1): the boot lines that print hex are well formed:
# Check the actual trampoline address, ACPI LAPIC base and firmware pointers.
set -u
ROOT=${ROOT:-$(pwd)}   # run from the repo root
body=$(awk '/^let putxDigit /,/^let nl \(\)/' "$ROOT/os/base.fs")
[ -n "$body" ] || { echo "FAIL: putx block not found in os/base.fs"; exit 1; }
if printf '%s\n' "$body" | grep -qE '\[\||let mutable'; then
  echo "FAIL: putx* allocates (array literal or mutable local):"
  printf '%s\n' "$body" | grep -nE '\[\||let mutable'; exit 1
fi
W="$ROOT/models/gpu/runs/test-os-putx-$$"
rm -rf "$W"; mkdir -p "$W"
WORKDIR=$W SMP=1 OS_KVM_WHERE=local bash "$ROOT/scripts/os_kvm.sh" || exit 1
log=$W/serial.log
grep -aE '^\[SMP\] trampoline=0x0000[0-9a-f]{4} uefi-type=' "$log" ||
    { echo 'FAIL: malformed 32-bit trampoline address'; exit 1; }
grep -aE '^\[ACPI\] cpus=1 lapic=0x00000000fee00000 ioapic=0x[0-9a-f]{16} ecam=0x[0-9a-f]{16} .*pmtmr=[0-9a-f]{4}[^0-9a-f]?$' "$log" ||
    { echo 'FAIL: malformed APIC, ECAM or PM timer'; exit 1; }
echo "PASS: putx* allocation-free, boot hex lines well formed"
