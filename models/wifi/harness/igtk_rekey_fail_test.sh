#!/usr/bin/env bash
# Focused AP-initiated IGTK rekey test for remote vst KVM runs.
#
# Exercises Wave 15's `ctl:igtk-rekey` control path across Intel (8260, ax200,
# ax210) and MediaTek MT7922 on PMF-enabled links (default: WPA3-SAE, or
# SECURITY=wpa2 with pmf=1, or SECURITY=wpa2-pmf2 with pmf=2 / AKM_PSK256).
#
# Architectural note (services/network/wlan.fs:970-977, services/network/wpa.fs:381-400, drivers/network/mt7922.fs:1233):
#   - `Ap.RekeyIgtk()` rotates IGTK (key id 4 <-> 5), resets IPN = 0, and sends
#     Group Key M1 with the current GTK KDE unchanged + the rotated IGTK KDE.
#   - `services/network/wpa.fs` deduplicates the unchanged GTK KDE (no `wskSetKey` for GTK)
#     and emits `wskSetKey` for `wfKeyIgtk` (`wfCipherBipCmac`) while logging
#     `[WPA] IGTK id <4|5>`.
#   - `services/network/wlan.fs` installs IGTK strictly in software (`state0.PmfBuf`) for
#     BIP-CMAC-128 verification; it never forwards `wfKeyIgtk` as `wfkSetKey` to
#     `drivers/network/iwl.fs` or `drivers/network/mt7922.fs` (and `mtSecKey` returns 95 / EOPNOTSUPP).
#
# Therefore, by default (`REKEY_ONLY=0`), this script:
#   1. Connects to a PMF-enabled AP (`ap5`, initial IGTK id 4).
#   2. Arms one-shot `ctl:fail-key-cmd`.
#   3. Sends `ctl:igtk-rekey` and verifies the rotated IGTK completes in-place
#      (`[WPA] IGTK id 5`, `IGTK rekey complete (key id 5)`, `ping:1` ok)
#      WITHOUT consuming the armed `fail-key-cmd`.
#   4. Sends `ctl:gtk-rekey` and verifies the still-armed `fail-key-cmd` fires
#      on the GTK `wfkSetKey` command, triggering `[WLAN] GTK rekey failed
#      status <N>`, `link lost (16)`, deauth(16), clean roam to `ap2`, DHCP,
#      and `ping 3/3` with `fail=0` and 0 model errors.
#
# Set REKEY_ONLY=1 to skip `ctl:fail-key-cmd` and the follow-up `ctl:gtk-rekey`,
# verifying only the successful in-place IGTK rotation.
#
# Usage:
#   igtk_rekey_fail_test.sh [EFI_PATH]
#
# Environment:
#   DRIVERS="iwl mt7922"                (space-separated drivers to test)
#   IWL_PLATFORMS="8260 ax200 ax210"    (space-separated iwl platforms)
#   SECURITY=wpa3                       (wpa3 | wpa2 | wpa2-pmf2)
#                                        wpa2 enables pmf=1 (AKM 2, keyVer=2);
#                                        wpa2-pmf2 enables pmf=2 (AKM 6, keyVer=3)
#   REKEY_ONLY=0                        (set 1 to skip fail-key-cmd / gtk-rekey)
set -euo pipefail
H=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$H/../../.." && pwd)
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
rekey_only=${REKEY_ONLY:-0}

if [[ $security != wpa2 && $security != wpa2-pmf2 && $security != wpa3 ]]; then
    echo "INVALID SECURITY='$security': expected wpa2, wpa2-pmf2, or wpa3" >&2
    exit 2
fi
if [[ $rekey_only != 0 && $rekey_only != 1 ]]; then
    echo "INVALID REKEY_ONLY='$rekey_only': expected 0 or 1" >&2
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
    # services/network/wpa.fs supports AKM 2 (PSK), AKM 6 (PSK256), and AKM 8 (SAE); pmf=1 negotiates PMF with AKM 2.
    ssid="fsc-wpa2"
    pw="fsc-passphrase"
    sec_spec="wpa2:${pw}"
    pmf_opt=",pmf=1"
    host_security="wpa2"
fi
env_spec="ssid=${ssid},ch=36,sec=${sec_spec}${pmf_opt},bssid=${ap5};ssid=${ssid},ch=1,sec=${sec_spec}${pmf_opt},bssid=${ap2}"

if (( rekey_only == 1 )); then
    steps="ctl:ap_${ap2}_off sleep:500 scan connect:${ssid}:${pw} dhcp ping:1 sleep:500 ctl:igtk-rekey sleep:1500 ping:3 status"
    expected_waits=0
else
    steps="ctl:ap_${ap2}_off sleep:500 scan connect:${ssid}:${pw} dhcp ping:1 ctl:ap_${ap2}_on sleep:500 ctl:fail-key-cmd sleep:500 ctl:igtk-rekey sleep:1500 ping:1 ctl:gtk-rekey wait:roaming wait:connected dhcp ping:3 status"
    expected_waits=2
fi

# harness/probes/wifitest.fs reads at most 2000 bytes from opt/fsc/wifitest/<drv>.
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
    W=$(mktemp -d "$ROOT/.cache/igtk-rekey-${label}.XXXXXXXX")
    echo "=== igtk_rekey_fail_test: target=$label security=$security rekey_only=$rekey_only workdir=$W ==="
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
    WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/models/wifi/Mt7922/harness/mt7922_ctl.py" \
        "$W/os/serial.raw" "$mon" "$devid" "$W/ctl.log" & ctl=$!

    local allow_errors=0
    if (( rekey_only == 0 )); then
        allow_errors=1
    fi

    if [[ $drv == iwl ]]; then
        IWL_PLATFORM="$plat" \
        IWL_ALLOW_ERRORS="$allow_errors" \
        IWL_MODEL_ARGS="--verbose ${IWL_MODEL_ARGS:-}" \
        WIFI_ENV_SPEC="$env_spec" \
        WIFI_SECURITY="$host_security" \
        WIFI_STEPS="$steps" \
        WORKDIR="$W" \
        OS_EFI="$efi_abs" \
        EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
            bash "$ROOT/harness/multi/multi.sh" --mode os --require-all iwl
    else
        MT7922_ALLOW_ERRORS="$allow_errors" \
        MT7922_MODEL_ARGS="--verbose ${MT7922_MODEL_ARGS:-}" \
        WIFI_ENV_SPEC="$env_spec" \
        WIFI_SECURITY="$host_security" \
        WIFI_STEPS="$steps" \
        WORKDIR="$W" \
        OS_EFI="$efi_abs" \
        EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
            bash "$ROOT/harness/multi/multi.sh" --mode os --require-all mt7922
    fi

    python3 -I - "$W/os/serial.log" "$W/os/${drv}/model.log" "$label" "$rekey_only" "$expected_waits" "$drv" "$security" <<'PY'
import re, sys
serial_path, model_path, label = sys.argv[1], sys.argv[2], sys.argv[3]
rekey_only = int(sys.argv[4])
expected_waits = int(sys.argv[5])
drv = sys.argv[6]
security = sys.argv[7]

serial = open(serial_path, "r", encoding="utf-8", errors="replace").read()
model = open(model_path, "r", encoding="utf-8", errors="replace").read()
errors = []

if security == "wpa2-pmf2":
    if "[WPA] start PSK256" not in serial:
        errors.append("serial.log missing '[WPA] start PSK256' for wpa2-pmf2 (AKM_PSK256)")
    if "4-way handshake complete (AKM 6, PMF True)" not in model:
        errors.append("model.log missing '4-way handshake complete (AKM 6, PMF True)'")

if "IGTK rekey initiated" not in model:
    errors.append("model.log missing 'IGTK rekey initiated'")
if "IGTK rekey complete (key id 5)" not in model:
    errors.append("model.log missing 'IGTK rekey complete (key id 5)'")
if "[WPA] IGTK id 5" not in serial:
    errors.append("serial.log missing '[WPA] IGTK id 5'")

if rekey_only == 1:
    if "GTK rekey failed status" in serial:
        errors.append("unexpected 'GTK rekey failed status' in rekey_only=1 mode")
    if "fault-inject: rejecting" in model:
        errors.append("unexpected 'fault-inject: rejecting' in rekey_only=1 mode")
else:
    if "fault-inject: armed one-shot KEY_CMD failure" not in model:
        errors.append("model.log missing 'fault-inject: armed one-shot KEY_CMD failure'")
    if "GTK rekey initiated" not in model:
        errors.append("model.log missing follow-up 'GTK rekey initiated'")
    m_rej = re.search(r"fault-inject: rejecting (ADD_STA_KEY|SEC_KEY_CMD|STA_REC_UPDATE KEY_V2)", model)
    if not m_rej:
        errors.append("model.log missing key-command rejection marker")
    else:
        igtk_done = model.find("IGTK rekey complete (key id 5)")
        gtk_init = model.find("GTK rekey initiated")
        if igtk_done < 0 or igtk_done > m_rej.start():
            errors.append("fail-key-cmd fired before IGTK rekey completed")
        if gtk_init < 0 or gtk_init > m_rej.start():
            errors.append("fail-key-cmd fired before follow-up GTK rekey initiated")
    m_rekey = re.search(r"\[WLAN\] GTK rekey failed status (\d+)", serial)
    if not m_rekey:
        errors.append("serial.log missing '[WLAN] GTK rekey failed status <N>'")
    elif int(m_rekey.group(1)) == 0:
        errors.append("GTK rekey failed logged zero status")
    if "link lost (16)" not in serial:
        errors.append("serial.log missing 'link lost (16)' after GTK rekey failure")

if "[WIFITEST] FAIL" in serial:
    errors.append("found [WIFITEST] FAIL in serial.log")
m_done = re.search(r"\[WIFITEST\] done ok=(\d+) fail=(\d+)", serial)
if not m_done:
    errors.append("missing [WIFITEST] done summary")
elif int(m_done.group(2)) != 0:
    errors.append(f"wifitest reported fail={m_done.group(2)}")
waits = serial.count("[WIFITEST] wait ok")
if waits != expected_waits:
    errors.append(f"expected {expected_waits} wait ok events, got {waits}")
if "[WIFITEST] ping 3/3" not in serial:
    errors.append("missing '[WIFITEST] ping 3/3' after rekey")

if re.search(r"(^|\] )error:", model, re.I | re.M):
    errors.append("model.log contains protocol error(s)")
if drv == "mt7922" and re.search(r"(^|\] )(hw-)?lint:", model, re.I | re.M):
    errors.append("model.log contains mt7922 lint warning(s)")

if errors:
    for e in errors:
        print(f"FAIL igtk_rekey_fail_test [{label}]: {e}", file=sys.stderr)
    sys.exit(1)

if rekey_only == 1:
    print(f"PASS igtk_rekey_fail_test [{label} security={security}]: in-place IGTK rekey (id 4->5) complete, ping 3/3 ok")
else:
    print(f"PASS igtk_rekey_fail_test [{label} security={security}]: IGTK rekey (id 4->5) kept fail-key-cmd armed -> follow-up GTK reject -> deauth(16) -> roam + ping 3/3 ok")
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
