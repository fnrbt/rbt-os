#!/usr/bin/env bash
# Create a self-contained, unprivileged ext4 image from the three pinned inputs.
set -euo pipefail
[[ $# == 4 ]] || { echo "usage: $0 IMAGE MINIROOT APKINDEX TREE_APK" >&2; exit 2; }
out=$(realpath -m -- "$1"); mini=$(realpath -e -- "$2"); index=$(realpath -e -- "$3"); package=$(realpath -e -- "$4")
[[ ! -e $out && ! -L $out ]] || { echo "output already exists: $out" >&2; exit 1; }
check() { echo "$1  $2" | sha256sum -c --status || { echo "wrong input digest: $2" >&2; exit 1; }; }
check 1a694899e406ce55d32334c47ac0b2efb6c06d7e878102d1840892ad44cd5239 "$mini"
check 3150abbb112bc59b83b6472b832e1e7f31b0b7513fb31abf976c697f593fb144 "$index"
check f47cd066e259243d6c34023cf24a6164a219831adda2e3cbaee31cb39b710fae "$package"
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d "${TMPDIR:?set TMPDIR to an absolute scratch directory}/distro-build.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
mkdir "$work/root"
tar --no-same-owner -xzf "$mini" -C "$work/root"
root=$work/root
mkdir -p "$root"/{proc,sys,dev,run,tmp,var/lib/fsc,media/fsc-repo/x86_64}
cp "$index" "$root/media/fsc-repo/x86_64/APKINDEX.tar.gz"
cp "$package" "$root/media/fsc-repo/x86_64/tree-2.2.1-r0.apk"
printf '%s\n' /media/fsc-repo > "$root/etc/apk/repositories"
rm -f "$root/sbin/init"
install -m 0755 "$here/init.sh" "$root/sbin/init"
truncate -s 128M "$work/root.ext4"
tar --numeric-owner --owner=0 --group=0 -C "$root" -cf - . | mke2fs -q -t ext4 -b 4096 -m 0 -L fsc-distro -d - -E root_owner=0:0 "$work/root.ext4"
ln -T -- "$work/root.ext4" "$out"
