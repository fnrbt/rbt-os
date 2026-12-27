#!/usr/bin/env bash
# Build a native EFI probe from the production OS layers, then check its serial results.
set -euo pipefail
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
B=$ROOT/tools/build/b
probe=$1
want=$2

base=${WORKDIR:-$ROOT/.cache}
mkdir -p "$base"
if [[ -z ${B_PIN_DIR:-} ]]; then
    B_PINS='qemu rbtc osimg nonative' exec "$B" run "$ROOT/scripts/test_rbt_layer.sh" "$@"
fi
source "$ROOT/scripts/hostfiles.sh"
W=$(mktemp -d -p "$base" "layer-$probe.XXXXXX")
fail() { printf 'FAIL: %s (%s)\n' "$*" "$W" >&2; exit 1; }

# Keep the platform/runtime prefix in canonical order, replacing the full OS entry.
awk '{ print } /^os\/proc\.fs([[:space:]]|$)/ { found = 1; exit } END { if (!found) exit 1 }' \
    "$ROOT/os/files.txt" > "$W/files.txt" || fail 'native runtime prefix missing from os/files.txt'
if [[ -f "$ROOT/scripts/rbt_layer_$probe.files" ]]; then
    cat "$ROOT/scripts/rbt_layer_$probe.files" >> "$W/files.txt"
fi
printf '%s\n' scripts/rbt_layer_test.fs "scripts/rbt_layer_$probe.fs" >> "$W/files.txt"
efi=$(B_ROOT="$ROOT" B_EFI_COMPILER=rbt "$B" path efi --files-from "$W/files.txt" | tail -1) || fail 'EFI build failed'
if [[ $probe == mem ]]; then
    python3 -I "$ROOT/scripts/check_mem_codegen.py" "$efi"
fi
mkdir -p "$W/esp/EFI/BOOT"
cp "$efi" "$W/esp/EFI/BOOT/BOOTX64.EFI"

qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
if [[ ! -x $qemu ]]; then
    qemu=$("$B" path qemu | tail -1) || fail 'QEMU build failed'
fi
timeout_seconds=${TIMEOUT:-45}
rc=0
TMPDIR="$W" "$B" vm --tag "layer-$probe" --mem 256 --max "$timeout_seconds" -- \
    timeout --foreground "${timeout_seconds}s" "$qemu" -machine q35,accel=tcg -m 256 -smp 1 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" -device isa-debug-exit,iobase=0xf4,iosize=4 \
    -display none -vga none -monitor none -net none -no-reboot \
    -serial "file:$W/serial.log" > "$W/qemu.log" 2>&1 || rc=$?
if [[ $rc != 33 ]]; then
    tail -20 "$W/qemu.log" >&2
    [[ ! -f $W/serial.log ]] || tail -20 "$W/serial.log" >&2
    fail "native guest did not complete (QEMU status $rc)"
fi
got=$(tr -d '\r' < "$W/serial.log" | sed -n 's/^LAYER //p' | paste -sd ' ' -)
if [[ $got != "$want" ]]; then
    printf 'got:  %s\nwant: %s\n' "$got" "$want" >&2
    fail "$probe check values"
fi
printf '%s PASS\n' "${probe^^}"
rm -rf "$W"
