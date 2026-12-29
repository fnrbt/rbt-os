#!/usr/bin/env bash
# Linux driver oracle for the native cache fixture. Runs inside b run.
set -euo pipefail
S=$(cd -- "$(dirname -- "$0")" && pwd)
source "$S/../hostfiles.sh"
W=$1
kind=$2
bs=$3
root=$W/linux-root
mkdir -p "$root"/{bin,dev,sys,proc,data}
cp "$BUSYBOX" "$root/bin/busybox"
case $kind in
    nvme) modules=(nvme); disk=/dev/nvme0n1
          dev=(-device "nvme,drive=test,serial=fsc-linux-cache,logical_block_size=$bs,physical_block_size=$bs") ;;
    ahci) modules=(sd_mod ahci); disk=/dev/sda
          dev=(-device ide-hd,drive=test,bus=ide.0) ;;
    *) exit 2 ;;
esac
for m in "${modules[@]}"; do
    modprobe -d "$MODROOT" -S "$KVER" --show-depends "$m"
done > "$W/linux.modules"
: > "$root/load"
while read -r op input _; do
    [[ $op == insmod ]] || continue
    name=${input##*/}
    name=${name%.zst}; name=${name%.xz}
    [[ ! -e $root/$name ]] || continue
    case $input in
        *.zst) zstd -dc -- "$input" ;;
        *.xz) xz -dc -- "$input" ;;
        *.ko) cat -- "$input" ;;
        *) echo "Unsupported Linux guest module: $input" >&2; exit 1 ;;
    esac > "$root/$name"
    printf 'insmod /%s\n' "$name" >> "$root/load"
done < "$W/linux.modules"
cp "$W/init.raw" "$W/linux.raw" --sparse=always
# Produce only the request payloads here. Linux writes the oracle itself.
python3 -I - "$root/data" "$bs" <<'PY'
import pathlib
import struct
import sys

data, bs = pathlib.Path(sys.argv[1]), int(sys.argv[2])
def stamp(lba, seed):
    return b''.join(struct.pack('<Q', (lba << 20) | (seed << 8) | (i % 256))
                    for i in range(bs // 8))
for worker in range(4):
    lba = 8 + 16 * worker
    (data / str(lba)).write_bytes(b''.join(stamp(lba + i, 0x240 + worker) for i in range(4)))
(data / '128').write_bytes(stamp(128, 0x123))
(data / '256').write_bytes(stamp(0, 0x621))
PY
printf 'disk=%s\nbs=%s\nkind=%s\n' "$disk" "$bs" "$kind" > "$root/config"
cat > "$root/init" <<'INIT'
#!/bin/busybox sh
set -eu
/bin/busybox --install -s /bin
mount -t devtmpfs devtmpfs /dev
mount -t sysfs sysfs /sys
mount -t proc proc /proc
. /config
. /load
wait_disk() {
    # A SCSI scan returns before sd has finished attaching. Even devtmpfs
    # can expose the node while opening it still returns ENXIO.
    for _ in $(seq 1 50); do
        if [ -b "$disk" ] && ( : < "$disk" ) 2>/dev/null; then
            [ "$(cat /sys/class/block/${disk##*/}/queue/logical_block_size)" = "$bs" ]
            return
        fi
        sleep 0.1
    done
    echo "Timed out waiting for $disk" >&2
    return 1
}
wait_disk
start=$((1048576 / bs))
for lba in 8 24 40 56 128 256; do
    dd if="/data/$lba" of="$disk" bs="$bs" seek="$((start + lba))" conv=notrunc,fsync
done
if [ "$kind" = nvme ]; then
    echo 1 > /sys/class/nvme/nvme0/reset_controller
else
    # SCSI device deletion and host rescan re-probe the AHCI path.
    host=$(basename "$(readlink -f /sys/class/block/sda/device/../..)")
    echo 1 > /sys/class/block/sda/device/delete
    echo '- - -' > "/sys/class/scsi_host/$host/scan"
fi
wait_disk
for lba in 8 24 40 56 128 256; do
    count=$(( $(wc -c < "/data/$lba") / bs ))
    dd if="$disk" of=/readback bs="$bs" skip="$((start + lba))" count="$count" iflag=direct
    cmp /readback "/data/$lba"
done
echo '[LINUX CACHE] write/flush/reset/read PASS'
poweroff -f
INIT
chmod +x "$root/init"
(cd "$root" && find . -print0 | cpio --quiet --null -o -H newc | gzip -1) > "$W/linux.cpio.gz"
"$S/../../tools/build/b" vm --tag linux-storage-cache --weight 1 --mem 256 --max 45 -- \
    "${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=tcg -smp 1 -m 256 -nodefaults \
    -display none -monitor none -serial "file:$W/linux.serial" -no-reboot \
    -kernel "$VMLINUZ" -initrd "$W/linux.cpio.gz" -append 'console=ttyS0 panic=1' \
    -drive "id=test,if=none,format=raw,cache=writeback,file=$W/linux.raw" "${dev[@]}" > "$W/linux.qemu" 2>&1
tr -d '\r' < "$W/linux.serial" | grep -Fx '[LINUX CACHE] write/flush/reset/read PASS'
rm -rf -- "$root" "$W/linux.cpio.gz"
