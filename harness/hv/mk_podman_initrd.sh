#!/usr/bin/env bash
# Ubuntu 24.04 amd64. Download packages into a scratch tree, never install them.
# podman save --format oci-archive -o sdk.tar localhost/rbt-posix-sdk:system-linux-v1
# bash harness/hv/mk_podman_initrd.sh sdk.tar initrd.gz
set -euo pipefail
repo=$(cd "$(dirname "$0")/../.." && pwd)
sdk=$(realpath "$1")
out=$(realpath -m "$2")
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cd "$work"
apt-get download podman crun conmon netavark golang-github-containers-common libsubid4 libgpgme11t64
for deb in *.deb; do dpkg-deb -x "$deb" root; done
mkdir -p root/{opt,root,var/tmp,lib,lib64}
chmod 1777 root/var/tmp
printf 'root:x:0:0:root:/root:/bin/sh\nnobody:x:65534:65534:nobody:/:/bin/false\n' >root/etc/passwd
printf 'root:x:0:\nnogroup:x:65534:\n' >root/etc/group
printf '127.0.0.1 localhost\n' >root/etc/hosts
: >root/etc/resolv.conf
printf '[engine]\ncgroup_manager="cgroupfs"\nevents_logger="file"\nruntime="crun"\n[network]\nnetwork_backend="netavark"\n' >root/etc/containers/containers.conf
printf '[storage]\ndriver="overlay"\nrunroot="/run/containers/storage"\ngraphroot="/var/lib/containers/storage"\n' >root/etc/containers/storage.conf
for exe in root/usr/bin/{podman,conmon,crun} root/usr/lib/podman/netavark; do
    LD_LIBRARY_PATH="$PWD/root/usr/lib/x86_64-linux-gnu" ldd "$exe" >deps
    while read -r name arrow src rest; do
        if [[ $arrow == '=>' ]]; then
            [[ $src == /* ]] || { echo "missing $name for $exe" >&2; exit 1; }
            install -m755 "$src" "root/lib/$name"
        elif [[ $name == /* ]]; then
            install -Dm755 "$name" "root$name"
        fi
    done <deps
done
# OCI blobs are already compressed. A second newc archive avoids recompressing them.
INCLUDE_KMODS=1 LINUX_GUEST_ROOTFS="$PWD/root" bash "$repo/scripts/build_linux_guest_initrd.sh" "$out"
truncate -s '%4' "$out"
ln "$sdk" root/opt/rbt-posix-sdk.tar || cp "$sdk" root/opt/rbt-posix-sdk.tar
(cd root && printf 'opt\nopt/rbt-posix-sdk.tar\n' | cpio -o -H newc --owner=0:0) >>"$out"
