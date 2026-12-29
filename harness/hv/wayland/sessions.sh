#!/usr/bin/env bash
# Nested Linux desktop integration: EFI=... FLATPAK_ROOTFS=... bash harness/hv/wayland/sessions.sh
# Requires an Ubuntu-compatible rootfs with flatpak, bwrap and dbus-run-session,
# a matching kernel/modules pair and the build_linux_guest_initrd.sh dependencies.
set -euo pipefail
cd "$(dirname "$0")/../../.."
dir=$PWD/harness/hv/wayland
source scripts/hostfiles.sh
export KERNEL=${KERNEL:-${VMLINUZ:-/boot/vmlinuz-$KVER}}
export EFI=${EFI:?supply a desktop EFI}
base=${FLATPAK_ROOTFS:?supply a trusted rootfs with Flatpak}
work=$(mktemp -d "${WORKDIR:-${TMPDIR:-/tmp}}/sessions.XXXXXXXX")
echo "Linux session results: $work"
root=$work/root
trap 'rm -rf "$root"' EXIT
mkdir -p "$root" "$work/esp/EFI/BOOT"
install -m644 "$EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
cp -a "$base/." "$root/"
for path in bin opt; do
    [[ $(realpath -m "$root/$path") == "$root/"* ]] || exit 1
done
proof=$root/opt/proof
mkdir -p "$proof"/{application/{files/bin,export},runtime/{usr/{bin,lib,lib64,etc},files,export}}
proto=${XDG_SHELL_XML:-/usr/share/wayland-protocols/stable/xdg-shell/xdg-shell.xml}
wayland-scanner client-header "$proto" "$work/xdg-shell.h"
wayland-scanner private-code "$proto" "$work/xdg-shell.c"
cc -Wall -Werror -O2 -I"$work" "$dir/session.c" "$work/xdg-shell.c" -l:libX11.so.6 -l:libwayland-client.so.0 -o "$proof/application/files/bin/proof"
install -m755 "$proof/application/files/bin/proof" "$root/bin/proof"
install -m755 "$dir/session.sh" "$root/bin/rbt-guest-session"
while read -r lib; do
    install -m755 "$lib" "$proof/runtime/usr/lib/${lib##*/}"
done < <(ldd "$root/bin/proof" | awk '$2=="=>" && $3~/^\// {print $3}')
install -m755 /lib64/ld-linux-x86-64.so.2 "$proof/runtime/usr/lib64/"
cat >"$proof/runtime/metadata" <<'EOF'
[Runtime]
name=org.rbt.Platform
runtime=org.rbt.Platform/x86_64/stable
sdk=org.rbt.Platform/x86_64/stable
EOF
cat >"$proof/application/metadata" <<'EOF'
[Application]
name=org.rbt.Proof
runtime=org.rbt.Platform/x86_64/stable
sdk=org.rbt.Platform/x86_64/stable
command=proof
EOF
LINUX_GUEST_ROOTFS=$root INCLUDE_KMODS=1 INCLUDE_XWAYLAND=1 bash scripts/build_linux_guest_initrd.sh "$work/initrd.gz"
python3 scripts/storage/gptmake.py "$work/disk.raw" 32 512 FSCVM-proof:linux:1:16
python3 "$dir/sessions.py" "$work"
