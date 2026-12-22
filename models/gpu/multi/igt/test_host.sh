#!/usr/bin/env bash
set -u
DEV_HOOK_DIR=$(cd "$(dirname "$0")" && pwd)
ROOT=$(cd "$DEV_HOOK_DIR/../../../.." && pwd)
DEV_ARG=kms
DEV_DIR=$(mktemp -d) || exit 1
trap 'rm -rf "$DEV_DIR"' EXIT
DEV_GUEST_LOG=$DEV_DIR/guest.log
source "$DEV_HOOK_DIR/host.sh" || exit 1
fgpu_verdict() { return "${verdict_rc:-0}"; }
run() {
    local label=$1 list=$2 log=$3 expected=$4 missing=${5:-} rc=0
    printf '%s\n' "$list" >"$DEV_DIR/list.txt"
    printf '%s\n' "$log" >"$DEV_GUEST_LOG"
    dev_linux_check >"$DEV_DIR/$label.log" 2>&1 || rc=$?
    if [[ $rc != "$expected" ]]; then echo "$label: expected rc=$expected got $rc"; cat "$DEV_DIR/$label.log"; exit 1; fi
    if [[ -n $missing ]]; then
        grep -Fxq "$missing MISSING 0" "$DEV_DIR/results.txt" || { echo "$label: missing expected MISSING"; exit 1; }
    elif grep -q ' MISSING ' "$DEV_DIR/results.txt"; then
        echo "$label: unexpected MISSING"; cat "$DEV_DIR/results.txt"; exit 1
    fi
    echo "$label: rc=$rc"
}
run exact 'foo@alpha' '[igt] RESULT foo@alpha PASS 1' 0
run glob 'foo@alpha-*' '[igt] RESULT foo@alpha-one PASS 1' 0
run dynamic 'foo@alpha' '[igt] RESULT foo@alpha@yield-one PASS 1' 0
run dynamic_glob 'foo@alpha-*' '[igt] RESULT foo@alpha-one@yield-one PASS 1' 0
run dynamic_exact 'foo@alpha@yield-one' '[igt] RESULT foo@alpha@yield-one PASS 1' 0
run binary 'foo' '[igt] RESULT foo@alpha@yield-one PASS 1' 0
run mixed $'foo@alpha\nfoo@beta' $'[igt] RESULT foo@alpha PASS 1\n[igt] RESULT foo@beta SKIP 1' 0
run skipped 'foo@alpha' '[igt] RESULT foo@alpha SKIP 1' 1
run wrong_glob 'foo@alpha-*' '[igt] RESULT foo@beta-one PASS 1' 1 'foo@alpha-*'
run wrong_exact 'foo@alpha' '[igt] RESULT foo@alphabet PASS 1' 1 'foo@alpha'
run wrong_dynamic 'foo@alpha@yield-one' '[igt] RESULT foo@alpha@yield-two PASS 1' 1 'foo@alpha@yield-one'
run wrong_binary 'foo@alpha' '[igt] RESULT foobar@alpha PASS 1' 1 'foo@alpha'
run skip_unrelated_pass 'foo@alpha' $'[igt] RESULT foo@alpha SKIP 1\n[igt] RESULT foo@beta PASS 1' 1
run guest_missing 'foo@alpha-*' '[igt] RESULT foo@alpha-* MISSING 0' 1 'foo@alpha-*'
run timeout $'foo@alpha\nfoo@beta' $'[igt] RESULT foo@alpha PASS 1\n[igt] RESULT foo@beta TIMEOUT 3' 1
run multiple_missing $'foo@alpha\nfoo@*' '[igt] RESULT bar@alpha PASS 1' 1 'foo@alpha'
grep -Fxq 'foo@* MISSING 0' "$DEV_DIR/results.txt" || { echo 'multiple_missing: wildcard entry not reported'; exit 1; }
verdict_rc=1
run strict_verdict 'foo@alpha' '[igt] RESULT foo@alpha PASS 1' 1
IGT_VERDICT=0
run ignored_verdict 'foo@alpha' '[igt] RESULT foo@alpha PASS 1' 0
