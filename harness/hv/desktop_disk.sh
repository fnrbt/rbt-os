#!/usr/bin/env bash
# Usage: bash harness/hv/desktop_disk.sh IMAGE ROOTFS_DIR
# ROOTFS_DIR is a staged root (e.g. mkdesktop.sh --root ROOTFS_DIR). Attach
# IMAGE as a raw NVMe drive and set opt/fsc/hv/disk=FSCVM-desktop. The VMM
# exports only the GPT partition, so Linux mounts ext4 directly on /dev/vda.
set -euo pipefail
[[ $# == 2 ]] || { echo "usage: $0 IMAGE ROOTFS_DIR" >&2; exit 2; }
image=$1
root=$(realpath -e -- "$2")
[[ ! -e $image && ! -L $image ]] || { echo "image already exists: $image" >&2; exit 1; }
[[ -x $root/sbin/init && -d $root/dev && -d $root/proc && -d $root/sys ]] || {
    echo 'root requires executable /sbin/init and /dev, /proc, /sys directories' >&2
    exit 1
}

work=$(mktemp -d -- "$(dirname -- "$image")/.desktop-disk.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
export TMPDIR=$work
# Size from the staged tree, with room for the journal, metadata and writes.
# The 32 MiB of filesystem headroom does not have to be allocated on the host.
size=$(du -sb -- "$root")
mib=$(( (${size%%$'\t'*} + 1048575) / 1048576 + 32 ))
start=2048
end=$((start + mib * 2048 - 1))
truncate -s "$((mib + 2))M" "$work/image"
# Normalize staged files to root ownership without chown, mount, or loop.
# Format precisely the partition payload, then write both GPT headers.
tar --numeric-owner --owner=0 --group=0 -C "$root" -cf - . |
    mke2fs -q -t ext4 -b 4096 -m 0 -L fsc-desktop -d - \
        -E "offset=$((start * 512)),root_owner=0:0" "$work/image" "$((mib * 256))"
sgdisk -o -n "1:$start:$end" -t 1:8300 -c 1:FSCVM-desktop "$work/image" >/dev/null
# Atomic installation, and never replace an existing persistent disk.
ln -T -- "$work/image" "$image"
