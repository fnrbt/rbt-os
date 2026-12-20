#!/usr/bin/env bash
# Two QEMU consoles select independent physical HID sources, not guest input injection.
set -euo pipefail
cd "$(dirname -- "${BASH_SOURCE[0]}")/.."
mode=${1:-all}
case "$mode" in linux|native|all) ;; *) echo "usage: $0 [linux|native|all]" >&2; exit 2 ;; esac
B=$PWD/tools/build/b
if [[ -z ${B_PIN_DIR:-} ]]; then
    pins='qemu nonative'
    [[ $mode == linux ]] || pins='efi qemu nonative'
    B_PINS="$pins" exec "$B" run --timeout 110 bash scripts/test_xhci_multihid.sh "$mode"
fi
source scripts/hostfiles.sh
base=${WORKDIR:-$PWD/.cache}
mkdir -p "$base"
work=$(mktemp -d -p "$base" xhci-multihid.XXXXXX)
run() {
    local guest=$1
    shift
    local serial=$work/$guest.log
    if ! python3 -I scripts/test_xhci_multihid.py "$guest" "$serial" \
        "$B" vm --tag "multihid-$guest" --max 48 -- \
        "${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=tcg,i8042=off -smp 1 -m 512 \
        -nodefaults -device VGA,id=panel -device secondary-vga,id=dock \
        -device qemu-xhci,id=xhci -device usb-hub,bus=xhci.0,port=1,id=root-hub \
        -device usb-kbd,bus=xhci.0,port=1.1,display=panel \
        -device usb-tablet,bus=xhci.0,port=1.2,display=panel \
        -device usb-hub,bus=xhci.0,port=1.3,id=dock-hub \
        -device usb-kbd,bus=xhci.0,port=1.3.1,display=dock,id=dock-key \
        -device usb-mouse,bus=xhci.0,port=1.3.2,id=dock-mouse \
        -display none -monitor none -qmp stdio -serial "file:$serial" -no-reboot "$@"; then
        tail -n 50 "$serial" >&2 || true
        echo "Multi-HID logs: $work" >&2
        exit 1
    fi
}
if [[ $mode != native ]]; then
    [[ -r $VMLINUZ && -x $BUSYBOX ]]
    mkdir -p "$work/initrd"/{dev,sys,proc,bin}
    cp "$BUSYBOX" "$work/initrd/bin/busybox"
    deps=$(modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends -a xhci_pci usbhid hid_generic evdev)
    while read -r action path _; do
        [[ $action == insmod ]] || continue
        name=${path##*/}
        name=${name%.zst}
        name=${name%.xz}
        [[ ! -e $work/initrd/$name ]] || continue
        case "$path" in
            *.zst) zstd -dc -- "$path" ;;
            *.xz) xz -dc -- "$path" ;;
            *) cat -- "$path" ;;
        esac > "$work/initrd/$name"
        printf '/%s\n' "$name"
    done <<< "$deps" > "$work/initrd/modules"
    cat > "$work/initrd/init" <<'GUEST'
#!/bin/busybox sh
set -eu
/bin/busybox --install -s /bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev
while read -r module; do insmod "$module"; done < /modules
watch() (
    tag=$1
    port=$2
    for i in $(seq 1 150); do
        node=$(find -L /sys/bus/usb/devices/*-"$port" -name 'event[0-9]*' 2>/dev/null | head -1)
        [ -n "$node" ] && [ -c "/dev/input/${node##*/}" ] && break
        sleep 0.1
    done
    exec 3<"/dev/input/${node##*/}"
    echo "[EV] $tag ready"
    # x86_64 struct input_event: type, code, value follow the timestamp.
    while data=$(dd bs=24 count=1 <&3 2>/dev/null | od -An -j16 -N8 -tu2 2>/dev/null); do
        set -- $data
        [ "$#" = 4 ] || break
        if [ "$1" = 1 ] || [ "$1" = 2 ] || [ "$1" = 3 ]; then
            value=$(( $3 + ($4 << 16) ))
            if [ "$value" -gt 2147483647 ]; then value=$((value - 4294967296)); fi
            echo "[EV] $tag $1 $2 $value"
        fi
    done
    # Wait for sysfs removal before opening the same port again. A new
    # incarnation may have the same event minor as the one that just died.
    while [ -e "$node" ]; do sleep 0.02; done
    echo "[EV] $tag gone"
)
watch panel-key 1.1 &
watch tablet 1.2 &
(for n in 1 2 3; do watch "dock-key-$n" 1.3.1; done) &
(for n in 1 2 3 4; do watch "mouse-$n" 1.3.2; done) &
wait
poweroff -f
GUEST
    chmod +x "$work/initrd/init"
    (cd "$work/initrd" && find . -print0 | cpio --quiet --null -o -H newc | gzip -1) > "$work/linux.cpio.gz"
    run linux -kernel "$VMLINUZ" -initrd "$work/linux.cpio.gz" -append 'console=ttyS0 quiet panic=1'
fi
if [[ $mode != linux ]]; then
    [[ -s ${B_PIN_EFI:-} && ${B_PIN_EFI_COMPILER:-} == rbt ]] || { echo 'Missing pinned RBT EFI' >&2; exit 2; }
    mkdir -p "$work/esp/EFI/BOOT"
    cp "$B_PIN_EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    cp "$OVMF_VARS" "$work/vars.fd"
    chmod u+w "$work/vars.fd"
    run native -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "if=pflash,format=raw,file=$work/vars.fd" -drive "format=raw,file=fat:rw:$work/esp"
fi
rm -rf -- "$work"
