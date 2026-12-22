#!/usr/bin/env bash
set -euo pipefail

# Build a reproducible busybox+cpio initramfs containing the rbt-os Linux guest
# shims (rbt-wl-shim, rbt-portal-shim, rbt-cokernel-agent) and rbt-guest-probe.
# Intended for Linux hosts with busybox, cpio, and gcc (e.g. vst).
#
# Usage: scripts/build_linux_guest_initrd.sh [OUTPUT_PATH]

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GUEST_DIR="$ROOT/user/linux-guest"
OUT="${1:-$ROOT/build/linux-guest-initrd.cpio.gz}"

for tool in gcc busybox cpio gzip; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "missing required tool: $tool" >&2
        exit 1
    fi
done

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

STAGE="$WORK/root"
mkdir -p "$STAGE"/{bin,sbin,etc,proc,sys,dev,tmp,nix/store}

# Prefer static linking for standalone initramfs; fall back to dynamic if libc.a is absent.
CFLAGS=(-std=c11 -O2 -Wall -Wextra -Werror -pedantic)
LINK_FLAGS=()
if printf 'int main(void){return 0;}\n' | gcc -x c -static - -o "$WORK/static_check" >/dev/null 2>&1; then
    LINK_FLAGS=(-static)
fi

build_bin() {
    local src="$1"
    local dst="$2"
    gcc "${CFLAGS[@]}" "${LINK_FLAGS[@]}" "$GUEST_DIR/$src" -o "$STAGE/bin/$dst"
}

build_bin rbt_wl_shim.c rbt-wl-shim
build_bin rbt_portal_shim.c rbt-portal-shim
build_bin rbt_cokernel_agent.c rbt-cokernel-agent
build_bin rbt_guest_probe.c rbt-guest-probe

# Copy busybox and create minimal applet symlinks.
BB_BIN="$(command -v busybox)"
cp "$BB_BIN" "$STAGE/bin/busybox"
chmod 0755 "$STAGE/bin/busybox"
for app in sh mount umount mkdir ls cat echo poweroff sleep dmesg insmod; do
    ln -sf /bin/busybox "$STAGE/bin/$app"
done

# Optionally bundle vsock + virtiofs kernel modules for modular guest kernels.
MOD_ROOT=""
if [ -n "${KMOD_DIR:-}" ]; then
    MOD_ROOT="$KMOD_DIR"
elif [ "${INCLUDE_KMODS:-0}" = "1" ]; then
    MOD_ROOT="/lib/modules/${KVER:-$(uname -r)}"
fi
if [ -n "$MOD_ROOT" ]; then
    mkdir -p "$STAGE/lib/modules"
    for mod in \
        kernel/net/vmw_vsock/vsock.ko \
        kernel/net/vmw_vsock/vmw_vsock_virtio_transport_common.ko \
        kernel/net/vmw_vsock/vmw_vsock_virtio_transport.ko \
        kernel/fs/fuse/virtiofs.ko; do
        dst="$STAGE/lib/modules/$(basename "$mod")"
        if [ -f "$MOD_ROOT/$mod" ]; then
            cp "$MOD_ROOT/$mod" "$dst"
        elif [ -f "$MOD_ROOT/$mod.zst" ]; then
            zstd -dq -c "$MOD_ROOT/$mod.zst" >"$dst"
        else
            echo "warning: module not found: $MOD_ROOT/$mod(.zst)" >&2
        fi
    done
fi

# If binaries are dynamically linked, warn clearly so host operators know.
if [ "${#LINK_FLAGS[@]}" -eq 0 ]; then
    echo "note: gcc -static unavailable; initramfs binaries are dynamically linked" >&2
fi

cat >"$STAGE/init" <<'EOF'
#!/bin/sh
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev 2>/dev/null || true
mkdir -p /nix/store

for m in vsock.ko vmw_vsock_virtio_transport_common.ko vmw_vsock_virtio_transport.ko virtiofs.ko; do
    if [ -f "/lib/modules/$m" ]; then
        insmod "/lib/modules/$m" || echo "[LINUX-GUEST-INIT] insmod $m failed"
    fi
done

echo "[LINUX-GUEST-INIT] starting rbt-guest-probe"
/bin/rbt-guest-probe
rc=$?
echo "[LINUX-GUEST-INIT] probe exit=$rc"

poweroff -f || sleep 5
EOF
chmod 0755 "$STAGE/init"

mkdir -p "$(dirname "$OUT")"
(
    cd "$STAGE"
    find . -print0 | LC_ALL=C sort -z | cpio --null -o -H newc --owner=0:0 2>/dev/null | gzip -9n >"$OUT"
)

echo "built initrd: $OUT ($(wc -c <"$OUT") bytes)"
