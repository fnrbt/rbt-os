#!/usr/bin/env bash
# Boot the RBT layer probe and check the UART transcript, including CRLF bytes.
set -euo pipefail
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
B=$ROOT/tools/build/b
if [[ -z ${B_PIN_DIR:-} ]]; then
    B_PINS='qemu rbtc osimg nonative' exec "$B" run "$ROOT/harness/rbt/bare.sh"
fi
source "$ROOT/scripts/hostfiles.sh"
base=${WORKDIR:-$ROOT/.cache}
mkdir -p "$base"
W=$(mktemp -d -p "$base" rbt-bare.XXXXXX)
fail() { printf 'FAIL: %s (%s)\n' "$*" "$W" >&2; exit 1; }

# Use the same production runtime prefix and entry helper as test_rbt_layer.sh.
awk '{ print } /^os\/proc\.fs([[:space:]]|$)/ { found = 1; exit } END { if (!found) exit 1 }' \
    "$ROOT/os/files.txt" > "$W/files.txt" || fail 'native runtime prefix missing from os/files.txt'
printf '%s\n' scripts/rbt_layer_test.fs harness/rbt/bare.fs >> "$W/files.txt"
efi=$(B_ROOT="$ROOT" B_EFI_COMPILER=rbt "$B" path efi --files-from "$W/files.txt" | tail -1) || fail 'EFI build failed'
mkdir -p "$W/esp/EFI/BOOT"
cp "$efi" "$W/esp/EFI/BOOT/BOOTX64.EFI"

qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
if [[ ! -x $qemu ]]; then
    qemu=$("$B" path qemu | tail -1) || fail 'QEMU build failed'
fi
rc=0
TMPDIR="$W" "$B" vm --tag rbt-bare --mem 256 --max "${TIMEOUT:-45}" -- \
    "$qemu" -machine q35,accel=tcg -m 256 -smp 1 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" -device isa-debug-exit,iobase=0xf4,iosize=4 \
    -display none -vga none -monitor none -net none -no-reboot \
    -serial "file:$W/serial.log" > "$W/qemu.log" 2>&1 || rc=$?
if [[ $rc != 33 ]]; then
    tail -20 "$W/qemu.log" >&2
    [[ ! -f $W/serial.log ]] || tail -20 "$W/serial.log" >&2
    fail "native guest did not complete (QEMU status $rc)"
fi

# Skip firmware and early runtime diagnostics, but compare every test byte.
sed -n '/^BARE BEGIN\r$/,$p' "$W/serial.log" > "$W/bare.log"
printf '%s\r\n' 'BARE BEGIN' '1A2' '3CE4' '5...G6' '7I8' '9KMO0' '!' \
    'A' 'B!' 'HI' 'A' 'B' 'OK' 'C' > "$W/expected.log"
diff -u "$W/expected.log" "$W/bare.log" || fail 'bare UART transcript did not match'
printf 'RBT BARE PASS\n'
rm -rf "$W"
