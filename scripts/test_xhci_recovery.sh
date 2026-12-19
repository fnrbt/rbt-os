#!/usr/bin/env bash
# Opt-in Q35 xHCI qualification, independent of the SMP power profiles.
set -euo pipefail
cd "$(dirname -- "${BASH_SOURCE[0]}")/.."
mode=${1:-all}
pointer=${2:-mouse}
usage() { echo "usage: $0 [linux|native|all] [mouse|tablet]" >&2; exit 2; }
case "$mode" in linux|native|all) ;; *) usage ;; esac
case "$pointer" in mouse|tablet) ;; *) usage ;; esac
if [[ -z ${B_PIN_DIR:-} ]]; then
    pins='qemu nonative'
    [[ $mode == linux ]] || pins='efi qemu nonative'
    B_PINS="$pins" exec tools/build/b run bash scripts/test_xhci_recovery.sh "$mode" "$pointer"
fi
source scripts/hostfiles.sh
base=${WORKDIR:-$PWD/.cache}
mkdir -p "$base"
work=$(mktemp -d -p "$base" xhci-recovery.XXXXXX)
trap 'rm -rf -- "$work"' EXIT
new_disk() {
    truncate -s 0 "$work/disk-a" "$work/disk-b"
    truncate -s 34M "$work/disk-a"
    truncate -s 35M "$work/disk-b"
    printf 'Q35 USB recovery\n' | dd of="$work/disk-a" bs=512 seek=64 conv=notrunc status=none
    dd if="$work/replacement" of="$work/disk-b" bs=$((259 * 512)) seek=1 conv=notrunc status=none
}
check_image() {
    dd if="$work/disk-a" bs=$((259 * 512)) skip=1 count=3 status=none | cmp -- "$work/expected" -
    dd if="$work/disk-b" bs=$((259 * 512)) skip=1 count=1 status=none | cmp -- "$work/replacement" -
}
python3 -I - "$work/expected" "$work/replacement" <<'PY'
import struct
import sys

words = 259 * 512 // 4
with open(sys.argv[1], 'wb') as out:
    for phase in range(3):
        out.write(struct.pack(f'<{words}I', *(0x397251B0 ^ i ^ (phase << 24) for i in range(words))))
with open(sys.argv[2], 'wb') as out:
    out.write(struct.pack(f'<{words}I', *(0x6CB785D3 ^ i for i in range(words))))
PY
common=("${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=tcg,i8042=off,hpet=off
        -global ICH9-LPC.disable_s3=0 -cpu max -smp 1 -m 512 -rtc base=utc,clock=rt -nodefaults
        -device qemu-xhci,id=xhci,addr=04.0 -device usb-hub,bus=xhci.0,port=1,id=hub
        -device usb-hub,bus=xhci.0,port=1.2,id=branch
        -device usb-kbd,bus=xhci.0,port=1.1 -device "usb-$pointer,bus=xhci.0,port=1.2.1"
        -drive "if=none,format=raw,id=medium-a,file=$work/disk-a"
        -drive "if=none,format=raw,id=medium-b,file=$work/disk-b"
        -device usb-storage,bus=xhci.0,port=1.2.2,drive=medium-a,id=stick-a,serial=FSCRECOVERY-A
        -display none -vga none -monitor none -qmp stdio -net none -no-reboot -no-shutdown)

if [[ $mode != native ]]; then
    [[ -r $VMLINUZ && -x $BUSYBOX ]]
    new_disk
    mkdir -p "$work/initrd"/{bin,dev,proc,sys}
    cp "$BUSYBOX" "$work/initrd/bin/busybox"
    cp "$work/expected" "$work/initrd/batches"
    cp "$work/replacement" "$work/initrd/replacement"
    printf '%s\n' "$pointer" > "$work/initrd/pointer"
    ln -s busybox "$work/initrd/bin/sh"
    deps=$(modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends -a xhci_pci usb_storage sd_mod usbhid hid_generic evdev)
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
#!/bin/sh
set -eu
/bin/busybox --install -s /bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev
while read -r module; do insmod "$module"; done < /modules
controller=$(readlink -f /sys/bus/pci/devices/0000:00:04.0)
rtc=/sys/class/rtc/rtc0
boot=$(cat /proc/sys/kernel/random/boot_id)
pointer=$(cat /pointer)
# x86-64 evdev events are 24 bytes, with type/code/value at byte 16.
event() {
    set -- $(dd bs=24 count=1 2>/dev/null | od -An -j16 -N8 -tu2)
    [ "$#" = 4 ] || return 1
    type=$1 code=$2 value=$(( $3 + ($4 << 16) ))
    if [ "$value" -gt 2147483647 ]; then value=$((value - 4294967296)); fi
}
span=$((259 * 512))
find_disk() {
    found=
    for attempt in $(seq 1 80); do
        if [ -r "$disk_port/serial" ] && [ "$(cat "$disk_port/serial")" = "$1" ]; then
            for block in /sys/class/block/sd?; do
                resolved=$(readlink -f "$block")
                case "$resolved" in
                    "$disk_port/"*)
                        found=/dev/${block##*/}
                        if [ -b "$found" ] && [ "$(cat "$block/size")" = "$2" ]; then return; fi
                        ;;
                esac
            done
        fi
        sleep 0.1
    done
    return 1
}
find_hid() {
    for attempt in $(seq 1 80); do
        for root in "$controller"/usb*/[0-9]*-1; do
            [ -r "$root/bDeviceClass" ] && [ "$(cat "$root/bDeviceClass")" = 09 ] || continue
            route=${root##*/}
            branch=$root/$route.2
            [ -r "$branch/bDeviceClass" ] && [ "$(cat "$branch/bDeviceClass")" = 09 ] || continue
            kbd=$(find "$root/$route.1" -name 'event[0-9]*' 2>/dev/null | head -1)
            mouse=$(find "$branch/$route.2.1" -name 'event[0-9]*' 2>/dev/null | head -1)
            if [ -n "$kbd" ] && [ -n "$mouse" ]; then
                disk_port=$branch/$route.2.2
                return
            fi
        done
        sleep 0.1
    done
    return 1
}
check() {
    find_hid
    find_disk FSCRECOVERY-A 69632
    dd if="$found" iflag=direct bs=512 skip=64 count=1 > /sector
    [ "$(head -n 1 /sector)" = 'Q35 USB recovery' ]
    phase=$2
    if [ "$phase" -gt 0 ]; then
        dd if="$found" iflag=direct bs="$span" skip="$phase" count=1 > /actual
        cmp /expected /actual
    fi
    dd if=/batches bs="$span" skip="$phase" count=1 > /expected
    dd if=/expected of="$found" oflag=direct bs="$span" seek="$((phase + 1))" count=1 conv=fsync
    dd if="$found" iflag=direct bs="$span" skip="$((phase + 1))" count=1 > /actual
    cmp /expected /actual

    exec 3<"/dev/input/${kbd##*/}" 4<"/dev/input/${mouse##*/}"
    check_input "$1" "$((64 + phase))" "$((19 + 10 * phase))"
    exec 3<&- 4<&-
    echo "[LINUX XHCI] $1 $route.1 $route.2.1 $route.2.2 disk=259 hid=$pointer"
}
check_input() {
    echo "[LINUX XHCI] $1 input"
    while event <&3; do
        if [ "$type:$code:$value" = "1:$2:1" ]; then break; fi
    done
    [ "$type:$code:$value" = "1:$2:1" ]
    delta=$3
    if [ "$pointer" = tablet ]; then
        axis=3 x=$((701 * delta)) y=$((32767 - 601 * delta))
    else
        axis=2 x=$delta y=$((-delta))
    fi
    got_x=0 got_y=0 got_button=0 got_wheel=0
    while event <&4; do
        case "$type:$code:$value" in
            "$axis:0:$x") got_x=1 ;;
            "$axis:1:$y") got_y=1 ;;
            1:272:1) got_button=1 ;;
            2:8:1) got_wheel=1 ;;
        esac
        if [ "$got_x$got_y$got_button$got_wheel" = 1111 ]; then break; fi
    done
    [ "$got_x$got_y$got_button$got_wheel" = 1111 ]
    echo "[LINUX XHCI] $1 held"
    while event <&3; do
        if [ "$type:$code:$value" = "1:$2:0" ]; then break; fi
    done
    [ "$type:$code:$value" = "1:$2:0" ]
    while event <&4; do
        if [ "$type:$code:$value" = 1:272:0 ]; then break; fi
    done
    [ "$type:$code:$value" = 1:272:0 ]
}
stale_read() {
    # Linux can return EOF on a still-open block device after its capacity
    # drops to zero. Neither EOF nor an I/O error may return any old blocks.
    rc=0
    dd bs="$span" skip=1 count=1 > /stale 2>/dev/null || rc=$?
    if [ "$rc" -gt 1 ] || [ -s /stale ]; then
        echo "[LINUX XHCI] invalid stale read result (dd status $rc)"
        exit 1
    fi
}
check boot 0
p=0000:00:04.0
driver=$(readlink -f "$controller/driver")
echo "$p" > "$driver/unbind"
[ ! -e "$controller/driver" ]
echo "$p" > "$driver/bind"
check reset 1
[ "$(cat /sys/module/rtc_cmos/parameters/use_acpi_alarm)" = Y ]
echo deep > /sys/power/mem_sleep
grep -Fq '[deep]' /sys/power/mem_sleep
echo enabled > "$rtc/device/power/wakeup"
echo 0 > "$rtc/wakealarm"
echo +3 > "$rtc/wakealarm"
# Use the same ownership boundary as native: quiesce the USB owner before
# platform sleep, then let a fresh HCD probe reset and enumerate on wake.
echo "$p" > "$driver/unbind"
test ! -e "$controller/driver"
alarm=$(cat "$rtc/wakealarm")
echo '[LINUX XHCI] enter S3'
echo mem > /sys/power/state
[ "$(cat "$rtc/since_epoch")" -ge "$alarm" ]
[ "$(cat /proc/sys/kernel/random/boot_id)" = "$boot" ]
echo "$p" > "$driver/bind"
check resume 2
# Hold both input descriptors for the entire hotplug, and hold two independent
# open instances of the old disk so each failed read starts at the same LBA.
exec 3<"/dev/input/${kbd##*/}" 4<"/dev/input/${mouse##*/}" 5<"$found" 6<"$found"
old_block=/sys/class/block/${found##*/}
dd bs="$span" skip=1 count=1 < "$found" > /actual
dd if=/batches bs="$span" count=1 > /expected
cmp /expected /actual
echo '[LINUX XHCI] unplug ready'
for attempt in $(seq 1 80); do
    if [ ! -e "$disk_port" ] && [ ! -e "$old_block" ]; then break; fi
    sleep 0.1
done
if [ -e "$disk_port" ] || [ -e "$old_block" ]; then
    echo '[LINUX XHCI] USB storage did not disappear from sysfs'
    exit 1
fi
stale_read <&5
echo '[LINUX XHCI] stale read rejected absent'
check_input absent 67 43
echo '[LINUX XHCI] replug ready'
find_disk FSCRECOVERY-B 71680
stale_read <&6
echo '[LINUX XHCI] stale read rejected reattached'
dd if="$found" iflag=direct bs="$span" skip=1 count=1 > /actual
cmp /replacement /actual
echo '[LINUX XHCI] replacement disk blocks=259 capacity=71680'
check_input reattached 68 45
echo '[LINUX XHCI] pass'
poweroff -f
GUEST
    chmod +x "$work/initrd/init"
    (cd "$work/initrd" && find . -print0 | cpio --null -o -H newc --quiet) > "$work/initramfs"
    cp "$OVMF_VARS" "$work/linux-vars.fd"
    chmod u+w "$work/linux-vars.fd"
    if ! tools/build/b vm --tag xhci-recovery-linux --mem 512 --max 44 -- \
        python3 -I scripts/test_xhci_recovery.py linux "$pointer" "$work/linux.log" \
        "${common[@]}" -serial "file:$work/linux.log" \
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "if=pflash,format=raw,file=$work/linux-vars.fd" \
        -kernel "$VMLINUZ" -initrd "$work/initramfs" \
        -append 'console=ttyS0,115200 rdinit=/init rtc_cmos.use_acpi_alarm=1 no_console_suspend' \
        2>"$work/qemu.log"; then
        tail -n 65 "$work/qemu.log" "$work/linux.log" >&2 || true
        exit 1
    fi
    check_image
fi

if [[ $mode != linux ]]; then
    [[ -s ${B_PIN_EFI:-} ]]
    new_disk
    mkdir -p "$work/esp/EFI/BOOT"
    cp "$B_PIN_EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    cp "$OVMF_VARS" "$work/native-vars.fd"
    chmod u+w "$work/native-vars.fd"
    if ! tools/build/b vm --tag xhci-recovery-native --mem 512 --max 44 -- \
        python3 -I scripts/test_xhci_recovery.py native "$pointer" "$work/native.log" \
        "${common[@]}" -serial "file:$work/native.log" \
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "if=pflash,format=raw,file=$work/native-vars.fd" \
        -drive "format=raw,file=fat:rw:$work/esp" \
        -fw_cfg name=opt/fsc/xhci-recovery,string=1 2>"$work/qemu.log"; then
        tail -n 85 "$work/qemu.log" "$work/native.log" >&2 || true
        exit 1
    fi
    check_image
fi
