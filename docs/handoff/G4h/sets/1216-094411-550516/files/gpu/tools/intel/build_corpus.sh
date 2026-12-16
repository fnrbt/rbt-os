#!/usr/bin/env bash
# Regenerate tests/intel/corpus/<out> from tests/intel/corpus/*.comp.
#   build_corpus.sh <brwc> <gentool> <workdir> [adl|dg2]
#     adl (default): 8086:4680, Gfx12.0  -> corpus/gen
#     dg2:           8086:56A5, Gfx12.5  -> corpus/gen125
# For each shader and each SIMD width that Mesa's brw accepts, writes
#   <out>/<name>.simd<N>.bin   raw kernel (Mesa-compacted, as uploaded by the driver)
#   <out>/<name>.simd<N>.json  dispatch sidecar from brwc
#   <out>/<name>.simd<N>.dis   gentool disasm -p <platform> (reference text)
set -euo pipefail
BRWC=$1; GENTOOL=$2; WORK=$3; PLAT=${4:-adl}
case "$PLAT" in
  adl) PCI=0x4680; SUB=gen ;;
  dg2) PCI=0x56A5; SUB=gen125 ;;
  *) echo "unknown platform $PLAT"; exit 2 ;;
esac
HERE="$(cd "$(dirname "$0")" && pwd)"
SRC="$HERE/../../tests/intel/corpus"
OUT="$SRC/$SUB"
mkdir -p "$OUT" "$WORK"
rm -f "$OUT"/*
for f in "$SRC"/*.comp; do
  n=$(basename "$f" .comp)
  glslangValidator -V --target-env vulkan1.2 -o "$WORK/$n.spv" "$f" >/dev/null
  for simd in 8 16 32; do
    p="$OUT/$n.simd$simd"
    if "$BRWC" --pci $PCI --simd $simd "$WORK/$n.spv" "$p" 2>"$WORK/$n.$simd.err"; then
      "$GENTOOL" disasm -p "$PLAT" "$p.bin" > "$p.dis" || true
      echo "ok   $n simd$simd $(stat -c %s "$p.bin") bytes"
    else
      echo "skip $n simd$simd: $(head -c 200 "$WORK/$n.$simd.err" | tr '\n' ' ')"
      rm -f "$p.bin" "$p.json"
    fi
  done
done
