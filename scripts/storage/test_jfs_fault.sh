#!/usr/bin/env bash
# Inject a real write EIO during a published transaction, inspect its partially
# checkpointed media, then cold-boot it. No path to an existing disk is accepted.
# OS_EFI=... bash scripts/storage/test_jfs_fault.sh [nvme|ahci|invalid|nearfull|full|recovery|mkfs]...
set -euo pipefail
S=$(cd -- "$(dirname -- "$(realpath "$0")")" && pwd)
source "$S/../hostfiles.sh"
mkdir -p "${WORKDIR:-$S/../../.cache}"
work=$(mktemp -d "${WORKDIR:-$S/../../.cache}/jfs-fault.XXXXXXXX")
work=$(realpath "$work")
echo "JFS fault artifacts: $work"
install -Dm644 "${OS_EFI:-${B_PIN_EFI:?set OS_EFI}}" "$work/esp/EFI/BOOT/BOOTX64.EFI"
cd "$work"
seconds=${TIMEOUT:-45}
boot() {
    local label=$1 disk=$2 device=$3
    local args=(-drive "if=none,id=testdisk,format=raw,file=$disk,werror=report")
    if [[ $device == ahci ]]; then
        args+=(-device ide-hd,drive=testdisk,bus=ide.0,serial=jfs-test)
    else
        args+=(-device nvme,drive=testdisk,serial=jfs-test)
    fi
    install -m600 "$OVMF_VARS" vars.fd
    : >serial.raw
    local vm=()
    if [[ -x $S/../../tools/build/b || -n ${B_PIN_DIR:-} ]]; then
        vm=("$S/../../tools/build/b" vm --weight 1 --mem 512 --max "$seconds" --)
    fi
    "${vm[@]}" python3 -IB "$S/qemu_session.py" "$PWD" "$seconds" '[STOR] DONE' '' '' \
        "${QEMU_BIN:-qemu-system-x86_64}" -machine q35,accel=kvm -cpu host -smp 1 -m 512 \
        -display none -vga none -nic none -monitor none -serial file:serial.raw -no-reboot \
        -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
        -drive if=pflash,format=raw,file=vars.fd \
        -drive if=none,id=esp,format=raw,file=fat:rw:../esp -device ide-hd,drive=esp,bus=ide.5,bootindex=0 \
        "${args[@]}"
    mv qemu.out "$label.qemu"
    tr -d '\r' <serial.raw >"$label.serial"
}
if (($# == 0)); then set -- nvme ahci invalid; fi
for mode do
    case $mode in
        nvme|ahci) scenario=interrupted ;;
        invalid|nearfull|full|recovery|mkfs) scenario=$mode ;;
        *) echo "unknown scenario: $mode" >&2; exit 2 ;;
    esac
    mkdir "$work/$mode"
    cd "$work/$mode"
    bash "$S/mkimg.sh" disk.img 512 jfsonly >layout
    if [[ $scenario != mkfs ]]; then python3 -IB "$S/jfs_recovery.py" seed disk.img "$scenario"; fi
    if [[ $scenario == invalid ]]; then
        sha256sum disk.img >before.sha256
        boot invalid disk.img nvme
        grep -Fx '[JFS] mount: journal replay fail' invalid.serial
        grep -Fx '[STOR] self-test FAIL' invalid.serial
        sha256sum -c before.sha256
        echo 'PASS: rejected late invalid journal target without writing the valid prefix'
    else
        if [[ $scenario == interrupted ]]; then
            boot interrupted blkdebug:fault.conf:disk.img "$mode"
            python3 -IB "$S/verify.py" disk.img interrupted.serial --jfs interrupted
            if [[ $mode == ahci ]]; then
                grep -Fx '[AHCI0 p0] disk identity revalidated' interrupted.serial
                grep -Fx '[AHCI0 p0] port restored after COMRESET' interrupted.serial
            fi
            scenario=restart
        fi
        boot "$scenario" disk.img "$mode"
        python3 -IB "$S/verify.py" disk.img "$scenario.serial" --jfs "$scenario"
        echo "PASS: JFS $mode $scenario"
    fi
done
