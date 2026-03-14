#!/bin/bash
# Boot the fsc OS kernel via UEFI on QEMU
# Uses QEMU's built-in virtual FAT filesystem for UEFI boot
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
ESP_DIR="$SCRIPT_DIR/esp"
OVMF="/usr/share/OVMF/OVMF_CODE_4M.fd"
DISK="$SCRIPT_DIR/disk.img"
SCSI_DISK="$SCRIPT_DIR/scsi_disk.img"
USB_DISK="$SCRIPT_DIR/usb_disk.img"

if [ ! -f "$ESP_DIR/EFI/BOOT/BOOTX64.EFI" ]; then
    echo "Error: BOOTX64.EFI not found. Run from repo root:"
    echo "  dotnet run -- --emit-pe os/esp/EFI/BOOT/BOOTX64.EFI os/base.fs os/pci.fs os/page.fs os/virtio.fs os/scsi.fs os/ipc.fs os/proc.fs os/gpu_drv.fs os/gpu_virtio.fs os/gpu_intel.fs os/gpu_amd.fs os/net.fs os/udp.fs os/tcp.fs os/xhci.fs os/blk.fs os/fat32.fs os/jfs.fs os/vfs.fs os/vmx.fs os/ap.fs os/kernel.fs"
    exit 1
fi

# Create a small FAT disk image if it doesn't exist
if [ ! -f "$DISK" ]; then
    echo "Creating 8MB FAT disk image..."
    dd if=/dev/zero of="$DISK" bs=1M count=8 2>/dev/null
    mkfs.fat -F 16 "$DISK" >/dev/null 2>&1
    echo "hello from fsc disk" | mcopy -i "$DISK" - ::HELLO.TXT 2>/dev/null || true
fi

# Create a SCSI disk image if it doesn't exist
if [ ! -f "$SCSI_DISK" ]; then
    echo "Creating 34MB FAT32 SCSI disk image..."
    dd if=/dev/zero of="$SCSI_DISK" bs=1M count=34 2>/dev/null
    mkfs.fat -F 32 -s 1 "$SCSI_DISK" >/dev/null 2>&1
    echo "hello from scsi" | mcopy -i "$SCSI_DISK" - ::HELLO.TXT 2>/dev/null || true
fi

# Create a USB mass storage disk image (blank for JFS)
if [ ! -f "$USB_DISK" ]; then
    echo "Creating 34MB blank USB disk image (JFS)..."
    dd if=/dev/zero of="$USB_DISK" bs=1M count=34 2>/dev/null
fi

echo "Booting fsc OS (serial output below)..."
echo "Press Ctrl-A X to exit QEMU"
echo "---"

qemu-system-x86_64 \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$ESP_DIR" \
    -drive file="$DISK",if=none,id=blk0,format=raw \
    -device virtio-blk-pci,drive=blk0 \
    -drive file="$SCSI_DISK",if=none,id=scsi0,format=raw \
    -device virtio-scsi-pci,id=scsi \
    -device scsi-hd,drive=scsi0,bus=scsi.0 \
    -smp 1 \
    -m 256 \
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
