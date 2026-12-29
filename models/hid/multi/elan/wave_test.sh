#!/usr/bin/env bash
# Claimed wave test (track T): the ELAN touchpad (models/hid/Core/ElanI2c.fs,
# --pad elan, gen_ssdt.py --pad elan, harness/elan_verdict.py, this hook)
# judged by Linux elan_i2c: probe, an s2idle suspend/resume cycle and the
# gesture script through evdev.  q35 with the direct (apic, edge) and GPIO
# (level, wake source) wirings, pc with apic; then the OS driver
# (drivers/input/elan_i2c.fs) on q35 gpio and pc apic.
# Run outputs under models/hid/runs.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd)"
cd "$ROOT"
G=models/hid/runs/wave-elan-$$
mkdir -p "$G"
rc=0
for spec in q35:apic q35:gpio pc:apic; do
    m=${spec%%:*}; w=${spec#*:}
    W="$ROOT/$G/linux-$m-$w"
    WORKDIR="$W" harness/multi/multi.sh --mode linux --machine $m elan:$w >"$W.out" 2>&1 || rc=1
    grep -E '^linux +elan|^MULTI' "$W.out" | sed "s/^/$m $w: /"
done
# OS: the list EFI (drivers/input/elan_i2c.fs + services/input/touchpad.fs), q35 gpio and pc apic
EFI=$(models/hid/osdev/build_efi.sh | tail -n 1)
if [[ -r "$EFI" ]]; then
    for spec in q35:gpio pc:apic; do
        m=${spec%%:*}; w=${spec#*:}
        W="$ROOT/$G/os-$m-$w"
        OS_EFI="$EFI" WORKDIR="$W" harness/multi/multi.sh --mode os --machine $m elan:$w >"$W.out" 2>&1 || rc=1
        grep -E '^os +elan|^MULTI' "$W.out" | sed "s/^/$m $w: /"
    done
else
    echo "wave_test: EFI build failed"; rc=1
fi
echo "rc=$rc" >"$G/result.txt"
exit $rc
