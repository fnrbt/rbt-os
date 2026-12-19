#!/usr/bin/env bash
# Usage: tools/build/b run bash harness/rbt/duptype.sh
set -euo pipefail
D=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
R=$(cd "$D/../.." && pwd)
: "${RBTC:?run this harness with tools/build/b run}"
mkdir -p "$R/.cache"
W=$(mktemp -d -p "$R/.cache" rbt-duptype.XXXXXX)
trap 'rm -rf "$W"' EXIT
out=$(TMPDIR="$W" "$R/tools/build/b" slot --tag rbt-duptype -- "$RBTC" --run --arg 7 "$D/duptype.fs" 2>&1) || {
    printf '%s\n' "$out" >&2
    exit 1
}
if ! grep -Fxq 'result 7127712' <<< "$out"; then
    printf 'FAIL: duplicate record names produced the wrong result:\n%s\n' "$out" >&2
    exit 1
fi
echo 'PASS: same-named records keep their distinct layouts'
