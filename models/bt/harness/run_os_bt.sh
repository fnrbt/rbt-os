#!/usr/bin/env bash
# Boot the native EFI with both cold Bluetooth controllers, then remove each.
# Run from any directory: bash models/bt/harness/run_os_bt.sh
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
b=$root/tools/build/b
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$root"
    B_PINS='qemu efi native:models/bt/Native nonative' exec "$b" run bash models/bt/harness/run_os_bt.sh
fi
source "$root/scripts/hostfiles.sh"
[[ -s ${B_PIN_EFI:-} ]] || { echo 'FAIL: no pinned native EFI' >&2; exit 2; }
qemu=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
model=${MODEL_SO:-$root/models/bt/Native/out/libfakebt_model.so}
[[ -x $qemu && -s $model ]] || { echo 'FAIL: missing Bluetooth model or QEMU pin' >&2; exit 2; }
base=${WORKDIR:-$root/models/bt/runs}
mkdir -p "$base"
work=$(mktemp -d -p "$base" os-bt.XXXXXX)
work=$(realpath "$work")
trap 'rm -f -- "$work/fw.img" "$work/vars.fd" "$work/esp/EFI/BOOT/BOOTX64.EFI"' EXIT
mkdir -p "$work/esp/EFI/BOOT" "$work/stage/firmware"/{intel,mediatek}
cp "$B_PIN_EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
cp "$OVMF_VARS" "$work/vars.fd"
chmod u+w "$work/vars.fd"
for f in intel/ibt-0040-0041.sfi intel/ibt-0040-0041.ddc mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin; do
    if [[ -r $FW_DIR/$f ]]; then cp "$FW_DIR/$f" "$work/stage/firmware/$f"
    else zstd -qdc "$FW_DIR/$f.zst" > "$work/stage/firmware/$f"
    fi
done
# A GPT ESP supplies firmware; the separate writable JFS partition owns
# bonds across system reset. Plain attachment does not need a state volume.
layout=("EFI system:esp:1:70")
if [[ ${BT_PLAIN:-0} != 1 ]]; then layout+=("FSCTEST-JFS:linux:71:4"); fi
python3 -I "$root/scripts/storage/gptmake.py" "$work/fw.img" 76 512 "${layout[@]}" >/dev/null
mkfs.fat -F 32 -S 512 -s 1 --offset=2048 "$work/fw.img" 71680 >/dev/null
MTOOLS_SKIP_CHECK=1 mcopy -s -i "$work/fw.img@@1M" "$work/stage/firmware" ::/
rm -r "$work/stage"
unset DISPLAY WAYLAND_DISPLAY
accel=${BT_ACCEL:-tcg}
vmargs=()
if [[ $accel = kvm ]]; then vmargs+=(--kvm); fi
if "$b" vm "${vmargs[@]}" --tag os-bt --weight 1 --mem 512 --max 180 -- \
    python3 -I "$root/models/bt/harness/run_os_bt.py" "$work" "$(realpath "$qemu")" "$(realpath "$model")" "$accel"; then
    echo "OS Bluetooth logs: $work"
else
    grep -aE '\[BT\]|\[FW\]|PANIC' "$work/serial.log" >&2 || true
    tail -n 8 "$work"/{qemu,ax211,mt7922}.log >&2 || true
    echo "OS Bluetooth failure logs: $work" >&2
    exit 1
fi
