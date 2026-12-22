#!/usr/bin/env bash
# From the checkout root: tools/build/b run /usr/bin/bash scripts/test_rbt_audio.sh /path/to/native.efi
# QEMU_BIN can select a QEMU with the ADL controller, ALC256 and iDisp models.
set -eu

if [[ $# != 1 ]]; then
    echo "usage: $0 NATIVE_EFI" >&2
    exit 2
fi
OS_EFI=$(realpath -e "$1")
export OS_EFI
export OS_READY_RE='\[RBT\] dispatch'
work=${WORKDIR:-$PWD/models/gpu/runs/rbt-audio-$(date +%m%d-%H%M%S)-$$}

run_leg() {
    local dir=$work/$1
    shift
    WORKDIR="$dir" /usr/bin/bash harness/multi/multi.sh --mode os --require-all "$@" || return
    cmp "$OS_EFI" "$dir/os/esp/EFI/BOOT/BOOTX64.EFI" || return
    grep -aFm1 '[RBT] dispatch' "$dir/os/serial.log"
}

# Keep both complete harness summaries, including kernel and GPU failures.
rc=0
run_leg hdmi gpu:edp1024_hdmi1920x1080 audio:display=1 || rc=$?
run_leg analog audio:analog=alc256 || rc=$?
exit "$rc"
