#!/bin/bash
# Boot the fsc OS kernel via UEFI on QEMU with KVM (for VMX testing)
# Requires: host with VT-x/AMD-V, nested virt enabled
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
ESP_DIR="$SCRIPT_DIR/esp"
source "$SCRIPT_DIR/../scripts/hostfiles.sh"   # pinned OVMF (b run)
OVMF="$OVMF_CODE"
DISK="$SCRIPT_DIR/disk.img"
SCSI_DISK="$SCRIPT_DIR/scsi_disk.img"
USB_DISK="$SCRIPT_DIR/usb_disk.img"

if [ ! -f "$ESP_DIR/EFI/BOOT/BOOTX64.EFI" ]; then
    echo "Error: BOOTX64.EFI not found."
    exit 1
fi

# Create disk images if needed
if [ ! -f "$DISK" ]; then
    dd if=/dev/zero of="$DISK" bs=1M count=8 2>/dev/null
    mkfs.fat -F 16 "$DISK" >/dev/null 2>&1
fi
if [ ! -f "$SCSI_DISK" ]; then
    dd if=/dev/zero of="$SCSI_DISK" bs=1M count=34 2>/dev/null
    mkfs.fat -F 32 -s 1 "$SCSI_DISK" >/dev/null 2>&1
fi
if [ ! -f "$USB_DISK" ]; then
    dd if=/dev/zero of="$USB_DISK" bs=1M count=34 2>/dev/null
fi

echo "Booting fsc OS with KVM (VMX enabled)..."
echo "Press Ctrl-A X to exit QEMU"
echo "---"

qemu-system-x86_64 \
    -enable-kvm \
    -cpu host \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$ESP_DIR" \
    -drive file="$DISK",if=none,id=blk0,format=raw \
    -device virtio-blk-pci,drive=blk0 \
    -drive file="$SCRIPT_DIR/guest_disk.img",if=none,id=blk1,format=raw \
    -device virtio-blk-pci,drive=blk1 \
    -drive file="$SCSI_DISK",if=none,id=scsi0,format=raw \
    -device virtio-scsi-pci,id=scsi \
    -device scsi-hd,drive=scsi0,bus=scsi.0 \
    -smp 1 \
    -m 512 \
    -nographic \
    -serial mon:stdio \
    -netdev user,id=net0 \
    -device virtio-net-pci,netdev=net0 \
    -device virtio-gpu-pci \
    -device qemu-xhci,id=xhci \
    -device usb-kbd,bus=xhci.0 \
    -device usb-mouse,bus=xhci.0 \
    -drive file="$USB_DISK",if=none,id=usbdisk0,format=raw \
    -device usb-storage,bus=xhci.0,drive=usbdisk0 \
    -no-reboot
