#!/bin/bash
# Boot the fsc OS kernel via UEFI on QEMU with virtio-gpu-gl + virgl.
# Requires libvirglrenderer and a GL-capable display backend.
# We use egl-headless so the kernel still talks on the serial console while
# the host has a real GL context for VIRGL commands.
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
ESP_DIR="$SCRIPT_DIR/esp"
source "$SCRIPT_DIR/../scripts/hostfiles.sh"   # pinned OVMF (b run)
OVMF="$OVMF_CODE"
DISK="$SCRIPT_DIR/disk.img"
SCSI_DISK="$SCRIPT_DIR/scsi_disk.img"
USB_DISK="$SCRIPT_DIR/usb_disk.img"

if [ ! -f "$ESP_DIR/EFI/BOOT/BOOTX64.EFI" ]; then
    echo "Error: BOOTX64.EFI not found. Run from repo root:"
    echo "  dotnet run --project compiler -- --emit-pe os/esp/EFI/BOOT/BOOTX64.EFI $(bash "$SCRIPT_DIR/../scripts/os_files.sh" | tr '\n' ' ')"
    exit 1
fi

# Reuse the disk images created by run.sh if they exist.
for img in "$DISK" "$SCSI_DISK" "$USB_DISK"; do
    if [ ! -f "$img" ]; then
        echo "Missing $img — run os/run.sh once first to create the disk images."
        exit 1
    fi
done

echo "Booting fsc OS with virgl (egl-headless, serial mon:stdio)..."
echo "Press Ctrl-A X to exit QEMU"
echo "---"

# Display backend choice:
#   egl-headless  — real GL context with no window. Needs r/w access to
#                   /dev/dri/renderD128 (the render group, or chmod a+rw).
#                   This is the cleanest fit for a VNC/headless session
#                   because it bypasses the X server's GL stack entirely.
#   gtk,gl=on     — visible window, GL via the host's X session. Requires
#                   DRI3 on the X server (Xorg yes, plain Xvnc no).
DISPLAY_BACKEND="${VIRGL_DISPLAY:-egl-headless}"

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
    -vga none \
    -display "$DISPLAY_BACKEND" \
    -serial mon:stdio \
    -netdev user,id=net0 \
    -device virtio-net-pci,netdev=net0 \
    -device virtio-gpu-gl-pci \
    -device qemu-xhci,id=xhci \
    -device usb-kbd,bus=xhci.0 \
    -device usb-mouse,bus=xhci.0 \
    -drive file="$USB_DISK",if=none,id=usbdisk0,format=raw \
    -device usb-storage,bus=xhci.0,drive=usbdisk0 \
    -no-reboot
