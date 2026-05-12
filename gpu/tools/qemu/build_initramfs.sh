#!/usr/bin/env bash
# Build a minimal initramfs for the gpu QEMU harness.
#
# Contents:
#   /bin/busybox  (static)
#   /bin/{sh,mount,...}   -> symlinks to busybox
#   /init                 -> shell script entry point
#   /tests/*.bin          -> raw .text payloads copied from this repo's tests/
#
# No kernel modules are loaded yet (the harness is GPU-less for now); the
# vfio-user fake-AMD device will land here when we wire it up.
#
# Usage:
#   tools/qemu/build_initramfs.sh [out.cpio.gz]
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
OUT="${1:-/tmp/gpu-initramfs.cpio.gz}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

mkdir -p "$WORK"/{bin,dev,proc,sys,tmp,tests}

# Static busybox shipped by Ubuntu has every applet we need.
cp /usr/bin/busybox "$WORK/bin/busybox"
for app in sh mount umount cat ls echo hexdump cp mkdir poweroff sleep; do
    ln -s busybox "$WORK/bin/$app"
done

# Test fixtures: raw .text bytes of every compiled kernel.
for bin in "$ROOT"/tests/*.bin; do
    cp "$bin" "$WORK/tests/$(basename "$bin")"
done

cat > "$WORK/init" <<'EOF'
#!/bin/sh
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev 2>/dev/null || true

echo "[guest] gpu chassis up"
echo "[guest] kernel:  $(cat /proc/version | head -c 80)..."
echo "[guest] cmdline: $(cat /proc/cmdline)"

# List the payloads visible to the guest and emit a stable fingerprint that
# the host can grep for. This is the "did the harness deliver host artefacts
# end-to-end?" signal.
echo "--- guest fixtures ---"
for f in /tests/*; do
    sz=$(wc -c < "$f")
    # busybox hexdump-style checksum: sum of all bytes mod 2^32, printed hex.
    # Cheap, deterministic, and doesn't need cksum.
    sum=$(hexdump -v -e '/1 "%u\n"' "$f" \
          | awk 'BEGIN{s=0} {s=(s+$1)%4294967296} END{printf "0x%08x", s}')
    echo "[guest] fixture $f size=$sz checksum=$sum"
done
echo "[guest] all fixtures listed"

# Sentinel the host grep'd for as proof.
echo "GPU-GUEST-PROOF: ok"
poweroff -f
EOF
chmod +x "$WORK/init"

( cd "$WORK" && find . -print0 \
    | cpio --null -ov --format=newc 2>/dev/null \
    | gzip -9 > "$OUT" )

echo "[initramfs] $OUT ($(wc -c <"$OUT") bytes)"
