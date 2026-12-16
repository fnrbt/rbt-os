#!/bin/bash
# fsc --int32 differential corpus (P2b): every compiler/tests/int32/*.fsx must
# print exactly what `dotnet fsi` prints. With $INT32_CORPUS_RBT set to a
# command that compiles+runs an .fsx with rbt and prints its output (e.g. a
# wrapper around rbtc -o X.rbo + the runner), rbt's output is compared too; lines whose label (first word) is tagged rbt-known-diff in the
# source are reported but don't fail the rbt leg.
# usage: int32_corpus.sh [FSC_DLL_OR_EXE]
set -u
cd "$(dirname "$0")/../.."
FSC=${1:-bin/Debug/net10.0/fsc}
case "$FSC" in *.dll) FSCCMD=(dotnet "$FSC");; *) FSCCMD=("$FSC");; esac
T=${TMPDIR:-.}/int32corpus.$$; mkdir -p "$T"
fail=0
for f in compiler/tests/int32/*.fsx; do
    n=$(basename "$f" .fsx)
    timeout 300 dotnet fsi --quiet "$f" > "$T/$n.ref" 2>&1 || { echo "REF-FAIL $n"; cat "$T/$n.ref" | head; fail=1; continue; }
    timeout 600 "${FSCCMD[@]}" --int32 "$f" > "$T/$n.raw" 2>&1
    # fsc prints its own progress lines before the program's output: keep the
    # tail that has as many lines as the reference
    # (and its [GC] notes, "Result: N" and the blank line after it)
    grep -av '^\[GC\]' "$T/$n.raw" | sed -e '/^Result: -\?[0-9]*$/,$d' | tail -n "$(wc -l < "$T/$n.ref")" > "$T/$n.out"
    if diff -u "$T/$n.ref" "$T/$n.out" > "$T/$n.diff"; then echo "ok $n"
    else echo "DIFF $n (fsc --int32 vs dotnet fsi)"; cat "$T/$n.diff"; tail -5 "$T/$n.raw"; fail=1; fi
    if [ -n "${INT32_CORPUS_RBT:-}" ]; then
        known=$(grep -o 'printfn "[^ "%]*' "$f" | sed 's/printfn "//' | sort -u | while read -r l; do grep -q "printfn \"$l.*rbt-known-diff" "$f" && echo "$l"; done | paste -sd'|')
        timeout 600 $INT32_CORPUS_RBT "$f" > "$T/$n.rbt" 2>&1
        tail -n "$(wc -l < "$T/$n.ref")" "$T/$n.rbt" > "$T/$n.rbto"
        if [ -n "$known" ]; then grep -Ev "^($known) " "$T/$n.ref" > "$T/$n.refr"; grep -Ev "^($known) " "$T/$n.rbto" > "$T/$n.rbto2"
        else cp "$T/$n.ref" "$T/$n.refr"; cp "$T/$n.rbto" "$T/$n.rbto2"; fi
        if diff -u "$T/$n.refr" "$T/$n.rbto2"; then echo "ok rbt $n"; else echo "DIFF rbt $n"; fail=1; fi
    fi
done
rm -rf "$T"
[ $fail = 0 ] && echo "int32 corpus ok"
exit $fail
