#!/usr/bin/env bash
# Focused TX-queue quarantine recovery test for remote vst KVM runs.
#
# Arms one-shot `ctl:fail-scd-remove` before forcing an active AP-toggle/roam
# across both FH (8260) and non-FH (ax200, ax210) Intel platforms, verifying:
#   - model armed & dropped the SCD_QUEUE_CFG / SCD_QUEUE_CONFIG_CMD remove reply
#   - guest logged "TX queue quarantined; recovering controller"
#   - guest logged "controller recovered"
#   - reconnect, DHCP, and ping 3/3 all succeeded with fail=0 and 0 model errors
#
# Usage:
#   iwl_quarantine_test.sh [EFI_PATH]
#
# Environment:
#   IWL_PLATFORMS="8260 ax200 ax210"   (space-separated list of platforms to test)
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
platforms=${IWL_PLATFORMS:-"8260 ax200 ax210"}

ap5="02:f5:c0:00:00:02"
ap2="02:f5:c0:00:01:02"
env_spec="ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=$ap5;ssid=fsc-wpa2,ch=1,sec=wpa2:fsc-passphrase,bssid=$ap2"
steps="ctl:ap_${ap2}_off sleep:500 scan connect:fsc-wpa2:fsc-passphrase dhcp ping:1 ctl:ap_${ap2}_on sleep:500 ctl:fail-scd-remove sleep:500 ctl:ap_${ap5}_off wait:roaming wait:connected dhcp ping:3 status"

# os/wifitest.fs reads at most 2000 bytes from opt/fsc/wifitest/iwl.
if (( ${#steps} >= 2000 )); then
    echo "WIFI_STEPS exceeds wifitest 2000-byte limit (${#steps} bytes)" >&2
    exit 2
fi

mkdir -p "$ROOT/.cache"
overall=0
run_one() {
    local plat=$1
    local W mon ctl=
    W=$(mktemp -d "$ROOT/.cache/iwl-quarantine-${plat}.XXXXXXXX")
    echo "=== iwl_quarantine_test: platform=$plat workdir=$W ==="
    mkdir -p "$W/os"
    mon="$(sock_dir "$W")/iwl.sock"
    cleanup_one() {
        trap - RETURN
        if [[ -n $ctl ]]; then kill "$ctl" 2>/dev/null || :; wait "$ctl" 2>/dev/null || :; fi
        rm -f "$mon" "$W/os/iwl/fw.img" "$W/os/iwl/model.so" "$W/os/iwl/"*.ucode
        rm -rf "$W/os/iwl/fwdisk" "$W/os/esp"
    }
    trap cleanup_one RETURN

    # mt7922_ctl.py watches serial.raw live while QEMU runs; multi.sh moves it to serial.log on exit.
    WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/fakewifi/Mt7922/harness/mt7922_ctl.py" \
        "$W/os/serial.raw" "$mon" "wifi_iwl" "$W/ctl.log" & ctl=$!

    IWL_PLATFORM="$plat" \
    IWL_ALLOW_ERRORS=1 \
    IWL_MODEL_ARGS="--verbose ${IWL_MODEL_ARGS:-}" \
    WIFI_ENV_SPEC="$env_spec" \
    WIFI_SECURITY=wpa2 \
    WIFI_STEPS="$steps" \
    WORKDIR="$W" \
    OS_EFI="$efi_abs" \
    EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
        bash "$ROOT/harness/multi/multi.sh" --mode os --require-all iwl

    python3 -I - "$W/os/serial.log" "$W/os/iwl/model.log" "$plat" <<'PY'
import re, sys
serial_path, model_path, plat = sys.argv[1], sys.argv[2], sys.argv[3]
serial = open(serial_path, "r", encoding="utf-8", errors="replace").read()
model = open(model_path, "r", encoding="utf-8", errors="replace").read()
errors = []
if "TX queue quarantined; recovering controller" not in serial:
    errors.append("missing 'TX queue quarantined; recovering controller' in serial.log")
if "controller recovered" not in serial:
    errors.append("missing 'controller recovered' in serial.log")
if "[WIFITEST] FAIL" in serial:
    errors.append("found [WIFITEST] FAIL in serial.log")
m = re.search(r"\[WIFITEST\] done ok=(\d+) fail=(\d+)", serial)
if not m:
    errors.append("missing [WIFITEST] done summary")
elif int(m.group(2)) != 0:
    errors.append(f"wifitest reported fail={m.group(2)}")
waits = serial.count("[WIFITEST] wait ok")
if waits != 2:
    errors.append(f"expected 2 wait ok events, got {waits}")
if "[WIFITEST] ping 3/3" not in serial:
    errors.append("missing '[WIFITEST] ping 3/3' after recovery")
if "fault-inject: armed one-shot SCD_QUEUE_CONFIG remove failure" not in model:
    errors.append("model.log missing fault-inject armed marker")
if not re.search(r"fault-inject: dropping SCD_QUEUE_(CFG|CONFIG) remove response", model):
    errors.append("model.log missing fault-inject drop marker")
if re.search(r"(^|\] )error:", model, re.I | re.M):
    errors.append("model.log contains protocol error(s)")
if errors:
    for e in errors:
        print(f"FAIL iwl_quarantine_test [{plat}]: {e}", file=sys.stderr)
    sys.exit(1)
print(f"PASS iwl_quarantine_test [{plat}]: fault injected, TX queue quarantined, controller recovered, roam+ping 3/3 ok")
PY
}

for plat in $platforms; do
    if ! run_one "$plat"; then
        overall=1
    fi
done
exit "$overall"
