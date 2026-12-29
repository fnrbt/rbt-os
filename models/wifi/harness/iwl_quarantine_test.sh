#!/usr/bin/env bash
# Focused TX-queue quarantine recovery test for remote vst KVM runs.
#
# Arms `ctl:fail-scd-remove` (or `ctl:fail-scd-remove:<N>` when FAULT_COUNT>1)
# before forcing active AP-toggle/roam(s) across both FH (8260) and non-FH
# (ax200, ax210) Intel platforms, verifying:
#   - model armed & dropped the SCD_QUEUE_CFG / SCD_QUEUE_CONFIG_CMD remove reply(ies)
#   - guest logged "TX queue quarantined; recovering controller"
#   - guest logged "controller recovered" (or "rfkill off, firmware restored" when RFKILL_TOGGLE=1)
#   - bounded recovery: attempt count never exceeds iwlMaxTxRecovery (2) consecutively;
#     note that drivers/network/iwl.fs resets TxRecoveryAttempts on a successful join and
#     iwlRestartFw does not send SCD_QUEUE_CONFIG remove, so FAULT_COUNT>=3 verifies
#     either clean multi-flap recovery or bounded latch (never "(3)").
#   - reconnect, DHCP, and ping 3/3 all succeeded with fail=0 and 0 model errors
#
# Usage:
#   iwl_quarantine_test.sh [EFI_PATH]
#
# Environment:
#   IWL_PLATFORMS="8260 ax200 ax210"   (space-separated list of platforms to test)
#   FAULT_COUNT=1                       (number of SCD_QUEUE_CONFIG remove replies to drop; default 1)
#   FAIL_INIT_COUNT=0                   (opt-in: number of FW init cmd replies to drop to latch "radio resume failed"; default 0)
#   RFKILL_TOGGLE=0                     (set 1 to toggle rfkill mid-recovery on the final roam)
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
platforms=${IWL_PLATFORMS:-"8260 ax200 ax210"}
fault_count=${FAULT_COUNT:-1}
fail_init_count=${FAIL_INIT_COUNT:-0}
rfkill_toggle=${RFKILL_TOGGLE:-0}

if [[ ! $fault_count =~ ^[1-9][0-9]*$ ]]; then
    echo "INVALID FAULT_COUNT='$fault_count': expected positive integer" >&2
    exit 2
fi
if [[ ! $fail_init_count =~ ^[0-9]+$ ]]; then
    echo "INVALID FAIL_INIT_COUNT='$fail_init_count': expected non-negative integer" >&2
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
    arm_cmd="ctl:fail-scd-remove"
else
    arm_cmd="ctl:fail-scd-remove:${fault_count}"
fi

init_arm_suffix=""
if (( fail_init_count == 1 )); then
    init_arm_suffix=" ctl:fail-init-cmd"
elif (( fail_init_count > 1 )); then
    init_arm_suffix=" ctl:fail-init-cmd:${fail_init_count}"
fi

steps="ctl:ap_${ap2}_off sleep:500 scan connect:fsc-wpa2:fsc-passphrase dhcp ping:1 ctl:ap_${ap2}_on sleep:500 ${arm_cmd}${init_arm_suffix} sleep:500"
expected_waits=0
if (( fail_init_count > 0 && rfkill_toggle == 0 )); then
    steps+=" ctl:ap_${ap5}_off wait:roaming sleep:7000 status"
    expected_waits=1
else
    for (( i = 1; i <= fault_count; i++ )); do
        if (( i % 2 == 1 )); then
            off_ap=$ap5
        else
            off_ap=$ap2
        fi
        steps+=" ctl:ap_${off_ap}_off wait:roaming"
        expected_waits=$((expected_waits + 1))
        if (( i == fault_count && rfkill_toggle == 1 )); then
            steps+=" ctl:rfkill_on wait:rfkill sleep:500 ctl:rfkill_off wait:rfkill-off"
            expected_waits=$((expected_waits + 2))
        fi
        steps+=" wait:connected"
        expected_waits=$((expected_waits + 1))
        if (( i < fault_count )); then
            steps+=" ctl:ap_${off_ap}_on sleep:500"
        fi
    done
    steps+=" dhcp ping:3 status"
fi

# harness/probes/wifitest.fs reads at most 2000 bytes from opt/fsc/wifitest/iwl.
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
    WIFI_CTL_WAIT_FOR_VM=1 python3 -I "$ROOT/models/wifi/Mt7922/harness/mt7922_ctl.py" \
        "$W/os/serial.raw" "$mon" "wifi_iwl" "$W/ctl.log" & ctl=$!

    local expect_latch=0
    if (( fail_init_count > 0 && rfkill_toggle == 0 )); then
        expect_latch=1
    fi

    IWL_PLATFORM="$plat" \
    IWL_ALLOW_ERRORS=1 \
    WIFI_EXPECT_LATCH="$expect_latch" \
    IWL_MODEL_ARGS="--verbose ${IWL_MODEL_ARGS:-}" \
    WIFI_ENV_SPEC="$env_spec" \
    WIFI_SECURITY=wpa2 \
    WIFI_STEPS="$steps" \
    WORKDIR="$W" \
    OS_EFI="$efi_abs" \
    EXTRA_QEMU_ARGS="-monitor unix:$mon,server=on,wait=off" \
        bash "$ROOT/harness/multi/multi.sh" --mode os --require-all iwl

    python3 -I - "$W/os/serial.log" "$W/os/iwl/model.log" "$plat" "$fault_count" "$rfkill_toggle" "$expected_waits" "$fail_init_count" <<'PY'
import re, sys
serial_path, model_path, plat = sys.argv[1], sys.argv[2], sys.argv[3]
fault_count = int(sys.argv[4])
rfkill_toggle = int(sys.argv[5])
expected_waits = int(sys.argv[6])
fail_init_count = int(sys.argv[7])
serial = open(serial_path, "r", encoding="utf-8", errors="replace").read()
model = open(model_path, "r", encoding="utf-8", errors="replace").read()
errors = []

if fault_count == 1:
    armed_marker = "fault-inject: armed one-shot SCD_QUEUE_CONFIG remove failure"
else:
    armed_marker = f"fault-inject: armed {fault_count} SCD_QUEUE_CONFIG remove failures"
if armed_marker not in model:
    errors.append(f"model.log missing fault-inject armed marker ({armed_marker!r})")

drops = re.findall(r"fault-inject: dropping SCD_QUEUE_(CFG|CONFIG) remove response", model)
min_scd_drops = 1 if (fail_init_count > 0 and rfkill_toggle == 0) else fault_count
if len(drops) < min_scd_drops:
    errors.append(f"expected >= {min_scd_drops} fault-inject drop markers, got {len(drops)}")

init_drops = []
if fail_init_count > 0:
    if fail_init_count == 1:
        init_armed = "fault-inject: armed one-shot INIT_CMD failure"
    else:
        init_armed = f"fault-inject: armed {fail_init_count} INIT_CMD failures"
    if init_armed not in model:
        errors.append(f"model.log missing init fault armed marker ({init_armed!r})")
    init_drops = re.findall(r"fault-inject: dropping (INIT_EXTENDED_CFG_CMD|PHY_CONFIGURATION_CMD) response", model)
    if len(init_drops) < 1:
        errors.append(f"expected >= 1 INIT_CMD drop marker, got {len(init_drops)}")

recover_attempts = re.findall(r"TX queue quarantined; recovering controller \((\d+)\)", serial)
recovered_count = serial.count("controller recovered")
if any(int(a) > 2 for a in recover_attempts):
    errors.append(f"recovery attempt exceeded iwlMaxTxRecovery=2: {recover_attempts}")

init_latch_mode = fail_init_count > 0 and rfkill_toggle == 0
if rfkill_toggle == 1:
    if "rfkill ON" not in serial:
        errors.append("missing 'rfkill ON' in serial.log")
    if "rfkill off, firmware restored" not in serial:
        errors.append("missing 'rfkill off, firmware restored' in serial.log")
    if fail_init_count > 0 and "radio resume failed" not in serial:
        errors.append("missing 'radio resume failed' in serial.log under fail_init_count")
    if fault_count >= 3 and len(drops) < fault_count:
        errors.append(f"incomplete fault drop count under rfkill toggle: {len(drops)}/{fault_count}")
elif init_latch_mode:
    if "TX queue quarantined; recovering controller" not in serial:
        errors.append("missing 'TX queue quarantined; recovering controller' in serial.log")
    if "radio resume failed" not in serial:
        errors.append("missing 'radio resume failed' in serial.log under fail_init_count")
    if fail_init_count >= 2 and recovered_count != 0:
        errors.append(f"expected 0 'controller recovered' events with fail_init_count={fail_init_count}, got {recovered_count}")
else:
    if "TX queue quarantined; recovering controller" not in serial:
        errors.append("missing 'TX queue quarantined; recovering controller' in serial.log")
    if fault_count >= 3:
        latched = "radio resume failed" in serial
        if not latched and recovered_count < fault_count:
            errors.append(f"expected {fault_count} 'controller recovered' events (or latch), got {recovered_count}")
        if latched and recovered_count >= fault_count:
            errors.append(f"unexpected full recovery count {recovered_count} after latch")
    else:
        if "controller recovered" not in serial:
            errors.append("missing 'controller recovered' in serial.log")

latched_exit = init_latch_mode or (fault_count >= 3 and rfkill_toggle == 0 and "radio resume failed" in serial)
if not latched_exit:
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
    if "[WIFITEST] ping 3/3" not in serial:
        errors.append("missing '[WIFITEST] ping 3/3' after recovery")
else:
    m = re.search(r"\[WIFITEST\] done ok=(\d+) fail=(\d+)", serial)
    if not m:
        errors.append("missing [WIFITEST] done summary")

if re.search(r"(^|\] )error:", model, re.I | re.M):
    errors.append("model.log contains protocol error(s)")
if errors:
    for e in errors:
        print(f"FAIL iwl_quarantine_test [{plat}]: {e}", file=sys.stderr)
    sys.exit(1)
mode = f"fault_count={fault_count} fail_init_count={fail_init_count} rfkill_toggle={rfkill_toggle}"
if init_latch_mode:
    print(f"PASS iwl_quarantine_test [{plat}] ({mode}): deterministic restart latch verified, scd_drops={len(drops)}, init_drops={len(init_drops)}, attempts={recover_attempts}")
elif latched_exit:
    print(f"PASS iwl_quarantine_test [{plat}] ({mode}): bounded latch verified, drops={len(drops)}, attempts={recover_attempts}")
else:
    print(f"PASS iwl_quarantine_test [{plat}] ({mode}): drops={len(drops)}, recovered={recovered_count}, roam+ping 3/3 ok")
PY
}

for plat in $platforms; do
    if ! run_one "$plat"; then
        overall=1
    fi
done
exit "$overall"
