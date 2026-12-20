#!/usr/bin/env bash
# Compare Linux's sdhci-pci/mmc_block with the native block service on the same
# sparse SDSC + SDHC media. A stale-token card and an empty slot are controls.
# No caller-supplied media: only write to fresh disposable fixtures in this run.
# SDHCI_EMMC=1 checks eMMC user-area reads on QEMU with -device emmc.
# The MMC fixture has a matching write ticket but must remain read-only.
set -euo pipefail
S=$(cd -- "$(dirname -- "$(realpath "$0")")" && pwd)
source "$S/../hostfiles.sh"
# Outside b, use this host's installed kernel rather than assuming a fixed ABI.
if [[ -z ${B_PIN_DIR:-} && ${B_STRICT:-0} == 0 ]]; then
    VMLINUZ=${VMLINUZ:-/boot/vmlinuz-$KVER}
    BUSYBOX=${BUSYBOX:-$(command -v busybox || true)}
fi
mode=${1:---both}
case $mode in --linux-only|--rbt-only|--rbt-ro|--both) ;; *) exit 2 ;; esac
mkdir -p "${WORKDIR:-$S/../../.cache}"
work=$(mktemp -d "${WORKDIR:-$S/../../.cache}/sdhci.XXXXXXXX")
echo "SDHCI artifacts: $work"
if [[ $mode != --linux-only ]]; then
    install -Dm644 "${OS_EFI:-${B_PIN_EFI:?set OS_EFI}}" "$work/esp/EFI/BOOT/BOOTX64.EFI"
fi
cd "$work"
media() { python3 -IB "$S/test_sdhci_media.py" "$@"; }
media prepare
args=("${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=kvm -cpu host -smp 1 -m 512
      -nodefaults -display none -vga none -nic none -monitor none -no-reboot)
# Leave the first controller at its defaults. On the second, clear SDMA
# and ADMA2 support from QEMU's 0x057834b4 so Linux exercises PIO as well.
caps=('' ',capareg=0x053034b4' '')
for i in 0 1 2; do
    args+=(-device "sdhci-pci,id=host$i${caps[i]}" -drive "if=none,id=media$i,format=raw,file=card$i.raw"
           -device "sd-card,bus=pcie.0/host$i/sd-bus,drive=media$i")
done
if [[ ${SDHCI_EMMC:-0} == 1 ]]; then
    # QEMU models eMMC on the SD bus but rejects the embedded slot-type bit.
    args+=(-device sdhci-pci,id=mmc,capareg=0x053034b4 -drive if=none,id=emedia,format=raw,file=card3.raw
           -device emmc,bus=pcie.0/mmc/sd-bus,drive=emedia)
fi
args+=(-device sdhci-pci,id=empty)
printf '%s\n' sdhci_send_command sdhci_response4 sdhci_response16 sdcard_read_block sdcard_write_block >events
seconds=${TIMEOUT:-30}
if [[ -x $S/../../tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$S/../../tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 1 --mem 512 --max "$((3 * seconds + 15))" --tag sdhci
fi
verify() {
    tr -d '\r' <"$1.raw" >"$1.serial"
    sed -n 's/^\[SDHCI-CHECK\] //p' "$1.serial" | LC_ALL=C sort >"$1.actual"
    diff -u "expected.$2" "$1.actual"
    if [[ ${SDHCI_EMMC:-0} == 1 ]]; then
        grep -Fq 'sdhci_send_command CMD01 ' "$1.trace"
        grep -Fq 'sdhci_send_command CMD08 ARG[0x00000000]' "$1.trace"
        if [[ $1 != linux ]]; then
            grep -Eq '^\[SDHCI\] read-only bdev=[0-9]+ eMMC user blocks=16777216$' "$1.serial"
            grep -Fq 'sdhci_send_command CMD17 ARG[0x00ffffff]' "$1.trace"
        fi
        echo "PASS: $1 eMMC CMD1, EXT_CSD and user-area reads"
    fi
    grep -q sdcard_read_block "$1.trace"
    media verify "$1" "$2"
    echo "PASS: $1 SDSC + SDHC ($2), stale-token protection, host image contents"
}
if [[ $mode == --both || $mode == --linux-only ]]; then
    mkdir -p root/{bin,dev,sys,proc}
    cp "$BUSYBOX" root/bin/busybox
    cp permit-* pattern-* root/
    if [[ ${SDHCI_EMMC:-0} == 1 ]]; then touch root/emmc; fi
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
disks="mmcblk0 mmcblk1 mmcblk2"
if [ -f /emmc ]; then disks="$disks mmcblk3"; fi
for disk in $disks; do
    for i in $(seq 1 50); do
        [ ! -b "/dev/${disk}p1" ] || break
        sleep 0.1
    done
done
read_crc() {
    dd if="/dev/$disk" of=/sector bs=512 skip="$1" count="$2" iflag=direct 2>/dev/null
    set -- "$1" "$2" $(crc32 /sector)
    echo "[SDHCI-CHECK] blocks=$blocks lba=$1 count=$2 crc=$3"
}
for disk in $disks; do
    tag=SDHCI-CHECK
    case $(cat "/sys/class/block/$disk/device/type") in
        SD) ;;
        MMC) [ -f /emmc ]; tag=SDHCI-EMMC ;;
        *) exit 1 ;;
    esac
    [ "$(cat /sys/class/block/${disk}p1/start)" = 2048 ]
    [ "$(cat /sys/class/block/${disk}p1/size)" = 8192 ]
    blocks=$(cat /sys/class/block/$disk/size)
    read_crc 0 1
    read_crc 4095 2
    read_crc "$((blocks - 1))" 1
    [ "$tag" = SDHCI-CHECK ] || continue
    dd if="/dev/$disk" of=/ticket bs=512 skip=1 count=1 iflag=direct 2>/dev/null
    if cmp -s /ticket "/permit-$blocks"; then
        # BusyBox can fall back to buffered I/O on an unaligned O_DIRECT
        # buffer. Keep the block device open at 512 bytes throughout so a
        # page-sized read/modify/write cannot touch neighboring sectors.
        exec 3<>"/dev/$disk"
        blockdev --setbsz 512 "/dev/$disk"
        [ "$(blockdev --getbsz "/dev/$disk")" = 512 ]
        for n in 0 1; do
            dd if="/pattern-$blocks" of="/dev/$disk" bs=512 count=1 skip="$n" \
               seek="$((blocks - 2 + n))" oflag=direct conv=notrunc,fsync 2>/dev/null
        done
        blockdev --flushbufs "/dev/$disk"
        exec 3>&-
        read_crc "$((blocks - 2))" 2
    fi
done
poweroff -f
INIT
    chmod +x root/init
    (cd root && find . -print0 | cpio --quiet --null -o -H newc | gzip -1) >initrd.gz
    media fresh
    timeout "$seconds" "${args[@]}" -serial file:linux.raw -trace events=events,file=linux.trace \
        -kernel "$VMLINUZ" -initrd initrd.gz -append 'console=ttyS0 panic=1' >linux.qemu 2>&1
    verify linux rw
    grep -E 'mmc[0-9]+: SDHCI controller on PCI .* using PIO' linux.serial
fi
run_rbt() {
    local name=$1 policy=$2 readonly_count=$3
    shift 3
    media fresh
    install -m600 "$OVMF_VARS" vars.fd
    : >serial.raw
    python3 -IB "$S/qemu_session.py" "$PWD" "$seconds" '[STOR] DONE' '' '' \
        "${args[@]}" -serial file:serial.raw -trace events=events,file="$name.trace" \
        -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
        -drive if=pflash,format=raw,file=vars.fd -drive format=raw,file=fat:rw:esp \
        -fw_cfg name=opt/fsc/sdhci-test,string=1 "$@"
    mv serial.raw "$name.raw"
    verify "$name" "$policy"
    mapfile -t devs < <(sed -nE 's/^\[SDHCI\] (read-only|test-tail) bdev=([0-9]+) .*/\2/p' "$name.serial" | sort -u)
    local mmc=${SDHCI_EMMC:-0}
    [[ ${#devs[@]} == $((3 + mmc)) ]]
    [[ $(grep -c '^\[SDHCI\] bounds and read-only PASS' "$name.serial") == $((readonly_count + mmc)) ]]
    for dev in "${devs[@]}"; do
        grep -Fx "[PART] dev$dev #0 MBR-FAT32 start=2048 blocks=8192 ro" "$name.serial"
    done
    # CMD17 must address the final SDSC sector in bytes, SDHC in blocks.
    grep -F 'sdhci_send_command CMD17 ARG[0x03fffe00]' "$name.trace"
    grep -F 'sdhci_send_command CMD17 ARG[0x007fffff]' "$name.trace"
}
if [[ $mode != --linux-only ]]; then
    run_rbt rbt-ro ro 3
    if [[ $mode == --rbt-ro ]]; then exit 0; fi
    run_rbt rbt rw 1 -fw_cfg name=opt/fsc/sdhci-write-test,file=authorize
    [[ $(grep -c '^\[SDHCI\] bounded write, flush and readback PASS' rbt.serial) == 2 ]]
    if [[ $mode == --both ]]; then diff -u linux.actual rbt.actual; fi
fi
