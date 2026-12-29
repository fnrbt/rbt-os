#!/usr/bin/env bash
# Opt-in WPA3-SAE anti-clogging token challenge (status 76) live test.
#
# Exercises hunting-and-pecking (pwe=0,anticlog), hash-to-element
# (pwe=1,anticlog), and optional 6 GHz H2E (ch=6g:37,pwe=1,anticlog) end-to-end
# against models/wifi/Air/Sae.fs on remote vst KVM runs, verifying:
#   - AP sent SAE status 76 anti-clogging challenge
#   - guest retried commit with the matching token (HnP raw / H2E ext IE 255/93)
#   - AP accepted token and completed SAE + 4-way handshake
#   - guest obtained DHCP lease and passed ping 3/3 with fail=0
#   - 0 model error/lint lines
#
# Usage:
#   wpa3_anticlog_test.sh [EFI_PATH]
#
# Environment:
#   WIFI_CHIP=iwl|mt7922       (default: iwl)
#   IWL_PLATFORM=adl-p         (used when WIFI_CHIP=iwl; validated by iwl_platform.sh)
#   SAE_MODES="hnp h2e"        (space-separated subset of: hnp h2e h2e-6g)
#                              (h2e-6g requires 6 GHz-capable target: ax210, adl-p, adl-s, mt7922)
set -euo pipefail
H=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$H/../../.." && pwd)
source "$H/iwl_platform.sh"

efi=${1:-${B_PIN_EFI:-}}
if [[ ! -s $efi || ( -z ${1:-} && ${B_PIN_EFI_COMPILER:-} != rbt ) ]]; then
    echo 'EFI BUILD FAILED: supply a pinned or explicit RBT EFI' >&2
    exit 2
fi
efi_abs=$(realpath "$efi")

chip=${WIFI_CHIP:-iwl}
iwl_plat=${IWL_PLATFORM:-adl-p}
modes=${SAE_MODES:-"hnp h2e"}

case "$chip" in
    iwl)
        iwl_platform "$iwl_plat" || exit 2
        net="10.0.8"
        ;;
    mt7922)
        net="10.0.9"
        ;;
    *)
        echo "INVALID WIFI_CHIP='$chip': expected iwl or mt7922" >&2
        exit 2
        ;;
esac

for mode in $modes; do
    if [[ $mode != hnp && $mode != h2e && $mode != h2e-6g ]]; then
        echo "INVALID SAE mode '$mode': expected hnp, h2e, or h2e-6g" >&2
        exit 2
    fi
    if [[ $mode == h2e-6g && $chip == iwl && -z ${WF_PNVM:-} ]]; then
        echo "INVALID SAE mode '$mode' for non-6GHz platform '$iwl_plat': requires ax210, adl-p, adl-s, or WIFI_CHIP=mt7922" >&2
        exit 2
    fi
done

bssid="02:f5:c0:00:00:03"

mkdir -p "$ROOT/.cache"
W_BASE=$(mktemp -d "$ROOT/.cache/wpa3-anticlog.XXXXXXXX")
echo "=== wpa3_anticlog_test: chip=$chip platform=${iwl_plat} modes=($modes) workdir=$W_BASE ==="

run_mode() {
    local mode=$1
    local ssid="fsc-wpa3" pwe=0 h2e_flag="False" ch="149" mode_bssid="$bssid"
    if [[ $mode == h2e ]]; then
        pwe=1
        h2e_flag="True"
    elif [[ $mode == h2e-6g ]]; then
        ssid="fsc-6g"
        pwe=1
        h2e_flag="True"
        ch="6g:37"
        mode_bssid="02:f5:c0:00:00:04"
    fi
    local steps="scan connect:$ssid:fsc-sae-password dhcp ping:3 status"
    # harness/probes/wifitest.fs reads at most 2000 bytes from opt/fsc/wifitest/<chip>.
    if (( ${#steps} >= 2000 )); then
        echo "WIFI_STEPS exceeds wifitest 2000-byte limit (${#steps} bytes)" >&2
        exit 2
    fi
    local env_spec="ssid=$ssid,ch=$ch,sec=wpa3:fsc-sae-password,bssid=$mode_bssid,pwe=$pwe,anticlog"
    local W="$W_BASE/$mode"
    mkdir -p "$W/os"
    echo "--- wpa3_anticlog_test [$chip/$mode]: ssid=$ssid ch=$ch pwe=$pwe anticlog=1 workdir=$W ---"

    if [[ $chip == iwl ]]; then
        IWL_PLATFORM="$iwl_plat" \
        IWL_MODEL_ARGS="--verbose ${IWL_MODEL_ARGS:-}" \
        WIFI_ENV_SPEC="$env_spec" \
        WIFI_SECURITY=wpa3 \
        WIFI_SSID="$ssid" \
        WIFI_STEPS="$steps" \
        WORKDIR="$W" \
        OS_EFI="$efi_abs" \
            bash "$ROOT/harness/multi/multi.sh" --mode os --require-all iwl
    else
        MT7922_MODEL_ARGS="--verbose ${MT7922_MODEL_ARGS:-}" \
        WIFI_ENV_SPEC="$env_spec" \
        WIFI_SECURITY=wpa3 \
        WIFI_SSID="$ssid" \
        WIFI_STEPS="$steps" \
        WORKDIR="$W" \
        OS_EFI="$efi_abs" \
            bash "$ROOT/harness/multi/multi.sh" --mode os --require-all mt7922
    fi

    rm -f "$W/os/$chip/fw.img" "$W/os/$chip/model.so" "$W/os/$chip/"*.ucode
    rm -rf "$W/os/$chip/fwdisk" "$W/os/esp"

    python3 -I - "$W/os/serial.log" "$W/os/$chip/model.log" "$chip" "$mode" "$ssid" "$h2e_flag" "$net" <<'PY'
import re, sys
serial_path, model_path, chip, mode, ssid, h2e_flag, net = sys.argv[1:8]
serial = open(serial_path, "r", encoding="utf-8", errors="replace").read()
model = open(model_path, "r", encoding="utf-8", errors="replace").read()
errors = []

challenge_marker = f"SAE anti-clog challenge (h2e={h2e_flag})"
accepted_marker = f"SAE anti-clog token accepted (h2e={h2e_flag})"
if challenge_marker not in model:
    errors.append(f"model.log missing {challenge_marker!r}")
if accepted_marker not in model:
    errors.append(f"model.log missing {accepted_marker!r}")
ssid_re = re.escape(ssid)
if not re.search(rf"ap\[{ssid_re}\]: [0-9a-f:]+: 4-way handshake complete", model):
    errors.append(f"model.log missing {ssid} 4-way handshake complete")

if mode in ("h2e", "h2e-6g"):
    if "[WPA] SAE commit (H2E)" not in serial:
        errors.append("serial.log missing '[WPA] SAE commit (H2E)'")
    if "[WPA] SAE anti-clog retry (H2E)" not in serial:
        errors.append("serial.log missing '[WPA] SAE anti-clog retry (H2E)'")
    if mode == "h2e-6g" and not re.search(rf"\[WIFITEST\] bss '{ssid_re}' [0-9a-f:]+ band 2 ch 37 .* sec wpa3 .* h2e 1", serial):
        errors.append(f"serial.log missing 6 GHz H2E BSS ({ssid} band 2 ch 37 h2e 1)")
else:
    if re.search(r"\[WPA\] SAE commit\r?$", serial, re.M) is None:
        errors.append("serial.log missing HnP '[WPA] SAE commit'")
    if "[WPA] SAE commit (H2E)" in serial:
        errors.append("serial.log unexpectedly used H2E in hnp mode")
    if re.search(r"\[WPA\] SAE anti-clog retry\r?$", serial, re.M) is None:
        errors.append("serial.log missing HnP '[WPA] SAE anti-clog retry'")

for marker in (
    "[WPA] SAE authenticated",
    "[WPA] IGTK id ",
    "[WPA] handshake complete",
    f"[WIFITEST] connected '{ssid}'",
    "[WIFITEST] ping 3/3",
):
    if marker not in serial:
        errors.append(f"serial.log missing {marker!r}")

net_re = re.escape(net)
if not re.search(rf"\[WIFITEST\] dhcp ip {net_re}\.\d+ gw {net_re}\.2 ", serial):
    errors.append(f"serial.log missing DHCP lease on {net}.0/24")

if "[WIFITEST] FAIL" in serial:
    errors.append("found [WIFITEST] FAIL in serial.log")
m = re.search(r"\[WIFITEST\] done ok=(\d+) fail=(\d+)", serial)
if not m:
    errors.append("missing [WIFITEST] done summary")
elif int(m.group(2)) != 0:
    errors.append(f"wifitest reported fail={m.group(2)}")

if re.search(r"(^|\] )(error|lint)[: ]", model, re.I | re.M):
    errors.append("model.log contains protocol error/lint line(s)")
if re.search(r" (PASS|FAIL) fw=", model):
    if chip == "iwl":
        if not re.search(r" PASS fw=True .* errors=0 warns=0 .* fw_errors=0 fw_warns=0", model):
            errors.append("iwl model.log exit summary did not report PASS fw=True errors=0 warns=0 fw_errors=0 fw_warns=0")
    else:
        if not re.search(r" PASS fw=.*protoErr=0 .*lint=0 ", model):
            errors.append("mt7922 model.log exit summary did not report PASS protoErr=0 lint=0")

if errors:
    for e in errors:
        print(f"FAIL wpa3_anticlog_test ({chip}/{mode}): {e}", file=sys.stderr)
    sys.exit(1)
print(f"PASS wpa3_anticlog_test ({chip}/{mode}): status 76 challenge + token accepted, SAE/4-way, DHCP, ping 3/3, model errors 0")
PY
}

for mode in $modes; do
    run_mode "$mode"
done
echo "PASS wpa3_anticlog_test: all requested modes passed ($modes)"
