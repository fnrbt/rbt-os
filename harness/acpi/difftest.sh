#!/bin/bash
# harness/acpi/difftest.sh [case...]: differential test of the OS AML
# interpreter (os/acpi_*.fs, run on the host under fsc's JIT) against ACPICA.
# golden/<case>.txt is the patched-acpiexec oracle's dump (oracle/oracle.c)
# for the tables listed in cases.txt; every '@' line must match exactly.
# Exit 0 = all cases identical.
set -u
H=$(cd "$(dirname "$0")" && pwd)
ROOT=$(cd "$H/../.." && pwd)
FSC=${FSC:-$("$ROOT/tools/build/b" path fsc 2>/dev/null | tail -1)}
[ -x "$FSC" ] || { echo "acpi difftest: no fsc ($FSC)"; exit 2; }
# fsc runs are heavy: take a host-wide build slot (tools/build/b slot)
SLOT=""; [ -x "$ROOT/tools/build/b" ] && SLOT="$ROOT/tools/build/b slot --"
W=${WORKDIR:-$ROOT/fakegpu/runs/acpi-diff-$$}
mkdir -p "$W"
run_case() {
    local n=$1; shift
    local files=()
    for f in "$@"; do files+=("$H/corpus/$f"); done
    python3 -I "$H/gen.py" "$W/$n.fsx" "${files[@]}" || return 1
    mkdir -p "$W/tmp-$n"
    TMPDIR="$W/tmp-$n" FSC_YOUNG_SIZE=268435456 FSC_OLD_SIZE=1073741824 \
        $SLOT timeout 600 "$FSC" "$W/$n.fsx" > "$W/$n.raw" 2> "$W/$n.err"
    sed -n '/^=== Running ===/,$p' "$W/$n.raw" | grep '^@' > "$W/$n.ours"
    rm -rf "$W/$n.raw" "$W/tmp-$n" "$W/$n.fsx"
    if diff "$H/golden/$n.txt" "$W/$n.ours" > "$W/$n.diff"; then
        echo "SAME $n ($(wc -l < "$W/$n.ours") lines)"
    else
        echo "DIFF $n: $(grep -c '^<' "$W/$n.diff") lines (see $W/$n.diff)"
        return 1
    fi
}
export -f run_case
export H W FSC SLOT
want=" $* "
grep -v '^#' "$H/cases.txt" | while read -r n files; do
    if [ $# -eq 0 ] || [[ "$want" == *" $n "* ]]; then echo "$n $files"; fi
done | xargs -P "${PAR:-4}" -L 1 bash -c 'run_case "$@"' _ > "$W/summary.txt" 2>&1
sort "$W/summary.txt"
fails=$(grep -vc '^SAME' "$W/summary.txt")
echo "acpi difftest: $(grep -c '^SAME' "$W/summary.txt") same, $fails different/failed"
echo "rc=$([ "$fails" = 0 ] && echo 0 || echo 1)" > "$W/result.txt"
[ "$fails" = 0 ]
