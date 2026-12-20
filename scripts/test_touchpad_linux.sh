#!/usr/bin/env bash
# Compare the native gesture code to libinput (>=1.19) using a Linux VM with
# CONFIG_INPUT_UINPUT=y. 'prepare FILE' and 'run FILE' can use separate hosts.
set -euo pipefail
cd "$(dirname -- "${BASH_SOURCE[0]}")/.."
work=$(mktemp -d "${WORKDIR:-${TMPDIR:-/tmp}}/touchpad.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
prepare() {
    local root=$work/root lib prefix=${LIBINPUT_PREFIX:-/usr}
    local libdir=$prefix/lib/x86_64-linux-gnu
    local -x LD_LIBRARY_PATH=$libdir${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}
    mkdir -p "$root"/{bin,dev,sys,proc,run/udev/data,usr/share,lib64}
    cp "${BUSYBOX:-/usr/bin/busybox}" "$root/bin/busybox"
    cp -r "$prefix/share/libinput" "$root/usr/share/"
    dotnet fsi --exec scripts/test_touchpad.fsx --linux "$root/frames"
    gcc -O2 -Wall -I"$prefix/include" -L"$libdir" \
        scripts/test_touchpad_linux.c -linput -o "$root/bin/compare"
    # Build an isolated runtime even with privately unpacked libinput packages.
    while read -r lib; do cp -L "$lib" "$root/lib64/"; done < <(
        ldd "$root/bin/compare" | awk '$2 == "=>" && $3 ~ /^\// { print $3 } $1 ~ /^\// { print $1 }')
    cat > "$root/init" <<'INIT'
#!/bin/busybox sh
/bin/busybox mount -t proc proc /proc
/bin/busybox mount -t sysfs sysfs /sys
/bin/busybox mount -t devtmpfs devtmpfs /dev
LD_LIBRARY_PATH=/lib64 /bin/compare < /frames
/bin/busybox poweroff -f
INIT
    chmod +x "$root/init"
    (cd "$root" && find . -print0 | cpio --quiet --null -o -H newc | gzip -1) > "$1"
}
run() {
    : "${VMLINUZ:?set VMLINUZ to a readable guest kernel with built-in uinput}"
    tools/build/b vm --tag touchpad-linux --max 35 -- timeout 30 "${QEMU_BIN:-qemu-system-x86_64}" \
        -machine q35,accel=kvm:tcg -nodefaults -m 512 -display none -no-reboot -serial stdio \
        -kernel "$VMLINUZ" -initrd "$1" -append 'console=ttyS0 quiet panic=1' | tee "$work/serial"
    grep -Eq '^PASS: [1-9][0-9]* Linux libinput gesture comparisons' "$work/serial"
}
case ${1:-all} in
    all) prepare "$work/linux.gz"; run "$work/linux.gz" ;;
    prepare) prepare "${2:?missing initrd output path}" ;;
    run) run "${2:?missing initrd path}" ;;
    *) echo "usage: $0 [all|prepare FILE|run FILE]" >&2; exit 2 ;;
esac
