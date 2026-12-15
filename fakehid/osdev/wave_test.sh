#!/usr/bin/env bash
# Claimed wave test (track T): the touchpad OS driver (os/acpi_scan, lpss_i2c,
# pch_gpio, i2c_hid; input events through os/input.fs rings) as listed in
# os/files.txt and started by os/kernel.fs.  Builds the EFI from the list,
# then multi --mode os touchpad on q35 (gpio and apic interrupt wiring) and
# pc (gpio).  Run outputs under fakehid/runs; never uses /tmp.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
G=fakehid/runs/wave-tp-$$
mkdir -p "$G"
EFI=$(fakehid/osdev/build_efi.sh | tail -n 1)
[[ -r "$EFI" ]] || { echo "wave_test: EFI build failed"; exit 1; }
rc=0
for spec in "q35 touchpad:gpio" "q35 touchpad:apic" "pc touchpad:gpio"; do
    set -- $spec
    W="$ROOT/$G/run-$1-${2#touchpad:}"
    OS_EFI="$EFI" WORKDIR="$W" harness/multi/multi.sh --mode os --machine "$1" "$2" >"$W.out" 2>&1 || rc=1
    grep -E '^os +touchpad|^MULTI' "$W.out"
done
echo "rc=$rc" >"$G/result.txt"
exit $rc
