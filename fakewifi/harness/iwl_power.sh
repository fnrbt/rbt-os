#!/usr/bin/env bash
# AX210 by default. Under tools/build/b run use pins qemu native:fakewifi/Native
# nonative and either efi, or pass the focused firmware EFI as argument two.
set -euo pipefail
H=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$H/../.." && pwd)
source "$ROOT/scripts/hostfiles.sh"
case "${1:-all}" in oracle|native|all) phase=${1:-all} ;; *) exit 2 ;; esac
export IWL_PLATFORM=${IWL_PLATFORM:-ax210}
mkdir -p "$ROOT/.cache"
W=$(mktemp -d "$ROOT/.cache/iwl-power.XXXXXXXX")
echo "Wi-Fi power results: $W"
if [[ $phase != native ]]; then
    WORKDIR="$W/linux" ICOUNT=off SMP=1 TESTS='probe up scan power' bash "$H/run_iwl.sh"
fi
[[ $phase != oracle ]] || exit 0
efi=${2:-${B_PIN_EFI:-}}
if [[ ! -s $efi || ( -z ${2:-} && ${B_PIN_EFI_COMPILER:-} != rbt ) ]]; then
    echo 'EFI BUILD FAILED: supply a pinned or explicit RBT EFI' >&2
    exit 2
fi
mkdir -p "$W/os"
mon="$(sock_dir "$W")/iwl.sock"
coproc PEER { exec python3 -I "$H/wifi_peer.py" 0 "$W/peer.log"; }
peer=$PEER_PID
ctl=
cleanup() {
    if [[ -n $ctl ]]; then kill "$ctl" 2>/dev/null || :; wait "$ctl" 2>/dev/null || :; fi
    kill "$peer" 2>/dev/null || :; wait "$peer" 2>/dev/null || :
    rm -f "$mon" "$W/os/iwl/fw.img" "$W/os/iwl/model.so" "$W/os/iwl/"*.ucode
    rm -rf "$W/os/iwl/fwdisk" "$W/os/esp"
}
trap cleanup EXIT
read -r port <&"${PEER[0]}"
WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/fakewifi/Mt7922/harness/mt7922_ctl.py" \
    "$W/os/serial.raw" "$mon" wifi_iwl "$W/ctl.log" & ctl=$!
steps="scan connect:fsc-wpa2:fsc-passphrase dhcp ps:1 tcp-idle:$port sleep:500"
steps+=" ctl:rfkill_on wait:rfkill status ctl:rfkill_off wait:rfkill-off wait:connected"
steps+=" dhcp tcp-idle:$port sleep:500 ps:0 ping:3 status"
WORKDIR="$W" OS_EFI="$(realpath "$efi")" WIFI_SECURITY=wpa2 WIFI_STEPS="$steps" \
    EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
    bash "$ROOT/harness/multi/multi.sh" --mode os --require-all iwl
python3 -I "$H/iwl_verdict.py" "$W" --native-power
