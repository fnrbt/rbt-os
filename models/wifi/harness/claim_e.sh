#!/usr/bin/env bash
# Wave claim for checkpoint (e) on the emulated AX211 under Linux iwlwifi/iwlmvm:
# roam (AP powered off -> firmware missed-beacon notif -> mac80211 roams to the
# other BSS of the ESS), AP deauth -> reconnect, AP disassoc -> reassociate,
# unprotected deauth under PMF ignored (SA Query answered), power save with
# ping, rfkill kill/release, module reload; strict dmesg + model-log verdict.
# Run from the repo root.
set -u
ROOT="$(pwd)"
H="$ROOT/models/wifi/harness"
NAME="claim-e-$$"
W="${TMPDIR:-$ROOT/models/wifi/runs}/$NAME"
mkdir -p "$W"
FSC_ROOT="$ROOT" NAME="$NAME" WORKDIR="$W" TESTS="probe up roam reconnect disassoc unprot ps rfkill reload" TIMEOUT="${TIMEOUT:-1500}" bash "$H/run_iwl.sh"
rc=$?
cat "$W/verdict.txt" 2>/dev/null | tail -24
grep -q "^VERDICT: PASS" "$W/verdict.txt" 2>/dev/null || rc=1
[ $rc -eq 0 ] && find "$W" -type f ! -name 'verdict*' ! -name result.txt -delete
exit $rc
