#!/usr/bin/env bash
# tools/build/b run bash scripts/test_tcp6.sh [--oracle-only | --native ESP_DIRECTORY]
set -euo pipefail
umask 077
root=$(cd "$(dirname "$0")/.." && pwd)
cd "$root"
source scripts/hostfiles.sh
mode=${1:-both}
work=${WORKDIR:-$root/.tcp6-work/run-$$}
mkdir -p "$work"
work=$(realpath "$work")
export TMPDIR=$work
if [[ $mode == --run ]]; then
    name=${2:?test leg}
    shift 2
    out=$work/$name
    mkdir -p "$out"
    python3 -I scripts/tcp6_wire.py --qemu "${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}" \
        --kernel "${VMLINUZ:?requires pinned Linux}" --ovmf "$OVMF_CODE" --initrd "$work/oracle.cpio.gz" \
        --out "$out" --sockdir "$(sock_dir "$out")" "$@" || {
        tail -n 25 "$out"/{client,peer,wire}.log "$out"/*.qemu >&2
        exit 1
    }
    grep -aE 'TCP6-|\[TCP6\]' "$out"/{client,peer,wire}.log
    exit
fi
export WORKDIR=$work B_VM_MEM=1024
cc -static -O2 -Wall -Wextra -Werror scripts/tcp6_oracle.c -o "$work/oracle-bin"
python3 -I scripts/tcp6_wire.py --pack "$work/oracle.cpio.gz" "$work/oracle-bin" "${BUSYBOX:?requires pinned BusyBox}"
case $mode in
    --oracle-only|both)
        tools/build/b vm --weight 2 --kvm --tag tcp6-oracle -- bash scripts/test_tcp6.sh --run oracle
        [[ $mode == both ]] || exit 0
        bash scripts/build_rbt_kernel.sh "$work/image" tcp
        esp=$work/image/esp ;;
    --native) esp=$(realpath -e "${2:?ESP directory}") ;;
    *) echo "unknown TCP6 test mode: $mode" >&2; exit 2 ;;
esac
tools/build/b vm --weight 2 --kvm --tag tcp6-native -- bash scripts/test_tcp6.sh --run native --efi "$esp"
