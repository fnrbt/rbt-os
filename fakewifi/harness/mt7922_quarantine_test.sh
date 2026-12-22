#!/usr/bin/env bash
# Focused MCU-wedge quarantine recovery test for remote vst KVM runs.
#
# Arms one-shot `ctl:fail-mcu-cmd` before forcing an active AP-toggle/roam
# on the emulated MediaTek MT7922, verifying:
#   - model armed & dropped one running-state MCU command response
#   - guest logged "MCU command timeout; queue quarantined"
#   - guest logged "MCU queue quarantined; recovering controller"
#   - guest logged "controller recovered"
#   - reconnect, DHCP, and ping 3/3 all succeeded with fail=0 and 0 model error/lint lines
#
# Usage:
#   mt7922_quarantine_test.sh [EFI_PATH]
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

ap5="02:f5:c0:00:00:02"
ap2="02:f5:c0:00:01:02"
env_spec="ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=$ap5;ssid=fsc-wpa2,ch=1,sec=wpa2:fsc-passphrase,bssid=$ap2"
steps="ctl:ap_${ap2}_off sleep:500 scan connect:fsc-wpa2:fsc-passphrase dhcp ping:1 ctl:ap_${ap2}_on sleep:500 ctl:fail-mcu-cmd sleep:500 ctl:ap_${ap5}_off wait:roaming wait:connected dhcp ping:3 status"

# os/wifitest.fs reads at most 2000 bytes from opt/fsc/wifitest/mt7922.
if (( ${#steps} >= 2000 )); then
    echo "WIFI_STEPS exceeds wifitest 2000-byte limit (${#steps} bytes)" >&2
    exit 2
fi

mkdir -p "$ROOT/.cache"
W=$(mktemp -d "$ROOT/.cache/mt7922-quarantine.XXXXXXXX")
echo "=== mt7922_quarantine_test: workdir=$W ==="
mkdir -p "$W/os"
mon="$(sock_dir "$W")/mt7922.sock"
ctl=
cleanup() {
    if [[ -n $ctl ]]; then kill "$ctl" 2>/dev/null || :; wait "$ctl" 2>/dev/null || :; fi
    rm -f "$mon" "$W/os/mt7922/fw.img" "$W/os/mt7922/model.so"
    rm -rf "$W/os/mt7922/fwdisk" "$W/os/esp"
}
trap cleanup EXIT

# mt7922_ctl.py watches serial.raw live while QEMU runs; multi.sh moves it to serial.log on exit.
WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/fakewifi/Mt7922/harness/mt7922_ctl.py" \
    "$W/os/serial.raw" "$mon" "wifi_mt7922" "$W/ctl.log" & ctl=$!

MT7922_ALLOW_ERRORS=1 \
MT7922_MODEL_ARGS="--verbose ${MT7922_MODEL_ARGS:-}" \
WIFI_ENV_SPEC="$env_spec" \
WIFI_SECURITY=wpa2 \
WIFI_STEPS="$steps" \
WORKDIR="$W" \
OS_EFI="$efi_abs" \
EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
    bash "$ROOT/harness/multi/multi.sh" --mode os --require-all mt7922

python3 -I - "$W/os/serial.log" "$W/os/mt7922/model.log" <<'PY'
import re, sys
serial_path, model_path = sys.argv[1], sys.argv[2]
serial = open(serial_path, "r", encoding="utf-8", errors="replace").read()
model = open(model_path, "r", encoding="utf-8", errors="replace").read()
errors = []
if "MCU command timeout; queue quarantined" not in serial:
    errors.append("missing 'MCU command timeout; queue quarantined' in serial.log")
if "MCU queue quarantined; recovering controller" not in serial:
    errors.append("missing 'MCU queue quarantined; recovering controller' in serial.log")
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
if "fault-inject: armed one-shot MCU command failure" not in model:
    errors.append("model.log missing fault-inject armed marker")
if not re.search(r"fault-inject: dropping .+ response", model):
    errors.append("model.log missing fault-inject drop marker")
if re.search(r"(^|\] )(error|lint)[: ]", model, re.I | re.M):
    errors.append("model.log contains protocol error/lint line(s)")
if errors:
    for e in errors:
        print(f"FAIL mt7922_quarantine_test: {e}", file=sys.stderr)
    sys.exit(1)
print("PASS mt7922_quarantine_test: fault injected, MCU quarantined, controller recovered, roam+ping 3/3 ok")
PY
