#!/bin/bash
# harness/acpi/difftest.sh [case...]: differential test of the OS AML
# interpreter (drivers/acpi/acpi_*.fs, run with F# Interactive) against ACPICA.
# golden/<case>.txt is the patched-acpiexec oracle's dump (oracle/oracle.c)
# for the tables listed in cases.txt; every '@' line must match exactly.
# Exit 0 = all cases identical.
set -euo pipefail
H=$(cd "$(dirname "$0")" && pwd)
ROOT=$(cd "$H/../.." && pwd)
W=${WORKDIR:-$ROOT/models/gpu/runs/acpi-diff-$$}
mkdir -p "$W/tmp"
export H ROOT W
export TMPDIR="$(cd "$W/tmp" && pwd)"
run_case() {
    local n=$1 f; shift
    local files=()
    for f in "$@"; do files+=("$H/corpus/$f"); done
    if ! python3 -I "$H/gen.py" "$W/$n.fsx" "${files[@]}" \
        || ! "$ROOT/tools/build/b" slot -- dotnet fsi --exec "$W/$n.fsx" > "$W/$n.raw" 2> "$W/$n.err"; then
        echo "FAIL $n: could not run interpreter (see $W/$n.err)"
        return 1
    fi
    if ! grep '^@' "$W/$n.raw" > "$W/$n.ours"; then
        echo "FAIL $n: interpreter dumped no @ lines (see $W/$n.raw)"
        return 1
    fi
    if diff -u "$H/golden/$n.txt" "$W/$n.ours" > "$W/$n.diff"; then
        echo "SAME $n ($(wc -l < "$W/$n.ours") lines)"
        rm -f "$W/$n.raw" "$W/$n.fsx"
    else
        echo "DIFF $n (see $W/$n.diff)"
        return 1
    fi
}
export -f run_case

declare -A tables=()
cases=()
while read -r n files; do
    [[ -z $n || $n = \#* ]] && continue
    tables[$n]=$files
    cases+=("$n")
done < "$H/cases.txt"
if (( $# )); then cases=("$@"); fi
for n in "${cases[@]}"; do
    if [[ -z $n || ! ${tables[$n]+known} ]]; then
        echo "acpi difftest: unknown case '$n'" >&2
        exit 2
    fi
done
rc=0
for n in "${cases[@]}"; do
    printf '%s %s\n' "$n" "${tables[$n]}"
done | xargs -r -P "${PAR:-2}" -L 1 bash -c 'run_case "$@"' _ > "$W/summary.txt" 2>&1 || rc=1
sort "$W/summary.txt"
same=$(grep -c '^SAME ' "$W/summary.txt" || true)
if (( same != ${#cases[@]} )); then rc=1; fi
echo "acpi difftest: $same same, $((${#cases[@]} - same)) different/failed"
echo "rc=$rc" > "$W/result.txt"
exit "$rc"
