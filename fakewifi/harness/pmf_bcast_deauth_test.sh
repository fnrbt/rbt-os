#!/usr/bin/env bash
# Focused PMF broadcast deauthentication rejection test for remote vst KVM runs.
#
# Exercises Wave 19's `ctl:deauth-bcast-bad-mmie` and `ctl:deauth-bcast-stale-ipn`
# fault controls across Intel (8260, ax200, ax210) and MediaTek MT7922 on
# PMF-enabled links (default: WPA3-SAE, or SECURITY=wpa2-pmf2 with pmf=2 /
# AKM_PSK256, keyVer=3, or SECURITY=wpa2 with pmf=1 / AKM 2, keyVer=2).
#
# Sequence:
#   1. Connect to a PMF-enabled AP (`ap5`, initial IGTK id 4, IPN 0) with `ap2` off.
#   2. Fire `ctl:deauth-bcast-bad-mmie` (fresh IPN 1, corrupted BIP-CMAC-128 MMIE MIC).
#   3. Fire `ctl:deauth-bcast-stale-ipn` (valid MIC, replayed IPN 0 <= stored 0).
#   4. Assert guest logs `[WLAN] unauthenticated deauth ignored (PMF)` for both
#      frames, stays connected (no `link lost (`), passes `ping 3/3` with `fail=0`,
#      and produces 0 model errors (and 0 mt7922 lint warnings).
#
# Usage:
#   pmf_bcast_deauth_test.sh [EFI_PATH]
#
# Environment:
#   DRIVERS="iwl mt7922"                (space-separated drivers to test)
#   IWL_PLATFORMS="8260 ax200 ax210"    (space-separated iwl platforms)
#   SECURITY=wpa3                       (wpa3 | wpa2-pmf2 | wpa2)
#                                        wpa2-pmf2 enables pmf=2 (AKM 6, keyVer=3);
#                                        wpa2 enables pmf=1 (AKM 2, keyVer=2)
set -euo pipefail
H=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$H/../.." && pwd)
source "$ROOT/scripts/hostfiles.sh"

efi=${1:-${B_PIN_EFI:-}}
if [[ ! -s $efi || ( -z ${1:-} && ${B_PIN_EFI_COMPILER:-} != rbt ) ]]; then
    echo 'EFI BUILD FAILED: supply a pinned or explicit RBT EFI' >&2
    exit 2
fi
efi_abs=$(realpath "$efi")

drivers=${DRIVERS:-"iwl mt7922"}
iwl_platforms=${IWL_PLATFORMS:-"8260 ax200 ax210"}
security=${SECURITY:-wpa3}

if [[ $security != wpa2 && $security != wpa2-pmf2 && $security != wpa3 ]]; then
    echo "INVALID SECURITY='$security': expected wpa2, wpa2-pmf2, or wpa3" >&2
    exit 2
fi

ap5="02:f5:c0:00:00:02"
ap2="02:f5:c0:00:01:02"
if [[ $security == wpa3 ]]; then
    ssid="fsc-wpa3"
    pw="fsc-sae-password"
    sec_spec="wpa3:${pw}"
    pmf_opt=""
    host_security="wpa3"
elif [[ $security == wpa2-pmf2 ]]; then
    # pmf=2 (MFPR=1) makes FakeWifi AP advertise AKM 6 (PSK-SHA256, keyVer=3, AES-128-CMAC).
    ssid="fsc-wpa2"
    pw="fsc-passphrase"
    sec_spec="wpa2:${pw}"
    pmf_opt=",pmf=2"
    host_security="wpa2"
else
    # os/wpa.fs supports AKM 2 (PSK), AKM 6 (PSK256), and AKM 8 (SAE); pmf=1 negotiates PMF with AKM 2.
    ssid="fsc-wpa2"
    pw="fsc-passphrase"
    sec_spec="wpa2:${pw}"
    pmf_opt=",pmf=1"
    host_security="wpa2"
fi
env_spec="ssid=${ssid},ch=36,sec=${sec_spec}${pmf_opt},bssid=${ap5};ssid=${ssid},ch=1,sec=${sec_spec}${pmf_opt},bssid=${ap2}"

steps="ctl:ap_${ap2}_off sleep:500 scan connect:${ssid}:${pw} dhcp ping:1 sleep:500 ctl:deauth-bcast-bad-mmie sleep:1000 ctl:deauth-bcast-stale-ipn sleep:1000 ping:3 status"

# os/wifitest.fs reads at most 2000 bytes from opt/fsc/wifitest/<drv>.
if (( ${#steps} >= 2000 )); then
    echo "WIFI_STEPS exceeds wifitest 2000-byte limit (${#steps} bytes)" >&2
    exit 2
fi

mkdir -p "$ROOT/.cache"
overall=0

run_one() {
    local drv=$1
    local plat=${2:-}
    local label=$drv
    local devid="wifi_${drv}"
    if [[ -n $plat ]]; then
        label="${drv}-${plat}"
    fi
    local W mon ctl=
    W=$(mktemp -d "$ROOT/.cache/pmf-bcast-deauth-${label}.XXXXXXXX")
    echo "=== pmf_bcast_deauth_test: target=$label security=$security workdir=$W ==="
    mkdir -p "$W/os"
    mon="$(sock_dir "$W")/${drv}.sock"
    cleanup_one() {
        trap - RETURN
        if [[ -n $ctl ]]; then kill "$ctl" 2>/dev/null || :; wait "$ctl" 2>/dev/null || :; fi
        rm -f "$mon" "$W/os/$drv/fw.img" "$W/os/$drv/model.so" "$W/os/$drv/"*.ucode
        rm -rf "$W/os/$drv/fwdisk" "$W/os/esp"
    }
    trap cleanup_one RETURN

    # mt7922_ctl.py watches serial.raw live while QEMU runs; multi.sh moves it to serial.log on exit.
    WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/fakewifi/Mt7922/harness/mt7922_ctl.py" \
        "$W/os/serial.raw" "$mon" "$devid" "$W/ctl.log" & ctl=$!

    if [[ $drv == iwl ]]; then
        IWL_PLATFORM="$plat" \
        IWL_ALLOW_ERRORS=0 \
        IWL_MODEL_ARGS="--verbose ${IWL_MODEL_ARGS:-}" \
        WIFI_ENV_SPEC="$env_spec" \
        WIFI_SECURITY="$host_security" \
        WIFI_STEPS="$steps" \
        WORKDIR="$W" \
        OS_EFI="$efi_abs" \
        EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
            bash "$ROOT/harness/multi/multi.sh" --mode os --require-all iwl
    else
        MT7922_ALLOW_ERRORS=0 \
        MT7922_MODEL_ARGS="--verbose ${MT7922_MODEL_ARGS:-}" \
        WIFI_ENV_SPEC="$env_spec" \
        WIFI_SECURITY="$host_security" \
        WIFI_STEPS="$steps" \
        WORKDIR="$W" \
        OS_EFI="$efi_abs" \
        EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
            bash "$ROOT/harness/multi/multi.sh" --mode os --require-all mt7922
    fi

    python3 -I - "$W/os/serial.log" "$W/os/${drv}/model.log" "$label" "$drv" "$security" <<'PY'
import re, sys
serial_path, model_path, label, drv, security = sys.argv[1:6]

serial = open(serial_path, "r", encoding="utf-8", errors="replace").read()
model = open(model_path, "r", encoding="utf-8", errors="replace").read()
errors = []

if security == "wpa2-pmf2":
    if "[WPA] start PSK256" not in serial:
        errors.append("serial.log missing '[WPA] start PSK256' for wpa2-pmf2 (AKM_PSK256)")
    if "4-way handshake complete (AKM 6, PMF True)" not in model:
        errors.append("model.log missing '4-way handshake complete (AKM 6, PMF True)'")
elif security == "wpa3":
    if "4-way handshake complete (AKM 8, PMF True)" not in model:
        errors.append("model.log missing '4-way handshake complete (AKM 8, PMF True)'")

if "fault-inject: broadcast deauth reason=7 with corrupted MMIE MIC (key id 4, ipn 1)" not in model:
    errors.append("model.log missing bad-MMIE broadcast deauth fault-inject marker")
if "fault-inject: broadcast deauth reason=7 with stale IPN (key id 4, ipn 0)" not in model:
    errors.append("model.log missing stale-IPN broadcast deauth fault-inject marker")

ignored_msg = "[WLAN] unauthenticated deauth ignored (PMF)"
ignored_count = serial.count(ignored_msg)
if ignored_count < 2:
    errors.append(f"expected >=2 '{ignored_msg}' lines in serial.log (bad-mmie + stale-ipn), got {ignored_count}")

if "link lost (" in serial:
    errors.append("unexpected 'link lost (' in serial.log; STA must stay connected after forged/replayed broadcast deauth")

if "[WIFITEST] FAIL" in serial:
    errors.append("found [WIFITEST] FAIL in serial.log")
m_done = re.search(r"\[WIFITEST\] done ok=(\d+) fail=(\d+)", serial)
if not m_done:
    errors.append("missing [WIFITEST] done summary")
elif int(m_done.group(2)) != 0:
    errors.append(f"wifitest reported fail={m_done.group(2)}")
if "[WIFITEST] ping 3/3" not in serial:
    errors.append("missing '[WIFITEST] ping 3/3' after broadcast deauth injections")

if re.search(r"(^|\] )error:", model, re.I | re.M):
    errors.append("model.log contains protocol error(s)")
if drv == "mt7922" and re.search(r"(^|\] )lint:", model, re.I | re.M):
    errors.append("model.log contains mt7922 lint warning(s)")

if errors:
    for e in errors:
        print(f"FAIL pmf_bcast_deauth_test [{label}]: {e}", file=sys.stderr)
    sys.exit(1)

print(f"PASS pmf_bcast_deauth_test [{label} security={security}]: bad-mmie + stale-ipn ignored ({ignored_count}x), stayed connected, ping 3/3 ok")
PY
}

for drv in $drivers; do
    if [[ $drv == iwl ]]; then
        for plat in $iwl_platforms; do
            if ! run_one iwl "$plat"; then
                overall=1
            fi
        done
    elif [[ $drv == mt7922 ]]; then
        if ! run_one mt7922; then
            overall=1
        fi
    else
        echo "INVALID DRIVERS entry '$drv': expected iwl or mt7922" >&2
        exit 2
    fi
done
exit "$overall"
