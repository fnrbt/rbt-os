#!/bin/bash
# Q35 ACPI S3, with an RTC alarm as the only wake source. Qualify Linux first.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
mode=${1:-all}
case "$mode" in linux|native|live|all) ;; *) echo "usage: $0 [linux|native|live|all]" >&2; exit 2 ;; esac
if [[ -z ${B_PIN_DIR:-} ]]; then
    pins='qemu nonative'
    [[ $mode == linux ]] || pins+=' efi'
    exec env B_PINS="$pins" B_REMOTE='' tools/build/b run bash scripts/test_power_suspend.sh "$mode"
fi
source scripts/hostfiles.sh
[[ -r $OVMF_CODE ]]
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/power-suspend.XXXXXX")
trap 'rm -rf "$work"' EXIT
qemu=${QEMU_BIN:-$PWD/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
truncate -s 1M "$work/disk"
for sector in 0 1 2 3; do
    printf 'FSC-S3 sector %s\n' "$sector" | dd of="$work/disk" bs=512 seek="$sector" conv=notrunc status=none
done
# The RTC must advance while QEMU's VM clock (and its CPUs) is stopped.
common=(-machine q35,accel=tcg,hpet=off -global ICH9-LPC.disable_s3=0
        -cpu max -m 512 -rtc base=utc,clock=rt
        -nodefaults -display none -monitor none -serial stdio -no-reboot
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE"
        -drive "if=none,id=s3_disk,format=raw,file=$work/disk"
        -device ide-hd,drive=s3_disk,bus=ide.1,serial=FSC-S3)
run() {
    local guest=$1; shift
    tools/build/b vm --tag "power-suspend $guest" --mem 512 --max 60 -- \
        python3 scripts/test_power_suspend.py "$guest" "$qemu" "${common[@]}" "$@"
}

if [[ $mode == linux || $mode == all ]]; then
    [[ -r $VMLINUZ && -x $BUSYBOX ]]
    mkdir -p "$work/initrd"/{bin,dev,proc,sys}
    cp "$BUSYBOX" "$work/initrd/bin/busybox"
    ln -s busybox "$work/initrd/bin/sh"
    deps=$(modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends -a ahci sd_mod atkbd evdev)
    while read -r action path _; do
        [[ $action == insmod ]] || continue
        name=${path##*/}
        name=${name%.zst}
        name=${name%.xz}
        [[ ! -e $work/initrd/$name ]] || continue
        case "$path" in
            *.zst) zstd -dc -- "$path" ;;
            *.xz)  xz -dc -- "$path" ;;
            *)     cat -- "$path" ;;
        esac > "$work/initrd/$name"
        printf '/%s\n' "$name"
    done <<< "$deps" > "$work/initrd/ahci.modules"
    cat > "$work/initrd/init" <<'GUEST'
#!/bin/sh
set -eu
export PATH=/bin
busybox mount -t proc proc /proc
busybox mount -t sysfs sysfs /sys
busybox mount -t devtmpfs devtmpfs /dev
while read -r module; do busybox insmod "$module"; done < /ahci.modules
for retry in 1 2 3 4 5 6 7 8 9 10; do
    [ -b /dev/sda ] && break
    busybox sleep 0.1
done
disk_path=$(busybox readlink -f /sys/class/block/sda/device)
for device in /sys/class/input/event*; do
    case "$(busybox cat "$device/device/name")" in
        AT*"keyboard"|AT*"Keyboard") keyboard=/dev/input/${device##*/}; break ;;
    esac
done
exec 4<"$keyboard"
check_disk() {
    local cycle=$1 phase=$2 stage=$3
    [ "$(busybox readlink -f /sys/class/block/sda/device)" = "$disk_path" ]
    # O_DIRECT prevents a cached sector from masquerading as resumed I/O.
    busybox dd if=/dev/sda iflag=direct bs=512 skip="$stage" count=1 > /sector
    [ "$(busybox head -n 1 /sector)" = "FSC-S3 sector $stage" ]
    if [ "$phase" = post ]; then
        busybox dd if=/dev/sda iflag=direct bs=512 skip="$((7 + stage))" count=1 > /sector
        busybox cmp /expected /sector
    fi
    busybox dd if=/dev/zero of=/expected bs=512 count=1
    printf '%s %s\n' "$identity" "$stage" | busybox dd of=/expected conv=notrunc
    busybox dd if=/expected of=/dev/sda oflag=direct conv=fsync bs=512 seek="$((8 + stage))" count=1
    busybox dd if=/dev/sda iflag=direct bs=512 skip="$((8 + stage))" count=1 > /sector
    busybox cmp /expected /sector
    echo "[S3] cycle=$cycle $phase disk=ok" >&3
}
read_key() {
    local expected=$1 word
    # input_event on x86-64: timeval, u16 type/code, s32 value.
    while :; do
        word=$(busybox dd bs=24 count=1 <&4 2>/dev/null | busybox od -An -j16 -N8 -tu2)
        set -- $word
        [ "$#" = 4 ]
        [ "$1" = 1 ] || continue
        [ "$3" = "$expected" ] && [ "$4" = 0 ]
        key=$2
        return
    done
}
check_cpus() {
    [ "$(busybox cat /sys/devices/system/cpu/online)" = 0-3 ]
    for mask in 2 4 8; do
        [ "$(busybox taskset "$mask" /bin/busybox echo "$identity")" = "$identity" ]
    done
    echo "[S3] cycle=$1 $2 ap=3" >&3
}
check_input() {
    local digits= down key
    echo "[S3] cycle=$1 $2 input ready" >&3
    for _ in 1 2 3; do
        read_key 1
        down=$key
        read_key 0
        [ "$key" = "$down" ]
        [ "$key" -ge 2 ] && [ "$key" -le 11 ]
        digits=$digits$(((key - 1) % 10))
    done
    echo "[S3] cycle=$1 $2 input=$digits" >&3
}
rtc=/sys/class/rtc/rtc0
[ "$(busybox cat /sys/module/rtc_cmos/parameters/use_acpi_alarm)" = Y ]
echo deep > /sys/power/mem_sleep
busybox grep -Fq '[deep]' /sys/power/mem_sleep
busybox grep -Fq '[none]' /sys/power/pm_test
echo enabled > "$rtc/device/power/wakeup"
busybox stty -F /dev/ttyS0 -echo
exec 3<>/dev/ttyS0
boot=$(busybox cat /proc/sys/kernel/random/boot_id)
for cycle in 1 2; do
    echo "[S3] cycle=$cycle ready" >&3
    read -r identity <&3
    check_disk "$cycle" pre "$(((cycle - 1) * 2))"
    check_input "$cycle" pre
    check_cpus "$cycle" pre
    echo 0 > "$rtc/wakealarm"
    echo +3 > "$rtc/wakealarm"
    alarm=$(busybox cat "$rtc/wakealarm")
    echo "[S3] cycle=$cycle enter" >&3
    echo mem > /sys/power/state
    now=$(busybox cat "$rtc/since_epoch")
    [ "$now" -ge "$alarm" ]
    [ "$now" -le "$((alarm + 3))" ]
    [ "$(busybox cat /proc/sys/kernel/random/boot_id)" = "$boot" ]
    echo 0 > "$rtc/wakealarm"
    check_disk "$cycle" post "$((cycle * 2 - 1))"
    check_input "$cycle" post
    check_cpus "$cycle" post
    echo "[S3] cycle=$cycle resume identity=$identity" >&3
    read -r challenge <&3
    echo "[S3] cycle=$cycle uart=$challenge" >&3
done
echo '[S3] pass' >&3
busybox poweroff -f
GUEST
    chmod +x "$work/initrd/init"
    (cd "$work/initrd" && find . -print0 | cpio --null -o -H newc --quiet) > "$work/initramfs"
    run linux -smp 4 -kernel "$VMLINUZ" -initrd "$work/initramfs" \
        -append 'console=ttyS0,115200 rdinit=/init rtc_cmos.use_acpi_alarm=1'
fi

if [[ $mode != linux ]]; then
    [[ ${B_PIN_EFI_COMPILER:-} == rbt && -s ${B_PIN_EFI:-} ]]
    mkdir -p "$work/esp/EFI/BOOT"
    cp "$B_PIN_EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    if [[ $mode == native || $mode == all ]]; then
        run native -smp 1 -drive "format=raw,file=fat:rw:$work/esp" -fw_cfg name=opt/fsc/rtc-s3,string=1 -fw_cfg name=opt/fsc/boot-tests,string=1
    fi
    if [[ $mode == live || $mode == all ]]; then
        run live -smp 4 -drive "format=raw,file=fat:rw:$work/esp" -fw_cfg name=opt/fsc/rtc-s3-live,string=1
    fi
fi
