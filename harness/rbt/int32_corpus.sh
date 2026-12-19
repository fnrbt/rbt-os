#!/usr/bin/env bash
# Compare every int32 corpus result under the repository-pinned rbtc and FSI.
set -euo pipefail
cd "$(dirname "$0")/../.."

b=tools/build/b
rbtc=${B_PIN_RBTC:-}
if [[ -z $rbtc ]]; then
    rbtc=$("$b" path rbtc)
fi
if [[ ! -x $rbtc ]]; then
    echo "int32 corpus: not an executable rbtc: $rbtc" >&2
    exit 1
fi

work=$(mktemp -d "${TMPDIR:-$PWD/.cache}/int32-corpus.XXXXXX")
trap 'rm -rf -- "$work"' EXIT
ulimit -c 0

fixtures=harness/rbt/int32
if ! "$b" slot -- timeout -k 5 60 dotnet fsi --nologo --quiet --exec "$fixtures/main.fsx" >"$work/fsi.out"; then
    echo 'int32 corpus: dotnet fsi failed' >&2
    exit 1
fi
words=$(($(wc -l < "$work/fsi.out") - 1))
if (( words < 1 )) || [[ $(tail -n 1 "$work/fsi.out") != "result $words" ]]; then
    echo 'int32 corpus: malformed FSI output' >&2
    cat "$work/fsi.out" >&2
    exit 1
fi

if ! "$b" slot -- timeout -k 5 60 "$rbtc" --run --define ADDR64 --define RBT_CORPUS \
    --buffer "$((8 * words))" --dump "$words" os/rbt_prelude.fs \
    "$fixtures"/{output.fs,arith.fsx,array.fsx,conv.fsx,divrem.fsx,narrow.fsx,shift.fsx,main.fsx} >"$work/rbt.out" 2>"$work/rbt.err"; then
    echo 'int32 corpus: rbtc --run failed' >&2
    cat "$work/rbt.err" "$work/rbt.out" >&2
    exit 1
fi

# rbtc prints the entry result before the buffer; FSI prints it after the words.
{ tail -n +2 "$work/rbt.out"; head -n 1 "$work/rbt.out"; } >"$work/rbt.words"
diff -u --label 'dotnet fsi' --label 'rbtc --run' "$work/fsi.out" "$work/rbt.words"
echo "PASS: int32 corpus ($words values)"
