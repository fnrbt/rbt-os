#!/usr/bin/env bash
# Wave claim for checkpoints (a)+(b): Linux iwlwifi/iwlmvm probes the emulated
# AX211 at 00:14.3, loads fw 89 + PNVM, reaches ALIVE and iwl_mvm_up, brings
# wlan0 up and a scan lists all four default-environment APs (2.4/5/6 GHz),
# with a strict dmesg + model-log verdict.  Run from the repo root.
set -u
ROOT="$(pwd)"
H="$ROOT/models/wifi/harness"
NAME="claim-ab-$$"
W="${TMPDIR:-$ROOT/models/wifi/runs}/$NAME"
mkdir -p "$W"
FSC_ROOT="$ROOT" NAME="$NAME" WORKDIR="$W" TESTS="probe up scan" TIMEOUT="${TIMEOUT:-300}" bash "$H/run_iwl.sh"
rc=$?
cat "$W/verdict.txt" 2>/dev/null | tail -20
grep -q "^VERDICT: PASS" "$W/verdict.txt" 2>/dev/null || rc=1
# passing runs keep only the verdict
[ $rc -eq 0 ] && find "$W" -type f ! -name 'verdict*' ! -name result.txt -delete
exit $rc
