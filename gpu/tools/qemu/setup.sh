#!/usr/bin/env bash
# Cache a user-readable copy of the host kernel under ~/.cache/gpu-qemu/.
# /boot/vmlinuz-* is mode 0600 on this distro, so we use sudo *only here*
# to make a single readable copy. After that the qemu harness can run as
# the regular user.
set -euo pipefail

KVER="${KVER:-$(uname -r)}"
CACHE="${CACHE:-$HOME/.cache/gpu-qemu}"
SRC="/boot/vmlinuz-$KVER"
DST="$CACHE/vmlinuz-$KVER"

mkdir -p "$CACHE"

if [[ ! -f "$DST" ]]; then
    if [[ ! -r "$SRC" ]]; then
        echo "[setup] copying $SRC (root-owned) -> $DST"
        sudo install -m 0644 -o "$USER" -g "$(id -gn)" "$SRC" "$DST"
    else
        cp "$SRC" "$DST"
    fi
fi

# Also pre-resolve modules root so the harness can copy any required
# modules without root.
MODROOT="/lib/modules/$KVER"
if [[ -d "$MODROOT" ]]; then
    echo "[setup] modules root: $MODROOT"
fi

echo "[setup] cached kernel: $DST"
echo "[setup] use this with: KERNEL=$DST tools/qemu/run.sh"
