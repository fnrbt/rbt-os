#!/usr/bin/env bash
# Run the native heap benchmark in an explicitly selected, already-built EFI.
set -uo pipefail
R=$(cd "$(dirname "$0")/.." && pwd)
EFI=${OS_EFI:-${1:-}}
[[ -n "$EFI" && -s "$EFI" ]] || { echo 'FAIL: supply OS_EFI or an EFI argument'; exit 2; }
EFI=$(realpath "$EFI")
W=${WORKDIR:?set WORKDIR to a unique absolute directory}
mkdir -p "$W"
W=$(realpath "$W")
"$R/tools/build/b" vm hold --pid "$BASHPID" --mem 1024 --max "${HEAP_TIMEOUT:-180}" --tag rbt-heap || exit $?
source "$R/scripts/hostfiles.sh"
QEMU=${QEMU_BIN:-$R/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
mkdir -p "$W/esp/EFI/BOOT"
cp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
printf 'EFI '; sha256sum "$EFI"
cmp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI" || exit 1
L="$W/serial.log"; : > "$L"
"$QEMU" -machine q35 -m 1024 -smp 1 -display none -vga none -monitor none -no-reboot -net none \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" -serial "file:$L" \
    -fw_cfg name=opt/fsc/mbench,string=1 >"$W/qemu.log" 2>&1 &
p=$!
trap 'kill "$p" 2>/dev/null || :; wait "$p" 2>/dev/null || :' EXIT
end=$((SECONDS + ${HEAP_TIMEOUT:-180}))
while (( SECONDS < end )); do
    if grep -aqE 'KERNEL PANIC|\[PANIC\]|\[MB\] native heap .*FAIL' "$L"; then
        echo "FAIL: panic or heap test failure ($L)"; exit 1
    fi
    if grep -aq '\[MB\] native heap done' "$L"; then
        grep -a '\[MB\] native heap' "$L"
        grep -aqE '\[MB\] native heap budget-before=0x[[:xdigit:]]+ budget-high=0x[[:xdigit:]]+ budget-low=0x[[:xdigit:]]+ capacity=0x[[:xdigit:]]+' "$L" || exit 1
        grep -aqE '\[MB\] native heap .* OK' "$L" || exit 1
        echo "PASS: native heap ($L)"; exit 0
    fi
    if ! kill -0 "$p" 2>/dev/null; then echo "FAIL: QEMU exited ($W/qemu.log)"; exit 1; fi
    sleep 1
done
echo "FAIL: timed out ($L)"; exit 1
