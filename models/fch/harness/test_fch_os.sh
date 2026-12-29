#!/usr/bin/env bash
# Claimed test (track T): the fsc OS touchpad path on the AMD FCH model
# (drivers/platform/amd_fch.fs: AMDI0010 DesignWare I2C as an ACPI platform device +
# AMDI0030 GPIO interrupt; lpss_i2c.fs DW core; i2c_hid.fs PTP).  OS mode of
# the amdfch hook: picasso (touchpad on I2C3) on q35, cezanne (I2C1) on pc,
# real DSDT interrupt layout; every gesture frame through the OS input rings,
# no model HWLINT.  Run outputs under models/hid/runs.
set -u
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$ROOT"
G=models/hid/runs/test-fch-os-$$
mkdir -p "$G"
EFI=$(models/hid/osdev/build_efi.sh | tail -n 1)
[[ -r "$EFI" ]] || { echo "FAIL: OS EFI build"; exit 1; }
rc=0
for run in picasso:q35 cezanne:pc; do
    prof=${run%%:*}; mach=${run##*:}
    W="$ROOT/$G/os-$prof-$mach"
    OS_EFI="$EFI" WORKDIR="$W" bash harness/multi/multi.sh --mode os --machine "$mach" "amdfch:$prof" >"$W.out" 2>&1
    r=$?
    echo "== $prof on $mach: $(grep -E '^os +amdfch|amdfch OS' "$W.out" | tail -1)"
    [[ -f "$W/os/amdfch/os-verdict.txt" ]] && grep -E '^[a-z0-9-]+ +FAIL' "$W/os/amdfch/os-verdict.txt" | cut -c1-300
    [[ $r = 0 ]] || { rc=1; tail -5 "$W.out"; }
done
[[ $rc = 0 ]] && echo "PASS: fsc OS touchpad on AMD FCH (picasso q35 + cezanne pc)"
exit $rc
