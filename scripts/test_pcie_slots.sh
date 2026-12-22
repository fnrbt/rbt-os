#!/usr/bin/env bash
# One admitted Q35 guest per leg: Linux pciehp/AER oracle, then native RBT.
# The focused native EFI boots only the production runtime and PCI blocks.
set -euo pipefail
ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
B=$ROOT/tools/build/b
mode=${1:-}
case $mode in linux|native|focused) ;; *) echo "usage: $0 linux|native|focused" >&2; exit 2;; esac
: "${B_PIN_DIR:?run under tools/build/b run with qemu nonative; add efi for native or rbtc osimg for focused}"
source "$ROOT/scripts/hostfiles.sh"
qemu=$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64
[[ -x $qemu ]] || { echo 'missing pinned QEMU' >&2; exit 2; }
base=${WORKDIR:-$ROOT/.cache}
mkdir -p "$base"
W=$(mktemp -d -p "$base" pcie-slots.XXXXXX)
trap 'rm -rf -- "$W/esp" "$W/vars.fd" "$W/initrd" "$W/initrd.cpio.gz" "$W"/*.rbo "$W/image.map"' EXIT
scenario=$mode
mem=512
common=(-machine q35,accel=kvm,i8042=off -global ICH9-LPC.acpi-pci-hotplug-with-bridge-support=off
    -smp 1 -m "$mem" -nodefaults -display none -monitor none -no-reboot
    -device pcie-root-port,id=hp1,addr=2,chassis=1,slot=1,mem-reserve=2M
    -device pcie-root-port,id=hp2,addr=3,chassis=2,slot=2,mem-reserve=2M
    -device pcie-root-port,id=tree,addr=4,chassis=3,slot=3
    -device pcie-root-port,id=passive,addr=5,chassis=4,slot=4,mem-reserve=2M
    -device pcie-pci-bridge,id=legacy,bus=tree -device qemu-xhci,bus=legacy,addr=1
    -qmp stdio -serial "file:$W/serial.log")
if [[ $mode == linux ]]; then
    [[ -r $VMLINUZ && -x $BUSYBOX ]] || { echo 'missing pinned kernel/initrd inputs' >&2; exit 2; }
    mkdir -p "$W/initrd"/{bin,dev,proc,sys}
    cp "$BUSYBOX" "$W/initrd/bin/busybox"
    deps=$(modprobe -d "$MODROOT" --show-depends -S "$KVER" e1000e)
    while read -r action src _; do
        [[ $action == insmod ]] || continue
        name=${src##*/}; name=${name%%.ko*}
        case $src in
            *.zst) zstd -dc "$src" ;;
            *.xz) xz -dc "$src" ;;
            *) cat "$src" ;;
        esac > "$W/initrd/$name.ko"
        printf 'insmod /%s.ko\n' "$name" >> "$W/initrd/load"
    done <<< "$deps"
    touch "$W/initrd/load"
    cat > "$W/initrd/init" <<'INIT'
#!/bin/busybox sh
set -eu
/bin/busybox --install -s /bin
mount -t devtmpfs devtmpfs /dev
mount -t proc proc /proc
mount -t sysfs sysfs /sys
. /load
base=/sys/devices/pci0000:00
for x in "$base/0000:00:04.0"/*/*; do
    [ -r "$x/class" ] && [ "$(cat "$x/class")" = 0x0c0330 ] || continue
    echo "[LINUX SLOT] tree ${x##*/}"
done
[ -d /sys/bus/pci/slots/1 ] && [ -d /sys/bus/pci/slots/2 ]
echo '[LINUX SLOT] ready'
left=empty right=empty
card() {
    for address in "$1"/*/net/*/address; do
        [ -r "$address" ] || continue
        readlink "${address%/net/*}/driver" | grep -q /e1000e$ || continue
        cat "$address"
        return
    done
    echo empty
}
while :; do
    l=$(card "$base/0000:00:02.0")
    r=$(card "$base/0000:00:03.0")
    if [ "$l" != "$left" ] || [ "$r" != "$right" ]; then
        echo "[LINUX SLOT] left=$l right=$r"
        left=$l right=$r
    fi
    sleep 0.1
done
INIT
    chmod +x "$W/initrd/init"
    (cd "$W/initrd" && find . -print0 | cpio --quiet --null -o -H newc | gzip -1) > "$W/initrd.cpio.gz"
    boot=(-kernel "$VMLINUZ" -initrd "$W/initrd.cpio.gz" -append 'console=ttyS0 panic=1 pcie_ports=native loglevel=7')
else
    scenario=native
    mkdir -p "$W/esp/EFI/BOOT"
    efi=$W/esp/EFI/BOOT/BOOTX64.EFI
    if [[ $mode == native ]]; then
        [[ ${B_PIN_EFI_COMPILER:-} == rbt && -s ${B_PIN_EFI:-} ]] || { echo 'missing pinned RBT EFI' >&2; exit 2; }
        cp "$B_PIN_EFI" "$efi"
    else
        : "${RBTC:?missing pinned RBT compiler}" "${OSIMG:?missing pinned EFI linker}"
        # Use the manifest's production dependency order; stop before unrelated drivers.
        awk '/^os\/.*\.fs$/ { print } /^os\/pci_slots\.fs$/ { found = 1; exit } END { if (!found) exit 1 }' \
            "$ROOT/os/files.txt" > "$W/files.txt"
        mapfile -t files < "$W/files.txt"
        files=("$ROOT/os/rbt_prelude.fs" "${files[@]/#/$ROOT/}" "$ROOT/scripts/rbt_pcie_slots_main.fs")
        if ! (cd "$W" && "$RBTC" --kernel --entry main --define ADDR64 --define RBT -o k.rbo "${files[@]}") \
                > "$W/rbtc.log" 2>&1; then
            tail -n 25 "$W/rbtc.log" >&2
            exit 1
        fi
        dotnet "$OSIMG" link -o "$efi" --map "$W/image.map" "$W/k.rbo" "$W/k.kernel.rbo" "$W/k.runtime.rbo"
    fi
    cp "$OVMF_VARS" "$W/vars.fd"
    chmod u+w "$W/vars.fd"
    printf '\002\020\030' > "$W/native-ports"
    boot=(-fw_cfg "name=opt/fsc/pcie_native,file=$W/native-ports"
          -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" -drive "if=pflash,format=raw,file=$W/vars.fd"
          -drive "format=raw,file=fat:rw:$W/esp,if=none,id=esp" -device ide-hd,drive=esp,bootindex=0,bus=ide.5)
fi
if python3 -I "$ROOT/scripts/pcie_slots_qmp.py" "$scenario" "$W" "$B" vm --tag "pcie-slots-$mode" --mem "$mem" --max 45 -- \
    "$qemu" "${common[@]}" "${boot[@]}"; then
    echo "PCIe slots $mode evidence: $W"
else
    tail -n 35 "$W/qemu.log" "$W/serial.log" >&2 || true
    echo "PCIe slots $mode failed: $W" >&2
    exit 1
fi
