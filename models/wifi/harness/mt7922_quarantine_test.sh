#!/usr/bin/env bash
# Focused MCU-wedge quarantine recovery test for remote vst KVM runs.
#
# Arms `ctl:fail-mcu-cmd` (or `ctl:fail-mcu-cmd:<N>` when FAULT_COUNT>1) before
# forcing an active AP-toggle/roam on the emulated MediaTek MT7922, verifying:
#   - model armed & dropped running-state MCU command response(s)
#   - guest logged "MCU command timeout; queue quarantined"
#   - guest logged "MCU queue quarantined; recovering controller"
#   - when FAULT_COUNT=1: guest recovered (or handled mid-recovery rfkill toggle
#     when RFKILL_TOGGLE=1), reconnected, DHCP, and ping 3/3 succeeded with fail=0
#   - when FAULT_COUNT>=2: recovery bounded by mtMaxMcuRecovery (2) and latches
#     with "radio resume failed" (no "controller recovered", no attempt "(3)")
#   - 0 model error/lint lines
#
# Usage:
#   mt7922_quarantine_test.sh [EFI_PATH]
#
# Environment:
#   FAULT_COUNT=1     (number of running-state MCU replies to drop; default 1)
#   RFKILL_TOGGLE=0   (set 1 to toggle rfkill mid-recovery / while latched)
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

fault_count=${FAULT_COUNT:-1}
rfkill_toggle=${RFKILL_TOGGLE:-0}

if [[ ! $fault_count =~ ^[1-9][0-9]*$ ]]; then
    echo "INVALID FAULT_COUNT='$fault_count': expected positive integer" >&2
    exit 2
fi
if [[ $rfkill_toggle != 0 && $rfkill_toggle != 1 ]]; then
    echo "INVALID RFKILL_TOGGLE='$rfkill_toggle': expected 0 or 1" >&2
    exit 2
fi

ap5="02:f5:c0:00:00:02"
ap2="02:f5:c0:00:01:02"
env_spec="ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=$ap5;ssid=fsc-wpa2,ch=1,sec=wpa2:fsc-passphrase,bssid=$ap2"

if (( fault_count == 1 )); then
    arm_cmd="ctl:fail-mcu-cmd"
else
    arm_cmd="ctl:fail-mcu-cmd:${fault_count}"
fi

prefix="ctl:ap_${ap2}_off sleep:500 scan connect:fsc-wpa2:fsc-passphrase dhcp ping:1 ctl:ap_${ap2}_on sleep:500 ${arm_cmd} sleep:500 ctl:ap_${ap5}_off wait:roaming"
if (( fault_count >= 2 )); then
    if (( rfkill_toggle == 1 )); then
        steps="${prefix} sleep:3000 ctl:rfkill_off sleep:500 ctl:rfkill_on sleep:500 status"
    else
        steps="${prefix} sleep:3000 status"
    fi
    expected_waits=1
elif (( rfkill_toggle == 1 )); then
    steps="${prefix} ctl:rfkill_off wait:rfkill sleep:500 ctl:rfkill_on wait:rfkill-off wait:connected dhcp ping:3 status"
    expected_waits=4
else
    steps="${prefix} wait:connected dhcp ping:3 status"
    expected_waits=2
fi

# harness/probes/wifitest.fs reads at most 2000 bytes from opt/fsc/wifitest/mt7922.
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
WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/models/wifi/Mt7922/harness/mt7922_ctl.py" \
    "$W/os/serial.raw" "$mon" "wifi_mt7922" "$W/ctl.log" & ctl=$!

expect_latch=0
if (( fault_count >= 2 )); then
    expect_latch=1
fi

MT7922_ALLOW_ERRORS=1 \
WIFI_EXPECT_LATCH="$expect_latch" \
MT7922_MODEL_ARGS="--verbose ${MT7922_MODEL_ARGS:-}" \
WIFI_ENV_SPEC="$env_spec" \
WIFI_SECURITY=wpa2 \
WIFI_STEPS="$steps" \
WORKDIR="$W" \
OS_EFI="$efi_abs" \
EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
    bash "$ROOT/harness/multi/multi.sh" --mode os --require-all mt7922

python3 -I - "$W/os/serial.log" "$W/os/mt7922/model.log" "$fault_count" "$rfkill_toggle" "$expected_waits" <<'PY'
import re, sys
serial_path, model_path = sys.argv[1], sys.argv[2]
fault_count = int(sys.argv[3])
rfkill_toggle = int(sys.argv[4])
expected_waits = int(sys.argv[5])
serial = open(serial_path, "r", encoding="utf-8", errors="replace").read()
model = open(model_path, "r", encoding="utf-8", errors="replace").read()
errors = []

if fault_count == 1:
    armed_marker = "fault-inject: armed one-shot MCU command failure"
else:
    armed_marker = f"fault-inject: armed {fault_count} MCU command failures"
if armed_marker not in model:
    errors.append(f"model.log missing fault-inject armed marker ({armed_marker!r})")

drops = re.findall(r"fault-inject: dropping .+ response", model)
expected_drops = 2 if fault_count >= 2 else 1
if len(drops) < expected_drops:
    errors.append(f"expected >= {expected_drops} fault-inject drop markers, got {len(drops)}")

recover_attempts = re.findall(r"MCU queue quarantined; recovering controller \((\d+)\)", serial)
if any(int(a) > 2 for a in recover_attempts):
    errors.append(f"recovery attempt exceeded mtMaxMcuRecovery=2: {recover_attempts}")

if "MCU command timeout; queue quarantined" not in serial:
    errors.append("missing 'MCU command timeout; queue quarantined' in serial.log")
if "MCU queue quarantined; recovering controller" not in serial:
    errors.append("missing 'MCU queue quarantined; recovering controller' in serial.log")

if fault_count >= 2:
    if "radio resume failed" not in serial:
        errors.append("missing 'radio resume failed' latch marker in serial.log")
    if "controller recovered" in serial:
        errors.append("unexpected 'controller recovered' in latch mode")
    if len(recover_attempts) < 1 or len(recover_attempts) > 2:
        errors.append(f"expected 1..2 bounded recovery attempts in latch mode, got {recover_attempts}")
else:
    if rfkill_toggle == 1:
        if "rfkill ON" not in serial:
            errors.append("missing 'rfkill ON' in serial.log")
        if "rfkill off" not in serial:
            errors.append("missing 'rfkill off' in serial.log")
        if "controller recovered" not in serial and "rfkill ON" not in serial:
            errors.append("missing recovery or rfkill ON marker in serial.log")
    else:
        if "controller recovered" not in serial:
            errors.append("missing 'controller recovered' in serial.log")
    if "[WIFITEST] ping 3/3" not in serial:
        errors.append("missing '[WIFITEST] ping 3/3' after recovery")

if "[WIFITEST] FAIL" in serial:
    errors.append("found [WIFITEST] FAIL in serial.log")
m = re.search(r"\[WIFITEST\] done ok=(\d+) fail=(\d+)", serial)
if not m:
    errors.append("missing [WIFITEST] done summary")
elif int(m.group(2)) != 0:
    errors.append(f"wifitest reported fail={m.group(2)}")
waits = serial.count("[WIFITEST] wait ok")
if waits != expected_waits:
    errors.append(f"expected {expected_waits} wait ok events, got {waits}")
if re.search(r"(^|\] )(error|lint)[: ]", model, re.I | re.M):
    errors.append("model.log contains protocol error/lint line(s)")
if errors:
    for e in errors:
        print(f"FAIL mt7922_quarantine_test: {e}", file=sys.stderr)
    sys.exit(1)
mode = f"fault_count={fault_count} rfkill_toggle={rfkill_toggle}"
if fault_count >= 2:
    print(f"PASS mt7922_quarantine_test ({mode}): fault injected, bounded latch verified, drops={len(drops)}, attempts={recover_attempts}")
else:
    print(f"PASS mt7922_quarantine_test ({mode}): fault injected, MCU quarantined, recovered, roam+ping 3/3 ok")
PY
