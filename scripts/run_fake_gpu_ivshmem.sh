#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OVMF="/usr/share/OVMF/OVMF_CODE_4M.fd"
EFI="/tmp/fsc-fakegpu-ivshmem-BOOTX64.EFI"
ESP="/tmp/fsc-fakegpu-esp"
SHM="/tmp/fsc-fakegpu.ivshmem"
PROOF="/tmp/fsc-fakegpu.proof"
PPM="/tmp/fsc-fakegpu.ppm"
LOG="/tmp/fsc-fakegpu-qemu.log"
REQUIRE_FLUSH="${REQUIRE_FLUSH:-0}"

cd "$ROOT"

dotnet run --project fsc.fsproj -- --emit-pe "$EFI" \
    os/base.fs os/pci.fs os/page.fs os/virtio.fs os/scsi.fs os/ipc.fs \
    os/proc.fs os/gpu_drv.fs os/gpu_virtio.fs os/gpu_intel.fs os/gpu_amd.fs \
    os/net.fs os/udp.fs os/tcp.fs os/xhci.fs os/blk.fs os/fat32.fs os/jfs.fs \
    os/vfs.fs os/vmx.fs os/ap.fs os/kernel.fs

rm -rf "$ESP"
mkdir -p "$ESP/EFI/BOOT"
cp "$EFI" "$ESP/EFI/BOOT/BOOTX64.EFI"
rm -f "$SHM" "$PROOF" "$PPM" "$LOG"

WATCHER_ARGS=(
    --path "$SHM"
    --width 320
    --height 200
    --timeout 35
    --proof "$PROOF"
    --ppm "$PPM"
)
if [[ "$REQUIRE_FLUSH" = "1" ]]; then
    WATCHER_ARGS+=(--require-flush)
fi

python3 scripts/fake_gpu_ivshmem_host.py "${WATCHER_ARGS[@]}" &
WATCHER_PID=$!

set +e
timeout 35s qemu-system-x86_64 \
    -global i440FX-pcihost.pci-hole64-size=0 \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF" \
    -drive format=raw,file=fat:rw:"$ESP" \
    -object memory-backend-file,id=fakegpu,share=on,mem-path="$SHM",size=16M \
    -device ivshmem-plain,memdev=fakegpu \
    -smp 1 \
    -m 256 \
    -vga none \
    -net none \
    -nographic \
    -serial mon:stdio \
    -no-reboot 2>&1 | tee "$LOG"
QEMU_RC=${PIPESTATUS[0]}

wait "$WATCHER_PID"
WATCHER_RC=$?
set -e

echo "--- host proof ---"
cat "$PROOF" 2>/dev/null || true
if [[ -f "$PPM" ]]; then
    echo "ppm=$PPM"
fi
echo "--- qemu rc=$QEMU_RC watcher rc=$WATCHER_RC ---"

if [[ "$WATCHER_RC" -ne 0 ]]; then
    exit "$WATCHER_RC"
fi
