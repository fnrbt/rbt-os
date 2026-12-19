#!/usr/bin/env bash
# Run the parity fixtures against the pinned native compiler.
set -euo pipefail

case "$#:${1:-}" in
    0:) struct_only=0 ;;
    1:--struct-only) struct_only=1 ;;
    *) echo "usage: $0 [--struct-only]" >&2; exit 2 ;;
esac

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
b="$root/tools/build/b"
fixtures="$root/harness/rbt/parity"
rbtc=${RBTC:-$("$b" path rbtc)}
case "$rbtc" in
    *.dll) compiler=(dotnet "$rbtc") ;;
    *) compiler=("$rbtc") ;;
esac
scratch=${TMPDIR:-$root/.cache}
mkdir -p "$scratch"
work=$(mktemp -d "$scratch/rbt-parity.XXXXXX")
trap 'rm -rf "$work"' EXIT

run_fixture() {
    local name=$1 words=$2
    if ! TMPDIR="$work" "$b" slot -- timeout 60 "${compiler[@]}" --run \
        --buffer "$((words * 8))" --dump "$words" --define ADDR64 \
        "$root/os/rbt_prelude.fs" "$fixtures/$name.fs" > "$work/run.log" 2>&1; then
        echo "FAIL: rbtc --run $name" >&2
        tail -30 "$work/run.log" >&2
        return 1
    fi
    sed -nE '/^(result|w[0-9]+) -?[0-9]+$/p' "$work/run.log" > "$work/actual"
    if ! diff -u --label "$name expected" --label "$name actual" "$fixtures/$name.expected" "$work/actual"; then
        echo "FAIL: $name" >&2
        return 1
    fi
    echo "PASS: $name (rbtc --run)"
}

run_fixture struct_signed_parity 35
if (( ! struct_only )); then
    run_fixture int32_prelude 9
    run_fixture nested_module_state 18
fi
