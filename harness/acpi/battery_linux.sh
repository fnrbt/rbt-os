#!/usr/bin/env bash
# bash battery_linux.sh VMLINUZ battery.aml > linux.log
# x86 Linux with built-in ACPI_AC and ACPI_BATTERY; static BusyBox.
set -euo pipefail
kernel=$(realpath "$1")
table=$(realpath "$2")
w=$(mktemp -d)
trap 'rm -rf "$w"' EXIT
mkdir -p "$w"/{bin,dev,sys}
cp "${BUSYBOX:-$(command -v busybox)}" "$w/bin/busybox"
cat > "$w/init" <<'EOF'
#!/bin/busybox sh
/bin/busybox mount -t sysfs sysfs /sys
for ps in /sys/class/power_supply/*; do
    [ -f "$ps/type" ] || continue
    line="APS ${ps##*/}"
    for key in online present status energy_full_design energy_full energy_now power_now \
               charge_full_design charge_full charge_now current_now voltage_now voltage_min_design capacity cycle_count capacity_level; do
        if [ -r "$ps/$key" ] && read -r value < "$ps/$key"; then line="$line $key=$value"; fi
    done
    echo "$line"
done
for z in /sys/class/thermal/thermal_zone*; do
    [ -r "$z/type" ] && read -r ty < "$z/type" && [ "$ty" = acpitz ] || continue
    read -r path < "$z/device/path"
    read -r temp < "$z/temp"
    line="ATZ $path temp=$temp"
    for t in "$z"/trip_point_*_type; do
        [ -r "$t" ] || continue
        read -r ty < "$t"
        read -r value < "${t%_type}_temp"
        line="$line $ty=$value"
    done
    echo "$line"
done
/bin/busybox poweroff -f
EOF
chmod +x "$w/init"
(cd "$w" && printf '%s\n' bin bin/busybox dev sys init | cpio -o --quiet -H newc) | gzip > "$w/initrd"
timeout 20s "${QEMU:-qemu-system-x86_64}" -machine q35,accel=kvm:tcg -m 512M -nodefaults \
    -kernel "$kernel" -initrd "$w/initrd" -acpitable "file=$table" -display none -serial stdio \
    -append 'quiet loglevel=1 console=ttyS0 panic=1' -no-reboot | tr -d '\r' | tee "$w/serial"
grep -q '^APS BAT7 ' "$w/serial"
grep -q '^ATZ .*TZ02 ' "$w/serial"
