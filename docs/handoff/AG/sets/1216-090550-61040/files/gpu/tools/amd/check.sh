#!/usr/bin/env bash
# gpu/tools/amd/check.sh: AMD gfx8/gfx9 ISA checks against LLVM (track AG).
#   1. src/Amd/AmdTables.fs is what tools/amd/gen_tables.py derives from LLVM
#      (only when the pinned LLVM version is the one installed).
#   2. fuzz: random encodings of every table opcode (gfx9 = gfx902, gfx8 =
#      gfx803); for each one LLVM accepts, our decoder's length, our
#      re-encoding (bytes) and our printed text must equal llvm-objdump's.
#   3. llvmdis: every tests/*.ll compiled by llc for gfx902 and gfx803; our
#      listing of .text must match llvm-objdump line for line.
# Builds with tools/build/dn into a fresh per-run dir .cache/amdcheck.XXXXXX
# (gpu/ is never written; nothing is reused between runs; removed on PASS).
# Env: LLVM_BIN (default /usr/bin), AMDCHECK_N (fuzz samples per opcode, 4).
set -euo pipefail
GPU="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
REPO="$(cd "$GPU/.." && pwd)"
mkdir -p "$REPO/.cache"
WORK="$(mktemp -d "$REPO/.cache/amdcheck.XXXXXX")"
echo "[amd] work dir $WORK"
LLVM_BIN="${LLVM_BIN:-/usr/bin}"
export LLVM_BIN
export TMPDIR="$WORK/tmp"; mkdir -p "$TMPDIR"
fail=0

want=$(sed -n 's/^let llvmVersion = "\(.*\)"/\1/p' "$GPU/src/Amd/AmdTables.fs")
have=$("$LLVM_BIN/llvm-mc" --version | sed -n 's/.*LLVM version \([0-9.]*\).*/\1/p' | head -1)
if [[ "$want" == "$have" ]]; then
    if python3 -I "$GPU/tools/amd/gen_tables.py" --check; then echo "[amd] tables: PASS (LLVM $have)"
    else echo "[amd] tables: FAIL (AmdTables.fs differs from LLVM $have)"; fail=1; fi
else
    echo "[amd] tables: skipped (pinned LLVM $want, installed $have)"
fi

"$REPO/tools/build/dn" build "$GPU/src/Amd/Tool/AmdTool.fsproj" -c Debug --artifacts-path "$WORK/art" \
    -nodeReuse:false -v:q -nologo > "$WORK/build.log" 2>&1 || { tail -30 "$WORK/build.log"; echo "[amd] FAIL: build"; exit 1; }
TOOL="$WORK/art/bin/AmdTool/debug/AmdTool.dll"

for g in gfx9 gfx8; do
    if dotnet "$TOOL" fuzz "$g" "$WORK/fuzz-$g" "${AMDCHECK_N:-4}" 1 > "$WORK/fuzz-$g.log" 2>&1; then
        echo "[amd] fuzz $g: PASS ($(grep '^fuzz' "$WORK/fuzz-$g.log"))"
    else
        grep -A2 '^MISMATCH' "$WORK/fuzz-$g.log" | head -12 || true
        echo "[amd] fuzz $g: FAIL ($(grep '^fuzz' "$WORK/fuzz-$g.log" || echo crashed))"; fail=1
    fi
done

for ll in "$GPU"/tests/*.ll; do
    n=$(basename "$ll" .ll)
    for cpu in gfx902 gfx803; do
        g=gfx9; [[ $cpu == gfx803 ]] && g=gfx8
        o="$WORK/ll/${n}_$cpu.o"; mkdir -p "$WORK/ll"
        "$LLVM_BIN/llc" -mtriple=amdgcn-amd-amdhsa -mcpu=$cpu -O2 -filetype=obj "$ll" -o "$o"
        "$LLVM_BIN/llvm-objcopy" -O binary --only-section=.text "$o" "${o%.o}.bin"
        if out=$(dotnet "$TOOL" llvmdis $g "${o%.o}.bin" "$WORK/ll/w" 2>&1); then
            echo "[amd] llvmdis $n $cpu: PASS ($(echo "$out" | tail -1))"
        else
            echo "$out" | head -8; echo "[amd] llvmdis $n $cpu: FAIL"; fail=1
        fi
    done
done

if [[ $fail == 0 ]]; then echo "[amd] ALL PASS"; rm -rf "$WORK"; else echo "[amd] FAILED (logs kept in $WORK)"; exit 1; fi
