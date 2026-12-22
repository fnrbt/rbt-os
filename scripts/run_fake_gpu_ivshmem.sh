#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF / firmware / modules (b run)
OVMF="$OVMF_CODE"
WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/fsc-ivshmem}"
mkdir -p "$WORKDIR"
EFI="$WORKDIR/fsc-fakegpu-ivshmem-BOOTX64.EFI"
ESP="$WORKDIR/fsc-fakegpu-esp"
SHM="$WORKDIR/fsc-fakegpu.ivshmem"
PROOF="$WORKDIR/fsc-fakegpu.proof"
PPM="$WORKDIR/fsc-fakegpu.ppm"
LOG="$WORKDIR/fsc-fakegpu-qemu.log"
REQUIRE_FLUSH="${REQUIRE_FLUSH:-0}"

cd "$ROOT"

image="${B_PIN_EFI:-}"
if [[ -n "$image${B_PIN_EFI_COMPILER:-}" ]]; then
    [[ ${B_PIN_EFI_COMPILER:-} = rbt && -s "$image" ]] || {
        echo "EFI BUILD FAILED: expected a pinned RBT EFI (B_PIN_EFI=${image:-unset})" >&2
        exit 1
    }
else
    image=$("$ROOT/tools/build/b" path efi)
fi
cp "$image" "$EFI"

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

# Host-wide VM run slot: wait here (before any timer starts) until one of the
# shared slots is free; held until this shell exits.  `tools/build/b status --vm`.
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --max "35" --tag "ivshmem $WORKDIR" || true; fi
python3 scripts/fake_gpu_ivshmem_host.py "${WATCHER_ARGS[@]}" &
WATCHER_PID=$!

set +e
timeout 35s "${QEMU_BIN:-qemu-system-x86_64}" \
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
