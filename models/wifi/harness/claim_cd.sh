#!/usr/bin/env bash
# Wave claim for checkpoints (c)+(d): Linux iwlwifi/iwlmvm + wpa_supplicant on the
# emulated AX211 associate with the in-model APs (open, WPA2-PSK CCMP, WPA3-SAE
# group 19 with PMF required), get a DHCP lease from QEMU user-net through the AP
# uplink, ping the gateway and move 4 MB down / 2 MB up over TCP to a host peer;
# strict dmesg + model-log verdict.  Run from the repo root.
set -u
ROOT="$(pwd)"
H="$ROOT/models/wifi/harness"
NAME="claim-cd-$$"
W="${TMPDIR:-$ROOT/models/wifi/runs}/$NAME"
mkdir -p "$W"
FSC_ROOT="$ROOT" NAME="$NAME" WORKDIR="$W" TESTS="probe up open wpa2 wpa3" TIMEOUT="${TIMEOUT:-900}" bash "$H/run_iwl.sh"
rc=$?
cat "$W/verdict.txt" 2>/dev/null | tail -24
grep -q "^VERDICT: PASS" "$W/verdict.txt" 2>/dev/null || rc=1
[ $rc -eq 0 ] && find "$W" -type f ! -name 'verdict*' ! -name result.txt -delete
exit $rc
