#!/usr/bin/env bash
# Run blit.c, or the program NAME.c that the argument names, under Wine, first with Wine's
# builtin d3d9.dll and then with the desktop (D3D9_ENGINE) build of ours. In ours only
# rbt_submit_desktop.c is replaced, by blit-submit.c, and blit-replay.fsx executes its frames on
# the software renderer.
#   WINE=/absolute/wine WINEPREFIX=/absolute/private/directory \
#       xvfb-run -a bash blit.sh [caps|cube-texture|instance-streams|sm2|sm3-filter|sm3-flow|stage-pairs|validate-device|vertex-texture]
# WINEPREFIX must exist and be dedicated to tests. The caller supplies DISPLAY, with OpenGL
# for the builtin DLL, and stops the Wine server.
#
# RBTC overrides the F# compiler: a command name or a path. RBT_GPU, an absolute path,
# overrides the rbt-gpu checkout beside this repository.
# Also needs clang, lld-link, dotnet and x86_64-w64-mingw32-gcc with its d3d9 import library.
set -euo pipefail
usage() { echo "blit.sh: $*" >&2; exit 2; }
[[ $# == 0 || ( $# == 1 && ( $1 == caps || $1 == cube-texture || $1 == instance-streams || $1 == sm2 ||
    $1 == sm3-filter || $1 == sm3-flow || $1 == stage-pairs || $1 == validate-device || $1 == vertex-texture ) ) ]] ||
    usage 'the only argument is caps, cube-texture, instance-streams, sm2, sm3-filter, sm3-flow, stage-pairs, validate-device or vertex-texture, which is optional'
program=${1:-blit}
[[ ${WINE:-} == /* && -f $WINE && -x $WINE ]] || usage 'WINE must be the absolute path of an executable'
[[ ${WINEPREFIX:-} == /* && -d $WINEPREFIX ]] || usage 'WINEPREFIX must be an existing absolute directory'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine ]] || usage 'WINEPREFIX must not be the default prefix'
[[ -n ${DISPLAY:-} ]] || usage 'DISPLAY is not set'
here=$(cd "$(dirname "$0")" && pwd)
d3d9=$(dirname "$here")
root=$(cd "$here/../../../.." && pwd)
gpu=${RBT_GPU:-$root/../rbt-gpu}
[[ $gpu == /* && -f $gpu/src/Render/Service.fs ]] || usage "RBT_GPU must be an absolute rbt-gpu checkout, not $gpu"
rbtc=${RBTC:-$root/../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
for tool in "$rbtc" clang lld-link dotnet x86_64-w64-mingw32-gcc; do
    command -v "$tool" >/dev/null || usage "$tool is not available"
done
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# The scripts load rbt-gpu by relative path, so copy them to a tree where it is a sibling.
stage=$work/tree/rbt-os/user
mkdir -p "$stage/win/d3d9/tests" "$work/tree/rbt-os/services/graphics" "$work/builtin" "$work/ours"
ln -s "$gpu" "$work/tree/rbt-gpu"
cp "$d3d9/texture-commands.fsx" "$stage/win/d3d9/"
cp "$here/blit-replay.fsx" "$stage/win/d3d9/tests/"
cp "$root/services/graphics/DirectDxbc.fs" "$work/tree/rbt-os/services/graphics/"

x86_64-w64-mingw32-gcc -std=gnu17 -Wall -Wextra -Werror -O2 "$here/$program.c" -o "$work/builtin/$program.exe" -ld3d9
cp "$work/builtin/$program.exe" "$work/ours/"

# As build-client.sh --d3d9-engine, but with the system's MinGW-w64 headers and import libraries.
dotnet fsi --quiet --nologo "$stage/win/d3d9/texture-commands.fsx" "$work/texture-commands.inc"
objects=()
for source in "$d3d9"/{d3d9,programs,engine,textures}.c "$here/blit-submit.c"; do
    object=$work/$(basename "$source" .c).obj
    clang --target=x86_64-w64-windows-gnu -std=gnu2x -Wall -Wextra -Werror -O2 -ffreestanding -fms-extensions \
        -fwrapv -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables \
        -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 -DD3D9_ENGINE -I"$work" \
        -c "$source" -o "$object"
    objects+=("$object")
done
TMPDIR=$work "$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/fs.obj" \
    "$gpu/src/Core/BlockCompression.fs" "$d3d9"/{D3d9,Programs,Textures,Engine}.fs
libraries=()
for dll in kernel32 user32 ntdll; do
    library=$(x86_64-w64-mingw32-gcc -print-file-name="lib$dll.a")
    [[ -f $library ]] || usage "MinGW-w64 has no lib$dll.a"
    libraries+=("$library")
done
lld-link /dll /noentry /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /base:0x180000000 /def:"$d3d9/d3d9.def" /out:"$work/ours/d3d9.dll" /implib:"$work/d3d9.lib" \
    "${objects[@]}" "$work/fs.obj" "${libraries[@]}"

export WINEDEBUG=${WINEDEBUG:-fixme-all}
# run NAME MODE COMMAND...: MODE is b for the builtin DLL only, or n for the one beside the program.
# An asterisk extends an override to DLLs that are loaded by path. Without mscoree and
# mshtml, a new prefix does not offer to install Mono and Gecko.
run() {
    local name=$1 mode=$2 status=0
    shift 2
    cd "$work/$name"
    WINEDLLOVERRIDES="d3d9,*d3d9=$mode;mscoree,mshtml=" timeout -k 5 300 "$@" </dev/null || status=$?
    [[ $status == 0 ]] || { echo "blit.sh: $name d3d9.dll: failed with status $status (124: timeout)" >&2; exit 1; }
    echo "PASS: $program.c with $name d3d9.dll"
}
run builtin b "$WINE" "./$program.exe"
run ours n dotnet fsi --quiet --nologo "$stage/win/d3d9/tests/blit-replay.fsx" "$WINE" "./$program.exe"
