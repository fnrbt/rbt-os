#!/usr/bin/env bash
# Stock Linux owns the IOMMU and assigns EDU to one VFIO container.
# ASSIGN_EDU=vtd (default) or amdvi, matching the nested hv_run.sh profile.
set -euo pipefail
: "${B_PIN_DIR:?use tools/build/b run}" "${MODROOT:?}" "${VMLINUZ:?}"
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
case ${ASSIGN_EDU:-vtd} in
    vtd) unit=intel-iommu,caching-mode=on,intremap=on; cmdline=intel_iommu=on; events='vtd_dmar_*'; model=vfio ;;
    amdvi) unit=amd-iommu,dma-remap=on,intremap=on; cmdline=; events='amdvi_*'; model=vfio-amdvi ;;
    *) echo 'ASSIGN_EDU must be vtd or amdvi' >&2; exit 2 ;;
esac
mkdir -p .cache
out=$(mktemp -d "$root/.cache/vfio.XXXXXXXX")
echo "Linux VFIO logs: $out"
r=$out/root
mkdir -p "$r"/{proc,sys,bin,dev}
cp "$BUSYBOX" "$r/bin/busybox"
TMPDIR=$out cc -static -O2 -Wall -Werror harness/hv/edu.c -o "$r/edu"
modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends vfio-pci | awk '!seen[$2]++' > "$out/modules"
while read -r action path _; do
    [[ $action == insmod ]]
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
while read -r mod; do insmod "/$mod"; done < /load
d=/sys/bus/pci/devices/0000:00:06.0
[ "$(cat "$d/vendor")" = 0x1234 ] && [ "$(cat "$d/device")" = 0x11e8 ] || exit 1
g=$(readlink "$d/iommu_group")
echo vfio-pci > "$d/driver_override"
echo 0000:00:06.0 > /sys/bus/pci/drivers_probe
/edu "/dev/vfio/${g##*/}"
echo EDU-VFIO-UNMAP-OK
EOF
chmod +x "$r/init"
(cd "$r"; find . -print0 | cpio --null -o -H newc --quiet | gzip -n) > "$out/initrd.gz"
trap 'rm -rf "$r" "$out/initrd.gz"' EXIT
"$root/tools/build/b" vm --mem 512 --kvm --max 60 --tag edu-vfio -- timeout 60 "${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}" \
    -machine q35,accel=kvm,kernel-irqchip=split -cpu host -smp 1 -m 512 -nodefaults \
    -no-reboot -display none -monitor none -serial "file:$out/serial.log" \
    -device "$unit" -device edu,addr=06.0,dma_mask=0xffffffffffffffff \
    -kernel "$VMLINUZ" -initrd "$out/initrd.gz" \
    -append "console=ttyS0 rdinit=/init $cmdline iommu.passthrough=0 iommu.strict=1 panic=-1" \
    -trace "enable=$events,file=$out/trace"
python3 -I harness/hv/edu_check.py "$out" 1 "$model"
