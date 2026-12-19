#!/usr/bin/env bash
# Boot the fsc OS as a desktop on stock QEMU (q35 + OVMF) in a window.
# No fake devices: the display is virtio-gpu (2D), or with DISPLAY_DEV=bochs
# the plain UEFI GOP framebuffer (bochs-display) as the fallback.  Keyboard:
# PS/2 (i8042) always; USB keyboard + mouse on qemu-xhci with USB=1.
# Network virtio-net (user mode), disk virtio-blk (a scratch image).
# Serial console on stdio.
#
# env: EFI (default: pinned RBT image or tools/build/b path efi), DISPLAY_DEV=virtio|bochs,
#      UI=gtk|sdl|none (QEMU -display; none = headless, e.g. with -qmp),
#      USB=1, SMP (default 1), MEM (MiB, default 512), QEMU, OVMF,
#      EXTRA="more qemu args".
# Testing: scripts/test_os_desktop.sh runs it headless with QMP input and
# screendumps.  For a visible display in automation use a private Xvfb
# (e.g. :9), never the user's desktop.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
QEMU="${QEMU:-qemu-system-x86_64}"
source "$ROOT/scripts/hostfiles.sh"
OVMF="${OVMF:-$OVMF_CODE}"
DISPLAY_DEV="${DISPLAY_DEV:-virtio}"
UI="${UI:-gtk}"
SMP="${SMP:-1}"
MEM="${MEM:-512}"
RUN="${RUN_DIR:-$HOME/.cache/fsc-desktop}"

source "$ROOT/scripts/interactive_efi.sh"
stage_interactive_efi "$ROOT"
mkdir -p "$RUN"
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
"$ROOT/tools/build/b" vm -- "$QEMU" -machine q35 -smp "$SMP" -m "$MEM" \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$ESP_DIR" \
    "${GPU[@]}" -display "$UI" "${INPUT[@]}" \
    -netdev user,id=n0 -device virtio-net-pci,netdev=n0 \
    -drive file="$RUN/disk.img",if=none,id=d0,format=raw -device virtio-blk-pci,drive=d0 \
    -serial mon:stdio -no-reboot ${EXTRA:-}
