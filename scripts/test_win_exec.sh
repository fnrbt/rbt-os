#!/usr/bin/env bash
# WORKDIR=/writable/scratch B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_win_exec.sh
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
: "${B_PIN_DIR:?run under tools/build/b run with pinned efi and qemu}"
: "${B_PIN_EFI:?missing pinned EFI}"
: "${WORKDIR:?set WORKDIR to a writable scratch directory}"
source "$ROOT/scripts/hostfiles.sh"

mkdir -p "$WORKDIR/esp/EFI/BOOT"
W=$(cd "$WORKDIR" && pwd)
install -m 0644 "$B_PIN_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
seconds=${TIMEOUT:-120}
memory=${MEMORY:-512}
smp=${SMP:-2}

# q35's built-in relative PS/2 mouse feeds the native compositor; do not
# select an absolute QEMU tablet. TCG needs neither KVM nor a nested guest.
exec env B_KVM=0 "$ROOT/tools/build/b" vm --weight "$smp" --mem "$memory" --max "$seconds" --tag win-exec -- \
    python3 -I "$ROOT/scripts/win_exec_check.py" "$W" "$seconds" \
    "$qemu" -machine q35,accel=tcg -m "$memory" -smp "$smp" \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive format=raw,file=fat:rw:esp \
    -display none -vga none -device virtio-gpu-pci,xres=1600,yres=900 \
    -nic none -monitor none -serial file:serial.log -no-reboot \
    -qmp unix:qmp.sock,server=on,wait=off -fw_cfg name=opt/fsc/win-probe,string=1
