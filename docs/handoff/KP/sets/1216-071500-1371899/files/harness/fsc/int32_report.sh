#!/bin/bash
# --int32-report smoke test: the sample has one site of every category; the
# report must list each, and the compiled code must be identical with and
# without the flag (the report is analysis only).
# usage: harness/fsc/int32_report.sh [FSC_DLL]  (default bin/Debug/net10.0/fsc.dll)
set -u
ROOT="${FSC_ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)}"
F="${1:-$ROOT/bin/Debug/net10.0/fsc.dll}"
W="${WORKDIR:-$(mktemp -d "${TMPDIR:-$ROOT/.cache}/i32rep.XXXXXX")}"; mkdir -p "$W"
SAMPLE="$ROOT/harness/fsc/int32report/sample.fs"
TMPDIR="$W" dotnet "$F" --int32-report "$W/r.tsv" --emit-pe "$W/a.efi" "$SAMPLE" > "$W/a.log" 2>&1 < /dev/null
TMPDIR="$W" dotnet "$F" --emit-pe "$W/b.efi" "$SAMPLE" > "$W/b.log" 2>&1 < /dev/null
fail=0
[[ -s "$W/r.tsv" ]] || { echo "int32_report: FAIL: no report"; tail -5 "$W/a.log"; exit 1; }
head -1 "$W/r.tsv" | grep -q "^file	line	col	endLine	endCol	function	category	confidence	binding	declType	callee	origin	snippet	detail	key$" \
    || { echo "int32_report: FAIL: header"; fail=1; }
for want in "GLOBAL	likely" "HEX	possible" "SHIFT32	certain" "SHIFT32	possible" "ARITH	certain" "ARITH	likely" "GLOBAL	possible" \
            "PTR	certain" "RING32	likely" "DIV	possible" "CONV	possible"; do
    grep -qP "\t${want}\t" "$W/r.tsv" || { echo "int32_report: FAIL: no '$want' row"; fail=1; }
done
grep -P "\tRING32\t" "$W/r.tsv" | grep -q "param value gets objAddr" || { echo "int32_report: FAIL: RING32 lacks the call-site origin"; fail=1; }
grep -P "\tARITH\tpossible\t" "$W/r.tsv" | grep -q "0x80000000" || { echo "int32_report: FAIL: 1 <<< 31 mask not possible"; fail=1; }
grep -P "\tARITH\t" "$W/r.tsv" | grep -q "cnt + 1.*objAddr\|cnt + 1.*ptrRead64" && { echo "int32_report: FAIL: origin crosses an explicit int (...)"; fail=1; }
grep -P "\tCONV\t" "$W/r.tsv" | grep "int -> 64-bit" | grep -q "ptrRead64" && { echo "int32_report: FAIL: CONV on int64 (producer)"; fail=1; }
grep -P "\tPTR\t" "$W/r.tsv" | grep -q "rawWord 4096L" && { echo "int32_report: FAIL: rawWord argument listed as PTR"; fail=1; }
grep -qP "\tGLOBAL\t[a-z]+\tgK\t" "$W/r.tsv" && { echo "int32_report: FAIL: unit-of-measure scalar listed as GLOBAL"; fail=1; }
grep -qP "\tGLOBAL\t[a-z]+\tgCounter\t" "$W/r.tsv" && { echo "int32_report: FAIL: scalar module mutable listed"; fail=1; }
TMPDIR="$W" dotnet "$F" --int32-report "$W/f.tsv" --int32-report-files nomatch.fs --emit-pe "$W/c.efi" "$SAMPLE" > "$W/c.log" 2>&1 < /dev/null
[[ $(wc -l < "$W/f.tsv") == 1 ]] || { echo "int32_report: FAIL: --int32-report-files filter"; fail=1; }
cut -f15 "$W/r.tsv" | sort | uniq -d | grep -q . && { echo "int32_report: FAIL: duplicate keys"; fail=1; }
cmp -s "$W/a.efi" "$W/b.efi" || { echo "int32_report: FAIL: image differs with --int32-report"; fail=1; }
echo "int32_report: $(($(wc -l < "$W/r.tsv") - 1)) row(s)"
(( fail == 0 )) && echo "int32_report: PASS"
exit $fail
