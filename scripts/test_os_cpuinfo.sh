#!/usr/bin/env bash
# Boot the pinned native EFI under QEMU TCG and check BSP CPU inventory.
# Run with B_PINS='efi qemu nonative' tools/build/b run ./scripts/test_os_cpuinfo.sh
set -euo pipefail
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
EFI=${OS_EFI:-${B_PIN_EFI:?run with a pinned native EFI or set OS_EFI}}
QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
WORKDIR=${WORKDIR:-$ROOT/.cache/cpuinfo-$$}
source "$ROOT/scripts/hostfiles.sh"
mkdir -p "$WORKDIR/esp/EFI/BOOT"
cp "$EFI" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"

probe() (
    local label=$1 cpu=$2 identity=$3 svm=$4
    local log=$WORKDIR/$label.serial stderr=$WORKDIR/$label.stderr
    local serial qp line ready=0 deadline remaining
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem 512 --max 90 --tag "cpuinfo $label"
    exec {serial}< <(exec "$QEMU" -machine q35,accel=tcg -m 512 -smp 1 -cpu "$cpu" \
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "format=raw,file=fat:rw:$WORKDIR/esp" \
        -display none -monitor none -serial stdio -no-reboot -net none 2>"$stderr")
    qp=$!
    trap 'kill "$qp" 2>/dev/null || :; wait "$qp" 2>/dev/null || :' EXIT
    : > "$log"
    deadline=$((SECONDS + 30))
    while (( (remaining = deadline - SECONDS) > 0 )) && IFS= read -r -t "$remaining" -u "$serial" line; do
        line=${line//$'\r'/}
        printf '%s\n' "$line" >> "$log"
        case "$line" in
            *'[PANIC]'*|*'KERNEL PANIC'*) break ;;
            *'[RBT] Ready.'*) ready=1; break ;;
        esac
    done
    if ((!ready)); then
        tail -15 "$stderr" "$log" >&2
        echo "FAIL: $label did not reach [RBT] Ready." >&2
        exit 1
    fi
    if ! grep -aFx "[CPU] $identity" "$log" ||
       ! grep -aEx "\[CPU\] features svm=$svm mwaitx=[01] hwpstate=[01] cpb=[01] cppc=[01] hwp=0 aperf=[01] p0-mhz=0 tsc-at-p0=0" "$log"; then
        grep -aF '[CPU]' "$log" >&2 || :
        echo "FAIL: $label CPU inventory (log $log)" >&2
        exit 1
    fi
)

# Specify stepping and brand explicitly so the claim is independent of QEMU model
# revisions. The full 48-byte EPYC brand exercises all three extended leaves.
brand=0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijkl
probe epyc "EPYC-v4,stepping=2,svm=on,model-id=$brand" \
    "vendor=AuthenticAMD family=0x0000000000000017 model=0x0000000000000001 stepping=2 amd=Zen/Zen2 brand=\"$brand\"" 1
probe opteron 'Opteron_G5-v1,stepping=1,svm=off,model-id=Probe Opteron' \
    'vendor=AuthenticAMD family=0x0000000000000015 model=0x0000000000000002 stepping=1 amd=other brand="Probe Opteron"' 0
probe intel 'Skylake-Client-v4,stepping=3,model-id=Probe Skylake' \
    'vendor=GenuineIntel family=0x0000000000000006 model=0x000000000000005e stepping=3 brand="Probe Skylake"' 0
echo 'PASS: native CPU inventory on QEMU EPYC, Opteron and Skylake'
