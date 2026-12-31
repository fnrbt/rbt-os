#!/usr/bin/env bash
# Usage: scripts/arm64_linux_oracle.sh [build]
# build: write .cache/arm64-linux/{Image,initrd.gz}, Ubuntu noble's stock arm64 kernel and a read-only
# probe that reports what Linux sees on the serial console. No argument: build them, then run
# scripts/arm64_linux_probe.py, which boots them and analyses the report.
# Build dependencies: awk cpio curl dpkg-deb flock gpgv gzip sha256sum tar xz zstd, Ubuntu's archive keyring.
# Probe dependencies: python3, libfdt.so.1, qemu-system-aarch64, and arm64_devices.py in scripts/ or
# on PYTHONPATH.
# Environment:
#   UBUNTU_KEYRING       archive keyring, if not the installed one
#   QEMU_SYSTEM_AARCH64  QEMU binary (default: qemu-system-aarch64 on PATH)
#   QEMU_MODULE_DIR      read by QEMU itself: its module directory, if not the built-in one
set -euo pipefail
umask 022

root=$(cd "$(dirname "$0")/.." && pwd)
out=$root/.cache/arm64-linux
keyring=${UBUNTU_KEYRING:-/usr/share/keyrings/ubuntu-archive-keyring.gpg}
mirror=https://ports.ubuntu.com/ubuntu-ports
kver=6.8.0-31-generic
index=main/binary-arm64/Packages.xz
index_sha=4a1901e6124fb0a111f5dffc8f5c14474f449e2ecfa71f2eaf0b29917edb53f9
busybox_deb=pool/main/b/busybox/busybox-static_1.36.1-6ubuntu3_arm64.deb
image_deb=pool/main/l/linux-signed/linux-image-${kver}_6.8.0-31.31_arm64.deb
modules_deb=pool/main/l/linux/linux-modules-${kver}_6.8.0-31.31_arm64.deb

fail() { echo "FAIL: $*" >&2; exit 1; }

# verify FILE SHA256
verify() { printf '%s  %s\n' "$2" "$1" | sha256sum -c --status || fail "SHA256 mismatch: $1"; }

# The signed text, not InRelease itself, goes to $tmp/Release.
verify_release() {
    gpgv --keyring "$keyring" --output "$tmp/Release" "$1" 2> "$tmp/gpgv.log" \
        || { cat "$tmp/gpgv.log" >&2; fail "bad signature: $1"; }
}

# fetch PATH VERIFY [ARG]: leave a verified copy of PATH in $out. A bad cached copy is an error.
fetch() {
    local file=$out/${1##*/} new=$tmp/download
    if [[ -e $file ]]; then
        "$2" "$file" "${@:3}"
        return
    fi
    curl -q -fsSL --proto '=https' --proto-redir '=https' --connect-timeout 20 --max-time 900 \
        --max-filesize 314572800 --retry 2 -o "$new" "$mirror/$1" || fail "download $mirror/$1"
    "$2" "$new" "${@:3}"
    mv "$new" "$file"
}

# deb_sha PATH: its SHA256 in the verified index. awk reads to the end, so xz gets no SIGPIPE.
deb_sha() {
    local sha
    sha=$(xz -dc "$out/Packages.xz" | awk -v path="$1" '
        function flush() { if (name == path) print sha; name = sha = "" }
        $1 == "Filename:" { name = $2 }
        $1 == "SHA256:" { sha = $2 }
        /^$/ { flush() }
        END { flush() }')
    [[ $sha =~ ^[0-9a-f]{64}$ ]] || fail "no unique index entry for $1"
    echo "$sha"
}

# unpack DEB DIR MEMBER...: extract only those members; maintainer scripts never run.
unpack() {
    mkdir "$2"
    dpkg-deb --fsys-tarfile "$out/${1##*/}" | tar -x --no-same-owner -C "$2" -f - "${@:3}"
}

write_init() {
    cat << 'INIT'
#!/bin/sh
export PATH=/bin
set -u

# Also works in $(...): it writes to the console and powers the machine off.
fail() {
    echo "ORACLE ERROR=$*" > /dev/console
    sleep 1
    poweroff -f
    while :; do sleep 60; done
}
trap 'fail "init exited"' EXIT

emit() {
    [ -n "$2" ] || fail "empty $1"
    printf 'ORACLE %s=%s\n' "$1" "$2"
}
emit_file() {
    value=$(cat "$2") || fail "read $2"
    emit "$1" "$value"
}
# One ORACLE line for each line of $2.
emit_lines() {
    [ -n "$2" ] || fail "empty $1"
    printf '%s\n' "$2" | while IFS= read -r line; do printf 'ORACLE %s=%s\n' "$1" "$line"; done
}

mount -t devtmpfs devtmpfs /dev || fail "mount /dev"
exec < /dev/console > /dev/console 2>&1
mount -t proc -o ro proc /proc || fail "mount /proc"
mount -t sysfs -o ro sysfs /sys || fail "mount /sys"
mount -t debugfs -o ro debugfs /sys/kernel/debug || fail "mount debugfs"
insmod /modules/virtio_dma_buf.ko || fail "insmod virtio_dma_buf"
insmod /modules/virtio-gpu.ko || fail "insmod virtio-gpu"

display_ready() {
    [ -e /sys/class/graphics/fb0/virtual_size ] || return 1
    for c in /sys/class/drm/card*-*; do
        [ -e "$c/status" ] || continue
        [ "$(cat "$c/status")" = connected ] && [ -n "$(cat "$c/modes")" ] && return 0
    done
    return 1
}
tries=0
until display_ready; do
    tries=$((tries + 1))
    [ "$tries" -le 15 ] || fail "no connected DRM connector with a mode and fb0"
    sleep 1
done

kernel=$(uname -r) || fail "uname"
emit kernel "$kernel"
emit_file cpu_online /sys/devices/system/cpu/online
emit_file clocksource /sys/devices/system/clocksource/clocksource0/current_clocksource

lines=$(grep arch_timer /proc/interrupts) || fail "no arch_timer interrupt"
emit_lines interrupt "$lines"
lines=$(grep -E 'System RAM|[Rr]eserved' /proc/iomem) || fail "no RAM in iomem"
emit_lines iomem "$lines"
lines=$(cat /sys/kernel/debug/memblock/reserved) || fail "read memblock"
emit_lines memblock_reserved "$lines"
lines=$(dmesg | grep -E 'GICv3|arch_timer') || fail "no GICv3 or arch_timer in dmesg"
emit_lines dmesg "$lines"

for d in /sys/bus/virtio/devices/virtio*; do
    [ -e "$d" ] || fail "no virtio devices"
    path=$(readlink -f "$d") || fail "readlink $d"
    parent=${path%/*}
    parent=${parent##*/}
    case $parent in
        *.virtio_mmio) ;;
        *) fail "${d##*/} is on $parent, not virtio-mmio" ;;
    esac
    device=$(cat "$d/device") || fail "read $d/device"
    features=$(cat "$d/features") || fail "read $d/features"
    driver=none
    if [ -e "$d/driver" ]; then
        driver=$(readlink -f "$d/driver") || fail "readlink $d/driver"
        driver=${driver##*/}
    fi
    emit virtio "${d##*/} base=0x${parent%%.*} device=$device driver=$driver features=$features"
done

emit_file vda_size /sys/block/vda/size
emit_file vda_logical_block_size /sys/block/vda/queue/logical_block_size
emit_file vda_write_cache /sys/block/vda/queue/write_cache
emit_file eth0_mtu /sys/class/net/eth0/mtu

for c in /sys/class/drm/card*-*; do
    status=$(cat "$c/status") || fail "read $c/status"
    read -r mode < "$c/modes" || mode=none
    emit drm "${c##*/} status=$status mode=$mode"
done
emit_file fb0_virtual_size /sys/class/graphics/fb0/virtual_size

gzip -c < /sys/firmware/fdt > /fdt.gz || fail "read /sys/firmware/fdt"
echo "ORACLE FDT_BEGIN"
base64 /fdt.gz || fail "base64"
echo "ORACLE FDT_END"
echo "ORACLE DONE"
sleep 1
poweroff -f
fail "poweroff"
INIT
}

build() {
    local tool sha deb applet stage=$tmp/stage drivers=./lib/modules/$kver/kernel/drivers
    for tool in awk cpio curl dpkg-deb gpgv gzip sha256sum tar xz zstd; do
        command -v "$tool" > /dev/null || fail "no $tool"
    done
    [[ -r $keyring ]] || fail "no keyring at $keyring (set UBUNTU_KEYRING)"
    rm -f "$out"/{Image,initrd.gz}

    fetch dists/noble/InRelease verify_release
    sha=$(awk -v path="$index" '
        /^[^ ]/ { on = ($1 == "SHA256:") }
        on && $3 == path { print $1 }' "$tmp/Release")
    [[ $sha == "$index_sha" ]] || fail "InRelease does not list the pinned $index"
    fetch "dists/noble/$index" verify "$index_sha"
    for deb in "$busybox_deb" "$image_deb" "$modules_deb"; do
        sha=$(deb_sha "$deb")
        fetch "$deb" verify "$sha"
    done

    unpack "$image_deb" "$tmp/image" "./boot/vmlinuz-$kver"
    gzip -dc < "$tmp/image/boot/vmlinuz-$kver" > "$tmp/Image"
    [[ $(dd if="$tmp/Image" bs=1 skip=56 count=4 status=none | tr -d '\0') == ARMd ]] \
        || fail "vmlinuz-$kver is not an arm64 Image"

    unpack "$busybox_deb" "$tmp/busybox" ./usr/bin/busybox
    unpack "$modules_deb" "$tmp/modules" \
        "$drivers/virtio/virtio_dma_buf.ko.zst" "$drivers/gpu/drm/virtio/virtio-gpu.ko.zst"
    mkdir -p "$stage"/{bin,dev,modules,proc,sys}
    cp "$tmp/busybox/usr/bin/busybox" "$stage/bin/busybox"
    for applet in sh base64 cat dmesg grep gzip insmod mount poweroff readlink sleep uname; do
        ln -s busybox "$stage/bin/$applet"
    done
    zstd -q -dc "$tmp/modules/$drivers/virtio/virtio_dma_buf.ko.zst" > "$stage/modules/virtio_dma_buf.ko"
    zstd -q -dc "$tmp/modules/$drivers/gpu/drm/virtio/virtio-gpu.ko.zst" > "$stage/modules/virtio-gpu.ko"
    write_init > "$stage/init"
    chmod 755 "$stage/init" "$stage/bin/busybox"
    (cd "$stage" && find . -print0 | LC_ALL=C sort -z \
        | cpio --null --create --format=newc --owner=+0:+0 --quiet) | gzip -9n > "$tmp/initrd.gz"

    mv "$tmp/Image" "$tmp/initrd.gz" "$out/"
    echo "built $out/Image and $out/initrd.gz"
}

[[ $# == 0 || ( $# == 1 && $1 == build ) ]] || { echo "usage: $0 [build]" >&2; exit 2; }
mkdir -p "$out"
exec 9> "$out/lock"
flock -x -w 600 9 || fail "$out/lock is busy"
tmp=$(mktemp -d "$out/tmp.XXXXXX")
trap 'rm -rf "$tmp"' EXIT
build
[[ $# == 0 ]] || exit 0
# Keep the lock while the probe uses the images, but do not let a stray QEMU inherit it.
python3 -B "$root/scripts/arm64_linux_probe.py" 9<&-
