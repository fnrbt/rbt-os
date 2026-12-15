#!/usr/bin/env bash
# Boot the fsc OS as a desktop on stock QEMU (q35 + OVMF) in a window.
# No fake devices: the display is virtio-gpu (2D), or with DISPLAY_DEV=bochs
# the plain UEFI GOP framebuffer (bochs-display) as the fallback.  Keyboard:
# PS/2 (i8042) always; USB keyboard + mouse on qemu-xhci with USB=1.
# Network virtio-net (user mode), disk virtio-blk (a scratch image).
# Serial console on stdio.
#
# env: EFI (default: build from os/files.txt with tools/build/b, else
#      os/esp/EFI/BOOT/BOOTX64.EFI), DISPLAY_DEV=virtio|bochs,
#      UI=gtk|sdl|none (QEMU -display; none = headless, e.g. with -qmp),
#      USB=1, SMP (default 1), MEM (MiB, default 512), QEMU, OVMF,
#      EXTRA="more qemu args".
# Testing: scripts/test_os_desktop.sh runs it headless with QMP input and
# screendumps.  For a visible display in automation use a private Xvfb
# (e.g. :9), never the user's desktop.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
QEMU="${QEMU:-qemu-system-x86_64}"
OVMF="${OVMF:-/usr/share/OVMF/OVMF_CODE_4M.fd}"
DISPLAY_DEV="${DISPLAY_DEV:-virtio}"
UI="${UI:-gtk}"
SMP="${SMP:-1}"
MEM="${MEM:-512}"
RUN="${RUN_DIR:-$HOME/.cache/fsc-desktop}"

if [[ -z "${EFI:-}" ]]; then
    if [[ -x "$ROOT/tools/build/b" ]]; then
        mapfile -t FILES < <(bash "$ROOT/scripts/os_files.sh")
        EFI=$("$ROOT/tools/build/b" path efi --files "${FILES[@]}" | tail -n 1)
    else
        EFI="$ROOT/os/esp/EFI/BOOT/BOOTX64.EFI"
    fi
fi
[[ -s "$EFI" ]] || { echo "no EFI image: $EFI" >&2; exit 1; }

mkdir -p "$RUN/esp/EFI/BOOT"
cp "$EFI" "$RUN/esp/EFI/BOOT/BOOTX64.EFI"
[[ -f "$RUN/disk.img" ]] || truncate -s 64M "$RUN/disk.img"

case "$DISPLAY_DEV" in
    virtio) GPU=(-vga none -device virtio-gpu-pci) ;;
    bochs)  GPU=(-vga none -device bochs-display) ;;
    *) echo "DISPLAY_DEV must be virtio or bochs" >&2; exit 2 ;;
esac
INPUT=(-device qemu-xhci,id=xhci)
[[ "${USB:-0}" == 1 ]] && INPUT+=(-device usb-kbd,bus=xhci.0 -device usb-mouse,bus=xhci.0)

echo "fsc OS desktop: $DISPLAY_DEV display, UI=$UI, serial on stdio (Ctrl-A X quits)"
# shellcheck disable=SC2086
exec "$QEMU" -machine q35 -smp "$SMP" -m "$MEM" \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$RUN/esp" \
    "${GPU[@]}" -display "$UI" "${INPUT[@]}" \
    -netdev user,id=n0 -device virtio-net-pci,netdev=n0 \
    -drive file="$RUN/disk.img",if=none,id=d0,format=raw -device virtio-blk-pci,drive=d0 \
    -serial mon:stdio -no-reboot ${EXTRA:-}
