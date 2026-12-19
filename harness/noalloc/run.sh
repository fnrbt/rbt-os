#!/usr/bin/env bash
# Usage: tools/build/b run bash harness/noalloc/run.sh
set -euo pipefail
D=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
R=$(cd "$D/../.." && pwd)
: "${RBTC:?run this harness with tools/build/b run}"
mkdir -p "$R/.cache"
W=$(mktemp -d -p "$R/.cache" rbt-noalloc.XXXXXX)
trap 'rm -rf "$W"' EXIT
export TMPDIR="$W"
cd "$W"
fail=0
for f in "$D"/neg_*.fs; do
    name=${f##*/}
    want=$(sed -n '1s#^// expect: ##p' "$f")
    rc=0
    out=$("$R/tools/build/b" slot --tag "rbt-noalloc-$name" -- "$RBTC" --kernel \
        --define RBT --define ADDR64 --entry main -o "${name%.fs}.rbo" \
        "$R/os/rbt_prelude.fs" "$f" 2>&1) || rc=$?
    if [[ $rc == 1 && -n $want ]] && grep -Fxq 'rbtc: error: [<NoAlloc>] violated:' <<< "$out" &&
       grep -Eq '^  NoAllocProbe_f\$[0-9]+: '"$want" <<< "$out"; then
        echo "PASS: $name"
    else
        printf 'FAIL: %s (status %s, expected %s)\n%s\n' "$name" "$rc" "$want" "$out" >&2
        fail=1
    fi
done
exit "$fail"
