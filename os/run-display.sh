#!/bin/bash
# Boot the fsc OS kernel with a visible GTK window for the framebuffer.
# Pure 2D — no virgl, no GL, no DRM. The kernel draws pixels via the
# virtio-gpu 2D protocol (RESOURCE_CREATE_2D + TRANSFER + FLUSH) and QEMU
# scans them out into the GTK window.
# Serial console still on stdio so you see [GPU-V] logs in the terminal.
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
ESP_DIR="$SCRIPT_DIR/esp"
source "$SCRIPT_DIR/../scripts/hostfiles.sh"   # pinned OVMF (b run)
OVMF="$OVMF_CODE"

if [ ! -f "$ESP_DIR/EFI/BOOT/BOOTX64.EFI" ]; then
    echo "Error: BOOTX64.EFI not found. Run from repo root:"
    echo "  dotnet run --project compiler -- --emit-pe os/esp/EFI/BOOT/BOOTX64.EFI $(bash "$SCRIPT_DIR/../scripts/os_files.sh" | tr '\n' ' ')"
    exit 1
fi

echo "Booting fsc OS with GTK display (serial on stdio)..."
echo "Press Ctrl-A X to exit QEMU (terminal), or close the window."
echo "---"

qemu-system-x86_64 \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$ESP_DIR" \
    -smp 1 -m 256 \
    -vga none \
    -display gtk \
    -serial mon:stdio \
    -device virtio-gpu-pci \
    -no-reboot
