#!/usr/bin/env bash
# Claimed wave test (track T): the ACPI EC model + hook (models/hid/Core/Ec.fs,
# models/hid/NativeEc, models/hid/harness/ec*, models/hid/multi/ec) and the OS EC
# driver drivers/platform/ec.fs.  Test Linux and the OS on q35 and pc.  Set OS_EFI to
# exercise a prebuilt image, and WORKDIR to select the run directory.
set -uo pipefail
if [[ -n ${B_PIN_DIR:-} ]]; then
    ROOT="$B_PIN_DIR/root"
else
    ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd)"
fi
G=$(realpath -m "${WORKDIR:-$ROOT/models/hid/runs/wave-ec-$$}") || exit 1
EFI=${OS_EFI:-${B_PIN_EFI:-}}
if [[ -n $EFI ]]; then
    EFI=$(realpath -e "$EFI") || exit 1
    if [[ ! -s $EFI || ! -f $EFI ]]; then
        echo "wave_test: invalid EFI: $EFI" >&2
        exit 1
    fi
    export B_PINS="${B_PINS:-so qemu}"
fi
cd "$ROOT" || exit 1
mkdir -p "$G" || exit 1
rc=0
run_ec() {
    local mode=$1 machine=$2 work="$G/$1-$2"
    OS_EFI="$EFI" WORKDIR="$work" harness/multi/multi.sh --mode "$mode" --require-all --machine "$machine" ec >"$work.out" 2>&1 || rc=1
    grep -E "^$mode +ec|^MULTI" "$work.out"
}

for m in q35 pc; do run_ec linux "$m"; done
if [[ -z $EFI ]]; then
    EFI=$(models/hid/osdev/build_efi.sh | tail -n 1) || EFI=
fi
if [[ -s $EFI ]]; then
    for m in q35 pc; do run_ec os "$m"; done
else
    echo "wave_test: EFI build failed" >&2
    rc=1
fi
echo "rc=$rc" >"$G/result.txt"
exit "$rc"
