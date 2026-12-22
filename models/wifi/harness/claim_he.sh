#!/usr/bin/env bash
# Wave claim: HE on 5 GHz. WPA2 association on ch 36 must come up as wifi generation 6
# with HE-MCS in both directions (RX: AP HE data; TX: firmware rate scaling via
# TLC_MNG_UPDATE_NOTIF). Needs VHT on the AP and the MCC_UPDATE width capability.
# Strict dmesg + model-log verdict. Run from the repo root.
set -u
ROOT="$(pwd)"
H="$ROOT/models/wifi/harness"
NAME="claim-he-$$"
W="${TMPDIR:-$ROOT/models/wifi/runs}/$NAME"
mkdir -p "$W"
FSC_ROOT="$ROOT" NAME="$NAME" WORKDIR="$W" TESTS="probe up he" TIMEOUT="${TIMEOUT:-900}" bash "$H/run_iwl.sh"
rc=$?
cat "$W/verdict.txt" 2>/dev/null | tail -24
grep -q "^VERDICT: PASS" "$W/verdict.txt" 2>/dev/null || rc=1
[ $rc -eq 0 ] && find "$W" -type f ! -name 'verdict*' ! -name result.txt -delete
exit $rc
