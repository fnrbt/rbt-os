#!/usr/bin/env bash
# Stock Linux/QEMU counterpart of HV_PCI=1 PCI_RESET=1 CPU_HOTPLUG=1.
# QEMU exposes the PCIe FLR capability only downstream of a root port.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
source scripts/hostfiles.sh
_hf VMLINUZ "$root/fakegpu/runs/.kernel/vmlinuz-$KVER"
qemu=${QEMU_BIN:-$root/fakegpu/qemu/prefix/bin/qemu-system-x86_64}
mkdir -p "${WORKDIR:-$root/.cache}"
w=$(mktemp -d "${WORKDIR:-$root/.cache}/pci-reset.XXXXXXXX")
echo "Linux PCI reset logs: $w"
trap 'rm -f "$w"/{disk.img,initrd.gz,pci-reset,init}' EXIT
TMPDIR=$w cc -static -O2 -Wall -Wextra -Werror harness/hv/pci_reset.c -o "$w/pci-reset"
cat >"$w/init" <<'EOF'
#!/bin/busybox sh
set -eu
export PATH=/bin
/bin/busybox --install -s /bin
trap 'poweroff -f' EXIT
mount -t proc proc /proc
mount -t sysfs sys /sys
mount -t devtmpfs dev /dev
/hvtest.sh
EOF
HV_INIT_SCRIPT=$w/init HV_RESET_PROBE=$w/pci-reset HV_TEST_SCRIPT=$root/harness/hv/hvtest_virtio.sh \
    bash harness/hv/mkinitrd.sh "$w/initrd.gz"
truncate -s 8M "$w/disk.img"
tools/build/b vm --kvm --mem 512 --weight 2 --tag pci-reset-linux -- \
    timeout 40 "$qemu" -machine q35,accel=kvm -cpu host -smp 2 -m 512 -nodefaults \
    -no-reboot -display none -monitor none -serial "file:$w/serial.log" \
    -device virtio-serial-pci,addr=01.0,disable-legacy=on,max_ports=1 \
    -chardev "file,id=sink,path=$w/console.log" -device virtconsole,chardev=sink \
    -device pcie-root-port,id=rp,addr=02.0,chassis=1 \
    -drive "file=$w/disk.img,format=raw,if=none,id=disk" \
    -device virtio-blk-pci,drive=disk,bus=rp,disable-legacy=on \
    -netdev user,id=peer,net=10.0.100.0/24,host=10.0.100.1,restrict=on \
    -device virtio-net-pci,addr=03.0,disable-legacy=on,netdev=peer \
    -kernel "$VMLINUZ" -initrd "$w/initrd.gz" \
    -append 'console=ttyS0 rdinit=/init quiet panic=-1 hvhotplug=1'
tr -d '\r' <"$w/serial.log" >"$w/serial.txt"
if grep -Ea 'WARN(ING)?:|BUG:|Oops:|Call Trace:|Kernel panic|HV-.*-FAIL' "$w/serial.txt"; then exit 1; fi
for stage in rx tx restore; do grep -E "^HV-PCI-RING $stage cpu=1 " "$w/serial.txt"; done
grep -E '^HV-PCI-FLR cpu=1 status=0 queue=[1-9][0-9]*$' "$w/serial.txt"
grep -Fx 'HV-PCI-RESET-OK cpu=1 rescan=0000:01:00.0 direct-read=ok ping=ok' "$w/serial.txt"
