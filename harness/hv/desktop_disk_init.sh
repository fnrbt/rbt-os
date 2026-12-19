#!/bin/busybox sh
# PID 1 in the initramfs. The pinned Linux kernel includes virtio-mmio,
# virtio-blk, devtmpfs and ext4, so no modules are needed before switch_root.
bb=/bin/busybox
fail() {
    printf 'HV-DESKTOP-ROOT-FAIL: %s\n' "$*" >&2
    "$bb" halt -f
    exit 1
}

"$bb" mount -t proc proc /proc || fail proc
"$bb" mount -t sysfs sysfs /sys || fail sysfs
"$bb" mount -t devtmpfs devtmpfs /dev || fail devtmpfs
root=/dev/vda
for opt in $("$bb" cat /proc/cmdline); do
    case "$opt" in root=/dev/*) root=${opt#root=} ;; esac
done
left=10
while [ ! -b "$root" ] && [ "$left" -gt 0 ]; do
    "$bb" sleep 1
    left=$((left - 1))
done
[ -b "$root" ] || fail "missing block device $root"
"$bb" mount -t ext4 -o rw "$root" /newroot || fail "mount $root"
[ -x /newroot/sbin/init ] || fail 'missing executable /sbin/init on ext4'
for fs in dev proc sys; do
    "$bb" mount --move "/$fs" "/newroot/$fs" || fail "move /$fs"
done
exec "$bb" switch_root /newroot /sbin/init
