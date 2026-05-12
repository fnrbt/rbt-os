#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OVMF="/usr/share/OVMF/OVMF_CODE_4M.fd"
PATH_PREFIX="${PATH_PREFIX:-fsc-fakegpu-vfio}"
EFI="${EFI:-/tmp/${PATH_PREFIX}-BOOTX64.EFI}"
ESP="${ESP:-/tmp/${PATH_PREFIX}-esp}"
SOCK="${SOCK:-/tmp/${PATH_PREFIX}.sock}"
PROOF="${PROOF:-/tmp/${PATH_PREFIX}.proof}"
PPM="${PPM:-/tmp/${PATH_PREFIX}.ppm}"
LOG="${LOG:-/tmp/${PATH_PREFIX}-qemu.log}"
BACKEND_LOG="${BACKEND_LOG:-/tmp/${PATH_PREFIX}-backend.log}"
REQUIRE_FLUSH="${REQUIRE_FLUSH:-0}"
VENDOR="${VENDOR:-0x8086}"
DEVICE="${DEVICE:-0x4680}"
VENDOR_DEC=$((VENDOR))
DEVICE_DEC=$((DEVICE))
CLASS_DEC=$((0x030000))

cd "$ROOT"

dotnet run --project fsc.fsproj -- --emit-pe "$EFI" \
    os/base.fs os/pci.fs os/page.fs os/virtio.fs os/scsi.fs os/ipc.fs \
    os/proc.fs os/gpu_drv.fs os/gpu_virtio.fs os/gpu_intel.fs os/gpu_amd.fs \
    os/net.fs os/udp.fs os/tcp.fs os/xhci.fs os/blk.fs os/fat32.fs os/jfs.fs \
    os/vfs.fs os/vmx.fs os/ap.fs os/kernel.fs

rm -rf "$ESP"
mkdir -p "$ESP/EFI/BOOT"
cp "$EFI" "$ESP/EFI/BOOT/BOOTX64.EFI"
rm -f "$SOCK" "$PROOF" "$PPM" "$LOG" "$BACKEND_LOG"

BACKEND_ARGS=(
    --socket "$SOCK"
    --width 320
    --height 200
    --timeout 40
    --proof "$PROOF"
    --ppm "$PPM"
    --vendor "$VENDOR"
    --device "$DEVICE"
)
if [[ "$REQUIRE_FLUSH" = "1" ]]; then
    BACKEND_ARGS+=(--require-flush)
fi

python3 scripts/fake_gpu_vfio_user.py "${BACKEND_ARGS[@]}" >"$BACKEND_LOG" 2>&1 &
BACKEND_PID=$!

for _ in {1..100}; do
    if [[ -S "$SOCK" ]]; then
        break
    fi
    sleep 0.05
done

set +e
timeout 40s qemu-system-x86_64 \
    -global i440FX-pcihost.pci-hole64-size=0 \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$ESP" \
    -device '{"driver":"vfio-user-pci","socket":{"path":"'"$SOCK"'","type":"unix"},"x-pci-vendor-id":'"$VENDOR_DEC"',"x-pci-device-id":'"$DEVICE_DEC"',"x-pci-class-code":'"$CLASS_DEC"'}' \
    -smp 1 \
    -m 256 \
    -vga none \
    -net none \
    -nographic \
    -serial mon:stdio \
    -no-reboot 2>&1 | tee "$LOG"
QEMU_RC=${PIPESTATUS[0]}

wait "$BACKEND_PID"
BACKEND_RC=$?
set -e

echo "--- vfio-user backend ---"
cat "$BACKEND_LOG" 2>/dev/null || true
echo "--- host proof ---"
cat "$PROOF" 2>/dev/null || true
if [[ -f "$PPM" ]]; then
    echo "ppm=$PPM"
fi
echo "--- qemu rc=$QEMU_RC backend rc=$BACKEND_RC ---"

if [[ "$BACKEND_RC" -ne 0 ]]; then
    exit "$BACKEND_RC"
fi
