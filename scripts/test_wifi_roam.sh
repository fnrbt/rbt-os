#!/usr/bin/env bash
# Linux driver oracle, followed by FSC association and real peer traffic.
# B_PINS='efi qemu native:models/wifi/Native native:models/wifi/NativeMt7922 nonative' \
#     tools/build/b run bash scripts/test_wifi_roam.sh [oracle|native|all]
set -euo pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
case "${1:-all}" in oracle|native|all) phase=${1:-all} ;; *) exit 2 ;; esac
# An admitted focused RBT EFI from a composed snapshot can be supplied as the
# second argument; otherwise use only the EFI selected by the build pin.
efi=${2:-${B_PIN_EFI:-}}
if [[ $phase != oracle ]]; then
    if [[ ! -s $efi || ( -z ${2:-} && ${B_PIN_EFI_COMPILER:-} != rbt ) ]]; then
        echo 'EFI BUILD FAILED: no pinned or explicitly supplied RBT EFI' >&2
        exit 2
    fi
    efi=$(realpath "$efi")
fi
source "$R/scripts/hostfiles.sh"
mkdir -p "$R/.cache"
W=$(mktemp -d "$R/.cache/wifi-roam.XXXXXX")
echo "Wi-Fi results: $W"
trap 'rm -f "$W"/os-*/os/*/fw.img "$W"/os-*/os/*/model.so "$W"/os-*/os/iwl/*.ucode; rm -rf "$W"/os-*/os/*/fwdisk "$W"/os-*/os/esp' EXIT

base='ssid=fsc-open,ch=6,sec=open,bssid=02:f5:c0:00:00:01;ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:00:02;ssid=fsc-wpa3,ch=149,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:03;ssid=fsc-6g,ch=6g:37,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:04,pwe=1'
strong=02:f5:c0:00:01:01
weak=02:f5:c0:00:01:02
other=02:f5:c0:00:01:03
# Keep the initial AP first in the bridge and both Linux roam candidates in
# the same band; a stale, powered-off association must not steal downlink.
oracle_air="$base;ssid=fsc-roam,ch=1,sec=wpa2:fsc-passphrase,bssid=$strong,power=29;ssid=fsc-roam,ch=11,sec=wpa2:fsc-passphrase,bssid=$weak,power=6"
oracle() {
    local dev=$1 harness=$2 tests=$3
    env WORKDIR="$W/linux-$dev" NAME="wifi-$dev" TESTS="$tests" \
        MACHINE=pc SMP=1 ICOUNT=off TIMEOUT=150 ENV_SPEC="$oracle_air" MODEL_ARGS= bash "$R/$harness" &&
        grep -aqE "roam (PASS|OK) $strong -> $weak" "$W/linux-$dev/serial.log"
}
if [[ $phase != native ]]; then
    oracle iwl models/wifi/harness/run_iwl.sh 'probe up scan wpa3 roam' & a=$!
    oracle mt7922 models/wifi/Mt7922/harness/run_mt7922.sh 'probe up scan wpa2 wpa3 roam' & b=$!
    rc=0; wait "$a" || rc=1; wait "$b" || rc=1
    (( rc == 0 )) || exit "$rc"
fi
[[ $phase != oracle ]] || exit 0

air="$base;ssid=fsc-roam,ch=1,sec=wpa3:fsc-sae-password,bssid=$strong,power=23,pwe=1;ssid=fsc-roam,ch=44,sec=wpa3:fsc-sae-password,bssid=$weak,power=12,pwe=1;ssid=fsc-roam,ch=11,sec=wpa2:fsc-sae-password,bssid=$other,power=32"

native() (
    local dev=$1 folder="$W/os-$1" log mon ctl= port
    mkdir -p "$folder/os"
    log="$folder/os/serial.log"
    mon="$(sock_dir "$folder")/wifi-monitor.sock"
    coproc PEER { exec python3 -I "$R/models/wifi/harness/wifi_peer.py" 0 "$folder/peer.log"; }
    local peer=$PEER_PID
    trap 'if [[ -n $ctl ]]; then kill "$ctl" 2>/dev/null || :; wait "$ctl" 2>/dev/null || :; fi; kill "$peer" 2>/dev/null || :; wait "$peer" 2>/dev/null || :; rm -f "$mon"' EXIT
    read -r port <&"${PEER[0]}"
    WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$R/models/wifi/Mt7922/harness/mt7922_ctl.py" "$folder/os/serial.raw" "$mon" "wifi_$dev" "$folder/ctl.log" & ctl=$!
    local steps="scan connect:fsc-wpa2:fsc-passphrase dhcp tcp:$port disconnect connect:fsc-wpa3:fsc-sae-password dhcp ping:3"
    steps+=" ctl:ap_fsc-wpa3_deauth-unprot sleep:600 tcp:$port disconnect"
    steps+=" connect:fsc-roam:fsc-sae-password dhcp status tcp:$port ctl:ap_${strong}_off wait:roaming wait:connected status tcp:$port"
    env WORKDIR="$folder" OS_EFI="$efi" EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
        WIFI_SECURITY=wpa3 WIFI_STEPS="$steps" WIFI_ENV_SPEC="$air" \
        bash "$R/harness/multi/multi.sh" --mode os --require-all "$dev" || exit 1
    local model="$folder/os/$dev/model.log"
    grep -aq 'ap\[fsc-wpa2\]: .*: 4-way handshake complete (AKM 2, PMF False)' "$model"
    grep -aqF '[WLAN] unauthenticated deauth ignored (PMF)' "$log"
    [[ $(grep -ac 'ap\[fsc-roam\]: .*: 4-way handshake complete (AKM 8, PMF True)' "$model") = 2 ]]
    [[ $(grep -ac '^E echoed 21435346$' "$folder/peer.log") = 4 ]]
    awk -v from="$strong" -v to="$weak" '
        /\[WIFITEST\] status state 5/ && index($0, from) && /sec wpa3 roams 0/ { stage=1; next }
        stage==1 && /\[NET nd[0-9]+\] link down/ { exit 1 }
        stage==1 && /\[WIFITEST\] event roaming/ { roaming=1 }
        /\[WIFITEST\] status state 5/ && index($0, to) && /sec wpa3 roams 1/ && stage==1 && roaming { stage=2 }
        END { if (stage!=2) exit 1 }
    ' "$log"
    echo "$dev: WPA2, WPA3-SAE/PMF, H2E roam with retained carrier, and four peer echoes PASS"
)
native iwl & a=$!
native mt7922 & b=$!
rc=0; wait "$a" || rc=1; wait "$b" || rc=1
exit "$rc"
