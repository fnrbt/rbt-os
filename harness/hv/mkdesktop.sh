#!/usr/bin/env bash
# Build a local, offline Xorg desktop from the pinned guest kernel modules.
# tools/build/b run bash harness/hv/mkdesktop.sh OUT.cpio.gz
# tools/build/b run bash harness/hv/mkdesktop.sh --root EMPTY_DIRECTORY
set -euo pipefail
: "${B_PIN_DIR:?run through tools/build/b run}" "${MODROOT:?}" "${KVER:?}" "${BUSYBOX:?}"
repo=$(cd "$(dirname "$0")/../.." && pwd)
managed=0 agent=0 oracle=0
if [[ $# == 2 ]]; then
    case $1 in
        --agent) agent=1; shift ;;
        --agent-oracle) agent=1; oracle=1; shift ;;
        --managed) managed=1; shift ;;
        --managed-agent) managed=1; agent=1; shift ;;
        --managed-agent-oracle) managed=1; agent=1; oracle=1; shift ;;
    esac
fi
[[ $# == 1 || ( $# == 2 && $1 == --root ) ]] || { echo 'usage: mkdesktop.sh [--agent|--agent-oracle|--managed|--managed-agent|--managed-agent-oracle] OUT.cpio.gz | --root EMPTY_DIRECTORY' >&2; exit 2; }
if [[ $1 == --root ]]; then
    root=$2
    mkdir -p "$root"
    [[ -z $(ls -A "$root") ]] || { echo 'root directory must be empty' >&2; exit 2; }
    root=$(realpath "$root")
    work=$(mktemp -d "${B_STORE:?}/desktop-build.XXXXXXXX")
else
    out=$(realpath -m "$1")
    work=$(mktemp -d "${TMPDIR:-${B_STORE:?}}/desktop-build.XXXXXXXX")
    root=$work/root
    mkdir -p "$root"
fi
trap 'rm -rf "$work"' EXIT
mkdir -p "$root"/{bin,sbin,proc,sys,dev,run,tmp,etc/X11,usr/bin,usr/lib/xorg/modules,usr/share,lib/modules}
chmod 1777 "$root/tmp"
cp -L "$BUSYBOX" "$root/bin/busybox"
for app in sh mount mkdir cat sleep grep insmod poweroff setsid sha256sum sync; do ln -s busybox "$root/bin/$app"; done
# Preserve requested library names even when the host uses merged-/usr symlinks.
copy_file() {
    local f=$1
    [[ -e $f ]] || { echo "missing desktop dependency: $f" >&2; exit 1; }
    [[ -e $root$f ]] && return
    mkdir -p "$root$(dirname "$f")"
    cp -L "$f" "$root$f"
}
copy_elf() {
    local f=$1 dep
    copy_file "$f"
    while IFS= read -r dep; do [[ -z $dep ]] || copy_file "$dep"; done < <(ldd "$f" | awk '/=> \// {print $3} /^[[:space:]]*\// {print $1}')
}
for f in /usr/lib/xorg/Xorg /usr/bin/xterm /usr/bin/marco /usr/bin/xkbcomp /usr/bin/xdpyinfo /usr/bin/xrandr /usr/bin/udevadm /usr/lib/xorg/modules/drivers/modesetting_drv.so /usr/lib/xorg/modules/input/libinput_drv.so /usr/lib/xorg/modules/extensions/libglx.so; do copy_elf "$f"; done
if ((managed)); then
    copy_elf /usr/bin/xsetroot
    copy_elf /usr/bin/xprop
fi
ln -s /usr/bin/udevadm "$root/usr/bin/systemd-udevd"
mkdir -p "$root/usr/lib/udev/rules.d"
printf '%s\n' 'SUBSYSTEM=="input", ENV{ID_INPUT}=="", IMPORT{builtin}="input_id"' > "$root/usr/lib/udev/rules.d/60-input-id.rules"
ln -s /usr/lib/xorg/Xorg "$root/usr/bin/Xorg"
# Xorg loads libgbm and its software DRI driver dynamically.
for f in /usr/lib/x86_64-linux-gnu/libgbm.so.1 /usr/lib/x86_64-linux-gnu/dri/swrast_dri.so; do copy_elf "$f"; done
for d in /usr/share/X11/xkb /usr/share/X11/locale /usr/share/glib-2.0/schemas /usr/share/themes/Atlanta /usr/share/libinput /etc/fonts /usr/share/fonts/truetype/dejavu; do
    if [[ -d $d ]]; then mkdir -p "$root$(dirname "$d")"; cp -a "$(realpath "$d")" "$root$d"; fi
done
printf "[org.mate.Marco.general]\ntheme='Atlanta'\n" > "$root/usr/share/glib-2.0/schemas/99-desktop.gschema.override"
glib-compile-schemas "$root/usr/share/glib-2.0/schemas"
mkdir -p "$root/usr/share/fonts/X11"
cp -a /usr/share/fonts/X11/misc "$root/usr/share/fonts/X11/"
cp -a /usr/share/X11/rgb.txt "$root/usr/share/X11/"
# Explicit ordered insmods make the image independent of host modprobe configuration.
: > "$root/etc/desktop-modules"
modules=(virtio_pci virtio_mmio virtio_gpu virtio_input)
if ((agent)); then modules+=(virtio_console); fi
if ((oracle && !managed)); then modules+=(virtio_blk virtio_net); fi
if ((agent && !oracle && !managed)); then modules+=(vmw_vsock_virtio_transport); fi
for mod in "${modules[@]}"; do
    modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$mod" | awk '$1 == "insmod" {print $2}'
done | awk '!seen[$0]++' > "$work/modules"
while IFS= read -r f; do
    name=${f##*/}; name=${name%%.ko*}.ko
    case $f in *.zst) zstd -qdc "$f" > "$root/lib/modules/$name" ;; *.xz) xz -dc "$f" > "$root/lib/modules/$name" ;; *.ko) cp "$f" "$root/lib/modules/$name" ;; *) echo "unknown module $f" >&2; exit 1 ;; esac
    echo "/lib/modules/$name" >> "$root/etc/desktop-modules"
done < "$work/modules"
TMPDIR=$work cc -O2 -Wall -Wextra "$repo/harness/hv/desktop_capture.c" -o "$root/usr/bin/desktop-capture" -lX11 -l:libXfixes.so.3
TMPDIR=$work cc -O2 -Wall -Wextra "$repo/harness/hv/desktop_resize.c" -o "$root/usr/bin/desktop-resize" -lX11 -l:libXrandr.so.2
binaries=("$root/usr/bin/desktop-capture" "$root/usr/bin/desktop-resize")
if ((agent)); then
    TMPDIR=$work cc -O2 -Wall -Wextra -Werror -DAGENT13_X11 "$repo/harness/hv/agent13/agent.c" -o "$root/agent13" -lX11 -l:libXfixes.so.3
    TMPDIR=$work cc -static -O2 -Wall -Wextra -Werror "$repo/harness/hv/agent13/app.c" -o "$root/agent13-app"
    binaries+=("$root/agent13")
fi
if ((agent && !oracle && !managed)); then
    TMPDIR=$work cc -O2 -Wall -Wextra -Werror "$repo/user/linux-guest/rbt_portal_shim.c" -o "$root/usr/bin/rbt-portal-shim"
    binaries+=("$root/usr/bin/rbt-portal-shim")
fi
if ((oracle)); then
    TMPDIR=$work cc -O2 -Wall -Wextra -Werror "$repo/harness/hv/agent13/desktop_oracle.c" -o "$root/usr/bin/agent13-oracle" -lX11
    binaries+=("$root/usr/bin/agent13-oracle")
fi
for exe in "${binaries[@]}"; do
    while IFS= read -r dep; do [[ -z $dep ]] || copy_file "$dep"; done < <(ldd "$exe" | awk '/=> \// {print $3} /^[[:space:]]*\// {print $1}')
done
if ((managed)); then
    install -m 0755 "$repo/harness/hv/managed_init.sh" "$root/sbin/init"
    install -m 0755 "$repo/harness/hv/desktop_init.sh" "$root/usr/bin/managed-x-start"
    install -m 0755 "$repo/harness/hv/managed_xterm.sh" "$root/usr/bin/managed-xterm"
else
    install -m 0755 "$repo/harness/hv/desktop_init.sh" "$root/sbin/init"
    if ((oracle)); then install -m 0755 "$repo/harness/hv/home_devices.sh" "$root/usr/bin/home-devices"; fi
    install -m 0755 "$repo/harness/hv/desktop_proof.sh" "$root/usr/bin/proof"
    install -m 0755 "$repo/harness/hv/desktop_snap.sh" "$root/usr/bin/snap"
    install -m 0755 "$repo/harness/hv/desktop_commands.sh" "$root/usr/bin/desktop-command"
    for command in film term again finish; do ln -s desktop-command "$root/usr/bin/$command"; done
fi
ln -s /sbin/init "$root/init"
if [[ ${1} != --root ]]; then
    mkdir -p "$(dirname "$out")"
    (cd "$root"; find . -print0 | cpio --null -o -H newc --quiet | gzip -n) > "$out"
    echo "desktop initramfs: $out"
fi
