#!/usr/bin/env bash
# Build the x86_64 F# port of gles_3d_demo.c as a relocatable object.
#
#   RBTC=/absolute/rbtc bash GlesBuild.sh OUT [--oracle]
#   RBTC=/absolute/rbtc RBT_GPU_SRC=/absolute/src bash GlesBuild.sh OUT --compare IMAGE
#
# Default:   writes OUT/gles_3d_demo.o, entry rbt_demo_main (window surface + swap).
# --oracle:  builds the pbuffer variant, entry rbt_gles_oracle, and runs it on host
#            Mesa via GlesOracle.fs. Never writes OUT/gles_3d_demo.o.
# --compare: does all of --oracle, then links the same object to the POSIX image's
#            EGL/GLESv2 and compares its frame with Mesa's via GlesCompare.fs.
set -euo pipefail
export LC_ALL=C
umask 077

die() { printf 'GlesBuild: %s\n' "$*" >&2; exit 1; }

usage='usage: RBTC=/absolute/rbtc [RBT_GPU_SRC=/absolute/src] bash GlesBuild.sh OUT [--oracle | --compare IMAGE]'
[[ $# -eq 1 || ( $# -eq 2 && $2 == --oracle ) || ( $# -eq 3 && $2 == --compare ) ]] || die "$usage"
[[ ${RBTC:-} == /* && -f $RBTC && -x $RBTC ]] || die "RBTC must be an absolute path to an executable"
[[ $1 == /* && -d $1 && -O $1 && -w $1 ]] || die "OUT must be an existing absolute directory you own: $1"
out=$(cd -- "$1" && pwd -P)
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)

oracle=0 compare=0 entry=rbt_demo_main mode=()
sources=("$here/GlesAbi.fs" "$here/Gles3d.fs")
needed=("$here/gles_3d_demo.c" "$here/GlesInputs.fs" "${sources[@]}")
tools=(dotnet objcopy ld nm readelf)
if [[ $# -ge 2 ]]; then
    oracle=1 entry=rbt_gles_oracle mode=(--define GLES_ORACLE)
    needed+=("$here/GlesOracle.fs")
    tools+=(gcc)
fi
if [[ $# -eq 3 ]]; then
    compare=1
    [[ ${RBT_GPU_SRC:-} == /* && -d $RBT_GPU_SRC ]] || die "RBT_GPU_SRC must be an absolute directory"
    [[ $3 == /* && -d $3 ]] || die "IMAGE must be an existing absolute directory: $3"
    image=$(cd -- "$3" && pwd -P)
    [[ $out/ != "$image"/* ]] || die "OUT must not be inside IMAGE"
    native="$here/../../environments/graphics/Native.fsx"
    consumer="$here/../../environments/posix/graphics/Consumer.fsx"
    needed+=("$here/GlesCompare.fs" "$native" "$consumer" "$image/RbtGlAbi.dll"
        "$image/librbt_posix.so.1" "$image/libEGL.so.1" "$image/libGLESv2.so.2")
fi
for file in "${needed[@]}"; do [[ -f $file ]] || die "missing source: $file"; done
for tool in "${tools[@]}"; do command -v "$tool" >/dev/null || die "missing tool: $tool"; done

tmp=
trap '[[ -z $tmp ]] || rm -rf -- "$tmp"' EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
tmp=$(mktemp -d -- "$out/.glesbuild.XXXXXX")
cd -- "$tmp"

# fsi reads every argument after a .fs file as another source file, even after "--",
# so the F# tools take their paths from the environment.
export GLESSDK_SOURCE="$here/gles_3d_demo.c" GLESSDK_TMP="$tmp" GLESSDK_OUT="$out"
dotnet fsi --quiet --exec "$here/GlesInputs.fs"
[[ -f inputs.bin && $(wc -c <inputs.bin) -eq 856 ]] || die "inputs.bin is missing or not 856 bytes"

"$RBTC" --shared --no-heap --target x86_64-linux --emit-obj \
    ${mode[@]+"${mode[@]}"} -o "$tmp/app.o" "${sources[@]}"

objcopy -I binary -O elf64-x86-64 -B i386:x86-64 \
    --rename-section .data=.rodata,alloc,load,readonly,data,contents \
    --redefine-sym _binary_inputs_bin_start=rbt_gles_demo_inputs \
    --strip-symbol=_binary_inputs_bin_end \
    --strip-symbol=_binary_inputs_bin_size \
    inputs.bin blob.o
# A separate pass, so .rodata is unambiguously the section's name.
objcopy --set-section-alignment .rodata=16 blob.o inputs.o

has() { grep -Fxq -- "$2" <<<"$1"; }

app_undefined=$(nm -u -P app.o | awk '{ print $1 }')
has "$app_undefined" rbt_gles_demo_inputs || die "app.o does not use rbt_gles_demo_inputs"

ld -m elf_x86_64 -r -z noexecstack -o merged.o app.o inputs.o
objcopy --localize-symbol=rbt_gles_demo_inputs merged.o final.o

# Verify the exact object that is published or linked into the oracle.
header=$(readelf -hW final.o)
grep -Eq '^ *Type: +REL ' <<<"$header" || die "object is not ET_REL"
grep -Eq '^ *Machine: .*X86-64' <<<"$header" || die "object is not x86-64"
if readelf -SW final.o | sed 's/\[ */[/' |
    awk '$2 == ".note.GNU-stack" && $(NF - 3) ~ /X/ { x = 1 } END { exit !x }'; then
    die "object requests an executable stack"
fi

symbols=$(nm -P final.o)
defined=$(awk '$2 ~ /^[A-TV-Z]$/ { print $1 }' <<<"$symbols")
undefined=$(awk '$2 ~ /^[Uvw]$/ { print $1 }' <<<"$symbols")
functions=$(awk '$2 == "T" { print $1 }' <<<"$symbols")
inputs=$(awk '$1 == "rbt_gles_demo_inputs" { print $2 }' <<<"$symbols")

has "$functions" "$entry" || die "$entry is not a defined global function"
[[ $inputs == r ]] || die "rbt_gles_demo_inputs is not one local read-only symbol"

public='(egl|gl)[A-Z][A-Za-z0-9]*'
if ((oracle)); then
    allowed="$public"
    required=(eglCreatePbufferSurface glDrawElements)
    forbidden=(eglCreateWindowSurface)
    other=rbt_demo_main
else
    allowed="$public|rbt_pal_(alloc_pages|free_pages|write_log)"
    required=(eglCreateWindowSurface eglSwapBuffers glDrawElements)
    forbidden=(eglCreatePbufferSurface)
    other=rbt_gles_oracle
fi
unexpected=$(awk -v allowed="^($allowed)\$" '$0 != "" && $0 !~ allowed' <<<"$undefined")
[[ -z $unexpected ]] || die "unexpected unresolved symbols: ${unexpected//$'\n'/ }"
for name in "${required[@]}"; do has "$undefined" "$name" || die "object does not call $name"; done
for name in "${forbidden[@]}"; do ! has "$undefined" "$name" || die "object must not call $name"; done
! has "$defined" "$other" || die "object must not define $other"
! grep -q '^rbt_pal_' <<<"$defined" || die "object must not define PAL symbols"

if ((oracle)); then
    gcc -nostdlib -shared -Wl,-z,defs -Wl,-z,noexecstack -o oracle.so final.o \
        -l:libEGL.so.1 -l:libGLESv2.so.2
    env -u LD_LIBRARY_PATH -u LD_PRELOAD \
        __EGL_VENDOR_LIBRARY_FILENAMES=/usr/share/glvnd/egl_vendor.d/50_mesa.json \
        EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 LP_NUM_THREADS=1 \
        dotnet fsi --quiet --exec "$here/GlesOracle.fs"
else
    mv -fT -- final.o "$out/gles_3d_demo.o"
fi

if ((compare)); then
    gcc -nostdlib -shared -Wl,-z,defs,-z,noexecstack -Wl,-rpath-link,"$image" \
        -o "$tmp/compare.so" final.o "$image/libEGL.so.1" "$image/libGLESv2.so.2"
    versions=$(readelf -VW compare.so)
    grep -Eq 'Name: RBT_POSIX_1\.0( |$)' <<<"$versions" ||
        die "compare.so does not import RBT_POSIX_1.0 symbols"
    export GLESSDK_IMAGE="$image"
    env -u LD_LIBRARY_PATH -u LD_PRELOAD \
        VK_DRIVER_FILES="${VK_DRIVER_FILES:-/usr/share/vulkan/icd.d/intel_icd.json}" \
        dotnet fsi --quiet --noninteractive -I:"$RBT_GPU_SRC" -r:"$image/RbtGlAbi.dll" \
            --load:"$native" --load:"$consumer" --exec "$here/GlesCompare.fs"
fi
