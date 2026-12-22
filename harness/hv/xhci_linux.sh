#!/usr/bin/env bash
# No arguments: Linux reference on stock QEMU. `nested [EFI]`: FSC VMM.
# `enumerate [EFI]` verifies nested enumeration without granting test input.
# An output path alone packs the same Linux guest for another harness.
set -euo pipefail
: "${B_PIN_DIR:?use tools/build/b run}" "${MODROOT:?}" "${VMLINUZ:?}" "${BUSYBOX:?}"
root=$(cd "$(dirname "$0")/../.." && pwd)
mkdir -p "$root/.cache"
work=$(mktemp -d "$root/.cache/xhci.XXXXXXXX")
trap 'rm -rf "$work/root" "$work/initrd.gz" "$work/esp"' EXIT
r=$work/root
mkdir -p "$r"/{bin,proc,sys,dev}
cp "$BUSYBOX" "$r/bin/busybox"
TMPDIR=$work cc -static -O2 -Wall -Wextra -Werror "$root/harness/hv/xhci_input.c" -o "$r/xhci-check"
for module in xhci_pci usbhid hid_generic evdev; do
    /usr/sbin/modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$module"
done | awk '$1 == "insmod" && !seen[$2]++ {print $2}' > "$work/modules"
while IFS= read -r path; do
    name=${path##*/}; name=${name%%.ko*}.ko
    case $path in
        *.ko.zst) zstd -dc "$path" > "$r/$name" ;;
        *.ko.xz) xz -dc "$path" > "$r/$name" ;;
        *.ko) cp "$path" "$r/$name" ;;
        *) exit 1 ;;
    esac
    echo "$name"
done < "$work/modules" > "$r/load"
cat > "$r/init" <<'EOF'
#!/bin/busybox sh
set -eu
export PATH=/bin
/bin/busybox --install -s /bin
trap 'poweroff -f; halt -f' EXIT
mount -t proc proc /proc
mount -t sysfs sys /sys
mount -t devtmpfs dev /dev
# Avoid thousands of nested UART exits for early boot info. Preserve warnings
# throughout boot and enable all console records before testing the driver.
dmesg -n 8
while IFS= read -r mod; do insmod "/$mod"; done < /load
# Use a single printk record so the nested UART cannot split the markers.
[ "$(cat /proc/sys/kernel/printk_devkmsg)" = on ] || echo on >/proc/sys/kernel/printk_devkmsg
set -o pipefail
set --
for opt in $(cat /proc/cmdline); do
    [ "$opt" != hvxhci=enumerate ] || set -- enumerate
done
/xhci-check "$@" 2>&1 | while IFS= read -r line; do printf '<6>%s\n' "$line" >/dev/kmsg; done
EOF
chmod +x "$r/init"
(cd "$r"; find . -print0 | cpio --null -o -H newc --quiet | gzip -n) > "$work/initrd.gz"
qemu=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
if [[ ( ${1:-} == nested || ${1:-} == enumerate ) && $# -le 2 ]]; then
    efi=${2:-${B_PIN_EFI:?missing pinned EFI}}
    : "${OVMF_CODE:?missing pinned OVMF}"
    mkdir -p "$work/esp/EFI/BOOT"
    cp "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    printf 'Nested Linux xHCI logs: %s\n' "$work"
    cd "$work"
    "$root/tools/build/b" vm --mem 2048 --kvm --max 120 --tag xhci-nested -- \
        python3 -I "$root/harness/hv/xhci_oracle.py" "$qemu" "$VMLINUZ" "$OVMF_CODE" "$1"
elif [[ $# == 1 ]]; then
    mv "$work/initrd.gz" "$1"
elif [[ $# == 0 ]]; then
    printf 'Linux xHCI logs: %s\n' "$work"
    cd "$work"
    "$root/tools/build/b" vm --mem 512 --kvm --max 60 --tag xhci-linux -- \
        python3 -I "$root/harness/hv/xhci_oracle.py" "$qemu" "$VMLINUZ"
else
    exit 2
fi
