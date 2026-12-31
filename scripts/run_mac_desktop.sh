#!/usr/bin/env bash
# 1-Command Apple Silicon Mac Interactive Launcher for RBT-OS ARM64 Desktop (Cocoa + HVF).
# Zero /tmp usage: keeps all temporary state under $HOME/rbt-arm64-work/tmp.
#
# Usage:
#   ./scripts/run_mac_desktop.sh [path/to/Image]
#   RES=1280x800 ./scripts/run_mac_desktop.sh
#   QEMU_SYSTEM_AARCH64=/path/to/qemu-system-aarch64 ./scripts/run_mac_desktop.sh
set -euo pipefail

SCRIPT_DIR=$(cd "$(dirname "$0")" && pwd)
IMAGE=${1:-"$SCRIPT_DIR/../.cache/arm64-virt/Image"}
RES=${RES:-1280x800}
RAM=${RAM:-1024}
SMP=${SMP:-4}
XRES=${RES%x*}
YRES=${RES#*x}

export TMPDIR="${HOME}/rbt-arm64-work/tmp"
export TEMP="$TMPDIR"
export TMP="$TMPDIR"
mkdir -p "$TMPDIR"

if [[ ! -f "$IMAGE" ]]; then
    echo "ERROR: ARM64 kernel Image not found at $IMAGE" >&2
    echo "Pass the path as argument 1, e.g.: $0 ./build/Image" >&2
    exit 1
fi

QEMU=${QEMU_SYSTEM_AARCH64:-}
if [[ -z "$QEMU" ]]; then
    for cand in \
        "$HOME/rbt-arm64-work/qemu/bin/qemu-system-aarch64" \
        "$HOME/.cache/rbt/qemu/qemu-private" \
        "/opt/homebrew/bin/qemu-system-aarch64" \
        "/usr/local/bin/qemu-system-aarch64" \
        "$(command -v qemu-system-aarch64 2>/dev/null || true)"; do
        if [[ -n "$cand" && -x "$cand" ]]; then
            QEMU=$cand
            break
        fi
    done
fi

if [[ -z "$QEMU" ]]; then
    echo "ERROR: qemu-system-aarch64 not found (set QEMU_SYSTEM_AARCH64)." >&2
    exit 1
fi

BLK_IMG="$TMPDIR/rbt_arm64_ro_vol.raw"
if [[ ! -f "$BLK_IMG" ]]; then
    dd if=/dev/zero of="$BLK_IMG" bs=512 count=2048 2>/dev/null
fi

echo "Launching RBT-OS ARM64 Desktop on Apple Silicon HVF (${XRES}x${YRES}, ${SMP} vCPU, ${RAM} MiB RAM)..."
echo "  Kernel: $IMAGE"
echo "  QEMU:   $QEMU"
echo "  Tips:   Drag any window by its detached vertical Spine; click Prism pills [1]-[4]; click [EXEC EL0]/[HASH EL0]/[SPAWN EL0] or press F5."

exec "$QEMU" \
    -M virt,gic-version=3,virtualization=off \
    -accel hvf \
    -cpu host \
    -smp "$SMP" \
    -m "$RAM" \
    -display cocoa \
    -global virtio-mmio.force-legacy=false \
    -drive "if=none,id=vblk,file=${BLK_IMG},format=raw" \
    -device virtio-blk-device,drive=vblk \
    -netdev user,id=vnet0 \
    -device virtio-net-device,netdev=vnet0,mac=52:54:00:12:34:56 \
    -device "virtio-gpu-pci,xres=${XRES},yres=${YRES}" \
    -device virtio-keyboard-pci \
    -device virtio-tablet-pci \
    -serial mon:stdio \
    -kernel "$IMAGE" \
    -append "rbt.desktop=1"
