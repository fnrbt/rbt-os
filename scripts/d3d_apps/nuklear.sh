#!/usr/bin/env bash
# Usage: [BUILD_ONLY=1] [REFERENCE_DEMO=1] bash nuklear.sh OUTDIR
# Builds upstream Nuklear's D3D9 demo as a guest, and renders one frame of its
# "Demo" window against the real DLL host unless BUILD_ONLY=1.
#
# REFERENCE_DEMO=1 compiles OUTDIR/nuklear-obj/host.obj to use Win32 instead of
# raw Linux syscalls, for issuing the identical GUI draw stream on stock WineD3D
# Win64. Combine it with BUILD_ONLY=1: that object is not for the real DLL host.
#
# Optional and independent; either compiles a generated copy of the pinned source,
# OUTDIR/nuklear-instrumented, whose main.c also includes nk-input.h:
#   NK_ZERO_VERTICES=1  zero the vertex buffer before nk_convert, in the guest and
#                       the Demo host. OUTDIR/arm.txt says raw or zero-vertices.
#   NK_AUDIT_INPUTS=1   emit the NKINPUT command stream, from the Demo host only.
#                       A capture saves it as OUTDIR/inputs.txt.
#
# Nuklear is dual-licensed (MIT or public domain); used here under the MIT
# License, Copyright (c) 2017 Micha Mettke. The full text is fetched as LICENSE.
set -euo pipefail
: "${1:?usage: nuklear.sh OUTDIR}"
zero=${NK_ZERO_VERTICES:-0}
audit=${NK_AUDIT_INPUTS:-0}
[[ $zero == [01] && $audit == [01] ]] || {
  echo "nuklear.sh: NK_ZERO_VERTICES and NK_AUDIT_INPUTS must be 0 or 1" >&2
  exit 1
}
# shellcheck source=/dev/null
. "$(dirname "${BASH_SOURCE[0]}")/common.sh"

# OUTDIR may be reused: leave no results from a run with other flags.
rm -f -- "$out/inputs.txt" "$out/capture.stderr"
arm=raw
[[ $zero == 0 ]] || arm=zero-vertices
echo "$arm" >"$out/arm.txt"

base=https://raw.githubusercontent.com/Immediate-Mode-UI/Nuklear/915127a78a8e2695c6afcc3580697b4755a6cc83
src=$out/nuklear-src
obj=$out/nuklear-obj
mkdir -p "$src/demo/d3d9" "$src/demo/common" "$obj"

fetch "$base/nuklear.h" \
  adaf138b76c14a212a870d4587b33c3d0d4625017d359d4628307384ecf5e609 "$src/nuklear.h"
fetch "$base/demo/d3d9/nuklear_d3d9.h" \
  c37cba94b58d53bba5a4a8bba7bb3f32f6af076c2f3fc2ac9028ff9ba10fdbe3 "$src/demo/d3d9/nuklear_d3d9.h"
fetch "$base/demo/d3d9/main.c" \
  d892508be87a52aa2a5c2ddb365a40cc4082f6ed02e7c7f0f67bdbd19c030279 "$src/demo/d3d9/main.c"
fetch "$base/LICENSE" \
  b7c67c24445f3d5c16b6cd7aea2924d23209a416742a619d61bd38b05cbf64f9 "$src/LICENSE"
fetch "$base/demo/common/overview.c" \
  4e9dd3a70412248c82ccfafaba98c9e280e0f39d99107b772591eb0e1d0e6388 "$src/demo/common/overview.c"

# Trees for the guest and the Demo host. The audit is host-only, so on its own it
# leaves the guest building from the pinned source.
guest_src=$src
host_src=$src
guest_flags=()
host_flags=()
if [[ $zero == 1 || $audit == 1 ]]; then
  host_src=$out/nuklear-instrumented
  mkdir -p "$host_src/demo/d3d9" "$host_src/demo/common"
  for file in nuklear.h demo/d3d9/nuklear_d3d9.h demo/common/overview.c LICENSE; do
    cp -- "$src/$file" "$host_src/$file"
  done
  # Between nuklear.h and the backend header, which calls nk_convert.
  awk '
    { print; line = $0; sub(/\r$/, "", line) }
    line == "#include \"../../nuklear.h\"" { print "#include \"nk-input.h\""; ++count }
    END { exit count != 1 }
  ' "$src/demo/d3d9/main.c" >"$host_src/demo/d3d9/main.c" || {
    echo "nuklear.sh: expected exactly one nuklear.h include in main.c" >&2
    exit 1
  }
  host_flags+=(-I"$here")
fi
if [[ $zero == 1 ]]; then
  guest_src=$host_src
  guest_flags+=(-I"$here" -DNK_ZERO_VERTICES=1)
  host_flags+=(-DNK_ZERO_VERTICES=1)
fi
if [[ $audit == 1 ]]; then
  host_flags+=(-DNK_AUDIT_INPUTS=1)
fi

# The guest imports msvcrt.dll directly: select its (non-UCRT) header variants,
# and its _vsnprintf export rather than a mingw library wrapper.
#
# Nuklear's own nk_memset clears structs such as nk_buffer through unsigned
# stores, then reads fields of other types. Under strict aliasing, Clang -O2 can
# reduce nk_d3d9_render to unreachable.
#
# With builtin malloc, Clang may fold nk-input.h's malloc and memset into calloc,
# which the guest does not import. All builds share both flags, so that the raw
# and zero-vertices arms stay comparable.
flags=(
  -fno-strict-aliasing
  -fno-builtin-malloc
  -DNDEBUG
  -mno-stack-arg-probe
  -fms-extensions
  -D__USE_MINGW_ANSI_STDIO=0
  -D__MSVCRT_VERSION__=0x700
  -DNK_VSNPRINTF=_vsnprintf
)

# Renaming main stops Clang emitting a call to the mingw CRT's __main; this C
# program has no constructors to run. The SDK's stdout calls __acrt_iob_func,
# which msvcrt.dll need not export, so index the legacy FILE array instead.
"${wincc[@]}" "${flags[@]}" "${guest_flags[@]}" \
  -Dmain=NuklearMain \
  -D_STDSTREAM_DEFINED "-Dstdout=(&__iob_func()[1])" \
  -c "$guest_src/demo/d3d9/main.c" -o "$obj/main.obj"
guest nuklear NuklearMain "$obj/main.obj"

# The host renders the "Demo" window from upstream's own widget code, copied
# verbatim out of the pinned main.c: nk_begin through the first nk_end.
sed -n '/if (nk_begin(ctx, "Demo",/,/nk_end(ctx);/{p;/nk_end(ctx);/q;}' \
  "$src/demo/d3d9/main.c" >"$obj/demo.inc"
grep -qF 'nk_end(ctx);' "$obj/demo.inc" || {
  echo "nuklear.sh: no complete Demo window block in main.c" >&2
  exit 1
}

# The host has no CRT. SSE4.1 and no math errno make floor, ceil and sqrt inline
# instructions; see nuklear-host.h for strlen.
if [[ ${REFERENCE_DEMO:-} == 1 ]]; then
  host_flags+=(-DREFERENCE_DEMO)
fi
"${wincc[@]}" "${flags[@]}" "${host_flags[@]}" \
  -msse4.1 -fno-math-errno -fno-builtin-strlen \
  -I"$host_src" -I"$obj" -c "$here/nuklear.c" -o "$obj/host.obj"
if [[ ${BUILD_ONLY:-} != 1 ]]; then
  if [[ $audit == 1 ]]; then
    status=0
    capture "$obj/host.obj" 2>"$out/capture.stderr" || status=$?
    sed '/^NKINPUT /d' "$out/capture.stderr" >&2
    ((status == 0)) || exit "$status"
    grep -a '^NKINPUT ' "$out/capture.stderr" >"$out/inputs.txt" || {
      echo "nuklear.sh: no NKINPUT lines in $out/capture.stderr" >&2
      exit 1
    }
  else
    capture "$obj/host.obj"
  fi

  # nuklear.json is estimated from the pinned upstream source, not a capture:
  # - clear: D3DCOLOR_COLORVALUE(.10, .18, .24) truncates to 25, 45, 61.
  # - coverage: the 230x250 window at (50, 50) is 57500 pixels. The upper bound
  #   allows for its antialiased border; the lower one for the combo box, which
  #   is filled with the clear color and so does not count as covered.
  # - samples: the corners and three points just outside the window are clear.
  #   Inside, the default style has a gray 40 header, 45 window and 50 button.
  echo "Next, run:"
  printf '%q ' bash "$here/../d3d_diff/run.sh" "$out/capture/frames" "$here/nuklear.json"
  printf '%q\n' "$out/replay"
fi
