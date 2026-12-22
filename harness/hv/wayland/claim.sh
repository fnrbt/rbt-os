#!/usr/bin/env bash
# Pinned Linux oracle: local libwayland then a guest over private virtio hvc0.
set -euo pipefail
umask 077
: "${B_PIN_DIR:?run through tools/build/b run}" "${B_SOCK_DIR:?}" "${VMLINUZ:?}" "${MODROOT:?}" "${KVER:?}" "${BUSYBOX:?}"
dir=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$dir/../../.." && pwd)
work=$(mktemp -d "${TMPDIR:?set an absolute private TMPDIR}/wayland-claim.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/sdk" "$work/bin" "$work/root" "$work/out"
# Exact Ubuntu package, verified before extraction; no installation or ambient
# package-manager state. WAYLAND_DEV_DEB can supply the same verified bytes.
deb=$work/libwayland-dev.deb
if [[ -n ${WAYLAND_DEV_DEB:-} ]]; then cp -- "$WAYLAND_DEV_DEB" "$deb"; else
    curl --fail --silent --show-error --location --proto '=https' --max-time 40 --max-filesize 75830 \
      'https://archive.ubuntu.com/ubuntu/pool/main/w/wayland/libwayland-dev_1.24.0-2_amd64.deb' -o "$deb"
fi
printf '%s  %s\n' a548bfe425ed52952a3f4317e4c18b8d85ae10e9455745ff49062523ba8c177e "$deb" | sha256sum -c -
dpkg-deb -x "$deb" "$work/sdk"
WAYLAND_CFLAGS="-I$work/sdk/usr/include" bash "$dir/build.sh" "$work/bin"
cc -std=c11 -O2 -Wall -Wextra -Werror -static "$dir/guest.c" -o "$work/bin/wayland-guest"
python3 "$dir/oracle.py" "$work/bin/wayland-forward" "$work/bin/wayland-client-proof"
r=$work/root
mkdir -p "$r"/{bin,dev,proc,sys,tmp,modules}
cp -L "$BUSYBOX" "$r/bin/busybox"
cp "$dir/guest_init.sh" "$r/init"; chmod 755 "$r/init"
cp "$work/bin/"* "$r/"
# Include each executable's ELF interpreter and transitive shared libraries,
# preserving absolute names expected by the dynamic linker inside the guest.
copy_lib() { local p=$1; mkdir -p "$r$(dirname "$p")"; cp -L "$p" "$r$p"; }
for exe in "$work/bin/wayland-forward" "$work/bin/wayland-client-proof"; do
    while IFS= read -r dep; do [[ -z $dep ]] || copy_lib "$dep"; done < <(ldd "$exe" | awk '/=> \// {print $3} /^[[:space:]]*\// {print $1}')
done
: > "$r/modules/load"
for name in virtio_pci virtio_console; do
    modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$name" | awk '$1 == "insmod" {print $2}'
done | awk '!seen[$0]++' > "$work/modules"
while IFS= read -r module; do
    name=${module##*/}; name=${name%%.ko*}.ko
    case "$module" in
        *.zst) zstd -qdc "$module" > "$r/modules/$name" ;;
        *.xz) xz -dc "$module" > "$r/modules/$name" ;;
        *.ko) cp "$module" "$r/modules/$name" ;;
        *) echo "unknown module format: $module" >&2; exit 1 ;;
    esac
    echo "$name" >> "$r/modules/load"
done < "$work/modules"
(cd "$r"; find . -print0 | cpio --null -o -H newc --quiet | gzip -n) > "$work/initrd.gz"
qemu=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $qemu ]] || { echo "missing pinned QEMU: $qemu" >&2; exit 1; }
"$root/tools/build/b" vm --kvm --weight 1 --tag wayland-oracle -- \
    python3 -I "$dir/guest_oracle.py" "$qemu" "$VMLINUZ" "$work/initrd.gz" "$B_SOCK_DIR/wayland.sock" "$work/out"
