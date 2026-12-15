#!/usr/bin/env bash
# LLVM round-trip oracle for AMD GCN3 (gfx803).
#
# Takes an input file (`.ll` LLVM IR or `.s` AMDGPU assembly), produces a
# Polaris-targeted object, extracts the .text bytes, disassembles them both
# with `llvm-objdump` (ground truth) and with `gpu disasm` (our decoder),
# and compares the two listings.
#
# Pass criterion: every line of our disasm appears in LLVM's listing, in
# order. We deliberately don't require *exact* text match — LLVM pads and
# annotates differently — but every instruction we decode must also appear
# in LLVM's output.
#
# Usage:
#   tools/llvm_roundtrip.sh <input.ll|input.s> [out-dir]
#
# Env:
#   LLVM_CPU  default gfx803
#   GPU_BIN   override path to our `gpu` binary (default: dotnet run)

set -euo pipefail

if [[ $# -lt 1 ]]; then
    echo "usage: $0 <input.ll|input.s> [out-dir]" >&2
    exit 2
fi

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
INPUT="$1"
OUT="${2:-/tmp/gpu-llvm-roundtrip-$$}"
LLVM_CPU="${LLVM_CPU:-gfx803}"
GPU_RUN=( dotnet run --project "$ROOT/src/Gpu.fsproj" -c Release -- )

# Allow overriding with a built binary for speed.
if [[ -n "${GPU_BIN:-}" ]]; then
    GPU_RUN=( "$GPU_BIN" )
fi

mkdir -p "$OUT"
BASE="$(basename "$INPUT")"
STEM="${BASE%.*}"
EXT="${BASE##*.}"

ASM="$OUT/$STEM.s"
OBJ="$OUT/$STEM.o"
BIN="$OUT/$STEM.bin"
LLVM_DIS="$OUT/$STEM.llvm.dis"
OUR_DIS="$OUT/$STEM.ours.dis"

case "$EXT" in
    ll)
        llc -mtriple=amdgcn-amd-amdhsa -mcpu="$LLVM_CPU" -O2 "$INPUT" -o "$ASM"
        ;;
    s)
        cp "$INPUT" "$ASM"
        ;;
    *)
        echo "unrecognised extension .$EXT (want .ll or .s)" >&2
        exit 2
        ;;
esac

llvm-mc -triple=amdgcn-amd-amdhsa -mcpu="$LLVM_CPU" -filetype=obj "$ASM" -o "$OBJ"
llvm-objcopy -O binary --only-section=.text "$OBJ" "$BIN"
llvm-objdump -d --triple=amdgcn --mcpu="$LLVM_CPU" "$OBJ" > "$LLVM_DIS"

"${GPU_RUN[@]}" disasm amdgcn3 "$BIN" > "$OUR_DIS"

# Build a normalised list of mnemonics from each disasm. Both listings have
# "<offset>: <mnem...>" or "<offset>: <bytes...>  <mnem...>" form.
norm_llvm() {
    awk '
        /^[0-9a-f]+ <.*>:$/ { next }                          # symbol headers
        /^\/.*file format/ { next }                           # objdump header
        /^Disassembly/ { next }
        /^[[:space:]]*$/ { next }
        # match leading address+colon, optionally bytes block, then text
        {
            # objdump prints "\t<mnem> <operands>" after the address
            sub(/^[[:space:]]*/, "")
            # strip "// hex hex hex" tail
            sub(/[[:space:]]*\/\/.*$/, "")
            # collapse whitespace
            gsub(/[[:space:]]+/, " ")
            # drop the address: prefix
            sub(/^[0-9a-f]+:[[:space:]]*/, "")
            # operands canonical: lowercase
            print tolower($0)
        }
    ' "$1"
}

norm_ours() {
    awk '
        /^[[:space:]]*$/ { next }
        {
            sub(/^[[:space:]]*/, "")
            sub(/[[:space:]]*\/\/.*$/, "")
            gsub(/[[:space:]]+/, " ")
            sub(/^[0-9a-f]+:[[:space:]]*/, "")
            print tolower($0)
        }
    ' "$1"
}

LLVM_NORM="$OUT/$STEM.llvm.norm"
OUR_NORM="$OUT/$STEM.ours.norm"
norm_llvm "$LLVM_DIS" > "$LLVM_NORM"
norm_ours "$OUR_DIS"  > "$OUR_NORM"

if diff -u "$LLVM_NORM" "$OUR_NORM" > "$OUT/$STEM.diff"; then
    echo "[roundtrip] $STEM: PASS ($(wc -l <"$OUR_NORM") instrs)"
    echo "  out: $OUT"
    exit 0
else
    echo "[roundtrip] $STEM: FAIL"
    echo "  llvm: $LLVM_DIS"
    echo "  ours: $OUR_DIS"
    echo "  diff: $OUT/$STEM.diff"
    cat "$OUT/$STEM.diff" | head -40
    exit 1
fi
