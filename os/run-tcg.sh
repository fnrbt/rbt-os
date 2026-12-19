#!/bin/bash
# Boot fsc OS via UEFI on QEMU TCG (no KVM — full SVM emulation)
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
source "$SCRIPT_DIR/../scripts/interactive_efi.sh"
source "$SCRIPT_DIR/../scripts/hostfiles.sh"   # pinned OVMF (b run)
OVMF="$OVMF_CODE"
DISK="$SCRIPT_DIR/disk.img"

stage_interactive_efi "$SCRIPT_DIR/.."

if [ ! -f "$DISK" ]; then
    dd if=/dev/zero of="$DISK" bs=1M count=32 2>/dev/null
fi

echo "Booting fsc OS (TCG mode — SVM emulated)..."
echo "---"

"$SCRIPT_DIR/../tools/build/b" vm -- qemu-system-x86_64 \
    -cpu Opteron_G5,+svm \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$ESP_DIR" \
    -drive file="$DISK",if=none,id=blk0,format=raw \
    -device virtio-blk-pci,drive=blk0 \
    -smp 1 \
    -m 512 \
    -nographic \
    -serial mon:stdio \
    -no-reboot
