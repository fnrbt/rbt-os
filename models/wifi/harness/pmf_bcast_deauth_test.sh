#!/usr/bin/env bash
# Focused PMF broadcast deauthentication / disassociation test for remote vst KVM runs.
#
# Exercises Wave 19/20/22/23's `ctl:deauth-bcast*` (`0xC0`, default reason 7) and
# `ctl:disassoc-bcast*` (`0xA0`, default reason 8) controls across Intel
# (8260, ax200, ax210) and MediaTek MT7922 on PMF-enabled links (default:
# WPA3-SAE, or SECURITY=wpa2-pmf2 with pmf=2 / AKM_PSK256, keyVer=3, or
# SECURITY=wpa2 with pmf=1 / AKM 2, keyVer=2).
#
# Modes:
#   Default (FRAME=deauth, POSITIVE_DEAUTH=0, SLOT5_ROTATE=0):
#     1. Connect to a PMF-enabled AP (`ap5`, initial IGTK id 4, IPN 0) with `ap2` off.
#     2. Fire `ctl:deauth-bcast-bad-mmie` (fresh IPN 1, corrupted BIP-CMAC-128 MMIE MIC).
#     3. Fire `ctl:deauth-bcast-stale-ipn` (valid MIC, replayed IPN 0 <= stored 0).
#     4. Assert guest logs `[WLAN] unauthenticated deauth ignored (PMF)` for both
#        frames, stays connected (no `link lost (`), passes `ping 3/3` with `fail=0`,
#        and produces 0 model errors (and 0 mt7922 lint warnings).
#
#   FRAME=disassoc (combinable with POSITIVE_DEAUTH=0/1 and SLOT5_ROTATE=0/1):
#     Substitutes `ctl:disassoc-bcast*` (`0xA0`, default reason 8). Per `services/network/wlan.fs`,
#     forged/replayed broadcast disassoc still logs
#     `[WLAN] unauthenticated deauth ignored (PMF)`, and a valid broadcast disassoc
#     logs `[WLAN] link lost (8) from <ap5>`.
#
#   SLOT5_ROTATE=1 (combinable with POSITIVE_DEAUTH=0 or POSITIVE_DEAUTH=1):
#     Inserts `ctl:igtk-rekey` after connecting so the active IGTK rotates 4 -> 5
#     (IPN reset to 0) before firing the broadcast mgmt control(s) on slot 5.
#
#   POSITIVE_DEAUTH=1:
#     After optional slot-5 fault-injection checks, turns `ap2` on, fires
#     `ctl:deauth-bcast_7` (or `ctl:disassoc-bcast_8` when FRAME=disassoc),
#     asserts clean `[WLAN] link lost (7|8)` from `ap5`, roam to `ap2`, DHCP,
#     `ping 3/3` with `fail=0`, 0 model errors, and 0 mt7922 lint warnings.
#     Note: non-zero IPN replay on slot 5 (after a valid broadcast frame) cannot
#     follow on a live guest because `wlLost` tears down the `ap5` association;
#     that path is covered in `FakeWifi.Tests` (`ap-bcast-deauth-fault-controls`,
#     `ap-bcast-disassoc-fault-controls`, `ap-bcast-cross-subtype-ipn-sharing`).
#
#   UNPROT_UNICAST=1:
#     Fires `ctl:deauth-unprot` (reason 7) and `ctl:disassoc-unprot` (reason 8)
#     against the PMF-protected STA (`wpa3` / `wpa2-pmf2` / `wpa2`), asserts the
#     model logs both unprotected fault-inject transmissions with `pmf=True`, the
#     guest logs `[WLAN] unauthenticated deauth ignored (PMF)` for both frames,
#     stays connected (no `link lost (`), and passes `ping 3/3` with `fail=0`,
#     0 model errors, and 0 `(hw-)?lint:` warnings.
#     Cannot be combined with POSITIVE_DEAUTH=1 or SLOT5_ROTATE=1.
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
#   FRAME=deauth                        (deauth | disassoc; disassoc uses 0xA0 / reason 8)
#   POSITIVE_DEAUTH=0                   (0 | 1; 1 tests valid broadcast frame + roam)
#   SLOT5_ROTATE=0                      (0 | 1; 1 rotates IGTK 4 -> 5 before frames)
#   UNPROT_UNICAST=0                    (0 | 1; 1 tests unprotected unicast deauth+disassoc)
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
frame=${FRAME:-deauth}
positive_deauth=${POSITIVE_DEAUTH:-0}
slot5_rotate=${SLOT5_ROTATE:-0}
unprot_unicast=${UNPROT_UNICAST:-0}

if [[ $security != wpa2 && $security != wpa2-pmf2 && $security != wpa3 ]]; then
    echo "INVALID SECURITY='$security': expected wpa2, wpa2-pmf2, or wpa3" >&2
    exit 2
fi
if [[ $frame != deauth && $frame != disassoc ]]; then
    echo "INVALID FRAME='$frame': expected deauth or disassoc" >&2
    exit 2
fi
if [[ $positive_deauth != 0 && $positive_deauth != 1 ]]; then
    echo "INVALID POSITIVE_DEAUTH='$positive_deauth': expected 0 or 1" >&2
    exit 2
fi
if [[ $slot5_rotate != 0 && $slot5_rotate != 1 ]]; then
    echo "INVALID SLOT5_ROTATE='$slot5_rotate': expected 0 or 1" >&2
    exit 2
fi
if [[ $unprot_unicast != 0 && $unprot_unicast != 1 ]]; then
    echo "INVALID UNPROT_UNICAST='$unprot_unicast': expected 0 or 1" >&2
    exit 2
fi
if [[ $unprot_unicast == 1 && $positive_deauth == 1 ]]; then
    echo "INVALID COMBINATION: UNPROT_UNICAST=1 cannot be combined with POSITIVE_DEAUTH=1" >&2
    exit 2
fi
if [[ $unprot_unicast == 1 && $slot5_rotate == 1 ]]; then
    echo "INVALID COMBINATION: UNPROT_UNICAST=1 cannot be combined with SLOT5_ROTATE=1" >&2
    exit 2
fi

if [[ $frame == deauth ]]; then
    ctl_prefix="deauth-bcast"
    default_reason=7
else
    ctl_prefix="disassoc-bcast"
    default_reason=8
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

if (( unprot_unicast == 1 )); then
    steps="ctl:ap_${ap2}_off sleep:500 scan connect:${ssid}:${pw} dhcp ping:1 sleep:500 ctl:deauth-unprot sleep:1000 ctl:disassoc-unprot sleep:1000 ping:3 status"
    expected_waits=0
elif (( positive_deauth == 0 && slot5_rotate == 0 )); then
    steps="ctl:ap_${ap2}_off sleep:500 scan connect:${ssid}:${pw} dhcp ping:1 sleep:500 ctl:${ctl_prefix}-bad-mmie sleep:1000 ctl:${ctl_prefix}-stale-ipn sleep:1000 ping:3 status"
    expected_waits=0
elif (( positive_deauth == 0 && slot5_rotate == 1 )); then
    steps="ctl:ap_${ap2}_off sleep:500 scan connect:${ssid}:${pw} dhcp ping:1 sleep:500 ctl:igtk-rekey sleep:1500 ctl:${ctl_prefix}-bad-mmie sleep:1000 ctl:${ctl_prefix}-stale-ipn sleep:1000 ping:3 status"
    expected_waits=0
elif (( positive_deauth == 1 && slot5_rotate == 0 )); then
    steps="ctl:ap_${ap2}_off sleep:500 scan connect:${ssid}:${pw} dhcp ping:1 ctl:ap_${ap2}_on sleep:500 ctl:${ctl_prefix}_${default_reason} wait:roaming wait:connected dhcp ping:3 status"
    expected_waits=2
else
    steps="ctl:ap_${ap2}_off sleep:500 scan connect:${ssid}:${pw} dhcp ping:1 sleep:500 ctl:igtk-rekey sleep:1500 ctl:${ctl_prefix}-bad-mmie sleep:1000 ctl:${ctl_prefix}-stale-ipn sleep:1000 ctl:ap_${ap2}_on sleep:500 ctl:${ctl_prefix}_${default_reason} wait:roaming wait:connected dhcp ping:3 status"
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
    if (( unprot_unicast == 1 )); then
        W=$(mktemp -d "$ROOT/.cache/pmf-unprot-unicast-${label}.XXXXXXXX")
        echo "=== pmf_bcast_deauth_test: target=$label security=$security unprot_unicast=1 workdir=$W ==="
    else
        W=$(mktemp -d "$ROOT/.cache/pmf-bcast-${frame}-${label}.XXXXXXXX")
        if [[ $frame == deauth ]]; then
            echo "=== pmf_bcast_deauth_test: target=$label security=$security positive_deauth=$positive_deauth slot5_rotate=$slot5_rotate workdir=$W ==="
        else
            echo "=== pmf_bcast_deauth_test: target=$label frame=$frame security=$security positive_deauth=$positive_deauth slot5_rotate=$slot5_rotate workdir=$W ==="
        fi
    fi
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

    python3 -I - "$W/os/serial.log" "$W/os/${drv}/model.log" "$label" "$drv" "$security" "$frame" "$default_reason" "$positive_deauth" "$slot5_rotate" "$unprot_unicast" "$expected_waits" "$ap5" "$ap2" <<'PY'
import re, sys
serial_path, model_path, label, drv, security, frame = sys.argv[1:7]
default_reason = int(sys.argv[7])
positive_deauth = int(sys.argv[8])
slot5_rotate = int(sys.argv[9])
unprot_unicast = int(sys.argv[10])
expected_waits = int(sys.argv[11])
ap5, ap2 = sys.argv[12], sys.argv[13]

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

active_kid = 5 if slot5_rotate == 1 else 4
if slot5_rotate == 1:
    if "IGTK rekey initiated" not in model:
        errors.append("model.log missing 'IGTK rekey initiated'")
    if "IGTK rekey complete (key id 5)" not in model:
        errors.append("model.log missing 'IGTK rekey complete (key id 5)'")
    if "[WPA] IGTK id 5" not in serial:
        errors.append("serial.log missing '[WPA] IGTK id 5'")

ignored_msg = "[WLAN] unauthenticated deauth ignored (PMF)"
ignored_count = serial.count(ignored_msg)
if unprot_unicast == 1:
    if "env: deauth-unprot -> ok" not in model:
        errors.append("model.log missing 'env: deauth-unprot -> ok'")
    if "env: disassoc-unprot -> ok" not in model:
        errors.append("model.log missing 'env: disassoc-unprot -> ok'")
    if not re.search(r"fault-inject: unprotected deauth reason=7 to [0-9a-f:]+ \(pmf=True\)", model):
        errors.append("model.log missing unprotected deauth fault-inject marker (reason=7, pmf=True)")
    if not re.search(r"fault-inject: unprotected disassoc reason=8 to [0-9a-f:]+ \(pmf=True\)", model):
        errors.append("model.log missing unprotected disassoc fault-inject marker (reason=8, pmf=True)")
    if ignored_count < 2:
        errors.append(f"expected >=2 '{ignored_msg}' lines in serial.log (deauth-unprot + disassoc-unprot), got {ignored_count}")
    if "link lost (" in serial:
        errors.append("unexpected 'link lost (' in serial.log; STA must stay connected after unprotected unicast deauth/disassoc")
else:
    if positive_deauth == 0 or slot5_rotate == 1:
        bad_mmie_marker = f"fault-inject: broadcast {frame} reason={default_reason} with corrupted MMIE MIC (key id {active_kid}, ipn 1)"
        stale_ipn_marker = f"fault-inject: broadcast {frame} reason={default_reason} with stale IPN (key id {active_kid}, ipn 0)"
        if bad_mmie_marker not in model:
            errors.append(f"model.log missing bad-MMIE broadcast {frame} fault-inject marker (key id {active_kid}, ipn 1)")
        if stale_ipn_marker not in model:
            errors.append(f"model.log missing stale-IPN broadcast {frame} fault-inject marker (key id {active_kid}, ipn 0)")
        if ignored_count < 2:
            errors.append(f"expected >=2 '{ignored_msg}' lines in serial.log (bad-mmie + stale-ipn on slot {active_kid}), got {ignored_count}")

    if positive_deauth == 0:
        if "link lost (" in serial:
            errors.append(f"unexpected 'link lost (' in serial.log; STA must stay connected after forged/replayed broadcast {frame}")
    else:
        if not re.search(rf"(^|\] )ap\[[^\]]+\]: broadcast {frame} reason={default_reason} \(key id {active_kid}, ipn 1\)", model, re.M):
            errors.append(f"model.log missing valid broadcast {frame} marker (key id {active_kid}, ipn 1)")
        if slot5_rotate == 0 and ignored_count != 0:
            errors.append(f"unexpected '{ignored_msg}' ({ignored_count}x) on valid broadcast {frame}")
        lost_marker = f"[WLAN] link lost ({default_reason}) from {ap5}"
        roam_marker = f"[WLAN] connected to {ap2}"
        lost_pos = serial.find(lost_marker)
        roam_pos = serial.find(roam_marker, lost_pos if lost_pos >= 0 else 0)
        if lost_pos < 0:
            errors.append(f"serial.log missing '{lost_marker}' after valid broadcast {frame}")
        if roam_pos < 0:
            errors.append(f"serial.log missing '{roam_marker}' after '{lost_marker}'")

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
    ctx = "unprotected unicast deauth/disassoc" if unprot_unicast == 1 else f"broadcast {frame}"
    errors.append(f"missing '[WIFITEST] ping 3/3' after {ctx} sequence")

if re.search(r"(^|\] )error:", model, re.I | re.M):
    errors.append("model.log contains protocol error(s)")
if drv == "mt7922" and re.search(r"(^|\] )(hw-)?lint:", model, re.I | re.M):
    errors.append("model.log contains mt7922 lint warning(s)")

if errors:
    for e in errors:
        print(f"FAIL pmf_bcast_deauth_test [{label}]: {e}", file=sys.stderr)
    sys.exit(1)

frame_tag = "" if frame == "deauth" else f"frame={frame} "
if unprot_unicast == 1:
    print(f"PASS pmf_bcast_deauth_test [{label} security={security} unprot_unicast=1]: unprotected deauth(7)+disassoc(8) ignored ({ignored_count}x), stayed connected, ping 3/3 ok")
elif positive_deauth == 1:
    extra = f"slot {active_kid} bad-mmie+stale-ipn ignored ({ignored_count}x) then " if slot5_rotate == 1 else f"slot {active_kid} "
    print(f"PASS pmf_bcast_deauth_test [{label} {frame_tag}security={security} positive_deauth=1 slot5_rotate={slot5_rotate}]: {extra}valid {frame}({default_reason}) -> link lost ({default_reason}) -> roam to {ap2} + DHCP + ping 3/3 ok")
else:
    print(f"PASS pmf_bcast_deauth_test [{label} {frame_tag}security={security} slot5_rotate={slot5_rotate}]: slot {active_kid} bad-mmie + stale-ipn ignored ({ignored_count}x), stayed connected, ping 3/3 ok")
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
