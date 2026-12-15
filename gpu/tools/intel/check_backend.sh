#!/usr/bin/env bash
# check_backend.sh <gentool> <workdir>
#
# Cross-checks the IR -> Gen12 backend against Mesa's gentool:
#   1. `Gpu dump-gen12-backend` writes every backend test kernel as .bin;
#   2. gentool disasm (default, --hex, -v, --hex -v) must equal ours, and
#      gentool's instruction validator must report no ERROR lines other than
#      its known false positive on sync ("Destination horizontal stride
#      must not be 0."), which it also raises on every Mesa brw shader;
#   3. gentool asm of gentool's verbose disassembly must reproduce our bytes
#      (we emit uncompacted code, and gentool asm does not compact). The only
#      tolerated byte differences are the type/region gentool asm picks for a
#      null source (src0 of sync, src1 of one-source math), which differ
#      from what brw emits (we match brw); the verbose disassembly of both
#      must still agree.
set -u
G=$1; W=$2
D=$(cd "$(dirname "$0")/../.." && pwd)/src/bin/Debug/net10.0/Gpu.dll
mkdir -p "$W"
dotnet "$D" dump-gen12-backend "$W" || exit 1
n=0; fails=0; verrs=0
for b in "$W"/*.bin; do
  n=$((n+1)); bad=0
  for m in "" "--hex" "-v" "--hex -v"; do
    $G disasm -p adl $m "$b" > "$b.raw" 2>/dev/null
    grep -v "^    ERROR: " "$b.raw" > "$b.ref"
    if [ "$m" = "" ] && grep "^    ERROR: " "$b.raw" | grep -vq "Destination horizontal stride must not be 0."; then
      echo "VALIDATOR $b"; grep -B1 "^    ERROR: " "$b.raw" | head -6; verrs=$((verrs+1))
    fi
    if [ "$m" = "" ] && grep -B1 "Destination horizontal stride must not be 0." "$b.raw" | grep -v "ERROR" | grep -v "^--" | grep -Evq "sync\.(nop|allwr|allrd|bar)"; then
      echo "VALIDATOR(hstride) $b"; verrs=$((verrs+1))
    fi
    dotnet "$D" disasm gen12 "$b" $m > "$b.our"
    if ! cmp -s "$b.ref" "$b.our"; then echo "DIFF [$m] $b"; diff "$b.ref" "$b.our" | head -10; bad=1; fi
  done
  $G disasm -p adl -v "$b" 2>/dev/null | grep -v "^    ERROR: " > "$b.asm"
  $G asm -p adl -o "$b.re" "$b.asm" 2>/dev/null
  if ! cmp -s "$b" "$b.re"; then
    $G disasm -p adl -v "$b.re" 2>/dev/null | grep -v "^    ERROR: " > "$b.asm2"
    # every differing instruction must be a sync.nop or a math with a null src1
    nonsync=$(cmp -l "$b" "$b.re" | awk '{print int(($1-1)/16)}' | sort -un | while read k; do
                dd if="$b" of="$b.one" bs=16 skip=$k count=1 2>/dev/null
                $G disasm -p adl "$b.one" 2>/dev/null | grep -v "^    ERROR: "; done | grep -Evc "sync\.(nop|allwr|allrd|bar)|math.*null")
    rm -f "$b.one"
    if ! cmp -s "$b.asm" "$b.asm2" || [ "$nonsync" != "0" ]; then echo "ASM-ROUNDTRIP $b"; bad=1; fi
  fi
  rm -f "$b.raw" "$b.ref" "$b.our" "$b.asm" "$b.asm2" "$b.re"
  fails=$((fails+bad))
done
echo "kernels=$n disasm/asm mismatches=$fails validator-flagged=$verrs"
[ $fails -eq 0 ] && [ $verrs -eq 0 ]
