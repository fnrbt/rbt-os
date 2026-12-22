#!/usr/bin/env bash
# WPA2-PSK/CCMP on the simulated AX211 and MT7922, Linux oracle before FSC.
# B_PINS='efi qemu native:models/wifi/Native native:models/wifi/NativeMt7922 nonative' \
#     tools/build/b run scripts/test_wifi_wpa2.sh
set -euo pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
[[ ${B_PIN_EFI_COMPILER:-} = rbt && -s ${B_PIN_EFI:-} ]] || {
    echo 'EFI BUILD FAILED: use tools/build/b run with the RBT EFI and Wi-Fi model pins' >&2
    exit 2
}

mkdir -p "$R/.cache"
W=$(mktemp -d "$R/.cache/wifi-wpa2.XXXXXX")
echo "WPA2 results: $W"
# Retain verdicts and logs, not firmware disks or copied model libraries.
trap 'rm -f "$W"/os-*/os/*/fw.img "$W"/os-*/os/*/model.so "$W"/os-*/os/iwl/*.ucode; rm -rf "$W"/os-*/os/*/fwdisk "$W"/os-*/os/esp' EXIT

oracle() {
    local dev=$1 harness=$2
    env WORKDIR="$W/linux-$dev" NAME="wpa2-$dev" TESTS='probe up scan wpa2' \
        MACHINE=pc SMP=1 ICOUNT=off TIMEOUT=180 ENV_SPEC= MODEL_ARGS= bash "$R/$harness"
}
oracle iwl models/wifi/harness/run_iwl.sh & iwl_oracle=$!
oracle mt7922 models/wifi/Mt7922/harness/run_mt7922.sh & mt_oracle=$!
rc=0
wait "$iwl_oracle" || rc=1
wait "$mt_oracle" || rc=1
(( rc == 0 )) || exit "$rc"

native() {
    local dev=$1 folder="$W/os-$1" connect=connect:fsc-wpa2:fsc-passphrase
    # Cross the AX211 data descriptor ring before reconnecting across its command ring.
    local first=3
    if [[ $dev = iwl ]]; then first=260; fi
    local steps="scan $connect dhcp ping:$first status disconnect $connect dhcp ping:3 status"
    env WORKDIR="$folder" OS_EFI="$B_PIN_EFI" EXTRA_QEMU_ARGS= WIFI_SECURITY=wpa2 WIFI_STEPS="$steps" \
        bash "$R/harness/multi/multi.sh" --mode os --require-all "$dev" || return 1
    local serial="$folder/os/serial.log" peer="$folder/os/$dev/model.log"
    if [[ $(grep -acE 'ap\[fsc-wpa2\]: .*: 4-way handshake complete \(AKM 2, PMF False\)' "$peer") != 2 ]] ||
       ! grep -aqF "[WIFITEST] ping $first/$first" "$serial" ||
       ! grep -aqF '[WIFITEST] done ok=10 fail=0' "$serial"; then
        echo "$dev: expected two WPA2-PSK handshakes and two complete ping exchanges" >&2
        return 1
    fi
    echo "$dev: WPA2-PSK/CCMP reconnect and data exchange PASS"
}
native iwl & iwl_native=$!
native mt7922 & mt_native=$!
wait "$iwl_native" || rc=1
wait "$mt_native" || rc=1
exit "$rc"
