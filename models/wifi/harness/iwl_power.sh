#!/usr/bin/env bash
# AX210 by default; WIFI_CHIP=mt7922 selects MediaTek. Under tools/build/b
# run use qemu, native:models/wifi/{Native or NativeMt7922}, nonative, and efi
# or pass the focused firmware EFI as argument two. WIFI_SCENARIO=outage
# tests automatic alternate-BSSID recovery after losing the entire ESS;
# WIFI_SCENARIO=roam tests an immediate handoff without renewing DHCP.
# WIFI_SCENARIO=cold-rfkill starts a split-firmware Intel device hard blocked.
set -euo pipefail
H=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$H/../../.." && pwd)
source "$ROOT/scripts/hostfiles.sh"
case "${1:-all}" in oracle|native|all) phase=${1:-all} ;; *) exit 2 ;; esac
export IWL_PLATFORM=${IWL_PLATFORM:-ax210}
chip=${WIFI_CHIP:-iwl}
scenario=${WIFI_SCENARIO:-rfkill}
case "$chip" in
    iwl) export IWL_MODEL_ARGS="--verbose ${IWL_MODEL_ARGS:-}" ;;
    mt7922) export MT7922_MODEL_ARGS="--verbose ${MT7922_MODEL_ARGS:-}" ;;
    *) echo "unknown WIFI_CHIP: $chip" >&2; exit 2 ;;
esac
case "$scenario" in
    rfkill|roam|outage) ;;
    cold-rfkill)
        case "$chip:$IWL_PLATFORM" in
            iwl:7265d|iwl:8260|iwl:8265) IWL_MODEL_ARGS+=" --rfkill" ;;
            *) echo 'cold-rfkill needs IWL_PLATFORM=7265d, 8260 or 8265' >&2; exit 2 ;;
        esac ;;
    *) echo "unknown WIFI_SCENARIO: $scenario" >&2; exit 2 ;;
esac
mkdir -p "$ROOT/.cache"
W=$(mktemp -d "$ROOT/.cache/iwl-power.XXXXXXXX")
echo "Wi-Fi power results: $W"
if [[ $phase != native ]]; then
    if [[ $chip == mt7922 ]]; then
        WORKDIR="$W/linux" ICOUNT=off SMP=1 TESTS='probe up ps rfkill' bash "$H/../Mt7922/harness/run_mt7922.sh"
        if [[ $scenario != rfkill ]]; then
            WORKDIR="$W/linux-roam" ICOUNT=off SMP=1 TESTS='probe up roam' bash "$H/../Mt7922/harness/run_mt7922.sh"
        fi
    else
        tests='probe up scan power'
        case "$scenario" in
            cold-rfkill) tests='probe cold-rfkill up scan reconnect' ;;
            roam|outage) tests+=' reconnect roam' ;;
        esac
        WORKDIR="$W/linux" ICOUNT=off SMP=1 TESTS="$tests" bash "$H/run_iwl.sh"
    fi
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
    rm -f "$mon" "$W/os/$chip/fw.img" "$W/os/$chip/model.so" "$W/os/$chip/"*.ucode
    rm -rf "$W/os/$chip/fwdisk" "$W/os/esp"
}
trap cleanup EXIT
read -r port <&"${PEER[0]}"
WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/models/wifi/Mt7922/harness/mt7922_ctl.py" \
    "$W/os/serial.raw" "$mon" "wifi_$chip" "$W/ctl.log" & ctl=$!
steps=
if [[ $scenario == cold-rfkill ]]; then
    steps="status ctl:rfkill_off wait:rfkill-off "
elif [[ $scenario != rfkill ]]; then
    export WIFI_ENV_SPEC="ssid=fsc-open,ch=6,sec=open,bssid=02:f5:c0:00:00:01;ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:00:02;ssid=fsc-wpa3,ch=149,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:03;ssid=fsc-6g,ch=6g:37,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:04,pwe=1;ssid=fsc-wpa2,ch=1,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:01:02"
    steps="ctl:ap_02:f5:c0:00:01:02_off sleep:500 "
fi
steps+="scan connect:fsc-wpa2:fsc-passphrase dhcp"
if [[ $scenario != cold-rfkill ]]; then steps+=" ps:1 tcp-idle:$port sleep:500"; fi
if [[ $scenario == cold-rfkill ]]; then
    steps+=" ping:3 tcp:$port disconnect status"
elif [[ $scenario == outage ]]; then
    # Longer than the bounded initial join. No second connect or PS request.
    steps+=" ctl:ap_02:f5:c0:00:00:02_off wait:roaming wait:disconnected sleep:18000 status"
    steps+=" ctl:ap_02:f5:c0:00:01:02_on wait:connected dhcp"
elif [[ $scenario == roam ]]; then
    steps+=" ctl:ap_02:f5:c0:00:01:02_on sleep:500 ctl:ap_02:f5:c0:00:00:02_off wait:roaming wait:connected"
else
    # Intel models the asserted kill line; MediaTek models RF switch power.
    block=on; release=off
    if [[ $chip == mt7922 ]]; then block=off; release=on; fi
    steps+=" ctl:rfkill_$block wait:rfkill status ctl:rfkill_$release wait:rfkill-off wait:connected dhcp"
fi
if [[ $scenario != cold-rfkill ]]; then steps+=" tcp-idle:$port sleep:500 ps:0 ping:3 status"; fi
WORKDIR="$W" OS_EFI="$(realpath "$efi")" WIFI_SECURITY=wpa2 WIFI_STEPS="$steps" \
    EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
    bash "$ROOT/harness/multi/multi.sh" --mode os --require-all "$chip"
python3 -I "$H/iwl_verdict.py" "$W" --native-power --chip "$chip" --scenario "$scenario"
