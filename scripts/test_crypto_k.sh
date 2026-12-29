#!/usr/bin/env bash
# Claimed test (track WF): exercise the actual crypto*K wrappers in a native
# RBT EFI, including RFC 4231 case 2, typed/raw agreement, and RDRAND.
set -euo pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
B="$R/tools/build/b"
if [[ -z ${B_PIN_DIR:-} ]]; then
    exec env B_PINS='qemu rbtc osimg nonative' "$B" run "$R/scripts/test_crypto_k.sh"
fi

mkdir -p "$R/.cache"
W=$(mktemp -d "$R/.cache/cryptok.XXXXXX")
trap 'rm -rf "$W"' EXIT
cd "$R"
# Keep the canonical compile order through lib/crypto/crypto.fs, then supply our entry.
awk '{print} $1 == "lib/crypto/crypto.fs" {exit}' os/files.txt > "$W/files.txt"
echo scripts/crypto_k_main.fs >> "$W/files.txt"
EFI=$(B_ROOT="$R" B_EFI_COMPILER=rbt "$B" path efi --files-from "$W/files.txt")
mkdir -p "$W/esp/EFI/BOOT"
cp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
source "$R/scripts/hostfiles.sh"
QEMU=${QEMU_BIN:-$R/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
limit=${TIMEOUT:-30}
rc=0
# Time only the VM, not pin/build or slot acquisition. -cpu max exposes RDRAND.
"$B" vm --mem 256 --max "$limit" --tag crypto-k -- timeout "$limit" "$QEMU" \
    -machine q35 -m 256 -smp 1 -cpu max \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -device isa-debug-exit,iobase=0xf4,iosize=4 \
    -display none -vga none -monitor none -no-reboot -net none \
    -serial "file:$W/serial.log" > "$W/qemu.log" 2>&1 || rc=$?

got=$(tr -d '\r' < "$W/serial.log" | grep -aE '^[A-H] -?[0-9]+$' | tr '\n' ' ' || true)
# RFC 4231: 0x5bdcc146 = 1541194054; last byte 0x43 = 67.
want='A 32 B 1541194054 C 67 D 32 E 1 F 0 G 1 H 1 '
printf 'got:  %s\nwant: %s\n' "$got" "$want"
if [[ $rc -eq 1 && "$got" == "$want" ]]; then
    echo 'CRYPTO_K PASS'
else
    tail -15 "$W/qemu.log" "$W/serial.log" >&2
    echo "CRYPTO_K FAIL (QEMU rc=$rc)" >&2
    exit 1
fi
