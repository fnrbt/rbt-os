#!/usr/bin/env bash
# Boot the Linux guest with our fake-AMD vfio-user device attached.
#
# This is the QEMU+Linux chassis from run.sh extended with:
#   1. Our Python vfio-user server (tools/qemu/fake_gpu/server.py).
#   2. A QEMU vfio-user-pci device pointing at that server's socket.
#   3. A guest /init that prints /sys/bus/pci so we can confirm the device
#      shows up to Linux.
#
# This first slice does *not* try to make amdgpu bind. It only verifies the
# vfio-user protocol skeleton is correct: VERSION, DEVICE_GET_INFO, REGION_INFO,
# REGION_READ and friends flow between QEMU and our backend. amdgpu binding
# needs a lot more register shimming (see ../fsc-amd/docs/fake_gpu_qemu.md for
# the journey); we add it incrementally on top of this chassis.
#
# Usage:
#   tools/qemu/run_with_gpu.sh
#
# Env:
#   KERNEL    path to a readable vmlinuz (default: ~/.cache/gpu-qemu/vmlinuz-$(uname -r))
#   MEMORY    megabytes                  (default: 256)
#   TIMEOUT   seconds                    (default: 30)
#   SOCK      backend unix socket path   (default: /tmp/gpu-fakegpu.sock)
#   TRACE     1 to enable backend trace  (default: 0)

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
KVER="${KVER:-$(uname -r)}"
KERNEL="${KERNEL:-$HOME/.cache/gpu-qemu/vmlinuz-$KVER}"
INITRD="${INITRD:-/tmp/gpu-initramfs-gpu.cpio.gz}"
MEMORY="${MEMORY:-256}"
TIMEOUT="${TIMEOUT:-30}"
SOCK="${SOCK:-/tmp/gpu-fakegpu.sock}"
TRACE="${TRACE:-0}"

QEMU_LOG="${QEMU_LOG:-/tmp/gpu-qemu-gpu.log}"
BACKEND_LOG="${BACKEND_LOG:-/tmp/gpu-fakegpu.log}"

if [[ ! -r "$KERNEL" ]]; then
    echo "[run-gpu] no readable kernel at $KERNEL — run tools/qemu/setup.sh first" >&2
    exit 2
fi

# 1. Build an initramfs whose /init enumerates PCI devices and prints a proof.
build_initramfs () {
    local out="$1"
    local work; work="$(mktemp -d)"
    trap "rm -rf '$work'" RETURN
    mkdir -p "$work"/{bin,dev,proc,sys,tmp}
    cp /usr/bin/busybox "$work/bin/busybox"
    for app in sh mount umount cat ls echo hexdump cp mkdir poweroff sleep find; do
        ln -s busybox "$work/bin/$app"
    done
    cat > "$work/init" <<'EOF'
#!/bin/sh
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev 2>/dev/null || true
echo "[guest] gpu+fakegpu chassis up"
echo "--- guest /sys/bus/pci/devices ---"
for d in /sys/bus/pci/devices/*; do
    [ -e "$d" ] || continue
    v=$(cat "$d/vendor" 2>/dev/null)
    p=$(cat "$d/device" 2>/dev/null)
    c=$(cat "$d/class" 2>/dev/null)
    echo "[guest] pci $(basename "$d") vendor=$v device=$p class=$c"
done
# Sentinel — if our fake AMD appears, the protocol skeleton is working.
if grep -q '0x1002' /sys/bus/pci/devices/*/vendor 2>/dev/null; then
    echo "GPU-FAKEGPU-VISIBLE: ok"
else
    echo "GPU-FAKEGPU-VISIBLE: missing"
fi
poweroff -f
EOF
    chmod +x "$work/init"
    ( cd "$work" && find . -print0 | cpio --null -ov --format=newc 2>/dev/null | gzip -9 > "$out" )
}
build_initramfs "$INITRD"
echo "[run-gpu] initramfs: $INITRD ($(wc -c <"$INITRD") bytes)"

# 2. Start the backend.
rm -f "$SOCK" "$BACKEND_LOG"
BACKEND_ARGS=( --sock "$SOCK" )
if [[ "$TRACE" = "1" ]]; then BACKEND_ARGS+=( --trace ); fi
python3 "$ROOT/tools/qemu/fake_gpu/server.py" "${BACKEND_ARGS[@]}" \
    >"$BACKEND_LOG" 2>&1 &
BACKEND_PID=$!

# Wait for the socket to appear (or backend to die).
for _ in $(seq 1 100); do
    if [[ -S "$SOCK" ]]; then break; fi
    if ! kill -0 "$BACKEND_PID" 2>/dev/null; then
        echo "[run-gpu] backend died before socket appeared" >&2
        cat "$BACKEND_LOG" >&2
        exit 3
    fi
    sleep 0.05
done
echo "[run-gpu] backend pid=$BACKEND_PID sock=$SOCK"

cleanup () {
    if kill -0 "$BACKEND_PID" 2>/dev/null; then
        kill "$BACKEND_PID" 2>/dev/null || true
        wait "$BACKEND_PID" 2>/dev/null || true
    fi
}
trap cleanup EXIT

# 3. Boot QEMU. Shared memfd lets future versions of the backend DMA into
#    guest RAM directly without doing it message-by-message; cheap to enable
#    now.
SHARED_ARGS=(
    -object "memory-backend-memfd,id=guestmem,size=${MEMORY}M,share=on"
    -machine "memory-backend=guestmem"
    -m "$MEMORY"
)

ACCEL_ARGS=()
if [[ -r /dev/kvm && -w /dev/kvm ]]; then
    ACCEL_ARGS=( -accel kvm )
fi

timeout "${TIMEOUT}s" qemu-system-x86_64 \
    -kernel "$KERNEL" \
    -initrd "$INITRD" \
    -append "console=ttyS0 earlycon=uart,io,0x3f8,115200 loglevel=4 panic=-1 rdinit=/init" \
    -smp 1 \
    "${SHARED_ARGS[@]}" \
    -vga none -display none -net none \
    -serial mon:stdio \
    -no-reboot \
    -device "{\"driver\":\"vfio-user-pci\",\"socket\":{\"path\":\"$SOCK\",\"type\":\"unix\"}}" \
    "${ACCEL_ARGS[@]}" 2>&1 | tee "$QEMU_LOG"

rc=${PIPESTATUS[0]}
cleanup

echo "--- backend log ---"
cat "$BACKEND_LOG"

PROOF=$(grep -E 'GPU-FAKEGPU-VISIBLE: (ok|missing)' "$QEMU_LOG" || true)
echo "[run-gpu] proof: ${PROOF:-MISSING}  (qemu rc=$rc)"
case "$PROOF" in
    *"VISIBLE: ok"*)      exit 0 ;;
    *"VISIBLE: missing"*) exit 1 ;;
    *)                    exit 2 ;;
esac
