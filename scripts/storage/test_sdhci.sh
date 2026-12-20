#!/usr/bin/env bash
# Compare Linux's sdhci-pci/mmc_block with the native block service on the same
# sparse SDSC + SDHC media. A third host has no card. Run with OS_EFI or b run.
set -euo pipefail
S=$(cd -- "$(dirname -- "$(realpath "$0")")" && pwd)
source "$S/../hostfiles.sh"
mode=${1:---both}
case $mode in --linux-only|--rbt-only|--both) ;; *) exit 2 ;; esac
mkdir -p "${WORKDIR:-$S/../../.cache}"
work=$(mktemp -d "${WORKDIR:-$S/../../.cache}/sdhci.XXXXXXXX")
echo "SDHCI artifacts: $work"
if [[ $mode != --linux-only ]]; then
    install -Dm644 "${OS_EFI:-${B_PIN_EFI:?set OS_EFI}}" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    install -m600 "$OVMF_VARS" "$work/vars.fd"
fi
cd "$work"
python3 -I - >expected <<'PY'
import hashlib, struct, zlib
for index, blocks in enumerate((131072, 8388608)):
    with open(f'card{index}.raw', 'wb') as card:
        card.truncate(blocks * 512)
        for lba, count in ((0, 1), (4095, 2), (blocks - 1, 1)):
            data = bytearray(hashlib.shake_256(struct.pack('<QQ', blocks, lba)).digest(count * 512))
            if lba == 0:
                data[446:] = bytes(66)
                struct.pack_into('<B3xII', data, 450, 0x0c, 2048, 8192)
                data[510:] = b'\x55\xaa'
            card.seek(lba * 512)
            card.write(data)
            print(f'blocks={blocks} lba={lba} count={count} crc={zlib.crc32(data):08x}')
PY
LC_ALL=C sort -o expected expected
args=("${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=kvm -cpu host -smp 1 -m 512
      -nodefaults -display none -vga none -nic none -monitor none -no-reboot)
# Leave the first controller at its defaults. On the second, clear SDMA
# and ADMA2 support from QEMU's 0x057834b4 so Linux exercises PIO as well.
caps=('' ',capareg=0x053034b4')
for i in 0 1; do
    args+=(-device "sdhci-pci,id=host$i${caps[i]}" -drive "if=none,id=media$i,format=raw,file=card$i.raw"
           -device "sd-card,bus=pcie.0/host$i/sd-bus,drive=media$i")
done
args+=(-device sdhci-pci,id=empty)
printf '%s\n' sdhci_send_command sdhci_response4 sdhci_response16 sdcard_read_block sdcard_write_block >events
seconds=${TIMEOUT:-30}
if [[ -x $S/../../tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$S/../../tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 1 --mem 512 --max "$((2 * seconds + 15))" --tag sdhci
fi
verify() {
    tr -d '\r' <"$1.raw" >"$1.serial"
    sed -n 's/^\[SDHCI-CHECK\] //p' "$1.serial" | LC_ALL=C sort >"$1.actual"
    diff -u expected "$1.actual"
    grep -q sdcard_read_block "$1.trace"
    if grep -q sdcard_write_block "$1.trace"; then echo "$1 modified SD media" >&2; exit 1; fi
    echo "PASS: $1 SDSC and SDHC block contents"
}
if [[ $mode != --rbt-only ]]; then
    mkdir -p root/{bin,dev,sys,proc}
    cp "$BUSYBOX" root/bin/busybox
    for module in sdhci-pci mmc_block; do
        modprobe -d "${MODROOT:-/}" -S "$KVER" --show-depends "$module"
    done >modules
    : >root/load
    while read -r op src _; do
        [[ $op == insmod ]] || continue
        name=${src##*/}; name=${name%.zst}; name=${name%.xz}
        [[ ! -e root/$name ]] || continue
        case $src in
            *.zst) zstd -dc -- "$src" ;;
            *.xz) xz -dc -- "$src" ;;
            *.ko) cat -- "$src" ;;
            *) echo "Unsupported module: $src" >&2; exit 1 ;;
        esac >"root/$name"
        printf 'insmod /%s\n' "$name" >>root/load
    done <modules
    cat >root/init <<'INIT'
#!/bin/busybox sh
set -eu
/bin/busybox --install -s /bin
mount -t devtmpfs devtmpfs /dev
mount -t sysfs sysfs /sys
mount -t proc proc /proc
. /load
for i in $(seq 1 50); do
    [ ! -b /dev/mmcblk1p1 ] || [ ! -b /dev/mmcblk0p1 ] || break
    sleep 0.1
done
read_crc() {
    dd if="/dev/$disk" of=/sector bs=512 skip="$1" count="$2" iflag=direct 2>/dev/null
    set -- "$1" "$2" $(crc32 /sector)
    echo "[SDHCI-CHECK] blocks=$blocks lba=$1 count=$2 crc=$3"
}
for disk in mmcblk0 mmcblk1; do
    [ "$(cat /sys/class/block/${disk}p1/start)" = 2048 ]
    [ "$(cat /sys/class/block/${disk}p1/size)" = 8192 ]
    blocks=$(cat /sys/class/block/$disk/size)
    read_crc 0 1
    read_crc 4095 2
    read_crc "$((blocks - 1))" 1
done
poweroff -f
INIT
    chmod +x root/init
    (cd root && find . -print0 | cpio --quiet --null -o -H newc | gzip -1) >initrd.gz
    timeout "$seconds" "${args[@]}" -serial file:linux.raw -trace events=events,file=linux.trace \
        -kernel "$VMLINUZ" -initrd initrd.gz -append 'console=ttyS0 panic=1' >linux.qemu 2>&1
    verify linux
    grep -E 'mmc[0-9]+: SDHCI controller on PCI .* using PIO' linux.serial
fi
if [[ $mode != --linux-only ]]; then
    : >serial.raw
    python3 -IB "$S/qemu_session.py" "$PWD" "$seconds" '[STOR] DONE' '' '' \
        "${args[@]}" -serial file:serial.raw -trace events=events,file=rbt.trace \
        -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
        -drive if=pflash,format=raw,file=vars.fd -drive format=raw,file=fat:rw:esp \
        -fw_cfg name=opt/fsc/sdhci-test,string=1
    mv serial.raw rbt.raw
    verify rbt
    mapfile -t devs < <(sed -n 's/^\[SDHCI\] read-only bdev=\([0-9]*\) .*/\1/p' rbt.serial)
    [[ ${#devs[@]} == 2 && ${devs[0]} != "${devs[1]}" ]]
    [[ $(grep -c '^\[SDHCI\] bounds and read-only PASS' rbt.serial) == 2 ]]
    for dev in "${devs[@]}"; do
        grep -Fx "[PART] dev$dev #0 MBR-FAT32 start=2048 blocks=8192 ro" rbt.serial
    done
    # CMD17 must address the final SDSC sector in bytes, SDHC in blocks.
    grep -F 'sdhci_send_command CMD17 ARG[0x03fffe00]' rbt.trace
    grep -F 'sdhci_send_command CMD17 ARG[0x007fffff]' rbt.trace
    if [[ $mode == --both ]]; then diff -u linux.actual rbt.actual; fi
fi
