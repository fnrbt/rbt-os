#!/usr/bin/env bash
# Exercise interrupted checkpoint replay at journal wrap and bitmap exhaustion on QEMU.
# usage: test_jfs_recovery.sh [EFI]  (default: B_PIN_EFI, then b path efi)
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
S="$ROOT/scripts/storage"
mkdir -p "${WORKDIR:-$ROOT/.cache/storage-test}"
WORK=$(mktemp -d "${WORKDIR:-$ROOT/.cache/storage-test}/jfs-recovery.XXXXXXXX")
EFI="${1:-${B_PIN_EFI:-}}"
[[ -n "$EFI" ]] || EFI="$("$ROOT/tools/build/b" path efi | tail -1)"
[[ -s "$EFI" ]] || { echo 'FAIL: no EFI'; exit 1; }
cp "$EFI" "$WORK/os.efi"
EFI="$WORK/os.efi"
sha256sum "$EFI"
for scenario in recovery full nearfull mkfs; do
    dir="$WORK/$scenario"
    mkdir -p "$dir"
    img="$dir/disk.img"
    bash "$S/mkimg.sh" "$img" 512 jfs "$EFI" >/dev/null
    if [[ "$scenario" != mkfs ]]; then
        python3 -I "$S/jfs_recovery.py" seed "$img" "$scenario"
    fi
    NVME="$img" bash "$S/run_qemu.sh" "$EFI" "$dir" 600 >"$dir/run.log" 2>&1
    if ! python3 -I "$S/verify.py" "$img" "$dir/serial.txt" "$EFI" --jfs "$scenario" >"$dir/verify.txt" 2>&1; then
        echo "FAIL: $scenario (see $dir/serial.txt and $dir/verify.txt)"
        cat "$dir/verify.txt"
        exit 1
    fi
    rm -rf "$img" "$img.parts"
    echo "PASS: JFS $scenario"
done
WORKDIR="$WORK" OS_EFI="$EFI" bash "$S/test_jfs_fault.sh"
echo 'PASS: JFS wrap recovery, bitmap exhaustion, mkfs, failed checkpoint and cold restart'
