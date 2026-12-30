#!/usr/bin/env bash
# Build one isolated, opt-in canonical F# runtime:
#
#   RBTC=/absolute/path/to/apphost RBT_GPU_SRC=/absolute/path/to/rbt-gpu/src \
#     bash user/environments/build.sh {posix|nt} OUT [--test]
#
# OUT is an absolute path to a private directory that is empty or does not exist
# yet (its parent must exist).
#
# Set RBT_VULKAN=1 to add the optional Vulkan fragments to a posix build. Unset
# or 0 builds the default; any other value, or 1 with nt, is an error.
#
# Set RBT_STATIC_START=1 (same rules) to also emit rbt_posix_start.o, the heap-free
# app startup. With RBT_VULKAN=1 the startup object also grants Vulkan its arena,
# and the demo objects vk_3d_demo.o and vkcube.o are built.
#
# Set RBT_WINDOW=1 (same rules, and only with RBT_STATIC_START=1) to build a startup
# object that requires a presentation size from the render service. The default
# startup object is headless and refuses one. Only with RBT_VULKAN=1 as well is the
# demo object gles_3d_demo.o built; without it, no demo files or demo compiler are
# needed.
#
# Startup and demo objects are separate relocatable files for static apps. They are
# never linked into the canonical library.
#
# Every posix build writes rbt-posix.sha256, which covers the published files and
# any startup and demo objects.
#
# Set RBT_EXTERNAL_HEAP=1 (same rules) to build the canonical runtime with a heap
# that the loader allocates and binds. The startup object, if built, does so.
#
# Runtime contract: the app/loader holds one canonical root per process per
# environment. Published providers borrow that root until teardown. Private
# startup completes before any untrusted code runs. This script only writes
# to OUT; it installs nothing and activates nothing in production.
set -euo pipefail
shopt -s inherit_errexit
unset CDPATH
umask 077

die() { printf 'build.sh: %s\n' "$*" >&2; exit 1; }
usage() { die 'usage: RBTC=/abs/apphost RBT_GPU_SRC=/abs/rbt-gpu/src build.sh {posix|nt} OUT [--test]'; }

[[ $# -eq 2 || ( $# -eq 3 && $3 == --test ) ]] || usage
environment=$1 out=$2 run_tests=${3:-}

vulkan_fragments=() vulkan_files=() start_defines=()
case ${RBT_VULKAN-0} in
  0) ;;
  1)
    [[ $environment != nt ]] || die 'RBT_VULKAN=1 is only supported for posix'
    vulkan_fragments=(posix/vulkan/shader posix/vulkan)
    vulkan_files=(libvulkan.so.1) ;;
  *) die "RBT_VULKAN must be 0 or 1: '$RBT_VULKAN'" ;;
esac

static_start=${RBT_STATIC_START-0}
case $static_start in
  0) ;;
  1)
    [[ $environment != nt ]] || die 'RBT_STATIC_START=1 is only supported for posix'
    if [[ ${RBT_VULKAN-0} == 1 ]]; then start_defines+=(--define RBT_VULKAN); fi ;;
  *) die "RBT_STATIC_START must be 0 or 1: '$static_start'" ;;
esac

case ${RBT_WINDOW-0} in
  0) ;;
  1)
    [[ $environment != nt ]] || die 'RBT_WINDOW=1 is only supported for posix'
    [[ $static_start == 1 ]] || die 'RBT_WINDOW=1 requires RBT_STATIC_START=1'
    start_defines+=(--define RBT_WINDOW) ;;
  *) die "RBT_WINDOW must be 0 or 1: '$RBT_WINDOW'" ;;
esac

canonical_heap=()
case ${RBT_EXTERNAL_HEAP-0} in
  0) ;;
  1)
    [[ $environment != nt ]] || die 'RBT_EXTERNAL_HEAP=1 is only supported for posix'
    canonical_heap=(--external-heap)
    start_defines+=(--define RBT_EXTERNAL_HEAP) ;;
  *) die "RBT_EXTERNAL_HEAP must be 0 or 1: '$RBT_EXTERNAL_HEAP'" ;;
esac

case $environment in
  posix)
    fragments=(graphics posix/files posix/graphics "${vulkan_fragments[@]}" posix)
    target=x86_64-linux define=RBT_POSIX canonical=librbt_posix.so.1 ;;
  nt)
    fragments=(graphics nt nt/graphics)
    target=x86_64-windows define=RBT_NT canonical=rbt_nt.dll ;;
  *) usage ;;
esac

# Explicit inputs only: no compiler discovery or fallback.
[[ ${RBTC:-} == /* ]] || die 'RBTC must be an explicit absolute path'
[[ -f $RBTC && -x $RBTC ]] || die "RBTC is not an executable file: $RBTC"
[[ ${RBT_GPU_SRC:-} == /* ]] || die 'RBT_GPU_SRC must be an explicit absolute path'
[[ -d $RBT_GPU_SRC ]] || die "RBT_GPU_SRC is not a directory: $RBT_GPU_SRC"
RBTC=$(realpath -e -- "$RBTC")
RBT_GPU_SRC=$(cd -- "$RBT_GPU_SRC" && pwd -P)
export RBTC RBT_GPU_SRC

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
[[ -f $here/Runtime.fs ]] || die "missing $here/Runtime.fs"
[[ -f $here/$environment/publish.sh ]] || die "missing $here/$environment/publish.sh"
[[ $static_start == 0 || -f $here/Start.fs ]] || die "missing $here/Start.fs"

[[ $out == /* && $out != *$'\n'* ]] || die 'OUT must be an absolute single-line path'
if [[ -e $out || -L $out ]]; then
  [[ -d $out && ! -L ${out%/} && -O $out ]] || die "OUT must be a real directory you own: $out"
  mode=$(stat -c %a -- "$out")
  (( (8#$mode & 8#022) == 0 )) || die "OUT must not be group/other writable: $out"
  contents=$(find "$out" -mindepth 1 -maxdepth 1 -print -quit)
  [[ -z $contents ]] || die "OUT is not empty: $out"
else
  mkdir -- "$out"
fi
out=$(cd -- "$out" && pwd -P)

realpath -e -- "$here/Runtime.fs" >"$out/sources.txt"
: >"$out/objects.txt"
: >"$out/exports.tsv"

for name in "${fragments[@]}"; do
  frag=$here/$name
  if [[ -f $frag/prepare.sh ]]; then bash "$frag/prepare.sh" "$out"; fi

  [[ -f $frag/sources.txt ]] || die "missing $frag/sources.txt"
  while IFS= read -r line || [[ -n $line ]]; do
    [[ $line != '#'* && $line == *[![:space:]]* ]] || continue
    case $line in
      '$OUT/'*) path=$out/${line#'$OUT/'} ;;
      '$RBT_GPU_SRC/'*) path=$RBT_GPU_SRC/${line#'$RBT_GPU_SRC/'} ;;
      '$'* | /*) die "$name/sources.txt: unsupported path: $line" ;;
      *) path=$frag/$line ;;
    esac
    source=$(realpath -e -- "$path") || die "$name/sources.txt: cannot resolve: $line"
    [[ -f $source ]] || die "$name/sources.txt: not a regular file: $line"
    printf '%s\n' "$source" >>"$out/sources.txt"
  done <"$frag/sources.txt"

  # awk terminates every row, including an unterminated final one.
  if [[ -f $frag/exports.tsv ]]; then
    awk '!/^#/ && !/^[ \r]*$/' "$frag/exports.tsv" >>"$out/exports.tsv"
  fi
done

# logical filename, public, F# implementation, version or -, ordinal or -.
# Implementations may repeat (aliases); public identities and ordinals may not.
awk -F '\t' '
  function bad(why) {
    printf "build.sh: exports.tsv:%d: %s: %s\n", NR, why, $0 > "/dev/stderr"
    exit 1
  }
  NF != 5 { bad("expected five tab-separated fields") }
  {
    for (i = 1; i <= 5; i++)
      if ($i == "" || $i ~ /[ \r]/ || (i <= 3 && $i == "-")) bad("missing or malformed field " i)
    if ($5 != "-" && ($5 !~ /^[1-9][0-9]*$/ || $5 + 0 > 65535)) bad("invalid ordinal")
    if (($1, $2, $4) in names) bad("duplicate logical+public+version")
    names[$1, $2, $4] = 1
    if ($5 != "-") {
      if (($1, $5) in ordinals) bad("duplicate logical+ordinal")
      ordinals[$1, $5] = 1
    }
  }
' "$out/exports.tsv" || die 'invalid exports'

links=()
while IFS= read -r object || [[ -n $object ]]; do
  [[ $object == /* && -f $object ]] || die "objects.txt: not an absolute existing file: $object"
  links+=(--link-object "$object")
done <"$out/objects.txt"

printf 'compiler: %s\n' "$RBTC"
sha256sum -- "$RBTC"
compiler_dll=$(dirname -- "$RBTC")/Compiler.dll
if [[ -f $compiler_dll ]]; then sha256sum -- "$compiler_dll"; fi

# posix/publish.sh links rbt_posix.o and objects.txt into the canonical library and archive.
if [[ $environment == posix ]]; then
  "$RBTC" --shared "${canonical_heap[@]}" --target "$target" --define "$define" --emit-obj \
    --sources-from "$out/sources.txt" -o "$out/rbt_posix.o"
  [[ -s $out/rbt_posix.o ]] || die 'compiler produced no rbt_posix.o'
else
  "$RBTC" --shared --target "$target" --define "$define" \
    --sources-from "$out/sources.txt" "${links[@]}" -o "$out/$canonical"
fi

bash "$here/$environment/publish.sh" "$out"
[[ -s $out/$canonical ]] || die "build produced no $canonical"
sha256sum -- "$out/$canonical"

static_files=()
if [[ $static_start == 1 ]]; then
  "$RBTC" --shared --no-heap --target "$target" --define "$define" "${start_defines[@]}" --emit-obj \
    -o "$out/rbt_posix_start.o" "$here/graphics/NativeRender.fs" "$here/Start.fs"
  static_files=(rbt_posix_start.o)

  if [[ ${RBT_VULKAN-0} == 1 ]]; then
    # posix/vulkan's prepare.sh generates the shaders that the demos embed.
    for shader in triangle.vert.spv triangle.frag.spv; do
      [[ -s $out/$shader ]] || die "prepare.sh produced no $shader"
    done
    RBT_WINDOW=${RBT_WINDOW-0} VK_CAPTURE=0 bash "$here/../gpu-c/demos/VkBuild.sh" "$out"
    static_files+=(vk_3d_demo.o vkcube.o)
    # Window-only startup (RBT_VULKAN=0) must not depend on GlesBuild.sh.
    if [[ ${RBT_WINDOW-0} == 1 ]]; then
      bash "$here/../gpu-c/demos/GlesBuild.sh" "$out"
      static_files+=(gles_3d_demo.o)
    fi
  fi

  for file in "${static_files[@]}"; do
    [[ -s $out/$file ]] || die "static build produced no $file"
  done
fi

if [[ $environment == posix ]]; then
  (cd "$out" && sha256sum -- exports.tsv librbt_posix.so.1 libc.musl-x86_64.so.1 \
    libEGL.so.1 libGLESv2.so.2 rbt-posix-root.rsp librbt_posix_env.a \
    "${vulkan_files[@]}" "${static_files[@]}" >rbt-posix.sha256)
fi

# Tests run against the published output and are never linked into the image.
if [[ -n $run_tests ]]; then
  export OUT=$out RBT_ENVIRONMENT=$environment
  if [[ $environment == posix ]]; then
    printf 'test: root\n'
    python3 -B "$here/test_root.py" "$out"
  fi
  for name in "${fragments[@]}"; do
    if [[ -f $here/$name/test.sh ]]; then
      printf 'test: %s\n' "$name"
      bash "$here/$name/test.sh" "$out"
    fi
  done
fi

printf 'complete: %s %s\n' "$environment" "$out/$canonical"
