#!/usr/bin/env bash
# Run the same stock Linux virtio-iommu/VFIO test against QEMU and FSC.
# Use tools/build/b run, with the pinned EFI, QEMU and hostfiles.
set -euo pipefail
mode=${1:-linux}
[[ $mode == linux || $mode == nested ]] || { echo 'usage: viommu_oracle.sh [linux|nested]' >&2; exit 2; }
: "${B_PIN_DIR:?use tools/build/b run}" "${MODROOT:?}" "${VMLINUZ:?}"
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
qemu=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $qemu ]]
scratch=${WORKDIR:-$root/.cache}
mkdir -p "$scratch"
out=$(mktemp -d "$scratch/viommu-$mode.XXXXXXXX")
echo "virtio-iommu $mode logs: $out"
r=$out/root
mkdir -p "$r"/{proc,sys,bin,dev,tmp}
cleanup() { rm -rf -- "$r" "$out/esp" "$out/initrd.gz" "$out/disk.img"; }
trap cleanup EXIT
cp "$BUSYBOX" "$r/bin/busybox"
printf '%s\n' "$mode" > "$r/mode"
TMPDIR=$out cc -static -O2 -Wall -Wextra -Werror harness/hv/viommu_vfio.c -o "$r/viommu-vfio"
for module in virtio_pci virtio_iommu virtio_console virtio_blk vfio-pci; do
    modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$module"
done | awk '$1 == "insmod" && !seen[$2]++ {print $2}' > "$out/modules"
while read -r path; do
    name=${path##*/}; name=${name%%.ko*}.ko
    case $path in
        *.ko.zst) zstd -dc "$path" > "$r/$name" ;;
        *.ko.xz) xz -dc "$path" > "$r/$name" ;;
        *.ko) cp "$path" "$r/$name" ;;
        *) exit 1 ;;
    esac
    echo "$name"
done < "$out/modules" > "$r/load"
cat > "$r/init" <<'EOF'
#!/bin/busybox sh
set -eu
export PATH=/bin
/bin/busybox --install -s /bin
trap 'poweroff -f' EXIT
mount -t proc proc /proc
mount -t sysfs sys /sys
mount -t devtmpfs dev /dev
# virtio-iommu remaps DMA, not interrupts. The only VFIO devices here are
# synthetic PCI functions in this isolated guest; no host IRQ is assigned.
while read -r mod; do
    if [ "$mod" = vfio_iommu_type1.ko ]; then
        insmod "/$mod" allow_unsafe_interrupts=1
    else
        insmod "/$mod"
    fi
done < /load
pdev=/sys/bus/pci/devices
# Only Linux's real virtio-iommu driver and VIOT endpoint discovery may
# create the groups. Never permit VFIO no-IOMMU/unsafe mode.
printf 'VIOMMU-LINUX-DRIVER '
for d in "$pdev/0000:00:08.0"/virtio*; do
    drv=$(readlink "$d/driver")
    [ "${drv##*/}" = virtio_iommu ] || exit 1
    echo "${drv##*/}"
done
# Exercise a normal Linux DMA consumer before handing it to VFIO.
dd if=/dev/zero of=/tmp/pattern bs=512 count=1 status=none
printf 'viommu linux driver' | dd of=/tmp/pattern conv=notrunc status=none
dd if=/tmp/pattern of=/dev/vda bs=512 count=1 oflag=direct conv=fsync status=none
dd if=/dev/vda of=/tmp/readback bs=512 count=1 iflag=direct status=none
cmp /tmp/pattern /tmp/readback
echo VIOMMU-LINUX-BLK-OK
bind() {
    d=$pdev/$1
    g=$(readlink "$d/iommu_group")
    [ -n "$g" ]
    if [ -L "$d/driver" ]; then echo "$1" > "$d/driver/unbind"; fi
    echo vfio-pci > "$d/driver_override"
    echo "$1" > /sys/bus/pci/drivers_probe
    [ -c "/dev/vfio/${g##*/}" ]
    printf '/dev/vfio/%s' "${g##*/}"
}
console=$(bind 0000:00:01.0)
block=$(bind 0000:00:02.0)
# Serialize probe verdicts with the driver's asynchronous fault reports.
# Keep the probe's exit status: a pipe here would mask any failed ioctl.
echo on >/proc/sys/kernel/printk_devkmsg
/viommu-vfio "$console" "$block" "$(cat /mode)" >/dev/kmsg
echo VIOMMU-LINUX-ACCEPTED >/dev/kmsg
EOF
chmod +x "$r/init"
(cd "$r"; find . -print0 | cpio --null -o -H newc --quiet | gzip -n) > "$out/initrd.gz"
cmdline='console=ttyS0 rdinit=/init iommu.passthrough=0 iommu.strict=1 panic=-1'
cmd=("$qemu" -cpu host -smp 2 -nodefaults -no-reboot -display none -monitor none
     -serial "file:$out/serial.log")
case $mode in
    linux)
        mem=512
        truncate -s 8M "$out/disk.img"
        cmd+=(-machine q35,accel=kvm,kernel-irqchip=split -m "$mem"
              -device virtio-iommu-pci,addr=08.0,boot-bypass=off
              -device virtio-serial-pci,addr=01.0,disable-legacy=on,iommu_platform=on,max_ports=1
              -chardev "file,id=sink,path=$out/console.log" -device virtconsole,chardev=sink
              -drive "if=none,id=blk,file=$out/disk.img,format=raw"
              -device virtio-blk-pci,drive=blk,addr=02.0,disable-legacy=on,iommu_platform=on
              -kernel "$VMLINUZ" -initrd "$out/initrd.gz" -append "$cmdline")
        console_log=$out/console.log ;;
    nested)
        : "${B_PIN_EFI:?}" "${OVMF_CODE:?}"
        mem=1536
        mkdir -p "$out/esp/EFI/BOOT"
        cp "$B_PIN_EFI" "$out/esp/EFI/BOOT/BOOTX64.EFI"
        printf '%s' "$cmdline" > "$out/cmdline"
        cmd+=(-machine q35,accel=kvm -m "$mem" -device VGA
              -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE"
              -drive "format=raw,file=fat:rw:$out/esp"
              -fw_cfg name=opt/fsc/hv,string=linux
              -fw_cfg name=opt/fsc/hv/pci,string=1
              -fw_cfg name=opt/fsc/hv/iommu,string=1
              -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ"
              -fw_cfg "name=opt/fsc/hv/initrd,file=$out/initrd.gz"
              -fw_cfg "name=opt/fsc/hv/cmdline,file=$out/cmdline")
        console_log=$out/serial.log ;;
esac
# The timer wraps QEMU, not admission or build pinning.
status=0
B_VM_MEM=$mem "$root/tools/build/b" vm --mem "$mem" --kvm --weight 2 --tag "viommu-$mode" -- \
    timeout 120 "${cmd[@]}" >"$out/qemu.log" 2>&1 || status=$?
tr -d '\r' < "$out/serial.log" > "$out/result.log"
if [[ $mode == linux && $status != 0 ]]; then tail -40 "$out/qemu.log" >&2; exit "$status"; fi
if [[ $mode == nested ]]; then
    grep -aEq '^\[HV\] teardown: free pages .* OK$' "$out/result.log"
fi
for marker in 'VIOMMU-LINUX-DRIVER virtio_iommu' VIOMMU-LINUX-BLK-OK VIOMMU-ATTACH-MAP-OK \
              'VIOMMU-FAULT-OK foreign-domain' 'VIOMMU-FAULT-OK read-permission' 'VIOMMU-FAULT-OK unmapped' \
              VIOMMU-UNMAP-DETACH-OK VIOMMU-LINUX-ACCEPTED; do
    grep -aF "$marker" "$out/result.log"
done
if [[ $mode == nested ]]; then
    for marker in VIOMMU-DATA-OWN VIOMMU-DATA-REMAP; do grep -aFx "[H0] $marker" "$out/result.log"; done
    forbidden='^\[H[0-9]+\] !'
else
    for marker in VIOMMU-DATA-OWN VIOMMU-DATA-REMAP; do grep -aF "$marker" "$console_log"; done
    forbidden='!'
fi
if grep -aqE "$forbidden" "$console_log"; then
    echo 'VIOMMU-FAIL DMA accessed bytes belonging to another domain or without read permission' >&2
    exit 1
fi