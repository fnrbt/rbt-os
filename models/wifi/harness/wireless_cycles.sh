#!/usr/bin/env bash
# 5x AP-toggle + 5x radio-toggle reconnect scenario mirroring
# scripts/t460_acceptance.py 'wireless' for remote vst execution.
#
# Usage:
#   wireless_cycles.sh [oracle|native|all] [EFI_PATH]
#
# Environment:
#   WIFI_CHIP=iwl|mt7922   (default: iwl)
#   IWL_PLATFORM=8260|...  (default: 8260; matches t460_acceptance.py 'wireless')
#   WIFI_CYCLES=5          (default: 5 AP toggles + 5 radio toggles)
#   WIFI_BULK_KB=0         (optional: checksummed TCP bulk download KiB per band, e.g. 1024 or 102400)
#   WIFI_UP_KB=0           (optional: checksummed TCP bulk upload KiB per band, e.g. 1024 or 102400)
set -euo pipefail
H=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$H/../../.." && pwd)
source "$ROOT/scripts/hostfiles.sh"

case "${1:-native}" in oracle|native|all) phase=${1:-native} ;; *) exit 2 ;; esac
export IWL_PLATFORM=${IWL_PLATFORM:-8260}
chip=${WIFI_CHIP:-iwl}
cycles=${WIFI_CYCLES:-5}
bulk_kb=${WIFI_BULK_KB:-0}
up_kb=${WIFI_UP_KB:-0}
case "$chip" in
    iwl) export IWL_MODEL_ARGS="--verbose ${IWL_MODEL_ARGS:-}" ;;
    mt7922) export MT7922_MODEL_ARGS="--verbose ${MT7922_MODEL_ARGS:-}" ;;
    *) echo "unknown WIFI_CHIP: $chip" >&2; exit 2 ;;
esac
if [[ ! $cycles =~ ^[1-9][0-9]*$ ]]; then
    echo "invalid WIFI_CYCLES: $cycles" >&2
    exit 2
fi
if [[ ! $bulk_kb =~ ^(0|[1-9][0-9]*)$ ]] || (( bulk_kb > 102400 )); then
    echo "invalid WIFI_BULK_KB: $bulk_kb (expected 0..102400)" >&2
    exit 2
fi
if [[ ! $up_kb =~ ^(0|[1-9][0-9]*)$ ]] || (( up_kb > 102400 )); then
    echo "invalid WIFI_UP_KB: $up_kb (expected 0..102400)" >&2
    exit 2
fi

mkdir -p "$ROOT/.cache"
W=$(mktemp -d "$ROOT/.cache/wireless-cycles.XXXXXXXX")
echo "Wi-Fi cycles results: $W (chip=$chip platform=$IWL_PLATFORM cycles=$cycles)"

if [[ $phase != native ]]; then
    if [[ $chip == mt7922 ]]; then
        WORKDIR="$W/linux" ICOUNT=off SMP=1 TESTS='probe up ps rfkill roam' \
            bash "$H/../Mt7922/harness/run_mt7922.sh"
    else
        WORKDIR="$W/linux" ICOUNT=off SMP=1 TESTS='probe up scan power reconnect roam' \
            bash "$H/run_iwl.sh"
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
peer=
port=
ctl=
cleanup() {
    if [[ -n $ctl ]]; then kill "$ctl" 2>/dev/null || :; wait "$ctl" 2>/dev/null || :; fi
    if [[ -n $peer ]]; then kill "$peer" 2>/dev/null || :; wait "$peer" 2>/dev/null || :; fi
    rm -f "$mon" "$W/os/$chip/fw.img" "$W/os/$chip/model.so" "$W/os/$chip/"*.ucode
    rm -rf "$W/os/$chip/fwdisk" "$W/os/esp"
}
trap cleanup EXIT

if (( bulk_kb > 0 || up_kb > 0 )); then
    coproc PEER { exec python3 -I "$H/wifi_peer.py" 0 "$W/peer.log"; }
    peer=$PEER_PID
    read -r port <&"${PEER[0]}"
fi

WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/models/wifi/Mt7922/harness/mt7922_ctl.py" \
    "$W/os/serial.raw" "$mon" "wifi_$chip" "$W/ctl.log" & ctl=$!

ap5="02:f5:c0:00:00:02"
ap2="02:f5:c0:00:01:02"
export WIFI_ENV_SPEC="ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=$ap5;ssid=fsc-wpa2,ch=1,sec=wpa2:fsc-passphrase,bssid=$ap2"

# Initial association on 5 GHz WPA2 with PM policy enabled.
steps="ctl:ap_${ap2}_off sleep:500 scan connect:fsc-wpa2:fsc-passphrase dhcp ps:1 ping:1"
if (( bulk_kb > 0 )); then
    steps+=" tcp-bulk:$port:$bulk_kb"
fi
if (( up_kb > 0 )); then
    steps+=" tcp-up:$port:$up_kb"
fi

# 5x AP-toggle reconnect cycles (alternate 5 GHz <-> 2.4 GHz).
cur="$ap5"
alt="$ap2"
for ((i = 1; i <= cycles; i++)); do
    steps+=" ctl:ap_${alt}_on sleep:500 ctl:ap_${cur}_off wait:roaming wait:connected ping:1"
    if (( bulk_kb > 0 && i == 1 )); then
        steps+=" tcp-bulk:$port:$bulk_kb"
    fi
    if (( up_kb > 0 && i == 1 )); then
        steps+=" tcp-up:$port:$up_kb"
    fi
    tmp="$cur"; cur="$alt"; alt="$tmp"
done

# 5x radio-toggle reconnect cycles (Intel models asserted kill line; MT7922 models RF switch power).
block=on; release=off
if [[ $chip == mt7922 ]]; then block=off; release=on; fi
for ((i = 1; i <= cycles; i++)); do
    steps+=" ctl:rfkill_${block} wait:rfkill ctl:rfkill_${release} wait:rfkill-off wait:connected dhcp ping:1"
done

steps+=" ps:0 ping:3 status"

# harness/probes/wifitest.fs reads at most 2000 bytes from opt/fsc/wifitest/<chip>.
if (( ${#steps} >= 2000 )); then
    echo "WIFI_STEPS exceeds wifitest 2000-byte limit (${#steps} bytes)" >&2
    exit 2
fi

WORKDIR="$W" OS_EFI="$(realpath "$efi")" WIFI_SECURITY=wpa2 WIFI_STEPS="$steps" \
    EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
    bash "$ROOT/harness/multi/multi.sh" --mode os --require-all "$chip"

python3 -I - "$W/os/serial.log" "$cycles" "$bulk_kb" "$up_kb" <<'PY'
import re, sys
path, cycles, bulk_kb, up_kb = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4])
serial = open(path, "r", encoding="utf-8", errors="replace").read()
errors = []
if "[WIFITEST] FAIL" in serial:
    errors.append("found [WIFITEST] FAIL in serial log")
m = re.search(r"\[WIFITEST\] done ok=(\d+) fail=(\d+)", serial)
if not m:
    errors.append("missing [WIFITEST] done summary")
elif int(m.group(2)) != 0:
    errors.append(f"wifitest reported fail={m.group(2)}")
leases = serial.count("[WIFITEST] dhcp ip ")
expected_leases = 1 + cycles
if leases != expected_leases:
    errors.append(f"expected {expected_leases} DHCP leases, got {leases}")
wait_ok = serial.count("[WIFITEST] wait ok")
expected_waits = cycles * 2 + cycles * 3
if wait_ok != expected_waits:
    errors.append(f"expected {expected_waits} wait ok events, got {wait_ok}")
if bulk_kb > 0:
    tag = f"[WIFITEST] tcp bulk ok bytes={bulk_kb * 1024}"
    bulk_ok = serial.count(tag)
    if bulk_ok != 2:
        errors.append(f"expected 2 checksummed bulk transfers ({tag}), got {bulk_ok}")
if up_kb > 0:
    tag = f"[WIFITEST] tcp up ok bytes={up_kb * 1024}"
    up_ok = serial.count(tag)
    if up_ok != 2:
        errors.append(f"expected 2 checksummed bulk uploads ({tag}), got {up_ok}")
if errors:
    for e in errors:
        print(f"FAIL wireless_cycles: {e}", file=sys.stderr)
    sys.exit(1)
extras = []
if bulk_kb > 0:
    extras.append(f"2x {bulk_kb} KiB tcp-bulk")
if up_kb > 0:
    extras.append(f"2x {up_kb} KiB tcp-up")
extra = (", " + ", ".join(extras)) if extras else ""
print(f"PASS wireless_cycles: {cycles}x AP-toggle + {cycles}x radio-toggle ({leases} leases, {wait_ok} waits{extra})")
PY
