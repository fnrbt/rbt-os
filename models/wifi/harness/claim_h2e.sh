#!/usr/bin/env bash
# Wave claim: WPA3-SAE hash-to-element only (sae_pwe=1) with PMF required on the
# 6 GHz BSS (HE mandatory: needs a valid HE capability element and the AP TX
# power constraints command), DHCP, ping, 4 MB down / 2 MB up TCP; passes only
# when wpa_supplicant derives the keys with H2E=1 at >= 5925 MHz. Strict dmesg +
# model-log verdict. Run from the repo root.
set -u
ROOT="$(pwd)"
H="$ROOT/models/wifi/harness"
NAME="claim-h2e-$$"
W="${TMPDIR:-$ROOT/models/wifi/runs}/$NAME"
mkdir -p "$W"
FSC_ROOT="$ROOT" NAME="$NAME" WORKDIR="$W" TESTS="probe up h2e" TIMEOUT="${TIMEOUT:-900}" bash "$H/run_iwl.sh"
rc=$?
cat "$W/verdict.txt" 2>/dev/null | tail -24
grep -q "^VERDICT: PASS" "$W/verdict.txt" 2>/dev/null || rc=1
[ $rc -eq 0 ] && find "$W" -type f ! -name 'verdict*' ! -name result.txt -delete
exit $rc
