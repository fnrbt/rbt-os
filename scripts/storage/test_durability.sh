#!/usr/bin/env bash
# Run under b run with efi/qemu/nonative pins (qemu/nonative for --linux-only).
# One native writeback fixture per VM; NVMe uses 4 KiB blocks, AHCI 512 bytes.
set -euo pipefail
S=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$S/../.." && pwd)
linux_only=0
if [[ ${1:-} == --linux-only ]]; then linux_only=1; shift; fi
EFI=${B_PIN_EFI:-}
if ((!linux_only)); then
    [[ ${B_PIN_EFI_COMPILER:-} == rbt && -s $EFI ]] || { echo 'Missing pinned RBT EFI artifact' >&2; exit 1; }
fi
base=${WORKDIR:-$ROOT/.cache/storage-test}
mkdir -p "$base"
work=$(mktemp -d "$base/durability.XXXXXXXX")
work=$(realpath "$work")

one() (
    set -euo pipefail
    local kind=$1 dir=$work/$1 bs spec
    mkdir "$dir"
    case $kind in
        nvme) bs=4096; spec=NVME=$dir/disk.raw:logical_block_size=4096,physical_block_size=4096 ;;
        ahci) bs=512; spec=AHCI=$dir/disk.raw ;;
        *) echo "Unknown controller: $kind" >&2; exit 2 ;;
    esac
    python3 -I "$S/gptmake.py" "$dir/init.raw" 8 "$bs" \
        'FSCTEST-RAW:linux:1:4' 'Protected:linux:5:1' > "$dir/layout"
    printf 'protected fixture\n' | dd of="$dir/init.raw" bs=1 seek=$((5 << 20)) conv=notrunc status=none
    bash "$S/cache_linux.sh" "$dir" "$kind" "$bs"
    (( ! linux_only )) || exit 0
    cp --sparse=always "$dir/init.raw" "$dir/disk.raw"
    env -u NVME -u AHCI "$spec" MACH=q35 BOOT=esp SMP=1 STOP='[STOR] DONE' \
        STORAGE_STALL="$kind" STORAGE_DURABILITY_IMAGE="$dir/linux.raw" \
        bash "$S/run_qemu.sh" "$EFI" "$dir" 85 > "$dir/run.log" 2>&1 || {
            cat "$dir/run.log" >&2
            exit 1
        }
    grep -Fxq '[STOR-DURABILITY] bounds, buffer and foreign channel denied' "$dir/serial.txt"
    grep -Fxq '[STOR-DURABILITY] dirty read, peer and abandoned grant verified' "$dir/serial.txt"
    grep -Fxq '[STOR-DURABILITY] probe status=-6' "$dir/serial.txt"
    grep -Fxq '[STOR-DURABILITY] PASS' "$dir/serial.txt"
    grep -Fxq '[STOR] lost-interrupts=0' "$dir/serial.txt"
    cat "$dir/run.log"
    printf '%s: PASS\n' "$kind"
)

(( $# )) || set -- nvme ahci
pids=()
for kind in "$@"; do one "$kind" & pids+=("$!"); done
rc=0
for pid in "${pids[@]}"; do wait "$pid" || rc=1; done
if ((rc)); then echo "Storage durability artifacts: $work" >&2
else rm -rf -- "$work"
fi
exit "$rc"
