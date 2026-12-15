#!/usr/bin/env bash
# Claimed wave test (track T): the ACPI EC model + hook (fakehid/Core/Ec.fs,
# fakehid/NativeEc, fakehid/harness/ec*, fakehid/multi/ec) and the OS EC
# driver os/ec.fs (in os/files.txt, started by os/kernel.fs).  Linux: multi
# --mode linux ec on q35 and pc.  OS: the EFI from the list, multi --mode os
# ec on q35 and pc.  Run outputs under fakehid/runs.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$ROOT"
G=fakehid/runs/wave-ec-$$
mkdir -p "$G"
rc=0
for m in q35 pc; do
    W="$ROOT/$G/linux-$m"
    WORKDIR="$W" harness/multi/multi.sh --mode linux --machine $m ec >"$W.out" 2>&1 || rc=1
    grep -E '^linux +ec|^MULTI' "$W.out"
done
EFI=$(fakehid/osdev/build_efi.sh | tail -n 1)
if [[ -r "$EFI" ]]; then
    for m in q35 pc; do
        W="$ROOT/$G/os-$m"
        OS_EFI="$EFI" WORKDIR="$W" harness/multi/multi.sh --mode os --machine $m ec >"$W.out" 2>&1 || rc=1
        grep -E '^os +ec|^MULTI' "$W.out"
    done
else
    echo "wave_test: EFI build failed"; rc=1
fi
echo "rc=$rc" >"$G/result.txt"
exit $rc
