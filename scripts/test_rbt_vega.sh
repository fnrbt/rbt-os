#!/usr/bin/env bash
# Run from the source tree with the Raven/Picasso model and firmware available.
# QEMU_BIN can select a QEMU with fsc-pci-model support.
set -euo pipefail

if (( $# < 1 || $# > 2 )); then
    echo "usage: $0 NATIVE_EFI [raven|picasso]" >&2
    exit 2
fi
case ${2:-} in
    '') chips=(raven picasso) ;;
    raven|picasso) chips=("$2") ;;
    *) echo "unknown Vega chip: $2" >&2; exit 2 ;;
esac
root=$(cd "$(dirname "$0")/.." && pwd)
OS_EFI=$(realpath -e -- "$1")
export OS_EFI
work=${WORKDIR:-$root/models/gpu/runs/rbt-vega-$(date +%m%d-%H%M%S)-$$}
work=$(realpath -m -- "$work")
cd "$root"

# Gate the native runs on amdgpu reproducing the same two-engine dependency
# on every selected chip. Each Linux boot exercises the first bind only.
for chip in "${chips[@]}"; do
    WORKDIR="$work/linux/$chip" AMD_REBIND=0 \
        bash harness/multi/multi.sh --mode linux --require-all "vega-native:$chip"
done

for chip in "${chips[@]}"; do
    dir=$work/$chip
    WORKDIR="$dir" bash harness/multi/multi.sh --mode os --require-all "vega-native:$chip"
    cmp -- "$OS_EFI" "$dir/os/esp/EFI/BOOT/BOOTX64.EFI"
done
