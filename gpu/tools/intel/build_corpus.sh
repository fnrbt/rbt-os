#!/usr/bin/env bash
# Regenerate tests/intel/corpus/gen from tests/intel/corpus/*.comp.
#   build_corpus.sh <brwc> <gentool> <workdir>
# For each shader and each SIMD width that Mesa's brw accepts, writes
#   gen/<name>.simd<N>.bin   raw kernel (Mesa-compacted, as uploaded by the driver)
#   gen/<name>.simd<N>.json  dispatch sidecar from brwc
#   gen/<name>.simd<N>.dis   gentool disasm -p adl (reference text)
set -euo pipefail
BRWC=$1; GENTOOL=$2; WORK=$3
HERE="$(cd "$(dirname "$0")" && pwd)"
SRC="$HERE/../../tests/intel/corpus"
OUT="$SRC/gen"
mkdir -p "$OUT" "$WORK"
rm -f "$OUT"/*
for f in "$SRC"/*.comp; do
  n=$(basename "$f" .comp)
  glslangValidator -V --target-env vulkan1.2 -o "$WORK/$n.spv" "$f" >/dev/null
  for simd in 8 16 32; do
    p="$OUT/$n.simd$simd"
    if "$BRWC" --simd $simd "$WORK/$n.spv" "$p" 2>"$WORK/$n.$simd.err"; then
      "$GENTOOL" disasm -p adl "$p.bin" > "$p.dis" || true
      echo "ok   $n simd$simd $(stat -c %s "$p.bin") bytes"
    else
      echo "skip $n simd$simd: $(head -c 200 "$WORK/$n.$simd.err" | tr '\n' ' ')"
      rm -f "$p.bin" "$p.json"
    fi
  done
done
