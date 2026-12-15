#!/usr/bin/env bash
# Boot the minimal Linux chassis in QEMU and capture its serial output.
#
# This is the chassis we'll attach a vfio-user fake-GPU backend to later.
# Right now the guest does no GPU work — it only proves that:
#   - we can boot a Linux kernel under TCG (KVM optional)
#   - we can deliver host artefacts (test/*.bin) to the guest
#   - we can read a stable proof line back through the serial port
#
# Usage:
#   tools/qemu/run.sh
#
# Env:
#   KERNEL    path to a readable vmlinuz (default: ~/.cache/gpu-qemu/vmlinuz-$(uname -r))
#   INITRD    path to initramfs.cpio.gz  (default: built fresh by build_initramfs.sh)
#   MEMORY    megabytes                  (default: 128)
#   TIMEOUT   seconds                    (default: 30)
#   QEMU_ARGS extra args appended to qemu (default: empty)

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
KVER="${KVER:-$(uname -r)}"
KERNEL="${KERNEL:-$HOME/.cache/gpu-qemu/vmlinuz-$KVER}"
INITRD="${INITRD:-/tmp/gpu-initramfs.cpio.gz}"
MEMORY="${MEMORY:-128}"
TIMEOUT="${TIMEOUT:-30}"
QEMU_LOG="${QEMU_LOG:-/tmp/gpu-qemu.log}"

if [[ ! -r "$KERNEL" ]]; then
    echo "[run] no readable kernel at $KERNEL — run tools/qemu/setup.sh first" >&2
    exit 2
fi

# Always rebuild the initramfs — it's cheap and we want it to reflect the
# current tests/ corpus.
"$ROOT/tools/qemu/build_initramfs.sh" "$INITRD" >&2

# KVM if accessible, otherwise TCG. The chassis works in both; TCG is the
# default when /dev/kvm is owned by a group we're not in.
ACCEL_ARGS=()
if [[ -r /dev/kvm && -w /dev/kvm ]]; then
    ACCEL_ARGS=( -accel kvm )
fi

# shellcheck disable=SC2086
timeout "${TIMEOUT}s" qemu-system-x86_64 \
    -kernel "$KERNEL" \
    -initrd "$INITRD" \
    -append "console=ttyS0 earlycon=uart,io,0x3f8,115200 loglevel=4 panic=-1 rdinit=/init" \
    -smp 1 \
    -m "$MEMORY" \
    -vga none -display none -net none \
    -serial mon:stdio \
    -no-reboot \
    "${ACCEL_ARGS[@]}" \
    ${QEMU_ARGS:-} 2>&1 | tee "$QEMU_LOG"

rc=${PIPESTATUS[0]}

if grep -q 'GPU-GUEST-PROOF: ok' "$QEMU_LOG"; then
    echo "[run] guest proof: ok (qemu rc=$rc)"
    exit 0
else
    echo "[run] guest proof MISSING (qemu rc=$rc) — see $QEMU_LOG" >&2
    exit 1
fi
