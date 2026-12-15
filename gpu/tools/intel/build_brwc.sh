#!/usr/bin/env bash
# Build tools/intel/brwc.cpp against a configured Mesa build tree.
#   build_brwc.sh <mesa-src> <mesa-build> <out-binary>
# The Mesa tree must be configured with -Dtools=intel (see docs/intel_isa.md).
set -euo pipefail
SRC=$1; BLD=$2; OUT=$3
HERE="$(cd "$(dirname "$0")" && pwd)"
ninja -C "$BLD" \
  src/intel/compiler/brw/libintel_compiler.a src/intel/compiler/gen/libintel_compiler_gen.a \
  src/intel/compiler/libintel_compiler_nir.a src/compiler/spirv/libvtn.a src/compiler/nir/libnir.a \
  src/compiler/libcompiler.a src/intel/dev/libintel_dev.a src/intel/isl/libisl.a \
  src/util/libmesa_util.a src/c11/impl/libmesa_util_c11.a src/util/blake3/libblake3.a \
  src/intel/mda/libmda.a src/intel/common/libintel_common.a src/util/libxmlconfig.a \
  $(cd "$BLD" && ls -d src/intel/isl/libisl_*.a 2>/dev/null; ninja -t targets all | grep -o '^src/intel/isl/libisl_[a-z0-9_]*\.a' | sort -u) \
  src/intel/compiler/gen/gentool >/dev/null
INC=""
for d in include src src/intel src/compiler src/compiler/nir src/compiler/spirv src/mapi src/mesa src/gallium/include src/util; do
  INC="$INC -I$SRC/$d -I$BLD/$d"
done
L=$BLD/src
DEFS=$(python3 -I -c "import json,shlex,sys;d=json.load(open(sys.argv[1]));c=[e for e in d if e['file'].endswith('brw_compile_cs.cpp')][0]['command'];print(' '.join(shlex.quote(a) for a in shlex.split(c) if a.startswith('-D')))" "$BLD/compile_commands.json")
eval g++ -std=c++17 -O1 -g $DEFS $INC -I$BLD/src/intel/compiler/gen -I$BLD/src/intel/dev \
  "$HERE/brwc.cpp" -o "$OUT" \
  -Wl,--start-group \
  $L/intel/compiler/brw/libintel_compiler.a $L/intel/compiler/gen/libintel_compiler_gen.a \
  $L/intel/compiler/libintel_compiler_nir.a $L/compiler/spirv/libvtn.a $L/compiler/nir/libnir.a \
  $L/compiler/libcompiler.a $L/intel/dev/libintel_dev.a $L/intel/isl/libisl.a \
  $L/intel/common/libintel_common.a $L/intel/isl/libisl_*.a $L/util/libxmlconfig.a \
  $L/util/libmesa_util.a $L/c11/impl/libmesa_util_c11.a $L/util/blake3/libblake3.a $L/intel/mda/libmda.a \
  $(ls $L/util/libparson.a 2>/dev/null) \
  -Wl,--end-group -lpthread -lm -lz -ldl
echo "built $OUT"
