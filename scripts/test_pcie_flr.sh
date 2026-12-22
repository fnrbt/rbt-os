#!/usr/bin/env bash
# Stock QEMU NVMe: Linux reset oracle, then the native PCI/MSI-X lifecycle.
set -euo pipefail
ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
B=$ROOT/tools/build/b
mode=${1:-both}
case $mode in linux|native|both) ;; *) echo "usage: $0 [linux|native|both]" >&2; exit 2;; esac
cd "$ROOT"
if [[ -z ${B_PIN_DIR:-} ]]; then
    B_PINS='qemu rbtc osimg nonative' exec "$B" run bash scripts/test_pcie_flr.sh "$mode"
fi
source "$ROOT/scripts/hostfiles.sh"
qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $qemu ]] || { echo "FAIL: missing pinned QEMU: $qemu" >&2; exit 2; }
base=${WORKDIR:-$ROOT/.cache}
mkdir -p "$base"
W=$(mktemp -d -p "$base" pcie-flr.XXXXXX)
fail() {
    tail -n 24 "$W"/qemu-*.log "$W"/serial-*.log >&2 || true
    echo "FAIL: $* (logs: $W)" >&2
    exit 1
}
printf FLR-RECOVER > "$W/nvme.raw"
truncate -s 8M "$W/nvme.raw"
common=( -machine q35,accel=tcg -m 256 -smp 1 -nodefaults -display none -monitor none -no-reboot
    -device pcie-root-port,id=rp,chassis=1,slot=1,addr=1
    -drive "if=none,format=raw,file=$W/nvme.raw,id=disk"
    -device nvme,bus=rp,addr=0,drive=disk,serial=FLRFIXTURE,msix_qsize=9 )
run_vm() {
    local label=$1
    shift
    TMPDIR="$W" "$B" vm --tag "pcie-flr-$label" --mem 256 --max 45 -- \
        timeout --foreground 45s "$qemu" "${common[@]}" "$@" -serial "file:$W/serial-$label.log" \
        > "$W/qemu-$label.log" 2>&1
}

if [[ $mode != native ]]; then
    mkdir -p "$W/initrd"/{bin,dev,proc,sys}
    cp "$BUSYBOX" "$W/initrd/bin/busybox"
    deps=$(modprobe --show-depends -S "$KVER" nvme)
    while read -r action src _; do
        [[ $action == insmod ]] || continue
        dest=${src##*/}; dest=${dest%%.ko*}.ko
        case $src in
            *.zst) zstd -dc "$src" ;;
            *.xz) xz -dc "$src" ;;
            *.gz) gzip -dc "$src" ;;
            *) cat "$src" ;;
        esac > "$W/initrd/$dest"
        printf '%s\n' "$dest" >> "$W/initrd/modules"
    done <<< "$deps"
    cat > "$W/initrd/init" <<'INIT'
#!/bin/busybox sh
set -eu
/bin/busybox --install -s /bin
trap 'poweroff -f' EXIT
mount -t devtmpfs devtmpfs /dev
mount -t proc proc /proc
mount -t sysfs sysfs /sys
if [ -f /modules ]; then
    while read -r module; do insmod "/$module"; done < /modules
fi
check_disk() {
    for _ in $(seq 1 50); do
        [ ! -b /dev/nvme0n1 ] || break
        sleep 0.1
    done
    [ "$(head -c 11 /dev/nvme0n1)" = FLR-RECOVER ]
}
p=/sys/bus/pci/devices/0000:01:00.0
check_msix() {
    grep -qx msix "$p"/msi_irqs/*
}
check_disk
[ "$(cat "$p/vendor")" = 0x1b36 ]
[ "$(cat "$p/device")" = 0x0010 ]
check_msix
printf '%s\n' 0000:01:00.0 > "$p/driver/unbind"
[ ! -b /dev/nvme0n1 ]
printf '%s\n' flr > "$p/reset_method"
[ "$(cat "$p/reset_method")" = flr ]
printf '%s\n' 1 > "$p/reset"
printf '%s\n' 0000:01:00.0 > /sys/bus/pci/drivers/nvme/bind
check_disk
check_msix
echo '[LINUX FLR] NVMe read and MSI-X vectors recovered after explicit FLR'
INIT
    chmod +x "$W/initrd/init"
    (cd "$W/initrd" && find . -print0 | cpio --quiet --null -o -H newc | gzip -1) > "$W/initrd.cpio.gz"
    run_vm linux -kernel "$VMLINUZ" -initrd "$W/initrd.cpio.gz" -append 'console=ttyS0 panic=1' || fail 'Linux oracle did not exit cleanly'
    tr -d '\r' < "$W/serial-linux.log" | grep -Fx '[LINUX FLR] NVMe read and MSI-X vectors recovered after explicit FLR' || fail 'Linux oracle did not recover'
fi

if [[ $mode != linux ]]; then
    awk '{ print } /^os\/proc\.fs([[:space:]]|$)/ { found = 1; exit } END { if (!found) exit 1 }' \
        os/files.txt > "$W/files.txt" || fail 'native runtime prefix missing from os/files.txt'
    printf '%s\n' scripts/rbt_layer_test.fs scripts/rbt_layer_pcie_flr.fs >> "$W/files.txt"
    efi=$(B_ROOT="$ROOT" B_EFI_COMPILER=rbt "$B" path efi --files-from "$W/files.txt" | tail -1) || fail 'EFI build failed'
    mkdir -p "$W/esp/EFI/BOOT"
    cp "$efi" "$W/esp/EFI/BOOT/BOOTX64.EFI"
    for route in ecam cf8; do
        local_bar=()
        [[ $route != cf8 ]] || local_bar=(-global nvme.msix-exclusive-bar=on)
        cp "$OVMF_VARS" "$W/vars.fd"
        chmod u+w "$W/vars.fd"
        rc=0
        run_vm "$route" -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
            -drive "if=pflash,format=raw,file=$W/vars.fd" \
            -drive "format=raw,file=fat:rw:$W/esp,if=none,id=esp" -device ide-hd,drive=esp,bootindex=0,bus=ide.5 \
            "${local_bar[@]}" -fw_cfg "name=opt/fsc/flr-$route,string=1" -device isa-debug-exit,iobase=0xf4,iosize=4 || rc=$?
        [[ $rc == 33 ]] || fail "$route guest did not finish (QEMU status $rc)"
        tr -d '\r' < "$W/serial-$route.log" | grep -Fx "[NATIVE FLR] $route: clean MSI-X and NVMe Identify IRQ recovered" || fail "$route recovery marker missing"
    done
fi
rm -rf -- "$W"
