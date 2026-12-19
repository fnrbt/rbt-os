#!/usr/bin/env bash
# Fetch pinned Alpine inputs to an explicitly delegated cache, then run both proofs.
set -euo pipefail
: "${B_PIN_DIR:?run through tools/build/b run}" "${DISTRO_CACHE:?set DISTRO_CACHE to an absolute directory}" "${TMPDIR:?set TMPDIR to an absolute directory}"
[[ $DISTRO_CACHE == /* && $TMPDIR == /* ]] || { echo 'DISTRO_CACHE and TMPDIR must be absolute' >&2; exit 2; }
mkdir -p "$DISTRO_CACHE"
fetch() {
    local name=$1 url=$2 digest=$3 limit=$4 path=$DISTRO_CACHE/$1 tmp
    if [[ -e $path ]]; then
        if echo "$digest  $path" | sha256sum -c --status; then return; fi
        echo "input digest mismatch (repository index may have drifted): $path" >&2
        exit 1
    fi
    tmp=$(mktemp "$DISTRO_CACHE/.download.XXXXXXXX")
    if ! curl -fsSL --connect-timeout 10 --max-time 90 --max-filesize "$limit" -o "$tmp" "$url"; then
        rm -f "$tmp"; echo "download failed: $url" >&2; exit 1
    fi
    if ! echo "$digest  $tmp" | sha256sum -c --status; then
        rm -f "$tmp"; echo "input digest mismatch (repository index may have drifted): $url" >&2; exit 1
    fi
    mv -n -- "$tmp" "$path"
    rm -f "$tmp"
    echo "$digest  $path" | sha256sum -c --status || { echo "cache input changed: $path" >&2; exit 1; }
}
base=https://dl-cdn.alpinelinux.org/alpine/v3.21
fetch alpine-minirootfs-3.21.3-x86_64.tar.gz "$base/releases/x86_64/alpine-minirootfs-3.21.3-x86_64.tar.gz" 1a694899e406ce55d32334c47ac0b2efb6c06d7e878102d1840892ad44cd5239 5000000
fetch APKINDEX.tar.gz "$base/main/x86_64/APKINDEX.tar.gz" 3150abbb112bc59b83b6472b832e1e7f31b0b7513fb31abf976c697f593fb144 6000000
fetch tree-2.2.1-r0.apk "$base/main/x86_64/tree-2.2.1-r0.apk" f47cd066e259243d6c34023cf24a6164a219831adda2e3cbaee31cb39b710fae 100000
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d "$TMPDIR/distro-claim.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
bash "$here/build.sh" "$work/root.ext4" "$DISTRO_CACHE/alpine-minirootfs-3.21.3-x86_64.tar.gz" "$DISTRO_CACHE/APKINDEX.tar.gz" "$DISTRO_CACHE/tree-2.2.1-r0.apk"
case ${1:-distro} in
    distro)
        bash "$here/run.sh" oracle "$work/root.ext4"
        bash "$here/run.sh" nested "$work/root.ext4" ;;
    desktop)
        export HV_DESKTOP_ROOT="$work/root.ext4" GRAPHICS=1 RBT_OPERATOR=1 AGENT13=1
        export MANAGERS=2 PCI=0 GUEST_RAM_MIB=256 TIMEOUT=240
        for phase in fresh rollback; do
            HV_COW=$phase bash "$here/../hv_managed.sh" nested
        done ;;
    *) echo 'usage: claim.sh [distro|desktop]' >&2; exit 2 ;;
esac
